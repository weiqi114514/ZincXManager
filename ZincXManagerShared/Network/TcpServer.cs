using System.Collections.Concurrent;  // 并发集合(多线程共享)
using System.Net;  // IP 地址与网络端点
using System.Net.Sockets;  // TCP 套接字
using ZincXManagerShared.Logging;  // 共享库

using ZincXManagerShared.Security;  // 共享库
using ZincXManagerShared.Security.NetGuard;  // NetGuardService、IpAddressUtil、NetGuardLimits

namespace ZincXManagerShared.Network;

/// <summary>
/// TCP 服务端实现(<see cref="IServer"/>)。ZXMS / ZXMOS 用它监听。
///
/// 并发模型:1 个接受连接的后台循环 → 每个客户端一条独立接收循环(互不阻塞)→ 解析出的包统一进
/// <see cref="PacketDispatcher{TPacket}"/> 队列 → 处理任务按顺序执行 handler。
///
/// 相比最初版本补齐:连接可管理(<see cref="Connections"/>)、上下线事件、群发、
/// 回包写锁(<see cref="TcpConnection"/>)、包长校验、<see cref="CloseAsync"/> 幂等。
/// </summary>
public class TcpServer : IServer
{
    private readonly IPAddress _ipAddress;
    private readonly ushort _port;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>在线连接:连接 id → 连接。</summary>
    private readonly ConcurrentDictionary<Guid, TcpConnection> _connections = new();

    /// <summary>每条连接的接收循环任务,关闭时等它们退出。</summary>
    private readonly ConcurrentDictionary<Guid, Task> _clientTasks = new();

    /// <summary>处理器列表:所有连接共用同一份,但每条连接各有自己的队列与执行任务。</summary>
    private Func<ServerboundPacket, Task>[] _handlers = [];

    /// <summary>每条连接一个收包队列:慢 handler 只堵它自己那条连接,不再拖住全服。</summary>
    private readonly ConcurrentDictionary<Guid, PacketDispatcher<ServerboundPacket>> _dispatchers = new();

    private Task? _acceptTask;

    /// <summary>0 = 未关闭,1 = 已关闭(让 <see cref="CloseAsync"/> 幂等)。</summary>
    private int _closed;

    /// <summary>握手超时:连上后这么久还没报身份就断开;<see cref="TimeSpan.Zero"/> = 不限。</summary>
    private readonly TimeSpan _handshakeTimeout;
    private readonly NetGuardService? _netGuard;
    private readonly RejectionLogGate _rejectionLog = new();

    /// <summary>创建 TCP 服务端，可选启用网络守卫。</summary>
    /// <param name="ipAddress">监听地址。</param>
    /// <param name="port">监听端口。</param>
    /// <param name="handshakeTimeout">握手超时,默认不限。</param>
    /// <param name="netGuard">网络守卫；为空时不限制来源地址。</param>
    public TcpServer(IPAddress ipAddress, ushort port, TimeSpan handshakeTimeout = default, NetGuardService? netGuard = null)
    {
        _ipAddress = ipAddress;
        _port = port;
        _listener = new TcpListener(_ipAddress, port);
        _handshakeTimeout = handshakeTimeout;
        _netGuard = netGuard;
    }

    /// <summary>客户端接入时触发。</summary>
    public event Action<TcpConnection>? Connected;

    /// <summary>客户端断开时触发。</summary>
    public event Action<TcpConnection>? Disconnected;

    /// <summary>当前所有在线连接(每次访问一份快照)。</summary>
    public IReadOnlyCollection<TcpConnection> Connections => _connections.Values.ToArray();

    /// <summary>连接登记表:自动登记接入、注销断开,收包计数;身份 / 模式由业务侧 SetRole 补上。</summary>
    public ClientRegistry Registry { get; } = new();

    /// <summary>日志里怎么称呼这条连接:IP,已登录的再补上账号编号与名称。</summary>
    /// <remarks>接入与未登录阶段的日志只有 IP,和加这一列之前完全一样。</remarks>
    private string Where(TcpConnection connection)
    {
        var address = connection.RemoteEndPoint?.ToString() ?? "?";
        var info = Registry.Find(connection.Id);
        return info is null || info.User.Length == 0
            ? address
            : $"{address} [账号#{info.AccountId}/{info.User}]";
    }

    /// <summary>开始监听;立即返回,端口占用等错误直接抛出。</summary>
    /// <exception cref="InvalidOperationException">重复调用</exception>
    public void Open()
    {
        if (_acceptTask is not null)
        {
            throw new InvalidOperationException("服务端已经启动");
        }

        _listener.Start();
        _acceptTask = AcceptLoopAsync();

        Logger.Log(LogLevel.Info, $"[Network] 服务端已启动,监听 {_ipAddress}:{_port}");
    }

