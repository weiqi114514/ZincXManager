using System.Net;  // IPAddress
using System.Net.Sockets;  // TcpListener
using System.Text;  // UTF-8
using System.Text.RegularExpressions;  // 绑定码
using ZincXManagerShared.Network;  // 协议常量
using SocketClient = System.Net.Sockets.TcpClient;  // 和共享库的 TcpClient 区分开

namespace ZincXManagerTests;

/// <summary>
/// 假 ZXMM：只做测试用的"执行器"——ZXMS 连上它，它推进服事件、收踢人任务并回执。
/// <para>真模组在 MC 服里，测试里不启动 MC，所以用这个替身验证 ZXMS 侧的判定链路。</para>
/// </summary>
public sealed class FakeZxmm : IDisposable
{
    private readonly TcpListener _listener;
    private readonly List<string> _lines = new();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private SocketClient? _client;
    private StreamWriter? _writer;

    public int Port { get; }

    /// <summary>在指定端口起一个假 ZXMM，等 ZXMS 连进来。</summary>
    public FakeZxmm(int port)
    {
        Port = port;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    /// <summary>开始监听(后台 accept)。</summary>
    public void Start()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            _client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            var stream = _client.GetStream();
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false)) != null)
            {
                lock (_lock) { _lines.Add(line); }
            }
        }
        catch
        {
            // 测试结束关连接会走到这里，正常
        }
    }

    /// <summary>ZXS 连上来了没有。</summary>
    public async Task<bool> WaitConnectedAsync(int timeoutMs = 10000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (_writer is not null) { return true; }
            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>推一条进服事件(IP 故意保持 ZXMM 老格式 /ip:port)。</summary>
    public void PushJoined(string player, string ip)
    {
        var w = _writer ?? throw new InvalidOperationException("ZXMS 还没连上假 ZXMM");
        w.WriteLine($"evt|joined|{player}|{ip}");
    }

    /// <summary>推一条 connection 阶段事件:真模组在 configuration 阶段就上报,ZXMS 这时就能踢人并显示理由。</summary>
    public void PushJoining(string player, string ip)
    {
        var w = _writer ?? throw new InvalidOperationException("ZXMS 还没连上假 ZXMM");
        w.WriteLine($"evt|joining|{player}|{ip}");
    }

    /// <summary>推一条身份自报行(真模组连上后先报自己是哪台服)。</summary>
    public void SendIdentity(int id, string name)
    {
        var w = _writer ?? throw new InvalidOperationException("ZXMS 还没连上假 ZXMM");
        w.WriteLine($"id|{id}|{name}");
    }

    /// <summary>推一条原始行(协议边界用例用,不拼前缀)。</summary>
    public void SendRaw(string line)
    {
        var w = _writer ?? throw new InvalidOperationException("ZXMS 还没连上假 ZXMM");
        w.WriteLine(line);
    }

    /// <summary>推一条放行回执(和真模组发出的 joinok|玩家名 同形)。</summary>
    public void SendJoinOk(string player)
    {
        var w = _writer ?? throw new InvalidOperationException("ZXMS 还没连上假 ZXMM");
        w.WriteLine($"joinok|{player}");
    }

    /// <summary>是不是收到了含 key 的请求(看一眼，不消费)。</summary>
    public bool Contains(string key)
    {
        lock (_lock) { return _lines.Any(l => l.Contains(key)); }
    }

    /// <summary>取走第一条含 key 的请求(取过就没了，能验"第二次还会不会来")。</summary>
    public async Task<string?> TakeAsync(string key, int timeoutMs = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            lock (_lock)
            {
                var index = _lines.FindIndex(l => l.Contains(key));
                if (index >= 0)
                {
                    var hit = _lines[index];
                    _lines.RemoveAt(index);
                    return hit;
                }
            }

            await Task.Delay(100);
        }

        return null;
    }

    /// <summary>回一条任务结果(把 req 里的 id 原样带回去)。</summary>
    public async Task ReplyAsync(string request, string status, string result)
    {
        var w = _writer ?? throw new InvalidOperationException("ZXMS 还没连上假 ZXMM");
        var parts = request.Split('|');
        await w.WriteLineAsync($"res|{parts[1]}|{status}|{result}");
    }

    /// <summary>收到的原始行(排障用)。</summary>
    public string Dump()
    {
        lock (_lock) { return string.Join(" / ", _lines); }
    }

    /// <summary>关掉监听和连接。</summary>
    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _client?.Dispose(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}

