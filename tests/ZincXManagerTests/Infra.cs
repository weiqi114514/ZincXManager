using System.Diagnostics;  // 进程 / 调试
using System.Linq;  // Where / TakeLast：失败取证挑关键行
using System.Net.Sockets;  // TCP 套接字
using System.Security.Cryptography;  // SHA256：比对契约程序集字节，决定缓存能不能复用
using System.Text;  // 文本编码与 StringBuilder
using ZincXManagerShared.Network;  // 共享库
using ZincXManagerShared.Security;  // 共享库
using ZincXManagerShared.Account;  // 共享库
using SocketClient = System.Net.Sockets.TcpClient;

namespace ZincXManagerTests;

/// <summary>一条断言结果。</summary>
public sealed record Check(string Name, bool Ok, string Detail = "")
{
    public override string ToString() => (Ok ? "  [通过] " : "  [失败] ") + Name + (Ok || Detail.Length == 0 ? "" : " —— " + Detail);
}

/// <summary>一个套件的运行结果。</summary>
public sealed class SuiteResult
{
    public string Name = "";
    public readonly List<Check> Checks = new();
    public string? Fatal;
    /// <summary>环境信息(不计入通过/失败,比如"本机服务没启动,这一步跳过")。</summary>
    public readonly List<string> Notes = new();
    public int Pass => Checks.Count(c => c.Ok);
    public int Fail => Checks.Count(c => !c.Ok) + (Fatal is null ? 0 : 1);
    public void Note(string text) => Notes.Add(text);
    public void Add(string name, bool ok, string detail = "") => Checks.Add(new Check(name, ok, detail));
    public void AddTrue(string name, bool ok, string detail = "") => Checks.Add(new Check(name, ok, detail));
}

