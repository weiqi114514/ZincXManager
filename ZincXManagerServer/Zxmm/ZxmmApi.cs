using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZincXManagerServer.Zxmm;  // ZXMS 侧:与 ZXMM 的专用长连接

/// <summary>
/// 与 ZXMM 的**专用长连接**(ZXMS 连 ZXMM 的 21200,一直保持,断了自动重连)。
///
/// <p>一条连接双向跑：</p>
/// <pre>
/// ZXMS → ZXMM   hello|令牌                        (模组配了 api.token 才有这一步)
/// ZXMM → ZXMS   evt|joined|玩家名|IP              (触发 <see cref="PlayerJoined"/>)
/// ZXMS → ZXMM   req|id|方法|参数…                 (调 <see cref="KickAsync"/> 等方法)
/// ZXMM → ZXMS   res|id|ok|结果 / res|id|err|原因   (方法返回)
/// ZXMS → ZXMM   joinok|玩家名                    (连接阶段放行回执)
/// </pre>
///
/// <para>ZXMM 那边只是执行器,所有流程/判断都在 ZXMS。
/// 30 秒一次 ping 探活:半开连接不探就永远发现不了(踢人会一直等 10 秒超时)。</para>
///
/// <para>兼容性:joinok 是后加的。旧 ZXMM 对首段不是 req 的行静默忽略;旧 ZXMS 不发 joinok。
/// 两端都要升级才有放行回执,旧组合下玩家仍等满 3 秒按 check.offline 处理。</para>
/// </summary>
public sealed class ZxmmApi : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly string _token;

    private readonly ConcurrentDictionary<long, TaskCompletionSource<(bool Ok, string Result)>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // 等下一轮重连时的唤醒信号:zxmm connect 插队用,不让人等满一个重连周期
    private readonly SemaphoreSlim _wake = new(0, 1);

    private TcpClient? _client;
    private StreamWriter? _writer;
    private CancellationTokenSource? _cts;
    private long _seq;

    // 重连策略:断开后等 config 里 zxmm.reconnect 指定的分钟数再试一次,一直循环;
    // 0 = 不自动重连(断开就停手,要连得执行 zxmm connect)。一次失败只发一次连接,不并发重试。
    private const int MinReconnectMinutes = 0;
    private const int MaxReconnectMinutes = 25565;
    private volatile int _reconnectMs;   // 0 = 不自动重连;生产上都是整分钟,测试里给毫秒
    private volatile bool _looping;   // 连接循环还在不在跑

    // 重复进服事件的去重窗口(模组侧重连重叠时同一条事件可能来两次)
    private string _lastJoinKey = "";
    private DateTime _lastJoinAt = DateTime.MinValue;

    /// <summary>ZXMM 推来"玩家进服"事件(玩家名, IP)。</summary>
    public event Action<string, string>? PlayerJoined;

    /// <summary>ZXMM 连上后主动报的身份(服务器编号, 服务器名称);模组没报过时是 0 和空串。</summary>
    public event Action<int, string>? ServerIdentified;

    /// <summary>ZXMM 报上来的服务器编号(0 = 还没报)。</summary>
    public int ServerId { get; private set; }

    /// <summary>ZXMM 报上来的服务器名称(空 = 它没填,界面上用编号兜底)。</summary>
    public string ServerName { get; private set; } = "";

    /// <summary>
    /// ZXMM 推来"玩家正在连接(configuration 阶段)"事件(玩家名, IP)。
    /// 这时还没有 ServerPlayer,踢人是断开登录连接,客户端会显示理由。
    /// </summary>
    public event Action<string, string>? PlayerJoining;

    /// <summary>
    /// ZXMM 推来的一行服务端控制台输出(桥接模式开了持续监听才有)。
    /// 只有内容,不带时间 —— 时间是收到的那一刻,用 ZXMM 那边的还不如用这边的。
    /// </summary>
    public event Action<string>? ConsoleOutput;

    /// <summary>专用通道当前有没有连上。</summary>
    public bool Connected => _client?.Connected == true;

    /// <summary>建一个指向某个 ZXMM 的连接。</summary>
    /// <param name="host">ZXMM 所在主机</param>
    /// <param name="port">ZXMM 的专用通道端口</param>
    /// <param name="token">共享令牌,空 = 不校验(模组那边也要留空)</param>
    /// <param name="reconnectMinutes">断开后等几分钟再试一次;0 = 不自动重连</param>
    public ZxmmApi(string host = "127.0.0.1", int port = 21200, string token = "", int reconnectMinutes = 1)
    {
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        _port = port <= 0 ? 21200 : port;
        _token = token?.Trim() ?? "";
        _reconnectMs = Math.Clamp(reconnectMinutes, MinReconnectMinutes, MaxReconnectMinutes) * 60000;
    }

    /// <summary>换重连间隔(配置模式里改 zxmm.reconnect 后推给已经在跑的通道)。</summary>
    /// <param name="minutes">断开后等几分钟再试一次;0 = 不自动重连</param>
    internal void SetReconnectMinutes(int minutes)
        => _reconnectMs = Math.Clamp(minutes, MinReconnectMinutes, MaxReconnectMinutes) * 60000;

    /// <summary>手动重连(控制台 zxmm connect):打断"等下一轮"的等待,立刻试一次。</summary>
    public void Reconnect()
    {
        if (_looping)
        {
            if (Connected)
            {
                Log("[ZXMM] 已手动触发重连:当前已连着,不用重连");
                return;   // 连着的时候不放信号,免得放过的那次让下一次断开少等一个周期
            }

            // 正在连或正在等下一轮:放一个信号把等待提前叫醒
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
                // 已经放着一个信号了,等的那一轮照样会提前醒
            }

            Log("[ZXMM] 已手动触发重连:连接循环还在跑,已叫醒下一轮");
            return;
        }

        // 循环已经退出了(不自动重连,或者从未 Start 过):换一个取消令牌重新拉起来。
        // 旧令牌必须取消,否则旧的探活循环还活着,会和新起的那条一起发 ping。
        try { _cts?.Cancel(); } catch { /* 已经取消了 */ }

        _cts = new CancellationTokenSource();
        _ = LoopAsync(_cts.Token);
        _ = HeartbeatAsync(_cts.Token);
    }

    /// <summary>断开后会不会自动重连(重连间隔为 0 时不会)。</summary>
    public bool AutoReconnect => _reconnectMs > 0;

    /// <summary>重连间隔的可读文本(0 = 空串)。生产上是整分钟,秒级只在测试里出现。</summary>
    public string ReconnectText
    {
        get
        {
            var ms = _reconnectMs;
            if (ms <= 0)
            {
                return "";
            }

            var seconds = ms / 1000;
            return seconds >= 60 && seconds % 60 == 0 ? $"{seconds / 60} 分钟" : $"{seconds} 秒";
        }
    }

    /// <summary>开始连(后台循环,断了按配置重连),顺带起 30 秒一次的探活。</summary>
    public void Start()
    {
        if (_looping)
        {
            return;   // 已经在跑了,别起第二条循环(会并发发 ping)
        }

        _cts ??= new CancellationTokenSource();
        _ = LoopAsync(_cts.Token);
        _ = HeartbeatAsync(_cts.Token);
    }

    /// <summary>连接 + 读循环。</summary>
    private async Task LoopAsync(CancellationToken ct)
    {
        _looping = true;
        try
        {
            await LoopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _looping = false;
        }
    }

    /// <summary>循环本体</summary>
    private async Task LoopCoreAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = new TcpClient();
                await client.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
                client.NoDelay = true;

                // 对端进程被强杀时,没有 keepalive 的 socket 会一直"看起来还连着"
                try { client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); }
                catch { /* 部分平台不支持,忽略 */ }

                _client = client;
                _writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };

                // 模组配了令牌就必须先自报身份,否则它会直接把连接关掉
                if (_token.Length > 0)
                {
                    await _writer.WriteLineAsync("hello|" + _token).ConfigureAwait(false);
                    await _writer.FlushAsync().ConfigureAwait(false);
                }

                Log($"[ZXMM] 专用通道已连上 {_host}:{_port}");

                using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
                string? line;
                while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) != null)
                {
                    HandleLine(line);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"[ZXMM] 专用通道断开({_host}:{_port}): {ex.Message}");
            }
            finally
            {
                _client?.Dispose();
                _client = null;
                _writer = null;

                // 断开时把等回执的请求全部放掉,别让它们各自等到 10 秒超时
                foreach (var (_, waiter) in _pending)
                {
                    waiter.TrySetResult((false, "专用通道已断开"));
                }
            }

            // 不自动重连:这一轮断开就停手,等 zxmm connect 手动拉起来
            if (_reconnectMs <= 0)
            {
                Log($"[ZXMM] 重连间隔为 0,不自动重连;要重连执行控制台命令:zxmm connect");
                break;
            }

            // 一轮只连一次:失败就等够间隔再进下一轮,不在这轮里反复连。
            // zxmm connect 会给 _wake 放一个信号,等待立刻结束 —— 手动重连不用等满一个周期。
            Log($"[ZXMM] 等 {ReconnectText}后重连 {_host}:{_port}");
            try
            {
                await _wake.WaitAsync(_reconnectMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>30 秒一次探活:没回 pong 就把连接扔掉,让读循环重连。</summary>
    private async Task HeartbeatAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_writer is null)
            {
                continue;
            }

            var (ok, result) = await CallAsync("ping", ct).ConfigureAwait(false);
            if (ok && result == "pong")
            {
                continue;
            }

            Log($"[ZXMM] 探活失败,主动断开准备重连: {result}");
            try { _client?.Dispose(); } catch { /* 已经断了 */ }
        }
    }

    /// <summary>处理一行:优先看是不是任务结果,不是就当事件。</summary>
    private void HandleLine(string line)
    {
        var parts = line.Split('|');   //拆分结果

        // 服务器身份 id|编号|名称(模组连上后主动报的第一行):记下来,不能当未知行丢掉
        if (parts.Length >= 2 && parts[0] == "id" && int.TryParse(parts[1].Trim(), out var ident) && ident > 0)
        {
            ServerId = ident;
            ServerName = parts.Length > 2 ? parts[2].Trim() : "";
            Log($"[ZXMM] 服务器身份: {ServerId} {ServerName}");
            try
            {
                ServerIdentified?.Invoke(ServerId, ServerName);
            }
            catch (Exception ex)
            {
                Log($"[ZXMM] 处理服务器身份异常: {ex.Message}");
            }

            return;
        }

        // 任务结果 res|id|ok|结果
        if (parts.Length >= 3 && parts[0] == "res" && long.TryParse(parts[1], out var id))
        {
            if (_pending.TryRemove(id, out var waiter))
            {
                // 结果里可能带竖线(控制台命令的输出),整段拼回来别只取第四段
                var result = parts.Length > 3 ? string.Join('|', parts.Skip(3)) : "";
                waiter.TrySetResult((parts[2] == "ok", result));
            }

            return;
        }

        // 事件 evt|joining|玩家|IP(玩家还在 configuration 阶段,这时踢客户端会显示理由)
        if (parts.Length >= 4 && parts[0] == "evt" && parts[1] == "joining")
        {
            var joiningName = parts[2];
            var joiningIp = parts[3];   //玩家IP

            Log($"[ZXMM] 收到连接中事件: {joiningName} ({joiningIp})");
            try
            {
                PlayerJoining?.Invoke(joiningName, joiningIp);
            }
            catch (Exception ex)
            {
                Log($"[ZXMM] 处理连接中事件异常: {ex.Message}");
            }

            return;
        }

        // 事件 evt|console|一行输出(桥接模式开着持续监听时模组每行推一条)
        if (parts.Length >= 3 && parts[0] == "evt" && parts[1] == "console")
        {
            // 用 rest 拼回去:MC 日志行里本来就可能有竖线(比如 | 分隔的表格)
            var text = string.Join('|', parts.Skip(2));
            Log($"[ZXMM] 持续输出一行 → {text}");
            try
            {
                ConsoleOutput?.Invoke(text);
            }
            catch (Exception ex)
            {
                Log($"[ZXMM] 处理控制台输出异常: {ex.Message}");
            }

            return;
        }

        // 事件 evt|joined|玩家|IP
        if (parts.Length >= 4 && parts[0] == "evt" && parts[1] == "joined")
        {
            var name = parts[2];
            var ip = parts[3];   //玩家IP

            // 重连重叠期同一条事件可能收到两遍,2 秒内同样的名 + IP 只算一次
            var key = name + "|" + ip;
            var now = DateTime.UtcNow;
            if (key == _lastJoinKey && (now - _lastJoinAt).TotalSeconds < 2)
            {
                Log($"[ZXMM] 重复的进服事件已忽略: {key}");
                return;
            }

            _lastJoinKey = key;
            _lastJoinAt = now;

            Log($"[ZXMM] 收到进服事件: {name} ({ip})");
            try
            {
                PlayerJoined?.Invoke(name, ip);
            }
            catch (Exception ex)
            {
                Log($"[ZXMM] 处理进服事件异常: {ex.Message}");
            }
        }
    }

    /// <summary>踢出玩家。返回"ZXMM 到底做了什么":Ok=false 表示没真的踢掉(人不在线/没连上)。</summary>
    public async Task<(bool Ok, string Result)> KickAsync(string player, string reason, CancellationToken ct = default)
        => await CallAsync("kick", ct, player, reason).ConfigureAwait(false);

    /// <summary>
    /// 连接阶段放行回执:告诉 ZXMM 这个玩家可以继续进服(joinok|玩家名)。
    /// 不带请求 id、不等回执;发送失败只记日志返回 false,不抛。
    /// </summary>
    /// <param name="player">玩家名;空名不发。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>写出去了返回 true;通道没连上、名字为空或写入失败返回 false。</returns>
    public async Task<bool> NotifyJoiningAllowedAsync(string player, CancellationToken ct = default)
    {
        var writer = _writer;
        if (writer is null)
        {
            return false;
        }

        var name = (player ?? "").Trim().Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ');
        if (name.Length == 0)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(("joinok|" + name).AsMemory(), timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            return true;
        }
        catch (Exception ex)
        {
            Log($"[ZXMM] 发送放行回执失败({name}): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 玩家主背包 36 格(0-8 快捷栏、9-35 背包)的快照,Result 是 JSON。
    /// Ok=false 表示没读到(玩家不在线 / 参数为空 / 没连上),原因在 Result。
    /// </summary>
    /// <param name="playerName">游戏内玩家名</param>
    public async Task<(bool Ok, string Result)> InventoryAsync(string playerName, CancellationToken ct = default)
        => await CallAsync("inv", ct, playerName).ConfigureAwait(false);

    /// <summary>
    /// 给玩家物品,Result 是 JSON(实际给了多少、进了哪些格子)。
    /// 数量超过单格堆叠上限会自动拆到多格;背包塞满时装备类会试装备栏。
    /// Ok=false 表示没给出去(玩家不在线 / 物品 ID 不存在 / 背包满了),原因在 Result。
    /// </summary>
    /// <param name="playerName">游戏内玩家名</param>
    /// <param name="itemId">物品 ID,如 minecraft:stone</param>
    /// <param name="count">数量,必须是正整数</param>
    /// <param name="slot">指定背包格子 0-35;null = 由 ZXMM 自己找位置</param>
    public async Task<(bool Ok, string Result)> GiveAsync(
        string playerName, string itemId, int count, int? slot = null, CancellationToken ct = default)
    {
        string countText = count.ToString();
        return slot is int at
            ? await CallAsync("give", ct, playerName, itemId, countText, at.ToString()).ConfigureAwait(false)
            : await CallAsync("give", ct, playerName, itemId, countText).ConfigureAwait(false);
    }

    /// <summary>
    /// 从玩家主背包拿走物品,Result 是 JSON(实际拿走多少、从哪些格子拿的)。
    /// 数量不够就整笔失败,不做部分移除。Ok=false 时原因在 Result。
    /// </summary>
    /// <param name="playerName">游戏内玩家名</param>
    /// <param name="itemId">物品 ID,如 minecraft:stone</param>
    /// <param name="count">数量,必须是正整数</param>
    /// <param name="slot">只处理这个背包格子 0-35;null = 全背包找</param>
    public async Task<(bool Ok, string Result)> TakeAsync(
        string playerName, string itemId, int count, int? slot = null, CancellationToken ct = default)
    {
        string countText = count.ToString();
        return slot is int at
            ? await CallAsync("take", ct, playerName, itemId, countText, at.ToString()).ConfigureAwait(false)
            : await CallAsync("take", ct, playerName, itemId, countText).ConfigureAwait(false);
    }

    /// <summary>在线玩家名列表。</summary>
    public async Task<string[]> ListPlayersAsync(CancellationToken ct = default)
    {
        var (ok, result) = await CallAsync("list", ct).ConfigureAwait(false);
        return ok && result.Length > 0
            ? result.Split(',', StringSplitOptions.RemoveEmptyEntries)
            : Array.Empty<string>();
    }

    /// <summary>玩家信息：名|维度|X|Y|Z；不在线返回 null。</summary>
    public async Task<string?> InfoAsync(string player, CancellationToken ct = default)
    {
        var (ok, result) = await CallAsync("info", ct, player).ConfigureAwait(false);
        return ok && result.Length > 0 ? result : null;
    }

    /// <summary>玩家在不在线。</summary>
    public async Task<bool> OnlineAsync(string player, CancellationToken ct = default)
    {
        var (ok, result) = await CallAsync("online", ct, player).ConfigureAwait(false);
        return ok && result == "1";
    }

    /// <summary>全服广播。</summary>
    public async Task<bool> SayAsync(string text, CancellationToken ct = default)
        => (await CallAsync("say", ct, text).ConfigureAwait(false)).Ok;

    /// <summary>探活。</summary>
    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        var (ok, result) = await CallAsync("ping", ct).ConfigureAwait(false);
        return ok && result == "pong";
    }

    /// <summary>桥接模式:让 MC 服执行一条命令,返回它的输出。Ok=false 表示没真的执行(主线程忙等)。</summary>
    public async Task<(bool Ok, string Result)> ConsoleAsync(string command, CancellationToken ct = default)
        => await CallAsync("console", ct, command).ConfigureAwait(false);

    /// <summary>桥接模式:开关"持续把服务端控制台输出推过来"。</summary>
    public async Task<bool> ConsoleTapAsync(bool on, CancellationToken ct = default)
        => (await CallAsync("console.tap", ct, on ? "1" : "0").ConfigureAwait(false)).Ok;

    /// <summary>让 ZXMM 改它本机的一个配置文件键值,返回改之前的值(原来没有就是空串)。</summary>
    public async Task<(bool Ok, string Result)> ConfigSetAsync(string file, string key, string value, CancellationToken ct = default)
        => await CallAsync("config", ct, file, key, value).ConfigureAwait(false);

    /// <summary>在长连接上发一条任务并等结果。</summary>
    private async Task<(bool Ok, string Result)> CallAsync(string method, CancellationToken ct, params string[] args)
    {
        var writer = _writer;
        if (writer is null)
        {
            return (false, "专用通道没连上");
        }

        var id = Interlocked.Increment(ref _seq);
        var waiter = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;

        var line = new StringBuilder().Append("req|").Append(id).Append('|').Append(method);
        foreach (var arg in args)
        {
            line.Append('|').Append((arg ?? "").Replace('|', '/').Replace('\r', ' ').Replace('\n', ' '));
        }

        try
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(line.ToString()).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            return await waiter.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>打日志(进 ZXMS 的日志文件)。</summary>
    private static void Log(string text)
        => ZincXManagerShared.Logging.Logger.Log(ZincXManagerShared.Logging.LogLevel.Info, text);

    /// <summary>关掉连接。</summary>
    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _client?.Dispose();

        foreach (var (_, waiter) in _pending)
        {
            waiter.TrySetResult((false, "连接已关闭"));
        }

        _pending.Clear();
        await Task.CompletedTask;
    }
}
