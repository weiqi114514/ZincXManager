using System;  // 异常 / 时间
using System.Collections.Generic;  // 配置字典
using System.IO;  // 目录与文件
using System.Linq;  // 取文件 / 拼字符串
// System.Net.Sockets 不整段引入:Shared.Network 里也有个 TcpClient,会撞名
using System.Text;  // UTF-8
using System.Threading;  // Sleep
using System.Threading.Tasks;  // Task
using ZincXManagerShared.Account;  // MachineQuota:拒绝文案的唯一来源
using ZincXManagerShared.Network;  // Protocol:6001 / 6003 / RegisterLevel

namespace ZincXManagerTests;

/// <summary>
/// 套件 43:机器码注册限制(每机账号上限 <c>account.maxper</c>)。
/// <para>要验的是七件事:空机器码既不占名额也不被拦、同机满额注册被拒且不落盘、
/// 空值账号登录能把机器码补上、满额时空值账号登录被拒且存档一个字不改、
/// 已绑同机的账号登录不会自锁、已带机器码的账号换机登录不判满但机器码跟着改、
/// 上限 0 = 不限、越界值回落默认 2。</para>
/// <para>每个场景独占一个 bin 副本与端口:上一段的账号表不能被下一段继承,否则
/// 「MACH-B 已满」这类前提会串到别的用例里。</para>
/// </summary>
public static class MachineQuotaSuite
{
    /// <summary>空机器码注册 + 同机满额注册(注册口径)。</summary>
    private const int PortEmpty = 21550;

    /// <summary>空值账号登录补值。</summary>
    private const int PortFill = 21551;

    /// <summary>同机满额时空值账号登录被拒。</summary>
    private const int PortFull = 21552;

    /// <summary>已带机器码的账号换机登录。</summary>
    private const int PortMove = 21553;

    /// <summary>上限 0 = 不限(改回 2 再重启一次)。</summary>
    private const int PortUnlimited = 21554;

    /// <summary>越界值回落默认 2。</summary>
    private const int PortBadValue = 21555;

    /// <summary>全部账号共用一个口令:本套件不看密码策略。</summary>
    private const string Pass = "pw123456";

    /// <summary>本端版本:注册 / 登录按新客户端形态带版本段,不写死版本号。</summary>
    private static readonly string SelfVersion = ReadSelfVersion();

    /// <summary>从程序集读 InformationalVersion(形如 b0.5.0,SourceLink 的 +提交哈希要切掉)。</summary>
    private static string ReadSelfVersion()
    {
        var attr = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            typeof(MachineQuotaSuite).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
        var raw = attr?.InformationalVersion ?? "";   //形如 b0.5.0 或 b0.5.0+提交哈希
        var plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    /// <param name="ws">测试产物目录(不污染仓库)。</param>
    /// <param name="debugMs">服务端编译输出目录。</param>
    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs)
    {
        var r = new SuiteResult { Name = "43 机器码注册限制(每机账号上限 + 空值补值 + 换机改写)" };
        results.Add(r);

        await EmptyMachineAsync(r, ws, debugMs);
        await TouchFillAsync(r, ws, debugMs);
        await TouchDeniedAsync(r, ws, debugMs);
        await MoveMachineAsync(r, ws, debugMs);
        await UnlimitedAsync(r, ws, debugMs);
        await BadValueAsync(r, ws, debugMs);
    }

    // ---------- ① 空机器码不计数 ----------

