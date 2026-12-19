using System;   // Convert、StringComparison、AppContext
using System.IO;   // Path
using System.Security.Cryptography;   // RandomNumberGenerator
using System.Threading;   // Interlocked、Volatile
using System.Threading.Tasks;   // Task
using ZincXManagerShared.Account;   // Account
using ZincXManagerShared.FileIO;   // ZFile
using ZincXManagerShared.Logging;   // Logger / LogLevel
using ZincXManagerShared.Network;   // Protocol / TcpConnection / SendAsync 扩展
using ZincXManagerShared.Security.NetGuard;   // NetControlAuth、NetPolicySnapshot

namespace ZincXManagerServer;   // 与 Program 同一个分部类

using ZincXManagerServer.Chat;   // ChatHostRunner、ChatNetPolicyClient

/// <summary>
/// 把聊天宿主接进子服启动流程:读配置、拉起独立进程、登记退出时收尾。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 旧配置键:是否启用聊天后端。运行期不再读它 —— 聊天宿主起不起由 ChatModule 模块开关决定;
    /// 这个键名只留给 ModuleRegistry.WriteDefaults 迁移旧配置时认(只有 "0" 才算关)。
    /// </summary>
    private const string KeyChatEnabled = "chatenabled";

    /// <summary>配置键:聊天宿主监听端口(默认 czport+300)。</summary>
    private const string KeyChatPort = "chatport";

    /// <summary>配置键：聊天令牌密钥。</summary>
    private const string KeyChatSecret = "chatsecret";

    /// <summary>配置键：控制口密钥。</summary>
    internal const string KeyNetControlSecret = "netcontrolsecret";

    /// <summary>配置键:聊天宿主可执行文件(默认运行目录下 ZincXManagerChat.dll)。</summary>
    private const string KeyChatExe = "chatexe";

    /// <summary>聊天宿主与客户端端口的固定偏移:21000 → 21300。</summary>
    private const int ChatPortOffset = 300;

    /// <summary>自动生成的密钥长度(字符)。</summary>
    private const int GeneratedSecretLength = 32;

    /// <summary>聊天宿主进程句柄;没启用时为 null。</summary>
    private static ChatHostRunner? _chatHost;
    private static ChatNetPolicyClient? _chatNetClient;

    /// <summary>
    /// config.ini 句柄 —— 给命令层写配置用(module on/off、config 里的模块开关)。
    /// Program 那边的 _config 是私有字段,这里开个只读口子,别在别处另开一个。
    /// </summary>
    internal static ZFile? ModuleConfig => _config;

    /// <summary>
    /// 拉起聊天宿主。失败只记日志,不影响子服主流程。
    /// 起不起由聊天模块的开关决定(模块关闭时这个方法的调用方根本不会走到这里)。
    /// </summary>
    /// <param name="config">已加载的 config.ini。</param>
    internal static void StartChatHost(ZFile config)
    {
        var port = ResolveChatPort(config);
        var chatSecret = ResolveChatSecret(config);
        var controlSecret = ResolveNetControlSecret(config, chatSecret);
        if (controlSecret is null) return;
        var executable = config.MapGet(KeyChatExe).Trim();   //配置值
        if (executable.Length == 0)
        {
            executable = Path.Combine(AppContext.BaseDirectory, "ZincXManagerChat.dll");
        }

        var data = Path.Combine(AppContext.BaseDirectory, "Data", "chat");
        StopChatHost();
        var runner = new ChatHostRunner();
        if (!runner.Start(executable, port, data, chatSecret, controlSecret,
                zxmsConfigPath: Path.GetFullPath("config.ini"), netFilePath: Path.GetFullPath(NetConnectFile)))
        {
            Logger.Log(LogLevel.Error, "[聊天] 聊天宿主控制端口未就绪，请查看启动日志");
            return;
        }

        _chatHost = runner;
        if (_netGuard is { } guard)
        {
            Volatile.Write(ref _chatNetClient, new ChatNetPolicyClient(runner.ControlPort, controlSecret, guard.Snapshot));
            PushChatNetPolicy(guard.Snapshot());
        }
        Logger.Log(LogLevel.Info, $"[聊天] 聊天宿主已拉起:端口 {port},数据 {data}");
    }

    private static void PushChatNetPolicy(NetPolicySnapshot snapshot)
        => Volatile.Read(ref _chatNetClient)?.Push(snapshot);

    private static void RefreshChatNetPolicy()
    {
        if (_netGuard is { } guard) PushChatNetPolicy(guard.Snapshot());
    }

    /// <summary>
    /// 停掉聊天宿主(聊天模块关掉时用);本来就没起来就什么都不做。
    /// 先置空再 Dispose:收尾里若再回调进来,不会对同一个句柄停两次。
    /// </summary>
    internal static void StopChatHost()
    {
        Interlocked.Exchange(ref _chatNetClient, null)?.Dispose();
        var host = Interlocked.Exchange(ref _chatHost, null);
        if (host is null)
        {
            return;
        }

        host.Dispose();   // kill 整棵进程树 + 关 job 句柄
        Logger.Log(LogLevel.Info, "[聊天] 宿主已停止");
    }

    /// <summary>
    /// 聊天端口:优先读 chatport,缺省用客户端端口 +300;写回配置,便于外网放行。
    /// </summary>
    private static int ResolveChatPort(ZFile config)
    {
        var raw = config.MapGet(KeyChatPort).Trim();   //配置值
        if (int.TryParse(raw, out var value) && value > 0 && value <= 65535)
        {
            return value;
        }

        // 兜底读 Program 里那个同一个常量:两边各写一个数就会各自漂移(之前 25566 就是这么来的)
        var fallback = (int.TryParse(_czport, out var cz) ? cz : int.Parse(DefaultCzPort)) + ChatPortOffset;
        if (fallback > 65535)
        {
            fallback = 65535 - ChatPortOffset;
        }
        Program.WriteConfigEntry(config, KeyChatPort, fallback.ToString());
        Logger.Log(LogLevel.Info, $"[聊天]{KeyChatPort} 未配置,已写入默认值 {fallback}(客户端端口 +{ChatPortOffset})");
        return fallback;
    }

    /// <summary>
    /// 签名密钥:缺失时随机生成并写回配置;已有但太短则重新生成(短密钥等于没签)。
    /// </summary>
    private static string ResolveChatSecret(ZFile config)
    {
        var secret = config.MapGet(KeyChatSecret).Trim();   //配置值
        if (secret.Length >= 16)
        {
            return secret;
        }

        secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(GeneratedSecretLength / 2));
        Program.WriteConfigEntry(config, KeyChatSecret, secret);
        Logger.Log(LogLevel.Info, $"[聊天]{KeyChatSecret} 缺失或过短,已生成新的签名密钥");
        return secret;
    }

    private static string? ResolveNetControlSecret(ZFile config, string chatSecret)
    {
        var secret = config.MapGet(KeyNetControlSecret).Trim();
        var matchesChatSecret = string.Equals(secret, chatSecret, StringComparison.Ordinal);
        if (secret.Length >= NetControlAuth.MinimumSecretLength && !matchesChatSecret) return secret;

        do { secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)); }
        while (string.Equals(secret, chatSecret, StringComparison.Ordinal));

        if (!Program.WriteConfigEntry(config, KeyNetControlSecret, secret))
        {
            Logger.Log(LogLevel.Error, "[聊天] 控制口密钥写入失败，检查配置权限后重启。");
            return null;
        }

        if (matchesChatSecret)
            Logger.Log(LogLevel.Warning, "[聊天] 控制口密钥与聊天密钥相同，已替换控制口密钥。");
        else
            Logger.Log(LogLevel.Info, "[聊天] 控制口密钥缺失或过短，已生成并写入配置。");
        return secret;
    }

    /// <summary>给客户端签一张聊天令牌;聊天没开时返回空串。</summary>
    /// <param name="userId">账号编号(字符串形式,就是令牌里的身份)。</param>
    /// <param name="displayName">账号名(只用于显示)。</param>
    internal static string SignChatToken(string userId, string displayName)
        => _chatHost?.SignFor(userId, displayName, ChatTokenLifetimeSeconds) ?? "";

    /// <summary>
    /// 令牌有效期。别设太长:令牌是无状态 HMAC,删好友、踢人、改密码都吊销不了它,
    /// 一旦被人从内存或日志里捞走,在这个时长内就是完全权限。
    /// </summary>
    private const int ChatTokenLifetimeSeconds = 3600;

    /// <summary>
    /// 中转登录(账号由官方端校验)之后补发 5010。这条路上本地账号是「按需镜像」的,
    /// 镜像可能还没落地,所以给最多 2 秒等它出现;等不到就只记一条日志。
    /// </summary>
    /// <param name="connection">刚登录成功的这条连接。</param>
    /// <param name="name">账号名。</param>
    /// <param name="config">本服配置。</param>
    internal static async Task SendChatHelloByNameAsync(TcpConnection connection, string name, ZFile config)
    {
        if (_chatHost is null || !_chatHost.IsRunning)
        {
            return;
        }

        var account = Accounts.Find(name);
        for (var waited = 0; account is null && waited < 2000; waited += 100)
        {
            await Task.Delay(100);
            account = Accounts.Find(name);
        }

        if (account is null)
        {
            Logger.Log(LogLevel.Warning, $"[聊天] {name} 登录成功但本地账号还没镜像出来,这次没发聊天令牌");
            return;
        }

        await SendChatHelloAsync(connection, account, config);
    }

    /// <summary>
    /// 登录成功后把聊天后端的端口与令牌发给客户端(510),并把好友私聊频道准备好。
    /// 聊天没开就什么都不发,客户端会一直走原来的 400 直发。
    /// </summary>
    /// <param name="connection">刚登录成功的这条连接。</param>
    /// <param name="account">登录的账号。</param>
    /// <param name="config">本服配置。</param>
    internal static async Task SendChatHelloAsync(TcpConnection connection, Account account, ZFile config)
    {
        var host = _chatHost;
        if (host is null || !host.IsRunning)
        {
            return;
        }

        var token = host.SignFor(account.Id.ToString(), account.Name, ChatTokenLifetimeSeconds);
        if (token.Length == 0)
        {
            return;
        }

        var selfServerId = SelfServerId(config);
        // 第四段显式带自己的本服编号:中转登录时 601 第三段是官方编号,客户端拿它算频道号会算错
        await connection.SendAsync(Protocol.ChatHello, $"{host.Port}\t{token}\t{selfServerId}\t{account.Id}");
        Logger.Log(LogLevel.Info,
            $"[聊天] 已把聊天后端端口 {host.Port} 与令牌发给 {account.Name}(本服ID={selfServerId},编号={account.Id})");

        // 建频道要发 HTTP,不能占着登录这条线,丢后台
        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureChatChannelsAsync(account, config);
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Warning, $"[聊天] 准备频道失败:{ex.Message}");
            }
        });
    }
}
