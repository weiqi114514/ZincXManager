using System;  // 基础类型 / 常用静态方法
using System.Collections.ObjectModel;  // 可观察集合(界面绑定用)
using System.Net;  // IP 地址与网络端点
using System.Text;  // 文本编码与 StringBuilder
using System.Threading.Tasks;  // async / await 异步
using Avalonia.Media;  // 画刷 / 颜色 / 几何
using Avalonia.Threading;  // UI 线程调度
using CommunityToolkit.Mvvm.ComponentModel;  // MVVM 可观察对象
using ZincXManagerClient.Logging;  // 客户端自身
using ZincXManagerClient.Models;  // 客户端自身
using ZincXManagerClient.Chat;  // ChatBridge:聊天后端的门牌(510)
using ZincXManagerClient.Modules;  // 模块开关:202 里的 modules= 在连接页就要解析
using ZincXManagerShared.Account;  // 共享库
using ZincXManagerShared.Logging;  // 共享库
using ZincXManagerShared.Network;  // 共享库
using ZincXManagerShared.Verify;  // 共享库

// 与 BCL 的 TcpClient 同名,起个别名
using TcpClient = ZincXManagerShared.Network.TcpClient;

using ZincXManagerShared.Security;  // 共享库

namespace ZincXManagerClient.ViewModels;

/// <summary>
/// 连接界面的视图模型:选连接模式 → 连接 → 收服务端身份包校验 → 实时日志。
///
/// <para><b>协议(与 ZXMS / ZXMOS 约定):</b></para>
/// <code>
/// 2000 = ServerIdent  服务端 → 对方:我是谁(负载就是 "ZXMS" 或 "ZXMOS")
/// 3000 = Conline      ZXMC  → 服务端:客户端上线
/// 3001 = CBack        服务端 → ZXMC:收到
/// </code>
///
/// <para><b>校验方式(连上之后校验,不是连之前拦):</b>连上后服务端会主动发 2000 报身份,
/// 客户端拿它跟当前模式比 —— OS/SAOS 必须是 ZXMS,OOS 必须是 ZXMOS;
/// 对不上就立刻断开并标红,对得上才继续(等 3001 完成握手)。</para>
/// </summary>
public partial class ConnectViewModel : ViewModelBase, IDisposable
{
    // 协议常量统一放在共享库 Protocol 里(三端共用一份),这里只是别名,阅读方便
    public const ushort ServerIdent = Protocol.ServerIdent;
    public const ushort Conline = Protocol.Conline;
    public const ushort CBack = Protocol.CBack;

    // ---------- 客户端自己的 config.ini 键名(与两个服务端同一套命名) ----------
    private const string KeyMode = "mode";      // 连接方式(设置页里选)
    private const string KeyCzip = "czip";      // 子服务端(ZXMS)地址
    private const string KeyCzport = "czport";  // 子服务端端口
    private const string KeyOzip = "ozip";      // 官方服务端(ZXMOS)地址
    private const string KeyOzport = "ozport";  // 官方服务端端口

    // 从 config.ini 读到的两组目标(切模式时自动填进输入框,仍可手动改)
    private readonly string _czip;
    private readonly string _czport;
    /// <summary>上一次成功连上的目标(用来判断重复点连接)。</summary>
    public string ConnectedHost { get; private set; } = string.Empty;

    public string ConnectedPort { get; private set; } = string.Empty;

    public string ConnectedMode { get; private set; } = string.Empty;

    /// <summary>底层连接还活着没(心跳用),直接问 TCP 层</summary>
    public bool LinkAlive => _client?.IsConnected == true;

    /// <summary>已经连着且地址/端口/模式都没变,再点连接就是重复</summary>
    public bool IsConnectedToSameTarget =>
        IsConnected
        && ConnectedHost == Host.Trim()
        && ConnectedPort == Port.Trim()
        && ConnectedMode == Mode;