/// <summary>服务端/客户端进程包装:起、等端口、停、读日志。</summary>
public sealed class Svc : IDisposable
{
    /// <summary>控制台输出编码(ZXMS 用 GBK 读写控制台)。字段初始化早于静态构造,所以这里用属性懒加载。</summary>
    public static Encoding Gbk
    {
        get
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(936);
        }
    }

    public Process Proc { get; }
    public string Dir { get; }
    private readonly StringBuilder _out = new();

    /// <summary>服务端/客户端进程包装:起进程、等端口、发控制台命令、收集输出。</summary>
    private Svc(Process p, string dir)
    {
        Proc = p;
        Dir = dir;
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (_out) { _out.AppendLine(e.Data); } } };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (_out) { _out.AppendLine(e.Data); } } };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
    }

    /// <summary>
    /// 把某个程序 bin 目录整个复制到临时目录(服务端把数据目录取在 exe 同目录,
    /// 所以要连 config.ini 一起摆到那边,不能只改工作目录)。
    /// <para>插件编译缓存只复用本目录上一轮留下的那份。
    /// 缓存文件名里的指纹包含 plugins\.tools\ZincXManagerShared.dll 的字节哈希,
    /// 所以复用前逐字节比对契约程序集:对不上就整份丢弃,本次冷启动重编一次。</para>
    /// </summary>
    public static string PrepareBin(string binDir, string targetDir)
    {
        // 服务端从 exe 同目录的 ZincXManagerShared.dll 铺契约副本,bin 里的 plugins\.tools 是上一次跑留下的旧货,不能当基准
        byte[] contractHash = HashFile(Path.Combine(binDir, "ZincXManagerShared.dll"));

        // 先把上一轮的编译产物挪出去,目录清空后再按契约决定搬不搬回来
        var keepRoot = targetDir + ".keep";
        if (Directory.Exists(keepRoot)) { try { Directory.Delete(keepRoot, true); } catch { } }
        if (Directory.Exists(targetDir))
        {
            foreach (var name in new[] { ".cache", ".tools" })
            {
                var src = Path.Combine(targetDir, "plugins", name);
                if (!Directory.Exists(src)) { continue; }
                try
                {
                    Directory.CreateDirectory(keepRoot);
                    var dst = Path.Combine(keepRoot, name);
                    if (Directory.Exists(dst)) { Directory.Delete(dst, true); }
                    Directory.Move(src, dst);
                }
                catch
                {
                    // 被进程占用或跨卷都放弃保留,本次按冷启动处理
                }
            }
            Directory.Delete(targetDir, true);
        }

        Directory.CreateDirectory(targetDir);
        foreach (var f in Directory.GetFiles(binDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(binDir, f);
            var dst = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(f, dst, true);
        }

        var plugins = Path.Combine(targetDir, "plugins");
        Directory.CreateDirectory(plugins);
        AdoptCache(Path.Combine(keepRoot, ".tools"), Path.Combine(keepRoot, ".cache"), plugins, contractHash);
        try { if (Directory.Exists(keepRoot)) { Directory.Delete(keepRoot, true); } } catch { }

        var logs = Path.Combine(targetDir, "logs");
        if (Directory.Exists(logs)) { Directory.Delete(logs, true); }
        return targetDir;
    }

    /// <summary>读文件哈希;读不到返回空数组(当作没有契约程序集,直接不复用)。</summary>
    private static byte[] HashFile(string path)
    {
        try
        {
            return File.Exists(path) ? SHA256.HashData(File.ReadAllBytes(path)) : Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>契约程序集逐字节相同才能复用缓存(缓存名里的指纹就来自它)。</summary>
    private static bool ContractMatches(string toolsDir, byte[] contractHash)
    {
        if (contractHash.Length == 0) { return false; }
        var bytes = HashFile(Path.Combine(toolsDir, "ZincXManagerShared.dll"));
        return bytes.Length == contractHash.Length && bytes.AsSpan().SequenceEqual(contractHash);
    }

    /// <summary>把上一轮留下的缓存铺进本次目录;契约对不上、缓存是空的、复制失败都当没有,调用方按冷启动走。</summary>
    private static void AdoptCache(string toolsDir, string cacheDir, string pluginsDir, byte[] contractHash)
    {
        if (!ContractMatches(toolsDir, contractHash)) { return; }
        // 只有 .tools 没有 .cache 说明那份目录被清过(或上次跑崩了),借过去仍旧要重编
        if (!Directory.Exists(cacheDir) || Directory.GetFiles(cacheDir, "*.dll").Length == 0) { return; }
        try
        {
            CopyDir(toolsDir, Path.Combine(pluginsDir, ".tools"));
            CopyDir(cacheDir, Path.Combine(pluginsDir, ".cache"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 复制不动就当没借到,本次重编
        }
    }

    /// <summary>递归复制目录(目标先清空)。</summary>
    private static void CopyDir(string src, string dst)
    {
        if (Directory.Exists(dst)) { Directory.Delete(dst, true); }
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dst, Path.GetRelativePath(src, f));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(f, target, true);
        }
    }

    /// <summary>启动一个进程(可顺带写 config.ini),输出与错误都异步收集起来。</summary>
    public static Svc Start(string exe, string dir, IDictionary<string, string>? ini = null)
    {
        Directory.CreateDirectory(dir);
        if (ini is not null)
        {
            File.WriteAllLines(Path.Combine(dir, "config.ini"), ini.Select(kv => kv.Key + "=" + kv.Value), new UTF8Encoding(false));
        }
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = dir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // ZXMS 控制台按 GBK(936)读 stdin,写 UTF-8 过去会变乱码
            StandardInputEncoding = Gbk,
            StandardOutputEncoding = Gbk,
            StandardErrorEncoding = Gbk,
        };
        var p = Process.Start(psi) ?? throw new InvalidOperationException("进程没起来:" + exe);
        return new Svc(p, dir);
    }

    /// <summary>一条断言的可读文本(通过/失败 + 细节)。</summary>
    public string Out { get { lock (_out) { return _out.ToString(); } } }

    /// <summary>往服务端控制台敲一条命令(notice / push / info 这类)。</summary>
    public void SendCmd(string line)
    {
        Proc.StandardInput.WriteLine(line);
        Proc.StandardInput.Flush();
    }

    /// <summary>等端口的默认预算（秒）：默认 60，环境变量 <c>ZXM_WAIT_PORT_SECONDS</c> 可覆盖（反证/压测用）。</summary>
    public static int DefaultWaitPortSeconds { get; } = ReadDefaultWaitPortSeconds();

    private static int ReadDefaultWaitPortSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("ZXM_WAIT_PORT_SECONDS");
        return int.TryParse(raw, out var seconds) && seconds > 0 ? seconds : 60;
    }

    /// <summary>等端口被监听(返回 true 表示起来了)；超时打印自诊断(端口 / 实际等了多久 / 进程是否存活)。</summary>
    /// <param name="port">要等的本地端口。</param>
    /// <param name="seconds">预算秒数；省略时用 <see cref="DefaultWaitPortSeconds"/>。</param>
    public bool WaitPort(int port, int? seconds = null)
    {
        var budget = seconds ?? DefaultWaitPortSeconds;
        var started = Stopwatch.StartNew();
        while (started.Elapsed.TotalSeconds < budget)
        {
            if (Proc.HasExited) { break; }
            try
            {
                using var c = new SocketClient();
                var t = c.ConnectAsync("127.0.0.1", port);
                if (t.Wait(400) && c.Connected) { return true; }
            }
            catch { }
            Thread.Sleep(200);
        }
        // 失败现场直接打到回归输出：只说「ZXMS 监听 21403」看不出端口没起还是进程死了
        var pid = SafePid();
        var state = Proc.HasExited
            ? "子进程 pid " + pid + " 已退出(退出码 " + SafeExitCode() + ")"
            : "子进程 pid " + pid + " 仍在运行";
        Console.WriteLine("[等端口] 端口 " + port + " 超时：预算 " + budget + " 秒，实际等了 "
            + started.Elapsed.TotalSeconds.ToString("0.0") + " 秒；" + state);
        var tail = Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3).Select(l => l.Trim());
        var last = string.Join(" / ", tail.Where(l => l.Length > 0));
        if (last.Length > 0) { Console.WriteLine("[等端口] 最近输出：" + last); }
        return false;
    }

    private string SafePid()
    {
        try { return Proc.Id.ToString(); } catch { return "?"; }
    }

    private string SafeExitCode()
    {
        try { return Proc.ExitCode.ToString(); } catch { return "?"; }
    }

    /// <summary>
    /// 失败取证：先给「关键行」（<c>[Error]</c> / <c>[Fatal]</c> / 异常 / 没有监听 / 拒绝 / 超时，最多 10 行），
    /// 再给日志尾部（最多 20 行）。只在断言失败时调用。
    /// </summary>
    /// <param name="svc">被观测的进程。</param>
    /// <param name="count">调用方要求的尾部行数；小于 1 时按 20 算，超过 20 仍给 20（失败详情不刷屏）。</param>
    /// <returns>两段用 <c> ‖ </c> 隔开的取证文本；挑不出关键行时只给尾部。</returns>
    /// <remarks>
    /// 关键行单独挑出来放前面：尾部往往只剩模块加载与无关日志，启动失败的真因会滑出窗口
    /// （套件 23 的 Svc 没监听时尾部只剩两行没用的话）。
    /// </remarks>
    public static string LastLines(Svc svc, int count)
    {
        const int TailLimit = 20;
        const int KeyLimit = 10;
        string[] lines = svc.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var tail = lines.TakeLast(count < 1 ? TailLimit : Math.Min(count, TailLimit))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        var keys = lines.Select(line => line.Trim())
            .Where(line => line.Contains("[Error]", StringComparison.Ordinal)
                || line.Contains("[Fatal]", StringComparison.Ordinal)
                || line.Contains("Exception", StringComparison.Ordinal)
                || line.Contains("没有监听", StringComparison.Ordinal)
                || line.Contains("拒绝", StringComparison.Ordinal)
                || line.Contains("超时", StringComparison.Ordinal))
            .TakeLast(KeyLimit)
            .ToArray();
        if (keys.Length == 0)
        {
            return string.Join(" | ", tail);
        }

        return "关键行: " + string.Join(" | ", keys) + " ‖ 尾部: " + string.Join(" | ", tail);
    }

    /// <summary>结束进程并释放句柄。</summary>
    public void Dispose()
    {
        try { if (!Proc.HasExited) { Proc.Kill(true); } } catch { }
        try { Proc.Dispose(); } catch { }
    }
}

