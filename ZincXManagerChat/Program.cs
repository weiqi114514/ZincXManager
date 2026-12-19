using System.Globalization;   // 时间戳与文化无关的数字格式
using System.Net;   // IPAddress
using System.Security.Cryptography;   // HMAC-SHA256 签名
using System.Text;   // 文本编码
using BareChat;   // IChatAuthProvider
using BareChat.Core.Domain;   // ChatUserContext
using ZincXManagerShared.Chat;   // ChatToken 验签
using BareChat.Extensions;   // AddBareChat / UseBareChat
using Microsoft.AspNetCore.Http;   // HttpContext
using ZincXManagerShared.Security.NetGuard;   // IpCountryDb、NetConnectStore、NetConnectionPolicy、NetPolicyBootstrap、NetControlAuth
using Logger = ZincXManagerShared.Logging.Logger;   // 共享日志器
using SharedLogLevel = ZincXManagerShared.Logging.LogLevel;   // 共享日志等级

namespace ZincXManagerChat;   // 聊天宿主:现成后端(BareChat) + 我们的账号校验

/// <summary>
/// 聊天宿主进程入口:把 BareChat 挂在 Kestrel 上,账号用子服与自己共享的密钥校验。
/// 只负责「存消息、推消息」,谁能不能聊天由子服在频道成员里决定。
/// </summary>
internal static class Program
{
    /// <summary>启动参数:监听端口(默认 21300)。</summary>
    private const string ArgPort = "--port";

    /// <summary>启动参数:数据目录(chat.db 与图片都放这里)。</summary>
    private const string ArgData = "--data";

    /// <summary>启动参数:与子服共享的签名密钥,令牌由子服签发。</summary>
    private const string ArgSecret = "--secret";

    /// <summary>签名密钥的环境变量名(子服拉起宿主时用这个传,避免密钥出现在命令行里)。</summary>
    private const string ArgSecretEnv = "ZXM_CHAT_SECRET";

    private const string ArgControlPort = "--control-port";
    private const string ArgZxmsConfig = "--zxms-config";
    private const string ArgNetFile = "--net-file";
    private const string ArgCountryDatabase = "--country-db";
    private const string ArgDeferPolicy = "--defer-policy";

    /// <summary>令牌有效期上限(秒):子服签发时自己也会卡,这里只防畸形值。</summary>
    private const long MaxTokenLifetimeSeconds = 7 * 24 * 3600;

    /// <summary>进程退出码:参数不对。</summary>
    private const int ExitBadArgs = 2;