    /// <summary>当前官方服务端地址(读 config 的 ozip/ozport),连接窗口里只读显示。</summary>
    public string OfficialAddress => $"{ClientConfig.Get(KeyOzip, OfficialServer.Host)}:{ClientConfig.Get(KeyOzport, OfficialServer.PortText)}";

    /// <summary>改完官方服务端地址后刷新:OOS 模式下顺便把连接目标换成新地址。</summary>
    public void ReloadOfficialTarget()
    {
        OnPropertyChanged(nameof(OfficialAddress));

        if (IsOos)
        {
            Host = ClientConfig.Get(KeyOzip, OfficialServer.Host);
            Port = ClientConfig.Get(KeyOzport, OfficialServer.PortText);
        }
    }

    // 官方服地址(构造时从 config 读)。
    private readonly string _ozip;
    // 官方服端口(构造时从 config 读)。
    private readonly string _ozport;

    // 日志输出的界面接收器。
    private readonly UiLogSink _sink;
    // 当前 TCP 连接;没连就是 null。
    private TcpClient? _client;

    /// <summary>等 3081(加密协商回包)用。</summary>
    private TaskCompletionSource<byte[]>? _sessionWait;

    /// <summary>身份校验没通过(已断开),用来忽略后续到达的 301。</summary>
    private bool _rejected;

    /// <summary>每收到一个包都触发一次(登录 / 头像这类业务自己挑类型处理)。</summary>
    public event Action<Packet>? PacketReceived;

    /// <summary>收到账号类回复(6001 / 6003)时触发:参数是(消息类型, 负载文本)。</summary>
    public event Action<ushort, string>? AccountReply;

    /// <summary>收到服务端名称(2001)时触发 —— 名称由服务端提供,客户端不用自己填。</summary>
    public event Action<string>? ServerNameReceived;

    /// <summary>需要弹窗提示的错误(标题, 内容):连不上、模式不匹配。</summary>
    public event Action<string, string>? ErrorRaised;

    /// <summary>服务端要求更新客户端时触发(6034 或被 6001/6003 拒登录):参数是服务端给的原因。</summary>
    public event Action<string>? UpdateRequiredRaised;   // 服务端要求更新

    /// <summary>多服数据分离:收到服务器列表(6071,负载每行 <c>ID|名称|端口</c>)。</summary>
    public event Action<string>? ServerListReceived;

    /// <summary>多服数据分离:收到切服结果(6073,<c>ok|ID</c> 或 <c>err|原因</c>)。</summary>
    public event Action<string>? ServerSwitchAck;

    /// <summary>
    /// 服务端已经明确要本端更新:收到以后就别再自动重连了 —— 版本没变,重连再多次也一样被拒。
    /// </summary>
    public bool UpdateRequired { get; private set; }

    /// <summary>启动自检期间置 true:错误由 App 自己按模式弹「连接 ZXMS/ZXMOS 失败」,界面别再弹一次。</summary>
    public bool SuppressErrorDialog { get; set; }

    /// <summary>服务端自报的名称(连接后才有)。</summary>
    [ObservableProperty]
    public partial string ServerName { get; set; } = "";

    /// <summary>连接模式:OS(仅子服务端)/ OOS(仅官方服务端)/ SAOS(两者)。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOs), nameof(IsOos), nameof(IsSaos))]
    public partial string Mode { get; set; } = "SAOS";

    /// <summary>服务端地址(可手动改,连接后由服务端身份包校验)。</summary>
    [ObservableProperty]
    public partial string Host { get; set; } = "127.0.0.1";

    /// <summary>服务端端口(可手动改)。</summary>
    [ObservableProperty]
    public partial string Port { get; set; } = "21000";

    /// <summary>状态文字。</summary>
    [ObservableProperty]
    public partial string State { get; set; } = "未连接";

    /// <summary>状态点颜色。</summary>
    [ObservableProperty]
    public partial IBrush StatusBrush { get; set; } = new SolidColorBrush(Color.Parse("#7C99A6"));