/// <summary>客户端探针:握手 + 注册/登录 + 收包(纯 C#,不再调外部 exe)。</summary>
public sealed class Probe : IDisposable
{
    private readonly SocketClient _tcp = new();
    private NetworkStream _ns = default!;
    private SessionCrypto? _crypto;
    private readonly List<(ushort Type, string Text)> _got = new();
    private readonly object _lock = new();
    private Task? _reader;
    private readonly SemaphoreSlim _signal = new(0);
    private bool _closed;   //对端断开了没(读线程读到 EOF 时置位)

    public string Name { get; }
    public string? LastAck { get; private set; }

    /// <summary>纯 C# 客户端探针:自己走握手、登录、收包,不依赖 ZXMC 界面。</summary>
    private Probe(string name) { Name = name; }

    /// <summary>连上服务端并完成加密协商(3080/3081),之后所有包都加密。</summary>
    public static async Task<Probe> ConnectAsync(string host, int port, string connMode, int timeoutMs = 8000)
    {
        var p = new Probe($"{host}:{port}");
        await p._tcp.ConnectAsync(host, port);
        p._ns = p._tcp.GetStream();

        // 1) 会话加密(3080/3081):服务端连上后会先主动发身份包(2000/2001/2002),
        //    所以这里要一直读到 3081 为止,别假设第一包就是它。
        var hs = new SessionHandshake();
        await p.SendAsync(0, Protocol.SessionHello, hs.PublicKey);
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        (ushort Type, byte[] Data)? ack = null;
        while (DateTime.UtcNow < end)
        {
            var left = (int)Math.Max(300, (end - DateTime.UtcNow).TotalMilliseconds);
            var one = await p.ReadOneAsync(left);
            if (one is null) { break; }
            // 握手前服务端会先推身份包(2000/2001/2002),先存起来,别丢
            lock (p._lock) { p._got.Add((one.Value.Type, Encoding.UTF8.GetString(one.Value.Data))); }
            if (one.Value.Type == Protocol.SessionHelloAck) { ack = one; break; }
        }
        if (ack is null)
        {
            throw new InvalidOperationException("没收到 3081(加密协商失败)");
        }
        p._crypto = hs.Complete(ack.Value.Data, isServer: false);

        // 服务端发完 381 才装会话密钥,这里让出一点时间,别抢在它前面把加密包塞过去
        await Task.Delay(150);

        // 2) 上线握手
        await p.SendAsync(1, Protocol.Conline, Encoding.UTF8.GetBytes("ZXMC:" + connMode));

        return p;
    }