    /// <summary>注册收包处理器(所有连接共用)。</summary>
    public void AddHandler(Func<ServerboundPacket, Task> handler)
    {
        var current = Volatile.Read(ref _handlers);
        var next = new Func<ServerboundPacket, Task>[current.Length + 1];
        current.CopyTo(next, 0);
        next[^1] = handler;
        Volatile.Write(ref _handlers, next);
    }

    /// <summary>向所有在线客户端广播一个包;单条连接写失败只记日志。</summary>
    public async Task BroadcastAsync(Packet packet, CancellationToken cancellationToken = default)
    {
        foreach (var connection in _connections.Values.ToArray())
        {
            try
            {
                await connection.WriteAsync(packet, cancellationToken);
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Warning, $"[Network] 广播到 {Where(connection)} 失败: {ex.Message}");
            }
        }
    }

    /// <summary>接受连接循环:每来一个客户端就建连接、登记在线表、起一条独立的处理循环。</summary>
    private async Task AcceptLoopAsync()
    {
        while (!_cts.Token.IsCancellationRequested)
        {
            System.Net.Sockets.TcpClient socket;
            try
            {
                socket = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break; // 监听器已被 Stop
            }
            catch (SocketException ex)
            {
                Logger.Log(LogLevel.Error, "[Network] 接受连接失败: " + ex.Message);
                continue;
            }

            IPAddress? remote;
            TcpConnection connection;
            try
            {
                remote = IpAddressUtil.Normalize((socket.Client.RemoteEndPoint as IPEndPoint)?.Address);
                if (!IsRemoteAllowed(remote))
                {
                    socket.Dispose();
                    continue;
                }
                connection = new TcpConnection(socket);
            }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException)
            {
                socket.Dispose();
                Logger.Log(LogLevel.Warning, $"[网络] 读取远端连接失败：{ex.Message}");
                continue;
            }
            _connections[connection.Id] = connection;

            // 先登记,再启动接收循环 —— 否则客户端如果立刻发来包,handler 里的 SetRole
            // 会作用在"还没登记"的条目上,随后 Add 又把身份覆盖成"未识别"
            Registry.Add(connection);

            // 封禁若发生在首次判定后，新连接可能不在断开快照里。
            if (!IsRemoteAllowed(remote) || connection.IsClosed)
            {
                _connections.TryRemove(connection.Id, out _);
                Registry.Remove(connection.Id);
                await connection.DisposeAsync();
                continue;
            }

            // 每条连接自己的收包队列:一个慢 handler(查文件、等中转)只堵这条连接,
            // 不会让全服所有人排在它后面
            var dispatcher = new PacketDispatcher<ServerboundPacket>(_cts.Token);
            dispatcher.AddHandler(InvokeHandlersAsync);
            _dispatchers[connection.Id] = dispatcher;

            // 先登记任务并通知接入，避免立即断开的连接先通知断开。
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _clientTasks[connection.Id] = HandleClientAsync(connection, ready.Task);

            // 连上来一句话不说也是占着连接:起个看门狗,到点还没报身份就断开
            if (_handshakeTimeout > TimeSpan.Zero)
            {
                _ = CloseIfNotIdentifiedAsync(connection);
            }

            Logger.Log(LogLevel.Info, $"[Network] 客户端接入 {Where(connection)} (id={connection.Id})");
            // 接入回调的同步段返回后才读包，回调不能同步等待收包。
            SafeInvoke(Connected, connection);
            ready.SetResult();
        }
    }

    private bool IsRemoteAllowed(IPAddress? address)
    {
        if (_netGuard is null) return true;
        var decision = _netGuard.Evaluate(address);
        if (decision.Allowed) return true;
        if (_rejectionLog.TryRecord(out var suppressed))
        {
            var suffix = suppressed == 0 ? "" : $" 1 秒内另有 {suppressed} 条拒绝未逐条记录";
            Logger.Log(LogLevel.Warning, $"[网络] 拒绝 {address?.ToString() ?? "未知 IP"} 接入：{decision.Reason}。{suffix}");
        }
        return false;
    }

    /// <summary>握手超时看门狗:连上后 <see cref="_handshakeTimeout"/> 内没报身份就断开这条连接。</summary>
    /// <remarks>身份由业务侧收到握手包(100/300)后 <see cref="ClientRegistry.SetRole"/> 补上;
    /// 到点还是「未识别」说明对方占着连接一直不说话(扫描器、半开连接、卡死的客户端)。
    /// 记日志时只说断开原因,不和正常断开混在一起。</remarks>
    private async Task CloseIfNotIdentifiedAsync(TcpConnection connection)
    {
        try
        {
            await Task.Delay(_handshakeTimeout, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;   // 服务端关闭,不用再管
        }

        var info = Registry.Find(connection.Id);
        if (info is null || info.Role != ClientInfo.UnknownRole)
        {
            return;   // 已经报过身份,或这条连接早就断了
        }

        Logger.Log(LogLevel.Warning,
            $"[Network] 连接 {Where(connection)} {_handshakeTimeout.TotalSeconds:0} 秒没发握手包,已断开");

        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Debug, $"[Network] 断开超时连接 {Where(connection)} 时出错: {ex.Message}");
        }
    }

    /// <summary>单条连接的接收循环:解析包 → 包成带连接的 ServerboundPacket 入队;结束时清理并通知断开。</summary>
    private async Task HandleClientAsync(TcpConnection connection, Task ready)
    {
        await ready;
        try
        {
            while (!_cts.Token.IsCancellationRequested)
            {
                var packet = await Packet.ReadAsync(connection.Stream, _cts.Token);

                if ((packet.Flags & SessionCrypto.FlagEncrypted) != 0)
                {
                    // 握手包(SessionHello)是进 dispatcher 队列处理的,而这里在读循环里;
                    // 对端发得快时,加密包可能先于握手包被处理完 —— 等它落下来(最多 2 秒)再判非法
                    for (var wait = 0; wait < 40 && connection.Crypto is null; wait++)
                    {
                        await Task.Delay(50, _cts.Token);
                    }

                    if (connection.Crypto is null)
                    {
                        throw new InvalidDataException("收到加密包,但会话密钥尚未协商");
                    }

                    packet = new Packet(packet.Id, packet.Type, connection.Crypto.Decrypt(packet.Data),
                        (ushort)(packet.Flags & ~SessionCrypto.FlagEncrypted));
                }

                Registry.Touch(connection.Id);
                if (_dispatchers.TryGetValue(connection.Id, out var dispatcher))
                {
                    await dispatcher.EnqueueAsync(new ServerboundPacket(packet, connection), _cts.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 服务端关闭,正常退出
        }
        catch (EndOfStreamException)
        {
            // 客户端断开,正常退出
        }
        catch (PacketReadTimeoutException)
        {
            Logger.Log(LogLevel.Warning, $"[网络] 连接 {Where(connection)} 读包超时，已断开。");
            await connection.DisposeAsync();
        }
        catch (PacketPayloadTooLargeException ex)
        {
            var remote = IpAddressUtil.Normalize(connection.RemoteEndPoint?.Address);
            if (_netGuard is not null && remote is not null
                && NetGuardLimits.Classify(ex.DeclaredLength) == OversizeDisposition.AutoBan)
            {
                _netGuard.BanOversize(remote, ex.DeclaredLength);
                await CloseConnectionsByIpAsync(remote, exceptConnectionId: connection.Id, reason: "大包自动封禁");
            }
            else
            {
                Logger.Log(LogLevel.Warning, $"[网络] 连接 {Where(connection)} 声明负载 {ex.DeclaredLength} 字节，超过上限，已断开。");
            }
            await connection.DisposeAsync();
        }
        catch (IOException ex)
        {
            Logger.Log(LogLevel.Warning, $"[Network] 连接 {Where(connection)} 中断: {ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            Logger.Log(LogLevel.Warning, $"[Network] 连接 {Where(connection)} 发送非法包,已断开: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[Network] 连接 {Where(connection)} 处理异常: {ex}");
        }
        finally
        {
            // 先通知断开(此时登记表里还留着这条数据,调用方能读到身份/模式/在线时长),再注销
            SafeInvoke(Disconnected, connection);

            _connections.TryRemove(connection.Id, out _);
            _clientTasks.TryRemove(connection.Id, out _);

            // 先把这条连接队列里剩下的包跑完(它们还要能回包),再拆连接;写超时兜底不会无限等
            if (_dispatchers.TryRemove(connection.Id, out var dispatcher))
            {
                try
                {
                    await dispatcher.DisposeAsync();
                }
                catch (OperationCanceledException)
                {
                    // 服务端关闭,正常退出
                }
            }

            // 先打日志再注销:注销完登记表里就没这条连接了,拿不到账号
            Logger.Log(LogLevel.Info, $"[Network] 客户端断开 {Where(connection)} (id={connection.Id})");
            Registry.Remove(connection.Id);
            await connection.DisposeAsync();
        }
    }

    /// <summary>把包依次喂给所有注册的处理器;单个处理器抛异常只记日志,不影响后面的。</summary>
    private async Task InvokeHandlersAsync(ServerboundPacket packet)
    {
        foreach (var handler in Volatile.Read(ref _handlers))
        {
            try
            {
                await handler(packet);
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Error, "[Network] 收包处理器异常: " + ex.Message);
            }
        }
    }

    /// <summary>触发事件时兜底:外部回调抛异常不影响网络循环。</summary>
    private static void SafeInvoke(Action<TcpConnection>? handler, TcpConnection connection)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(connection);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[Network] 连接事件回调异常: " + ex.Message);
        }
    }

    /// <summary>按关键字找在线连接:先按「IP:端口」/ IP 精确比,再按连接 id 前缀比。</summary>
    /// <param name="key">地址,或连接 id 的前几位(命令里只显示前 8 位)。</param>
    public IReadOnlyList<TcpConnection> FindConnections(string key)
    {
        var wanted = key.Trim();
        if (wanted.Length == 0)
        {
            return [];
        }

        var byAddress = _connections.Values
            .Where(c => string.Equals(c.RemoteEndPoint?.ToString(), wanted, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(c.RemoteEndPoint?.Address.ToString(), wanted, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (byAddress.Length > 0)
        {
            return byAddress;
        }

        return _connections.Values
            .Where(c => c.Id.ToString().StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>手动断开一条连接(控制台命令用);这条连接已经断了就返回 false。</summary>
    /// <remarks>
    /// 两种「已经不在线」都算 false:已经从在线表里摘掉,或者连接已关闭但还没被摘掉。
    /// 后一种是真会撞上的 —— 对端刚断、收尾还没走完的那一小段。
    /// </remarks>
    public async Task<bool> CloseConnectionAsync(TcpConnection connection)
    {
        if (!_connections.TryGetValue(connection.Id, out var live) || live.IsClosed)
        {
            return false;
        }

        Logger.Log(LogLevel.Warning, $"[Network] 手动断开 {live.RemoteEndPoint}(id={live.Id.ToString()[..8]})");
        await live.DisposeAsync();
        return true;
    }

    /// <summary>断开来源 IP 匹配的连接，并返回关闭条数。</summary>
    public async Task<int> CloseConnectionsByIpAsync(IPAddress ip, Guid? exceptConnectionId = null, string reason = "黑名单")
    {
        var address = IpAddressUtil.Normalize(ip);
        if (address is null) return 0;

        var closed = 0;
        foreach (var connection in _connections.Values.ToArray())
        {
            if (connection.Id == exceptConnectionId || connection.IsClosed
                || !address.Equals(IpAddressUtil.Normalize(connection.RemoteEndPoint?.Address))) continue;
            await connection.DisposeAsync();
            closed++;
        }
        Logger.Log(LogLevel.Info, $"[网络] {reason}：断开 {address} 的 {closed} 条连接。");
        return closed;
    }

    /// <summary>停止监听、关闭所有连接、释放资源;幂等。</summary>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        _listener.Stop();

        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask;
            }
            catch (IOException)
            {
                // 监听器已停止,忽略
            }
        }

        var tasks = _clientTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks);
            }
            catch
            {
                // 各连接循环内部已各自处理异常,这里只等它们结束
            }
        }

        foreach (var connection in _connections.Values.ToArray())
        {
            await connection.DisposeAsync();
        }
        _connections.Clear();

        foreach (var dispatcher in _dispatchers.Values.ToArray())
        {
            await dispatcher.DisposeAsync();
        }
        _dispatchers.Clear();

        _cts.Dispose();

        Logger.Log(LogLevel.Info, "[Network] 服务端已关闭");
    }
}

/// <summary>按单调时钟限制拒绝日志，并汇总上一窗口的抑制数。</summary>
internal sealed class RejectionLogGate
{
    private const long WindowMilliseconds = 1000;
    private readonly Func<long> _clock;
    private int _busy;
    private long? _windowStart;
    private long _suppressed;

    /// <summary>使用单调毫秒时钟；为空时使用系统运行时长。</summary>
    internal RejectionLogGate(Func<long>? clock = null) => _clock = clock ?? (() => Environment.TickCount64);

    /// <summary>窗口首条返回真，并给出上一窗口的抑制数。</summary>
    internal bool TryRecord(out long suppressed)
    {
        var spin = new SpinWait();
        while (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) spin.SpinOnce();

        try
        {
            var now = _clock();
            if (_windowStart is long start && now - start < WindowMilliseconds)
            {
                _suppressed++;
                suppressed = 0;
                return false;
            }

            _windowStart = now;
            suppressed = _suppressed;
            _suppressed = 0;
            return true;
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }
}
