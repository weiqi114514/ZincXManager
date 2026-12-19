using System.Net;
using System.Net.Sockets;
using System.Text;
using ZincXManagerShared.Logging;
using ZincXManagerShared.Network;
using SharedTcpClient = ZincXManagerShared.Network.TcpClient;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    // ================================================================ A⑩–⑫ TcpServer / TcpClient 真实 30 秒读包超时

    private static async Task RunPacketSocketTimeoutCasesAsync(SuiteResult r, string root, string debugMs)
    {
        string dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");
        using var sink = new SinkScope();
        var received = new List<Packet>();
        var gate = new object();

        // ---------- ⑩/⑫ TcpServer 超时路径与正常断开不误报
        int serverPort = PolicyScriptServer.ReserveFreePort();
        string netPath = Path.Combine(root, "sock-server-net.dat");
        var store = new NetConnectStore(netPath);
        var guard = new NetGuardService(store, new IpCountryDb(dbPath), new[] { "CN" }, TimeSpan.FromSeconds(5));
        var server = new TcpServer(IPAddress.Loopback, (ushort)serverPort, TimeSpan.Zero, guard);
        server.AddHandler(packet =>
        {
            lock (gate) received.Add(packet);
            return Task.CompletedTask;
        });
        server.Open();

        // ---------- ⑪ TcpClient 超时路径（假 TcpListener 接受后发 1 字节挂起）
        int fakePort = PolicyScriptServer.ReserveFreePort();
        var fakeListener = new TcpListener(IPAddress.Loopback, fakePort);
        fakeListener.Start();

        int slowClientLocalPort = 0;
        var serverTask = Task.Run(async () =>
        {
            // 慢客户端：只发 1 字节挂起
            var slow = new System.Net.Sockets.TcpClient();
            await slow.ConnectAsync(IPAddress.Loopback, serverPort);
            slowClientLocalPort = ((IPEndPoint)slow.Client.LocalEndPoint!).Port;
            var s = slow.GetStream();
            await s.WriteAsync(new byte[] { 0x00 });
            await s.FlushAsync();
            // 等服务器断开（读到 0 字节）
            var buf = new byte[16];
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                while (true)
                {
                    int n = await s.ReadAsync(buf, cts.Token);
                    if (n <= 0) break;
                }
            }
            catch { }
            slow.Dispose();

            // 正常客户端：发完整身份包，随后正常断开
            using var normal = new System.Net.Sockets.TcpClient();
            await normal.ConnectAsync(IPAddress.Loopback, serverPort);
            var ns = normal.GetStream();
            await ns.WriteAsync(new Packet(7, 100, Array.Empty<byte>()).ToBytes());
            await ns.FlushAsync();
            long deadline = Environment.TickCount64 + 5000;
            while (Environment.TickCount64 < deadline)
            {
                lock (gate) if (received.Any(p => p.Id == 7)) break;
                await Task.Delay(25);
            }
            await Task.Delay(150);
            normal.Dispose();
        });

        // TcpClient 侧：连接假监听，接受后由假服务端发 1 字节挂起
        var tc = new SharedTcpClient(IPAddress.Loopback, (ushort)fakePort);
        await tc.ConnectAsync();
        bool tcConnected = tc.IsConnected;
        using var accepted = await fakeListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var fs = accepted.GetStream();
        await fs.WriteAsync(new byte[] { 0x01 });
        await fs.FlushAsync();

        await serverTask.WaitAsync(TimeSpan.FromSeconds(45));

        // 等两个超时日志都到齐（客户端侧从连接起 30 秒；服务端侧从收到首字节起 30 秒）
        string serverTimeoutNeedle = $"[网络] 连接 127.0.0.1:{slowClientLocalPort} 读包超时，已断开。";
        string clientTimeoutNeedle = $"[网络] 连接 127.0.0.1:{fakePort} 读包超时，已断开。";
        bool serverTimeout = await WaitUntilAsync(() => sink.Sink.CountAt(LogLevel.Warning, serverTimeoutNeedle) == 1, 36000);
        bool clientTimeout = await WaitUntilAsync(() => sink.Sink.CountAt(LogLevel.Warning, clientTimeoutNeedle) == 1, 36000);
        await WaitUntilAsync(() => !tc.IsConnected, 3000);
        bool tcDisconnected = !tc.IsConnected;
        bool tcCloseOk = true;
        string tcCloseErr = "";
        try { await tc.CloseAsync(); } catch (Exception ex) { tcCloseOk = false; tcCloseErr = ex.GetType().Name + ": " + ex.Message; }

        bool normalPacket = false;
        lock (gate) normalPacket = received.Any(p => p.Id == 7 && p.Type == 100);
        var blacklist = guard.Snapshot().Blacklist;
        bool noFallback = sink.Sink.Count("连接处理异常") == 0 && sink.Sink.Count("收包处理器异常") == 0;
        bool noExceptionLog = sink.Sink.CountAt(LogLevel.Error, "[Network]") == 0 && sink.Sink.CountAt(LogLevel.Error, "[网络]") == 0;
        int serverConnections = server.Connections.Count;
        r.Add("Tcp⑩ TcpServer 超时路径：客户端发 1 字节挂起→约 30 秒服务端断开，Warning「[网络] 连接 127.0.0.1:{客户端端口} 读包超时，已断开。」1 条；随后正常客户端身份包到达处理器、正常断开不误报超时（总超时日志按端口各 1 条）；黑名单无新增；无「连接处理异常」「收包处理器异常」与 Error",
            serverTimeout && normalPacket && blacklist.Count == 0 && noFallback && noExceptionLog,
            $"serverTimeout={serverTimeout} normalPacket={normalPacket} blacklist={blacklist.Count} noFallback={noFallback} noError={noExceptionLog} needle=[{serverTimeoutNeedle}]");

        r.Add("Tcp⑪ TcpClient 超时路径：假 TcpListener 接受后发 1 字节挂起→约 30 秒 IsConnected 变 false、Warning「[网络] 连接 127.0.0.1:{服务端口} 读包超时，已断开。」1 条；再 CloseAsync 不抛",
            tcConnected && clientTimeout && tcDisconnected && tcCloseOk,
            $"connected={tcConnected} timeout={clientTimeout} disconnected={tcDisconnected} closeOk={tcCloseOk} err={tcCloseErr}");

        // ⑫ 正常 CloseAsync 外部取消不得打超时日志：fake2 接受后什么也不发，客户端 300ms 后主动 CloseAsync
        int fakePort2 = PolicyScriptServer.ReserveFreePort();
        var fakeListener2 = new TcpListener(IPAddress.Loopback, fakePort2);
        fakeListener2.Start();
        int fake2Port = fakePort2;
        var accept2 = fakeListener2.AcceptTcpClientAsync();
        var tc2 = new SharedTcpClient(IPAddress.Loopback, (ushort)fake2Port);
        await tc2.ConnectAsync();
        var sock2 = await accept2.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        bool close2Ok = true;
        try { await tc2.CloseAsync(); } catch { close2Ok = false; }
        await Task.Delay(200);
        string normalNeedle = $"[网络] 连接 127.0.0.1:{fake2Port} 读包超时，已断开。";
        int normalTimeouts = sink.Sink.CountAt(LogLevel.Warning, normalNeedle);
        bool serverNormalNoTimeout = sink.Sink.CountAt(LogLevel.Warning, $"[网络] 连接 127.0.0.1:{slowClientLocalPort} 读包超时，已断开。") == 1;
        r.Add("Tcp⑫ 正常断开不误报：TcpClient 主动 CloseAsync（外部取消）后该端口无「读包超时」日志；TcpServer 正常客户端断开后读包超时日志仍只有慢客户端那条（=1）",
            close2Ok && normalTimeouts == 0 && serverNormalNoTimeout,
            $"close2Ok={close2Ok} normalTimeouts={normalTimeouts} serverCount={sink.Sink.CountAt(LogLevel.Warning, serverTimeoutNeedle)}");
        try { sock2.Dispose(); } catch { }
        fakeListener2.Stop();

        // 清理
        try { await server.CloseAsync(); } catch { }
        try { fakeListener.Stop(); } catch { }
        try { guard.Dispose(); } catch { }
    }
}
