using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ZincXManagerTests;

/// <summary>
/// 套件 52:config 模式设置六键(zxmmapi / zxmmtoken / plugin.deadloop / chatport / chatsecret / netcontrolsecret)。
/// <para>真起 ZXMS:config 模式里逐个设置六键,核对回执、落盘值、元数据保留、敏感值打码与明文检查。</para>
/// <para>zxmmapi 走接受矩阵(裸端口/主机:端口/裸主机/IPv4/[IPv6]/[IPv6]:port)与拒绝矩阵(保留原值、文件字节不变)。</para>
/// <para>异常面:缺参数、只读键、不存在键、重复覆盖、连发两条、config.ini.lock 被占用后恢复。</para>
/// <para>重启:假 TCP 接收端抓 [ZXMM] 专用通道地址与已连上日志;非空令牌收到 hello|令牌;留空令牌重启不发 hello。</para>
/// </summary>
public static class ConfigModeSixKeysSuite
{
    private const int CzPort = 21841;          // P1/P2/P3 的客户端接入端口(本套件专用)
    private const int ChatInitPort = 23141;    // 首次启动的聊天端口
    private const int ChatFinalPort = 23144;   // P1 结束前写入的聊天端口(P2/P3 用)
    private const int ChatBurst1 = 23145;      // 连发两条的第 1 条
    private const int ChatBurst2 = 23146;      // 连发两条的第 2 条
    private const string ZxmmPortText = "21200";
    private const string ZxmmNormalized = "127.0.0.1:21200";
    private const string ZxmmSeed = "127.0.0.1:21971";
    private const string ZxmmAlt = "127.0.0.1:21201";

    // 敏感值故意选成可区分的串,便于在输出/日志里做明文检查
    private const string Token = "TokA7x3k9Qm2";
    private const string Chat16 = "ChatSecret16Qa!9";                 // 16 字符(下限,接受)
    private const string Chat15 = "ChatSecret15Qa!";                  // 15 字符(拒)
    private const string Net32 = "NetCtlSecret32Qa!0123456789abcde";  // 32 字符(下限,接受)
    private const string Net31 = "NetCtlSecret31Qa!0123456789abcd";   // 31 字符(拒)
    private const string NewChat = "ChatSecret-New-QA-3f9a8b7c6d5e4f3021122334";
    private const string NewNet = "NetCtlSecret-New-QA-0123456789abcdef0123456789abcdef";

    private static readonly string[] SixKeys = { "zxmmapi", "zxmmtoken", "plugin.deadloop", "chatport", "chatsecret", "netcontrolsecret" };
    private static readonly string[] SecretValues = { Token, Chat16, Chat15, Net32, Net31, NewChat, NewNet };

