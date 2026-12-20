using System;  // 基础类型 / 常用静态方法
using System.Collections.Generic;  // 泛型集合
using System.Linq;  // LINQ 查询
using ZincXManagerServer.Modules;  // ModuleRegistry:模块开关
using ZincXManagerShared.Config;  // ZxmConfigEntry / ZxmConfigSyntax / ZxmValueKind
using ZincXManagerShared.Logging;  // LogLevel / Logger
using ZincXManagerShared.Modules;  // ModuleCatalog:模块清单

namespace ZincXManagerServer.Command;

/// <summary>
/// config 配置模式:输入 <c>config</c> 进入,**只能改现有项,不能增删**。
///
/// <list type="bullet">
///   <item>进入时打印配置表:中文名 / 键名 / 当前值 / 类型 / 作用;</item>
///   <item>设置写 <c>&lt;键名&gt; &lt;键值&gt;</c> 或 <c>&lt;中文名&gt; &lt;键值&gt;</c>;</item>
///   <item><c>exitc</c> 退出,回到正常命令模式;</item>
///   <item>在这里输入的东西不会被当成控制台命令,也不会被当成"账号名/密码"。</item>
/// </list>
/// </summary>
internal static class ConfigMode
{
    /// <summary>分组清单指令的说明。</summary>
    internal const string HelpDescGroupList = "列出全部分组及各组配置项数量";

    /// <summary>配置模式帮助指令的说明。</summary>
    internal const string HelpDescHelp = "列出配置模式下的专属指令";

    /// <summary>配置项列表指令的说明。</summary>
    internal const string HelpDescList = "列出配置项";

    /// <summary>指定分组的配置项列表指令的说明。</summary>
    internal const string HelpDescListGroup = "列出指定分组的配置项";

    private static readonly (string Name, string Desc)[] HelpRows =
    {
        ("#grouplist", HelpDescGroupList),
        ("#help", HelpDescHelp),
        ("#list", HelpDescList),
        ("#list <分组名>", HelpDescListGroup),
    };

    /// <summary>一个配置项(只描述;读写都走 Program)。</summary>
    internal sealed class Item
    {
        public string Key { get; init; } = "";
        public string Cn { get; init; } = "";
        public string Note { get; init; } = "";
        public string Type { get; init; } = "";

        /// <summary>配置文件中的范围原文。</summary>
        public string Range { get; init; } = "";

        /// <summary>文件范围合法时优先使用，否则使用代码范围。</summary>
        public string EffectiveRange { get; init; } = "";
        public bool ReadOnly { get; init; }
        public string Group { get; init; } = "";
        public int Line { get; init; }

        /// <summary>允许把值设成空串(只对「留空 = 用默认」这类项有意义)。</summary>
        public bool AllowEmpty { get; init; }
    }

