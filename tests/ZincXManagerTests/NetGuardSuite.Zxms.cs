using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    private const string LanIp = "192.168.1.228";

    private static string ReadShared(string path)
    {
        if (!File.Exists(path)) return "<missing>";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8, true);
        return sr.ReadToEnd();
    }

    private static bool WaitUntil(Func<bool> cond, int timeoutMs)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            try { if (cond()) return true; } catch { }
            Thread.Sleep(50);
        }
        try { return cond(); } catch { return false; }
    }

    private static bool IsAlive(TcpClient c)
    {
        try
        {
            var s = c.Client;
            return !(s.Poll(0, SelectMode.SelectRead) && s.Available == 0);
        }
        catch { return false; }
    }

    /// <summary>普通 TCP 探活：拿到服务端先发的身份字节=data:N；连上即被关=eof；连不上/被复位=error:类型。</summary>
    private static async Task<string> RawProbeAsync(string host, int port, int timeoutMs = 2500)
    {
        try
        {
            using var c = await NetGuardKit.TcpConnectAsync(host, port, timeoutMs);
            var ns = c.GetStream();
            var b = await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
            return b.Length > 0 ? "data:" + b.Length : "eof";
        }
        catch (Exception ex)
        {
            return "error:" + ex.GetType().Name;
        }
    }

    private static async Task<bool> WaitPortClosedAsync(string host, int port, int timeoutMs)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            try
            {
                using var c = new TcpClient();
                using var cts = new CancellationTokenSource(500);
                await c.ConnectAsync(host, port, cts.Token);
                await Task.Delay(100);
            }
            catch { return true; }
        }
        return false;
    }

    /// <summary>用已连上的流发一个 HTTP/1.1 GET 并读第一段响应（保持连接）。</summary>
    private static async Task<string> ChatKeepAliveGetAsync(TcpClient c, string host, int port)
    {
        var ns = c.GetStream();
        var req = $"GET /chat/api/capabilities HTTP/1.1\r\nHost: {host}:{port}\r\nConnection: keep-alive\r\n\r\n";
        await NetGuardKit.WriteAsync(ns, Encoding.ASCII.GetBytes(req), 4000);
        var b = await NetGuardKit.ReadSomeAsync(ns, 8192, 4000);
        return Encoding.ASCII.GetString(b);
    }

    // ================================================================ 真实 ZXMS + 聊天宿主：正常链路 + 控制台 + 配置 + LAN 黑名单

    private static async Task RunZxmsAsync(SuiteResult r, string ws, string debugMs, string debugChat, string root)
    {
        int cz = 21910, chatPort = 21911, ctrl = 21912;
        var dir = Path.Combine(root, "zxms-main");
        Svc.PrepareBin(debugMs, dir);
        var chatExe = Path.Combine(debugChat, "ZincXManagerChat.exe");
        const string secret = "zxms-main-secret-0123456789abcdef";
        var ini = new Dictionary<string, string>
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "安全线测试服",
            ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(),
            ["chatexe"] = chatExe, ["chatsecret"] = secret,
        };
        var cfgPath = Path.Combine(dir, "config.ini");
        var netPath = Path.Combine(dir, "NetConnect.dat");
        // 返工后只认 [net] 分组的有效配置：手写有效 config.ini 再启动，不覆盖
        WriteServerConfig(cfgPath, ini, "netconnectarea=CN");
        var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
        Log($"ms pid={ms.Proc.Id} dir={dir}");

        async Task<bool> WaitOutAsync(string needle, int timeoutMs)
        {
            return await Task.Run(() => WaitUntil(() => ms.Out.Contains(needle, StringComparison.Ordinal), timeoutMs));
        }
        async Task<string> CmdDeltaAsync(string line, string expect, int timeoutMs = 6000)
        {
            var mark = ms.Out.Length;
            ms.SendCmd(line);
            var end = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < end)
            {
                var now = ms.Out;
                if (now.Length > mark && now.IndexOf(expect, mark, StringComparison.Ordinal) >= 0)
                {
                    await Task.Delay(120);
                    now = ms.Out;
                    return mark < now.Length ? now[mark..] : "";
                }
                await Task.Delay(40);
            }
            var tail = ms.Out;
            return mark < tail.Length ? tail[mark..] : "";
        }

        try
        {
            bool portUp = ms.WaitPort(cz, 60);
            bool guardLog = await WaitOutAsync("守卫已加载：连接地区 CN，黑名单 0 条，国家库可用 True", 20000);
            r.Add("ZXMS 主实例 启动并监听 21910", portUp && !ms.Proc.HasExited, portUp ? "" : Svc.LastLines(ms, 12));
            r.Add("ZXMS 主实例 日志：网络守卫就绪（地区 CN / 黑名单 0 / 国家库可用 True）", guardLog, NetGuardKit.Tail(ms.Out, 900));

            bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 20000));
            bool chatPortUp = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 12000);
            bool ctrlUp = await NetGuardKit.WaitPortAsync("127.0.0.1", ctrl, 8000);
            string bootAll = ms.Out;
            r.Add("聊天宿主 被 ZXMS 拉起并监听公网 21911 + 控制口 21912（--defer-policy 启动日志：等待宿主推送策略）",
                chatUp && chatPortUp && ctrlUp && bootAll.Contains("聊天端口=21911，控制端口=21912，等待宿主推送策略，推送前拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal),
                NetGuardKit.Show(bootAll, 1400));
            bool policyApplied = await Task.Run(() => WaitUntil(() => ms.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 8000));
            r.Add("聊天宿主 启动后应用 ZXMS 策略（日志「已应用 ZXMS 聊天连接策略」）", policyApplied, NetGuardKit.Tail(ms.Out, 500));

            var cfgText = ReadShared(cfgPath);
            bool hasSection = cfgText.Replace("\r", "").Split('\n').Any(l => l.Trim() == "[net]");
            string areaLine = cfgText.Replace("\r", "").Split('\n').FirstOrDefault(l => l.StartsWith("netconnectarea=", StringComparison.Ordinal)) ?? "";
            r.Add("config.ini 出现 [net] 段与 netconnectarea=CN 及中文名/提示",
                hasSection && areaLine.StartsWith("netconnectarea=CN &连接地区", StringComparison.Ordinal) && areaLine.Contains("ISO 3166-1 Alpha-2"),
                "行=[" + areaLine + "]");

            // ---------- 真实 HTTP：控制口 vs 公网口 ----------
            var hOk = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
            r.Add("控制口 127.0.0.1:21912 /_net/health → 200 ok", hOk.Status == 200 && hOk.Body.Trim() == "ok", $"HTTP {hOk.Status} body=[{hOk.Body}] err={hOk.Error}");
            var hPub = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/_net/health");
            r.Add("公网聊天口 127.0.0.1:21911 /_net/health → 404", hPub.Status == 404, $"HTTP {hPub.Status} err={hPub.Error}");
            var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
            r.Add("聊天公网口回环访问 /chat/api/capabilities → 200 且含 canEditMessages", cap.Status == 200 && cap.Body.Contains("canEditMessages", StringComparison.Ordinal), $"HTTP {cap.Status} body=[{NetGuardKit.Show(cap.Body, 160)}]");

            // ---------- 主业务链路：真实加密握手 + 注册 + 登录 ----------
            bool bizOk = false; string bizDetail = "";
            try
            {
                using var probe = await Probe.ConnectAsync("127.0.0.1", cz, "OS", 8000);
                var reg = await probe.RegisterAsync("sec50main", "pw123456", "MACH-SEC50-MAIN", 8000);
                var login = await probe.LoginAsync("sec50main", "pw123456", "MACH-SEC50-MAIN", "Player", "zxmos", 8000);
                bizOk = reg && login;
                bizDetail = $"register={probe.LastAck}";
                if (!reg) { var reg2 = await probe.RegisterAsync("sec50main", "pw123456", "MACH-SEC50-MAIN", 8000); bizDetail += $" | regAgain={probe.LastAck}"; }
            }
            catch (Exception ex) { bizDetail = ex.GetType().Name + ": " + ex.Message; }
            r.Add("主业务链路 挂了守卫的主 TcpServer 上完成真实握手(3080/3081)+注册+登录", bizOk, bizDetail + " | " + NetGuardKit.Tail(ms.Out, 400));

            // ---------- 易用性：发现路径 ----------
            var helpAll = await CmdDeltaAsync("help", "输入 help <命令> 查看具体用法", 6000);
            string helpNorm = helpAll.Replace("\r", "");
            r.Add("易用性 help 无参：一级列表直接出现 net <子命令> 与 blacklist list/add/remove 三条（各带用途）",
                helpNorm.Contains("net <子命令>:", StringComparison.Ordinal) && helpNorm.Contains("blacklist list", StringComparison.Ordinal)
                && helpNorm.Contains("blacklist add", StringComparison.Ordinal) && helpNorm.Contains("blacklist remove", StringComparison.Ordinal)
                && helpNorm.Contains("列出网络黑名单", StringComparison.Ordinal) && helpNorm.Contains("封禁 IP 并断开旧连接", StringComparison.Ordinal),
                NetGuardKit.Show(helpNorm, 1600));
            var helpNet = await CmdDeltaAsync("help net", "net blacklist remove <ip>", 6000);
            r.Add("易用性 help net：一次列出三条 net blacklist 用法（含参数占位）",
                helpNet.Contains("net blacklist list", StringComparison.Ordinal) && helpNet.Contains("net blacklist add <ip>", StringComparison.Ordinal) && helpNet.Contains("net blacklist remove <ip>", StringComparison.Ordinal),
                NetGuardKit.Show(helpNet.Replace("\r", ""), 700));
            var helpAdd = await CmdDeltaAsync("help net blacklist add", "用法: net blacklist add <ip>", 6000);
            r.Add("易用性 help net blacklist add：给出用途+用法", helpAdd.Contains("封禁 IP 并断开旧连接", StringComparison.Ordinal) && helpAdd.Contains("用法: net blacklist add <ip>", StringComparison.Ordinal), NetGuardKit.Show(helpAdd.Replace("\r", ""), 500));
            Log("USABILITY helpAll=" + NetGuardKit.Show(helpNorm, 1800));
            Log("USABILITY helpNet=" + NetGuardKit.Show(helpNet.Replace("\r", ""), 800));

            // ---------- 控制台：黑名单增删查 ----------
            var d = await CmdDeltaAsync("net blacklist list", "网络黑名单为空");
            r.Add("控制台 list（空）→ [网络] 网络黑名单为空", d.Contains("网络黑名单为空", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 300));
            d = await CmdDeltaAsync("net blacklist add 10.99.88.77", "已加入网络黑名单：10.99.88.77");
            bool fileOk = await Task.Run(() => WaitUntil(() => ReadShared(netPath) == "10.99.88.77\n", 3000));
            r.Add("控制台 add 10.99.88.77 → 已加入，NetConnect.dat 写入「10.99.88.77\\n」", d.Contains("已加入网络黑名单：10.99.88.77", StringComparison.Ordinal) && fileOk,
                NetGuardKit.Show(d.Replace("\r", ""), 400) + " | file=[" + ReadShared(netPath).Replace("\n", "\\n") + "]");
            bool chatAppliedAfterAdd = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 2, 4000));
            r.Add("控制台 add 成功后聊天宿主又应用一次策略（日志第 2 次「已应用」）", chatAppliedAfterAdd, "次数=" + CountOf(ms.Out, "已应用 ZXMS 聊天连接策略"));
            d = await CmdDeltaAsync("net blacklist add 10.99.88.77", "网络黑名单已有该 IP：10.99.88.77");
            await Task.Delay(200);
            r.Add("控制台 重复 add → 已有该 IP，文件不变", d.Contains("网络黑名单已有该 IP：10.99.88.77", StringComparison.Ordinal) && ReadShared(netPath) == "10.99.88.77\n", NetGuardKit.Show(d.Replace("\r", ""), 400));
            d = await CmdDeltaAsync("net blacklist list", "10.99.88.77");
            r.Add("控制台 list 显示黑名单标题与 10.99.88.77", d.Contains("网络黑名单", StringComparison.Ordinal) && d.Contains("10.99.88.77", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 400));

            var invBad = new List<string>();
            async Task ExpectAsync(string label, string cmd, string want)
            {
                var delta = await CmdDeltaAsync(cmd, want, 5000);
                if (!delta.Contains(want, StringComparison.Ordinal)) invBad.Add($"{label}: 实际=[{NetGuardKit.Show(delta.Replace("\r", ""), 160)}]");
            }
            await ExpectAsync("越界IP", "net blacklist add 999.1.1.1", "IP 无效，请填写 IPv4 或 IPv6 地址");
            await ExpectAsync("CIDR", "net blacklist add 10.0.0.0/8", "IP 无效，请填写 IPv4 或 IPv6 地址");
            await ExpectAsync("前导零", "net blacklist add 01.2.3.4", "IP 无效，请填写 IPv4 或 IPv6 地址");
            await ExpectAsync("字母", "net blacklist add abc", "IP 无效，请填写 IPv4 或 IPv6 地址");
            await ExpectAsync("多参数", "net blacklist add 10.99.88.1 extra", "用法：net blacklist add <ip>");
            await ExpectAsync("缺参数", "net blacklist add", "用法：net blacklist add <ip>");
            await ExpectAsync("remove 非法", "net blacklist remove not-an-ip", "IP 无效，请填写 IPv4 或 IPv6 地址");
            r.Add("控制台 非法 IP/CIDR/前导零/字母/多参数/缺参数/remove 非法 全部被拒并给用法或错误", invBad.Count == 0, string.Join(" ; ", invBad));
            r.Add("控制台 非法输入后文件仍只有 10.99.88.77", ReadShared(netPath) == "10.99.88.77\n", "file=[" + ReadShared(netPath).Replace("\n", "\\n") + "]");

            d = await CmdDeltaAsync("net blacklist add 2001:0DB8:0000:0000:0000:0000:0000:0001", "已加入网络黑名单：2001:db8::1");
            bool v6ok = await Task.Run(() => WaitUntil(() => ReadShared(netPath).Contains("2001:db8::1\n", StringComparison.Ordinal), 3000));
            r.Add("控制台 add IPv6 长写 → 归一 2001:db8::1 并写盘", d.Contains("已加入网络黑名单：2001:db8::1", StringComparison.Ordinal) && v6ok, "file=[" + ReadShared(netPath).Replace("\n", "\\n") + "]");
            d = await CmdDeltaAsync("net blacklist remove 2001:db8::1", "已移出网络黑名单：2001:db8::1");
            bool v6rm = await Task.Run(() => WaitUntil(() => ReadShared(netPath) == "10.99.88.77\n", 3000));
            r.Add("控制台 remove IPv6 → 已移出，文件余 10.99.88.77", d.Contains("已移出网络黑名单：2001:db8::1", StringComparison.Ordinal) && v6rm, "file=[" + ReadShared(netPath).Replace("\n", "\\n") + "]");

            d = await CmdDeltaAsync("net blacklist remove 10.99.88.77", "已移出网络黑名单：10.99.88.77");
            bool rmOk = await Task.Run(() => WaitUntil(() => File.Exists(netPath) && new FileInfo(netPath).Length == 0, 3000));
            r.Add("控制台 remove 10.99.88.77 → 已移出，NetConnect.dat 存在且 0 字节", d.Contains("已移出网络黑名单：10.99.88.77", StringComparison.Ordinal) && rmOk, "file=[" + ReadShared(netPath).Replace("\n", "\\n") + "] len=" + (File.Exists(netPath) ? new FileInfo(netPath).Length : -1));
            d = await CmdDeltaAsync("net blacklist remove 10.99.88.77", "网络黑名单没有该 IP：10.99.88.77");
            r.Add("控制台 再次 remove → 没有该 IP", d.Contains("网络黑名单没有该 IP：10.99.88.77", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 300));
            d = await CmdDeltaAsync("net blacklist list", "网络黑名单为空");
            r.Add("控制台 清空后 list → 网络黑名单为空", d.Contains("网络黑名单为空", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 200));

            // ---------- 配置热更新：config 模式 ----------
            int applyBeforeCfg = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
            d = await CmdDeltaAsync("config", "已进入配置模式", 6000);
            r.Add("config 模式进入成功，配置表中显示 netconnectarea/连接地区", d.Contains("netconnectarea", StringComparison.Ordinal) && d.Contains("连接地区", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 800));
            d = await CmdDeltaAsync("netconnectarea CN,US", "连接地区已更新：CN,US");
            string cfg1 = ReadShared(cfgPath).Replace("\r", "");
            bool cfg1Ok = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN,US &连接地区", StringComparison.Ordinal), 3000));
            bool applied1 = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > applyBeforeCfg, 4000));
            r.Add("config 模式 netconnectarea CN,US → 已更新、写回 netconnectarea=CN,US、聊天应用新策略",
                d.Contains("连接地区已更新：CN,US", StringComparison.Ordinal) && d.Contains("已设置为 CN,US", StringComparison.Ordinal) && cfg1Ok && applied1,
                NetGuardKit.Show(d.Replace("\r", ""), 500) + " | cfg=[" + cfg1.Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)) + "] applied=" + applied1);

            d = await CmdDeltaAsync("连接地区 us, cn,US", "连接地区已更新：US,CN");
            bool cfg2Ok = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=US,CN &连接地区", StringComparison.Ordinal), 3000));
            r.Add("config 模式 用中文名「连接地区」输入 us, cn,US → 规范为 US,CN 并写回",
                d.Contains("连接地区已更新：US,CN", StringComparison.Ordinal) && d.Contains("已设置为 US,CN", StringComparison.Ordinal) && cfg2Ok,
                NetGuardKit.Show(d.Replace("\r", ""), 500) + " | cfg=[" + ReadShared(cfgPath).Replace("\r", "").Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)) + "]");

            int appliedBeforeBad = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
            var badCfgDeltaTask = CmdDeltaAsync("netconnectarea ZZ", "设置失败:地区码无效，使用 ISO 官方二字母码。", 5000);
            d = await badCfgDeltaTask;
            await Task.Delay(400);
            string cfgAfterBad = ReadShared(cfgPath).Replace("\r", "");
            d += await CmdDeltaAsync("#list", "连接地区", 4000);
            r.Add("config 模式 netconnectarea ZZ → 设置失败(地区码无效)，文件仍 US,CN、内存仍 US,CN（#list 回读）、无新策略应用",
                d.Contains("netconnectarea(连接地区)设置失败:地区码无效，使用 ISO 官方二字母码。", StringComparison.Ordinal) && cfgAfterBad.Contains("netconnectarea=US,CN &连接地区", StringComparison.Ordinal)
                && d.Contains("US,CN", StringComparison.Ordinal) && CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") == appliedBeforeBad
                && !d.Contains("连接地区已更新", StringComparison.Ordinal),
                NetGuardKit.Show(d.Replace("\r", ""), 900) + " appliedDelta=" + (CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") - appliedBeforeBad));

            d = await CmdDeltaAsync("netconnectarea", "配置模式用法:<键名|中文名> <键值>;输入 exitc 退出", 4000);
            r.Add("config 模式 缺值 → 提示用法", d.Contains("配置模式用法", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 300));
            d = await CmdDeltaAsync("netconnectarea CN", "连接地区已更新：CN");
            r.Add("config 模式 netconnectarea CN → 恢复 CN 并写回", d.Contains("连接地区已更新：CN", StringComparison.Ordinal) && ReadShared(cfgPath).Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 400));

            // ---------- LAN 源地址：黑名单真实拦截 + 旧连接断开 + 回环不受影响 ----------
            d = await CmdDeltaAsync("exitc", "已退出配置模式", 4000);
            r.Add("config 模式 exitc → 回到正常命令模式", d.Contains("已退出配置模式", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 300));
            d = await CmdDeltaAsync("net blacklist list", "网络黑名单为空", 4000);
            r.Add("config 模式退出后普通命令仍可用（net blacklist list→为空）", d.Contains("网络黑名单为空", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 250));

            var lanBase = await RawProbeAsync(LanIp, cz, 3500);
            var lanCap = await NetGuardKit.HttpGetAsync($"http://{LanIp}:{chatPort}/chat/api/capabilities", null);
            r.Add("LAN 基线 192.168.1.228 连 21910 收到身份包、聊天 capabilities 200（内网放行）",
                lanBase.StartsWith("data:", StringComparison.Ordinal) && lanCap.Status == 200, $"tcp={lanBase} chat={lanCap.Status} err={lanCap.Error}");

            using var lanRaw = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000);
            var lanRawId = await NetGuardKit.ReadSomeAsync(lanRaw.GetStream(), 4096, 2000);
            using var lanChat = await NetGuardKit.TcpConnectAsync(LanIp, chatPort, 3000);
            var lanChatResp = await ChatKeepAliveGetAsync(lanChat, LanIp, chatPort);
            r.Add("LAN 旧连接 黑名单前：21910 原始连接保持、21911 keep-alive 收到 200",
                lanRawId.Length > 0 && lanChatResp.Contains(" 200 ", StringComparison.Ordinal), $"rawBytes={lanRawId.Length} chatResp=[{NetGuardKit.Show(lanChatResp, 120)}]");

            int appliedBeforeLan = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
            var beforeAddLog = ms.Out.Length;
            d = await CmdDeltaAsync($"net blacklist add {LanIp}", $"已加入网络黑名单：{LanIp}", 6000);
            bool kickLog = await WaitOutAsync($"网络黑名单：断开 {LanIp} 的 1 条连接。", 5000);
            bool fileLan = await Task.Run(() => WaitUntil(() => ReadShared(netPath).Split('\n').Contains(LanIp), 3000));
            r.Add("LAN 黑名单 add → 已加入并写盘，日志断开该 IP 旧连接 1 条（仅 21910 那条）", d.Contains($"已加入网络黑名单：{LanIp}", StringComparison.Ordinal) && kickLog && fileLan,
                NetGuardKit.Show(d.Replace("\r", ""), 350) + " | kickLog=" + kickLog + " file=[" + ReadShared(netPath).Replace("\r", "").Replace("\n", "\\n") + "] | " + NetGuardKit.Tail(ms.Out, 500));

            bool rawClosed = await NetGuardKit.WaitEofAsync(lanRaw.GetStream(), 5000);
            bool chatClosed = await NetGuardKit.WaitEofAsync(lanChat.GetStream(), 5000);
            r.Add("LAN 旧连接 拉黑后 21910 旧连接与 21911 keep-alive 旧连接都被断开", rawClosed && chatClosed, $"rawEof={rawClosed} chatEof={chatClosed}");
            bool appliedLan = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeLan, 5000));
            r.Add("LAN 黑名单 变更推送到聊天宿主（应用次数+1）", appliedLan, $"before={appliedBeforeLan} after={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")}");

            // 拒绝日志全局 1 秒限频一条：先等过当前窗口，保证这次拒绝逐条落日志。
            await WaitRejectLogWindowAsync();
            var lanDeniedTcp = await RawProbeAsync(LanIp, cz, 3000);
            bool lanDenyLog = await WaitOutAsync($"拒绝 {LanIp} 接入：Blacklisted。", 4000);
            r.Add("LAN 新连接 拉黑后 21910 拒绝（连上即断/无身份字节）并记拒绝日志", !lanDeniedTcp.StartsWith("data:", StringComparison.Ordinal) && lanDenyLog, $"tcp={lanDeniedTcp} log={lanDenyLog}");
            var lanBlockedChat = await NetGuardKit.HttpGetAsync($"http://{LanIp}:{chatPort}/chat/api/capabilities", null);
            bool lanChatDenyLog = await WaitOutAsync($"拒绝聊天连接，来源={LanIp}，原因=Blacklisted。", 4000);
            r.Add("LAN 新连接 拉黑后 21911 HTTP 被拒（Status=0）并记拒绝聊天日志", lanBlockedChat.Status == 0 && lanChatDenyLog, $"chat={lanBlockedChat.Status} err={lanBlockedChat.Error} log={lanChatDenyLog}");

            var loopTcp = await RawProbeAsync("127.0.0.1", cz);
            var loopCap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
            var loopCtrl = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
            r.Add("回环不受 LAN 黑名单影响：21910 身份包、21911 capabilities 200、21912 health 200",
                loopTcp.StartsWith("data:", StringComparison.Ordinal) && loopCap.Status == 200 && loopCtrl.Status == 200 && loopCtrl.Body.Trim() == "ok",
                $"tcp={loopTcp} cap={loopCap.Status} ctrl={loopCtrl.Status} err={loopCap.Error}");

            d = await CmdDeltaAsync("net blacklist list", LanIp, 4000);
            r.Add("控制台 list 显示 192.168.1.228", d.Contains(LanIp, StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 300));
            try { lanRaw.Dispose(); } catch { }
            try { lanChat.Dispose(); } catch { }

            int appliedBeforeLanRemove = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
            d = await CmdDeltaAsync($"net blacklist remove {LanIp}", $"已移出网络黑名单：{LanIp}", 6000);
            bool appliedRemoved = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeLanRemove, 5000));
            var lanRestoredTcp = await RawProbeAsync(LanIp, cz, 3500);
            var lanRestoredChat = await NetGuardKit.HttpGetAsync($"http://{LanIp}:{chatPort}/chat/api/capabilities", null);
            r.Add("LAN 移除黑名单 → 已移出、聊天应用次数+1、LAN 两端口恢复（21910 身份包 + 21911 200）",
                d.Contains($"已移出网络黑名单：{LanIp}", StringComparison.Ordinal) && appliedRemoved && lanRestoredTcp.StartsWith("data:", StringComparison.Ordinal) && lanRestoredChat.Status == 200,
                $"tcp={lanRestoredTcp} chat={lanRestoredChat.Status} applied={appliedRemoved} file=[" + ReadShared(netPath).Replace("\n", "\\n") + "]");
            d = await CmdDeltaAsync("net blacklist list", "网络黑名单为空", 4000);
            r.Add("LAN 移除后 list → 网络黑名单为空（remove 不踢旧连接：仅名单清空）", d.Contains("网络黑名单为空", StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 250));

            // ---------- 限额：真实 LAN 连接发大包头 ----------
            // (a) 声明 10MiB+1：只断当前连接，不封禁
            var bystander = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000);
            var byId = await NetGuardKit.ReadSomeAsync(bystander.GetStream(), 4096, 1500);
            bool overlayEof;
            using (var c = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000))
            {
                var ns = c.GetStream();
                await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
                await NetGuardKit.WriteAsync(ns, NetGuardKit.Header(0x50, 0, 0, 10485761));
                overlayEof = await NetGuardKit.WaitEofAsync(ns, 4000);
            }
            bool overLog = await WaitOutAsync("声明负载 10485761 字节，超过上限，已断开", 4000);
            await Task.Delay(300);
            string netAfterOver = ReadShared(netPath);
            r.Add("限额 声明 10MiB+1 包：只断开该连接（服务端 EOF）并记超过上限日志",
                byId.Length > 0 && overlayEof && overLog, $"eof={overlayEof} log={overLog} | {NetGuardKit.Tail(ms.Out, 500)}");
            r.Add("限额 声明 10MiB+1 包后不写盘、不封禁（NetConnect.dat 仍为空）且同 IP 另一条连接仍存活（不踢其它连接）",
                netAfterOver.Length == 0 && IsAlive(bystander), $"file=[{netAfterOver.Replace("\n", "\\n")}] bystanderAlive={IsAlive(bystander)}");
            try { bystander.Dispose(); } catch { }

            // (b) 正好 10MiB 完整负载：不断开、不封禁（读完后连接仍可继续用）
            using (var c = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000))
            {
                var ns = c.GetStream();
                await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
                await NetGuardKit.WriteAsync(ns, NetGuardKit.Header(0x52, 0, 0, 10485760));
                var chunk = new byte[1024 * 1024];
                for (var i = 0; i < 10; i++) await NetGuardKit.WriteAsync(ns, chunk, 15000);
                await Task.Delay(400);
                bool alive = IsAlive(c);
                bool followWriteOk = true;
                try { await NetGuardKit.WriteAsync(ns, NetGuardKit.Header(0x53, 0, 0, 0), 1500); } catch { followWriteOk = false; }
                await Task.Delay(200);
                string netAfterExact = ReadShared(netPath);
                r.Add("限额 正好 10MiB 完整负载：连接保持存活、后续帧仍可写入、不写盘；未出现超过上限警告",
                    alive && followWriteOk && netAfterExact.Length == 0 && !ms.Out.Contains("声明负载 10485760 字节，超过上限", StringComparison.Ordinal),
                    $"alive={alive} followWrite={followWriteOk} file=[{netAfterExact.Replace("\n", "\\n")}]");
            }

            // (c) 209715199 声明：仍只断不封；截断包头/乱序无超限头：只断不封
            using (var c = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000))
            {
                var ns = c.GetStream();
                await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
                await NetGuardKit.WriteAsync(ns, NetGuardKit.Header(0x54, 0, 0, 209715199));
                bool e = await NetGuardKit.WaitEofAsync(ns, 4000);
                await Task.Delay(250);
                r.Add("限额 声明 200MiB-1（209715199）：断开当前连接但不封禁（NetConnect.dat 仍空）",
                    e && ReadShared(netPath).Length == 0 && !ms.Out.Contains("自动封禁", StringComparison.Ordinal), $"eof={e} file=[{ReadShared(netPath).Replace("\n", "\\n")}]");
            }
            using (var c = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000))
            {
                var ns = c.GetStream();
                await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
                await NetGuardKit.WriteAsync(ns, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
                try { c.Client.Shutdown(SocketShutdown.Send); } catch { }
                bool e = await NetGuardKit.WaitEofAsync(ns, 4000);
                await Task.Delay(250);
                r.Add("异常包 半截包头(8字节)后对端关闭：服务端断开但不封禁", e && ReadShared(netPath).Length == 0, $"eof={e} file=[{ReadShared(netPath).Replace("\n", "\\n")}]");
            }
            // (d) 声明正好 200MiB：断开并自动封禁 + 踢同 IP 其它连接 + 写 NetConnect.dat
            var by2 = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000);
            await NetGuardKit.ReadSomeAsync(by2.GetStream(), 4096, 1500);
            using var byChat = await NetGuardKit.TcpConnectAsync(LanIp, chatPort, 3000);
            var byChatResp = await ChatKeepAliveGetAsync(byChat, LanIp, chatPort);
            r.Add("限额 自动封禁前 同 IP 另一条 21910 与 21911 keep-alive 均存活", IsAlive(by2) && byChatResp.Contains(" 200 ", StringComparison.Ordinal), $"tcpAlive={IsAlive(by2)} chatResp=[{NetGuardKit.Show(byChatResp, 80)}]");
            bool banEof;
            using (var c = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000))
            {
                var ns = c.GetStream();
                await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
                await NetGuardKit.WriteAsync(ns, NetGuardKit.Header(0x55, 0, 0, 209715200));
                banEof = await NetGuardKit.WaitEofAsync(ns, 4000);
            }
            bool banLog = await WaitOutAsync("自动封禁 192.168.1.228，声明负载 209715200 字节，状态 Added", 5000);
            bool banKickLog = await WaitOutAsync($"大包自动封禁：断开 {LanIp} 的", 5000);
            bool banFile = await Task.Run(() => WaitUntil(() => ReadShared(netPath) == LanIp + "\n", 4000));
            r.Add("限额 声明正好 200MiB → 自动封禁：记「自动封禁…状态 Added」、写 NetConnect.dat=192.168.1.228",
                banEof && banLog && banFile, $"eof={banEof} log={banLog} file=[{ReadShared(netPath).Replace("\n", "\\n")}] | {NetGuardKit.Tail(ms.Out, 500)}");
            bool by2Closed = await NetGuardKit.WaitEofAsync(by2.GetStream(), 5000);
            bool byChatClosed = await NetGuardKit.WaitEofAsync(byChat.GetStream(), 5000);
            r.Add("限额 自动封禁踢同 IP 其它连接：21910 旁观连接与 21911 keep-alive 都被断，日志记大包自动封禁断开数 ≥2",
                by2Closed && byChatClosed && banKickLog, $"tcp2Eof={by2Closed} chatEof={byChatClosed} kickLog={banKickLog}");
            try { by2.Dispose(); } catch { }
            var lanDenyAfterBan = await RawProbeAsync(LanIp, cz, 3000);
            var lanChatAfterBan = await NetGuardKit.HttpGetAsync($"http://{LanIp}:{chatPort}/chat/api/capabilities", null);
            r.Add("限额 自动封禁后新连接立即被拒：LAN 21910 无身份包、21911 HTTP 失败", !lanDenyAfterBan.StartsWith("data:", StringComparison.Ordinal) && lanChatAfterBan.Status == 0, $"tcp={lanDenyAfterBan} chatStatus={lanChatAfterBan.Status}");
            d = await CmdDeltaAsync("net blacklist list", LanIp, 4000);
            r.Add("控制台 list 能看到大包自动封禁的 IP", d.Contains(LanIp, StringComparison.Ordinal), NetGuardKit.Show(d.Replace("\r", ""), 300));

            // 手动 remove 可解自动封禁，再触发一次更大数（209715201）留下持久封禁供重启验证
            d = await CmdDeltaAsync($"net blacklist remove {LanIp}", $"已移出网络黑名单：{LanIp}", 6000);
            var restoredTcp2 = await RawProbeAsync(LanIp, cz, 3500);
            r.Add("大包封禁 可由手动 remove 解除：已移出后 LAN 21910 恢复身份包", d.Contains($"已移出网络黑名单：{LanIp}", StringComparison.Ordinal) && restoredTcp2.StartsWith("data:", StringComparison.Ordinal), $"tcp={restoredTcp2} file=[{ReadShared(netPath).Replace("\n", "\\n")}]");
            bool eof2;
            using (var c = await NetGuardKit.TcpConnectAsync(LanIp, cz, 3000))
            {
                var ns = c.GetStream();
                await NetGuardKit.ReadSomeAsync(ns, 4096, 1500);
                await NetGuardKit.WriteAsync(ns, NetGuardKit.Header(0x56, 0, 0, 209715201));
                eof2 = await NetGuardKit.WaitEofAsync(ns, 4000);
            }
            bool ban2Log = await WaitOutAsync("自动封禁 192.168.1.228，声明负载 209715201 字节，状态 Added", 5000);
            r.Add("限额 声明 200MiB+1（209715201）也自动封禁（边界包含）", eof2 && ban2Log && ReadShared(netPath) == LanIp + "\n", $"eof={eof2} log={ban2Log} file=[{ReadShared(netPath).Replace("\n", "\\n")}]");

            // ---------- 正常退出 ----------
            r.Add("主实例 正常路径无 [Error]/[Fatal] 日志", CountOf(ms.Out, "[Error]") == 0 && CountOf(ms.Out, "[Fatal]") == 0, "Error=" + CountOf(ms.Out, "[Error]") + " Fatal=" + CountOf(ms.Out, "[Fatal]") + " | " + NetGuardKit.Tail(ms.Out, 600));
            var exitMark = ms.Out.Length;
            ms.SendCmd("exit");
            bool exited = await Task.Run(() => ms.Proc.WaitForExit(15000));
            await Task.Delay(300);
            string exitDelta = ms.Out.Length > exitMark ? ms.Out[exitMark..] : "";
            r.Add("主实例 exit 命令 → 退出码 0，日志出现退出命令与「聊天」宿主已停止",
                exited && ms.Proc.ExitCode == 0 && exitDelta.Contains("收到退出命令", StringComparison.Ordinal) && exitDelta.Contains("宿主已停止", StringComparison.Ordinal),
                $"exited={exited} code={(exited ? ms.Proc.ExitCode : -999)} delta=[{NetGuardKit.Show(exitDelta.Replace("\r", ""), 500)}]");
            bool chatClosedAfterExit = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
            bool czClosedAfterExit = await WaitPortClosedAsync("127.0.0.1", cz, 4000);
            r.Add("主实例 退出后端口释放：21910 与聊天 21911 均关闭", chatClosedAfterExit && czClosedAfterExit, $"chatClosed={chatClosedAfterExit} czClosed={czClosedAfterExit}");
        }
        finally
        {
            try { ms.Dispose(); } catch { }
        }

        // ---------- 重启：NetConnect.dat 持久封禁在启动时生效 ----------
        var ms2 = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
        Log($"ms2 restart pid={ms2.Proc.Id}");
        try
        {
            bool up2 = ms2.WaitPort(cz, 60);
            bool guard2 = false;
            var end = Environment.TickCount64 + 20000;
            while (Environment.TickCount64 < end)
            {
                if (ms2.Out.Contains("守卫已加载：连接地区 CN，黑名单 1 条，国家库可用 True", StringComparison.Ordinal)) { guard2 = true; break; }
                if (ms2.Proc.HasExited) break;
                await Task.Delay(80);
            }
            bool chat2Up = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
            bool appliedRestart = await Task.Run(() => WaitUntil(() => ms2.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 8000));
            r.Add("重启 读回 NetConnect.dat：日志「黑名单 1 条」、聊天重新拉起并应用策略（含该 IP）",
                up2 && guard2 && chat2Up && appliedRestart, NetGuardKit.Tail(ms2.Out, 1000));
            string cfgAfterRestart = ReadShared(cfgPath);
            r.Add("重启 配置保持 CN（上次热更新落盘）", cfgAfterRestart.Replace("\r", "").Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), "cfg=" + cfgAfterRestart.Replace("\r", "").Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)));
            await WaitRejectLogWindowAsync();
            var lanRestartTcp = await RawProbeAsync(LanIp, cz, 3500);
            var lanRestartChat = await NetGuardKit.HttpGetAsync($"http://{LanIp}:{chatPort}/chat/api/capabilities", null);
            bool restartDenyMain = await Task.Run(() => WaitUntil(() => ms2.Out.Contains($"拒绝 {LanIp} 接入：Blacklisted", StringComparison.Ordinal), 5000));
            bool restartDenyChat = await Task.Run(() => WaitUntil(() => ms2.Out.Contains($"拒绝聊天连接，来源={LanIp}，原因=Blacklisted", StringComparison.Ordinal), 5000));
            r.Add("重启 自动封禁持久生效：LAN 21910 无身份包、21911 HTTP 失败、日志记 Blacklisted",
                !lanRestartTcp.StartsWith("data:", StringComparison.Ordinal) && lanRestartChat.Status == 0
                && restartDenyMain && restartDenyChat,
                $"tcp={lanRestartTcp} chat={lanRestartChat.Status} | {NetGuardKit.Tail(ms2.Out, 500)}");
            var loopRestart = await RawProbeAsync("127.0.0.1", cz);
            r.Add("重启 回环仍可连主端口（黑名单只针对该 IP）", loopRestart.StartsWith("data:", StringComparison.Ordinal), loopRestart);

            var mark2 = ms2.Out.Length;
            ms2.SendCmd($"net blacklist remove {LanIp}");
            bool removed2 = await Task.Run(() => WaitUntil(() => ReadShared(netPath).Trim() == "" && ms2.Out.IndexOf("已移出网络黑名单", mark2, StringComparison.Ordinal) >= 0, 5000));
            var lanAfterRemove2 = await RawProbeAsync(LanIp, cz, 3500);
            var lanChatAfterRemove2 = await NetGuardKit.HttpGetAsync($"http://{LanIp}:{chatPort}/chat/api/capabilities", null);
            r.Add("重启后手动 remove → 已移出，LAN 两端口立即恢复（21910 身份包 + 21911 200）",
                removed2 && lanAfterRemove2.StartsWith("data:", StringComparison.Ordinal) && lanChatAfterRemove2.Status == 200,
                $"removed={removed2} tcp={lanAfterRemove2} chat={lanChatAfterRemove2.Status} file=[{ReadShared(netPath).Replace("\n", "\\n")}]");

            // ---------- 进程异常：只杀 ZXMS，验证 Job 把聊天子进程一并带走 ----------
            r.Add("重启实例 强杀前聊天端口在线", await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 2000), "port=" + chatPort);
            try { ms2.Proc.Kill(entireProcessTree: false); } catch { }
            bool killed = await Task.Run(() => ms2.Proc.WaitForExit(8000));
            bool chatGone = await WaitPortClosedAsync("127.0.0.1", chatPort, 8000);
            bool ctrlGone = await WaitPortClosedAsync("127.0.0.1", ctrl, 4000);
            var capAfterKill = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities", null);
            r.Add("进程异常 强杀 ZXMS 后聊天子进程随 Job 退出：21911 与 21912 不再监听、HTTP 失败",
                killed && chatGone && ctrlGone && capAfterKill.Status == 0, $"killed={killed} chatGone={chatGone} ctrlGone={ctrlGone} http={capAfterKill.Status}");
        }
        finally
        {
            try { ms2.Dispose(); } catch { }
        }
    }
}
