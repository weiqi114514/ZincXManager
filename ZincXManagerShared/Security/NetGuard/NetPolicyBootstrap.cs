using System.Text;  // StreamReader 的 UTF-8 编码
using ZincXManagerShared.Config;  // ZxmConfigSyntax

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>连接地区配置的读取结果。</summary>
/// <param name="IsValid">是否读到唯一且合法的地区名单。</param>
/// <param name="Areas">规范化后的地区名单；配置无效时为空。</param>
/// <param name="Error">配置无效的原因；配置有效时为空。</param>
/// <param name="RawValue">第一个匹配键的值，已去除元数据；没有匹配键时为空。</param>
public sealed record NetAreaConfig(bool IsValid, IReadOnlyList<string> Areas, string Error, string RawValue);

/// <summary>为接入服务读取同一份连接地区配置。</summary>
public static class NetPolicyBootstrap
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>只读解析 net 分组；配置缺失或无效时返回空地区名单。</summary>
    public static NetAreaConfig Load(string configPath = "config.ini")
    {
        var inNetGroup = false;
        var hasNetGroup = false;
        string? rawValue = null;
        try
        {
            // ZXMS 会保持配置文件打开；只读句柄也要允许对方保留写权限。
            using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var lines = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
            var firstLine = true;
            while (lines.ReadLine() is { } raw)
            {
                if (firstLine)
                {
                    raw = raw.TrimStart('\uFEFF');
                    firstLine = false;
                }
                var line = raw.TrimStart();
                if (line.Length == 0 || line[0] is '#' or ';') continue;
                if (line[0] == '[')
                {
                    var end = line.LastIndexOf(']');
                    inNetGroup = end > 1 && line.AsSpan(1, end - 1).Trim().Equals("net", StringComparison.OrdinalIgnoreCase);
                    hasNetGroup |= inNetGroup;
                    continue;
                }
                if (!inNetGroup) continue;

                // 键值行与 ZFile 一样以首个等号切分，元数据由共用语法解析。
                var separator = line.IndexOf('=');
                if (separator < 1 || !line.AsSpan(0, separator).Trim().Equals("netconnectarea", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (rawValue is not null)
                    return Invalid("netconnectarea 重复，只保留一条。", rawValue);
                rawValue = ZxmConfigSyntax.ValueOf(line[(separator + 1)..]);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Invalid("配置文件缺失，补齐配置后重试。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Invalid("无法读取配置，检查文件权限和 UTF-8 编码。", rawValue);
        }

        if (!hasNetGroup) return Invalid("配置缺少 [net] 分组，补齐后重试。");
        if (rawValue is null) return Invalid("[net] 缺少 netconnectarea，补齐后重试。");
        if (!AreaList.TryParse(rawValue, out var areas, out var error))
            return Invalid($"{error}原值：{FormatRawValue(rawValue)}。", rawValue);
        return new(true, areas, "", rawValue);
    }

    /// <summary>读取地区名单；需要错误原因时改用 <see cref="Load"/>。</summary>
    public static IReadOnlyList<string> ReadAreas(string configPath = "config.ini") => Load(configPath).Areas;

    private static NetAreaConfig Invalid(string error, string? rawValue = null)
        => new(false, Array.Empty<string>(), error, rawValue ?? "");

    private static string FormatRawValue(string rawValue)
    {
        const int previewLength = 10;
        var preview = string.Concat(rawValue.Take(previewLength).Select(character => char.IsControl(character) ? '�' : character));
        return $"「{preview}{(rawValue.Length > previewLength ? "…" : "")}」";
    }
}