    private static readonly Dictionary<string, bool> AllowEmptyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["minversion"] = true,
        ["data-separation-list"] = true,
        ["modules"] = true,
        ["zxmmtoken"] = true,
    };

    private static readonly Dictionary<string, bool> ReadOnlyKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ozname"] = true,
        ["servercode"] = true,
        ["configver"] = true,
    };

    private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "oshash",
        "chatsecret",
        Program.KeyNetControlSecret,
        "zxmmtoken",
    };

    private static List<Item>? _items;
    private static string _stamp = "";

    /// <summary>从当前 config.ini 构建配置项快照；调用方启动时预热，交互期间不扫描文件。</summary>
    internal static IReadOnlyList<Item> Items
    {
        get
        {
            if (_items is not null && _stamp.Length > 0)
            {
                return _items;
            }

            var entries = Program.ModuleConfig?.MapGetAll() ?? Array.Empty<ZxmConfigEntry>();
            _stamp = CreateStamp(entries);
            _items = entries.Select(entry =>
            {
                var range = ZxmConfigSyntax.ParseRange(entry.RangeText) is not null
                    ? entry.RangeText
                    : Program.ConfigRange(entry.Key);
                return new Item
                {
                    Key = entry.Key,
                    Cn = string.IsNullOrEmpty(entry.Cn) ? entry.Key : entry.Cn,
                    Note = entry.Note,
                    Type = range.Length == 0 ? "" : ZxmConfigSyntax.RenderType(range, entry.Kind),
                    Range = entry.RangeText,
                    EffectiveRange = range,
                    ReadOnly = entry.Kind == ZxmValueKind.ReadOnly || ReadOnlyKeys.ContainsKey(entry.Key),
                    Group = entry.Group,
                    Line = entry.Line,
                    AllowEmpty = AllowEmptyKeys.ContainsKey(entry.Key),
                };
            }).ToList();

            return _items;
        }
    }

    private static string CreateStamp(IReadOnlyList<ZxmConfigEntry> entries)
        => $"{entries.Count}:{(entries.Count > 0 ? entries[0].GetHashCode() : 0)}";

    /// <summary>使配置快照失效；下次读取时按当前文件重建。</summary>
    internal static void Invalidate()
    {
        _stamp = "";
    }

    /// <summary>正常命令模式里的命令词:配置模式下输入这些要明确拒绝,而不是当成配置项。</summary>
    private static readonly string[] Commands =
    {
        "help", "echo", "exit", "info", "infopc", "msgdays", "srvmsgdays", "name",
        "msg", "osuser", "srv", "user", "ban", "file", "net", "config", "module",
    };

    // 是否处于配置模式。
    private static bool _active;

    /// <summary>当前是否在配置模式里。</summary>
    internal static bool Active => _active;

    /// <summary>进入配置模式并打印配置表。</summary>
    internal static void Enter()
    {
        _active = true;
        // 多行内容由 LogLayout.NewLine 从第二行开始,这里不再手工补前导换行
        Logger.Log(LogLevel.Info,
            BuildTable() + "\n" +
            "已进入配置模式:输入 <键名|中文名> <键值> 修改,输入 exitc 退出",
            LogLayout.NewLine);
    }

    /// <summary>退出配置模式。</summary>
    internal static void Exit()
    {
        _active = false;
        Logger.Log(LogLevel.Info, "已退出配置模式,回到正常命令模式");
    }

    /// <summary>配置模式里的每一行都从这里走;返回 true = 已处理(不再当命令)。</summary>
    internal static bool Handle(string line)
    {
        if (!_active)
        {
            return false;
        }

        var text = line.Trim();
        if (text.Length > 0 && text[0] == '#')
        {
            return false;
        }

        if (text.Length > 1 && text[0] == '[' && text[^1] == ']')
        {
            return false;
        }

        if (text.Length == 0)
        {
            return true;
        }

        if (text.Equals("exitc", StringComparison.OrdinalIgnoreCase))
        {
            Exit();
            return true;
        }


        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);   //拆分结果
        var name = parts.Length > 0 ? parts[0] : "";
        var value = parts.Length > 1 ? string.Join(' ', parts[1..]) : "";

        // 配置项优先(config 模式下 msgdays 之类既是命令又是配置项,按配置项处理)
        var item = Items.FirstOrDefault(i =>
            i.Key.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            i.Cn.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (item is null)
        {
            if (Array.Exists(Commands, c => c.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                Logger.Log(LogLevel.Warning,
                    $"配置模式下不能用命令 {name}:先输入 exitc 退出配置模式,再执行它");
            }
            else
            {
                Logger.Log(LogLevel.Warning,
                    $"没有这个配置项:{name}(只能改表里已有的,不能新增;输入 exitc 退出后可看配置表)");
            }

            return true;
        }

        if (item.ReadOnly)
        {
            Logger.Log(LogLevel.Warning, $"{item.Key}({item.Cn})是只读项,不能改");
            return true;
        }

        // 空值只有「留空 = 用默认」这类项允许(minversion 清空就是回到本端版本)
        if (value.Length == 0 && !item.AllowEmpty)
        {
            Logger.Log(LogLevel.Warning, "配置模式用法:<键名|中文名> <键值>;输入 exitc 退出");
            return true;
        }

        if (ModuleCatalog.Find(item.Group) is not null && (ModuleRegistry.IsDisabled(item.Group) || ModuleRegistry.IsHalf(item.Group)))
        {
            Logger.Log(LogLevel.Warning, $"分组 {item.Group} 的模块没开启，改不了；开启并重启后再试");
            return true;
        }

        if (item.Range.Length > 0 && ZxmConfigSyntax.ParseRange(item.Range) is null)
        {
            var fallback = item.EffectiveRange;
            var fallbackText = fallback.Length == 0 ? "交回业务校验" : $"按代码兜底 {fallback.TrimStart('%')} 校验";
            Logger.Log(LogLevel.Warning, $"[配置] {item.Key} 的范围「{item.Range}」写错了，{fallbackText}");
        }

        var rangeError = ZxmConfigSyntax.ValidateRange(item.EffectiveRange, value, item.Cn.Length > 0 ? item.Cn : item.Key);
        if (rangeError.Length > 0)
        {
            Logger.Log(LogLevel.Warning, $"{item.Key}({item.Cn})设置失败:{rangeError}");
            return true;
        }

        // 模块开关不在 Program 的配置表里:整份禁用名单归模块层管(module on/off 写的也是这一项)
        if (item.Key.Equals(ModuleRegistry.KeyModules, StringComparison.OrdinalIgnoreCase))
        {
            SetModules(value);
            Invalidate();
            return true;
        }

        var error = Program.SetConfigItem(item.Key, value);
        if (error.Length > 0)
        {
            Logger.Log(LogLevel.Warning, $"{item.Key}({item.Cn})设置失败:{error}");
            return true;
        }

        Invalidate();
        var actual = Program.ConfigValue(item.Key);
        var shown = actual.Length == 0 ? "" : SensitiveKeys.Contains(item.Key) ? "******" : actual;
        Logger.Log(LogLevel.Info, $"{item.Key}({item.Cn})已设置为 {(shown.Length > 0 ? shown : "空")}");
        return true;
    }

    /// <summary>按显示宽度算字符串占几列(中文算 2 列)。</summary>
    private static int DisplayWidth(string s)
    {
        var w = 0;
        foreach (var c in s) { w += c >= 0x2E80 ? 2 : 1; }
        return w;
    }

    /// <summary>按显示宽度右侧补空格。</summary>
    private static string Pad(string s, int width)
    {
        var pad = width - DisplayWidth(s);
        return pad > 0 ? s + new string(' ', pad) : s;
    }

    /// <summary>按正常帮助的格式生成配置模式指令清单。</summary>
    internal static string BuildHelp()
    {
        var lines = new List<string> { "可用命令:" };
        foreach (var row in HelpRows.OrderBy(row => row.Name, StringComparer.Ordinal))
        {
            lines.Add($"  {Pad(row.Name, 20)}{row.Desc}");
        }

        lines.Add("");
        lines.Add("输入 exitc 退出配置模式");
        return string.Join(Environment.NewLine, lines).TrimEnd('\r', '\n');
    }

    /// <summary>按配置表顺序列出可见分组及各组配置项数量。</summary>
    internal static string BuildGroupList()
    {
        var lines = OrderedGroups()
            .Where(group => !IsGroupHidden(group.Key))
            .Select(group => $"{group.Key} {group.Count()}个配置项")
            .ToList();
        return lines.Count == 0 ? "没有配置项" : string.Join(Environment.NewLine, lines);
    }

    private static IOrderedEnumerable<IGrouping<string, Item>> OrderedGroups()
        => Items
            .GroupBy(item => string.IsNullOrEmpty(item.Group) ? "zxms" : item.Group, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key.Equals("zxms", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(group => group.Min(item => item.Line));

    // 没有服务端模块类的编号（如 fn.plugin）也有分组，不能用 IsLoaded 判断是否隐藏。
    private static bool IsGroupHidden(string groupKey)
        => ModuleCatalog.Find(groupKey) is not null && (ModuleRegistry.IsDisabled(groupKey) || ModuleRegistry.IsHalf(groupKey));

    /// <summary>按配置文件分组渲染配置项；可选参数只输出指定组。</summary>
    /// <param name="groupOnly">只显示的组名；忽略大小写，空串表示未命名组。</param>
    internal static string BuildTable(string? groupOnly = null)
    {
        var groups = OrderedGroups().ToList();

        if (groupOnly is not null)
        {
            groups = groups.Where(group => group.Key.Equals(groupOnly, StringComparison.OrdinalIgnoreCase)).ToList();
            if (groups.Count == 0)
            {
                return $"没有这个分组:{groupOnly}（#list 看全部）";
            }
        }

        var lines = new List<string> { "配置项(只能改这些,不能增删):" };
        var shownGroups = 0;   //实际打出来的组数,决定「只查一组但该组被模块关掉」要不要提示
        foreach (var group in groups)
        {
            if (IsGroupHidden(group.Key))
            {
                continue;
            }

            shownGroups++;
            if (lines.Count > 1)
            {
                lines.Add("");
            }

            lines.Add($"---{group.Key}---");
            lines.Add($"  {Pad("中文名", 16)}{Pad("键名", 17)}{Pad("当前值", 34)}{Pad("类型", 18)}说明");
            lines.Add("  " + new string('-', 103));

            foreach (var item in group.OrderBy(item => item.Line))
            {
                var value = SensitiveKeys.Contains(item.Key) ? "******" : CurrentValue(item);
                lines.Add($"  {Pad(item.Cn, 16)}{Pad(item.Key, 17)}{Pad(value, 34)}{Pad(item.Type, 18)}{item.Note}");
            }

            lines.Add($"---{group.Key}-END---");
        }

        if (groupOnly is not null && shownGroups == 0)
        {
            return $"分组 {groupOnly} 的模块没开启,现在不显示:#list 看全部";
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// 配置表里显示的当前值。模块开关读 config.ini 的 modules:
    /// Program 的配置表里没有这一项,直接问它会得到空串。
    /// </summary>
    private static string CurrentValue(Item item)
    {
        if (item.Key.Equals(ModuleRegistry.KeyModules, StringComparison.OrdinalIgnoreCase))
        {
            var modules = Program.ModuleConfig?.MapGet(ModuleRegistry.KeyModules).Trim() ?? "";   //配置值
            return modules.Length > 0 ? modules : "(未配置)";
        }

        return Program.ConfigValue(item.Key);
    }

    /// <summary>
    /// 改模块开关(modules):只写 config.ini,运行期不热重载 —— 和 module on/off/half/full 写的是同一项。
    /// 值 = 逗号分隔的模块编号,项后加 :half 是半加载(只留控制台命令、客户端包一律回 err);
    /// none = 一个都不关;清空 = 下次启动按默认与旧开关重新生成。
    /// </summary>
    private static void SetModules(string value)
    {
        var config = Program.ModuleConfig;   //config.ini 句柄
        if (config is null)
        {
            Logger.Log(LogLevel.Warning, "[模块] 配置还没加载完,现在改不了模块开关");
            return;
        }

        var text = value.Trim();
        if (text.Length == 0)
        {
            config.WriteFileMap(ModuleRegistry.KeyModules, "");
            Logger.Log(LogLevel.Info, "[模块] 模块开关已清空:下次启动 ZXMS 时按默认与旧开关重新生成");
            return;
        }

        if (string.Equals(text, ModuleRegistry.NoneToken, StringComparison.OrdinalIgnoreCase))
        {
            config.WriteFileMap(ModuleRegistry.KeyModules, ModuleRegistry.NoneToken);
            Logger.Log(LogLevel.Info, "[模块] 模块开关已设为 none(一个都不关),重启 ZXMS 后生效");
            return;
        }

        //先按和启动时完全相同的规则解析(分隔符、:half 后缀、同一编号两边都有以关为准)
        var off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);    //完全关闭
        var half = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   //半加载
        ModuleModes.Parse(text, off, half);

        foreach (var rawId in off.Concat(half).ToArray())
        {
            var def = ModuleCatalog.Find(rawId);   //模块声明
            if (def is null)
            {
                Logger.Log(LogLevel.Warning, $"[模块] 没有这个模块:{rawId}(输入 exitc 退出后用 module list 看清单)");
                return;
            }

            if (def.Locked)
            {
                Logger.Log(LogLevel.Warning, $"[模块] {def.Title}({def.Id}) 是锁死的,不能关闭;这次没有写入任何改动");
                return;
            }

            //半加载的父模块关着也说不通:子模块整块都不装配了,没有"只留命令"可言
            if (half.Contains(def.Id) && def.Parent.Length > 0 && off.Contains(def.Parent))
            {
                Logger.Log(LogLevel.Warning,
                    $"[模块] 父模块「{ModuleCatalog.TitleOf(def.Parent)}」已关闭,不能把 {def.Title}({def.Id}) 设成半加载;" +
                    "这次没有写入任何改动");
                return;
            }
        }

        if (off.Count == 0 && half.Count == 0)
        {
            Logger.Log(LogLevel.Warning,
                "[模块] 用法:模块开关 <编号,...>,项后加 :half 表示半加载,或 none;例:模块开关 nav.friends,wd.bind:half");
            return;
        }

        //按模块全集顺序写,和 module on/off/half 写出来的格式保持一致
        var encoded = ModuleModes.Encode(off, half);
        config.WriteFileMap(ModuleRegistry.KeyModules, encoded);
        Logger.Log(LogLevel.Info,
            $"[模块] 模块开关已写入:{encoded}(关闭 {off.Count} 个,半加载 {half.Count} 个),重启 ZXMS 后生效");
    }
}
