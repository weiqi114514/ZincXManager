using System; // 提供 Exception、StringComparer、Array
using System.Collections.Generic; // 提供 Dictionary、List、KeyValuePair
using System.IO; // 提供 Path、File（Directory 与路径成员同名时写全名）
using System.Text; // 提供 UTF8Encoding
using System.Text.Encodings.Web; // 提供 JavaScriptEncoder
using System.Text.Json; // 提供 JsonDocument、JsonException、JsonSerializerOptions
using System.Text.Json.Nodes; // 提供 JsonNode、JsonObject、JsonValue
using ZincXManager.PluginApi; // 提供 IPluginConfig
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 一个插件的配置面：一份 <c>Config/&lt;id&gt;.json</c>，整份读进内存，写盘先落 .tmp 再换名。
/// </summary>
/// <remarks>
/// 文件就是一个扁平 JSON 对象，键可以直接写中文；宿主只负责存取与落盘，不解释任何键的含义。
/// 同一个插件 id 全进程只有一份内存视图（<see cref="For"/> 缓存），所以插件的
/// <c>ctx.Config</c> 与控制台 <c>config &lt;id&gt;</c> 看到的永远是同一份数据。
/// </remarks>
internal sealed class PluginConfigStore : IPluginConfig
{
    private const string TempSuffix = ".tmp"; // 写盘的中间文件后缀
    private const string BadSuffix = ".bad"; // 读不动的旧文件改名后缀，留证用

    /// <summary>内存里的值用它规范化：紧凑、中文不转义。</summary>
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>落盘用它：缩进、中文不转义，人打开就能读能改。</summary>
    private static readonly JsonSerializerOptions FileJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private static readonly object StoreMapGate = new(); // 保护下面那张缓存表
    private static readonly Dictionary<string, PluginConfigStore> Stores = new(StringComparer.Ordinal);

    private readonly string _id; // 插件 id；非法时为空串
    private readonly string _filePath; // Config/<id>.json 的绝对路径；非法时为空串
    private readonly string _reason; // id 非法原因；合法时为空串
    private readonly object _gate = new(); // 保护内存视图与加载/写盘
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal); // 键 → 规范化 JSON 文本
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

    /// <summary>按文件顺序给出当前的键与值（值已规范化成 JSON 文本），供 <c>config &lt;id&gt;</c> 打印表格。</summary>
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
                    if (_values.TryGetValue(key, out var json))
                    {
                        items.Add(new KeyValuePair<string, string>(key, json));
                    }
                }

                return items;
            }
        }
    }

    /// <summary>取一个插件的配置面；同一个 id 全进程复用一份内存视图。</summary>
    /// <param name="id">插件 id。</param>
    internal static PluginConfigStore For(string? id)
    {
        if (!PluginPaths.IsValidId(id, out var reason))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] 插件 id 非法({reason})：「{id}」,配置面不可用");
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
            return _values.TryGetValue(key, out var json) ? json : null;
        }
    }

    /// <summary>写一个键；<paramref name="json"/> 为 null 表示删除这个键。</summary>
    /// <param name="key">键名，可以直接是中文。</param>
    /// <param name="json">JSON 文本值；不是合法 JSON 时按字符串存。</param>
    public void Set(string key, string? json)
    {
        if (!IsUsable)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] 插件 id 非法({_reason})，配置没有写入");
            return;
        }

        if (string.IsNullOrEmpty(key))
        {
            Logger.Log(LogLevel.Warning, $"[plugin:{_id}] 配置项的键名是空的，没有写入");
            return;
        }

        if (json is null)
        {
            lock (_gate)
            {
                Load();
                if (!_values.Remove(key))
                {
                    return;
                }

                _order.Remove(key);
                Save();
            }

            Logger.Log(LogLevel.Info, $"[plugin:{_id}] 配置项「{key}」已删除");
            return;
        }

        var isJson = TryCanonicalizeJson(json, out var canonical);
        if (!isJson)
        {
            Logger.Log(LogLevel.Warning,
                $"[plugin:{_id}] 配置项「{key}」的值不是合法 JSON，已按字符串写入");
        }

        lock (_gate)
        {
            Load();
            if (!_values.ContainsKey(key))
            {
                _order.Add(key);
            }

            _values[key] = canonical;
            Save();
        }

        Logger.Log(LogLevel.Info, $"[plugin:{_id}] 配置项「{key}」已写入 {Path.GetFileName(_filePath)}");
    }

    /// <summary>把一段文本规范成 JSON 文本：能当 JSON 解析就照 JSON 收，不能就整段当字符串收。</summary>
    /// <param name="raw">原始文本。</param>
    /// <param name="canonical">规范化结果：紧凑 JSON 文本。</param>
    /// <returns>输入本身是不是合法 JSON。</returns>
    internal static bool TryCanonicalizeJson(string raw, out string canonical)
    {
        try
        {
            canonical = JsonNode.Parse(raw)?.ToJsonString(CompactJson) ?? "null";
            return true;
        }
        catch (JsonException)
        {
            canonical = JsonSerializer.Serialize(raw, CompactJson);
            return false;
        }
    }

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

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Quarantine("根节点不是 JSON 对象");
                return;
            }

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!_values.ContainsKey(property.Name))
                {
                    _order.Add(property.Name); // 同一个键出现多次时按最后一次的值，表格里也只列一行
                }

                var node = JsonNode.Parse(property.Value.GetRawText());
                _values[property.Name] = node?.ToJsonString(CompactJson) ?? "null";
            }
        }
        catch (JsonException ex)
        {
            Quarantine($"不是合法 JSON（{ex.Message}）");
        }
    }

    /// <summary>把读不动的旧文件改名留证，再按空配置起步。</summary>
    /// <param name="why">读不动的原因，写进日志。</param>
    /// <remarks>调用方必须已持 <see cref="_gate"/>。</remarks>
    private void Quarantine(string why)
    {
        var bad = _filePath + BadSuffix;
        try
        {
            File.Move(_filePath, bad, overwrite: true);
            Logger.Log(LogLevel.Warning,
                $"[plugin:{_id}] 配置文件{why}，原文件已改名成 {Path.GetFileName(bad)}，按空配置起步");
        }
        catch (Exception ex)
        {
            // 连备份都做不了就别写盘：宁可这次配置读不出来，也不能把作者写的键直接抹掉
            _writeBlocked = true;
            Logger.Log(LogLevel.Error,
                $"[plugin:{_id}] 配置文件{why}，且备份 {Path.GetFileName(bad)} 失败（{ex.GetType().Name}: {ex.Message}），本次不写盘");
            return;
        }

        _values.Clear();
        _order.Clear();
        Save();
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

    /// <summary>把内存视图拼成 JSON 文本。</summary>
    private string BuildText()
    {
        var root = new JsonObject();
        foreach (var key in _order)
        {
            if (!_values.TryGetValue(key, out var json))
            {
                continue;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(json);
            }
            catch (JsonException)
            {
                node = JsonValue.Create(json);
            }

            root[key] = node;
        }

        return root.ToJsonString(FileJson);
    }
}
