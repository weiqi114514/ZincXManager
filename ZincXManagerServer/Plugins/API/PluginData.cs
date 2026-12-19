using System; // 提供 StringComparer、OperatingSystem
using System.Collections.Concurrent; // 提供 ConcurrentDictionary
using System.Collections.Generic; // 提供 List、HashSet、KeyValuePair。
using System.Globalization; // 提供 CultureInfo、NumberStyles
using System.IO; // 提供 Path、File、FileStream
using System.Text; // 提供 UTF8Encoding、StringBuilder
using System.Threading; // 提供 Monitor、Volatile
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel
using FileDirectory = System.IO.Directory; // 避免与 Directory 属性重名

namespace ZincXManager.PluginApi;

/// <summary>键值对写入模式。</summary>
public enum Map
{
    /// <summary>删除匹配的键值对。</summary>
    Del,
    /// <summary>改写匹配的键值对，找不到时插入。</summary>
    Write
}

/// <summary>单行文本写入模式。</summary>
public enum WriteMode
{
    /// <summary>插入新行。</summary>
    NewLine,
    /// <summary>覆盖整行。</summary>
    Overwrite,
    /// <summary>追加到行尾。</summary>
    Append,
    /// <summary>插入到行首。</summary>
    Prepend,
    /// <summary>替换行内所有匹配的文本。</summary>
    Replace
}

/// <summary>在 Data/Plugin 下读写指定插件的文本文件。</summary>
public sealed class PluginData : IPluginData
{
    private const string PathOutOfRange = "PathOutOfRange";
    private const string DirectoryNotFound = "DirectoryNotFound";
    private const string FileNotFound = "FileNotFound";
    private const string ReadFailed = "ReadFailed";
    private const string WriteFailed = "WriteFailed";
    private const string WriteSucceeded = "WriteSucceeded";
    private const string ValueOutOfRange = "ValueOutOfRange";
    private const string ContentToReplaceNotFound = "ContentToReplaceNotFound";
    private const string LineIsSpace = "LineIsSpace";
    private const string SearchTextNotFound = "SearchTextNotFound";
    private const string NoIsGroup = "NoIsGroup";
    private const string GroupNotFound = "GroupNotFound";
    private const string MapNotFound = "MapNotFound";
    private const string InvalidKeyValue = "InvalidKeyValue";

