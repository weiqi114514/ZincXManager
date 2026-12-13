using System.Collections.Concurrent;  // ConcurrentDictionary：进程内锁注册表
using System.Diagnostics;  // Stopwatch：锁等待按真实耗时计时
using System.Text;  // 文本编码与 StringBuilder
using ZincXManagerShared.Config;  // ZxmConfigSyntax:元数据切分与范围解析
using ZincXManagerShared.Logging;  // 共享库

namespace ZincXManagerShared.FileIO;

/// <summary>
/// 文件读写工具(ZXMC / ZXMS / ZXMOS 共用,对应早期 C++ 版 zFile)。
///
/// 约定:
///   · 打开文件使用 <c>FileShare.ReadWrite</c>,同一文件可被多个实例/其它进程同时打开;
///   · 跨进程会撞同一个名字的文件(白名单 <c>LockedFileNames</c>)在 <c>&lt;路径&gt;.lock</c> 上加
///     <c>FileShare.None</c> 互斥,抢不到等 2 秒后放弃并写日志;日志文件不在白名单,不参与加锁;
///   · 所有公开方法内部加锁,可跨线程调用;<b>日志一律在释放锁之后写出</b>,避免与 Logger 互锁;
///   · 写文件统一 UTF-8 无 BOM,并保留文件原有的换行风格(CRLF / LF);
///   · 出错不抛异常,统一返回 false / 空值并写日志,调用方可用 Try* 方法区分"空"与"失败"。
/// </summary>
public class ZFile : IDisposable
{
    /// <summary>全局日志文件对象(对应 C++ 的 zFile::logF),由宿主在启动时打开。</summary>
    public static readonly ZFile logF = new ZFile();

    private readonly object _sync = new();
    private FileStream? _fs;
    private string _currentFile = "";
    private string? _eol;         // 本次打开探测到的换行风格(CRLF / LF),写文件时复用
    private string? _lockPath;    // 跨进程锁文件(<路径>.lock);null 表示该文件不参与跨进程锁

    /// <summary>当前打开的文件名;未打开时为空字符串。</summary>
    public string CurrentFile
    {
        get { lock (_sync) return _currentFile; }
    }

    /// <summary>当前是否已打开文件。</summary>
    public bool IsOpen
    {
        get { lock (_sync) return _fs != null; }
    }

    // ---------- 打开 / 创建 / 替换 / 删除 / 关闭 ----------

    /// <summary>
    /// 文件操作。
    /// <paramref name="mode"/>:
    ///   rwNFC       —— 打开或创建文件(读写);若当前已打开其它文件,会先关闭它;父目录不存在会自动创建
    ///   replaceFile —— 切换到指定文件:关闭当前已打开的文件后打开目标文件(不存在则创建),不截断内容;父目录不存在会自动创建
    ///   del         —— 删除文件(同时关闭当前文件并清空 CurrentFile)
    /// </summary>
    public bool FileOperate(string fileName, string mode)
    {
        bool ok;
        LogLevel level;
        string message;

        lock (_sync)
        {
            switch (mode)
            {
                case "rwNFC":
                    ok = OpenCore(fileName, "[zFile]开启或创建文件", out level, out message);
                    break;
                case "replaceFile":
                    ok = OpenCore(fileName, "[zFile]切换打开文件", out level, out message);
                    break;
                case "del":
                    ok = DeleteCore(fileName, out level, out message);
                    break;
                default:
                    ok = false;
                    level = LogLevel.Warning;
                    message = "[zFile]未知操作模式：" + mode;
                    break;
            }
        }

        Logger.Log(level, message);
        return ok;
    }

    /// <summary>关闭当前文件。未打开时返回 false 并写 Warning 日志。</summary>
    public bool CloseFile()
    {
        bool ok;
        LogLevel level;
        string message;

        lock (_sync)
        {
            if (_fs == null)
            {
                ok = false;
                level = LogLevel.Warning;
                message = "[zFile]close:关闭文件为无效操作，文件已经关闭";
            }
            else
            {
                CloseStreamCore();
                ok = true;
                level = LogLevel.Info;
                message = "[zFile]文件关闭";
            }
        }

        Logger.Log(level, message);
        return ok;
    }

    /// <summary>析构:静默关闭文件(不写日志)。 旧版 Dispose 会走 CloseFile,重复释放时会在退出阶段刷出一条无意义的 Warning。</summary>
    public void Dispose()
    {
        lock (_sync) CloseStreamCore();
    }

    // ---------- 读取 ----------

    /// <summary>按行读取当前文件,返回物理行(空文件返回空列表)。</summary>
    public List<string> ReadFileTxt()
    {
        var lines = new List<string>();
        LogLevel level = LogLevel.Info;
        string? message = null;

        lock (_sync)
        {
            using var gate = TryEnterGate(_lockPath, out var lockFail);
            if (_fs == null)
            {
                level = LogLevel.Error;
                message = "[zFile]readFileTxt:读取TXT文件为无效操作，文件未开启";
            }
            else if (lockFail != null)
            {
                level = LogLevel.Error;
                message = lockFail;
            }
            else
            {
                try
                {
                    lines.AddRange(SplitLines(ReadAllCore()));
                }
                catch (Exception ex)
                {
                    level = LogLevel.Error;
                    message = "[zFile]readFileTxt:读取失败 " + ex.Message;
                }
            }
        }

        if (message != null) Logger.Log(level, message);
        return lines;
    }

