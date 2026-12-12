using System.Diagnostics;  // Process：并发用例要真起子进程
using System.Text;  // UTF-8 无 BOM 写夹具
using ZincXManagerShared.Config;  // ZxmMetaPolicy：写配置项时按 Fill 补元数据
using ZincXManagerShared.FileIO;  // ZFile：被测对象
using ZincXManagerShared.Logging;  // Logger：诊断日志落到可检查的文件

namespace ZincXManagerLockProbe;

/// <summary>
/// ZFile 跨进程锁探针。
///
/// <para>用法：<c>dotnet run --project tests\ZincXManagerLockProbe -c Release</c>（不带参数跑全部），
/// 退出码 0 全过、1 有失败。子进程模式由父进程用 <c>child</c> 前缀拉起，不对外用。</para>
///
/// <list type="bullet">
/// <item>T1 四个进程各写 200 个新键：一个都不能丢、不能重复、必须落在 [account] 段。</item>
/// <item>T2 写进程持续改写大文件、读进程同时读：任何一次读都必须是完整版本，不能空不能半行。</item>
/// <item>T3 外部进程持锁 4 秒时本进程写：约 2000ms 放弃，日志写清文件/时长/持有方。</item>
/// <item>T4 读方法互相嵌套（ReadFileBin→ReadFileBytes 等）不能自锁死。</item>
/// <item>T5 日志文件不参与加锁：写 500 行不生成 .lock。</item>
/// <item>T6 同进程两个 ZFile 实例写同一文件：排队而不是互等 2 秒超时。</item>
/// </list>
/// </summary>
internal static class Program
{
    private static int _fails;
    private static string _dir = "";

    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "child") return Child(args);

        _dir = Path.Combine(Path.GetTempPath(), "zfile-lockprobe-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks);
        Directory.CreateDirectory(_dir);

        Logger.SetLevel(LogLevel.Info);
        Logger.EchoToConsole = false;
        var logPath = Path.Combine(_dir, "probe.log");
        ZFile.logF.FileOperate(logPath, "rwNFC");

        Console.WriteLine("dir=" + _dir);
        RunT1();
        RunT2();
        RunT3(logPath);
        RunT4();
        RunT5();
        RunT6();

        ZFile.logF.Dispose();
        Console.WriteLine();
        Console.WriteLine(_fails == 0 ? "ALL PASS" : "FAILED=" + _fails);
        if (_fails == 0) CleanupQuietly();   // 成功不留垃圾；失败保留现场，按 dir= 打出的路径查 probe.log
        return _fails == 0 ? 0 : 1;
    }

    /// <summary>成功跑完后删掉本次临时目录，避免每次手工跑都在系统临时目录留一份残留。</summary>
    private static void CleanupQuietly()
    {
        // 持锁子进程刚退出时常有句柄未完全释放,重试几次;真删不掉也不往 stdout 打,那会让调用方的格式判定整片变红。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(_dir)) return;
                Directory.Delete(_dir, true);
                return;
            }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    // ---------- T1：跨进程并发写 ----------

    private static void RunT1()
    {
        var t1Dir = Path.Combine(_dir, "t1");
        Directory.CreateDirectory(t1Dir);
        var cfg = Path.Combine(t1Dir, "config.ini");
        var seed = new StringBuilder();
        seed.Append("; 并发写夹具\n");
        seed.Append("[server]\n");
        seed.Append("name=probe\n");
        seed.Append('\n');
        seed.Append("[account]\n");
        seed.Append("maxper=3\n");
        seed.Append('\n');
        seed.Append("[msg]\n");
        seed.Append("motd=hello\n");
        File.WriteAllText(cfg, seed.ToString(), new UTF8Encoding(false));

        const int children = 4, per = 200;
        var tasks = new Task<(int code, string stdout)>[children];
        for (var i = 0; i < children; i++)
        {
            var idx = i.ToString();
            tasks[i] = Task.Run(() => RunChild(240_000, "writer", cfg, idx, per.ToString()));
        }
        Task.WaitAll(tasks);

        var text = File.ReadAllText(cfg);
        var scan = Scan(text);
        var childOk = tasks.Sum(t => ParseInt(t.Result.stdout, "OK="));
        var kKeys = scan.Items.Count(item => item.Key.StartsWith('k'));
        var misplaced = scan.Items.Count(item => item.Key.StartsWith('k') && !item.Group.Equals("account", StringComparison.OrdinalIgnoreCase));
        var ok = kKeys == children * per && scan.Dups == 0 && scan.BadLines == 0 && misplaced == 0 && childOk == children * per;
        Report("T1", "并发写 4 进程 × 200 键", ok,
            $"kkeys={kKeys} dups={scan.Dups} badLines={scan.BadLines} misplaced={misplaced} childOk={childOk}");
    }

    // ---------- T2：撕裂读 ----------

    private static void RunT2()
    {
        var t2Dir = Path.Combine(_dir, "t2");
        Directory.CreateDirectory(t2Dir);
        var file = Path.Combine(t2Dir, "config.ini");
        var sb = new StringBuilder();
        sb.Append("[data]\n");
        sb.Append("ver=0\n");
        var filler = new string('x', 180);
        for (var i = 0; i < 120; i++) sb.Append("s").Append(i).Append('=').Append(filler).Append('\n');
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));

        var writer = Task.Run(() => RunChild(240_000, "verwriter", file, "2500"));
        Thread.Sleep(150);
        var reader = Task.Run(() => RunChild(240_000, "reader", file, "15000"));
        Task.WaitAll(writer, reader);

        var bad = ParseInt(reader.Result.stdout, "BAD=");
        var ok = writer.Result.code == 0 && reader.Result.code == 0 && bad == 0;
        Report("T2", "撕裂读 写进程×读进程", ok,
            $"violations={bad} writerExit={writer.Result.code} readerExit={reader.Result.code}");
    }

    // ---------- T3：超时与诊断 ----------

    private static void RunT3(string logPath)
    {
        var t3Dir = Path.Combine(_dir, "t3");
        Directory.CreateDirectory(t3Dir);
        var cfg = Path.Combine(t3Dir, "config.ini");
        File.WriteAllText(cfg, "[server]\nname=alpha\n", new UTF8Encoding(false));
        var lockPath = cfg + ".lock";
        var ready = Path.Combine(_dir, "t3-ready.txt");
        if (File.Exists(ready)) File.Delete(ready);

        var holder = StartChild("hold", lockPath, "4000", ready);
        var waited = 0;
        while (!File.Exists(ready) && waited < 5000)
        {
            Thread.Sleep(50);
            waited += 50;
        }

        var z = new ZFile();
        var opened = z.FileOperate(cfg, "rwNFC");
        var sw = Stopwatch.StartNew();
        var writeOk = z.WriteFileMap("name", "beta");
        sw.Stop();
        z.Dispose();
        var elapsed = sw.ElapsedMilliseconds;

        var log = ReadLog(logPath);
        var diagnostic = log.Contains("跨进程锁超时") && log.Contains(lockPath);

        holder.WaitForExit(15_000);

        var z2 = new ZFile();
        var reopened = z2.FileOperate(cfg, "rwNFC");
        var sw2 = Stopwatch.StartNew();
        var afterOk = z2.WriteFileMap("name", "gamma");
        sw2.Stop();
        z2.Dispose();

        var ok = opened && !writeOk && elapsed >= 1500 && elapsed <= 3500 && diagnostic
                 && reopened && afterOk && sw2.ElapsedMilliseconds < 1500;
        Report("T3", "持锁时写超时 + 诊断三要素", ok,
            $"open={opened} writeOk={writeOk} waited={elapsed}ms diag={diagnostic} afterRelease={afterOk}/{sw2.ElapsedMilliseconds}ms");
    }

    // ---------- T4：读方法重入 ----------

    private static void RunT4()
    {
        var t4Dir = Path.Combine(_dir, "t4");
        Directory.CreateDirectory(t4Dir);
        var file = Path.Combine(t4Dir, "config.ini");
        File.WriteAllText(file, "[s]\nkey=7 &中文 %1-9 说明\n", new UTF8Encoding(false));

        var z = new ZFile();
        var opened = z.FileOperate(file, "rwNFC");
        var sw = Stopwatch.StartNew();
        var bin = z.ReadFileBin();
        var get = z.MapGet("key");
        var meta = z.MapGetMeta("key");
        var all = z.MapGetAll();
        var first = z.TxtGet(2);
        sw.Stop();
        z.Dispose();

        var ok = opened && bin.Length > 0 && get == "7" && meta != null && meta.Cn == "中文"
                 && all.Count == 1 && first == "key=7 &中文 %1-9 说明" && sw.ElapsedMilliseconds < 1500;
        Report("T4", "读方法嵌套重入不死锁", ok,
            $"get={get} cn={meta?.Cn} all={all.Count} binBytes={bin.Length} elapsed={sw.ElapsedMilliseconds}ms");
    }

    // ---------- T5：日志文件不参与加锁 ----------

    private static void RunT5()
    {
        var logFile = Path.Combine(_dir, "probe-" + DateTime.UtcNow.Ticks + ".log");
        var z = new ZFile();
        var opened = z.FileOperate(logFile, "rwNFC");
        for (var i = 0; i < 500; i++) z.WriteFileTxt("line " + i, true);
        z.Dispose();

        var hasLock = File.Exists(logFile + ".lock");
        Report("T5", "日志文件不生成 .lock", opened && !hasLock,
            $"log={Path.GetFileName(logFile)} lockExists={hasLock}");
    }

    // ---------- T6：同进程双实例 ----------

    private static void RunT6()
    {
        var t6Dir = Path.Combine(_dir, "t6");
        Directory.CreateDirectory(t6Dir);
        var file = Path.Combine(t6Dir, "config.ini");
        File.WriteAllText(file, "[account]\nmaxper=1\n", new UTF8Encoding(false));

        var a = new ZFile();
        var b = new ZFile();
        var opened = a.FileOperate(file, "rwNFC") && b.FileOperate(file, "rwNFC");
        var sw = Stopwatch.StartNew();
        var writesOk = true;
        for (var i = 0; i < 100; i++)
        {
            if (!a.ZXMWriteFileMap("a" + i, "1", "甲", null, null, ZxmMetaPolicy.Fill, "account")) writesOk = false;
            if (!b.ZXMWriteFileMap("b" + i, "1", "乙", null, null, ZxmMetaPolicy.Fill, "account")) writesOk = false;
        }
        sw.Stop();
        a.Dispose();
        b.Dispose();

        var scan = Scan(File.ReadAllText(file));
        var misplaced = scan.Items.Count(item => !item.Group.Equals("account", StringComparison.OrdinalIgnoreCase));
        var ok = opened && writesOk && scan.KeyLines == 201 && scan.Dups == 0 && scan.BadLines == 0
                 && misplaced == 0 && sw.ElapsedMilliseconds < 5000;
        Report("T6", "同进程双实例排队", ok,
            $"open={opened} writesOk={writesOk} keys={scan.KeyLines} dups={scan.Dups} misplaced={misplaced} elapsed={sw.ElapsedMilliseconds}ms");
    }

    // ---------- 子进程 ----------

    private static int Child(string[] a)
    {
        try
        {
            switch (a[1])
            {
                case "writer": return ChildWriter(a[2], int.Parse(a[3]), int.Parse(a[4]));
                case "verwriter": return ChildVerWriter(a[2], int.Parse(a[3]));
                case "reader": return ChildReader(a[2], int.Parse(a[3]));
                case "hold": return ChildHold(a[2], int.Parse(a[3]), a[4]);
                default: return 9;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("CHILDERR=" + ex.Message);
            return 8;
        }
    }

    private static int ChildWriter(string file, int index, int count)
    {
        var z = new ZFile();
        if (!z.FileOperate(file, "rwNFC"))
        {
            Console.WriteLine("OPENFAIL");
            return 2;
        }

        var ok = 0;
        for (var i = 0; i < count; i++)
        {
            if (z.ZXMWriteFileMap("k" + index + "_" + i, "v" + i, "测试", null, null, ZxmMetaPolicy.Fill, "account")) ok++;
        }
        z.Dispose();
        Console.WriteLine("OK=" + ok);
        return 0;
    }

    private static int ChildVerWriter(string file, int count)
    {
        var z = new ZFile();
        if (!z.FileOperate(file, "rwNFC")) return 2;
        for (var i = 0; i < count; i++) z.WriteFileMap("ver", i.ToString());
        z.Dispose();
        return 0;
    }

    private static int ChildReader(string file, int iterations)
    {
        var z = new ZFile();
        if (!z.FileOperate(file, "rwNFC")) return 2;
        var bad = 0;
        string? sample = null;
        for (var i = 0; i < iterations; i++)
        {
            var lines = z.ReadFileTxt();
            var keys = 0;
            var ver = false;
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '[' || line[0] == '#' || line[0] == ';') continue;
                if (line.IndexOf('=') <= 0) { keys = -1; break; }   // 半行
                keys++;
                if (line.StartsWith("ver=", StringComparison.Ordinal) && int.TryParse(line[4..], out _)) ver = true;
            }

            if (keys != 121 || !ver)
            {
                bad++;
                sample ??= $"iter={i} lines={lines.Count} keys={keys} ver={ver}";
            }
        }
        z.Dispose();
        Console.WriteLine("BAD=" + bad);
        if (sample != null) Console.WriteLine("SAMPLE=" + sample);
        return 0;
    }

    private static int ChildHold(string lockPath, int ms, string ready)
    {
        using var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(ready, "1");
        Thread.Sleep(ms);
        return 0;
    }

    // ---------- 工具 ----------

    private sealed record ScanResult(int KeyLines, int Dups, int BadLines, List<(string Key, string Group)> Items);

    private static ScanResult Scan(string text)
    {
        var items = new List<(string Key, string Group)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var group = "";
        var dups = 0;
        var badLines = 0;
        var keyLines = 0;

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
            if (line[0] == '[')
            {
                var close = line.LastIndexOf(']');
                group = close > 1 ? line[1..close].Trim() : "";
                continue;
            }

            var eq = raw.IndexOf('=');
            if (eq <= 0)
            {
                badLines++;
                continue;
            }

            var key = raw[..eq].Trim();
            keyLines++;
            if (!seen.Add(key)) dups++;
            items.Add((key, group));
        }

        return new ScanResult(keyLines, dups, badLines, items);
    }

    private static void Report(string id, string title, bool ok, string detail)
    {
        if (!ok) _fails++;
        Console.WriteLine($"[{id}] {title} => {(ok ? "PASS" : "FAIL")}  ({detail})");
    }

    private static Process StartChild(params string[] args)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("child");
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    private static (int code, string stdout) RunChild(int timeoutMs, params string[] args)
    {
        using var p = StartChild(args);
        var sb = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine("ERR " + e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch { }
            return (-1, sb.ToString());
        }
        p.WaitForExit();
        lock (sb) return (p.ExitCode, sb.ToString());
    }

    private static int ParseInt(string text, string tag)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith(tag, StringComparison.Ordinal) && int.TryParse(line[tag.Length..].Trim(), out var value)) return value;
        }
        return -1;
    }

    private static string ReadLog(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }
}