    /// <summary>空机器码注册 3 个全放行;对照:同一台机器第 2 个带码账号被拒(证明上限确实在生效)。</summary>
    private static async Task EmptyMachineAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "machine-empty"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortEmpty, "CSharp-空机器码服", 1));

            var up = ms.WaitPort(PortEmpty);
            r.Add("空机器码段:ZXMS 监听 " + PortEmpty, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) { return; }

            var limitRead = WaitFor(() => ms.Out.Contains("[账号] 每机账号上限:1 个", StringComparison.Ordinal), 10000);
            r.Add("启动读回上限 1(配置确实生效)", limitRead,
                limitRead ? "" : FirstLine(ms.Out, "每机账号上限"));

            using var probe = await Probe.ConnectAsync("127.0.0.1", PortEmpty, "SAOS");

            var empties = new List<string>();
            foreach (var name in new[] { "em1", "em2", "em3" })
            {
                empties.Add(name + "→" + await RegisterAsync(probe, name, ""));
            }

            r.Add("空机器码连注册 3 个全 ok|(空值不计数)",
                empties.All(item => item.Split('→')[1].StartsWith("ok|", StringComparison.Ordinal)),
                string.Join(" / ", empties));

            // 对照:同一台机器容量只有 1,第一个成功、第二个被拒 —— 否则「全放行」可能只是上限没生效
            var first = await RegisterAsync(probe, "mx1", "MACH-X");
            r.Add("对照:MACH-X 第 1 个账号注册成功(空账号没占它的名额)", first.StartsWith("ok|", StringComparison.Ordinal), first);

            var second = await RegisterAsync(probe, "mx2", "MACH-X");
            r.Add("上限 1 生效:MACH-X 第 2 个账号注册被拒", second.StartsWith("err|", StringComparison.Ordinal), second);

            // ---------- ② 同机满额后被拒 ----------

            r.Add("注册被拒的文案就是 MachineQuota.RegisterDenied",
                second == "err|" + MachineQuota.RegisterDenied, second);

            var missing = AccountJson(dir, "mx2");
            r.Add("被拒账号没有落盘(User\\Data 里找不到 mx2)", missing.Length == 0, missing);

            var logged = WaitFor(() => ms.Out.Contains("[机器码] 拒绝注册 mx2", StringComparison.Ordinal), 6000);
            r.Add("服务端日志留下拒绝注册记录(线上可排查)", logged, FirstLine(ms.Out, "[机器码] 拒绝注册"));

            r.Add("账号目录里此刻是 4 个账号(3 个空 + 1 个 MACH-X)",
                CountAccounts(dir) == 4, "实际 " + CountAccounts(dir) + " 个");
        }
        catch (Exception ex)
        {
            r.Add("空机器码段跑完", false, ex.Message);
        }
        finally
        {
            ms?.Dispose();
        }
    }

    // ---------- ③ 空值账号登录补值成功 ----------

    /// <summary>干净库里注册的空值账号,登录时带机器码要能补上并落盘。</summary>
    private static async Task TouchFillAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "machine-touch-fill"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortFill, "CSharp-补机器码服", 2));

            var up = ms.WaitPort(PortFill);
            r.Add("补值段:ZXMS 监听 " + PortFill, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) { return; }

            using var probe = await Probe.ConnectAsync("127.0.0.1", PortFill, "SAOS");

            var registered = await RegisterAsync(probe, "fillme", "");
            r.Add("fillme 以空机器码注册成功", registered.StartsWith("ok|", StringComparison.Ordinal), registered);

            var logged = await LoginAsync(probe, "fillme", "MACH-A");
            r.Add("fillme 登录时带 MACH-A 放行", logged.StartsWith("ok|", StringComparison.Ordinal), logged);

            var filled = WaitFor(() => MachineIs(AccountJson(dir, "fillme"), "MACH-A"), 6000);
            r.Add("fillme 的 json 里 machine 变成了 MACH-A", filled, AccountJson(dir, "fillme"));
        }
        catch (Exception ex)
        {
            r.Add("补值段跑完", false, ex.Message);
        }
        finally
        {
            ms?.Dispose();
        }
    }

    // ---------- ④ 同机满额时空值账号登录被拒 + ⑤ 已绑同机不自锁 ----------

    /// <summary>上限 1 时,空值账号想补成一满的机器必须被拒,且两个账号的存档都不许被改动。</summary>
    private static async Task TouchDeniedAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "machine-touch-denied"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortFull, "CSharp-补值被拒服", 1));

            var up = ms.WaitPort(PortFull);
            r.Add("补值被拒段:ZXMS 监听 " + PortFull, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) { return; }

            using var probe = await Probe.ConnectAsync("127.0.0.1", PortFull, "SAOS");

            var ownerReg = await RegisterAsync(probe, "owner", "MACH-B");
            r.Add("owner 以 MACH-B 注册成功(占满名额)", ownerReg.StartsWith("ok|", StringComparison.Ordinal), ownerReg);

            var emptyReg = await RegisterAsync(probe, "empty", "");
            r.Add("empty 以空机器码注册成功(空值不占名额)", emptyReg.StartsWith("ok|", StringComparison.Ordinal), emptyReg);

            var denied = await LoginAsync(probe, "empty", "MACH-B");
            r.Add("empty 带 MACH-B 登录被拒", denied.StartsWith("err|", StringComparison.Ordinal), denied);
            r.Add("登录被拒的文案就是 MachineQuota.LoginDenied",
                denied == "err|" + MachineQuota.LoginDenied, denied);

            r.Add("被拒后 empty 的 json 里 machine 仍是空串(一字未改)",
                MachineIs(AccountJson(dir, "empty"), ""), AccountJson(dir, "empty"));
            r.Add("被拒登录没碰 owner 的 machine(仍是 MACH-B)",
                MachineIs(AccountJson(dir, "owner"), "MACH-B"), AccountJson(dir, "owner"));

            var loggedDeny = WaitFor(() => ms.Out.Contains("[机器码] 拒绝登录 empty", StringComparison.Ordinal), 6000);
            r.Add("服务端日志留下拒绝登录记录", loggedDeny, FirstLine(ms.Out, "[机器码] 拒绝登录"));

            // ---------- ⑤ 有值账号登录不被改写 ----------

            var again = await LoginAsync(probe, "owner", "MACH-B");
            r.Add("owner 回自己机器再登录放行(已绑同机不自锁)",
                again.StartsWith("ok|", StringComparison.Ordinal), again);
            r.Add("owner 再登录后 machine 仍是 MACH-B",
                MachineIs(AccountJson(dir, "owner"), "MACH-B"), AccountJson(dir, "owner"));
        }
        catch (Exception ex)
        {
            r.Add("补值被拒段跑完", false, ex.Message);
        }
        finally
        {
            ms?.Dispose();
        }
    }

    // ---------- ⑥ 已带码账号换机登录:不判满,但机器码跟着改 ----------

    /// <summary>
    /// c1 占满 MACH-C 后,原本绑在 MACH-B 的 b1 换到 MACH-C 照样放行:判满只针对「要补值」的空码账号。
    /// <para>放行的代价是 Machine 被改成本次登录机码,所以 b1 会离开 MACH-B;
    /// 对照 c1 自己回 MACH-C 也必须放行(机器满了只挡补值,不挡已绑的账号)。</para>
    /// </summary>
    private static async Task MoveMachineAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "machine-move"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortMove, "CSharp-换机服", 1));

            var up = ms.WaitPort(PortMove);
            r.Add("换机段:ZXMS 监听 " + PortMove, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) { return; }

            using var probe = await Probe.ConnectAsync("127.0.0.1", PortMove, "SAOS");

            var c1 = await RegisterAsync(probe, "c1", "MACH-C");
            r.Add("c1 以 MACH-C 注册成功(把 MACH-C 占满)", c1.StartsWith("ok|", StringComparison.Ordinal), c1);

            var b1 = await RegisterAsync(probe, "b1", "MACH-B");
            r.Add("b1 以 MACH-B 注册成功", b1.StartsWith("ok|", StringComparison.Ordinal), b1);

            var moved = await LoginAsync(probe, "b1", "MACH-C");
            r.Add("b1 换到已满的 MACH-C 登录放行(已带码账号不判满)",
                moved.StartsWith("ok|", StringComparison.Ordinal), moved);
            r.Add("放行后 b1 的 machine 已改成本次登录机码 MACH-C",
                MachineIs(AccountJson(dir, "b1"), "MACH-C"), AccountJson(dir, "b1"));

            var own = await LoginAsync(probe, "c1", "MACH-C");
            r.Add("对照:c1 回 MACH-C 登录放行(机器已满也只挡补值)", own.StartsWith("ok|", StringComparison.Ordinal), own);
        }
        catch (Exception ex)
        {
            r.Add("换机段跑完", false, ex.Message);
        }
        finally
        {
            ms?.Dispose();
        }
    }

    // ---------- ⑦ 上限 0 = 不限 ----------

    /// <summary>maxper=0:日志写「不限」、同机连注册 3 个全放行;改回 2 重启后账号还在。</summary>
    private static async Task UnlimitedAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "machine-unlimited"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortUnlimited, "CSharp-不限服", 0));

            var up = ms.WaitPort(PortUnlimited);
            r.Add("不限段:ZXMS 监听 " + PortUnlimited, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) { return; }

            var unlimitedLog = WaitFor(() => ms.Out.Contains("[账号] 每机账号上限:不限", StringComparison.Ordinal), 10000);
            r.Add("maxper=0 时启动日志写明「不限」", unlimitedLog,
                unlimitedLog ? "" : FirstLine(ms.Out, "每机账号上限"));

            using (var probe = await Probe.ConnectAsync("127.0.0.1", PortUnlimited, "SAOS"))
            {
                var acks = new List<string>();
                foreach (var name in new[] { "d1", "d2", "d3" })
                {
                    acks.Add(name + "→" + await RegisterAsync(probe, name, "MACH-D"));
                }

                r.Add("不限时同一台机器连注册 3 个全 ok|",
                    acks.All(item => item.Split('→')[1].StartsWith("ok|", StringComparison.Ordinal)), string.Join(" / ", acks));
            }

            // 改回 2 重启:账号必须还在(0 只是把判定关掉,不是不落盘)
            Stop(ref ms, PortUnlimited);
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortUnlimited, "CSharp-不限服", 2));

            var up2 = ms.WaitPort(PortUnlimited);
            r.Add("改回 2 后重启照常监听 " + PortUnlimited, up2, up2 ? "" : Svc.LastLines(ms, 6));
            if (!up2) { return; }

            var limit2 = WaitFor(() => ms.Out.Contains("[账号] 每机账号上限:2 个", StringComparison.Ordinal), 10000);
            r.Add("重启后读回上限 2", limit2, FirstLine(ms.Out, "每机账号上限"));

            using var probe2 = await Probe.ConnectAsync("127.0.0.1", PortUnlimited, "SAOS");
            var still = await LoginAsync(probe2, "d1", "MACH-D");
            r.Add("重启后 d1 带 MACH-D 仍能登录(三个账号确实落了盘)",
                still.StartsWith("ok|", StringComparison.Ordinal), still);
            r.Add("三个账号都在 User\\Data 里", CountAccounts(dir) == 3, "实际 " + CountAccounts(dir) + " 个");
        }
        catch (Exception ex)
        {
            r.Add("不限段跑完", false, ex.Message);
        }
        finally
        {
            ms?.Dispose();
        }
    }

    // ---------- ⑧ 启动读值越界回落默认 ----------

    /// <summary>maxper=70000 越界:启动日志按默认 2 处理,且同机第 3 个账号确实被拒。</summary>
    private static async Task BadValueAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "machine-bad-value"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortBadValue, "CSharp-越界服", 70000));

            var up = ms.WaitPort(PortBadValue);
            r.Add("越界段:ZXMS 监听 " + PortBadValue, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) { return; }

            var warned = WaitFor(() => ms.Out.Contains("account.maxper=70000 超出 0~65535,按默认值 2 处理", StringComparison.Ordinal), 10000);
            r.Add("越界值落回默认并留 warn 日志", warned, FirstLine(ms.Out, "account.maxper"));

            using var probe = await Probe.ConnectAsync("127.0.0.1", PortBadValue, "SAOS");
            var e1 = await RegisterAsync(probe, "e1", "MACH-E");
            var e2 = await RegisterAsync(probe, "e2", "MACH-E");
            r.Add("按默认 2:MACH-E 前两个账号注册成功",
                e1.StartsWith("ok|", StringComparison.Ordinal) && e2.StartsWith("ok|", StringComparison.Ordinal), e1 + " / " + e2);

            var e3 = await RegisterAsync(probe, "e3", "MACH-E");
            r.Add("按默认 2:MACH-E 第 3 个被拒(生效值是 2 不是 70000)",
                e3.StartsWith("err|", StringComparison.Ordinal), e3);
            r.Add("第 3 个的文案就是 MachineQuota.RegisterDenied",
                e3 == "err|" + MachineQuota.RegisterDenied, e3);
            r.Add("被拒的 e3 没有落盘", AccountJson(dir, "e3").Length == 0, AccountJson(dir, "e3"));
        }
        catch (Exception ex)
        {
            r.Add("越界段跑完", false, ex.Message);
        }
        finally
        {
            ms?.Dispose();
        }
    }

    // ================= 工具 =================

    /// <summary>一份最小可启动的 config.ini:不连官方端、不限速、机器码不必填。</summary>
    private static Dictionary<string, string> Ini(int port, string name, int maxPerMachine) => new()
    {
        ["configver"] = "2",
        ["connectOS"] = "0",
        ["linkname"] = "0",
        ["name"] = name,
        ["czport"] = port.ToString(),
        ["machine.require"] = "0",   // 不关这项,空机器码会在更前面就被「取不到主板序列号」拦掉
        ["account.maxper"] = maxPerMachine.ToString(),
        ["loginrate"] = "0",
        ["packetrate"] = "0",
    };

    /// <summary>
    /// 停掉一个实例并等端口真正放开。
    /// <para>重启用例里新进程要绑同一个端口:Kill 返回不等于套接字已释放,
    /// 直接起第二个会让新进程绑不上,后面看着像「重启后没监听」。</para>
    /// </summary>
    private static void Stop(ref Svc? svc, int port)
    {
        try
        {
            if (svc is not null)
            {
                try { svc.Proc.Kill(true); } catch { /* 已经退出 */ }
                try { svc.Proc.WaitForExit(8000); } catch { }
                svc.Dispose();
            }
        }
        catch { }
        svc = null;

        var end = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < end)
        {
            try
            {
                using var c = new System.Net.Sockets.TcpClient();
                c.Connect("127.0.0.1", port);
                Thread.Sleep(100);   // 还连着 = 端口还占着
            }
            catch
            {
                return;   // 连不上 = 端口已放开
            }
        }
    }

    /// <summary>注册一次,返回回执原文(先清掉队列里可能残留的旧回执)。</summary>
    private static async Task<string> RegisterAsync(Probe probe, string user, string machine)
    {
        probe.DrainQueued(Protocol.AccountRegisterAck);
        await probe.RegisterAsync(user, Pass, FixtureMachine(machine), 8000, SelfVersion);
        return probe.LastAck ?? "(无回执)";
    }

    /// <summary>登录一次,返回回执原文(只读这条请求的回执)。</summary>
    private static async Task<string> LoginAsync(Probe probe, string user, string machine)
        => await probe.LoginAgainAsync(user, Pass, FixtureMachine(machine), Protocol.RegisterLevel, "zxms", 8000, SelfVersion) ?? "(无回执)";

    /// <summary>把夹具标签转成旧客户端合法的 64 位小写十六进制;空串保持空串。</summary>
    private static string FixtureMachine(string label)
        => label.Length == 0 ? "" : TestMachine.Hex(label);

    /// <summary>按账号名找它的 json 全文;找不到返回空串。</summary>
    private static string AccountJson(string dir, string name)
    {
        var dataDir = Path.Combine(dir, "User", "Data");
        if (!Directory.Exists(dataDir)) { return ""; }

        foreach (var file in Directory.GetFiles(dataDir, "*.json"))
        {
            var text = ReadShared(file);
            if (text.Contains("\"name\":\"" + name + "\"", StringComparison.Ordinal)) { return text; }
        }

        return "";
    }

    /// <summary>账号目录里现有几个 json。</summary>
    private static int CountAccounts(string dir)
    {
        var dataDir = Path.Combine(dir, "User", "Data");
        return Directory.Exists(dataDir) ? Directory.GetFiles(dataDir, "*.json").Length : 0;
    }

    /// <summary>json 里的 machine 是不是这个值(空串与带值能区分开)。</summary>
    private static bool MachineIs(string json, string machine)
        => json.Contains("\"machine\":\"" + FixtureMachine(machine) + "\"", StringComparison.Ordinal);

    /// <summary>读服务端正在写的文件:FileShare.ReadWrite 打开,免得把它的写入顶掉。</summary>
    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>轮询等一个条件成立(落盘不是即时的)。</summary>
    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (condition()) { return true; }
            Thread.Sleep(120);
        }
        return condition();
    }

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
}
