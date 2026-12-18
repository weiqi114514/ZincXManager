using System;  // 基础类型 / 常用静态方法
using System.Collections.Generic;  // 插件配置模式的键值列表
using System.Net;  // IPAddress
using System.Text;  // StringBuilder 拼多行块
using System.Text.Json;  // JsonException:值规范化失败时按字符串处理
using System.Text.Json.Nodes;  // JsonNode:把配置值还原成人看的文本
using System.Threading.Tasks;  // async / await 异步
using ZincXManagerShared.Account;  // 共享库
using System.Linq;  // LINQ 查询
using ZincXManagerShared.Command;  // 共享库
using ZincXManagerShared.Logging;  // 共享库
using ZincXManagerShared.History;  // megback 查询
using ZincXManagerShared.Login;  // 绑定关系(手动 bind / unbind 用)
using ZincXManagerShared.Network;  // 共享库
using ZincXManagerShared.Modules;  // ModuleMode:开 / 半加载 / 关 三态
using ZincXManagerShared.Security.NetGuard;  // NetGuardService、NetConnectStatus
using ZincXManagerServer.Modules;  // ModuleRegistry:模块开关(module 命令)
using ZincXManagerServer.Plugins;  // PluginRegistry:插件清单; PluginConfigStore:插件配置文件

// 与 BCL 的 TcpClient 同名,起个别名
using TcpClient = ZincXManagerShared.Network.TcpClient;

namespace ZincXManagerServer.Command;

/// <summary>
/// ZXMS 专属控制台命令 —— 共享类库里没有这些,只在本端启动时挂上去。
///
/// <para><b>挂载方式(必须在 <c>CommandHandler.Start()</c> 之前):</b></para>
/// <code>
/// var cmd = new CommandHandler();
///
/// cmd.RegisterZxmsCommands(
///     osProvider:          () => _os,
///     osTargetProvider:    () => config.MapGet("ozip") + ":" + config.MapGet("ozport"),
///     clientCountProvider: () => _server?.Connections.Count ?? 0,
///     registryProvider:    () => _server?.Registry,
///     accountProvider:     () => Accounts,
///     osReconnect:         () => ConnectOServerAsync(config));
///
/// cmd.Start();
/// </code>
/// </summary>
/// <summary>本端身份(命令层只通过它读/写这几个值,不直接碰 config)。</summary>
public sealed class ZxmsIdentity
{
    /// <summary>本端显示名(config 的 name,会下发给客户端)。</summary>
    public required Func<string> Name { get; init; }

    /// <summary>接入官方服务端用的账号名(config 的 osuser)。</summary>
    public required Func<string> User { get; init; }

    /// <summary>本实例的服务端码(32 位十六进制)。</summary>
    public required Func<string> ServerCode { get; init; }

    /// <summary>显示名与官方账号名的联动状态说明(空 = 不显示这一行)。</summary>
    public Func<string>? LinkHint { get; init; }

    /// <summary>改显示名(写 config)。</summary>
    public required Action<string> SetName { get; init; }
}