    /// <summary>按协议头(Id/Type/Flags/Length,大端)组包并发送,自动加密。</summary>
    public async Task SendAsync(ushort packetId, ushort type, byte[] payload)
    {
        var body = payload;
        ushort flags = 0;
        if (_crypto is not null && type != Protocol.SessionHello && type != Protocol.SessionHelloAck)
        {
            body = _crypto.Encrypt(payload);
            flags = SessionCrypto.FlagEncrypted;
        }
        var pkt = new byte[16 + body.Length];
        // 头:Id(8 字节) + Type(2) + Flags(2) + Length(4),全部大端
        BitConverter.GetBytes((ulong)packetId).Reverse().ToArray().CopyTo(pkt, 0);
        BitConverter.GetBytes(type).Reverse().ToArray().CopyTo(pkt, 8);
        BitConverter.GetBytes(flags).Reverse().ToArray().CopyTo(pkt, 10);
        BitConverter.GetBytes(body.Length).Reverse().ToArray().CopyTo(pkt, 12);
        body.CopyTo(pkt, 16);
        if (Environment.GetEnvironmentVariable("ZXT_DEBUG") == "1")
        {
            Console.WriteLine("  → 发送 type=" + type + " flags=" + flags + " len=" + body.Length + " 头=" + Convert.ToHexString(pkt, 0, 16));
        }
        await _ns.WriteAsync(pkt);
        await _ns.FlushAsync();
    }

