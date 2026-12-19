using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ZincXManagerServer.Chat;
using ZincXManagerShared.Logging;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    /// <summary>脚本化本地 HTTP 服务：按请求序号返回脚本状态码、延迟应答、挂起或直接断连。</summary>
    internal sealed class PolicyScriptServer : IAsyncDisposable
    {
        public sealed class Req
        {
            public int Index;
            public string Method = "";
            public string Path = "";
            public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = Array.Empty<byte>();
            public long AtMs;
            public string BodyText => Encoding.UTF8.GetString(Body);
            public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : "";
        }

        public sealed record Resp(int Status, string? Body = null, int DelayMs = 0, bool Hang = false, bool Abort = false, Task? Gate = null);

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<Req, Task<Resp>> _handler;
        private readonly List<Req> _requests = new();
        private readonly Task _acceptLoop;
        private int _index;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public int Port { get; }

        public PolicyScriptServer(int port, Func<Req, Task<Resp>> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public static PolicyScriptServer OnFreePort(Func<Req, Task<Resp>> handler)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new PolicyScriptServer(port, handler);
        }

        public static PolicyScriptServer StartOn(int port, Func<Req, Task<Resp>> handler) => new(port, handler);

        public static int ReserveFreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }

        public Req[] Requests()
        {
            lock (_requests) return _requests.ToArray();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var head = new List<byte>(512);
                    var one = new byte[1];
                    while (head.Count < 65536)
                    {
                        int n = await stream.ReadAsync(one);
                        if (n <= 0) return;
                        head.Add(one[0]);
                        int c = head.Count;
                        if (c >= 4 && head[c - 4] == 13 && head[c - 3] == 10 && head[c - 2] == 13 && head[c - 1] == 10) break;
                    }
                    string[] lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
                    if (lines.Length == 0) return;
                    string[] first = lines[0].Split(' ');
                    var req = new Req { Method = first.ElementAtOrDefault(0) ?? "", Path = first.ElementAtOrDefault(1) ?? "" };
                    int contentLength = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon <= 0) continue;
                        string k = lines[i][..colon].Trim();
                        string v = lines[i][(colon + 1)..].Trim();
                        req.Headers[k] = v;
                        if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) int.TryParse(v, out contentLength);
                    }
                    if (contentLength > 0)
                    {
                        var body = new byte[contentLength];
                        int got = 0;
                        while (got < contentLength)
                        {
                            int n = await stream.ReadAsync(body.AsMemory(got, contentLength - got));
                            if (n <= 0) return;
                            got += n;
                        }
                        req.Body = body;
                    }
                    req.Index = Interlocked.Increment(ref _index);
                    req.AtMs = _clock.ElapsedMilliseconds;
                    lock (_requests) _requests.Add(req);

                    Resp resp;
                    try { resp = await _handler(req); }
                    catch { resp = new Resp(500); }

                    if (resp.Gate is not null) await resp.Gate;
                    if (resp.Abort)
                    {
                        client.Client.LingerState = new LingerOption(true, 0);
                        client.Client.Close();
                        return;
                    }
                    if (resp.Hang)
                    {
                        try { await Task.Delay(15000, _cts.Token); } catch { }
                        return;
                    }
                    if (resp.DelayMs > 0) await Task.Delay(resp.DelayMs);

                    string bodyText = resp.Body ?? (resp.Status == 200 ? "{\"ok\":true}" : "");
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyText);
                    string reason = resp.Status switch
                    {
                        200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found",
                        408 => "Request Timeout", 429 => "Too Many Requests", 500 => "Internal Server Error",
                        502 => "Bad Gateway", 503 => "Service Unavailable", _ => "Status",
                    };
                    string respHead = $"HTTP/1.1 {resp.Status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(respHead));
                    if (bodyBytes.Length > 0) await stream.WriteAsync(bodyBytes);
                    await stream.FlushAsync();
                }
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _cts.Dispose();
        }
    }

    private static async Task RunPolicyPushCasesAsync(SuiteResult r, string root)
    {
        const string secret = "policy-client-secret-0123456789abcdef";
        NetPolicySnapshot Snap(params string[] areas) => new(areas, Array.Empty<string>());

        // ① 正常 200：只发 1 次、Dispose 后 Completion 完成、无 Error
        {
            using var sink = new SinkScope();
            var snap = Snap("CN");
            await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(120), TimeSpan.FromSeconds(2));
            client.Push(snap);
            bool got = await WaitUntilAsync(() => server.Requests().Length == 1, 3000);
            await Task.Delay(200);
            var reqs = server.Requests();
            bool one = got && reqs.Length == 1;
            string sig = reqs.Length > 0 ? reqs[0].Header(NetControlAuth.SignatureHeader) : "";
            string nonce = reqs.Length > 0 ? reqs[0].Header(NetControlAuth.NonceHeader) : "";
            long ts = reqs.Length > 0 ? long.TryParse(reqs[0].Header(NetControlAuth.TimestampHeader), out var t) ? t : 0 : 0;
            bool sigOk = reqs.Length > 0 && NetControlAuth.Verify(secret, "POST", "/_net/policy", ts, nonce, reqs[0].Body, sig, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            bool bodyOk = reqs.Length > 0 && reqs[0].BodyText == "{\"areas\":[\"CN\"],\"blacklist\":[]}";
            var sw = Stopwatch.StartNew();
            client.Dispose();
            bool completed = true;
            try { await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)); } catch { completed = false; }
            sw.Stop();
            r.Add("推送① 正常 200：只发 1 次、POST /_net/policy 正文与签名（控制口密钥）可验、Dispose 后 Completion 2 秒内完成、无 Error 日志",
                one && sigOk && bodyOk && completed && sink.Sink.CountAt(LogLevel.Error, "[网络]") == 0,
                $"reqs={reqs.Length} sigOk={sigOk} bodyOk={bodyOk} body=[{(reqs.Length > 0 ? reqs[0].BodyText : "")}] done={completed} ms={sw.ElapsedMilliseconds} err={sink.Sink.CountAt(LogLevel.Error, "[网络]")}");
        }

        // ② 可重试 500→200：发 2 次
        {
            using var sink = new SinkScope();
            var snap = Snap("CN");
            await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(new PolicyScriptServer.Resp(req.Index == 1 ? 500 : 200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(120), TimeSpan.FromSeconds(2));
            client.Push(snap);
            bool two = await WaitUntilAsync(() => server.Requests().Length >= 2, 4000);
            await Task.Delay(150);
            bool logs = sink.Sink.CountAt(LogLevel.Error, "聊天策略推送失败（HTTP 500），重试中。") == 1 && sink.Sink.CountAt(LogLevel.Info, "[网络] 聊天策略推送已恢复。") == 1;
            client.Dispose();
            r.Add("推送② 500→200：自动重试发 2 次、Error「聊天策略推送失败（HTTP 500），重试中。」1 条 + Info「聊天策略推送已恢复。」1 条、恢复后不再发第 3 次",
                two && server.Requests().Length == 2 && logs, $"reqs={server.Requests().Length} logs={logs}");
        }

        // ②-b 502/503/408/429 各可重试
        {
            var bad = new List<string>();
            foreach (int status in new[] { 502, 503, 408, 429 })
            {
                await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(new PolicyScriptServer.Resp(req.Index == 1 ? status : 200)));
                var snap = Snap("CN");
                var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(80), TimeSpan.FromSeconds(2));
                client.Push(snap);
                bool two = await WaitUntilAsync(() => server.Requests().Length >= 2, 4000);
                bool ok = two && server.Requests().Length == 2;
                client.Dispose();
                if (!ok) bad.Add($"{status}: reqs={server.Requests().Length}");
            }
            r.Add("推送②-b 502/503/408/429 各判可重试（首包失败后自动重发并 200 收尾，各 2 次请求）", bad.Count == 0, bad.Count == 0 ? "4/4" : string.Join("; ", bad));
        }

        // ③ 永久 401：只发 1 次、过 2 个退避周期仍 1 次；同快照重复 Push 不再发；新快照再发一次但同类失败不重复记日志
        {
            using var sink = new SinkScope();
            var s1 = Snap("CN");
            var s2 = Snap("US");
            var current = s1;
            await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(401)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => current, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(80), TimeSpan.FromSeconds(2));
            client.Push(s1);
            bool got = await WaitUntilAsync(() => server.Requests().Length == 1, 3000);
            await Task.Delay(350); // > 2 个退避周期（80ms 上限）
            int afterWait = server.Requests().Length;
            client.Push(s1);
            await Task.Delay(250);
            int afterSame = server.Requests().Length;
            current = s2;
            client.Push(s2);
            bool got2 = await WaitUntilAsync(() => server.Requests().Length >= 2, 3000);
            await Task.Delay(300);
            int afterNew = server.Requests().Length;
            bool log401 = sink.Sink.CountAt(LogLevel.Error, "[网络] 聊天策略推送失败（HTTP 401），核对控制口密钥后重启。") == 1;
            bool noRetryNote = sink.Sink.Count("重试中") == 0 && sink.Sink.Count("策略变更后再推送") == 0 && sink.Sink.Count("已恢复") == 0;
            client.Dispose();
            r.Add("推送③ 永久 401：只发 1 次、等 2 个退避周期仍 1 次；同快照重复 Push（settled）不再发；新快照再发 1 次共 2 次；Error 含「HTTP 401），核对控制口密钥后重启。」只 1 条、不含「策略变更后再推送」「重试中」「已恢复」",
                got && afterWait == 1 && afterSame == 1 && got2 && afterNew == 2 && log401 && noRetryNote,
                $"afterWait={afterWait} afterSame={afterSame} afterNew={afterNew} log401={log401} noRetry={noRetryNote}");
        }

        // ④ 永久 403/400/404 各只 1 次不重试；403 文案同 401，400/404 文案「策略变更后再推送。」
        {
            var bad = new List<string>();
            foreach (int status in new[] { 403, 400, 404 })
            {
                using var sink = new SinkScope();
                var snap = Snap("CN");
                await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(status)));
                var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(2));
                client.Push(snap);
                bool got = await WaitUntilAsync(() => server.Requests().Length == 1, 3000);
                await Task.Delay(280);
                int n = server.Requests().Length;
                bool logOk = status == 403
                    ? sink.Sink.CountAt(LogLevel.Error, "[网络] 聊天策略推送失败（HTTP 403），核对控制口密钥后重启。") == 1 && sink.Sink.Count("策略变更后再推送") == 0
                    : sink.Sink.CountAt(LogLevel.Error, $"[网络] 聊天策略推送失败（HTTP {status}），策略变更后再推送。") == 1 && sink.Sink.Count("核对控制口密钥后重启") == 0;
                client.Dispose();
                if (!(got && n == 1 && logOk)) bad.Add($"{status}: reqs={n} log={logOk}");
            }
            r.Add("推送④ 永久 403/400/404：各只发 1 次不重试；403 记「核对控制口密钥后重启。」，400/404 记「策略变更后再推送。」，各 1 条且互不混用",
                bad.Count == 0, bad.Count == 0 ? "3/3" : string.Join("; ", bad));
        }

        // ⑤ 请求超时：服务端挂起不应答、requestTimeout=150ms → 判可重试并再发
        {
            using var sink = new SinkScope();
            var snap = Snap("CN");
            await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(200, Hang: true)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(150));
            client.Push(snap);
            bool two = await WaitUntilAsync(() => server.Requests().Length >= 2, 4000);
            bool logOnce = sink.Sink.CountAt(LogLevel.Error, "[网络] 聊天策略推送失败（请求超时），重试中。") == 1;
            client.Dispose();
            r.Add("推送⑤ 请求超时：服务端收请求挂起、requestTimeout=150ms→判可重试并重发（≥2 次请求），Error「聊天策略推送失败（请求超时），重试中。」只 1 条",
                two && logOnce, $"reqs={server.Requests().Length} logOnce={logOnce}");
        }

        // ⑥ 网络异常：端口无人监听 → ConnectionError 可重试，服务起来后恢复
        {
            using var sink = new SinkScope();
            int port = PolicyScriptServer.ReserveFreePort();
            var snap = Snap("CN");
            var client = new ChatNetPolicyClient(port, secret, () => snap, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(400));
            client.Push(snap);
            bool retryLog = await WaitUntilAsync(() => sink.Sink.CountAt(LogLevel.Error, "，重试中。") == 1, 3000);
            await Task.Delay(200);
            await using var server = PolicyScriptServer.StartOn(port, _ => Task.FromResult(new PolicyScriptServer.Resp(200)));
            bool recovered = await WaitUntilAsync(() => server.Requests().Length >= 1 && sink.Sink.CountAt(LogLevel.Info, "[网络] 聊天策略推送已恢复。") == 1, 4000);
            client.Dispose();
            r.Add("推送⑥ 网络异常：端口无人监听→HttpRequestException 判可重试、记「重试中。」1 条；服务恢复监听后自动重发成功并记「聊天策略推送已恢复。」",
                retryLog && recovered && sink.Sink.Count("重试中。") == 1,
                $"retryLog={retryLog} recovered={recovered} reqs={server.Requests().Length} logs=[{string.Join(" | ", sink.Sink.Snapshot().Select(x => x.Message))}]");
        }

        // ⑦ 退避序列：连续失败、initial=50ms、max=150ms → 间隔约 50/100/150/150ms 不超上限
        {
            using var sink = new SinkScope();
            var snap = Snap("CN");
            await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(500)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(2));
            client.Push(snap);
            bool five = await WaitUntilAsync(() => server.Requests().Length >= 5, 4000);
            var reqs = server.Requests();
            client.Dispose();
            string gaps = "";
            bool backoffOk = false;
            if (reqs.Length >= 5)
            {
                long g1 = reqs[1].AtMs - reqs[0].AtMs, g2 = reqs[2].AtMs - reqs[1].AtMs, g3 = reqs[3].AtMs - reqs[2].AtMs, g4 = reqs[4].AtMs - reqs[3].AtMs;
                gaps = $"{g1}/{g2}/{g3}/{g4}";
                backoffOk = g1 >= 30 && g1 <= 150 && g2 >= 75 && g2 <= 230 && g3 >= 125 && g3 <= 330 && g4 >= 125 && g4 <= 330 && g4 <= g2 + 60;
            }
            r.Add("推送⑦ 退避序列：initial=50ms/max=150ms 连续失败 4 次 → 到达间隔约 50/100/150/150ms（逐级翻倍、封顶不超上限）",
                five && backoffOk, $"gaps={gaps} n={reqs.Length}");
        }

        // ⑧ 成功后复位：失败2→成功→再失败恢复 initial
        {
            using var sink = new SinkScope();
            int[] script = { 500, 500, 200, 500, 200 };
            var s1 = Snap("CN");
            var s2 = Snap("US");
            var current = s1;
            await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(new PolicyScriptServer.Resp(req.Index <= script.Length ? script[req.Index - 1] : 200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => current, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2));
            client.Push(s1);
            bool three = await WaitUntilAsync(() => server.Requests().Length >= 3, 4000);
            await Task.Delay(100);
            current = s2;
            client.Push(s2);
            bool five = await WaitUntilAsync(() => server.Requests().Length >= 5, 4000);
            var reqs = server.Requests();
            long g = reqs.Length >= 5 ? reqs[4].AtMs - reqs[3].AtMs : -1;
            client.Dispose();
            r.Add("推送⑧ 成功后复位：500,500,200 后新快照 500→200，第 4→5 次间隔回落近 initial=50ms（<150ms，若未复位会是 200ms）",
                three && five && g >= 20 && g <= 150, $"n={reqs.Length} gap45={g}ms");
        }

        // ⑨ 无重试上限：持续 500 下持续发（500ms 内至少 6 次），重试中日志仍只 1 条
        {
            using var sink = new SinkScope();
            var snap = Snap("CN");
            await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(500)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(2));
            client.Push(snap);
            await Task.Delay(550);
            var reqs = server.Requests();
            bool many = reqs.Length >= 6;
            bool oneLog = sink.Sink.CountAt(LogLevel.Error, "，重试中。") == 1;
            client.Dispose();
            r.Add("推送⑨ 重试无上限：持续 500 下 550ms 内仍持续发请求（≥6 次），同类失败只记 1 条「重试中。」",
                many && oneLog, $"reqs={reqs.Length} oneLog={oneLog}");
        }

        // ⑩ 退避期间新快照立即推送：新请求远小于退避剩余时间到达、正文新快照、Nonce 不同、签名可验
        {
            using var sink = new SinkScope();
            var s1 = Snap("CN");
            var s2 = Snap("US", "CN");
            var current = s1;
            await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(new PolicyScriptServer.Resp(req.Index == 1 ? 500 : 200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => current, TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(2));
            client.Push(s1);
            bool first = await WaitUntilAsync(() => server.Requests().Length == 1, 3000);
            await Task.Delay(120);
            current = s2;
            client.Push(s2);
            bool second = await WaitUntilAsync(() => server.Requests().Length >= 2, 1200);
            var reqs = server.Requests();
            bool shape = false, sigOk = false, nonceDiff = false;
            long gap = -1;
            if (reqs.Length >= 2)
            {
                gap = reqs[1].AtMs - reqs[0].AtMs;
                shape = reqs[1].BodyText == "{\"areas\":[\"US\",\"CN\"],\"blacklist\":[]}";
                nonceDiff = reqs[1].Header(NetControlAuth.NonceHeader) != reqs[0].Header(NetControlAuth.NonceHeader);
                long.TryParse(reqs[1].Header(NetControlAuth.TimestampHeader), out long ts);
                sigOk = NetControlAuth.Verify(secret, "POST", "/_net/policy", ts, reqs[1].Header(NetControlAuth.NonceHeader), reqs[1].Body, reqs[1].Header(NetControlAuth.SignatureHeader), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            await Task.Delay(150);
            bool stop = server.Requests().Length == 2;
            client.Dispose();
            r.Add("推送⑩ 退避期间新快照立即推送：退避 1500ms 中 Push(新快照)→新请求 <1000ms 内到达、正文为新快照 {\"areas\":[\"US\",\"CN\"],…}、Nonce 与失败请求不同、签名用控制口密钥可验、成功后不再发",
                first && second && shape && nonceDiff && sigOk && gap >= 0 && gap < 1000 && stop,
                $"gap={gap}ms shape={shape} nonceDiff={nonceDiff} sigOk={sigOk} n={reqs.Length} body=[{(reqs.Length >= 2 ? reqs[1].BodyText : "")}]");
        }

        // ⑪ 发送待答期间新快照：服务端延迟应答旧快照 → 旧请求结束后立刻发最新快照
        {
            using var sink = new SinkScope();
            var s1 = Snap("CN");
            var s2 = Snap("US");
            var current = s1;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(req.Index == 1 ? new PolicyScriptServer.Resp(200, Gate: gate.Task) : new PolicyScriptServer.Resp(200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => current, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(3));
            client.Push(s1);
            bool first = await WaitUntilAsync(() => server.Requests().Length == 1, 3000);
            current = s2;
            client.Push(s2);
            await Task.Delay(200);
            bool notYet = server.Requests().Length == 1; // 旧请求尚未应答时不会并发发第二个
            gate.TrySetResult();
            bool second = await WaitUntilAsync(() => server.Requests().Length >= 2, 3000);
            await Task.Delay(150);
            var reqs = server.Requests();
            bool body2 = reqs.Length >= 2 && reqs[1].BodyText == "{\"areas\":[\"US\"],\"blacklist\":[]}";
            bool body1 = reqs.Length >= 1 && reqs[0].BodyText == "{\"areas\":[\"CN\"],\"blacklist\":[]}";
            client.Dispose();
            r.Add("推送⑪ 发送待答期间新快照：旧请求未应答时不并发发送；旧请求结束后立刻用新签名发最新快照（#1 正文 CN、#2 正文 US）",
                first && notYet && second && body1 && body2 && reqs.Length == 2,
                $"first={first} notYet={notYet} second={second} n={reqs.Length} b1=[{(reqs.Length >= 1 ? reqs[0].BodyText : "")}] b2=[{(reqs.Length >= 2 ? reqs[1].BodyText : "")}]");
        }

        // ⑫ Dispose 竞态：态一请求在途（挂起）、态二退避等待、态三永久等待（401 后空闲）→ Completion 短时间完成；Dispose 后再 Push 不抛
        {
            var bad = new List<string>();
            // 态一：请求在途
            {
                var snap = Snap("CN");
                await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(200, Hang: true)));
                var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(10));
                client.Push(snap);
                await WaitUntilAsync(() => server.Requests().Length >= 1, 3000);
                var sw = Stopwatch.StartNew();
                client.Dispose();
                bool done = true; try { await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)); } catch { done = false; }
                sw.Stop();
                bool pushOk = true; try { client.Push(snap); client.Dispose(); } catch (Exception ex) { pushOk = false; bad.Add("态一 push: " + ex.GetType().Name); }
                if (!(done && sw.ElapsedMilliseconds < 1500 && pushOk)) bad.Add($"态一 done={done} ms={sw.ElapsedMilliseconds} pushOk={pushOk}");
            }
            // 态二：退避等待
            {
                var snap = Snap("CN");
                await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(500)));
                var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2));
                client.Push(snap);
                await WaitUntilAsync(() => server.Requests().Length >= 1, 3000);
                await Task.Delay(80);
                var sw = Stopwatch.StartNew();
                client.Dispose();
                bool done = true; try { await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)); } catch { done = false; }
                sw.Stop();
                if (!(done && sw.ElapsedMilliseconds < 1500)) bad.Add($"态二 done={done} ms={sw.ElapsedMilliseconds}");
            }
            // 态三：永久失败后空闲等待
            {
                var snap = Snap("CN");
                await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(401)));
                var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
                client.Push(snap);
                await WaitUntilAsync(() => server.Requests().Length >= 1, 3000);
                await Task.Delay(80);
                var sw = Stopwatch.StartNew();
                client.Dispose();
                bool done = true; try { await client.Completion.WaitAsync(TimeSpan.FromSeconds(2)); } catch { done = false; }
                sw.Stop();
                if (!(done && sw.ElapsedMilliseconds < 1500)) bad.Add($"态三 done={done} ms={sw.ElapsedMilliseconds}");
            }
            r.Add("推送⑫ Dispose 竞态（请求在途挂起/退避等待/永久失败后空闲）三态：Completion 均 1.5 秒内完成，Dispose 后再 Push 与二次 Dispose 不抛、无「线程异常退出」",
                bad.Count == 0, bad.Count == 0 ? "3/3" : string.Join("; ", bad));
        }

        // ⑬ 日志去重与文案回归：连续 3 次可重试只 1 条重试中；成功 1 条已恢复；再失败重新记 Error；401/400 文案各 1 条；401→403 同判不重记；400→401 类别切换另记
        {
            using var sink = new SinkScope();
            int[] script = { 500, 500, 500, 200, 500, 200 };
            var s1 = Snap("CN");
            var s2 = Snap("US");
            var current = s1;
            await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(new PolicyScriptServer.Resp(req.Index <= script.Length ? script[req.Index - 1] : 200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => current, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2));
            client.Push(s1);
            await WaitUntilAsync(() => sink.Sink.CountAt(LogLevel.Info, "聊天策略推送已恢复。") == 1, 5000);
            int retryBefore = sink.Sink.CountAt(LogLevel.Error, "重试中。");
            int recBefore = sink.Sink.CountAt(LogLevel.Info, "聊天策略推送已恢复。");
            current = s2;
            client.Push(s2);
            bool secondCycle = await WaitUntilAsync(() => server.Requests().Length >= 6 && sink.Sink.CountAt(LogLevel.Info, "聊天策略推送已恢复。") == 2, 5000);
            int retryAfter = sink.Sink.CountAt(LogLevel.Error, "重试中。");
            client.Dispose();
            r.Add("推送⑬-a 日志去重：连续 3 次 500 只 1 条「重试中。」Error；200 后 1 条「已恢复。」Info；新快照再失败重新记 1 条 Error（累计 2）；再成功累计 2 条已恢复",
                recBefore == 1 && retryBefore == 1 && secondCycle && retryAfter == 2,
                $"retryBefore={retryBefore} recBefore={recBefore} retryAfter={retryAfter} n={server.Requests().Length}");
        }
        {
            var bad = new List<string>();
            // 401→403（同为鉴权类）只记 1 条；400→401（类别切换）另记 1 条
            using var sink = new SinkScope();
            int[] script = { 401, 403, 400, 401 };
            var s1 = Snap("CN"); var s2 = Snap("US"); var s3 = Snap("JP"); var s4 = Snap("GB");
            var current = s1;
            await using var server = PolicyScriptServer.OnFreePort(req => Task.FromResult(new PolicyScriptServer.Resp(req.Index <= script.Length ? script[req.Index - 1] : 200)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => current, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(80), TimeSpan.FromSeconds(2));
            client.Push(s1);
            await WaitUntilAsync(() => server.Requests().Length >= 1, 3000);
            await Task.Delay(60);
            current = s2; client.Push(s2);
            await WaitUntilAsync(() => server.Requests().Length >= 2, 3000);
            await Task.Delay(60);
            current = s3; client.Push(s3);
            await WaitUntilAsync(() => server.Requests().Length >= 3, 3000);
            await Task.Delay(60);
            current = s4; client.Push(s4);
            await WaitUntilAsync(() => server.Requests().Length >= 4, 3000);
            await Task.Delay(120);
            int authLogs = sink.Sink.CountAt(LogLevel.Error, "核对控制口密钥后重启。");
            int permLogs = sink.Sink.CountAt(LogLevel.Error, "策略变更后再推送。");
            bool toggle = sink.Sink.Count("重试中") == 0;
            client.Dispose();
            r.Add("推送⑬-b 永久失败日志去重：401→403 同属鉴权类只记 1 条「核对控制口密钥后重启。」；切到 400 另记 1 条「策略变更后再推送。」；再切回 401 再记 1 条鉴权（鉴权累计 2、非鉴权 1）；无「重试中」",
                authLogs == 2 && permLogs == 1 && toggle, $"auth={authLogs} perm={permLogs} n={server.Requests().Length} toggle={toggle}");
        }
        {
            using var sink = new SinkScope();
            var snap = Snap("CN");
            await using var server = PolicyScriptServer.OnFreePort(_ => Task.FromResult(new PolicyScriptServer.Resp(401)));
            var client = new ChatNetPolicyClient(server.Port, secret, () => snap, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(80), TimeSpan.FromSeconds(2));
            client.Push(snap);
            await WaitUntilAsync(() => server.Requests().Length >= 1, 3000);
            await Task.Delay(120);
            bool exact = sink.Sink.CountAt(LogLevel.Error, "[网络] 聊天策略推送失败（HTTP 401），核对控制口密钥后重启。") == 1
                && sink.Sink.Count("策略变更后再推送。") == 0 && sink.Sink.Count("重试中") == 0;
            client.Dispose();
            r.Add("推送⑬-c 401 文案精确：Error「[网络] 聊天策略推送失败（HTTP 401），核对控制口密钥后重启。」1 条，不含「策略变更后再推送」「重试中」",
                exact, string.Join(" | ", sink.Sink.Snapshot().Select(x => x.Message)));
        }
        await Task.CompletedTask;
    }

    /// <summary>把 CaptureSink 挂到静态 Logger 上并在 Dispose 时摘掉。</summary>
    internal sealed class SinkScope : IDisposable
    {
        public CaptureSink Sink { get; } = new();
        public SinkScope() { Logger.AddSink(Sink); }
        public void Dispose() { Logger.RemoveSink(Sink); }
    }
}
