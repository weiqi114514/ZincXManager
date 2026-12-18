using System;  // 异常 / 时间 / 字符串比较
using System.Collections.Generic;  // 配置字典 / 断言列表 / 元组列表
using System.Diagnostics;  // Stopwatch
using System.IO;  // 文件与目录 / config.ini 字节比对
using System.Linq;  // 解析输出行 / 断言序列
using System.Text;  // config.ini 段名解析
using System.Text.RegularExpressions;  // 帮助行与配置表解析
using System.Threading;  // Thread.Sleep（等控制台输出）
using System.Threading.Tasks;  // Task

namespace ZincXManagerTests;

/// <summary>
/// 套件 49:config 模式专属指令(#help / #grouplist)。
/// <para>真起 ZXMS:默认配置下走一遍 正常 help → config → #help → #grouplist → #list → #list 单组 → exitc → 再查两次;
/// 比对 #help 七行正文与正常 help 的排版、#grouplist 与同次 #list 的组头顺序/组内数据行数/合计。</para>
/// <para>异常路径:带参告警、尾随空格、未知指令、不存在分组;另起一个 modules=nav.friends,wd.bind,msg,fn.plugin:half 的进程验关掉的 msg 组与半加载的 fn.plugin 组整组不出现。</para>
/// </summary>
public static class ConfigModeSuite
{
    private const int PortDefault = 21820;      //默认配置进程的客户端接入端口
    private const int PortModulesOff = 21821;   //关模块进程的客户端接入端口

    //回执筛选:同一时间窗里会插进别的组件的后台日志(如 ZxmmApi 重连提示),只认命令回执所属组件
    private const string FromZxmsCommands = "ZxmsCommands";      //#help / #grouplist / #list 及其告警
    private const string FromCommandHandler = "CommandHandler";   //正常 help / 未知命令
    private const string FromConfigMode = "ConfigMode";          //config 进入 / exitc 退出

    /// <summary>#help 的约定正文(7 行,含空行与尾行;行间用 \n 连接)。</summary>
    private const string ExpectedHelp =
        "可用命令:\n" +
        "  #grouplist          列出全部分组及各组配置项数量\n" +
        "  #help               列出配置模式下的专属指令\n" +
        "  #list               列出配置项\n" +
        "  #list <分组名>      列出指定分组的配置项\n" +
        "\n" +
        "输入 exitc 退出配置模式";

    //日志头:[级别] [HH:mm:ss] [组件/线程];正文另起行时这一行只剩前缀;捕获组 1 是「组件/线程」
    private static readonly Regex LogHead = new(@"^\[(?:Info|Warn|Warning|Error|Debug|Trace|Fatal)\] \[\d{2}:\d{2}:\d{2}\] \[([^\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex GroupLine = new(@"^(\S+) (\d+)个配置项$", RegexOptions.Compiled);
    private static readonly Regex GroupHead = new(@"^---(.+)---$", RegexOptions.Compiled);
    private static readonly Regex GroupEnd = new(@"^---(.+)-END---$", RegexOptions.Compiled);

    /// <summary>跑一遍,结果追加到 <paramref name="results"/>。</summary>
    /// <param name="results">总表。</param>
    /// <param name="ws">测试产物目录(不污染仓库)。</param>
    /// <param name="debugMs">服务端编译输出目录。</param>
    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs)
    {
        var r = new SuiteResult { Name = "49 config 模式专属指令(#help / #grouplist)" };
        results.Add(r);

        List<string>? defaultGroups = null;
        try
        {
            defaultGroups = await DefaultProcessAsync(r, ws, debugMs);
        }
        catch (Exception ex)
        {
            r.Fatal = "默认配置进程:" + ex.Message;
        }

        try
        {
            await ModulesOffAsync(r, ws, debugMs, defaultGroups);
        }
        catch (Exception ex)
        {
            if (r.Fatal is null) { r.Fatal = "关模块进程:" + ex.Message; }
            else { r.Add("关模块进程流程未抛异常", false, ex.Message); }
        }
    }

