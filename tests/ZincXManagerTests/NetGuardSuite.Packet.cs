using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using ZincXManagerChat;
using ZincXManagerShared.Network;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

/// <summary>手动推进的时钟：ReplayCache 用 GetUtcNow，限频闸门用 GetTimestamp/GetElapsedTime。</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private long _ticks;
    private readonly DateTimeOffset _origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public ManualTimeProvider(long unixSeconds) => _ticks = unixSeconds * TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
    public override long GetTimestamp() => _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public void SetUnixSeconds(long unixSeconds) => _ticks = unixSeconds * TimeSpan.TicksPerSecond;
    public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
}

/// <summary>可脚本化的读流：Push 投喂字节（可设每片最大字节数），Complete 表示 EOF，Fail 注入 IO 异常，未就绪时挂起并响应取消。</summary>
internal sealed class FeedStream : Stream
{
    private readonly object _gate = new();
    private readonly Queue<byte> _buf = new();
    private readonly SemaphoreSlim _signal = new(0);
    private Exception? _error;
    private bool _eof;
    private long _delivered;

    public int MaxChunk { get; set; } = int.MaxValue;
    public int DelayBeforeFirstByteMs { get; set; }
    private bool _delayed;
    public long Delivered => Interlocked.Read(ref _delivered);
    public int Pending { get { lock (_gate) return _buf.Count; } }

    public void Push(byte[] data)
    {
        lock (_gate) { foreach (byte b in data) _buf.Enqueue(b); }
        _signal.Release();
    }

    public void Push(ReadOnlySpan<byte> data) => Push(data.ToArray());

    public void Complete()
    {
        lock (_gate) _eof = true;
        _signal.Release();
    }

    public void Fail(Exception error)
    {
        lock (_gate) _error = error;
        _signal.Release();
    }

