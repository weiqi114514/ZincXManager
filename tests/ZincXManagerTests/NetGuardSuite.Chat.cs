using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ZincXManagerShared.Chat;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

public static partial class NetGuardSuite
{
    private static int CountOf(string text, string needle)
    {
        var c = 0;
        for (var i = 0; (i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0; i += needle.Length) c++;
        return c;
    }

    private static async Task<string> RawHttpStatusAsync(string host, int port, string head, byte[]? body = null, int timeoutMs = 6000)
    {
        using var c = new TcpClient();
        using var cts = new CancellationTokenSource(timeoutMs);
        await c.ConnectAsync(host, port, cts.Token);
        var ns = c.GetStream();
        try
        {
            await ns.WriteAsync(Encoding.ASCII.GetBytes(head), cts.Token);
            if (body != null) await ns.WriteAsync(body, cts.Token);
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (OperationCanceledException) { }
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (sb.ToString().IndexOf("\r\n", StringComparison.Ordinal) < 0)
        {
            try
            {
                var n = await ns.ReadAsync(buf.AsMemory(), cts.Token);
                if (n <= 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
            catch (OperationCanceledException) { break; }
            catch (IOException) { break; }
            catch (SocketException) { break; }
        }
        var s = sb.ToString();
        var idx = s.IndexOf("\r\n", StringComparison.Ordinal);
        return idx >= 0 ? s[..idx] : s;
    }

    // ================================================================ 独立聊天宿主：正常启动 + 策略控制口

    private static async Task RunStandaloneChatAsync(SuiteResult r, string root, string debugMs, string debugChat)
    {
        var debugPath = debugChat;
        var dir = Path.Combine(root, "chat1");
        Directory.CreateDirectory(dir);
        var chatExe = Path.Combine(debugPath, "ZincXManagerChat.exe");
        var dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");
        var cfg = Path.Combine(dir, "config.ini");
        File.WriteAllText(cfg, "\r\n[net]\r\nnetconnectarea=us, cn,US &连接地区\r\n", new UTF8Encoding(false));
        var netFile = Path.Combine(dir, "NetConnect.dat");
        File.WriteAllText(netFile, "10.99.88.77\n2001:db8::9\n", new UTF8Encoding(false));
        const int port = 21919, ctrl = 21920;
        const string secret = "standalone-secret-0123456789abcdef";
        const string controlSecret = "standalone-control-secret-012345abcdef";
        var args = new[]
        {
            "--port", port.ToString(), "--data", Path.Combine(dir, "data"),
            "--zxms-config", cfg, "--net-file", netFile, "--country-db", dbPath,
        };
        using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = secret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
        Log("chat1 started pid=" + chat.Proc.Id);

        bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
        bool listening = await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
        r.Add("独立聊天 启动并监听公网口", up && listening, NetGuardKit.Tail(chat.Out + chat.Err));
        string boot = chat.Out;
        r.Add("独立聊天 启动日志：控制口=21920、地区=US,CN、黑名单=2（初始 config.ini+NetConnect.dat 生效）、国家库可用=True",
            boot.Contains("聊天端口=21919", StringComparison.Ordinal) && boot.Contains("控制端口=21920", StringComparison.Ordinal)
            && boot.Contains("地区=US,CN", StringComparison.Ordinal) && boot.Contains("黑名单=2", StringComparison.Ordinal)
            && boot.Contains("国家库可用=True", StringComparison.Ordinal),
            NetGuardKit.Show(boot, 1400));

        string ctl = $"http://127.0.0.1:{ctrl}";
        string pub = $"http://127.0.0.1:{port}";
        var h = await NetGuardKit.HttpGetAsync(ctl + "/_net/health");
        r.Add("独立聊天 控制口 /_net/health → 200 ok", h.Status == 200 && h.Body.Trim() == "ok", $"HTTP {h.Status} body=[{h.Body}] err={h.Error}");
        var ph = await NetGuardKit.HttpGetAsync(pub + "/_net/health");
        r.Add("独立聊天 公网口 /_net/health → 404（不暴露控制面）", ph.Status == 404, $"HTTP {ph.Status} err={ph.Error}");
        var pp = await NetGuardKit.HttpGetAsync(pub + "/_net/policy");
        r.Add("独立聊天 公网口 GET /_net/policy → 404", pp.Status == 404, $"HTTP {pp.Status} err={pp.Error}");
        var pupper = await NetGuardKit.HttpGetAsync(pub + "/_NET/health");
        r.Add("独立聊天 公网口 /_NET/health（大小写变体）→ 404", pupper.Status == 404, $"HTTP {pupper.Status} err={pupper.Error}");
        var ccap = await NetGuardKit.HttpGetAsync(ctl + "/chat/api/capabilities");
        r.Add("独立聊天 控制口 /chat/api/capabilities → 404", ccap.Status == 404, $"HTTP {ccap.Status} err={ccap.Error}");

        long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        List<KeyValuePair<string, string>> Hs(long ts, string sig, string? nonceOverride = null, string? extraName = null, string? extraVal = null, bool includeNonce = true)
        {
            var l = new List<KeyValuePair<string, string>>
            {
                new("X-ZXM-Timestamp", ts.ToString(CultureInfo.InvariantCulture)),
            };
            if (includeNonce) l.Add(new("X-ZXM-Nonce", nonceOverride ?? NetControlAuth.CreateNonce()));
            l.Add(new("X-ZXM-Signature", sig));
            if (extraName != null) l.Add(new(extraName, extraVal ?? ""));
            return l;
        }
        Task<NetGuardKit.HttpResp> PushRaw(byte[] body, IEnumerable<KeyValuePair<string, string>>? heads, string method = "POST", string path = "/_net/policy")
            => NetGuardKit.HttpSendAsync(method, ctl + path, method == "POST" ? body : null, heads, null, 10000);
        Task<NetGuardKit.HttpResp> PushSigned(byte[] body, string? secretOverride = null, long? tsOverride = null, string? sigOverride = null, string method = "POST", string path = "/_net/policy", string? nonceOverride = null)
        {
            var ts = tsOverride ?? Now();
            var nonce = nonceOverride ?? NetControlAuth.CreateNonce();
            var sig = sigOverride ?? NetControlAuth.Sign(secretOverride ?? controlSecret, "POST", "/_net/policy", ts, nonce, body);
            return PushRaw(body, Hs(ts, sig, nonce), method, path);
        }
        byte[] Json(string text) => Encoding.UTF8.GetBytes(text);

        // ---------- 非正常使用：控制口验签/格式/限额 ----------
        var okPush = await PushSigned(Json("{\"areas\":[\"CN\"],\"blacklist\":[]}"));
        r.Add("策略接口 正确签名 {\"areas\":[\"CN\"],\"blacklist\":[]} → 200 {\"ok\":true}", okPush.Status == 200 && okPush.Body.Contains("\"ok\":true", StringComparison.Ordinal), $"HTTP {okPush.Status} body=[{okPush.Body}] err={okPush.Error}");
        await Task.Delay(150);
        r.Add("策略接口 成功后聊天日志出现「已应用 ZXMS 聊天连接策略」", chat.WaitForOutOrErr("已应用 ZXMS 聊天连接策略", 3000), NetGuardKit.Tail(chat.Out, 300));
        var afterPush = await NetGuardKit.HttpGetAsync(pub + "/chat/api/capabilities");
        r.Add("独立聊天 推送空名单后 127.0.0.1 恢复：/chat/api/capabilities → 200 且含 canEditMessages", afterPush.Status == 200 && afterPush.Body.Contains("canEditMessages", StringComparison.Ordinal), $"HTTP {afterPush.Status} body=[{NetGuardKit.Show(afterPush.Body, 200)}] err={afterPush.Error}");

        var bodyCn = Json("{\"areas\":[\"CN\"],\"blacklist\":[]}");
        long now = Now();
        var wrongSecret = await PushSigned(bodyCn, secretOverride: "wrong-secret-0123456789abcdef");
        r.Add("策略接口 密钥不对 → 401", wrongSecret.Status == 401, $"HTTP {wrongSecret.Status}");
        var fixedNonce = NetControlAuth.CreateNonce();
        var goodSig = NetControlAuth.Sign(controlSecret, "POST", "/_net/policy", now, fixedNonce, bodyCn);
        var tamperedBody = Json("{\"areas\":[\"US\"],\"blacklist\":[]}");
        var tampered = await PushRaw(tamperedBody, Hs(now, goodSig, fixedNonce));
        r.Add("策略接口 正文被改（签名对原正文）→ 401", tampered.Status == 401, $"HTTP {tampered.Status}");
        var noTs = await PushRaw(bodyCn, new[]
        {
            new KeyValuePair<string, string>("X-ZXM-Nonce", fixedNonce),
            new KeyValuePair<string, string>("X-ZXM-Signature", goodSig),
        });
        r.Add("策略接口 缺 X-ZXM-Timestamp → 401", noTs.Status == 401, $"HTTP {noTs.Status}");
        var noSig = await PushRaw(bodyCn, new[]
        {
            new KeyValuePair<string, string>("X-ZXM-Timestamp", now.ToString(CultureInfo.InvariantCulture)),
            new KeyValuePair<string, string>("X-ZXM-Nonce", fixedNonce),
        });
        r.Add("策略接口 缺 X-ZXM-Signature → 401", noSig.Status == 401, $"HTTP {noSig.Status}");
        var noNonce = await PushRaw(bodyCn, Hs(now, goodSig, includeNonce: false));
        r.Add("策略接口 缺 X-ZXM-Nonce（只带时间戳与签名）→ 401", noNonce.Status == 401, $"HTTP {noNonce.Status}");
        var dupNonce = await PushRaw(bodyCn, Hs(now, goodSig, fixedNonce, "X-ZXM-Nonce", fixedNonce));
        r.Add("策略接口 重复 X-ZXM-Nonce 头 → 401", dupNonce.Status == 401, $"HTTP {dupNonce.Status}");
        var dupTs = await PushRaw(bodyCn, Hs(now, goodSig, fixedNonce, "X-ZXM-Timestamp", now.ToString(CultureInfo.InvariantCulture)));
        r.Add("策略接口 重复 X-ZXM-Timestamp 头 → 401", dupTs.Status == 401, $"HTTP {dupTs.Status}");
        var badTsText = await PushRaw(bodyCn, Hs(now, goodSig, fixedNonce).Select(kv => kv.Key == "X-ZXM-Timestamp" ? new KeyValuePair<string, string>(kv.Key, "abc") : kv));
        r.Add("策略接口 时间戳非数字 → 401", badTsText.Status == 401, $"HTTP {badTsText.Status}");
        var badNonces = new (string Name, string Nonce)[]
        {
            ("大写 32 位", fixedNonce.ToUpperInvariant()),
            ("31 位", fixedNonce[..31]),
            ("33 位", fixedNonce + "0"),
            ("非十六进制 32 位", new string('g', 32)),
        };
        var badNonceGot = new List<string>();
        foreach (var (name, badNonce) in badNonces)
        {
            var resp = await PushRaw(bodyCn, Hs(now, new string('a', 64), badNonce));
            if (resp.Status != 401) badNonceGot.Add($"{name}→HTTP {resp.Status}");
        }
        r.Add("策略接口 非法 X-ZXM-Nonce（大写/31 位/33 位/非十六进制）→ 均 401", badNonceGot.Count == 0, string.Join("; ", badNonceGot));
        var skewPast = await PushSigned(bodyCn, tsOverride: now - 310);
        var skewFuture = await PushSigned(bodyCn, tsOverride: now + 310);
        r.Add("策略接口 时间戳偏移 -310 / +310 秒 → 401", skewPast.Status == 401 && skewFuture.Status == 401, $"{skewPast.Status}/{skewFuture.Status}");
        var skewOkPast = await PushSigned(bodyCn, tsOverride: now - 290);
        var skewOkFuture = await PushSigned(bodyCn, tsOverride: now + 290);
        r.Add("策略接口 时间戳偏移 -290 / +290 秒 → 200（真实端点，含真时钟）", skewOkPast.Status == 200 && skewOkFuture.Status == 200, $"{skewOkPast.Status}/{skewOkFuture.Status}");
        var sig63 = await PushSigned(bodyCn, sigOverride: new string('a', 63));
        var sigNonHex = await PushSigned(bodyCn, sigOverride: new string('z', 64));
        var sig64Wrong = await PushSigned(bodyCn, sigOverride: new string('a', 64));
        r.Add("策略接口 签名 63 位 / 非十六进制 64 位 / 错签名 64 位 → 401", sig63.Status == 401 && sigNonHex.Status == 401 && sig64Wrong.Status == 401, $"{sig63.Status}/{sigNonHex.Status}/{sig64Wrong.Status}");
        var replayNonce = NetControlAuth.CreateNonce();
        var replayFirst = await PushSigned(bodyCn, nonceOverride: replayNonce);
        var replaySecond = await PushSigned(bodyCn, nonceOverride: replayNonce);
        bool replayLogged = await Task.Run(() => chat.WaitForOutOrErr("拒绝策略更新，随机数重复、请求过期或缓存已满", 3000));
        r.Add("策略接口 同一 nonce 第一次 200、原样重放第二次 401 且日志记「随机数重复」", replayFirst.Status == 200 && replaySecond.Status == 401 && replayLogged, $"first={replayFirst.Status} second={replaySecond.Status} log={replayLogged}");

        var badRequests = new (string Name, string Body)[]
        {
            ("非 JSON 正文", "not json"),
            ("空正文", ""),
            ("JSON 数组不是对象", "[]"),
            ("缺 blacklist 字段", "{\"areas\":[\"CN\"]}"),
            ("缺 areas 字段", "{\"blacklist\":[]}"),
            ("areas 不是数组", "{\"areas\":\"CN\",\"blacklist\":[]}"),
            ("areas 元素非字符串", "{\"areas\":[1],\"blacklist\":[]}"),
            ("blacklist 不是数组", "{\"areas\":[\"CN\"],\"blacklist\":\"10.0.0.1\"}"),
            ("blacklist 元素非字符串", "{\"areas\":[\"CN\"],\"blacklist\":[123]}"),
            ("areas 含非法码 ZZ", "{\"areas\":[\"ZZ\"],\"blacklist\":[]}"),
            ("areas 含空格分隔 \"CN US\"", "{\"areas\":[\"CN US\"],\"blacklist\":[]}"),
            ("areas 含逗号组合 \"CN,US\"", "{\"areas\":[\"CN,US\"],\"blacklist\":[]}"),
            ("areas 含 3 字母 USA", "{\"areas\":[\"USA\"],\"blacklist\":[]}"),
            ("blacklist 含非法地址 not-an-ip", "{\"areas\":[\"CN\"],\"blacklist\":[\"not-an-ip\"]}"),
            ("blacklist 含 CIDR 10.0.0.0/8", "{\"areas\":[\"CN\"],\"blacklist\":[\"10.0.0.0/8\"]}"),
            ("blacklist 含超界 999.1.1.1", "{\"areas\":[\"CN\"],\"blacklist\":[\"999.1.1.1\"]}"),
            ("blacklist 含空字符串", "{\"areas\":[\"CN\"],\"blacklist\":[\"\"]}"),
            ("areas 为 null", "{\"areas\":null,\"blacklist\":[]}"),
        };
        var badWrong = new List<string>();
        foreach (var (name, b) in badRequests)
        {
            var res = await PushSigned(Json(b));
            if (res.Status != 400) badWrong.Add($"{name}→HTTP {res.Status} body=[{NetGuardKit.Show(res.Body, 80)}] err={res.Error}");
        }
        r.Add("策略接口 18 种格式/非空名单非法请求全部 400", badWrong.Count == 0, string.Join(" ; ", badWrong));
        var afterBad = await NetGuardKit.HttpGetAsync(pub + "/chat/api/capabilities");
        r.Add("策略接口 非法请求连续 400 后策略仍可用（127.0.0.1 仍放行）", afterBad.Status == 200, $"HTTP {afterBad.Status}");

        // 合法策略：areas=[] 表示 fail-closed（公网拒、未拉黑内网放行）；返回 200 并应用，清退完整黑名单
        var emptyOk = await PushSigned(Json("{\"areas\":[],\"blacklist\":[]}"));
        await Task.Delay(150);
        var afterEmpty = await NetGuardKit.HttpGetAsync(pub + "/chat/api/capabilities");
        r.Add("策略接口 合法签名 areas=[] → 200 {\"ok\":true}，内网回环未拉黑仍放行 200（fail-closed 空名单有效）",
            emptyOk.Status == 200 && emptyOk.Body.Contains("\"ok\":true", StringComparison.Ordinal) && afterEmpty.Status == 200,
            $"HTTP {emptyOk.Status} body=[{NetGuardKit.Show(emptyOk.Body, 120)}] cap={afterEmpty.Status}");

        // 合法变体：地区小写带空格 → 200 且规范化；多余属性被忽略
        var lowerArea = await PushSigned(Json("{\"areas\":[\" cn \"],\"blacklist\":[]}"));
        r.Add("策略接口 areas=[\" cn \"] 小写带空格 → 200（按官方码规范化接受）", lowerArea.Status == 200, $"HTTP {lowerArea.Status} body=[{NetGuardKit.Show(lowerArea.Body, 120)}]");
        var extraProp = await PushSigned(Json("{\"areas\":[\"CN\",\"US\"],\"blacklist\":[],\"extra\":123}"));
        r.Add("策略接口 多余属性 extra 被忽略 → 200", extraProp.Status == 200, $"HTTP {extraProp.Status}");

        // 1 MiB 边界
        string prefix = "{\"areas\":[\"CN\"],\"blacklist\":[],\"pad\":\"";
        string suffix = "\"}";
        int padLen = 1048576 - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
        string exact = prefix + new string('x', padLen) + suffix;
        var exactBytes = Encoding.UTF8.GetBytes(exact);
        var atLimit = await PushSigned(exactBytes);
        r.Add("策略接口 正文正好 1 MiB（1048576 字节，多带 pad 属性）签名正确 → 200", exactBytes.Length == 1048576 && atLimit.Status == 200, $"len={exactBytes.Length} HTTP {atLimit.Status} body=[{NetGuardKit.Show(atLimit.Body, 100)}] err={atLimit.Error}");

        string overHead = $"POST /_net/policy HTTP/1.1\r\nHost: 127.0.0.1:{ctrl}\r\nContent-Type: application/json\r\nContent-Length: 1048577\r\nX-ZXM-Timestamp: {Now()}\r\nX-ZXM-Nonce: {new string('a', 32)}\r\nX-ZXM-Signature: {new string('0', 64)}\r\nConnection: close\r\n\r\n";
        var overCl = await RawHttpStatusAsync("127.0.0.1", ctrl, overHead);
        r.Add("策略接口 Content-Length=1048577（无正文）→ 413（在读正文前按声明拒绝）", overCl.Contains(" 413", StringComparison.Ordinal), "状态行=" + overCl);

        // chunked 超限：16×65536 = 1048576 再来 1 字节 → 1048577
        var chunked = new MemoryStream();
        for (var i = 0; i < 16; i++)
        {
            chunked.Write(Encoding.ASCII.GetBytes("10000\r\n"));
            chunked.Write(new byte[65536]);
            chunked.Write(Encoding.ASCII.GetBytes("\r\n"));
        }
        chunked.Write(Encoding.ASCII.GetBytes("1\r\nA\r\n0\r\n\r\n"));
        string chunkHead = $"POST /_net/policy HTTP/1.1\r\nHost: 127.0.0.1:{ctrl}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nX-ZXM-Timestamp: {Now()}\r\nX-ZXM-Nonce: {new string('b', 32)}\r\nX-ZXM-Signature: {new string('0', 64)}\r\nConnection: close\r\n\r\n";
        var overChunk = await RawHttpStatusAsync("127.0.0.1", ctrl, chunkHead, chunked.ToArray(), 8000);
        r.Add("策略接口 chunked 正文 1048577 字节 → 413（不靠 Content-Length）", overChunk.Contains(" 413", StringComparison.Ordinal), "状态行=" + overChunk);

        // 控制口路径/方法边界
        var wrongPath = await PushSigned(bodyCn, method: "POST", path: "/_net/nothing");
        var wrongMethodGet = await PushSigned(Array.Empty<byte>(), method: "GET", path: "/_net/policy");
        var wrongMethodHealth = await PushSigned(Array.Empty<byte>(), method: "POST", path: "/_net/health");
        r.Add("策略接口 控制口未知路径 /_net/nothing → 404；GET /_net/policy → 404；POST /_net/health → 404",
            wrongPath.Status == 404 && wrongMethodGet.Status == 404 && wrongMethodHealth.Status == 404, $"{wrongPath.Status}/{wrongMethodGet.Status}/{wrongMethodHealth.Status}");

        // ---------- 真实 HTTP 访问令牌（聊天自身鉴权，不受 NetGuard 影响）----------
        string msgUrl = pub + "/chat/api/channels/not-a-channel/messages?limit=1";
        var noTok = await NetGuardKit.HttpGetAsync(msgUrl);
        r.Add("聊天鉴权 无令牌访问受保护接口 → 401", noTok.Status == 401, $"HTTP {noTok.Status} err={noTok.Error}");
        var badTok = await NetGuardKit.HttpGetAsync(msgUrl, "not-a-real-token");
        r.Add("聊天鉴权 伪造令牌 → 401", badTok.Status == 401, $"HTTP {badTok.Status}");
        var validTok = ChatToken.Sign(secret, "1", "tester", 3600);
        var goodTok = await NetGuardKit.HttpGetAsync(msgUrl, validTok);
        r.Add("聊天鉴权 有效令牌进入业务层（非 401；不存在的频道为 403/404 或 200）", goodTok.Status is 200 or 403 or 404, $"HTTP {goodTok.Status} body=[{NetGuardKit.Show(goodTok.Body, 120)}] err={goodTok.Error}");

        // ---------- 拉黑本机回环：旧连接被 Abort、新连接被拒、控制口仍活 ----------
        using var keep = new TcpClient();
        await keep.ConnectAsync("127.0.0.1", port);
        var keepNs = keep.GetStream();
        string keepReq = $"GET /chat/api/capabilities HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: keep-alive\r\n\r\n";
        await NetGuardKit.WriteAsync(keepNs, Encoding.ASCII.GetBytes(keepReq));
        var firstResp = await NetGuardKit.ReadSomeAsync(keepNs, 8192, 3000);
        string firstText = Encoding.ASCII.GetString(firstResp);
        r.Add("聊天旧连接 黑名单前保持可用（收到 HTTP/1.1 200）", firstText.Contains(" 200 ", StringComparison.Ordinal), NetGuardKit.Show(firstText, 180));

        var block = await PushSigned(Json("{\"areas\":[\"CN\"],\"blacklist\":[\"127.0.0.1\"]}"));
        r.Add("策略接口 推送 blacklist=[127.0.0.1] → 200", block.Status == 200, $"HTTP {block.Status}");
        bool eofKeep = await NetGuardKit.WaitEofAsync(keepNs, 5000);
        r.Add("聊天旧连接 推送黑名单后被服务端 Abort（读到 EOF/复位）", eofKeep, "eof=" + eofKeep + " log=" + NetGuardKit.Tail(chat.Out, 300));
        var ctrlHealth2 = await NetGuardKit.HttpGetAsync(ctl + "/_net/health");
        r.Add("聊天控制口 拉黑 127.0.0.1 后 /_net/health 仍 200 ok（控制口不走公网门卫）", ctrlHealth2.Status == 200 && ctrlHealth2.Body.Trim() == "ok", $"HTTP {ctrlHealth2.Status} body=[{ctrlHealth2.Body}] err={ctrlHealth2.Error}");
        var newBlocked = await NetGuardKit.HttpGetAsync(pub + "/chat/api/capabilities");
        await Task.Delay(150);
        r.Add("聊天新连接 拉黑后公网口 capabilities 被拒（Status=0，连接被 Abort）", newBlocked.Status == 0, $"HTTP {newBlocked.Status} err={newBlocked.Error}");
        var blockedLog = chat.Out;
        r.Add("聊天日志 记录拒绝 127.0.0.1 Blacklisted", blockedLog.Contains("拒绝聊天连接，来源=127.0.0.1，原因=Blacklisted", StringComparison.Ordinal), NetGuardKit.Tail(blockedLog, 500));

        // 非法推送不能放松现有黑名单
        var badWhileBlocked = await PushSigned(Json("{\"areas\":[\"CN\"],\"blacklist\":[\"bad\"]}"));
        var stillBlocked = await NetGuardKit.HttpGetAsync(pub + "/chat/api/capabilities");
        r.Add("策略接口 生效中收到非法名单 → 400 且原黑名单保持（新连接仍被拒）", badWhileBlocked.Status == 400 && stillBlocked.Status == 0, $"bad={badWhileBlocked.Status} still={stillBlocked.Status}");
        var blockAgain = await PushSigned(Json("{\"areas\":[\"CN\"],\"blacklist\":[\"127.0.0.1\"]}"));
        r.Add("策略接口 重复推送相同黑名单仍 200（幂等）", blockAgain.Status == 200, $"HTTP {blockAgain.Status}");
        var restore = await PushSigned(Json("{\"areas\":[\"CN\"],\"blacklist\":[]}"));
        await Task.Delay(200);
        var restored = await NetGuardKit.HttpGetAsync(pub + "/chat/api/capabilities");
        r.Add("策略接口 推送空黑名单恢复 → 200，公网口重新 200", restore.Status == 200 && restored.Status == 200, $"push={restore.Status} get={restored.Status} err={restored.Error}");
        r.Add("聊天日志 应用成功次数 ≥6（启动后多次合法推送各一次）", CountOf(chat.Out, "已应用 ZXMS 聊天连接策略") >= 6, "次数=" + CountOf(chat.Out, "已应用 ZXMS 聊天连接策略"));
    }

    // ================================================================ 独立聊天宿主：旧启动参数/缺密钥/缺国家库/端口冲突

    private static async Task RunStandaloneLegacyAsync(SuiteResult r, string root, string debugMs, string debugChat)
    {
        var debugPath = debugChat;
        var chatExe = Path.Combine(debugPath, "ZincXManagerChat.exe");
        var dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");
        var dir = Path.Combine(root, "legacy");
        Directory.CreateDirectory(dir);
        var cfg = Path.Combine(dir, "config.ini");
        File.WriteAllText(cfg, "[net]\r\nnetconnectarea=CN\r\n", new UTF8Encoding(false));
        var absentNet = Path.Combine(dir, "NetConnect.dat");
        byte[] body = Encoding.UTF8.GetBytes("{\"areas\":[\"CN\"],\"blacklist\":[]}");
        long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        async Task<NetGuardKit.HttpResp> Push(int ctrl, string controlSecret)
        {
            var ts = Now();
            var nonce = NetControlAuth.CreateNonce();
            var sig = NetControlAuth.Sign(controlSecret, "POST", "/_net/policy", ts, nonce, body);
            return await NetGuardKit.HttpSendAsync("POST", $"http://127.0.0.1:{ctrl}/_net/policy", body, new[]
            {
                new KeyValuePair<string, string>("X-ZXM-Timestamp", ts.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("X-ZXM-Nonce", nonce),
                new KeyValuePair<string, string>("X-ZXM-Signature", sig),
            });
        }
        const string msgPath = "/chat/api/channels/not-a-channel/messages?limit=1";
        async Task<int> TokenStatusAsync(int port, string chatSecretForToken)
        {
            var token = ChatToken.Sign(chatSecretForToken, "1", "tester", 3600);
            return (await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}{msgPath}", token)).Status;
        }

        // 1) ZXM_CHAT_SECRET 环境变量优先于 --secret（决定聊天令牌密钥）；控制口用独立 ZXM_NET_CONTROL_SECRET；不传 --control-port 时默认 port+1
        const string envSecret = "legacy-env-secret-0123456789abcdef";
        const string argSecret = "legacy-arg-secret-0123456789abcdef";
        const string controlSecret1 = "legacy-control-secret-0123456789ab";
        {
            var args = new[] { "--port", "21921", "--data", Path.Combine(dir, "d1"), "--zxms-config", cfg, "--net-file", absentNet, "--country-db", dbPath, "--secret", argSecret };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = envSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret1 });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            r.Add("旧启动方式 --secret + 环境变量：启动成功、默认控制口=端口+1（21922）",
                up && chat.Out.Contains("控制端口=21922", StringComparison.Ordinal) && chat.Out.Contains("地区=CN", StringComparison.Ordinal) && chat.Out.Contains("黑名单=0", StringComparison.Ordinal),
                NetGuardKit.Show(chat.Out + chat.Err, 900));
            var h = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21922/_net/health");
            r.Add("旧启动方式 默认控制口 21922 /_net/health → 200 ok", h.Status == 200 && h.Body.Trim() == "ok", $"HTTP {h.Status} body=[{h.Body}] err={h.Error}");
            var withCtrl = await Push(21922, controlSecret1);
            var withEnv = await Push(21922, envSecret);
            var withArg = await Push(21922, argSecret);
            r.Add("控制口独立密钥 用 ZXM_NET_CONTROL_SECRET 签 200；用聊天密钥（env 或 --secret）签策略均 401",
                withCtrl.Status == 200 && withEnv.Status == 401 && withArg.Status == 401, $"ctrl={withCtrl.Status} env={withEnv.Status} arg={withArg.Status}");
            int envTok = await TokenStatusAsync(21921, envSecret);
            int argTok = await TokenStatusAsync(21921, argSecret);
            r.Add("聊天令牌密钥优先级 环境变量 ZXM_CHAT_SECRET 压过 --secret（env 令牌进入业务层非 401 / --secret 令牌 401）",
                envTok is 200 or 403 or 404 && argTok == 401, $"env={envTok} arg={argTok}");
        }

        // 2) 无聊天密钥环境变量时 --secret 仍作为聊天令牌密钥；控制口仍需独立密钥
        {
            const string onlyArg = "legacy-only-arg-0123456789abcdef";
            const string controlSecret2 = "legacy-control-secret-0123456789cd";
            var args = new[] { "--port", "21923", "--data", Path.Combine(dir, "d2"), "--zxms-config", cfg, "--net-file", absentNet, "--country-db", dbPath, "--secret", onlyArg };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_NET_CONTROL_SECRET"] = controlSecret2 });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            r.Add("旧启动方式 只给 --secret（无聊天密钥环境变量）：启动成功、控制口 21924", up && chat.Out.Contains("控制端口=21924", StringComparison.Ordinal), NetGuardKit.Show(chat.Out + chat.Err, 700));
            var pushed = await Push(21924, controlSecret2);
            var pushByArg = await Push(21924, onlyArg);
            var h = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21924/_net/health");
            r.Add("旧启动方式 --secret 仍作为聊天令牌密钥（令牌非 401）；策略推送须用独立控制密钥（控制密钥 200 / --secret 签策略 401）、健康检查 200",
                pushed.Status == 200 && pushByArg.Status == 401 && h.Status == 200, $"push={pushed.Status} pushByArg={pushByArg.Status} health={h.Status}");
            int argTok = await TokenStatusAsync(21923, onlyArg);
            r.Add("旧启动方式 --secret 令牌进入业务层（非 401）", argTok is 200 or 403 or 404, $"argTok={argTok}");
        }

        // 2b) 独立控制密钥缺失/过短/与聊天密钥相同：拒绝启动，退出码 2
        {
            const string chatSecret2b = "legacy-control-missing-chat-012345ab";
            var args = new[] { "--port", "21953", "--data", Path.Combine(dir, "d2b"), "--zxms-config", cfg, "--net-file", absentNet, "--country-db", dbPath };
            using (var chatNoCtrl = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret2b }))
            {
                bool exited = chatNoCtrl.WaitExit(10000);
                string combined = chatNoCtrl.Out + "\n" + chatNoCtrl.Err;
                r.Add("控制口密钥 缺失 ZXM_NET_CONTROL_SECRET：退出码 2、stderr 含「控制口密钥缺失或过短」「拒绝启动」、端口未监听",
                    exited && chatNoCtrl.ExitCode == 2 && combined.Contains("控制口密钥缺失或过短", StringComparison.Ordinal) && combined.Contains("拒绝启动", StringComparison.Ordinal) && !await NetGuardKit.WaitPortAsync("127.0.0.1", 21953, 400),
                    $"exited={exited} code={chatNoCtrl.ExitCode} out=[{NetGuardKit.Tail(combined, 500)}]");
            }
            using (var chatShort = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret2b, ["ZXM_NET_CONTROL_SECRET"] = new string('k', 31) }))
            {
                bool exited = chatShort.WaitExit(10000);
                string combined = chatShort.Out + "\n" + chatShort.Err;
                // 31 字符：边界前一档必须拒绝；32 字符边界由其它用例的合法密钥证明
                r.Add("控制口密钥 31 字符（过短）：退出码 2、stderr 含「控制口密钥缺失或过短」「拒绝启动」",
                    exited && chatShort.ExitCode == 2 && combined.Contains("控制口密钥缺失或过短", StringComparison.Ordinal) && combined.Contains("拒绝启动", StringComparison.Ordinal),
                    $"exited={exited} code={chatShort.ExitCode} len=31 out=[{NetGuardKit.Tail(combined, 500)}]");
            }
            using (var chatSame = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret2b, ["ZXM_NET_CONTROL_SECRET"] = chatSecret2b }))
            {
                bool exited = chatSame.WaitExit(10000);
                string combined = chatSame.Out + "\n" + chatSame.Err;
                r.Add("控制口密钥 与聊天密钥相同：退出码 2、stderr 含「控制口密钥与聊天密钥相同」「拒绝启动」",
                    exited && chatSame.ExitCode == 2 && combined.Contains("控制口密钥与聊天密钥相同", StringComparison.Ordinal) && combined.Contains("拒绝启动", StringComparison.Ordinal),
                    $"exited={exited} code={chatSame.ExitCode} out=[{NetGuardKit.Tail(combined, 500)}]");
            }
            using (var chatBoundary = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret2b, ["ZXM_NET_CONTROL_SECRET"] = "0123456789abcdef0123456789abcdef" }))
            {
                bool up = chatBoundary.WaitForOutOrErr("聊天宿主启动", 15000);
                var pushedBoundary = await Push(21954, "0123456789abcdef0123456789abcdef");
                r.Add("控制口密钥 32 字符（最小长度边界）：启动成功、控制密钥签名推送 200",
                    up && chatBoundary.Out.Contains("控制端口=21954", StringComparison.Ordinal) && pushedBoundary.Status == 200,
                    $"up={up} push={pushedBoundary.Status} out=[{NetGuardKit.Tail(chatBoundary.Out + chatBoundary.Err, 500)}]");
            }
        }

        // 3) 缺密钥：拒绝启动，退出码 2
        {
            var args = new[] { "--port", "21927", "--data", Path.Combine(dir, "d3"), "--zxms-config", cfg, "--net-file", absentNet };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args);
            bool exited = chat.WaitExit(10000);
            string combined = chat.Out + "\n" + chat.Err;
            r.Add("缺密钥 聊天宿主拒绝启动：退出码 2、stderr 含「缺少签名密钥」与「拒绝启动」、端口未监听",
                exited && chat.ExitCode == 2 && combined.Contains("缺少签名密钥", StringComparison.Ordinal) && combined.Contains("拒绝启动", StringComparison.Ordinal) && !await NetGuardKit.WaitPortAsync("127.0.0.1", 21927, 400),
                $"exited={exited} code={chat.ExitCode} out=[{NetGuardKit.Tail(combined, 500)}]");
        }

        // 4) 缺国家库：日志两条（不可用 + 公网拒绝），本地回环仍放行
        {
            const string secret = "legacy-dbmiss-secret-0123456789abcdef";
            const string controlSecret4 = "legacy-dbmiss-control-0123456789abcd";
            var args = new[] { "--port", "21925", "--data", Path.Combine(dir, "d4"), "--zxms-config", cfg, "--net-file", absentNet, "--country-db", Path.Combine(dir, "no-such.mmdb") };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = secret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret4 });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            string outText = chat.Out;
            r.Add("缺国家库 启动日志：国家库可用=False + 警告「国家库缺失或无法打开，公网连接将被拒绝」",
                up && outText.Contains("国家库可用=False", StringComparison.Ordinal) && outText.Contains("国家库缺失或无法打开，公网连接将被拒绝", StringComparison.Ordinal),
                NetGuardKit.Show(outText, 900));
            var h = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21926/_net/health");
            var cap = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21925/chat/api/capabilities");
            r.Add("缺国家库 本地回环仍放行：控制口 200 ok、公网口 capabilities 200", h.Status == 200 && h.Body.Trim() == "ok" && cap.Status == 200, $"health={h.Status} cap={cap.Status} err={cap.Error}");
            var pushed = await Push(21926, controlSecret4);
            r.Add("缺国家库 情形下策略推送仍 200（启动未崩）", pushed.Status == 200, $"HTTP {pushed.Status}");
        }

        // 5) --control-port 与 --port 相同：拒绝启动（退出码 2）
        {
            const string secret = "legacy-conflict-secret-0123456789abcdef";
            const string controlSecret5 = "legacy-conflict-control-0123456789ab";
            var args = new[] { "--port", "21928", "--control-port", "21928", "--data", Path.Combine(dir, "d5"), "--zxms-config", cfg, "--net-file", absentNet, "--country-db", dbPath };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = secret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret5 });
            bool exited = chat.WaitExit(10000);
            string combined = chat.Out + "\n" + chat.Err;
            r.Add("端口冲突 --control-port=--port：拒绝启动退出码 2、报「控制端口与聊天端口冲突」", exited && chat.ExitCode == 2 && combined.Contains("控制端口与聊天端口冲突", StringComparison.Ordinal),
                $"exited={exited} code={chat.ExitCode} out=[{NetGuardKit.Tail(combined, 500)}]");
            await Task.Delay(100);
        }

        // 6) 启动期黑名单：--net-file 含 127.0.0.1，未推送任何策略前公网口即被拒（控制口仍通）
        {
            const string startupSecret = "legacy-startup-file-secret-0123456789abcdef";
            const string controlSecret6 = "legacy-startup-control-0123456789abc";
            var startupDir = Path.Combine(dir, "d6");
            Directory.CreateDirectory(startupDir);
            var blockedNet = Path.Combine(startupDir, "NetConnect.dat");
            File.WriteAllText(blockedNet, "127.0.0.1\n10.99.88.77\n", new UTF8Encoding(false));
            var args = new[] { "--port", "21929", "--data", Path.Combine(startupDir, "data"), "--zxms-config", cfg, "--net-file", blockedNet, "--country-db", dbPath };
            using var chat6 = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = startupSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret6 });
            bool up6 = chat6.WaitForOutOrErr("聊天宿主启动", 15000);
            r.Add("启动期黑名单 启动日志：黑名单=2（--net-file 初始读出）",
                up6 && chat6.Out.Contains("黑名单=2", StringComparison.Ordinal), NetGuardKit.Show(chat6.Out + chat6.Err, 800));
            await Task.Delay(150);
            var initBlocked = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21929/chat/api/capabilities");
            await Task.Delay(200);
            r.Add("启动期黑名单 --net-file 含 127.0.0.1：未推送策略前公网口连接被拒（Status=0）并记 Blacklisted 日志",
                initBlocked.Status == 0 && chat6.Out.Contains("拒绝聊天连接，来源=127.0.0.1，原因=Blacklisted", StringComparison.Ordinal),
                $"HTTP {initBlocked.Status} err={initBlocked.Error} | {NetGuardKit.Tail(chat6.Out, 500)}");
            var ctl6 = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21930/_net/health");
            var pushed6 = await Push(21930, controlSecret6);
            await Task.Delay(250);
            var after6 = await NetGuardKit.HttpGetAsync("http://127.0.0.1:21929/chat/api/capabilities");
            r.Add("启动期黑名单 推送黑名单=[] 后回环恢复：策略 200、capabilities 200、控制口 200 ok",
                pushed6.Status == 200 && ctl6.Status == 200 && ctl6.Body.Trim() == "ok" && after6.Status == 200,
                $"push={pushed6.Status} ctl={ctl6.Status} cap={after6.Status} err={after6.Error}");
        }
    }

    // ================================================================ 独立聊天宿主：地区配置 fail-closed 与 defer / 推送切换

    private static async Task RunStandaloneFailClosedAsync(SuiteResult r, string root, string debugMs, string debugChat)
    {
        var debugPath = debugChat;
        var chatExe = Path.Combine(debugPath, "ZincXManagerChat.exe");
        var dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");
        var dir = Path.Combine(root, "fail-closed");
        Directory.CreateDirectory(dir);
        const string chatSecret = "fail-closed-secret-0123456789abcdef";
        const string controlSecret = "fail-closed-control-secret-01234567";
        const string nonLocal = "26.38.105.43";

        string ExpectedReason(string ip)
        {
            using var db = new IpCountryDb(dbPath);
            var lk = db.Lookup(IPAddress.Parse(ip));
            return !lk.DatabaseAvailable ? "DatabaseUnavailable" : lk.CountryCode is null ? "UnknownLocation" : lk.CountryCode == "CN" ? "Allowed" : "CountryNotAllowed";
        }

        async Task<NetGuardKit.HttpResp> PushTextAsync(int ctrl, string signingSecret, string text)
        {
            var body = Encoding.UTF8.GetBytes(text);
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nonce = NetControlAuth.CreateNonce();
            var sig = NetControlAuth.Sign(signingSecret, "POST", "/_net/policy", ts, nonce, body);
            return await NetGuardKit.HttpSendAsync("POST", $"http://127.0.0.1:{ctrl}/_net/policy", body, new[]
            {
                new KeyValuePair<string, string>("X-ZXM-Timestamp", ts.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("X-ZXM-Nonce", nonce),
                new KeyValuePair<string, string>("X-ZXM-Signature", sig),
            });
        }

        // 1) [net] 内非法地区码 ZZ：独立聊天判配置无效，拒绝非内网源；回环仍放行；推有效策略后按国家库判定
        {
            int port = 21931, ctrl = 21932;
            var cfg1 = Path.Combine(dir, "cfg-zz.ini");
            File.WriteAllText(cfg1, "\r\n[net]\r\nnetconnectarea=ZZ &连接地区\r\n", new UTF8Encoding(false));
            var args = new[] { "--port", port.ToString(), "--data", Path.Combine(dir, "d1"), "--zxms-config", cfg1, "--net-file", Path.Combine(dir, "net1.dat"), "--country-db", dbPath };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            string boot = chat.Out;
            bool invalidBoot = boot.Contains("聊天端口=21931，控制端口=21932，地区配置无效，拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal)
                && boot.Contains("连接地区配置无效：地区码无效，使用 ISO 官方二字母码。原值：「ZZ」。；已拒绝非内网连接，请修正", StringComparison.Ordinal)
                && boot.Contains(cfg1, StringComparison.Ordinal);
            r.Add("独立聊天 fail-closed [net]=ZZ 启动日志：地区配置无效、拒绝非内网连接，并报原值「ZZ」与配置文件路径", up && invalidBoot, NetGuardKit.Show(boot + chat.Err, 1400));
            await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
            var h = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
            var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            r.Add("独立聊天 fail-closed [net]=ZZ 回环仍放行（capabilities 200）、控制口 health 200 ok", h.Status == 200 && h.Body.Trim() == "ok" && cap.Status == 200, $"health={h.Status} cap={cap.Status} err={cap.Error}");
            var nl = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            bool nlLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因=ConfigurationInvalid", StringComparison.Ordinal), 6000));
            r.Add($"独立聊天 fail-closed [net]=ZZ 非内网源 {nonLocal} 被拒（无 200 响应）并记 ConfigurationInvalid",
                !nl.Contains(" 200 ", StringComparison.Ordinal) && nlLog, $"resp=[{NetGuardKit.Show(nl, 200)}] log={nlLog}");

            var pushCn = await PushTextAsync(ctrl, controlSecret, "{\"areas\":[\"CN\"],\"blacklist\":[]}");
            bool applied = await Task.Run(() => WaitUntil(() => chat.Out.Contains("已应用 ZXMS 聊天连接策略", StringComparison.Ordinal), 5000));
            string exp = ExpectedReason(nonLocal);
            Log($"USABILITY nonLocalCountry={nonLocal} country={exp} (standalone fail-closed)");
            await Task.Delay(1200);
            var nlAfter = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            if (exp == "Allowed")
            {
                r.Add("独立聊天 fail-closed 签名推送 areas=[CN] → 200 并应用；国家库判定 CN 的非内网源恢复 200",
                    pushCn.Status == 200 && applied && nlAfter.Contains(" 200 ", StringComparison.Ordinal), $"push={pushCn.Status} applied={applied} resp=[{NetGuardKit.Show(nlAfter, 160)}]");
            }
            else
            {
                bool denyAfter = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因={exp}", StringComparison.Ordinal), 6000));
                r.Add($"独立聊天 fail-closed 签名推送 areas=[CN] → 200 并应用；非内网源 {nonLocal} 按国家库判定被拒（{exp}）",
                    pushCn.Status == 200 && applied && !nlAfter.Contains(" 200 ", StringComparison.Ordinal) && denyAfter, $"push={pushCn.Status} applied={applied} resp=[{NetGuardKit.Show(nlAfter, 200)}] denyLog={denyAfter}");
            }
        }

        // 2) 配置写在 [zxms] 而不是 [net]：缺 [net] 分组 → fail-closed
        {
            int port = 21937;
            var cfg2 = Path.Combine(dir, "cfg-wrong-group.ini");
            File.WriteAllText(cfg2, "[zxms]\r\nnetconnectarea=CN\r\n", new UTF8Encoding(false));
            var args = new[] { "--port", port.ToString(), "--data", Path.Combine(dir, "d2"), "--zxms-config", cfg2, "--net-file", Path.Combine(dir, "net2.dat"), "--country-db", dbPath };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            string boot = chat.Out;
            bool invalidBoot = boot.Contains("聊天端口=21937，控制端口=21938，地区配置无效，拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal)
                && boot.Contains("连接地区配置无效：配置缺少 [net] 分组，补齐后重试。；已拒绝非内网连接，请修正", StringComparison.Ordinal);
            r.Add("独立聊天 fail-closed 配置只在 [zxms] 段（缺 [net]）：报「配置缺少 [net] 分组」并拒绝非内网连接", up && invalidBoot, NetGuardKit.Show(boot + chat.Err, 1400));
            await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
            var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            var nl = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            bool nlLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因=ConfigurationInvalid", StringComparison.Ordinal), 6000));
            r.Add($"独立聊天 fail-closed 缺 [net] 回环仍 200、非内网源 {nonLocal} 被拒并记 ConfigurationInvalid",
                cap.Status == 200 && !nl.Contains(" 200 ", StringComparison.Ordinal) && nlLog, $"cap={cap.Status} resp=[{NetGuardKit.Show(nl, 200)}] log={nlLog}");
        }

        // 3) netconnectarea 重复：fail-closed，报首个原值
        {
            int port = 21939;
            var cfg3 = Path.Combine(dir, "cfg-dup.ini");
            File.WriteAllText(cfg3, "[net]\r\nnetconnectarea=CN\r\n[net]\r\nnetconnectarea=US\r\n", new UTF8Encoding(false));
            var args = new[] { "--port", port.ToString(), "--data", Path.Combine(dir, "d3"), "--zxms-config", cfg3, "--net-file", Path.Combine(dir, "net3.dat"), "--country-db", dbPath };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            string boot = chat.Out;
            bool invalidBoot = boot.Contains("聊天端口=21939，控制端口=21940，地区配置无效，拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal)
                && boot.Contains("连接地区配置无效：netconnectarea 重复，只保留一条。；已拒绝非内网连接，请修正", StringComparison.Ordinal);
            r.Add("独立聊天 fail-closed 两个 [net] 各写一次 netconnectarea：报「netconnectarea 重复，只保留一条」并拒外网", up && invalidBoot, NetGuardKit.Show(boot + chat.Err, 1400));
            await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
            var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            var nl = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            bool nlLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因=ConfigurationInvalid", StringComparison.Ordinal), 6000));
            r.Add($"独立聊天 fail-closed 重复键 回环仍 200、非内网源 {nonLocal} 被拒并记 ConfigurationInvalid",
                cap.Status == 200 && !nl.Contains(" 200 ", StringComparison.Ordinal) && nlLog, $"cap={cap.Status} resp=[{NetGuardKit.Show(nl, 200)}] log={nlLog}");
        }

        // 4) --zxms-config 指向不存在的文件：fail-closed，回环可用
        {
            int port = 21941;
            var cfg4 = Path.Combine(dir, "no-such-config.ini");
            try { if (File.Exists(cfg4)) File.Delete(cfg4); } catch { }
            var args = new[] { "--port", port.ToString(), "--data", Path.Combine(dir, "d4"), "--zxms-config", cfg4, "--net-file", Path.Combine(dir, "net4.dat"), "--country-db", dbPath };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            string boot = chat.Out;
            bool invalidBoot = boot.Contains("聊天端口=21941，控制端口=21942，地区配置无效，拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal)
                && boot.Contains("连接地区配置无效：配置文件缺失，补齐配置后重试。；已拒绝非内网连接，请修正", StringComparison.Ordinal)
                && boot.Contains(cfg4, StringComparison.Ordinal);
            r.Add("独立聊天 fail-closed --zxms-config 文件缺失：报「配置文件缺失」并拒绝非内网连接", up && invalidBoot, NetGuardKit.Show(boot + chat.Err, 1400));
            await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
            var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            var nl = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            bool nlLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因=ConfigurationInvalid", StringComparison.Ordinal), 6000));
            r.Add($"独立聊天 fail-closed 文件缺失 回环仍 200、非内网源 {nonLocal} 被拒并记 ConfigurationInvalid",
                cap.Status == 200 && !nl.Contains(" 200 ", StringComparison.Ordinal) && nlLog, $"cap={cap.Status} resp=[{NetGuardKit.Show(nl, 200)}] log={nlLog}");
        }

        // 5) --defer-policy（ZXMS 托管时追加）：不读不合法配置、不报配置错；推空地区表示 fail-closed（公网拒、内网未拉黑仍通、黑名单优先）；
        //    非空但含非法地区码仍 400 并保留旧策略；推有效地区后按国家库切换
        {
            int port = 21945, ctrl = 21946;
            var cfg5 = Path.Combine(dir, "cfg-defer.ini");
            File.WriteAllText(cfg5, "[net]\r\nnetconnectarea=ZZ\r\n", new UTF8Encoding(false));
            var args = new[] { "--port", port.ToString(), "--data", Path.Combine(dir, "d5"), "--zxms-config", cfg5, "--net-file", Path.Combine(dir, "net5.dat"), "--country-db", dbPath, "--defer-policy" };
            using var chat = NetGuardKit.ChatProc.Start(chatExe, debugPath, args, new Dictionary<string, string> { ["ZXM_CHAT_SECRET"] = chatSecret, ["ZXM_NET_CONTROL_SECRET"] = controlSecret });
            bool up = chat.WaitForOutOrErr("聊天宿主启动", 15000);
            string boot = chat.Out + "\n" + chat.Err;
            bool deferBoot = boot.Contains("聊天端口=21945，控制端口=21946，等待宿主推送策略，推送前拒绝非内网连接，黑名单=0，国家库可用=True", StringComparison.Ordinal)
                && !boot.Contains("地区配置无效", StringComparison.Ordinal) && !boot.Contains("连接地区配置无效", StringComparison.Ordinal);
            r.Add("独立聊天 --defer-policy 即使配置文件是 ZZ 也不读不报错：启动日志为等待宿主推送策略", up && deferBoot, NetGuardKit.Show(boot, 1200));
            await NetGuardKit.WaitPortAsync("127.0.0.1", port, 8000);
            var h = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
            var cap = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            var nl = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            bool nlLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因=ConfigurationInvalid", StringComparison.Ordinal), 6000));
            r.Add($"独立聊天 --defer-policy 推送前回环 200、health 200 ok，非内网源 {nonLocal} 被拒并记 ConfigurationInvalid",
                h.Status == 200 && h.Body.Trim() == "ok" && cap.Status == 200 && !nl.Contains(" 200 ", StringComparison.Ordinal) && nlLog,
                $"health={h.Status} cap={cap.Status} resp=[{NetGuardKit.Show(nl, 200)}] log={nlLog}");

            int Applied() => chat.Out.Split("已应用 ZXMS 聊天连接策略").Length - 1;
            int appliedBefore = Applied();
            var emptyPush = await PushTextAsync(ctrl, controlSecret, "{\"areas\":[],\"blacklist\":[]}");
            bool emptyApplied = await Task.Run(() => WaitUntil(() => Applied() > appliedBefore, 5000));
            await Task.Delay(200);
            var capEmpty = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            // 推完空地区再探一次公网源：仍必须被拒（每次来源每秒只记一条拒绝日志，先等 1.2 秒）
            await Task.Delay(1200);
            var nlEmpty = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            bool nlEmptyDenied = !nlEmpty.Contains(" 200 ", StringComparison.Ordinal);
            r.Add("独立聊天 --defer-policy 推送 areas=[] → 200 已应用；内网回环未拉黑仍 200，公网源仍被拒（fail-closed）",
                emptyPush.Status == 200 && emptyPush.Body.Contains("\"ok\":true", StringComparison.Ordinal) && emptyApplied
                && capEmpty.Status == 200 && nlEmptyDenied,
                $"push={emptyPush.Status} body=[{NetGuardKit.Show(emptyPush.Body, 160)}] applied={emptyApplied} cap={capEmpty.Status} nl=[{NetGuardKit.Show(nlEmpty, 200)}]");

            // 黑名单优先：空地区下把回环 127.0.0.1 拉黑 → 回环新连接被拒、控制口探活不受影响
            int appliedBeforeBl = Applied();
            var blPush = await PushTextAsync(ctrl, controlSecret, "{\"areas\":[],\"blacklist\":[\"127.0.0.1\"]}");
            bool blApplied = await Task.Run(() => WaitUntil(() => Applied() > appliedBeforeBl, 5000));
            await Task.Delay(200);
            var capBl = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            var hBl = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{ctrl}/_net/health");
            bool blDenyLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains("拒绝聊天连接，来源=127.0.0.1，原因=Blacklisted。", StringComparison.Ordinal), 2500));
            if (!blDenyLog)
            {
                // 拒绝日志全局每秒只记一条，上一次公网源拒绝刚占用配额：隔 1.2 秒再连一次等日志落地
                await Task.Delay(1200);
                await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
                blDenyLog = await Task.Run(() => WaitUntil(() => chat.Out.Contains("拒绝聊天连接，来源=127.0.0.1，原因=Blacklisted。", StringComparison.Ordinal), 5000));
            }
            r.Add("独立聊天 空地区下推黑名单 [127.0.0.1] → 200 已应用；回环被拒（黑名单优先于内网放行）并记 Blacklisted，控制口 health 仍 200 ok",
                blPush.Status == 200 && blApplied && !capBl.Body.Contains(" 200 ", StringComparison.Ordinal) && hBl.Status == 200 && hBl.Body.Trim() == "ok" && blDenyLog,
                $"push={blPush.Status} applied={blApplied} capStatus={capBl.Status} resp=[{NetGuardKit.Show(capBl.Body, 160)}] health={hBl.Status} denyLog={blDenyLog}");

            // 非空但含非法地区码：仍 400，且旧策略（回环已被拉黑）保持不变
            var badOne = await PushTextAsync(ctrl, controlSecret, "{\"areas\":[\"ZZ\"],\"blacklist\":[]}");
            var badTwo = await PushTextAsync(ctrl, controlSecret, "{\"areas\":[\"CN\",\"ZZ\"],\"blacklist\":[]}");
            await Task.Delay(200);
            var capUnchanged = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            r.Add("独立聊天 推非法非空地区 [\"ZZ\"] 与 [\"CN\",\"ZZ\"] → 均 400；旧策略保留（回环仍被黑名单拒绝）",
                badOne.Status == 400 && badTwo.Status == 400 && !capUnchanged.Body.Contains(" 200 ", StringComparison.Ordinal),
                $"one={badOne.Status} two={badTwo.Status} capStatus={capUnchanged.Status}");

            var pushCn = await PushTextAsync(ctrl, controlSecret, "{\"areas\":[\"CN\"],\"blacklist\":[]}");
            bool applied = await Task.Run(() => WaitUntil(() => Applied() > appliedBeforeBl + 1, 5000));
            string exp = ExpectedReason(nonLocal);
            await Task.Delay(1200);
            var nlAfter = await SourceHttpProbeAsync(nonLocal, nonLocal, port, "/chat/api/capabilities");
            var capAfter = await NetGuardKit.HttpGetAsync($"http://127.0.0.1:{port}/chat/api/capabilities");
            if (exp == "Allowed")
            {
                r.Add("独立聊天 --defer-policy 推 areas=[CN] → 200 并切换；非内网源按国家库=CN 放行（200）",
                    pushCn.Status == 200 && applied && capAfter.Status == 200 && nlAfter.Contains(" 200 ", StringComparison.Ordinal), $"push={pushCn.Status} applied={applied} cap={capAfter.Status} resp=[{NetGuardKit.Show(nlAfter, 160)}]");
            }
            else
            {
                bool denyAfter = await Task.Run(() => WaitUntil(() => chat.Out.Contains($"拒绝聊天连接，来源={nonLocal}，原因={exp}", StringComparison.Ordinal), 6000));
                r.Add($"独立聊天 --defer-policy 推 areas=[CN] → 200 并切换；非内网源 {nonLocal} 按国家库判定被拒（{exp}）",
                    pushCn.Status == 200 && applied && capAfter.Status == 200 && !nlAfter.Contains(" 200 ", StringComparison.Ordinal) && denyAfter, $"push={pushCn.Status} applied={applied} cap={capAfter.Status} resp=[{NetGuardKit.Show(nlAfter, 200)}] denyLog={denyAfter}");
            }
        }
    }
}