    /// <summary>读一个完整包(16 字节头 + 负载),带超时。</summary>
    private async Task<(ushort Type, byte[] Data)?> ReadOneAsync(int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var hdr = new byte[16];
            var read = 0;
            while (read < 16)
            {
                var n = await _ns.ReadAsync(hdr.AsMemory(read, 16 - read), cts.Token);
                if (n <= 0) { return null; }
                read += n;
            }
            var type = (ushort)((hdr[8] << 8) | hdr[9]);
            var flags = (ushort)((hdr[10] << 8) | hdr[11]);
            var len = (hdr[12] << 24) | (hdr[13] << 16) | (hdr[14] << 8) | hdr[15];
            var body = new byte[len];
            var got = 0;
            while (got < len)
            {
                var n = await _ns.ReadAsync(body.AsMemory(got, len - got), cts.Token);
                if (n <= 0) { return null; }
                got += n;
            }
            if ((flags & SessionCrypto.FlagEncrypted) != 0 && _crypto is not null)
            {
                body = _crypto.Decrypt(body);
            }
            return (type, body);
        }
        catch (OperationCanceledException)
        {
            return null; // 超时按「没读到」处理,不许穿透成致命错误把整套结论吞掉
        }
    }

    /// <summary>收到指定类型的包就返回它;其它包跳过着继续等。</summary>
    public async Task<string?> WaitAsync(ushort type, int timeoutMs = 8000)
    {
        // 先看已经收到的(握手阶段存下来的 2000/2001/2002 就在这儿)
        lock (_lock)
        {
            var hit = _got.FirstOrDefault(g => g.Type == type);
            if (hit.Text is not null || _got.Any(g => g.Type == type)) { return hit.Text; }
        }

        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            var left = (int)Math.Max(200, (end - DateTime.UtcNow).TotalMilliseconds);
            var p = await ReadOneAsync(left);
            if (p is null) { return null; }
            var text = Encoding.UTF8.GetString(p.Value.Data);
            lock (_lock) { _got.Add((p.Value.Type, text)); }
            if (p.Value.Type == type) { return text; }
        }
        return null;
    }

    /// <summary>拿走一条指定类型的包(取过就不再返回),用来验证"第二次还会不会来"。</summary>
    public async Task<string?> TakeAsync(ushort type, int timeoutMs = 8000)
    {
        lock (_lock)
        {
            var index = _got.FindIndex(g => g.Type == type);
            if (index >= 0)
            {
                var hit = _got[index].Text;
                _got.RemoveAt(index);
                return hit;
            }
        }

        // 短读轮询:直接拿大超时去取消会把底层 socket 读断,后面还要继续用这条连接
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            (ushort Type, byte[] Data)? p;
            try
            {
                p = await ReadOneAsync(300);
            }
            catch (OperationCanceledException)
            {
                p = null;
            }

            if (p is null)
            {
                await Task.Delay(50);
                continue;
            }

            var text = Encoding.UTF8.GetString(p.Value.Data);
            if (p.Value.Type == type) { return text; }
            lock (_lock) { _got.Add((p.Value.Type, text)); }
        }
        return null;
    }

    /// <summary>起后台读包线程:之后请用 <see cref="TakeQueuedAsync"/> 取包,别再混用 WaitAsync。</summary>
    public void StartReader()
    {
        _reader ??= Task.Run(async () =>
        {
            while (true)
            {
                (ushort Type, byte[] Data)? packet;
                try
                {
                    packet = await ReadOneAsync(600000);
                }
                catch
                {
                    _closed = true;
                    return;
                }

                if (packet is null)
                {
                    _closed = true;
                    return;
                }

                lock (_lock) { _got.Add((packet.Value.Type, Encoding.UTF8.GetString(packet.Value.Data))); }
                try { _signal.Release(); } catch { /* 已释放 */ }
            }
        });
    }

    /// <summary>对端是不是已经断开(等服务端主动踢人时用)。</summary>
    public bool Closed => _closed;

    /// <summary>等对端断开,最多等 timeoutMs。</summary>
    public async Task<bool> WaitClosedAsync(int timeoutMs = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (_closed) { return true; }
            await Task.Delay(100);
        }

        return _closed;
    }

    /// <summary>从后台读线程攒的队列里取一条指定类型的包(取过就没)。</summary>
    public async Task<string?> TakeQueuedAsync(ushort type, int timeoutMs = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            lock (_lock)
            {
                var index = _got.FindIndex(g => g.Type == type);
                if (index >= 0)
                {
                    var hit = _got[index].Text;
                    _got.RemoveAt(index);
                    return hit;
                }
            }

            var left = Math.Max(50, (int)(end - DateTime.UtcNow).TotalMilliseconds);
            try { await _signal.WaitAsync(Math.Min(left, 200)); } catch { /* 超时继续轮 */ }
        }

        return null;
    }

    /// <summary>队列里是不是已经有这种包(不消费、不读网络)。</summary>
    public bool HasQueued(ushort type)
    {
        lock (_lock) { return _got.Any(g => g.Type == type); }
    }

    /// <summary>注册一个账号,返回服务端是否回 ok|。<paramref name="version"/> 非空时按新客户端带上版本段。</summary>
    public async Task<bool> RegisterAsync(string user, string pass, string machine, int timeoutMs = 8000, string version = "")
    {
        var hash = PasswordHash.Hash(user, pass);
        var payload = $"{user}|{hash}|{machine}";   //老客户端:没有挑战-响应也没有版本段

        if (version.Length > 0)
        {
            var nonce = LoginProof.NewNonce();
            var proof = LoginProof.Compute(hash, nonce);
            payload = $"{user}|{hash}|{machine}|{nonce}|{proof}|{version}";
        }

        await SendAsync(2, Protocol.AccountRegister, Encoding.UTF8.GetBytes(payload));
        var ack = await WaitAsync(Protocol.AccountRegisterAck, timeoutMs);
        LastAck = ack;
        return ack?.StartsWith("ok|") == true;
    }

    /// <summary>登录:带 nonce/proof 走挑战-响应,返回是否回 ok|。<paramref name="version"/> 非空时按新客户端带上版本段。</summary>
    /// <param name="autoLogin">第 10 段:true = 免登录重放(服务端据此做同机校验)。为 false 时不发这一段,保持老客户端形态。</param>
    /// <remarks>
    /// 现在的 ZXMC 手输密码也会发 |0;这里默认不发,是为了让既有套件保持原来的载荷形态不变。
    /// </remarks>
    public async Task<bool> LoginAsync(string user, string pass, string machine, string level, string side, int timeoutMs = 8000, string version = "", bool autoLogin = false)
    {
        var hash = PasswordHash.Hash(user, pass);
        var nonce = LoginProof.NewNonce();
        var proof = LoginProof.Compute(hash, nonce);
        var payload = $"{user}|{hash}|{level}|{side}|{machine}||{nonce}|{proof}";

        // 第 9 段是客户端版本:老客户端没有这一段,服务端当"版本未知"
        // 要发第 10 段时必须先占住第 9 段,否则 auto 会滑到第 9 段位置
        if (version.Length > 0 || autoLogin)
        {
            payload += "|" + version;
        }

        // 第 10 段是"这次是不是免登录重放":服务端据此决定要不要做同机校验
        if (autoLogin)
        {
            payload += "|1";
        }

        await SendAsync(2, Protocol.AccountLogin, Encoding.UTF8.GetBytes(payload));
        var ack = await WaitAsync(Protocol.AccountLoginAck, timeoutMs);
        LastAck = ack;
        return ack?.StartsWith("ok|") == true;
    }

    /// <summary>把队列里某种类型的包全丢掉(不读网络)。发新请求前清掉上一轮的旧回执。</summary>
    public void DrainQueued(ushort type)
    {
        lock (_lock) { _got.RemoveAll(g => g.Type == type); }
    }

    /// <summary>
    /// 同一条连接上再登录一次,<b>只读这条请求的回执</b>。
    /// <para>与 <see cref="LoginAsync"/> 的区别:那条走 <see cref="WaitAsync"/>,两者都先看缓存队列。
    /// 同一连接连着测两次登录(比如被拒后手输密码能不能进)时,缓存里还躺着上一条 err,
    /// 不清掉就会立刻把旧结论返回来。所以这里发请求前先 <see cref="DrainQueued"/>。</para>
    /// </summary>
    /// <returns>服务端这次的回执原文;超时返回 null。</returns>
    public async Task<string?> LoginAgainAsync(string user, string pass, string machine, string level, string side, int timeoutMs = 8000, string version = "")
    {
        var hash = PasswordHash.Hash(user, pass);
        var nonce = LoginProof.NewNonce();
        var proof = LoginProof.Compute(hash, nonce);
        var payload = $"{user}|{hash}|{level}|{side}|{machine}||{nonce}|{proof}";
        if (version.Length > 0)
        {
            payload += "|" + version;
        }

        DrainQueued(Protocol.AccountLoginAck);
        await SendAsync(2, Protocol.AccountLogin, Encoding.UTF8.GetBytes(payload));
        var ack = await TakeAsync(Protocol.AccountLoginAck, timeoutMs);
        LastAck = ack;
        return ack;
    }

    /// <summary>结束进程并释放句柄。</summary>
    public void Dispose()
    {
        try { _ns?.DisposeAsync(); } catch { }
        try { _tcp.Dispose(); } catch { }
    }
}

/// <summary>测试夹具用的假机器码。</summary>
internal static class TestMachine
{
    /// <summary>把标签确定性地转成旧客户端合法格式:64 位小写十六进制。</summary>
    public static string Hex(string label)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label))).ToLowerInvariant();
}
