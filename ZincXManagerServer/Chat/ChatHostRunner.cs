using System;   // DateTime / Environment
using System.Diagnostics;   // Process / ProcessStartInfo
using System.IO;   // Path / File
using System.Net;   // HttpStatusCode
using System.Net.Http;   // HttpClient、SocketsHttpHandler、HttpRequestMessage、HttpCompletionOption、HttpMethod
using System.Runtime.InteropServices;   // DllImport / StructLayout:把子进程关进作业对象
using System.Text;   // Encoding
using System.Threading;   // Thread.Sleep:等宿主把端口打开
using System.Threading.Tasks;   // Task:限时读宿主 stderr,进程活着时不会永久阻塞
using ZincXManagerShared.Logging;   // Logger / LogLevel
using ZincXManagerShared.Security.NetGuard;   // NetControlAuth

namespace ZincXManagerServer.Chat;   // 子服侧的聊天宿主管理:拉起、健康检查、收尾

/// <summary>
/// 聊天宿主(独立进程)的启动与收尾。
/// 为什么单独一个进程:聊天后端基于 ASP.NET Core + SQLite,而本工程是 NativeAOT 发布,
/// 两者不能编进同一个可执行文件;放独立进程既不破坏 AOT,也不会拖慢游戏主线程。
/// <para>子进程挂在一个「句柄一关就杀光成员」的作业对象上:子服被强杀(任务管理器、Stop-Process -Force)
/// 时没人会给它收尾,只能靠内核把作业里的进程一起带走,否则端口会被孤儿进程一直占着。</para>
/// </summary>
internal sealed class ChatHostRunner : IDisposable
{
    /// <summary>作业对象句柄;没建成功(非 Windows 或调用失败)时为 0,那时只靠 Dispose 收尾。</summary>
    private IntPtr _job;   // 关掉它 = 杀掉作业里的所有进程

    /// <summary>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE:作业最后一个句柄关闭时杀掉成员。</summary>
    private const uint KillOnJobClose = 0x2000;

    /// <summary>等宿主把端口打开的上限(毫秒):第一次启动要建库,给足 8 秒。</summary>
    private const int StartupWaitMs = 8000;

    /// <summary>JobObjectExtendedLimitInformation。</summary>
    private const int ExtendedLimitInformation = 9;

    /// <summary>子进程对象;未启动时为 null。</summary>
    private Process? _process;   // 退出时整棵杀掉,避免残留端口

    /// <summary>实际监听端口;未启动为 0。</summary>
    internal int Port { get; private set; }

    /// <summary>回环控制端口。</summary>
    internal int ControlPort { get; private set; }

    /// <summary>与宿主共享的聊天令牌密钥，未启动为空。</summary>
    internal string Secret { get; private set; } = "";

    /// <summary>数据目录(chat.db 与图片)。</summary>
    private string _dataDirectory = "";   // 相对子服运行目录

    /// <summary>宿主当前是否在跑。</summary>
    internal bool IsRunning => _process is { HasExited: false };

