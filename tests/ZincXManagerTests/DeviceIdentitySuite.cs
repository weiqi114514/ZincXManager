using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ZincXManagerShared.Account;
using ZincXManagerShared.Network;

namespace ZincXManagerTests;

/// <summary>
/// 套件 49:设备身份兜底。
/// 纯逻辑覆盖来源信任解析、信封严格解析/构建、优先级屏蔽与不回退、持久 ID、包尾剥离;
/// 真起 ZXMS 覆盖默认信任 1,2,3、配置热更新、宽松模式、旧客户端和旧账号、封禁与每机名额。
/// </summary>
public static class DeviceIdentitySuite
{
    private const string Pass = "pw123456";
    private const int PortDefault = 21570;
    private const int PortHot = 21571;
    private const int PortLax = 21572;
    private const int PortPolicy = 21573;

    private static readonly string SelfVersion = ReadSelfVersion();
    private static readonly string H1 = new string('a', 64);
    private static readonly string H2 = new string('b', 64);
    private static readonly string H3 = new string('c', 64);
    private static readonly string H4 = new string('d', 64);
    private static readonly string H5 = new string('e', 64);

    private static string ReadSelfVersion()
    {
        var attr = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            typeof(DeviceIdentitySuite).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
        var raw = attr?.InformationalVersion ?? "";
        var plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    private static string Z(int source, string hash) => "zxid:v1:" + source + ":" + hash;

    private static string Env(params (int Source, string Hash)[] candidates)
        => DeviceIdentity.BuildEnvelope(candidates.Select(c => new DeviceIdentityCandidate(c.Source, c.Hash)));

    private static string EnvAll => Env((1, H1), (2, H2), (3, H3), (4, H4), (5, H5));

    private static DeviceIdentityCandidates Parse(string field)
    {
        if (!DeviceIdentity.TryParseEnvelope(field, out var candidates, out var error) || candidates is null)
            throw new InvalidOperationException("测试信封无法解析:" + error);
        return candidates;
    }

    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugMs)
    {
        var r = new SuiteResult { Name = "49 设备身份兜底(可信来源 / 热更新 / 旧数据 / 封禁名额 / 剥离)" };
        results.Add(r);

        try { RunPure(r, ws); }
        catch (Exception ex) { r.Add("纯逻辑段未抛异常", false, Describe(ex)); }

        try { await RunCloudProviderAsync(r); }
        catch (Exception ex) { r.Add("来源2云实例段未抛异常", false, Describe(ex)); }

        await DefaultTrustAsync(r, ws, debugMs);
        await HotTrustAsync(r, ws, debugMs);
        await LaxModeAsync(r, ws, debugMs);
        await BanAndQuotaAsync(r, ws, debugMs);
    }

    // ================= 纯逻辑 =================

