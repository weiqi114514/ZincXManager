using System.Text;  // UTF8Encoding
using ZincXManagerShared.Logging;  // Logger、LogLevel

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>黑名单修改结果。</summary>
public enum NetConnectStatus
{
    /// <summary>已新增记录。</summary>
    Added,
    /// <summary>地址已在黑名单中。</summary>
    AlreadyExists,
    /// <summary>已删除记录。</summary>
    Removed,
    /// <summary>黑名单中没有此地址。</summary>
    NotFound,
    /// <summary>输入不是合法 IP。</summary>
    InvalidAddress,
    /// <summary>黑名单未能写入磁盘。</summary>
    PersistFailed,
}

/// <summary>返回黑名单状态和规范地址；输入无效时返回校验提示。</summary>
/// <param name="Status">修改状态。</param>
/// <param name="Address">规范地址；无效输入为空。</param>
/// <param name="Error">校验提示；没有提示为空。</param>
public readonly record struct NetConnectResult(NetConnectStatus Status, string Address, string Error = "");

/// <summary>按添加顺序存储黑名单，并原子更新文件。</summary>
public sealed class NetConnectStore
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object _sync = new();
    private readonly string _path;
    private List<string> _entries = [];

    /// <summary>读取黑名单；相对路径以当前工作目录为基准。</summary>
    public NetConnectStore(string path = "NetConnect.dat")
    {
        _path = Path.GetFullPath(path);
        Load();
    }

    /// <summary>返回当前黑名单的只读副本。</summary>
    public IReadOnlyList<string> Snapshot()
    {
        lock (_sync) return Array.AsReadOnly(_entries.ToArray());
    }

    /// <summary>持久化新增地址；写失败时保留原黑名单。</summary>
    public NetConnectResult AddManual(string input) => Change(input, remove: false, keepOnFailure: false);

    /// <summary>持久化删除地址；写失败时保留原黑名单。</summary>
    public NetConnectResult RemoveManual(string input) => Change(input, remove: true, keepOnFailure: false);

    /// <summary>新增自动封禁地址；写失败时仍保留内存记录。</summary>
    public NetConnectResult AddAutomatic(string input) => Change(input, remove: false, keepOnFailure: true);

    private void Load()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var lineNumber = 0;
            foreach (var raw in File.ReadLines(_path, Utf8))
            {
                lineNumber++;
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (!IpAddressUtil.TryNormalizeText(line, out var canonical, out _))
                {
                    Logger.Log(LogLevel.Warning, $"[网络] 黑名单第 {lineNumber} 行 IP 无效，已跳过。");
                    continue;
                }
                if (seen.Add(canonical)) _entries.Add(canonical);
            }
        }
        catch (FileNotFoundException)
        {
            // 首次封禁前没有黑名单文件，按空名单处理。
        }
        catch (DirectoryNotFoundException)
        {
            // 黑名单目录还未创建，按空名单处理。
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Log(LogLevel.Error, $"[网络] 读取黑名单失败：{ex.Message}");
        }
    }

    private NetConnectResult Change(string input, bool remove, bool keepOnFailure)
    {
        if (!IpAddressUtil.TryNormalizeText(input, out var address, out var error))
            return new(NetConnectStatus.InvalidAddress, address, error);

        lock (_sync)
        {
            var index = _entries.IndexOf(address);
            if (remove && index < 0) return new(NetConnectStatus.NotFound, address);
            if (!remove && index >= 0) return new(NetConnectStatus.AlreadyExists, address);

            var next = new List<string>(_entries);
            if (remove) next.RemoveAt(index);
            else next.Add(address);

            var saved = Persist(next);
            if (saved || keepOnFailure) _entries = next;
            return new(saved
                ? (remove ? NetConnectStatus.Removed : NetConnectStatus.Added)
                : NetConnectStatus.PersistFailed, address);
        }
    }

    private bool Persist(List<string> entries)
    {
        var directory = Path.GetDirectoryName(_path)!;
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_path)}.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new StreamWriter(stream, Utf8) { NewLine = "\n" };
                foreach (var address in entries) writer.WriteLine(address);
            }
            File.Move(temporaryPath, _path, overwrite: true);
            created = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Logger.Log(LogLevel.Error, $"[网络] 写入黑名单失败：{ex.Message}");
            return false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Logger.Log(LogLevel.Warning, $"[网络] 清理黑名单临时文件失败：{ex.Message}");
                }
            }
        }
    }
}