    /// <summary>
    /// 启动聊天宿主。
    /// </summary>
    /// <param name="executablePath">宿主可执行文件或 dll 的路径。</param>
    /// <param name="port">监听端口。</param>
    /// <param name="dataDirectory">数据目录。</param>
    /// <param name="chatSecret">聊天令牌密钥，不少于 16 字符。</param>
    /// <param name="controlSecret">控制口密钥，不少于 32 字符。</param>
    /// <param name="controlPort">回环控制端口，留零按聊天端口计算。</param>
    /// <param name="zxmsConfigPath">ZXMS 配置文件的绝对路径。</param>
    /// <param name="netFilePath">网络黑名单文件的绝对路径。</param>
    /// <returns>启动成功返回 true。</returns>
    internal bool Start(string executablePath, int port, string dataDirectory, string chatSecret, string controlSecret,
        int controlPort = 0, string? zxmsConfigPath = null, string? netFilePath = null)
    {
        if (IsRunning)
        {
            return false;
        }

        if (executablePath.Length == 0 || chatSecret.Length < 16)
        {
            LogFriendsUnavailable(executablePath.Length == 0 ? "没有配置聊天宿主路径" : "聊天密钥不足 16 字符");
            return false;
        }

        if (controlSecret.Length < NetControlAuth.MinimumSecretLength ||
            string.Equals(controlSecret, chatSecret, StringComparison.Ordinal))
        {
            LogFriendsUnavailable("控制口密钥必须与聊天密钥不同，且不少于 32 字符");
            return false;
        }

        Port = port;
        ControlPort = controlPort == 0 ? (port >= ushort.MaxValue ? ushort.MaxValue - 1 : port + 1) : controlPort;
        Secret = chatSecret;
        _dataDirectory = dataDirectory;
        Directory.CreateDirectory(dataDirectory);

        var launcher = ResolveLauncher(executablePath, out var argumentsBefore);
        if (launcher.Length == 0)
        {
            LogFriendsUnavailable("找不到聊天宿主 " + executablePath);
            return false;
        }

        var info = new ProcessStartInfo(launcher)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            // 宿主起不来时原因只打在 stderr 上,不接住就等于丢弃;重定向到文件而不是管道,免得缓冲区塞满把子进程卡住
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in argumentsBefore)
        {
            info.ArgumentList.Add(argument);
        }
        info.ArgumentList.Add("--port");
        info.ArgumentList.Add(port.ToString());
        info.ArgumentList.Add("--data");
        info.ArgumentList.Add(dataDirectory);
        info.ArgumentList.Add("--control-port");
        info.ArgumentList.Add(ControlPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        info.ArgumentList.Add("--zxms-config");
        info.ArgumentList.Add(zxmsConfigPath ?? Path.GetFullPath("config.ini"));
        info.ArgumentList.Add("--net-file");
        info.ArgumentList.Add(netFilePath ?? Path.GetFullPath("NetConnect.dat"));
        info.ArgumentList.Add("--defer-policy");

        // 密钥走环境变量而不是命令行:命令行会被任何能看进程列表的人看到(任务管理器、wmic、ps)
        info.Environment["ZXM_CHAT_SECRET"] = chatSecret;
        info.Environment[NetControlAuth.SecretEnvironmentVariable] = controlSecret;

        try
        {
            _process = Process.Start(info);
            if (_process is null)
            {
                LogFriendsUnavailable("聊天宿主进程没有起来");
                return false;
            }

            _job = CreateKillOnCloseJob();
            if (_job != IntPtr.Zero && !AssignProcessToJobObject(_job, _process.Handle))
            {
                // 关不进作业也不是致命事:正常关服仍走 Dispose,只是顶不住强杀
                Logger.Log(LogLevel.Warning, "[聊天] 没能把聊天宿主关进作业对象,ZXMS 被强杀时它可能变孤儿");
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }

            // Process.Start 成功只说明进程起来了:端口被占或聊天库打不开时它会立刻退出,
            // 那必须在这里就发现,不能等客户端发不出消息才暴露
            if (!WaitUntilListening(ControlPort))
            {
                var reason = ReadErrorTail();
                Logger.Log(LogLevel.Error,
                    $"[聊天] 聊天宿主控制端口 {ControlPort} 未通过探活" +
                    (reason.Length > 0 ? ",宿主报错:" + reason : ""));
                LogFriendsUnavailable(reason.Length > 0
                    ? $"控制端口 {ControlPort} 未通过探活，宿主报错：{reason}"
                    : $"控制端口 {ControlPort} 未通过探活");
                Dispose();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[聊天] 拉起聊天宿主出错: " + ex.Message);
            LogFriendsUnavailable("拉起聊天宿主出错:" + ex.Message);
            _process = null;
            return false;
        }
    }

    /// <summary>
    /// 把宿主 stderr 的末尾几行读出来(启动失败时用来解释原因);读不到就返回空串。
    /// 宿主进程还活着时 ReadToEnd 等不到 EOF,会把主线程永久挂住(套件 23 起服卡死的根因),
    /// 所以限时 2 秒,超时放弃诊断直接走收尸。
    /// </summary>
    private string ReadErrorTail()
    {
        try
        {
            if (_process is null || !_process.StartInfo.RedirectStandardError)
            {
                return "";
            }

            var read = Task.Run(() =>
            {
                try { return _process.StandardError.ReadToEnd(); }
                catch { return ""; }
            });
            if (!read.Wait(TimeSpan.FromSeconds(2)))
            {
                return "";
            }

            var text = read.Result;
            if (text.Length == 0)
            {
                return "";
            }

            var lines = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var tail = lines.Length > 3 ? string.Join(" | ", lines[^3..]) : string.Join(" | ", lines);
            return tail.Length <= 400 ? tail : tail[^400..];
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>
    /// 聊天后端起不来时的统一提示:只提示,不替用户改配置。
    /// 写明配置项与取值,用户能自己关掉好友模块继续用其他功能。
    /// </summary>
    private static void LogFriendsUnavailable(string reason)
    {
        Logger.Log(LogLevel.Error,
            "[聊天] 好友/聊天后端未能启动，本次启动好友与聊天功能不可用，其他功能正常。" +
            "要手动关闭好友模块：config.ini 的 modules 键写 nav.friends（多个模块用逗号分隔；原本是 none 就直接换成 nav.friends），" +
            "重启 ZXMS 生效。原因：" + reason);
    }

    /// <summary>轮询控制端口健康检查，超时或宿主提前退出时返回失败。</summary>
    /// <param name="port">宿主的回环控制端口。</param>
    private bool WaitUntilListening(int port)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromMilliseconds(400) };
        var deadline = Environment.TickCount64 + StartupWaitMs;
        while (Environment.TickCount64 < deadline)
        {
            if (_process is null || _process.HasExited)
            {
                return false;
            }

            if (ProbeHost(client, port))
            {
                return true;
            }

            Thread.Sleep(100);
        }

        return false;
    }

    /// <summary>
    /// 探一次宿主是否真的在服务。只「端口能连上」不够:端口被别的程序占着时
    /// TCP 一样能连,会把「聊天后端根本没起来」误判成成功。所以必须问到它自己的接口。
    /// </summary>
    /// <param name="client">仅访问回环控制端口的 HTTP 客户端。</param>
    /// <param name="port">宿主该听的端口。</param>
    private static bool ProbeHost(HttpClient client, int port)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/_net/health");
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>建一个「最后一个句柄关闭时杀光成员」的作业对象;失败返回 0。</summary>
    private static IntPtr CreateKillOnCloseJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = KillOnJobClose }
        };
        if (SetInformationJobObject(job, ExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            return job;
        }

        CloseHandle(job);
        return IntPtr.Zero;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>作业的基本限制(只用得到 LimitFlags)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    /// <summary>作业的 IO 计数(结构体占位,必须原样摆着)。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectIoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    /// <summary>JobObjectExtendedLimitInformation 的完整布局。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public JobObjectIoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    /// <summary>
    /// 找出可执行文件:发布目录有同名 .exe 就直接跑,否则当 dll 交给 dotnet 跑(开发调试走这条)。
    /// </summary>
    private static string ResolveLauncher(string executablePath, out string[] argumentsBefore)
    {
        var full = Path.GetFullPath(executablePath);
        var exePath = Path.ChangeExtension(full, ".exe");
        if (File.Exists(exePath))
        {
            argumentsBefore = Array.Empty<string>();
            return exePath;
        }
        if (File.Exists(full) && Path.GetExtension(full).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            argumentsBefore = new[] { full };
            return "dotnet";
        }
        argumentsBefore = Array.Empty<string>();
        return "";
    }

    /// <summary>给某个账号签一张聊天令牌。</summary>
    internal string SignFor(string userId, string displayName, long lifetimeSeconds)
        => Secret.Length < 16 ? "" : ZincXManagerShared.Chat.ChatToken.Sign(Secret, userId, displayName, lifetimeSeconds);

    /// <summary>停掉宿主进程。</summary>
    public void Dispose()
    {
        var process = _process;
        _process = null;
        try
        {
            if (process is not null && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception)
        {
            // 收尾失败不该影响关服;下面关作业句柄还会兜一次
        }
        finally
        {
            if (_job != IntPtr.Zero)
            {
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }

            process?.Dispose();
        }
    }
}