public static class ZxmsCommands
{
    /// <summary>本端服务端账号名(用户账号不能和它重名);由挂载时注入。</summary>
    private static string _serverAccountName = "";
    /// <summary>挂载 ZXMS 专属命令。</summary>
    public static void RegisterZxmsCommands(
        this CommandHandler cmd,
        Func<TcpClient?> osProvider,
        Func<string> osTargetProvider,
        Func<string> osNameProvider,
        ZxmsIdentity identity,
        Func<int> backgetCountProvider,
        Func<string, string> osMegBack,
        Func<int> clientCountProvider,
        Func<ClientRegistry?> registryProvider,
        Func<AccountStore> accountProvider,
        Func<Task> osReconnect,
        Func<string, string, Task<string>> osRename,
        Func<int, int> setMsgDays,
        Func<int, int> setSrvMsgDays,
        Func<CardInput, int> localNotice,
        Func<string, CardInput, int> localPush,
        Func<BanStore> banProvider,
        Func<WhitelistStore> whitelistProvider,
        Func<string> serverAccountNameProvider,
        Action enterConfig,
        Func<Zxmm.ZxmmApi?>? zxmmProvider = null,
        Func<TcpServer?>? serverProvider = null,
        Func<NetGuardService?>? netGuardProvider = null,
        Action? refreshChatNetPolicy = null)
    {
        // 记住本端的服务端账号名:用户账号不能和它重名(和 config 里的 osuser 同步)
        _serverAccountName = serverAccountNameProvider();

        // 账号表(给 megback p 按名字查 ID 用,也用来把玩家 ID 翻成名字)
        var accounts = accountProvider;

        // ---- ZXMM 专用通道(连不上时靠它手动重连) ----
        cmd.Register("zxmm connect", _ => CmdZxmmConnect(zxmmProvider?.Invoke()),
            "手动重连 ZXMM 专用通道(不自动重连或要立刻连时用)",
            "zxmm connect");

        cmd.Register("zxmm status", _ => CmdZxmmStatus(zxmmProvider?.Invoke()),
            "查看 ZXMM 专用通道状态",
            "zxmm status");

        // 连接表的交互式编辑:要挂/摘命令层的拦截器,所以先把 handler 交给它
        ZxmmConfigMode.Attach(cmd);

        cmd.Register("zxmm config", args => ZxmmConfigMode.Enter(args),
            "改 ZXMM 连接表(交互式:<编号|名称> 选择后逐项改)",
            "zxmm config 2");

        cmd.Register("net status", _ => CmdNetStatus(osProvider(), osTargetProvider(), osNameProvider(), clientCountProvider()),
            "查看 ZXMOS 连接与客户端接入情况",
            "net status");

        cmd.Register("net clients", _ => CmdClients(registryProvider()),
            "查看连接登记表(身份 / 账号 / 等级 / 地址 / 在线 / 收包)",
            "net clients");

        cmd.Register("net reconnect", args =>
            {
                // 故意不 await:重连可能要重试好几秒,不能把命令线程卡住
                // 注意:lambda 参数不能命名成 _ ,否则这里的 _ 会被当成参数而不是丢弃符
                _ = ReconnectAsync(osReconnect);
            },
            "断开并重新连接官方服务端",
            "net reconnect");

        cmd.Register("net close", args => CmdNetClose(serverProvider?.Invoke(), args),
            "手动断开指定连接:<连接id前8位|IP|IP:端口>",
            "net close 1a2b3c4d");

        cmd.Register("net blacklist list", args => CmdBlacklistList(netGuardProvider?.Invoke(), args),
            "列出网络黑名单", "net blacklist list");
        cmd.Register("net blacklist add", args => CmdBlacklistChange(netGuardProvider?.Invoke(), args,
                remove: false, serverProvider, refreshChatNetPolicy),
            "封禁 IP 并断开旧连接", "net blacklist add <ip>");
        cmd.Register("net blacklist remove", args => CmdBlacklistChange(netGuardProvider?.Invoke(), args, remove: true),
            "将 IP 移出网络黑名单", "net blacklist remove <ip>");

        // ---- 账号管理(和 ZXMOS 同结构:user 是命令类型) ----
        cmd.Register("user list", _ => CmdUserList(accountProvider()),
            "列出所有账号(名称 / 等级 / ID)",
            "user list");

        cmd.Register("user reg", args => CmdUserReg(accountProvider(), args),
            "新建账号:<名称> <密码> <等级>",
            "user reg <名称> <密码> <等级>   等级 = Player / LAdmin / HAdmin / System");

        cmd.Register("user del", args => CmdUserDel(accountProvider(), args),
            "删除账号:<名称或ID>",
            "user del <名称或ID>");

        cmd.Register("user rep", args => CmdUserRep(accountProvider(), args),
            "改密码:<名称或ID> <新密码>",
            "user rep <名称或ID> <新密码>");

        cmd.Register("user rel", args => CmdUserRel(accountProvider(), args),
            "改权限等级:<名称或ID> <新等级>",
            "user rel <名称或ID> <新等级>");

        RegisterBanCommands(cmd, accountProvider, banProvider);

        // ---- 白名单(通联标 = MC 玩家名 / ZXM 账号名 / ZXM 账号 ID) ----
        cmd.Register("wl add", args => CmdWhitelistAdd(whitelistProvider(), args),
            "添加白名单:wl add <通联标(MC玩家名|ZXM账号名|ZXM账号ID)>",
            "wl add XDH1234");

        cmd.Register("wl rm", args => CmdWhitelistRemove(whitelistProvider(), args),
            "删除白名单:wl rm <通联标>",
            "wl rm XDH1234");

        cmd.Register("wl on", _ => CmdWhitelistSwitch(whitelistProvider(), true),
            "开启白名单(进服先查白名单,不在就黄字踢出)",
            "wl on");

        cmd.Register("wl off", _ => CmdWhitelistSwitch(whitelistProvider(), false),
            "关闭白名单",
            "wl off");

        cmd.Register("wl", args => CmdWhitelistQuery(whitelistProvider(), args),
            "查看白名单:wl 显示全部;wl <通联标> 查这一条",
            "wl XDH1234");

        // ---- 账号绑定(手动给某个 MC 玩家绑上 ZXM 账号,或解掉) ----
        cmd.Register("bind list", args => CmdBindList(accountProvider(), args),
            "列出全部绑定;带参数时按账号ID / 账号名 / 玩家名查一条",
            "bind list [账号ID|账号名|玩家名]");

        cmd.Register("bind", args => CmdBind(accountProvider(), args),
            "手动绑定:先写账号(名称或 ID),再写 MC 玩家名",
            "bind <账号名或ID> <玩家名>");

        cmd.Register("unbind", args => CmdUnbind(accountProvider(), args),
            "解绑:MC玩家名 / ZXM账号名 / ZXM账号ID 都能用,解绑后该玩家再进服要重新走确认",
            "unbind weiqi_wq");

        // ---- 本端的服务端账号(用于接入官方服务端;和用户账号是两个东西) ----
        cmd.Register("info", _ => CmdInfo(identity, osProvider(), osTargetProvider()),
            "查看本端身份:名称 / 账号 / 服务端码 / 机器码 / 连接状态",
            "info");

        cmd.Register("name", args => CmdName(identity, args),
            "改本端显示名(会下发给客户端):name <新名称>",
            "name 锌能源子服");

        cmd.Register("osuser", args => CmdOsUser(identity, osProvider(), osRename, args),
            "改本端在官方服务端的账号名与密码(需已连上官方服务端;名字写成一样的就只改密码)",
            "osuser <新名> <新密码>");

        cmd.Register("msgdays", args =>
        {
            if (args.Length < 1 || !int.TryParse(args[0].Trim(), out var days))
            {
                Logger.Log(LogLevel.Warning, "[消息] 用法:msgdays <天数 1-365>(下发给客户端,决定它们本地留多久)");
                return;
            }

            var sent = setMsgDays(days);
            Logger.Log(LogLevel.Info, $"[消息] 本服消息保留天数已设为 {Math.Clamp(days, 1, 365)} 天,已通知 {sent} 个在线客户端");
        }, "设置本服消息保留天数(下发给客户端):msgdays <天数>", "msgdays 14");

        cmd.Register("srvmsgdays", args =>
        {
            if (args.Length < 1 || !int.TryParse(args[0].Trim(), out var days))
            {
                Logger.Log(LogLevel.Warning,
                    "[消息] 用法:srvmsgdays <天数 1-365>(本服自己存档的保留天数,补发历史消息用)");
                return;
            }

            var left = setSrvMsgDays(days);
            Logger.Log(LogLevel.Info,
                $"[消息] 本服消息存档保留天数已设为 {Math.Clamp(days, 1, 365)} 天,现存 {left} 条");
        }, "设置本服自己存档的保留天数(影响补发的历史消息):srvmsgdays <天数>", "srvmsgdays 14");

        // msg 是树指令:每个子命令单独注册,help 里分行列出,不再挤在一行
        cmd.Register("msg notice", args => CmdNotice(localNotice, args),
            "给全员发一张公告卡片(例:msg notice choice 是否同意 新协议要点见附件 是 否)",
            NoticeUsage);

        cmd.Register("msg push", args => CmdPush(localPush, args),
            "把一张卡片推给指定玩家(例:msg push relay03 info 维护通知 今晚停服 知道了)",
            PushUsage);

        cmd.Register("msg backget", args =>
        {
            // 尾部带 -os 就查官方端的记录(必须是本服账号)
            var query = args;   //查询关键字
            var wantOs = query.Length > 0 &&
                         string.Equals(query[^1], "-os", StringComparison.OrdinalIgnoreCase);
            if (wantOs)
            {
                query = query[..^1];
                var text = osMegBack(string.Join(' ', query));
                foreach (var line in text.Split('\n'))
                {
                    Logger.Log(LogLevel.Info, "[消息] " + line);
                }

                return;
            }

            // 查本服玩家返回记录(Data/MegBack.txt)
            MegBackCommand.Run(query,
                id => TitleOf(id),
                name => accounts().Find(name)?.Id ?? 0,
                id => accounts().NameOf(id),
                backgetCountProvider());
        }, "查玩家点卡片的返回记录(尾加 -os 查官方端)", MegBackCommand.Usage);



        cmd.Register("srv show", _ => CmdSrvShow(serverAccountNameProvider()),
            "查看本端接入官方服务端用的账号名",
            "srv show");

        cmd.Register("config", args =>
        {
            if (args.Length == 0)
            {
                enterConfig();
            }
            else
            {
                EnterPluginConfig(args[0]);
            }
        },
            "进入配置模式(表格:键名/中文名/作用/类型/当前值;exitc 退出;插件配置用 config <插件ID>)",
            "config | config <插件ID>");

        _ = ConfigMode.Items;
        cmd.Register("#list", args =>
        {
            var groupOnly = args.Length == 0 ? null : args[0];
            Logger.Log(LogLevel.Info, ConfigMode.BuildTable(groupOnly), LogLayout.NewLine);
        },
            ConfigMode.HelpDescList,
            "#list [分组名]");

        cmd.Register("#help", args =>
        {
            if (args.Length > 0)
            {
                Logger.Log(LogLevel.Warning, "用法:#help（不带参数）");
                return;
            }

            Logger.Log(LogLevel.Info, ConfigMode.BuildHelp(), LogLayout.NewLine);
        }, ConfigMode.HelpDescHelp, "#help");

        cmd.Register("#grouplist", args =>
        {
            if (args.Length > 0)
            {
                Logger.Log(LogLevel.Warning, "用法:#grouplist（不带参数）");
                return;
            }

            Logger.Log(LogLevel.Info, ConfigMode.BuildGroupList(), LogLayout.NewLine);
        }, ConfigMode.HelpDescGroupList, "#grouplist");

    // ---- 模块开关:只写 config.ini,运行期不热重载,改完要重启 ZXMS ----
        cmd.Register("module", args => CmdModule(args),
            "模块开关(开/半加载/关;改完要重启才生效)",
            "module list | module on|full <编号> | module half <编号> | module off <编号>");

        cmd.Register("module list", _ => CmdModuleList(),
            "列出全部模块的开关与装配状态(改完要重启才生效)",
            "module list");

        cmd.Register("module on", args => CmdModuleSwitch(args, ModuleMode.On),
            "完整打开一个模块(改完要重启才生效);父模块关着时要先打开父模块",
            "module on nav.friends");

        cmd.Register("module full", args => CmdModuleSwitch(args, ModuleMode.On),
            "把半加载的模块恢复成完整开启(改完要重启才生效)",
            "module full msg");

        cmd.Register("module half", args => CmdModuleSwitch(args, ModuleMode.Half),
            "设为半加载:客户端包一律回 err、界面入口隐藏,但控制台命令照常能用(改完要重启才生效)",
            "module half wd.bind");

        cmd.Register("module off", args => CmdModuleSwitch(args, ModuleMode.Off),
            "关闭一个模块(改完要重启才生效);锁死的模块关不掉",
            "module off nav.friends");
    }