/// <summary>
/// 套件 13：ZXMM ↔ ZXMS 的判定链路(未绑定踢人 / 绑码 / 621-622 / 持久登录 / 解绑复验 / 令牌)。
/// </summary>
public static class ZxmmChain
{
    /// <summary>跑一整套链路测试。</summary>
    public static async Task<SuiteResult> RunAsync(string ws, string debugMs)
    {
        var r = new SuiteResult { Name = "13 ZXMM 链路(踢人/绑定/登录/解绑/令牌)" };

        const int czport = 21414;
        const int zxmmPort = 21455;

        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm"));

            // 模板 bin 里带着开发机的真实数据(持久登录表 / 绑定表 / 账号),链路测试要干净起点
            foreach (var stale in new[] { "PersistentLogin.txt", "loginlog.log" })
            {
                var path = Path.Combine(dir, stale);
                if (File.Exists(path)) { File.Delete(path); }
            }
            foreach (var staleDir in new[] { "Data", "User" })
            {
                var path = Path.Combine(dir, staleDir);
                if (Directory.Exists(path)) { Directory.Delete(path, true); }
            }

            // 先起假 ZXMM(ZXMS 启动后第一次就能连上),但另起一个场景验重试:见文件末尾 RetryScenario
            using var fake = new FakeZxmm(zxmmPort);
            fake.Start();

            using var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-ZXMM服",
                ["czport"] = czport.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort,
                ["bindmax"] = "2",   //这个场景要验"一个账号挂两个玩家",上限放到 2
            });

            r.Add("ZXMS 监听 " + czport, ms.WaitPort(czport));
            r.Add("ZXMS 连上假 ZXMM(21200)", await fake.WaitConnectedAsync());
            r.Add("重连策略:日志里没有「停止自动重连」", !Svc.LastLines(ms, 40).Contains("停止自动重连"), Svc.LastLines(ms, 2));
            r.Add("重连间隔按配置走:日志打出「断开后等 1 分钟重连一次」", await WaitOutAsync(ms, "断开后等 1 分钟重连一次", 8000), Svc.LastLines(ms, 3));
            r.Add("日志打出专用通道已连上", await WaitOutAsync(ms, "专用通道已连上", 8000), Svc.LastLines(ms, 3));

            using var probe = await Probe.ConnectAsync("127.0.0.1", czport, "OS");
            r.Add("探针注册账号", await probe.RegisterAsync("bindplayer", "pw123456", "MACH-ZXMM"), probe.LastAck ?? "");
            r.Add("探针登录账号", await probe.LoginAsync("bindplayer", "pw123456", "MACH-ZXMM", "Player", "zxms"), probe.LastAck ?? "");

            // 注册/登录走的是按需读包，等它们做完再起后台读线程，否则两个读者会抢同一个流
            probe.StartReader();

            // ① 未绑定玩家进服(IP 用老格式 /ip:port)→ 应该被要求踢掉，理由里带 6 位绑定码
            fake.PushJoined("mcplayer", "/203.0.113.9:51515");
            var kick1 = await fake.TakeAsync("|kick|mcplayer");
            r.Add("未绑定 → 下发 kick", kick1 is not null, kick1 ?? "没收到:" + fake.Dump());

            var code1 = Regex.Match(kick1 ?? "", "绑定码：([A-Z2-9]{6})").Groups[1].Value;
            r.Add("kick 理由带 6 位绑定码", code1.Length == 6, code1.Length > 0 ? code1 : kick1 ?? "");

            if (kick1 is not null)
            {
                // 真模组这时会回 err(Z 服里根本没这个人)
                await fake.ReplyAsync(kick1, "err", "没有这个在线玩家");
                r.Add("踢人失败被如实记录(err 不当成功)",
                    await WaitOutAsync(ms, "下发踢人任务 mcplayer → 没有这个在线玩家", 6000), Svc.LastLines(ms, 2));
            }

            // ② 用绑定码绑定:6026 只校验并回 pending,确认(6031)之后才真正写绑定表
            if (code1.Length == 6)
            {
                await probe.SendAsync(11, Protocol.BindApply, Encoding.UTF8.GetBytes(code1));
                var bindAck = await probe.TakeQueuedAsync(Protocol.BindAck, 8000);
                r.Add("绑定码只校验、先回 pending", bindAck?.StartsWith("pending|") == true, bindAck ?? "没收到回执");
                r.Add("pending 里带玩家名", bindAck?.EndsWith("|mcplayer") == true, bindAck ?? "");

                var bindPath = Path.Combine(dir, "BindUser.txt");
                var beforeConfirm = File.Exists(bindPath) ? ReadShared(bindPath) : "";
                r.Add("未确认前不写绑定表", !beforeConfirm.Contains("mcplayer"), beforeConfirm.Trim());

                var bindToken = bindAck?.Split('|') is { Length: > 1 } bindParts ? bindParts[1] : "";
                await probe.SendAsync(15, Protocol.BindConfirm, Encoding.UTF8.GetBytes(bindToken));
                var confirmAck = await probe.TakeQueuedAsync(Protocol.BindAck, 8000);
                r.Add("二次确认后绑定成功", confirmAck?.StartsWith("ok|mcplayer") == true, confirmAck ?? "没收到回执");

                // 令牌一次性:再发一次必须被拒
                await probe.SendAsync(16, Protocol.BindConfirm, Encoding.UTF8.GetBytes(bindToken));
                var reused = await probe.TakeQueuedAsync(Protocol.BindAck, 8000);
                r.Add("确认令牌不能重复使用", reused?.StartsWith("err|") == true, reused ?? "没收到回执");
            }

            // ③ 已绑定再进服 → 621 弹窗，IP 必须是纯地址(证明 /ip:port 被压平了)
            fake.PushJoined("mcplayer", "/203.0.113.9:51516");
            var ask = await probe.TakeQueuedAsync(Protocol.LoginAsk, 8000);
            r.Add("已绑定 → 收到 6021 登录请求", ask is not null, ask ?? "没收到");
            r.Add("621 里的 IP 是纯地址(无端口/无斜杠)",
                ask is not null && ask.Split('|').Length > 2 && ask.Split('|')[2] == "203.0.113.9", ask ?? "");

            var askId = ask is null ? "" : ask.Split('|')[0];

            // ③a 重复上报:两层拦截
            // 同一玩家 + 同一个 IP(2 秒内) → ZXMS 的连接层去重先拦下
            fake.PushJoined("mcplayer", "/203.0.113.9:51516");
            r.Add("同 IP 重复上报被 2 秒去重拦下", await WaitOutAsync(ms, "重复的进服事件已忽略", 4000), Svc.LastLines(ms, 2));

            // 换个端口再来一次(去重键不同) → 待确认请求层不许再弹第二个窗
            fake.PushJoined("mcplayer", "/203.0.113.9:59999");
            r.Add("换端口重复上报被待确认去重拦下",
                await WaitFileAsync(Path.Combine(dir, "loginlog.log"), "忽略这次重复上报", 5000), "");
            r.Add("重复上报没有再弹 621", !probe.HasQueued(Protocol.LoginAsk), "队列里多了一条 621");

            // ③b 越权回答:另一个账号抢答 622 必须无效,而且不能把请求吃掉
            if (askId.Length > 0)
            {
                using (var intruder = await Probe.ConnectAsync("127.0.0.1", czport, "OS"))
                {
                    var regOk = await intruder.RegisterAsync("intruder", "pw123456", "MACH-ZXMM");
                    var loginOk = await intruder.LoginAsync("intruder", "pw123456", "MACH-ZXMM", "Player", "zxms");
                    r.Add("第二个账号能注册登录", regOk && loginOk, intruder.LastAck ?? "");

                    await intruder.SendAsync(21, Protocol.LoginAnswer, Encoding.UTF8.GetBytes(askId + "|yes"));
                    r.Add("越权回答 622 被拒并记日志", await WaitOutAsync(ms, "越权回答登录请求", 5000), Svc.LastLines(ms, 2));
                }

                await Task.Delay(300);
                var leakedPath = Path.Combine(dir, "PersistentLogin.txt");
                var leaked = File.Exists(leakedPath) ? ReadShared(leakedPath) : "";
                r.Add("越权回答没有写进持久登录表", !leaked.Contains("mcplayer"), leaked.Trim());
            }

            if (askId.Length > 0)
            {
                await probe.SendAsync(12, Protocol.LoginAnswer, Encoding.UTF8.GetBytes(askId + "|yes"));
                await Task.Delay(700);
            }

            var persistentPath = Path.Combine(dir, "PersistentLogin.txt");
            var persistent = File.Exists(persistentPath) ? ReadShared(persistentPath) : "";
            r.Add("同意后写持久登录表", persistent.Contains("mcplayer"), persistent.Trim());
            r.Add("持久登录表里记的是纯 IP", persistent.Contains("mcplayer|203.0.113.9|"), persistent.Trim());
            r.Add("同一玩家只留一行(不再无限追加)", CountOf(persistent, "mcplayer") == 1, persistent.Trim());

            // ④ 再进服 → 登录数组/持久表命中，不再弹窗
            fake.PushJoined("mcplayer", "/203.0.113.9:51517");
            var passed = await WaitFileAsync(Path.Combine(dir, "loginlog.log"), "在登录数组里", 6000);
            r.Add("持久登录命中走的是放行分支", passed, "");
            r.Add("持久登录命中 → 不再弹窗", !probe.HasQueued(Protocol.LoginAsk), "队列里出现了 621");

            // ④b connection 阶段再来一次:放行分支必须回 joinok,模组收到才让玩家继续进服(不回就等满 3 秒按 check.offline 拒绝)
            fake.PushJoining("mcplayer", "/203.0.113.9:51517");
            var joinOk = await fake.TakeAsync("joinok|mcplayer", 3000);
            r.Add("登录数组命中 → 回 joinok 放行回执", joinOk == "joinok|mcplayer", joinOk ?? "没收到:" + fake.Dump());
            r.Add("登录数组命中 → 不发 kick", await fake.TakeAsync("|kick|mcplayer", 1500) is null, fake.Dump());

            // ⑤ 再绑一个玩家(这个服 bindmax=2)→ 账号名下变成两个,旧玩家的免登录不受影响
            fake.PushJoined("mcplayer2", "/203.0.113.10:51519");
            var kickP2 = await fake.TakeAsync("|kick|mcplayer2", 8000);
            var codeP2 = Regex.Match(kickP2 ?? "", "绑定码：([A-Z2-9]{6})").Groups[1].Value;
            r.Add("第二个玩家拿到绑定码", codeP2.Length == 6, codeP2.Length > 0 ? codeP2 : kickP2 ?? "");

            if (codeP2.Length == 6)
            {
                await probe.SendAsync(14, Protocol.BindApply, Encoding.UTF8.GetBytes(codeP2));
                var pending2 = await probe.TakeQueuedAsync(Protocol.BindAck, 8000);
                var token2 = pending2?.Split('|') is { Length: > 1 } parts2 ? parts2[1] : "";
                r.Add("再绑一个也要先 pending", pending2?.StartsWith("pending|") == true, pending2 ?? "没收到回执");

                await probe.SendAsync(17, Protocol.BindConfirm, Encoding.UTF8.GetBytes(token2));
                var rebindAck = await probe.TakeQueuedAsync(Protocol.BindAck, 8000);
                r.Add("上限内再绑一个玩家成功", rebindAck?.StartsWith("ok|mcplayer2") == true, rebindAck ?? "没收到回执");
            }

            await Task.Delay(400);
            var bindTwoPath = Path.Combine(dir, "Data", "BindUser.txt");   //两个玩家的绑定表(LoginStore 存在 Data 下)
            var bindTwo = File.Exists(bindTwoPath) ? ReadShared(bindTwoPath) : "";
            r.Add("绑定表里同一账号挂着两行",
                CountBound(bindTwo, "mcplayer") + CountBound(bindTwo, "mcplayer2") == 2, bindTwo.Trim());

            var persistentTwo = File.Exists(persistentPath) ? ReadShared(persistentPath) : "";
            r.Add("多绑不动第一个玩家的免登录", CountOf(persistentTwo, "mcplayer") == 1, persistentTwo.Trim());

            // 多绑语义下没有"改绑顶掉旧的":第一个玩家不该被踢
            r.Add("多绑后第一个玩家没被踢", await fake.TakeAsync("|kick|mcplayer", 2500) is null, fake.Dump());

            // ⑥ 解绑(空负载 = 这个账号名下全部解掉) → 回执 ok + 两个都踢 + 持久表清干净
            await probe.SendAsync(13, Protocol.Unbind, Array.Empty<byte>());
            var unbindAck = await probe.TakeQueuedAsync(Protocol.BindAck, 8000);
            r.Add("解绑回执 ok", unbindAck?.StartsWith("ok|") == true, unbindAck ?? "没收到回执");
            r.Add("回执里带被解的两个玩家名",
                unbindAck?.Contains("mcplayer") == true && unbindAck?.Contains("mcplayer2") == true, unbindAck ?? "");

            var kick2 = await fake.TakeAsync("|kick|mcplayer2", 6000);
            r.Add("解绑后下发踢人(第二个玩家)", kick2 is not null, kick2 ?? "没收到:" + fake.Dump());

            var kick2Old = await fake.TakeAsync("|kick|mcplayer|", 6000);
            r.Add("解绑后下发踢人(第一个玩家)", kick2Old is not null, kick2Old ?? "没收到:" + fake.Dump());

            await Task.Delay(400);
            var persistentAfter = File.Exists(persistentPath) ? ReadShared(persistentPath) : "";
            r.Add("解绑后持久登录表已清空(历史 bug 复验)",
                CountOf(persistentAfter, "mcplayer") + CountOf(persistentAfter, "mcplayer2") == 0, persistentAfter.Trim());

            // ⑦ 解绑后再进服 → 回到"未绑定"，必须重新给绑定码
            fake.PushJoined("mcplayer", "/203.0.113.9:51518");
            var kick3 = await fake.TakeAsync("|kick|mcplayer", 8000);
            var code2 = Regex.Match(kick3 ?? "", "绑定码：([A-Z2-9]{6})").Groups[1].Value;
            r.Add("解绑后再进服要重新绑定", code2.Length == 6, kick3 ?? "没收到:" + fake.Dump());
            r.Add("新绑定码与旧的不同", code2.Length == 6 && code2 != code1, code1 + " → " + code2);

            // ⑦b 未绑定玩家走 connection 阶段:拒绝路径只踢人,不发 joinok
            fake.PushJoining("unboundjoin", "/203.0.113.11:51521");
            var kickJoin = await fake.TakeAsync("|kick|unboundjoin", 8000);
            r.Add("未绑定玩家(joining) → 下发 kick", kickJoin is not null, kickJoin ?? "没收到:" + fake.Dump());
            r.Add("未绑定玩家(joining) → 不发 joinok", !fake.Contains("joinok|unboundjoin"), fake.Dump());
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }

        // ⑦ 令牌校验：配了 zxmmtoken 就必须先发 hello|令牌
        try
        {
            const int czport2 = 21415;
            const int zxmmPort2 = 21456;
            var dir2 = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm-token"));

            using var fake2 = new FakeZxmm(zxmmPort2);
            fake2.Start();

            using var ms2 = Svc.Start(Path.Combine(dir2, "ZincXManagerServer.exe"), dir2, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-令牌服",
                ["czport"] = czport2.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort2,
                ["zxmmtoken"] = "TEST-TOKEN-123",
            });

            r.Add("令牌服监听 " + czport2, ms2.WaitPort(czport2));
            r.Add("令牌服连上假 ZXMM", await fake2.WaitConnectedAsync());
            r.Add("配置令牌后先发 hello|令牌", await fake2.TakeAsync("hello|TEST-TOKEN-123", 8000) is not null, fake2.Dump());
        }
        catch (Exception ex)
        {
            r.Add("令牌链路没跑起来", false, ex.Message);
        }

        // ⑧ 重连间隔 = 0:断开后不自动重连,要 zxmm connect 手动拉起来
        try
        {
            const int czport3 = 21416;
            const int zxmmPort3 = 21457;
            var dir3 = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm-retry"));

            using var ms3 = Svc.Start(Path.Combine(dir3, "ZincXManagerServer.exe"), dir3, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-重试服",
                ["czport"] = czport3.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort3,
                ["zxmm.reconnect"] = "0",
            });

            r.Add("重试服监听 " + czport3, ms3.WaitPort(czport3));
            r.Add("重连间隔 0:启动日志说明不自动重连", await WaitOutAsync(ms3, "[ZXMM] 不自动重连", 10000), Svc.LastLines(ms3, 3));

            // 首次连不上(端口没人听),应当立刻停手而不是继续重试
            r.Add("重连间隔 0:断开后打出「不自动重连」",
                await WaitOutAsync(ms3, "重连间隔为 0,不自动重连", 15000), Svc.LastLines(ms3, 3));

            using var fake3 = new FakeZxmm(zxmmPort3);
            fake3.Start();
            r.Add("重连间隔 0:ZXMM 后起也不会自己连过来", !await fake3.WaitConnectedAsync(12000), Svc.LastLines(ms3, 3));

            // 手动重连能把已经退出的循环重新拉起来
            ms3.SendCmd("zxmm connect");
            r.Add("重连间隔 0:zxmm connect 后连上", await fake3.WaitConnectedAsync(12000), Svc.LastLines(ms3, 3));
        }
        catch (Exception ex)
        {
            r.Add("重试场景没跑起来", false, ex.Message);
        }

        // ⑨ 重连间隔 = 1 分钟:断开后要等满一轮才会再连,期间 zxmm connect 可以插队
        try
        {
            const int czport4 = 21417;
            const int zxmmPort4 = 21459;
            var dir4 = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm-interval"));

            using var ms4 = Svc.Start(Path.Combine(dir4, "ZincXManagerServer.exe"), dir4, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-间隔服",
                ["czport"] = czport4.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort4,
                ["zxmm.reconnect"] = "1",
            });

            r.Add("间隔服监听 " + czport4, ms4.WaitPort(czport4));
            r.Add("重连间隔 1 分钟:启动日志写进分钟数", await WaitOutAsync(ms4, "断开后等 1 分钟重连一次", 10000), Svc.LastLines(ms4, 3));
            r.Add("重连间隔 1 分钟:断开后打出「等 1 分钟后重连」",
                await WaitOutAsync(ms4, "等 1 分钟后重连", 15000), Svc.LastLines(ms4, 3));

            // 端口这会儿才有人听:1 分钟没等满之前不该自己连上(证明不是 5 秒一轮)
            using var fake4 = new FakeZxmm(zxmmPort4);
            fake4.Start();
            r.Add("重连间隔 1 分钟:没等满一个周期不会自己连上", !await fake4.WaitConnectedAsync(15000), fake4.Dump());

            ms4.SendCmd("zxmm connect");
            r.Add("重连间隔 1 分钟:zxmm connect 插队后立刻连上", await fake4.WaitConnectedAsync(15000), Svc.LastLines(ms4, 3));
        }
        catch (Exception ex)
        {
            r.Add("间隔场景没跑起来", false, ex.Message);
        }

        // ⑩ 自动登记:ZXMM 连上后自报身份 → 自动写入/更新 Data\ZXMMC.dat
        try
        {
            const int czport5 = 21423;
            const int zxmmPort5 = 21460;
            var dir5 = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm-auto"));
            var regPath = Path.Combine(dir5, "Data", "ZXMMC.dat");

            // 预写一台带令牌/RCON 配置的旧服:身份更新只能动名称与地址,这几项必须原样保留
            Directory.CreateDirectory(Path.GetDirectoryName(regPath)!);
            var legacyRow = $"880003|旧名|127.0.0.1|{zxmmPort5}|entrytok|1|10.0.0.9|25580|rconpw";
            File.WriteAllText(regPath, "# ZXMM 连接表" + Environment.NewLine + legacyRow + Environment.NewLine, new UTF8Encoding(false));

            using var fake5 = new FakeZxmm(zxmmPort5);
            fake5.Start();

            using var ms5 = Svc.Start(Path.Combine(dir5, "ZincXManagerServer.exe"), dir5, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-自动登记服",
                ["czport"] = czport5.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort5,
            });

            r.Add("自动登记服监听 " + czport5, ms5.WaitPort(czport5));
            r.Add("自动登记服连上假 ZXMM", await fake5.WaitConnectedAsync());

            // 新增:编号 880001 不在表里 → 追加一行,缺省字段按模板补全
            fake5.SendIdentity(880001, "测试服甲");
            var expectA = $"880001|测试服甲|127.0.0.1|{zxmmPort5}||0||25575|";
            r.Add("自动登记:身份行写入 ZXMMC.dat", await WaitFileAsync(regPath, expectA, 8000), ReadShared(regPath));
            r.Add("自动登记:新服只有一行", CountDataLines(ReadShared(regPath), "880001|") == 1, ReadShared(regPath));
            r.Add("自动登记:原有条目原样保留", ReadShared(regPath).Contains(legacyRow), ReadShared(regPath));

            // 重连每轮都会报身份:同样的身份再报一次不写盘(字节与修改时间都不变)
            var textBefore = ReadShared(regPath);
            var timeBefore = File.GetLastWriteTimeUtc(regPath);
            fake5.SendIdentity(880001, "测试服甲");
            await Task.Delay(800);
            var textAfter = ReadShared(regPath);
            var timeAfter = File.GetLastWriteTimeUtc(regPath);
            r.Add("重复身份不重复登记", CountDataLines(textAfter, "880001|") == 1, textAfter);
            r.Add("重复身份不写盘(字节不变)", textAfter == textBefore, "before=" + textBefore.Length + " after=" + textAfter.Length);
            r.Add("重复身份不写盘(修改时间不变)", timeAfter == timeBefore, timeBefore.ToString("O") + " → " + timeAfter.ToString("O"));

            // 改名:原地更新,仍是一行,其余字段保留
            fake5.SendIdentity(880001, "测试服乙");
            var expectB = $"880001|测试服乙|127.0.0.1|{zxmmPort5}||0||25575|";
            r.Add("同编号再报 → 名称更新", await WaitFileAsync(regPath, expectB, 8000), ReadShared(regPath));
            r.Add("改名后仍只有一行", CountDataLines(ReadShared(regPath), "880001|") == 1, ReadShared(regPath));

            // 已有条目(带令牌/模式/RCON):只改名称,三组配置字段原样保留
            fake5.SendIdentity(880003, "新名");
            var expectC = $"880003|新名|127.0.0.1|{zxmmPort5}|entrytok|1|10.0.0.9|25580|rconpw";
            r.Add("已有条目改名 → 令牌/模式/RCON 保留", await WaitFileAsync(regPath, expectC, 8000), ReadShared(regPath));
            r.Add("已有条目改名后仍只有一行", CountDataLines(ReadShared(regPath), "880003|") == 1, ReadShared(regPath));

            // 非法身份:编号 0、空名称都不登记
            fake5.SendIdentity(0, "零服");
            fake5.SendRaw("id|880004|");
            await Task.Delay(800);
            var textEnd = ReadShared(regPath);
            r.Add("编号 0 不登记", !textEnd.Contains("零服"), textEnd);
            r.Add("空名称不登记", !textEnd.Contains("880004"), textEnd);
        }
        catch (Exception ex)
        {
            r.Add("自动登记场景没跑起来", false, ex.Message);
        }

        // ⑪ 登录确认模块关闭:已绑定玩家 connection 阶段直接放行并回 joinok
        try
        {
            const int czport6 = 21424;
            const int zxmmPort6 = 21462;
            var dir6 = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm-no-confirm"));

            foreach (var stale in new[] { "PersistentLogin.txt", "loginlog.log" })
            {
                var path = Path.Combine(dir6, stale);
                if (File.Exists(path)) { File.Delete(path); }
            }
            foreach (var staleDir in new[] { "Data", "User" })
            {
                var path = Path.Combine(dir6, staleDir);
                if (Directory.Exists(path)) { Directory.Delete(path, true); }
            }

            using var fake6 = new FakeZxmm(zxmmPort6);
            fake6.Start();

            using var ms6 = Svc.Start(Path.Combine(dir6, "ZincXManagerServer.exe"), dir6, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-无确认服",
                ["czport"] = czport6.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort6,
                ["modules"] = "loginconfirm",
            });

            r.Add("无确认服监听 " + czport6, ms6.WaitPort(czport6));
            r.Add("无确认服连上假 ZXMM", await fake6.WaitConnectedAsync());

            using var probe6 = await Probe.ConnectAsync("127.0.0.1", czport6, "OS");
            r.Add("无确认服探针注册账号", await probe6.RegisterAsync("ncprobe", "pw123456", "MACH-ZXMM6"), probe6.LastAck ?? "");
            r.Add("无确认服探针登录账号", await probe6.LoginAsync("ncprobe", "pw123456", "MACH-ZXMM6", "Player", "zxms"), probe6.LastAck ?? "");
            probe6.StartReader();

            fake6.PushJoining("ncplayer", "/203.0.113.20:51520");
            var kickNc = await fake6.TakeAsync("|kick|ncplayer", 8000);
            var codeNc = Regex.Match(kickNc ?? "", "绑定码：([A-Z2-9]{6})").Groups[1].Value;
            r.Add("无确认服:未绑定先拿绑定码", codeNc.Length == 6, kickNc ?? "没收到:" + fake6.Dump());
            r.Add("无确认服:未绑定不发 joinok", !fake6.Contains("joinok|ncplayer"), fake6.Dump());

            if (codeNc.Length == 6)
            {
                await probe6.SendAsync(31, Protocol.BindApply, Encoding.UTF8.GetBytes(codeNc));
                var pendingNc = await probe6.TakeQueuedAsync(Protocol.BindAck, 8000);
                var tokenNc = pendingNc?.Split('|') is { Length: > 1 } ncParts ? ncParts[1] : "";
                await probe6.SendAsync(32, Protocol.BindConfirm, Encoding.UTF8.GetBytes(tokenNc));
                var boundNc = await probe6.TakeQueuedAsync(Protocol.BindAck, 8000);
                r.Add("无确认服:绑定成功", boundNc?.StartsWith("ok|ncplayer") == true, boundNc ?? "没收到回执");
            }

            fake6.PushJoining("ncplayer", "/203.0.113.20:51520");
            var joinOkNc = await fake6.TakeAsync("joinok|ncplayer", 3000);
            r.Add("登录确认模块关闭 → 已绑定玩家回 joinok", joinOkNc == "joinok|ncplayer", joinOkNc ?? "没收到:" + fake6.Dump());
            r.Add("登录确认模块关闭 → 不发 kick", await fake6.TakeAsync("|kick|ncplayer", 1500) is null, fake6.Dump());
            r.Add("登录确认模块关闭 → 走的是模块关闭放行分支",
                await WaitFileAsync(Path.Combine(dir6, "loginlog.log"), "登录确认模块已关闭", 3000), "");
        }
        catch (Exception ex)
        {
            r.Add("登录确认关闭场景没跑起来", false, ex.Message);
        }

        // ⑫ 持久登录单独命中:新服内存登录数组为空,只有 PersistentLogin.txt 同玩家同 IP 命中
        try
        {
            const int czport7 = 21425;
            const int zxmmPort7 = 21463;
            const string persistPlayer = "persistonly";
            const string persistIp = "203.0.113.30";
            var dir7 = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "zxmm-persist-only"));

            // 模板 bin 可能带着开发机的真实数据,先清成干净起点
            foreach (var stale in new[] { "PersistentLogin.txt", "loginlog.log" })
            {
                var path = Path.Combine(dir7, stale);
                if (File.Exists(path)) { File.Delete(path); }
            }
            foreach (var staleDir in new[] { "Data", "User" })
            {
                var path = Path.Combine(dir7, staleDir);
                if (Directory.Exists(path)) { Directory.Delete(path, true); }
            }

            // 默认 persistdays=30,写一天前的记录确保在有效期内;新服刚启动,内存登录数组里没有这个玩家
            var confirmedAt = DateTime.Now.AddDays(-1);
            var persistLine = $"{persistPlayer}|{persistIp}|{confirmedAt:yyyy}/{confirmedAt:MM}/{confirmedAt:dd} {confirmedAt:HH}:{confirmedAt:mm}:{confirmedAt:ss}";
            File.WriteAllText(Path.Combine(dir7, "PersistentLogin.txt"), persistLine + Environment.NewLine, new UTF8Encoding(false));

            using var fake7 = new FakeZxmm(zxmmPort7);
            fake7.Start();

            using var ms7 = Svc.Start(Path.Combine(dir7, "ZincXManagerServer.exe"), dir7, new Dictionary<string, string>
            {
                ["configver"] = "2",
                ["connectOS"] = "0",
                ["linkname"] = "0",
                ["name"] = "CSharp-持久登录服",
                ["czport"] = czport7.ToString(),
                ["zxmmapi"] = "127.0.0.1:" + zxmmPort7,
            });

            r.Add("持久登录服监听 " + czport7, ms7.WaitPort(czport7));
            r.Add("持久登录服连上假 ZXMM", await fake7.WaitConnectedAsync());

            fake7.PushJoining(persistPlayer, "/" + persistIp + ":51530");
            var joinOkPersist = await fake7.TakeAsync("joinok|" + persistPlayer, 3000);
            r.Add("持久登录单独命中 → 回 joinok 放行回执", joinOkPersist == "joinok|" + persistPlayer, joinOkPersist ?? "没收到:" + fake7.Dump());
            r.Add("持久登录单独命中 → 不发 kick", await fake7.TakeAsync("|kick|" + persistPlayer, 1200) is null, fake7.Dump());

            var loginLog7 = Path.Combine(dir7, "loginlog.log");
            var persistLogged = await WaitFileAsync(loginLog7, "在持久登录表里(同 IP)", 6000);
            var logText7 = ReadShared(loginLog7);
            r.Add("持久登录单独命中 → 登录日志记的是持久登录表分支", persistLogged, logText7.Trim());
            r.Add("持久登录单独命中 → 登录日志里没有登录数组分支", !logText7.Contains("在登录数组里"), logText7.Trim());
        }
        catch (Exception ex)
        {
            r.Add("持久登录单独命中场景没跑起来", false, ex.Message);
        }

        return r;
    }

    /// <summary>数一下表里有几行属于这个玩家(一行 = 一条记录)。</summary>
    private static int CountOf(string text, string player)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.TrimStart('\uFEFF').StartsWith(player + "|", StringComparison.OrdinalIgnoreCase));

    /// <summary>数一下文件里以 prefix 开头的数据行(跳过 # 注释与空行)。</summary>
    private static int CountDataLines(string text, string prefix)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Count(line => line.Length > 0 && line[0] != '#' && line.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>数一下绑定表里有几行挂的是这个玩家(绑定表一行是 `账号ID=玩家名`)。</summary>
    private static int CountBound(string text, string player)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.TrimStart('\uFEFF').Split('=', 2) is [_, var name]
                           && string.Equals(name.Trim(), player, StringComparison.OrdinalIgnoreCase));

    /// <summary>读服务端正在写的文件:用 FileShare.ReadWrite 打开,免得把服务端的写入顶掉。</summary>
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

    /// <summary>等某个文本文件里出现某段文字(登录日志这类落盘证据)。</summary>
    private static async Task<bool> WaitFileAsync(string path, string text, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (File.Exists(path) && ReadShared(path).Contains(text)) { return true; }
            await Task.Delay(100);
        }

        return false;
    }

    /// <summary>等进程输出里出现某段文字。</summary>
    private static async Task<bool> WaitOutAsync(Svc svc, string text, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (svc.Out.Contains(text)) { return true; }
            await Task.Delay(100);
        }

        return false;
    }

}

