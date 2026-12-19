using System.Diagnostics;  // 外部进程计时
using System.Text;  // UTF-8 读写
using System.Text.RegularExpressions;  // 自动序列号格式
using System.Xml.Linq;  // 解析许可证 XML
using Standard.Licensing;  // 造旧格式 / 过期 / 缺字段测试证
using ZincXManagerShared.Network;  // 官方握手协议号
using ZincXManagerShared.Verify;  // OfficialLicense / OfficialKey / OfficialHandshake

namespace ZincXManagerTests;

/// <summary>
/// 套件 5：去掉 official.key / keyhash 后的官方许可证完整回归。
/// <para>正常：进程内签发与校验、无 key 文件、旧格式兼容、CLI 新语法、真 ZXMOS 启动与 5021 握手。</para>
/// <para>异常：缺证 / 过期 / 篡改 / 非 XML / 缺 product / 错 product / 旧 key 与 ZXM_KEY 干扰。</para>
/// <para>易用性：部署只需 official.lic；非法天数与旧脚本调用作为独立探针在报告里记录。</para>
/// </summary>
public static class OfficialLicenseCases
{
    private const string SuiteName = "5 官方验证(证书/证明)";
    private const string OsName = "CSharp-官方服";
    private const string Serial = "ZX-CS-0001";

