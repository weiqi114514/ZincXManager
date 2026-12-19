using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ZincXManagerServer.Plugins;
using ZincXManagerShared.Logging;

namespace ZincXManagerTests;

/// <summary>套件 33 第二轮补充：L1 清单换行拒绝 / description 折叠 / 回显单行 / 主日志端到端；L6 保留设备名 E103。</summary>
public static partial class PluginGateSuite
{
    private sealed class GateSink : ILogger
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

    private static readonly (string Label, string Value)[] LineBreaks =
    {
        ("CR", "\r"), ("LF", "\n"), ("CRLF", "\r\n"), ("FF", "\f"), ("NEL", "\u0085"), ("LS", "\u2028"), ("PS", "\u2029"),
    };

    private static string Q(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    private static void ManifestLineBreakCases(SuiteResult r, string root)
    {
        // ---------- L6 保留设备名：清单 id 走 PluginGate 必须 E103 且文案带保留设备名 ----------
        foreach (string reservedId in new[] { "con", "nul", "com1", "lpt9" })
        {
            Expect(r, $"L6 清单 id={reservedId} 保留设备名", Json(id: Q(reservedId)), PluginErrors.IdInvalid,
                $"id 不能使用 Windows 保留设备名：{reservedId}");
        }
        // 带点保留名（con.txt）先被 id 正则拦下，文案仍是原正则文案
        Expect(r, "L6 清单 id=con.txt 先被正则拦下（原正则文案不变）", Json(id: Q("con.txt")), PluginErrors.IdInvalid,
            "id 不合法（要求 ^[a-z][a-z0-9_]{1,31}$）：con.txt");
        Expect(r, "L6 负例 id=console 不是保留设备名仍通过", Json(id: Q("console")), string.Empty, null, ContractSource("console"));
        Expect(r, "L6 负例 id=com0 不是保留设备名仍通过", Json(id: Q("com0")), string.Empty, null, ContractSource("com0"));
        // 原正则文案不变：大写开头仍走正则 E103 文案
        Expect(r, "L6 原正则文案不变：id 大写开头", Json(id: "\"Demo_Plugin\""), PluginErrors.IdInvalid,
            "id 不合法（要求 ^[a-z][a-z0-9_]{1,31}$）：Demo_Plugin");

        // ---------- L1-01 非 description 字段含换行 → E102 字段 不能包含换行 ----------
        var failures = new List<string>();
        int total = 0;
        foreach (var (label, br) in LineBreaks)
        {
            string bad = "a" + br + "b";
            var cases = new (string Field, string Text)[]
            {
                ("name", Json(name: Q(bad))),
                ("id", Json(id: Q(bad))),
                ("version", Json(version: Q(bad))),
                ("zxm", Json(zxm: Q(bad))),
                ("files[0].path", Json(files: "[{\"path\":" + Q(bad) + "}]")),
                ("files[0].desc", Json(files: "[{\"path\":\"main.cs\",\"desc\":" + Q(bad) + "}]")),
                ("requires[0].id", Json(requires: "[{\"id\":" + Q(bad) + ",\"version\":\"1.0.0\"}]")),
                ("requires[0].version", Json(requires: "[{\"id\":\"demo_plugin\",\"version\":" + Q(bad) + "}]")),
            };
            foreach (var (field, text) in cases)
            {
                total++;
                PluginManifest? m = PluginManifest.TryParse(text, out string code, out string detail);
                string expected = field + " 不能包含换行";
                if (m is not null || code != PluginErrors.ManifestInvalid || detail != expected)
                    failures.Add($"{field}/{label}: m={(m is null ? "null" : "非null")} code={code} detail=[{detail}]");
            }
        }
        r.AddTrue($"L1-01 8 个字段 × 7 种换行中段含换行 → 清单解析一律 null + E102「字段 不能包含换行」（共 {total} 例）",
            failures.Count == 0, failures.Count == 0 ? $"{total} 例全拒" : "失败:" + string.Join(" ; ", failures.Take(6)));

        // L1-02 version="1.0.0\n"（结尾换行）与开头换行
        Expect(r, "L1-02 version=\"1.0.0\\n\" 结尾换行", Json(version: Q("1.0.0\n")), PluginErrors.ManifestInvalid, "version 不能包含换行");
        Expect(r, "L1-01 version 开头换行", Json(version: Q("\n1.0.0")), PluginErrors.ManifestInvalid, "version 不能包含换行");
        Expect(r, "L1-01 name 结尾换行", Json(name: Q("名称\n")), PluginErrors.ManifestInvalid, "name 不能包含换行");
        Expect(r, "L1-01 zxm 开头换行", Json(zxm: Q("\r\n>=0.5.0")), PluginErrors.ManifestInvalid, "zxm 不能包含换行");

        // 第二项零基下标 [1]
        Expect(r, "L1-01 files[1].path 换行带零基下标", Json(files: "[{\"path\":\"main.cs\"},{\"path\":" + Q("b\nc.cs") + "}]"),
            PluginErrors.ManifestInvalid, "files[1].path 不能包含换行");
        Expect(r, "L1-01 files[1].desc 换行带零基下标", Json(files: "[{\"path\":\"main.cs\"},{\"path\":\"b.cs\",\"desc\":" + Q("d\r\ne") + "}]"),
            PluginErrors.ManifestInvalid, "files[1].desc 不能包含换行");
        Expect(r, "L1-01 requires[1].id 换行带零基下标", Json(requires: "[{\"id\":\"demo_plugin\",\"version\":\"1.0.0\"},{\"id\":" + Q("x\ny") + ",\"version\":\"1.0.0\"}]"),
            PluginErrors.ManifestInvalid, "requires[1].id 不能包含换行");
        Expect(r, "L1-01 requires[1].version 换行带零基下标", Json(requires: "[{\"id\":\"demo_plugin\",\"version\":\"1.0.0\"},{\"id\":\"demo_plugin\",\"version\":" + Q("1\u20280") + "}]"),
            PluginErrors.ManifestInvalid, "requires[1].version 不能包含换行");

        // ---------- L1-03 合法保持 ----------
        Expect(r, "L1-03 zxm 区间写法 >=0.5.0 <1.0.0 仍通过", Json(zxm: "\">=0.5.0 <1.0.0\""), string.Empty, null);
        Expect(r, "L1-03 带空格简介仍通过", Json(description: Q("带 空格 的简介")), string.Empty, null);

        // ---------- L1-04 description 折叠正例 ----------
        var foldFails = new List<string>();
        foreach (var (label, br) in LineBreaks)
        {
            PluginManifest? m = PluginManifest.TryParse(Json(description: Q("简介甲" + br + "简介乙")), out string code, out string detail);
            if (m is null || m.Description != "简介甲 简介乙") foldFails.Add($"{label}: code={code} detail={detail} desc=[{m?.Description}]");
        }
        r.AddTrue("L1-04 description 含 7 种换行（CR/LF/CRLF/FF/NEL/LS/PS）各折叠为一个空格", foldFails.Count == 0,
            foldFails.Count == 0 ? "7 例全通过" : string.Join(" ; ", foldFails));
        PluginManifest? consecutive = PluginManifest.TryParse(Json(description: Q("甲\r\n\r\n乙")), out string cCode, out string cDetail);
        PluginManifest? consecutive2 = PluginManifest.TryParse(Json(description: Q("甲\n\n\n乙")), out _, out _);
        r.AddTrue("L1-04 连续换行折叠为一个空格（\\r\\n\\r\\n 与 \\n\\n\\n）",
            consecutive is not null && consecutive.Description == "甲 乙" && consecutive2 is not null && consecutive2.Description == "甲 乙",
            $"c1=[{consecutive?.Description}] c2=[{consecutive2?.Description}] {cCode} {cDetail}");
        string keep = "普通 空格\t制表 中文😀 结尾";
        PluginManifest? kept = PluginManifest.TryParse(Json(description: Q(keep)), out string kCode, out string kDetail);
        r.AddTrue("L1-04 description 里普通空格/制表符/中文/emoji 原样保留",
            kept is not null && kept.Description == keep, $"code={kCode} detail={kDetail} desc=[{kept?.Description}]");
        PluginManifest? withSpaces = PluginManifest.TryParse(Json(description: Q(" 前后空格保留 ")), out _, out _);
        r.AddTrue("L1-04 description 前后普通空格不被吞（未折叠路径原样）", withSpaces is not null && withSpaces.Description == " 前后空格保留 ",
            $"[{withSpaces?.Description}]");

        // ---------- L1-05 折叠后长度上限 500 ----------
        string z499 = new string('字', 499);
        PluginManifest? m499 = PluginManifest.TryParse(Json(description: Q(z499 + "\r\n")), out string code499, out string detail499);
        r.AddTrue("L1-05 499 汉字 + CRLF → 折叠后 500 字通过且长度 500",
            m499 is not null && m499.Description.Length == 500 && m499.Description == z499 + " ",
            $"code={code499} detail={detail499} len={m499?.Description.Length}");
        string z500 = new string('字', 500);
        Expect(r, "L1-05 500 汉字 + \\n → 折叠后 501 字拒绝", Json(description: Q(z500 + "\n")), PluginErrors.ManifestInvalid,
            "description 长度不能超过 500 字（当前 501 字）");
        PluginManifest? m500 = PluginManifest.TryParse(Json(description: Q(z500)), out string code500, out string detail500);
        r.AddTrue("L1-05 500 纯汉字通过且长度 500", m500 is not null && m500.Description.Length == 500, $"code={code500} detail={detail500} len={m500?.Description.Length}");
        Expect(r, "L1-05 501 纯汉字拒绝", Json(description: Q(new string('字', 501))), PluginErrors.ManifestInvalid,
            "description 长度不能超过 500 字（当前 501 字）");

        // ---------- L1-06 回显单行 ----------
        Expect(r, "L1-06 顶层未知键名含 \\n → Detail 单行含 ⏎", Json(extra: Q("bad\nkey") + ":1"), PluginErrors.ManifestInvalid,
            "不认识的字段：bad ⏎ key");
        Expect(r, "L1-06 顶层未知键名含 \\r\\n → Detail 单行含 ⏎", Json(extra: Q("bad\r\nkey") + ":1"), PluginErrors.ManifestInvalid,
            "不认识的字段：bad ⏎ key");
        Expect(r, "L1-06 files 未知键名含 \\n → Detail 单行含 ⏎", Json(files: "[{\"path\":\"main.cs\"," + Q("x\ny") + ":1}]"),
            PluginErrors.ManifestInvalid, "files 里不认识的字段：x ⏎ y");
        Expect(r, "L1-06 requires 未知键名含 \\r\\n → Detail 单行含 ⏎", Json(requires: "[{" + Q("k\r\nv") + ":1}]"),
            PluginErrors.ManifestInvalid, "requires 里不认识的字段：k ⏎ v");
        var own = new PluginGateResult();
        own.Fail("E101", "a\nb\r\nc");
        r.AddTrue("L1-06 Fail(\"E101\",\"a\\nb\\r\\nc\") Detail == \"a ⏎ b ⏎ c\"", own.Detail == "a ⏎ b ⏎ c", "[" + own.Detail + "]");
        Expect(r, "L1-06 非法版本值回显单行", Json(version: Q("1.0")), PluginErrors.ManifestInvalid,
            "version 必须是三段整数：0.3.1（当前 1.0）");

        // ---------- L1-08 主日志端到端：含换行未知键的清单走真实 PluginGate.Check + 失败日志 ----------
        string pkgDir = Path.Combine(root, "linebreak-pkg");
        Directory.CreateDirectory(pkgDir);
        File.WriteAllText(Path.Combine(pkgDir, "plugin.json"), Json(extra: Q("bad\nkey") + ":1"), _utf8NoBom);
        File.WriteAllText(Path.Combine(pkgDir, "main.cs"), ContractSource(), _utf8NoBom);
        PluginGateResult gate = PluginGate.Check(pkgDir, null);
        r.AddTrue("L1-08 真实目录包含换行未知键 → PluginGate.Check 回 E102 且 Detail 单行含 ⏎",
            gate.ErrorCode == PluginErrors.ManifestInvalid && gate.Detail == "不认识的字段：bad ⏎ key"
            && !gate.Detail.Contains('\r') && !gate.Detail.Contains('\n'),
            $"{gate.ErrorCode} [{gate.Detail}]");

        var sink = new GateSink();
        string output;
        Logger.AddSink(sink);
        try
        {
            TextWriter original = Console.Out;
            bool originalEcho = Logger.EchoToConsole;
            var writer = new StringWriter();
            try
            {
                Console.SetOut(writer);
                Logger.EchoToConsole = true;
                PluginCompiler.LogFailure(string.Empty, gate.ErrorCode, gate.Detail);
            }
            finally
            {
                Logger.EchoToConsole = originalEcho;
                Console.SetOut(original);
            }
            output = writer.ToString();
        }
        finally
        {
            Logger.RemoveSink(sink);
        }
        var records = sink.Snapshot();
        string[] outLines = output.Replace("\r", "").Split('\n');
        int hitLines = outLines.Count(l => l.Contains("不认识的字段", StringComparison.Ordinal));
        string? hit = outLines.FirstOrDefault(l => l.Contains("不认识的字段", StringComparison.Ordinal));
        bool consoleOk = hitLines == 1 && hit is not null && hit.Contains("编译失败 E102", StringComparison.Ordinal) && hit.Contains("bad ⏎ key", StringComparison.Ordinal);
        bool sinkOk = records.Length == 1 && records.All(x => !x.Message.Contains('\r') && !x.Message.Contains('\n') && x.Message.Contains("bad ⏎ key", StringComparison.Ordinal));
        r.AddTrue("L1-08 失败日志端到端：控制台只 1 条物理行、sink 每条记录无 CR/LF、含「bad ⏎ key」",
            consoleOk && sinkOk, $"consoleHitLines={hitLines} line=[{hit}] sinkCount={records.Length} sinkMsg=[{records.FirstOrDefault().Message}]");
    }
}
