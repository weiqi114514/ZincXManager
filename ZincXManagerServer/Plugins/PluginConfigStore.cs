using System; // 提供 Exception、StringComparer、Array
using System.Collections.Generic; // 提供 Dictionary、List、KeyValuePair
using System.IO; // 提供 Path、File（Directory 与路径成员同名时写全名）
using System.Text; // 提供 UTF8Encoding、StringBuilder
using ZincXManager.PluginApi; // 提供 IPluginConfig
using ZincXManagerShared.Config; // 提供 ZxmConfigSyntax
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel、LogLine。

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 一个插件的配置面：一份 <c>Config/&lt;id&gt;.ini</c>，格式照站点 config.ini，整份读进内存，写盘先落 .tmp 再换名。
/// </summary>
/// <remarks>
/// 一行一项 <c>键=值</c>，值后可以跟 <c> &amp;中文名</c>（用于配置表显示，宿主不替插件造中文名）。
/// 值一律按原样文本存取，宿主不解析成数字或布尔 —— 序列化由插件自己做。
/// 同一个插件 id 全进程只有一份内存视图（<see cref="For"/> 缓存），所以插件的
/// <c>ctx.Config</c> 与控制台 <c>config &lt;id&gt;</c> 看到的永远是同一份数据。
/// </remarks>
internal sealed class PluginConfigStore : IPluginConfig
{
    private const string TempSuffix = ".tmp"; // 写盘的中间文件后缀

    private const char Separator = '='; // 键与值的分隔符

    private static readonly object StoreMapGate = new(); // 保护下面那张缓存表
    private static readonly Dictionary<string, PluginConfigStore> Stores = new(StringComparer.Ordinal);