    /// <summary>config &lt;插件ID&gt;：进该插件的配置模式；未知 id 只提示一行，立刻回到普通控制台。</summary>
    /// <param name="id">插件 id，来自命令行。</param>
    private static void EnterPluginConfig(string id)
    {
        var want = (id ?? "").Trim();
        if (want.Length == 0)
        {
            Logger.Log(LogLevel.Warning,
                "用法:config 进全局配置模式,config <插件ID> 进某个插件的配置模式(输入 plugins 看插件清单)");
            return;
        }

        var canonical = FindPluginId(want);
        if (canonical is null)
        {
            Logger.Log(LogLevel.Warning, $"没有这个插件:{want}(输入 plugins 看插件清单)");
            return;
        }

        var store = PluginConfigStore.For(canonical);
        if (!store.IsUsable)
        {
            Logger.Log(LogLevel.Warning, $"插件 {canonical} 的配置不能改:{store.Reason}");
            return;
        }

        PluginConfigMode.Enter(store);
    }

    /// <summary>按 id 找插件；找到返回清单里的规范写法，没有返回 null。</summary>
    /// <param name="id">插件 id，忽略大小写。</param>
    private static string? FindPluginId(string id)
    {
        foreach (var state in PluginRegistry.States)
        {
            if (string.Equals(state.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return state.Id;
            }
        }

        return null;
    }

    /// <summary>插件配置模式是不是开着（回显标签 [ConfigSet] 用）。</summary>
    internal static bool PluginConfigActive => PluginConfigMode.Active;

    /// <summary>把一行输入交给插件配置模式；没开着返回 false，交回正常命令分发。</summary>
    /// <param name="line">控制台读到的原始一行。</param>
    internal static bool HandlePluginConfigLine(string line) => PluginConfigMode.Handle(line);

    /// <summary>
    /// 插件配置模式：交互方式、表格版式与中文措辞照全局配置模式（<see cref="ConfigMode"/>），
    /// 作用对象换成该插件的 <c>Config/&lt;id&gt;.ini</c>。
    /// </summary>
    /// <remarks>
    /// 全局配置模式的中文名、作用、类型写在 ConfigMode 的固定项表里；插件配置没有那张表，
    /// 中文名读文件行尾的 <c> &amp;中文名</c>（旧写法 <c>#中文名</c> 兼容）、类型按值推断、作用无来源写 <c>-</c>，其余一律对齐原版。
    /// </remarks>
    private static class PluginConfigMode
    {
        private const int NameWidth = 16; // 中文名列宽（与 ConfigMode 表头一致）
        private const int KeyWidth = 17; // 键名列宽
        private const int ValueWidth = 34; // 当前值列宽
        private const int TypeWidth = 18; // 类型列宽

        private static PluginConfigStore? _store; // 正在配置的插件；null 表示没在插件配置模式

        /// <summary>是否正在插件配置模式。</summary>
        internal static bool Active => _store is not null;

        /// <summary>进入某个插件的配置模式，先打印它的配置表。</summary>
        /// <param name="store">该插件的配置面。</param>
        internal static void Enter(PluginConfigStore store)
        {
            _store = store;
            Logger.Log(LogLevel.Info,
                BuildTable(store) + "\n" +
                $"已进入插件配置模式({store.Id}):输入 <键名|中文名> <键值> 修改,输入 exitc 退出",
                LogLayout.NewLine);
        }

        /// <summary>退出插件配置模式。</summary>
        internal static void Exit()
        {
            _store = null;
            Logger.Log(LogLevel.Info, "已退出插件配置模式,回到正常命令模式");
        }

        /// <summary>处理一行输入；没在插件配置模式时返回 false。</summary>
        /// <param name="line">控制台读到的原始一行。</param>
        internal static bool Handle(string line)
        {
            var store = _store;
            if (store is null)
            {
                return false;
            }

            var text = (line ?? "").Trim();
            if (text.Length == 0)
            {
                return true;
            }

            if (string.Equals(text, "exitc", StringComparison.OrdinalIgnoreCase))
            {
                Exit();
                return true;
            }

            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var typed = parts[0]; // 人敲的键名或中文名
            var raw = parts.Length > 1 ? string.Join(' ', parts[1..]) : ""; // 键值原文,含空格

            var key = FindKey(store, typed);
            if (key is null)
            {
                // 命令名单独提示一句：把 config 当键名敲的人，多半是忘了先退出
                Logger.Log(LogLevel.Warning, Array.IndexOf(CommandWords, typed.ToLowerInvariant()) >= 0
                    ? $"配置模式下不能用命令 {typed}:先输入 exitc 退出配置模式,再执行它"
                    : $"没有这个配置项:{typed}(只能改文件里已有的键,不能新增;输入 exitc 退出后可看插件配置表)");
                return true;
            }

            if (raw.Length == 0)
            {
                Logger.Log(LogLevel.Warning, "配置模式用法:<键名|中文名> <键值>;输入 exitc 退出");
                return true;
            }

            if (store.TrySet(key, raw, out var reason))
            {
                Logger.Log(LogLevel.Info, $"{key}({store.ChineseName(key)})已设置为 {(raw.Length > 0 ? raw : "空")}");
            }
            else
            {
                Logger.Log(LogLevel.Warning, $"{key} 未写入：{reason}");
            }
            return true;
        }

        /// <summary>按键名或中文名找配置项（都忽略大小写），返回文件里那个键的原始写法。</summary>
        private static string? FindKey(PluginConfigStore store, string typed)
        {
            foreach (var item in store.Items)
            {
                if (string.Equals(item.Key, typed, StringComparison.OrdinalIgnoreCase))
                {
                    return item.Key;
                }
            }

            foreach (var item in store.Items)
            {
                string cn = store.ChineseName(item.Key);
                if (cn.Length > 0 && string.Equals(cn, typed, StringComparison.OrdinalIgnoreCase))
                {
                    return item.Key;
                }
            }

            return null;
        }

        /// <summary>插件配置表：列头、列宽与分隔线照全局配置模式，中文名与类型各自推导。</summary>
        private static string BuildTable(PluginConfigStore store)
        {
            var items = store.Items;
            var sb = new StringBuilder();
            sb.Append($"插件配置项({store.Id};只能改已有的键,不能增删):");

            if (items.Count == 0)
            {
                sb.Append('\n').Append("  (空:插件还没写过配置项)");
                return sb.ToString();
            }

            sb.Append('\n').Append("  ")
                .Append(Pad("中文名", NameWidth)).Append(Pad("键名", KeyWidth))
                .Append(Pad("当前值", ValueWidth)).Append(Pad("类型", TypeWidth)).Append("作用");
            sb.Append('\n').Append("  ").Append(new string('-', NameWidth + KeyWidth + ValueWidth + TypeWidth + 2));
            foreach (var item in items)
            {
                sb.Append('\n').Append("  ")
                    .Append(Pad(store.ChineseName(item.Key), NameWidth))
                    .Append(Pad(item.Key, KeyWidth))
                    .Append(Pad(Clip(item.Value, ValueWidth), ValueWidth))
                    .Append(Pad(TypeOf(item.Value), TypeWidth))
                    .Append("-"); // 作用：插件配置没有这项来源，留一个占位符
            }

            return sb.ToString();
        }

        /// <summary>按值推断类型：纯数字 → 数字，1/0 或 true/false → 开关，其余 → 字符串。</summary>
        private static string TypeOf(string value)
        {
            if (long.TryParse(value, out _))
            {
                return "数字";
            }

            if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "1", StringComparison.Ordinal)
                || string.Equals(value, "0", StringComparison.Ordinal))
            {
                return "开关";
            }

            return "字符串";
        }