    private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (DelayBeforeFirstByteMs > 0 && !_delayed)
        {
            _delayed = true;
            await Task.Delay(DelayBeforeFirstByteMs, ct).ConfigureAwait(false);
        }
        while (true)
        {
            bool hasData;
            lock (_gate)
            {
                if (_buf.Count > 0)
                {
                    int n = Math.Min(Math.Min(_buf.Count, buffer.Length), MaxChunk);
                    for (int i = 0; i < n; i++) buffer.Span[i] = _buf.Dequeue();
                    Interlocked.Add(ref _delivered, n);
                    hasData = true;
                    int left = _buf.Count;
                    if (left > 0) _signal.Release();
                    return n;
                }
                if (_error is not null) throw _error;
                if (_eof) return 0;
                hasData = false;
            }
            _ = hasData;
            await _signal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => await ReadCoreAsync(buffer, cancellationToken).ConfigureAwait(false);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadCoreAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count)
        => ReadCoreAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
    public override int Read(Span<byte> buffer)
    {
        var tmp = new byte[buffer.Length];
        int n = ReadCoreAsync(tmp, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        tmp.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

public static partial class NetGuardSuite
{
    // ------------------------------------------------------------------ 套件 50 纯逻辑段二：读包超时/分配、拒绝日志限频、控制口重放缓存

    private static async Task RunUnit2Async(SuiteResult r, string root)
    {
        await RunPacketTimeoutCasesAsync(r, root);
        RunRejectionGateCases(r);
        RunReplayCacheCases(r);
    }

    private static async Task RunPacketTimeoutCasesAsync(SuiteResult r, string root)
    {
        static byte[] Header(ulong id, ushort type, uint len) => NetGuardKit.Header(id, type, 0, len);
        byte[] samplePayload = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        byte[] samplePacket = Header(0x11, 0x22, (uint)samplePayload.Length).Concat(samplePayload).ToArray();
        var readTimeout = TimeSpan.FromMilliseconds(200);

        // ① 首字节到达前不计时：readTimeout=150ms，延迟 400ms 才发完整包仍应成功。
        {
            var feed = new FeedStream();
            _ = Task.Run(async () => { await Task.Delay(400); feed.Push(samplePacket); });
            Exception? ex = null;
            Packet? got = null;
            try { got = await Packet.ReadAsync(feed, TimeSpan.FromMilliseconds(150), CancellationToken.None); }
            catch (Exception e) { ex = e; }
            r.Add("读包①首字节前不计时：readTimeout=150ms、延迟 400ms 发完整包→成功",
                ex is null && got is not null && got.Id == 0x11 && got.Type == 0x22 && got.Data.Length == samplePayload.Length,
                ex is null ? $"len={got?.Data.Length}" : ex.GetType().Name + ": " + ex.Message);
        }

        // ② 包头中途停顿超时：只发 1 字节后挂起，readTimeout=200ms → 约 200ms 抛 PacketReadTimeoutException（是 TimeoutException）。
        {
            var feed = new FeedStream();
            feed.Push(new[] { samplePacket[0] });
            var sw = Stopwatch.StartNew();
            Exception? ex = null;
            try { await Packet.ReadAsync(feed, readTimeout, CancellationToken.None); }
            catch (Exception e) { ex = e; }
            sw.Stop();
            r.Add("读包②包头中途停顿：只发 1 字节挂起，readTimeout=200ms → 约 200ms 抛 PacketReadTimeoutException（TimeoutException 子类）",
                ex is PacketReadTimeoutException && ex is TimeoutException && sw.ElapsedMilliseconds >= 120 && sw.ElapsedMilliseconds < 2000,
                $"ex={ex?.GetType().Name} elapsed={sw.ElapsedMilliseconds}ms msg={ex?.Message}");
        }

        // ③ 头+负载共用总时限：合法头声明 4096 字节，每 80ms 送 64 字节，readTimeout=300ms → 必须超时且远早于收完。
        {
            var feed = new FeedStream();
            byte[] big = Header(0x33, 0x44, 4096);
            feed.Push(big);
            var sender = Task.Run(async () =>
            {
                try
                {
                    byte[] chunk = new byte[64];
                    for (int sent = 0; sent < 4096; sent += 64)
                    {
                        await Task.Delay(80);
                        feed.Push(chunk);
                    }
                }
                catch { }
            });
            var sw = Stopwatch.StartNew();
            Exception? ex = null;
            try { await Packet.ReadAsync(feed, TimeSpan.FromMilliseconds(300), CancellationToken.None); }
            catch (Exception e) { ex = e; }
            sw.Stop();
            r.Add("读包③头+负载共用总时限：合法头声明 4096 字节、每 80ms 送 64 字节、readTimeout=300ms → 超时且远早于收完",
                ex is PacketReadTimeoutException && sw.ElapsedMilliseconds >= 220 && sw.ElapsedMilliseconds < 2500 && feed.Delivered < 4096,
                $"ex={ex?.GetType().Name} elapsed={sw.ElapsedMilliseconds}ms delivered={feed.Delivered}/4096");
            feed.Complete();
            try { await sender.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        // ④ 外部取消不误判超时：首字节后、超时前取消；首字节前取消。
        {
            var feed = new FeedStream();
            feed.Push(new[] { samplePacket[0] });
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(150);
            var sw = Stopwatch.StartNew();
            Exception? ex = null;
            try { await Packet.ReadAsync(feed, TimeSpan.FromSeconds(5), cts.Token); }
            catch (Exception e) { ex = e; }
            r.Add("读包④-a 外部取消（首字节后、超时前）→ OperationCanceledException 而非 PacketReadTimeoutException",
                ex is OperationCanceledException && ex is not PacketReadTimeoutException && sw.ElapsedMilliseconds < 2000,
                $"ex={ex?.GetType().Name} elapsed={sw.ElapsedMilliseconds}ms msg={ex?.Message}");

            var feed2 = new FeedStream();
            using var cts2 = new CancellationTokenSource(150);
            var sw2 = Stopwatch.StartNew();
            Exception? ex2 = null;
            try { await Packet.ReadAsync(feed2, TimeSpan.FromSeconds(5), cts2.Token); }
            catch (Exception e) { ex2 = e; }
            r.Add("读包④-b 外部取消（首字节前）→ OperationCanceledException 而非 PacketReadTimeoutException",
                ex2 is OperationCanceledException && ex2 is not PacketReadTimeoutException && sw2.ElapsedMilliseconds < 2000,
                $"ex={ex2?.GetType().Name} elapsed={sw2.ElapsedMilliseconds}ms msg={ex2?.Message}");
        }

        // ⑤ 零负载 length=0 → Data 非 null 长度 0，紧接第二包能正确读。
        {
            byte[] second = Header(0x55, 0x66, 3).Concat(Encoding.ASCII.GetBytes("xyz")).ToArray();
            using var ms = new MemoryStream(Header(0x01, 0x02, 0).Concat(second).ToArray());
            try
            {
                var p1 = await Packet.ReadAsync(ms, TimeSpan.FromSeconds(5), CancellationToken.None);
                var p2 = await Packet.ReadAsync(ms, TimeSpan.FromSeconds(5), CancellationToken.None);
                r.Add("读包⑤零负载 length=0 → Data 非 null 长度 0，紧接第二包正确读",
                    p1.Data is not null && p1.Data.Length == 0 && p1.Length == 0 && p1.Id == 0x01 && p2.Id == 0x55 && p2.Type == 0x66
                    && Encoding.ASCII.GetString(p2.Data) == "xyz" && ms.Position == ms.Length,
                    $"p1.Data={(p1.Data is null ? "null" : "len" + p1.Data.Length)} p2={Encoding.ASCII.GetString(p2.Data)} pos={ms.Position}/{ms.Length}");
            }
            catch (Exception ex) { r.Add("读包⑤零负载 length=0 → Data 非 null 长度 0，紧接第二包正确读", false, ex.GetType().Name + ": " + ex.Message); }
        }

        // ⑥ 每次最多返回 1 字节的流 → 分片读取头与负载正确。
        {
            var feed = new FeedStream { MaxChunk = 1 };
            feed.Push(samplePacket);
            try
            {
                var p = await Packet.ReadAsync(feed, TimeSpan.FromSeconds(5), CancellationToken.None);
                r.Add("读包⑥每次最多返回 1 字节的流 → 分片读取头与负载正确",
                    p.Id == 0x11 && p.Type == 0x22 && p.Data.SequenceEqual(samplePayload) && feed.Delivered == samplePacket.Length,
                    $"id={p.Id} type={p.Type} len={p.Data.Length} delivered={feed.Delivered}/{samplePacket.Length}");
            }
            catch (Exception ex) { r.Add("读包⑥每次最多返回 1 字节的流 → 分片读取头与负载正确", false, ex.GetType().Name + ": " + ex.Message); }
        }

        // ⑦ 声明超上限只发 16 字节头 → 立即 PacketPayloadTooLargeException，不等负载。
        {
            var feed = new FeedStream();
            feed.Push(Header(0x77, 0x88, 10485761));
            var sw = Stopwatch.StartNew();
            Exception? ex = null;
            try { await Packet.ReadAsync(feed, TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch (Exception e) { ex = e; }
            sw.Stop();
            r.Add("读包⑦声明超上限只发 16 字节头 → 立即 PacketPayloadTooLargeException，不等负载",
                ex is PacketPayloadTooLargeException pe && pe.DeclaredLength == 10485761 && sw.ElapsedMilliseconds < 1000,
                $"ex={ex?.GetType().Name} declared={(ex as PacketPayloadTooLargeException)?.DeclaredLength} elapsed={sw.ElapsedMilliseconds}ms");
        }

        // ⑧ 增量分配：合法头声明 10MiB 只发 1 字节后挂起（readTimeout=200ms），分配增量 < 3MiB。
        {
            // 预热异步读包路径，避免 JIT/首次静态初始化记到测量里。
            for (int i = 0; i < 3; i++)
            {
                var warm = new FeedStream();
                warm.Push(samplePacket);
                _ = await Packet.ReadAsync(warm, TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            var feed = new FeedStream();
            feed.Push(Header(0x99, 0xAA, 10485760));
            feed.Push(new byte[] { 0x01 });
            long before = GC.GetTotalAllocatedBytes(false);
            Exception? ex = null;
            try { await Packet.ReadAsync(feed, readTimeout, CancellationToken.None); }
            catch (Exception e) { ex = e; }
            long delta = GC.GetTotalAllocatedBytes(false) - before;
            r.Add("读包⑧声明 10MiB 只发 1 字节后超时 → 分配增量 < 3MiB（不按声明长度预分配）",
                ex is PacketReadTimeoutException && delta < 3L * 1024 * 1024,
                $"ex={ex?.GetType().Name} allocDelta={delta / 1024}KiB 上限=3072KiB");
        }

        // ⑨ EOF：头不足/负载不足分别 EndOfStreamException，不误报超时或 OCE。
        {
            var feed = new FeedStream();
            feed.Push(Header(1, 2, 0).Take(8).ToArray());
            feed.Complete();
            Exception? ex = null;
            try { await Packet.ReadAsync(feed, TimeSpan.FromSeconds(2), CancellationToken.None); }
            catch (Exception e) { ex = e; }
            r.Add("读包⑨-a 头不足 EOF → EndOfStreamException（非超时/OCE）",
                ex is EndOfStreamException && ex is not PacketReadTimeoutException && ex is not OperationCanceledException,
                ex?.GetType().Name + ": " + ex?.Message);

            var feed2 = new FeedStream();
            feed2.Push(Header(3, 4, 100));
            feed2.Push(Enumerable.Repeat((byte)0x5A, 10).ToArray());
            feed2.Complete();
            var sw = Stopwatch.StartNew();
            Exception? ex2 = null;
            try { await Packet.ReadAsync(feed2, TimeSpan.FromSeconds(2), CancellationToken.None); }
            catch (Exception e) { ex2 = e; }
            sw.Stop();
            r.Add("读包⑨-b 负载不足 EOF → EndOfStreamException（非超时/OCE，不等到超时）",
                ex2 is EndOfStreamException && ex2 is not PacketReadTimeoutException && ex2 is not OperationCanceledException && sw.ElapsedMilliseconds < 1000,
                $"{ex2?.GetType().Name}: {ex2?.Message} elapsed={sw.ElapsedMilliseconds}ms");
        }
    }

    // ------------------------------------------------------------------ 拒绝日志 1 秒限频闸门（可控时钟）

    private static void RunRejectionGateCases(SuiteResult r)
    {
        {
            long t = 0;
            var gate = new RejectionLogGate(() => t);
            var seq = new List<string>();
            bool first = gate.TryRecord(out long s0); seq.Add($"{first},{s0}");
            t = 100; bool d1 = gate.TryRecord(out long s1); seq.Add($"{d1},{s1}");
            t = 999; bool d2 = gate.TryRecord(out long s2); seq.Add($"{d2},{s2}");
            t = 1000; bool a = gate.TryRecord(out long s3); seq.Add($"{a},{s3}");
            bool d3 = gate.TryRecord(out long s4); seq.Add($"{d3},{s4}");
            t = 2000; bool b = gate.TryRecord(out long s5); seq.Add($"{b},{s5}");
            string got = string.Join(" ", seq);
            r.Add("限频闸门 可控时钟窗口序列：t=0 true,0；t=100/999 false,0；t=1000 true,2；同刻再调 false,0；t=2000 true,1",
                got == "True,0 False,0 False,0 True,2 False,0 True,1", got);
        }
        {
            // 尾数语义：窗口内被抑制的条数只在下一条放行记录上带出，没有下一条拒绝就留在计数里（不主动补记）。
            long t = 0;
            var gate = new RejectionLogGate(() => t);
            bool f0 = gate.TryRecord(out long p0);
            t = 10; gate.TryRecord(out _);
            t = 20; gate.TryRecord(out _);
            t = 5000; // 跨好几个窗口但没有新的拒绝
            bool idle = gate.TryRecord(out long idleSuppressed); // 首条来自上一窗口的 2 条尾数
            t = 6000;
            bool next = gate.TryRecord(out long nextSuppressed);
            r.Add("限频闸门 尾数语义：窗口内 2 条被抑制后无新拒绝不主动补记；下一条放行时带出 2，再下一条从 0 起",
                f0 && p0 == 0 && idle && idleSuppressed == 2 && next && nextSuppressed == 0,
                $"f0={f0},{p0} idle={idle},{idleSuppressed} next={next},{nextSuppressed}");
        }
        {
            long t = 7000;
            var gate = new RejectionLogGate(() => t);
            int allowed = 0, rejected = 0;
            long reportedSuppressed = -1;
            var tasks = Enumerable.Range(0, 1000).Select(_ => Task.Run(() =>
            {
                if (gate.TryRecord(out long sup))
                {
                    Interlocked.Increment(ref allowed);
                    Interlocked.Exchange(ref reportedSuppressed, sup);
                }
                else Interlocked.Increment(ref rejected);
            })).ToArray();
            Task.WaitAll(tasks);
            t = 8000;
            bool nextWindow = gate.TryRecord(out long carry);
            r.Add("限频闸门 并发：1000 次同一窗口恰 1 次放行、999 次抑制；下一窗口首条 true 且尾数 999",
                allowed == 1 && rejected == 999 && reportedSuppressed == 0 && nextWindow && carry == 999,
                $"allowed={allowed} rejected={rejected} carry={carry}");
        }
    }

    // ------------------------------------------------------------------ 控制口重放缓存（FakeTimeProvider）

    private static void RunReplayCacheCases(SuiteResult r)
    {
        const long T = 1790000000;
        static string N(char c, int n = 32) => new string(c, n);

        // ① 首次 true、窗口内同 nonce 再 false。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 8);
            bool a = cache.TryRemember(N('a'), T);
            bool b = cache.TryRemember(N('a'), T);
            r.Add("重放①首次 true、窗口内同 nonce 再 false", a && !b, $"first={a} second={b}");
        }

        // ② 截止秒：now=T、ts=T-100 登记，now=T+300 同 nonce 仍 false；now=T+301 该 ts 出窗口返回 false。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 8);
            bool reg = cache.TryRemember(N('b'), T - 100);
            clock.SetUnixSeconds(T + 300);
            bool stillDup = cache.TryRemember(N('b'), T - 100);
            clock.SetUnixSeconds(T + 301);
            bool outOfWindow = cache.TryRemember(N('b'), T - 100);
            bool freshNonceSameWindowAllowed = cache.TryRemember(N('c'), T + 1);
            bool oldNonceReusableAfterExpiry = cache.TryRemember(N('b'), T + 1);
            r.Add("重放②截止秒：ts=T-100、now=T+300 重复仍 false；now=T+301 该 ts 出窗口 false（旧项已清，新 ts 同 nonce 可再登记）",
                reg && !stillDup && !outOfWindow && freshNonceSameWindowAllowed && oldNonceReusableAfterExpiry,
                $"reg={reg} dupAtT300={stillDup} outOfWindowAtT301={outOfWindow} fresh={freshNonceSameWindowAllowed} reuse={oldNonceReusableAfterExpiry}");
        }

        // ③ 过期清理：capacity=1；capacity=2。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 1);
            bool a = cache.TryRemember(N('a'), T);
            clock.SetUnixSeconds(T + 300);
            bool bFull = cache.TryRemember(N('b'), T + 300);
            clock.SetUnixSeconds(T + 301);
            bool bAfterClear = cache.TryRemember(N('b'), T + 300);
            r.Add("重放③-a capacity=1：A@T 登记 → T+300 新 B false（满且 A 未过截止）→ T+301 B true（A 已清）",
                a && !bFull && bAfterClear, $"a={a} bAt300={bFull} bAt301={bAfterClear}");

            var clock2 = new ManualTimeProvider(T);
            var cache2 = new NetControlReplayCache(clock2, 2);
            bool a2 = cache2.TryRemember(N('a'), T);
            clock2.SetUnixSeconds(T + 300);
            bool b2 = cache2.TryRemember(N('b'), T + 300);
            bool c2Full = cache2.TryRemember(N('c'), T + 300);
            clock2.SetUnixSeconds(T + 301);
            bool c2 = cache2.TryRemember(N('c'), T + 301);
            bool b2Again = cache2.TryRemember(N('b'), T + 300);
            r.Add("重放③-b capacity=2：A@T、T+300 B 均 true，再 C 满 false；T+301 A 过期后 C true，B 重复仍 false",
                a2 && b2 && !c2Full && c2 && !b2Again, $"a={a2} b={b2} cFull={c2Full} c300={c2} bDup={b2Again}");
        }

        // ④ 未来时间戳 ts=now+300 → 截止 ts+300；T+600 重复仍 false；T+601 旧项清理且窗口拒。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 8);
            bool reg = cache.TryRemember(N('f'), T + 300);
            clock.SetUnixSeconds(T + 600);
            bool dupAt600 = cache.TryRemember(N('f'), T + 300);
            clock.SetUnixSeconds(T + 601);
            bool windowReject = cache.TryRemember(N('f'), T + 300);
            bool cleanupProven = cache.TryRemember(N('g'), T + 301);
            r.Add("重放④未来时间戳 ts=T+300：T+600 重复仍 false；T+601 该 ts 窗口拒 false 且旧项已清（新 ts 新 nonce 通过）",
                reg && !dupAt600 && !windowReject && cleanupProven,
                $"reg={reg} dup600={dupAt600} reject601={windowReject} cleanup={cleanupProven}");
        }

        // ⑤ 窗口外直接拒，不占容量。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 1);
            bool past = cache.TryRemember(N('h'), T - 301);
            bool future = cache.TryRemember(N('i'), T + 301);
            bool fit = cache.TryRemember(N('j'), T);
            r.Add("重放⑤窗口外 ts=now-301/now+301 直接 false 且不占容量（容量 1 仍能登记窗口内 nonce）",
                !past && !future && fit, $"past={past} future={future} fit={fit}");
        }

        // ⑥ 满载：capacity=2 填满 A、B 后未过期 C false，A 仍 false，过期后 C true。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 2);
            bool a = cache.TryRemember(N('a'), T);
            bool b = cache.TryRemember(N('b'), T);
            bool cFull = cache.TryRemember(N('c'), T);
            bool aDup = cache.TryRemember(N('a'), T);
            clock.SetUnixSeconds(T + 301);
            bool cOk = cache.TryRemember(N('c'), T + 301);
            r.Add("重放⑥满载：capacity=2 填满 A、B 后未过期 C false、A 仍 false；过期后 C true",
                a && b && !cFull && !aDup && cOk, $"a={a} b={b} cFull={cFull} aDup={aDup} cLater={cOk}");
        }

        // ⑦ 并发：N 线程同 nonce 恰 1 true；N 个不同 nonce 容量足全 true。
        {
            var clock = new ManualTimeProvider(T);
            var cache = new NetControlReplayCache(clock, 256);
            int wins = 0;
            var sameTasks = Enumerable.Range(0, 64).Select(_ => Task.Run(() =>
            {
                if (cache.TryRemember(N('z'), T)) Interlocked.Increment(ref wins);
            })).ToArray();
            Task.WaitAll(sameTasks);
            int ok = 0;
            var diffTasks = Enumerable.Range(0, 64).Select(i => Task.Run(() =>
            {
                string nonce = i.ToString("x8") + new string('0', 24);
                if (cache.TryRemember(nonce, T)) Interlocked.Increment(ref ok);
            })).ToArray();
            Task.WaitAll(diffTasks);
            r.Add("重放⑦并发：64 线程同 nonce 恰 1 true；64 个不同 nonce 容量足全 true",
                wins == 1 && ok == 64, $"sameWins={wins} distinctOk={ok}/64");
        }

        // ⑧ capacity 0 或负抛 ArgumentOutOfRangeException。
        {
            bool zero = false, neg = false;
            try { _ = new NetControlReplayCache(null, 0); } catch (ArgumentOutOfRangeException) { zero = true; }
            try { _ = new NetControlReplayCache(null, -1); } catch (ArgumentOutOfRangeException) { neg = true; }
            r.Add("重放⑧capacity 0/-1 抛 ArgumentOutOfRangeException", zero && neg, $"zero={zero} neg={neg}");
        }

        // ⑨ CreateNonce 多次均 32 位小写 hex 互不重复。
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            bool allShape = true;
            for (int i = 0; i < 200; i++)
            {
                string n = NetControlAuth.CreateNonce();
                if (n.Length != 32 || !n.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) allShape = false;
                set.Add(n);
            }
            r.Add("重放⑨CreateNonce 200 次均 32 位小写 hex 且互不重复", allShape && set.Count == 200, $"shape={allShape} distinct={set.Count}/200");
        }
    }
}