    // 每个真进程用不同端口：正常启动的三个进程互不抢端口；veto 进程顺序启动。
    private const int PortMain = 21466;
    private const int PortOldFormat = 21467;
    private const int PortInterfere = 21468;
    private const int PortNoFile = 21469;
    private const int PortExpired = 21470;
    private const int PortTampered = 21471;
    private const int PortBadFormat = 21472;
    private const int PortNoProduct = 21473;
    private const int PortWrongProduct = 21474;

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr, long ElapsedMs, bool TimedOut)
    {
        public string Brief => $"exit={ExitCode} ms={ElapsedMs} stdout={Cut(Stdout)} stderr={Cut(Stderr)}";
    }

    public static async Task RunAsync(List<SuiteResult> results, string ws, string debugOs, string licTool)
    {
        var r = new SuiteResult { Name = SuiteName };
        results.Add(r);

        var oldBypass = Environment.GetEnvironmentVariable("ZXM_ALLOW_UNOFFICIAL");
        var oldLicense = Environment.GetEnvironmentVariable("ZXM_LICENSE");
        var oldKey = Environment.GetEnvironmentVariable("ZXM_KEY");
        try
        {
            // 本轮只测强制验证，切掉测试放行口；也不允许外部 ZXM_LICENSE 把许可证指到别处。
            Environment.SetEnvironmentVariable("ZXM_ALLOW_UNOFFICIAL", null, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("ZXM_LICENSE", null, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("ZXM_KEY", null, EnvironmentVariableTarget.Process);
            await RunCoreAsync(r, ws, debugOs, licTool, oldKey);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.GetType().Name + ": " + ex.Message;
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZXM_ALLOW_UNOFFICIAL", oldBypass, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("ZXM_LICENSE", oldLicense, EnvironmentVariableTarget.Process);
            Environment.SetEnvironmentVariable("ZXM_KEY", oldKey, EnvironmentVariableTarget.Process);
        }
    }

    private static async Task RunCoreAsync(SuiteResult r, string ws, string debugOs, string licTool, string? oldKeyEnv)
    {
        var keyDir = Path.Combine(ws, "_keys");
        var priv = Path.Combine(keyDir, "official-private.pem");
        var pub = Path.Combine(keyDir, "official-public.pem");
        var pass = Environment.GetEnvironmentVariable("ZXM_LIC_PASS") ?? "";
        r.Add("官方私钥存在", File.Exists(priv), priv);
        r.Add("官方公钥存在", File.Exists(pub), pub);
        r.Add("签证实入口令可用", pass.Length > 0, pass.Length > 0 ? "" : "环境变量 ZXM_LIC_PASS 没设置");
        if (!File.Exists(priv) || !File.Exists(pub) || pass.Length == 0)
        {
            return;
        }

        var privateKey = File.ReadAllText(priv, Encoding.UTF8).Trim();
        var publicKey = File.ReadAllText(pub, Encoding.UTF8).Trim();
        r.Add("内置 OfficialKey 与新公钥文件一致", OfficialKey.Create().Trim() == publicKey, "");

        var root = Path.Combine(ws, "_zxt", "official-keyhash-r2");
        Directory.CreateDirectory(root);
        var cliDir = Path.Combine(root, "cli");
        Directory.CreateDirectory(cliDir);

        // ================= A1 进程内：新证无 keyhash、只要 official.lic、旧格式兼容 =================
        var ipDir = Path.Combine(root, "inproc");
        Directory.CreateDirectory(ipDir);
        RemoveIfExists(Path.Combine(ipDir, "official.lic"));
        RemoveIfExists(Path.Combine(ipDir, "official.key"));

        var newText = OfficialLicense.Sign(privateKey, pass, OsName, 30, Serial);
        r.Add("进程内 Sign 返回许可证 XML", newText.Contains("<License>", StringComparison.Ordinal), Length(newText));
        var newDoc = XDocument.Parse(newText);
        var featureNames = newDoc.Descendants("Feature")
            .Select(e => (string?)e.Attribute("name") ?? "")
            .ToArray();
        r.Add("新证 ProductFeatures 没有 keyhash", !featureNames.Contains("keyhash", StringComparer.OrdinalIgnoreCase), string.Join(",", featureNames));
        r.Add("新证 XML 文本不含 keyhash", !newText.Contains("keyhash", StringComparison.OrdinalIgnoreCase), "");
        r.Add("新证 ProductFeatures 是 ZXMOS", Feature(newDoc, "product") == "ZXMOS", Feature(newDoc, "product"));
        r.Add("新证产品名/序列号/签发日/名称齐全",
            Feature(newDoc, "product").Length > 0 && Feature(newDoc, "serial").Length > 0
            && Feature(newDoc, "issued").Length > 0 && Feature(newDoc, "name").Length > 0,
            string.Join(",", featureNames));

        var builtIn = OfficialLicense.Verify(newText, OfficialKey.Create());
        r.Add("新证用内置 OfficialKey 验签通过", builtIn.Ok, builtIn.Code + " " + builtIn.Detail);
        r.Add("新证名称正确", builtIn.Name == OsName, builtIn.Name);
        r.Add("新证序列号正确", builtIn.Serial == Serial, builtIn.Serial);

        var licOnly = Path.Combine(ipDir, "official.lic");
        WriteLic(licOnly, newText);
        r.Add("进程内目录只有 official.lic（无 official.key）", !File.Exists(Path.Combine(ipDir, "official.key")), "");
        var check = OfficialLicense.Check(ipDir);
        r.Add("Check 只读 official.lic 通过", check.Ok, check.Code + " " + check.Detail);
        r.Add("Check 不要求 official.key", check.Ok && !File.Exists(Path.Combine(ipDir, "official.key")), "");

        // 旧格式：features 里带 keyhash，但仍是真私钥签的；新 Verify 应忽略它并放行。
        var oldText = MakeSignedLicense(privateKey, pass, OsName, DateTime.Now.AddDays(30),
            new Dictionary<string, string>
            {
                ["product"] = "ZXMOS",
                ["keyhash"] = "dc91b636e79a7523e3099a257b97756a4c358ff97ca8e20047072c621abf463c",
                ["serial"] = Serial,
                ["issued"] = DateTime.Now.ToString("yyyy-MM-dd"),
                ["name"] = OsName,
            });
        r.Add("旧格式测试证含 keyhash", oldText.Contains("keyhash", StringComparison.OrdinalIgnoreCase), "");
        var oldVerdict = OfficialLicense.Verify(oldText, OfficialKey.Create());
        r.Add("旧格式带 keyhash 的证仍通过 Verify", oldVerdict.Ok, oldVerdict.Code + " " + oldVerdict.Detail);
        r.Add("旧格式证名称/序列号正确", oldVerdict.Name == OsName && oldVerdict.Serial == Serial, oldVerdict.Name + "/" + oldVerdict.Serial);

        // ================= A2 CLI 真进程：新语法、两种口令传法、verify、keygen、help、machine =================
        // 真实私钥 + 显式序列号 + 环境变量口令（命令行不带 --pass）。
        var explicitLic = Path.Combine(cliDir, "explicit.lic");
        RemoveIfExists(explicitLic);
        var envArgs = new[] { "sign", priv, OsName, "30", explicitLic, Serial };
        var envSign = await RunToolAsync(licTool, cliDir, envArgs, new Dictionary<string, string?> { ["ZXM_LIC_PASS"] = pass, ["ZXM_KEY"] = null });
        r.Add("CLI sign 显式序列号+env 口令退出码 0", envSign.ExitCode == 0, envSign.Brief);
        r.Add("CLI 显式序列号证书已生成", File.Exists(explicitLic), explicitLic);
        var explicitText = File.Exists(explicitLic) ? File.ReadAllText(explicitLic, Encoding.UTF8) : "";
        r.Add("CLI 新证 XML 无 keyhash", explicitText.Length > 0 && !explicitText.Contains("keyhash", StringComparison.OrdinalIgnoreCase), Length(explicitText));
        var explicitDoc = explicitText.Length > 0 ? XDocument.Parse(explicitText) : null;
        r.Add("CLI 新证名称/序列号正确", explicitDoc is not null && Feature(explicitDoc, "name") == OsName && Feature(explicitDoc, "serial") == Serial, explicitDoc is null ? "" : Feature(explicitDoc, "name") + "/" + Feature(explicitDoc, "serial"));

        var cliVerifyNew = await RunToolAsync(licTool, cliDir, new[] { "verify", pub, explicitLic });
        r.Add("CLI verify 新公钥验新证退出码 0", cliVerifyNew.ExitCode == 0, cliVerifyNew.Brief);
        r.Add("CLI verify 输出 [通过] 与序列号", cliVerifyNew.Stdout.Contains("[通过]", StringComparison.Ordinal) && cliVerifyNew.Stdout.Contains(Serial, StringComparison.Ordinal), cliVerifyNew.Brief);

        // keygen 用测试内临时口令；sign 走 --pass（子进程去掉 ZXM_LIC_PASS，证明 --pass 单独可用）。
        var keygenDir = Path.Combine(cliDir, "keygen");
        var tempPass = "Test-" + Guid.NewGuid().ToString("N");
        var keygen = await RunToolAsync(licTool, cliDir, new[] { "keygen", keygenDir, "--pass", tempPass }, new Dictionary<string, string?> { ["ZXM_LIC_PASS"] = null });
        r.Add("CLI keygen 退出码 0", keygen.ExitCode == 0, keygen.Brief);
        var tempPriv = Path.Combine(keygenDir, "official-private.pem");
        var tempPub = Path.Combine(keygenDir, "official-public.pem");
        r.Add("CLI keygen 生成公私钥文件", File.Exists(tempPriv) && File.Exists(tempPub), keygenDir);

        var autoLic = Path.Combine(cliDir, "auto.lic");
        RemoveIfExists(autoLic);
        var autoSign = await RunToolAsync(licTool, cliDir, new[] { "sign", tempPriv, "CSharp-自动序列号", "7", autoLic, "--pass", tempPass }, new Dictionary<string, string?> { ["ZXM_LIC_PASS"] = null });
        r.Add("CLI sign 自动序列号+--pass 退出码 0", autoSign.ExitCode == 0, autoSign.Brief);
        r.Add("CLI 自动序列号证书已生成", File.Exists(autoLic), autoLic);
        var autoText = File.Exists(autoLic) ? File.ReadAllText(autoLic, Encoding.UTF8) : "";
        var autoSerial = autoText.Length > 0 ? Feature(XDocument.Parse(autoText), "serial") : "";
        r.Add("CLI 自动序列号格式 ZX-14位数字", Regex.IsMatch(autoSerial, @"^ZX-\d{14}$"), autoSerial);
        var cliVerifyAuto = await RunToolAsync(licTool, cliDir, new[] { "verify", tempPub, autoLic });
        r.Add("CLI verify 临时公钥验自动序列号证退出码 0", cliVerifyAuto.ExitCode == 0, cliVerifyAuto.Brief);
        r.Add("CLI verify 自动序列号证 [通过]", cliVerifyAuto.Stdout.Contains("[通过]", StringComparison.Ordinal), cliVerifyAuto.Brief);

        // help / machine 新口径。
        var help = await RunToolAsync(licTool, cliDir, new[] { "help" });
        r.Add("CLI help 退出码 0", help.ExitCode == 0, help.Brief);
        r.Add("CLI help 显示 sign 新用法", help.Stdout.Contains("<私钥> <名称> <天数> <输出.lic> [序列号] [--pass <口令>]", StringComparison.Ordinal), help.Brief);
        r.Add("CLI help 显示 verify 新用法", help.Stdout.Contains("verify <公钥> <official.lic>", StringComparison.Ordinal), help.Brief);
        r.Add("CLI help 不再出现授权码", !help.Stdout.Contains("授权码", StringComparison.Ordinal) && !help.Stderr.Contains("授权码", StringComparison.Ordinal), "");

        var machine = await RunToolAsync(licTool, cliDir, new[] { "machine" });
        r.Add("CLI machine 退出码 0", machine.ExitCode == 0, machine.Brief);
        r.Add("CLI machine 不再出现授权码", !machine.Stdout.Contains("授权码", StringComparison.Ordinal) && !machine.Stderr.Contains("授权码", StringComparison.Ordinal), machine.Brief);
        r.Add("CLI machine 提示只作参考", machine.Stderr.Contains("许可证不再使用机器码", StringComparison.Ordinal), machine.Brief);

        // 缺参：退出码 2，stderr 是新用法。
        var missingArg = await RunToolAsync(licTool, cliDir, new[] { "sign", "only-one-arg" });
        r.Add("CLI sign 缺参退出码 2", missingArg.ExitCode == 2, missingArg.Brief);
        r.Add("CLI sign 缺参 stderr 给新用法", missingArg.Stderr.Contains("用法:zxm-lic sign <私钥> <名称> <天数> <输出.lic> [序列号] [--pass <口令>]", StringComparison.Ordinal), missingArg.Brief);
        r.Add("CLI sign 缺参 stderr 无授权码", !missingArg.Stderr.Contains("授权码", StringComparison.Ordinal), "");

        // ================= A2b CLI 参数校验回归：非法天数/旧顺序/错位参数/非法序列号/缺口令值 =================
        var invalidDir = ResetDir(Path.Combine(cliDir, "invalid-args"));
        var noEnvPass = new Dictionary<string, string?> { ["ZXM_LIC_PASS"] = null };

        // 天数上下界：1 与 365000 合法（见下方合法组），其余全部拒绝且不生成文件。
        var badDays = new[] { "-5", "0", "abc", "365001", "3650000", "3650001" };
        for (var i = 0; i < badDays.Length; i++)
        {
            var day = badDays[i];
            var dayLic = Path.Combine(invalidDir, $"days-{i}.lic");
            RemoveIfExists(dayLic);
            var res = await RunToolAsync(licTool, invalidDir,
                new[] { "sign", tempPriv, "CSharp-非法天数", day, dayLic, "--pass", tempPass }, noEnvPass);
            r.Add($"CLI sign 非法天数 {day} 退出码 2", res.ExitCode == 2, res.Brief);
            r.Add($"CLI sign 非法天数 {day} stderr 报 1-365000", res.Stderr.Contains("天数必须是 1-365000 的整数:", StringComparison.Ordinal), res.Brief);
            r.Add($"CLI sign 非法天数 {day} 不生成文件", !File.Exists(dayLic), dayLic);
        }

        // 旧脚本顺序：第二个位置被当成许可证密钥、天数位置成了中文名称。
        var oldOrderDir = ResetDir(Path.Combine(cliDir, "old-order"));
        var oldOrder = await RunToolAsync(licTool, oldOrderDir,
            new[] { "sign", tempPriv, "OLDLICENSEKEY", "旧名称", "30", "out.lic", "--pass", tempPass }, noEnvPass);
        r.Add("CLI sign 旧顺序(密钥占名称位) 退出码 2", oldOrder.ExitCode == 2, oldOrder.Brief);
        r.Add("CLI sign 旧顺序(密钥占名称位) stderr 报天数非法", oldOrder.Stderr.Contains("天数必须是 1-365000 的整数:", StringComparison.Ordinal), oldOrder.Brief);
        r.Add("CLI sign 旧顺序(密钥占名称位) 不生成 out.lic", !File.Exists(Path.Combine(oldOrderDir, "out.lic")), oldOrderDir);

        // 旧顺序：序列号在输出文件前，第四个位置不是 .lic。
        var wrongOrderDir = ResetDir(Path.Combine(cliDir, "wrong-order"));
        var wrongOrder = await RunToolAsync(licTool, wrongOrderDir,
            new[] { "sign", tempPriv, "旧顺序脚本", "30", "ZX-OLD-0001", "oldorder.lic", "--pass", tempPass }, noEnvPass);
        r.Add("CLI sign 错序(序列号占输出位) 退出码 2", wrongOrder.ExitCode == 2, wrongOrder.Brief);
        r.Add("CLI sign 错序(序列号占输出位) stderr 报输出须 .lic", wrongOrder.Stderr.Contains("输出文件必须以 .lic 结尾", StringComparison.Ordinal), wrongOrder.Brief);
        r.Add("CLI sign 错序(序列号占输出位) 不生成任何文件", Directory.GetFiles(wrongOrderDir).Length == 0, wrongOrderDir);

        // 位置参数个数：少于 4、多于 5 都拒绝。
        var countDir = ResetDir(Path.Combine(cliDir, "arg-count"));
        var tooFew = await RunToolAsync(licTool, countDir,
            new[] { "sign", tempPriv, "CSharp-少参", "30" }, noEnvPass);
        r.Add("CLI sign 位置参数少于4 退出码 2", tooFew.ExitCode == 2, tooFew.Brief);
        r.Add("CLI sign 位置参数少于4 stderr 给用法", tooFew.Stderr.Contains("用法:zxm-lic sign <私钥> <名称> <天数> <输出.lic> [序列号] [--pass <口令>]", StringComparison.Ordinal), tooFew.Brief);
        r.Add("CLI sign 位置参数少于4 不生成文件", Directory.GetFiles(countDir).Length == 0, countDir);
        var tooManyLic = Path.Combine(countDir, "too-many.lic");
        var tooMany = await RunToolAsync(licTool, countDir,
            new[] { "sign", tempPriv, "CSharp-多参", "30", tooManyLic, "ZX-MANY-0001", "EXTRA", "--pass", tempPass }, noEnvPass);
        r.Add("CLI sign 位置参数多于5 退出码 2", tooMany.ExitCode == 2, tooMany.Brief);
        r.Add("CLI sign 位置参数多于5 stderr 给用法", tooMany.Stderr.Contains("用法:zxm-lic sign <私钥> <名称> <天数> <输出.lic> [序列号] [--pass <口令>]", StringComparison.Ordinal), tooMany.Brief);
        r.Add("CLI sign 位置参数多于5 不生成文件", !File.Exists(tooManyLic), tooManyLic);

        // 序列号不能像路径：evil.lic、a/b 都拒绝且不写输出。
        var serialEvilLic = Path.Combine(invalidDir, "serial-evil.lic");
        RemoveIfExists(serialEvilLic);
        var serialEvil = await RunToolAsync(licTool, invalidDir,
            new[] { "sign", tempPriv, "CSharp-非法序列号", "30", serialEvilLic, "evil.lic", "--pass", tempPass }, noEnvPass);
        r.Add("CLI sign 序列号 evil.lic 退出码 2", serialEvil.ExitCode == 2, serialEvil.Brief);
        r.Add("CLI sign 序列号 evil.lic stderr 报路径非法", serialEvil.Stderr.Contains("序列号不能像文件路径:", StringComparison.Ordinal), serialEvil.Brief);
        r.Add("CLI sign 序列号 evil.lic 不生成文件", !File.Exists(serialEvilLic), serialEvilLic);
        var serialSlashLic = Path.Combine(invalidDir, "serial-slash.lic");
        RemoveIfExists(serialSlashLic);
        var serialSlash = await RunToolAsync(licTool, invalidDir,
            new[] { "sign", tempPriv, "CSharp-非法序列号", "30", serialSlashLic, "a/b", "--pass", tempPass }, noEnvPass);
        r.Add("CLI sign 序列号 a/b 退出码 2", serialSlash.ExitCode == 2, serialSlash.Brief);
        r.Add("CLI sign 序列号 a/b stderr 报路径非法", serialSlash.Stderr.Contains("序列号不能像文件路径:", StringComparison.Ordinal), serialSlash.Brief);
        r.Add("CLI sign 序列号 a/b 不生成文件", !File.Exists(serialSlashLic), serialSlashLic);

        // 输出文件必须 .lic 结尾。
        var badOutTxt = Path.Combine(invalidDir, "badout.txt");
        RemoveIfExists(badOutTxt);
        var badOut = await RunToolAsync(licTool, invalidDir,
            new[] { "sign", tempPriv, "CSharp-错后缀", "30", badOutTxt, "--pass", tempPass }, noEnvPass);
        r.Add("CLI sign 输出非 .lic 退出码 2", badOut.ExitCode == 2, badOut.Brief);
        r.Add("CLI sign 输出非 .lic stderr 报后缀", badOut.Stderr.Contains("输出文件必须以 .lic 结尾", StringComparison.Ordinal), badOut.Brief);
        r.Add("CLI sign 输出非 .lic 不生成文件", !File.Exists(badOutTxt), badOutTxt);

        // verify 多一个位置参数、以及 --pass 缺值都必须停在解析层。
        var verifyExtra = await RunToolAsync(licTool, cliDir,
            new[] { "verify", tempPub, explicitLic, "extra" }, noEnvPass);
        r.Add("CLI verify 多第3位置参数 退出码 2", verifyExtra.ExitCode == 2, verifyExtra.Brief);
        r.Add("CLI verify 多第3位置参数 stderr 给用法", verifyExtra.Stderr.Contains("用法:zxm-lic verify <公钥> <official.lic>", StringComparison.Ordinal), verifyExtra.Brief);
        var passMissingLic = Path.Combine(invalidDir, "pass-missing.lic");
        RemoveIfExists(passMissingLic);
        var signPassMissing = await RunToolAsync(licTool, invalidDir,
            new[] { "sign", tempPriv, "CSharp-缺口令值", "30", passMissingLic, "--pass" }, noEnvPass);
        r.Add("CLI sign --pass 缺值退出码 2", signPassMissing.ExitCode == 2, signPassMissing.Brief);
        r.Add("CLI sign --pass 缺值 stderr 报缺口令", signPassMissing.Stderr.Contains("--pass 缺少口令", StringComparison.Ordinal), signPassMissing.Brief);
        r.Add("CLI sign --pass 缺值不生成文件", !File.Exists(passMissingLic), passMissingLic);
        var verifyPassMissing = await RunToolAsync(licTool, cliDir,
            new[] { "verify", tempPub, explicitLic, "--pass" }, noEnvPass);
        r.Add("CLI verify --pass 缺值退出码 2", verifyPassMissing.ExitCode == 2, verifyPassMissing.Brief);
        r.Add("CLI verify --pass 缺值 stderr 报缺口令", verifyPassMissing.Stderr.Contains("--pass 缺少口令", StringComparison.Ordinal), verifyPassMissing.Brief);

        // 合法边界与三种口令摆放：都要求签发 exit 0、证书序列号正确、verify exit 0。
        async Task SignAndVerifyAsync(string label, string licPath, string[] args, IDictionary<string, string?> env, string? expectedSerial)
        {
            RemoveIfExists(licPath);
            var sign = await RunToolAsync(licTool, cliDir, args, env);
            r.Add($"CLI sign {label} 退出码 0", sign.ExitCode == 0, sign.Brief);
            r.Add($"CLI sign {label} 证书已生成", File.Exists(licPath), licPath);
            var text = File.Exists(licPath) ? File.ReadAllText(licPath, Encoding.UTF8) : "";
            var serial = text.Length > 0 && TryParseXml(text) ? Feature(XDocument.Parse(text), "serial") : "";
            var serialOk = expectedSerial is null ? Regex.IsMatch(serial, @"^ZX-\d{14}$") : serial == expectedSerial;
            r.Add($"CLI sign {label} 序列号正确", serialOk, serial);
            var verify = await RunToolAsync(licTool, cliDir, new[] { "verify", tempPub, licPath }, noEnvPass);
            r.Add($"CLI verify {label} 退出码 0", verify.ExitCode == 0, verify.Brief);
            r.Add($"CLI verify {label} [通过]", verify.Stdout.Contains("[通过]", StringComparison.Ordinal), verify.Brief);
        }

        var envAutoLic = Path.Combine(cliDir, "auto-env.lic");
        await SignAndVerifyAsync("env 口令自动序列号", envAutoLic,
            new[] { "sign", tempPriv, "CSharp-环境自动序列号", "30", envAutoLic },
            new Dictionary<string, string?> { ["ZXM_LIC_PASS"] = tempPass, ["ZXM_KEY"] = null }, null);
        var explicitEndLic = Path.Combine(cliDir, "explicit-end.lic");
        await SignAndVerifyAsync("显式序列号 --pass 在后", explicitEndLic,
            new[] { "sign", tempPriv, "CSharp-显式序列号", "30", explicitEndLic, "ZX-END-0001", "--pass", tempPass },
            noEnvPass, "ZX-END-0001");
        var middleLic = Path.Combine(cliDir, "pass-middle.lic");
        await SignAndVerifyAsync("--pass 在中间", middleLic,
            new[] { "sign", tempPriv, "CSharp-中置口令", "--pass", tempPass, "30", middleLic, "ZX-MID-0001" },
            noEnvPass, "ZX-MID-0001");
        var minLic = Path.Combine(cliDir, "days-min-1.lic");
        await SignAndVerifyAsync("天数下界 1", minLic,
            new[] { "sign", tempPriv, "CSharp-最小天数", "1", minLic, "ZX-MIN-0001", "--pass", tempPass },
            noEnvPass, "ZX-MIN-0001");
        var maxLic = Path.Combine(cliDir, "days-max-365000.lic");
        await SignAndVerifyAsync("天数上界 365000", maxLic,
            new[] { "sign", tempPriv, "CSharp-最大天数", "365000", maxLic, "ZX-MAX-0001", "--pass", tempPass },
            noEnvPass, "ZX-MAX-0001");

        // 篡改 Name 一位：CLI verify 退出码 3 且报 bad-signature。
        var tamperedText = TamperName(explicitText);
        r.Add("篡改 Name 后 XML 仍可解析且内容有变", tamperedText != explicitText && TryParseXml(tamperedText), "");
        var tamperedCliLic = Path.Combine(cliDir, "tampered.lic");
        WriteLic(tamperedCliLic, tamperedText);
        var cliVerifyTampered = await RunToolAsync(licTool, cliDir, new[] { "verify", pub, tamperedCliLic });
        r.Add("CLI verify 篡改证退出码 3", cliVerifyTampered.ExitCode == 3, cliVerifyTampered.Brief);
        r.Add("CLI verify 篡改证报 bad-signature", cliVerifyTampered.Stdout.Contains("[不通过] bad-signature:", StringComparison.Ordinal), cliVerifyTampered.Brief);

        // ================= A3 / B 真 ZXMOS 进程 =================
        var dir = Svc.PrepareBin(debugOs, Path.Combine(root, "zxmos"));
        var exe = Path.Combine(dir, "ZincXManagerOServer.exe");
        // PrepareBin 整目录复制，官方仓 bin 可能带证与旧 key；临时副本里清掉，确保只放本轮要测的文件。
        RemoveIfExists(Path.Combine(dir, "official.lic"));
        RemoveIfExists(Path.Combine(dir, "official.key"));
        r.Add("真 ZXMOS 临时目录初始没有 official.key", !File.Exists(Path.Combine(dir, "official.key")), dir);

        // A3 新证真启动：只用 CLI 真进程签出的新证，目录里没有 official.key。
        WriteLic(Path.Combine(dir, "official.lic"), explicitText.Length > 0 ? explicitText : newText);
        r.Add("真 ZXMOS 启动前目录只有 official.lic（无 official.key）", !File.Exists(Path.Combine(dir, "official.key")) && File.Exists(Path.Combine(dir, "official.lic")), "");
        await RunValidProcessAsync(r, exe, dir, PortMain, "新证真启动", checkHandshake: true);

        // A3 旧格式真启动：带 keyhash 的旧证仍通过。
        RemoveIfExists(Path.Combine(dir, "official.key"));
        WriteLic(Path.Combine(dir, "official.lic"), oldText);
        await RunValidProcessAsync(r, exe, dir, PortOldFormat, "旧格式证真启动", checkHandshake: false);

        // B 旧产物路径干扰：乱写 official.key + ZXM_KEY 指向不存在文件，有效新证仍通过。
        WriteLic(Path.Combine(dir, "official.lic"), explicitText.Length > 0 ? explicitText : newText);
        File.WriteAllText(Path.Combine(dir, "official.key"), "这不是授权码\n" + Guid.NewGuid().ToString("N"), new UTF8Encoding(false));
        var fakeKeyPath = Path.Combine(root, "no-such-" + Guid.NewGuid().ToString("N") + ".key");
        Environment.SetEnvironmentVariable("ZXM_KEY", fakeKeyPath, EnvironmentVariableTarget.Process);
        r.Add("干扰场景 official.key 存在且内容乱写", File.Exists(Path.Combine(dir, "official.key")), "official.key");
        r.Add("干扰场景 ZXM_KEY 指向不存在文件", !File.Exists(fakeKeyPath), fakeKeyPath);
        try
        {
            await RunValidProcessAsync(r, exe, dir, PortInterfere, "干扰 official.key/ZXM_KEY 真启动", checkHandshake: false);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZXM_KEY", oldKeyEnv, EnvironmentVariableTarget.Process);
        }
        RemoveIfExists(Path.Combine(dir, "official.key"));

        // B 缺 lic：退出码 2，日志 no-file + official.lic + 下一步提示。
        RemoveIfExists(Path.Combine(dir, "official.lic"));
        var noFile = await RunVetoAsync(exe, dir, PortNoFile);
        r.Add("缺 lic 真启动退出码 2", noFile.Exited && noFile.ExitCode == 2, noFile.Brief);
        r.Add("缺 lic 日志含未通过(no-file)", noFile.Output.Contains("未通过(no-file)", StringComparison.Ordinal), noFile.Brief);
        r.Add("缺 lic 日志含 official.lic", noFile.Output.Contains("official.lic", StringComparison.Ordinal), noFile.Brief);
        r.Add("缺 lic 日志告诉把证放到 exe 同目录", noFile.Output.Contains("把官方签发的 official.lic 放到 exe 同目录", StringComparison.Ordinal), noFile.Brief);

        // B 过期：测试进程内用同一把官方私钥按 Standard.Licensing 签一张过期证。
        var expiredText = MakeSignedLicense(privateKey, pass, "CSharp-过期测试", DateTime.Now.AddDays(-2),
            new Dictionary<string, string>
            {
                ["product"] = "ZXMOS",
                ["serial"] = "ZX-EXP-0001",
                ["issued"] = DateTime.Now.AddDays(-60).ToString("yyyy-MM-dd"),
                ["name"] = "CSharp-过期测试",
            });
        var expiredVerdict = OfficialLicense.Verify(expiredText, OfficialKey.Create());
        r.Add("过期测试证进程内判 expired", expiredVerdict.Code == "expired", expiredVerdict.Code + " " + expiredVerdict.Detail);
        WriteLic(Path.Combine(dir, "official.lic"), expiredText);
        var expired = await RunVetoAsync(exe, dir, PortExpired);
        r.Add("过期证真启动退出码 2", expired.Exited && expired.ExitCode == 2, expired.Brief);
        r.Add("过期证日志含未通过(expired)", expired.Output.Contains("未通过(expired)", StringComparison.Ordinal), expired.Brief);

        // B 篡改 Name：退出码 2，日志 bad-signature。
        WriteLic(Path.Combine(dir, "official.lic"), tamperedText);
        var tampered = await RunVetoAsync(exe, dir, PortTampered);
        r.Add("篡改证真启动退出码 2", tampered.Exited && tampered.ExitCode == 2, tampered.Brief);
        r.Add("篡改证日志含未通过(bad-signature)", tampered.Output.Contains("未通过(bad-signature)", StringComparison.Ordinal), tampered.Brief);

        // B 坏格式：内容不是许可证。
        File.WriteAllText(Path.Combine(dir, "official.lic"), "这不是许可证", new UTF8Encoding(false));
        var badFormat = await RunVetoAsync(exe, dir, PortBadFormat);
        r.Add("坏格式真启动退出码 2", badFormat.Exited && badFormat.ExitCode == 2, badFormat.Brief);
        r.Add("坏格式日志含未通过(bad-format)", badFormat.Output.Contains("未通过(bad-format)", StringComparison.Ordinal), badFormat.Brief);

        // B 缺 product：签名有效，但 ProductFeatures 没有 product。
        var noProductText = MakeSignedLicense(privateKey, pass, "CSharp-缺字段", DateTime.Now.AddDays(30),
            new Dictionary<string, string>
            {
                ["serial"] = "ZX-NOP-0001",
                ["issued"] = DateTime.Now.ToString("yyyy-MM-dd"),
                ["name"] = "CSharp-缺字段",
            });
        var noProductVerdict = OfficialLicense.Verify(noProductText, OfficialKey.Create());
        r.Add("缺 product 进程内逐字文案", noProductVerdict.Code == "bad-format" && noProductVerdict.Detail == "许可证缺字段(product 必须有)", noProductVerdict.Detail);
        WriteLic(Path.Combine(dir, "official.lic"), noProductText);
        var noProduct = await RunVetoAsync(exe, dir, PortNoProduct);
        r.Add("缺 product 真启动退出码 2", noProduct.Exited && noProduct.ExitCode == 2, noProduct.Brief);
        r.Add("缺 product 日志含未通过(bad-format)", noProduct.Output.Contains("未通过(bad-format)", StringComparison.Ordinal), noProduct.Brief);
        r.Add("缺 product 日志逐字含许可证缺字段(product 必须有)", noProduct.Output.Contains("许可证缺字段(product 必须有)", StringComparison.Ordinal), noProduct.Brief);

        // B product 非 ZXMOS：签名有效，但 product=ZXMC。
        var wrongProductText = MakeSignedLicense(privateKey, pass, "CSharp-错产品", DateTime.Now.AddDays(30),
            new Dictionary<string, string>
            {
                ["product"] = "ZXMC",
                ["serial"] = "ZX-WRG-0001",
                ["issued"] = DateTime.Now.ToString("yyyy-MM-dd"),
                ["name"] = "CSharp-错产品",
            });
        var wrongVerdict = OfficialLicense.Verify(wrongProductText, OfficialKey.Create());
        r.Add("错 product 进程内文案是给 ZXMC 的不是 ZXMOS", wrongVerdict.Code == "bad-format" && wrongVerdict.Detail == "许可证是给 ZXMC 的,不是 ZXMOS", wrongVerdict.Detail);
        WriteLic(Path.Combine(dir, "official.lic"), wrongProductText);
        var wrongProduct = await RunVetoAsync(exe, dir, PortWrongProduct);
        r.Add("错 product 真启动退出码 2", wrongProduct.Exited && wrongProduct.ExitCode == 2, wrongProduct.Brief);
        r.Add("错 product 日志含未通过(bad-format)", wrongProduct.Output.Contains("未通过(bad-format)", StringComparison.Ordinal), wrongProduct.Brief);
        r.Add("错 product 日志逐字含许可证是给 ZXMC 的,不是 ZXMOS", wrongProduct.Output.Contains("许可证是给 ZXMC 的,不是 ZXMOS", StringComparison.Ordinal), wrongProduct.Brief);

        // 静态检查：OfficialVerdict 不再有 KeyHash；Verify 源码不再读 official.key/ZXM_KEY/key-missing。
        var verdictType = typeof(OfficialVerdict);
        var removedProps = new[] { "KeyHash", "KeyFileName", "FKey", "HashKey" };
        var present = removedProps.Where(p => verdictType.GetProperty(p) is not null).ToArray();
        r.Add("OfficialVerdict 无 KeyHash 等旧属性", present.Length == 0, string.Join(",", present));
        var verifyMethods = typeof(OfficialLicense).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(m => m.Name is "Verify" or "VerifyPeer").ToArray();
        r.Add("OfficialLicense.Verify 只剩单方法且无 VerifyPeer", verifyMethods.Count(m => m.Name == "Verify") == 1 && verifyMethods.Count(m => m.Name == "VerifyPeer") == 0
            && verifyMethods.Single(m => m.Name == "Verify").GetParameters().Length == 2,
            string.Join(",", verifyMethods.Select(m => m.Name + "/" + m.GetParameters().Length)));
    }

    private static async Task RunValidProcessAsync(SuiteResult r, string exe, string dir, int port, string label, bool checkHandshake)
    {
        var ini = new Dictionary<string, string> { ["port"] = port.ToString(), ["name"] = OsName };
        var svc = Svc.Start(exe, dir, ini);
        try
        {
            var up = svc.WaitPort(port);
            r.Add(label + $"监听 {port}", up, up ? "" : Svc.LastLines(svc, 10));
            if (!up)
            {
                return;
            }
            svc.WaitPort(port, 3);
            await Task.Delay(1200);
            var output = svc.Out;
            r.Add(label + "日志含 [官方验证] 通过", output.Contains("[官方验证] 通过", StringComparison.Ordinal), Svc.LastLines(svc, 6));
            r.Add(label + "日志含名称 " + OsName, output.Contains(OsName, StringComparison.Ordinal), "");
            r.Add(label + "日志含序列号 " + Serial, output.Contains(Serial, StringComparison.Ordinal), "");
            r.Add(label + "未出现未通过", !output.Contains("未通过", StringComparison.Ordinal), "");
            r.Add(label + "未走 ZXM_ALLOW_UNOFFICIAL 放行口", !output.Contains("ZXM_ALLOW_UNOFFICIAL", StringComparison.Ordinal), "");

            if (checkHandshake)
            {
                // 客户端向 ZXMOS 要证明，并用内置公钥验签；证明里的许可证也应是本轮无 keyhash 新证。
                using var probe = await Probe.ConnectAsync("127.0.0.1", port, "OOS");
                var reg = await probe.RegisterAsync("osplayer", "pw123456", "MACH-OS");
                var login = await probe.LoginAsync("osplayer", "pw123456", "MACH-OS", "Player", "zxmos");
                r.Add("ZXMOS 上注册并登录", reg && login, probe.LastAck ?? "");
                var nonce = OfficialHandshake.NewNonce();
                await probe.SendAsync(6, Protocol.OfficialChallenge, Encoding.UTF8.GetBytes(nonce));
                var proof = await probe.WaitAsync(Protocol.OfficialProof, 8000);
                r.Add("收到官方证明(5021)", proof is not null, proof ?? "没收到");
                if (proof is not null)
                {
                    var verdict = OfficialHandshake.Verify(proof, nonce);
                    r.Add("证明验签通过", verdict.Ok, verdict.Code + " " + verdict.Detail);
                    r.Add("证明里的名称正确", verdict.Name == OsName, verdict.Name);
                    r.Add("证明里的序列号正确", verdict.Serial == Serial, verdict.Serial);
                    r.Add("证明携带的是无 keyhash 新证", !verdict.LicenseText.Contains("keyhash", StringComparison.OrdinalIgnoreCase), Length(verdict.LicenseText));
                }
            }
        }
        finally
        {
            svc.Dispose();
        }
    }

    private static async Task<(bool Exited, int ExitCode, string Output, string Brief)> RunVetoAsync(string exe, string dir, int port)
    {
        var ini = new Dictionary<string, string> { ["port"] = port.ToString(), ["name"] = OsName };
        var svc = Svc.Start(exe, dir, ini);
        try
        {
            var exited = svc.Proc.WaitForExit(15000);
            if (!exited)
            {
                try { svc.Proc.Kill(true); } catch { }
            }
            await Task.Delay(250);
            var output = svc.Out;
            var code = exited ? svc.Proc.ExitCode : -1;
            var brief = $"exit={(exited ? code.ToString() : "TIMEOUT")} output={Cut(output, 360)}";
            return (exited, code, output, brief);
        }
        finally
        {
            svc.Dispose();
        }
    }

    private static async Task<CliResult> RunToolAsync(string exe, string workDir, IEnumerable<string> args, IDictionary<string, string?>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // LicTool 控制台输出走系统代码页(本机 936)，按 GBK 收，否则中文全成乱码。
            StandardOutputEncoding = Svc.Gbk,
            StandardErrorEncoding = Svc.Gbk,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        if (env is not null)
        {
            foreach (var kv in env)
            {
                if (kv.Value is null) { psi.Environment.Remove(kv.Key); } else { psi.Environment[kv.Key] = kv.Value; }
            }
        }

        var sw = Stopwatch.StartNew();
        using var ps = Process.Start(psi) ?? throw new InvalidOperationException("LicTool 没起来");
        var stdoutTask = ps.StandardOutput.ReadToEndAsync();
        var stderrTask = ps.StandardError.ReadToEndAsync();
        var timedOut = false;
        using (var cts = new CancellationTokenSource(20000))
        {
            try
            {
                await ps.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { ps.Kill(true); } catch { }
            }
        }
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        sw.Stop();
        return new CliResult(timedOut ? -1 : ps.ExitCode, stdout, stderr, sw.ElapsedMilliseconds, timedOut);
    }

    private static string MakeSignedLicense(string privateKey, string passphrase, string name, DateTime expires, Dictionary<string, string> features)
        => License.New()
            .WithUniqueIdentifier(Guid.NewGuid())
            .As(LicenseType.Standard)
            .ExpiresAt(expires)
            .WithProductFeatures(features)
            .CreateAndSignWithPrivateKey(privateKey, passphrase)
            .ToString();

    private static string TamperName(string xml)
    {
        const string from = ">CSharp-官方服<";
        const string to = ">CSharp-官方福<";
        if (!xml.Contains(from, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("许可证里找不到要篡改的名称");
        }
        return xml.Replace(from, to, StringComparison.Ordinal);
    }

    private static bool TryParseXml(string text)
    {
        try { XDocument.Parse(text); return true; } catch { return false; }
    }

    private static string Feature(XDocument doc, string name)
        => doc.Descendants("Feature").FirstOrDefault(e => string.Equals((string?)e.Attribute("name"), name, StringComparison.Ordinal))?.Value.Trim() ?? "";

    private static void WriteLic(string path, string text)
        => File.WriteAllText(path, text, new UTF8Encoding(false));

    private static void RemoveIfExists(string path)
    {
        if (File.Exists(path)) { File.Delete(path); }
    }

    private static string Length(string s) => "len=" + s.Length;

    private static string ResetDir(string dir)
    {
        if (Directory.Exists(dir)) { Directory.Delete(dir, true); }
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Cut(string s, int max = 280)
    {
        var t = s.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal).Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }
}
