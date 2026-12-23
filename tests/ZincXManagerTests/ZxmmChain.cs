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
            r.Add("探针注册账号", await probe.RegisterAsync("bindplayer", "pw123456", TestMachine.Hex("MACH-ZXMM")), probe.LastAck ?? "");
            r.Add("探针登录账号", await probe.LoginAsync("bindplayer", "pw123456", TestMachine.Hex("MACH-ZXMM"), "Player", "zxms"), probe.LastAck ?? "");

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
                    var regOk = await intruder.RegisterAsync("intruder", "pw123456", TestMachine.Hex("MACH-ZXMM"));
                    var loginOk = await intruder.LoginAsync("intruder", "pw123456", TestMachine.Hex("MACH-ZXMM"), "Player", "zxms");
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

        return r;
    }

    /// <summary>数一下表里有几行属于这个玩家(一行 = 一条记录)。</summary>
    private static int CountOf(string text, string player)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.TrimStart('\uFEFF').StartsWith(player + "|", StringComparison.OrdinalIgnoreCase));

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