    // ---------- 默认配置进程:正常链路 + 异常路径 ----------

    /// <summary>默认配置下走完整条链路,返回 #grouplist 解析出的组名序列(给关模块进程对照)。</summary>
    private static async Task<List<string>?> DefaultProcessAsync(SuiteResult r, string ws, string debugMs)
    {
        var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "config-mode"));
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortDefault, "CSharp-config-mode"));

        var up = ms.WaitPort(PortDefault);
        r.Add("默认配置:ZXMS 监听 " + PortDefault, up, up ? "" : Svc.LastLines(ms, 12));
        if (!up) { r.Note(Svc.LastLines(ms, 15)); return null; }

        var ready = WaitFor(() => ms.Out.Contains("启动成功", StringComparison.Ordinal), 8000);
        r.Add("启动成功,命令监听就绪", ready, ready ? "" : Svc.LastLines(ms, 8));
        if (!ready) { return null; }

        // ---------- ① 正常 help:记下排版基线 ----------
        var helpSlice = SendAndCapture(ms, "help", s => s.Contains("输入 help <命令> 查看具体用法", StringComparison.Ordinal), out var helpOk);
        var normalHelp = ReplyAfterEcho(helpSlice, "help", FromCommandHandler);
        var normalLines = normalHelp.Split('\n');
        var normalCols = normalLines.Select(DescColumn).Where(c => c.HasValue).Select(c => c!.Value).Distinct().ToList();
        r.Add("正常 help:首行「可用命令:」、顶层命令两空格缩进、说明列显示宽度一致",
            helpOk && normalLines.Length > 10 && normalLines[0] == "可用命令:" && normalCols.Count == 1 && normalCols[0] == 22,
            helpOk ? "行数=" + normalLines.Length + " 顶层说明列=" + string.Join(",", normalCols) : "8 秒没抓齐 help:" + Svc.LastLines(ms, 6));
        r.Add("正常 help:末尾空行 + 「输入 help <命令> 查看具体用法」",
            helpOk && normalLines.Length >= 2 && normalLines[^1] == "输入 help <命令> 查看具体用法" && normalLines[^2] == "",
            helpOk ? "尾两行=[" + string.Join("|", normalLines.TakeLast(2)) + "]" : "没抓到末尾提示");

        // ---------- ② 进入配置模式 ----------
        var enterSlice = SendAndCapture(ms, "config", s => s.Contains("已进入配置模式", StringComparison.Ordinal), out var enterOk);
        var enterBody = ReplyAfterEcho(enterSlice, "config", FromConfigMode);
        r.Add("config 进入配置模式并打出配置表",
            enterOk && enterBody.StartsWith("配置项(只能改这些,不能增删):", StringComparison.Ordinal) && enterBody.Contains("已进入配置模式", StringComparison.Ordinal),
            enterOk ? "首行=" + FirstLine(enterBody) + " 行数=" + enterBody.Split('\n').Length : "8 秒没看到「已进入配置模式」:" + Svc.LastLines(ms, 6));
        if (!enterOk) { return null; }

        var configPath = Path.Combine(dir, "config.ini");   //服务端配置文件
        var iniBefore = ReadBytesShared(configPath);        //查询前快照

        // ---------- ③ #help:七行正文 + 与正常 help 同排版 ----------
        var cfgHelpSlice = SendAndCapture(ms, "#help", s => s.Contains("输入 exitc 退出配置模式", StringComparison.Ordinal), out var cfgHelpOk);
        var cfgHelp = ReplyAfterEcho(cfgHelpSlice, "#help", FromZxmsCommands);
        r.Add("#help 正文逐字等于约定 7 行(含空行与尾行)", cfgHelpOk && cfgHelp == ExpectedHelp,
            cfgHelpOk ? "实际=[" + cfgHelp.Replace("\n", "⏎") + "]" : "8 秒没抓齐 #help:" + Svc.LastLines(ms, 8));

        var cfgLines = cfgHelp.Split('\n');
        var cfgCols = cfgLines.Select(DescColumn).Where(c => c.HasValue).Select(c => c!.Value).ToList();
        r.Add("#help 与正常 help 同排版:首行相同 / 两空格缩进 / 说明列同为 22 / 末尾空行 + 尾行",
            cfgHelpOk && cfgLines.Length == 7 && normalLines.Length > 0 && cfgLines[0] == normalLines[0]
                && cfgCols.Count == 4 && cfgCols.All(c => c == 22) && normalCols.Count == 1 && normalCols[0] == cfgCols[0]
                && cfgLines.Skip(1).Take(4).All(l => l.StartsWith("  #", StringComparison.Ordinal))
                && cfgLines[5] == "" && cfgLines[6] == "输入 exitc 退出配置模式",
            "正常列=" + string.Join(",", normalCols) + " config 列=" + string.Join(",", cfgCols));

        // ---------- ④ #grouplist 与同次 #list 对照 ----------
        var glSlice = SendAndCapture(ms, "#grouplist", s => Regex.IsMatch(s, @"(?m)^\S+ \d+个配置项\r?$"), out var glOk);
        var glBody = ReplyAfterEcho(glSlice, "#grouplist", FromZxmsCommands);
        var glLines = glBody.Split('\n');
        var glPairs = ParseGroupList(glBody);
        r.Add("#grouplist 输出非空,每行都是「组名 N个配置项」",
            glOk && glBody.Length > 0 && glPairs.Count > 0 && glPairs.Count == glLines.Length,
            glOk ? "行数=" + glLines.Length + " 正文=[" + glBody.Replace("\n", "⏎") + "]" : "8 秒没抓齐 #grouplist:" + Svc.LastLines(ms, 8));

        //#list 的正文以最后一组的 -END--- 收尾;只取 ZxmsCommands 的回执,其他组件的后台日志插在中间会被跳过
        var listSlice = SendAndCapture(ms, "#list", s => ReplyAfterEcho(s, "#list", FromZxmsCommands).TrimEnd().EndsWith("-END---", StringComparison.Ordinal), out var listOk);
        var listBody = ReplyAfterEcho(listSlice, "#list", FromZxmsCommands);
        var listGroups = ParseListGroups(listBody);
        r.Add("#list 输出可解析出全部组头与各组数据行",
            listOk && listGroups.Count > 0 && listBody.StartsWith("配置项(只能改这些,不能增删):", StringComparison.Ordinal),
            "组数=" + listGroups.Count + " 明细=" + Describe(listGroups));

        var glNames = glPairs.Select(p => p.Group).ToList();
        var listNames = listGroups.Select(g => g.Group).ToList();
        r.Add("#grouplist 组名序列 == 同次 #list 的组头序列",
            glOk && listOk && glNames.Count > 0 && glNames.SequenceEqual(listNames, StringComparer.Ordinal),
            "grouplist=[" + string.Join(",", glNames) + "] list=[" + string.Join(",", listNames) + "]");

        //独立锚点:zxms(空组名也归它)永远排最后;其余组顺序由同次 config.ini 各段首次出现顺序推导
        var iniOrder = ExpectedGroupOrder(iniBefore);
        var iniRest = iniOrder.Where(g => g != "zxms").ToList();
        var glRest = glNames.Where(g => g != "zxms").ToList();
        r.Add("#grouplist 含 zxms 组且排在最后",
            glOk && glNames.Count > 0 && glNames.Contains("zxms", StringComparer.Ordinal) && glNames[^1] == "zxms",
            "grouplist=[" + string.Join(",", glNames) + "]");
        r.Add("#grouplist 其余组顺序 == 同次 config.ini 各段首次出现顺序",
            glOk && iniOrder.Count > 0 && glRest.SequenceEqual(iniRest, StringComparer.Ordinal),
            "config.ini 段序=[" + string.Join(",", iniOrder) + "] grouplist=[" + string.Join(",", glNames) + "]");

        var listRowsByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var g in listGroups) { listRowsByName[g.Group] = g.Rows; }
        var countsSame = glPairs.Count > 0 && glPairs.All(p => listRowsByName.TryGetValue(p.Group, out var rows) && rows == p.Count);
        r.Add("#grouplist 每组数量 == 同次 #list 该组数据行数(敏感/只读项都算)",
            glOk && listOk && countsSame,
            "grouplist=[" + string.Join(",", glPairs.Select(p => p.Group + ":" + p.Count)) + "] list=[" + Describe(listGroups) + "]");

        // ---------- ⑤ #list <首组>:只含该组头尾与数据行 ----------
        var firstGroup = listNames.Count > 0 ? listNames[0] : "";
        var oneCmd = "#list " + firstGroup;
        var oneSlice = SendAndCapture(ms, oneCmd, s =>
        {
            var b = ReplyAfterEcho(s, oneCmd, FromZxmsCommands);
            return b.TrimEnd().EndsWith("-END---", StringComparison.Ordinal) || b.Contains("没有这个分组", StringComparison.Ordinal) || b.Contains("模块没开启", StringComparison.Ordinal);
        }, out var oneOk);
        var oneBody = ReplyAfterEcho(oneSlice, oneCmd, FromZxmsCommands);
        var oneGroups = ParseListGroups(oneBody);
        var firstRows = listGroups.Count > 0 ? listGroups[0].Rows : -1;
        r.Add("#list <首组> 只含该组头尾与数据行,不含其他组头",
            oneOk && firstGroup.Length > 0 && oneGroups.Count == 1 && oneGroups[0].Group == firstGroup && oneGroups[0].Rows == firstRows
                && oneBody.Contains("---" + firstGroup + "---", StringComparison.Ordinal)
                && oneBody.Contains("---" + firstGroup + "-END---", StringComparison.Ordinal)
                && oneGroups.All(g => g.Group == firstGroup),
            "首组=" + firstGroup + " 解析=[" + Describe(oneGroups) + "] 草稿行数=" + firstRows);

        // ---------- ⑤b #list zxms:数据行数 == #grouplist 里 zxms 的 N ----------
        var zxmsCmd = "#list zxms";
        var zxmsSlice = SendAndCapture(ms, zxmsCmd, s =>
        {
            var b = ReplyAfterEcho(s, zxmsCmd, FromZxmsCommands);
            return b.TrimEnd().EndsWith("-END---", StringComparison.Ordinal) || b.Contains("没有这个分组", StringComparison.Ordinal) || b.Contains("模块没开启", StringComparison.Ordinal);
        }, out var zxmsOk);
        var zxmsBody = ReplyAfterEcho(zxmsSlice, zxmsCmd, FromZxmsCommands);
        var zxmsGroups = ParseListGroups(zxmsBody);
        var glZxmsCount = glPairs.Where(p => p.Group == "zxms").Select(p => p.Count).DefaultIfEmpty(-1).First();
        r.Add("#list zxms 只含 zxms 组,数据行数 == #grouplist 的 zxms 数量",
            zxmsOk && glNames.Contains("zxms", StringComparer.Ordinal) && zxmsGroups.Count == 1 && zxmsGroups[0].Group == "zxms"
                && zxmsGroups[0].Rows == glZxmsCount && glZxmsCount > 0,
            "grouplist zxms=" + glZxmsCount + " #list zxms 解析=[" + Describe(zxmsGroups) + "]");

        // ---------- ⑥ 异常路径(仍在配置模式内) ----------
        var hwSlice = SendAndCapture(ms, "#help extra", s => s.Contains("用法:#help", StringComparison.Ordinal), out var hwOk);
        var hwReply = ReplyAfterEcho(hwSlice, "#help extra", FromZxmsCommands);
        r.Add("#help extra 回 Warning 用法,不打正文",
            hwOk && hwReply == "用法:#help（不带参数）" && hwSlice.Contains("[Warn]", StringComparison.Ordinal)
                && !hwSlice.Contains("可用命令:", StringComparison.Ordinal),
            "实际=[" + hwReply + "]");

        var gwSlice = SendAndCapture(ms, "#grouplist extra", s => s.Contains("用法:#grouplist", StringComparison.Ordinal), out var gwOk);
        var gwReply = ReplyAfterEcho(gwSlice, "#grouplist extra", FromZxmsCommands);
        r.Add("#grouplist extra 回 Warning 用法,不打组列表",
            gwOk && gwReply == "用法:#grouplist（不带参数）" && gwSlice.Contains("[Warn]", StringComparison.Ordinal)
                && !gwSlice.Contains("个配置项", StringComparison.Ordinal),
            "实际=[" + gwReply + "]");

        var gsSlice = SendAndCapture(ms, "#grouplist    ", s => Regex.IsMatch(s, @"(?m)^\S+ \d+个配置项\r?$"), out var gsOk);
        var gsBody = ReplyAfterEcho(gsSlice, "#grouplist", FromZxmsCommands);
        r.Add("#grouplist 尾随空格按无参处理,正文与正常调用一致",
            gsOk && glBody.Length > 0 && gsBody == glBody,
            gsOk ? (gsBody == glBody ? "与正常调用逐字相同" : "不同:[" + gsBody.Replace("\n", "⏎") + "]") : "8 秒没抓齐:" + Svc.LastLines(ms, 8));

        var unSlice = SendAndCapture(ms, "#nosuch", s => s.Contains("未知命令", StringComparison.Ordinal), out var unOk);
        var unReply = ReplyAfterEcho(unSlice, "#nosuch", FromCommandHandler);
        r.Add("#nosuch 走既有未知命令提示",
            unOk && unReply == "[Command] 未知命令: #nosuch 输入 help 查看可用命令",
            "实际=[" + unReply + "]");

        var missSlice = SendAndCapture(ms, "#list 没有这个组名", s => s.Contains("没有这个分组:", StringComparison.Ordinal), out var missOk);
        var missReply = ReplyAfterEcho(missSlice, "#list 没有这个组名", FromZxmsCommands);
        r.Add("#list 不存在的组名提示「没有这个分组:…（#list 看全部）」",
            missOk && missReply == "没有这个分组:没有这个组名（#list 看全部）",
            "实际=[" + missReply + "]");

        // ---------- ⑦ exitc 退出,再查两次 #grouplist 应逐字一致 ----------
        var exitSlice = SendAndCapture(ms, "exitc", s => s.Contains("已退出配置模式", StringComparison.Ordinal), out var exitOk);
        var exitReply = ReplyAfterEcho(exitSlice, "exitc", FromConfigMode);
        r.Add("exitc 退出配置模式", exitOk && exitReply.Contains("已退出配置模式", StringComparison.Ordinal), "实际=[" + exitReply + "]");

        var after1Slice = SendAndCapture(ms, "#grouplist", s => Regex.IsMatch(s, @"(?m)^\S+ \d+个配置项\r?$"), out var a1Ok);
        var after1 = ReplyAfterEcho(after1Slice, "#grouplist", FromZxmsCommands);
        var after2Slice = SendAndCapture(ms, "#grouplist", s => Regex.IsMatch(s, @"(?m)^\S+ \d+个配置项\r?$"), out var a2Ok);
        var after2 = ReplyAfterEcho(after2Slice, "#grouplist", FromZxmsCommands);
        r.Add("退出配置模式后再查 #grouplist 两次,正文一致且与配置模式内一致",
            a1Ok && a2Ok && after1.Length > 0 && after1 == after2 && after1 == glBody,
            a1Ok && a2Ok ? ("相同=" + (after1 == after2 && after1 == glBody)) : "没抓齐:" + Svc.LastLines(ms, 8));

        // ---------- ⑧ 查询前后 config.ini 字节不变 ----------
        var iniAfter = ReadBytesShared(configPath);
        r.Add("查询前后 config.ini 字节不变", iniBefore.Length > 0 && iniAfter.Length > 0 && iniBefore.SequenceEqual(iniAfter),
            "前=" + iniBefore.Length + " 字节 后=" + iniAfter.Length + " 字节 相同=" + iniBefore.SequenceEqual(iniAfter));

        return glNames;
    }

    // ---------- 关模块进程:被关模块的组整组隐藏 ----------

    /// <summary>另起一个 modules=nav.friends,wd.bind,msg,fn.plugin:half 的进程,验被关的 msg 组与半加载的 fn.plugin 组从 #grouplist / #list 消失。</summary>
    private static async Task ModulesOffAsync(SuiteResult r, string ws, string debugMs, List<string>? defaultGroups)
    {
        var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "config-mode-off"));
        var ini = Ini(PortModulesOff, "CSharp-config-mode-off");
        ini["modules"] = "nav.friends,wd.bind,msg,fn.plugin:half";
        using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, ini);

        var up = ms.WaitPort(PortModulesOff);
        r.Add("关模块进程:ZXMS 监听 " + PortModulesOff, up, up ? "" : Svc.LastLines(ms, 12));
        if (!up) { r.Note(Svc.LastLines(ms, 15)); return; }

        var ready = WaitFor(() => ms.Out.Contains("启动成功", StringComparison.Ordinal), 8000);
        r.Add("关模块进程启动成功,命令监听就绪", ready, ready ? "" : Svc.LastLines(ms, 8));
        if (!ready) { return; }

        var enterOk = SendAndCapture(ms, "config", s => s.Contains("已进入配置模式", StringComparison.Ordinal), out _).Contains("已进入配置模式", StringComparison.Ordinal);
        r.Add("关模块进程可进入配置模式", enterOk, enterOk ? "" : Svc.LastLines(ms, 8));
        if (!enterOk) { return; }

        var listSlice = SendAndCapture(ms, "#list", s => ReplyAfterEcho(s, "#list", FromZxmsCommands).TrimEnd().EndsWith("-END---", StringComparison.Ordinal), out var listOk);
        var listGroups = ParseListGroups(ReplyAfterEcho(listSlice, "#list", FromZxmsCommands));
        var listNames = listGroups.Select(g => g.Group).ToList();

        var glSlice = SendAndCapture(ms, "#grouplist", s => Regex.IsMatch(s, @"(?m)^\S+ \d+个配置项\r?$"), out var glOk);
        var glBody = ReplyAfterEcho(glSlice, "#grouplist", FromZxmsCommands);
        var glLines = glBody.Split('\n');
        var glPairs = ParseGroupList(glBody);
        var glFormat = glOk && glBody.Length > 0 && glPairs.Count > 0 && glPairs.Count == glLines.Length;
        var glNames = glPairs.Select(p => p.Group).ToList();

        r.Add("关模块进程:#grouplist 组名序列 == 同进程 #list 组头序列",
            glFormat && listOk && glNames.SequenceEqual(listNames, StringComparer.Ordinal),
            "grouplist=[" + string.Join(",", glNames) + "] list=[" + string.Join(",", listNames) + "]");

        var hidden = new[] { "msg", "fn.plugin" };   //组名等于模块 id 的只有这两组:msg 完全关闭、fn.plugin 半加载
        r.Add("关模块+半加载进程:#grouplist 与 #list 组头都不出现 msg 和 fn.plugin",
            glFormat && listOk && hidden.All(h => !glNames.Contains(h, StringComparer.Ordinal) && !listNames.Contains(h, StringComparer.Ordinal)),
            "grouplist=[" + string.Join(",", glNames) + "] list=[" + string.Join(",", listNames) + "]");

        if (defaultGroups is null || defaultGroups.Count == 0)
        {
            r.Add("关模块+半加载进程:其余组与默认进程一致", false, "默认进程没拿到 #grouplist 组名,无法对照");
            return;
        }

        var expectedRest = defaultGroups.Where(g => !hidden.Contains(g, StringComparer.Ordinal)).ToList();
        r.Add("关模块+半加载进程:其余组与默认进程一致,默认只少 msg 与 fn.plugin",
            glFormat && listOk && defaultGroups.Contains("msg", StringComparer.Ordinal) && defaultGroups.Contains("fn.plugin", StringComparer.Ordinal)
                && glNames.SequenceEqual(expectedRest, StringComparer.Ordinal),
            "默认=[" + string.Join(",", defaultGroups) + "] 期望=[" + string.Join(",", expectedRest) + "] 实际=[" + string.Join(",", glNames) + "]");
    }

    // ---------- 辅助 ----------

    /// <summary>最小可跑配置:默认 configver=2、不连官方端、不改名,指定 czport。</summary>
    private static Dictionary<string, string> Ini(int port, string name) => new()
    {
        ["configver"] = "2",
        ["connectOS"] = "0",
        ["linkname"] = "0",
        ["name"] = name,
        ["czport"] = port.ToString(),
    };

    /// <summary>读服务端正开着的 config.ini:FileShare.ReadWrite 打开,不顶掉它的写句柄;读不到返回空数组。</summary>
    private static byte[] ReadBytesShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    private static bool WaitFor(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) { return true; }
            Thread.Sleep(40);
        }
        return cond();
    }

    /// <summary>发一条控制台命令并截取本次新增的输出;ready 到齐后再等输出静默 300ms,防止最后几行还在路上。</summary>
    private static string SendAndCapture(Svc ms, string line, Func<string, bool> ready, out bool ok, int timeoutMs = 8000)
    {
        var before = ms.Out.Length;
        ms.SendCmd(line);
        ok = WaitFor(() =>
        {
            var now = ms.Out;
            return now.Length >= before && ready(now[before..]);
        }, timeoutMs);
        if (!ok)
        {
            var now = ms.Out;
            return now.Length >= before ? now[before..] : "";
        }

        long lastLen = -1; var stable = 0L;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1500)
        {
            Thread.Sleep(60);
            var len = ms.Out.Length;
            if (len == lastLen)
            {
                stable += 60;
                if (stable >= 300) { break; }
            }
            else { stable = 0; lastLen = len; }
        }
        var done = ms.Out;
        return done.Length >= before ? done[before..] : "";
    }

    /// <summary>日志行的组件是否属于 <paramref name="component"/>:组件名形如 ZxmsCommands/CommandListener。</summary>
    private static bool IsFrom(string line, string component)
    {
        var m = LogHead.Match(line);
        return m.Success && m.Groups[1].Value.StartsWith(component + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// 从本次输出里取「回显行之后、由 <paramref name="component"/> 组件打出的第一条日志记录」的正文:
    /// 其他组件的后台日志(如 ZxmmApi 重连提示)插在中间直接跳过;单行记录取行内剩余部分,
    /// 多行记录取后面的正文行直到下一条日志头(Logger 的 NewLine 版式:前缀独占一行,正文无前缀)。
    /// </summary>
    private static string ReplyAfterEcho(string slice, string echoed, string component)
    {
        var lines = slice.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var echoAt = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i];
            if (t.EndsWith("] [ConfigSet] > " + echoed, StringComparison.Ordinal)
                || t.EndsWith("] [Command] > " + echoed, StringComparison.Ordinal))
            { echoAt = i; break; }
        }
        if (echoAt < 0) { return ""; }

        var start = -1;
        for (var i = echoAt + 1; i < lines.Length; i++)
        {
            if (IsFrom(lines[i], component)) { start = i; break; }
        }
        if (start < 0) { return ""; }

        var m = LogHead.Match(lines[start]);
        var inline = lines[start].Substring(m.Length).TrimStart(' ');
        var body = new List<string>();
        if (inline.Length > 0)
        {
            body.Add(inline);
        }
        else
        {
            for (var j = start + 1; j < lines.Length; j++)
            {
                if (LogHead.IsMatch(lines[j])) { break; }
                body.Add(lines[j]);
            }
        }
        while (body.Count > 0 && body[^1].Length == 0) { body.RemoveAt(body.Count - 1); }
        return string.Join("\n", body);
    }

    /// <summary>
    /// 按同次 config.ini 各段首次出现顺序推导 #grouplist 组序:空组名的项归 zxms,zxms 排最后。
    /// 读不到内容时返回空表,由调用方判失败。
    /// </summary>
    private static List<string> ExpectedGroupOrder(byte[] iniBytes)
    {
        var seen = new List<string>();
        if (iniBytes.Length == 0) { return seen; }
        var text = Encoding.UTF8.GetString(iniBytes).TrimStart('\uFEFF');
        string? cur = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(";", StringComparison.Ordinal) || line.StartsWith("#", StringComparison.Ordinal)) { continue; }
            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                cur = line.Substring(1, line.Length - 2).Trim();
                if (cur.Length == 0) { cur = "zxms"; }
                if (!seen.Contains(cur, StringComparer.Ordinal)) { seen.Add(cur); }
                continue;
            }
            if (cur is null)
            {
                cur = "zxms";   //段头之前的键就是空组名的项
                if (!seen.Contains(cur, StringComparer.Ordinal)) { seen.Add(cur); }
            }
        }
        var order = seen.Where(g => g != "zxms").ToList();
        if (seen.Contains("zxms", StringComparer.Ordinal)) { order.Add("zxms"); }
        return order;
    }

    /// <summary>帮助行(恰好两空格缩进且带说明列)的说明列起始显示宽度;不是这类行返回 null。</summary>
    private static int? DescColumn(string line)
    {
        if (!line.StartsWith("  ", StringComparison.Ordinal) || line.StartsWith("   ", StringComparison.Ordinal)) { return null; }
        var body = line.Substring(2);
        var m = Regex.Match(body, @" {2,}");
        if (!m.Success) { return null; }
        var descAt = m.Index + m.Length;
        if (descAt >= body.Length) { return null; }
        return 2 + DisplayWidth(body.Substring(0, descAt));
    }

    /// <summary>按终端显示宽度算字符串长度:全角/中日韩字符算 2 列,其余 1 列。</summary>
    private static int DisplayWidth(string s)
    {
        var w = 0;
        foreach (var ch in s)
        {
            var c = (int)ch;
            var wide = (c >= 0x1100 && c <= 0x115F) || (c >= 0x2E80 && c <= 0xA4CF) || (c >= 0xAC00 && c <= 0xD7A3)
                || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFE30 && c <= 0xFE4F) || (c >= 0xFF00 && c <= 0xFF60)
                || (c >= 0xFFE0 && c <= 0xFFE6);
            w += wide ? 2 : 1;
        }
        return w;
    }

    /// <summary>从 #list 正文解析各组与数据行数:组头 ---X---、组尾 ---X-END---;表头行与分隔线不算数据行。</summary>
    private static List<(string Group, int Rows)> ParseListGroups(string body)
    {
        var result = new List<(string Group, int Rows)>();
        string? cur = null; var rows = 0;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var end = GroupEnd.Match(line);
            if (end.Success)
            {
                if (cur is not null && end.Groups[1].Value == cur) { result.Add((cur, rows)); }
                cur = null; rows = 0;
                continue;
            }
            var head = GroupHead.Match(line);
            if (head.Success) { cur = head.Groups[1].Value; rows = 0; continue; }
            if (cur is null || !line.StartsWith("  ", StringComparison.Ordinal)) { continue; }
            var t = line.Substring(2);
            if (t.StartsWith("中文名", StringComparison.Ordinal)) { continue; }
            if (t.Length > 0 && t.All(ch => ch == '-')) { continue; }
            rows++;
        }
        return result;
    }

    /// <summary>从 #grouplist 正文解析「组名 N个配置项」各行;不匹配的行直接跳过(格式是否齐全由调用方另判)。</summary>
    private static List<(string Group, int Count)> ParseGroupList(string body)
    {
        var result = new List<(string Group, int Count)>();
        foreach (var line in body.Split('\n'))
        {
            var m = GroupLine.Match(line);
            if (m.Success) { result.Add((m.Groups[1].Value, int.Parse(m.Groups[2].Value))); }
        }
        return result;
    }

    private static string Describe(IEnumerable<(string Group, int Rows)> groups)
        => string.Join(" ", groups.Select(g => g.Group + ":" + g.Rows));

    private static string FirstLine(string s)
    {
        var i = s.IndexOf('\n');
        return i < 0 ? s : s.Substring(0, i);
    }
}
