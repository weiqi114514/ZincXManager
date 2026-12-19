using System.Net;
using System.Net.Sockets;
using System.Text;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    // ================================================================ 启动配置：有效 [net] 才加载；非法/缺失/旧扁平配置一律拒绝外网

    /// <summary>写一份带 [zxms] 与 [net] 的最小 config.ini（UTF-8 无 BOM）。</summary>
    private static void WriteServerConfig(string path, IReadOnlyDictionary<string, string> kv, params string[] netLines)
    {
        var lines = new List<string> { "[zxms]" };
        foreach (var p in kv) lines.Add($"{p.Key}={p.Value}");
        lines.Add("");
        lines.Add("[net]");
        lines.AddRange(netLines);
        lines.Add("");
        File.WriteAllText(path, string.Join("\n", lines), new UTF8Encoding(false));
    }

    /// <summary>从本机非内网源地址发原始 TCP：拿到服务端先发字节=data:N；连上即被关=eof；异常=error:类型。</summary>
    private static async Task<string> RawProbeFromAsync(string bindIp, string targetIp, int port, int timeoutMs = 3000)
    {
        try
        {
            using var c = new TcpClient(AddressFamily.InterNetwork);
            c.Client.Bind(new IPEndPoint(IPAddress.Parse(bindIp), 0));
            using var cts = new CancellationTokenSource(timeoutMs);
            await c.ConnectAsync(IPAddress.Parse(targetIp), port, cts.Token);
            var b = await NetGuardKit.ReadSomeAsync(c.GetStream(), 4096, 1500);
            return b.Length > 0 ? "data:" + b.Length : "eof";
        }
        catch (Exception ex) { return "error:" + ex.GetType().Name; }
    }

    /// <summary>等 1 秒拒绝日志窗口过去：TcpServer 限频后同窗口只逐条记第一条拒绝，其余并入下一条日志的摘要、不再单独出现。</summary>
    private static Task WaitRejectLogWindowAsync() => Task.Delay(1250);

    /// <summary>从本机非内网源地址发一个 HTTP GET，返回收到的 ASCII 或 error:类型:消息。</summary>
    private static async Task<string> SourceHttpProbeAsync(string bindIp, string targetIp, int port, string path, int timeoutMs = 3000)
    {
        try
        {
            using var c = new TcpClient(AddressFamily.InterNetwork);
            c.Client.Bind(new IPEndPoint(IPAddress.Parse(bindIp), 0));
            using var cts = new CancellationTokenSource(timeoutMs);
            await c.ConnectAsync(IPAddress.Parse(targetIp), port, cts.Token);
            var ns = c.GetStream();
            var req = $"GET {path} HTTP/1.1\r\nHost: {targetIp}:{port}\r\nConnection: close\r\n\r\n";
            await NetGuardKit.WriteAsync(ns, Encoding.ASCII.GetBytes(req), 2000);
            var b = await NetGuardKit.ReadSomeAsync(ns, 8192, 2000);
            return Encoding.ASCII.GetString(b);
        }
        catch (Exception ex) { return "error:" + ex.GetType().Name + ":" + ex.Message; }
    }

    /// <summary>等一个已建立的 TCP 连接被对端关闭/中止：读回 0 或 IO/Socket 异常=true；超时仍开=false。</summary>
    private static async Task<bool> WaitUntilClosedAsync(TcpClient c, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        try
        {
            var buf = new byte[64];
            while (true)
            {
                int remain = (int)(deadline - Environment.TickCount64);
                if (remain <= 0) return false;
                using var cts = new CancellationTokenSource(remain);
                int n = await c.GetStream().ReadAsync(buf, cts.Token);
                if (n == 0) return true;
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return true; }
        catch (SocketException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }

    private static async Task RunInvalidStartupAsync(SuiteResult r, string ws, string debugMs, string debugChat, string root)
    {
        var chatExe = Path.Combine(debugChat, "ZincXManagerChat.exe");
        const string nonLocal = "26.38.105.43";

        // 把 config.ini 的 netconnectarea 行按所在分组归位：迁移后只允许出现在 [net]。
        static (bool hasNet, string[] areaLines, bool areaInZxms) ParseArea(string text)
        {
            var areas = new List<string>();
            bool hasNet = false, areaInZxms = false;
            string group = "";
            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                var t = raw.Trim();
                if (t.StartsWith('[') && t.EndsWith(']'))
                {
                    group = t;
                    if (t.Equals("[net]", StringComparison.OrdinalIgnoreCase)) hasNet = true;
                    continue;
                }
                if (!t.StartsWith("netconnectarea=", StringComparison.Ordinal)) continue;
                areas.Add(t);
                if (group.Equals("[zxms]", StringComparison.OrdinalIgnoreCase)) areaInZxms = true;
            }
            return (hasNet, areas.ToArray(), areaInZxms);
        }

        // ---------- A) 已有配置 [net] netconnectarea=ZZ：fail-closed 拒绝外网，不改写配置；config 修正后恢复并推送 ----------
        {
            int cz = 21913, chatPort = 21914, ctrl = 21915;
            var dir = Path.Combine(root, "start-invalid");
            Svc.PrepareBin(debugMs, dir);
            var cfgPath = Path.Combine(dir, "config.ini");
            var netPath = Path.Combine(dir, "NetConnect.dat");
            var kv = new Dictionary<string, string>
            {
                ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "安全线测试服A",
                ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(), ["chatexe"] = chatExe,
                ["chatsecret"] = "invalid-start-secret-0123456789abcdef",
            };
            WriteServerConfig(cfgPath, kv, "netconnectarea=ZZ");
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                bool up = ms.WaitPort(cz, 60);
                bool errLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("连接地区配置无效：地区码无效，使用 ISO 官方二字母码。原值：「ZZ」。 已拒绝外网连接，请修正 config.ini 的 [net] netconnectarea 后重启。", StringComparison.Ordinal), 20000));
                bool guard = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 无效（拒绝外网），黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 10000));
                r.Add("启动非法 [net]=ZZ config 写 netconnectarea=ZZ → 报 Error「连接地区配置无效…原值：「ZZ」…已拒绝外网连接」且守卫为无效（拒绝外网）",
                    up && errLog && guard, NetGuardKit.Tail(ms.Out, 1400));

                string cfgAfter = ReadShared(cfgPath).Replace("\r", "");
                string areaLine = cfgAfter.Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)) ?? "<none>";
                r.Add("启动非法 [net]=ZZ 配置不被改写：netconnectarea 原行仍是 ZZ，文件没有 netconnectarea=CN",
                    areaLine == "netconnectarea=ZZ" && !cfgAfter.Contains("netconnectarea=CN", StringComparison.Ordinal), "行=[" + areaLine + "]");

                bool chatUp = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool deferLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天端口=21914，控制端口=21915，等待宿主推送策略，推送前拒绝非内网连接，黑名单=0，国家库可用=True。", StringComparison.Ordinal), 10000));
                var h = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                await Task.Delay(300);
                // 无效配置（地区名单空）也要推初始快照：宿主不停在 defer，聊天按 fail-closed 立即应用
                bool appliedInvalid = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 8000));
                r.Add("启动非法 [net]=ZZ 聊天宿主仍被拉起（进程 defer 日志）、health 200 ok；ZXMS 立即推送空地区快照，聊天已应用（不再停在 defer）",
                    chatUp && deferLog && h.Status == 200 && h.Body.Trim() == "ok" && appliedInvalid,
                    $"chatUp={chatUp} defer={deferLog} health={h.Status} applied={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} | {NetGuardKit.Tail(ms.Out, 700)}");

                var loopTcp = await RawProbeAsync("127.0.0.1", cz);
                var loopCap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                r.Add("启动非法 [net]=ZZ 回环/内网仍放行：主端口 21913 回环收到身份包、聊天回环 capabilities 200",
                    loopTcp.StartsWith("data:", StringComparison.Ordinal) && loopCap.Status == 200, $"tcp={loopTcp} cap={loopCap.Status}");

                var nlTcp = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nlDenyLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：ConfigurationInvalid。", StringComparison.Ordinal), 6000));
                r.Add($"启动非法 [net]=ZZ 非内网源 {nonLocal} 连主端口 21913 被拒（无身份包）并记 ConfigurationInvalid",
                    !nlTcp.StartsWith("data:", StringComparison.Ordinal) && nlDenyLog, $"tcp={nlTcp} log={nlDenyLog}");

                var nlChat = await SourceHttpProbeAsync(nonLocal, nonLocal, chatPort, "/chat/api/capabilities");
                bool nlChatDenyLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因=ConfigurationInvalid。", StringComparison.Ordinal), 6000));
                r.Add($"启动非法 [net]=ZZ 非内网源 {nonLocal} 连聊天 21914 被拒（无 200 响应）并记 ConfigurationInvalid",
                    !nlChat.Contains(" 200 ", StringComparison.Ordinal) && nlChatDenyLog, $"chat=[{NetGuardKit.Show(nlChat, 200)}] log={nlChatDenyLog}");

                // 无效配置（areas 空、fail-closed）下运行时黑名单变更仍要同步到聊天：add 内网回环地址 → 聊天旧连接被踢、新连接被拒、NetConnect.dat 同步；remove 后恢复
                {
                    using var keep = new TcpClient();
                    await keep.ConnectAsync(IPAddress.Loopback, chatPort);
                    await Task.Delay(200);
                    bool keepOpenBefore = keep.Connected;
                    int appliedBeforeAdd = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                    var markAdd = ms.Out.Length;
                    ms.SendCmd("net blacklist add 127.0.0.1");
                    bool addMsg = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已加入网络黑名单：127.0.0.1", markAdd, StringComparison.Ordinal) >= 0, 6000));
                    bool addApplied = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeAdd, 6000));
                    bool addLog = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("拒绝聊天连接，来源=127.0.0.1，原因=Blacklisted。", markAdd, StringComparison.Ordinal) >= 0, 8000));
                    bool addPersist = await Task.Run(() => WaitUntil(() => { try { return File.Exists(netPath) && ReadShared(netPath).Contains("127.0.0.1", StringComparison.Ordinal); } catch { return false; } }, 5000));
                    bool kicked = await Task.Run(() => WaitUntilClosedAsync(keep, 4000));
                    var capAfterAdd = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                    var hAfterAdd = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                    var tcpAfterAdd = await RawProbeAsync("127.0.0.1", cz);
                    if (!addLog)
                    {
                        // 聊天拒绝日志全局每秒只记一条：上一条来自非内网源的拒绝可能刚占配额，隔 1.2 秒再连一次
                        await WaitRejectLogWindowAsync();
                        await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                        addLog = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("拒绝聊天连接，来源=127.0.0.1，原因=Blacklisted。", markAdd, StringComparison.Ordinal) >= 0, 6000));
                    }
                    r.Add("无效配置下运行时 add 回环 127.0.0.1 → 已加入且写 NetConnect.dat；聊天 old keep-alive 被踢、新连接被拒（Blacklisted）、控制口 health 仍 200；主端口回环也被拒",
                        keepOpenBefore && addMsg && addApplied && addLog && addPersist && kicked && !capAfterAdd.Body.Contains(" 200 ", StringComparison.Ordinal)
                        && hAfterAdd.Status == 200 && hAfterAdd.Body.Trim() == "ok" && !tcpAfterAdd.StartsWith("data:", StringComparison.Ordinal),
                        $"keepOpen={keepOpenBefore} msg={addMsg} applied={addApplied} log={addLog} file={addPersist} kicked={kicked} capStatus={capAfterAdd.Status} health={hAfterAdd.Status} tcp={tcpAfterAdd} | {NetGuardKit.Show(ms.Out.Substring(Math.Min(markAdd, ms.Out.Length)).Replace("\r", ""), 900)}");

                    int appliedBeforeRm = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                    var markRm = ms.Out.Length;
                    ms.SendCmd("net blacklist remove 127.0.0.1");
                    bool rmMsg = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已移出网络黑名单：127.0.0.1", markRm, StringComparison.Ordinal) >= 0, 6000));
                    bool rmApplied = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeRm, 6000));
                    await Task.Delay(250);
                    var capAfterRm = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                    var tcpAfterRm = await RawProbeAsync("127.0.0.1", cz);
                    bool rmEmpty = !File.Exists(netPath) || new FileInfo(netPath).Length == 0;
                    r.Add("无效配置下 remove 127.0.0.1 → 已移出并再次推聊天；回环聊天 capabilities 200、主端口回环恢复收到身份包、NetConnect.dat 为空",
                        rmMsg && rmApplied && capAfterRm.Status == 200 && tcpAfterRm.StartsWith("data:", StringComparison.Ordinal) && rmEmpty,
                        $"msg={rmMsg} applied={rmApplied} cap={capAfterRm.Status} tcp={tcpAfterRm} fileEmpty={rmEmpty}");
                }

                // config 模式修正为 CN：写回规范值、推送聊天、公网按国家库拒绝
                var markCfg = ms.Out.Length;
                int appliedBeforeFix = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                ms.SendCmd("config");
                bool cfgMode = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已进入配置模式", markCfg, StringComparison.Ordinal) >= 0, 6000));
                var markFix = ms.Out.Length;
                ms.SendCmd("netconnectarea CN");
                // fail-closed 初始态的配置表中文名回落为键名（观察项），成功回显按「已设置为 CN」断言
                bool fixLogged = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("连接地区已更新：CN", markFix, StringComparison.Ordinal) >= 0 && ms.Out.IndexOf("已设置为 CN", markFix, StringComparison.Ordinal) >= 0, 6000));
                bool fixCfg = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), 4000));
                bool appliedAfterFix = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeFix, 6000));
                string fixLine = ReadShared(cfgPath).Replace("\r", "").Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)) ?? "";
                r.Add("启动非法 [net]=ZZ 后经 config 模式改 netconnectarea CN → 已更新、写回 CN &连接地区、聊天收到策略并应用",
                    cfgMode && fixLogged && fixCfg && appliedAfterFix,
                    $"cfgMode={cfgMode} fix={fixLogged} appliedBefore={appliedBeforeFix} appliedAfter={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} delta={appliedAfterFix} 行=[{fixLine}] | {NetGuardKit.Show(ms.Out.Substring(Math.Min(markCfg, ms.Out.Length)), 900)}");

                // 公开源在恢复后的判定由离线国家库决定：CN → 放行；未知 → UnknownLocation；其它国家 → CountryNotAllowed
                string expectedReason;
                try
                {
                    using var db = new IpCountryDb(Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb"));
                    var lk = db.Lookup(IPAddress.Parse(nonLocal));
                    expectedReason = lk.CountryCode is null ? "UnknownLocation" : (lk.CountryCode == "CN" ? "Allowed" : "CountryNotAllowed");
                    Log($"USABILITY nonLocalCountry={nonLocal} dbAvailable={lk.DatabaseAvailable} country={lk.CountryCode ?? "<null>"} expectedAfterFix={expectedReason}");
                }
                catch (Exception ex) { expectedReason = "LookupError:" + ex.GetType().Name; }
                // 前面「拉黑回环」的拒绝日志可能刚占掉同一 1 秒窗口（限频），等窗口过去再探测，保证这条拒绝逐条落日志。
                await WaitRejectLogWindowAsync();
                var nlTcp2 = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                var nlChat2 = await SourceHttpProbeAsync(nonLocal, nonLocal, chatPort, "/chat/api/capabilities");
                if (expectedReason == "Allowed")
                {
                    r.Add($"恢复后 非内网源 {nonLocal}（国家库=CN）连主端口收到身份包、聊天 capabilities 200", nlTcp2.StartsWith("data:", StringComparison.Ordinal) && nlChat2.Contains(" 200 ", StringComparison.Ordinal), $"tcp={nlTcp2} chat={NetGuardKit.Show(nlChat2, 160)}");
                }
                else
                {
                    bool denyMain = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：{expectedReason}。", StringComparison.Ordinal), 6000));
                    bool denyChat = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因={expectedReason}。", StringComparison.Ordinal), 6000));
                    if (!denyChat)
                    {
                        // 聊天拒绝日志每来源每秒限流 1 条：隔 1.2 秒再连一次等日志落地
                        await WaitRejectLogWindowAsync();
                        var retryChat = await SourceHttpProbeAsync(nonLocal, nonLocal, chatPort, "/chat/api/capabilities");
                        denyChat = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因={expectedReason}。", StringComparison.Ordinal), 6000));
                        nlChat2 = retryChat;
                    }
                    r.Add($"恢复后 非内网源 {nonLocal}（国家库判定 {expectedReason}）仍被严格拒绝：主端口无身份包、聊天无 200，日志记 {expectedReason}",
                        !nlTcp2.StartsWith("data:", StringComparison.Ordinal) && !nlChat2.Contains(" 200 ", StringComparison.Ordinal) && denyMain && denyChat,
                        $"tcp={nlTcp2} chat=[{NetGuardKit.Show(nlChat2, 160)}] denyMain={denyMain} denyChat={denyChat} | {NetGuardKit.Tail(ms.Out, 600)}");
                }
                if (expectedReason == "CountryNotAllowed")
                {
                    // 地区名单热更新：CN → CN,US（US 源由拒转放）→ CN（US 源由放转拒），新连接立即按新名单判定
                    int appliedBeforeUs = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                    var markUs = ms.Out.Length;
                    ms.SendCmd("netconnectarea CN,US");
                    bool updUs = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("连接地区已更新：CN,US", markUs, StringComparison.Ordinal) >= 0, 6000));
                    bool cfgUs = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN,US &连接地区", StringComparison.Ordinal), 4000));
                    bool appUs = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeUs, 5000));
                    await Task.Delay(300);
                    var nlUsTcp = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                    var nlUsChat = await SourceHttpProbeAsync(nonLocal, nonLocal, chatPort, "/chat/api/capabilities");
                    r.Add("热更新 CN→CN,US 写回规范值并推聊天；国家码 US 的非内网源新连接由拒转放（主端口收到身份包、聊天 200）",
                        updUs && cfgUs && appUs && nlUsTcp.StartsWith("data:", StringComparison.Ordinal) && nlUsChat.Contains(" 200 ", StringComparison.Ordinal),
                        $"upd={updUs} cfg={cfgUs} applied={appUs} tcp={nlUsTcp} chat=[{NetGuardKit.Show(nlUsChat, 140)}]");

                    int appliedBeforeCn2 = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                    var markCn2 = ms.Out.Length;
                    ms.SendCmd("netconnectarea CN");
                    bool updCn2 = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("连接地区已更新：CN", markCn2, StringComparison.Ordinal) >= 0, 6000));
                    bool cfgCn2 = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), 4000));
                    bool appCn2 = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeCn2, 5000));
                    // 主端口拒绝日志按 1 秒窗口限频：等到窗口过后再探测，避免与上一次拒绝挤在同一秒被抑制。
                    await WaitRejectLogWindowAsync();
                    var markDeny = ms.Out.Length;
                    var nlCn2Tcp = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                    var nlCn2Chat = await SourceHttpProbeAsync(nonLocal, nonLocal, chatPort, "/chat/api/capabilities");
                    bool denyTcp2 = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf($"拒绝 {nonLocal} 接入：CountryNotAllowed。", markDeny, StringComparison.Ordinal) >= 0, 6000));
                    bool denyChat2 = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf($"拒绝聊天连接，来源={nonLocal}，原因=CountryNotAllowed。", markDeny, StringComparison.Ordinal) >= 0, 6000));
                    r.Add("热更新 CN,US→CN 写回规范值并推聊天；US 源新连接由放转拒（主端口无身份包、聊天无 200，日志记 CountryNotAllowed）",
                        updCn2 && cfgCn2 && appCn2 && !nlCn2Tcp.StartsWith("data:", StringComparison.Ordinal) && !nlCn2Chat.Contains(" 200 ", StringComparison.Ordinal) && denyTcp2 && denyChat2,
                        $"upd={updCn2} cfg={cfgCn2} applied={appCn2} tcp={nlCn2Tcp} chat=[{NetGuardKit.Show(nlCn2Chat, 140)}] denyTcp={denyTcp2} denyChat={denyChat2}");
                }
                var loopAfterFix = await RawProbeAsync("127.0.0.1", cz);
                var loopCapAfterFix = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                r.Add("恢复后 回环仍正常：主端口 21913 身份包、聊天 capabilities 200", loopAfterFix.StartsWith("data:", StringComparison.Ordinal) && loopCapAfterFix.Status == 200, $"tcp={loopAfterFix} cap={loopCapAfterFix.Status}");
                ms.SendCmd("exitc");
                await Task.Delay(250);

                // 运行期写盘失败（NetConnect.dat 变成目录）：add 报保存失败、名单不变；恢复目录后可正常 add/remove
                if (File.Exists(netPath)) File.Delete(netPath);
                Directory.CreateDirectory(netPath);
                var mark = ms.Out.Length;
                ms.SendCmd("net blacklist add 10.5.5.5");
                bool failLogged = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("保存 NetConnect.dat 失败，请检查写入权限", mark, StringComparison.Ordinal) >= 0, 6000));
                await Task.Delay(250);
                string failDelta = ms.Out.Length > mark ? ms.Out[mark..] : "";
                r.Add("写盘失败(真实 ZXMS) NetConnect.dat 被目录占用：add 10.5.5.5 → 报「保存 NetConnect.dat 失败，请检查写入权限」",
                    failLogged && failDelta.Contains("保存 NetConnect.dat 失败，请检查写入权限", StringComparison.Ordinal) && !failDelta.Contains("已加入网络黑名单", StringComparison.Ordinal) && Directory.Exists(netPath),
                    NetGuardKit.Show(failDelta.Replace("\r", ""), 500) + " | tmp=" + Directory.GetFiles(dir, "*.tmp").Length);
                r.Add("写盘失败(真实 ZXMS) 失败不留下 .tmp 临时文件", Directory.GetFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly).Length == 0, string.Join(",", Directory.GetFiles(dir, "*.tmp")));
                var markList = ms.Out.Length;
                ms.SendCmd("net blacklist list");
                bool emptyAfterFail = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("网络黑名单为空", markList, StringComparison.Ordinal) >= 0, 5000));
                string listDelta = ms.Out.Length > markList ? ms.Out[markList..] : "";
                r.Add("写盘失败(真实 ZXMS) 失败后内存名单保持为空（list→网络黑名单为空），不回显「已加入」", emptyAfterFail && listDelta.Contains("网络黑名单为空", StringComparison.Ordinal), NetGuardKit.Show(listDelta.Replace("\r", ""), 300));

                Directory.Delete(netPath);
                var mark2 = ms.Out.Length;
                ms.SendCmd("net blacklist add 10.5.5.5");
                bool addOk = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已加入网络黑名单：10.5.5.5", mark2, StringComparison.Ordinal) >= 0, 6000));
                bool written = await Task.Run(() => WaitUntil(() => ReadShared(netPath) == "10.5.5.5\n", 4000));
                r.Add("写盘恢复 目录移除后再 add 10.5.5.5 → 成功加入并写出 NetConnect.dat", addOk && written, "file=[" + ReadShared(netPath).Replace("\n", "\\n") + "]");
                var mark3 = ms.Out.Length;
                ms.SendCmd("net blacklist remove 10.5.5.5");
                bool rmOk = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已移出网络黑名单：10.5.5.5", mark3, StringComparison.Ordinal) >= 0 && File.Exists(netPath) && new FileInfo(netPath).Length == 0, 6000));
                r.Add("写盘恢复 再 remove 10.5.5.5 → 成功移出，文件 0 字节", rmOk, "file=[" + ReadShared(netPath).Replace("\n", "\\n") + "] len=" + (File.Exists(netPath) ? new FileInfo(netPath).Length : -1));

                var exitMark = ms.Out.Length;
                ms.SendCmd("exit");
                bool exited = await Task.Run(() => ms.Proc.WaitForExit(15000));
                string exitDelta = ms.Out.Length > exitMark ? ms.Out[exitMark..] : "";
                r.Add("启动非法实例 exit → 退出码 0 且日志「宿主已停止」", exited && ms.Proc.ExitCode == 0 && exitDelta.Contains("宿主已停止", StringComparison.Ordinal),
                    $"exited={exited} code={(exited ? ms.Proc.ExitCode : -999)} delta=[{NetGuardKit.Show(exitDelta.Replace("\r", ""), 300)}]");
                bool chatClosed = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("启动非法实例 退出后聊天端口 21914 关闭", chatClosed, "chatClosed=" + chatClosed);
            }
            finally
            {
                try { if (Directory.Exists(netPath)) Directory.Delete(netPath); } catch { }
                try { ms.Dispose(); } catch { }
            }
        }

        // ---------- B) 已有配置 [net] netconnectarea=us, cn：规范化 US,CN 写回并生效 ----------
        {
            int cz = 21916, chatPort = 21917, ctrl = 21918;
            var dir = Path.Combine(root, "start-normalize");
            Svc.PrepareBin(debugMs, dir);
            var cfgPath = Path.Combine(dir, "config.ini");
            var kv = new Dictionary<string, string>
            {
                ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "安全线测试服B",
                ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(), ["chatexe"] = chatExe,
                ["chatsecret"] = "normalize-start-secret-0123456789ab",
            };
            WriteServerConfig(cfgPath, kv, "netconnectarea=us, cn");
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                bool up = ms.WaitPort(cz, 60);
                bool guard = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 US,CN，黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 20000));
                r.Add("启动规范化 [net]=us, cn → 守卫加载地区 US,CN、黑名单 0 条、国家库可用 True", up && guard, NetGuardKit.Tail(ms.Out, 1000));
                r.Add("启动规范化 未出现「连接地区配置无效」告警", !ms.Out.Contains("连接地区配置无效", StringComparison.Ordinal), "无");
                bool cfgBack = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=US,CN &连接地区", StringComparison.Ordinal), 5000));
                string savedArea = ReadShared(cfgPath).Replace("\r", "").Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)) ?? "";
                r.Add("启动规范化 写回 config.ini：netconnectarea=US,CN &连接地区…", cfgBack, "行=[" + savedArea + "]");
                bool chatUp = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool chatRegionLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天端口=21917，控制端口=21918，等待宿主推送策略，推送前拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal), 8000));
                var h = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                bool appliedB = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 6000));
                r.Add("启动规范化 聊天宿主按 US,CN 拉起（--defer-policy 等宿主推送）并应用策略、health 200 ok", chatUp && chatRegionLog && appliedB && h.Status == 200 && h.Body.Trim() == "ok",
                    $"chatUp={chatUp} regionLog={chatRegionLog} applied={appliedB} health={h.Status}");
                var loopTcp = await RawProbeAsync("127.0.0.1", cz);
                r.Add("启动规范化 主端口 21916 回环可连", loopTcp.StartsWith("data:", StringComparison.Ordinal), loopTcp);
                var exitMark = ms.Out.Length;
                ms.SendCmd("exit");
                bool exited = await Task.Run(() => ms.Proc.WaitForExit(15000));
                await Task.Delay(200);
                bool chatClosed = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("启动规范化实例 exit → 退出码 0 且聊天端口 21917 关闭", exited && ms.Proc.ExitCode == 0 && chatClosed, $"exited={exited} chatClosed={chatClosed}");
            }
            finally
            {
                try { ms.Dispose(); } catch { }
            }
        }

        // ---------- C) 旧版扁平 config.ini 带 netconnectarea=US：迁移丢弃旧值、只建 [net] 空占位，ZXMS fail-closed；同进程 config 设 CN 热恢复并重启保留 ----------
        {
            int cz = 21933, chatPort = 21934, ctrl = 21935;
            var dir = Path.Combine(root, "start-legacy-flat");
            Svc.PrepareBin(debugMs, dir);
            var cfgPath = Path.Combine(dir, "config.ini");
            var ini = new Dictionary<string, string>
            {
                ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "安全线测试服C",
                ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(), ["chatexe"] = chatExe,
                ["chatsecret"] = "legacy-flat-secret-0123456789abcd", ["netconnectarea"] = "US",
            };
            const string placeholder = "netconnectarea= &连接地区 %string ISO 3166-1 Alpha-2 二字母代码，逗号分隔";
            const string invalidNetLog = "连接地区配置无效：地区名单含空项，填入地区码后重试。原值：「」。 已拒绝外网连接，请修正 config.ini 的 [net] netconnectarea 后重启。";
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, ini);
            try
            {
                bool up = ms.WaitPort(cz, 60);
                bool invalidLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains(invalidNetLog, StringComparison.Ordinal), 20000));
                bool guard = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 无效（拒绝外网），黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 8000));
                r.Add("旧扁平 config 迁移 fail-closed 启动 → 报「连接地区配置无效：地区名单含空项…原值：「」」且守卫为无效（拒绝外网），不沿用旧值 US",
                    up && invalidLog && guard, NetGuardKit.Tail(ms.Out, 1200));

                string migrated = ReadShared(cfgPath).Replace("\r", "");
                var mi = ParseArea(migrated);
                bool noOldUs = !migrated.Split('\n').Any(l => l.Trim().StartsWith("netconnectarea=US", StringComparison.Ordinal));
                r.Add("旧扁平 config 迁移落盘：丢弃旧 netconnectarea=US；[zxms] 内无 netconnectarea；[net] 存在且唯一一条空值占位（带 & 中文名「连接地区」）",
                    !mi.areaInZxms && noOldUs && mi.hasNet && mi.areaLines.Length == 1 && mi.areaLines[0] == placeholder,
                    $"hasNet={mi.hasNet} inZxms={mi.areaInZxms} noOldUs={noOldUs} lines=[{string.Join(" | ", mi.areaLines)}]");
                r.Add("旧扁平 config 迁移保留了备份文件 config.ini.bak-*", Directory.GetFiles(dir, "config.ini.bak-*").Length >= 1, "bak=" + string.Join(",", Directory.GetFiles(dir, "config.ini.bak-*").Select(Path.GetFileName)));

                bool chatUp = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool deferLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("等待宿主推送策略，推送前拒绝非内网连接", StringComparison.Ordinal), 8000));
                bool appliedC = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 8000));
                r.Add("旧扁平 config 迁移 聊天宿主被拉起，ZXMS 启动即推空地区快照并被应用（fail-closed，不再停在 defer）", chatUp && deferLog && appliedC,
                    $"chatUp={chatUp} defer={deferLog} applied={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")}");

                var loopTcp = await RawProbeAsync("127.0.0.1", cz);
                var nlTcp = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nlDeny = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：ConfigurationInvalid。", StringComparison.Ordinal), 6000));
                r.Add("旧扁平 config 迁移 回环可连、非内网源被 ConfigurationInvalid 拒绝",
                    loopTcp.StartsWith("data:", StringComparison.Ordinal) && !nlTcp.StartsWith("data:", StringComparison.Ordinal) && nlDeny, $"loop={loopTcp} nonLocal={nlTcp} denyLog={nlDeny}");

                // 同一进程内 config 模式：能看到「连接地区」，设 CN 后写回 [net] 单条、守卫生效、聊天重新应用
                var markCfg = ms.Out.Length;
                ms.SendCmd("config");
                bool cfgMode = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已进入配置模式", markCfg, StringComparison.Ordinal) >= 0, 6000));
                string cfgDelta = ms.Out.Length > markCfg ? ms.Out[markCfg..] : "";
                r.Add("旧扁平 config 迁移后 config 模式列出 netconnectarea 并显示中文名「连接地区」",
                    cfgMode && cfgDelta.Contains("连接地区", StringComparison.Ordinal) && cfgDelta.Contains("netconnectarea", StringComparison.Ordinal),
                    NetGuardKit.Show(cfgDelta.Replace("\r", ""), 900));
                int appliedBeforeFix = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                var markFix = ms.Out.Length;
                ms.SendCmd("netconnectarea CN");
                bool fixLogged = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("连接地区已更新：CN", markFix, StringComparison.Ordinal) >= 0 && ms.Out.IndexOf("已设置为 CN", markFix, StringComparison.Ordinal) >= 0, 6000));
                bool fixCfg = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), 4000));
                bool appliedAfterFix = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeFix, 6000));
                string cfgAfterFix = ReadShared(cfgPath).Replace("\r", "");
                var mf = ParseArea(cfgAfterFix);
                r.Add("旧扁平迁移 同进程 config 模式 netconnectarea CN → 已更新并写回 [net] 单条 netconnectarea=CN &连接地区、聊天策略重新应用（计数增加）",
                    cfgMode && fixLogged && fixCfg && appliedAfterFix && mf.hasNet && !mf.areaInZxms && mf.areaLines.Length == 1 && mf.areaLines[0].StartsWith("netconnectarea=CN &连接地区", StringComparison.Ordinal),
                    $"cfgMode={cfgMode} fix={fixLogged} applied {appliedBeforeFix}→{CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} lines=[{string.Join(" | ", mf.areaLines)}] | {NetGuardKit.Show(ms.Out.Substring(Math.Min(markFix, ms.Out.Length)).Replace("\r", ""), 500)}");
                var loopAfter = await RawProbeAsync("127.0.0.1", cz);
                var capAfter = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                // 上一条「ConfigurationInvalid」拒绝日志可能还在同一 1 秒窗口内（TcpServer 拒绝日志限频），
                // 等窗口过去再探测，保证 CountryNotAllowed 这条拒绝逐条落日志、不被并入摘要。
                await WaitRejectLogWindowAsync();
                var nlAfter = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nlDenyAfter = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：CountryNotAllowed。", StringComparison.Ordinal), 6000));
                r.Add($"旧扁平迁移 设为 CN 后守卫生效：回环主端口身份包、聊天 capabilities 200；公网源 {nonLocal}（国家库=US）由 ConfigurationInvalid 改为 CountryNotAllowed",
                    loopAfter.StartsWith("data:", StringComparison.Ordinal) && capAfter.Status == 200 && !nlAfter.StartsWith("data:", StringComparison.Ordinal) && nlDenyAfter,
                    $"loop={loopAfter} cap={capAfter.Status} nl={nlAfter} denyCountry={nlDenyAfter}");

                ms.SendCmd("exitc");
                await Task.Delay(250);
                ms.SendCmd("exit");
                bool exited = await Task.Run(() => ms.Proc.WaitForExit(15000));
                bool chatClosed = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("旧扁平 config 迁移实例 exit → 退出码 0 且聊天端口 21934 关闭", exited && ms.Proc.ExitCode == 0 && chatClosed, $"exited={exited} chatClosed={chatClosed}");
                try { ms.Dispose(); } catch { }

                // 重启同一目录：CN 保留、不再报配置无效、无重复行
                ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
                bool up2 = ms.WaitPort(cz, 60);
                bool guard2 = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 CN，黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 20000));
                string cfg2 = ReadShared(cfgPath).Replace("\r", "");
                var m2 = ParseArea(cfg2);
                bool chatUp2 = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool chat2 = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 8000));
                var h2 = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                bool noOldUs2 = !cfg2.Split('\n').Any(l => l.Trim().StartsWith("netconnectarea=US", StringComparison.Ordinal));
                r.Add("旧扁平迁移 重启后保留 CN（[net] 仅一条 netconnectarea=CN &连接地区、无重复、无旧 US）、无「配置无效」、聊天已应用、health 200 ok",
                    up2 && guard2 && !ms.Out.Contains("连接地区配置无效", StringComparison.Ordinal) && m2.hasNet && !m2.areaInZxms && noOldUs2 && m2.areaLines.Length == 1
                    && m2.areaLines[0].StartsWith("netconnectarea=CN &连接地区", StringComparison.Ordinal) && chatUp2 && chat2 && h2.Status == 200 && h2.Body.Trim() == "ok",
                    $"up={up2} guard={guard2} lines=[{string.Join(" | ", m2.areaLines)}] chatApplied={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} health={h2.Status}");
                ms.SendCmd("exit");
                bool exited2 = await Task.Run(() => ms.Proc.WaitForExit(15000));
                bool chatClosed2 = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("旧扁平迁移 重启实例 exit → 退出码 0 且聊天端口关闭", exited2 && ms.Proc.ExitCode == 0 && chatClosed2, $"exited={exited2} chatClosed={chatClosed2}");
            }
            finally
            {
                try { ms.Dispose(); } catch { }
            }
        }

        // ---------- C2) 旧版扁平 config.ini 不含 netconnectarea：迁移只给 [net] 空占位（不是新装，不写 CN）；首启后不重启即可在 config 模式设 CN 并按名单判定 ----------
        {
            int cz = 21947, chatPort = 21948, ctrl = 21949;
            var dir = Path.Combine(root, "start-legacy-flat-nokey");
            Svc.PrepareBin(debugMs, dir);
            var cfgPath = Path.Combine(dir, "config.ini");
            var ini = new Dictionary<string, string>
            {
                ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "安全线测试服C2",
                ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(), ["chatexe"] = chatExe,
                ["chatsecret"] = "legacy-nokey-secret-0123456789abcd",
            };
            const string placeholder = "netconnectarea= &连接地区 %string ISO 3166-1 Alpha-2 二字母代码，逗号分隔";
            const string invalidNetLog = "连接地区配置无效：地区名单含空项，填入地区码后重试。原值：「」。 已拒绝外网连接，请修正 config.ini 的 [net] netconnectarea 后重启。";
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, ini);
            try
            {
                bool up = ms.WaitPort(cz, 60);
                bool invalidLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains(invalidNetLog, StringComparison.Ordinal), 20000));
                bool guard = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 无效（拒绝外网），黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 8000));
                r.Add("旧扁平无键 首启迁移 fail-closed：报「地区名单含空项…」、守卫无效（旧扁平无键不算新装，不写 CN）", up && invalidLog && guard, NetGuardKit.Tail(ms.Out, 1200));

                string migrated = ReadShared(cfgPath).Replace("\r", "");
                var mi = ParseArea(migrated);
                bool hasCn = migrated.Split('\n').Any(l => l.Trim().StartsWith("netconnectarea=CN", StringComparison.Ordinal));
                r.Add("旧扁平无键 首启迁移即带 [net] 与唯一一条空占位 netconnectarea= &连接地区（含 & 中文名与取值范围，不是 CN）",
                    mi.hasNet && !mi.areaInZxms && mi.areaLines.Length == 1 && mi.areaLines[0] == placeholder && !hasCn,
                    $"hasNet={mi.hasNet} inZxms={mi.areaInZxms} hasCN={hasCn} lines=[{string.Join(" | ", mi.areaLines)}]");
                r.Add("旧扁平无键 保留了备份文件 config.ini.bak-*", Directory.GetFiles(dir, "config.ini.bak-*").Length >= 1, "bak=" + string.Join(",", Directory.GetFiles(dir, "config.ini.bak-*").Select(Path.GetFileName)));

                bool chatUp = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool applied0 = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 8000));
                var h0 = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                r.Add("旧扁平无键 聊天宿主被拉起并应用 ZXMS 启动推送的空地区快照（health 200 ok）", chatUp && applied0 && h0.Status == 200 && h0.Body.Trim() == "ok",
                    $"chatUp={chatUp} applied={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} health={h0.Status}");

                var loop0 = await RawProbeAsync("127.0.0.1", cz);
                var cap0 = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                var nl0 = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nl0Deny = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：ConfigurationInvalid。", StringComparison.Ordinal), 6000));
                r.Add("旧扁平无键 公网先拒：回环主端口收到身份包、聊天 capabilities 200；非内网源被 ConfigurationInvalid 拒绝",
                    loop0.StartsWith("data:", StringComparison.Ordinal) && cap0.Status == 200 && !nl0.StartsWith("data:", StringComparison.Ordinal) && nl0Deny,
                    $"loop={loop0} cap={cap0.Status} nl={nl0} deny={nl0Deny}");

                // 首启后不重启，直接进 config 模式：能看到「连接地区」并设 CN
                var markCfg = ms.Out.Length;
                ms.SendCmd("config");
                bool cfgMode = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已进入配置模式", markCfg, StringComparison.Ordinal) >= 0, 6000));
                string cfgDelta = ms.Out.Length > markCfg ? ms.Out[markCfg..] : "";
                r.Add("旧扁平无键 首启后 config 模式立即可见 netconnectarea 与中文名「连接地区」",
                    cfgMode && cfgDelta.Contains("连接地区", StringComparison.Ordinal) && cfgDelta.Contains("netconnectarea", StringComparison.Ordinal),
                    NetGuardKit.Show(cfgDelta.Replace("\r", ""), 900));
                int appliedBeforeFix = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                var markFix = ms.Out.Length;
                ms.SendCmd("netconnectarea CN");
                bool fixLogged = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("连接地区已更新：CN", markFix, StringComparison.Ordinal) >= 0 && ms.Out.IndexOf("已设置为 CN", markFix, StringComparison.Ordinal) >= 0, 6000));
                bool fixCfg = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), 4000));
                bool appliedAfterFix = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeFix, 6000));
                string cfgAfterFix = ReadShared(cfgPath).Replace("\r", "");
                var mf = ParseArea(cfgAfterFix);
                r.Add("旧扁平无键 首启后不重启，config 模式 netconnectarea CN 成功 → [net] 仅一条 netconnectarea=CN &连接地区、聊天重新应用（计数增加）",
                    cfgMode && fixLogged && fixCfg && appliedAfterFix && mf.hasNet && !mf.areaInZxms && mf.areaLines.Length == 1 && mf.areaLines[0].StartsWith("netconnectarea=CN &连接地区", StringComparison.Ordinal),
                    $"cfgMode={cfgMode} fix={fixLogged} applied {appliedBeforeFix}→{CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} lines=[{string.Join(" | ", mf.areaLines)}] | {NetGuardKit.Show(ms.Out.Substring(Math.Min(markFix, ms.Out.Length)).Replace("\r", ""), 500)}");
                var loopAfter = await RawProbeAsync("127.0.0.1", cz);
                var capAfter = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                // 上一条「ConfigurationInvalid」拒绝日志可能还在同一 1 秒窗口内（TcpServer 拒绝日志限频），
                // 等窗口过去再探测，保证 CountryNotAllowed 这条拒绝逐条落日志、不被并入摘要。
                await WaitRejectLogWindowAsync();
                var nlAfter = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nlDenyAfter = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：CountryNotAllowed。", StringComparison.Ordinal), 6000));
                r.Add($"旧扁平无键 设 CN 后立即按名单判定：回环主端口/聊天正常；公网源 {nonLocal}（国家库=US）由 ConfigurationInvalid 改为 CountryNotAllowed",
                    loopAfter.StartsWith("data:", StringComparison.Ordinal) && capAfter.Status == 200 && !nlAfter.StartsWith("data:", StringComparison.Ordinal) && nlDenyAfter,
                    $"loop={loopAfter} cap={capAfter.Status} nl={nlAfter} denyCountry={nlDenyAfter}");

                ms.SendCmd("exitc");
                await Task.Delay(250);
                ms.SendCmd("exit");
                bool exited = await Task.Run(() => ms.Proc.WaitForExit(15000));
                bool chatClosed = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("旧扁平无键实例 exit → 退出码 0 且聊天端口 21948 关闭", exited && ms.Proc.ExitCode == 0 && chatClosed, $"exited={exited} chatClosed={chatClosed}");
            }
            finally
            {
                try { ms.Dispose(); } catch { }
            }
        }

        // ---------- D) 升级路径：已有分组与 & 元数据的旧配置（无 [net]/无 netconnectarea）→ 启动补空占位、仍 fail-closed；config 设 CN 热恢复并重启保留 ----------
        {
            int cz = 21950, chatPort = 21951, ctrl = 21952;
            var dir = Path.Combine(root, "start-upgrade");
            Svc.PrepareBin(debugMs, dir);
            var cfgPath = Path.Combine(dir, "config.ini");
            var legacy = string.Join("\n", new[]
            {
                "[zxms]",
                "configver=2 &配置版本",
                "connectOS=0 &连接官方端",
                "linkname=0 &显示连接名",
                "name=安全线升级服 &服务器名称",
                $"czport={cz} &接入端口 %1-65535",
                $"chatport={chatPort} &聊天端口 %1-65535",
                $"chatexe={chatExe} &聊天宿主路径",
                "chatsecret=upgrade-start-secret-0123456789abcd &聊天密钥",
                "",
                "[msg]",
                "msgdays=7 &消息保留天数",
                ""
            });
            File.WriteAllText(cfgPath, legacy, new UTF8Encoding(false));
            const string placeholder = "netconnectarea= &连接地区 %string ISO 3166-1 Alpha-2 二字母代码，逗号分隔";
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                bool up = ms.WaitPort(cz, 60);
                bool guardInvalid = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 无效（拒绝外网），黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 20000));
                bool emptyErr = await Task.Run(() => WaitUntil(() => ms.Out.Contains("连接地区配置无效：地区名单含空项，填入地区码后重试。原值：「」。 已拒绝外网连接，请修正 config.ini 的 [net] netconnectarea 后重启。", StringComparison.Ordinal), 8000));
                bool inserted = await Task.Run(() => WaitUntil(() =>
                {
                    try
                    {
                        var t = ReadShared(cfgPath).Replace("\r", "");
                        return t.Split('\n').Any(l => l.Trim() == "[net]") && t.Split('\n').Any(l => l.Trim() == placeholder);
                    }
                    catch { return false; }
                }, 8000));
                string cfgAfter = ReadShared(cfgPath).Replace("\r", "");
                var areaLines = cfgAfter.Split('\n').Where(l => l.TrimStart().StartsWith("netconnectarea=", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();
                r.Add("升级缺键 旧分组+&元数据配置（无 [net]/无 netconnectarea）启动 → 补建 [net] 与空占位 netconnectarea= &连接地区 %string …（不是 CN），守卫按无效拒绝外网并记「名单含空项」",
                    up && guardInvalid && emptyErr && inserted && areaLines.Length == 1 && areaLines[0] == placeholder && !areaLines[0].Contains("CN", StringComparison.Ordinal),
                    $"up={up} guard={guardInvalid} err={emptyErr} inserted={inserted} lines=[{string.Join(" | ", areaLines)}]");
                r.Add("升级缺键 写入占位带中文名与取值范围说明，且没有写 netconnectarea=CN",
                    inserted && areaLines.Length == 1 && areaLines[0].StartsWith("netconnectarea= &连接地区 %string", StringComparison.Ordinal) && !cfgAfter.Contains("netconnectarea=CN", StringComparison.Ordinal),
                    "行=[" + (areaLines.FirstOrDefault() ?? "<none>") + "]");

                bool chatUp = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool chatDefer = await Task.Run(() => WaitUntil(() => ms.Out.Contains("等待宿主推送策略，推送前拒绝非内网连接", StringComparison.Ordinal), 8000));
                bool chatApplied = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 8000));
                var h0 = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                r.Add("升级缺键 聊天宿主被拉起且启动即应用空地区快照（health 200 ok、已应用）",
                    chatUp && chatDefer && chatApplied && h0.Status == 200 && h0.Body.Trim() == "ok",
                    $"chatUp={chatUp} defer={chatDefer} applied={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} health={h0.Status}");

                var loop0 = await RawProbeAsync("127.0.0.1", cz);
                var capLoop0 = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities");
                var nl0 = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nl0Deny = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：ConfigurationInvalid。", StringComparison.Ordinal), 6000));
                r.Add("升级缺键 补占位后仍 fail-closed：回环主端口收到身份包、聊天 capabilities 200；公网源被 ConfigurationInvalid 拒绝",
                    loop0.StartsWith("data:", StringComparison.Ordinal) && capLoop0.Status == 200 && !nl0.StartsWith("data:", StringComparison.Ordinal) && nl0Deny,
                    $"loop={loop0} cap={capLoop0.Status} nl={nl0} deny={nl0Deny}");

                // config 模式看到带中文名的占位项，并设为 CN 热恢复
                var markCfg = ms.Out.Length;
                ms.SendCmd("config");
                bool cfgMode = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("已进入配置模式", markCfg, StringComparison.Ordinal) >= 0, 6000));
                string cfgDelta = ms.Out.Length > markCfg ? ms.Out[markCfg..] : "";
                r.Add("升级缺键 config 模式列出 netconnectarea 且显示中文名「连接地区」（带 & 元数据，不回落为键名）",
                    cfgMode && cfgDelta.Contains("连接地区", StringComparison.Ordinal) && cfgDelta.Contains("netconnectarea", StringComparison.Ordinal),
                    NetGuardKit.Show(cfgDelta.Replace("\r", ""), 900));
                int appliedBeforeFix = CountOf(ms.Out, "已应用 ZXMS 聊天连接策略");
                var markFix = ms.Out.Length;
                ms.SendCmd("netconnectarea CN");
                bool fixLogged = await Task.Run(() => WaitUntil(() => ms.Out.IndexOf("连接地区已更新：CN", markFix, StringComparison.Ordinal) >= 0 && ms.Out.IndexOf("已设置为 CN", markFix, StringComparison.Ordinal) >= 0, 6000));
                bool fixCfg = await Task.Run(() => WaitUntil(() => ReadShared(cfgPath).Contains("netconnectarea=CN &连接地区", StringComparison.Ordinal), 4000));
                bool appliedAfter = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") > appliedBeforeFix, 6000));
                string fixLine = ReadShared(cfgPath).Replace("\r", "").Split('\n').FirstOrDefault(x => x.StartsWith("netconnectarea=", StringComparison.Ordinal)) ?? "";
                r.Add("升级缺键 config 模式 netconnectarea CN → 已更新、回读 netconnectarea=CN &连接地区…、聊天策略重新应用（计数增加）",
                    cfgMode && fixLogged && fixCfg && appliedAfter,
                    $"cfgMode={cfgMode} fix={fixLogged} cfg={fixCfg} applied {appliedBeforeFix}→{CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} 行=[{fixLine}] | {NetGuardKit.Show(ms.Out.Substring(Math.Min(markFix, ms.Out.Length)).Replace("\r", ""), 500)}");
                var loop1 = await RawProbeAsync("127.0.0.1", cz);
                // 上一条「ConfigurationInvalid」拒绝日志可能还在同一 1 秒窗口内，等窗口过去再探测，保证 CountryNotAllowed 逐条落日志。
                await WaitRejectLogWindowAsync();
                var nl1 = await RawProbeFromAsync(nonLocal, nonLocal, cz);
                bool nl1Deny = await Task.Run(() => WaitUntil(() => ms.Out.Contains($"拒绝 {nonLocal} 接入：CountryNotAllowed。", StringComparison.Ordinal), 6000));
                r.Add($"升级缺键 设为 CN 后 guard.ReplaceAreas 生效：回环仍通；公网源 {nonLocal}（国家库=US）由 ConfigurationInvalid 改为按名单判定 CountryNotAllowed 拒绝（CN 源按名单放行）",
                    loop1.StartsWith("data:", StringComparison.Ordinal) && !nl1.StartsWith("data:", StringComparison.Ordinal) && nl1Deny,
                    $"loop={loop1} nl={nl1} denyCountry={nl1Deny}");
                ms.SendCmd("exitc");
                await Task.Delay(250);
                ms.SendCmd("exit");
                bool exited = await Task.Run(() => ms.Proc.WaitForExit(15000));
                bool chatClosed = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("升级缺键 恢复后 exit → 退出码 0 且聊天端口 21951 关闭", exited && ms.Proc.ExitCode == 0 && chatClosed, $"exited={exited} code={(exited ? ms.Proc.ExitCode : -1)} chatClosed={chatClosed}");
                try { ms.Dispose(); } catch { }

                // 重启同一目录：CN 保留、不再报配置无效
                ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
                bool up2 = ms.WaitPort(cz, 60);
                bool guard2 = await Task.Run(() => WaitUntil(() => ms.Out.Contains("守卫已加载：连接地区 CN，黑名单 0 条，国家库可用 True", StringComparison.Ordinal), 20000));
                string cfg2 = ReadShared(cfgPath).Replace("\r", "");
                var areas2 = cfg2.Split('\n').Where(l => l.TrimStart().StartsWith("netconnectarea=", StringComparison.Ordinal)).Select(l => l.Trim()).ToArray();
                bool chatUp2 = await NetGuardKit.WaitPortAsync("127.0.0.1", chatPort, 15000);
                bool chat2 = await Task.Run(() => WaitUntil(() => CountOf(ms.Out, "已应用 ZXMS 聊天连接策略") >= 1, 8000));
                var h2 = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
                r.Add("升级缺键 重启后保留 netconnectarea=CN &连接地区（仅一条、未重复插入），守卫 CN、无「配置无效」、聊天已应用、health 200 ok",
                    up2 && guard2 && !ms.Out.Contains("连接地区配置无效", StringComparison.Ordinal) && areas2.Length == 1 && areas2[0].StartsWith("netconnectarea=CN &连接地区", StringComparison.Ordinal) && chatUp2 && chat2 && h2.Status == 200 && h2.Body.Trim() == "ok",
                    $"up={up2} guard={guard2} lines=[{string.Join(" | ", areas2)}] chatApplied={CountOf(ms.Out, "已应用 ZXMS 聊天连接策略")} health={h2.Status}");
                ms.SendCmd("exit");
                bool exited2 = await Task.Run(() => ms.Proc.WaitForExit(15000));
                bool chatClosed2 = await WaitPortClosedAsync("127.0.0.1", chatPort, 5000);
                r.Add("升级缺键 重启实例 exit → 退出码 0 且聊天端口关闭", exited2 && ms.Proc.ExitCode == 0 && chatClosed2, $"exited={exited2} chatClosed={chatClosed2}");
            }
            finally
            {
                try { ms.Dispose(); } catch { }
            }
        }
    }
}