    private static readonly Regex LogHead = new(@"^\[(?:Info|Warn|Warning|Error|Debug|Trace|Fatal)\] \[\d{2}:\d{2}:\d{2}\] \[([^\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex ConfigModeHead = new(@"^\[(?:Info|Warn|Warning|Error|Debug|Trace|Fatal)\] \[\d{2}:\d{2}:\d{2}\] \[ConfigMode/", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex ZxmsCommandsHead = new(@"^\[(?:Info|Warn|Warning|Error|Debug|Trace|Fatal)\] \[\d{2}:\d{2}:\d{2}\] \[ZxmsCommands/", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>跑一遍,结果追加到 <paramref name="results"/>。</summary>
    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs)
    {
        var r = new SuiteResult { Name = "52 config 模式设置六键(zxmmapi / zxmmtoken / plugin.deadloop / chatport / chatsecret / netcontrolsecret)" };
        results.Add(r);

        // 并行还有别的任务在跑测试:单实例保护用环境变量绕过,结束后还原
        var oldNoSingle = Environment.GetEnvironmentVariable("ZXM_NO_SINGLE_INSTANCE");
        Environment.SetEnvironmentVariable("ZXM_NO_SINGLE_INSTANCE", "1");
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "config-sixkeys"));
            var exe = Path.Combine(dir, "ZincXManagerServer.exe");
            var configPath = Path.Combine(dir, "config.ini");

            var tails = await Phase1Async(r, exe, dir, configPath);
            if (tails is null) { return; }
            await RestartAsync(r, exe, dir, configPath, tails);
        }
        catch (Exception ex)
        {
            r.Fatal = "六键套件:" + ex.Message;
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZXM_NO_SINGLE_INSTANCE", oldNoSingle);
        }
    }

    // ===================== P1:正常 + 异常(单进程) =====================

    private static async Task<Dictionary<string, string>?> Phase1Async(SuiteResult r, string exe, string dir, string configPath)
    {
        var secretBodies = new StringBuilder();   // 令牌/密钥命令与 #list 的非回显输出
        void Record(string slice) => secretBodies.Append(NonEchoLines(slice)).Append('\n');

        Dictionary<string, string>? tails = null;
        using (var ms = Svc.Start(exe, dir, Ini()))
        {
            var up = ms.WaitPort(CzPort);
            r.Add("P1 启动:ZXMS 监听 " + CzPort, up, up ? "" : Svc.LastLines(ms, 12));
            if (!up) { r.Note(Svc.LastLines(ms, 15)); return null; }

            var ready = WaitFor(() => ms.Out.Contains("启动成功", StringComparison.Ordinal), 8000);
            r.Add("P1 启动:命令监听就绪(启动成功)", ready, ready ? "" : Svc.LastLines(ms, 8));
            if (!ready) { return null; }

            // ---------- 基线:六键存在且自带元数据 ----------
            var baseLines = SixKeys.ToDictionary(k => k, k => RawLine(configPath, k) ?? "");
            var missing = SixKeys.Where(k => baseLines[k].Length == 0).ToList();
            r.Add("P1 基线:config.ini 六键齐全(启动自动补全)", missing.Count == 0,
                missing.Count == 0 ? "6/6" : "缺:" + string.Join(",", missing));
            if (missing.Count > 0) { return null; }

            tails = SixKeys.ToDictionary(k => k, k => MetaTail(baseLines[k], k));
            r.Add("P1 基线:六键均带元数据(&中文名/%范围/说明)", tails.Values.All(t => t.Length > 0),
                string.Join(" | ", SixKeys.Select(k => k + "=>" + tails[k].Trim())));
            var seedLine = baseLines["zxmmapi"];
            r.Add("P1 基线:zxmmapi 初始值为预设旧值 " + ZxmmSeed + "(用于验证真正改写)", ValueOf(seedLine, "zxmmapi") == ZxmmSeed,
                "line=" + seedLine);

            // ---------- 易用性观察:正常 help 里有 config 入口 ----------
            var helpSlice = SendAndCapture(ms, "help", s => s.Contains("输入 help <命令> 查看具体用法", StringComparison.Ordinal), out var helpOk);
            r.Add("易用性:正常 help 列出 config 入口(不用记路径)", helpOk && helpSlice.Contains("config", StringComparison.Ordinal),
                helpOk ? "help 命中 config" : "8 秒没抓到 help");

            // ---------- 乱序:未进 config 就发设置命令,不应写盘 ----------
            var before = ReadBytesShared(configPath);
            var s0 = ms.Out.Length;
            ms.SendCmd("zxmmapi " + ZxmmPortText);
            Thread.Sleep(1200);
            var preSlice = ms.Out.Length >= s0 ? ms.Out[s0..] : "";
            var preSame = ReadBytesShared(configPath).SequenceEqual(before);
            var preNoReply = ReplyAfterEcho(preSlice, "zxmmapi " + ZxmmPortText, "ConfigMode").Length == 0;
            r.Add("乱序:未进 config 直接输入 zxmmapi 21200 → 不写盘、不走配置回执", preSame && preNoReply,
                $"bytesSame={preSame} configReply={preNoReply} slice=[{FirstLine(preSlice.Trim())}]");

            // ---------- 进入 config 模式 ----------
            var enterSlice = SendAndCapture(ms, "config", s => s.Contains("已进入配置模式", StringComparison.Ordinal) && ConfigModeHead.IsMatch(s), out var enterOk);
            var enterBody = ReplyAfterEcho(enterSlice, "config", "ConfigMode");
            r.Add("正常:config 一次进入配置模式并打出配置表",
                enterOk && enterBody.Contains("已进入配置模式:输入 <键名|中文名> <键值> 修改,输入 exitc 退出", StringComparison.Ordinal)
                && enterBody.Contains("---zxmm---", StringComparison.Ordinal) && enterBody.Contains("zxmmapi", StringComparison.Ordinal),
                enterOk ? "首行=" + FirstLine(enterBody) : "8 秒没进入:" + Svc.LastLines(ms, 8));
            if (!enterOk) { return null; }

            // ---------- A:zxmmapi 21200 一次成功 ----------
            const string Acmd = "zxmmapi " + ZxmmPortText;
            var aSlice = SendConfig(ms, Acmd);
            var aReply = ReplyAfterEcho(aSlice, Acmd, "ConfigMode");
            r.Add("A 正常:zxmmapi 21200 一次成功,回执等于约定文本", aReply == "zxmmapi(ZXMM 接口地址)已设置为 " + ZxmmNormalized,
                "reply=" + aReply);
            r.Add("A 正常:回执无「设置失败」", !aSlice.Contains("设置失败", StringComparison.Ordinal),
                "contains=" + aSlice.Contains("设置失败", StringComparison.Ordinal));
            r.Add("A 正常:日志含「接口地址已写进 config = 127.0.0.1:21200，重启 ZXMS 后生效」",
                aSlice.Contains("[Program/CommandListener] [ZXMM] 接口地址已写进 config = " + ZxmmNormalized + "，重启 ZXMS 后生效", StringComparison.Ordinal),
                aSlice.Contains("重启 ZXMS 后生效", StringComparison.Ordinal) ? "hasRestartLog=True" : "缺重启日志:" + FirstLine(aSlice));
            var aLine = RawLine(configPath, "zxmmapi") ?? "";
            r.Add("A 正常:写盘 zxmmapi=127.0.0.1:21200 且保留 &ZXMM 接口地址 %string",
                aLine == "zxmmapi=" + ZxmmNormalized + " &ZXMM 接口地址 %string", "line=" + aLine);

            // ---------- B:zxmmapi 接受矩阵(写回规范化值 + 元数据) ----------
            var accept = new (string Input, string Expect)[]
            {
                ("0080", "127.0.0.1:80"),
                ("1", "127.0.0.1:1"),
                ("65535", "127.0.0.1:65535"),
                ("127.0.0.1:21200", "127.0.0.1:21200"),
                ("localhost:21299", "localhost:21299"),
                ("example.com", "example.com"),
                ("10.1.2.3", "10.1.2.3"),
                ("10.1.2.3:21201", "10.1.2.3:21201"),
                ("[::1]", "[::1]"),
                ("[::1]:21200", "[::1]:21200"),
                ("[2001:db8::1]", "[2001:db8::1]"),
                ("[2001:db8::1]:22000", "[2001:db8::1]:22000"),
            };
            foreach (var (input, expect) in accept)
            {
                var cmd = "zxmmapi " + input;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "zxmmapi") ?? "";
                var value = ValueOf(line, "zxmmapi");
                var count = CountLinesWithKey(configPath, "zxmmapi");
                var logOk = slice.Contains("[Program/CommandListener] [ZXMM] 接口地址已写进 config = " + expect + "，重启 ZXMS 后生效", StringComparison.Ordinal);
                var ok = reply == "zxmmapi(ZXMM 接口地址)已设置为 " + expect && !slice.Contains("设置失败", StringComparison.Ordinal)
                         && logOk && value == expect && MetaTail(line, "zxmmapi") == tails["zxmmapi"] && count == 1;
                r.Add("zxmmapi 接受 " + input + " → " + expect + "(回执/日志/写盘/单行/元数据)", ok,
                    ok ? "" : $"reply={reply} value={value} logOk={logOk} count={count} line=[{line}]");
            }

            // ---------- B:zxmmapi 拒绝矩阵(保留原值 + 文件字节不变) ----------
            var beforeMatrix = ReadBytesShared(configPath);
            var matrixValue = ValueOf(RawLine(configPath, "zxmmapi") ?? "", "zxmmapi");
            const string ZxmmFormatError = "要填 地址:端口(如 127.0.0.1:21200)、主机名或只填端口";
            var reject = new List<(string Label, string Input)>
            {
                ("http://a", "http://a"),
                ("127.0.0.1:abc", "127.0.0.1:abc"),
                (":21200(缺主机)", ":21200"),
                ("host:(缺端口)", "host:"),
                ("a:b(非数字端口)", "a:b"),
                ("端口 0", "0"),
                ("端口 65536", "65536"),
                ("[::1(缺右括号)", "[::1"),
                ("[::1]x(尾随字)", "[::1]x"),
                ("[::1]:(缺端口)", "[::1]:"),
                ("[::1]:abc", "[::1]:abc"),
                ("[](空 IPv6)", "[]"),
                ("裸 IPv6 ::1", "::1"),
                ("裸 IPv6 ::1:21200", "::1:21200"),
                ("裸 IPv6 2001:db8::1:21200", "2001:db8::1:21200"),
                ("裸 IPv6 fe80::1:21200", "fe80::1:21200"),
                ("[127.0.0.1]:21200(方括号里 IPv4)", "[127.0.0.1]:21200"),
                ("负数端口 -1", "-1"),
                ("竖线特殊字符 host:21200|x", "host:21200|x"),
                ("中文主机名 本地主机:21200", "本地主机:21200"),
                ("地址内含空格 127.0.0.1: 21200", "127.0.0.1: 21200"),
                ("超长主机名 254 字符", new string('a', 254)),
            };
            foreach (var (label, input) in reject)
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "zxmmapi " + input;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "zxmmapi") ?? "";
                var value = ValueOf(line, "zxmmapi");
                var same = ReadBytesShared(configPath).SequenceEqual(snap);
                var noWriteLog = !slice.Contains("接口地址已写进 config", StringComparison.Ordinal) && !slice.Contains("已设置为", StringComparison.Ordinal);
                var ok = reply == "zxmmapi(ZXMM 接口地址)设置失败:" + ZxmmFormatError && same && noWriteLog && value == matrixValue;
                r.Add("zxmmapi 拒绝 [" + label + "] → 设置失败且值/文件不变", ok,
                    ok ? "" : $"reply={reply} same={same} noWriteLog={noWriteLog} value={value}");
            }
            r.Add("zxmmapi 全部拒绝后 config.ini 与矩阵前字节一致", ReadBytesShared(configPath).SequenceEqual(beforeMatrix),
                "bytes=" + ReadBytesShared(configPath).Length);

            // ---------- B:zxmmtoken ----------
            {
                var cmd = "zxmmtoken " + Token;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "zxmmtoken") ?? "";
                r.Add("zxmmtoken 非空可设:回执打码 ******、日志有重启提示、写盘真实值且元数据保留",
                    reply == "zxmmtoken(ZXMM 令牌)已设置为 ******" && !slice.Contains("设置失败", StringComparison.Ordinal)
                    && slice.Contains("[Program/CommandListener] [ZXMM] 令牌已写进 config，重启 ZXMS 后生效", StringComparison.Ordinal)
                    && ValueOf(line, "zxmmtoken") == Token && MetaTail(line, "zxmmtoken") == tails["zxmmtoken"],
                    $"reply={reply} line={line}");
                r.Add("zxmmtoken 非空设置:非回显输出不含令牌明文", !NonEchoLines(slice).Contains(Token, StringComparison.Ordinal), "");
            }
            {
                foreach (var bad in new[] { ("含空格 abc def", "abc def"), ("含竖线 bad|pipe", "bad|pipe") })
                {
                    var snap = ReadBytesShared(configPath);
                    var cmd = "zxmmtoken " + bad.Item2;
                    var slice = SendConfig(ms, cmd); Record(slice);
                    var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                    var line = RawLine(configPath, "zxmmtoken") ?? "";
                    var ok = reply == "zxmmtoken(ZXMM 令牌)设置失败:令牌不能含空格或 | 符号"
                             && ReadBytesShared(configPath).SequenceEqual(snap)
                             && ValueOf(line, "zxmmtoken") == Token
                             && !slice.Contains("已设置为", StringComparison.Ordinal) && !slice.Contains("令牌已写进 config", StringComparison.Ordinal);
                    r.Add("zxmmtoken 拒绝[" + bad.Item1 + "] → 设置失败、原值/文件不变", ok,
                        ok ? "" : $"reply={reply} line=[{line}]");
                }
            }
            {
                var cmd = "zxmmtoken";
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "zxmmtoken") ?? "";
                r.Add("zxmmtoken 留空可设:回执「已设置为 空」、文件 zxmmtoken=、元数据保留",
                    reply == "zxmmtoken(ZXMM 令牌)已设置为 空" && !slice.Contains("设置失败", StringComparison.Ordinal)
                    && ValueOf(line, "zxmmtoken") == "" && line == "zxmmtoken= &ZXMM 令牌 %string" && MetaTail(line, "zxmmtoken") == tails["zxmmtoken"],
                    $"reply={reply} line=[{line}]");
            }

            // ---------- B:plugin.deadloop ----------
            foreach (var (input, expect) in new[] { ("ENTER", "enter"), ("Whole", "whole"), ("eNtEr", "enter") })
            {
                var cmd = "plugin.deadloop " + input;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "plugin.deadloop") ?? "";
                var ok = reply == "plugin.deadloop(死循环检测范围)已设置为 " + expect
                         && slice.Contains("[Program/CommandListener] [插件] 死循环检测范围已写进 config = " + expect + "，重启 ZXMS 后生效", StringComparison.Ordinal)
                         && ValueOf(line, "plugin.deadloop") == expect && MetaTail(line, "plugin.deadloop") == tails["plugin.deadloop"];
                r.Add("plugin.deadloop 接受 " + input + " → 写盘小写 " + expect + "、回执/日志/元数据齐全", ok,
                    ok ? "" : $"reply={reply} line=[{line}]");
            }
            foreach (var bad in new[] { "abc", "enterx", "全部" })
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "plugin.deadloop " + bad;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "plugin.deadloop") ?? "";
                var ok = reply == "plugin.deadloop(死循环检测范围)设置失败:只能填 whole(全文扫)或 enter(只扫 Enter 方法体)"
                         && ReadBytesShared(configPath).SequenceEqual(snap) && ValueOf(line, "plugin.deadloop") == "enter"
                         && !slice.Contains("已写进 config", StringComparison.Ordinal);
                r.Add("plugin.deadloop 拒绝[" + bad + "] → 设置失败、原值/文件不变", ok, ok ? "" : $"reply={reply} line=[{line}]");
            }

            // ---------- B:chatport ----------
            foreach (var port in new[] { 1, 65535, 23142, 23143 })
            {
                var cmd = "chatport " + port;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatport") ?? "";
                var ok = reply == "chatport(聊天端口)已设置为 " + port
                         && slice.Contains("[Program/CommandListener] [聊天] 端口已写进 config = " + port + "，重启 ZXMS 后生效", StringComparison.Ordinal)
                         && ValueOf(line, "chatport") == port.ToString() && MetaTail(line, "chatport") == tails["chatport"];
                r.Add("chatport 接受 " + port + "(回执/日志/写盘/元数据)", ok, ok ? "" : $"reply={reply} line=[{line}]");
            }
            {
                var line = RawLine(configPath, "chatport") ?? "";
                r.Add("重复设置 chatport:最终落盘为最新值 23143(覆盖 23142),文件内只一行",
                    ValueOf(line, "chatport") == "23143" && CountLinesWithKey(configPath, "chatport") == 1, "line=[" + line + "]");
            }
            const string ChatPortRangeError = "聊天端口要 1-65535 的整数";
            foreach (var bad in new[] { "0", "65536", "abc", "-1", "12.5", "中文", "999999999999999999999" })
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "chatport " + bad;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatport") ?? "";
                var ok = reply == "chatport(聊天端口)设置失败:" + ChatPortRangeError
                         && ReadBytesShared(configPath).SequenceEqual(snap) && ValueOf(line, "chatport") == "23143"
                         && !slice.Contains("已设置为", StringComparison.Ordinal) && !slice.Contains("端口已写进 config", StringComparison.Ordinal);
                r.Add("chatport 拒绝[" + bad + "] → 设置失败、原值/文件不变", ok, ok ? "" : $"reply={reply} line=[{line}]");
            }
            {
                var cmd = "chatport " + ChatFinalPort;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatport") ?? "";
                r.Add("chatport 写入 P2/P3 使用端口 " + ChatFinalPort + " 成功", reply == "chatport(聊天端口)已设置为 " + ChatFinalPort
                    && ValueOf(line, "chatport") == ChatFinalPort.ToString(), $"reply={reply} line=[{line}]");
            }

            // ---------- B:chatsecret / netcontrolsecret ----------
            {
                var cmd = "chatsecret " + Chat16;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatsecret") ?? "";
                r.Add("chatsecret 16 字符(下限)接受:回执打码 ******、写盘真实值、元数据保留",
                    reply == "chatsecret(聊天密钥)已设置为 ******" && !slice.Contains("设置失败", StringComparison.Ordinal)
                    && slice.Contains("[Program/CommandListener] [聊天] 聊天密钥已写进 config，重启 ZXMS 后生效", StringComparison.Ordinal)
                    && ValueOf(line, "chatsecret") == Chat16 && MetaTail(line, "chatsecret") == tails["chatsecret"],
                    $"reply={reply} line=[{line}]");
            }
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "chatsecret " + Chat15;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatsecret") ?? "";
                var ok = reply == "chatsecret(聊天密钥)设置失败:至少 16 个字符" && ReadBytesShared(configPath).SequenceEqual(snap)
                         && ValueOf(line, "chatsecret") == Chat16 && !slice.Contains("已写进 config", StringComparison.Ordinal);
                r.Add("chatsecret 15 字符(差 1)被拒 → 提示至少 16 个字符、原值/文件不变", ok, ok ? "" : $"reply={reply}");
            }
            {
                var cmd = "chatsecret " + NewChat;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatsecret") ?? "";
                r.Add("chatsecret 新值(≥32)接受:回执打码、非回显输出无明文、写盘真实值",
                    reply == "chatsecret(聊天密钥)已设置为 ******" && ValueOf(line, "chatsecret") == NewChat
                    && MetaTail(line, "chatsecret") == tails["chatsecret"]
                    && !NonEchoLines(slice).Contains(NewChat, StringComparison.Ordinal),
                    $"reply={reply} lineValue={ValueOf(line, "chatsecret").Length}chars");
            }
            {
                var cmd = "netcontrolsecret " + Net32;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "netcontrolsecret") ?? "";
                r.Add("netcontrolsecret 32 字符(下限)接受:回执打码 ******、写盘真实值、元数据保留",
                    reply == "netcontrolsecret(控制口密钥)已设置为 ******" && !slice.Contains("设置失败", StringComparison.Ordinal)
                    && slice.Contains("[Program/CommandListener] [聊天] 控制口密钥已写进 config，重启 ZXMS 后生效", StringComparison.Ordinal)
                    && ValueOf(line, "netcontrolsecret") == Net32 && MetaTail(line, "netcontrolsecret") == tails["netcontrolsecret"],
                    $"reply={reply} lineValue={ValueOf(line, "netcontrolsecret").Length}chars");
            }
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "netcontrolsecret " + Net31;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "netcontrolsecret") ?? "";
                var ok = reply == "netcontrolsecret(控制口密钥)设置失败:至少 32 个字符" && ReadBytesShared(configPath).SequenceEqual(snap)
                         && ValueOf(line, "netcontrolsecret") == Net32;
                r.Add("netcontrolsecret 31 字符(差 1)被拒 → 提示至少 32 个字符、原值/文件不变", ok, ok ? "" : $"reply={reply}");
            }
            {
                var cmd = "netcontrolsecret " + NewNet;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "netcontrolsecret") ?? "";
                r.Add("netcontrolsecret 新值(≥32)接受:回执打码、非回显输出无明文、写盘真实值",
                    reply == "netcontrolsecret(控制口密钥)已设置为 ******" && ValueOf(line, "netcontrolsecret") == NewNet
                    && MetaTail(line, "netcontrolsecret") == tails["netcontrolsecret"]
                    && !NonEchoLines(slice).Contains(NewNet, StringComparison.Ordinal),
                    $"reply={reply} lineValue={ValueOf(line, "netcontrolsecret").Length}chars");
            }
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "netcontrolsecret " + NewChat;   // 等于当前 chatsecret
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "netcontrolsecret") ?? "";
                var ok = reply == "netcontrolsecret(控制口密钥)设置失败:不能与聊天密钥相同，请换一个"
                         && ReadBytesShared(configPath).SequenceEqual(snap) && ValueOf(line, "netcontrolsecret") == NewNet
                         && !NonEchoLines(slice).Contains(NewChat, StringComparison.Ordinal);
                r.Add("netcontrolsecret 等于当前 chatsecret → 被拒、文件不变、失败回执/非回显输出无明文", ok, ok ? "" : $"reply={reply}");
            }
            {
                var snap = ReadBytesShared(configPath);
                var cmd = "chatsecret " + NewNet;          // 等于当前 netcontrolsecret
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "chatsecret") ?? "";
                var ok = reply == "chatsecret(聊天密钥)设置失败:不能与控制口密钥相同，请换一个"
                         && ReadBytesShared(configPath).SequenceEqual(snap) && ValueOf(line, "chatsecret") == NewChat
                         && !NonEchoLines(slice).Contains(NewNet, StringComparison.Ordinal);
                r.Add("chatsecret 等于当前 netcontrolsecret → 被拒、文件不变、失败回执/非回显输出无明文", ok, ok ? "" : $"reply={reply}");
            }

            // ---------- C:缺参数(空值只有 zxmmtoken 允许) ----------
            foreach (var key in new[] { "zxmmapi", "chatport", "plugin.deadloop", "chatsecret", "netcontrolsecret" })
            {
                var snap = ReadBytesShared(configPath);
                var slice = SendConfig(ms, key);
                var reply = ReplyAfterEcho(slice, key, "ConfigMode");
                var ok = reply == "配置模式用法:<键名|中文名> <键值>;输入 exitc 退出"
                         && ReadBytesShared(configPath).SequenceEqual(snap)
                         && !slice.Contains("已设置为", StringComparison.Ordinal) && !slice.Contains("写进 config", StringComparison.Ordinal);
                r.Add("缺参数:" + key + " 无值被拒且不改文件", ok, ok ? "" : $"reply={reply}");
            }

            // ---------- C:只读键仍拒绝 ----------
            foreach (var (cmd, expect) in new[]
            {
                ("ozname QA-RO", "ozname(官方端名称)是只读项,不能改"),
                ("servercode QA-RO", "servercode(服务端码)是只读项,不能改"),
                ("configver 9", "configver(配置版本)是只读项,不能改"),
            })
            {
                var snap = ReadBytesShared(configPath);
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var ok = reply == expect && ReadBytesShared(configPath).SequenceEqual(snap)
                         && !slice.Contains("已设置为", StringComparison.Ordinal) && !slice.Contains("写进 config", StringComparison.Ordinal);
                r.Add("只读键:" + cmd.Split(' ')[0] + " 仍被拒、文件字节不变", ok, ok ? "" : $"reply={reply}");
            }

            // ---------- C:不存在键仍拒绝(不能新增) ----------
            {
                var snap = ReadBytesShared(configPath);
                const string Cmd = "nosuchkey 123";
                var slice = SendConfig(ms, Cmd);
                var reply = ReplyAfterEcho(slice, Cmd, "ConfigMode");
                var text = ReadTextShared(configPath);
                var ok = reply == "没有这个配置项:nosuchkey(只能改表里已有的,不能新增;输入 exitc 退出后可看配置表)"
                         && ReadBytesShared(configPath).SequenceEqual(snap) && !text.Contains("nosuchkey", StringComparison.Ordinal);
                r.Add("不存在键 nosuchkey 被拒、不写盘、文件里没有新增该键", ok, ok ? "" : $"reply={reply}");
            }

            // ---------- 乱序:exitc 后设置不生效,重新 config 后可继续 ----------
            {
                const string ExitCmd = "exitc";
                var exitSlice = SendAndCapture(ms, ExitCmd, s => s.Contains("已退出配置模式", StringComparison.Ordinal) && ConfigModeHead.IsMatch(s), out var exitOk);
                var exitReply = ReplyAfterEcho(exitSlice, ExitCmd, "ConfigMode");
                r.Add("中途退出:exitc 回到命令模式", exitOk && exitReply == "已退出配置模式,回到正常命令模式", "reply=" + exitReply);

                var snap = ReadBytesShared(configPath);
                var valueBefore = ValueOf(RawLine(configPath, "chatport") ?? "", "chatport");
                var s1 = ms.Out.Length;
                ms.SendCmd("chatport 23150");
                Thread.Sleep(1200);
                var o1 = ms.Out.Length >= s1 ? ms.Out[s1..] : "";
                var afterExitOk = ReadBytesShared(configPath).SequenceEqual(snap)
                                   && ValueOf(RawLine(configPath, "chatport") ?? "", "chatport") == valueBefore
                                   && ReplyAfterEcho(o1, "chatport 23150", "ConfigMode").Length == 0;
                r.Add("乱序:exitc 后直接输入 chatport 23150 → 不写盘、不走配置回执", afterExitOk,
                    $"bytesSame={ReadBytesShared(configPath).SequenceEqual(snap)} slice=[{FirstLine(o1.Trim())}]");

                var reenter = SendAndCapture(ms, "config", s => s.Contains("已进入配置模式", StringComparison.Ordinal) && ConfigModeHead.IsMatch(s), out var reenterOk);
                r.Add("乱序:重新输入 config 可再次进入配置模式", reenterOk, reenterOk ? "" : Svc.LastLines(ms, 6));
                if (!reenterOk) { return null; }
            }

            // ---------- C:环境异常 —— config.ini.lock 被占用 ----------
            {
                var lockPath = configPath + ".lock";
                var snap = ReadBytesShared(configPath);
                var currentZxmm = ValueOf(RawLine(configPath, "zxmmapi") ?? "", "zxmmapi");
                FileStream? gate = null;
                bool failedProperly; long elapsed;
                string reply;
                try
                {
                    gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var cmd = "zxmmapi " + ZxmmAlt;
                    var sw = Stopwatch.StartNew();
                    var slice = SendConfig(ms, cmd, 9000);
                    elapsed = sw.ElapsedMilliseconds;
                    reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                    failedProperly = reply == "zxmmapi(ZXMM 接口地址)设置失败:保存失败，请检查写入权限或值里的字符"
                                     && ReadBytesShared(configPath).SequenceEqual(snap)
                                     && ValueOf(RawLine(configPath, "zxmmapi") ?? "", "zxmmapi") == currentZxmm
                                     && slice.Contains("[Program/CommandListener] [配置] 写入失败，键 zxmmapi", StringComparison.Ordinal);
                }
                finally { gate?.Dispose(); }

                r.Add("环境异常:config.ini.lock 被占用 → 设置失败并明说保存失败、进程不崩、配置字节不变", failedProperly,
                    failedProperly ? "" : $"reply={reply} alive={!ms.Proc.HasExited} line=[{RawLine(configPath, "zxmmapi")}]");
                r.Add("环境异常:锁占用时等待 ZFile 锁超时后返回(不小于 1.5s 且小于 8s),不无限卡住", elapsed >= 1500 && elapsed < 8000,
                    "elapsed=" + elapsed + "ms");

                var retryCmd = "zxmmapi " + ZxmmAlt;
                var retrySlice = SendConfig(ms, retryCmd);
                var retryReply = ReplyAfterEcho(retrySlice, retryCmd, "ConfigMode");
                var retryLine = RawLine(configPath, "zxmmapi") ?? "";
                r.Add("环境异常恢复:释放锁后同一命令重试成功(127.0.0.1:21201)",
                    retryReply == "zxmmapi(ZXMM 接口地址)已设置为 " + ZxmmAlt && ValueOf(retryLine, "zxmmapi") == ZxmmAlt,
                    $"reply={retryReply} line=[{retryLine}]");
            }

            // ---------- 连发两条:重复设置同一键(不等待中间回执) ----------
            {
                var s2 = ms.Out.Length;
                ms.SendCmd("chatport " + ChatBurst1);
                ms.SendCmd("chatport " + ChatBurst2);
                var both = WaitFor(() => CountOccurrences(ms.Out[s2..], "chatport(聊天端口)已设置为") >= 2, 8000);
                Thread.Sleep(400);
                var burstSlice = ms.Out[s2..];
                var reply1 = ReplyAfterEcho(burstSlice, "chatport " + ChatBurst1, "ConfigMode");
                var reply2 = ReplyAfterEcho(burstSlice, "chatport " + ChatBurst2, "ConfigMode");
                var value = ValueOf(RawLine(configPath, "chatport") ?? "", "chatport");
                var ok = both && reply1 == "chatport(聊天端口)已设置为 " + ChatBurst1 && reply2 == "chatport(聊天端口)已设置为 " + ChatBurst2
                         && value == ChatBurst2.ToString() && CountLinesWithKey(configPath, "chatport") == 1;
                r.Add("连发两条设置 chatport(23145 → 23146):两条都成功、最终值被第二条覆盖、文件单行", ok,
                    $"both={both} reply1={reply1} reply2={reply2} file={value}");
            }

            // ---------- 终态准备:恢复各键为 P2/P3 要用的值 ----------
            {
                var cmd = "chatport " + ChatFinalPort;
                SendConfig(ms, cmd);
            }
            {
                var cmd = "zxmmapi " + ZxmmPortText;
                var slice = SendConfig(ms, cmd);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                var line = RawLine(configPath, "zxmmapi") ?? "";
                r.Add("重复设置 zxmmapi 21200:再次成功、写回 127.0.0.1:21200、仅一行且元数据不变",
                    reply == "zxmmapi(ZXMM 接口地址)已设置为 " + ZxmmNormalized && ValueOf(line, "zxmmapi") == ZxmmNormalized
                    && CountLinesWithKey(configPath, "zxmmapi") == 1 && MetaTail(line, "zxmmapi") == tails["zxmmapi"],
                    $"reply={reply} line=[{line}]");
            }
            {
                var cmd = "zxmmtoken " + Token;
                var slice = SendConfig(ms, cmd); Record(slice);
                var reply = ReplyAfterEcho(slice, cmd, "ConfigMode");
                r.Add("zxmmtoken 恢复为非空(供重启 hello 检查)", reply == "zxmmtoken(ZXMM 令牌)已设置为 ******", "reply=" + reply);
            }

            // ---------- #list:六键显示规范化值与打码 ----------
            {
                var listSlice = SendAndCapture(ms, "#list", s => ZxmsCommandsHead.IsMatch(s), out var listOk);
                Record(listSlice);
                var listBody = ReplyAfterEcho(listSlice, "#list", "ZxmsCommands");
                var expected = new Dictionary<string, string>
                {
                    ["zxmmapi"] = ZxmmNormalized,
                    ["zxmmtoken"] = "******",
                    ["plugin.deadloop"] = "enter",
                    ["chatport"] = ChatFinalPort.ToString(),
                    ["chatsecret"] = "******",
                    ["netcontrolsecret"] = "******",
                };
                var bad = new List<string>();
                foreach (var kv in expected)
                {
                    var got = ListRowValue(listBody, kv.Key);
                    if (got != kv.Value) { bad.Add(kv.Key + " got=" + (got ?? "<无>") + " expect=" + kv.Value); }
                }
                r.Add("#list 六键显示:zxmmapi/chatport/plugin.deadloop 为规范化值,三个敏感键均 ******",
                    listOk && bad.Count == 0, listOk ? (bad.Count == 0 ? "6/6" : string.Join("; ", bad)) : "8 秒没抓到 #list:" + Svc.LastLines(ms, 8));
            }

            // ---------- 全局明文检查:非回显输出(命令回执/日志/#list) ----------
            {
                var nonEcho = secretBodies.ToString();
                var leaked = SecretValues.Where(v => nonEcho.Contains(v, StringComparison.Ordinal)).ToList();
                r.Add("明文检查:令牌/密钥命令与 #list 的非回显输出不含 7 个敏感值(除既有 [ConfigSet] > 输入回显)",
                    leaked.Count == 0, leaked.Count == 0 ? "count=0" : "命中 " + leaked.Count + " 个:" + string.Join(",", leaked.Select(Mask)));
            }

            // ---------- 易用性观察:按表中中文名「ZXMM 接口地址」输入(含空格) ----------
            {
                var snap = ReadBytesShared(configPath);
                const string CnCmd = "ZXMM 接口地址 21200";
                var slice = SendConfig(ms, CnCmd);
                var reply = ReplyAfterEcho(slice, CnCmd, "ConfigMode");
                r.Add("易用性观察:按表中中文名「ZXMM 接口地址 21200」输入被当未知键(中文名含空格;键名写法正常,仅记录不阻断)",
                    reply.StartsWith("没有这个配置项:ZXMM", StringComparison.Ordinal) && ReadBytesShared(configPath).SequenceEqual(snap),
                    "reply=" + FirstLine(reply));
            }

            // ---------- 终态:六键值 + 元数据 ----------
            {
                var finalExpect = new Dictionary<string, string>
                {
                    ["zxmmapi"] = ZxmmNormalized,
                    ["zxmmtoken"] = Token,
                    ["plugin.deadloop"] = "enter",
                    ["chatport"] = ChatFinalPort.ToString(),
                    ["chatsecret"] = NewChat,
                    ["netcontrolsecret"] = NewNet,
                };
                var bad = new List<string>();
                foreach (var kv in finalExpect)
                {
                    var line = RawLine(configPath, kv.Key) ?? "";
                    if (ValueOf(line, kv.Key) != kv.Value) { bad.Add(kv.Key + " 值不符"); }
                    if (MetaTail(line, kv.Key) != tails[kv.Key]) { bad.Add(kv.Key + " 元数据变了"); }
                }
                r.Add("P1 终态:六键落盘值正确且元数据全部保留(供重启读取)", bad.Count == 0, bad.Count == 0 ? "6/6" : string.Join("; ", bad));
            }
        }

        // ---------- 进程已停止:查磁盘日志(除 [ConfigSet] > 回显行)是否泄漏明文 ----------
        {
            var logsDir = Path.Combine(dir, "logs");
            var files = Directory.Exists(logsDir) ? Directory.GetFiles(logsDir, "ZXMS*.log", SearchOption.AllDirectories) : Array.Empty<string>();
            var hits = new List<string>(); var echoLines = 0;
            foreach (var f in files)
            {
                var text = File.ReadAllText(f, Encoding.UTF8);
                foreach (var raw in text.Split('\n'))
                {
                    if (raw.Contains("[ConfigSet] > ", StringComparison.Ordinal)) { echoLines++; continue; }
                    if (SecretValues.Any(v => raw.Contains(v, StringComparison.Ordinal))) { hits.Add(Path.GetFileName(f)); }
                }
            }
            r.Add("明文检查:P1 磁盘日志(ZXMS*.log,除 [ConfigSet] > 回显行)不含 7 个敏感值",
                files.Length > 0 && echoLines > 0 && hits.Count == 0,
                $"files={files.Length} echoLines={echoLines} hits={(hits.Count == 0 ? "0" : string.Join(",", hits.Distinct()))}");
        }

        return tails;
    }

    // ===================== P2/P3:重启后读取生效 =====================

    private static async Task RestartAsync(SuiteResult r, string exe, string dir, string configPath, Dictionary<string, string> tails)
    {
        FakeZxmmSink sink;
        try
        {
            sink = new FakeZxmmSink(IPAddress.Loopback, int.Parse(ZxmmPortText));
        }
        catch (Exception ex)
        {
            r.Add("P2 假 ZXMM 接收端绑定 127.0.0.1:21200", false, ex.GetType().Name + ": " + ex.Message);
            r.Note("端口 21200 被占用,重启连接检查无法进行");
            return;
        }

        using (sink)
        {
            // ---------- P2:zxmmapi=127.0.0.1:21200 + zxmmtoken 非空 ----------
            using (var ms = Svc.Start(exe, dir, null))
            {
                var up = ms.WaitPort(CzPort);
                r.Add("P2 重启:ZXMS 监听 " + CzPort, up, up ? "" : Svc.LastLines(ms, 12));
                if (!up) { r.Note(Svc.LastLines(ms, 15)); return; }

                var addr = WaitFor(() => ms.Out.Contains("[ZXMM] 专用通道地址:" + ZxmmNormalized, StringComparison.Ordinal), 10000);
                r.Add("A 重启生效:启动日志读出 专用通道地址:127.0.0.1:21200(用新写盘的值)", addr,
                    addr ? "" : Svc.LastLines(ms, 12));

                var connected = WaitFor(() => ms.Out.Contains("[ZXMM] 专用通道已连上 " + ZxmmNormalized, StringComparison.Ordinal) && sink.Accepted >= 1, 10000);
                r.Add("A 重启生效:实际连上假 TCP 接收端 127.0.0.1:21200(新值用于连接)", connected,
                    $"accepted={sink.Accepted} sinkLines=[{string.Join(" | ", sink.Lines)}] tail={Svc.LastLines(ms, 4)}");

                var hello = WaitFor(() => sink.Lines.Any(l => l == "hello|" + Token), 5000);
                r.Add("zxmmtoken 非空:重启连上后向对端发 hello|令牌", hello,
                    "sinkLines=[" + string.Join(" | ", sink.Lines.Select(Mask)) + "]");

                r.Add("P2 非回显输出(含启动日志)不含令牌明文", !ms.Out.Contains(Token, StringComparison.Ordinal),
                    ms.Out.Contains(Token, StringComparison.Ordinal) ? "发现明文" : "count=0");

                var enterSlice = SendAndCapture(ms, "config", s => s.Contains("已进入配置模式", StringComparison.Ordinal) && ConfigModeHead.IsMatch(s), out var enterOk);
                r.Add("P2 config 再次进入配置模式", enterOk, enterOk ? "" : Svc.LastLines(ms, 6));
                if (enterOk)
                {
                    const string ClearCmd = "zxmmtoken";
                    var slice = SendConfig(ms, ClearCmd);
                    var reply = ReplyAfterEcho(slice, ClearCmd, "ConfigMode");
                    var line = RawLine(configPath, "zxmmtoken") ?? "";
                    r.Add("zxmmtoken 留空可设(P2):回执「已设置为 空」、写盘 zxmmtoken=、元数据保留",
                        reply == "zxmmtoken(ZXMM 令牌)已设置为 空" && !slice.Contains("设置失败", StringComparison.Ordinal)
                        && ValueOf(line, "zxmmtoken") == "" && MetaTail(line, "zxmmtoken") == tails["zxmmtoken"],
                        $"reply={reply} line=[{line}]");
                    r.Add("zxmmtoken 留空(P2):输出非回显部分不含令牌明文", !NonEchoLines(slice).Contains(Token, StringComparison.Ordinal), "");
                }
            }

            // ---------- 改前:P3 手工把 plugin.deadloop 写成非法值(保留元数据),验证启动按 whole ----------
            var raw = File.ReadAllText(configPath, Encoding.UTF8);
            var lines = raw.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var t = lines[i].TrimEnd('\r');
                if (!t.StartsWith("plugin.deadloop=", StringComparison.Ordinal)) { continue; }
                var cr = lines[i].EndsWith("\r", StringComparison.Ordinal) ? "\r" : "";
                lines[i] = "plugin.deadloop=bogus" + MetaTail(t, "plugin.deadloop") + cr;
            }
            File.WriteAllText(configPath, string.Join("\n", lines), new UTF8Encoding(false));
            var acceptedBefore = sink.Accepted;
            var linesBefore = sink.Lines.Length;

            // ---------- P3:zxmmtoken 为空,plugin.deadloop=bogus ----------
            using (var ms = Svc.Start(exe, dir, null))
            {
                var up = ms.WaitPort(CzPort);
                r.Add("P3 重启:ZXMS 监听 " + CzPort, up, up ? "" : Svc.LastLines(ms, 12));
                if (!up) { r.Note(Svc.LastLines(ms, 15)); return; }

                var addr = WaitFor(() => ms.Out.Contains("[ZXMM] 专用通道地址:" + ZxmmNormalized, StringComparison.Ordinal), 10000);
                r.Add("P3 重启:仍读出 zxmmapi=127.0.0.1:21200", addr, addr ? "" : Svc.LastLines(ms, 10));

                var connected = WaitFor(() => sink.Accepted > acceptedBefore && ms.Out.Contains("[ZXMM] 专用通道已连上 " + ZxmmNormalized, StringComparison.Ordinal), 10000);
                Thread.Sleep(700);
                var newLines = sink.Lines.Skip(linesBefore).ToArray();
                r.Add("zxmmtoken 留空:重启后不发 hello|令牌(head 为空:启动日志「令牌校验:关」、对端未收到 hello)",
                    connected && ms.Out.Contains("[ZXMM] 令牌校验:关", StringComparison.Ordinal) && !newLines.Any(l => l.StartsWith("hello|", StringComparison.Ordinal)),
                    $"connected={connected} tokenCheckOff={ms.Out.Contains("[ZXMM] 令牌校验:关", StringComparison.Ordinal)} newLines=[{string.Join(" | ", newLines.Select(Mask))}]");
                r.Add("zxmmtoken 留空:P3 启动后 config.ini 里 zxmmtoken= 仍为空", ValueOf(RawLine(configPath, "zxmmtoken") ?? "", "zxmmtoken") == "",
                    "line=[" + (RawLine(configPath, "zxmmtoken") ?? "") + "]");

                var warn = WaitFor(() => ms.Out.Contains("[配置] plugin.deadloop 值无效，按 whole 使用", StringComparison.Ordinal), 4000);
                var enterSlice = SendAndCapture(ms, "config", s => s.Contains("已进入配置模式", StringComparison.Ordinal) && ConfigModeHead.IsMatch(s), out var enterOk);
                var enterBody = ReplyAfterEcho(enterSlice, "config", "ConfigMode");
                var shown = ListRowValue(enterBody, "plugin.deadloop");
                r.Add("plugin.deadloop 文件异常值 bogus:启动日志告警按 whole 使用,配置表/ConfigValue 显示 whole",
                    enterOk && warn && shown == "whole",
                    $"warn={warn} shown={shown} tail={Svc.LastLines(ms, 6)}");
                if (enterOk)
                {
                    const string FixCmd = "plugin.deadloop ENTER";
                    var slice = SendConfig(ms, FixCmd);
                    var reply = ReplyAfterEcho(slice, FixCmd, "ConfigMode");
                    var line = RawLine(configPath, "plugin.deadloop") ?? "";
                    r.Add("plugin.deadloop 异常值之后可再设 ENTER 修正为 enter(自愈),元数据保留",
                        reply == "plugin.deadloop(死循环检测范围)已设置为 enter" && ValueOf(line, "plugin.deadloop") == "enter"
                        && MetaTail(line, "plugin.deadloop") == tails["plugin.deadloop"],
                        $"reply={reply} line=[{line}]");
                }
            }
        }
    }

    // ===================== 辅助 =====================

    private static Dictionary<string, string> Ini() => new()
    {
        ["configver"] = "2",
        ["connectOS"] = "0",
        ["linkname"] = "0",
        ["name"] = "CSharp-qa-config-sixkeys",
        ["czport"] = CzPort.ToString(),
        ["chatport"] = ChatInitPort.ToString(),
        ["zxmmapi"] = ZxmmSeed,
    };

    /// <summary>在 config 模式下发一条设置命令,等 ConfigMode 组件的回执行出现并静默 300ms。</summary>
    private static string SendConfig(Svc ms, string line, int timeoutMs = 8000)
        => SendAndCapture(ms, line, s => ConfigModeHead.IsMatch(s), out _, timeoutMs);

    private static string SendAndCapture(Svc ms, string line, Func<string, bool> ready, out bool ok, int timeoutMs = 8000)
    {
        var start = ms.Out.Length;
        ms.SendCmd(line);
        ok = false;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var slice = ms.Out.Length >= start ? ms.Out[start..] : "";
            if (ready(slice)) { ok = true; break; }
            Thread.Sleep(30);
        }
        if (!ok) { return ms.Out.Length >= start ? ms.Out[start..] : ""; }
        var len = -1; var quiet = Stopwatch.StartNew();
        while (quiet.ElapsedMilliseconds < 300)
        {
            var cur = ms.Out.Length;
            if (cur != len) { len = cur; quiet.Restart(); }
            Thread.Sleep(30);
        }
        return ms.Out.Length >= start ? ms.Out[start..] : "";
    }

    private static bool IsFrom(string line, string component)
    {
        var t = line.TrimEnd('\r');
        var m = LogHead.Match(t);
        return m.Success && m.Groups[1].Value.StartsWith(component + "/", StringComparison.Ordinal);
    }

    /// <summary>取出某条输入回显之后、指定组件的第一条日志正文(多行日志取续行到下一个日志头前)。</summary>
    private static string ReplyAfterEcho(string slice, string echoed, string component)
    {
        var lines = slice.Split('\n');
        var echoAt = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].TrimEnd('\r');
            if (t.EndsWith("] [ConfigSet] > " + echoed, StringComparison.Ordinal)
                || t.EndsWith("] [Command] > " + echoed, StringComparison.Ordinal))
            { echoAt = i; break; }
        }
        if (echoAt < 0) { return ""; }

        var start = -1;
        for (var i = echoAt + 1; i < lines.Length; i++)
        {
            if (IsFrom(lines[i], component)) { start = i; break; }
        }
        if (start < 0) { return ""; }

        var line0 = lines[start].TrimEnd('\r');
        var m = LogHead.Match(line0);
        var inline = line0.Substring(m.Length).TrimStart(' ');
        var body = new List<string>();
        if (inline.Length > 0)
        {
            body.Add(inline);
        }
        else
        {
            for (var j = start + 1; j < lines.Length; j++)
            {
                var t = lines[j].TrimEnd('\r');
                if (LogHead.IsMatch(t)) { break; }
                body.Add(t);
            }
        }
        while (body.Count > 0 && body[^1].Length == 0) { body.RemoveAt(body.Count - 1); }
        return string.Join("\n", body);
    }

    private static string NonEchoLines(string text)
        => string.Join("\n", text.Split('\n').Where(l => !l.Contains("[ConfigSet] > ", StringComparison.Ordinal)));

    private static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (cond()) { return true; }
            Thread.Sleep(50);
        }
        return cond();
    }

    private static byte[] ReadBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ReadTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    private static string RawLine(string path, string key)
    {
        foreach (var raw in ReadTextShared(path).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith(key + "=", StringComparison.Ordinal)) { return line; }
        }
        return "";
    }

    private static int CountLinesWithKey(string path, string key)
        => ReadTextShared(path).Split('\n').Count(raw => raw.TrimEnd('\r').StartsWith(key + "=", StringComparison.Ordinal));

    /// <summary>取「键=值 &元数据」里的值部分。</summary>
    private static string ValueOf(string line, string key)
    {
        if (!line.StartsWith(key + "=", StringComparison.Ordinal)) { return ""; }
        var body = line.Substring(key.Length + 1);
        var cut = MetaStart(body);
        return cut < 0 ? body : body.Substring(0, cut);
    }

    /// <summary>取「值」后面的元数据部分(从 " &" 或 " %" 开始,含前导空格);没有则空串。</summary>
    private static string MetaTail(string line, string key)
    {
        if (!line.StartsWith(key + "=", StringComparison.Ordinal)) { return ""; }
        var body = line.Substring(key.Length + 1);
        var cut = MetaStart(body);
        return cut < 0 ? "" : body.Substring(cut);
    }

    private static int MetaStart(string body)
    {
        var a = body.IndexOf(" &", StringComparison.Ordinal);
        var p = body.IndexOf(" %", StringComparison.Ordinal);
        if (a < 0) { return p; }
        if (p < 0) { return a; }
        return Math.Min(a, p);
    }

    /// <summary>从 #list 表体(或进入配置模式的表)里按「键名 值」token 取该键的当前显示值。</summary>
    private static string? ListRowValue(string body, string key)
    {
        foreach (var raw in body.Split('\n'))
        {
            var tokens = raw.TrimEnd('\r').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + 1 < tokens.Length; i++)
            {
                if (tokens[i] == key) { return tokens[i + 1]; }
            }
        }
        return null;
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0; var at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0) { count++; at += needle.Length; }
        return count;
    }

    private static string FirstLine(string s)
    {
        var i = s.IndexOf('\n');
        return (i < 0 ? s : s.Substring(0, i)).TrimEnd('\r');
    }

    /// <summary>失败详情里只留前缀,不把完整敏感值再印一遍。</summary>
    private static string Mask(string value) => value.Length <= 6 ? "***" : value.Substring(0, 6) + "…";

    /// <summary>假 ZXMM 接收端(纯 TCP 行协议):统计连接数并记录每行(hello|令牌 等)。</summary>
    private sealed class FakeZxmmSink : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly List<TcpClient> _clients = new();
        private readonly List<string> _lines = new();
        private readonly object _gate = new();
        private int _accepted;

        public FakeZxmmSink(IPAddress address, int port)
        {
            _listener = new TcpListener(address, port);
            _listener.Server.ExclusiveAddressUse = true;
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Accepted { get { lock (_gate) { return _accepted; } } }

        public string[] Lines { get { lock (_gate) { return _lines.ToArray(); } } }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                    lock (_gate) { _accepted++; _clients.Add(client); }
                    _ = ReadLoopAsync(client);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        private async Task ReadLoopAsync(TcpClient client)
        {
            try
            {
                using var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
                while (!_cts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (line is null) { break; }
                    lock (_gate) { _lines.Add(line); }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            lock (_gate)
            {
                foreach (var c in _clients) { try { c.Close(); } catch { } }
            }
            _cts.Dispose();
        }
    }
}
