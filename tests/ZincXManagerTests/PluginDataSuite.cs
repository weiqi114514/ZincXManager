using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ZincXManager.PluginApi;
using ZincXManagerServer.Plugins;
using ZincXManagerShared.FileIO;
using ZincXManagerShared.Logging;

namespace ZincXManagerTests;

/// <summary>
/// 套件 51：插件数据与日志（PluginLog / PluginData / 插件 API 边界 / 启动目录）。
/// <para>正常使用：五类写模式、多行、键值分组、UTF-8 与并发；异常使用：越界、坏字节、路径逃逸、缺失文件；
/// 启动目录与模块开关由真进程用例覆盖。</para>
/// </summary>
public static partial class PluginDataSuite
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs)
    {
var r = new SuiteResult { Name = "套件 51:插件数据与日志" };
        string tempRoot = Path.Combine(Path.GetTempPath(), "zxm-suite50-" + Guid.NewGuid().ToString("N")[..8]);
        var dataIds = new List<string>();
        var logIds = new List<string>();
        try
        {
            Directory.CreateDirectory(tempRoot);
            RunLogCases(r, tempRoot, logIds);
            RunApiBoundaryCases(r, tempRoot);
            RunHostCtxLogCase(r, logIds);
            RunDataBasicsCase(r, NewId("b", dataIds, logIds));
            RunWriteTextLineCase(r, NewId("l", dataIds, logIds));
            RunMultilineCase(r, NewId("m", dataIds, logIds));
            RunReplaceCase(r, NewId("x", dataIds, logIds));
            RunMapCase(r, NewId("k", dataIds, logIds));
            RunPathBoundaryCase(r, NewId("p", dataIds, logIds));
            await RunConcurrencyCaseAsync(r, NewId("c", dataIds, logIds));
            RunRootLayoutCase(r);
            await RunBoundaryCasesAsync(r, tempRoot, dataIds, logIds);
            RunStartupProcessCases(r, tempRoot, debugMs);
        }
        catch (Exception ex)
        {
        r.Add("套件 51 未抛未处理异常", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            foreach (string id in dataIds)
            {
                try { if (Directory.Exists(DataPath(id))) Directory.Delete(DataPath(id), true); } catch { }
            }
            foreach (string id in logIds)
            {
                try { if (Directory.Exists(LogDir(id))) Directory.Delete(LogDir(id), true); } catch { }
            }
            TryDelete(tempRoot);
            results.Add(r);
        }
    }

    private static string NewId(string prefix, List<string> dataIds, List<string> logIds)
    {
        string id = prefix + "50" + Guid.NewGuid().ToString("N")[..8];
        dataIds.Add(id);
        logIds.Add(id);
        return id;
    }

    private static void TryDelete(string dir)
    {
        for (int i = 0; i < 4; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; } catch { Thread.Sleep(150); }
        }
    }

    private static string DataPath(string id) => Path.Combine(AppContext.BaseDirectory, "Data", "Plugin", id);
    private static string LogDir(string id) => Path.Combine(AppContext.BaseDirectory, "logs", "plg", id);
    private static string PathOf(string id, string name) => Path.Combine(DataPath(id), name.Replace('/', Path.DirectorySeparatorChar));

    private static string Show(string[]? value) => value is null ? "(null)" : "[" + string.Join(" | ", value) + "]";
    private static string Show(IEnumerable<string> lines) => "[" + string.Join(" | ", lines.Select(static l => l.Replace("\r", "\\r").Replace("\n", "\\n"))) + "]";
    private static bool LinesEqual(IEnumerable<string> expected, IEnumerable<string> actual) => expected.SequenceEqual(actual, StringComparer.Ordinal);
    private static string ReadTextFile(string path) => File.ReadAllText(path, Encoding.UTF8);

    private static void Seed(string id, string name, params string[] lines)
    {
        Directory.CreateDirectory(DataPath(id));
        string text = lines.Length == 0 ? string.Empty : string.Join("\n", lines) + "\n";
        File.WriteAllText(PathOf(id, name), text, Utf8NoBom);
    }

    private static string ReadLog(string id)
    {
        string dir = LogDir(id);
        if (!Directory.Exists(dir)) return string.Empty;
        return string.Join("\n", Directory.GetFiles(dir, id + "-*.log").OrderBy(static f => f, StringComparer.Ordinal).Select(ReadTextFile));
    }

    private static string[] LogLines(string id)
    {
        string text = ReadLog(id);
        return text.Length == 0 ? Array.Empty<string>() : text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? LineEndingWith(string[] lines, string message) =>
        lines.FirstOrDefault(l => l.EndsWith(" " + message, StringComparison.Ordinal));

    private static bool LineMatches(string? line, string level, string className, string id, string message)
    {
        if (line is null) return false;
        string pattern = "^\\[" + Regex.Escape(level) + "\\] \\[\\d{2}:\\d{2}:\\d{2}\\] \\[" + Regex.Escape(className)
            + "/[^\\]]+\\] \\[" + Regex.Escape(id) + "\\] " + Regex.Escape(message) + "$";
        return Regex.IsMatch(line, pattern);
    }

    // ================================================================== 日志

    private static void RunLogCases(SuiteResult r, string tempRoot, List<string> logIds)
    {
        string id = "g50" + Guid.NewGuid().ToString("N")[..8];
        logIds.Add(id);
        LogLevel previousLevel = Logger.GetLevel();
        string mainDir = Path.Combine(tempRoot, "MLog");
        string mainPath = string.Empty;
        bool opened = false;
        bool mainClosed = false;
        try
        {
            Logger.SetLevel(LogLevel.Debug);
            opened = Logger.OpenDefaultLogFile("ZXMS", out mainPath, mainDir);

            var first = new PluginLog(id);
            string expectedDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "logs", "plg", id));
            r.Add("日志:LogDirectory 是绝对路径且为 logs\\plg\\<id>",
                Path.IsPathRooted(first.LogDirectory) && string.Equals(Path.GetFullPath(first.LogDirectory), expectedDir, StringComparison.OrdinalIgnoreCase),
                first.LogDirectory);
            r.Add("日志:构造 PluginLog 不提前建目录也不提前给文件路径",
                !Directory.Exists(first.LogDirectory) && first.FilePath is null,
                $"dir={Directory.Exists(first.LogDirectory)} file={first.FilePath ?? "(null)"}");

            first.Debug("m-debug");
            first.Trace("m-trace");
            first.Info("m-info");
            first.Warn("m-warn");
            first.Error("m-error");
            first.Fatal("m-fatal");
            first.Write(LogLevel.Info, "m-write-info");
            first.Write(LogLevel.Warning, "m-write-warn");

            string? file = first.FilePath;
            r.Add("日志:首次写入后 FilePath 指向真实文件", file is not null && File.Exists(file), file ?? "(null)");
            if (file is null) return;
            string fileName = Path.GetFileName(file);
            r.Add("日志:文件名前缀为 <id>- 且形如 <id>-yyyy-MM-dd_HH-mm-ss.log",
                Regex.IsMatch(fileName, "^" + Regex.Escape(id) + @"-\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.log$"),
                fileName);
            r.Add("日志:文件落在 logs\\plg\\<id> 目录", string.Equals(Path.GetFullPath(Path.GetDirectoryName(file)!), expectedDir, StringComparison.OrdinalIgnoreCase),
                Path.GetDirectoryName(file) ?? "(null)");

            string[] lines = LogLines(id);
            var expectedLevels = new (string Message, string Level)[]
            {
                ("m-debug", "Debug"), ("m-trace", "Trace"), ("m-info", "Info"), ("m-warn", "Warn"),
                ("m-error", "Error"), ("m-fatal", "Fatal"), ("m-write-info", "Info"), ("m-write-warn", "Warn"),
            };
            foreach (var (message, level) in expectedLevels)
            {
                string? line = LineEndingWith(lines, message);
                r.Add($"日志:{level} 实例方法写入 {message} 且带 [等级] [时分秒] [类/线程] [<id>] 标签",
                    LineMatches(line, level, "PluginDataSuite", id, message), line ?? "(无该行)");
            }

            // 主日志对照：同一进程同时写主日志与插件日志，两边不串。
            Logger.Log(LogLevel.Info, "suite50-main-marker");
            mainClosed = ZFile.logF.CloseFile();
            string mainText = File.Exists(mainPath) ? ReadTextFile(mainPath) : string.Empty;
            r.Add("日志:主日志文件已打开且写入主日志标记", opened && mainClosed && mainText.Contains("suite50-main-marker", StringComparison.Ordinal),
                $"opened={opened} closed={mainClosed} path={mainPath}");
            r.Add("日志:主日志 MLog\\ZXMS*.log 不含任何插件日志行",
                mainText.Length > 0 && !mainText.Contains("m-info", StringComparison.Ordinal) && !mainText.Contains("m-fatal", StringComparison.Ordinal)
                && !mainText.Contains("[" + id + "]", StringComparison.Ordinal),
                "主日志长度=" + mainText.Length);

            var second = new PluginLog(id);
            r.Add("日志:同 id 第二个实例共享同一文件路径", string.Equals(second.FilePath, first.FilePath, StringComparison.OrdinalIgnoreCase),
                $"first={(first.FilePath ?? "(null)")} second={(second.FilePath ?? "(null)")}");
            second.Info("m-second-instance");
            first.Info("m-after-second");
            string all = ReadLog(id);
            r.Add("日志:同 id 多实例按同一个文件追加",
                all.Contains("m-second-instance", StringComparison.Ordinal) && all.Contains("m-after-second", StringComparison.Ordinal),
                "行数=" + LogLines(id).Length);

            string otherId = id + "x";
            logIds.Add(otherId);
            var other = new PluginLog(otherId);
            other.Info("m-other-id");
            string? otherFile = other.FilePath;
            r.Add("日志:不同 id 分目录且文件前缀各自为 <id>-",
                otherFile is not null && Directory.GetFiles(LogDir(otherId), otherId + "-*.log").Length == 1
                && !string.Equals(Path.GetFullPath(other.LogDirectory), expectedDir, StringComparison.OrdinalIgnoreCase)
                && !ReadLog(id).Contains("m-other-id", StringComparison.Ordinal),
                otherFile ?? "(null)");
            r.Add("日志:不同 id 的目录都位于 logs\\plg\\<id>",
                string.Equals(Path.GetFullPath(other.LogDirectory), Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "logs", "plg", otherId)), StringComparison.OrdinalIgnoreCase),
                other.LogDirectory);
        }
        finally
        {
            if (!mainClosed) { try { ZFile.logF.CloseFile(); } catch { } }
            Logger.SetLevel(previousLevel);
        }
    }

    // ================================================================== API 边界

    private static (bool Success, string Errors) CompileExternalProbe(string name, string source)
    {
        var references = new List<MetadataReference>(PluginCompiler.FrameworkReferenceItems)
        {
            MetadataReference.CreateFromFile(typeof(IZxmPlugin).Assembly.Location),
        };
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Default), name + ".cs");
        CSharpCompilation compilation = CSharpCompilation.Create(name, new[] { tree }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var output = new MemoryStream();
        var emit = compilation.Emit(output);
        string errors = string.Join(" | ", emit.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Take(4).Select(static d => d.ToString()));
        return (emit.Success, errors);
    }

    private static void RunApiBoundaryCases(SuiteResult r, string tempRoot)
    {
        string stamp = Guid.NewGuid().ToString("N")[..8];
        var forbidden = new (string Name, string Source, string ExpectCode)[]
        {
            ("Logger.Log", "using ZincXManagerShared.Logging; public static class P { public static void F() { Logger.Log(LogLevel.Info, \"x\"); } }", "CS0122|CS0117"),
            ("Logger.EchoToConsole", "using ZincXManagerShared.Logging; public static class P { public static void F() { Logger.EchoToConsole = false; } }", "CS0122|CS0117"),
            ("PluginLog.Log", "using ZincXManager.PluginApi; using ZincXManagerShared.Logging; public static class P { public static void F() { PluginLog.Log(LogLevel.Info, \"x\"); } }", "CS0122|CS0117"),
            ("派生 Logger 调 Emit", "using ZincXManagerShared.Logging; public class P : Logger { public void F() { Emit(LogLevel.Info, \"x\", LogLayout.Inline, \"\", 0); } }", "CS0122"),
        };
        foreach (var probe in forbidden)
        {
            var (success, errors) = CompileExternalProbe("Probe_" + stamp + "_" + Math.Abs(probe.Name.GetHashCode()), probe.Source);
            r.Add($"API 边界:外部动态程序集调用 {probe.Name} 必须编译失败",
                !success && probe.ExpectCode.Split('|').Any(c => errors.Contains(c, StringComparison.Ordinal)), errors);
        }

        string positive = "using System; using ZincXManager.PluginApi; using ZincXManagerShared.Logging; "
            + "public class P { public void F() { var log = new PluginLog(\"probe\"); log.Info(\"ok\"); log.Write(LogLevel.Warning, \"w\"); "
            + "var data = new PluginData(\"probe\"); data.CreateDat(\"a.txt\"); _ = data.Directory; } }";
        var (posOk, posErrors) = CompileExternalProbe("ProbePositive" + stamp, positive);
        r.Add("API 边界:外部动态程序集可用 PluginLog 实例方法与 PluginData", posOk, posErrors);

        string[] hostNames =
        {
            "ZincXManagerServer", "ZincXManagerOServer", "ZincXManagerClient", "ZincXManagerChat", "ZincXManagerTests",
            "ZincXManagerLockProbe", "ZincXManagerLicTool", "ZincXManagerShared", "ZincXManager.PluginApi",
        };
        foreach (string name in hostNames)
        {
            r.Add($"API 边界:IsHostAssembly 排除 {name}", PluginLoadContext.IsHostAssembly(name) && PluginLoadContext.IsHostAssembly(name.ToLowerInvariant()),
                "lower=" + PluginLoadContext.IsHostAssembly(name.ToLowerInvariant()));
        }
        r.Add("API 边界:IsHostAssembly 不排除正常自定义库名", !PluginLoadContext.IsHostAssembly("MyCustomLib"),
            "MyCustomLib=" + PluginLoadContext.IsHostAssembly("MyCustomLib"));

        string pkg = Path.Combine(tempRoot, "libmap-" + stamp);
        Directory.CreateDirectory(Path.Combine(pkg, "lib"));
        File.WriteAllText(Path.Combine(pkg, "plugin.json"), "{}", Utf8NoBom);
        foreach (string name in hostNames)
        {
            File.WriteAllBytes(Path.Combine(pkg, "lib", name + ".dll"), new byte[] { 0x4D, 0x5A, 1 });
        }
        File.WriteAllBytes(Path.Combine(pkg, "lib", "MyCustomLib.dll"), new byte[] { 0x4D, 0x5A, 2, 3 });
        PluginSource? source = PluginSource.OpenDirectory(pkg, out string code, out string detail);
        r.Add("API 边界:含冒名与正常库的目录包可打开", source is not null, code + " " + detail);
        if (source is null) return;
        IReadOnlyDictionary<string, byte[]> map = PluginLoadContext.BuildLibMap(source);
        r.Add("API 边界:BuildLibMap 只收正常自定义库，7 个友元名+契约名+旧名全部排除",
            map.Count == 1 && map.ContainsKey("MyCustomLib") && map["MyCustomLib"].Length == 4
            && hostNames.All(n => !map.ContainsKey(n)),
            "keys=[" + string.Join(",", map.Keys) + "]");
    }

    // ================================================================== ctx 日志

    private static void RunHostCtxLogCase(SuiteResult r, List<string> logIds)
    {
        string id = "h50" + Guid.NewGuid().ToString("N")[..8];
        logIds.Add(id);
        string json = "{\"name\":\"" + id + "\",\"id\":\"" + id + "\",\"version\":\"1.0.0\",\"description\":\"ctx log probe\","
            + "\"zxm\":\">=0.5.0\",\"loader\":[1],\"requires\":[],\"files\":[{\"path\":\"probe.cs\"}]}";
        PluginManifest? manifest = PluginManifest.TryParse(json, out string code, out string detail);
        r.Add("ctx:测试清单可解析", manifest is not null, code + " " + detail);
        if (manifest is null) return;
        manifest.PackagePath = "plugin.json";
        PluginLoadContext loadContext = new(id);
        var host = new PluginHost(manifest, loadContext, new CtxLogPlugin(), new NoDependencies());
        bool entered = host.TryEnter(out string errorCode, out string errorDetail);
        r.Add("ctx:宿主调用插件 Enter 成功", entered, errorCode + " " + errorDetail);
        if (!entered) return;

        string[] files = Directory.Exists(LogDir(id)) ? Directory.GetFiles(LogDir(id), id + "-*.log") : Array.Empty<string>();
        r.Add("ctx:Enter 后插件日志文件已生成且仅一份", files.Length == 1 && Regex.IsMatch(Path.GetFileName(files[0]), "^" + Regex.Escape(id) + @"-\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.log$"),
            string.Join(" | ", files.Select(Path.GetFileName)));
        if (files.Length != 1) return;
        string[] lines = LogLines(id);
        string? loggerLine = LineEndingWith(lines, "ctx-logger-info");
        string? ctxLine = LineEndingWith(lines, "ctx-log-info");
        r.Add("ctx:ctx.Logger.Info 与 ctx.Log 写入同一文件且均为 [Info] 带插件标签",
            LineMatches(loggerLine, "Info", "PluginDataSuite", id, "ctx-logger-info")
            && LineMatches(ctxLine, "Info", "PluginHost", id, "ctx-log-info"),
            $"logger={loggerLine ?? "(无)"} | ctx={ctxLine ?? "(无)"}");
        string? nullLine = LineEndingWith(lines, "(null)");
        r.Add("ctx:ctx.Log(null) 仍记 (null)", LineMatches(nullLine, "Info", "PluginHost", id, "(null)"), nullLine ?? "(无该行)");

        int maxText = Math.Max(0, PluginHost.LogMaxChars - id.Length - "[] ".Length);
        string? longLine = lines.FirstOrDefault(l => l.Contains(new string('长', 20), StringComparison.Ordinal));
        string tag = "[" + id + "] ";
        int tagIndex = longLine?.LastIndexOf(tag, StringComparison.Ordinal) ?? -1;
        string payload = tagIndex >= 0 && longLine is not null ? longLine[(tagIndex + tag.Length)..] : string.Empty;
        string expectedPayload = new string('长', maxText) + "…";
        r.Add("ctx:ctx.Log 超长行截断到 500 字符（含标签）且以省略号结尾",
            longLine is not null && payload == expectedPayload && longLine[tagIndex..].Length == 501,
            $"含标签长度={(longLine is not null && tagIndex >= 0 ? longLine[tagIndex..].Length : -1)} 期望=501 文本长度={payload.Length} 期望文本长度={expectedPayload.Length}");

        var direct = new PluginLog(id);
        r.Add("ctx:ctx 日志与直接 new PluginLog(id) 指向同一文件", string.Equals(direct.FilePath, files[0], StringComparison.OrdinalIgnoreCase),
            $"direct={direct.FilePath ?? "(null)"} ctx={files[0]}");
        direct.Info("direct-same-file");
        string shared = ReadLog(id);
        r.Add("ctx:直接 PluginLog 与 ctx.Log 共享文件内容",
            shared.Contains("ctx-log-info", StringComparison.Ordinal) && shared.Contains("direct-same-file", StringComparison.Ordinal),
            "行数=" + LogLines(id).Length);
    }

    private sealed class CtxLogPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx)
        {
            ctx.Logger.Info("ctx-logger-info");
            ctx.Log("ctx-log-info");
            ctx.Log(null!);
            ctx.Log(new string('长', 700));
            return null;
        }

        public void Exit() { }
    }

    private sealed class NoDependencies : IPluginDependencySource
    {
        public IPluginService? FindService(string pluginId) => null;
        public PluginState? FindState(string pluginId) => null;
    }

    // ================================================================== PluginData 基础

    private static void RunDataBasicsCase(SuiteResult r, string id)
    {
        var d = new PluginData(id);
        string expectedDirectory = Path.Combine(AppContext.BaseDirectory, "Data", "Plugin", id);
        r.Add("数据:实例构造后 Directory 为绝对路径 Data\\Plugin\\<id>",
            Path.IsPathRooted(d.Directory) && string.Equals(Path.GetFullPath(d.Directory), Path.GetFullPath(expectedDirectory), StringComparison.OrdinalIgnoreCase),
            d.Directory);
        r.Add("数据:新实例 OldLine 初始为 0", d.OldLine == 0, d.OldLine.ToString());

        r.Add("数据:CreateDat 新建空文件返回 true", d.CreateDat("empty.txt") && File.Exists(PathOf(id, "empty.txt")), PathOf(id, "empty.txt"));
        r.Add("数据:CreateDat 目标已存在返回 false", !d.CreateDat("empty.txt"), "第二次 CreateDat");
        r.Add("数据:CreateFolder 新建目录返回 true", d.CreateFolder("sub") && Directory.Exists(PathOf(id, "sub")), PathOf(id, "sub"));
        r.Add("数据:CreateFolder 嵌套目录一并建出", d.CreateFolder("sub/deep") && Directory.Exists(PathOf(id, "sub/deep")), PathOf(id, "sub/deep"));
        r.Add("数据:CreateDat 带子路径一并建父目录", d.CreateDat("sub/deep/nested.txt") && File.Exists(PathOf(id, "sub/deep/nested.txt")), PathOf(id, "sub/deep/nested.txt"));
        r.Add("数据:CreateFolder 目标已存在返回 false", !d.CreateFolder("sub/deep"), "第二次 CreateFolder");
        r.Add("数据:CreateDat 目标同名目录已存在返回 false", !d.CreateDat("sub"), "对目录名 CreateDat");

        // 静态入口与实例入口都走 Data\Plugin\<id>；用户要求两种入口并存（插件方面.md D5）。
        const string staticFile = "static-entry.txt";
        bool staticCreated = PluginData.CreateDat(id, staticFile);
        string staticWritten = PluginData.WriteTextLine(id, staticFile, "1", "S", WriteMode.NewLine);
        string staticLine = PluginData.ReadTextLine(id, staticFile, 0);
        string[] staticAll = PluginData.ReadText(id, staticFile);
        r.Add("数据:静态入口 CreateDat/WriteTextLine/ReadTextLine/ReadText 可用且与实例共享数据目录",
            staticCreated && staticWritten == "WriteSucceeded" && staticLine == "S"
            && LinesEqual(new[] { "S" }, staticAll) && LinesEqual(new[] { "S" }, d.ReadText(staticFile))
            && File.Exists(PathOf(id, staticFile)),
            $"创建={staticCreated} 写={staticWritten} 读行={staticLine} 读全={Show(staticAll)}");

        r.Add("数据:空文件 ReadText 返回空数组", d.ReadText("empty.txt").Length == 0, Show(d.ReadText("empty.txt")));
        r.Add("数据:空文件 ReadTextLine(0) 返回 ValueOutOfRange", d.ReadTextLine("empty.txt", 0) == "ValueOutOfRange", d.ReadTextLine("empty.txt", 0));
        r.Add("数据:读不存在的文件 ReadText 返回单元素 [FileNotFound]",
            Show(d.ReadText("missing.txt")) == "[FileNotFound]", Show(d.ReadText("missing.txt")));
        r.Add("数据:读不存在的文件 ReadTextLine 返回 FileNotFound", d.ReadTextLine("missing.txt", 0) == "FileNotFound", d.ReadTextLine("missing.txt", 0));
        r.Add("数据:读不存在的文件 ReadMapValue 返回单元素 [FileNotFound]", Show(d.ReadMapValue("missing.txt", "k")) == "[FileNotFound]", Show(d.ReadMapValue("missing.txt", "k")));
        r.Add("数据:读不存在的文件 ReadMapGroup/ReadMapKey 返回单元素 [FileNotFound]",
            Show(d.ReadMapGroup("missing.txt", "G")) == "[FileNotFound]" && Show(d.ReadMapKey("missing.txt", "v")) == "[FileNotFound]",
            $"Group={Show(d.ReadMapGroup("missing.txt", "G"))} Key={Show(d.ReadMapKey("missing.txt", "v"))}");
        r.Add("数据:读不存在的目录 ReadText 返回单元素 [DirectoryNotFound]",
            Show(d.ReadText("x.txt", "no-such-dir")) == "[DirectoryNotFound]", Show(d.ReadText("x.txt", "no-such-dir")));
        r.Add("数据:读不存在的目录 ReadTextLine 返回 DirectoryNotFound", d.ReadTextLine("x.txt", 0, "no-such-dir") == "DirectoryNotFound", d.ReadTextLine("x.txt", 0, "no-such-dir"));
        r.Add("数据:写不存在的文件 WriteTextLine 返回 FileNotFound 且不创建",
            d.WriteTextLine("missing.txt", "1", "X", WriteMode.NewLine) == "FileNotFound" && !File.Exists(PathOf(id, "missing.txt")),
            d.WriteTextLine("missing.txt", "1", "X", WriteMode.NewLine));

        // 合法无 BOM UTF-8 + 混合换行：读出不带 \r，写回不带 BOM 且统一为 Environment.NewLine。
        Directory.CreateDirectory(DataPath(id));
        File.WriteAllText(PathOf(id, "utf8.txt"), "第一行\r\n第二行\n第三行", Utf8NoBom);
        string[] mixed = d.ReadText("utf8.txt");
        r.Add("数据:CRLF/LF 混合文本读出三行且行内不带 \\r",
            mixed.Length == 3 && LinesEqual(new[] { "第一行", "第二行", "第三行" }, mixed) && mixed.All(l => !l.Contains('\r')),
            Show(mixed));
        r.Add("数据:ReadTextLine 0 基读取", d.ReadTextLine("utf8.txt", 0) == "第一行" && d.ReadTextLine("utf8.txt", 1) == "第二行" && d.ReadTextLine("utf8.txt", 2) == "第三行",
            $"0={d.ReadTextLine("utf8.txt", 0)} 1={d.ReadTextLine("utf8.txt", 1)} 2={d.ReadTextLine("utf8.txt", 2)}");
        r.Add("数据:ReadTextLine 越界（负数与等于行数）返回 ValueOutOfRange",
            d.ReadTextLine("utf8.txt", -1) == "ValueOutOfRange" && d.ReadTextLine("utf8.txt", 3) == "ValueOutOfRange",
            $"-1={d.ReadTextLine("utf8.txt", -1)} 3={d.ReadTextLine("utf8.txt", 3)}");
        string writeUtf8 = d.WriteTextLine("utf8.txt", "1", "新第一行", WriteMode.Overwrite);
        byte[] bytes = File.ReadAllBytes(PathOf(id, "utf8.txt"));
        string raw = ReadTextFile(PathOf(id, "utf8.txt"));
        string[] afterUtf8 = d.ReadText("utf8.txt");
        r.Add("数据:写回 UTF-8 无 BOM 且行尾统一为 Environment.NewLine",
            writeUtf8 == "WriteSucceeded" && !(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            && LinesEqual(new[] { "新第一行", "第二行", "第三行" }, afterUtf8)
            && raw == string.Join(Environment.NewLine, "新第一行", "第二行", "第三行") + Environment.NewLine,
            $"结果={writeUtf8} 行={Show(afterUtf8)} 字节头={Convert.ToHexString(bytes.AsSpan(0, Math.Min(3, bytes.Length)))}");

        // 严格 UTF-8：非法字节只报 ReadFailed，不覆盖原字节。
        byte[] invalid = { 0xFF, 0xFE, 0x41 };
        File.WriteAllBytes(PathOf(id, "bad.txt"), invalid);
        r.Add("数据:非法 UTF-8 ReadText 返回单元素 [ReadFailed]", Show(d.ReadText("bad.txt")) == "[ReadFailed]", Show(d.ReadText("bad.txt")));
        r.Add("数据:非法 UTF-8 ReadTextLine 返回 ReadFailed", d.ReadTextLine("bad.txt", 0) == "ReadFailed", d.ReadTextLine("bad.txt", 0));
        r.Add("数据:非法 UTF-8 写入前读取失败返回 ReadFailed 且字节不变",
            d.WriteTextLine("bad.txt", "1", "X", WriteMode.Overwrite) == "ReadFailed"
            && File.ReadAllBytes(PathOf(id, "bad.txt")).SequenceEqual(invalid),
            d.WriteTextLine("bad.txt", "1", "X", WriteMode.Overwrite));
        r.Add("数据:失败路径写入插件日志（ReadFailed 为 Error）",
            LogLines(id).Any(l => Regex.IsMatch(l, "^\\[Error\\] \\[\\d{2}:\\d{2}:\\d{2}\\] \\[PluginData/[^\\]]+\\] \\[" + Regex.Escape(id) + "\\] ReadFailed：")),
            LogLines(id).FirstOrDefault(l => l.Contains("ReadFailed", StringComparison.Ordinal)) ?? "(无日志)");
    }

    // ================================================================== WriteTextLine

    private static void RunWriteTextLineCase(SuiteResult r, string id)
    {
        var d = new PluginData(id);
        const string file = "lines.txt";
        d.CreateDat(file);

        // 空白行：NewLine/Overwrite/Append/Prepend 直接写当前行；Replace 报 WARN LineIsSpace 且文件不变。
        foreach (WriteMode mode in new[] { WriteMode.NewLine, WriteMode.Overwrite, WriteMode.Append, WriteMode.Prepend })
        {
            Seed(id, file, "A", "", "B");
            string result = d.WriteTextLine(file, "2", "X", mode);
            string[] lines = d.ReadText(file);
            r.Add($"WriteTextLine:空白行 {mode} 直接写当前行且 OldLine=2",
                result == "WriteSucceeded" && LinesEqual(new[] { "A", "X", "B" }, lines) && d.OldLine == 2,
                $"结果={result} 行={Show(lines)} OldLine={d.OldLine}");
        }
        Seed(id, file, "A", " ", "B");
        int oldBefore = d.OldLine;
        string blankReplace = d.WriteTextLine(file, "2", "X", WriteMode.Replace, "q");
        r.Add("WriteTextLine:空白行 Replace 失败 LineIsSpace、文件不变、OldLine 不变",
            blankReplace == "LineIsSpace" && LinesEqual(new[] { "A", " ", "B" }, d.ReadText(file)) && d.OldLine == oldBefore,
            $"结果={blankReplace} 行={Show(d.ReadText(file))} OldLine={d.OldLine} 之前={oldBefore}");
        r.Add("WriteTextLine:空白行 Replace 的日志等级为 Warn 且含 LineIsSpace",
            LogLines(id).Any(l => Regex.IsMatch(l, "^\\[Warn\\] \\[\\d{2}:\\d{2}:\\d{2}\\] \\[PluginData/[^\\]]+\\] \\[" + Regex.Escape(id) + "\\] LineIsSpace：")),
            LogLines(id).FirstOrDefault(l => l.Contains("LineIsSpace", StringComparison.Ordinal)) ?? "(无日志)");

        // 越界数字行号：在末行按五种模式写入。
        var outOfRange = new (WriteMode Mode, string? Content, string[] Expected, int OldLine)[]
        {
            (WriteMode.NewLine, null, new[] { "A", "B", "X" }, 3),
            (WriteMode.Overwrite, null, new[] { "A", "X" }, 2),
            (WriteMode.Append, null, new[] { "A", "BX" }, 2),
            (WriteMode.Prepend, null, new[] { "A", "XB" }, 2),
            (WriteMode.Replace, "B", new[] { "A", "X" }, 2),
        };
        foreach (var c in outOfRange)
        {
            Seed(id, file, "A", "B");
            string result = d.WriteTextLine(file, "99", "X", c.Mode, c.Content);
            string[] lines = d.ReadText(file);
            r.Add($"WriteTextLine:数字行号大于总行数时 {c.Mode} 按末行写入且 OldLine={c.OldLine}",
                result == "WriteSucceeded" && LinesEqual(c.Expected, lines) && d.OldLine == c.OldLine,
                $"结果={result} 行={Show(lines)} OldLine={d.OldLine}");
        }

        Seed(id, file, "A", "B");
        string upResult = d.WriteTextLine(file, "UP", "X", WriteMode.NewLine);
        r.Add("WriteTextLine:up 大小写不敏感，NewLine 插到首行前且 OldLine=1",
            upResult == "WriteSucceeded" && LinesEqual(new[] { "X", "A", "B" }, d.ReadText(file)) && d.OldLine == 1,
            $"结果={upResult} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");
        Seed(id, file, "A", "B");
        string downResult = d.WriteTextLine(file, "dOwN", "X", WriteMode.NewLine);
        r.Add("WriteTextLine:down 大小写不敏感，NewLine 插到末行后且 OldLine=3",
            downResult == "WriteSucceeded" && LinesEqual(new[] { "A", "B", "X" }, d.ReadText(file)) && d.OldLine == 3,
            $"结果={downResult} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");
        Seed(id, file, "A", "B");
        string firstLineResult = d.WriteTextLine(file, "1", "X", WriteMode.NewLine);
        r.Add("WriteTextLine:非空白数字行号 NewLine 插在该行之后",
            firstLineResult == "WriteSucceeded" && LinesEqual(new[] { "A", "X", "B" }, d.ReadText(file)) && d.OldLine == 2,
            $"结果={firstLineResult} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");

        Seed(id, file, "A");
        oldBefore = d.OldLine;
        bool invalidOK = true;
        string invalidDetail = string.Empty;
        foreach (string bad in new[] { "0", "-1", "", "abc" })
        {
            string res = d.WriteTextLine(file, bad, "X", WriteMode.NewLine);
            bool ok = res == "ValueOutOfRange" && LinesEqual(new[] { "A" }, d.ReadText(file)) && d.OldLine == oldBefore;
            if (!ok) { invalidOK = false; invalidDetail += $"{bad}->{res};"; }
        }
        r.Add("WriteTextLine:行号 0/负数/空串/非数字返回 ValueOutOfRange 且文件、OldLine 不变", invalidOK, invalidDetail.Length == 0 ? "全部符合" : invalidDetail);

        string badMode = d.WriteTextLine(file, "1", "X", (WriteMode)99);
        r.Add("WriteTextLine:非法 WriteMode 返回 ValueOutOfRange 且文件不变",
            badMode == "ValueOutOfRange" && LinesEqual(new[] { "A" }, d.ReadText(file)) && d.OldLine == oldBefore, badMode);
        string noReplace = d.WriteTextLine(file, "1", "X", WriteMode.Replace, null);
        string emptyReplace = d.WriteTextLine(file, "1", "X", WriteMode.Replace, "");
        r.Add("WriteTextLine:Replace 缺 ContentToReplace 返回 ContentToReplaceNotFound 且文件、OldLine 不变",
            noReplace == "ContentToReplaceNotFound" && emptyReplace == "ContentToReplaceNotFound"
            && LinesEqual(new[] { "A" }, d.ReadText(file)) && d.OldLine == oldBefore,
            $"null={noReplace} 空串={emptyReplace}");

        // 空文件：五模式都写入首行；Replace 缺参数仍失败。
        foreach (WriteMode mode in new[] { WriteMode.NewLine, WriteMode.Overwrite, WriteMode.Append, WriteMode.Prepend, WriteMode.Replace })
        {
            Seed(id, file);
            string res = d.WriteTextLine(file, "1", "X", mode, mode == WriteMode.Replace ? "old" : null);
            string[] lines = d.ReadText(file);
            r.Add($"WriteTextLine:空文件 {mode} 写入首行且 OldLine=1",
                res == "WriteSucceeded" && LinesEqual(new[] { "X" }, lines) && d.OldLine == 1,
                $"结果={res} 行={Show(lines)} OldLine={d.OldLine}");
        }
        Seed(id, file);
        oldBefore = d.OldLine;
        string emptyNoContent = d.WriteTextLine(file, "1", "X", WriteMode.Replace, null);
        r.Add("WriteTextLine:空文件 Replace 缺 ContentToReplace 仍返回 ContentToReplaceNotFound 且文件仍空",
            emptyNoContent == "ContentToReplaceNotFound" && File.ReadAllText(PathOf(id, file)).Length == 0 && d.OldLine == oldBefore, emptyNoContent);
    }

    // ================================================================== WriteTextMultiline

    private static void RunMultilineCase(SuiteResult r, string id)
    {
        var d = new PluginData(id);
        const string file = "multi.txt";
        d.CreateDat(file);

        Seed(id, file, "A", " ", "C");
        string blankRes = d.WriteTextMultiline(file, "2", new[] { "X", "Y" });
        r.Add("WriteTextMultiline:空白目标行原位替换 A/空/C Line=2 -> A|X|Y|C OldLine=3",
            blankRes == "WriteSucceeded" && LinesEqual(new[] { "A", "X", "Y", "C" }, d.ReadText(file)) && d.OldLine == 3,
            $"结果={blankRes} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");

        Seed(id, file, "A", "B", "C");
        string afterRes = d.WriteTextMultiline(file, "2", new[] { "X", "Y" });
        r.Add("WriteTextMultiline:非空白目标行后插 A/B/C Line=2 -> A|B|X|Y|C OldLine=4",
            afterRes == "WriteSucceeded" && LinesEqual(new[] { "A", "B", "X", "Y", "C" }, d.ReadText(file)) && d.OldLine == 4,
            $"结果={afterRes} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");

        Seed(id, file, "A", "B");
        d.WriteTextMultiline(file, "up", new[] { "X", "Y" });
        r.Add("WriteTextMultiline:up 插到首行前且 OldLine=2",
            LinesEqual(new[] { "X", "Y", "A", "B" }, d.ReadText(file)) && d.OldLine == 2, $"行={Show(d.ReadText(file))} OldLine={d.OldLine}");
        Seed(id, file, "A", "B");
        d.WriteTextMultiline(file, "down", new[] { "X", "Y" });
        r.Add("WriteTextMultiline:down 插到末行后且 OldLine=4",
            LinesEqual(new[] { "A", "B", "X", "Y" }, d.ReadText(file)) && d.OldLine == 4, $"行={Show(d.ReadText(file))} OldLine={d.OldLine}");
        Seed(id, file, "A", "B");
        d.WriteTextMultiline(file, "99", new[] { "X", "Y" });
        r.Add("WriteTextMultiline:越界数字行号追加到末行后且 OldLine=4",
            LinesEqual(new[] { "A", "B", "X", "Y" }, d.ReadText(file)) && d.OldLine == 4, $"行={Show(d.ReadText(file))} OldLine={d.OldLine}");
        Seed(id, file);
        d.WriteTextMultiline(file, "99", new[] { "X", "Y" });
        r.Add("WriteTextMultiline:空文件越界数字行号追加两行且 OldLine=2",
            LinesEqual(new[] { "X", "Y" }, d.ReadText(file)) && d.OldLine == 2, $"行={Show(d.ReadText(file))} OldLine={d.OldLine}");

        Seed(id, file, "A", "B");
        int oldBefore = d.OldLine;
        string emptyArr = d.WriteTextMultiline(file, "1", Array.Empty<string>());
        string? nullArrRes = d.WriteTextMultiline(file, "1", null!);
        r.Add("WriteTextMultiline:空数组与 null 不报错、不写文件、OldLine 不变",
            emptyArr == "WriteSucceeded" && nullArrRes == "WriteSucceeded"
            && LinesEqual(new[] { "A", "B" }, d.ReadText(file)) && d.OldLine == oldBefore,
            $"空数组={emptyArr} null={nullArrRes} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");

        string badPos0 = d.WriteTextMultiline(file, "0", new[] { "X" });
        string badPosNeg = d.WriteTextMultiline(file, "-5", new[] { "X" });
        r.Add("WriteTextMultiline:行号 0 与负数返回 ValueOutOfRange 且文件、OldLine 不变",
            badPos0 == "ValueOutOfRange" && badPosNeg == "ValueOutOfRange"
            && LinesEqual(new[] { "A", "B" }, d.ReadText(file)) && d.OldLine == oldBefore,
            $"0={badPos0} -5={badPosNeg}");
    }

    // ================================================================== WriteTextReplace

    private static void RunReplaceCase(SuiteResult r, string id)
    {
        var d = new PluginData(id);
        const string file = "replace.txt";
        d.CreateDat(file);

        // Replace：全文件所有含 SearchText 的行都处理，后续匹配行不因前一行变长/变短而漏掉。
        Seed(id, file, "alpha one", "beta", "alpha two");
        string all = d.WriteTextReplace(file, "alpha", "ALPHA", WriteMode.Replace, "alpha");
        r.Add("WriteTextReplace:全文件所有匹配行都替换且 OldLine=最后写入物理行 3",
            all == "WriteSucceeded" && LinesEqual(new[] { "ALPHA one", "beta", "ALPHA two" }, d.ReadText(file)) && d.OldLine == 3,
            $"结果={all} 行={Show(d.ReadText(file))} OldLine={d.OldLine}");

        // NewLine：在每个原始匹配行后插入，插入出来的行不再参与匹配，不会连锁追加。
        Seed(id, file, "match one", "x", "match two");
        int before = d.OldLine;
        string newLine = d.WriteTextReplace(file, "match", "INSERT", WriteMode.NewLine);
        r.Add("WriteTextReplace:NewLine 在每个匹配行后插入且插入行不重复处理、OldLine=5",
            newLine == "WriteSucceeded"
            && LinesEqual(new[] { "match one", "INSERT", "x", "match two", "INSERT" }, d.ReadText(file))
            && d.OldLine == 5,
            $"结果={newLine} 行={Show(d.ReadText(file))} OldLine={d.OldLine} 之前={before}");

        Seed(id, file, "k = 1", "other = 2", "k = 3");
        before = d.OldLine;
        string noMatch = d.WriteTextReplace(file, "nope", "X", WriteMode.NewLine);
        string noMatchLog = LogLines(id).LastOrDefault(l => l.Contains("SearchTextNotFound", StringComparison.Ordinal)) ?? "(无日志)";
        r.Add("WriteTextReplace:查不到 SearchText 返回 SearchTextNotFound、文件与 OldLine 不变、日志 Warn",
            noMatch == "SearchTextNotFound" && LinesEqual(new[] { "k = 1", "other = 2", "k = 3" }, d.ReadText(file))
            && d.OldLine == before
            && Regex.IsMatch(noMatchLog, "^\\[Warn\\] \\[\\d{2}:\\d{2}:\\d{2}\\] \\[[^\\]]+\\] \\[" + Regex.Escape(id) + "\\] SearchTextNotFound："),
            $"结果={noMatch} 行={Show(d.ReadText(file))} OldLine={d.OldLine} 日志={noMatchLog}");

        before = d.OldLine;
        string noContentNull = d.WriteTextReplace(file, "k", "X", WriteMode.Replace);
        string noContentEmpty = d.WriteTextReplace(file, "k", "X", WriteMode.Replace, "");
        r.Add("WriteTextReplace:Replace 缺 ContentToReplace 返回 ContentToReplaceNotFound、文件与 OldLine 不变",
            noContentNull == "ContentToReplaceNotFound" && noContentEmpty == "ContentToReplaceNotFound"
            && LinesEqual(new[] { "k = 1", "other = 2", "k = 3" }, d.ReadText(file)) && d.OldLine == before,
            $"null={noContentNull} 空串={noContentEmpty} OldLine={d.OldLine}");

        // 首个匹配行是空白行：Replace 整次失败，后面的匹配行也不能被改。
        Seed(id, file, "   ", "keep tail");
        before = d.OldLine;
        string blankReplace = d.WriteTextReplace(file, " ", "X", WriteMode.Replace, " ");
        string blankLog = LogLines(id).LastOrDefault(l => l.Contains("LineIsSpace", StringComparison.Ordinal)) ?? "(无日志)";
        r.Add("WriteTextReplace:匹配到空白行且 Replace 时整次失败 LineIsSpace、文件与 OldLine 不变、日志 Warn",
            blankReplace == "LineIsSpace" && LinesEqual(new[] { "   ", "keep tail" }, d.ReadText(file))
            && d.OldLine == before
            && Regex.IsMatch(blankLog, "^\\[Warn\\] \\[\\d{2}:\\d{2}:\\d{2}\\] \\[[^\\]]+\\] \\[" + Regex.Escape(id) + "\\] LineIsSpace："),
            $"结果={blankReplace} 行={Show(d.ReadText(file))} OldLine={d.OldLine} 日志={blankLog}");

        string missing = d.WriteTextReplace("missing.txt", "a", "X", WriteMode.NewLine);
        r.Add("WriteTextReplace:文件不存在返回 FileNotFound 且不创建文件",
            missing == "FileNotFound" && !File.Exists(PathOf(id, "missing.txt")), missing);
    }

    // ================================================================== 键值 Map

    private static void RunMapCase(SuiteResult r, string id)
    {
        var d = new PluginData(id);
        const string cfg = "cfg.ini";
        Seed(id, cfg, "[Server]", "port = 21000", "motd = hello", "[client]", "name = abc");
        r.Add("ReadMapGroup:组名 Trim 忽略大小写，返回 0 基组头行号与原始行",
            Show(d.ReadMapGroup(cfg, " server ")) == Show(new[] { "0", "port = 21000", "motd = hello" }),
            Show(d.ReadMapGroup(cfg, " server ")));
        r.Add("ReadMapGroup:第二个组返回它的 0 基组头行号",
            Show(d.ReadMapGroup(cfg, " CLIENT ")) == Show(new[] { "3", "name = abc" }),
            Show(d.ReadMapGroup(cfg, " CLIENT ")));
        r.Add("ReadMapGroup:有组头但无目标组返回单元素 [GroupNotFound]",
            Show(d.ReadMapGroup(cfg, "Nope")) == "[GroupNotFound]", Show(d.ReadMapGroup(cfg, "Nope")));
        Seed(id, "plain.ini", "a = 1", "b = 2");
        r.Add("ReadMapGroup:无任何组头返回单元素 [NoIsGroup]",
            Show(d.ReadMapGroup("plain.ini", "A")) == "[NoIsGroup]", Show(d.ReadMapGroup("plain.ini", "A")));

        Seed(id, "kv.ini", "[G1]", "Key =   Value1", "key=value2", "Dup = one", "Dup = two", "Spaced =   keep  ", "[G2]", "Key = value3");
        r.Add("ReadMapValue:键严格 Ordinal，原样大小写与首个重复行",
            Show(d.ReadMapValue("kv.ini", "Key")) == Show(new[] { "Value1", "1" })
            && Show(d.ReadMapValue("kv.ini", "key")) == Show(new[] { "value2", "2" })
            && Show(d.ReadMapValue("kv.ini", "KEY")) == "[MapNotFound]"
            && Show(d.ReadMapValue("kv.ini", "Dup")) == Show(new[] { "one", "3" }),
            $"Key={Show(d.ReadMapValue("kv.ini", "Key"))} key={Show(d.ReadMapValue("kv.ini", "key"))} KEY={Show(d.ReadMapValue("kv.ini", "KEY"))} Dup={Show(d.ReadMapValue("kv.ini", "Dup"))}");
        r.Add("ReadMapValue:只裁 '=' 右侧前导空白，保留尾部空白",
            Show(d.ReadMapValue("kv.ini", "Spaced")) == Show(new[] { "keep  ", "5" })
            && Show(d.ReadMapValue("kv.ini", "keep")) == "[MapNotFound]"
            && Show(d.ReadMapKey("kv.ini", "keep  ")) == Show(new[] { "Spaced", "5" }),
            $"Spaced={Show(d.ReadMapValue("kv.ini", "Spaced"))} keep={Show(d.ReadMapValue("kv.ini", "keep"))} 反查={Show(d.ReadMapKey("kv.ini", "keep  "))}");
        r.Add("ReadMapKey:按值严格匹配，返回值对应键与 0 基行号",
            Show(d.ReadMapKey("kv.ini", "Value1")) == Show(new[] { "Key", "1" })
            && Show(d.ReadMapKey("kv.ini", "value2")) == Show(new[] { "key", "2" })
            && Show(d.ReadMapKey("kv.ini", "two")) == Show(new[] { "Dup", "4" })
            && Show(d.ReadMapKey("kv.ini", "VALUE1")) == "[MapNotFound]",
            $"Value1={Show(d.ReadMapKey("kv.ini", "Value1"))} value2={Show(d.ReadMapKey("kv.ini", "value2"))} two={Show(d.ReadMapKey("kv.ini", "two"))} VALUE1={Show(d.ReadMapKey("kv.ini", "VALUE1"))}");

        // Write：全文所有重复键更新；不存在按键新建到末尾。
        const string w = "w.ini";
        Seed(id, w, "k = 1", "x = 2", "k=3");
        string wr = d.WriteMap(w, Map.Write, "k", "9");
        r.Add("WriteMap:Write 更新全文全部重复键并规范为 key = value",
            wr == "WriteSucceeded" && LinesEqual(new[] { "k = 9", "x = 2", "k = 9" }, d.ReadText(w)) && d.OldLine == 3,
            $"结果={wr} 行={Show(d.ReadText(w))} OldLine={d.OldLine}");
        Seed(id, w, "a = 1");
        string insertRoot = d.WriteMap(w, Map.Write, "new", "v");
        r.Add("WriteMap:Write 无分组时不存在键插到文件末尾且 OldLine=2",
            insertRoot == "WriteSucceeded" && LinesEqual(new[] { "a = 1", "new = v" }, d.ReadText(w)) && d.OldLine == 2,
            $"结果={insertRoot} 行={Show(d.ReadText(w))} OldLine={d.OldLine}");

        const string grp = "grp.ini";
        Seed(id, grp, "title = top", "[G1]", "Key = old1", "other = x", "Key = old2", "[G2]", "Key = otherGroup");
        string groupWrite = d.WriteMap(grp, Map.Write, "Key", "new", " g1 ");
        r.Add("WriteMap:带 Group 时只更新匹配组（Trim 忽略大小写）内全部重复键且 OldLine=5",
            groupWrite == "WriteSucceeded"
            && LinesEqual(new[] { "title = top", "[G1]", "Key = new", "other = x", "Key = new", "[G2]", "Key = otherGroup" }, d.ReadText(grp))
            && d.OldLine == 5,
            $"结果={groupWrite} 行={Show(d.ReadText(grp))} OldLine={d.OldLine}");
        Seed(id, grp, "[A]", "Key = 1", "[A]", "Key = 2");
        string dupGroup = d.WriteMap(grp, Map.Write, "Key", "x", "A");
        r.Add("WriteMap:同名多组只改首个匹配组",
            dupGroup == "WriteSucceeded" && LinesEqual(new[] { "[A]", "Key = x", "[A]", "Key = 2" }, d.ReadText(grp)),
            $"结果={dupGroup} 行={Show(d.ReadText(grp))}");
        Seed(id, grp, "[A]", "k = 1", "[B]", "k = 2");
        string groupInsert = d.WriteMap(grp, Map.Write, "new", "v", "A");
        r.Add("WriteMap:Write 带 Group 时新键插在组末尾（下一个组头之前）且 OldLine=3",
            groupInsert == "WriteSucceeded" && LinesEqual(new[] { "[A]", "k = 1", "new = v", "[B]", "k = 2" }, d.ReadText(grp)) && d.OldLine == 3,
            $"结果={groupInsert} 行={Show(d.ReadText(grp))} OldLine={d.OldLine}");
        Seed(id, grp, "[A]", "k = 1");
        int oldBefore = d.OldLine;
        string missingGroup = d.WriteMap(grp, Map.Write, "k", "x", "NoSuch");
        r.Add("WriteMap:目标 Group 不存在返回 GroupNotFound 且文件、OldLine 不变",
            missingGroup == "GroupNotFound" && LinesEqual(new[] { "[A]", "k = 1" }, d.ReadText(grp)) && d.OldLine == oldBefore,
            $"结果={missingGroup} 行={Show(d.ReadText(grp))} OldLine={d.OldLine} 之前={oldBefore}");

        // Del：删除全部匹配行 / 按值与键同时匹配。
        const string del = "del.ini";
        Seed(id, del, "[G1]", "Key = a", "other=x", "Key = b", "[G2]", "Key = c");
        oldBefore = d.OldLine;
        string delAll = d.WriteMap(del, Map.Del, "Key", null, "G1");
        r.Add("WriteMap:Del 带 Group 删除组内全部匹配键行且只动该组，OldLine=4",
            delAll == "WriteSucceeded" && LinesEqual(new[] { "[G1]", "other=x", "[G2]", "Key = c" }, d.ReadText(del)) && d.OldLine == 4,
            $"结果={delAll} 行={Show(d.ReadText(del))} OldLine={d.OldLine} 之前={oldBefore}");
        Seed(id, del, "[G1]", "Key = a", "Key = b", "Key = a");
        string delValue = d.WriteMap(del, Map.Del, "Key", "a", "G1");
        r.Add("WriteMap:Del 同时给 Key 与 Value 只删键值都匹配的行",
            delValue == "WriteSucceeded" && LinesEqual(new[] { "[G1]", "Key = b" }, d.ReadText(del)),
            $"结果={delValue} 行={Show(d.ReadText(del))}");
        Seed(id, del, "Key = a", "other = x", "[G]", "Key = a", "tail = z");
        oldBefore = d.OldLine;
        string delWhole = d.WriteMap(del, Map.Del, "Key", null);
        r.Add("WriteMap:Del 不带 Group 删除全文件全部匹配键行（跨组）且 OldLine=4",
            delWhole == "WriteSucceeded" && LinesEqual(new[] { "other = x", "[G]", "tail = z" }, d.ReadText(del))
            && d.OldLine == 4,
            $"结果={delWhole} 行={Show(d.ReadText(del))} OldLine={d.OldLine} 之前={oldBefore}");
        Seed(id, del, "a = same", "b = same", "c = same", "d = keep");
        string delByValue = d.WriteMap(del, Map.Del, null, "same");
        r.Add("WriteMap:Del 只给 Value 删除全部值匹配行",
            delByValue == "WriteSucceeded" && LinesEqual(new[] { "d = keep" }, d.ReadText(del)),
            $"结果={delByValue} 行={Show(d.ReadText(del))}");
        Seed(id, del, "k = 1");
        oldBefore = d.OldLine;
        string delMissing = d.WriteMap(del, Map.Del, "nope", null);
        r.Add("WriteMap:Del 没有匹配行返回 MapNotFound 且文件、OldLine 不变",
            delMissing == "MapNotFound" && LinesEqual(new[] { "k = 1" }, d.ReadText(del)) && d.OldLine == oldBefore,
            $"结果={delMissing} 行={Show(d.ReadText(del))} OldLine={d.OldLine} 之前={oldBefore}");

        const string inv = "inv.ini";
        Seed(id, inv, "k = 1");
        oldBefore = d.OldLine;
        string inv1 = d.WriteMap(inv, Map.Write, null, "v");
        string inv2 = d.WriteMap(inv, Map.Write, "k", null);
        string inv3 = d.WriteMap(inv, Map.Del, null, null);
        r.Add("WriteMap:Write 缺键或值、Del 键值都缺返回 InvalidKeyValue 且文件、OldLine 不变",
            inv1 == "InvalidKeyValue" && inv2 == "InvalidKeyValue" && inv3 == "InvalidKeyValue"
            && LinesEqual(new[] { "k = 1" }, d.ReadText(inv)) && d.OldLine == oldBefore,
            $"Write(null,v)={inv1} Write(k,null)={inv2} Del(null,null)={inv3} OldLine={d.OldLine} 之前={oldBefore}");
        string invMode = d.WriteMap(inv, (Map)99, "k", "v");
        r.Add("WriteMap:非法 Map 枚举返回 ValueOutOfRange 且文件不变",
            invMode == "ValueOutOfRange" && LinesEqual(new[] { "k = 1" }, d.ReadText(inv)), invMode);
    }

    // ================================================================== 路径越界

    private static void RunPathBoundaryCase(SuiteResult r, string id)
    {
        var d = new PluginData(id);
        d.CreateDat("ok.txt");
        string outsideName = "escape_" + Guid.NewGuid().ToString("N")[..8] + ".txt";
        string outside = Path.GetFullPath(Path.Combine(d.Directory, "..", outsideName));
        string dotdot = "../" + outsideName;
        r.Add("路径边界:.. 越界 CreateDat 返回 false 且不落盘", !d.CreateDat(dotdot) && !File.Exists(outside), outside);
        r.Add("路径边界:.. 越界 WriteTextLine 返回 PathOutOfRange 且不落盘",
            d.WriteTextLine(dotdot, "1", "X", WriteMode.NewLine) == "PathOutOfRange" && !File.Exists(outside), outside);
        r.Add("路径边界:反斜杠 .. 别名 ReadText 返回单元素 [PathOutOfRange]",
            Show(d.ReadText("..\\" + outsideName)) == "[PathOutOfRange]", Show(d.ReadText("..\\" + outsideName)));

        string absoluteFile = Path.Combine(Path.GetTempPath(), "zxm-suite50-abs-" + id + ".txt");
        r.Add("路径边界:绝对路径/盘符 WriteTextLine 返回 PathOutOfRange 且不落盘",
            d.WriteTextLine(absoluteFile, "1", "X", WriteMode.NewLine) == "PathOutOfRange" && !File.Exists(absoluteFile), absoluteFile);
        r.Add("路径边界:绝对路径/盘符 ReadText 返回单元素 [PathOutOfRange]",
            Show(d.ReadText(absoluteFile)) == "[PathOutOfRange]", Show(d.ReadText(absoluteFile)));
        r.Add("路径边界:UNC 路径返回 PathOutOfRange",
            d.WriteTextLine(@"\\server\share\" + id + ".txt", "1", "X", WriteMode.NewLine) == "PathOutOfRange", @"\\server\share\" + id + ".txt");
        r.Add("路径边界:盘符相对路径返回 PathOutOfRange",
            d.WriteTextLine("C:" + id + ".txt", "1", "X", WriteMode.NewLine) == "PathOutOfRange", "C:" + id + ".txt");
        if (OperatingSystem.IsWindows())
        {
            string alias = "alias_" + id + ".txt.";
            r.Add("路径边界:Windows 尾点别名返回 PathOutOfRange",
                d.WriteTextLine(alias, "1", "X", WriteMode.NewLine) == "PathOutOfRange", alias);
        }
        else
        {
            r.Note("非 Windows 跳过尾点别名用例");
        }
        r.Add("路径边界:Directory 越界 .. 写入返回 PathOutOfRange",
            d.WriteTextLine("ok.txt", "1", "X", WriteMode.NewLine, null, "..") == "PathOutOfRange", "Directory=..");
        r.Add("路径边界:Directory 为绝对路径读取返回 [PathOutOfRange]",
            Show(d.ReadText("ok.txt", Path.GetTempPath())) == "[PathOutOfRange]", Show(d.ReadText("ok.txt", Path.GetTempPath())));
        r.Add("路径边界:Directory 越界读取返回 [PathOutOfRange]",
            Show(d.ReadText("ok.txt", "..")) == "[PathOutOfRange]", Show(d.ReadText("ok.txt", "..")));

        r.Add("路径边界:静态 CreateDat 非法 pluginId 返回 false", !PluginData.CreateDat("../evil", "x.txt") && !PluginData.CreateDat("..", "x.txt"),
            "CreateDat ../evil, ..");
        r.Add("路径边界:静态 ReadText 非法 pluginId 返回单元素 [PathOutOfRange]",
            Show(PluginData.ReadText("bad/id", "a.txt")) == "[PathOutOfRange]" && Show(PluginData.ReadMapGroup("", "a.txt", "g")) == "[PathOutOfRange]",
            $"ReadText={Show(PluginData.ReadText("bad/id", "a.txt"))} ReadMapGroup={Show(PluginData.ReadMapGroup("", "a.txt", "g"))}");
        r.Add("路径边界:静态 ReadTextLine / WriteTextLine 非法 pluginId 返回 PathOutOfRange",
            PluginData.ReadTextLine("../evil", "a.txt", 0) == "PathOutOfRange"
            && PluginData.WriteTextLine("bad/id", "a.txt", "1", "X", WriteMode.NewLine) == "PathOutOfRange",
            $"ReadTextLine={PluginData.ReadTextLine("../evil", "a.txt", 0)} WriteTextLine={PluginData.WriteTextLine("bad/id", "a.txt", "1", "X", WriteMode.NewLine)}");

        string log = ReadLog(id);
        r.Add("路径边界:实例越界失败写插件日志 [Error] 且含 PathOutOfRange",
            log.Contains("[Error]", StringComparison.Ordinal) && log.Contains("PathOutOfRange：", StringComparison.Ordinal),
            LogLines(id).FirstOrDefault(l => l.Contains("PathOutOfRange", StringComparison.Ordinal)) ?? "(无日志)");
        r.Add("路径边界:越界尝试没有在插件数据根外留下文件",
            !File.Exists(outside) && !File.Exists(absoluteFile), outside);
    }

    // ================================================================== 并发

    private static async Task RunConcurrencyCaseAsync(SuiteResult r, string id)
    {
        var d1 = new PluginData(id);
        var d2 = new PluginData(id);
        d1.CreateDat("same.txt");
        const int writers = 6;
        const int perWriter = 30;
        int total = writers * perWriter;
        var results = new string[total];
        var badReads = new ConcurrentQueue<string>();
        bool writersDone = false;
        Task reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref writersDone))
            {
                string[] snapshot = d2.ReadText("same.txt");
                if (snapshot.Length == 1 && snapshot[0] is "ReadFailed" or "FileNotFound" or "DirectoryNotFound")
                {
                    badReads.Enqueue("错误码:" + snapshot[0]);
                }
                else if (snapshot.Any(l => !Regex.IsMatch(l, @"^T\d+-\d+$")) || snapshot.Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
                {
                    badReads.Enqueue("撕裂或重复:" + Show(snapshot));
                }
            }
        });
        Task[] tasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < perWriter; i++)
            {
                int slot = w * perWriter + i;
                results[slot] = (w % 2 == 0 ? d1 : d2).WriteTextLine("same.txt", "down", $"T{w}-{i}", WriteMode.NewLine);
            }
        })).ToArray();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        Volatile.Write(ref writersDone, true);
        await reader;
        string[] final = d1.ReadText("same.txt");
        bool allSucceeded = results.All(x => x == "WriteSucceeded");
        bool allTokens = final.Length == total && final.All(l => Regex.IsMatch(l, @"^T\d+-\d+$"))
            && final.Distinct(StringComparer.Ordinal).Count() == total;
        r.Add($"并发:{writers} 线程经两个实例追加 {total} 行同一文件，无丢行、无重复、无损坏",
            allSucceeded && allTokens && badReads.IsEmpty,
            $"成功={results.Count(x => x == "WriteSucceeded")}/{total} 行数={final.Length}/{total} 并发读取异常={badReads.Count} {badReads.FirstOrDefault()}");

        // 读快照：并发写期间读到的每一行都完整；写完后读到全量。
        r.Add("并发:写入期间多线程读取同一文件只见完整快照", badReads.IsEmpty, badReads.FirstOrDefault() ?? "无异常快照");

        // 不同文件并发写互不干扰。
        const int fileCount = 4;
        const int perFile = 20;
        for (int f = 0; f < fileCount; f++) d1.CreateDat($"f{f}.txt");
        Task[] fileTasks = Enumerable.Range(0, fileCount).Select(f => Task.Run(() =>
        {
            for (int i = 0; i < perFile; i++)
            {
                d2.WriteTextLine($"f{f}.txt", "1", $"F{f}-{i}", WriteMode.NewLine, null, "/");
            }
        })).ToArray();
        await Task.WhenAll(fileTasks).WaitAsync(TimeSpan.FromSeconds(30));
        bool differentOK = true;
        var differentDetail = new StringBuilder();
        for (int f = 0; f < fileCount; f++)
        {
            string[] lines = d1.ReadText($"f{f}.txt");
            bool ok = lines.Length == perFile && lines.All(l => l.StartsWith($"F{f}-", StringComparison.Ordinal))
                && lines.Distinct(StringComparer.Ordinal).Count() == perFile;
            if (!ok) { differentOK = false; differentDetail.Append($"f{f}={lines.Length};"); }
        }
        r.Add("并发:4 线程分别写 4 个不同文件，各自 20 行完整无串写", differentOK, differentOK ? "全部符合" : differentDetail.ToString());

        // 同文件先来后到：用 FileQueue 票据观测两实例进入同一队列的先后，再核对最终行序。
        // 新契约：空闲队列在最后一个引用释放后立即退休并从字典移除，下次写入是新队列、票据从 0 重新开始。
        // 这里先用反射占住该路径队列的一张票据（等价于一个慢写入者正在写），占位期间队列不会退休；
        // 再依次提交 A、B，两者都进入排队后释放占位，由队列按票据顺序放行，最终行序稳定为 BASE、A、B。
        const string order = "order.txt";
        d1.CreateDat(order);
        d1.WriteTextLine(order, "1", "BASE", WriteMode.Overwrite);
        string orderFull = Path.GetFullPath(PathOf(id, order));
        bool held = TryHoldQueueTicket(orderFull, out object? holdQueue, out long holdTicket, out string holdDetail);
        bool sawFirst = false, sawSecond = false;
        string[] orderResults;
        if (!held)
        {
            orderResults = new[] { "未占位", "未占位" };
        }
        else
        {
            Task<string> first = Task.Run(() => d1.WriteTextLine(order, "down", "A", WriteMode.NewLine));
            Task<string>? second = null;
            try
            {
                // 占位票据 t 时 _nextTicket = t+1；A 取 t+1 后 _nextTicket = t+2；B 取 t+2 后 _nextTicket = t+3。
                sawFirst = WaitForTicket(orderFull, holdTicket + 2, 5000);
                second = Task.Run(() => d2.WriteTextLine(order, "down", "B", WriteMode.NewLine));
                sawSecond = WaitForTicket(orderFull, holdTicket + 3, 5000);
            }
            finally
            {
                ReleaseQueueTicket(holdQueue!, orderFull, holdTicket);
            }
            // 占位票据一旦释放失败，这里不能永久挂起：超时后按超时异常记为失败项，由外层 catch 落到测试结果。
            orderResults = await Task.WhenAll(first, second!).WaitAsync(TimeSpan.FromSeconds(10));
        }
        string[] orderLines = d2.ReadText(order);
        r.Add("并发:两个实例共享同一路径队列，按进入票据先后写入（先 A 后 B）",
            held && sawFirst && sawSecond && orderResults[0] == "WriteSucceeded" && orderResults[1] == "WriteSucceeded"
            && LinesEqual(new[] { "BASE", "A", "B" }, orderLines),
            $"hold={held}({holdDetail}) ticket={holdTicket} first ticket={sawFirst} second ticket={sawSecond} 结果={orderResults[0]}/{orderResults[1]} 行={Show(orderLines)}");
    }

    private static object? FindFileQueue(string fullPath)
    {
        FieldInfo? field = typeof(PluginData).GetField("_fileQueues", BindingFlags.NonPublic | BindingFlags.Static);
        if (field?.GetValue(null) is not IEnumerable queues) return null;
        foreach (object entry in queues)
        {
            Type entryType = entry.GetType();
            string? key = entryType.GetProperty("Key")?.GetValue(entry) as string;
            if (string.Equals(key, fullPath, StringComparison.OrdinalIgnoreCase))
                return entryType.GetProperty("Value")?.GetValue(entry);
        }
        return null;
    }

    private static long ReadQueueTicket(string fullPath)
    {
        object? queue = FindFileQueue(fullPath);
        if (queue is null) return long.MinValue;
        FieldInfo? field = queue.GetType().GetField("_nextTicket", BindingFlags.NonPublic | BindingFlags.Instance);
        return field?.GetValue(queue) is long value ? value : long.MinValue;
    }

    private static bool WaitForTicket(string fullPath, long expected, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (ReadQueueTicket(fullPath) >= expected) return true;
            Thread.Sleep(2);
        }
        return ReadQueueTicket(fullPath) >= expected;
    }

    /// <summary>反射调用生产代码的队列入口，占住该路径的一张票据；不释放则队列保持存活、不退休。</summary>
    private static bool TryHoldQueueTicket(string fullPath, out object? queue, out long ticket, out string detail)
    {
        queue = null;
        ticket = -1;
        detail = "";
        try
        {
            MethodInfo? acquire = typeof(PluginData).GetMethod("AcquireFileQueue", BindingFlags.NonPublic | BindingFlags.Static);
            if (acquire is null) { detail = "未找到 AcquireFileQueue"; return false; }
            object?[] args = { fullPath, 0L };
            queue = acquire.Invoke(null, args);
            ticket = args[1] is long t ? t : -1;
            if (queue is null) { detail = "返回空队列"; return false; }
            detail = "已占位";
            return true;
        }
        catch (Exception ex) { detail = ex.GetType().Name + ":" + ex.Message; return false; }
    }

    /// <summary>释放占位票据，让已排队的写入按票据顺序进入。</summary>
    private static void ReleaseQueueTicket(object queue, string fullPath, long ticket)
    {
        // 不吞反射异常：找不到 Release 或调用失败必须抛，否则占位票据不释放，排队写入会永久挂起。
        MethodInfo release = queue.GetType().GetMethod("Release", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException(queue.GetType().Name, "Release");
        release.Invoke(queue, new object[] { fullPath, ticket });
    }

    // ================================================================== 根目录 / 启动

    private static void RunRootLayoutCase(SuiteResult r)
    {
        string pluginRoot = Path.Combine(AppContext.BaseDirectory, "Plugin");
        string dataRoot = Path.Combine(AppContext.BaseDirectory, "Data", "Plugin");
        try
        {
            PluginDataStore.EnsureRoots();
            r.Add("目录:EnsureRoots 后 Plugin\\ 存在", Directory.Exists(pluginRoot), pluginRoot);
            r.Add("目录:EnsureRoots 后 Data\\Plugin\\ 存在", Directory.Exists(dataRoot), dataRoot);
        }
        catch (Exception ex)
        {
            r.Add("目录:EnsureRoots 不抛异常", false, ex.GetType().Name + ": " + ex.Message);
        }
        string config = PluginPaths.ConfigFile("demo");
        string expectedConfig = Path.Combine(AppContext.BaseDirectory, "Config", "demo.ini");
        r.Add("目录:插件配置路径仍为 Config\\<id>.ini",
            string.Equals(Path.GetFullPath(config), Path.GetFullPath(expectedConfig), StringComparison.OrdinalIgnoreCase), config);
        r.Note("Temp\\.cache 与 Temp\\.tools 的实际落盘/不可写回退/告警语义由既有套件 35 的缓存与契约工具用例覆盖，本套件不重复。");
    }

    private static void RunStartupProcessCases(SuiteResult r, string tempRoot, string debugMs)
    {
        string exe = Path.Combine(debugMs, "ZincXManagerServer.exe");
        if (!File.Exists(exe))
        {
            r.Add("启动:找到 ZXMS 构建输出", false, exe);
            return;
        }
        var cases = new (string Label, int Port, string? Modules)[]
        {
            ("模块开", 21960, null),
            ("模块关", 21961, "nav.friends,wd.bind,msg"),
        };
        foreach (var c in cases)
        {
            string dir = Path.Combine(tempRoot, "srv-" + (c.Modules is null ? "on" : "off"));
            try
            {
                Svc.PrepareBin(debugMs, dir);
                // PrepareBin 仍会建旧小写 plugins；Windows 不分大小写，先删掉才能证明目录是服务端启动时新建的。
                foreach (string stale in new[] { "Plugin", "plugins", "Data" })
                {
                    string p = Path.Combine(dir, stale);
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                }
                var ini = new Dictionary<string, string>
                {
                    ["configver"] = "2",
                    ["connectOS"] = "0",
                    ["linkname"] = "0",
                    ["name"] = "suite50-" + c.Label,
                    ["czport"] = c.Port.ToString(),
                };
                if (c.Modules is not null) ini["modules"] = c.Modules;
                string runExe = Path.Combine(dir, "ZincXManagerServer.exe");
                using var ms = Svc.Start(runExe, dir, ini);
                bool up = ms.WaitPort(c.Port);
                r.Add($"启动:模块{c.Label} 进程监听端口 {c.Port}", up, up ? "" : Svc.LastLines(ms, 12));
                if (!up) continue;
                bool ready = WaitUntil(() => ms.Out.Contains("启动成功", StringComparison.Ordinal), 10000);
                r.Add($"启动:模块{c.Label} 启动成功", ready, ready ? "" : Svc.LastLines(ms, 8));
                string pluginRoot = Path.Combine(dir, "Plugin");
                string dataRoot = Path.Combine(dir, "Data", "Plugin");
                r.Add($"启动:模块{c.Label} 自动创建 Plugin\\", Directory.Exists(pluginRoot), pluginRoot);
                r.Add($"启动:模块{c.Label} 自动创建 Data\\Plugin\\", Directory.Exists(dataRoot), dataRoot);
            }
            catch (Exception ex)
            {
                r.Add($"启动:模块{c.Label} 进程用例不抛异常", false, ex.GetType().Name + ": " + ex.Message);
            }
        }
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(40);
        }
        return condition();
    }
}
