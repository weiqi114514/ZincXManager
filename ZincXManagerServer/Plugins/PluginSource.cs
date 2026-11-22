using System; // 提供 StringComparison、Array
using System.Collections.Generic; // 提供 Dictionary、List
using System.IO; // 提供 File、MemoryStream、Path、InvalidDataException
using System.IO.Compression; // 提供 ZipArchive、ZipArchiveEntry
using System.Text; // 提供 Encoding
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel

namespace ZincXManagerServer.Plugins;

/// <summary>包的物理来源形态。</summary>
internal enum PluginSourceKind
{
    /// <summary>zip 包。</summary>
    Zip,

    /// <summary>解包后的目录。</summary>
    Directory
}

/// <summary>
/// 插件包的唯一来源抽象：zip 与目录两种形态，打开时一次性读进内存，之后不持有句柄。
/// 只回答「包里有哪些 .cs/.json、某路径的字节是什么」；不判断清单语义、不建图。
/// </summary>
internal sealed class PluginSource
{
    /// <summary>条目上限（只数 .cs 与 .json）。</summary>
    internal const int MaxEntries = 64;

    /// <summary>单文件字节上限。</summary>
    internal const int MaxFileBytes = 256 * 1024;

    /// <summary>包内总字节上限。</summary>
    internal const int MaxTotalBytes = 2 * 1024 * 1024;

    /// <summary>相对路径最大深度（以 / 分隔的段数）。</summary>
    internal const int MaxPathDepth = 3;

    private readonly Dictionary<string, byte[]> _files; // 归一化路径 → 内容，全内存
    private readonly List<string> _names; // 按包内顺序的路径，供上层枚举
    private readonly List<string> _limitViolations; // 容量类违规，延迟模式下留给门 6
    private readonly HashSet<string> _seen; // 包内出现过的全部名字（含链接、超限丢弃、被忽略的扩展名），只回答存在性
    private readonly List<string> _blockedDirectories; // 被整枝跳过的链接目录（包内相对路径，带结尾 /）
    private int _dropped; // 撞内存硬顶被丢弃的条目数

    private PluginSource(PluginSourceKind kind, string location)
    {
        Kind = kind;
        Location = location;
        _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        _names = new List<string>();
        _limitViolations = new List<string>();
        _seen = new HashSet<string>(StringComparer.Ordinal);
        _blockedDirectories = new List<string>();
    }

    /// <summary>来源形态。</summary>
    internal PluginSourceKind Kind { get; }

    /// <summary>zip 文件路径或目录路径，只用于日志与展示。</summary>
    internal string Location { get; }

    /// <summary>全部 .cs / .json 条目路径，按包内出现顺序。</summary>
    internal IReadOnlyList<string> Entries => _names;

    /// <summary>
    /// 容量类违规（条目数 / 单文件 / 总量）：延迟模式下打开不失败、只记在这里，由门 6 判。
    /// 路径越界、坏 zip 这类安全类违规永远当场失败，不进这个列表。
    /// </summary>
    internal IReadOnlyList<string> LimitViolations => _limitViolations;

    /// <summary>被整枝跳过的链接目录（包内相对路径，带结尾 /）；门 7 据此区分「链接」与「不在包里」。</summary>
    internal IReadOnlyList<string> BlockedDirectories => _blockedDirectories;

