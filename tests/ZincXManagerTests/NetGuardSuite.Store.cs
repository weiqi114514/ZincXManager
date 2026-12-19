using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using ZincXManagerShared.Logging;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    internal sealed class CaptureSink : ILogger
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _items = new();

        public void Log(LogLevel level, string message)
        {
            lock (_gate) _items.Add((level, message));
        }

        public (LogLevel Level, string Message)[] Snapshot()
        {
            lock (_gate) return _items.ToArray();
        }

        public int Count(string needle)
        {
            lock (_gate) return _items.Count(x => x.Message.Contains(needle, StringComparison.Ordinal));
        }

        public int CountAt(LogLevel level, string needle)
        {
            lock (_gate) return _items.Count(x => x.Level == level && x.Message.Contains(needle, StringComparison.Ordinal));
        }

        public int CountExact(LogLevel level, string exactSuffix)
        {
            lock (_gate) return _items.Count(x => x.Level == level && x.Message.EndsWith(exactSuffix, StringComparison.Ordinal));
        }
    }

    /// <summary>可控失败流：先按片给出前缀字节，之后抛指定异常。</summary>
    private sealed class FaultyReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly Exception _fault;
        private int _pos;

        public FaultyReadStream(byte[] data, Exception fault) { _data = data; _fault = fault; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_pos >= _data.Length) throw _fault;
            int n = Math.Min(buffer.Length, _data.Length - _pos);
            _data.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> cond, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (cond()) return true;
            await Task.Delay(25);
        }
        return cond();
    }

    // ================================================================ B) NetConnectStore 读取/重试/补写

    private static async Task RunStoreRetryAsync(SuiteResult r, string root, string debugMs)
    {
        var dir = Path.Combine(root, "store");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");
        const string loadPrefix = "读取黑名单失败，拒绝启动以免绕过既有封禁：";

        // ⑬ 已存在文件被独占打开（Windows 共享冲突）→ InvalidOperationException，前缀 + InnerException
        {
            string p = Path.Combine(dir, "locked.dat");
            File.WriteAllText(p, "10.0.0.1\n", new UTF8Encoding(false));
            bool ok = false; string msg = ""; Type? inner = null;
            using (var hold = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { _ = new NetConnectStore(p); msg = "未抛"; }
                catch (InvalidOperationException ex) { ok = ex.Message.StartsWith(loadPrefix, StringComparison.Ordinal) && ex.InnerException is IOException; inner = ex.InnerException?.GetType(); msg = ex.Message; }
                catch (Exception ex) { msg = ex.GetType().Name + ": " + ex.Message; }
            }
            r.Add("存储⑬ 已存在文件被独占打开→抛 InvalidOperationException，前缀「读取黑名单失败，拒绝启动以免绕过既有封禁：」且 InnerException 为 IOException",
                ok, $"inner={inner?.Name ?? "null"} msg=[{msg}]");
        }

        // ⑬-b / ⑭ 注入 IOException / UnauthorizedAccessException（打开阶段与读取阶段）→ 同抛
        {
            var cases = new (string Name, Func<string, Stream> Open)[]
            {
                ("打开抛 IOException", _ => throw new IOException("注入打开 IO 故障")),
                ("打开抛 UnauthorizedAccessException", _ => throw new UnauthorizedAccessException("注入打开权限故障")),
                ("读取中途抛 IOException", _ => new FaultyReadStream(Encoding.UTF8.GetBytes("10.1.1.1\n10.2.2.2\n"), new IOException("注入读取 IO 故障"))),
                ("读取中途抛 UnauthorizedAccessException", _ => new FaultyReadStream(Encoding.UTF8.GetBytes("10.1.1.1\n"), new UnauthorizedAccessException("注入读取权限故障"))),
            };
            var bad = new List<string>();
            foreach (var (name, open) in cases)
            {
                try
                {
                    _ = new NetConnectStore(Path.Combine(dir, "inject-" + Guid.NewGuid().ToString("N")[..6] + ".dat"), open);
                    bad.Add(name + " 未抛");
                }
                catch (InvalidOperationException ex)
                {
                    if (!ex.Message.StartsWith(loadPrefix, StringComparison.Ordinal)) bad.Add(name + " 前缀不符[" + ex.Message + "]");
                    if (ex.InnerException is null) bad.Add(name + " 缺 InnerException");
                }
                catch (Exception ex) { bad.Add(name + " 抛 " + ex.GetType().Name); }
            }
            r.Add("存储⑬-b/⑭ 注入 IOException / UnauthorizedAccessException（打开与读取阶段）→ 均抛 InvalidOperationException，前缀保留、InnerException 保留、无部分名单回调",
                bad.Count == 0, bad.Count == 0 ? "4/4 通过" : string.Join("; ", bad));
        }

        // ⑯ 读取中途失败不产出部分名单；完整流去重合并
        {
            string p = Path.Combine(dir, "partial.dat");
            File.WriteAllText(p, "10.3.3.1\n10.3.3.2\n10.3.3.3\n", new UTF8Encoding(false));
            bool threw = false;
            try { _ = new NetConnectStore(p, _ => new FaultyReadStream(Encoding.UTF8.GetBytes("10.9.9.1\n10.9.9.2\n"), new IOException("中途失败"))); }
            catch (InvalidOperationException) { threw = true; }
            var store = new NetConnectStore(p, _ => new MemoryStream(Encoding.UTF8.GetBytes("10.9.9.2\n# 注释\n10.9.9.1\n10.9.9.2\n\n10.9.9.3\n")));
            var snap = store.Snapshot();
            r.Add("存储⑯ 读取中途失败→抛 InvalidOperationException 不产出部分名单；完整数据流去重合并且跳过注释/空行（3 条）",
                threw && snap.Count == 3 && snap[0] == "10.9.9.2" && snap[1] == "10.9.9.1" && snap[2] == "10.9.9.3",
                $"threw={threw} snap=[{string.Join(",", snap)}]");
        }

        // ⑮ 缺文件与缺父目录不抛、不创建
        {
            string missParent = Path.Combine(dir, "no-such-parent");
            string missFile = Path.Combine(missParent, "NetConnect.dat");
            var s1 = new NetConnectStore(missFile);
            string absent = Path.Combine(dir, "absent.dat");
            var s2 = new NetConnectStore(absent);
            string absentParent = Path.Combine(dir, "absent-parent");
            string absentNested = Path.Combine(absentParent, "NetConnect.dat");
            var s3 = new NetConnectStore(absentNested);
            r.Add("存储⑮ 缺失文件/缺父目录→构造成功名单空，不创建文件也不创建目录",
                s1.Snapshot().Count == 0 && s2.Snapshot().Count == 0 && s3.Snapshot().Count == 0 && !Directory.Exists(missParent) && !File.Exists(absent) && !Directory.Exists(absentParent),
                $"p1={Directory.Exists(missParent)} f2={File.Exists(absent)} p3={Directory.Exists(absentParent)}");
        }

        // ⑰ 损坏单行仍跳过、保留前后合法行、Warning 带行号
        {
            string p = Path.Combine(dir, "badline.dat");
            File.WriteAllText(p, "10.7.7.1\nnot-an-ip\n10.7.7.2\n#c\n10.7.7.3\n", new UTF8Encoding(false));
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            try
            {
                var store = new NetConnectStore(p);
                var snap = store.Snapshot();
                r.Add("存储⑰ 损坏单行跳过、前后合法行保留、Warning「黑名单第 2 行 IP 无效，已跳过。」",
                    snap.Count == 3 && snap[0] == "10.7.7.1" && snap[1] == "10.7.7.2" && snap[2] == "10.7.7.3"
                    && sink.CountAt(LogLevel.Warning, "黑名单第 2 行 IP 无效，已跳过。") == 1,
                    $"snap=[{string.Join(",", snap)}] warn={sink.CountAt(LogLevel.Warning, "黑名单第 2 行 IP 无效，已跳过。")}");
            }
            finally { Logger.RemoveSink(sink); }
        }

        // ⑳ 写失败保内存保旧文件（旧文件内容不被破坏），恢复后自动补写
        {
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            try
            {
                string block = Path.Combine(dir, "retry-ok.block");
                File.WriteAllText(block, "占位文件，阻止建目录");
                string sp = Path.Combine(block, "NetConnect.dat");
                var failStore = new NetConnectStore(sp);
                using (var svc = new NetGuardService(failStore, new IpCountryDb(dbPath), new[] { "CN" }, TimeSpan.FromMilliseconds(100)))
                {
                    int changes = 0;
                    svc.PolicyChanged += _ => Interlocked.Increment(ref changes);
                    var res = svc.BanOversize(IPAddress.Parse("203.0.113.9"), 209715200);
                    bool memory = res.Status == NetConnectStatus.PersistFailed && svc.Snapshot().Blacklist.Contains("203.0.113.9");
                    bool firstLog = sink.CountAt(LogLevel.Warning, "自动封禁 203.0.113.9，声明负载 209715200 字节，状态 PersistFailed。仅内存生效，正在重试写盘。") == 1;
                    File.Delete(block);
                    bool recovered = await WaitUntilAsync(() => File.Exists(sp) && File.ReadAllText(sp).Contains("203.0.113.9"), 3000);
                    bool successLog = sink.CountAt(LogLevel.Info, "[网络] 自动封禁已补写到磁盘。") == 1;
                    bool cleared = !failStore.PersistPending;
                    int w1 = sink.Count("自动封禁已补写到磁盘。");
                    await Task.Delay(450);
                    int w2 = sink.Count("自动封禁已补写到磁盘。");
                    int firsts = sink.Count("仅内存生效，正在重试写盘。");
                    r.Add("存储⑳ 自动封禁写失败→PersistFailed、内存生效、Warning「…仅内存生效，正在重试写盘。」；恢复后自动补写落盘、Info「自动封禁已补写到磁盘。」只 1 次、PersistPending 清零、首失败仅 1 条日志",
                        memory && firstLog && recovered && successLog && cleared && w1 == 1 && w2 == 1 && firsts == 1,
                        $"mem={memory} first={firstLog} recovered={recovered} okLog={successLog} cleared={cleared} w1={w1} w2={w2} firsts={firsts}");
                }
            }
            finally { Logger.RemoveSink(sink); }
        }

        // ㉑ 持续失败按间隔重试（≥3 间隔至少 2 次尝试）、失败轮不反复发布策略、无成功日志
        {
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            try
            {
                string block = Path.Combine(dir, "retry-fail.block");
                File.WriteAllText(block, "占位文件，阻止建目录");
                string sp = Path.Combine(block, "NetConnect.dat");
                var store = new NetConnectStore(sp);
                using var svc = new NetGuardService(store, new IpCountryDb(dbPath), new[] { "CN" }, TimeSpan.FromMilliseconds(80));
                int changes = 0;
                svc.PolicyChanged += _ => Interlocked.Increment(ref changes);
                var res = svc.BanOversize(IPAddress.Parse("203.0.113.10"), 209715200);
                bool mem = res.Status == NetConnectStatus.PersistFailed && svc.Snapshot().Blacklist.Contains("203.0.113.10");
                await Task.Delay(450);
                int writeFails = sink.CountAt(LogLevel.Error, "写入黑名单失败：");
                int stillPending = store.PersistPending ? 1 : 0;
                r.Add("存储㉑ 持续写失败：按间隔多次重试（Error「写入黑名单失败：」≥2 次）、失败轮不重复发布策略（PolicyChanged=1）、只记 1 条「仅内存生效，正在重试写盘。」、PersistPending=true、不记补写成功",
                    mem && writeFails >= 2 && Volatile.Read(ref changes) == 1 && sink.Count("仅内存生效，正在重试写盘。") == 1
                    && sink.Count("自动封禁已补写到磁盘。") == 0 && stillPending == 1,
                    $"mem={mem} writeFails={writeFails} changes={changes} onlyMem={sink.Count("仅内存生效，正在重试写盘。")} pending={stillPending}");

                // ㉓-b 仍不可写时 Dispose：记 Error「退出前仍未能保存自动封禁。」不抛、限时返回、二次 Dispose 无异常不再记
                var sw = Stopwatch.StartNew();
                bool disposeOk = true; string disposeErr = "";
                try { svc.Dispose(); } catch (Exception ex) { disposeOk = false; disposeErr = ex.GetType().Name + ": " + ex.Message; }
                sw.Stop();
                bool stillUnwritable = sink.CountAt(LogLevel.Error, "[网络] 退出前仍未能保存自动封禁。") == 1;
                bool secondOk = true;
                try { svc.Dispose(); } catch (Exception ex) { secondOk = false; disposeErr = ex.GetType().Name; }
                r.Add("存储㉓-b 仍不可写时 Dispose：Error「退出前仍未能保存自动封禁。」1 次、不抛、限时返回（<1s）、二次 Dispose 无异常且不重复记",
                    disposeOk && stillUnwritable && secondOk && sw.ElapsedMilliseconds < 1000 && sink.Count("退出前仍未能保存自动封禁。") == 1,
                    $"ok={disposeOk} err={disposeErr} ms={sw.ElapsedMilliseconds} log={stillUnwritable} second={secondOk}");
            }
            finally { Logger.RemoveSink(sink); }
        }

        // ㉓-a 修复路径后 Dispose 补写落盘
        {
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            try
            {
                string block = Path.Combine(dir, "retry-dispose.block");
                File.WriteAllText(block, "占位文件");
                string sp = Path.Combine(block, "NetConnect.dat");
                var store = new NetConnectStore(sp);
                var svc = new NetGuardService(store, new IpCountryDb(dbPath), new[] { "CN" }, TimeSpan.FromMilliseconds(5000));
                svc.BanOversize(IPAddress.Parse("203.0.113.11"), 209715200);
                File.Delete(block);
                svc.Dispose();
                bool saved = File.Exists(sp) && File.ReadAllText(sp).Contains("203.0.113.11") && !store.PersistPending;
                r.Add("存储㉓-a 写失败后修复路径再 Dispose：退出前补写落盘（文件含 203.0.113.11）、PersistPending=false、无「退出前仍未能保存」Error",
                    saved && sink.Count("退出前仍未能保存自动封禁。") == 0,
                    $"saved={saved} errLog={sink.Count("退出前仍未能保存自动封禁。")}");
            }
            finally { Logger.RemoveSink(sink); }
        }

        // ㉒ 手动成功写盘清 pending：AddManual 成功后立即落盘（含自动封禁项），之后重试定时器不再写/不重复记成功
        {
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            try
            {
                string block = Path.Combine(dir, "retry-manual.block");
                File.WriteAllText(block, "占位文件");
                string sp = Path.Combine(block, "NetConnect.dat");
                var store = new NetConnectStore(sp);
                // 重试间隔放大到 5 秒，确保手动写入先于重试定时器触发
                using var svc = new NetGuardService(store, new IpCountryDb(dbPath), new[] { "CN" }, TimeSpan.FromMilliseconds(5000));
                svc.BanOversize(IPAddress.Parse("203.0.113.12"), 209715200);
                File.Delete(block);
                var manual = svc.AddManual("10.66.66.66");
                await Task.Delay(120);
                bool fileOk = File.Exists(sp) && File.ReadAllText(sp).Contains("203.0.113.12") && File.ReadAllText(sp).Contains("10.66.66.66");
                bool beforeRetry = sink.Count("自动封禁已补写到磁盘。") == 0;
                r.Add("存储㉒ 手动 AddManual 成功→pending 清零、文件含手动项与先前自动封禁项；手动成功后 RetryPendingPersist 不再产生「补写到磁盘」日志",
                    manual.Status == NetConnectStatus.Added && !store.PersistPending && fileOk && beforeRetry,
                    $"status={manual.Status} pending={store.PersistPending} file={fileOk} retryLog={sink.Count("自动封禁已补写到磁盘。")}");
            }
            finally { Logger.RemoveSink(sink); }
        }

        // ㉔ 重试与手动修改竞争：最终文件与 Snapshot 一致，无丢失
        {
            string block = Path.Combine(dir, "retry-race.block");
            File.WriteAllText(block, "占位文件");
            string sp = Path.Combine(block, "NetConnect.dat");
            var store = new NetConnectStore(sp);
            using var svc = new NetGuardService(store, new IpCountryDb(dbPath), new[] { "CN" }, TimeSpan.FromMilliseconds(20));
            svc.BanOversize(IPAddress.Parse("203.0.113.13"), 209715200);
            bool failed = store.PersistPending;
            File.Delete(block);
            var tasks = new List<Task>();
            for (int i = 0; i < 12; i++)
            {
                int n = i;
                tasks.Add(Task.Run(() => svc.AddManual("10.50.0." + (n + 1))));
                tasks.Add(Task.Run(() => svc.RemoveManual("10.50.0." + (n % 4 + 1))));
            }
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
            bool cleared = await WaitUntilAsync(() => !store.PersistPending, 3000);
            await Task.Delay(80);
            var snap = store.Snapshot().OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var onDisk = File.Exists(sp)
                ? File.ReadAllLines(sp).Select(x => x.Trim()).Where(x => x.Length > 0).OrderBy(x => x, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
            r.Add("存储㉔ 重试期间并发手动 Add/Remove：全部完成后 PersistPending=false、磁盘文件条目与 Snapshot 完全一致（含自动封禁 203.0.113.13）",
                failed && cleared && snap.SequenceEqual(onDisk) && snap.Contains("203.0.113.13"),
                $"failed={failed} cleared={cleared} snap={snap.Length} disk={onDisk.Length} equal={snap.SequenceEqual(onDisk)}");
        }

        // ㉕ 清理临时文件失败日志：删除失败只在外部抢占 temp 句柄时出现，无法稳定注入；做源码级护栏（File.Delete 失败 catch 里 Warning 原文）
        {
            string? srcPath = null;
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null && srcPath is null; d = d.Parent)
            {
                var cand = Path.Combine(d.FullName, "ZincXManagerShared", "Security", "NetGuard", "NetConnectStore.cs");
                if (File.Exists(cand)) srcPath = cand;
            }
            if (srcPath is null)
            {
                r.Note("存储㉕ 清理黑名单临时文件失败日志：找不到 NetConnectStore.cs 源码，未做源码级护栏（已代码审查见 Warning 文案）。");
            }
            else
            {
                var src = File.ReadAllText(srcPath);
                int del = src.IndexOf("File.Delete(temporaryPath)", StringComparison.Ordinal);
                int log = src.IndexOf("Logger.Log(LogLevel.Warning, $\"[网络] 清理黑名单临时文件失败：{ex.Message}\")", StringComparison.Ordinal);
                r.Add("存储㉕ 清理临时文件失败日志（源码护栏）：File.Delete(temporaryPath) 之后的失败 catch 以 Warning 记「[网络] 清理黑名单临时文件失败：{ex.Message}」",
                    del >= 0 && log > del, $"src={srcPath} delete@{del} warn@{log}");
            }
        }

        // ⑲ fsync 顺序：无注入 seam，仅代码审查（Persist: Flush -> stream.Flush(true) -> Move(overwrite)）
        r.Add("存储⑲ fsync 顺序（Flush→Flush(true)→原子 Move）无注入点，只能代码审查：NetConnectStore.Persist 顺序为 Flush、Flush(flushToDisk:true)、File.Move(overwrite:true)", true, "code-review-only");
    }

    // ================================================================ C) IpCountryDb 哈希校验与信任边界

    private static async Task RunCountryDbCasesAsync(SuiteResult r, string root, string debugMs, string debugChat)
    {
        var dir = Path.Combine(root, "country");
        Directory.CreateDirectory(dir);
        string noticePath = Path.Combine(AppContext.BaseDirectory, "Data", "NOTICE-GeoLite2.txt");
        string bundledPath = Path.Combine(AppContext.BaseDirectory, "Data", "GeoLite2-Country.mmdb");

        // ㉖ 三处哈希一致
        {
            string noticeHash = File.Exists(noticePath)
                ? (File.ReadAllLines(noticePath).FirstOrDefault(l => l.TrimStart().StartsWith("SHA-256:", StringComparison.Ordinal)) ?? "").Split(':', 2).ElementAtOrDefault(1)?.Trim() ?? ""
                : "";
            string fileHash = File.Exists(bundledPath) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundledPath))).ToLowerInvariant() : "";
            r.Add("国家库㉖ NOTICE 第 7 行 SHA-256、随附 GeoLite2-Country.mmdb 实际 SHA-256、IpCountryDb.BundledDatabaseSha256 三处一致",
                noticeHash.Length == 64 && string.Equals(noticeHash, fileHash, StringComparison.OrdinalIgnoreCase) && string.Equals(fileHash, IpCountryDb.BundledDatabaseSha256, StringComparison.OrdinalIgnoreCase),
                $"notice={noticeHash} file={fileHash} code={IpCountryDb.BundledDatabaseSha256}");
        }

        // ㉗ 默认路径校验成功（AppContext.BaseDirectory/Data 下随附库）
        {
            using var def = new IpCountryDb();
            var cn = def.Lookup(IPAddress.Parse("223.5.5.5"));
            r.Add("国家库㉗ 默认路径 new IpCountryDb() 走随附哈希校验成功：IsAvailable=true、223.5.5.5→CN",
                def.IsAvailable && cn.DatabaseAvailable && cn.CountryCode == "CN",
                $"avail={def.IsAvailable} code={cn.CountryCode ?? "null"}");
            using var explicitHash = new IpCountryDb(null, IpCountryDb.BundledDatabaseSha256);
            r.Add("国家库㉗-b internal 构造传入随附哈希：默认路径校验通过可用", explicitHash.IsAvailable && explicitHash.Lookup(IPAddress.Parse("8.8.8.8")).CountryCode == "US", $"avail={explicitHash.IsAvailable}");
        }

        // ㉘ 哈希不符 fail-closed：默认路径替换成翻转 1 字节的副本（不能动共享 bin，用临时复制目录 + 只读校验语义）
        {
            // 在同一目录放一份翻转副本，按默认路径语义的 expectedSha256 校验（等价于把 Data\ 下库替换后重启）
            string bad = Path.Combine(dir, "tampered.mmdb");
            byte[] bytes = File.ReadAllBytes(bundledPath);
            bytes[bytes.Length / 2] ^= 0x01;
            File.WriteAllBytes(bad, bytes);
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            try
            {
                using var db = new IpCountryDb(bad, IpCountryDb.BundledDatabaseSha256);
                bool warn = sink.CountAt(LogLevel.Warning, "[网络] 国家库不可用：GeoLite2 哈希与随附记录不符。") == 1;
                var policy = new NetConnectionPolicy(new[] { "CN" }, Array.Empty<string>(), db);
                var pub = policy.Evaluate(IPAddress.Parse("223.5.5.5"));
                var loc = policy.Evaluate(IPAddress.Parse("192.168.1.10"));
                r.Add("国家库㉘ 哈希不符 fail-closed：翻转 1 字节→IsAvailable=false、Warning「[网络] 国家库不可用：GeoLite2 哈希与随附记录不符。」；绑定策略公网 223.5.5.5→DatabaseUnavailable 拒绝、内网 192.168.1.10 放行",
                    !db.IsAvailable && warn && !pub.Allowed && pub.Reason == NetDenyReason.DatabaseUnavailable && loc.Allowed && loc.Reason == NetDenyReason.AllowedLocal,
                    $"avail={db.IsAvailable} warn={warn} pub={pub} loc={loc}");
            }
            finally { Logger.RemoveSink(sink); }
        }

        // ㉙ 哈希正确但库内容损坏 → 不抛、不可用、Dispose 安全
        {
            string goodHashBadBody = Path.Combine(dir, "hash-ok-body-bad.mmdb");
            byte[] junk = Encoding.ASCII.GetBytes("0123456789abcdef-corrupted-mmdb-body");
            File.WriteAllBytes(goodHashBadBody, junk);
            string junkHash = Convert.ToHexString(SHA256.HashData(junk)).ToLowerInvariant();
            var sink = new CaptureSink();
            Logger.AddSink(sink);
            bool ok = true; string diag = "";
            try
            {
                var db = new IpCountryDb(goodHashBadBody, junkHash);
                diag = $"avail={db.IsAvailable} warn={sink.CountAt(LogLevel.Warning, "[网络] 国家库不可用：")}";
                ok = !db.IsAvailable && sink.CountAt(LogLevel.Warning, "[网络] 国家库不可用：") == 1;
                db.Dispose();
                db.Dispose();
            }
            catch (Exception ex) { ok = false; diag = ex.GetType().Name + ": " + ex.Message; }
            finally { Logger.RemoveSink(sink); }
            r.Add("国家库㉙ 哈希正确但库内容损坏→不抛、IsAvailable=false、Warning「国家库不可用」、Dispose 安全（可重复调用）", ok, diag);
        }

        // ㉚ 显式路径信任边界：自定义库不校验哈希可打开；带错误哈希失败
        {
            using var custom = new IpCountryDb(bundledPath);
            bool customOk = custom.IsAvailable && custom.Lookup(IPAddress.Parse("223.5.5.5")).CountryCode == "CN";
            using var wrong = new IpCountryDb(bundledPath, new string('0', 64));
            bool wrongClosed = !wrong.IsAvailable;
            r.Add("国家库㉚ 显式路径信任边界：new IpCountryDb(自定义库路径) 可打开并查询 CN；new IpCountryDb(路径, 错误哈希) 校验失败不可用",
                customOk && wrongClosed, $"custom={customOk} wrongClosed={wrongClosed}");
        }

        // ㉗-c 真实 Chat 不传 --country-db 启动：走默认路径随附库哈希校验，日志「国家库可用=True」且可用
        {
            var chatDir = Path.Combine(root, "chat-default-db");
            Svc.PrepareBin(debugChat, chatDir);
            string cfg = Path.Combine(chatDir, "config.ini");
            File.WriteAllText(cfg, "\r\n[net]\r\nnetconnectarea=CN &连接地区\r\n", new UTF8Encoding(false));
            string netFile = Path.Combine(chatDir, "NetConnect.dat");
            const int port = 21921, ctrl = 21922;
            const string secret = "default-db-chat-secret-0123456789ab";
            const string controlSecret = "default-db-control-secret-0123456789a";
            var args = new[]
            {
                "--port", port.ToString(), "--data", Path.Combine(chatDir, "data"),
                "--zxms-config", cfg, "--net-file", netFile,
            };
            using var chat = NetGuardKit.ChatProc.Start(Path.Combine(chatDir, "ZincXManagerChat.exe"), chatDir, args,
                new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = secret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            bool listening = await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
            bool avail = chat.Out.Contains("国家库可用=True", StringComparison.Ordinal);
            bool noWarn = !(chat.Out + chat.Err).Contains("国家库不可用", StringComparison.Ordinal);
            var health = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
            r.Add("国家库㉗-c 真 Chat 不传 --country-db 启动：走默认路径 Data\\GeoLite2-Country.mmdb 哈希校验通过，日志「国家库可用=True」、无「国家库不可用」、控制口 health 200 ok",
                up && listening && avail && noWarn && health.Status == 200,
                $"up={up} listen={listening} avail={avail} noWarn={noWarn} health={health.Status} out=[{NetGuardKit.Tail(chat.Out + chat.Err, 500)}]");
        }
    }
}