    /// <summary>是否正在连接。</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>是否已连上(身份校验通过 + 收到 3001)。</summary>
    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    /// <summary>实时日志(界面直接绑定;最多保留最近 500 条)。</summary>
    public ObservableCollection<LogEntry> Logs { get; } = new();

    public bool IsOs => Mode == "OS";
    public bool IsOos => Mode == "OOS";
    public bool IsSaos => Mode == "SAOS";

    /// <summary>这个模式要求对方是什么端。</summary>
    private string ExpectRole => Mode == "OOS" ? "ZXMOS" : "ZXMS";

    /// <summary>连接页的视图模型:目标地址、模式、连接状态都在这里。</summary>
    public ConnectViewModel()
    {
        // 把共享库日志接到界面:网络/文件/命令的日志都会实时显示
        _sink = new UiLogSink(AppendLog);
        Logger.AddSink(_sink);

        Logger.Log(LogLevel.Info, "[ZXMC] 客户端启动");

        // 读客户端配置(与设置页共用 ClientConfig,缺键自动补缺省值)
        _czip = ClientConfig.Get(KeyCzip, "127.0.0.1");
        _czport = ClientConfig.Get(KeyCzport, "21000");
        _ozip = ClientConfig.Get(KeyOzip, OfficialServer.Host);
        _ozport = ClientConfig.Get(KeyOzport, OfficialServer.PortText);

        // 连接方式沿用设置页里选的(缺省 SAOS),并按它填好地址端口
        Mode = ClientConfig.Get(KeyMode, "SAOS");
        ApplyModeTarget();
    }

    /// <summary>按当前模式把目标地址重填成配置里的值。 点模式按钮时调用 —— 重复点同一个模式也重新填一次,避免"模式没变、端口还是上一个"的坑。</summary>
    public void ApplyModeTarget()
    {
        if (Mode == "OOS")
        {
            Host = _ozip;
            Port = _ozport;
            Logger.Log(LogLevel.Info, $"[ZXMC] 模式 OOS(要求官方服务端 ZXMOS)→ 目标 {Host}:{Port}");
        }
        else if (Mode == "OS")
        {
            Host = _czip;
            Port = _czport;
            Logger.Log(LogLevel.Info, $"[ZXMC] 模式 OS(要求子服务端 ZXMS)→ 目标 {Host}:{Port}");
        }
        else
        {
            Host = _czip;
            Port = _czport;
            Logger.Log(LogLevel.Info, $"[ZXMC] 模式 SAOS → 先连子服务端 {Host}:{Port},由 ZXMS 转发官方服务端");
        }

        // 连接方式与设置页共用同一个配置项(设置里选的"ZXMC模式"就是这里选的)
        ClientConfig.Set(KeyMode, Mode);
    }

    /// <summary>切换模式时按模式填一次目标地址(仍可手动改)。</summary>
    partial void OnModeChanged(string value) => ApplyModeTarget();

    /// <summary>追加一行日志(由 <see cref="UiLogSink"/> 在 UI 线程调用)。</summary>
    public void AppendLog(LogLevel level, string message)
    {
        Logs.Add(new LogEntry(DateTime.Now, level.GetName(), message));
        while (Logs.Count > 500)
        {
            Logs.RemoveAt(0);
        }
    }

    /// <summary>连接:建连接 → 双方互发身份/上线包 → 收到服务端身份包后按模式校验。 校验放在连上之后做,不匹配就立刻断开。</summary>
    public async Task ConnectAsync()
    {
        if (IsBusy) return;

        var host = Host.Trim();
        var portText = Port.Trim();

        if (!HostText.IsHost(host))
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 地址不合法(要 IP 或域名):" + host);
            return;
        }