    private static void RunPure(SuiteResult r, string ws)
    {
        var mask = 0;
        r.Add("信任文本 1,2,3 -> 掩码 7", DeviceIdentity.TryParseTrustedSources("1,2,3", out mask) && mask == 7, "mask=" + mask);
        r.Add("信任文本两端的空白被忽略", DeviceIdentity.TryParseTrustedSources(" 1,2,3 ", out mask) && mask == 7, "mask=" + mask);
        r.Add("none(忽略大小写) -> 掩码 0", DeviceIdentity.TryParseTrustedSources("  NoNe ", out mask) && mask == 0, "mask=" + mask);

        foreach (var (text, expected) in new (string Text, int Mask)[]
        {
            ("1", 1), ("2", 2), ("3", 4), ("4", 8), ("5", 16),
            ("5,1", 17), ("3,3", 4), ("1,2,3,4,5", 31), (" 5 , 1 ", 17)
        })
        {
            var ok = DeviceIdentity.TryParseTrustedSources(text, out mask) && mask == expected;
            r.Add("合法信任文本 " + text + " -> " + expected, ok, "mask=" + mask);
        }

        foreach (var text in new string?[] { null, "", " ", "0", "6", "01", "+1", "1,,2", "1,", ",1", "1 2", "1,6", "none,1", "1;2", "１", "all" })
        {
            var ok = !DeviceIdentity.TryParseTrustedSources(text, out mask);
            r.Add("非法信任文本 " + (text is null ? "<null>" : "\"" + text + "\"") + " 被拒绝", ok, "mask=" + mask);
        }

        r.Add("掩码 7 格式化为 1,2,3", DeviceIdentity.FormatTrustedSources(7) == "1,2,3", DeviceIdentity.FormatTrustedSources(7));
        r.Add("掩码 0 格式化为 none", DeviceIdentity.FormatTrustedSources(0) == "none", DeviceIdentity.FormatTrustedSources(0));
        r.Add("掩码 31 格式化为降序补齐 1~5", DeviceIdentity.FormatTrustedSources(31) == "1,2,3,4,5", DeviceIdentity.FormatTrustedSources(31));
        r.Add("Format 拒绝 -1 / 32", Throws<ArgumentOutOfRangeException>(() => DeviceIdentity.FormatTrustedSources(-1))
            && Throws<ArgumentOutOfRangeException>(() => DeviceIdentity.FormatTrustedSources(32)));
        r.Add("SourceBit 拒绝 0 / 6", Throws<ArgumentOutOfRangeException>(() => DeviceIdentity.SourceBit(0))
            && Throws<ArgumentOutOfRangeException>(() => DeviceIdentity.SourceBit(6)));
        r.Add("来源显示名 1..5 齐全且 0 是未知来源",
            DeviceIdentity.SourceDisplayName(1) == "主板序列号"
            && DeviceIdentity.SourceDisplayName(2) == "已验证的云实例ID"
            && DeviceIdentity.SourceDisplayName(3) == "系统UUID"
            && DeviceIdentity.SourceDisplayName(4) == "操作系统安装ID"
            && DeviceIdentity.SourceDisplayName(5) == "应用持久随机ID"
            && DeviceIdentity.SourceDisplayName(0) == "未知来源");

        r.Add("信封前缀识别只看大小写精确的 zxdi=",
            DeviceIdentity.IsEnvelopeField("zxdi=1;") == true
            && DeviceIdentity.IsEnvelopeField("ZXDI=1;") == false
            && DeviceIdentity.IsEnvelopeField(null) == false
            && DeviceIdentity.IsEnvelopeField("xzxdi=1;") == false);

        var built = DeviceIdentity.BuildEnvelope(new[]
        {
            new DeviceIdentityCandidate(5, H5), new DeviceIdentityCandidate(1, H1), new DeviceIdentityCandidate(3, H3)
        });
        r.Add("BuildEnvelope 按来源升序并输出稳定文本", built == "zxdi=1;1:" + H1 + ";3:" + H3 + ";5:" + H5, built);
        r.Add("BuildEnvelope 空集合是合法空信封", DeviceIdentity.BuildEnvelope(Array.Empty<DeviceIdentityCandidate>()) == "zxdi=1;");
        r.Add("TryParseEnvelope 往返:来源升序 1,3,5",
            DeviceIdentity.TryParseEnvelope(built, out var parsed, out var parseError) && parsed is not null
            && parsed.Sources.SequenceEqual(new[] { 1, 3, 5 }) && parsed.SourceMask == 21
            && parsed.TryGetHash(1, out var ph1) && ph1 == H1 && parsed.TryGetHash(3, out var ph3) && ph3 == H3
            && parsed.TryGetHash(5, out var ph5) && ph5 == H5 && !parsed.TryGetHash(2, out _),
            "error=" + parseError);
        r.Add("TryParseEnvelope 接受空信封", DeviceIdentity.TryParseEnvelope("zxdi=1;", out var empty, out var emptyError)
            && empty is not null && empty.Sources.Count == 0 && empty.SourceMask == 0, "error=" + emptyError);

        var bad = new (string? Field, string Error)[]
        {
            (null, "缺少设备身份信封"), ("", "缺少设备身份信封"), ("1:abc", "缺少设备身份信封"), ("ZXDI=1;", "缺少设备身份信封"),
            ("zxdi=1", "设备身份信封缺少版本分隔符"), ("zxdi=2;", "不支持的设备身份版本"),
            ("zxdi=1;;", "设备身份候选项格式错误"), ("zxdi=1;1", "设备身份候选项格式错误"),
            ("zxdi=1;:abc", "设备身份候选项格式错误"), ("zxdi=1;1:", "设备身份候选项格式错误"),
            ("zxdi=1;0:" + H1, "设备身份来源超出 1~5"), ("zxdi=1;01:" + H1, "设备身份来源超出 1~5"),
            ("zxdi=1;6:" + H1, "设备身份来源超出 1~5"), ("zxdi=1;1:abc", "设备身份哈希格式错误"),
            ("zxdi=1;1:" + H1.ToUpperInvariant(), "设备身份哈希格式错误"), ("zxdi=1;1:" + H1[..63], "设备身份哈希格式错误"),
            ("zxdi=1;1:" + H1 + ";1:" + H1, "设备身份来源重复"), ("zxdi=1;1:" + H1 + ":x", "设备身份哈希格式错误")
        };
        foreach (var (field, expectedError) in bad)
        {
            var ok = !DeviceIdentity.TryParseEnvelope(field, out var badParsed, out var err)
                && badParsed is null && err == expectedError;
            r.Add("拒绝坏信封 " + (field is null ? "<null>" : field.Length > 65 ? field[..65] + "…" : field), ok, "error=" + err);
        }

        r.Add("Build 拒绝越界来源", Throws<ArgumentOutOfRangeException>(()
            => DeviceIdentity.BuildEnvelope(new[] { new DeviceIdentityCandidate(0, H1) })));
        r.Add("Build 拒绝大写哈希", Throws<ArgumentException>(()
            => DeviceIdentity.BuildEnvelope(new[] { new DeviceIdentityCandidate(1, H1.ToUpperInvariant()) })));
        r.Add("Build 拒绝重复来源", Throws<ArgumentException>(()
            => DeviceIdentity.BuildEnvelope(new[] { new DeviceIdentityCandidate(1, H1), new DeviceIdentityCandidate(1, H2) })));

        var all = Parse(EnvAll);
        int selected = -1;
        var token = DeviceIdentity.SelectMachineToken(all, "LEGACY-IGNORED", 31, out selected);
        r.Add("全部信任时取最小来源 1,并返回原始哈希", token == H1 && selected == 1, "selected=" + selected + " token=" + token);
        token = DeviceIdentity.SelectMachineToken(all, "LEGACY-IGNORED", DeviceIdentity.SourceBit(3) | DeviceIdentity.SourceBit(5), out selected);
        r.Add("信任 3,5 时选来源 3 并带来源前缀", token == Z(3, H3) && selected == 3, "selected=" + selected + " token=" + token);
        token = DeviceIdentity.SelectMachineToken(all, "LEGACY-IGNORED", DeviceIdentity.SourceBit(2), out selected);
        r.Add("只信任 2 时选来源 2 并带来源前缀", token == Z(2, H2) && selected == 2, "selected=" + selected + " token=" + token);
        token = DeviceIdentity.SelectMachineToken(all, "LEGACY-IGNORED", DeviceIdentity.SourceBit(2) | DeviceIdentity.SourceBit(3), out selected);
        r.Add("信任 2,3 时来源 2 优先于来源 3", token == Z(2, H2) && selected == 2, "selected=" + selected + " token=" + token);
        token = DeviceIdentity.SelectMachineToken(all, "LEGACY-IGNORED", 0, out selected);
        r.Add("空信任名单不选任何候选", token is null && selected == 0, "selected=" + selected);

        var onlyHigh = Parse(Env((3, H3), (5, H5)));
        token = DeviceIdentity.SelectMachineToken(onlyHigh, H1, DeviceIdentity.SourceBit(1), out selected);
        r.Add("信封存在但无受信任候选时绝不回退旧机器码", token is null && selected == 0, "token=" + token);
        token = DeviceIdentity.SelectMachineToken(onlyHigh, H1, 31, out selected);
        r.Add("有 3,5 候选时即使旧值存在也选 3(不回退来源 1)", token == Z(3, H3) && selected == 3, "token=" + token);

        token = DeviceIdentity.SelectMachineToken(null, "  " + H1 + "  ", DeviceIdentity.SourceBit(1), out selected);
        r.Add("旧客户端无信封:信任来源1时原样修剪并采用 legacy", token == H1 && selected == 1, "token=" + token);
        token = DeviceIdentity.SelectMachineToken(null, "", DeviceIdentity.SourceBit(1), out selected);
        r.Add("旧客户端无信封:空机器码无候选", token is null && selected == 0, "token=" + token);
        token = DeviceIdentity.SelectMachineToken(null, H1, DeviceIdentity.SourceBit(3), out selected);
        r.Add("旧客户端无信封:来源1不受信任时不回退", token is null && selected == 0, "token=" + token);
        var emptyCandidates = Parse("zxdi=1;");
        token = DeviceIdentity.SelectMachineToken(emptyCandidates, H1, 31, out selected);
        r.Add("合法空信封有旧机器码也不回退", token is null && selected == 0, "token=" + token);

        r.Add("FormatMachineToken:来源1保持纯哈希", DeviceIdentity.FormatMachineToken(1, H1) == H1);
        r.Add("FormatMachineToken:来源5带 zxid:v1:5:", DeviceIdentity.FormatMachineToken(5, H5) == Z(5, H5));
        r.Add("FormatMachineToken 拒绝越界来源", Throws<ArgumentOutOfRangeException>(() => DeviceIdentity.FormatMachineToken(0, H1)));

        var prefix = "user|hash|legacy||nonce|proof|b0.5.0|0";
        var full = Encoding.UTF8.GetBytes(prefix + "|" + EnvAll);
        var before = (byte[])full.Clone();
        var stripped = DeviceIdentity.StripEnvelopeFromPayload(full);
        r.Add("Strip 去掉包尾最后一个 | 后的 zxdi 信封", Encoding.UTF8.GetString(stripped) == prefix, Encoding.UTF8.GetString(stripped));
        r.Add("Strip 不改调用方原数组", full.SequenceEqual(before));
        var noEnv = Encoding.UTF8.GetBytes(prefix);
        r.Add("Strip 无信封时原样返回同一数组", ReferenceEquals(DeviceIdentity.StripEnvelopeFromPayload(noEnv), noEnv));
        var trailing = Encoding.UTF8.GetBytes(prefix + "|");
        r.Add("Strip 末尾空字段原样返回", ReferenceEquals(DeviceIdentity.StripEnvelopeFromPayload(trailing), trailing));
        var upper = Encoding.UTF8.GetBytes(prefix + "|ZXDI=1;1:" + H1);
        r.Add("Strip 只认精确小写 zxdi= 前缀", ReferenceEquals(DeviceIdentity.StripEnvelopeFromPayload(upper), upper));
        var middle = Encoding.UTF8.GetBytes("a|zxdi=1;1:" + H1 + "|tail");
        r.Add("Strip 只处理最后一段,不改中间字段", ReferenceEquals(DeviceIdentity.StripEnvelopeFromPayload(middle), middle));
        var brokenEnv = Encoding.UTF8.GetBytes(prefix + "|zxdi=broken");
        r.Add("Strip 对包尾畸形信封也剥除(不转发给 ZXMOS)", Encoding.UTF8.GetString(DeviceIdentity.StripEnvelopeFromPayload(brokenEnv)) == prefix);

        var root = Path.Combine(ws, "_zxt", "device-pure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var got = DeviceIdentity.CollectCandidates(new FixedCloudProvider(" instance-abc "), root);
            var sources = got.Select(c => c.Source).ToArray();
            r.Add("Collect 候选来源按 1~5 升序且不重复", sources.SequenceEqual(sources.OrderBy(x => x).Distinct()), string.Join(",", sources));
            r.Add("Collect 每个非空哈希都是 64 位小写十六进制", got.All(c => IsHash(c.Hash)), string.Join(",", got.Select(c => c.Source + ":" + c.Hash.Length)));
            var c2 = got.Where(c => c.Source == 2).Select(c => c.Hash).FirstOrDefault();
            var expect2 = ExpectHash(2, "instance-abc");
            r.Add("来源2 只使用裁剪后的已验证云实例 ID 做域分离哈希", c2 == expect2, "got=" + (c2 ?? "<none>") + " expected=" + expect2);

            var idPath = Path.Combine(root, "ZincXManager", "device.id");
            var idText = File.Exists(idPath) ? File.ReadAllText(idPath).Trim() : "";
            var idParsed = Guid.TryParse(idText, out var fileGuid);
            r.Add("首次采集创建 ZincXManager/device.id 并写入 GUID", idParsed, "text=" + idText);
            var h5 = got.Where(c => c.Source == 5).Select(c => c.Hash).FirstOrDefault() ?? "";
            if (idParsed)
                r.Add("来源5 是规范 GUID 的域分离哈希", h5 == ExpectHash(5, fileGuid.ToString("D")), "got=" + h5);
            var again = DeviceIdentity.CollectCandidates(new FixedCloudProvider("changed-instance"), root);
            var h5Again = again.Where(c => c.Source == 5).Select(c => c.Hash).FirstOrDefault() ?? "";
            r.Add("重复采集的持久随机 ID 保持不变(不随云实例变化)", h5.Length == 64 && h5Again == h5, "first=" + h5 + " again=" + h5Again);

            var blank = DeviceIdentity.CollectCandidates(new FixedCloudProvider("   "), root);
            r.Add("云实例 ID 仅空白时不产生来源2", blank.All(c => c.Source != 2), string.Join(",", blank.Select(c => c.Source)));
            try
            {
                var thrown = DeviceIdentity.CollectCandidates(new ThrowingCloudProvider(), root);
                r.Add("云实例适配器抛异常只跳过来源2,不拖垮其他来源", thrown.All(c => c.Source != 2) && thrown.Any(c => c.Source == 5), string.Join(",", thrown.Select(c => c.Source)));
            }
            catch (Exception ex) { r.Add("云实例适配器抛异常只跳过来源2,不拖垮其他来源", false, Describe(ex)); }

            File.WriteAllText(idPath, "not-a-guid");
            var repaired = DeviceIdentity.CollectCandidates(new FixedCloudProvider("instance-abc"), root);
            var repairedText = File.ReadAllText(idPath).Trim();
            var repairedOk = Guid.TryParse(repairedText, out var repairedGuid);
            var repairedHash = repaired.Where(c => c.Source == 5).Select(c => c.Hash).FirstOrDefault() ?? "";
            r.Add("device.id 损坏时重建合法 GUID 并返回来源5", repairedOk && repairedHash == ExpectHash(5, repairedGuid.ToString("D")), "text=" + repairedText);
            var repairedAgain = DeviceIdentity.CollectCandidates(null, root);
            r.Add("重建后的 ID 下次采集保持一致", repairedAgain.Where(c => c.Source == 5).Select(c => c.Hash).FirstOrDefault() == repairedHash);

            var chosen = Guid.Parse("12345678-1234-4234-8234-123456789abc");
            File.WriteAllText(idPath, "  " + chosen.ToString("N") + "\r\n");
            var normalized = DeviceIdentity.CollectCandidates(null, root);
            var normalizedHash = normalized.Where(c => c.Source == 5).Select(c => c.Hash).FirstOrDefault() ?? "";
            r.Add("已有合法 GUID 支持花括号/连字符空白并规范为 D 格式哈希", normalizedHash == ExpectHash(5, chosen.ToString("D")), "got=" + normalizedHash);

            var loginEnv = DeviceIdentity.GetLoginEnvelope();
            var loginEnvAgain = DeviceIdentity.GetLoginEnvelope();
            var envOk = DeviceIdentity.TryParseEnvelope(loginEnv, out var loginCandidates, out var envErr);
            r.Add("进程内 GetLoginEnvelope 缓存一致且可解析", envOk && loginCandidates is not null && loginCandidates.Sources.Count > 0
                && string.Equals(loginEnv, loginEnvAgain, StringComparison.Ordinal), "error=" + envErr + " envelope=" + loginEnv);
            var legacyPayload = prefix + "|0";
            var appended = DeviceIdentity.AppendToPayload(legacyPayload);
            r.Add("AppendToPayload 无损保留旧字段并在尾部追加信封",
                appended == legacyPayload + "|" + loginEnv
                && Encoding.UTF8.GetString(DeviceIdentity.StripEnvelopeFromPayload(Encoding.UTF8.GetBytes(appended))) == legacyPayload,
                "appended=" + appended[..Math.Min(appended.Length, 180)]);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ================= 来源2 云实例 ID =================

    private static async Task RunCloudProviderAsync(SuiteResult r)
    {
        var ct = CancellationToken.None;

        var aliyunTransport = new ScriptedCloudTransport(req =>
            req.Url.Contains("100.100.100.200", StringComparison.Ordinal) ? Resp(200, "i-abc12345") : Resp(404, ""));
        var aliyun = await new AliyunMetadataSource().TryGetInstanceIdAsync(aliyunTransport, ct);
        r.Add("来源2/阿里云: 100.100.100.200 返回 i- 实例 ID", aliyun == "i-abc12345", "got=" + aliyun);
        var aliyunBad = await new AliyunMetadataSource().TryGetInstanceIdAsync(new ScriptedCloudTransport(_ => Resp(200, "<html>bad</html>")), ct);
        r.Add("来源2/阿里云: 非实例 ID 响应被拒绝", aliyunBad is null, "got=" + aliyunBad);

        var tencentTransport = new ScriptedCloudTransport(req =>
            req.Url.Contains("169.254.0.23", StringComparison.Ordinal) ? Resp(200, "ins-abc12345") : Resp(404, ""));
        var tencent = await new TencentMetadataSource().TryGetInstanceIdAsync(tencentTransport, ct);
        r.Add("来源2/腾讯云: 169.254.0.23 返回 ins- 实例 ID", tencent == "ins-abc12345", "got=" + tencent);
        var tencentBad = await new TencentMetadataSource().TryGetInstanceIdAsync(new ScriptedCloudTransport(_ => Resp(200, "i-abc12345")), ct);
        r.Add("来源2/腾讯云: 别的厂商前缀响应被拒绝", tencentBad is null, "got=" + tencentBad);

        var awsTransport = new ScriptedCloudTransport(req =>
        {
            if (req.Method == "PUT" && req.Url.Contains("/latest/api/token", StringComparison.Ordinal)) return Resp(200, "TOKEN-0123456789");
            if (req.Method == "GET" && req.Url.Contains("/latest/meta-data/instance-id", StringComparison.Ordinal)
                && req.Headers.TryGetValue("X-aws-ec2-metadata-token", out var token) && token == "TOKEN-0123456789")
                return Resp(200, "i-0123456789abcdef0");
            return Resp(403, "");
        });
        var aws = await new AwsImdsSource().TryGetInstanceIdAsync(awsTransport, ct);
        r.Add("来源2/AWS: 先取 IMDSv2 令牌再带令牌取实例 ID", aws == "i-0123456789abcdef0" && awsTransport.Requests.Count == 2,
            "got=" + aws + " requests=" + awsTransport.Requests.Count);
        var awsFailTransport = new ScriptedCloudTransport(_ => Resp(404, ""));
        var awsFail = await new AwsImdsSource().TryGetInstanceIdAsync(awsFailTransport, ct);
        r.Add("来源2/AWS: 取不到 IMDSv2 令牌时直接放弃", awsFail is null && awsFailTransport.Requests.Count == 1,
            "got=" + awsFail + " requests=" + awsFailTransport.Requests.Count);

        var azureTransport = new ScriptedCloudTransport(req =>
            req.Url.Contains("/metadata/instance/compute/vmId", StringComparison.Ordinal)
            && req.Headers.TryGetValue("Metadata", out var metadata) && metadata == "true"
                ? Resp(200, "12345678-1234-4234-8234-123456789ABC")
                : Resp(404, ""));
        var azure = await new AzureImdsSource().TryGetInstanceIdAsync(azureTransport, ct);
        r.Add("来源2/Azure: 要求 Metadata:true 且 vmId 规范为 D 格式", azure == "12345678-1234-4234-8234-123456789abc",
            "got=" + azure + " header=" + (azureTransport.Requests.Count > 0 && azureTransport.Requests[0].Headers.TryGetValue("Metadata", out var m) ? m : ""));
        var azureBad = await new AzureImdsSource().TryGetInstanceIdAsync(new ScriptedCloudTransport(_ => Resp(200, "not-a-guid")), ct);
        r.Add("来源2/Azure: 非 GUID 响应被拒绝", azureBad is null, "got=" + azureBad);

        var gcpTransport = new ScriptedCloudTransport(req =>
            req.Url.Contains("/computeMetadata/v1/instance/id", StringComparison.Ordinal)
            && req.Headers.TryGetValue("Metadata-Flavor", out var flavor) && flavor == "Google"
                ? Resp(200, "1234567890123456789", ("Metadata-Flavor", "Google"))
                : Resp(404, ""));
        var gcp = await new GcpMetadataSource().TryGetInstanceIdAsync(gcpTransport, ct);
        r.Add("来源2/GCP: 要求 Metadata-Flavor: Google 请求/响应头", gcp == "1234567890123456789", "got=" + gcp);
        var gcpNoHeader = await new GcpMetadataSource().TryGetInstanceIdAsync(new ScriptedCloudTransport(_ => Resp(200, "1234567890123456789")), ct);
        r.Add("来源2/GCP: 缺少厂商响应头时拒绝", gcpNoHeader is null, "got=" + gcpNoHeader);
        var gcpBad = await new GcpMetadataSource().TryGetInstanceIdAsync(new ScriptedCloudTransport(_ => Resp(200, "abc", ("Metadata-Flavor", "Google"))), ct);
        r.Add("来源2/GCP: 非数字实例 ID 被拒绝", gcpBad is null, "got=" + gcpBad);

        var huaweiTransport = new ScriptedCloudTransport(req =>
            req.Url.Contains("/openstack/latest/meta_data.json", StringComparison.Ordinal)
                ? Resp(200, "{\"uuid\":\"12345678-1234-4234-8234-123456789abc\"}")
                : Resp(404, ""));
        var huawei = await new HuaweiOpenStackSource().TryGetInstanceIdAsync(huaweiTransport, ct);
        r.Add("来源2/华为云: OpenStack meta_data.json 的 uuid", huawei == "12345678-1234-4234-8234-123456789abc", "got=" + huawei);
        var huaweiBad = await new HuaweiOpenStackSource().TryGetInstanceIdAsync(new ScriptedCloudTransport(_ => Resp(200, "not-json")), ct);
        r.Add("来源2/华为云: 非 JSON/坏 uuid 响应被拒绝", huaweiBad is null, "got=" + huaweiBad);

        var composite = new CloudInstanceIdProvider(new ScriptedCloudTransport(_ => Resp(200, "")), new ICloudInstanceIdSource[]
        {
            new ThrowingInstanceSource(),
            new FixedInstanceSource("first", "  instance-first  "),
            new FixedInstanceSource("second", "instance-second")
        });
        r.Add("来源2/组合器: 单个厂商抛异常后继续,返回第一个非空并裁剪", composite.GetVerifiedInstanceId() == "instance-first",
            "got=" + composite.GetVerifiedInstanceId());
        var empty = new CloudInstanceIdProvider(new ScriptedCloudTransport(_ => Resp(200, "")), Array.Empty<ICloudInstanceIdSource>());
        r.Add("来源2/组合器: 没有可用来源时返回 null", empty.GetVerifiedInstanceId() is null);
        r.Add("来源2/默认来源覆盖 6 家且名称唯一", CloudInstanceIdSources.Default.Count == 6
            && CloudInstanceIdSources.Default.Select(s => s.Name).Distinct(StringComparer.Ordinal).Count() == 6,
            "count=" + CloudInstanceIdSources.Default.Count);

        var injectedEnvelope = DeviceIdentity.BuildLoginEnvelope(new FixedCloudProvider(" instance-abc "));
        var injectedCandidates = Parse(injectedEnvelope);
        var injectedOk = injectedCandidates.TryGetHash(2, out var injectedHash) && injectedHash == ExpectHash(2, "instance-abc");
        r.Add("BuildLoginEnvelope: 来源2可用时信封包含来源2并裁剪值", injectedOk, "envelope=" + injectedEnvelope);
        var noCloudCandidates = Parse(DeviceIdentity.BuildLoginEnvelope(null));
        r.Add("BuildLoginEnvelope: 不传 provider 时不伪造来源2", !noCloudCandidates.TryGetHash(2, out _),
            "sources=" + string.Join(",", noCloudCandidates.Sources));
    }

    private static bool IsHash(string? s)
        => s is { Length: 64 } && s.All(ch => (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f'));

    private static string ExpectHash(int source, string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DeviceIdentity.HashDomainPrefix + source + "/" + value))).ToLowerInvariant();

    private static CloudMetadataResponse Resp(int status, string body, params (string Name, string Value)[] headers)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers) map[header.Name] = header.Value;
        return new CloudMetadataResponse(status, map, body);
    }

