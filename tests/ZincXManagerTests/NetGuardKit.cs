using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace ZincXManagerTests;

/// <summary>安全线第一轮探针用的最小进程/HTTP/原始 TCP 辅助，独立于插件线正在改的 Infra.cs。</summary>
internal static class NetGuardKit
{
    static NetGuardKit()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Gbk = Encoding.GetEncoding(936);
    }

    public static readonly Encoding Gbk;

    /// <summary>独立聊天宿主进程：stdout/stderr 实时收集，Dispose 杀整棵进程树。</summary>
    public sealed class ChatProc : IDisposable
    {
        public Process Proc { get; private set; } = null!;
        private readonly StringBuilder _out = new();
        private readonly StringBuilder _err = new();
        public string Out { get { lock (_out) return _out.ToString(); } }
        public string Err { get { lock (_err) return _err.ToString(); } }
        public bool HasExited => Proc.HasExited;
        public int ExitCode => Proc.HasExited ? Proc.ExitCode : int.MinValue;

        public static ChatProc Start(string exe, string workingDir, IEnumerable<string> args, IDictionary<string, string>? env = null)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Gbk,
                StandardErrorEncoding = Gbk,
                CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment.Remove("ZXM_CHAT_SECRET");
            psi.Environment.Remove("ZXM_NET_CONTROL_SECRET");
            if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
            var p = new ChatProc();
            p.Proc = Process.Start(psi) ?? throw new InvalidOperationException("聊天宿主进程没起来");
            p.Proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (p._out) p._out.AppendLine(e.Data); };
            p.Proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (p._err) p._err.AppendLine(e.Data); };
            p.Proc.BeginOutputReadLine();
            p.Proc.BeginErrorReadLine();
            return p;
        }

        public bool WaitFor(string text, int timeoutMs)
        {
            var end = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < end)
            {
                if (Out.Contains(text, StringComparison.Ordinal)) return true;
                if (Proc.HasExited)
                {
                    try { Proc.WaitForExit(); } catch { }
                    return Out.Contains(text, StringComparison.Ordinal) || Err.Contains(text, StringComparison.Ordinal);
                }
                Thread.Sleep(40);
            }
            return Out.Contains(text, StringComparison.Ordinal);
        }

        public bool WaitForOutOrErr(string text, int timeoutMs)
        {
            var end = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < end)
            {
                if (Out.Contains(text, StringComparison.Ordinal) || Err.Contains(text, StringComparison.Ordinal)) return true;
                if (Proc.HasExited) return false;
                Thread.Sleep(40);
            }
            return false;
        }

        public bool WaitExit(int timeoutMs)
        {
            try { return Proc.WaitForExit(timeoutMs); } catch { return false; }
        }

        public void Dispose()
        {
            try { if (!Proc.HasExited) Proc.Kill(true); } catch { }
            try { Proc.WaitForExit(3000); } catch { }
            try { Proc.Dispose(); } catch { }
        }
    }

    public readonly record struct HttpResp(int Status, string Body, string Error);

    /// <summary>每次新建连接、禁代理的 HTTP 请求；异常折成 Status=0，不向上抛。</summary>
    public static async Task<HttpResp> HttpSendAsync(string method, string url, byte[]? body = null,
        IEnumerable<KeyValuePair<string, string>>? headers = null, string? bearer = null, int timeoutMs = 6000)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(Math.Min(timeoutMs, 4000)),
                PooledConnectionLifetime = TimeSpan.FromMilliseconds(1),
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            using var req = new HttpRequestMessage(new HttpMethod(method), url);
            if (body != null) req.Content = new ByteArrayContent(body);
            if (headers != null) foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            if (bearer != null) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            using var resp = await client.SendAsync(req);
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            return new HttpResp((int)resp.StatusCode, Encoding.UTF8.GetString(bytes), "");
        }
        catch (Exception ex)
        {
            return new HttpResp(0, "", ex.GetType().Name + ": " + ex.Message);
        }
    }

    public static Task<HttpResp> HttpGetAsync(string url, string? bearer = null) => HttpSendAsync("GET", url, null, null, bearer);

    /// <summary>连 TCP；不设本地绑定。失败抛异常，由调用方记检查。</summary>
    public static async Task<TcpClient> TcpConnectAsync(string host, int port, int timeoutMs = 3000)
    {
        var c = new TcpClient();
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await c.ConnectAsync(host, port, cts.Token);
            return c;
        }
        catch
        {
            c.Dispose();
            throw;
        }
    }

    public static async Task<bool> WaitPortAsync(string host, int port, int timeoutMs)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            try
            {
                using var c = await TcpConnectAsync(host, port, 600);
                return true;
            }
            catch { await Task.Delay(80); }
        }
        return false;
    }

    public static byte[] Header(ulong id, ushort type, ushort flags, uint length)
    {
        var b = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(b.AsSpan(0), id);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(8), type);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(10), flags);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), length);
        return b;
    }

    public static async Task WriteAsync(NetworkStream ns, byte[] data, int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        await ns.WriteAsync(data.AsMemory(), cts.Token);
    }

    /// <summary>读一次（可能拿到多包），超时返回已读字节（可能为空）。</summary>
    public static async Task<byte[]> ReadSomeAsync(NetworkStream ns, int max = 4096, int timeoutMs = 1500)
    {
        var buf = new byte[max];
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            var n = await ns.ReadAsync(buf.AsMemory(), cts.Token);
            if (n <= 0) return Array.Empty<byte>();
            return buf[..n];
        }
        catch (OperationCanceledException) { return Array.Empty<byte>(); }
        catch (IOException) { return Array.Empty<byte>(); }
        catch (SocketException) { return Array.Empty<byte>(); }
        catch (ObjectDisposedException) { return Array.Empty<byte>(); }
    }

    /// <summary>等服务端关连接：读到 EOF/异常返回 true，超时 false。</summary>
    public static async Task<bool> WaitEofAsync(NetworkStream ns, int timeoutMs = 3000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        var buf = new byte[4096];
        while (Environment.TickCount64 < end)
        {
            var left = (int)Math.Max(100, end - Environment.TickCount64);
            using var cts = new CancellationTokenSource(left);
            try
            {
                var n = await ns.ReadAsync(buf.AsMemory(), cts.Token);
                if (n == 0) return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (IOException) { return true; }
            catch (SocketException) { return true; }
            catch (ObjectDisposedException) { return true; }
        }
        return false;
    }

    public static string Show(string s, int max = 900)
    {
        s = s.Replace("\r", "");
        return s.Length <= max ? s : s[..max] + "…";
    }

    public static string Tail(string s, int chars = 600)
    {
        s = s.Replace("\r", "");
        return s.Length <= chars ? s : "…" + s[^chars..];
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));

    public static string SafeFileName(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }
}