        if (!ushort.TryParse(portText, out var port) || port == 0)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 端口不合法:" + portText);
            return;
        }

        _rejected = false;
        UpdateRequired = false;   //新的一次连接:上次被要求更新的标记清掉(用户可能已经换了新版)
        IsBusy = true;
        SetState("连接中…", "#F0A020");

        // 重复点「连接」时先把旧连接关掉,否则服务端会挂着一堆僵尸连接
        if (_client is { } stale)
        {
            _client = null;
            try
            {
                await stale.CloseAsync();
                Logger.Log(LogLevel.Info, "[ZXMC] 开始新连接前,已关闭上一条连接");
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Warning, "[ZXMC] 关闭旧连接失败: " + ex.Message);
            }
        }
        IsConnected = false;
        Logger.Log(LogLevel.Info, $"[ZXMC] 模式 {Mode}(要求 {ExpectRole}),连接 {host}:{port}");
        AddLogOnly($"本轮要求对方身份:{ExpectRole}");

        // 主机名直接传进去:是域名就连的时候做 DNS(官方端对外就是域名)
        var client = new TcpClient(host, port);

        client.AddHandler(packet =>
        {
            // 回调在网络线程,切回 UI 线程再改界面
            Dispatcher.UIThread.Post(() =>
            {
                PacketReceived?.Invoke(packet);

                var text = Encoding.UTF8.GetString(packet.Data);   //包内容

                switch (packet.Type)
                {
                    // 多服数据分离:服务器清单(6071),每行 "ID|名称|端口"
                    case Protocol.ServerList:
                        ServerListReceived?.Invoke(text);
                        break;

                    // 多服数据分离:切服回执(6073),"ok|ID" 或 "err|原因"
                    case Protocol.ServerSwitchAck:
                        ServerSwitchAck?.Invoke(text.Trim());
                        break;

                    // 会话加密协商:服务端公钥(3081)
                    case Protocol.SessionHelloAck:
                        _sessionWait?.TrySetResult(packet.Data);
                        break;

                    // 服务端自报身份 → 按模式校验
                    case ServerIdent:
                        Logger.Log(LogLevel.Info, $"[ZXMC] 收到服务端身份包:{text}");
                        CheckServerIdent(client, text.Trim(), host, port);
                        break;

                    // 服务端配置(2002):这里的 modules= 是功能开关名单,必须在连接页就解析 ——
                    // 首次连接时主界面还没建好,主界面那边的处理收不到这一包。
                    case Protocol.ServerConfig:
                        ModuleState.Configure(text);
                        break;

                    // 服务端名称(2001):名称由服务端给 —— 存进 config,设置页显示的就是它
                    case Protocol.ServerName:
                        ServerName = text.Trim().Replace('\r', ' ').Replace('\n', ' ');
                        if (ServerName.Length > 32) ServerName = ServerName[..32];
                        ClientConfig.Set(Mode == "OOS" ? "ozname" : "czname", ServerName);
                        Logger.Log(LogLevel.Info, $"[ZXMC] 服务端名称:{ServerName}");
                        ServerNameReceived?.Invoke(ServerName);
                        break;

                    // 账号类回复:交给登录 / 注册那边处理
                    case Protocol.AccountLoginAck:
                    case Protocol.AccountRegisterAck:
                        AccountReply?.Invoke(packet.Type, text);

                        // 服务端要求更新(强更开着且本端太旧):置位后再通知界面,界面据此停掉自动重连
                        if (IsUpdateRequired(text))
                        {
                            UpdateRequired = true;
                            UpdateRequiredRaised?.Invoke(text.Trim());
                        }

                        // 登录 / 注册成功就把本机局域网地址报上去(6032):经 frp 隧道连进来时,
                        // 服务端看到的连接地址是隧道对端,拿它当玩家 IP 给玩家看不合适
                        if (text.StartsWith("ok|", StringComparison.Ordinal))
                        {
                            _ = ReportLocalIpAsync("登录成功");
                        }

                        break;

                    // 服务端要本机局域网地址(6033):玩家进服时服务端没有或已过期,这里补报一次
                    case Protocol.ClientIpAsk:
                        _ = ReportLocalIpAsync("服务端索要");
                        break;

                    // 服务端要求更新并已断开(6034):先说明原因,再让上层别再重连
                    case Protocol.ClientTooOld:
                        Logger.Log(LogLevel.Warning, $"[ZXMC] 服务端要求更新客户端:{text.Trim()}");
                        UpdateRequired = true;
                        UpdateRequiredRaised?.Invoke(text.Trim());
                        break;

                    // 官方验证第二层:对方的证明(5021)
                    case Protocol.OfficialProof:
                        _officialWait?.TrySetResult(text);
                        break;

                    // 服务端确认上线(校验通过才算连上)
                    case CBack:
                        Logger.Log(LogLevel.Info, $"[ZXMC] 收到上线确认:{text}");
                        if (!_rejected)
                        {
                            ConnectedHost = host;
                            ConnectedPort = port.ToString();
                            ConnectedMode = Mode;
                            IsConnected = true;
                            SetState($"已连接 {ExpectRole} {host}:{port}", "#22A05A");

                            // 连上了才写回配置:地址填错、模式不匹配的连接不该覆盖已经存好的那组
                            SaveTarget(host, port);
                        }
                        break;

                    // 聊天后端的门牌与令牌(510):这里就接住,主窗还没建好也不会漏
                    case Protocol.ChatHello:
                        ChatBridge.Configure(text);
                        break;

                    default:
                        Logger.Log(LogLevel.Info, $"[ZXMC] 收到 type={packet.Type} len={packet.Data.Length}: {text}");
                        break;
                }
            });
            return Task.CompletedTask;
        });

        try
        {
            await client.ConnectAsync();
            _client = client;

            // 连接建立后先协商会话密钥(后面所有报文都加密;拿不到 3081 说明是旧版服务端)
            try
            {
                var handshake = new SessionHandshake();          // 本次握手的密钥对
                _sessionWait = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                await client.SendAsync(Protocol.SessionHello, handshake.PublicKey);

                var done = await Task.WhenAny(_sessionWait.Task, Task.Delay(5000));   // 等 3081,最多 5 秒
                if (done == _sessionWait.Task)
                {
                    client.Crypto = handshake.Complete(_sessionWait.Task.Result, isServer: false);
                    Logger.Log(LogLevel.Info, "[ZXMC] 已建立加密会话(ECDH P-256 + AES-256-GCM)");
                }
                else
                {
                    Logger.Log(LogLevel.Warning, "[ZXMC] 服务端未响应加密协商,可能是旧版 ZXMS —— 登录凭据将以明文哈希传输");
                }
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Warning, "[ZXMC] 加密协商失败: " + ex.Message);
            }

            // 报上自己是谁 + 连接模式(服务端登记表要记模式),例如 "ZXMC:SAOS"
            await client.WriteAsync(new Packet(1, Conline, Encoding.UTF8.GetBytes($"ZXMC:{Mode}")));
            ClientLog.Online("ZXMC", Mode, $"{host}:{port}");
            Logger.Log(LogLevel.Info, $"[ZXMC] TCP 已连接,已发送上线包(3000,模式 {Mode}),等待服务端身份包(2000)校验");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[ZXMC] 连接失败: " + ex.Message);
            SetState("连接失败", "#D64545");
            ErrorRaised?.Invoke("无法连接到数据源", $"{host}:{port}\n{ex.Message}");
            await client.CloseAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 把这次真正连上的地址写回 config.ini,下次启动直接用。
    /// 按当前模式决定写哪一组:OOS 写 ozip/ozport,OS 与 SAOS 连的都是子服务端,写 czip/czport。
    /// </summary>
    private void SaveTarget(string host, ushort port)
    {
        var text = port.ToString();
        if (Mode == "OOS")
        {
            ClientConfig.Set(KeyOzip, host);
            ClientConfig.Set(KeyOzport, text);
        }
        else
        {
            ClientConfig.Set(KeyCzip, host);
            ClientConfig.Set(KeyCzport, text);
        }

        Logger.Log(LogLevel.Info, $"[ZXMC] 连接目标已保存到 config.ini:{host}:{text}(模式 {Mode})");
    }

    /// <summary>身份校验:服务端自报的端类型必须与模式要求一致,否则立刻断开。</summary>
    private void CheckServerIdent(TcpClient client, string role, string host, ushort port)
    {
        if (role == ExpectRole)
        {
            _serverRole = role;
            Logger.Log(LogLevel.Info, $"[ZXMC] 身份校验通过:{role} 符合模式 {Mode}");
            SetState($"已连上 {role} {host}:{port},等待确认", "#F0A020");
            return;
        }

        _rejected = true;
        IsConnected = false;
        Logger.Log(LogLevel.Error,
            $"[ZXMC] 身份校验不通过:模式 {Mode} 要求 {ExpectRole},但 {host}:{port} 自报是 {role} —— 已断开");
        SetState("模式与目标不匹配,已断开", "#D64545");
        ErrorRaised?.Invoke("连接被拒绝", $"模式 {Mode} 要求 {ExpectRole},但 {host}:{port} 自报是 {role}。");

        // 用闭包里的 client(连接可能还没赋给字段),直接断开
        _ = client.CloseAsync();
        _client = null;
    }

    /// <summary>等握手完成(最多等 ms 毫秒);被身份校验拒绝时直接返回 false。</summary>
    public async Task<bool> WaitConnectedAsync(int ms = 2500)
    {
        for (var i = 0; i < ms / 50; i++)
        {
            if (IsConnected)
            {
                return true;
            }

            if (_rejected)
            {
                return false;
            }

            await Task.Delay(50);
        }

        return IsConnected;
    }

    /// <summary>往当前连接发一个字节负载的包(头像这类二进制业务用);没连上就返回 false。</summary>
    public async Task<bool> SendAsync(ushort type, byte[] data, ulong id = 0)
    {
        if (_client is null)
        {
            return false;
        }

        if (!ModuleState.SendAllowed(type))
        {
            return false;   // 半加载的模块:客户端不许发,该功能在这边完全不存在
        }

        await _client.SendAsync(type, data, id);
        return true;
    }

    /// <summary>往当前连接发一个包(登录 / 注册这类业务用);没连上就返回 false。</summary>
    public async Task<bool> SendAsync(ushort type, string text, ulong id = 0)
    {
        if (_client is null)
        {
            return false;
        }

        if (!ModuleState.SendAllowed(type))
        {
            return false;   // 半加载的模块:客户端不许发,该功能在这边完全不存在
        }

        await _client.SendAsync(type, text, id);
        return true;
    }

    /// <summary>服务端这条回执是不是「版本太旧,先更新」(6001 / 6003 的 err 负载以固定开头词起头)。</summary>
    private static bool IsUpdateRequired(string text)
        => text.TrimStart().StartsWith("err|" + Protocol.UpdateRequiredMarker, StringComparison.Ordinal);

    /// <summary>
    /// 断线重连后自动重登:用登录时缓存的密文 + 新的挑战-响应再发一次 600。
    /// 没缓存(没登录过)或没连上就返回 false;回执 err 只记日志,不弹窗。
    /// </summary>
    public async Task<bool> ReloginAsync()
    {
        var user = ClientSession.User;   //账号名
        var hash = ClientSession.LoginHash;   //登录时缓存的密码密文

        if (user.Length == 0 || hash.Length == 0 || !LinkAlive)
        {
            return false;
        }

        var loginLevel = ClientSession.LoginLevel;
        var loginSide = ClientSession.LoginSide;
        var mode = Mode;
        var nonce = ZincXManagerShared.Account.LoginProof.NewNonce();   //本次挑战
        var proof = ZincXManagerShared.Account.LoginProof.Compute(hash, nonce);   //挑战响应
        var version = ZincXManagerClient.Services.UpdateService.CurrentVersion;   //本端版本号(强制更新要它)
        string BuildLegacyPayload() => $"{user}|{hash}|{loginLevel}|{loginSide}|" +
                      $"{MachineCode.ValueForLogin}||{nonce}|{proof}|{version}|0";
        // 重登沿用连接模式:直连 ZXMOS 保持旧格式,经本地 ZXMS 才附加设备身份信封。
        // 机器码读取会卡住调用线程(含 macOS 子进程),整段拼装放到后台线程;OOS 只跳信封。
        var payload = await Task.Run(async () =>
        {
            var legacyPayload = BuildLegacyPayload();
            return mode == "OOS" ? legacyPayload : await DeviceIdentity.AppendToPayloadAsync(legacyPayload);
        });

        var wait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);   //等 6001
        void OnReply(ushort type, string text)
        {
            if (type == Protocol.AccountLoginAck)
            {
                wait.TrySetResult(text);
            }
        }

        AccountReply += OnReply;
        try
        {
            if (!await SendAsync(Protocol.AccountLogin, payload))
            {
                return false;
            }

            var done = await Task.WhenAny(wait.Task, Task.Delay(5000));
            if (done != wait.Task)
            {
                Logger.Log(LogLevel.Warning, "[ZXMC] 重连后自动重登超时");
                return false;
            }

            var reply = wait.Task.Result;   //6001 回执
            if (!reply.StartsWith("ok|"))
            {
                Logger.Log(LogLevel.Warning, "[ZXMC] 重连后自动重登被拒:" + reply);
                return false;
            }

            Logger.Log(LogLevel.Info, $"[ZXMC] 重连后已自动重新登录:{user}({ClientSession.LoginLevel})");
            return true;
        }
        finally
        {
            AccountReply -= OnReply;
        }
    }

    /// <summary>
    /// 向服务端要一次历史消息补发(5005):服务端会把保留期内还没收到的消息逐条(5004)回过来,
    /// 最后回一条 506 收尾。登录成功后调用;补发的包和实时消息走同一个 <see cref="PacketReceived"/> 事件。
    /// 没连上就什么都不发。
    /// </summary>
    public async Task RequestHistoryAsync()
    {
        if (_client is null || !IsConnected)
        {
            Logger.Log(LogLevel.Info, "[ZXMC] 还没有连上服务端,这次不请求历史消息");
            return;
        }

        Logger.Log(LogLevel.Info, "[ZXMC] 向服务端要一次历史消息(5005)");

        try
        {
            await _client.SendAsync(Protocol.MessageHistoryReq, "client");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 请求历史消息失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 向服务端报一次本机局域网地址(6032)。登录成功时主动报,收到 6033 索要时补报。
    ///
    /// <para>取不到地址就只记 Warn、不发空包 —— 服务端那边「没有值」本身就是一种有效状态,
    /// 发个空串只会让日志里多一条看不懂的记录。</para>
    /// <para>只有连的是 ZXMS 才报:这条协议是子服务端要的,直连官方(ZXMOS)时报过去只会让它记一条「未处理的包」。</para>
    /// </summary>
    /// <param name="reason">为什么要报(写进日志,方便对着服务端日志排查)。</param>
    private async Task ReportLocalIpAsync(string reason)
    {
        if (_client is null || _serverRole != "ZXMS")
        {
            return;
        }

        var ip = LocalIPv4.Value;
        if (ip.Length == 0)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 取不到本机局域网 IPv4,这次不向服务端上报(上报只是展示用)");
            return;
        }

        try
        {
            await _client.SendAsync(Protocol.ClientIpReport, ip);
            Logger.Log(LogLevel.Info, $"[ZXMC] 已上报本机局域网地址 {ip}({reason})");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 上报本机局域网地址失败: " + ex.Message);
        }
    }

    // ---------- 官方验证第二层(5020 / 5021) ----------

    /// <summary>对方自报的端类型(2000 包里来的):只有官方服务端才需要出示官方证明。</summary>
    private string _serverRole = "";

    /// <summary>对方自报的端类型:ZXMOS(官方)/ ZXMS(子服)。</summary>
    public string ServerRole => _serverRole;

    /// <summary>等对方证明的等待者。</summary>
    private TaskCompletionSource<string>? _officialWait;

    /// <summary>官方验证的结果(界面拿它提示):ok + 一句话。</summary>
    public event Action<bool, string>? OfficialChecked;

    /// <summary>
    /// 官方验证第二层:对方是官方服务端(ZXMOS)时,登录成功后要一张官方证明并校验。
    /// 子服务端不等同于官方服(子服是自己部署的),所以直连子服时不验。
    /// 官方构建的客户端默认**不连**非官方服务端(要连得在 config.ini 里写 <c>allowunverified=1</c>)。
    /// </summary>
    public async Task VerifyOfficialAsync()
    {
        if (_client is null || !IsConnected || _serverRole != "ZXMOS")
        {
            return;
        }

        var nonce = OfficialHandshake.NewNonce();
        var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _officialWait = waiter;

        try
        {
            await _client.WriteAsync(new Packet(0, Protocol.OfficialChallenge, Encoding.UTF8.GetBytes(nonce)));
            Logger.Log(LogLevel.Info, $"[ZXMC] 已向官方服务端要官方证明(nonce {nonce[..8]}…)");
        }
        catch (Exception ex)
        {
            _officialWait = null;
            OfficialChecked?.Invoke(false, "请求官方证明失败:" + ex.Message);
            return;
        }

        var finished = await Task.WhenAny(waiter.Task, Task.Delay(5000));
        _officialWait = null;
        var payload = finished == waiter.Task ? waiter.Task.Result : "";

        var verdict = payload.Length > 0
            ? OfficialHandshake.Verify(payload, nonce)
            : new OfficialVerdict { Ok = false, Code = "timeout", Detail = "对方没有回应官方证明请求(超时)" };

        if (verdict.Ok)
        {
            Logger.Log(LogLevel.Info, $"[ZXMC] 官方验证通过:{verdict.Name}(序列号 {verdict.Serial})");
            OfficialChecked?.Invoke(true, verdict.Name);
            return;
        }

        Logger.Log(LogLevel.Warning, $"[ZXMC] 对方不是官方服务端({verdict.Code}):{verdict.Detail}");
        OfficialChecked?.Invoke(false, verdict.Detail);

        if (ClientConfig.GetOrEmpty("allowunverified") == "1")
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] config 里写了 allowunverified=1,放行(继续用这个服务端)");
            return;
        }

        if (OfficialGuard.DevBypass)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 环境变量 ZXM_ALLOW_UNOFFICIAL=1(测试/联调专用),只提示不主动断开");
            return;
        }

        Logger.Log(LogLevel.Error,
            "[ZXMC] 客户端只连官方服务端 —— 断开(确实要连自建服务端,就在 config.ini 里写 allowunverified=1)");
        await DisconnectAsync();
    }

    /// <summary>断开连接。</summary>
    public async Task DisconnectAsync()
    {
        if (_client is null)
        {
            Logger.Log(LogLevel.Info, "[ZXMC] 当前没有连接");
            return;
        }

        await _client.CloseAsync();
        _client = null;
        IsConnected = false;
        _rejected = false;
        SetState("未连接", "#7C99A6");
        Logger.Log(LogLevel.Info, "[ZXMC] 已断开连接");
    }

    /// <summary>清空日志面板。</summary>
    public void ClearLogs() => Logs.Clear();

    private void SetState(string text, string color)
    {
        State = text;
        StatusBrush = new SolidColorBrush(Color.Parse(color));
    }

    /// <summary>只往日志列表里加一条,不弹提示条。</summary>
    private void AddLogOnly(string message) => Logger.Log(LogLevel.Info, "[ZXMC] " + message);

    /// <summary>断开连接并释放资源。</summary>
    public void Dispose()
    {
        Logger.RemoveSink(_sink);

        // 界面关掉时顺手断开连接(CloseAsync 是异步的,这里不等它)
        _ = _client?.CloseAsync();
        _client = null;
    }
}