    private sealed class ScriptedCloudTransport : ICloudMetadataTransport
    {
        private readonly Func<CloudMetadataRequest, CloudMetadataResponse?> _handler;
        public List<CloudMetadataRequest> Requests { get; } = new();
        public ScriptedCloudTransport(Func<CloudMetadataRequest, CloudMetadataResponse?> handler) { _handler = handler; }
        public Task<CloudMetadataResponse?> SendAsync(CloudMetadataRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class FixedInstanceSource : ICloudInstanceIdSource
    {
        private readonly string _name;
        private readonly string? _id;
        public FixedInstanceSource(string name, string? id) { _name = name; _id = id; }
        public string Name => _name;
        public Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken) => Task.FromResult(_id);
    }

    private sealed class ThrowingInstanceSource : ICloudInstanceIdSource
    {
        public string Name => "抛异常的来源";
        public Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
            => throw new InvalidOperationException("测试用的云元数据查询失败");
    }

    private sealed class FixedCloudProvider : IVerifiedCloudInstanceIdProvider
    {
        private readonly string? _id;
        public FixedCloudProvider(string? id) { _id = id; }
        public string? GetVerifiedInstanceId() => _id;
    }

    private sealed class ThrowingCloudProvider : IVerifiedCloudInstanceIdProvider
    {
        public string? GetVerifiedInstanceId() => throw new InvalidOperationException("测试用的云实例查询失败");
    }

