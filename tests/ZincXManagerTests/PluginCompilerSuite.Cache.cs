using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ZincXManagerServer.Plugins;

namespace ZincXManagerTests;

/// <summary>套件 35 第二轮补充：L7 编译缓存原子写 / 读取时替换 / 并发压力 / 失败清理；L1-07 编译器路径换行回显单行。</summary>
public static partial class PluginCompilerSuite
{
    private static PluginManifest WithFilePaths(PluginManifest manifest, params PluginFileEntry[] entries)
    {
        PropertyInfo? prop = typeof(PluginManifest).GetProperty("Files", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        prop!.SetValue(manifest, entries);
        return manifest;
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        byte[] buffer = new byte[length];
        new Random(seed).NextBytes(buffer);
        return buffer;
    }

    private static void RunAtomicCacheCases(SuiteResult r, string root)
    {
        string baseDir = Path.Combine(root, "atomic-cache-" + Guid.NewGuid().ToString("N")[..6]);
        string cacheDir = Path.Combine(baseDir, "Temp", ".cache");
        Directory.CreateDirectory(cacheDir);

        // ---------- L7-01 基本读写与失败形态 ----------
        string path = Path.Combine(cacheDir, "probe-12345678.dll");
        byte[] payload = RandomBytes(32 * 1024, 42);
        PluginCompiler.WriteCache(cacheDir, path, payload, "probe");
        bool ok = PluginCompiler.TryReadCache(path, out byte[]? bytes);
        r.Add("L7-01 WriteCache 写 32KB 模式字节 → TryReadCache true 且逐位相同",
            ok && bytes is not null && bytes.AsSpan().SequenceEqual(payload),
            $"ok={ok} len={bytes?.Length}");

        bool missing = PluginCompiler.TryReadCache(Path.Combine(cacheDir, "nope-00000000.dll"), out byte[]? missingBytes);
        r.Add("L7-01 不存在的缓存路径 → false 且 bytes 为 null", !missing && missingBytes is null, $"ok={missing}");

        string zeroPath = Path.Combine(cacheDir, "zero-00000000.dll");
        File.WriteAllBytes(zeroPath, Array.Empty<byte>());
        bool zero = PluginCompiler.TryReadCache(zeroPath, out byte[]? zeroBytes);
        r.Add("L7-01 0 字节缓存文件 → false 且 bytes 为 null", !zero && zeroBytes is null, $"ok={zero}");

        string dirPath = Path.Combine(cacheDir, "dir-00000000.dll");
        Directory.CreateDirectory(dirPath);
        bool dirOk;
        string dirDetail = "";
        try { dirOk = PluginCompiler.TryReadCache(dirPath, out byte[]? dirBytes); dirDetail = $"ok={dirOk} bytes={(dirBytes is null ? "null" : dirBytes.Length.ToString())}"; }
        catch (Exception ex) { dirOk = true; dirDetail = "抛异常:" + ex.GetType().Name; }
        r.Add("L7-01 cachePath 是目录 → TryReadCache false 不抛", !dirOk, dirDetail);

        bool badOk;
        string badDetail = "";
        try
        {
            bool b1 = PluginCompiler.TryReadCache(Path.Combine(cacheDir, "bad<>name.dll"), out _);
            bool b2 = PluginCompiler.TryReadCache(Path.Combine(cacheDir, "no-such-dir", "x.dll"), out _);
            badOk = !b1 && !b2;
            badDetail = $"bad1={b1} bad2={b2}";
        }
        catch (Exception ex) { badOk = false; badDetail = "抛异常:" + ex.GetType().Name + ":" + ex.Message; }
        r.Add("L7-01 非法路径（非法字符、父目录不存在）→ TryReadCache false 不抛", badOk, badDetail);

        // ---------- L7-02 读取时替换：持 FileShare.Delete 的读句柄时 WriteCache 写另一份 ----------
        string sharedPath = Path.Combine(cacheDir, "shared-11111111.dll");
        byte[] oldBytes = Enumerable.Repeat((byte)0x41, 4096).ToArray();
        byte[] newBytes = RandomBytes(8192, 7);
        PluginCompiler.WriteCache(cacheDir, sharedPath, oldBytes, "shared");
        bool readWhileHeld = false;
        string warnText = "";
        using (var hold = new FileStream(sharedPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            warnText = CaptureConsole(() => PluginCompiler.WriteCache(cacheDir, sharedPath, newBytes, "shared"));
            if (PluginCompiler.TryReadCache(sharedPath, out byte[]? during))
            {
                readWhileHeld = during is not null && during.AsSpan().SequenceEqual(newBytes);
            }
        }
        bool afterRelease = PluginCompiler.TryReadCache(sharedPath, out byte[]? afterBytes)
            && afterBytes is not null && afterBytes.AsSpan().SequenceEqual(newBytes);
        r.Add("L7-02 持有只读+FileShare.Delete 句柄时 WriteCache 替换不产生写入失败告警",
            !warnText.Contains("编译缓存写入失败", StringComparison.Ordinal), Tail(warnText));
        r.Add("L7-02 句柄未释放与释放后 TryReadCache 都读到新字节", readWhileHeld && afterRelease,
            $"whileHeld={readWhileHeld} after={afterRelease}");

        // ---------- L7-03 写者交错读压力 ----------
        string stressPath = Path.Combine(cacheDir, "stress-22222222.dll");
        byte[] A = RandomBytes(64 * 1024, 11);
        byte[] B = RandomBytes(128 * 1024, 23);
        PluginCompiler.WriteCache(cacheDir, stressPath, A, "stress");
        bool stop = false;
        var errors = new ConcurrentQueue<string>();
        int misses = 0;
        Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                // 写者替换窗口：Windows 先删旧目标再移入新文件，期间未命中属缓存语义（调用方回退加载）。
                if (!PluginCompiler.TryReadCache(stressPath, out byte[]? got))
                {
                    Interlocked.Increment(ref misses);
                    continue;
                }
                if (got is null)
                {
                    errors.Enqueue("true 但 bytes 为 null");
                    continue;
                }
                if (!(got.AsSpan().SequenceEqual(A) || got.AsSpan().SequenceEqual(B)))
                {
                    errors.Enqueue("半截或混合 len=" + got.Length);
                }
            }
        })).ToArray();
        Exception? writerError = null;
        try
        {
            for (int i = 0; i < 60; i++)
            {
                PluginCompiler.WriteCache(cacheDir, stressPath, (i % 2 == 0) ? B : A, "stress");
            }
        }
        catch (Exception ex) { writerError = ex; }
        Volatile.Write(ref stop, true);
        bool readersDone = Task.WhenAll(readers).Wait(TimeSpan.FromSeconds(20));
        bool stressRead = PluginCompiler.TryReadCache(stressPath, out byte[]? finalBytes);
        bool finalOk = stressRead && finalBytes is not null && (finalBytes.AsSpan().SequenceEqual(A) || finalBytes.AsSpan().SequenceEqual(B));
        string[] tmpLeft = Directory.GetFiles(cacheDir, "*.tmp");
        r.Add("L7-03 写者交替写 64KB/128KB，4 读线程循环：成功读到的结果逐字节等于完整 A 或 B，无异常无半截（替换窗口的未命中记为 misses）",
            writerError is null && readersDone && errors.IsEmpty,
            $"writerErr={writerError?.GetType().Name} readersDone={readersDone} errors={errors.Count} misses={Volatile.Read(ref misses)} {errors.FirstOrDefault()}");
        r.Add("L7-03 结束文件等于 A 或 B，无 .tmp 残留",
            finalOk && tmpLeft.Length == 0, $"finalOk={finalOk} len={finalBytes?.Length} tmp={tmpLeft.Length}");

        // ---------- L7-04 长旧字节覆盖为短新字节无残留 ----------
        string shrinkPath = Path.Combine(cacheDir, "shrink-33333333.dll");
        PluginCompiler.WriteCache(cacheDir, shrinkPath, RandomBytes(64 * 1024, 1), "shrink");
        byte[] shortBytes = RandomBytes(100, 2);
        PluginCompiler.WriteCache(cacheDir, shrinkPath, shortBytes, "shrink");
        bool shrunk = PluginCompiler.TryReadCache(shrinkPath, out byte[]? shrinkGot) && shrinkGot is not null
            && shrinkGot.Length == 100 && shrinkGot.AsSpan().SequenceEqual(shortBytes) && new FileInfo(shrinkPath).Length == 100;
        r.Add("L7-04 长旧字节（64KB）覆盖为短新字节（100B）：读到恰好 100 字节且无旧尾巴",
            shrunk, $"len={shrinkGot?.Length} fileLen={(File.Exists(shrinkPath) ? new FileInfo(shrinkPath).Length : -1)}");

        // ---------- L7-05 替换失败（目标被非空目录占位）→ 不抛、记原 Warning 文案、无 .tmp 残留；恢复后可成功 ----------
        string blockedPath = Path.Combine(cacheDir, "blocked-44444444.dll");
        Directory.CreateDirectory(blockedPath);
        File.WriteAllText(Path.Combine(blockedPath, "keep.txt"), "占位");
        byte[] blockedBytes = RandomBytes(2048, 5);
        string blockedOut = "";
        bool blockedThrew = false;
        try { blockedOut = CaptureConsole(() => PluginCompiler.WriteCache(cacheDir, blockedPath, blockedBytes, "blocked")); }
        catch (Exception ex) { blockedThrew = true; blockedOut = ex.GetType().Name + ": " + ex.Message; }
        string[] tmpLeft2 = Directory.GetFiles(cacheDir, ".*.tmp");
        bool warnHit = blockedOut.Contains("编译缓存写入失败（不影响加载，本次按未命中处理）", StringComparison.Ordinal);
        r.Add("L7-05 替换阶段失败（cachePath 是非空目录）→ WriteCache 不抛、记一条原 Warning 文案、目录下无 .pid-guid.tmp 残留",
            !blockedThrew && warnHit && tmpLeft2.Length == 0,
            $"threw={blockedThrew} warn={warnHit} tmp={tmpLeft2.Length} [{Tail(blockedOut)}]");
        Directory.Delete(blockedPath, recursive: true);
        string recoveryOut = CaptureConsole(() => PluginCompiler.WriteCache(cacheDir, blockedPath, blockedBytes, "blocked"));
        bool recovered = PluginCompiler.TryReadCache(blockedPath, out byte[]? recBytes) && recBytes is not null && recBytes.AsSpan().SequenceEqual(blockedBytes);
        r.Add("L7-05 恢复（撤掉目录占位）后 WriteCache 成功且可读回，无 Warning",
            recovered && !recoveryOut.Contains("编译缓存写入失败", StringComparison.Ordinal),
            $"recovered={recovered} out=[{Tail(recoveryOut)}]");

        // ---------- L7-06 8 线程同路径 WriteCache 20 轮 ----------
        string parPath = Path.Combine(cacheDir, "par-55555555.dll");
        byte[][] payloads = Enumerable.Range(0, 8).Select(i => RandomBytes(16 * 1024 + i * 1024, 100 + i)).ToArray();
        var parErrors = new ConcurrentQueue<string>();
        Task[] writers = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                try { PluginCompiler.WriteCache(cacheDir, parPath, payloads[t], "par"); }
                catch (Exception ex) { parErrors.Enqueue(ex.GetType().Name + ":" + ex.Message); }
            }
        })).ToArray();
        bool parDone = Task.WhenAll(writers).Wait(TimeSpan.FromSeconds(30));
        bool parRead = PluginCompiler.TryReadCache(parPath, out byte[]? parBytes);
        bool parFinal = parRead && parBytes is not null && payloads.Any(p => p.AsSpan().SequenceEqual(parBytes));
        string[] tmpLeft3 = Directory.GetFiles(cacheDir, ".*.tmp");
        r.Add("L7-06 8 线程同路径 WriteCache 各 20 轮：无异常、最终字节等于某一线程完整内容、无 .tmp 残留",
            parDone && parErrors.IsEmpty && parFinal && tmpLeft3.Length == 0,
            $"done={parDone} errors={parErrors.Count} {parErrors.FirstOrDefault()} finalOk={parFinal} len={parBytes?.Length} tmp={tmpLeft3.Length}");
    }

    private static void RunCompilerNewlineEchoCases(SuiteResult r, string root)
    {
        // L1-07a 缺文件文案单行：绕过解析器构造含换行 files[].path 的清单
        {
            const string id = "missnl";
            string zip = CreateZip2(root, id, ("notes.txt", "只是备注"));
            PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
            if (source is null) { r.Add("L1-07 缺文件换行探针的包可打开", false, $"{code} {detail}"); return; }
            PluginManifest manifest = WithFilePaths(BuildManifest(id, "notes.txt"), new PluginFileEntry("missing\nline.txt", null));
            PluginCompileResult result = new PluginCompiler(root).Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
            bool detailOk = !result.Success && result.ErrorCode == PluginErrors.PackageBroken
                && (result.Detail ?? "").Contains("清单里声明的 missing ⏎ line.txt 不在包内", StringComparison.Ordinal)
                && !(result.Detail ?? "").Contains('\r') && !(result.Detail ?? "").Contains('\n');
            r.Add("L1-07 缺文件（含换行路径）→ E101 文案单行：清单里声明的 missing ⏎ line.txt 不在包内",
                detailOk, $"{result.ErrorCode} [{result.Detail}]");
        }

        // L1-07b .dll 路径含换行 E144 单行
        {
            const string id = "dllnl";
            string zip = CreateZip2(root, id, ("src/x\n.dll", "not a real assembly"));
            PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
            if (source is null) { r.Add("L1-07 dll 换行探针的包可打开", false, $"{code} {detail}"); return; }
            PluginManifest manifest = WithFilePaths(BuildManifest(id, "src/x.dll"), new PluginFileEntry("src/x\n.dll", null));
            PluginCompileResult result = new PluginCompiler(root).Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
            bool detailOk = !result.Success && result.ErrorCode == PluginErrors.ChannelMixed
                && (result.Detail ?? "").Contains("清单把程序集 src/x ⏎ .dll 当成源码声明，与包内 lib/ 通道混用", StringComparison.Ordinal)
                && !(result.Detail ?? "").Contains('\r') && !(result.Detail ?? "").Contains('\n');
            r.Add("L1-07 .dll 路径含换行 → E144 文案单行（src/x ⏎ .dll）",
                detailOk, $"{result.ErrorCode} [{result.Detail}]");
        }

        // L1-07c manifestPath 含换行 → 日志单物理行（LogFailure 统一 LogLine.Single）
        {
            const string id = "pathnl";
            string zip = CreateZip(root, id, "Hello.cs", HelloSource);
            PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
            if (source is null) { r.Add("L1-07 清单路径换行探针的包可打开", false, $"{code} {detail}"); return; }
            PluginManifest manifest = BuildManifest(id, "Hello.cs");
            PluginCompileResult? result = null;
            string output = CaptureConsole(() => result = new PluginCompiler(root).Compile(
                manifest, source, "bad\n/plugin.json", Array.Empty<string>(), CancellationToken.None));
            string[] lines = output.Replace("\r", "").Split('\n');
            string[] hits = lines.Where(l => l.Contains("清单路径与包内容不一致", StringComparison.Ordinal)).ToArray();
            bool logOk = hits.Length == 1 && hits[0].Contains("编译失败 E101", StringComparison.Ordinal)
                && hits[0].Contains("bad ⏎ /plugin.json", StringComparison.Ordinal);
            r.Add("L1-07 manifestPath 含换行 → 失败回 E101 且主日志只 1 条物理行（bad ⏎ /plugin.json）",
                result is { Success: false, ErrorCode: "E101" } && logOk,
                $"code={result?.ErrorCode} hits={hits.Length} line=[{Fit(hits.FirstOrDefault() ?? "", 200)}]");
        }
    }

    private static string Fit(string text, int max) => text.Length <= max ? text : text[..max];
}
