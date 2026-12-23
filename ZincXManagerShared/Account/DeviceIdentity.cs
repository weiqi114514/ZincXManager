using System;  // Guid / OperatingSystem / Convert / Environment
using System.Collections.Generic;  // List / Dictionary / IReadOnlyList
using System.Globalization;  // InvariantCulture
using System.IO;  // FileStream / Directory / Path
using System.Runtime.Versioning;  // SupportedOSPlatform
using System.Security.Cryptography;  // SHA-256
using System.Text;  // Encoding
using System.Threading;  // CancellationToken
using System.Threading.Tasks;  // Task
using Microsoft.Win32;  // Windows MachineGuid(只在 Windows 分支调用)
using ZincXManagerShared.Logging;  // Logger / LogLevel

namespace ZincXManagerShared.Account;

/// <summary>一条设备身份候选:来源级别 + 域分离后的 SHA-256(不携带原始标识)。</summary>
public readonly record struct DeviceIdentityCandidate(int Source, string Hash);

/// <summary>云服务商实例 ID 的已验证来源。只有真正校验过实例归属的平台适配器才应实现并传入;默认不猜任何云元数据。</summary>
public interface IVerifiedCloudInstanceIdProvider
{
    /// <summary>返回已经向云平台验证过的实例 ID;没有可用凭据时返回 null。</summary>
    string? GetVerifiedInstanceId();

    /// <summary>异步版本;默认转调同步实现,兼容既有适配器。</summary>
    Task<string?> GetVerifiedInstanceIdAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(GetVerifiedInstanceId());
}

/// <summary>解析后的新客户端设备身份信封。只保存来源和哈希,不保存原始硬件标识。</summary>
public sealed class DeviceIdentityCandidates
{
    private readonly Dictionary<int, string> _hashes;

    internal DeviceIdentityCandidates(Dictionary<int, string> hashes)
    {
        _hashes = hashes;
        var sources = new List<int>(hashes.Keys);
        sources.Sort();
        Sources = sources;
    }

    /// <summary>客户端本次实际提供的来源(升序)。</summary>
    public IReadOnlyList<int> Sources { get; }

    /// <summary>取某个来源的哈希;客户端没提供该来源时返回 false。</summary>
    public bool TryGetHash(int source, out string hash)
        => _hashes.TryGetValue(source, out hash!);

    /// <summary>本次提供的来源位掩码。</summary>
    public int SourceMask
    {
        get
        {
            var mask = 0;
            foreach (var source in Sources) mask |= DeviceIdentity.SourceBit(source);
            return mask;
        }
    }
}

/// <summary>
/// 带版本和来源的设备身份。
/// <para>来源优先级:1 主板序列号(沿用旧 MachineCode.Value)、2 已验证的云实例 ID、
/// 3 SMBIOS/系统 UUID、4 操作系统安装 ID、5 应用持久随机 ID。</para>
/// <para>登录/注册的旧 machine 字段保持原样;新候选只追加在包尾的 zxdi=1;... 信封里。
/// 来源 2~5 只发送域分离哈希,服务端按可信来源配置选优先级最高的可用项。</para>
/// </summary>
public static class DeviceIdentity
{
    /// <summary>新身份信封的版本。</summary>
    public const int ProtocolVersion = 1;

    /// <summary>包尾新字段的固定前缀。旧服务端会把它当作多余尾字段忽略。</summary>
    public const string EnvelopePrefix = "zxdi=";

    /// <summary>来源 1 的原始值哈希沿用旧算法;来源 2~5 的哈希输入前缀。</summary>
    public const string HashDomainPrefix = "ZincXManager.DeviceIdentity/v1/";

    /// <summary>默认只信任本地强标识来源 1、2、3。</summary>
    public const int DefaultTrustedSourcesMask = (1 << 0) | (1 << 1) | (1 << 2);

    private static readonly object EnvelopeLock = new();
    private static string? _cachedLoginEnvelope;

    /// <summary>来源对应的位(1→bit0 … 5→bit4)。</summary>
    public static int SourceBit(int source)
        => source is >= 1 and <= 5 ? 1 << (source - 1) : throw new ArgumentOutOfRangeException(nameof(source));

