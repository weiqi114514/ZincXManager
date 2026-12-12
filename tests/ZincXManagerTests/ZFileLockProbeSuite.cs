using System;  // 时间、环境变量与异常。
using System.Collections.Generic;  // List：套件与输出集合。
using System.Diagnostics;  // Process：运行独立探针。
using System.IO;  // 文件时间与临时目录。
using System.Linq;  // 计数、输出尾与路径检查。
using System.Text;  // Encoding / CodePagesEncodingProvider：按控制台代码页解码重定向流。
using System.Text.RegularExpressions;  // Regex：校验探针行格式。
using System.Threading;  // Thread：清理失败后的重试间隔。

namespace ZincXManagerTests;

/// <summary>套件 47：运行独立锁探针，校验跨进程锁与输出完整性。</summary>
public static class ZFileLockProbeSuite
{
    private const string BuildCommand = @"dotnet build tests\ZincXManagerLockProbe\ZincXManagerLockProbe.csproj -c Debug";
    private const string Sample = """
        dir=C:\Temp\zxm-lockprobe-fake
        [T1] 并发写 4 进程 × 200 键 => PASS  (kkeys=800 dups=0 badLines=0 misplaced=0 childOk=800)
        [T2] 撕裂读 写进程×读进程 => PASS  (violations=0 writerExit=0 readerExit=0)
        [T3] 持锁时写超时 + 诊断三要素 => PASS  (open=True writeOk=False waited=2010ms diag=True afterRelease=True/2ms)
        [T4] 读方法嵌套重入不死锁 => PASS  (get=7 cn=中文 all=1 binBytes=30 elapsed=27ms)
        [T5] 日志文件不生成 .lock => PASS  (log=probe-xxx.log lockExists=False)
        [T6] 同进程双实例排队 => PASS  (open=True writesOk=True keys=201 dups=0 misplaced=0 elapsed=82ms)

        ALL PASS
        """;