    /// <summary>读取当前文件为键值对(ini 格式:跳过空行与 # / ; 注释行)。</summary>
    public Dictionary<string, string> ReadFileMap()
    {
        var result = new Dictionary<string, string>();
        LogLevel level = LogLevel.Info;
        string? message = null;

        lock (_sync)
        {
            using var gate = TryEnterGate(_lockPath, out var lockFail);
            if (_fs == null)
            {
                level = LogLevel.Error;
                message = "[zFile]readFileMap:文件未打开";
            }
            else if (lockFail != null)
            {
                level = LogLevel.Error;
                message = lockFail;
            }
            else
            {
                try
                {
                    foreach (var line in SplitLines(ReadAllCore()))
                    {
                        if (!IsKeyLine(line, out var pos)) continue;

                        var key = line[..pos].Trim();
                        var value = line[(pos + 1)..].Trim();
                        if (key.Length > 0) result[key] = value;
                    }
                }
                catch (Exception ex)
                {
                    level = LogLevel.Error;
                    message = "[zFile]readFileMap:读取失败 " + ex.Message;
                }
            }
        }

        if (message != null) Logger.Log(level, message);
        return result;
    }

    /// <summary>
    /// 扫描当前文件的同名键:同一个键出现多次即为重复,加载配置前必须拒绝。
    /// </summary>
    /// <remarks>
    /// 键名比较与写入侧 <c>LocateLine</c> 一致(忽略大小写),否则 <c>Name</c> 与 <c>name</c>
    /// 会被写入侧判重复、读取侧判正常,两套口径互相矛盾。
    /// </remarks>
    /// <returns>重复键与它出现的两处行号(1 起);没有重复返回空列表。</returns>
    public IReadOnlyList<(string Key, int FirstLine, int SecondLine)> FindDuplicateKeys()
    {
        var duplicates = new List<(string Key, int FirstLine, int SecondLine)>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);   //键 → 首次出现行号
        LogLevel level = LogLevel.Info;
        string? message = null;

        lock (_sync)
        {
            using var gate = TryEnterGate(_lockPath, out var lockFail);
            if (_fs == null)
            {
                level = LogLevel.Error;
                message = "[zFile]findDuplicateKeys:文件未打开";
            }
            else if (lockFail != null)
            {
                level = LogLevel.Error;
                message = lockFail;
            }
            else
            {
                try
                {
                    var at = 0;
                    foreach (var line in SplitLines(ReadAllCore()))
                    {
                        at++;
                        if (!IsKeyLine(line, out var pos)) continue;

                        var key = line[..pos].Trim();
                        if (key.Length == 0) continue;

                        if (seen.TryGetValue(key, out var first))
                        {
                            duplicates.Add((key, first, at));
                            continue;
                        }

                        seen[key] = at;
                    }
                }
                catch (Exception ex)
                {
                    level = LogLevel.Error;
                    message = "[zFile]findDuplicateKeys:读取失败 " + ex.Message;
                }
            }
        }

