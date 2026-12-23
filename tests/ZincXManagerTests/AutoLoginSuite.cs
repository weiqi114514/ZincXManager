using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using ZincXManagerServer.Login;      // AutoLoginGuard
using ZincXManagerShared.Account;    // LoginRecordRule / PasswordHash / LoginProof
using ZincXManagerShared.Network;    // Protocol

namespace ZincXManagerTests;

/// <summary>
/// 套件 41:管理账号免登录(记录规则 + 同机校验 + 真起 ZXMS 走一遍)。
/// <para>分三段:① LoginRecordRule 纯函数边界;② AutoLoginGuard 纯函数边界;
/// ③ 真起一台 ZXMS,分别用回环与局域网连进去,验证放行与三类拒绝的日志与回执。</para>
/// </summary>
internal static class AutoLoginSuite
{
    /// <summary>本套件独占端口(避开 214xx / 215xx 已占用的段)。</summary>
    private const int Port = 21540;

    /// <summary>机器码:旧客户端真实格式(64 位小写十六进制),值只需与存档对得上。</summary>
    private static readonly string Machine = TestMachine.Hex("auto-login-machine-a");
    /// <summary>换机用例用的另一台机器:同样是合法格式但值不同。</summary>
    private static readonly string OtherMachine = TestMachine.Hex("another-machine");

