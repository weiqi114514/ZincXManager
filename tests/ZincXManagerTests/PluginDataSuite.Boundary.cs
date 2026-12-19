using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ZincXManager.PluginApi;
using ZincXManagerServer.Plugins;
using ZincXManagerShared.FileIO;
using ZincXManagerShared.Logging;

namespace ZincXManagerTests;

/// <summary>
/// 套件 51 第二轮补充：L2 单行日志、L5 非法插件 ID 限频闸门、L6 保留设备名、
/// L9 路径边界补充、L8 文件队列生命周期、L4 静态入口护栏、IZxmPlugin 注释契约。
/// </summary>
public static partial class PluginDataSuite
{
    private static string Show(string? text) => text is null ? "(null)" : text.Replace("\r", "\\r").Replace("\n", "\\n");

    private sealed class BoundarySink : ILogger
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
    }

    private sealed class GateClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }

    internal static async Task RunBoundaryCasesAsync(SuiteResult r, string tempRoot, List<string> dataIds, List<string> logIds)
    {
        RunSingleLineLogCases(r, tempRoot, dataIds, logIds);
        await RunInvalidIdGateCasesAsync(r, tempRoot, dataIds, logIds);
        await RunReservedNameCasesAsync(r, tempRoot, dataIds, logIds);
        RunPathBoundaryExtraCases(r, dataIds, logIds);
        RunLifecycleCases(r, dataIds, logIds);
        RunStaticAccessGuardCase(r, dataIds, logIds);
        RunCommentContractCase(r);
        RunInvokeErrorDetailCase(r, tempRoot, dataIds, logIds);
    }

    // ================================================================== L2 前置服务调用异常详情单行化（sec-01 补）

    private sealed class ThrowingService : IPluginService
    {
        private readonly Exception _error;
        internal ThrowingService(Exception error) { _error = error; }
        public string PluginId => "upsvc";
        public string Invoke(string method, string argsJson) => throw _error;
    }

    private sealed class SingleThrowingSource : IPluginDependencySource
    {
        private readonly IPluginService _service;
        internal SingleThrowingSource(IPluginService service) { _service = service; }
        public IPluginService? FindService(string pluginId) => pluginId == "upsvc" ? _service : null;
        public PluginState? FindState(string pluginId) => pluginId == "upsvc" ? new PluginState(pluginId, PluginStateKind.Running) : null;
    }

    private static void RunInvokeErrorDetailCase(SuiteResult r, string tempRoot, List<string> dataIds, List<string> logIds)
    {
        string id = NewId("inv", dataIds, logIds);
        var thrown = new InvalidOperationException("第一行\n第二行\r\n第三行");
        var service = new ThrowingService(thrown);
        string json = "{\"name\":\"" + id + "\",\"id\":\"" + id + "\",\"version\":\"1.0.0\",\"description\":\"invoke probe\","
            + "\"zxm\":\">=0.5.0\",\"loader\":[1],\"requires\":[{\"id\":\"upsvc\",\"version\":\"1.0.0\"}],\"files\":[{\"path\":\"probe.cs\"}]}";
        PluginManifest? manifest = PluginManifest.TryParse(json, out string code, out string detail);
        r.Add("L2 Invoke 异常探针清单可解析（requires upsvc）", manifest is not null, code + " " + detail);
        if (manifest is null) return;
        manifest.PackagePath = "plugin.json";

        LogLevel previousLevel = Logger.GetLevel();
        bool previousEcho = Logger.EchoToConsole;
        string mainDir = Path.Combine(tempRoot, "MLogInvoke");
        string mainPath = string.Empty;
        Exception? caught = null;
        bool thrownSame = false;
        try
        {
            Logger.SetLevel(LogLevel.Trace);
            Logger.EchoToConsole = false;
            Logger.OpenDefaultLogFile("ZXMT", out mainPath, mainDir);
            var host = new PluginHost(manifest, new PluginLoadContext(id), new CtxMultilineLogPlugin(), new SingleThrowingSource(service));
            IPluginService observed = host.Require("upsvc");
            try
            {
                observed.Invoke("run\nbad", "{}");
            }
            catch (Exception ex)
            {
                caught = ex;
                thrownSame = ReferenceEquals(ex, thrown);
            }
            ZFile.logF.CloseFile();
            string[] mainLines = File.Exists(mainPath) ? File.ReadAllLines(mainPath) : Array.Empty<string>();
            string[] hitLines = mainLines.Where(l => l.Contains("Invoke run", StringComparison.Ordinal) && l.Contains("失败", StringComparison.Ordinal)).ToArray();
            string[] splitLines = mainLines.Where(l => !l.Contains("Invoke run", StringComparison.Ordinal)
                && (l.StartsWith("bad 失败", StringComparison.Ordinal) || l.StartsWith("第二行", StringComparison.Ordinal) || l.StartsWith("第三行", StringComparison.Ordinal))).ToArray();
            string hit = hitLines.FirstOrDefault() ?? string.Empty;
            r.Add("L2 ObservedService.Invoke 异常：调用方捕获到原异常（同一实例）",
                thrownSame && caught is InvalidOperationException,
                caught is null ? "(未抛)" : caught.GetType().FullName + " same=" + ReferenceEquals(caught, thrown));
            r.Add("L2 ObservedService.Invoke 异常详情写静态主日志为单行：含「Invoke run ⏎ bad 失败：System.InvalidOperationException: 第一行 ⏎ 第二行 ⏎ 第三行」，无裸换行拆出的续行",
                hitLines.Length == 1 && splitLines.Length == 0
                && hit.Contains("Invoke run ⏎ bad 失败：System.InvalidOperationException: 第一行 ⏎ 第二行 ⏎ 第三行", StringComparison.Ordinal)
                && !hit.Contains('\r'),
                $"命中行数={hitLines.Length} 拆行数={splitLines.Length} 行=[{Show(hit.Length > 240 ? hit[^240..] : hit)}]");
            var diagHits = PluginDiagnostics.Snapshot().Where(d => d.Code == PluginErrors.InvokeFailed && d.Message.Contains("Invoke run", StringComparison.Ordinal)).ToArray();
            var entry = diagHits.FirstOrDefault();
            string msg = entry?.Message ?? "";
            string diagId = entry?.PluginId ?? "";
            r.Add("L2 ObservedService.Invoke 异常诊断（PluginDiagnostics.Record）同一条为单行：无 CR/LF，含「Invoke run ⏎ bad 失败：…第一行 ⏎ 第二行 ⏎ 第三行」",
                diagHits.Length == 1 && !msg.Contains('\r') && !msg.Contains('\n')
                && msg.Contains("Invoke run ⏎ bad 失败：System.InvalidOperationException: 第一行 ⏎ 第二行 ⏎ 第三行", StringComparison.Ordinal),
                $"条数={diagHits.Length} pluginId=[{diagId}] message=[{Show(msg)}]");
        }
        finally
        {
            try { ZFile.logF.CloseFile(); } catch { }
            Logger.SetLevel(previousLevel);
            Logger.EchoToConsole = previousEcho;
        }
    }

    // ================================================================== L2 单行日志

    private static void RunSingleLineLogCases(SuiteResult r, string tempRoot, List<string> dataIds, List<string> logIds)
    {
        string id = NewId("sl", dataIds, logIds);
        var log = new PluginLog(id);
        string mixed = "段1\r\n段2\r段3\n段4\f段5\u0085段6\u2028段7\u2029段8";
        var sink = new BoundarySink();
        Logger.AddSink(sink);
        try
        {
            log.Info(mixed);
            string[] lines = LogLines(id);
            string last = lines.Length > 0 ? lines[^1] : "";
            string expected = "段1 ⏎ 段2 ⏎ 段3 ⏎ 段4 ⏎ 段5 ⏎ 段6 ⏎ 段7 ⏎ 段8";
            r.Add("L2 PluginLog 写 7 种换行符（CR LF CRLF FF NEL LS PS）→ 插件日志文件只 1 条物理行且换行全换成 ⏎",
                lines.Length == 1 && last.EndsWith(expected, StringComparison.Ordinal) && !last.Contains('\r') && !last.Contains('\n'),
                $"行数={lines.Length} 末行={Show(last)}");

            log.Info(null!);
            lines = LogLines(id);
            r.Add("L2 PluginLog.Info(null) 仍写成单条物理行（文本 (null)），行数 +1",
                lines.Length == 2 && lines[^1].EndsWith("(null)", StringComparison.Ordinal) && lines[^1].Contains("[" + id + "] (null)", StringComparison.Ordinal),
                $"行数={lines.Length} 末行={Show(lines.Length > 0 ? lines[^1] : "")}");

            var items = sink.Snapshot();
            var sinkHit = items.FirstOrDefault(x => x.Message.Contains("段1 ⏎ 段2 ⏎ 段3", StringComparison.Ordinal));
            r.Add("L2 注册的 ILogger sink 收到 PluginLog 多行消息时已压成单行（无 CR/LF）",
                sinkHit.Message is not null && !sinkHit.Message.Contains('\r') && !sinkHit.Message.Contains('\n')
                && sinkHit.Message.EndsWith(expected, StringComparison.Ordinal),
                sinkHit.Message is null ? "(未收到)" : Show(sinkHit.Message));
        }
        finally
        {
            Logger.RemoveSink(sink);
        }

        // ctx.Log 含换行超长文本 → 插件日志文件单行、截断到 500 字符（含标签）、以 … 结尾；sink 单行。
        string hid = "hm" + Guid.NewGuid().ToString("N")[..10];
        logIds.Add(hid);
        string json = "{\"name\":\"" + hid + "\",\"id\":\"" + hid + "\",\"version\":\"1.0.0\",\"description\":\"ctx multiline probe\","
            + "\"zxm\":\">=0.5.0\",\"loader\":[1],\"requires\":[],\"files\":[{\"path\":\"probe.cs\"}]}";
        PluginManifest? manifest = PluginManifest.TryParse(json, out string code, out string detail);
        r.Add("L2 ctx 多行探针清单可解析", manifest is not null, code + " " + detail);
        if (manifest is not null)
        {
            manifest.PackagePath = "plugin.json";
            var sink2 = new BoundarySink();
            Logger.AddSink(sink2);
            try
            {
                var host = new PluginHost(manifest, new PluginLoadContext(hid), new CtxMultilineLogPlugin(), new NoDependencies());
                bool entered = host.TryEnter(out string errorCode, out string errorDetail);
                r.Add("L2 ctx 多行探针插件 Enter 成功", entered, errorCode + " " + errorDetail);
                string[] lines = LogLines(hid);
                int hitCount = lines.Count(l => l.Contains("第一行", StringComparison.Ordinal));
                string? hit = lines.FirstOrDefault(l => l.Contains("第一行", StringComparison.Ordinal));
                string tag = "[" + hid + "] ";
                int tagIndex = hit?.LastIndexOf(tag, StringComparison.Ordinal) ?? -1;
                string payload = tagIndex >= 0 && hit is not null ? hit[(tagIndex + tag.Length)..] : string.Empty;
                int maxText = Math.Max(0, PluginHost.LogMaxChars - hid.Length - "[] ".Length);
                r.Add("L2 ctx.Log 含换行的超长文本 → 插件日志只 1 条含「第一行」的物理行，含 ⏎、总长（含标签）500 字并以 … 结尾",
                    hitCount == 1 && hit is not null && hit.Contains("第一行 ⏎ 第二行", StringComparison.Ordinal)
                    && !hit.Contains('\r') && !hit.Contains('\n') && payload.EndsWith("…", StringComparison.Ordinal)
                    && tagIndex >= 0 && hit[tagIndex..].Length == 501 && payload.Length == maxText + 1,
                    $"命中行数={hitCount} 含标签长度={(hit is not null && tagIndex >= 0 ? hit[tagIndex..].Length : -1)} 文本长度={payload.Length}");
                var s2 = sink2.Snapshot();
                var hit2 = s2.FirstOrDefault(x => x.Message.Contains("第一行", StringComparison.Ordinal));
                r.Add("L2 PluginLog sink 收到 ctx.Log 超长多行文本时为单行、含 ⏎ 且以 … 结尾",
                    hit2.Message is not null && !hit2.Message.Contains('\r') && !hit2.Message.Contains('\n')
                    && hit2.Message.Contains("第一行 ⏎ 第二行", StringComparison.Ordinal) && hit2.Message.EndsWith("…", StringComparison.Ordinal),
                    hit2.Message is null ? "(未收到)" : Show(hit2.Message));
            }
            finally
            {
                Logger.RemoveSink(sink2);
            }
        }

        // CommandLog.Write 含换行长结果 → 文件新增 1 条物理行，截断按净化后的长度计算。
        string cmdPath = Path.Combine(tempRoot, "cmdlog-boundary.log");
        string oldCmdPath = CommandLog.Path;
        try
        {
            CommandLog.Path = cmdPath;
            int before = File.Exists(cmdPath) ? File.ReadAllLines(cmdPath).Length : 0;
            string result = "行1\n行2" + new string('x', 3000);
            CommandLog.Write("测试员", 1, 2, "边界服", "say hi", true, result);
            string[] after = File.Exists(cmdPath) ? File.ReadAllLines(cmdPath) : Array.Empty<string>();
            string sanitized = result.ReplaceLineEndings(" ⏎ ");
            string expectHead = sanitized[..1500];
            string expectTail = sanitized[^300..];
            string marker = $"…(共 {sanitized.Length} 字,略过 {sanitized.Length - 1800})…";
            string added = after.Length == before + 1 ? after[^1] : "";
            r.Add("L2 CommandLog.Write 含换行长结果 → 文件只新增 1 条物理行，行内含 ⏎、按净化后长度截断到 1500+300 并带省略标记",
                after.Length == before + 1 && added.Contains(expectHead, StringComparison.Ordinal)
                && added.Contains(marker, StringComparison.Ordinal) && added.EndsWith("结果:" + expectHead + marker + expectTail, StringComparison.Ordinal),
                $"新增行数={after.Length - before} 总长={added.Length} 标记={marker}");
        }
        finally
        {
            CommandLog.Path = oldCmdPath;
        }

        // ClientLog.Write 多行 → 文件 1 条物理行。
        string clientPath = Path.Combine(tempRoot, "clientlog-boundary.log");
        string oldClientPath = ClientLog.Path;
        try
        {
            ClientLog.Path = clientPath;
            int before = File.Exists(clientPath) ? File.ReadAllLines(clientPath).Length : 0;
            ClientLog.Write("TAG1", "甲行\n乙行\r\n丙行");
            string[] after = File.Exists(clientPath) ? File.ReadAllLines(clientPath) : Array.Empty<string>();
            r.Add("L2 ClientLog.Write 多行消息 → 文件只新增 1 条物理行且换行换成 ⏎",
                after.Length == before + 1 && after[^1].Contains("甲行 ⏎ 乙行 ⏎ 丙行", StringComparison.Ordinal)
                && !after[^1].Contains('\r') && !after[^1].Contains('\n'),
                $"新增行数={after.Length - before} 末行={Show(after.Length > 0 ? after[^1] : "")}");
        }
        finally
        {
            ClientLog.Path = oldClientPath;
        }

        // StreamLogger.Log 多行 → 文件 1 条物理行。
        string streamPath = Path.Combine(tempRoot, "streamlogger-boundary.log");
        using (var streamLogger = new StreamLogger(streamPath))
        {
            streamLogger.Log(LogLevel.Info, "流1\n流2\r\n流3");
        }
        string[] streamLines = File.Exists(streamPath) ? File.ReadAllLines(streamPath) : Array.Empty<string>();
        r.Add("L2 StreamLogger.Log 多行消息 → 文件只写 1 条物理行且换行换成 ⏎",
            streamLines.Length == 1 && streamLines[0].Contains("流1 ⏎ 流2 ⏎ 流3", StringComparison.Ordinal) && !streamLines[0].Contains('\r'),
            $"行数={streamLines.Length} 首行={Show(streamLines.Length > 0 ? streamLines[0] : "")}");

        // 静态 Logger.Log 多行：主日志文件 1 行、控制台捕获仍多行、静态 sink 仍收原文。
        LogLevel previousLevel = Logger.GetLevel();
        bool previousEcho = Logger.EchoToConsole;
        var staticSink = new BoundarySink();
        var sw = new StringWriter();
        TextWriter oldOut = Console.Out;
        string mainDir = Path.Combine(tempRoot, "MLogBoundary");
        string mainPath = string.Empty;
        try
        {
            Logger.SetLevel(LogLevel.Trace);
            Logger.EchoToConsole = true;
            Logger.AddSink(staticSink);
            Logger.OpenDefaultLogFile("ZXMT", out mainPath, mainDir);
            Console.SetOut(sw);
            string msg = "静态1\n静态2\r\n静态3";
            Logger.Log(LogLevel.Warning, msg);
            string console = sw.ToString();
            ZFile.logF.CloseFile();
            string[] mainLines = File.Exists(mainPath) ? File.ReadAllLines(mainPath) : Array.Empty<string>();
            int markerCount = mainLines.Count(l => l.Contains("静态1", StringComparison.Ordinal));
            int splitCount = mainLines.Count(l => l.StartsWith("静态2", StringComparison.Ordinal) || l.StartsWith("静态3", StringComparison.Ordinal));
            string added = mainLines.FirstOrDefault(l => l.Contains("静态1", StringComparison.Ordinal)) ?? "";
            r.Add("L2 静态 Logger.Log 多行 → 主日志文件只新增 1 条含内容的物理行且换行换成 ⏎",
                markerCount == 1 && added.Contains("静态1 ⏎ 静态2 ⏎ 静态3", StringComparison.Ordinal) && !added.Contains('\r') && !added.Contains('\n') && splitCount == 0,
                $"命中行数={markerCount} 拆行数={splitCount} 行={Show(added)} 总行数={mainLines.Length}");
            r.Add("L2 静态 Logger.Log 多行 → 控制台捕获仍保留原始多行排版",
                console.Contains("静态1\n静态2\r\n静态3", StringComparison.Ordinal),
                Show(console));
            var s = staticSink.Snapshot();
            r.Add("L2 静态 Logger.Log 多行 → 注册的静态 ILogger sink 仍收到原文（含换行）",
                s.Any(x => x.Level == LogLevel.Warning && x.Message == msg),
                s.Length == 0 ? "(未收到)" : Show(s[^1].Message));
        }
        finally
        {
            Console.SetOut(oldOut);
            try { ZFile.logF.CloseFile(); } catch { }
            Logger.RemoveSink(staticSink);
            Logger.SetLevel(previousLevel);
            Logger.EchoToConsole = previousEcho;
        }
    }

    private sealed class CtxMultilineLogPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx)
        {
            ctx.Log("第一行\n第二行" + new string('字', 700));
            return null;
        }

        public void Exit() { }
    }

    // ================================================================== L5 非法插件 ID 限频闸门

    private static async Task RunInvalidIdGateCasesAsync(SuiteResult r, string tempRoot, List<string> dataIds, List<string> logIds)
    {
        // ① 假时钟窗口边界
        var clock = new GateClock();
        var gate = new InvalidIdLogGate(clock);
        bool g1 = gate.TryEnter(out string s1);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        bool g2 = gate.TryEnter(out string s2);
        clock.Advance(TimeSpan.FromMilliseconds(899));
        bool g3 = gate.TryEnter(out string s3);
        clock.Advance(TimeSpan.FromMilliseconds(1)); // t=1000
        bool g4 = gate.TryEnter(out string s4);
        bool g5 = gate.TryEnter(out string s5);
        clock.Advance(TimeSpan.FromMilliseconds(1000)); // t=2000
        bool g6 = gate.TryEnter(out string s6);
        r.Add("L5 闸门假时钟边界：t=0 放行无后缀；t=100/999 抑制；t=1000 放行带「 1 秒内已抑制 2 条非法插件 ID」；同刻再调抑制；t=2000 放行带抑制 1 条",
            g1 && s1 == "" && !g2 && s2 == "" && !g3 && s3 == "" && g4 && s4 == " 1 秒内已抑制 2 条非法插件 ID"
            && !g5 && s5 == "" && g6 && s6 == " 1 秒内已抑制 1 条非法插件 ID",
            $"{g1}[{s1}] {g2}[{s2}] {g3}[{s3}] {g4}[{s4}] {g5}[{s5}] {g6}[{s6}]");

        // ② 并发同一窗口 1000 次恰 1 放行；下一窗口首条带 999。
        var clock2 = new GateClock();
        var gate2 = new InvalidIdLogGate(clock2);
        int allowed = 0;
        int rejected = 0;
        var tasks = new Task[1000];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(() =>
            {
                if (gate2.TryEnter(out _)) Interlocked.Increment(ref allowed);
                else Interlocked.Increment(ref rejected);
            });
        }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        clock2.Advance(TimeSpan.FromSeconds(1));
        bool next = gate2.TryEnter(out string carry);
        r.Add("L5 闸门并发同窗口 1000 次恰 1 次放行、999 次抑制，下一窗口首条后缀记 999",
            allowed == 1 && rejected == 999 && next && carry == " 1 秒内已抑制 999 条非法插件 ID",
            $"allowed={allowed} rejected={rejected} next={next} suffix=[{carry}]");

        // ③ 三入口共用闸门：PluginData.ReadText、PluginDataStore.For、PluginConfigStore.For
        LogLevel previousLevel = Logger.GetLevel();
        bool previousEcho = Logger.EchoToConsole;
        var sink = new BoundarySink();
        try
        {
            Logger.SetLevel(LogLevel.Trace);
            Logger.EchoToConsole = false;
            Logger.AddSink(sink);

            // 等过上一个窗口，保证共享闸门以新窗口计数。期间安静不触发非法 ID。
            await Task.Delay(1150);
            int mark0 = sink.Snapshot().Length;

            string[] r1 = PluginData.ReadText("bad/id", "a.txt"); // 含斜杠 → 本窗口首条放行（Error）
            var ds1 = PluginDataStore.For("bad/id");               // 同窗口后续 → 抑制
            var cs1 = PluginConfigStore.For("bad/id");
            PluginData.ReadText("../evil", "a.txt");
            PluginData.ReadText("a\\b", "a.txt");
            var after1 = sink.Snapshot().Skip(mark0).ToArray();
            r.Add("L5 共享闸门：同窗口 5 次非法 id（PluginData.ReadText 3 次 + PluginDataStore.For + PluginConfigStore.For）→ 只放行 1 条 Error，PluginData 放行行无非法 id、无换行",
                after1.Length == 1 && after1[0].Level == LogLevel.Error
                && after1[0].Message.Contains("PathOutOfRange：插件 ID 不能用作目录名", StringComparison.Ordinal)
                && !after1[0].Message.Contains("bad/id", StringComparison.Ordinal)
                && !after1[0].Message.Contains('\n') && !after1[0].Message.Contains('\r'),
                $"新增日志数={after1.Length} 首条=[{Show(after1.Length > 0 ? after1[0].Message : "")}] 等级={(after1.Length > 0 ? after1[0].Level.ToString() : "-")}");
            r.Add("L5 共享闸门：三入口非法 id 返回值仍是 PathOutOfRange / 空存储对象",
                Show(r1) == "[PathOutOfRange]" && !ds1.IsUsable && ds1.Reason.Length > 0 && !cs1.IsUsable && cs1.Reason.Length > 0,
                $"ReadText={Show(r1)} dataReason=[{ds1.Reason}] configReason=[{cs1.Reason}]");

            // 下一窗口：PluginDataStore.For 放行 1 条 Warning，带上一窗口抑制计数 4、含 ⏎ 净化换行；同窗口 PluginConfigStore.For 被抑制。
            await Task.Delay(1150);
            int mark1 = sink.Snapshot().Length;
            var ds2 = PluginDataStore.For("data\n/id");
            var cs2 = PluginConfigStore.For("oops\r/id");
            var after2 = sink.Snapshot().Skip(mark1).ToArray();
            r.Add("L5 共享闸门下一窗口：PluginDataStore.For 放行 1 条 Warning，含 ⏎、带「 1 秒内已抑制 4 条非法插件 ID」后缀、无 CR/LF；同窗口 PluginConfigStore.For 被抑制",
                after2.Length == 1 && after2[0].Level == LogLevel.Warning
                && after2[0].Message.Contains("[plugin] 插件 id 非法(", StringComparison.Ordinal)
                && after2[0].Message.Contains("「data ⏎ /id」", StringComparison.Ordinal)
                && after2[0].Message.EndsWith(",数据面不可用 1 秒内已抑制 4 条非法插件 ID", StringComparison.Ordinal)
                && !after2[0].Message.Contains('\r') && !after2[0].Message.Contains('\n')
                && !ds2.IsUsable && !cs2.IsUsable && cs2.Reason.Length > 0,
                $"新增日志数={after2.Length} 首条=[{Show(after2.Length > 0 ? after2[0].Message : "")}] configReason=[{cs2.Reason}]");

            // 再下一窗口：PluginConfigStore.For 放行 1 条 Warning，带上一窗口抑制计数 1 与 ⏎。
            await Task.Delay(1150);
            int mark1b = sink.Snapshot().Length;
            var cs3 = PluginConfigStore.For("cfg/id\nx");
            var after2b = sink.Snapshot().Skip(mark1b).ToArray();
            r.Add("L5 共享闸门再下一窗口：PluginConfigStore.For 放行 1 条 Warning，含 ⏎、带「 1 秒内已抑制 1 条非法插件 ID」后缀、无 CR/LF",
                after2b.Length == 1 && after2b[0].Level == LogLevel.Warning
                && after2b[0].Message.Contains("[plugin] 插件 id 非法(", StringComparison.Ordinal)
                && after2b[0].Message.Contains("「cfg/id ⏎ x」", StringComparison.Ordinal)
                && after2b[0].Message.EndsWith(",配置面不可用 1 秒内已抑制 1 条非法插件 ID", StringComparison.Ordinal)
                && !after2b[0].Message.Contains('\r') && !after2b[0].Message.Contains('\n') && !cs3.IsUsable,
                $"新增日志数={after2b.Length} 首条=[{Show(after2b.Length > 0 ? after2b[0].Message : "")}]");

            // 合法 id 不产生闸门日志。
            string goodId = NewId("ok", dataIds, logIds);
            await Task.Delay(1100);
            int mark2 = sink.Snapshot().Length;
            var dsGood = PluginDataStore.For(goodId);
            var csGood = PluginConfigStore.For(goodId);
            string[] rGood = PluginData.ReadText(goodId, "missing-file.txt");
            var after3 = sink.Snapshot().Skip(mark2).ToArray();
            bool gateLog = after3.Any(x => x.Message.Contains("插件 id 非法", StringComparison.Ordinal));
            r.Add("L5 合法 id 经三入口不产生闸门日志，存储对象可用",
                !gateLog && dsGood.IsUsable && csGood.IsUsable && !Show(rGood).Contains("PathOutOfRange", StringComparison.Ordinal),
                $"新增日志数={after3.Length} gateLog={gateLog} dataUsable={dsGood.IsUsable} configUsable={csGood.IsUsable} read={Show(rGood)}");
        }
        finally
        {
            Logger.RemoveSink(sink);
            Logger.SetLevel(previousLevel);
            Logger.EchoToConsole = previousEcho;
        }
    }

    // ================================================================== L6 保留设备名

    private static async Task RunReservedNameCasesAsync(SuiteResult r, string tempRoot, List<string> dataIds, List<string> logIds)
    {
        string[] reserved =
        {
            "CON", "con", "PrN", "AUX", "NUL", "CLOCK$", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            "COM\u00b9", "COM\u00b2", "COM\u00b3", "LPT\u00b9", "LPT\u00b2", "LPT\u00b3",
            "con.txt", "NUL.tar.gz", "CON .txt",
        };
        string[] allowed = { "console", "COM0", "COM10", "LPT0", "nul1", "com1x" };
        var failedReserved = reserved.Where(n => !PluginStorage.IsReservedDeviceName(n)).ToArray();
        var failedAllowed = allowed.Where(n => PluginStorage.IsReservedDeviceName(n)).ToArray();
        r.Add("L6 IsReservedDeviceName 真：CON/PrN/AUX/NUL/CLOCK$/COM1-9/LPT1-9/上标 COM¹²³ LPT¹²³/con.txt/NUL.tar.gz/CON .txt",
            failedReserved.Length == 0, failedReserved.Length == 0 ? $"{reserved.Length} 项全命中" : "未命中:" + string.Join(",", failedReserved));
        r.Add("L6 IsReservedDeviceName 假：console/COM0/COM10/LPT0/nul1/com1x 不拒",
            failedAllowed.Length == 0, failedAllowed.Length == 0 ? $"{allowed.Length} 项全不拒" : "误拒:" + string.Join(",", failedAllowed));
        r.Add("L6 IsValidId 对保留名与带点保留名均返回 false",
            !PluginStorage.IsValidId("con") && !PluginStorage.IsValidId("NUL.txt") && !PluginStorage.IsValidId("lpt1")
            && PluginStorage.IsValidId("console") && PluginStorage.IsValidId("com0"),
            "con/NUL.txt/lpt1 应拒；console/com0 应放");

        // 数据 API：Name 为 con、NUL.txt、sub/aux.txt，Directory 为 con、lpt1 → PathOutOfRange 不落盘。
        string id = NewId("rs", dataIds, logIds);
        var d = new PluginData(id);
        bool badName1 = d.CreateDat("con") == false;
        bool badName2 = d.ReadText("NUL.txt").Length == 1 && d.ReadText("NUL.txt")[0] == "PathOutOfRange";
        bool badName3 = d.WriteTextLine("sub/aux.txt", "1", "x", WriteMode.NewLine) == "PathOutOfRange";
        bool badDir1 = d.CreateDat("ok.txt", "con") == false;
        bool badDir2 = d.WriteTextLine("ok.txt", "1", "x", WriteMode.NewLine, null, "lpt1") == "PathOutOfRange";
        string dir = DataPath(id);
        bool noFiles = !Directory.Exists(dir) || Directory.GetFileSystemEntries(dir, "*", SearchOption.AllDirectories).Length == 0;
        r.Add("L6 PluginData 保留名：Name=con/NUL.txt/sub/aux.txt、Directory=con/lpt1 → 全拒（PathOutOfRange/false）且数据目录无任何落盘",
            badName1 && badName2 && badName3 && badDir1 && badDir2 && noFiles,
            $"nameCon={badName1} nameNul={badName2} nameSubAux={badName3} dirCon={badDir1} dirLpt1={badDir2} noFiles={noFiles}");

        // id 入口：静态入口 PathOutOfRange；new PluginData("con") / new PluginLog("con") 抛 ArgumentException。
        string[] staticOut = { PluginData.ReadText("con", "a.txt")[0], PluginData.ReadText("NUL.txt", "a.txt")[0], PluginData.ReadText("lpt1", "a.txt")[0] };
        bool argData = false;
        bool argLog = false;
        try { _ = new PluginData("con"); } catch (ArgumentException) { argData = true; }
        try { _ = new PluginLog("con"); } catch (ArgumentException) { argLog = true; }
        r.Add("L6 id 入口：静态 PluginData.ReadText(\"con\"/\"NUL.txt\"/\"lpt1\") → PathOutOfRange；new PluginData(\"con\") 与 new PluginLog(\"con\") 抛 ArgumentException",
            staticOut.All(x => x == "PathOutOfRange") && argData && argLog,
            $"static={string.Join(",", staticOut)} argData={argData} argLog={argLog}");

        // 旧存储入口：原因「插件 id 不能使用保留设备名」且 Warning。
        LogLevel previousLevel = Logger.GetLevel();
        bool previousEcho = Logger.EchoToConsole;
        var sink = new BoundarySink();
        try
        {
            Logger.SetLevel(LogLevel.Trace);
            Logger.EchoToConsole = false;
            Logger.AddSink(sink);
            await Task.Delay(1150);
            int mark = sink.Snapshot().Length;
            var store = PluginDataStore.For("con");
            var addedStore = sink.Snapshot().Skip(mark).ToArray();
            await Task.Delay(1150);
            int mark2 = sink.Snapshot().Length;
            var config = PluginConfigStore.For("lpt1");
            var addedConfig = sink.Snapshot().Skip(mark2).ToArray();
            r.Add("L6 旧存储入口：PluginDataStore.For(\"con\") / PluginConfigStore.For(\"lpt1\") 不可用、理由「插件 id 不能使用保留设备名」",
                !store.IsUsable && store.Reason == "插件 id 不能使用保留设备名"
                && !config.IsUsable && config.Reason == "插件 id 不能使用保留设备名",
                $"dataReason=[{store.Reason}] configReason=[{config.Reason}]");
            r.Add("L6 旧存储入口：保留名拒绝记 Warning，含原因与「con」/「lpt1」",
                addedStore.Length == 1 && addedStore[0].Level == LogLevel.Warning
                && addedStore[0].Message.Contains("[plugin] 插件 id 非法(插件 id 不能使用保留设备名)：「con」,数据面不可用", StringComparison.Ordinal)
                && !addedStore[0].Message.Contains('\r') && !addedStore[0].Message.Contains('\n')
                && addedConfig.Length == 1 && addedConfig[0].Level == LogLevel.Warning
                && addedConfig[0].Message.Contains("[plugin] 插件 id 非法(插件 id 不能使用保留设备名)：「lpt1」,配置面不可用", StringComparison.Ordinal)
                && !addedConfig[0].Message.Contains('\r') && !addedConfig[0].Message.Contains('\n'),
                $"store日志数={addedStore.Length} 首条=[{Show(addedStore.Length > 0 ? addedStore[0].Message : "")}] config日志数={addedConfig.Length} 首条=[{Show(addedConfig.Length > 0 ? addedConfig[0].Message : "")}]");
        }
        finally
        {
            Logger.RemoveSink(sink);
            Logger.SetLevel(previousLevel);
            Logger.EchoToConsole = previousEcho;
        }
    }

    // ================================================================== L9 路径边界补充

    private static void RunPathBoundaryExtraCases(SuiteResult r, List<string> dataIds, List<string> logIds)
    {
        string id = NewId("pe", dataIds, logIds);
        var d = new PluginData(id);
        string[] badNames = { "/x", "\\x", "//x", "\\\\x", "C:\\abs", "C:foo" };
        var nameFail = new List<string>();
        foreach (string name in badNames)
        {
            if (d.WriteTextLine(name, "1", "x", WriteMode.NewLine) != "PathOutOfRange") nameFail.Add(name);
            string[] arr = d.ReadText(name);
            if (arr.Length != 1 || arr[0] != "PathOutOfRange") nameFail.Add("read:" + name);
        }
        r.Add("L9 Name 为 /x、\\x、//x、\\\\x、C:\\abs、C:foo → WriteTextLine/ReadText 全返回 PathOutOfRange",
            nameFail.Count == 0, nameFail.Count == 0 ? $"{badNames.Length} 项全拒" : "漏网:" + string.Join(",", nameFail));

        string[] badDirs = { "/sub", "/./", "//", "\\\\", "C:\\x", "sub/../..", "a\\..\\..\\x" };
        var dirFail = new List<string>();
        foreach (string directory in badDirs)
        {
            if (d.WriteTextLine("ok.txt", "1", "x", WriteMode.NewLine, null, directory) != "PathOutOfRange") dirFail.Add(directory);
            string[] arr = d.ReadText("ok.txt", directory);
            if (arr.Length != 1 || arr[0] != "PathOutOfRange") dirFail.Add("read:" + directory);
        }
        r.Add("L9 Directory 为 /sub、/./、//、\\\\、C:\\x、sub/../..、a\\..\\..\\x → 全返回 PathOutOfRange",
            dirFail.Count == 0, dirFail.Count == 0 ? $"{badDirs.Length} 项全拒" : "漏网:" + string.Join(",", dirFail));

        string pluginDir = DataPath(id);
        bool noLeak = !Directory.Exists(pluginDir) || Directory.GetFileSystemEntries(pluginDir, "*", SearchOption.AllDirectories).Length == 0;
        string siblingEvil = Path.GetFullPath(Path.Combine(pluginDir, "..", "..", "x.txt"));
        r.Add("L9 越界尝试后插件数据目录与其父目录都没有任何文件落盘",
            noLeak && !File.Exists(siblingEvil) && !File.Exists(Path.Combine(DataPath(id), "..", "ok.txt")),
            $"noLeak={noLeak} sibling={siblingEvil}");

        // 正例：Directory 为 "/"、""、null、sub、logs，Name 为 sub/f.txt 正常写入并读回。
        bool okRoot = d.CreateDat("root.txt", "/") && d.WriteTextLine("root.txt", "1", "R", WriteMode.Overwrite) == "WriteSucceeded";
        bool okEmpty = d.CreateDat("empty.txt", "") && d.WriteTextLine("empty.txt", "1", "E", WriteMode.Overwrite) == "WriteSucceeded";
        bool okNull = d.CreateDat("null.txt", null!) && d.WriteTextLine("null.txt", "1", "N", WriteMode.Overwrite) == "WriteSucceeded";
        bool okSub = d.CreateDat("sub-same.txt", "sub") && d.WriteTextLine("sub-same.txt", "1", "S", WriteMode.Overwrite, null, "sub") == "WriteSucceeded"
            && d.ReadText("sub-same.txt", "sub").Length == 1 && d.ReadText("sub-same.txt", "sub")[0] == "S";
        bool okLogs = d.CreateDat("f.txt", "logs") && d.WriteTextLine("f.txt", "1", "L", WriteMode.NewLine, null, "logs") == "WriteSucceeded"
            && d.ReadText("f.txt", "logs").Contains("L");
        bool okSubName = d.CreateDat("sub/f.txt") && d.WriteTextLine("sub/f.txt", "1", "SF", WriteMode.Overwrite) == "WriteSucceeded"
            && d.ReadText("sub/f.txt").Length == 1 && d.ReadText("sub/f.txt")[0] == "SF";
        r.Add("L9 正例：Directory 为 /、\"\"、null、sub、logs 与 Name=sub/f.txt 均正常写入并可读回",
            okRoot && okEmpty && okNull && okSub && okLogs && okSubName,
            $"root={okRoot} empty={okEmpty} null={okNull} sub={okSub} logs={okLogs} subName={okSubName}");

        // 第二插件目录越权对照：插件 A 用绝对路径 / 相对 .. 指向插件 B 目录。
        string otherId = NewId("pf", dataIds, logIds);
        var other = new PluginData(otherId);
        other.CreateDat("secret.txt");
        other.WriteTextLine("secret.txt", "1", "B", WriteMode.Overwrite);
        string otherAbs = Path.GetFullPath(Path.Combine(DataPath(otherId), "secret.txt"));
        bool crossAbs = d.WriteTextLine(otherAbs, "1", "HACK", WriteMode.Overwrite) == "PathOutOfRange"
            && d.ReadText(otherAbs).Length == 1 && d.ReadText(otherAbs)[0] == "PathOutOfRange";
        string rel = Path.GetRelativePath(DataPath(id), otherAbs);
        bool crossRel = d.WriteTextLine(rel, "1", "HACK", WriteMode.Overwrite) == "PathOutOfRange"
            && d.ReadText(rel).Length == 1 && d.ReadText(rel)[0] == "PathOutOfRange";
        string[] otherLines = other.ReadText("secret.txt");
        r.Add("L9 第二插件目录越权对照：绝对路径与相对 .. 指向另一插件的文件均 PathOutOfRange，目标文件未被改动",
            crossAbs && crossRel && otherLines.Length == 1 && otherLines[0] == "B",
            $"crossAbs={crossAbs} crossRel={crossRel} rel={rel} other={Show(otherLines)}");
    }

    // ================================================================== L8 文件队列生命周期

    private static void RunLifecycleCases(SuiteResult r, List<string> dataIds, List<string> logIds)
    {
        string id = NewId("lf", dataIds, logIds);
        var d = new PluginData(id);
        bool baseline0 = PluginData.ActiveFileQueueCount == 0;
        r.Add("L8 空闲时 ActiveFileQueueCount == 0", baseline0, "count=" + PluginData.ActiveFileQueueCount);

        // 占位后为 1，释放后轮询归零。
        string q = Path.GetFullPath(Path.Combine(d.Directory, "q.txt"));
        d.CreateDat("q.txt");
        bool held = TryHoldQueueTicket(q, out object? queue, out long ticket, out string detail);
        int heldCount = PluginData.ActiveFileQueueCount;
        if (held && queue is not null) ReleaseQueueTicket(queue, q, ticket);
        bool drained = WaitUntilTrue(() => PluginData.ActiveFileQueueCount == 0, 3000);
        r.Add("L8 反射占位票据后 ActiveFileQueueCount 变为 1；释放后轮询归零",
            held && heldCount == 1 && drained,
            $"held={held}({detail}) ticket={ticket} heldCount={heldCount} drained={drained} now={PluginData.ActiveFileQueueCount}");

        // 同路径大小写不同在 Windows 共用同一队列票据序列。
        if (OperatingSystem.IsWindows())
        {
            d.CreateDat("ci.txt");
            string ciLower = Path.GetFullPath(Path.Combine(d.Directory, "ci.txt"));
            string ciUpper = ciLower.ToUpperInvariant();
            bool holdCi = TryHoldQueueTicket(ciLower, out object? q1, out long t1, out string det1);
            bool holdCi2 = TryHoldQueueTicket(ciUpper, out object? q2, out long t2, out string det2);
            bool sameQueue = ReferenceEquals(q1, q2) && t2 == t1 + 1;
            if (holdCi && q1 is not null) ReleaseQueueTicket(q1, ciLower, t1);
            // 释放 t1 时 t2 尚未进入 _abandoned（尚未 Release），所以 t2 需要显式释放后再退休。
            if (holdCi2 && q2 is not null) ReleaseQueueTicket(q2, ciUpper, t2);
            bool ciDrained = WaitUntilTrue(() => PluginData.ActiveFileQueueCount == 0, 3000);
            r.Add("L8 同路径大小写不同在 Windows 共用票据序列（同一队列对象、票据递增）并结束归零",
                holdCi && holdCi2 && sameQueue && ciDrained,
                $"hold1={holdCi}({det1}) hold2={holdCi2}({det2}) t1={t1} t2={t2} same={sameQueue} drained={ciDrained} now={PluginData.ActiveFileQueueCount}");
        }
        else
        {
            r.Note("L8 非 Windows 跳过大小写共用队列用例");
        }

        // 多路径并发写后归零。
        const int fileCount = 4;
        for (int f = 0; f < fileCount; f++) d.CreateDat($"mp{f}.txt");
        Task<string>[] mp = Enumerable.Range(0, fileCount).Select(f => Task.Run(() =>
        {
            string last = "";
            for (int i = 0; i < 10; i++) last = d.WriteTextLine($"mp{f}.txt", "1", $"M{f}-{i}", WriteMode.NewLine);
            return last;
        })).ToArray();
        bool mpDone = Task.WhenAll(mp).Wait(TimeSpan.FromSeconds(10));
        bool mpOk = mpDone && mp.All(t => t.Result == "WriteSucceeded");
        bool mpDrained = WaitUntilTrue(() => PluginData.ActiveFileQueueCount == 0, 3000);
        r.Add("L8 4 路径并发写全部成功且结束后队列计数归零",
            mpOk && mpDrained, $"done={mpDone} ok={mpOk} drained={mpDrained} now={PluginData.ActiveFileQueueCount}");

        // 占位票据 0 后启动等待者再释放，新并发调用全部成功。
        d.CreateDat("wt.txt");
        string wtPath = Path.GetFullPath(Path.Combine(d.Directory, "wt.txt"));
        bool holdWt = TryHoldQueueTicket(wtPath, out object? wtQueue, out long wtTicket, out string wtDetail);
        Task<string>[] waiting = Enumerable.Range(0, 3).Select(i => Task.Run(() => d.WriteTextLine("wt.txt", "1", $"W{i}", WriteMode.NewLine))).ToArray();
        bool sawWaiting = WaitForTicket(wtPath, wtTicket + 4, 5000);
        bool released = false;
        if (holdWt && wtQueue is not null)
        {
            ReleaseQueueTicket(wtQueue, wtPath, wtTicket);
            released = true;
        }
        bool waitDone = false;
        bool waitOk = false;
        try
        {
            waitDone = Task.WhenAll(waiting).Wait(TimeSpan.FromSeconds(10));
            waitOk = waitDone && waiting.All(t => t.Result == "WriteSucceeded");
        }
        catch (AggregateException)
        {
            waitDone = false;
        }
        Task<string>[] later = Enumerable.Range(0, 5).Select(i => Task.Run(() => d.WriteTextLine("wt.txt", "1", $"Z{i}", WriteMode.NewLine))).ToArray();
        bool laterDone = false;
        bool laterOk = false;
        try
        {
            laterDone = Task.WhenAll(later).Wait(TimeSpan.FromSeconds(10));
            laterOk = laterDone && later.All(t => t.Result == "WriteSucceeded");
        }
        catch (AggregateException)
        {
            laterDone = false;
        }
        string[] wtLines = d.ReadText("wt.txt");
        bool wtDrained = WaitUntilTrue(() => PluginData.ActiveFileQueueCount == 0, 3000);
        r.Add("L8 占位票据 0 后启动 3 个等待者，释放后全部成功；随后 5 个并发新调用也全部成功、行数 8、队列归零",
            holdWt && sawWaiting && released && waitOk && laterOk && wtLines.Length == 8 && wtDrained,
            $"hold={holdWt}({wtDetail}) sawWaiting={sawWaiting} released={released} waitOk={waitOk} laterOk={laterOk} lines={wtLines.Length} drained={wtDrained}");

        // Thread.Interrupt 打断等待票据后后续等待者继续、队列最终归零无死锁（唯一走 _abandoned 的用例）。
        d.CreateDat("int.txt");
        d.WriteTextLine("int.txt", "1", "BASE", WriteMode.Overwrite);
        string intPath = Path.GetFullPath(Path.Combine(d.Directory, "int.txt"));
        bool holdInt = TryHoldQueueTicket(intPath, out object? intQueue, out long intTicket, out string intDetail);
        Exception? caught = null;
        var waiterThread = new Thread(() =>
        {
            try { d.WriteTextLine("int.txt", "1", "ABANDONED", WriteMode.NewLine); }
            catch (Exception ex) { caught = ex; }
        }) { IsBackground = true };
        bool waiterQueued = false;
        bool interrupted = false;
        Task<string> second = Task.Run(() => d.WriteTextLine("int.txt", "1", "AFTER", WriteMode.NewLine));
        bool secondQueued = false;
        bool intReleased = false;
        bool secondOk = false;
        try
        {
            waiterThread.Start();
            waiterQueued = WaitForTicket(intPath, intTicket + 2, 5000);
            secondQueued = WaitForTicket(intPath, intTicket + 3, 5000);
            waiterThread.Interrupt();
            interrupted = waiterThread.Join(5000);
            if (holdInt && intQueue is not null)
            {
                ReleaseQueueTicket(intQueue, intPath, intTicket);
                intReleased = true;
            }
            secondOk = second.Wait(TimeSpan.FromSeconds(10)) && second.Result == "WriteSucceeded";
        }
        catch (Exception ex)
        {
            if (caught is null) caught = ex;
        }
        finally
        {
            if (!intReleased && holdInt && intQueue is not null)
            {
                try { ReleaseQueueTicket(intQueue, intPath, intTicket); } catch { }
            }
        }
        string[] intLines = d.ReadText("int.txt");
        bool intDrained = WaitUntilTrue(() => PluginData.ActiveFileQueueCount == 0, 3000);
        r.Add("L8 Thread.Interrupt 打断等待票据（走 _abandoned）后后续等待者继续完成、最终行含 BASE 与 AFTER 不含 ABANDONED、队列归零无死锁",
            holdInt && waiterQueued && secondQueued && interrupted && caught is ThreadInterruptedException && intReleased && secondOk
            && intLines.Length == 2 && intLines[0] == "BASE" && intLines[1] == "AFTER" && intDrained,
            $"hold={holdInt}({intDetail}) waiterQueued={waiterQueued} secondQueued={secondQueued} interrupted={interrupted} caught={(caught?.GetType().Name ?? "(null)")} secondOk={secondOk} lines={Show(intLines)} drained={intDrained}");
    }

    private static bool WaitUntilTrue(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(15);
        }
        return condition();
    }

    // ================================================================== L4 静态入口护栏

    private static void RunStaticAccessGuardCase(SuiteResult r, List<string> dataIds, List<string> logIds)
    {
        string id = NewId("st", dataIds, logIds);
        bool created = PluginData.CreateDat(id, "guard.txt");
        string wrote = PluginData.WriteTextLine(id, "guard.txt", "1", "G", WriteMode.Overwrite);
        string[] read = PluginData.ReadText(id, "guard.txt");
        string line = PluginData.ReadTextLine(id, "guard.txt", 0);
        bool folder = PluginData.CreateFolder(id, "subdir");
        bool folderExists = Directory.Exists(Path.Combine(DataPath(id), "subdir"));
        r.Add("L4 静态入口正常读写自身数据目录仍可用（CreateDat/WriteTextLine/ReadText/ReadTextLine/CreateFolder）",
            created && wrote == "WriteSucceeded" && read.Length == 1 && read[0] == "G" && line == "G" && folder && folderExists,
            $"created={created} wrote={wrote} read={Show(read)} line=[{line}] folder={folder} exists={folderExists}");
    }

    // ================================================================== IZxmPlugin.cs:45 注释契约

    private static void RunCommentContractCase(SuiteResult r)
    {
        string source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "ZincXManagerShared", "Plugins", "IZxmPlugin.cs"));
        const string expected = "兼容保留的旧版数据目录视图，只暴露绝对路径。新插件使用 <c>IPluginContext.Data</c> 提供的 <c>PluginData</c>。";
        string content = File.Exists(source) ? File.ReadAllText(source) : string.Empty;
        bool ok = content.Contains(expected, StringComparison.Ordinal);
        r.Add("契约 IZxmPlugin.cs:45 注释逐字声明旧版 IPluginData 仅为兼容视图、新插件使用 IPluginContext.Data 的 PluginData",
            ok, $"source={source} exists={File.Exists(source)}");
    }
}