        if (message != null) Logger.Log(level, message);
        return duplicates;
    }

    /// <summary>读取当前打开文件的全部字节。 返回 null 表示读取失败(未打开 / 出错),返回空数组表示文件确实为空。</summary>
    public byte[]? ReadFileBytes()
    {
        byte[]? data = null;
        string? message = null;

        lock (_sync)
        {
            using var gate = TryEnterGate(_lockPath, out var lockFail);
            if (_fs == null)
            {
                message = "[zFile]readFileBin：文件未打开";
            }
            else if (lockFail != null)
            {
                message = lockFail;
            }
            else
            {
                try
                {
                    var length = _fs.Length;
                    if (length > int.MaxValue)
                    {
                        message = "[zFile]readFileBin：文件过大(超过 2GB)";
                    }
                    else
                    {
                        _fs.Position = 0;
                        var buffer = new byte[(int)length];
                        var read = 0;
                        while (read < buffer.Length)
                        {
                            var n = _fs.Read(buffer, read, buffer.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        data = read == buffer.Length ? buffer : buffer[..read];
                        _fs.Position = 0;
                    }
                }
                catch (Exception ex)
                {
                    data = null;
                    message = "[zFile]readFileBin：读取失败 " + ex.Message;
                }
            }
        }

        if (message != null) Logger.Log(LogLevel.Error, message);
        return data;
    }

    /// <summary>
    /// 读取当前打开文件的全部字节,并按 Latin1 把字节 1:1 映射成字符串。
    /// 失败时返回空字符串,要区分"空文件"与"读取失败"请用 <see cref="TryReadFileBin"/>。
    /// </summary>
    public string ReadFileBin()
    {
        var data = ReadFileBytes();
        return data == null ? "" : Encoding.Latin1.GetString(data);
    }

    /// <summary>读取当前打开文件的字节:成功(含空文件)返回 true,失败返回 false。</summary>
    public bool TryReadFileBin(out string data)
    {
        var bytes = ReadFileBytes();
        data = bytes == null ? "" : Encoding.Latin1.GetString(bytes);
        return bytes != null;
    }

    /// <summary>按路径读取文件字节(不需要先打开),失败返回空字符串并写 Error 日志。</summary>
    public string ReadFileBin(string fileName)
    {
        var lockPath = ResolveLockPath(fileName);
        using var gate = TryEnterGate(lockPath, out var lockFail);
        if (lockFail != null)
        {
            Logger.Log(LogLevel.Error, lockFail);
            return "";
        }

        try
        {
            using var fs = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[fs.Length];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = fs.Read(buffer, read, buffer.Length - read);
                if (n <= 0) break;
                read += n;
            }
            return Encoding.Latin1.GetString(buffer, 0, read);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[zFile]readFileBin：打开失败 " + ex.Message);
            return "";
        }
    }

    /// <summary>列出目录内容:普通文件为名字,子目录带 "/" 后缀,每项一行,按名称排序。</summary>
    public string ReadDir(string dirPath)
    {
        if (!Directory.Exists(dirPath))
        {
            Logger.Log(LogLevel.Warning, "[zFile]readDir:目录不存在 " + dirPath);
            return "";
        }

        try
        {
            var sb = new StringBuilder();
            foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath).OrderBy(e => e, StringComparer.Ordinal))
            {
                sb.Append(Path.GetFileName(entry));
                if (Directory.Exists(entry)) sb.Append('/');
                sb.Append('\n');
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[zFile]readDir:读取失败 " + ex.Message);
            return "";
        }
    }

    // ---------- 写入 ----------

    /// <summary>追加写入(txt 直接写到文件末尾),endl 决定是否补一个换行(沿用文件原有换行风格)。</summary>
    public bool WriteFileTxt(string txt, bool endl)
    {
        lock (_sync)
        {
            if (_fs == null)
            {
                // 此处不写日志:该方法可能被 Logger 自身调用,写日志会递归
                return false;
            }

            using var gate = TryEnterGate(_lockPath, out _);
            if (_lockPath != null && gate == null) return false;   // 白名单文件抢不到锁就直接失败,不写日志(避免递归)

            try
            {
                _fs.Seek(0, SeekOrigin.End);
                var text = endl ? txt + DetectNewlineCached() : txt;
                var bytes = Encoding.UTF8.GetBytes(text);
                _fs.Write(bytes, 0, bytes.Length);
                _fs.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 从第 <paramref name="endline"/> 行开始覆盖写:保留前 (endline-1) 行,写入 txt,
    /// 其后的原内容被丢弃(即"从该行起覆盖")。
    /// <paramref name="newline"/> 表示新写入的这一行是否以换行结尾
    /// (false 时文件不再补末尾换行,与追加写重载的 endl 含义一致)。
    /// </summary>
    public bool WriteFileTxt(string txt, bool newline, int endline)
    {
        var ok = false;
        LogLevel level = LogLevel.Info;
        string? message = null;

        lock (_sync)
        {
            if (_fs == null) return false;

            using var gate = TryEnterGate(_lockPath, out var lockFail);

            if (lockFail != null)
            {
                level = LogLevel.Error;
                message = lockFail;
            }
            else if (endline < 1)
            {
                level = LogLevel.Warning;
                message = "[zFile]writeFileTxt:行号必须 >= 1";
            }
            else
            {
                try
                {
                    var all = ReadAllCore();
                    var eol = DetectNewline(all);
                    _eol = eol;
                    var lines = SplitLines(all);
                    var keep = Math.Min(endline - 1, lines.Count);

                    var outLines = new List<string>(lines.GetRange(0, keep)) { txt };
                    WriteAllCore(outLines, eol, ensureTrailingNewline: newline);
                    ok = true;
                }
                catch (Exception ex)
                {
                    level = LogLevel.Error;
                    message = "[zFile]writeFileTxt:写入失败 " + ex.Message;
                }
            }
        }

        if (message != null) Logger.Log(level, message);
        return ok;
    }

    /// <summary>
    /// 写一个键值：文件里已有该键时只替换值、整段保留行尾元数据；没有才追加 <c>键=值</c>。
    /// 空行、注释行与其它行都会原样保留。
    /// </summary>
    /// <param name="key">键名。</param>
    /// <param name="value">新的值（不含元数据）。</param>
    public bool WriteFileMap(string key, string value) => WriteMapCore(key, value, null, null, null, ZxmMetaPolicy.Keep, true, null);

    /// <summary>写一个键值到文件(改配置项)。</summary>
    public bool WriteFileMap(string key, int value) => WriteFileMap(key, value.ToString());

    /// <summary>
    /// 改一个已有键的值：只替换「=」之后、元数据起点之前的文本。
    /// </summary>
    /// <param name="key">键名。</param>
    /// <param name="value">新的值。</param>
    /// <param name="addIfMissing">文件里没有这个键时要不要追加；默认不追加。</param>
    public bool SetFileMap(string key, string value, bool addIfMissing = false)
        => WriteMapCore(key, value, null, null, null, ZxmMetaPolicy.Keep, addIfMissing, null);

    /// <summary>
    /// 一并写中文名与取值范围。文件里已有该键时按 <paramref name="policy"/> 处理行尾元数据。
    /// </summary>
    /// <param name="key">键名。</param>
    /// <param name="value">值。</param>
    /// <param name="cn">中文名；null 表示不动。</param>
    /// <param name="range">范围原文（含前导 %）；null 表示不动，空串表示不写范围。</param>
    /// <param name="note">说明文字；null 表示不动。</param>
    /// <param name="policy">键已存在时怎么办。</param>
    public bool ZXMWriteFileMap(
        string key, string value, string? cn = null, string? range = null, string? note = null,
        ZxmMetaPolicy policy = ZxmMetaPolicy.Fill)
        => WriteMapCore(key, value, cn, range, note, policy, true, null);

    /// <summary>
    /// 写配置项；group 只在新增键时生效，不会把已写错组的旧键搬走（有意为之，搬动要重排用户文件）。
    /// </summary>
    /// <param name="key">键名。</param>
    /// <param name="value">值。</param>
    /// <param name="cn">中文名。</param>
    /// <param name="range">范围原文（含前导 %）。</param>
    /// <param name="note">说明文字。</param>
    /// <param name="policy">键已存在时怎么办。</param>
    /// <param name="group">新增键的分组名；键已存在时忽略。</param>
    public bool ZXMWriteFileMap(
        string key, string value, string? cn, string? range, string? note, ZxmMetaPolicy policy, string? group)
        => WriteMapCore(key, value, cn, range, note, policy, true, group);

    /// <summary>旧的整行覆盖语义，只给「必须把一行彻底重写」的场景用；行尾「空白 + ;」注释保留，只覆盖值与元数据。</summary>
    public bool WriteFileMapRaw(string key, string value) => WriteMapCore(key, value, "", "", "", ZxmMetaPolicy.Replace, true, null);

    /// <summary>读写盘的核心：按 <paramref name="policy"/> 决定行尾元数据怎么处理；键名含 <c>=</c> / <c>[</c>、以 <c>#</c> 或 <c>;</c> 开头、首尾带空白都拒写，行尾注释重建时保留。</summary>
    private bool WriteMapCore(
        string key, string value, string? cn, string? range, string? note,
        ZxmMetaPolicy policy, bool addIfMissing, string? group)
    {
        var ok = false;
        LogLevel level = LogLevel.Info;
        string? message = null;
        var rejected = false;

        lock (_sync)
        {
            using var gate = TryEnterGate(_lockPath, out var lockFail);
            if (_fs == null)
            {
                level = LogLevel.Error;
                message = "[zFile]writeFileMap:文件未打开";
            }
            else if (string.IsNullOrWhiteSpace(key))
            {
                level = LogLevel.Warning;
                message = "[zFile]writeFileMap:key 不能为空";
            }
            else if (!IsUsableKey(key, out var keyWhy))
            {
                level = LogLevel.Warning;
                message = $"[zFile]writeFileMap:{keyWhy},{key} 没有写入";
            }
            else if (ContainsForbiddenValue(value, out var valueWhy))
            {
                level = LogLevel.Warning;
                message = $"[zFile]writeFileMap:{valueWhy},{key} 没有写入";
            }
            else if (lockFail != null)
            {
                level = LogLevel.Error;
                message = lockFail;
            }
            else
            {
                try
                {
                    var all = ReadAllCore();
                    var eol = DetectNewline(all);
                    _eol = eol;
                    var lines = SplitLines(all);

                    var found = LocateLine(lines, key, out var at, out var pos, out var duplicateAt);
                    if (duplicateAt >= 0)
                    {
                        rejected = true;
                        level = LogLevel.Error;
                        message = $"[zFile]writeFileMap:同一个键 {key} 写了不止一次(第 {at + 1} 行与第 {duplicateAt + 1} 行),没有写入";
                    }
                    else if (found)
                    {
                        // 只换值这一段,行尾的 &中文名 %范围 说明 按 policy 处理
                        var rest = lines[at][(pos + 1)..];
                        var commentAt = FindCommentStart(rest);
                        var comment = commentAt >= 0 ? rest[commentAt..].TrimEnd() : "";
                        var body = (commentAt >= 0 ? rest[..commentAt] : rest).TrimEnd();
                        var metaAt = ZxmConfigSyntax.FindMetaStart(body);
                        ZxmConfigSyntax.SplitMeta(body, out var metaWarning, out var metaIssue);
                        if (metaAt >= 0 && metaIssue == ZxmMetaIssue.NoName)
                        {
                            rejected = true;
                            level = LogLevel.Warning;
                            message = $"[zFile]writeFileMap:第 {at + 1} 行的元数据有问题({metaWarning}),没有写入";
                        }
                        else
                        {
                            if (metaIssue == ZxmMetaIssue.BadRange)
                            {
                                level = LogLevel.Warning;
                                message = $"[zFile]writeFileMap:第 {at + 1} 行的元数据有问题({metaWarning}),已写值，原范围保留";
                            }

                            var tailAt = metaAt;
                            if (tailAt < 0)
                            {
                                for (var index = 1; index < body.Length; index++)
                                {
                                    if (body[index] != '%' || !char.IsWhiteSpace(body[index - 1])) continue;
                                    var rangeEnd = index + 1;
                                    while (rangeEnd < body.Length && !char.IsWhiteSpace(body[rangeEnd])) rangeEnd++;
                                    if (ZxmConfigSyntax.ParseRange(body[index..rangeEnd]) is null) continue;
                                    tailAt = index;
                                    break;
                                }
                            }

                            var oldTail = tailAt >= 0 ? body[tailAt..] : "";
                            var newTail = policy switch
                            {
                                ZxmMetaPolicy.Keep => oldTail,
                                ZxmMetaPolicy.Replace => BuildMetaTail(cn, range, note),
                                _ => MergeMetaTail(oldTail, cn, range, note),
                            };

                            var line = lines[at][..pos].Trim() + "=" + value;
                            if (newTail.Length > 0) line += " " + newTail;
                            if (comment.Length > 0 && FindCommentStart(value) < 0) line += " " + comment;
                            lines[at] = line;
                            WriteAllCore(lines, eol, ensureTrailingNewline: true);
                            ok = true;
                        }
                    }
                    else if (addIfMissing)
                    {
                        InsertNewKeyLine(lines, key, value, cn, range, note, group);
                        WriteAllCore(lines, eol, ensureTrailingNewline: true);
                        ok = true;
                    }
                    else
                    {
                        level = LogLevel.Warning;
                        message = $"[zFile]writeFileMap:文件里没有键 {key},没有写入";
                    }
                }
                catch (Exception ex)
                {
                    if (rejected) message = message ?? ex.Message;
                    else
                    {
                        level = LogLevel.Error;
                        message = "[zFile]writeFileMap:写入失败 " + ex.Message;
                    }
                }
            }
        }

        if (message != null) Logger.Log(level, message);
        return ok;
    }

    /// <summary>键名守卫：含 <c>=</c> / <c>[</c> / 换行、以 <c>#</c> 或 <c>;</c> 开头、首尾带空白都会写坏行结构，直接拒写。</summary>
    private static bool IsUsableKey(string key, out string why)
    {
        if (key.Contains('=')) { why = "键名不能含 ="; return false; }
        if (key.Contains('[')) { why = "键名不能含 ["; return false; }
        if (key.Contains('\r') || key.Contains('\n')) { why = "键名不能换行"; return false; }
        if (key[0] == '#' || key[0] == ';') { why = "键名不能以 # 或 ; 开头"; return false; }
        if (char.IsWhiteSpace(key[0]) || char.IsWhiteSpace(key[key.Length - 1]))
        {
            why = "键名首尾不能有空白";
            return false;
        }
        why = "";
        return true;
    }

    /// <summary>值守卫：含换行，或行首 <c>&amp;</c>/<c>%</c>、任一「空白 + &amp;/%」都拒写，判据与读端一致。</summary>
    private static bool ContainsForbiddenValue(string value, out string why)
    {
        why = "值里不能有「空白 + &」或「空白 + %」";
        if (value.Contains('\r') || value.Contains('\n'))
        {
            why = "值里不能换行";
            return true;
        }
        if (value.Length == 0) { why = ""; return false; }
        if (value[0] == '%') return true;
        // & 判据直接复用读端方法，避免与 FindMetaStart 漂移
        if (ZxmConfigSyntax.FindMetaStart(value) >= 0) return true;
        // 读端的 % 扫描是私有方法，这里按同一判据补一份
        for (var i = 1; i < value.Length; i++)
        {
            if (value[i] == '%' && char.IsWhiteSpace(value[i - 1])) return true;
        }
        why = "";
        return false;
    }

    /// <summary>找行尾注释起点：空白之后的第一个 <c>;</c>；没有返回 -1。</summary>
    private static int FindCommentStart(string text)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] == ';' && char.IsWhiteSpace(text[i - 1])) return i;
        }
        return -1;
    }

    /// <summary>按分组插入新键；已有键由调用方原地替换。已写错组的旧行有意不搬回，搬动要重排用户文件。</summary>
    private static void InsertNewKeyLine(
        List<string> lines, string key, string value, string? cn, string? range, string? note, string? group)
    {
        var tail = BuildMetaTail(cn, range, note);
        var newLine = tail.Length > 0 ? key + "=" + value + " " + tail : key + "=" + value;
        var normalizedGroup = group;
        if (string.IsNullOrWhiteSpace(normalizedGroup)) normalizedGroup = null;
        else
        {
            normalizedGroup = normalizedGroup.Trim();
            if (normalizedGroup.Length >= 2 && normalizedGroup[0] == '[' && normalizedGroup[^1] == ']')
                normalizedGroup = normalizedGroup[1..^1].Trim();
            if (normalizedGroup.Length == 0 || normalizedGroup.IndexOfAny(['[', ']', '\r', '\n']) >= 0)
                normalizedGroup = null;
        }

        if (normalizedGroup == null)
        {
            lines.Add(newLine);
            return;
        }

        var hasGroupStructure = lines.Any(IsGroupBoundary);
        if (!hasGroupStructure)
        {
            lines.Add(newLine);
            return;
        }

        var headerAt = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!TryGetGroupName(lines[i], out var candidate)) continue;
            if (!string.Equals(candidate, normalizedGroup, StringComparison.OrdinalIgnoreCase)) continue;
            headerAt = i;
            break;
        }

        if (headerAt < 0)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add("");
            lines.Add("[" + normalizedGroup + "]");
            lines.Add(newLine);
            return;
        }

        var insertAt = headerAt + 1;
        for (var i = headerAt + 1; i < lines.Count && !IsGroupBoundary(lines[i]); i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length > 0 && trimmed[0] != ';' && trimmed[0] != '#') insertAt = i + 1;
        }
        lines.Insert(insertAt, newLine);
    }

    /// <summary>段边界：任何以 [ 开头的行。与读侧 MapGetAll 的判定保持一致，残缺段头也算边界。</summary>
    private static bool IsGroupBoundary(string line) => line.TrimStart().StartsWith('[');

    /// <summary>读取分组头名称。</summary>
    private static bool TryGetGroupName(string line, out string name)
    {
        var trimmed = line.Trim();
        var close = trimmed.LastIndexOf(']');
        if (trimmed.StartsWith('[') && close > 1)
        {
            name = trimmed[1..close].Trim();
            return true;
        }

        name = "";
        return false;
    }

    /// <summary>按参数拼行尾元数据（不含前导空格）；什么都没给返回空串。</summary>
    private static string BuildMetaTail(string? cn, string? range, string? note)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(cn)) parts.Add("&" + cn);
        if (!string.IsNullOrEmpty(range)) parts.Add(range);
        if (!string.IsNullOrEmpty(note)) parts.Add(note);
        return string.Join(' ', parts);
    }

    /// <summary>文件里已有元数据就留、缺哪段补哪段。</summary>
    private static string MergeMetaTail(string oldTail, string? cn, string? range, string? note)
    {
        if (oldTail.Length == 0) return BuildMetaTail(cn, range, note);

        var meta = ZxmConfigSyntax.SplitMeta(" " + oldTail, out _);
        var mergedCn = meta.Cn.Length > 0 ? meta.Cn : cn;
        var mergedRange = meta.Range.Length > 0 ? meta.Range : range;
        var mergedNote = meta.Note.Length > 0 ? meta.Note : note;
        return BuildMetaTail(mergedCn, mergedRange, mergedNote);
    }

    /// <summary>删掉一个键(整行移除,注释与空行原样保留);键本来就不在也返回 true。</summary>
    public bool RemoveFileMap(string key)
    {
        var ok = false;
        LogLevel level = LogLevel.Info;
        string? message = null;

        lock (_sync)
        {
            using var gate = TryEnterGate(_lockPath, out var lockFail);
            if (_fs == null)
            {
                level = LogLevel.Error;
                message = "[zFile]removeFileMap:文件未打开";
            }
            else if (string.IsNullOrWhiteSpace(key))
            {
                level = LogLevel.Warning;
                message = "[zFile]removeFileMap:key 不能为空";
            }
            else if (lockFail != null)
            {
                level = LogLevel.Error;
                message = lockFail;
            }
            else
            {
                try
                {
                    var all = ReadAllCore();
                    var eol = DetectNewline(all);
                    _eol = eol;
                    var lines = SplitLines(all);

                    var removed = lines.RemoveAll(line =>
                    {
                        if (!IsKeyLine(line, out var pos2)) return false;
                        return line[..pos2].Trim() == key;
                    });

                    if (removed > 0)
                    {
                        WriteAllCore(lines, eol, ensureTrailingNewline: true);
                    }

                    ok = true;
                }
                catch (Exception ex)
                {
                    level = LogLevel.Error;
                    message = "[zFile]removeFileMap:写入失败 " + ex.Message;
                }
            }
        }

        if (message != null) Logger.Log(level, message);
        return ok;
    }

    // ---------- 取值 ----------

    /// <summary>读取一个键值（行尾元数据已剥掉），键不存在时返回 <paramref name="def"/>。</summary>
    /// <remarks>值只有行尾注释、没有值本体时返回空串；<c>k=;注释</c> 这种没有空白分隔的仍算值。</remarks>
    public string MapGet(string key, string def = "")
    {
        var found = false;
        var rest = "";

        foreach (var line in ReadFileTxt())
        {
            if (!IsKeyLine(line, out var pos)) continue;
            var lineKey = line[..pos].Trim();
            if (lineKey.Length == 0) continue;
            if (!string.Equals(lineKey, key, StringComparison.Ordinal)) continue;
            found = true;
            rest = line[(pos + 1)..];
        }

        if (!found) return def;

        var commentAt = FindCommentStart(rest);
        return commentAt >= 0 && rest[..commentAt].Trim().Length == 0
            ? ""
            : ZxmConfigSyntax.ValueOf(rest.Trim());
    }

    /// <summary>读取一个键的行尾元数据；没有元数据或键不存在返回 null。</summary>
    public ZxmMeta? MapGetMeta(string key)
    {
        var at = 0;
        foreach (var line in ReadFileTxt())
        {
            at++;
            if (!IsKeyLine(line, out var pos)) continue;
            var lineKey = line[..pos].Trim();
            if (!string.Equals(lineKey, key, StringComparison.Ordinal)) continue;

            var meta = ZxmConfigSyntax.SplitMeta(line[(pos + 1)..], out _);
            return new ZxmMeta { Key = lineKey, Cn = meta.Cn, Range = meta.Range, Note = meta.Note, Line = at };
        }

        return null;
    }

    /// <summary>把整份文件读成配置项列表（含分组与行号）。</summary>
    public IReadOnlyList<ZxmConfigEntry> MapGetAll()
    {
        var list = new List<ZxmConfigEntry>();
        var group = "";
        var at = 0;

        foreach (var raw in ReadFileTxt())
        {
            at++;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

            if (line[0] == '[')
            {
                var close = line.LastIndexOf(']');
                group = close > 1 ? line[1..close].Trim() : "";
                continue;
            }

            if (!IsKeyLine(raw, out var pos)) continue;

            var rest = raw[(pos + 1)..];
            var meta = ZxmConfigSyntax.SplitMeta(rest, out _);
            var parsed = ZxmConfigSyntax.ParseRange(meta.Range);

            list.Add(new ZxmConfigEntry
            {
                Key = raw[..pos].Trim(),
                Cn = meta.Cn,
                Kind = parsed is null
                    ? ZxmValueKind.Int
                    : parsed.IsText ? ZxmValueKind.Text : parsed.IsFloat ? ZxmValueKind.Float : ZxmValueKind.Int,
                Min = parsed?.Min ?? 0,
                Max = parsed?.Max ?? 0,
                MinF = parsed?.MinF ?? 0,
                MaxF = parsed?.MaxF ?? 0,
                MaxLen = parsed?.MaxLen ?? 0,
                Float = parsed?.IsFloat ?? false,
                Note = meta.Note,
                Group = group,
                Line = at,
                RangeText = meta.Range,
                Value = meta.Value,
            });
        }

        return list;
    }

    /// <summary>找键所在的行。找到返回 true，同时给出下标、等号下标与重复行下标（无重复为 -1）。</summary>
    private static bool LocateLine(List<string> lines, string key, out int at, out int pos, out int duplicateAt)
    {
        at = -1;
        pos = -1;
        duplicateAt = -1;

        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsKeyLine(lines[i], out var eq)) continue;
            if (!lines[i][..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;

            if (at < 0)
            {
                at = i;
                pos = eq;
            }
            else
            {
                duplicateAt = i;
                return true;
            }
        }

        return at >= 0;
    }

    /// <summary>这一行是不是「键=值」行：不是空行、不是注释、不是分组行、有等号。</summary>
    private static bool IsKeyLine(string line, out int pos)
    {
        pos = -1;
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0) return false;
        if (trimmed[0] == '#' || trimmed[0] == ';') return false;
        if (trimmed[0] == '[') return false;

        pos = line.IndexOf('=');
        return pos > 0;
    }

    /// <summary>读取第 n 行(n 从 1 开始),不存在返回空字符串。</summary>
    public string TxtGet(int n)
    {
        if (n < 1) return "";

        var lines = ReadFileTxt();
        if (n > lines.Count) return "";
        return lines[n - 1];
    }

    // ---------- 跨进程锁 ----------

    /// <summary>参与跨进程互斥的文件名：只有「两个进程会打开同一个名字」的文件才需要；日志名带启动时间戳故不在列。</summary>
    private static readonly string[] LockedFileNames = ["config.ini"];

    /// <summary>抢不到跨进程锁时最多等多久（毫秒）。</summary>
    private const int LockTimeoutMs = 2000;

    /// <summary>抢锁轮询间隔（毫秒）。</summary>
    private const int LockRetryMs = 10;

    /// <summary>同一个 .lock 的进程内排队点：Monitor 让同进程线程排队，Holder 让文件句柄只开一份。</summary>
    private sealed class LockSlot
    {
        public readonly object Sync = new();
        public FileStream? Holder;
        public int Depth;
        public int OwnerThread;
    }

    private static readonly ConcurrentDictionary<string, LockSlot> LockSlots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>锁句柄：同线程重入只减深度，最外层释放才关文件。</summary>
    private sealed class LockHandle : IDisposable
    {
        private readonly LockSlot _slot;
        private bool _disposed;

        public LockHandle(LockSlot slot) => _slot = slot;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_slot.Depth > 0) _slot.Depth--;
            if (_slot.Depth == 0)
            {
                try
                {
                    _slot.Holder?.Dispose();
                }
                catch
                {
                    // 释放失败不影响状态清理
                }

                _slot.Holder = null;
                _slot.OwnerThread = 0;
            }

            Monitor.Exit(_slot.Sync);
        }
    }

    /// <summary>这个文件要不要跨进程锁：按文件名（不含目录）大小写不敏感比对白名单。</summary>
    private static bool NeedsCrossProcessLock(string fileName)
    {
        var name = Path.GetFileName(fileName);
        foreach (var candidate in LockedFileNames)
        {
            if (string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>算这个文件该用的锁文件路径；不需要加锁或路径不合法时返回 null。</summary>
    private static string? ResolveLockPath(string fileName)
    {
        if (!NeedsCrossProcessLock(fileName)) return null;
        try
        {
            return Path.GetFullPath(fileName) + ".lock";
        }
        catch
        {
            // 路径不合法：交给原来的打开/读取逻辑报错
            return null;
        }
    }

    /// <summary>
    /// 抢跨进程锁。返回 null 且 <paramref name="fail"/> 非空 = 等待超时没抢到；
    /// <paramref name="lockPath"/> 为 null = 该文件不参与加锁，直接返回 null 且不报错。
    /// </summary>
    private static LockHandle? TryEnterGate(string? lockPath, out string? fail)
    {
        fail = null;
        if (lockPath == null) return null;

        var slot = LockSlots.GetOrAdd(lockPath, _ => new LockSlot());
        var me = Environment.CurrentManagedThreadId;
        var clock = Stopwatch.StartNew();
        var crossBusy = false;

        while (true)
        {
            if (Monitor.TryEnter(slot.Sync))
            {
                if (slot.Holder != null && slot.OwnerThread == me)
                {
                    // 同线程重入：读方法互相嵌套时不能自己等自己
                    slot.Depth++;
                    return new LockHandle(slot);
                }

                if (slot.Holder == null)
                {
                    try
                    {
                        slot.Holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                        slot.OwnerThread = me;
                        slot.Depth = 1;
                        return new LockHandle(slot);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 另一个进程正持有这把锁
                        crossBusy = true;
                        Monitor.Exit(slot.Sync);
                    }
                }
                else
                {
                    Monitor.Exit(slot.Sync);
                }
            }

            if (clock.ElapsedMilliseconds >= LockTimeoutMs)
            {
                fail = "[zFile]跨进程锁超时: " + lockPath + ", 等待 " + clock.ElapsedMilliseconds + "ms, "
                       + (crossBusy ? "另一个进程仍持有该锁" : "同进程其它线程仍持有该锁")
                       + ", 本次操作已放弃";
                return null;
            }

            Thread.Sleep(LockRetryMs);
        }
    }

    // ---------- 内部实现(调用方必须已经持有 _sync) ----------

    /// <summary>真正打开文件:按 mode 建流与读写器。</summary>
    private bool OpenCore(string fileName, string actionLog, out LogLevel level, out string message)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            level = LogLevel.Warning;
            message = "[zFile]文件名不能为空";
            return false;
        }

        CloseStreamCore();

        try
        {
            // 父目录不存在时自动创建(支持带目录的路径打开)
            var dir = Path.GetDirectoryName(fileName);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            _lockPath = ResolveLockPath(fileName);

            if (!File.Exists(fileName))
            {
                // 创建前先抢锁:不抢就可能把另一个进程刚写好的内容截断
                using var gate = TryEnterGate(_lockPath, out _);
                if (_lockPath == null || gate != null)
                {
                    if (!File.Exists(fileName))
                        using (File.Create(fileName)) { }
                }
            }

            // FileShare.ReadWrite:允许同一文件被多个实例/其它进程同时打开
            _fs = new FileStream(fileName, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            _currentFile = fileName;

            level = LogLevel.Info;
            message = actionLog + fileName;
            return true;
        }
        catch (Exception ex)
        {
            _fs = null;
            _currentFile = "";
            _lockPath = null;

            level = LogLevel.Error;
            message = "[zFile]打开失败: " + ex.Message;
            return false;
        }
    }

    /// <summary>删除文件并释放句柄。</summary>
    private bool DeleteCore(string fileName, out LogLevel level, out string message)
    {
        CloseStreamCore();

        if (string.IsNullOrWhiteSpace(fileName))
        {
            level = LogLevel.Warning;
            message = "[zFile]del:文件名不能为空";
            return false;
        }

        var lockPath = ResolveLockPath(fileName);
        using var gate = TryEnterGate(lockPath, out var lockFail);
        if (lockFail != null)
        {
            level = LogLevel.Error;
            message = lockFail;
            return false;
        }

        try
        {
            File.Delete(fileName);
            level = LogLevel.Info;
            message = "[zFile]删除文件" + fileName;
            return true;
        }
        catch (Exception ex)
        {
            level = LogLevel.Error;
            message = "[zFile]del:删除文件失败，错误信息：" + ex.Message;
            return false;
        }
    }

    /// <summary>关闭流并清空当前文件名(不写日志)。</summary>
    private void CloseStreamCore()
    {
        try
        {
            _fs?.Dispose();
        }
        catch
        {
            // 关闭失败不影响状态清理
        }

        _fs = null;
        _currentFile = "";
        _eol = null;
        _lockPath = null;
    }

    /// <summary>取本次打开期间缓存的新行风格;首次调用时探测一次(空文件按 LF)。</summary>
    private string DetectNewlineCached()
    {
        if (_eol != null) return _eol;

        try
        {
            _eol = _fs!.Length > 0 ? DetectNewline(ReadAllCore()) : "\n";
        }
        catch
        {
            _eol = "\n";
        }

        return _eol;
    }

    /// <summary>把整个文件读成字符串(定位到 0,UTF-8 并识别 BOM)。</summary>
    private string ReadAllCore()
    {
        _fs!.Position = 0;
        using var reader = new StreamReader(
            _fs,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 1024,
            leaveOpen: true);
        return reader.ReadToEnd();
    }

    /// <summary>整体覆盖写回,保留原有换行风格,UTF-8 无 BOM。</summary>
    private void WriteAllCore(List<string> lines, string eol, bool ensureTrailingNewline)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            sb.Append(lines[i]);
            if (i < lines.Count - 1) sb.Append(eol);
        }
        if (ensureTrailingNewline && lines.Count > 0) sb.Append(eol);

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        _fs!.SetLength(0);
        _fs.Position = 0;
        _fs.Write(bytes, 0, bytes.Length);
        _fs.Flush();
    }

    /// <summary>按 CRLF / LF / CR 拆成物理行,等价于逐行 ReadLine 的结果。</summary>
    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];

            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') continue;   // CRLF 由 '\n' 收尾
                lines.Add(text[start..i]);
                start = i + 1;
            }
            else if (c == '\n')
            {
                var end = i > start && text[i - 1] == '\r' ? i - 1 : i;
                lines.Add(text[start..end]);
                start = i + 1;
            }
        }

        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }

    /// <summary>探测文件使用的换行风格(默认 LF)。</summary>
    private static string DetectNewline(string text)
        => text.Contains("\r\n") ? "\r\n" : "\n";
}
