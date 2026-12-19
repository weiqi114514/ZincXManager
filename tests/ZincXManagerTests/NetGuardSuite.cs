using System.Net;
using System.Reflection;
using System.Text;
using ZincXManagerShared.Network;
using ZincXManagerShared.Security.NetGuard;

namespace ZincXManagerTests;

/// <summary>
/// 套件 50：网络安全线（NetGuard）。三条线：正常/异常行为走真实进程与真实 Socket，
/// 纯逻辑（地区名单/地址归类/限额/策略/签名/存储/守卫）进程内直测，易用性量操作步数。
/// 只读被测对象；自己起临时目录、临时端口，结束清理。
/// </summary>
public static partial class NetGuardSuite
{
    private static readonly object LogLock = new();
    private static readonly List<string> Evidence = new();

    internal static void Log(string line)
    {
        lock (LogLock) Evidence.Add($"[{DateTime.Now:HH:mm:ss.fff}] {line}");
    }

    private static void DumpLogs(string ws, string root)
    {
        try
        {
            var dir = Path.Combine(ws, "_qa", "sec-r2", "logs");
            Directory.CreateDirectory(dir);
            string text;
            lock (LogLock) text = string.Join(Environment.NewLine, Evidence);
            File.WriteAllText(Path.Combine(dir, "netguard-suite-evidence.log"), text, new UTF8Encoding(false));
            foreach (var f in Directory.GetFiles(root, "*.log", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '_').Replace('/', '_');
                try { File.Copy(f, Path.Combine(dir, "tmp-" + rel), true); } catch { }
            }
        }
        catch { }
    }

    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs, string debugChat)
    {
        var r = new SuiteResult { Name = "50 网络安全 NetGuard（黑白名单/地区/限额/聊天策略/控制口）" };
        results.Add(r);
        var root = Path.Combine(Path.GetTempPath(), "zxm-netguard-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        Log($"root={root} debugMs={debugMs} debugChat={debugChat}");
        try
        {
            try { await RunPureAsync(r, root, debugMs); }
            catch (Exception ex) { r.Add("纯逻辑段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunUnit2Async(r, root); }
            catch (Exception ex) { r.Add("纯逻辑段二未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunStoreRetryAsync(r, root, debugMs); }
            catch (Exception ex) { r.Add("存储重试段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunCountryDbCasesAsync(r, root, debugMs, debugChat); }
            catch (Exception ex) { r.Add("国家库段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunPolicyPushCasesAsync(r, root); }
            catch (Exception ex) { r.Add("策略推送段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunPacketSocketTimeoutCasesAsync(r, root, debugMs); }
            catch (Exception ex) { r.Add("Tcp 超时段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunSecretFlowAsync(r, root, debugMs, debugChat); }
            catch (Exception ex) { r.Add("控制口密钥段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunFailClosedStartupAsync(r, root, debugMs, debugChat); }
            catch (Exception ex) { r.Add("黑名单读取 fail-closed 启动段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunStandaloneChatAsync(r, root, debugMs, debugChat); }
            catch (Exception ex) { r.Add("独立聊天宿主段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunStandaloneLegacyAsync(r, root, debugMs, debugChat); }
            catch (Exception ex) { r.Add("独立聊天宿主兼容段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunStandaloneFailClosedAsync(r, root, debugMs, debugChat); }
            catch (Exception ex) { r.Add("独立聊天宿主配置 fail-closed 段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunZxmsAsync(r, ws, debugMs, debugChat, root); }
            catch (Exception ex) { r.Add("ZXMS 真实实例段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }

            try { await RunInvalidStartupAsync(r, ws, debugMs, debugChat, root); }
            catch (Exception ex) { r.Add("启动回退与写盘失败段未抛异常", false, ex.GetType().Name + ": " + ex.Message + " @ " + ex.StackTrace?.Split('\n').FirstOrDefault()); }
        }
        finally
        {
            DumpLogs(ws, root);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ------------------------------------------------------------------ 纯逻辑

    private static async Task RunPureAsync(SuiteResult r, string root, string debugMs)
    {
        var dir = Path.Combine(root, "unit");
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(debugMs, "Data", "GeoLite2-Country.mmdb");
        bool eq(IReadOnlyList<string> a, params string[] b) => a.Count == b.Length && a.Zip(b).All(p => p.First == p.Second);

        // ---------- 地区名单 ----------
        r.Add("地区 249 个官方码", typeof(AreaList).GetField("OfficialCodes", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) is HashSet<string> codes && codes.Count == 249,
            "实际=" + (typeof(AreaList).GetField("OfficialCodes", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as HashSet<string>)?.Count);
        bool ok = AreaList.TryParse(" cn , US,cN ", out var a1, out var e1);
        r.Add("地区 cn, US,cN 规范化=CN,US", ok && eq(a1, "CN", "US"), "ok=" + ok + " 值=" + string.Join(",", a1) + " err=" + e1);
        ok = AreaList.TryParse("us, cn,US", out var a2, out _);
        r.Add("地区 us, cn,US 规范化=US,CN（保序去重）", ok && eq(a2, "US", "CN"), string.Join(",", a2));
        ok = AreaList.TryParse("CN,HK,MO,TW,US,GB,AX,BQ,CW,SX,SS", out var a3, out var e3);
        r.Add("地区 合法多码全部接受", ok && a3.Count == 11, "ok=" + ok + " n=" + a3.Count + " err=" + e3);
        var badCodes = new[] { "ZZ", "XK", "UK", "EU", "AN", "CS", "SU", "CHN", "C1", "C N", "中国" };
        var badAccepted = new List<string>();
        foreach (var bc in badCodes)
        {
            if (AreaList.TryParse(bc, out _, out _)) badAccepted.Add(bc);
        }
        r.Add("地区 非法码 ZZ/XK/UK/EU/AN/CS/SU/CHN/C1/中文全部拒绝", badAccepted.Count == 0, "误收=" + string.Join("|", badAccepted));
        r.Add("地区 空值/空项/尾逗号拒绝（含空项提示）",
            !AreaList.TryParse(null, out _, out var e4) && e4.Contains("空项")
            && !AreaList.TryParse("", out _, out _) && !AreaList.TryParse("  ", out _, out _)
            && !AreaList.TryParse(",CN", out _, out _) && !AreaList.TryParse("CN,,US", out _, out _),
            "null=" + e4);
        ok = AreaList.TryParse("CN,", out _, out var e5);
        r.Add("地区 尾逗号 CN, 拒绝并提示含空项", !ok && e5.Contains("空项"), "ok=" + ok + " err=" + e5);
        r.Add("地区 大小写不敏感判断 IsOfficial(cn/Us/US/ZZ)",
            AreaList.IsOfficial("cn") && AreaList.IsOfficial("Us") && AreaList.IsOfficial("US") && !AreaList.IsOfficial("ZZ") && !AreaList.IsOfficial("USA"));
        r.Add("地区 默认值 CN", AreaList.DefaultCode == "CN", AreaList.DefaultCode);

        // ---------- IpAddressUtil ----------
        var localSamples = new[] { "10.0.0.0", "10.255.255.255", "172.16.0.0", "172.31.255.255", "192.168.0.0", "192.168.255.255", "127.0.0.1", "169.254.1.1", "::1", "fe80::1", "febf::1", "fc00::1", "fd12:3456::1" };
        var publicSamples = new[] { "172.15.255.255", "172.32.0.0", "192.169.0.0", "11.0.0.0", "8.8.8.8", "223.5.5.5", "1.1.1.1", "100.64.0.1", "fe00::1", "fec0::1", "ffff::1", "2001:db8::1" };
        var wrongLocal = localSamples.Where(s => !IpAddressUtil.IsLocal(IpAddressUtil.Normalize(IPAddress.Parse(s))!)).ToList();
        var wrongPublic = publicSamples.Where(s => IpAddressUtil.IsLocal(IpAddressUtil.Normalize(IPAddress.Parse(s))!)).ToList();
        r.Add("地址 内网边界全部判内网", wrongLocal.Count == 0, "漏判=" + string.Join("|", wrongLocal));
        r.Add("地址 公网/保留边界全部判非内网", wrongPublic.Count == 0, "误判=" + string.Join("|", wrongPublic));
        var norm = IpAddressUtil.Normalize(IPAddress.Parse("::ffff:192.168.1.5"));
        r.Add("地址 IPv4 映射 IPv6 归一为 IPv4", norm?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && norm.ToString() == "192.168.1.5", norm?.ToString() ?? "null");
        var norm6 = IpAddressUtil.Normalize(IPAddress.Parse("fe80::1%7"));
        r.Add("地址 IPv6 ScopeId 去掉", norm6?.ToString() == "fe80::1", norm6?.ToString() ?? "null");
        var goodText = new (string Raw, string Want)[]
        {
            (" 10.99.88.77 ", "10.99.88.77"), ("0.0.0.0", "0.0.0.0"), ("255.255.255.255", "255.255.255.255"),
            ("2001:0DB8:0000:0000:0000:0000:0000:0001", "2001:db8::1"), ("::1", "::1"), ("::ffff:10.0.0.1", "10.0.0.1"),
            ("FE80::0001", "fe80::1"),
        };
        var textBad = new List<string>();
        foreach (var (raw, want) in goodText)
        {
            if (!IpAddressUtil.TryNormalizeText(raw, out var c, out var er) || c != want) textBad.Add($"{raw}→{(c ?? "?")} err={er}");
        }
        r.Add("地址 文本合法样本归一（IPv4/IPv6/映射）", textBad.Count == 0, string.Join(" ; ", textBad));
        var badText = new List<string>();
        var invalidSamples = new[] { null, "", "   ", "1.2.3.4/24", "10.0.0.0/8", "999.1.1.1", "01.2.3.4", "1.2.3.4.5", "1.2.3", "abc", "1.2.3.256", "1.2.3.4%1", "[::1]", "12345::", "::::", "1.2.3.4 5", "10.0.0.1/33", "3.4.5.6.7.8", "1111.2.3.4" };
        foreach (var s in invalidSamples)
        {
            if (IpAddressUtil.TryNormalizeText(s, out var c, out _) && !string.IsNullOrEmpty(c)) badText.Add($"{s ?? "null"}→{c}");
        }
        r.Add("地址 文本非法（空/CIDR/前导零/越界/超长/带端口括号）全部拒绝", badText.Count == 0, "误收=" + string.Join("|", badText));

        // ---------- 限额 + Packet ----------
        r.Add("限额 常量=10 MiB / 200 MiB", NetGuardLimits.NormalPayloadLimit == 10485760u && NetGuardLimits.AutoBanPayloadLength == 209715200u,
            $"{NetGuardLimits.NormalPayloadLimit}/{NetGuardLimits.AutoBanPayloadLength}");
        var cls = new (uint Len, OversizeDisposition Want)[]
        {
            (0u, OversizeDisposition.Allow), (1u, OversizeDisposition.Allow), (10485760u, OversizeDisposition.Allow),
            (10485761u, OversizeDisposition.Disconnect), (10485762u, OversizeDisposition.Disconnect), (209715199u, OversizeDisposition.Disconnect),
            (209715200u, OversizeDisposition.AutoBan), (209715201u, OversizeDisposition.AutoBan), (uint.MaxValue, OversizeDisposition.AutoBan),
        };
        var clsBad = cls.Where(x => NetGuardLimits.Classify(x.Len) != x.Want).Select(x => $"{x.Len}→{NetGuardLimits.Classify(x.Len)}(want {x.Want})").ToList();
        r.Add("限额 Classify 边界（0/10MiB/10MiB+1/200MiB-1/200MiB/uint.Max）", clsBad.Count == 0, string.Join("; ", clsBad));
        r.Add("限额 Packet.MaxPayloadLength=10MiB", Packet.MaxPayloadLength == 10485760 && Packet.HeaderSize == 16, $"{Packet.MaxPayloadLength}/{Packet.HeaderSize}");
        var pk = new Packet(0x0102030405060708UL, 0x1234, Encoding.ASCII.GetBytes("abc"), 1);
        var pkBytes = pk.ToBytes();
        r.Add("包 头全大端（Id8/Type2/Flags2/Length4）+负载", pkBytes.Length == 19
            && pkBytes[0] == 1 && pkBytes[7] == 8 && pkBytes[8] == 0x12 && pkBytes[9] == 0x34 && pkBytes[10] == 0 && pkBytes[11] == 1
            && pkBytes[12] == 0 && pkBytes[13] == 0 && pkBytes[14] == 0 && pkBytes[15] == 3
            && Encoding.ASCII.GetString(pkBytes, 16, 3) == "abc", Convert.ToHexString(pkBytes));
        using (var ms = new MemoryStream(pkBytes))
        {
            var back = await Packet.ReadAsync(ms);
            r.Add("包 往返读回字段一致", back.Id == pk.Id && back.Type == pk.Type && back.Flags == pk.Flags && back.Length == 3 && Encoding.ASCII.GetString(back.Data) == "abc");
        }
        async Task<Exception?> ReadExc(byte[] raw)
        {
            try { using var m = new MemoryStream(raw); await Packet.ReadAsync(m); return null; }
            catch (Exception ex) { return ex; }
        }
        var exHuge = await ReadExc(KitHeader(1, 0, 0, 10485761));
        r.Add("包 声明 10MiB+1 只读头即抛 PacketPayloadTooLargeException(10485761)，不分配",
            exHuge is PacketPayloadTooLargeException pe1 && pe1.DeclaredLength == 10485761 && pe1 is IOException, exHuge?.GetType().Name + ": " + exHuge?.Message);
        var exHuge200 = await ReadExc(KitHeader(1, 0, 0, 209715200));
        r.Add("包 声明 200MiB 抛 PacketPayloadTooLargeException(209715200)", exHuge200 is PacketPayloadTooLargeException pe2 && pe2.DeclaredLength == 209715200, exHuge200?.Message ?? "未抛");
        var exMax = await ReadExc(KitHeader(1, 0, 0, uint.MaxValue));
        r.Add("包 声明 uint.Max 抛 PacketPayloadTooLargeException(4294967295)", exMax is PacketPayloadTooLargeException pe3 && pe3.DeclaredLength == uint.MaxValue, exMax?.Message ?? "未抛");
        var exBoundary = await ReadExc(KitHeader(1, 0, 0, 10485760));
        r.Add("包 声明正好 10MiB 不抛超限（读到载荷缺失才 EOF）", exBoundary is EndOfStreamException, exBoundary?.GetType().Name + ": " + exBoundary?.Message);
        var exTrunc = await ReadExc(KitHeader(1, 0, 0, 0).Take(8).ToArray());
        r.Add("包 半截包头 → EndOfStreamException（非超限）", exTrunc is EndOfStreamException, exTrunc?.GetType().Name ?? "未抛");
        using (var mTrail = new MemoryStream(pkBytes.Concat(new byte[] { 1, 2, 3 }).ToArray()))
        {
            var pTrail = await Packet.ReadAsync(mTrail);
            var posAfter = mTrail.Position;
            var rest = new byte[3];
            var restGot = mTrail.Read(rest, 0, 3);
            r.Add("包 读完完整包后不吞后续字节（流位置 19，余 3 字节原样留在流里）",
                pTrail.Length == 3 && posAfter == 19 && restGot == 3 && rest[0] == 1 && rest[1] == 2 && rest[2] == 3,
                $"pos={posAfter} rest={restGot}");
        }

        // ---------- NetConnectionPolicy + 真实国家库 ----------
        using var db = new IpCountryDb(dbPath);
        r.Add("国家库 真实库可用 + 样例查询（223.5.5.5→CN / 8.8.8.8→US / 1.1.1.1 未知）",
            db.IsAvailable && db.Lookup(IPAddress.Parse("223.5.5.5")).CountryCode == "CN" && db.Lookup(IPAddress.Parse("8.8.8.8")).CountryCode == "US" && db.Lookup(IPAddress.Parse("1.1.1.1")).CountryCode == null,
            $"可用={db.IsAvailable} 223={db.Lookup(IPAddress.Parse("223.5.5.5")).CountryCode ?? "null"} 8={db.Lookup(IPAddress.Parse("8.8.8.8")).CountryCode ?? "null"} 1={db.Lookup(IPAddress.Parse("1.1.1.1")).CountryCode ?? "null"}");
        using var dbMissing = new IpCountryDb(Path.Combine(dir, "no-such.mmdb"));
        r.Add("国家库 缺失→不可用且不抛", !dbMissing.IsAvailable);
        var corruptPath = Path.Combine(dir, "corrupt.mmdb");
        File.WriteAllBytes(corruptPath, Encoding.ASCII.GetBytes("not-a-mmdb-file-0123456789"));
        using var dbCorrupt = new IpCountryDb(corruptPath);
        r.Add("国家库 损坏→不可用且不抛", !dbCorrupt.IsAvailable);

var pCn = new NetConnectionPolicy(new[] { "CN" }, Array.Empty<string>(), db);
        {
            var d1 = pCn.Evaluate(IPAddress.Parse("223.5.5.5"));
            var d2 = pCn.Evaluate(IPAddress.Parse("8.8.8.8"));
            var d3 = pCn.Evaluate(IPAddress.Parse("1.1.1.1"));
            var d4 = pCn.Evaluate(IPAddress.Parse("192.168.1.10"));
            r.Add("策略 CN：223.5.5.5 放行(CN)", d1.Allowed && d1.Reason == NetDenyReason.None && d1.CountryCode == "CN", $"{d1}");
            r.Add("策略 CN：8.8.8.8 拒绝(CountryNotAllowed,US)", !d2.Allowed && d2.Reason == NetDenyReason.CountryNotAllowed && d2.CountryCode == "US", $"{d2}");
            r.Add("策略 CN：1.1.1.1 查不到→拒绝(UnknownLocation)", !d3.Allowed && d3.Reason == NetDenyReason.UnknownLocation, $"{d3}");
            r.Add("策略 CN：192.168.1.10 内网放行(AllowedLocal)", d4.Allowed && d4.Reason == NetDenyReason.AllowedLocal, $"{d4}");
            var dn = pCn.Evaluate(null);
            r.Add("策略 Evaluate(null)→拒绝(InvalidRemote)", !dn.Allowed && dn.Reason == NetDenyReason.InvalidRemote, $"{dn}");
        }
var pUs = new NetConnectionPolicy(new[] { "US" }, new[] { "192.168.1.10", "::ffff:10.0.0.1" }, db);
        {
            var a = pUs.Evaluate(IPAddress.Parse("8.8.8.8"));
            var b = pUs.Evaluate(IPAddress.Parse("223.5.5.5"));
            var c = pUs.Evaluate(IPAddress.Parse("192.168.1.10"));
            var d = pUs.Evaluate(IPAddress.Parse("::ffff:10.0.0.1"));
            var e = pUs.Evaluate(IPAddress.Parse("10.0.0.1"));
            r.Add("策略 US：8.8.8.8 放行(US)", a.Allowed && a.Reason == NetDenyReason.None && a.CountryCode == "US", $"{a}");
            r.Add("策略 US：223.5.5.5 拒绝(CountryNotAllowed,CN)", !b.Allowed && b.Reason == NetDenyReason.CountryNotAllowed && b.CountryCode == "CN", $"{b}");
            r.Add("策略 黑名单优先于内网：192.168.1.10→Blacklisted", !c.Allowed && c.Reason == NetDenyReason.Blacklisted, $"{c}");
            r.Add("策略 黑名单映射地址归一后命中（::ffff:10.0.0.1）", !d.Allowed && d.Reason == NetDenyReason.Blacklisted && !e.Allowed && e.Reason == NetDenyReason.Blacklisted, $"{d} / {e}");
            var snap = pUs.Snapshot;
            r.Add("策略 Snapshot 黑名单已归一去重（2 条：192.168.1.10,10.0.0.1）", snap.Blacklist.Count == 2 && snap.Blacklist.Contains("192.168.1.10") && snap.Blacklist.Contains("10.0.0.1"), string.Join(",", snap.Blacklist));
        }
var pNoDb = new NetConnectionPolicy(new[] { "US" }, Array.Empty<string>(), null);
        {
            var a = pNoDb.Evaluate(IPAddress.Parse("8.8.8.8"));
            var b = pNoDb.Evaluate(IPAddress.Parse("192.168.1.10"));
            r.Add("策略 无国家库：公网→DatabaseUnavailable，内网仍放行", !a.Allowed && a.Reason == NetDenyReason.DatabaseUnavailable && b.Allowed && b.Reason == NetDenyReason.AllowedLocal, $"{a} / {b}");
        }
var pMiss = new NetConnectionPolicy(new[] { "US" }, Array.Empty<string>(), dbMissing);
        {
            var a = pMiss.Evaluate(IPAddress.Parse("8.8.8.8"));
            r.Add("策略 国家库文件缺失：公网→DatabaseUnavailable（严格拒绝）", !a.Allowed && a.Reason == NetDenyReason.DatabaseUnavailable, $"{a}");
        }
var pCorrupt = new NetConnectionPolicy(new[] { "US" }, Array.Empty<string>(), dbCorrupt);
        {
            var a = pCorrupt.Evaluate(IPAddress.Parse("8.8.8.8"));
            r.Add("策略 国家库损坏：公网→DatabaseUnavailable（严格拒绝）", !a.Allowed && a.Reason == NetDenyReason.DatabaseUnavailable, $"{a}");
        }
        // 配置无效（空地区名单）：拒绝所有非内网，黑名单仍优先，不放行任何公网国家。
        var pEmpty = new NetConnectionPolicy(Array.Empty<string>(), new[] { "192.168.1.10" }, db);
        {
            var emptyEval1 = pEmpty.Evaluate(IPAddress.Parse("223.5.5.5"));
            var emptyEval2 = pEmpty.Evaluate(IPAddress.Parse("8.8.8.8"));
            var emptyEval3 = pEmpty.Evaluate(IPAddress.Parse("192.168.1.10"));
            var emptyEval4 = pEmpty.Evaluate(IPAddress.Parse("10.0.0.1"));
            var emptyEval5 = pEmpty.Evaluate(IPAddress.Parse("127.0.0.1"));
            var emptyEval6 = pEmpty.Evaluate(IPAddress.Parse("172.170.0.1"));
            var emptyEval7 = pEmpty.Evaluate(IPAddress.Parse("::ffff:223.5.5.5"));
            var emptyEval8 = pEmpty.Evaluate(null);
            r.Add("策略 空地区名单：223.5.5.5/8.8.8.8/172.170.0.1 拒绝(ConfigurationInvalid,无国家码)",
                !emptyEval1.Allowed && emptyEval1.Reason == NetDenyReason.ConfigurationInvalid && emptyEval1.CountryCode == null
                && !emptyEval2.Allowed && emptyEval2.Reason == NetDenyReason.ConfigurationInvalid
                && !emptyEval6.Allowed && emptyEval6.Reason == NetDenyReason.ConfigurationInvalid,
                $"{emptyEval1} / {emptyEval2} / {emptyEval6}");
            r.Add("策略 空地区名单：黑名单优先(192.168.1.10→Blacklisted)，内网放行，回环放行，映射公网仍拒绝(ConfigurationInvalid)，null 仍 InvalidRemote",
                !emptyEval3.Allowed && emptyEval3.Reason == NetDenyReason.Blacklisted
                && emptyEval4.Allowed && emptyEval4.Reason == NetDenyReason.AllowedLocal
                && emptyEval5.Allowed && emptyEval5.Reason == NetDenyReason.AllowedLocal
                && !emptyEval7.Allowed && emptyEval7.Reason == NetDenyReason.ConfigurationInvalid
                && !emptyEval8.Allowed && emptyEval8.Reason == NetDenyReason.InvalidRemote,
                $"{emptyEval3} / {emptyEval4} / {emptyEval5} / {emptyEval7} / {emptyEval8}");
            r.Add("策略 空地区名单 Snapshot.Areas 为空数组", pEmpty.Snapshot.Areas.Count == 0 && pEmpty.Snapshot.Blacklist.SequenceEqual(new[] { "192.168.1.10" }),
                $"areas={pEmpty.Snapshot.Areas.Count} bl={string.Join(",", pEmpty.Snapshot.Blacklist)}");
        }
        var pEmptyNoDb = new NetConnectionPolicy(Array.Empty<string>(), new[] { "10.0.0.1" }, null);
        {
            var a = pEmptyNoDb.Evaluate(IPAddress.Parse("8.8.8.8"));
            var b = pEmptyNoDb.Evaluate(IPAddress.Parse("10.0.0.1"));
            var c = pEmptyNoDb.Evaluate(IPAddress.Parse("10.0.0.2"));
            r.Add("策略 空地区名单且无国家库：公网→ConfigurationInvalid（先于 DatabaseUnavailable），黑名单内网→Blacklisted，其余内网放行",
                !a.Allowed && a.Reason == NetDenyReason.ConfigurationInvalid && !b.Allowed && b.Reason == NetDenyReason.Blacklisted && c.Allowed && c.Reason == NetDenyReason.AllowedLocal,
                $"{a} / {b} / {c}");
        }
        var threwAreas = false;
        try { var _ = new NetConnectionPolicy(new[] { "ZZ" }, Array.Empty<string>(), db); } catch (ArgumentException) { threwAreas = true; }
        var threwBl = false;
        try { var _ = new NetConnectionPolicy(new[] { "CN" }, new[] { "not-an-ip" }, db); } catch (ArgumentException) { threwBl = true; }
        r.Add("策略 构造校验：非法地区/非法黑名单抛 ArgumentException", threwAreas && threwBl, $"areas={threwAreas} bl={threwBl}");

        // ---------- 控制口签名 ----------
        const string secret = "unit-secret-0123456789abcdef";
        const string path = "/_net/policy";
        const long now = 1790000000;
        var body = Encoding.UTF8.GetBytes("{\"areas\":[\"CN\"],\"blacklist\":[]}");
        const string nonce = "0123456789abcdef0123456789abcdef";
        var sig = NetControlAuth.Sign(secret, "POST", path, now, nonce, body);
        r.Add("签名 Sign：64 位小写十六进制", sig.Length == 64 && sig.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')), sig);
        var threwBadNonce = false;
        try { NetControlAuth.Sign(secret, "POST", path, now, "not-a-valid-nonce", body); } catch (ArgumentException) { threwBadNonce = true; }
        r.Add("签名 Sign 非 32 位小写十六进制 nonce 抛 ArgumentException", threwBadNonce, $"threw={threwBadNonce}");
        var bad = new List<string>();
        void V(string name, bool want, bool got) { if (want != got) bad.Add($"{name}: want {want} got {got}"); }
        V("正常", true, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, sig, now));
        V("方法小写也归一", true, NetControlAuth.Verify(secret, "post", path, now, nonce, body, sig, now));
        string SigAt(long ts) => NetControlAuth.Sign(secret, "POST", path, ts, nonce, body);
        string SigWith(long ts, string n) => NetControlAuth.Sign(secret, "POST", path, ts, n, body);
        V("-300 边界通过（签名按该时间戳重算）", true, NetControlAuth.Verify(secret, "POST", path, now - 300, nonce, body, SigAt(now - 300), now));
        V("+300 边界通过（签名按该时间戳重算）", true, NetControlAuth.Verify(secret, "POST", path, now + 300, nonce, body, SigAt(now + 300), now));
        V("-301 拒绝（签名按该时间戳重算）", false, NetControlAuth.Verify(secret, "POST", path, now - 301, nonce, body, SigAt(now - 301), now));
        V("+301 拒绝（签名按该时间戳重算）", false, NetControlAuth.Verify(secret, "POST", path, now + 301, nonce, body, SigAt(now + 301), now));
        V("路径不同拒绝", false, NetControlAuth.Verify(secret, "POST", "/_net/health", now, nonce, body, sig, now));
        V("方法不同拒绝", false, NetControlAuth.Verify(secret, "PUT", path, now, nonce, body, sig, now));
        V("密钥不同拒绝", false, NetControlAuth.Verify(secret + "x", "POST", path, now, nonce, body, sig, now));
        var tampered = body.ToArray(); tampered[^2] ^= 1;
        V("正文改动拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce, tampered, sig, now));
        V("签名大写十六进制容忍（Convert.FromHexString 不区分大小写）", true, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, sig.ToUpperInvariant(), now));
        V("签名长度 63 拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, sig[..63], now));
        V("签名非十六进制拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, new string('z', 64), now));
        V("空签名拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, null, now));
        V("空密钥拒绝", false, NetControlAuth.Verify("", "POST", path, now, nonce, body, sig, now));
        V("long.Max 时间戳拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, sig, long.MaxValue));
        V("long.Min 时间戳拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce, body, sig, long.MinValue));
        const string otherNonce = "fedcba9876543210fedcba9876543210";
        V("nonce 换成另一个合法值拒绝（签名按另一个 nonce 重算）", false, NetControlAuth.Verify(secret, "POST", path, now, otherNonce, body, sig, now));
        V("同时间戳换 nonce 签名不同", false, SigWith(now, otherNonce) == sig);
        V("空 nonce 拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, null, body, sig, now));
        V("nonce 大写十六进制拒绝（须小写）", false, NetControlAuth.Verify(secret, "POST", path, now, "0123456789ABCDEF0123456789ABCDEF", body, sig, now));
        V("nonce 长度 31 拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, nonce[..31], body, sig, now));
        V("nonce 非十六进制拒绝", false, NetControlAuth.Verify(secret, "POST", path, now, new string('g', 32), body, sig, now));
        r.Add("签名 Verify 23 项（±300 闭区间边界/方法路径密钥正文/nonce 格式绑定/大写容忍/长度与非法十六进制）", bad.Count == 0, string.Join("; ", bad));

        // ---------- NetConnectStore ----------
        var storePath = Path.Combine(dir, "NetConnect.dat");
        {
            var store = new NetConnectStore(storePath);
            r.Add("存储 初始缺失文件→空", store.Snapshot().Count == 0);
            var a = store.AddManual(" 10.99.88.77 ");
            var bytes1 = File.ReadAllBytes(storePath);
            r.Add("存储 首次 Add 写入 10.99.88.77 + 换行、UTF-8 无 BOM",
                a.Status == NetConnectStatus.Added && a.Address == "10.99.88.77" && bytes1.SequenceEqual(Encoding.ASCII.GetBytes("10.99.88.77\n")),
                $"{a.Status} {a.Address} bytes={Convert.ToHexString(bytes1)}");
            var dup = store.AddManual("10.99.88.77");
            r.Add("存储 重复 Add→AlreadyExists，文件不变", dup.Status == NetConnectStatus.AlreadyExists && dup.Address == "10.99.88.77" && File.ReadAllBytes(storePath).SequenceEqual(bytes1), $"{dup.Status}");
            var v6 = store.AddManual("2001:0DB8:0000:0000:0000:0000:0000:0001");
            r.Add("存储 IPv6 归一写入 2001:db8::1", v6.Status == NetConnectStatus.Added && v6.Address == "2001:db8::1" && File.ReadAllText(storePath) == "10.99.88.77\n2001:db8::1\n", File.ReadAllText(storePath));
            var mapped = store.AddManual("::ffff:10.0.0.9");
            r.Add("存储 IPv4 映射归一 10.0.0.9", mapped.Status == NetConnectStatus.Added && mapped.Address == "10.0.0.9", $"{mapped.Status} {mapped.Address}");
            var inv = new[] { "", "  ", "not-an-ip", "10.0.0.0/8", "999.1.1.1", "01.2.3.4" };
            var invBad = new List<string>();
            var before = File.ReadAllBytes(storePath);
            foreach (var s in inv)
            {
                var res = store.AddManual(s);
                if (res.Status != NetConnectStatus.InvalidAddress || res.Error.Length == 0) invBad.Add($"{s}→{res.Status} err={res.Error}");
            }
            r.Add("存储 非法地址（空/错格式/CIDR/越界/前导零）→InvalidAddress 带中文错误且不写盘",
                invBad.Count == 0 && File.ReadAllBytes(storePath).SequenceEqual(before) && store.Snapshot().Count == 3, string.Join("; ", invBad));
            var rmMissing = store.RemoveManual("10.1.1.1");
            r.Add("存储 删除不存在→NotFound 带归一地址", rmMissing.Status == NetConnectStatus.NotFound && rmMissing.Address == "10.1.1.1", $"{rmMissing.Status} {rmMissing.Address}");
            var rm1 = store.RemoveManual("10.99.88.77");
            r.Add("存储 删除 10.99.88.77→Removed，余 2 条", rm1.Status == NetConnectStatus.Removed && store.Snapshot().Count == 2 && !store.Snapshot().Contains("10.99.88.77"), $"{rm1.Status} n={store.Snapshot().Count}");
        }
        {
            var store = new NetConnectStore(storePath);
            r.Add("存储 重开文件读回余下 2 条（2001:db8::1,10.0.0.9 保序）", store.Snapshot().Count == 2 && store.Snapshot()[0] == "2001:db8::1" && store.Snapshot()[1] == "10.0.0.9", string.Join(",", store.Snapshot()));
            store.RemoveManual("2001:db8::1");
            var rmLast = store.RemoveManual("10.0.0.9");
            r.Add("存储 删到空→文件存在且 0 字节", rmLast.Status == NetConnectStatus.Removed && File.Exists(storePath) && new FileInfo(storePath).Length == 0 && store.Snapshot().Count == 0, $"存在={File.Exists(storePath)} len={(File.Exists(storePath) ? new FileInfo(storePath).Length : -1)}");
        }
        var oddPath = Path.Combine(dir, "odd.dat");
        File.WriteAllText(oddPath, "# 注释\n\n10.9.9.9\nnot-an-ip\n#另一个注释\n::ffff:10.9.9.10\n10.9.9.9\n  \n2001:db8::2\n", new UTF8Encoding(true));
        {
            var store = new NetConnectStore(oddPath);
            r.Add("存储 读入跳过注释/空行/非法行并去重（3 条）", store.Snapshot().Count == 3 && store.Snapshot()[0] == "10.9.9.9" && store.Snapshot()[1] == "10.9.9.10" && store.Snapshot()[2] == "2001:db8::2", string.Join(",", store.Snapshot()));
        }
        // 写盘失败：路径是已有目录（不需要改 ACL）；构造读取用注入空流绕过启动时读盘，写盘仍走真实路径
        var dirAsFile = Path.Combine(dir, "NetConnect-as-dir.dat");
        Directory.CreateDirectory(dirAsFile);
        {
            var loadFailed = false;
            try { var _ = new NetConnectStore(dirAsFile); } catch (InvalidOperationException) { loadFailed = true; }
            r.Add("存储 读取失败(路径是目录)：构造抛 InvalidOperationException 拒绝启动（不再吞掉继续跑）", loadFailed, $"threw={loadFailed}");
            var store = new NetConnectStore(dirAsFile, _ => new MemoryStream());
            var addFail = store.AddManual("10.1.2.3");
            var list1 = store.Snapshot().Count;
            var rmFail = store.RemoveManual("10.1.2.3");
            r.Add("存储 写盘失败(路径是目录)：AddManual→PersistFailed、内存不残留",
                addFail.Status == NetConnectStatus.PersistFailed && addFail.Error == "" && list1 == 0 && rmFail.Status == NetConnectStatus.NotFound && store.Snapshot().Count == 0,
                $"add={addFail.Status} err=[{addFail.Error}] n={list1} rm={rmFail.Status}");
            var auto = store.AddAutomatic("10.1.2.4");
            r.Add("存储 写盘失败：AddAutomatic→PersistFailed，但内存保留（本次仍封禁）", auto.Status == NetConnectStatus.PersistFailed && store.Snapshot().Contains("10.1.2.4"), $"{auto.Status} [{string.Join(",", store.Snapshot())}]");
            r.Add("存储 写盘失败不留下 .tmp 临时文件", Directory.GetFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly).Length == 0, string.Join(",", Directory.GetFiles(dir, "*.tmp")));
        }

        // ---------- NetGuardService ----------
        var svcStorePath = Path.Combine(dir, "svc.dat");
        {
            var store = new NetConnectStore(svcStorePath);
            using var svcDb = new IpCountryDb(dbPath);
            using var svc = new NetGuardService(store, svcDb, new[] { "CN" });
            var got = new List<NetPolicySnapshot>();
            svc.PolicyChanged += s => { lock (got) got.Add(s); };
            var addRes = svc.AddManual("10.99.88.77");
            r.Add("守卫 AddManual→Added 并推快照（areas CN，黑名单 1 条）", addRes.Status == NetConnectStatus.Added && got.Count == 1 && got[0].Areas.SequenceEqual(new[] { "CN" }) && got[0].Blacklist.SequenceEqual(new[] { "10.99.88.77" }), $"n={got.Count} {(got.Count > 0 ? string.Join(",", got[^1].Blacklist) : "")}");
            var dupRes = svc.AddManual("10.99.88.77");
            r.Add("守卫 重复 Add→AlreadyExists 不推快照", dupRes.Status == NetConnectStatus.AlreadyExists && got.Count == 1, $"n={got.Count}");
            var badRes = svc.AddManual("999.1.1.1");
            r.Add("守卫 Add 非法→InvalidAddress 不推快照", badRes.Status == NetConnectStatus.InvalidAddress && got.Count == 1, badRes.Error);
            var beforeBad = svc.Snapshot().Areas.SequenceEqual(new[] { "CN" });
            var threw = false;
            try { svc.ReplaceAreas(new[] { "ZZ" }); } catch (ArgumentException) { threw = true; }
            r.Add("守卫 ReplaceAreas 非法→抛 ArgumentException，旧策略/快照不变", threw && svc.Snapshot().Areas.SequenceEqual(new[] { "CN" }) && svc.Snapshot().Blacklist.Count == 1 && got.Count == 1,
                $"threw={threw} areas={string.Join(",", svc.Areas)} n={got.Count}");
            svc.ReplaceAreas(new[] { "US", "CN" });
            r.Add("守卫 ReplaceAreas 合法→策略替换并推快照", svc.Areas.SequenceEqual(new[] { "US", "CN" }) && got.Count == 2 && got[^1].Areas.SequenceEqual(new[] { "US", "CN" }) && got[^1].Blacklist.SequenceEqual(new[] { "10.99.88.77" }), $"n={got.Count} [{(got.Count > 0 ? string.Join(",", got[^1].Areas) : "")}]");
            var rmRes = svc.RemoveManual("10.99.88.77");
            r.Add("守卫 RemoveManual→Removed 推快照（空名单）", rmRes.Status == NetConnectStatus.Removed && got.Count == 3 && got[^1].Blacklist.Count == 0, $"n={got.Count}");
            var rmNone = svc.RemoveManual("10.99.88.77");
            r.Add("守卫 RemoveManual 不存在→NotFound 不推快照", rmNone.Status == NetConnectStatus.NotFound && got.Count == 3, $"n={got.Count}");
            var ban = svc.BanOversize(IPAddress.Parse("10.99.88.88"), 209715200);
            r.Add("守卫 BanOversize→Added 写盘、策略含该 IP、推快照", ban.Status == NetConnectStatus.Added && ban.Address == "10.99.88.88" && File.ReadAllText(svcStorePath) == "10.99.88.88\n" && svc.Snapshot().Blacklist.SequenceEqual(new[] { "10.99.88.88" }) && got.Count == 4, $"{ban.Status} file=[{File.ReadAllText(svcStorePath).Replace("\n", "\\n")}]");
            var banAgain = svc.BanOversize(IPAddress.Parse("::ffff:10.99.88.88"), 300000000);
            r.Add("守卫 BanOversize 重复封禁→AlreadyExists 不重复写、仍推快照", banAgain.Status == NetConnectStatus.AlreadyExists && banAgain.Address == "10.99.88.88" && File.ReadAllText(svcStorePath) == "10.99.88.88\n" && got.Count == 5, $"{banAgain.Status} n={got.Count}");
            var banNull = svc.BanOversize(null!, 209715200);
            r.Add("守卫 BanOversize(null)→InvalidAddress", banNull.Status == NetConnectStatus.InvalidAddress, banNull.Error);
            // 并发发布：32 次独立事件同时 ReplaceAreas，不能丢最后一次
            lock (got) got.Clear();
            var tasks = new List<Task>();
            for (var i = 0; i < 32; i++)
            {
                var code = i % 2 == 0 ? "CN" : "US";
                tasks.Add(Task.Run(() => svc.ReplaceAreas(new[] { code })));
            }
            await Task.WhenAll(tasks);
            await Task.Delay(50);
            var finalAreas = string.Join(",", svc.Areas);
            var snapOk = false;
            lock (got) snapOk = got.Count >= 32 && string.Join(",", got[^1].Areas) == finalAreas && got[^1].Blacklist.SequenceEqual(new[] { "10.99.88.88" });
            r.Add("守卫 并发 32 次 ReplaceAreas：通知数=32、末次快照=最终策略", snapOk, $"n={(got.Count)} final={finalAreas} last={(got.Count > 0 ? string.Join(",", got[^1].Areas) : "")}");
            // 回调抛异常不影响后续回调
            var fired = 0;
            using var svc2Db = new IpCountryDb(dbPath);
            using var svc2 = new NetGuardService(new NetConnectStore(Path.Combine(dir, "svc2.dat")), svc2Db, new[] { "CN" });
            svc2.PolicyChanged += _ => throw new InvalidOperationException("boom");
            svc2.PolicyChanged += _ => Interlocked.Increment(ref fired);
            svc2.ReplaceAreas(new[] { "CN", "US" });
            r.Add("守卫 回调抛异常被吞、后续回调仍执行", fired == 1 && svc2.Snapshot().Areas.Count == 2, $"fired={fired}");
        }
        // 写盘失败时 BanOversize 仍更新内存策略
        {
            var failStore = new NetConnectStore(dirAsFile, _ => new MemoryStream());
            using var failDb = new IpCountryDb(dbPath);
            using var failSvc = new NetGuardService(failStore, failDb, new[] { "CN" });
            var fired = 0;
            failSvc.PolicyChanged += _ => Interlocked.Increment(ref fired);
            var ban = failSvc.BanOversize(IPAddress.Parse("10.1.2.5"), 209715200);
            r.Add("守卫 写盘失败 BanOversize→PersistFailed 但仍内存封禁并推快照", ban.Status == NetConnectStatus.PersistFailed && failSvc.Snapshot().Blacklist.SequenceEqual(new[] { "10.1.2.5" }) && fired == 1, $"{ban.Status} fired={fired}");
        }
        // ---------- NetPolicyBootstrap.Load（统一解析，失败不回退 CN） ----------
        string cfg(string name, string text, int bom = 0)
        {
            var p = Path.Combine(dir, name);
            var body = Encoding.UTF8.GetBytes(text);
            File.WriteAllBytes(p, (bom == 1 ? new byte[] { 0xEF, 0xBB, 0xBF } : Array.Empty<byte>()).Concat(body).ToArray());
            return p;
        }
        NetAreaConfig ld(string name, string text, int bom = 0) => NetPolicyBootstrap.Load(cfg(name, text, bom));
        bool areasAre(NetAreaConfig c, params string[] want) => c.IsValid && c.Areas.Count == want.Length && c.Areas.Zip(want).All(x => x.First == x.Second);
        bool invalidWith(NetAreaConfig c, string errorPart, params string[] wantAreas)
            => !c.IsValid && c.Error.Contains(errorPart) && c.Areas.Count == wantAreas.Length && c.Areas.Zip(wantAreas).All(x => x.First == x.Second);
        var absentFile = Path.Combine(dir, "absent.ini");
        var cAbsent = NetPolicyBootstrap.Load(absentFile);
        var cAbsentRead = NetPolicyBootstrap.ReadAreas(absentFile);
        r.Add("引导 缺失文件→无效（配置文件缺失），不回退 CN；ReadAreas 为空",
            invalidWith(cAbsent, "配置文件缺失") && cAbsent.RawValue == "" && cAbsentRead.Count == 0, $"{cAbsent} read=[{string.Join(",", cAbsentRead)}]");
        var c1 = ld("b1.ini", "[msg]\nmsgdays=7\n[net]\nnetconnectarea=us, cn,US &连接地区 二字母码\n[other]\nx=1\n");
        r.Add("引导 [net] netconnectarea=us, cn,US → 有效 US,CN，RawValue 保留原值，ReadAreas 同步",
            areasAre(c1, "US", "CN") && c1.RawValue == "us, cn,US" && c1.Error == "" && NetPolicyBootstrap.ReadAreas(cfg("b1b.ini", "[net]\nnetconnectarea=us, cn,US\n")).SequenceEqual(new[] { "US", "CN" }),
            $"valid={c1.IsValid} areas={string.Join(",", c1.Areas)} raw=[{c1.RawValue}]");
        var c2 = ld("b2.ini", "[NET]\nNetConnectArea=gb\n");
        r.Add("引导 段名 [NET] 与键名 NetConnectArea 大小写不敏感（gb→GB）", areasAre(c2, "GB") && c2.RawValue == "gb", $"{c2}");
        var c3 = ld("b3.ini", "[net]\nnetconnectarea=CN&连接地区\n");
        r.Add("引导 元数据 & 前必须有空白：CN&连接地区 不算元数据，原样为值→地区码无效（原值 CN&连接地区）", invalidWith(c3, "地区码无效") && c3.RawValue == "CN&连接地区", $"{c3}");
        var c4 = ld("b4.ini", "[msg]\nnetconnectarea=US\n[net]\nother=x\n");
        r.Add("引导 只认 [net]：别的段有 netconnectarea 但 [net] 缺键→无效（缺少 netconnectarea），不回退 CN",
            invalidWith(c4, "缺少 netconnectarea") && c4.RawValue == "", $"{c4}");
        var c4b = ld("b4b.ini", "[msg]\nnetconnectarea=JP\n[net]\nnetconnectarea=US\n");
        r.Add("引导 [msg] 的同名键被忽略，只取 [net] 的 US", areasAre(c4b, "US") && c4b.RawValue == "US", $"{c4b}");
        var c5 = ld("b5.ini", "[net]\nnetconnectarea=US #注释\n");
        r.Add("引导 值含半角 # 注释→无效（地区码无效），RawValue=US #注释，不让 US 漏过",
            invalidWith(c5, "地区码无效") && c5.RawValue == "US #注释" && c5.Error.Contains("原值：「US #注释」"), $"{c5}");
        var c6 = ld("b6.ini", "[net]\nnetconnectarea=jp, kr, us\n");
        r.Add("引导 合法 3 码 jp, kr, us → JP,KR,US", areasAre(c6, "JP", "KR", "US") && c6.RawValue == "jp, kr, us", $"{c6}");
        var c7 = ld("b7.ini", "[net]\nnetconnectarea=ZZ\n");
        r.Add("引导 非法 ZZ→无效（地区码无效，原值 ZZ），不回退 CN", invalidWith(c7, "地区码无效") && c7.RawValue == "ZZ" && c7.Error.Contains("「ZZ」"), $"{c7}");
        var c7b = ld("b7b.ini", "[net]\nnetconnectarea=US,UK\n");
        r.Add("引导 伪码 UK 混入 US,UK→无效（地区码无效，原值预览 US,UK）", invalidWith(c7b, "地区码无效") && c7b.RawValue == "US,UK", $"{c7b}");
        var c8 = ld("b8.ini", "[net]\nnetconnectarea=\n");
        r.Add("引导 空值→无效（含空项），不回退 CN", invalidWith(c8, "空项") && c8.RawValue == "", $"{c8}");
        var c8b = ld("b8b.ini", "[net]\nnetconnectarea=   \n");
        r.Add("引导 纯空格值→无效（含空项）", invalidWith(c8b, "空项"), $"{c8b}");
        var c9 = ld("b9.ini", "[net]\nnetconnectarea=US,\n");
        r.Add("引导 尾逗号（含空项）→无效，不回退 CN", invalidWith(c9, "空项") && c9.RawValue == "US,", $"{c9}");
        var c10 = ld("b10.ini", "\r\n[net]\r\nnetconnectarea=us,cn &地区\r\n", bom: 1);
        r.Add("引导 BOM + CRLF 文件仍可读（us,cn→US,CN）", areasAre(c10, "US", "CN") && c10.RawValue == "us,cn", $"{c10}");
        var c11 = ld("b11.ini", "[net]\nnetconnectarea=US\n[net]\nnetconnectarea=JP,CN\n");
        r.Add("引导 重复 [net] 段两个 netconnectarea→无效（重复），RawValue=首个 US",
            invalidWith(c11, "重复") && c11.RawValue == "US", $"{c11}");
        var c12 = ld("b12.ini", "[net]\nnetconnectarea=US\nNetConnectArea=JP\n");
        r.Add("引导 同一 [net] 内大小写重复键→无效（重复），RawValue=首个 US", invalidWith(c12, "重复") && c12.RawValue == "US", $"{c12}");
        var c12b = ld("b12b.ini", "[net]\nnetconnectarea=US\n[msg]\nnetconnectarea=JP\n");
        r.Add("引导 跨段同名键不算重复：[net]=US + [msg]=JP → 有效 US", areasAre(c12b, "US"), $"{c12b}");
        var c13 = ld("b13.ini", "[net]\nother=x\n");
        r.Add("引导 空 [net] 段缺 netconnectarea→无效（缺少 netconnectarea）", invalidWith(c13, "缺少 netconnectarea") && c13.RawValue == "", $"{c13}");
        var c14 = ld("b14.ini", "");
        r.Add("引导 空文件→无效（缺少 [net] 分组）", invalidWith(c14, "缺少 [net] 分组") && c14.RawValue == "", $"{c14}");
        var c15 = ld("b15.ini", "[net]\nnetconnectarea=CN\n;分号整行注释\n#井号整行注释\n");
        r.Add("引导 [net] 内整行 ; 与 # 注释被跳过", areasAre(c15, "CN"), $"{c15}");
        var c16 = ld("b16.ini", "[net]\nnetconnectarea=" + new string('A', 15) + "\n");
        var previewWant = "「" + new string('A', 10) + "…」";
        r.Add("引导 非法长原值预览截断 10 字符加 …，RawValue 保留完整 15 字符",
            invalidWith(c16, previewWant) && c16.RawValue == new string('A', 15), $"err={c16.Error} rawLen={c16.RawValue.Length}");
        var c17 = ld("b17.ini", "[net]\nnetconnectarea=US\n");
        r.Add("引导 合法配置 Error 为空且 RawValue=US", c17.IsValid && c17.Error == "" && c17.RawValue == "US", $"{c17}");
        var c18 = ld("b18.ini", "[net]\nnetconnectarea=CN\r\nnetconnectarea=US\r\n");
        r.Add("引导 CRLF 下重复键仍判重复", invalidWith(c18, "重复") && c18.RawValue == "CN", $"{c18}");
    }

    private static byte[] KitHeader(ulong id, ushort type, ushort flags, uint length) => NetGuardKit.Header(id, type, flags, length);
}