        /// <summary>显示宽度：全角算两格，半角算一格。</summary>
        private static int DisplayWidth(string s)
        {
            var w = 0;
            foreach (var c in s)
            {
                w += c >= 0x2E80 ? 2 : 1;
            }

            return w;
        }

        /// <summary>按显示宽度右侧补空格。</summary>
        private static string Pad(string s, int width)
        {
            var pad = width - DisplayWidth(s);
            return pad > 0 ? s + new string(' ', pad) : s;
        }

        /// <summary>按显示宽度截断，超出部分用「…」收尾。</summary>
        private static string Clip(string s, int width)
        {
            if (DisplayWidth(s) <= width)
            {
                return s;
            }

            var sb = new StringBuilder();
            var used = 0;
            foreach (var c in s)
            {
                var w = c >= 0x2E80 ? 2 : 1;
                if (used + w > width - 1)
                {
                    break;
                }

                sb.Append(c);
                used += w;
            }

            return sb.Append('…').ToString();
        }
    }

    /// <summary>控制台命令的首词 —— 用来判断"这行输入其实是命令,不是账号名/密码"。</summary>
    private static readonly string[] CommandWords =
    {
        "help", "echo", "exit", "info", "infopc", "msgdays", "srvmsgdays", "name",
        "msg", "osuser", "srv", "user", "ban", "file", "net", "config", "exitc", "module",
    };

    /// <summary>这行输入看起来像控制台命令吗(像的话就不该被当成账号名 / 密码收下)。</summary>
    internal static bool LooksLikeConsoleCommand(string text)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        var first = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();   //拆分结果
        return Array.IndexOf(CommandWords, first) >= 0;
    }

    /// <summary>ban add &lt;user|ip|machine&gt; &lt;值&gt; [perm|30d|12h] [原因]</summary>
    private static void CmdBanAdd(BanStore bans, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[封禁] 用法:ban add <user|ip|machine> <值> [perm|30d|12h] [原因]");
            return;
        }

        if (!BanStore.TryParseDuration(args.Length > 2 ? args[2] : "perm", out var duration, out var err))
        {
            Logger.Log(LogLevel.Warning, "[封禁] " + err);
            return;
        }

        var reason = args.Length > 3 ? string.Join(' ', args[3..]) : "未填写";
        Logger.Log(LogLevel.Info, bans.Add(args[0], args[1], duration, reason, out var error)
            ? $"[封禁] 已封 {args[0]}={args[1]}({(duration is null ? "永久" : "限时")})"
            : "[封禁] 失败:" + error);
    }

    /// <summary>ban user &lt;名称或ID&gt; [perm|30d] [原因] [--ip] [--machine]</summary>
    private static void CmdBanUser(AccountStore store, BanStore bans, string[] args)
    {
        if (args.Length < 1)
        {
            Logger.Log(LogLevel.Warning, "[封禁] 用法:ban user <名称或ID> [perm|30d] [原因] [--ip] [--machine]");
            return;
        }

        var account = store.FindByKey(args[0]);
        if (account is null)
        {
            Logger.Log(LogLevel.Warning, "[封禁] 没有这个账号:" + args[0]);
            return;
        }

        var flags = args.Where(a => a.StartsWith("--")).ToArray();
        var plain = args.Where(a => !a.StartsWith("--")).ToArray();
        var durationText = plain.Length > 1 ? plain[1] : "perm";

        if (!BanStore.TryParseDuration(durationText, out var duration, out var err))
        {
            Logger.Log(LogLevel.Warning, "[封禁] " + err);
            return;
        }

        var reason = plain.Length > 2 ? string.Join(' ', plain[2..]) : "未填写";
        bans.Add("user", account.Name, duration, reason, out _);
        Logger.Log(LogLevel.Info, $"[封禁] 已封账号 {account.Name}");

        if (flags.Contains("--ip") && account.LastIp.Length > 0)
        {
            bans.Add("ip", account.LastIp, duration, reason, out _);
            Logger.Log(LogLevel.Info, $"[封禁] 连坐 IP {account.LastIp}");
        }

        if (flags.Contains("--machine") && account.Machine.Length > 0)
        {
            bans.Add("machine", account.Machine, duration, reason, out _);
            Logger.Log(LogLevel.Info, $"[封禁] 连坐机器码 {account.Machine}");
        }
    }

    /// <summary>srv show:本端服务端账号</summary>
    private static void CmdSrvShow(string name)
    {
        if (name.Length == 0)
        {
            Logger.Log(LogLevel.Info,
                "[服务端账号] 还没注册;连上官方服务端时会自动注册,之后可以用 osuser <新名> <新密码> 改名或改密码");
            return;
        }

        Logger.Log(LogLevel.Info, $"[服务端账号] 本端接入官方服务端用的账号:{name}");

        // 以前有人在"账号名"提问里输了命令,结果账号就叫 srv show —— 这里顺手提示怎么改
        if (LooksLikeConsoleCommand(name) || name.Contains(' '))
        {
            Logger.Log(LogLevel.Warning,
                "[服务端账号] 这个名字像是误输入(像命令 / 带空格);要改:osuser <新名> <新密码>(会先问官方端同意)");
        }
    }


    // ---------- module:模块开关 ----------

    /// <summary>module 用法提示(缺参数 / 不认识的子命令时用)。</summary>
    private static void CmdModuleUsage()
    {
        Logger.Log(LogLevel.Warning,
            "[模块] 用法:module list(看清单) / module on|full <编号>(完整开启) / " +
            "module half <编号>(半加载:只留控制台命令,客户端包一律回 err) / module off <编号>(关闭);" +
            "改完要重启 ZXMS 才生效");
    }

    /// <summary>module:单独输入等同 module list,也接 list / on / full / half / off 的直写形式。</summary>
    /// <param name="args">子命令与参数,如 ["list"] / ["half","msg"]。</param>
    private static void CmdModule(string[] args)
    {
        if (args.Length == 0)
        {
            CmdModuleList();
            return;
        }

        var sub = args[0].Trim();
        if (sub.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            CmdModuleList();
            return;
        }

        if (sub.Equals("on", StringComparison.OrdinalIgnoreCase) ||
            sub.Equals("full", StringComparison.OrdinalIgnoreCase))
        {
            CmdModuleSwitch(args[1..], ModuleMode.On);
            return;
        }

        if (sub.Equals("half", StringComparison.OrdinalIgnoreCase))
        {
            CmdModuleSwitch(args[1..], ModuleMode.Half);
            return;
        }

        if (sub.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            CmdModuleSwitch(args[1..], ModuleMode.Off);
            return;
        }

        CmdModuleUsage();
    }

    /// <summary>module list:整块打印 ModuleRegistry.Describe()(64 项,一行一条)。</summary>
    private static void CmdModuleList()
    {
        Logger.Log(LogLevel.Info, ModuleRegistry.Describe());
    }

    /// <summary>
    /// module on / full / half / off:只写 config.ini 里的 modules 名单,不碰运行期状态;
    /// 校验(编号是否存在、是否锁死、父模块是否关着)全在 ModuleRegistry.SetMode 里做。
    /// </summary>
    /// <param name="args">第一个参数是模块编号。</param>
    /// <param name="mode">要设成的三态。</param>
    private static void CmdModuleSwitch(string[] args, ModuleMode mode)
    {
        if (args.Length < 1 || args[0].Trim().Length == 0)
        {
            CmdModuleUsage();
            return;
        }

        var config = Program.ModuleConfig;   //config.ini 句柄
        if (config is null)
        {
            Logger.Log(LogLevel.Warning, "[模块] 配置还没加载完,现在改不了开关;这个设置改完要重启 ZXMS 才生效");
            return;
        }

        var (ok, message) = ModuleRegistry.SetMode(config, args[0].Trim(), mode);
        Logger.Log(ok ? LogLevel.Info : LogLevel.Warning, message);
    }


    /// <summary>手动重连 ZXMM 通道</summary>
    private static void CmdZxmmConnect(Zxmm.ZxmmApi? api)
    {
        if (api is null)
        {
            Logger.Log(LogLevel.Warning, "[ZXMM] 还没初始化(启动流程没走到),等启动完再试");
            return;
        }

        api.Reconnect();
        Logger.Log(LogLevel.Info, "[ZXMM] 已手动触发重连");
    }

    /// <summary>看 ZXMM 通道状态</summary>
    private static void CmdZxmmStatus(Zxmm.ZxmmApi? api)
    {
        if (api is null)
        {
            Logger.Log(LogLevel.Info, "[ZXMM] 未初始化");
            return;
        }

        var state = api.Connected
            ? "已连接"
            : api.AutoReconnect
                ? $"未连接,每 {api.ReconnectText}重连一次"
                : "未连接,不自动重连(用 zxmm connect)";
        Logger.Log(LogLevel.Info, $"[ZXMM] 专用通道:{state}");
    }

    /// <summary>列绑定:不带参数全列,带参数按 ID/账号名/玩家名 查一条</summary>
    private static void CmdBindList(AccountStore accounts, string[] args)
    {
        var query = args.Length > 0 ? args[0].Trim() : "";
        if (query.Length == 0)
        {
            var binds = LoginStore.AllBinds();   //全部绑定
            if (binds.Count == 0)
            {
                Logger.Log(LogLevel.Info, "[绑定] 无绑定信息(玩家进服会被踢并拿到绑定码)");
                return;
            }

            Logger.Log(LogLevel.Info, $"[绑定] 共 {binds.Count} 条:");
            foreach (var pair in binds.OrderBy(p => p.Key))
            {
                var name = accounts.FindById(pair.Key)?.Name ?? "?";   //账号名
                Logger.Log(LogLevel.Info, $"  玩家 {pair.Value}  ↔  账号 {name}(ID {pair.Key})");
            }

            return;
        }

        // 单条查询:账号名 → 账号 ID → 玩家名
        var accountId = accounts.Find(query)?.Id ?? 0;   //账号ID
        if (accountId <= 0 && int.TryParse(query, out var byId))   //byId 当ID解析
        {
            accountId = accounts.FindById(byId)?.Id ?? 0;
        }

        if (accountId <= 0)
        {
            accountId = LoginStore.AccountOf(query);
        }

        if (accountId <= 0)
        {
            Logger.Log(LogLevel.Info, $"[绑定] 无绑定信息:{query} 既不是账号名/ID,也不是已绑定的玩家名");
            return;
        }

        var accountName = accounts.FindById(accountId)?.Name ?? "?";   //账号名
        var playerNames = LoginStore.PlayersOf(accountId);             //这个账号名下的玩家

        if (playerNames.Count == 0)
        {
            Logger.Log(LogLevel.Info, $"[绑定] 无绑定信息:账号 {accountName}(ID {accountId}) 没有绑定任何玩家");
            return;
        }

        Logger.Log(LogLevel.Info, $"[绑定] 账号 {accountName}(ID {accountId})  ↔  {playerNames.Count} 个玩家:");
        foreach (var playerName in playerNames)
        {
            Logger.Log(LogLevel.Info, $"  玩家 {playerName}");
        }
    }

    /// <summary>绑定:先账号(名或 ID),再玩家名</summary>
    private static void CmdBind(AccountStore accounts, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[绑定] 用法:bind <账号名或ID> <玩家名>    例:bind localplayer weiqi_wq");
            return;
        }

        var key = args[0].Trim();
        var player = args[1].Trim();   //玩家名

        // 账号名或 ID 都行:先按名字找,找不到再当 ID
        var account = accounts.Find(key);
        if (account is null && int.TryParse(key, out var byId))
        {
            account = accounts.FindById(byId);
        }

        if (account is null)
        {
            Logger.Log(LogLevel.Warning, $"[绑定] 没有账号 {key}(名称或 ID 都行,可用 user list 查)");
            return;
        }

        // 一个玩家只能绑一个账号;一个账号最多绑 bindmax 个(config 里配)
        var limitError = LoginStore.CheckBindLimit(account.Id, player, Program.BindMax);   //预检结果
        if (limitError.Length > 0)
        {
            Logger.Log(LogLevel.Warning, "[绑定] " + limitError);
            return;
        }

        if (LoginStore.Bind(account.Id, player, Program.BindMax, out var error))
        {
            LoginStore.Log($"[手动绑定] 玩家 {player} ↔ 账号 {account.Name}(ID {account.Id})");
            Logger.Log(LogLevel.Info, $"[绑定] 成功:{player} ↔ {account.Name}(ID {account.Id}),该账号名下共 {LoginStore.BindCount(account.Id)} 个玩家");
        }
        else
        {
            Logger.Log(LogLevel.Warning, "[绑定] 失败:" + error);
        }
    }

    /// <summary>
    /// 解绑:MC 玩家名 / ZXM 账号名 / ZXM 账号 ID 都能当参数。
    /// 先按玩家名精确找(输入的是玩家名就解这个玩家),找不到再按账号名、账号 ID(那种情况解掉该账号名下全部)。
    /// </summary>
    private static void CmdUnbind(AccountStore accounts, string[] args)
    {
        if (args.Length < 1)
        {
            Logger.Log(LogLevel.Warning, "[绑定] 用法:unbind <MC玩家名|ZXM账号名|ZXM账号ID>    例:unbind weiqi_wq / unbind testuser / unbind 5");
            return;
        }

        var key = args[0].Trim();

        // ① 玩家名(MC 账号名称):绑定表里这个玩家归哪个账号 —— 只解这一个
        var ownerId = LoginStore.AccountOf(key);
        if (ownerId > 0)
        {
            var ownerName = accounts.FindById(ownerId)?.Name ?? "?";   //账号名
            if (!LoginStore.Unbind(ownerId, key, out var one))
            {
                Logger.Log(LogLevel.Warning, $"[绑定] 解绑失败:{key} 不在账号 {ownerName}(ID {ownerId}) 名下");
                return;
            }

            // 解绑必须立刻生效:持久登录表里的"已信任"记录一起删掉
            LoginStore.RemovePersistentLogin(one);
            LoginStore.Log($"[手动解绑] 玩家 {one} ↔ 账号 {ownerName}(ID {ownerId})");
            Logger.Log(LogLevel.Info, $"[绑定] 已解绑:{one} ↔ {ownerName}(ID {ownerId});该账号还剩 {LoginStore.BindCount(ownerId)} 个玩家");
            Logger.Log(LogLevel.Info, "[绑定] 该玩家再进服会重新走确认流程");
            return;
        }

        // ② ZXM 账号名(ZM 账号名称) ③ ZXM 账号 ID —— 这两种是"按账号解",解掉名下全部并逐个说明
        var accountId = accounts.Find(key)?.Id ?? 0;
        if (accountId <= 0 && int.TryParse(key, out var byId))
        {
            accountId = accounts.FindById(byId)?.Id ?? 0;
        }

        if (accountId <= 0)
        {
            Logger.Log(LogLevel.Warning,
                $"[绑定] 找不到 {key}:既不是已绑定的 MC 玩家名,也不是 ZXM 账号名 / 账号 ID(可用 bind list 查)");
            return;
        }

        var accountName = accounts.FindById(accountId)?.Name ?? "?";   //账号名
        var removed = LoginStore.UnbindAll(accountId);                  //解掉的全部玩家
        if (removed.Count == 0)
        {
            Logger.Log(LogLevel.Warning, $"[绑定] 账号 {accountName}(ID {accountId}) 没有绑定记录");
            return;
        }

        foreach (var player in removed)
        {
            LoginStore.RemovePersistentLogin(player);
            LoginStore.Log($"[手动解绑] 玩家 {player} ↔ 账号 {accountName}(ID {accountId})");
            Logger.Log(LogLevel.Info, $"[绑定] 已解绑:{player} ↔ {accountName}(ID {accountId})");
        }

        Logger.Log(LogLevel.Info, $"[绑定] 这些玩家再进服会重新走确认流程(共 {removed.Count} 个)");
    }

    /// <summary>加白名单条目(通联标:MC 玩家名 / ZXM 账号名 / ZXM 账号 ID)。</summary>
    private static void CmdWhitelistAdd(WhitelistStore whitelist, string[] args)
    {
        if (args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            Logger.Log(LogLevel.Warning, "[白名单] 用法:wl add <MC玩家名|ZXM账号名|ZXM账号ID>");
            return;
        }

        var key = args[0].Trim();
        if (whitelist.Add(key, out var error))
        {
            Logger.Log(LogLevel.Info, $"[白名单] 已添加:{key}(当前 {whitelist.All.Length} 条)");
        }
        else
        {
            Logger.Log(LogLevel.Warning, "[白名单] 添加失败:" + error);
        }
    }

    /// <summary>删白名单条目。</summary>
    private static void CmdWhitelistRemove(WhitelistStore whitelist, string[] args)
    {
        if (args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            Logger.Log(LogLevel.Warning, "[白名单] 用法:wl rm <MC玩家名|ZXM账号名|ZXM账号ID>");
            return;
        }

        var key = args[0].Trim();
        if (whitelist.Remove(key))
        {
            Logger.Log(LogLevel.Info, $"[白名单] 已删除:{key}(当前 {whitelist.All.Length} 条)");
        }
        else
        {
            Logger.Log(LogLevel.Warning, $"[白名单] 没有这条:{key}");
        }
    }

    /// <summary>开 / 关白名单。</summary>
    private static void CmdWhitelistSwitch(WhitelistStore whitelist, bool on)
    {
        whitelist.SetEnabled(on);
        Logger.Log(LogLevel.Info, on
            ? $"[白名单] 已开启(进服会先查白名单,共 {whitelist.All.Length} 条)"
            : "[白名单] 已关闭(不再检查)");
    }

    /// <summary>查看白名单:不带参数显示开关与全部条目;带通联标时只查这一条。</summary>
    private static void CmdWhitelistQuery(WhitelistStore whitelist, string[] args)
    {
        var list = whitelist.All;

        if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
        {
            var key = args[0].Trim();
            var hit = whitelist.Contains(key);
            Logger.Log(LogLevel.Info,
                $"[白名单] 查询 {key}:{(hit ? "在白名单里" : "不在白名单里")}" +
                $"(开关:{(whitelist.Enabled ? "开启" : "关闭")},总共 {list.Length} 条)");
            return;
        }

        Logger.Log(LogLevel.Info, $"[白名单] 状态:{(whitelist.Enabled ? "开启" : "关闭")},共 {list.Length} 条");

        if (list.Length == 0)
        {
            Logger.Log(LogLevel.Info, "[白名单] 空(用 wl add <通联标> 添加)");
            return;
        }

        foreach (var item in list)
        {
            Logger.Log(LogLevel.Info, "  " + item);
        }
    }

    /// <summary>注册封禁命令(ban add / user / del / purge / list)</summary>
    private static void RegisterBanCommands(CommandHandler cmd, Func<AccountStore> accountProvider, Func<BanStore> banProvider)
    {
        cmd.Register("ban add", args => CmdBanAdd(banProvider(), args),
            "封禁:ban add <user|ip|machine> <值> [perm|30d|12h|30m] [原因]",
            "ban add ip 1.2.3.4 7d 刷屏");

        cmd.Register("ban user", args => CmdBanUser(accountProvider(), banProvider(), args),
            "封账号(可连坐它的 IP / 机器码):ban user <名称或ID> [时长] [原因] [--ip] [--machine]",
            "ban user tester 30d 开挂 --ip --machine");

        cmd.Register("ban del", args => CmdBanDel(banProvider(), args),
            "解封(带 confirm 才真删):ban del <user|ip|machine> <值> [confirm]",
            "ban del ip 1.2.3.4 confirm");

        cmd.Register("ban purge", args => CmdBanPurge(banProvider(), args),
            "清理某类封禁(带 confirm 才真删):ban purge <user|ip|machine> [confirm]",
            "ban purge machine confirm");

        cmd.Register("ban list", _ => CmdBanList(banProvider()),
            "查看封禁列表",
            "ban list");
    }

    /// <summary>ban purge:按类型清掉某类封禁记录(其它类型一条不动)。不带 confirm 只预览,一条都不删。</summary>
    private static void CmdBanPurge(BanStore bans, string[] args)
    {
        if (args.Length < 1)
        {
            Logger.Log(LogLevel.Warning, "[封禁] 用法:ban purge <user|ip|machine> 或 ban purge <user|ip|machine> confirm");
            return;
        }

        var kind = args[0].Trim().ToLowerInvariant();   // 要清理的类型
        if (kind is not ("user" or "ip" or "machine"))
        {
            Logger.Log(LogLevel.Warning, "[封禁] 用法:ban purge <user|ip|machine> 或 ban purge <user|ip|machine> confirm");
            return;
        }

        // 第二个词必须是 confirm 才真删;没写或写成别的都只预览(不可撤销的操作不给一次机会就执行)
        var confirmed = args.Length >= 2 && args[1].Trim().Equals("confirm", StringComparison.OrdinalIgnoreCase);

        if (!confirmed)
        {
            var count = bans.CountKind(kind);   // 这一类有多少条(含已过期,PurgeKind 也按这个口径删)
            if (count == 0)
            {
                Logger.Log(LogLevel.Info, $"[封禁] 没有 {kind} 类记录,无需清理");
                return;
            }

            var total = bans.StoredCount;   // 全部类型的条数(含已过期)
            LogBlock(
                $"[封禁] 将要清理 {kind} 类记录 {count} 条(共 {total} 条,剩余 {total - count} 条)\n" +
                $"[封禁] 此操作不可撤销。确认请再执行:ban purge {kind} confirm");
            return;
        }

        var before = bans.StoredCount;   // 清理前的总条数(含已过期)
        var removed = bans.PurgeKind(kind);   // 清掉的条数
        if (removed == 0)
        {
            Logger.Log(LogLevel.Info, $"[封禁] 没有 {kind} 类记录,无需清理");
            return;
        }

        var left = bans.StoredCount;   // 清理后剩下的条数
        Logger.Log(LogLevel.Info, $"[封禁] 已清理 {kind} 类记录 {removed} 条(共 {before} 条,剩余 {left} 条)");
    }

    /// <summary>ban del:删掉一条封禁(按类型 + 值)。不带 confirm 只预览,不删。</summary>
    private static void CmdBanDel(BanStore bans, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[封禁] 用法:ban del <user|ip|machine> <值> 或 ban del <user|ip|machine> <值> confirm");
            return;
        }

        var kind = args[0].Trim().ToLowerInvariant();   // 记录类型
        var value = args[1].Trim();                     // 被封的值

        // 先找这一条:不存在就没必要确认,直接回"没有这条封禁记录"
        var hit = bans.All.FirstOrDefault(b => string.Equals(b.Kind, kind, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Value, value, StringComparison.OrdinalIgnoreCase));
        if (hit is null)
        {
            Logger.Log(LogLevel.Info, "[封禁] 没有这条封禁记录");
            return;
        }

        // 第三个词必须是 confirm 才真删;没写或写成别的都只预览
        var confirmed = args.Length >= 3 && args[2].Trim().Equals("confirm", StringComparison.OrdinalIgnoreCase);
        if (!confirmed)
        {
            LogBlock(
                $"[封禁] 将要解封 {hit.Kind}={hit.Value}   剩余 {hit.Remain}   原因:{hit.Reason}\n" +
                $"[封禁] 确认请再执行:ban del {hit.Kind} {hit.Value} confirm");
            return;
        }

        Logger.Log(LogLevel.Info, bans.Remove(kind, value)
            ? $"[封禁] 已解封 {kind}={value}"
            : "[封禁] 没有这条封禁记录");
    }

    /// <summary>ban list:列出当前所有封禁及剩余时间(整块一次输出)。</summary>
    private static void CmdBanList(BanStore bans)
    {
        var all = bans.All;
        if (all.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[封禁] 列表为空");
            return;
        }

        // 一条记录一行,先拼成一个块再打:每条各打一条日志会把多行信息散成一堆带时间戳的行
        var sb = new StringBuilder();
        sb.Append($"[封禁] 共 {all.Count} 条");
        foreach (var b in all)
        {
            sb.Append('\n').Append($"[封禁] {b.Kind,-8} {b.Value,-20} 剩余 {b.Remain,-12} 原因:{b.Reason}");
        }

        LogBlock(sb.ToString());
    }

    /// <summary>net status:打印当前网络状态(连接状态、目标地址与名称、接入的客户端数)</summary>
    private static void CmdNetStatus(TcpClient? os, string target, string osName, int clientCount)
    {
        var osState = os is null
            ? "未连接"
            : os.IsConnected ? "已连接" : "已断开(对象还在,可 net reconnect)";

        // 名称是官方服务端在连接时下发的(2001),没收到就只显示地址
        var name = osName.Length > 0 ? $"(名称:{osName})" : "(名称:未收到)";

        LogBlock(
            $"[网络] ZXMOS  {osState}\n" +
            $"[网络] 目标    {target} {name}\n" +
            $"[网络] 已接入客户端 {clientCount} 个");
    }

    /// <summary>多行信息整块输出:第一行只放日志信息,内容从第二行开始。</summary>
    private static void LogBlock(string text) => Logger.Log(LogLevel.Info, text, LogLayout.NewLine);

    private static void CmdBlacklistList(NetGuardService? guard, string[] args)
    {
        if (args.Length != 0)
        {
            Logger.Log(LogLevel.Warning, "[网络] 用法：net blacklist list");
            return;
        }

        if (guard is null)
        {
            Logger.Log(LogLevel.Warning, "[网络] 网络守卫未启动，启动后重试");
            return;
        }

        var blacklist = guard.ListBlacklist();
        if (blacklist.Count == 0)
            Logger.Log(LogLevel.Info, "[网络] 网络黑名单为空");
        else
            LogBlock("[网络] 网络黑名单\n" + string.Join('\n', blacklist));
    }

    private static void CmdBlacklistChange(NetGuardService? guard, string[] args, bool remove,
        Func<TcpServer?>? serverProvider = null, Action? refreshChatNetPolicy = null)
    {
        if (args.Length != 1)
        {
            var verb = remove ? "remove" : "add";
            Logger.Log(LogLevel.Warning, $"[网络] 用法：net blacklist {verb} <ip>");
            return;
        }

        if (guard is null)
        {
            Logger.Log(LogLevel.Warning, "[网络] 网络守卫未启动，启动后重试");
            return;
        }

        var result = remove ? guard.RemoveManual(args[0]) : guard.AddManual(args[0]);
        var level = LogLevel.Info;
        string message;
        switch (result.Status)
        {
            case NetConnectStatus.Added:
            case NetConnectStatus.AlreadyExists:
                message = result.Status == NetConnectStatus.Added
                    ? $"已加入网络黑名单：{result.Address}"
                    : $"网络黑名单已有该 IP：{result.Address}";
                if (serverProvider?.Invoke() is { } server && IPAddress.TryParse(result.Address, out var address))
                    _ = Task.Run(() => DisconnectBlacklistedIpAsync(server, address));

                // 新增已由守卫通知；重复封禁仍要让聊天宿主重新断开连接。
                if (result.Status == NetConnectStatus.AlreadyExists) refreshChatNetPolicy?.Invoke();
                break;
            case NetConnectStatus.Removed:
                message = $"已移出网络黑名单：{result.Address}";
                break;
            case NetConnectStatus.NotFound:
                message = $"网络黑名单没有该 IP：{result.Address}";
                break;
            case NetConnectStatus.InvalidAddress:
                level = LogLevel.Warning;
                message = "IP 无效，请填写 IPv4 或 IPv6 地址";
                break;
            default:
                level = LogLevel.Error;
                message = "保存 NetConnect.dat 失败，请检查写入权限";
                break;
        }

        Logger.Log(level, $"[网络] {message}");
    }

    private static async Task DisconnectBlacklistedIpAsync(TcpServer server, IPAddress address)
    {
        try
        {
            await server.CloseConnectionsByIpAsync(address, null, "网络黑名单");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[网络] 断开黑名单连接失败：{address}，{ex.Message}");
        }
    }

    /// <summary>net clients:打印连接登记表(表格格式由共享库统一生成)</summary>
    private static void CmdClients(ClientRegistry? registry)
    {
        if (registry is null || registry.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[网络] 当前没有客户端接入");
            return;
        }

        LogBlock(registry.ToTable("[网络] "));
    }

    /// <summary>net close &lt;关键字&gt;:手动断开一条连接(踢掉扫描器、卡死的客户端)。</summary>
    private static void CmdNetClose(TcpServer? server, string[] args)
    {
        if (server is null)
        {
            Logger.Log(LogLevel.Warning, "[网络] 服务端还没起来,现在没有连接可以断开");
            return;
        }

        if (args.Length == 0)
        {
            Logger.Log(LogLevel.Warning, "[网络] 用法:net close <连接id前8位|IP|IP:端口>;先 net clients 看列表");
            return;
        }

        var key = args[0].Trim();   // 用户给的关键字
        var hits = server.FindConnections(key);
        if (hits.Count == 0)
        {
            Logger.Log(LogLevel.Warning, $"[网络] 没有匹配的连接:{key}(用 net clients 看在线列表)");
            return;
        }

        if (hits.Count > 1)
        {
            Logger.Log(LogLevel.Warning, $"[网络] {key} 匹配到 {hits.Count} 条连接,请给更精确的地址:");
            foreach (var one in hits)
            {
                Logger.Log(LogLevel.Warning, $"        {one.RemoteEndPoint}  id={one.Id.ToString()[..8]}");
            }
            return;
        }

        // 断开要等 socket 真正拆掉,不堵命令线程
        var target = hits[0];
        _ = Task.Run(async () =>
        {
            try
            {
                if (await server.CloseConnectionAsync(target))
                {
                    Logger.Log(LogLevel.Info, $"[网络] 已断开 {target.RemoteEndPoint}(id={target.Id.ToString()[..8]})");
                }
                else
                {
                    Logger.Log(LogLevel.Warning, $"[网络] {target.RemoteEndPoint} 已经不在线了");
                }
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Error, "[网络] 手动断开连接失败: " + ex.Message);
            }
        });
    }

    /// <summary>user list</summary>
    private static void CmdUserList(AccountStore store)
    {
        var all = store.All;
        if (all.Count == 0)
        {
            Logger.Log(LogLevel.Info, $"[账号] 还没有账号({store.Path});用 account add 新建");
            return;
        }

        foreach (var a in all)
        {
            var ip = a.Ip.Length > 0 ? "  IP=" + a.Ip : "";
            Logger.Log(LogLevel.Info, $"[账号] ID={a.Id,-3} {a.Name,-14} {a.Level,-7}{ip}");
        }

        Logger.Log(LogLevel.Info, $"[账号] 共 {all.Count} 个({store.Path},等级:{store.LevelList})");
    }

    /// <summary>user reg &lt;名称&gt; &lt;密码&gt; &lt;等级&gt;</summary>
    private static void CmdUserReg(AccountStore store, string[] args)
    {
        if (args.Length < 3)
        {
            Logger.Log(LogLevel.Warning, "[账号] 用法:user reg <名称> <密码> <等级>;等级 = " + store.LevelList);
            return;
        }

        // 用户账号不能和服务端账号重名(任何类型、任何账号都不能重名)
        if (string.Equals(args[0], _serverAccountName, StringComparison.OrdinalIgnoreCase))
        {
            Logger.Log(LogLevel.Warning, "[账号] 这个名字是本端的服务端账号,不能再当用户账号");
            return;
        }

        // 控制台输入的是明文,这里先算成密文再存(文件里不落明文)
        if (store.Add(args[0], PasswordHash.Hash(args[0], args[1]), args[2], out var account, out var error))
        {
            Logger.Log(LogLevel.Info, $"[账号] 已创建 {account!.Name}({account.Level}) ID={account.Id}");
            return;
        }

        Logger.Log(LogLevel.Warning, "[账号] 创建失败:" + error);
    }

    /// <summary>user del &lt;名称或ID&gt;</summary>
    private static void CmdUserDel(AccountStore store, string[] args)
    {
        if (args.Length < 1)
        {
            Logger.Log(LogLevel.Warning, "[账号] 用法:user del <名称或ID>");
            return;
        }

        Logger.Log(LogLevel.Info, store.Remove(args[0]) ? "[账号] 已删除 " + args[0] : "[账号] 没有这个账号:" + args[0]);
    }

    /// <summary>user rep &lt;名称或ID&gt; &lt;新密码&gt;</summary>
    private static void CmdUserRep(AccountStore store, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[账号] 用法:user rep <名称或ID> <新密码>");
            return;
        }

        var target = store.FindByKey(args[0]);
        if (target is null)
        {
            Logger.Log(LogLevel.Warning, "[账号] 没有这个账号:" + args[0]);
            return;
        }

        Logger.Log(LogLevel.Info, store.SetPassword(args[0], PasswordHash.Hash(target.Name, args[1]), out var error)
            ? $"[账号] {target.Name} 的密码已更新"
            : "[账号] 改密码失败:" + error);
    }

    /// <summary>user rel &lt;名称或ID&gt; &lt;新等级&gt;</summary>
    private static void CmdUserRel(AccountStore store, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[账号] 用法:user rel <名称或ID> <新等级>;等级 = " + store.LevelList);
            return;
        }

        Logger.Log(LogLevel.Info, store.SetLevel(args[0], args[1], out var error)
            ? $"[账号] {args[0]} 的权限等级已改为 {args[1]}"
            : "[账号] 改等级失败:" + error);
    }

    /// <summary>后台执行重连,异常在这里兜住(否则 async void / 丢弃的任务会静默失败)</summary>
    private static async Task ReconnectAsync(Func<Task> osReconnect)
    {
        try
        {
            Logger.Log(LogLevel.Info, "[网络] 正在重连 ZXMOS…");
            await osReconnect();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[网络] 重连出错: " + ex.Message);
        }
    }
    /// <summary>notice &lt;标题&gt;|&lt;正文&gt;[|种类|主动作|次动作|选项]:给本服所有客户端发公告。</summary>
    private static void CmdNotice(Func<CardInput, int> notice, string[] args)
    {
        if (!TryReadCardArgs(args, NoticeUsage, out var card))
        {
            return;
        }

        var sent = notice(card);
        Logger.Log(LogLevel.Info, sent > 0
            ? $"[消息] 公告({card.Kind})已发出,本服 {sent} 个客户端收到"
            : $"[消息] 公告({card.Kind})已发出,但本服现在没有客户端在线");
    }

    /// <summary>push &lt;账号&gt; &lt;标题&gt;|&lt;正文&gt;[|种类|…]:只投本服。</summary>
    private static void CmdPush(Func<string, CardInput, int> push, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[消息] 用法:" + PushUsage);
            return;
        }

        var target = args[0].Trim();
        if (!TryReadCardArgs(args[1..], PushUsage, out var card))
        {
            return;
        }

        var sent = push(target, card);
        Logger.Log(LogLevel.Info, sent > 0
            ? $"[消息] 已推给 {target}({card.Kind} 卡片),本服 {sent} 个客户端收到"
            : $"[消息] {target} 不在本服在线,已忽略");
    }

    /// <summary>公告卡片的写法(帮助与报错都用它)。</summary>

    /// <summary>按消息号取卡片标题(用于 megback 列表;取不到返回空)。</summary>
    private static string TitleOf(int messageId)
    {
        var entry = MessageArchive.Find(messageId);
        return entry is not null && MessageCard.TryParse(entry.Card, out var card) ? card.Title : "";
    }

    private const string NoticeUsage = "msg notice <种类> <标题> <正文> [主动作] [次动作] [选项]";

    /// <summary>定向推送的写法。</summary>
    private const string PushUsage = "msg push <目标> <种类> <标题> <正文> [主动作] [次动作] [选项]";

    /// <summary>把「种类 标题 正文 [主动作] [次动作] [选项]」读成一张卡片(校验在共享库里)。</summary>
    private static bool TryReadCardArgs(string[] args, string usage, out CardInput card)
    {
        card = new CardInput();

        if (!MessageCard.TryReadCardArgs(args, out card, out var error))
        {
            Logger.Log(LogLevel.Warning, $"[消息] {error};用法:{usage}");
            return false;
        }

        return true;
    }

    /// <summary>osuser &lt;新名&gt; &lt;新密码&gt;:改本端在官方服务端的账号名(密码一起改)。</summary>
    private static void CmdOsUser(ZxmsIdentity identity, TcpClient? os, Func<string, string, Task<string>> rename, string[] args)
    {
        if (args.Length < 2)
        {
            Logger.Log(LogLevel.Warning, "[身份] 用法:osuser <新名> <新密码>");
            return;
        }

        var oldName = identity.User();
        if (oldName.Length == 0)
        {
            Logger.Log(LogLevel.Warning, "[身份] 本端还没有服务端账号:先 net reconnect 连上官方服务端,会自动注册");
            return;
        }

        if (os is null || !os.IsConnected)
        {
            Logger.Log(LogLevel.Warning, "[身份] 官方服务端未连接,改不了账号(先 net reconnect)");
            return;
        }

        var newName = args[0];

        // 命令线程就在这里等回执:改名一次一问,最长 5 秒
        var reply = rename(newName, args[1]).GetAwaiter().GetResult();

        if (reply.StartsWith("ok|"))
        {
            Logger.Log(LogLevel.Info, $"[身份] 服务端账号已改名:{oldName} → {newName}(密码已更新)");
            return;
        }

        Logger.Log(LogLevel.Warning, "[身份] 改名失败:" + (reply.StartsWith("err|") ? reply[4..] : reply));
    }

    /// <summary>name &lt;新名称&gt;:改本端显示名(重连后下发给客户端)。</summary>
    private static void CmdName(ZxmsIdentity identity, string[] args)
    {
        var name = string.Join(' ', args).Trim();
        if (name.Length == 0)
        {
            Logger.Log(LogLevel.Warning, "[身份] 用法:name <新名称>");
            return;
        }

        identity.SetName(name);
        Logger.Log(LogLevel.Info, $"[身份] 本端名称已改为 {name}(新接入的客户端会收到新名称)");
    }

    /// <summary>info:本端身份一览(名称 / 账号 / 服务端码 / 机器码 / 连接状态)。</summary>
    private static void CmdInfo(ZxmsIdentity identity, TcpClient? os, string target)
    {
        var state = os is null ? "未连接" : os.IsConnected ? "已连接" : "已断开(可 net reconnect)";
        var link = identity.LinkHint?.Invoke() ?? "";

        LogBlock(
            $"[身份] 名称       {identity.Name()}" + (link.Length > 0 ? $"({link})" : "") + "\n" +
            $"[身份] 账号       {identity.User()}\n" +
            $"[身份] 服务端码   {identity.ServerCode()}\n" +
            $"[身份] 机器码     {ZincXManagerShared.Account.MachineCode.Value}\n" +
            $"[身份] 官方服务端 {target} ({state})");
    }
}