    /// <summary>
    /// 解析参数、装配 ASP.NET Core 宿主并阻塞运行。
    /// </summary>
    private static int Main(string[] args)
    {
        var port = ReadIntArg(args, ArgPort, 21300);
        var data = ReadStringArg(args, ArgData, "Data/chat");
        var controlPort = ReadIntArg(args, ArgControlPort, port == 65535 ? 65534 : port + 1);
        var zxmsConfigPath = ReadStringArg(args, ArgZxmsConfig, "config.ini");
        var netFilePath = ReadStringArg(args, ArgNetFile, "NetConnect.dat");
        var countryDatabasePath = ReadStringArg(args, ArgCountryDatabase, IpCountryDb.DefaultDatabasePath);
        // 优先读环境变量:命令行参数在进程列表里人人可见,等于把密钥挂在外面
        var secret = Environment.GetEnvironmentVariable(ArgSecretEnv) ?? "";
        if (secret.Length < 16)
        {
            secret = ReadStringArg(args, ArgSecret, "");
        }

        if (secret.Length < 16)
        {
            Console.Error.WriteLine($"[Error] [{DateTime.Now:HH:mm:ss}] [Chat] 缺少签名密钥(环境变量 {ArgSecretEnv} 或 {ArgSecret}),拒绝启动");
            return ExitBadArgs;
        }

        var controlSecret = Environment.GetEnvironmentVariable(NetControlAuth.SecretEnvironmentVariable)?.Trim() ?? "";
        if (controlSecret.Length < NetControlAuth.MinimumSecretLength)
        {
            Console.Error.WriteLine($"[Error] [{DateTime.Now:HH:mm:ss}] [Program/Main] [NetGuard] 控制口密钥缺失或过短，拒绝启动。设置 {NetControlAuth.SecretEnvironmentVariable} 后重启。");
            return ExitBadArgs;
        }

        if (string.Equals(controlSecret, secret, StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"[Error] [{DateTime.Now:HH:mm:ss}] [Program/Main] [NetGuard] 控制口密钥与聊天密钥相同，拒绝启动。更换控制口密钥后重启。");
            return ExitBadArgs;
        }

        if (controlPort == port)
        {
            Logger.Log(SharedLogLevel.Error, "[NetGuard] 控制端口与聊天端口冲突，修改 --control-port 后重试。");
            return ExitBadArgs;
        }

        IReadOnlyList<string> areas = Array.Empty<string>();
        string policyStatus;
        if (Array.IndexOf(args, ArgDeferPolicy) >= 0)
        {
            policyStatus = "等待宿主推送策略，推送前拒绝非内网连接";
        }
        else
        {
            var config = NetPolicyBootstrap.Load(zxmsConfigPath);
            if (config.IsValid)
            {
                areas = config.Areas;
                policyStatus = $"地区={string.Join(',', areas)}";
            }
            else
            {
                policyStatus = "地区配置无效，拒绝非内网连接";
                Logger.Log(SharedLogLevel.Error, $"[NetGuard] 连接地区配置无效：{config.Error}；已拒绝非内网连接，请修正 {zxmsConfigPath} 的 [net] netconnectarea 后重启。");
            }
        }

        var blacklist = new NetConnectStore(netFilePath).Snapshot();
        using var countryDatabase = new IpCountryDb(countryDatabasePath);
        var registry = new NetChatConnectionRegistry();
        var guardState = new NetChatGuardState(new NetConnectionPolicy(areas, blacklist, countryDatabase), countryDatabase, registry);
        var gate = new NetChatConnectionGate(guardState, registry);
        var databaseAvailable = countryDatabase.IsAvailable;
        Logger.Log(SharedLogLevel.Info, $"[NetGuard] 聊天端口={port}，控制端口={controlPort}，{policyStatus}，黑名单={blacklist.Count}，国家库可用={databaseAvailable}。");
        if (!databaseAvailable)
            Logger.Log(SharedLogLevel.Warning, $"[NetGuard] 国家库缺失或无法打开，公网连接将被拒绝。检查文件后重启：{countryDatabasePath}");

        Directory.CreateDirectory(data);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // 不把启动参数喂给配置源:那会把密钥塞进配置树,任何能 dump 配置的地方都能看到
            Args = [],
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.ConfigureKestrel(options =>
        {
            // 配置源不能另开未经连接门卫的监听端口。
            options.Configure(new ConfigurationBuilder().Build());
            options.Listen(IPAddress.Any, port, listener => listener.Use(gate.Wrap));
            options.Listen(IPAddress.Loopback, controlPort);
        });

        builder.Services.AddBareChat(options =>
        {
            options.DataPath = data;
            options.RoutePrefix = "/chat";
        });
        // 必须在 AddBareChat 之后注册:它自己会注册一个读 HttpContext.User 的默认实现,后注册的才生效。
        builder.Services.AddSingleton<IChatAuthProvider>(_ => new TokenChatAuthProvider(secret));

        var app = builder.Build();
        NetChatPolicyEndpoints.Register(app, controlPort, controlSecret, guardState);
        app.UseRouting();
        app.UseBareChat();

        Console.WriteLine($"[Info] [{DateTime.Now:HH:mm:ss}] [Chat] 聊天宿主启动: 0.0.0.0:{port}/chat 数据={Path.GetFullPath(data)}");
        app.Run();
        return 0;
    }

    /// <summary>读整数参数,缺失或非法时用默认值。</summary>
    private static int ReadIntArg(string[] args, string name, int fallback)
    {
        var raw = ReadStringArg(args, name, "");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 && value <= 65535
            ? value
            : fallback;
    }

    /// <summary>读字符串参数,支持 <c>--name value</c> 与 <c>--name=value</c> 两种写法。</summary>
    private static string ReadStringArg(string[] args, string name, string fallback)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == name && index + 1 < args.Length)
            {
                return args[index + 1];
            }
            if (args[index].StartsWith(name + "=", StringComparison.Ordinal))
            {
                return args[index][(name.Length + 1)..];
            }
        }
        return fallback;
    }
}

/// <summary>
/// 令牌校验:子服签发「用户编号 + 显示名 + 过期时刻 + HMAC」,这里只验签,不查账号表。
/// 好处是聊天宿主不需要碰子服的账号目录,也就不越权。
/// </summary>
internal sealed class TokenChatAuthProvider : IChatAuthProvider
{
    /// <summary>与子服共享的密钥。</summary>
    private readonly string _secret;   // 只用来验签,不落盘不打日志

    /// <summary>用共享密钥构造校验器。</summary>
    internal TokenChatAuthProvider(string secret) => _secret = secret;

    /// <summary>从请求里取令牌并验签;任何一步不成立都当匿名,由 BareChat 回 401。</summary>
    public Task<ChatUserContext> ResolveUserAsync(HttpContext context)
    {
        var token = context.Request.Query["access_token"].ToString();
        if (token.Length == 0)
        {
            var header = context.Request.Headers.Authorization.ToString();
            if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                token = header[7..].Trim();
            }
        }
        return Task.FromResult(Verify(token));
    }

    /// <summary>验签并解析令牌,失败返回匿名。</summary>
    private ChatUserContext Verify(string token)
    {
        if (!ChatToken.TryVerify(_secret, token, out var userId, out var displayName))
        {
            return ChatUserContext.Anonymous;
        }
        return new ChatUserContext
        {
            UserId = userId,
            DisplayName = displayName,
            IsAuthenticated = true
        };
    }
}