    /// <summary>给人看的来源名;只用于日志和配置说明。</summary>
    public static string SourceDisplayName(int source) => source switch
    {
        1 => "主板序列号",
        2 => "已验证的云实例ID",
        3 => "系统UUID",
        4 => "操作系统安装ID",
        5 => "应用持久随机ID",
        _ => "未知来源"
    };

    /// <summary>解析服务端可信来源配置,例如 1,2,3;none 表示一个都不信任。重复项按一个算,空白忽略。</summary>
    public static bool TryParseTrustedSources(string? value, out int mask)
    {
        mask = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Equals("none", StringComparison.OrdinalIgnoreCase)) return true;

        foreach (var raw in text.Split(','))
        {
            var part = raw.Trim();
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var source)) return false;
            if (source is < 1 or > 5 || part != source.ToString(CultureInfo.InvariantCulture)) return false;
            mask |= SourceBit(source);
        }

        return mask != 0;
    }

    /// <summary>把可信来源位掩码转成稳定的配置文本(空集合写 none)。</summary>
    public static string FormatTrustedSources(int mask)
    {
        if ((mask & ~31) != 0) throw new ArgumentOutOfRangeException(nameof(mask));
        if (mask == 0) return "none";
        var parts = new List<string>(5);
        for (var source = 1; source <= 5; source++)
            if ((mask & SourceBit(source)) != 0) parts.Add(source.ToString(CultureInfo.InvariantCulture));
        return string.Join(",", parts);
    }

    /// <summary>新信封是否由本协议字段承载(只看最后一个字段)。</summary>
    public static bool IsEnvelopeField(string? field)
        => field is not null && field.StartsWith(EnvelopePrefix, StringComparison.Ordinal);

    /// <summary>
    /// 解析 zxdi=1;1:hash;3:hash 形式。版本未知、来源越界/重复、哈希不是 64 位小写十六进制、空项,一律判坏。
    /// 版本正确且没有候选条目是合法的空信封(表示本机没有可用来源)。
    /// </summary>
    public static bool TryParseEnvelope(string? field, out DeviceIdentityCandidates? candidates, out string error)
    {
        candidates = null;
        error = string.Empty;
        if (field is null || !field.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            error = "缺少设备身份信封";
            return false;
        }

        var body = field[EnvelopePrefix.Length..];
        var semicolon = body.IndexOf(';');
        if (semicolon < 0)
        {
            error = "设备身份信封缺少版本分隔符";
            return false;
        }

        if (body[..semicolon] != ProtocolVersion.ToString(CultureInfo.InvariantCulture))
        {
            error = "不支持的设备身份版本";
            return false;
        }

        var hashes = new Dictionary<int, string>(5);
        var rest = body[(semicolon + 1)..];
        if (rest.Length > 0)
        {
            foreach (var entry in rest.Split(';'))
            {
                var colon = entry.IndexOf(':');
                if (colon <= 0 || colon == entry.Length - 1)
                {
                    error = "设备身份候选项格式错误";
                    return false;
                }

                var sourceText = entry[..colon];
                if (!int.TryParse(sourceText, NumberStyles.None, CultureInfo.InvariantCulture, out var source)
                    || source is < 1 or > 5
                    || sourceText != source.ToString(CultureInfo.InvariantCulture))
                {
                    error = "设备身份来源超出 1~5";
                    return false;
                }

                if (hashes.ContainsKey(source))
                {
                    error = "设备身份来源重复";
                    return false;
                }

                var hash = entry[(colon + 1)..];
                if (!IsLowerHexHash(hash))
                {
                    error = "设备身份哈希格式错误";
                    return false;
                }

                hashes.Add(source, hash);
            }
        }

        candidates = new DeviceIdentityCandidates(hashes);
        return true;
    }

    /// <summary>把候选集合编码成稳定信封(来源升序);哈希非法或来源重复会抛内部参数异常。</summary>
    public static string BuildEnvelope(IEnumerable<DeviceIdentityCandidate> candidates)
    {
        var bySource = new SortedDictionary<int, string>();
        foreach (var candidate in candidates)
        {
            if (candidate.Source is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(candidates));
            if (!IsLowerHexHash(candidate.Hash)) throw new ArgumentException("设备身份哈希必须是 64 位小写十六进制", nameof(candidates));
            if (!bySource.TryAdd(candidate.Source, candidate.Hash)) throw new ArgumentException("设备身份来源重复", nameof(candidates));
        }

        var entries = new List<string>(bySource.Count);
        foreach (var (source, hash) in bySource) entries.Add(source + ":" + hash);
        return EnvelopePrefix + ProtocolVersion + ";" + string.Join(";", entries);
    }

    /// <summary>
    /// 按可信名单从候选里选来源号最小的可用项。返回真正用于本服账号/封禁/名额的 machine token。
    /// 无新信封的旧客户端只有来源 1,且只接受旧客户端真实输出格式(64 位小写十六进制哈希);
    /// 格式无效的旧字符串不当作来源 1 token,来源 1 不受信任时返回 null,绝不回退使用旧字段。
    /// 来源 1 token 保持旧哈希原样;来源 2~5 带 zxid:v1:来源:哈希,不同来源不会混为同一个身份。
    /// </summary>
    public static string? SelectMachineToken(DeviceIdentityCandidates? candidates, string? legacyMachine, int trustMask)
        => SelectMachineToken(candidates, legacyMachine, trustMask, out _);

    /// <summary>同上,并通过 <paramref name="selectedSource"/> 返回选中的来源号(0 = 没有选中)。</summary>
    public static string? SelectMachineToken(DeviceIdentityCandidates? candidates, string? legacyMachine, int trustMask, out int selectedSource)
    {
        selectedSource = 0;
        if (candidates is null)
        {
            var legacy = legacyMachine?.Trim() ?? "";
            if (legacy.Length == 0 || (trustMask & SourceBit(1)) == 0) return null;
            if (!IsLowerHexHash(legacy)) return null;
            selectedSource = 1;
            return legacy;
        }

        for (var source = 1; source <= 5; source++)
        {
            if ((trustMask & SourceBit(source)) == 0) continue;
            if (candidates.TryGetHash(source, out var hash))
            {
                selectedSource = source;
                return FormatMachineToken(source, hash);
            }
        }

        return null;
    }

    /// <summary>旧客户端机器码格式:trim 后是 64 位小写十六进制哈希(MachineCode.ValueForLogin 的输出)。</summary>
    public static bool IsLegacyMachineCode(string? value) => IsLowerHexHash(value?.Trim());

    /// <summary>把选中的来源格式化成落盘 token;来源 1 沿用旧的纯 64 位哈希。</summary>
    public static string FormatMachineToken(int source, string hash)
    {
        if (source == 1) return hash;
        if (source is < 2 or > 5) throw new ArgumentOutOfRangeException(nameof(source));
        return "zxid:v1:" + source.ToString(CultureInfo.InvariantCulture) + ":" + hash;
    }

    /// <summary>
    /// 收集本机可用身份来源。不会抛异常:单个来源失败只跳过它。
    /// <paramref name="cloudProvider"/> 只有调用方传入已验证适配器时才提供来源 2。
    /// <paramref name="localAppDataRoot"/> 只给测试注入临时目录;客户端传 null 使用本机 LocalApplicationData。
    /// </summary>
    public static List<DeviceIdentityCandidate> CollectCandidates(IVerifiedCloudInstanceIdProvider? cloudProvider = null, string? localAppDataRoot = null)
    {
        var result = new List<DeviceIdentityCandidate>(5);

        try
        {
            if (MachineCode.HasSerial) result.Add(new DeviceIdentityCandidate(1, MachineCode.Value));
        }
        catch (Exception ex) { LogUnavailable(1, ex.Message); }

        if (cloudProvider is not null)
        {
            try
            {
                var instanceId = cloudProvider.GetVerifiedInstanceId()?.Trim();
                if (!string.IsNullOrEmpty(instanceId))
                    result.Add(new DeviceIdentityCandidate(2, HashDomainSeparated(2, instanceId)));
            }
            catch (Exception ex) { LogUnavailable(2, ex.Message); }
        }

        try
        {
            var uuid = ReadSystemUuid();
            if (uuid is not null) result.Add(new DeviceIdentityCandidate(3, HashDomainSeparated(3, uuid)));
        }
        catch (Exception ex) { LogUnavailable(3, ex.Message); }

        try
        {
            var installId = ReadOsInstallId();
            if (installId is not null) result.Add(new DeviceIdentityCandidate(4, HashDomainSeparated(4, installId)));
        }
        catch (Exception ex) { LogUnavailable(4, ex.Message); }

        try
        {
            var root = localAppDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var randomId = LoadOrCreatePersistentId(root);
            if (randomId is not null) result.Add(new DeviceIdentityCandidate(5, HashDomainSeparated(5, randomId)));
        }
        catch (Exception ex) { LogUnavailable(5, ex.Message); }

        return result;
    }

    /// <summary>本机登录/注册共用的包尾字段;首次收集后固定,一次进程里不会换身份。会阻塞(最多约 1.6 秒云探测),禁止在 UI 线程调用。</summary>
    public static string GetLoginEnvelope()
    {
        var cached = Volatile.Read(ref _cachedLoginEnvelope);
        if (cached is not null) return cached;
        lock (EnvelopeLock)
        {
            _cachedLoginEnvelope ??= BuildLoginEnvelope(CloudInstanceIdProvider.Shared);
            return _cachedLoginEnvelope;
        }
    }

    /// <summary>在后台线程构建登录信封;硬件读取与云探测可能阻塞,UI 线程用这个。结果仍走进程内缓存。</summary>
    public static Task<string> GetLoginEnvelopeAsync(CancellationToken cancellationToken = default)
        => Task.Run(GetLoginEnvelope, cancellationToken);

    /// <summary>清空进程内登录信封缓存,仅供测试验证冷缓存的异步入口。</summary>
    internal static void ResetLoginEnvelopeForTests()
    {
        lock (EnvelopeLock)
        {
            _cachedLoginEnvelope = null;
        }
    }

    /// <summary>按指定云实例来源构建登录信封(不缓存)。测试和诊断可注入假 provider;传 null 表示不采集来源 2。</summary>
    public static string BuildLoginEnvelope(IVerifiedCloudInstanceIdProvider? cloudProvider = null)
        => BuildEnvelope(CollectCandidates(cloudProvider));

    /// <summary>在旧登录/注册负载末尾追加新信封;原有字段(包括旧 machine)一个不动。会阻塞,禁止在 UI 线程调用。</summary>
    public static string AppendToPayload(string legacyPayload)
        => legacyPayload + "|" + GetLoginEnvelope();

    /// <summary>异步在旧负载末尾追加新信封;硬件读取与云探测放到后台线程,UI 线程用这个。</summary>
    public static async Task<string> AppendToPayloadAsync(string legacyPayload, CancellationToken cancellationToken = default)
        => legacyPayload + "|" + await GetLoginEnvelopeAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 转发给 ZXMOS 前剥掉包尾新信封,恢复旧客户端的原始字段布局。
    /// 没有信封时原样返回;只认最后一个 | 后以 zxdi= 开头的字段,不碰其他内容。
    /// </summary>
    public static byte[] StripEnvelopeFromPayload(byte[] payload)
    {
        var pipe = Array.LastIndexOf(payload, (byte)'|');
        if (pipe < 0 || pipe + 1 >= payload.Length) return payload;
        var suffix = payload.AsSpan(pipe + 1);
        if (suffix.Length < EnvelopePrefix.Length || !suffix.StartsWith(Encoding.ASCII.GetBytes(EnvelopePrefix))) return payload;
        return payload[..pipe];
    }

    private static bool IsLowerHexHash(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (var ch in value)
            if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return false;
        return true;
    }

    private static string HashDomainSeparated(int source, string normalizedValue)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(HashDomainPrefix + source.ToString(CultureInfo.InvariantCulture) + "/" + normalizedValue))).ToLowerInvariant();

    private static void LogUnavailable(int source, string message)
        => Logger.Log(LogLevel.Warning, $"[DeviceIdentity] 来源 {source}({SourceDisplayName(source)}) 不可用: {message}");

    // ── 来源 3:系统 UUID ──────────────────────────────────────────────

    private static string? ReadSystemUuid()
    {
        if (OperatingSystem.IsWindows()) return ReadWindowsSystemUuid();
        if (OperatingSystem.IsLinux()) return NormalizeUuid(ReadFirstLine("/sys/class/dmi/id/product_uuid"));
        if (OperatingSystem.IsMacOS()) return NormalizeUuid(ReadMacIoregValue("IOPlatformUUID"));
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadWindowsSystemUuid()
    {
        var table = MachineCode.ReadSmbiosTable();
        if (table is null) return null;
        var index = 0;
        while (index + 4 <= table.Length)
        {
            var type = table[index];
            var length = table[index + 1];
            if (type == 127) return null;
            if (length < 4 || index + length > table.Length) return null;
            if (type == 1)
            {
                // Type 1 固定区:UUID 在 0x08,16 字节;旧版 SMBIOS 的短结构没有这一字段。
                if (length < 0x18) return null;
                var raw = table.AsSpan(index + 8, 16);
                if (raw.IndexOfAnyExcept((byte)0) < 0 || raw.IndexOfAnyExcept((byte)0xFF) < 0) return null;
                var guid = new Guid(raw);   // SMBIOS 的 16 字节是混合端序,Guid 构造器正好按同一规则解释
                var text = guid.ToString("D");
                return text == "03000200-0400-0500-0006-000700080009" ? null : text;
            }

            var next = MachineCode.SkipSmbiosStructure(table, index + length);
            if (next < 0) return null;
            index = next;
        }

        return null;
    }

    private static string? NormalizeUuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Guid.TryParse(raw.Trim(), out var guid) || guid == Guid.Empty) return null;
        var text = guid.ToString("D");
        return text == "ffffffff-ffff-ffff-ffff-ffffffffffff" || text == "03000200-0400-0500-0006-000700080009" ? null : text;
    }

    private static string? ReadFirstLine(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? ReadMacIoregValue(string key)
    {
        var output = MachineCode.ReadMacPlatformExpertOutput();
        if (string.IsNullOrEmpty(output)) return null;
        var marker = "\"" + key + "\"";
        var at = output.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        var equal = output.IndexOf('=', at + marker.Length);
        if (equal < 0) return null;
        var open = output.IndexOf('"', equal + 1);
        if (open < 0) return null;
        var close = output.IndexOf('"', open + 1);
        if (close < 0) return null;
        var value = output[(open + 1)..close].Trim();
        return value.Length == 0 ? null : value;
    }

    // ── 来源 4:操作系统安装 ID ────────────────────────────────────────

    private static string? ReadOsInstallId()
    {
        if (OperatingSystem.IsWindows()) return NormalizeUuid(ReadWindowsMachineGuid());
        if (OperatingSystem.IsLinux())
        {
            var id = ReadFirstLine("/etc/machine-id") ?? ReadFirstLine("/var/lib/dbus/machine-id");
            if (id is null) return null;
            id = id.ToLowerInvariant();
            if (id.Length != 32) return null;
            foreach (var ch in id)
                if (!((ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'))) return null;
            return id;
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadWindowsMachineGuid()
        => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null) as string;

    // ── 来源 5:应用持久随机 ID ────────────────────────────────────────

    /// <summary>读 LocalApplicationData/ZincXManager/device.id;缺失或损坏时生成新 GUID 并落盘。只返回规范 UUID 文本。</summary>
    private static string? LoadOrCreatePersistentId(string? localAppDataRoot)
    {
        if (string.IsNullOrWhiteSpace(localAppDataRoot)) return null;
        var dir = Path.Combine(localAppDataRoot, "ZincXManager");
        var path = Path.Combine(dir, "device.id");
        try
        {
            Directory.CreateDirectory(dir);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var buffer = new byte[65];
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (read is > 0 and <= 64 && Guid.TryParse(Encoding.ASCII.GetString(buffer, 0, read).Trim(), out var existing))
                        return existing.ToString("D");

                    var created = Guid.NewGuid();
                    var bytes = Encoding.ASCII.GetBytes(created.ToString("D"));
                    stream.Position = 0;
                    stream.SetLength(0);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                    return created.ToString("D");
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(50);   //另一个进程正持有文件;短暂重试后再读它写好的 ID
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException or ArgumentException)
        {
            Logger.Log(LogLevel.Warning, "[DeviceIdentity] 无法读写应用持久随机 ID: " + ex.Message);
        }

        return null;
    }
}
