using System; // 提供 StringComparison、Array.Empty
using System.Collections.Generic; // 提供 Dictionary、List、HashSet
using System.IO; // 提供 File、MemoryStream、Path、Directory、InvalidDataException
using System.IO.Compression; // 提供 ZipArchive、ZipArchiveEntry
using System.Text; // 提供 Encoding、UTF8Encoding、DecoderFallbackException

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
/// 只回答「包里有哪些 .cs/.json、lib/ 下有哪些 .dll、某路径的字节是什么」；不判断清单语义、不建图。
/// </summary>
internal sealed class PluginSource
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true); // 严格解码，非法字节直接抛

    private readonly Dictionary<string, byte[]> _files; // 归一化路径 → 内容，全内存
    private readonly List<string> _names; // 按包内顺序的路径，供上层枚举
    private readonly List<string> _libraries; // lib/ 下的 .dll 路径，供 plugins info 的「包含库」展示
    private readonly Dictionary<string, byte[]> _libraryBytes; // 归一化路径 → dll 字节，编译引用与运行期加载都从这里取
    private readonly HashSet<string> _seen; // 包内出现过的全部名字（含 lib/ 的 dll、被忽略的扩展名），只回答存在性

    private PluginSource(PluginSourceKind kind, string location)
    {
        Kind = kind;
        Location = location;
        _files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        _names = new List<string>();
        _libraries = new List<string>();
        _libraryBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        _seen = new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>来源形态。</summary>
    internal PluginSourceKind Kind { get; }

    /// <summary>zip 文件路径或目录路径，只用于日志与展示。</summary>
    internal string Location { get; }

    /// <summary>全部 .cs / .json 条目路径，按包内出现顺序；lib/ 下的 dll 不在其中。</summary>
    internal IReadOnlyList<string> Entries => _names;

    /// <summary>包内 lib/ 下的 .dll 路径，供 plugins info 的「包含库」展示。</summary>
    internal IReadOnlyList<string> Libraries => _libraries;

    /// <summary>按 lib/ 相对路径取 dll 字节；zip 与目录两种形态在打开时已读进内存。</summary>
    /// <param name="relativePath">包内相对路径，如 <c>lib/A.dll</c>。</param>
    /// <returns>dll 字节；不存在返回 null。</returns>
    internal byte[]? ReadLibrary(string relativePath)
    {
        return _libraryBytes.TryGetValue(Normalize(relativePath), out byte[]? bytes) ? bytes : null;
    }

    /// <summary>全部已登记的 lib/ dll。<c>键 = 包内相对路径</c>。</summary>
    internal IReadOnlyDictionary<string, byte[]> LibraryBytes => _libraryBytes;

    /// <summary>打开 zip 包；成功后不再持有文件句柄，调用方可以立刻改名或删除。</summary>
    /// <param name="zipPath">zip 路径。</param>
    /// <param name="errorCode">失败时的错误码；成功时为空串。</param>
    /// <param name="detail">失败时的说明；成功时为空串。</param>
    internal static PluginSource? OpenZip(string zipPath, out string errorCode, out string detail)
    {
        errorCode = PluginErrors.PackageBroken;
        detail = string.Empty;
        var source = new PluginSource(PluginSourceKind.Zip, zipPath);
        try
        {
            // 按需读：只为条目开流，逐个读进内存；读完立刻关归档，不留句柄也不把整个 zip 读进来
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                if (!source.LoadZipEntries(archive.Entries, out errorCode, out detail)) return null;
            }

            errorCode = string.Empty; // 成功路径不许留下失败码的残留
            detail = string.Empty;
            return source;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is OutOfMemoryException)
        {
            errorCode = PluginErrors.PackageBroken; // 解压失败 / 内存不够都按包损坏（E101）收住，不许穿透
            detail = "读不到或解不开 zip：" + ex.Message;
            return null;
        }
    }

    /// <summary>打开目录形态的包；所有 .cs 与 .json 在打开时读进内存，lib/ 下的 dll 只登记路径。</summary>
    /// <param name="directory">目录路径。</param>
    /// <param name="errorCode">失败时的错误码；成功时为空串。</param>
    /// <param name="detail">失败时的说明；成功时为空串。</param>
    internal static PluginSource? OpenDirectory(string directory, out string errorCode, out string detail)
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
        foreach (string file in files)
        {
            string relative = Path.GetRelativePath(source.Location, file).Replace('\\', '/');
            source.NoteSeen(relative); // 存在性先记下，门禁要区分「没有」与「不支持的扩展名」
            if (IsLibrary(relative))
            {
                // lib 下的 dll 也要读进内存：编译引用集与运行期 LoadFromStream 都只认字节，不认路径
                byte[] libraryBytes;
                try
                {
                    libraryBytes = File.ReadAllBytes(file);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    detail = $"读不到 {relative}：{ex.Message}";
                    return null;
                }

                source.RegisterLibrary(relative, libraryBytes);
                continue;
            }

            if (!IsConsidered(relative)) continue;
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                detail = $"读不到 {relative}：{ex.Message}";
                return null;
            }

            if (!source.Accept(relative, bytes, out errorCode, out detail)) return null;
        }

        errorCode = string.Empty; // 成功路径不许留下失败码的残留
        detail = string.Empty;
        return source;
    }

    /// <summary>递归收集文件；不再整枝跳过链接目录 —— 包的来源与形态由服主负责。</summary>
    private void Walk(DirectoryInfo directory, string relative, List<string> files)
    {
        foreach (FileInfo file in directory.GetFiles()) files.Add(file.FullName);
        foreach (DirectoryInfo child in directory.GetDirectories())
        {
            string childRelative = relative.Length == 0 ? child.Name + "/" : relative + child.Name + "/";
            Walk(child, childRelative, files);
        }
    }

    /// <summary>包里有没有这个条目：真收录进内容的才为真（lib/ 下的 dll 不算收录）。</summary>
    internal bool Present(string relativePath)
    {
        return _files.ContainsKey(Normalize(relativePath));
    }

    /// <summary>包里出现过这个名字：lib/ 下的 dll、被忽略的扩展名都算出现过，但不一定有内容。</summary>
    internal bool Seen(string relativePath)
    {
        return _seen.Contains(Normalize(relativePath));
    }

    /// <summary>按清单里的相对路径取字节；不存在返回 null。</summary>
    internal byte[]? ReadBytes(string relativePath)
    {
        return _files.TryGetValue(Normalize(relativePath), out byte[]? bytes) ? bytes : null;
    }

    /// <summary>按清单里的相对路径取文本；不存在返回 null。编码在收录时已校验过，这里不再判 BOM。</summary>
    internal string? ReadText(string relativePath)
    {
        byte[]? bytes = ReadBytes(relativePath);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>定位清单：只认包的根目录，包装目录一律不容忍。</summary>
    /// <param name="manifestPath">成功时恒为 <c>plugin.json</c>。</param>
    /// <param name="detail">失败原因，给门禁原样转述。</param>
    internal bool TryFindManifest(out string manifestPath, out string detail)
    {
        manifestPath = string.Empty;
        detail = string.Empty;
        if (_files.ContainsKey("plugin.json"))
        {
            manifestPath = "plugin.json";
            return true;
        }

        detail = "清单必须在包的根目录"; // 包装目录不剥层，根上没有就是包结构错
        return false;
    }

    /// <summary>清单所在目录（包内相对路径）：清单只认根，恒为空串。</summary>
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

    private bool LoadZipEntries(IReadOnlyList<ZipArchiveEntry> zipEntries, out string errorCode, out string detail)
    {
        errorCode = PluginErrors.PackageBroken;
        detail = string.Empty;
        foreach (ZipArchiveEntry entry in zipEntries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0 || name.EndsWith('/')) continue;
            NoteSeen(name); // 存在性先记下，门禁要区分「没有」与「不支持的扩展名」
            if (IsLibrary(name))
            {
                // zip 里的 dll 同样读进内存：BuildLibMap 只交字节，不落解包目录
                byte[] libraryBytes;
                try
                {
                    libraryBytes = ReadEntry(entry);
                }
                catch (InvalidDataException ex)
                {
                    errorCode = PluginErrors.PackageBroken;
                    detail = $"{name} 解压失败：{ex.Message}";
                    return false;
                }

                RegisterLibrary(name, libraryBytes);
                continue;
            }

            if (!IsConsidered(name)) continue;
            byte[] bytes;
            try
            {
                bytes = ReadEntry(entry);
            }
            catch (InvalidDataException ex)
            {
                errorCode = PluginErrors.PackageBroken; // 解压失败属包损坏
                detail = $"{name} 解压失败：{ex.Message}";
                return false;
            }

            if (!Accept(name, bytes, out errorCode, out detail)) return false;
        }

        return true;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var buffer = new MemoryStream(entry.Length > 0 ? (int)entry.Length : 0);
        byte[] chunk = new byte[81920]; // 80 KB：够大又不至于压在 LOH
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0) buffer.Write(chunk, 0, read);
        return buffer.ToArray();
    }

    private bool Accept(string path, byte[] bytes, out string errorCode, out string detail)
    {
        errorCode = string.Empty;
        detail = string.Empty;
        string normalized = Normalize(path);
        if (_files.ContainsKey(normalized))
        {
            errorCode = PluginErrors.ManifestInvalid;
            detail = $"包内重复条目：{normalized}";
            return false;
        }

        if (!TryValidateText(normalized, bytes, out detail))
        {
            errorCode = PluginErrors.PackageBroken;
            return false;
        }

        _files[normalized] = bytes;
        _names.Add(normalized);
        return true;
    }

    /// <summary>收录前校验编码：作者存成带 BOM 或非 UTF-8 时，编译器报的是天书，服主无从下手。</summary>
    private static bool TryValidateText(string path, byte[] bytes, out string detail)
    {
        detail = string.Empty;
        bool manifest = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase); // 清单与源码分两句文案，便于服主对号
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            detail = (manifest ? "清单必须是 UTF-8 无 BOM：" : "源码必须是 UTF-8 无 BOM：") + path;
            return false;
        }

        try
        {
            StrictUtf8.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            detail = (manifest ? "清单必须是 UTF-8 无 BOM：" : "源码必须是 UTF-8 无 BOM：") + path + "（不是合法 UTF-8）";
            return false;
        }
    }

    /// <summary>记下名字出现过；按归一化后的形式记，取用方同样按归一化查。</summary>
    private void NoteSeen(string path)
    {
        _seen.Add(Normalize(path));
    }

    /// <summary>登记一个 lib/ 下的 dll：路径进展示表，字节进加载表；同一路径只记一次（先到者胜）。</summary>
    /// <param name="path">包内相对路径。</param>
    /// <param name="bytes">dll 字节。</param>
    private void RegisterLibrary(string path, byte[] bytes)
    {
        string normalized = Normalize(path);
        if (_libraryBytes.ContainsKey(normalized)) return;
        _libraryBytes[normalized] = bytes;
        _libraries.Add(normalized);
    }

    private static bool IsConsidered(string path)
    {
        return path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>lib/ 下的 .dll 只登记、不进参与编译的源码文件集合。</summary>
    private static bool IsLibrary(string path)
    {
        return path.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>把包内相对路径归一化：全角斜杠当分隔符，去掉 ./ 与空段。</summary>
    private static string Normalize(string path)
    {
        string raw = (path ?? string.Empty).Replace('\\', '/').Replace('／', '/').Trim(); // 全角斜杠当分隔符
        List<string> segments = new(); // 去掉 ./ 之后的路径段
        foreach (string segment in raw.Split('/'))
        {
            if (segment.Length == 0 || segment == ".") continue;
            segments.Add(segment);
        }

        return string.Join('/', segments);
    }
}