    private readonly string _id; // 插件 id；非法时为空串
    private readonly string _filePath; // Config/<id>.ini 的绝对路径；非法时为空串
    private readonly string _reason; // id 非法原因；合法时为空串
    private readonly object _gate = new(); // 保护内存视图与加载/写盘
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal); // 键 → 原样文本值
    private readonly Dictionary<string, string> _chinese = new(StringComparer.Ordinal); // 键 → 文件里写的中文名
    private readonly List<string> _order = new(); // 文件里的键顺序，表格照它显示
    private bool _loaded; // 已经读过盘（不管读到什么）
    private bool _writeBlocked; // 旧文件没能备份，本次不写盘，免得把作者的键抹掉

    private PluginConfigStore(string id, string filePath, string reason)
    {
        _id = id;
        _filePath = filePath;
        _reason = reason;
    }

    /// <summary>插件 id；id 非法时为空串。</summary>
    internal string Id => _id;

    /// <summary>配置文件的绝对路径；id 非法时为空串。</summary>
    internal string FilePath => _filePath;

    /// <summary>这份配置能不能用；id 非法时为 false。</summary>
    internal bool IsUsable => _reason.Length == 0;

    /// <summary>不能用的中文原因；能用时为空串。</summary>
    internal string Reason => _reason;

    /// <summary>按文件顺序给出当前的键与值（值就是文件里那段原样文本），供 <c>config &lt;id&gt;</c> 打印表格。</summary>
    internal IReadOnlyList<KeyValuePair<string, string>> Items
    {
        get
        {
            if (!IsUsable)
            {
                return Array.Empty<KeyValuePair<string, string>>();
            }

            lock (_gate)
            {
                Load();
                var items = new List<KeyValuePair<string, string>>(_order.Count);
                foreach (var key in _order)
                {
                    if (_values.TryGetValue(key, out var value))
                    {
                        items.Add(new KeyValuePair<string, string>(key, value));
                    }
                }

                return items;
            }
        }
    }

    /// <summary>取一个键的中文名（文件里写的 <c>&amp;中文名</c>）；没写返回空串。</summary>
    /// <param name="key">键名。</param>
    internal string ChineseName(string key)
    {
        if (!IsUsable || string.IsNullOrEmpty(key))
        {
            return string.Empty;
        }

        lock (_gate)
        {
            Load();
            return _chinese.TryGetValue(key, out var name) ? name : string.Empty;
        }
    }

    /// <summary>取一个插件的配置面；同一个 id 全进程复用一份内存视图。</summary>
    /// <param name="id">插件 id。</param>
    internal static PluginConfigStore For(string? id)
    {
        if (!PluginPaths.IsValidId(id, out var reason))
        {
            if (InvalidIdLogGate.Shared.TryEnter(out string suffix))
                Logger.Log(LogLevel.Warning, $"[plugin] 插件 id 非法({reason})：「{LogLine.Single(id)}」,配置面不可用{suffix}");
            return new PluginConfigStore(string.Empty, string.Empty, reason);
        }

        lock (StoreMapGate)
        {
            if (Stores.TryGetValue(id!, out var exist))
            {
                return exist;
            }

            var store = new PluginConfigStore(id!, PluginPaths.ConfigFile(id!), string.Empty);
            Stores[id!] = store;
            return store;
        }
    }

    /// <summary>读一个键；没有这个键（或配置面不可用）返回 null。</summary>
    /// <param name="key">键名，可以直接是中文。</param>
    public string? Get(string key)
    {
        if (!IsUsable || string.IsNullOrEmpty(key))
        {
            return null;
        }

        lock (_gate)
        {
            Load();
            return _values.TryGetValue(key, out var value) ? value : null;
        }
    }

    /// <summary>写一个键；<paramref name="value"/> 为 null 表示删除这个键。</summary>
    /// <param name="key">键名，可以直接是中文。</param>
    /// <param name="value">原样文本值；换行会被压成空格，免得一个值把文件拆成两行。</param>
    public void Set(string key, string? value)
    {
        if (!TrySet(key, value, out var reason))
        {
            Logger.Log(LogLevel.Warning, reason!);
        }
    }

    /// <summary>尝试写入配置；拒写时返回原因，内存和文件保持不变。</summary>
    /// <param name="key">键名。</param>
    /// <param name="value">原样文本值；null 表示删除。</param>
    /// <param name="reason">拒写原因；成功时为 null。</param>
    internal bool TrySet(string key, string? value, out string? reason)
    {
        reason = null;
        if (!IsUsable)
        {
            reason = $"[plugin:{_id}] 插件 id 非法({_reason})，配置没有写入";
            return false;
        }

        if (string.IsNullOrEmpty(key))
        {
            reason = $"[plugin:{_id}] 配置项的键名是空的，没有写入";
            return false;
        }

        var flatKey = OneLine(key);
        if (flatKey[0] is '#' or ';')
        {
            reason = $"[plugin:{_id}] 配置键不能以 # 或 ; 开头，换一个键名";
            return false;
        }
        if (flatKey.Contains(Separator) || char.IsWhiteSpace(flatKey[0])
            || char.IsWhiteSpace(flatKey[^1]))
        {
            reason = $"[plugin:{_id}] 配置键不能含 = 或首尾空白，换一个键名";
            return false;
        }
        if (value is null)
        {
            lock (_gate)
            {
                Load();
                if (!_values.Remove(flatKey))
                {
                    return true;
                }

                _order.Remove(flatKey);
                _chinese.Remove(flatKey);
                Save();
            }

            Logger.Log(LogLevel.Info, $"[plugin:{_id}] 配置项「{flatKey}」已删除");
            return true;
        }

        var flatValue = OneLine(value);
        if (ContainsMetadataShape(flatValue))
        {
            reason = $"[plugin:{_id}] 配置值含 & 或 % 元数据写法，换一个值";
            return false;
        }

        lock (_gate)
        {
            Load();
            if (!_values.ContainsKey(flatKey))
            {
                _order.Add(flatKey);
            }

            _values[flatKey] = flatValue;
            Save();
        }

        Logger.Log(LogLevel.Info, $"[plugin:{_id}] 配置项「{flatKey}」已写入 {Path.GetFileName(_filePath)}");
        return true;
    }

    /// <summary>检查会与中文名或范围标记混淆的文本形态。</summary>
    private static bool ContainsMetadataShape(string text)
    {
        // 与解析器共用判据，避免拒写规则漏掉解析器仍兼容的旧写法。
        if (ZxmConfigSyntax.FindMetaStart(text) >= 0)
        {
            return true;
        }
        if (LooksLikeLegacyHashName(text))
        {
            return true;
        }
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '%' && (index == 0 || char.IsWhiteSpace(text[index - 1])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>判断值是否会被解析成旧写法的中文名。</summary>
    internal static bool LooksLikeLegacyHashName(string value) => FindLegacyHashNameStart(value) >= 0;

    /// <summary>定位旧写法中文名，使读盘与拒写使用相同判据。</summary>
    private static int FindLegacyHashNameStart(string value)
    {
        // 只兼容末尾含汉字的名称，保留 #fff 色值与 #1 频道。
        var start = value.LastIndexOf('#');
        if (start > 0 && char.IsWhiteSpace(value[start - 1]))
        {
            foreach (var character in value[(start + 1)..])
            {
                if (character is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF')
                {
                    return start;
                }
            }
        }
        return -1;
    }

    /// <summary>把一段文本压成一行：回车换行换成空格，免得破坏一项一行的文件结构。</summary>
    /// <param name="text">原始文本。</param>
    private static string OneLine(string text) =>
        text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');

    /// <summary>读整份配置进内存；只读一次，读不动就按空配置起步。</summary>
    /// <remarks>调用方必须已持 <see cref="_gate"/>。</remarks>
    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        string text;
        try
        {
            text = File.Exists(_filePath) ? File.ReadAllText(_filePath) : string.Empty;
        }
        catch (Exception ex)
        {
            // 读不动（占用、权限）就当空配置起步，但绝不写盘，免得把现有文件盖掉
            _writeBlocked = true;
            Logger.Log(LogLevel.Error,
                $"[plugin:{_id}] 读配置文件失败 {_filePath}：{ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (text.Trim().Length == 0)
        {
            var existed = File.Exists(_filePath);
            Logger.Log(LogLevel.Info, existed
                ? $"[plugin:{_id}] 配置文件是空的，已写入默认 {Path.GetFileName(_filePath)}"
                : $"[plugin:{_id}] 没有配置文件，已写入默认 {Path.GetFileName(_filePath)}");
            Save();
            return;
        }

        Parse(text);
        Save(); // 读完立刻按规范格式回写：统一分隔符周围的空白，也顺手补回被删掉的行尾换行
    }

    /// <summary>按 <c>键=值 &amp;中文名</c> 逐行解析；读不懂的行跳过并留一条 Warn。</summary>
    /// <param name="text">文件全文。</param>
    /// <remarks>调用方必须已持 <see cref="_gate"/>。</remarks>
    private void Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';')
            {
                continue; // 空行与整行注释不算配置项
            }

            var cut = line.IndexOf(Separator, StringComparison.Ordinal);
            if (cut <= 0)
            {
                Logger.Log(LogLevel.Warning,
                    $"[plugin:{_id}] 配置第 {index + 1} 行不是「键=值」，已跳过：{line}");
                continue;
            }

            var key = line[..cut].Trim();
            if (key.Length == 0)
            {
                Logger.Log(LogLevel.Warning,
                    $"[plugin:{_id}] 配置第 {index + 1} 行的键是空的，已跳过：{line}");
                continue;
            }

            var rest = line[(cut + 1)..];
            var nameAt = FindChineseName(rest, out var value);
            if (_values.ContainsKey(key))
            {
                Logger.Log(LogLevel.Warning, $"[plugin:{_id}] 配置项「{key}」写了不止一次，按最后一次的值");
            }
            else
            {
                _order.Add(key);
            }

            _values[key] = value;
            if (nameAt.Length > 0)
            {
                _chinese[key] = nameAt;
            }
            else
            {
                _chinese.Remove(key);
            }
        }
    }

    /// <summary>从「值 &amp;中文名」里切出中文名，返回值本身。</summary>
    /// <param name="rest">等号之后那段原文。</param>
    /// <param name="value">切出来的值（两侧空白已去掉）。</param>
    /// <returns>中文名；没写返回空串。</returns>
    private static string FindChineseName(string rest, out string value)
    {
        var start = ZxmConfigSyntax.FindMetaStart(rest);
        if (start >= 0)
        {
            value = rest[..start].Trim();
            return rest[(start + 1)..].Trim();
        }

        var legacyStart = FindLegacyHashNameStart(rest);
        if (legacyStart >= 0)
        {
            value = rest[..legacyStart].Trim();
            return rest[(legacyStart + 1)..].Trim();
        }
        value = rest.Trim();
        return string.Empty;
    }

    /// <summary>把内存视图落盘：先写 .tmp，再换名盖上去。</summary>
    /// <remarks>调用方必须已持 <see cref="_gate"/>。</remarks>
    private void Save()
    {
        if (_writeBlocked)
        {
            Logger.Log(LogLevel.Error, $"[plugin:{_id}] {Path.GetFileName(_filePath)} 这次没有落盘，请手工检查");
            return;
        }

        var temp = _filePath + TempSuffix;
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                System.IO.Directory.CreateDirectory(dir);
            }

            File.WriteAllText(temp, BuildText(), new UTF8Encoding(false));
            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error,
                $"[plugin:{_id}] 写配置文件失败 {_filePath}：{ex.GetType().Name}: {ex.Message}");
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 中间文件删不掉就留着，别再往外抛：调用方是插件，不该被宿主的落盘问题打断
            }
        }
    }

    /// <summary>把内存视图拼成 config.ini 那样的文本：一行一项，值后带 <c> &amp;中文名</c>（没写就不带）。</summary>
    private string BuildText()
    {
        var sb = new StringBuilder();
        foreach (var key in _order)
        {
            if (!_values.TryGetValue(key, out var value))
            {
                continue;
            }

            _chinese.TryGetValue(key, out var name);
            sb.Append(ZxmConfigSyntax.BuildLine(key, value, name, null, null)).Append('\n');
        }

        return sb.ToString();
    }
}