    /// <summary>打开 zip 包；成功后不再持有文件句柄，调用方可以立刻改名或删除。</summary>
    /// <param name="zipPath">zip 路径。</param>
    /// <param name="errorCode">失败时的错误码；成功时为空串。</param>
    /// <param name="detail">失败时的说明；成功时为空串。</param>
    /// <param name="deferLimits">true 时容量违规只记录不失败，留给门 6 按门序判。</param>
    internal static PluginSource? OpenZip(string zipPath, out string errorCode, out string detail, bool deferLimits = false)
    {
        errorCode = PluginErrors.PackageBroken;
        detail = string.Empty;
        var source = new PluginSource(PluginSourceKind.Zip, zipPath);
        try
        {
            // 按需读：只为条目开流，逐个读进内存；读完立刻关归档，不留句柄也不把整个 zip 读进来
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                if (!source.LoadZipEntries(archive.Entries, deferLimits, out errorCode, out detail)) return null;
            }

            errorCode = string.Empty; // 成功路径不许留下 E105 之类的残留码
            detail = string.Empty;
            source.ReportDropped();
            return source;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is OutOfMemoryException)
        {
            errorCode = PluginErrors.PackageBroken; // 解压失败 / 内存不够都按包损坏（E101）收住，不许穿透
            detail = "读不到或解不开 zip：" + ex.Message;
            return null;
        }
    }

    /// <summary>打开目录形态的包；所有文件在打开时读进内存，之后不持有句柄。</summary>
    /// <param name="directory">目录路径。</param>
    /// <param name="errorCode">失败时的错误码；成功时为空串。</param>
    /// <param name="detail">失败时的说明；成功时为空串。</param>
    /// <param name="deferLimits">true 时容量违规只记录不失败，留给门 6 按门序判。</param>
    internal static PluginSource? OpenDirectory(string directory, out string errorCode, out string detail, bool deferLimits = false)
    {
        errorCode = PluginErrors.PackageBroken;
        detail = string.Empty;
        if (!Directory.Exists(directory))
        {
            detail = "目录不存在：" + directory;
            return null;
        }

        var source = new PluginSource(PluginSourceKind.Directory, Path.GetFullPath(directory));
        var files = new List<string>(); // 递归收集到的文件绝对路径
        try
        {
            source.Walk(new DirectoryInfo(source.Location), string.Empty, files);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            errorCode = PluginErrors.PackageBroken;
            detail = "枚举目录失败：" + ex.Message;
            return null;
        }

        files.Sort(StringComparer.Ordinal); // 目录枚举无序，按绝对路径定序
        int total = 0; // 已收条目总字节
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(source.Location, file).Replace('\\', '/');
            source.NoteSeen(relative); // 存在性先记下，门 7 要区分「没有」与「链接 / 超限 / 不支持的扩展名」
            if (!IsConsidered(relative)) continue;
            try
            {
                // 联接点能把包外文件塞进来，枚举阶段直接跳过
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                if (new FileInfo(file).Length > MaxFileBytes)
                {
                    // 先量后读：超限文件一个字节都不读进内存
                    string oversized = $"{relative} 超过 {MaxFileBytes / 1024} KB";
                    if (!deferLimits)
                    {
                        errorCode = PluginErrors.PackageUnsafe;
                        detail = oversized;
                        return null;
                    }

                    source.NoteLimit(oversized);
                    continue;
                }

                if (!source.Accept(relative, File.ReadAllBytes(file), ref total, deferLimits, out errorCode, out detail)) return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                detail = $"读不到 {relative}：{ex.Message}";
                return null;
            }
        }

        errorCode = string.Empty; // 成功路径不许留下 E105 之类的残留码
        detail = string.Empty;
        source.ReportDropped();
        return source;
    }

    /// <summary>递归收集文件；遇到联接点 / 符号链接目录整枝跳过，并把目录名记下来供门 7 说明原因。</summary>
    private void Walk(DirectoryInfo directory, string relative, List<string> files)
    {
        foreach (FileInfo file in directory.GetFiles()) files.Add(file.FullName);
        foreach (DirectoryInfo child in directory.GetDirectories())
        {
            string childRelative = relative.Length == 0 ? child.Name + "/" : relative + child.Name + "/";
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                _blockedDirectories.Add(childRelative); // 包外内容不许借联接点混进来
                continue;
            }

            Walk(child, childRelative, files);
        }
    }

    /// <summary>包里到底有没有这个条目（含 .dll 之类被忽略的扩展名）：真收录进内容的才为真，链接与超限丢弃的不算。</summary>
    internal bool Present(string relativePath)
    {
        return TryNormalizePath(relativePath, out string normalized, out _) && _files.ContainsKey(normalized);
    }

    /// <summary>包里出现过这个名字：链接、超限丢弃、被忽略的扩展名都算出现过，但不一定有内容。</summary>
    internal bool Seen(string relativePath)
    {
        return TryNormalizePath(relativePath, out string normalized, out _) && _seen.Contains(normalized);
    }

    /// <summary>按清单里的相对路径取字节；路径非法或不存在返回 null。</summary>
    internal byte[]? ReadBytes(string relativePath)
    {
        return TryNormalizePath(relativePath, out string normalized, out _) && _files.TryGetValue(normalized, out byte[]? bytes)
            ? bytes
            : null;
    }

    /// <summary>按清单里的相对路径取 UTF-8 文本（去过 BOM）；不存在返回 null。</summary>
    internal string? ReadText(string relativePath)
    {
        byte[]? bytes = ReadBytes(relativePath);
        if (bytes is null) return null;
        string text = Encoding.UTF8.GetString(bytes);
        return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
    }

    /// <summary>定位清单：根上的 plugin.json，或恰好一层包装目录里的同名文件。</summary>
    internal bool TryFindManifest(out string manifestPath, out string detail)
    {
        manifestPath = string.Empty;
        detail = string.Empty;
        if (_files.ContainsKey("plugin.json"))
        {
            manifestPath = "plugin.json";
            return true;
        }

        List<string> nested = new(); // 一层包装目录里的候选清单
        foreach (string path in _names)
        {
            string[] segments = path.Split('/');
            if (segments[^1] != "plugin.json") continue;
            if (segments.Length > 2)
            {
                detail = $"plugin.json 嵌在 {segments.Length - 1} 层目录里，只允许一层包装：{path}";
                return false;
            }

            nested.Add(path);
        }

        if (nested.Count == 1)
        {
            manifestPath = nested[0];
            return true;
        }

        if (nested.Count == 0)
        {
            detail = "包里没有 plugin.json";
            return false;
        }

        nested.Sort(StringComparer.Ordinal);
        detail = "包里有多份 plugin.json，无法确定入口：" + string.Join("、", nested);
        return false;
    }

    /// <summary>清单所在目录（包内相对路径，根目录为空串）。</summary>
    internal static string DirectoryOf(string manifestPath)
    {
        int slash = manifestPath.LastIndexOf('/');
        return slash < 0 ? string.Empty : manifestPath[..(slash + 1)];
    }

    /// <summary>把清单里的相对路径拼到清单目录下。</summary>
    internal static string Resolve(string manifestDirectory, string relativePath)
    {
        return manifestDirectory.Length == 0 ? relativePath : manifestDirectory + relativePath;
    }

    private bool LoadZipEntries(IReadOnlyList<ZipArchiveEntry> zipEntries, bool deferLimits, out string errorCode, out string detail)
    {
        errorCode = PluginErrors.PackageBroken;
        detail = string.Empty;
        int total = 0; // 已收条目总字节
        foreach (ZipArchiveEntry entry in zipEntries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0 || name.EndsWith('/')) continue;
            NoteSeen(name); // 存在性先记下，门 7 要区分「没有」与「链接 / 超限 / 不支持的扩展名」
            if (!IsConsidered(name)) continue;
            byte[] bytes;
            try
            {
                bytes = ReadEntry(entry, out bool tooLarge);
                if (tooLarge)
                {
                    if (!deferLimits)
                    {
                        errorCode = PluginErrors.PackageUnsafe;
                        detail = $"{name} 超过 {MaxFileBytes / 1024} KB";
                        return false;
                    }

                    NoteLimit($"{name} 超过 {MaxFileBytes / 1024} KB"); // 超限内容不留在内存，只记账
                    continue;
                }
            }
            catch (InvalidDataException ex)
            {
                errorCode = PluginErrors.PackageBroken; // 解压失败属包损坏
                detail = $"{name} 解压失败：{ex.Message}";
                return false;
            }

            if (!Accept(name, bytes, ref total, deferLimits, out errorCode, out detail)) return false;
        }

        return true;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, out bool tooLarge)
    {
        tooLarge = entry.Length > MaxFileBytes;
        if (tooLarge) return Array.Empty<byte>();
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream(entry.Length > 0 ? (int)entry.Length : 0);
        byte[] chunk = new byte[81920]; // 80 KB：够大又不至于压在 LOH
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            tooLarge = buffer.Length + read > MaxFileBytes; // 声明大小可能撒谎，边读边卡
            if (tooLarge) return Array.Empty<byte>();
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private bool Accept(string path, byte[] bytes, ref int total, bool deferLimits, out string errorCode, out string detail)
    {
        errorCode = string.Empty;
        detail = string.Empty;
        if (!TryNormalizePath(path, out string normalized, out string problem))
        {
            errorCode = PluginErrors.PackageUnsafe;
            detail = $"{path}：{problem}";
            return false;
        }

        if (_files.ContainsKey(normalized))
        {
            errorCode = PluginErrors.ManifestInvalid;
            detail = $"包内重复条目：{normalized}";
            return false;
        }

        string limit = LimitOf(normalized, bytes.Length, total);
        if (limit.Length != 0)
        {
            if (!deferLimits)
            {
                errorCode = PluginErrors.PackageUnsafe;
                detail = limit;
                return false;
            }

            NoteLimit(limit);
            if (_names.Count >= MaxEntries * 2 || total >= MaxTotalBytes * 2)
            {
                _dropped++; // 延迟模式也留内存硬顶
                return true;
            }
        }

        total += bytes.Length;
        _files[normalized] = bytes;
        _names.Add(normalized);
        return true;
    }

    /// <summary>容量三项检查，返回空串表示没越界；文案与门 6 完全一致。</summary>
    private string LimitOf(string path, int length, int total)
    {
        if (_names.Count >= MaxEntries) return $"条目超过 {MaxEntries} 个（只数 .cs 与 .json）";
        if (length > MaxFileBytes) return $"{path} 超过 {MaxFileBytes / 1024} KB";
        if (total + length > MaxTotalBytes) return $"包内总量超过 {MaxTotalBytes / 1024 / 1024} MB";
        return string.Empty;
    }

    private void NoteLimit(string detail)
    {
        if (!_limitViolations.Contains(detail)) _limitViolations.Add(detail);
    }

    /// <summary>记下名字出现过；路径归一化不了的按原文记，取用方同样按原文查。</summary>
    private void NoteSeen(string path)
    {
        _seen.Add(TryNormalizePath(path, out string normalized, out _) ? normalized : path);
    }

    /// <summary>硬顶丢过条目就留一条 Warn，否则日志里看不出包被截断。</summary>
    private void ReportDropped()
    {
        if (_dropped == 0) return;
        Logger.Log(LogLevel.Warning, $"[plugin] 包体超过延迟模式硬顶，已丢弃 {_dropped} 个条目（不参与门 6 判定）");
    }

    private static bool IsConsidered(string path)
    {
        return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryNormalizePath(string path, out string normalized, out string problem)
    {
        normalized = string.Empty;
        problem = string.Empty;
        string raw = (path ?? string.Empty).Replace('\\', '/').Replace('／', '/').Trim(); // 全角斜杠当分隔符
        if (raw.IndexOf('\0') >= 0) { problem = "路径含 NUL"; return false; }
        if (raw.Length == 0) { problem = "空路径"; return false; }
        if (raw.StartsWith('/') || (raw.Length >= 2 && raw[1] == ':')) { problem = "不许用绝对路径或盘符"; return false; }
        List<string> segments = new(); // 去掉 ./ 之后的路径段
        foreach (string segment in raw.Split('/'))
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..") { problem = "不许包含 .."; return false; }
            segments.Add(segment);
        }

        if (segments.Count == 0) { problem = "空路径"; return false; }
        if (segments.Count > MaxPathDepth) { problem = $"路径超过 {MaxPathDepth} 层"; return false; }
        normalized = string.Join('/', segments);
        return true;
    }
}