    private static readonly StringComparer _pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, FileQueue> _fileQueues = new(_pathComparer);
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);
    private static readonly UTF8Encoding _utf8 = new(false);
    private static readonly char[] _invalidNameChars = Path.GetInvalidFileNameChars();

    /// <summary>返回持有文件队列的路径数，供测试验证队列在空闲时回收。</summary>
    internal static int ActiveFileQueueCount => _fileQueues.Count;

    private readonly PluginLog _logger;
    private int _oldLine;

    /// <summary>绑定插件 ID，不创建目录。</summary>
    public PluginData(string pluginId)
    {
        _logger = new PluginLog(pluginId);
        PluginId = pluginId;
        Directory = Path.Combine(AppContext.BaseDirectory, "Data", "Plugin", pluginId);
    }

    /// <summary>数据所属的插件 ID。</summary>
    public string PluginId { get; }

    /// <summary>插件数据目录的绝对路径。</summary>
    public string Directory { get; }

    /// <summary>上次成功写入或删除的最后一行，从 1 起；尚未写入时为 0。</summary>
    public int OldLine { get => Volatile.Read(ref _oldLine); private set => Volatile.Write(ref _oldLine, value); }

    /// <summary>创建空文件，需要时一并创建父目录。</summary>
    public bool CreateDat(string Name, string Directory = "/") => Create(Name, Directory, false);

    /// <summary>创建目录，需要时一并创建父目录。</summary>
    public bool CreateFolder(string Name, string Directory = "/") => Create(Name, Directory, true);

    /// <summary>读取全部文本行。</summary>
    public string[] ReadText(string Name, string Directory = "/") =>
        Read(Name, Directory, lines => lines.ToArray(), ArrayError);

    /// <summary>读取指定文本行，行号从 0 起。</summary>
    public string ReadTextLine(string Name, int Line, string Directory = "/") =>
        Read(Name, Directory, lines => Line >= 0 && Line < lines.Count
            ? lines[Line] : new Failure(ValueOutOfRange), StringError);

    /// <summary>读取首个匹配分组，返回组头行号和组内文本行。</summary>
    public string[] ReadMapGroup(string Name, string GroupName, string Directory = "/") =>
        Read(Name, Directory, lines =>
        {
            if (!FindGroup(lines, GroupName, out int start, out int end, out bool hasGroup))
                return new Failure(hasGroup ? GroupNotFound : NoIsGroup);

            string[] result = new string[end - start + 1];
            result[0] = FormatLine(start - 1);
            lines.CopyTo(start, result, 1, end - start);
            return result;
        }, ArrayError);

    /// <summary>按键读取首个匹配的值和行号。</summary>
    public string[] ReadMapValue(string Name, string Key, string Directory = "/") =>
        Read(Name, Directory, lines => FindMap(lines, Key, true), ArrayError);

    /// <summary>按值读取首个匹配的键和行号。</summary>
    public string[] ReadMapKey(string Name, string Value, string Directory = "/") =>
        Read(Name, Directory, lines => FindMap(lines, Value, false), ArrayError);

    /// <summary>按数字行号或 up、down 写入一行。</summary>
    public string WriteTextLine(string Name, string Line, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/") =>
        Update(Name, Directory, lines =>
        {
            Failure? failure = ValidateMode(Mode, ContentToReplace);
            if (failure is not null) return failure;
            if (!ParsePosition(Line, out int position)) return new Failure(ValueOutOfRange);

            if (lines.Count == 0)
            {
                lines.Add(WriteText);
                return PhysicalLine(lines, lines.Count - 1);
            }

            int index = position == 0 ? 0 : position < 0 ? lines.Count - 1 : Math.Min(position, lines.Count) - 1;
            return ApplyText(lines, index, WriteText, Mode, ContentToReplace, position == 0);
        });

    /// <summary>按原文件快照写入全部匹配行。</summary>
    public string WriteTextReplace(string Name, string SearchText, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/") =>
        Update(Name, Directory, lines =>
        {
            Failure? failure = ValidateMode(Mode, ContentToReplace);
            if (failure is not null) return failure;
            if (SearchText is null) return new Failure(SearchTextNotFound, Level: LogLevel.Warning);

            int last = -1;
            for (int index = 0; index < lines.Count; index++)
            {
                if (!lines[index].Contains(SearchText, StringComparison.Ordinal)) continue;
                failure = ApplyTextAt(lines, index, WriteText, Mode, ContentToReplace, false, out int written);
                if (failure is not null) return failure;
                last = written;
                index = written;
            }

            return last < 0 ? new Failure(SearchTextNotFound, Level: LogLevel.Warning) : PhysicalLine(lines, last);
        });

    /// <summary>按行号或 up、down 写入多行文本；数字行号指向空白行时替换该行。</summary>
    public string WriteTextMultiline(string Name, string Line, string[] WriteText, string Directory = "/") =>
        Update(Name, Directory, lines =>
        {
            if (!ParsePosition(Line, out int position)) return new Failure(ValueOutOfRange);
            if (WriteText is null || WriteText.Length == 0) return 0;

            int index = position < 0 ? lines.Count : Math.Min(position, lines.Count);
            // 类.md 的多行写入规则优先：数字行号指向空白行时在原位置写入。
            if (position > 0 && position <= lines.Count && string.IsNullOrWhiteSpace(lines[position - 1]))
            {
                index = position - 1;
                lines.RemoveAt(index);
            }
            lines.InsertRange(index, WriteText);
            return PhysicalLine(lines, index + WriteText.Length - 1);
        });

    /// <summary>写入或删除全文或指定分组内的键值对。</summary>
    public string WriteMap(string Name, Map Map, string? Key, string? Value, string? Group = null,
        string Directory = "/") =>
        Update(Name, Directory, lines => UpdateMap(lines, Map, Key, Value, Group));

    /// <summary>为指定插件创建空文件。</summary>
    public static bool CreateDat(string pluginId, string Name, string Directory = "/") =>
        ForPlugin(pluginId, data => data.CreateDat(Name, Directory), false);

    /// <summary>为指定插件创建目录。</summary>
    public static bool CreateFolder(string pluginId, string Name, string Directory = "/") =>
        ForPlugin(pluginId, data => data.CreateFolder(Name, Directory), false);

    /// <summary>读取指定插件文件的全部文本行。</summary>
    public static string[] ReadText(string pluginId, string Name, string Directory = "/") =>
        ForPlugin(pluginId, data => data.ReadText(Name, Directory), ArrayError(PathOutOfRange));

    /// <summary>读取指定插件文件的一行，行号从 0 起。</summary>
    public static string ReadTextLine(string pluginId, string Name, int Line, string Directory = "/") =>
        ForPlugin(pluginId, data => data.ReadTextLine(Name, Line, Directory), PathOutOfRange);

    /// <summary>读取指定插件文件的首个匹配分组。</summary>
    public static string[] ReadMapGroup(string pluginId, string Name, string GroupName, string Directory = "/") =>
        ForPlugin(pluginId, data => data.ReadMapGroup(Name, GroupName, Directory), ArrayError(PathOutOfRange));

    /// <summary>按键读取指定插件文件的首个匹配值与行号。</summary>
    public static string[] ReadMapValue(string pluginId, string Name, string Key, string Directory = "/") =>
        ForPlugin(pluginId, data => data.ReadMapValue(Name, Key, Directory), ArrayError(PathOutOfRange));

    /// <summary>按值读取指定插件文件的首个匹配键与行号。</summary>
    public static string[] ReadMapKey(string pluginId, string Name, string Value, string Directory = "/") =>
        ForPlugin(pluginId, data => data.ReadMapKey(Name, Value, Directory), ArrayError(PathOutOfRange));

    /// <summary>向指定插件文件写入一行。</summary>
    public static string WriteTextLine(string pluginId, string Name, string Line, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/") =>
        ForPlugin(pluginId, data => data.WriteTextLine(Name, Line, WriteText, Mode, ContentToReplace, Directory), PathOutOfRange);

    /// <summary>向指定插件文件的全部匹配行写入文本。</summary>
    public static string WriteTextReplace(string pluginId, string Name, string SearchText, string WriteText, WriteMode Mode,
        string? ContentToReplace = null, string Directory = "/") =>
        ForPlugin(pluginId, data => data.WriteTextReplace(Name, SearchText, WriteText, Mode, ContentToReplace, Directory), PathOutOfRange);

    /// <summary>向指定插件文件插入多行文本。</summary>
    public static string WriteTextMultiline(string pluginId, string Name, string Line, string[] WriteText, string Directory = "/") =>
        ForPlugin(pluginId, data => data.WriteTextMultiline(Name, Line, WriteText, Directory), PathOutOfRange);

    /// <summary>写入或删除指定插件文件的键值对。</summary>
    public static string WriteMap(string pluginId, string Name, Map Map, string? Key, string? Value, string? Group = null,
        string Directory = "/") =>
        ForPlugin(pluginId, data => data.WriteMap(Name, Map, Key, Value, Group, Directory), PathOutOfRange);

    private static T ForPlugin<T>(string pluginId, Func<PluginData, T> action, T invalid)
    {
        if (PluginStorage.IsValidId(pluginId)) return action(new PluginData(pluginId));
        if (InvalidIdLogGate.Shared.TryEnter(out string suffix))
            Logger.Log(LogLevel.Error, $"{PathOutOfRange}：插件 ID 不能用作目录名{suffix}");
        return invalid;
    }

    private bool Create(string name, string directory, bool folder) =>
        Access<bool>(name, directory, WriteFailed, path =>
        {
            if (File.Exists(path) || FileDirectory.Exists(path))
                return new Failure("目标已存在", Level: LogLevel.Info);

            if (folder) FileDirectory.CreateDirectory(path);
            else
            {
                FileDirectory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = new FileStream(path, FileMode.CreateNew);
            }
            return true;
        }, _ => false);

    private T Read<T>(string name, string directory, Func<List<string>, Result<T>> read, Func<string, T> error) =>
        Access(name, directory, ReadFailed, path => read(ReadLines(path)), error);

    private string Update(string name, string directory, Func<List<string>, Result<int>> edit) =>
        Access(name, directory, WriteFailed, path =>
        {
            List<string> lines;
            try { lines = ReadLines(path); }
            catch (Exception ex) when (PluginStorage.IsFileException(ex)) { return FromFileException(ex, ReadFailed); }

            Result<int> change = edit(lines);
            if (change.Error is { } failure) return failure;
            if (change.Value == 0) return WriteSucceeded;

            string text = lines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, lines) + Environment.NewLine;
            File.WriteAllText(path, text, _utf8);
            OldLine = change.Value;
            return WriteSucceeded;
        }, StringError);

    private T Access<T>(string name, string directory, string fallback, Func<string, Result<T>> action, Func<string, T> onError)
    {
        Result<T> result;
        if (!TryResolvePath(name, directory, out string path))
            result = new Failure(PathOutOfRange);
        else
        {
            FileQueue queue = AcquireFileQueue(path, out long ticket);
            try
            {
                queue.Enter(ticket);
                result = action(path);
            }
            catch (Exception ex) when (PluginStorage.IsFileException(ex)) { result = FromFileException(ex, fallback); }
            finally { queue.Release(path, ticket); }
        }

        // 日志目标可能再次访问本文件，不能在持有票据时调用。
        if (result.Error is not { } failure) return result.Value;
        _logger.Write(failure.Level, $"{failure.Code}：{name}{failure.Detail}");
        return onError(failure.Code);
    }

    private static FileQueue AcquireFileQueue(string path, out long ticket)
    {
        while (true)
        {
            FileQueue queue = _fileQueues.GetOrAdd(path, static _ => new FileQueue());
            if (queue.TryAcquire(out ticket)) return queue;
        }
    }

    private bool TryResolvePath(string? name, string? directory, out string path)
    {
        path = string.Empty;
        // 单个「/」是 Directory 的旧版默认值，不是文件名或系统根路径。
        string directoryValue = directory is null or "/" ? string.Empty : directory;
        if (string.IsNullOrEmpty(name) || !MakeRelative(name, out string relativeName) ||
            !MakeRelative(directoryValue, out string relativeDirectory)) return false;

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Directory));
            string prefix = root + Path.DirectorySeparatorChar;
            string parent = Path.GetFullPath(relativeDirectory.Length == 0 ? "." : relativeDirectory, prefix);
            if (!_pathComparer.Equals(Path.TrimEndingDirectorySeparator(parent), root) && !IsBelow(parent, prefix)) return false;
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relativeName, parent));
            return IsBelow(path, prefix);
        }
        catch (Exception ex) when (PluginStorage.IsFileException(ex)) { return false; }
    }

    private static bool MakeRelative(string value, out string relative)
    {
        relative = string.Empty;
        if (value.Length > 0 && (IsSeparator(value[0]) || Path.IsPathRooted(value))) return false;
        char separator = Path.DirectorySeparatorChar;
        relative = value.Replace('/', separator).Replace('\\', separator);
        if (Path.IsPathRooted(relative)) return false;
        foreach (string segment in relative.Split(separator))
        {
            if (segment.Contains(':') || segment.IndexOfAny(_invalidNameChars) >= 0 ||
                PluginStorage.IsReservedDeviceName(segment)) return false;
            // Windows 会折叠尾随点和空格，别名会绕开同路径的票据。
            if (OperatingSystem.IsWindows() && segment.Length > 0 && segment is not ("." or "..") &&
                segment[^1] is '.' or ' ') return false;
        }
        return true;
    }

    private static bool IsSeparator(char value) => value is '/' or '\\';

    private static bool IsBelow(string path, string prefix) =>
        path.Length > prefix.Length && _pathComparer.Equals(path[..prefix.Length], prefix);

    private static Failure FromFileException(Exception exception, string fallback) => new(exception switch
    {
        DirectoryNotFoundException => DirectoryNotFound,
        FileNotFoundException => FileNotFound,
        _ => fallback
    }, "：" + exception.Message);

    private static List<string> ReadLines(string path)
    {
        var lines = new List<string>();
        using var reader = new StringReader(_strictUtf8.GetString(File.ReadAllBytes(path)));
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static string[] ArrayError(string code) => [code];

    private static string StringError(string code) => code;

    private static string FormatLine(int index) => index.ToString(CultureInfo.InvariantCulture);

    // 负值只作为 down 的内部标记；int.MaxValue 仍是合法数字行号。
    private static bool ParsePosition(string? text, out int position)
    {
        text = text?.Trim();
        if (string.Equals(text, "up", StringComparison.OrdinalIgnoreCase)) { position = 0; return true; }
        if (string.Equals(text, "down", StringComparison.OrdinalIgnoreCase)) { position = -1; return true; }
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out position) && position > 0;
    }

    private static Failure? ValidateMode(WriteMode mode, string? content) =>
        mode is < WriteMode.NewLine or > WriteMode.Replace ? new Failure(ValueOutOfRange) :
        mode == WriteMode.Replace && string.IsNullOrEmpty(content) ? new Failure(ContentToReplaceNotFound) : null;

    private static Result<int> ApplyText(List<string> lines, int index, string text, WriteMode mode,
        string? content, bool insertBefore)
    {
        Failure? failure = ApplyTextAt(lines, index, text, mode, content, insertBefore, out int written);
        return failure is not null ? failure : PhysicalLine(lines, written);
    }

    private static Failure? ApplyTextAt(List<string> lines, int index, string text, WriteMode mode,
        string? content, bool insertBefore, out int written)
    {
        written = index;
        string previous = lines[index];
        if (string.IsNullOrWhiteSpace(previous))
        {
            if (mode == WriteMode.Replace) return new Failure(LineIsSpace, Level: LogLevel.Warning);
            lines[index] = text;
        }
        else if (mode == WriteMode.NewLine)
        {
            written = insertBefore ? index : index + 1;
            lines.Insert(written, text);
        }
        else
        {
            lines[index] = mode switch
            {
                WriteMode.Append => previous + text,
                WriteMode.Prepend => text + previous,
                WriteMode.Replace => previous.Replace(content!, text, StringComparison.Ordinal),
                _ => text
            };
        }
        return null;
    }

    private static int PhysicalLine(List<string> lines, int index)
    {
        int number = index + 1;
        for (int i = 0; i <= index; i++)
        {
            // 多行元素可能带原样换行；CRLF 只算一次。
            string? line = lines[i];
            if (line is null) continue;
            for (int character = 0; character < line.Length; character++)
            {
                if (line[character] == '\r' && (character + 1 == line.Length || line[character + 1] != '\n') ||
                    line[character] == '\n') number++;
            }
            if (line.EndsWith('\r') && Environment.NewLine == "\n") number--;
        }
        return number;
    }

    private static bool IsGroupHeader(string line) => line.Length >= 2 && line[0] == '[' && line[^1] == ']';

    private static bool FindGroup(List<string> lines, string? group, out int start, out int end, out bool hasGroup)
    {
        start = -1;
        end = lines.Count;
        hasGroup = false;
        string? name = group?.Trim();
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            if (!IsGroupHeader(line)) continue;
            hasGroup = true;
            if (start >= 0) { end = i; break; }
            if (string.Equals(line[1..^1].Trim(), name, StringComparison.OrdinalIgnoreCase)) start = i + 1;
        }
        return start >= 0;
    }

    private static bool TryReadMap(string line, out string key, out string value)
    {
        key = value = string.Empty;
        if (IsGroupHeader(line)) return false;
        int separator = line.IndexOf('=');
        if (separator < 0) return false;
        key = line[..separator].TrimEnd();
        value = line[(separator + 1)..].TrimStart();
        return true;
    }

    private static Result<string[]> FindMap(List<string> lines, string search, bool byKey)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (TryReadMap(lines[i], out string key, out string value) &&
                string.Equals(byKey ? key : value, search, StringComparison.Ordinal))
                return new[] { byKey ? value : key, FormatLine(i) };
        }
        return new Failure(MapNotFound);
    }

    private static Result<int> UpdateMap(List<string> lines, Map mode, string? key, string? value, string? group)
    {
        if (mode is not (Map.Write or Map.Del)) return new Failure(ValueOutOfRange);
        if (mode == Map.Write ? key is null || value is null : key is null && value is null)
            return new Failure(InvalidKeyValue);

        int start = 0, end = lines.Count;
        if (group is not null && !FindGroup(lines, group, out start, out end, out _)) return new Failure(GroupNotFound);
        int last = 0;
        if (mode == Map.Del)
        {
            for (int i = end - 1; i >= start; i--)
            {
                if (!TryReadMap(lines[i], out string foundKey, out string foundValue) ||
                    key is not null && !string.Equals(foundKey, key, StringComparison.Ordinal) ||
                    value is not null && !string.Equals(foundValue, value, StringComparison.Ordinal)) continue;
                if (last == 0) last = i + 1;
                lines.RemoveAt(i);
            }
            return last == 0 ? new Failure(MapNotFound) : last;
        }

        string pair = $"{key} = {value}";
        for (int i = start; i < end; i++)
        {
            if (!TryReadMap(lines[i], out string foundKey, out _) ||
                !string.Equals(foundKey, key, StringComparison.Ordinal)) continue;
            lines[i] = pair;
            last = i + 1;
        }
        if (last == 0)
        {
            lines.Insert(end, pair);
            last = end + 1;
        }
        return PhysicalLine(lines, last - 1);
    }

    private sealed record Failure(string Code, string? Detail = null, LogLevel Level = LogLevel.Error);

    private readonly record struct Result<T>(T Value, Failure? Error)
    {
        public static implicit operator Result<T>(T value) => new(value, null);
        public static implicit operator Result<T>(Failure error) => new(default!, error);
    }

    private sealed class FileQueue
    {
        private readonly object _gate = new();
        private long _nextTicket;
        private long _serving;
        private int _references;
        private bool _retired;
        private HashSet<long>? _abandoned;

        /// <summary>队列未退休时登记一个引用和票据。</summary>
        internal bool TryAcquire(out long ticket)
        {
            lock (_gate)
            {
                ticket = 0;
                if (_retired) return false;
                _references++;
                ticket = _nextTicket++;
                return true;
            }
        }

        /// <summary>按票据顺序进入文件操作。</summary>
        internal void Enter(long ticket)
        {
            lock (_gate)
            {
                while (ticket != _serving) Monitor.Wait(_gate);
            }
        }

        /// <summary>释放票据和引用，最后一个引用移除当前队列。</summary>
        internal void Release(string path, long ticket)
        {
            lock (_gate)
            {
                if (ticket == _serving)
                {
                    do { _serving++; }
                    while (_abandoned?.Remove(_serving) == true);
                    Monitor.PulseAll(_gate);
                }
                else
                {
                    // 等待被中断时留下不可服务的票据，下一位需要跳过它。
                    (_abandoned ??= new()).Add(ticket);
                }

                if (--_references != 0) return;
                _retired = true;
                _fileQueues.TryRemove(new KeyValuePair<string, FileQueue>(path, this));
            }
        }
    }
}