    // ================= 默认信任 1,2,3 =================

    private static async Task DefaultTrustAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "device-default"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortDefault, "设备身份-默认信任"));
            var up = ms.WaitPort(PortDefault);
            r.Add("默认信任段:ZXMS 监听 " + PortDefault, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) return;
            var configPath = Path.Combine(dir, "config.ini");
            r.Add("缺省 machine.trust 被写入 config.ini 的 1,2,3",
                WaitFor(() => ReadIniValue(configPath, "machine.trust") == "1,2,3", 8000), "value=" + ReadIniValue(configPath, "machine.trust"));
            r.Add("启动日志写明可信来源 1,2,3 及各来源含义",
                WaitFor(() => ms.Out.Contains("[设备身份] 可信来源:1,2,3(", StringComparison.Ordinal), 8000),
                FirstLine(ms.Out, "可信来源"));

            using var p = await Probe.ConnectAsync("127.0.0.1", PortDefault, "SAOS");

            var ack = await RegisterEnvAsync(p, "defall", "LEGACY-IGNORED", EnvAll);
            r.Add("默认信任 · 信封有 1..5 时选来源1,账号只存原始哈希(忽略旧字段)",
                ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defall"), H1), ack + " / " + AccountJson(dir, "defall"));
            r.Add("默认信任 · 注册日志标明采用来源1(主板序列号)",
                WaitFor(() => ms.Out.Contains("[设备身份] 注册 defall:采用来源1(主板序列号)", StringComparison.Ordinal), 5000), FirstLine(ms.Out, "注册 defall"));

            ack = await RegisterEnvAsync(p, "defuuid", "LEGACY-UUID", Env((3, H3), (5, H5)));
            r.Add("默认信任 · 有 3,5 时跳过不受信任的5,选来源3并存带前缀 token",
                ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defuuid"), Z(3, H3)), ack + " / " + AccountJson(dir, "defuuid"));
            ack = await RegisterEnvAsync(p, "defcloud", "LEGACY-CLOUD", Env((2, H2), (4, H4)));
            r.Add("默认信任 · 有 2,4 时跳过不受信任的4,选来源2并存带前缀 token",
                ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defcloud"), Z(2, H2)), ack + " / " + AccountJson(dir, "defcloud"));

            ack = await RegisterEnvAsync(p, "defonly5", "LEGACY-ONLY5", Env((5, H5)));
            r.Add("默认信任 · 只有不受信任的来源5时拒绝注册并且不落盘",
                ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("本服没有可用的可信设备身份来源", StringComparison.Ordinal)
                && AccountJson(dir, "defonly5").Length == 0, ack);
            r.Add("默认信任 · 拒绝日志写清可信=1,2,3、客户端提供=5",
                WaitFor(() => ms.Out.Contains("[设备身份] 拒绝注册 defonly5:可信名单内没有可用来源(可信=1,2,3,客户端提供=5)", StringComparison.Ordinal), 5000),
                FirstLine(ms.Out, "拒绝注册 defonly5"));

            ack = await RegisterEnvAsync(p, "defold", H1, null);
            r.Add("旧客户端兼容 · 无信封时来源1可用,旧机器码原样入账", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defold"), H1), ack);
            ack = await RegisterEnvAsync(p, "defold2", "OLD-MACHINE", null);
            r.Add("旧客户端兼容 · 任意旧机器码不做新格式校验", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defold2"), "OLD-MACHINE"), ack);

            ack = await RegisterEnvAsync(p, "defempty", "", null);
            r.Add("旧客户端兼容 · 无信封且空机器码仍给原来的取不到主板序列号提示",
                ack == "err|取不到主板序列号,本服要求绑定机器码;请确认主板序列号可读后重试,或联系服主关闭机器码必填", ack);
            ack = await RegisterEnvAsync(p, "defbad", H2, "zxdi=1;1:abc");
            r.Add("畸形信封在默认信任下直接拒绝,不改用旧字段",
                ack == "err|设备身份信息无效:设备身份哈希格式错误" && AccountJson(dir, "defbad").Length == 0, ack);
            r.Add("畸形信封拒绝日志有明确原因",
                WaitFor(() => ms.Out.Contains("[设备身份] 拒绝注册 defbad:设备身份信息无效:设备身份哈希格式错误", StringComparison.Ordinal), 5000),
                FirstLine(ms.Out, "拒绝注册 defbad"));

            ack = await LoginEnvAsync(p, "defall", "NEW-LEGACY-IGNORED", Env((1, H1), (3, H3)));
            r.Add("登录也用选中的来源1 token,旧字段不同不影响已有账号", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defall"), H1), ack);
            ack = await LoginEnvAsync(p, "defall", "LEGACY-IGNORED", Env((5, H5)));
            r.Add("登录时没有受信任候选(只有来源5)也拒绝,尽管账号存在", ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("本服没有可用的可信设备身份来源", StringComparison.Ordinal), ack);

            ack = await LoginEnvAsync(p, "defold", "NEW-LEGACY-IGNORED", Env((1, H1)));
            r.Add("旧账号(旧客户端注册、旧哈希)可被新客户端按来源1同 token 登录", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defold"), H1), ack);
            ack = await LoginEnvAsync(p, "defold2", "OLD-MACHINE", null);
            r.Add("旧账号可被旧客户端(无信封、同旧机器码)继续登录,原绑定不变", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "defold2"), "OLD-MACHINE"), ack);
            ack = await LoginEnvAsync(p, "defold2", "", null);
            r.Add("旧客户端不提供机器码时按 machine.require 拒绝,原绑定不变",
                ack == "err|取不到主板序列号,本服要求绑定机器码;请确认主板序列号可读后重试,或联系服主关闭机器码必填"
                && MachineIs(AccountJson(dir, "defold2"), "OLD-MACHINE"), ack);
            ack = await LoginEnvAsync(p, "defall", "LEGACY-IGNORED", "zxdi=2;");
            r.Add("登录的畸形信封同样拒绝并回明确错误", ack == "err|设备身份信息无效:不支持的设备身份版本", ack);

            r.Add("默认信任段只落盘 5 个成功账号(拒绝/畸形/无候选都不入库)", CountAccounts(dir) == 5, "count=" + CountAccounts(dir));
        }
        catch (Exception ex) { r.Add("默认信任段未抛异常", false, Describe(ex)); }
        finally { ms?.Dispose(); }
    }

    // ================= 热更新 machine.trust =================

    private static async Task HotTrustAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "device-hot"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortHot, "设备身份-热更新", "5,3", "1", "0"));
            var up = ms.WaitPort(PortHot);
            r.Add("热更新段:ZXMS 监听 " + PortHot, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) return;
            var configPath = Path.Combine(dir, "config.ini");
            r.Add("machine.trust 配置 5,3 按掩码规范显示为 3,5",
                WaitFor(() => ms.Out.Contains("[设备身份] 可信来源:3,5(", StringComparison.Ordinal), 8000), FirstLine(ms.Out, "可信来源"));

            using var p = await Probe.ConnectAsync("127.0.0.1", PortHot, "SAOS");
            var ack = await RegisterEnvAsync(p, "hotA", "LEGACY-A", EnvAll);
            r.Add("初始信任 3,5 · 信封 1..5 时跳过1而选3并存 zxid", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "hotA"), Z(3, H3)), ack);

            ack = await RegisterEnvAsync(p, "hotOnly1", "LEGACY-ONLY1", Env((1, H1)));
            r.Add("初始信任 3,5 · 只有来源1时拒绝,不用旧字段兜底", ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("本服没有可用的可信设备身份来源", StringComparison.Ordinal), ack);
            ack = await RegisterEnvAsync(p, "hotOld", H1, null);
            r.Add("初始信任 3,5 · 旧客户端(来源1)不能注册", ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("本服没有可用的可信设备身份来源", StringComparison.Ordinal), ack);

            var mark = ms.Out.Length;
            ms.SendCmd("config");
            r.Add("config 模式列出 machine.trust 与中文名 可信设备身份来源",
                WaitFor(() => NewOut(ms, mark).Contains("machine.trust") && NewOut(ms, mark).Contains("可信设备身份来源"), 8000),
                Tail(NewOut(ms, mark), 500));

            mark = ms.Out.Length; ms.SendCmd("machine.trust 1,4");
            r.Add("热更新 machine.trust 1,4 成功并打印新名单", WaitNew(ms, mark, "可信来源已改为 1,4", 8000), Tail(NewOut(ms, mark), 400));
            r.Add("热更新后 config.ini 写入 1,4", WaitFor(() => ReadIniValue(configPath, "machine.trust") == "1,4", 5000), ReadIniValue(configPath, "machine.trust"));

            ack = await RegisterEnvAsync(p, "hotC", "LEGACY-C", EnvAll);
            r.Add("热改 1,4 后下一次注册立刻选来源1并存原始哈希", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "hotC"), H1), ack);
            ack = await RegisterEnvAsync(p, "hotE", "LEGACY-E", Env((4, H4), (5, H5)));
            r.Add("热改 1,4 后只有来源4在名单内,选4并存带前缀 token", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "hotE"), Z(4, H4)), ack);
            ack = await RegisterEnvAsync(p, "hotOnly3", "LEGACY-ONLY3", Env((3, H3)));
            r.Add("热改 1,4 后刚被取消信任的来源3立即不可用", ack.StartsWith("err|", StringComparison.Ordinal), ack);
            ack = await RegisterEnvAsync(p, "hotLegacyNow", H1, null);
            r.Add("热改 1,4 后旧客户端(来源1)重新可用并原样绑定", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "hotLegacyNow"), H1), ack);

            ack = await LoginEnvAsync(p, "hotA", "LEGACY-A", EnvAll);
            r.Add("热改后旧账号仍能登录,且登录按新信任名单改绑为来源1 token",
                ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "hotA"), H1), ack + " / " + AccountJson(dir, "hotA"));

            mark = ms.Out.Length; ms.SendCmd("machine.trust 1,6");
            r.Add("热更新非法名单 1,6 被拒绝并提示设置失败", WaitNew(ms, mark, "设置失败", 8000), Tail(NewOut(ms, mark), 300));
            r.Add("非法热更新不改 config.ini", ReadIniValue(configPath, "machine.trust") == "1,4", ReadIniValue(configPath, "machine.trust"));
            ack = await RegisterEnvAsync(p, "hotStill", "LEGACY-STILL", Env((4, H4)));
            r.Add("非法热更新不改内存中的有效名单(来源4仍可用)", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "hotStill"), Z(4, H4)), ack);

            mark = ms.Out.Length; ms.SendCmd("machine.trust 4,4,1");
            r.Add("热更新 4,4,1 接受重复项并规范化日志为 1,4", WaitNew(ms, mark, "可信来源已改为 1,4", 8000), Tail(NewOut(ms, mark), 300));
            r.Add("重复项规范化后 config.ini 为 1,4", WaitFor(() => ReadIniValue(configPath, "machine.trust") == "1,4", 5000), ReadIniValue(configPath, "machine.trust"));

            mark = ms.Out.Length; ms.SendCmd("machine.trust none");
            r.Add("热更新 machine.trust none 立刻生效", WaitNew(ms, mark, "可信来源已改为 none", 8000), Tail(NewOut(ms, mark), 300));
            r.Add("none 写入 config.ini", WaitFor(() => ReadIniValue(configPath, "machine.trust") == "none", 5000), ReadIniValue(configPath, "machine.trust"));
            ack = await RegisterEnvAsync(p, "hotNone", "LEGACY-NONE", EnvAll);
            r.Add("信任名单清空后即使有完整信封也拒绝(不是回退默认)", ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("本服没有可用的可信设备身份来源", StringComparison.Ordinal), ack);
            ack = await LoginEnvAsync(p, "hotC", "", null);
            r.Add("信任名单清空后旧客户端登录也拒绝", ack.StartsWith("err|", StringComparison.Ordinal), ack);
            ms.SendCmd("exitc");
        }
        catch (Exception ex) { r.Add("热更新段未抛异常", false, Describe(ex)); }
        finally { ms?.Dispose(); }
    }

    // ================= 宽松模式 / 热改 require =================

    private static async Task LaxModeAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "device-lax"));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortLax, "设备身份-宽松模式", "none", "0", "1"));
            var up = ms.WaitPort(PortLax);
            r.Add("宽松模式段:ZXMS 监听 " + PortLax, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) return;
            var configPath = Path.Combine(dir, "config.ini");
            r.Add("启动为 machine.trust=none、machine.require=0",
                WaitFor(() => ms.Out.Contains("[设备身份] 可信来源:none(", StringComparison.Ordinal), 8000), FirstLine(ms.Out, "可信来源"));

            using var p = await Probe.ConnectAsync("127.0.0.1", PortLax, "SAOS");
            var ack = await RegisterEnvAsync(p, "laxnew", "LEGACY-1", EnvAll);
            r.Add("宽松+none · 有完整信封也放行,但机器码存空串(不采用未信任来源)", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "laxnew"), ""), ack);
            ack = await RegisterEnvAsync(p, "laxold", H1, null);
            r.Add("宽松+none · 旧客户端无信封也放行,机器码存空串", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "laxold"), ""), ack);
            ack = await RegisterEnvAsync(p, "laxbad", H2, "zxdi=1;1:zz");
            r.Add("宽松模式也不放过畸形信封(明确拒绝而不是按空信封处理)", ack == "err|设备身份信息无效:设备身份哈希格式错误" && AccountJson(dir, "laxbad").Length == 0, ack);

            var mark = ms.Out.Length;
            ms.SendCmd("config");
            r.Add("宽松段进入 config 模式", WaitFor(() => NewOut(ms, mark).Contains("machine.trust"), 8000), Tail(NewOut(ms, mark), 300));
            mark = ms.Out.Length; ms.SendCmd("machine.trust 1");
            r.Add("宽松段热改信任为 1 成功", WaitNew(ms, mark, "可信来源已改为 1", 8000), Tail(NewOut(ms, mark), 300));

            ack = await RegisterEnvAsync(p, "laxafter", H1, null);
            r.Add("require=0 但信任1后,旧客户端来源1可用并实际绑定(不再是空)", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "laxafter"), H1), ack);
            ack = await RegisterEnvAsync(p, "laxquota", "OTHER-LEGACY", Env((1, H1)));
            r.Add("require=0 不关闭名额:同一来源1 token 的第二个账号被每机上限拒绝",
                ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains(MachineQuota.RegisterDenied, StringComparison.Ordinal), ack);
            ack = await RegisterEnvAsync(p, "laxuntrusted", "LEGACY-3", Env((3, H3)));
            r.Add("require=0 且候选来源不在名单内时仍放行,但只存空机器码",
                ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "laxuntrusted"), ""), ack);

            mark = ms.Out.Length; ms.SendCmd("machine.require 1");
            r.Add("热改 machine.require 1", WaitFor(() => ReadIniValue(configPath, "machine.require") == "1", 8000),
                "require=" + ReadIniValue(configPath, "machine.require") + " out=" + Tail(NewOut(ms, mark), 200));
            ack = await RegisterEnvAsync(p, "laxstrict", "LEGACY-STRICT", Env((3, H3)));
            r.Add("热改 require=1 后,信任名单外候选立刻被拒绝", ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("本服没有可用的可信设备身份来源", StringComparison.Ordinal), ack);
            ack = await RegisterEnvAsync(p, "laxstrict2", "LEGACY-2", Env((1, H2)));
            r.Add("热改 require=1 后,受信任来源1的新 token 仍可注册", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "laxstrict2"), H2), ack);
            ms.SendCmd("exitc");
        }
        catch (Exception ex) { r.Add("宽松模式段未抛异常", false, Describe(ex)); }
        finally { ms?.Dispose(); }
    }

    // ================= 选中 token 用于封禁 / 名额 =================

    private static async Task BanAndQuotaAsync(SuiteResult r, string ws, string debugMs)
    {
        Svc? ms = null;
        try
        {
            var dir = Svc.PrepareBin(debugMs, Path.Combine(ws, "_zxt", "device-policy"));
            File.WriteAllText(Path.Combine(dir, "bans.json"),
                "[{\"kind\":\"machine\",\"value\":\"" + Z(3, H3) + "\",\"expireAt\":null,\"reason\":\"设备身份封禁测试\"}]",
                new UTF8Encoding(false));
            ms = Svc.Start(Path.Combine(dir, "ZincXManagerServer.exe"), dir, Ini(PortPolicy, "设备身份-封禁名额", "3,4,5", "1", "1"));
            var up = ms.WaitPort(PortPolicy);
            r.Add("封禁名额段:ZXMS 监听 " + PortPolicy, up, up ? "" : Svc.LastLines(ms, 6));
            if (!up) return;
            r.Add("封禁名额段启动信任来源 3,4,5", WaitFor(() => ms.Out.Contains("[设备身份] 可信来源:3,4,5(", StringComparison.Ordinal), 8000), FirstLine(ms.Out, "可信来源"));

            using var p = await Probe.ConnectAsync("127.0.0.1", PortPolicy, "SAOS");
            var ack = await RegisterEnvAsync(p, "banreg", "SAME-LEGACY", Env((3, H3), (5, H5)));
            r.Add("选中来源3 token 在 machine 封禁名单:注册被拒,不用旧字段或来源5绕过",
                ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("已被封禁:设备身份封禁测试", StringComparison.Ordinal)
                && AccountJson(dir, "banreg").Length == 0, ack);

            ack = await RegisterEnvAsync(p, "loginban", "SAME-LEGACY", Env((5, H5)));
            r.Add("同一旧字段但选中来源5(未封禁)可以注册并存 zxid:v1:5", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "loginban"), Z(5, H5)), ack);
            ack = await RegisterEnvAsync(p, "foursrc", "SAME-LEGACY", Env((4, H4)));
            r.Add("同一旧字段选中来源4可以注册(封禁只认选中 token,不认 legacy)",
                ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "foursrc"), Z(4, H4)), ack);

            ack = await RegisterEnvAsync(p, "quotasrc", "OTHER-LEGACY", Env((4, H4), (5, H5)));
            r.Add("选中来源4与 foursrc 同 token:第二账号被每机名额拒绝",
                ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains(MachineQuota.RegisterDenied, StringComparison.Ordinal), ack);
            r.Add("名额拒绝不落盘(仍只有两个成功账号)", CountAccounts(dir) == 2, "count=" + CountAccounts(dir));

            ack = await LoginEnvAsync(p, "loginban", "SAME-LEGACY", Env((3, H3), (5, H5)));
            r.Add("登录选中的来源3 token 被 ban:即使旧账号属于来源5也拒绝", ack.StartsWith("err|", StringComparison.Ordinal) && ack.Contains("已被封禁", StringComparison.Ordinal), ack);
            r.Add("登录被 ban 拒绝后不修改原账号的来源5 token", MachineIs(AccountJson(dir, "loginban"), Z(5, H5)));
            ack = await LoginEnvAsync(p, "loginban", "ANY-LEGACY", Env((5, H5)));
            r.Add("同一账号改用未被封禁的已绑定来源5 token 登录成功", ack.StartsWith("ok|", StringComparison.Ordinal) && MachineIs(AccountJson(dir, "loginban"), Z(5, H5)), ack);
            ack = await LoginEnvAsync(p, "foursrc", "SAME-LEGACY", "zxdi=1;1:abc");
            r.Add("登录畸形信封仍先报设备身份错误(不进入密码和封禁判断)", ack == "err|设备身份信息无效:设备身份哈希格式错误", ack);
        }
        catch (Exception ex) { r.Add("封禁名额段未抛异常", false, Describe(ex)); }
        finally { ms?.Dispose(); }
    }

    // ================= 真实服务端测试工具 =================

    private static Dictionary<string, string> Ini(int port, string name, string? trust = null, string require = "1", string maxPer = "0")
    {
        var d = new Dictionary<string, string>
        {
            ["configver"] = "2",
            ["connectOS"] = "0",
            ["linkname"] = "0",
            ["name"] = name,
            ["czport"] = port.ToString(),
            ["machine.require"] = require,
            ["account.maxper"] = maxPer,
            ["loginrate"] = "0",
            ["packetrate"] = "0",
        };
        if (trust is not null) d["machine.trust"] = trust;
        return d;
    }

    private static async Task<string> RegisterEnvAsync(Probe probe, string user, string legacyMachine, string? envelope)
    {
        probe.DrainQueued(Protocol.AccountRegisterAck);
        var hash = PasswordHash.Hash(user, Pass);
        var nonce = LoginProof.NewNonce();
        var proof = LoginProof.Compute(hash, nonce);
        var payload = user + "|" + hash + "|" + legacyMachine + "|" + nonce + "|" + proof + "|" + SelfVersion;
        if (envelope is not null) payload += "|" + envelope;
        await probe.SendAsync(2, Protocol.AccountRegister, Encoding.UTF8.GetBytes(payload));
        return await probe.TakeAsync(Protocol.AccountRegisterAck, 8000) ?? "(无回执)";
    }

    private static async Task<string> LoginEnvAsync(Probe probe, string user, string legacyMachine, string? envelope)
    {
        probe.DrainQueued(Protocol.AccountLoginAck);
        var hash = PasswordHash.Hash(user, Pass);
        var nonce = LoginProof.NewNonce();
        var proof = LoginProof.Compute(hash, nonce);
        var payload = user + "|" + hash + "|" + Protocol.RegisterLevel + "|zxms|" + legacyMachine + "||" + nonce + "|" + proof + "|" + SelfVersion + "|0";
        if (envelope is not null) payload += "|" + envelope;
        await probe.SendAsync(2, Protocol.AccountLogin, Encoding.UTF8.GetBytes(payload));
        return await probe.TakeAsync(Protocol.AccountLoginAck, 8000) ?? "(无回执)";
    }

    private static string ReadIniValue(string file, string key)
    {
        if (!File.Exists(file)) return "";
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var i = line.IndexOf('=');
                if (i > 0 && line[..i].Trim() == key)
                    return ZincXManagerShared.Config.ZxmConfigSyntax.ValueOf(line[(i + 1)..].Trim());
            }
        }
        catch { }
        return "";
    }

    private static string AccountJson(string dir, string name)
    {
        var dataDir = Path.Combine(dir, "User", "Data");
        if (!Directory.Exists(dataDir)) return "";
        foreach (var file in Directory.GetFiles(dataDir, "*.json"))
        {
            var text = ReadShared(file);
            if (text.Contains("\"name\":\"" + name + "\"", StringComparison.Ordinal)) return text;
        }
        return "";
    }

    private static int CountAccounts(string dir)
    {
        var dataDir = Path.Combine(dir, "User", "Data");
        return Directory.Exists(dataDir) ? Directory.GetFiles(dataDir, "*.json").Length : 0;
    }

    private static bool MachineIs(string json, string machine)
        => json.Contains("\"machine\":\"" + machine + "\"", StringComparison.Ordinal);

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch { return ""; }
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (condition()) return true;
            Thread.Sleep(100);
        }
        return condition();
    }

    private static string NewOut(Svc svc, int from)
    {
        var all = svc.Out;
        return from < all.Length ? all[from..] : "";
    }

    private static bool WaitNew(Svc svc, int from, string contains, int timeoutMs)
        => WaitFor(() => NewOut(svc, from).Contains(contains, StringComparison.Ordinal), timeoutMs);

    private static string FirstLine(string text, string contains)
    {
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (t.Contains(contains, StringComparison.Ordinal)) return t;
        }
        return "没找到含「" + contains + "」的行";
    }

    private static string Tail(string text, int max)
        => text.Length <= max ? text : text[^max..];

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        catch { return false; }
        return false;
    }

    private static string Describe(Exception ex) => ex.GetType().Name + ": " + ex.Message;
}
