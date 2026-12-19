using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using ZincXManagerShared.Chat;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    private static byte[]? TryReadConfigBytes(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }

    private static string? TryReadConfigText(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return Encoding.UTF8.GetString(ms.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static string? ConfigValueShared(string path, string key)
    {
        string? text = TryReadConfigText(path);
        if (text is null) return null;
        foreach (string raw in text.Replace("\r", "").Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith(key + "=", StringComparison.Ordinal))
            {
                string v = line[(key.Length + 1)..];
                int amp = v.IndexOf(" &", StringComparison.Ordinal);
                if (amp >= 0) v = v[..amp];
                return v.Trim();
            }
        }
        return null;
    }

    private static string? ConfigLineShared(string path, string key)
    {
        string? text = TryReadConfigText(path);
        if (text is null) return null;
        return text.Replace("\r", "").Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith(key + "=", StringComparison.Ordinal));
    }

    private static string? ConfigSectionOf(string path, string key)
    {
        string? text = TryReadConfigText(path);
        if (text is null) return null;
        string group = "";
        foreach (string raw in text.Replace("\r", "").Split('\n'))
        {
            string t = raw.Trim();
            if (t.StartsWith('[') && t.EndsWith(']')) { group = t; continue; }
            if (t.StartsWith(key + "=", StringComparison.Ordinal)) return group;
        }
        return null;
    }

    private static bool IsLowerHex64(string? s) => s is { Length: 64 } && s.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

    private static async Task<bool> PolicySignAcceptedAsync(int ctrlPort, string secret)
    {
        string body = "{\"areas\":[],\"blacklist\":[]}";
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = NetControlAuth.CreateNonce();
        string sig = NetControlAuth.Sign(secret, "POST", "/_net/policy", ts, nonce, bodyBytes);
        var resp = await NetGuardKit.HttpSendAsync("POST", $"http://127.0.0.1:{ctrlPort}/_net/policy", bodyBytes, new Dictionary<string, string>
        {
            [NetControlAuth.TimestampHeader] = ts.ToString(),
            [NetControlAuth.NonceHeader] = nonce,
            [NetControlAuth.SignatureHeader] = sig,
        }, null);
        return resp.Status == 200;
    }

    private static async Task<bool> TryConnectClosedAsync(int port, int timeoutMs = 1200)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await c.ConnectAsync("127.0.0.1", port, cts.Token);
            return false; // 连上了 = 端口在监听
        }
        catch
        {
            return true;
        }
    }

    private static async Task RunSecretFlowAsync(SuiteResult r, string root, string debugMs, string debugChat)
    {
        string chatExe = Path.Combine(debugChat, "ZincXManagerChat.exe");
        const string chatSecret = "secretflow-chat-secret-0123456789ab";

        // 公共启动器：写配置 → 启 ZXMS → 等端口与聊天宿主日志
        (Svc Ms, string Dir, string Cfg, string NetPath) Launch(string name, int cz, int chatPort, Dictionary<string, string> kv, params string[] netLines)
        {
            var dir = Path.Combine(root, "secret-" + name);
            Svc.PrepareBin(debugMs, dir);
            var cfg = Path.Combine(dir, "config.ini");
            var net = Path.Combine(dir, "NetConnect.dat");
            WriteServerConfig(cfg, kv, netLines);
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            return (ms, dir, cfg, net);
        }

        Dictionary<string, string> BaseKv(int cz, int chatPort, string chatSecretValue) => new()
        {
            ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "密钥线测试服",
            ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(),
            ["chatexe"] = chatExe, ["chatsecret"] = chatSecretValue,
        };

        // ① 正常缺失：只有 chatsecret → 自动生成 netcontrolsecret（64 位小写 hex、≠chatsecret、在 [account] 段、带中文元数据「控制口密钥」）
        string genSecret = "";
        Svc? first = null;
        try
        {
            const int cz = 21960, chatPort = 21961, ctrl = 21962;
            var (ms, dir, cfg, net) = Launch("missing", cz, chatPort, BaseKv(cz, chatPort, chatSecret));
            first = ms;
            bool portUp = ms.WaitPort(cz, 60);
            bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
            bool ctrlUp = await NetGuardKit.WaitPortAsync("127.0.0.1", ctrl, 10000);
            bool applied = await Task.Run(() => WaitUntil(() => ms.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 10000));
            bool genLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("控制口密钥缺失或过短，已生成并写入配置。", StringComparison.Ordinal), 8000));
            genSecret = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
            string? section = ConfigSectionOf(cfg, "netcontrolsecret");
            string? line = ConfigLineShared(cfg, "netcontrolsecret");
            bool secretShape = IsLowerHex64(genSecret) && genSecret != chatSecret;
            bool meta = line is not null && line.Contains("控制口密钥", StringComparison.Ordinal);
            bool signed = await PolicySignAcceptedAsync(ctrl, genSecret);
            r.Add("密钥① 正常缺失：配置仅 chatsecret → 写回 netcontrolsecret（64 位小写 hex、≠chatsecret、在 [account] 段、行带「控制口密钥」元数据）；日志含「控制口密钥缺失或过短，已生成并写入配置。」；ZXMS 日志「已应用 ZXMS 聊天连接策略」；用生成值签名推送 200",
                portUp && chatUp && ctrlUp && applied && genLog && secretShape && section == "[account]" && meta && signed,
                $"portUp={portUp} chatUp={chatUp} ctrlUp={ctrlUp} applied={applied} genLog={genLog} shape={secretShape} section=[{section}] meta={meta} line=[{NetGuardKit.Show(line ?? "", 160)}] signed={signed}");
            Log("SECRET gen len=" + genSecret.Length + " section=" + section);

            // ⑥ 重启幂等：同一目录（配置已有合法 netcontrolsecret）再启动一次 → 值不变、不再记「缺失或过短」
            ms.Dispose();
            first = null;
            await Task.Delay(300);
            var ms2 = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            first = ms2;
            bool portUp2 = ms2.WaitPort(cz, 60);
            bool chatUp2 = await Task.Run(() => WaitUntil(() => ms2.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
            bool applied2 = await Task.Run(() => WaitUntil(() => ms2.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 10000));
            await Task.Delay(400);
            string genSecret2 = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
            bool noGenLog = !ms2.Out.Contains("控制口密钥缺失或过短", StringComparison.Ordinal) && !ms2.Out.Contains("控制口密钥与聊天密钥相同", StringComparison.Ordinal) && !ms2.Out.Contains("控制口密钥写入失败", StringComparison.Ordinal);
            r.Add("密钥⑥ 重启幂等：同目录第二次启动 netcontrolsecret 不变、不再记生成/替换/写入失败日志、聊天策略仍已应用",
                portUp2 && chatUp2 && applied2 && genSecret2 == genSecret && IsLowerHex64(genSecret2) && noGenLog,
                $"portUp={portUp2} chatUp={chatUp2} applied={applied2} same={genSecret2 == genSecret} noGenLog={noGenLog}");
        }
        finally { try { first?.Dispose(); } catch { } }

        // ② 保留合法值：40 位非 hex 但 ≥32 且≠chatsecret → 配置稳定后字节不变、两端验签成功
        {
            const int cz = 21963, chatPort = 21964, ctrl = 21965;
            const string candidate = "Preserved-Control-Secret-Value-0123456$%"; // 40 字符，含非 hex 字符
            var kv = BaseKv(cz, chatPort, chatSecret);
            kv["netcontrolsecret"] = candidate;
            var dir = Path.Combine(root, "secret-preserve");
            Svc.PrepareBin(debugMs, dir);
            var cfg = Path.Combine(dir, "config.ini");
            WriteServerConfig(cfg, kv, "netconnectarea=CN");
            // 首启把老格式配置迁移成新格式（补默认项）；这次字节变化与 netcontrolsecret 无关，不算改写
            var firstRun = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                _ = firstRun.WaitPort(cz, 60);
                await Task.Run(() => WaitUntil(() => firstRun.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
                await Task.Delay(500);
            }
            finally { firstRun.Dispose(); }
            await Task.Delay(500);
            string afterFirst = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
            bool keptAfterFirst = afterFirst == candidate;
            byte[] before = File.ReadAllBytes(cfg);
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                bool portUp = ms.WaitPort(cz, 60);
                bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
                bool applied = await Task.Run(() => WaitUntil(() => ms.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 10000));
                await Task.Delay(400);
                byte[] after = TryReadConfigBytes(cfg) ?? Array.Empty<byte>();
                bool sameBytes = before.AsSpan().SequenceEqual(after);
                bool signed = await PolicySignAcceptedAsync(ctrl, candidate);
                bool notGen = !ms.Out.Contains("控制口密钥缺失或过短", StringComparison.Ordinal)
                    && !ms.Out.Contains("控制口密钥与聊天密钥相同", StringComparison.Ordinal)
                    && !ms.Out.Contains("控制口密钥写入失败", StringComparison.Ordinal);
                r.Add("密钥② 保留合法值：预置 40 位非 hex、≥32 且≠chatsecret → 首启迁移后值保持、二次启动 config.ini 字节完全不变、无生成/替换/写入失败日志、聊天策略已应用、用预置值签名推送 200",
                    keptAfterFirst && portUp && chatUp && applied && sameBytes && signed && notGen,
                    $"keptAfterFirst={keptAfterFirst} portUp={portUp} chatUp={chatUp} applied={applied} sameBytes={sameBytes} signed={signed} notGen={notGen} beforeLen={before.Length} afterLen={after.Length}");
            }
            finally { ms.Dispose(); }
            await Task.Delay(300);
        }

        // ③ 过短 31 字符 → 重新生成 64 位 hex 并写回
        {
            const int cz = 21966, chatPort = 21967, ctrl = 21968;
            const string shortSecret = "short-control-secret-31-chars-1"; // 31 chars
            var kv = BaseKv(cz, chatPort, chatSecret);
            kv["netcontrolsecret"] = shortSecret;
            var (ms, dir, cfg, net) = Launch("short", cz, chatPort, kv);
            try
            {
                bool portUp = ms.WaitPort(cz, 60);
                bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
                bool applied = await Task.Run(() => WaitUntil(() => ms.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 10000));
                bool genLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("控制口密钥缺失或过短，已生成并写入配置。", StringComparison.Ordinal), 8000));
                string newSecret = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
                bool replaced = IsLowerHex64(newSecret) && newSecret != shortSecret && newSecret != chatSecret;
                bool signed = await PolicySignAcceptedAsync(ctrl, newSecret);
                r.Add("密钥③ 过短 31 字符：重新生成 64 位小写 hex 新值写回（≠旧值、≠chatsecret）、日志含「控制口密钥缺失或过短，已生成并写入配置。」、聊天策略已应用、新值签名 200",
                    portUp && chatUp && applied && genLog && replaced && signed,
                    $"portUp={portUp} chatUp={chatUp} applied={applied} genLog={genLog} replaced={replaced} len={newSecret.Length} signed={signed}");
            }
            finally { ms.Dispose(); }
            await Task.Delay(200);
        }

        // ④ 同值（≥32 与 chatsecret 相同）→ 生成新 64 位 hex 替换、Warning 日志、聊天令牌仍用原 chatsecret 有效
        {
            const int cz = 21969, chatPort = 21970, ctrl = 21971;
            const string shared = "shared-chat-and-control-secret-0123456789";
            var kv = BaseKv(cz, chatPort, shared);
            kv["netcontrolsecret"] = shared;
            var (ms, dir, cfg, net) = Launch("same", cz, chatPort, kv);
            try
            {
                bool portUp = ms.WaitPort(cz, 60);
                bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
                bool applied = await Task.Run(() => WaitUntil(() => ms.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 10000));
                bool warnLog = await Task.Run(() => WaitUntil(() => ms.Out.Contains("控制口密钥与聊天密钥相同，已替换控制口密钥。", StringComparison.Ordinal), 8000));
                bool isWarnLevel = ms.Out.Contains("[Warn]", StringComparison.Ordinal) && ms.Out.Replace("\r", "").Split('\n').Any(l => l.Contains("[Warn]", StringComparison.Ordinal) && l.Contains("控制口密钥与聊天密钥相同，已替换控制口密钥。", StringComparison.Ordinal));
                string newSecret = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
                bool replaced = IsLowerHex64(newSecret) && newSecret != shared;
                bool tokenWorks = false;
                try
                {
                    string token = ChatToken.Sign(shared, "1", "tester", 3600);
                    var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{chatPort}/chat/api/capabilities", token);
                    tokenWorks = cap.Status == 200 && cap.Body.Contains("canEditMessages", StringComparison.Ordinal);
                }
                catch { }
                r.Add("密钥④ 同值（netcontrolsecret==chatsecret 且≥32）：生成新 64 位 hex 替换（≠旧值）、Warning 日志「控制口密钥与聊天密钥相同，已替换控制口密钥。」、聊天策略已应用、原 chatsecret 签的聊天令牌仍 200",
                    portUp && chatUp && applied && warnLog && isWarnLevel && replaced && tokenWorks,
                    $"portUp={portUp} chatUp={chatUp} applied={applied} warnLog={warnLog} warnLevel={isWarnLevel} replaced={replaced} tokenWorks={tokenWorks}");
            }
            finally { ms.Dispose(); }
            await Task.Delay(200);
        }

        // ⑤ 只比 chatsecret：与 zxmmtoken 相同但≠chatsecret → 原样保留
        {
            const int cz = 21972, chatPort = 21973, ctrl = 21974;
            const string candidate = "zxmm-token-shared-value-not-chat-secret-40ch";
            var kv = BaseKv(cz, chatPort, chatSecret);
            kv["zxmmtoken"] = candidate;
            kv["netcontrolsecret"] = candidate;
            var (ms, dir, cfg, net) = Launch("other-key", cz, chatPort, kv);
            try
            {
                bool portUp = ms.WaitPort(cz, 60);
                bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
                bool applied = await Task.Run(() => WaitUntil(() => ms.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 10000));
                await Task.Delay(300);
                string cur = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
                bool kept = cur == candidate;
                bool noGen = !ms.Out.Contains("控制口密钥缺失或过短", StringComparison.Ordinal) && !ms.Out.Contains("控制口密钥与聊天密钥相同", StringComparison.Ordinal) && !ms.Out.Contains("控制口密钥写入失败", StringComparison.Ordinal);
                bool signed = await PolicySignAcceptedAsync(ctrl, candidate);
                r.Add("密钥⑤ 只比对 chatsecret：netcontrolsecret 与 zxmmtoken 相同但≠chatsecret → 原样保留（config 值不变、无生成/替换日志、聊天策略已应用、预置值签名 200）",
                    portUp && chatUp && applied && kept && noGen && signed,
                    $"portUp={portUp} chatUp={chatUp} applied={applied} kept={kept} noGen={noGen} signed={signed}");
            }
            finally { ms.Dispose(); }
            await Task.Delay(200);
        }

        // ⑦ 写回失败：已迁移配置里把 netcontrolsecret 设为 31 字符过短值并置只读 → 日志「控制口密钥写入失败，检查配置权限后重启。」、聊天宿主未拉起、端口未监听、文件未被改写
        {
            const int cz = 21975, chatPort = 21976, ctrl = 21977;
            const string shortValue = "short-control-secret-31-chars-1";
            var dir = Path.Combine(root, "secret-readonly");
            Svc.PrepareBin(debugMs, dir);
            var cfg = Path.Combine(dir, "config.ini");
            var kv = BaseKv(cz, chatPort, chatSecret);
            kv["netcontrolsecret"] = shortValue;
            WriteServerConfig(cfg, kv, "netconnectarea=CN");
            // 首启把老格式配置迁移成新格式并落默认项；随后停进程，把首启重写的合法值改回过短值，再置只读重启
            var seed = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                _ = seed.WaitPort(cz, 60);
                await Task.Run(() => WaitUntil(() => seed.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));
                await Task.Delay(500);
            }
            finally { seed.Dispose(); }
            await Task.Delay(600);
            string? seededText = TryReadConfigText(cfg);
            if (seededText is not null)
            {
                string regenerated = ConfigValueShared(cfg, "netcontrolsecret") ?? "";
                if (regenerated.Length > 0 && regenerated != shortValue) seededText = seededText.Replace(regenerated, shortValue, StringComparison.Ordinal);
                File.WriteAllText(cfg, seededText, new UTF8Encoding(false));
            }
            byte[] before = File.ReadAllBytes(cfg);
            File.SetAttributes(cfg, FileAttributes.ReadOnly);
            Svc? ms = null;
            try
            {
                ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
                // 只读 config 打不开：启动流程会逐个提示输入名称/端口/账号等配置；逐个回车用默认值，流程才会走到聊天密钥解析
                bool prompt = await Task.Run(() => WaitUntil(() => ms.Out.Contains("输入本服务端的显示名称", StringComparison.Ordinal), 10000));
                if (prompt)
                {
                    for (int i = 0; i < 25 && !ms.Out.Contains("控制口密钥写入失败，检查配置权限后重启。", StringComparison.Ordinal); i++)
                    {
                        ms.SendCmd("");
                        await Task.Delay(200);
                    }
                }
                bool failLog = ms.Out.Contains("控制口密钥写入失败，检查配置权限后重启。", StringComparison.Ordinal)
                    || await Task.Run(() => WaitUntil(() => ms.Out.Contains("控制口密钥写入失败，检查配置权限后重启。", StringComparison.Ordinal), 15000));
                await Task.Delay(1500);
                bool noChat = !ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal);
                bool chatClosed = await TryConnectClosedAsync(chatPort, 1200);
                bool ctrlClosed = await TryConnectClosedAsync(ctrl, 1200);
                File.SetAttributes(cfg, FileAttributes.Normal);
                byte[] after = TryReadConfigBytes(cfg) ?? Array.Empty<byte>();
                bool unchanged = before.AsSpan().SequenceEqual(after);
                bool stillShort = ConfigValueShared(cfg, "netcontrolsecret") == shortValue;
                r.Add("密钥⑦ 写回失败：已迁移配置的 netcontrolsecret 为 31 字符且 config.ini 只读 → 日志「控制口密钥写入失败，检查配置权限后重启。」、聊天宿主未拉起、聊天/控制端口未监听、配置字节未被改写且仍是短值",
                    failLog && noChat && chatClosed && ctrlClosed && unchanged && stillShort,
                    $"failLog={failLog} noChat={noChat} chatClosed={chatClosed} ctrlClosed={ctrlClosed} unchanged={unchanged} stillShort={stillShort} tail=[{NetGuardKit.Tail(ms.Out, 400)}]");
            }
            finally
            {
                try { if ((File.GetAttributes(cfg) & FileAttributes.ReadOnly) != 0) File.SetAttributes(cfg, FileAttributes.Normal); } catch { }
                try { ms?.Dispose(); } catch { }
            }
            await Task.Delay(300);
        }

        // ⑧ 配置回显掩码：config 模式 #list、设置回执只出现 ******，输出不含明文
        {
            const int cz = 21978, chatPort = 21979, ctrl = 21980;
            const string preset = "mask-check-control-secret-0123456789abcdef";
            var kv = BaseKv(cz, chatPort, chatSecret);
            kv["netcontrolsecret"] = preset;
            var dir = Path.Combine(root, "secret-mask");
            Svc.PrepareBin(debugMs, dir);
            var cfg = Path.Combine(dir, "config.ini");
            WriteServerConfig(cfg, kv, "netconnectarea=CN");
            var ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
            try
            {
                bool portUp = ms.WaitPort(cz, 60);
                bool chatUp = await Task.Run(() => WaitUntil(() => ms.Out.Contains("聊天宿主已拉起", StringComparison.Ordinal), 25000));

                string Capture(string cmd, Func<string, bool> ready, int timeoutMs = 8000)
                {
                    int before = ms.Out.Length;
                    ms.SendCmd(cmd);
                    bool ok = WaitUntil(() =>
                    {
                        string now = ms.Out;
                        return now.Length > before && ready(now[before..]);
                    }, timeoutMs);
                    Thread.Sleep(250);
                    string now2 = ms.Out;
                    return now2.Length > before ? now2[before..] : "";
                }

                string enter = Capture("config", s => s.Contains("已进入配置模式", StringComparison.Ordinal));
                bool entered = enter.Contains("已进入配置模式", StringComparison.Ordinal);
                string list = Capture("#list", s => s.Replace("\r", "").TrimEnd().EndsWith("-END---", StringComparison.Ordinal) || s.Contains("netcontrolsecret", StringComparison.Ordinal));
                bool listMasked = list.Contains("netcontrolsecret", StringComparison.Ordinal) && list.Contains("******", StringComparison.Ordinal) && !list.Contains(preset, StringComparison.Ordinal);
                const string newValue = "mask-new-control-secret-0123456789abcdefghij";
                // 回显原文是既有行为，用户明确不遮蔽（2026-12-19 裁决）；#list 与「已设置」回执仍遮。
                string set = Capture("netcontrolsecret " + newValue, s => s.Contains("已设置", StringComparison.Ordinal) || s.Contains("设置失败", StringComparison.Ordinal));
                string setFlat = set.Replace("\r", "");
                string setEcho = setFlat.Split('\n').FirstOrDefault(l => l.Contains("netcontrolsecret " + newValue, StringComparison.Ordinal)) ?? "";
                string setReceipt = setFlat.Split('\n').FirstOrDefault(l => l.Contains("已设置", StringComparison.Ordinal) || l.Contains("设置失败", StringComparison.Ordinal)) ?? "";
                bool setEchoRaw = setEcho.Contains(newValue, StringComparison.Ordinal);
                bool setReceiptOk = setReceipt.Contains("已设置为 ******", StringComparison.Ordinal)
                    ? !setReceipt.Contains(newValue, StringComparison.Ordinal)
                    : setReceipt.Contains("设置失败", StringComparison.Ordinal);
                string exit = Capture("exitc", s => s.Contains("已退出配置模式", StringComparison.Ordinal));
                r.Add("密钥⑧ config 模式既有行为：#list 的 netcontrolsecret 行显示 ****** 且不含明文；设置 netcontrolsecret <值> 回显原文（既有行为，用户明确不遮蔽）；设置回执为「已设置为 ******」或「设置失败」且不含明文",
                    portUp && chatUp && entered && listMasked && setEchoRaw && setReceiptOk,
                    $"portUp={portUp} chatUp={chatUp} entered={entered} listMasked={listMasked} setEchoRaw={setEchoRaw} setReceiptOk={setReceiptOk} echo=[{NetGuardKit.Show(setEcho, 170)}] receipt=[{NetGuardKit.Show(setReceipt, 190)}] listLine=[{NetGuardKit.Show(list.Replace("\r", "").Split('\n').FirstOrDefault(l => l.Contains("netcontrolsecret")) ?? "", 200)}]");

                // ⑧-b 中文名同理：回显原文是既有行为（用户明确不遮蔽）；回执成功时仍遮
                string enter2 = Capture("config", s => s.Contains("已进入配置模式", StringComparison.Ordinal));
                const string cnValue = "mask-cn-control-secret-0123456789abcdefghij";
                string cnSet = Capture("控制口密钥 " + cnValue, s => s.Contains("已设置", StringComparison.Ordinal) || s.Contains("设置失败", StringComparison.Ordinal));
                string cnExit = Capture("exitc", s => s.Contains("已退出配置模式", StringComparison.Ordinal));
                string cnFlat = cnSet.Replace("\r", "");
                string cnEcho = cnFlat.Split('\n').FirstOrDefault(l => l.Contains(cnValue, StringComparison.Ordinal)) ?? "";
                string cnReceipt = cnFlat.Split('\n').FirstOrDefault(l => l.Contains("已设置", StringComparison.Ordinal) || l.Contains("设置失败", StringComparison.Ordinal)) ?? "";
                bool cnEchoRaw = cnEcho.Contains(cnValue, StringComparison.Ordinal);
                bool cnReceiptOk = cnReceipt.Contains("已设置为 ******", StringComparison.Ordinal)
                    ? !cnReceipt.Contains(cnValue, StringComparison.Ordinal)
                    : cnReceipt.Contains("设置失败", StringComparison.Ordinal);
                r.Add("密钥⑧-b config 模式中文名既有行为：输入「控制口密钥 <值>」回显原文（既有行为，用户明确不遮蔽）；回执为「已设置为 ******」或「设置失败」，成功回执不含明文",
                    enter2.Contains("已进入配置模式", StringComparison.Ordinal) && cnEchoRaw && cnReceiptOk,
                    $"cnEchoRaw={cnEchoRaw} cnReceiptOk={cnReceiptOk} echo=[{NetGuardKit.Show(cnEcho, 170)}] receipt=[{NetGuardKit.Show(cnReceipt, 190)}]");

                // ⑧-c 退出 config 后普通命令照旧：未知命令原文回显，且不含 ******
                string afterExit = Capture("nosuchcommand " + newValue, s => s.Contains("nosuchcommand " + newValue, StringComparison.Ordinal) || s.Contains("未知", StringComparison.Ordinal));
                string echoLine = afterExit.Replace("\r", "").Split('\n').FirstOrDefault(l => l.Contains("nosuchcommand", StringComparison.Ordinal)) ?? "";
                bool echoRaw = echoLine.Contains(newValue, StringComparison.Ordinal) && !echoLine.Contains("******", StringComparison.Ordinal);
                r.Add("密钥⑧-c 退出 config 模式后普通命令照旧：未知命令回显含明文且不含 ******",
                    echoRaw,
                    $"echoRaw={echoRaw} echoLine=[{NetGuardKit.Show(echoLine, 220)}]");
            }
            finally { ms.Dispose(); }
            await Task.Delay(200);
        }
    }

    // ================================================================ ㉟ 启动 fail-closed：NetConnect.dat 读失败拒绝启动

    private static async Task RunFailClosedStartupAsync(SuiteResult r, string root, string debugMs, string debugChat)
    {
        string chatExe = Path.Combine(debugChat, "ZincXManagerChat.exe");
        string dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");

        // ZXMS：NetConnect.dat 存在但被独占锁 → 非零退出、输出前缀、端口未监听、原文件未被改写
        {
            const int cz = 21981, chatPort = 21982, ctrl = 21983;
            var dir = Path.Combine(root, "failclosed-zxms");
            Svc.PrepareBin(debugMs, dir);
            var cfg = Path.Combine(dir, "config.ini");
            var net = Path.Combine(dir, "NetConnect.dat");
            var kv = new Dictionary<string, string>
            {
                ["configver"] = "2", ["connectOS"] = "0", ["linkname"] = "0", ["name"] = "failclosed 测试服",
                ["czport"] = cz.ToString(), ["chatport"] = chatPort.ToString(), ["chatexe"] = chatExe,
                ["chatsecret"] = "failclosed-chat-secret-0123456789ab",
            };
            WriteServerConfig(cfg, kv, "netconnectarea=CN");
            byte[] original = Encoding.UTF8.GetBytes("10.99.11.22\n");
            File.WriteAllBytes(net, original);
            Svc? ms = null;
            bool exited = false; int exitCode = -999; string output = "";
            using (var hold = new FileStream(net, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, null);
                exited = await Task.Run(() => ms.Proc.WaitForExit(20000));
                if (exited) { try { exitCode = ms.Proc.ExitCode; } catch { } }
                await Task.Delay(300);
                output = ms.Out;
            }
            bool prefix = output.Contains("读取黑名单失败，拒绝启动以免绕过既有封禁：", StringComparison.Ordinal);
            bool nonZero = exited && exitCode != 0;
            bool portClosed = await TryConnectClosedAsync(cz, 1500);
            bool chatPortClosed = await TryConnectClosedAsync(chatPort, 1000);
            byte[] after = File.ReadAllBytes(net);
            bool unchanged = original.AsSpan().SequenceEqual(after);
            try { ms?.Dispose(); } catch { }
            r.Add("fail-closed㉟ ZXMS：NetConnect.dat 存在但被独占锁 → 进程退出且退出码非零、输出含「读取黑名单失败，拒绝启动以免绕过既有封禁：」、21981 业务端口与控制/聊天端口未监听、原文件字节未被改写",
                nonZero && prefix && portClosed && chatPortClosed && unchanged,
                $"exited={exited} code={exitCode} prefix={prefix} czClosed={portClosed} chatClosed={chatPortClosed} unchanged={unchanged} out=[{NetGuardKit.Tail(output, 400)}]");
        }

        // Chat：同一把锁下 net-file 读失败 → 输出前缀、端口未监听、退出
        {
            const int port = 21984, ctrl = 21985;
            var dir = Path.Combine(root, "failclosed-chat");
            Svc.PrepareBin(debugChat, dir);
            var cfg = Path.Combine(dir, "config.ini");
            File.WriteAllText(cfg, "\r\n[net]\r\nnetconnectarea=CN &连接地区\r\n", new UTF8Encoding(false));
            var net = Path.Combine(dir, "NetConnect.dat");
            File.WriteAllText(net, "10.99.11.23\n", new UTF8Encoding(false));
            string chatSecret = "failclosed-chat-secret-0123456789abcdef";
            string controlSecret = "failclosed-control-secret-0123456789ab";
            NetGuardKit.ChatProc? chat = null;
            string output = "";
            bool exited;
            using (var hold = new FileStream(net, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var args = new[] { "--port", port.ToString(), "--data", Path.Combine(dir, "data"), "--zxms-config", cfg, "--net-file", net, "--country-db", dbPath };
                chat = NetGuardKit.ChatProc.Start(Path.Combine(dir, "ZincXManagerChat.exe"), dir, args, new Dictionary<string, string>
                {
                    ["ZXM_CHAT_SECRET"] = chatSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret,
                });
                exited = chat.WaitExit(15000);
                await Task.Delay(300);
                output = chat.Out + chat.Err;
            }
            bool prefix = output.Contains("读取黑名单失败，拒绝启动以免绕过既有封禁：", StringComparison.Ordinal);
            bool portClosed = await TryConnectClosedAsync(port, 1200);
            bool ctrlClosed = await TryConnectClosedAsync(ctrl, 800);
            string fileAfter = File.ReadAllText(net);
            bool unchanged = fileAfter == "10.99.11.23\n";
            try { chat?.Dispose(); } catch { }
            r.Add("fail-closed㉟ Chat：NetConnect.dat 被独占锁 → 启动失败退出（WaitExit 15s 内）、输出含「读取黑名单失败，拒绝启动以免绕过既有封禁：」、聊天/控制端口未监听、原文件未被改写",
                exited && prefix && portClosed && ctrlClosed && unchanged,
                $"exited={exited} prefix={prefix} portClosed={portClosed} ctrlClosed={ctrlClosed} unchanged={unchanged} out=[{NetGuardKit.Tail(output, 500)}]");
        }
    }
}