    /// <summary>记录解析器自测、探针断言与临时目录清理结果。</summary>
    public static void RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "47 ZFile 锁探针(真 4 进程并发 / 撕裂读 / 外部持锁)" };
        var tempRoot = "";
        try
        {
            r.Add("解析器判定完整输出通过", Parse(Sample, 0).Ok);
            r.Add("解析器判定 FAIL 行不通过", !Parse(Sample.Replace("诊断三要素 => PASS", "诊断三要素 => FAIL", StringComparison.Ordinal), 0).Ok);
            var withoutT4 = string.Join("\n", Sample.Split('\n').Where(line => !line.TrimStart().StartsWith("[T4]", StringComparison.Ordinal)));
            r.Add("解析器判定缺 T4 不通过", !Parse(withoutT4, 0).Ok);
            r.Add("解析器判定末行异常不通过", !Parse(Sample.Replace("ALL PASS", "FAILED=0", StringComparison.Ordinal), 0).Ok);
            r.Add("解析器判定退出码非 0 不通过", !Parse(Sample, 1).Ok);

            tempRoot = Path.Combine(Path.GetTempPath(), "zxm-lockprobe-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks);
            Directory.CreateDirectory(tempRoot);
            var repo = FindRepository();
            var exe = LocateExecutable(repo);
            var exists = File.Exists(exe);
            if (exists) r.Note("探针: " + exe);
            var fresh = exists && IsFresh(exe, repo);
            var configured = Environment.GetEnvironmentVariable("ZXM_LOCKPROBE_EXE");
            // 构建命令是相对仓库根的,套件运行时当前目录是 tests\ZincXManagerTests,必须写明执行位置。
            var hint = "；在仓库根执行: " + BuildCommand;
            var failure = exists ? "探针 exe 比源码旧，重建" + hint
                : !string.IsNullOrEmpty(configured) ? "变量指向的路径不存在：" + exe
                : "没找到探针 exe，先跑" + hint;
            r.Add("探针可执行文件在位且不比源码旧", fresh, fresh ? exe : failure);
            if (!fresh)
            {
                r.Note(failure + "；未运行探针。");
                return;
            }

            var output = new List<string>();
            var encoding = ReadProbeEncoding(r);
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding,
            };
            psi.Environment["TEMP"] = tempRoot;
            psi.Environment["TMP"] = tempRoot;
            using var process = new Process { StartInfo = psi };
            DataReceivedEventHandler receive = (_, e) =>
            {
                if (e.Data is not null) { lock (output) { output.Add(e.Data); } }
            };
            process.OutputDataReceived += receive;
            process.ErrorDataReceived += receive;
            if (!process.Start()) throw new InvalidOperationException("探针启动失败，检查 exe 后重跑。");
            var exited = false;
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                exited = process.WaitForExit(120000);
                if (!exited)
                {
                    process.Kill(true);
                    // 杀树后仍未退出时禁止无界等待，避免拖死整套回归。
                    if (!process.WaitForExit(5000)) throw new TimeoutException("探针杀进程树后 5 秒未退出，检查残留进程。");
                }
                process.WaitForExit();
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    if (!process.WaitForExit(5000)) throw new TimeoutException("探针清理时未退出，检查残留进程。");
                    process.WaitForExit();
                }
            }

            string text;
            lock (output) { text = string.Join("\n", output); }
            var parsed = Parse(text, process.ExitCode);
            var tail = string.Join(" | ", parsed.Lines.TakeLast(10));
            r.Add("探针在 120 秒内退出", exited, exited ? "" : "120 秒未退出，已杀进程树；尾部: " + tail);
            r.Add("探针退出码为 0", process.ExitCode == 0, "退出码: " + process.ExitCode + "；尾部: " + tail);
            // 判据用探针自己写进去再读回来的中文值(cn=中文),比数汉字个数稳:探针标题改成英文也不误红。
            // 解码按代码页 936 硬解,所以失败文案要自己说明前提,不让人去翻文档。
            r.Add("探针输出中文可读(编码对得上)", !text.Contains('\uFFFD') && text.Contains("cn=中文", StringComparison.Ordinal),
                "探针输出中文不可读（不含 cn=中文 或出现 U+FFFD）；本套件假定中文 Windows（代码页 936），"
                + "若在非中文系统请先看 chcp。尾部: " + tail);
            var wrongIds = Enumerable.Range(1, 6).Where(id => parsed.Tests[id - 1].Count != 1)
                .Select(id => "T" + id + "=" + parsed.Tests[id - 1].Count);
            r.Add("探针输出 T1 到 T6 各一行", parsed.Tests.All(lines => lines.Count == 1), string.Join("，", wrongIds));
            var names = new[]
            {
                "T1 跨进程并发写通过", "T2 写读并发无撕裂通过", "T3 持锁超时与诊断通过",
                "T4 读方法嵌套重入通过", "T5 日志文件不加锁通过", "T6 同进程双实例排队通过",
            };
            for (var i = 0; i < names.Length; i++)
            {
                var lines = parsed.Tests[i];
                r.Add(names[i], lines.Count == 1 && IsPass(lines[0]), string.Join(" | ", lines));
            }
            var t1 = parsed.Tests[0];
            var t1Line = t1.Count == 1 ? t1[0] : "";
            r.Add("T1 指标符合预期(kkeys=800 dups=0)", t1.Count == 1 && HasMetric(t1Line, "kkeys", 800) && HasMetric(t1Line, "dups", 0), t1Line);
            r.Add("探针末行为 ALL PASS", parsed.LastLine == "ALL PASS", "末行: " + parsed.LastLine);
            var dirs = parsed.Lines.Where(line => line.StartsWith("dir=", StringComparison.Ordinal)).ToArray();
            var inside = dirs.Length == 1 && IsInside(dirs[0][4..], tempRoot);
            r.Add("探针临时目录落在套件目录内", inside, dirs.Length == 0 ? "输出没有 dir= 行" : string.Join(" | ", dirs));
        }
        catch (Exception ex)
        {
            r.Fatal = ex.ToString();
        }
        finally
        {
            for (var attempt = 0; attempt < 3 && Directory.Exists(tempRoot); attempt++)
            {
                try { Directory.Delete(tempRoot, true); }
                catch (Exception ex)
                {
                    if (attempt == 2) r.Notes.Add("临时目录删除失败: " + tempRoot + "；" + ex.Message);
                    else Thread.Sleep(200);
                }
            }
            r.Add("套件临时目录已清理", !Directory.Exists(tempRoot), tempRoot);
            results.Add(r);
        }
    }

    private static Encoding ReadProbeEncoding(SuiteResult r)
    {
        try
        {
            // 探针未设 Console.OutputEncoding，重定向时按控制台代码页 936 输出。
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(936);
        }
        catch (Exception)
        {
            r.Note("探针输出编码回退 UTF-8（取不到 936）");
            return new UTF8Encoding(false);
        }
    }

    private static string? FindRepository()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; current is not null && depth <= 8; depth++, current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "ZincXManager.slnx"))) return current.FullName;
        }
        return null;
    }

    private static string LocateExecutable(string? repo)
    {
        var configured = Environment.GetEnvironmentVariable("ZXM_LOCKPROBE_EXE");
        if (!string.IsNullOrEmpty(configured)) return Path.GetFullPath(configured);
        if (repo is null) return "";
        // 回归自己跑在 Debug 还是 Release(net10.0 的上一级目录名),就优先选同配置的探针 exe;
        // 不用路径里是否出现 \Release\ 判断:仓库路径本身可能带这一段。
        var selfConfiguration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))
            ?.Name ?? "";
        var releaseFirst = string.Equals(selfConfiguration, "Release", StringComparison.OrdinalIgnoreCase);
        var configurations = releaseFirst ? new[] { "Release", "Debug" } : new[] { "Debug", "Release" };
        foreach (var configuration in configurations)
        {
            var bin = Path.Combine(repo, "tests", "ZincXManagerLockProbe", "bin", configuration);
            if (!Directory.Exists(bin)) continue;
            var candidate = Directory.EnumerateDirectories(bin, "net*", SearchOption.TopDirectoryOnly)
                .Select(directory => Path.Combine(directory, "ZincXManagerLockProbe.exe"))
                .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (candidate is not null) return candidate;
        }
        return "";
    }

    private static bool IsFresh(string exe, string? repo)
    {
        if (repo is null || !IsInside(exe, repo)) return true;
        var sources = new[]
        {
            Path.Combine(repo, "tests", "ZincXManagerLockProbe", "Program.cs"),
            Path.Combine(repo, "tests", "ZincXManagerLockProbe", "ZincXManagerLockProbe.csproj"),
            Path.Combine(repo, "ZincXManagerShared", "FileIO", "ZFile.cs"),
        };
        return sources.All(source => File.Exists(source) && File.GetLastWriteTimeUtc(exe) >= File.GetLastWriteTimeUtc(source));
    }

    private static bool IsInside(string path, string root)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private static bool IsPass(string line) => Regex.IsMatch(line, @"=> PASS(?:\s|$)", RegexOptions.CultureInvariant);

    private static bool HasMetric(string line, string name, int expected)
    {
        var matches = Regex.Matches(line, @"\b" + Regex.Escape(name) + @"=(\d+)\b", RegexOptions.CultureInvariant);
        return matches.Count == 1 && int.TryParse(matches[0].Groups[1].Value, out var value) && value == expected;
    }

    private static ProbeOutput Parse(string? text, int exitCode)
    {
        var parsed = new ProbeOutput();
        try
        {
            if (text is null) return parsed;
            using var reader = new StringReader(text);
            var valid = true;
            var directories = 0;
            while (reader.ReadLine() is { } original)
            {
                var line = original.TrimStart();
                if (string.IsNullOrWhiteSpace(line)) continue;
                parsed.Lines.Add(line);
                var match = Regex.Match(line, @"^\[T([1-6])\]", RegexOptions.CultureInvariant);
                if (match.Success)
                {
                    parsed.Tests[match.Groups[1].Value[0] - '1'].Add(line);
                    if (!Regex.IsMatch(line, @"^\[T[1-6]\]\s+.+\s+=> PASS(?:\s.*)?$", RegexOptions.CultureInvariant)) valid = false;
                }
                else if (line.StartsWith("dir=", StringComparison.Ordinal))
                {
                    directories++;
                    if (!Path.IsPathFullyQualified(line[4..])) valid = false;
                }
                else if (line != "ALL PASS") valid = false;
            }
            parsed.Ok = exitCode == 0 && valid && directories == 1 && parsed.Tests.All(lines => lines.Count == 1 && IsPass(lines[0]))
                && parsed.Lines.Count(line => line == "ALL PASS") == 1 && parsed.LastLine == "ALL PASS";
        }
        catch (Exception) { parsed.Ok = false; }
        return parsed;
    }

    private sealed class ProbeOutput
    {
        /// <summary>保留非空行原文，供失败详情取证。</summary>
        internal readonly List<string> Lines = new();
        /// <summary>保留每个编号的全部行，识别缺失与重复。</summary>
        internal readonly List<string>[] Tests = Enumerable.Range(0, 6).Select(_ => new List<string>()).ToArray();
        /// <summary>返回最后一条非空行。</summary>
        internal string LastLine => Lines.LastOrDefault() ?? "";
        /// <summary>表示输出格式与退出码均通过。</summary>
        internal bool Ok;
    }
}