    /// <summary>跑这一套断言的入口。</summary>
    /// <param name="results">总结果表。</param>
    /// <param name="ws">工作目录(临时实例放它下面的 _zxt)。</param>
    /// <param name="debugMs">ZXMS 的 bin 目录。</param>
    internal static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs)
    {
        var r = new SuiteResult { Name = "41 管理账号免登录(记录规则 + 同机校验 + 真起 ZXMS)" };
        results.Add(r);

        RunRuleChecks(r);
        RunGuardChecks(r);
        await RunLiveAsync(r, ws, debugMs);
    }

    // ================= ① LoginRecordRule =================

    /// <summary>「是不是管理账号 / 哪一端」的边界:新标记优先,老配置按等级反推。</summary>
    private static void RunRuleChecks(SuiteResult r)
    {
        // 老配置没标记:按上次等级反推
        r.Add("HAdmin + 无标记 → 管理账号", LoginRecordRule.IsAdmin("HAdmin", ""));
        r.Add("Player + 无标记 → 不是管理账号", !LoginRecordRule.IsAdmin("Player", ""));
        r.Add("System + 无标记 → 管理账号", LoginRecordRule.IsAdmin("System", ""));

        // 有标记就听标记:标记优先于等级
        r.Add("Player + 标记 1 → 管理账号", LoginRecordRule.IsAdmin("Player", "1"));
        r.Add("HAdmin + 标记 0 → 不是管理账号", !LoginRecordRule.IsAdmin("HAdmin", "0"));

        // 哪一端
        r.Add("Admin + 无标记 → zxmos", LoginRecordRule.Side("Admin", "") == "zxmos",
            LoginRecordRule.Side("Admin", ""));
        r.Add("HAdmin + 无标记 → zxms", LoginRecordRule.Side("HAdmin", "") == "zxms",
            LoginRecordRule.Side("HAdmin", ""));
        // Player / System 在两套等级表里都有,单看等级判不出端:规则返回空串,由调用方按原规则兜底
        // (空串不是「判成某一端」,不能断言成 zxms —— 那会把老配置玩家推回本端查库)
        r.Add("Player + 无标记 → 空串(判不出)", LoginRecordRule.Side("Player", "") == "",
            "[" + LoginRecordRule.Side("Player", "") + "]");
        r.Add("System + zxmos → zxmos", LoginRecordRule.Side("System", "zxmos") == "zxmos",
            LoginRecordRule.Side("System", "zxmos"));
        r.Add("System + 无标记 → 空串(判不出)", LoginRecordRule.Side("System", "") == "",
            "[" + LoginRecordRule.Side("System", "") + "]");
        r.Add("不认识的等级 → 空串(判不出)", LoginRecordRule.Side("NotALevel", "") == "",
            "[" + LoginRecordRule.Side("NotALevel", "") + "]");

        // 调用方兜底:客户端 AccountLevels.SideFor 拿到空串时的结果(用例里照抄一份,测试项目不引用客户端)
        r.Add("Player 判不出 + 兜底 → zxmos(玩家官方优先)", SideFor("OS", false, "ZXMS") == "zxmos",
            SideFor("OS", false, "ZXMS"));
        r.Add("HAdmin 判不出 + 兜底 → zxms", SideFor("OS", true, "ZXMS") == "zxms",
            SideFor("OS", true, "ZXMS"));
        r.Add("zxms 标记大小写不敏感", LoginRecordRule.Side("Player", " ZXMS ") == "zxms",
            LoginRecordRule.Side("Player", " ZXMS "));
    }

    // ================= ② AutoLoginGuard =================

    /// <summary>拿不到真实 IP 的判定与非盲 IP 的判定。</summary>
    private static void RunGuardChecks(SuiteResult r)
    {
        foreach (var ip in new[] { "127.0.0.1", "127.8.9.10", "::1", "::ffff:127.0.0.1", "169.254.3.4", "fe80::1" })
        {
            r.Add($"盲 IP {ip} → 判为拿不到真实 IP", AutoLoginGuard.IsBlindIp(ip));
        }

        foreach (var ip in new[] { "192.168.1.20", "203.0.113.9" })
        {
            r.Add($"正常 IP {ip} → 不判盲", !AutoLoginGuard.IsBlindIp(ip));
        }

        r.Add("空串 IP → 判盲", AutoLoginGuard.IsBlindIp(""));
        r.Add("不是 IP 的字符串 → 判盲", AutoLoginGuard.IsBlindIp("not-an-ip"));

        // 三项全一致才放行
        r.Add("机器码与 IP 全一致 → 放行",
            AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "192.168.1.20") is null,
            AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "192.168.1.20") ?? "(null)");

        r.Add("本次机器码为空 → 拒绝",
            AutoLoginGuard.Check("192.168.1.20", "", "M1", "192.168.1.20") is not null,
            AutoLoginGuard.Check("192.168.1.20", "", "M1", "192.168.1.20") ?? "(null)");
        r.Add("存档机器码为空 → 拒绝",
            AutoLoginGuard.Check("192.168.1.20", "M1", "", "192.168.1.20") is not null,
            AutoLoginGuard.Check("192.168.1.20", "M1", "", "192.168.1.20") ?? "(null)");
        r.Add("机器码不同 → 拒绝",
            AutoLoginGuard.Check("192.168.1.20", "M1", "M2", "192.168.1.20") is not null,
            AutoLoginGuard.Check("192.168.1.20", "M1", "M2", "192.168.1.20") ?? "(null)");
        r.Add("存档 IP 为空 → 拒绝",
            AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "") is not null,
            AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "") ?? "(null)");
        r.Add("IP 不同 → 拒绝",
            AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "192.168.1.21") is not null,
            AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "192.168.1.21") ?? "(null)");

        // 三种原因要能区分开(客户端拿到的提示不一样)
        var blind = AutoLoginGuard.Check("127.0.0.1", "M1", "M1", "127.0.0.1") ?? "";
        var machineBad = AutoLoginGuard.Check("192.168.1.20", "M9", "M1", "192.168.1.20") ?? "";
        var ipBad = AutoLoginGuard.Check("192.168.1.20", "M1", "M1", "192.168.1.21") ?? "";
        r.Add("盲 IP 的原因文案含「拿不到真实 IP」", blind.Contains("拿不到真实 IP", StringComparison.Ordinal), blind);
        r.Add("机器码不符的原因文案含「不是上次登录的那台机器」",
            machineBad.Contains("不是上次登录的那台机器", StringComparison.Ordinal), machineBad);
        r.Add("IP 不符的原因文案含「出口 IP 与上次登录不同」",
            ipBad.Contains("出口 IP 与上次登录不同", StringComparison.Ordinal), ipBad);
    }

    // ================= ③ 真起 ZXMS =================

    /// <summary>真服务端:回环必拒、玩家放行、局域网同机放行、换机器码拒绝。</summary>
    private static async Task RunLiveAsync(SuiteResult r, string ws, string debugMs)
    {
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "autologin"));
            using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini());
            if (!ms.WaitPort(Port))
            {
                r.Add("ZXMS 监听 " + Port, false, Svc.LastLines(ms, 6));
                return;
            }
            r.Add("ZXMS 监听 " + Port, true);

            // 管理账号只能在服务端建
            ms.SendCmd("user reg autoadm pw123456 HAdmin");
            var adminReady = WaitFor(() => ms.Out.Contains("[账号] 已创建 autoadm(HAdmin)", StringComparison.Ordinal), 8000);
            r.Add("建出管理账号 autoadm(HAdmin)", adminReady, FirstLine(ms.Out, "[账号] 已创建"));

            ms.SendCmd("user reg autoplayer pw123456 Player");
            var playerReady = WaitFor(() => ms.Out.Contains("[账号] 已创建 autoplayer(Player)", StringComparison.Ordinal), 8000);
            r.Add("建出玩家账号 autoplayer(Player)", playerReady, FirstLine(ms.Out, "[账号] 已创建"));

            // ---- 回环:管理账号免登录必须拒(拿不到真实 IP) ----
            using (var loop = await Probe.ConnectAsync("127.0.0.1", Port, "OS"))
            {
                var ok = await loop.LoginAsync("autoadm", "pw123456", Machine, "HAdmin", "zxms", 8000, "", autoLogin: true);
                var ack = loop.LastAck ?? "";
                r.Add("回环 + HAdmin + 免登录 → 被拒", !ok, ack);
                r.Add("拒绝原因是「拿不到真实 IP」", ack.Contains("拿不到真实 IP", StringComparison.Ordinal), ack);

                // 被拒之后同一条连接还能手输密码进去:服务端只 break,没断开。
                // 不能再用 LoginAsync:它走 WaitAsync,会先命中前面那条 err 回执的缓存,
                // 把旧结论原样返回来,看着像"又被拒了一次"。改用 StartReader + TakeQueuedAsync 读新包。
                var againAck = await loop.LoginAgainAsync("autoadm", "pw123456", Machine, "HAdmin", "zxms");
                r.Add("同一条连接被拒后手输密码 → 放行(用户能自救)",
                    againAck?.StartsWith("ok|") == true, againAck ?? "没收到");
            }

            // ---- 回环:玩家免登录不受同机校验约束 ----
            using (var loopPlayer = await Probe.ConnectAsync("127.0.0.1", Port, "OS"))
            {
                var ok = await loopPlayer.LoginAsync("autoplayer", "pw123456", Machine, "Player", "zxms", 8000, "", autoLogin: true);
                r.Add("回环 + Player + 免登录 → 放行(不看同机)", ok, loopPlayer.LastAck ?? "");
            }

            // ---- 回环:手输密码(auto=0)也放行 ----
            using (var manual = await Probe.ConnectAsync("127.0.0.1", Port, "OS"))
            {
                var ok = await manual.LoginAsync("autoadm", "pw123456", Machine, "HAdmin", "zxms");
                r.Add("回环 + HAdmin + 手输密码 → 放行", ok, manual.LastAck ?? "");
            }

            // ---- 局域网:先手输一次把基线写成(机器码, 本机 LAN IP),再免登录 ----
            var lanIp = await FindLanAddressAsync(Port);
            if (lanIp is null)
            {
                r.Note("本机没有可达的局域网 IPv4,局域网三条用例跳过(回环三条已覆盖校验分支)");
                return;
            }
            r.Note("局域网地址:" + lanIp);

            using (var seed = await Probe.ConnectAsync(lanIp, Port, "OS"))
            {
                var ok = await seed.LoginAsync("autoadm", "pw123456", Machine, "HAdmin", "zxms");
                r.Add("局域网 + 手输密码(写下基线)", ok, seed.LastAck ?? "");
            }

            using (var same = await Probe.ConnectAsync(lanIp, Port, "OS"))
            {
                var ok = await same.LoginAsync("autoadm", "pw123456", Machine, "HAdmin", "zxms", 8000, "", autoLogin: true);
                r.Add("局域网 + HAdmin + 免登录(与基线一致) → 放行", ok, same.LastAck ?? "");
            }

            using (var otherMachine = await Probe.ConnectAsync(lanIp, Port, "OS"))
            {
                var ok = await otherMachine.LoginAsync("autoadm", "pw123456", OtherMachine, "HAdmin", "zxms", 8000, "", autoLogin: true);
                var ack = otherMachine.LastAck ?? "";
                r.Add("局域网 + 换机器码 + 免登录 → 被拒", !ok, ack);
                r.Add("拒绝原因是「不是上次登录的那台机器」",
                    ack.Contains("不是上次登录的那台机器", StringComparison.Ordinal), ack);
            }

            // 同机手输密码不该被拦:校验只对免登录生效
            using (var manualOther = await Probe.ConnectAsync(lanIp, Port, "OS"))
            {
                var ok = await manualOther.LoginAsync("autoadm", "pw123456", OtherMachine, "HAdmin", "zxms");
                r.Add("局域网 + 换机器码 + 手输密码 → 放行(校验只对免登录)", ok, manualOther.LastAck ?? "");
            }

            // 服务端日志:拒绝行必须落在日志里,否则线上排查看不到
            var log = ms.Out;
            r.Add("日志里有免登录拒绝记录", log.Contains("[免登录] 拒绝", StringComparison.Ordinal),
                FirstLine(log, "[免登录] 拒绝"));
            r.Add("日志里拒绝记录带了连接来源", log.Contains("← 127.0.0.1", StringComparison.Ordinal)
                || log.Contains("← " + lanIp, StringComparison.Ordinal),
                FirstLine(log, "[免登录] 拒绝"));
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }
    }

    /// <summary>本机可达的局域网 IPv4:逐个候选试连,能连上的那个就是本机出口地址。</summary>
    private static async Task<string?> FindLanAddressAsync(int port)
    {
        var candidates = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) { continue; }
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) { continue; }
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) { continue; }
                    var s = ua.Address.ToString();
                    if (s.StartsWith("127.", StringComparison.Ordinal) || s.StartsWith("169.254.", StringComparison.Ordinal)) { continue; }
                    if (!candidates.Contains(s)) { candidates.Add(s); }
                }
            }
        }
        catch { /* 取不到网卡就按没有局域网处理 */ }

        foreach (var ip in candidates)
        {
            try
            {
                using var probe = await Probe.ConnectAsync(ip, port, "OS", 3000);
                return ip;
            }
            catch { /* 这个地址连不进来,换下一个 */ }
        }

        return null;
    }

    /// <summary>一份最小可启动的 config.ini:不连官方端、不限速。</summary>
    private static Dictionary<string, string> Ini() => new()
    {
        ["configver"] = "2",
        ["connectOS"] = "0",
        ["linkname"] = "0",
        ["name"] = "CSharp-免登录服",
        ["czport"] = Port.ToString(),
        ["loginrate"] = "0",
        ["machine.require"] = "0",
        ["officialcheck"] = "0",
    };

    /// <summary>输出里第一条含这段字的那一行(失败详情用)。</summary>
    private static string FirstLine(string text, string contains)
    {
        foreach (var line in text.Split('\n'))
        {
            var t = line.TrimEnd('\r');
            if (t.Contains(contains, StringComparison.Ordinal)) { return t.Trim(); }
        }

        return "没找到含「" + contains + "」的行";
    }

    /// <summary>
    /// 客户端侧判定:按登录记录的等级与 mode 反查这次会不会真的重放。
    /// <para>不能只看服务端「没出现拒绝行」就断言走了免登录——手输密码也是登录成功。
    /// 这里把客户端的门槛规则抄一遍:等级不在当前模式允许的管理等级表里就不重放。</para>
    /// </summary>
    internal static bool WouldReplay(string level, bool isAdmin, string side, string mode)
        => Array.IndexOf(AllowedLevels(mode, isAdmin, side), level) >= 0;

    /// <summary>客户端 AccountLevels.For 的等价实现(见 ZincXManagerClient\Models\AccountLevels.cs)。</summary>
    private static string[] AllowedLevels(string mode, bool isAdmin, string side)
    {
        if (!isAdmin) { return ["Player"]; }

        if (mode == "OOS") { return ["Admin", "System"]; }

        if (mode == "OS") { return ["LAdmin", "HAdmin", "System"]; }

        return side == "zxmos" ? ["Admin", "System"] : ["LAdmin", "HAdmin", "System"];
    }

    /// <summary>
    /// 客户端 AccountLevels.SideFor 的等价实现(见 ZincXManagerClient\Models\AccountLevels.cs:38-51)。
    /// <para>规则判不出端时由它兜底:玩家恒 zxmos(官方优先),管理账号看 mode 与下拉。</para>
    /// </summary>
    private static string SideFor(string mode, bool isAdmin, string adminSide)
    {
        if (!isAdmin) { return "zxmos"; }

        if (mode == "OOS") { return "zxmos"; }

        if (mode == "OS") { return "zxms"; }

        return adminSide == "ZXMOS" ? "zxmos" : "zxms";
    }

    /// <summary>轮询等条件成立。</summary>
    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (condition()) { return true; }
            System.Threading.Thread.Sleep(120);
        }

        return condition();
    }
}
