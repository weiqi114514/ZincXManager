using System; // Exception、Guid、StringComparison
using System.Collections.Generic; // List
using System.IO; // Path、Directory、File
using System.Text; // Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginGate、PluginManifest、VersionRange、PluginErrors

namespace ZincXManagerTests;

/// <summary>
/// 套件 33:插件门禁。八道门各一条失败例 + 一条全通过例，外加版本范围三条口径。
/// 包用临时目录构造，第 6 道门用视图直接喂越界数据，证明门禁自己也能拦。
/// </summary>
public static class PluginGateSuite
{
    private const string ValidId = "demo_plugin";

    /// <summary>跑一遍，结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "33 插件门禁(八道门 + 版本范围)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            GateOneBrokenPackage(r, root);
            GateTwoBadName(r, root);
            GateThreeBadId(r, root);
            GateThreeReservedId(r, root);
            GateFourZxmMismatch(r, root);
            GateFiveUnknownLoader(r, root);
            GateSixOversized(r);
            GateSevenMissingFile(r, root);
            GateSevenPrecompiledDll(r, root);
            GateSevenLinksAndLimits(r, root);
            OversizedDirectoryIsNotRead(r, root);
            GateEightDeclWithoutApi(r, root);
            MultipleFaults(r, root);
            AllGatesPass(r, root);
            VersionRangeCases(r);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception)
            {
                // 临时目录删不掉不影响用例结论
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>门 1：目录里没有 plugin.json → E101。</summary>
    private static void GateOneBrokenPackage(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "broken");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "readme.txt"), "没有清单", Encoding.UTF8);

        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 1 无清单拒收", !result.Passed && result.ErrorCode == PluginErrors.PackageBroken, result.ErrorCode + " " + result.Detail);
        r.AddTrue("门 1 说明提到 plugin.json", result.Detail.Contains("plugin.json", StringComparison.Ordinal), result.Detail);
    }

    /// <summary>门 2：name 超过 40 字 → E102；顺带验证自依赖 E113 与重复声明 E114。</summary>
    private static void GateTwoBadName(SuiteResult r, string root)
    {
        string longName = new string('长', 41); // 41 字，越界 1 字
        string dir = BuildPackage(root, "bad-name", longName, ValidId, "zxm 写法没错", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 2 name 超 40 字拒收", !result.Passed && result.ErrorCode == PluginErrors.ManifestInvalid, result.ErrorCode + " " + result.Detail);
        r.AddTrue("门 2 说明带当前字数", result.Detail.Contains("41", StringComparison.Ordinal), result.Detail);

        // 自依赖 / 重复声明属图阶段（E113 / E114），门 2 不判：断言门放行、图给码
        string self = BuildPackage(root, "self-dep", "自依赖", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"),
            ",\"requires\":[{\"id\":\"" + ValidId + "\"}]");
        PluginGateResult selfResult = PluginGate.Check(self, null);
        r.AddTrue("门 2 不判自依赖（放行）", selfResult.Passed, selfResult.ErrorCode + " " + selfResult.Detail);
        DependencyGraphResult selfGraph = DependencyGraph.Build(new[] { selfResult.Manifest! });
        GraphReject? selfReject = selfGraph.RejectOf(ValidId);
        r.AddTrue("图阶段自依赖给 E113", selfReject is not null && selfReject.ErrorCode == PluginErrors.DependencySelf,
            (selfReject?.ErrorCode ?? "(无)") + " " + (selfReject?.Reason ?? "(无)"));

        string duplicated = BuildPackage(root, "dup-dep", "重复依赖", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"),
            ",\"requires\":[{\"id\":\"qqbot\"},{\"id\":\"qqbot\"}]");
        PluginGateResult dupResult = PluginGate.Check(duplicated, null);
        r.AddTrue("门 2 不判重复声明（放行）", dupResult.Passed, dupResult.ErrorCode + " " + dupResult.Detail);
        DependencyGraphResult dupGraph = DependencyGraph.Build(new[] { dupResult.Manifest! });
        GraphReject? dupReject = dupGraph.RejectOf(ValidId);
        r.AddTrue("图阶段重复声明给 E114", dupReject is not null && dupReject.ErrorCode == PluginErrors.DependencyDuplicate,
            (dupReject?.ErrorCode ?? "(无)") + " " + (dupReject?.Reason ?? "(无)"));

        // 门 2 的失败例改为字段类型错：id 写成数字
        string dir2 = Path.Combine(root, "bad-type");
        Directory.CreateDirectory(dir2);
        File.WriteAllText(Path.Combine(dir2, "plugin.json"),
            "{\"name\":\"类型错\",\"id\":123,\"description\":\"示例\",\"zxm\":\">=0.5.0\",\"loader\":[1],\"files\":[{\"path\":\"Hello.cs\"}]}", Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir2, "Hello.cs"), "// hi", Encoding.UTF8);
        PluginGateResult typeResult = PluginGate.Check(dir2, null);
        r.AddTrue("门 2 字段类型错拒收", !typeResult.Passed && typeResult.ErrorCode == PluginErrors.ManifestInvalid, typeResult.ErrorCode + " " + typeResult.Detail);
    }

    /// <summary>门 3：id 含大写 → E103。</summary>
    private static void GateThreeBadId(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "bad-id", "坏 id", "Demo_Plugin", "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 3 id 大写拒收", !result.Passed && result.ErrorCode == PluginErrors.IdInvalid, result.ErrorCode + " " + result.Detail);
    }

    /// <summary>门 3：id 与已占用列表撞车 → E103。</summary>
    private static void GateThreeReservedId(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "reserved-id", "占用 id", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        PluginGateResult result = PluginGate.Check(dir, new[] { "core", ValidId });
        r.AddTrue("门 3 占用的 id 拒收", !result.Passed && result.ErrorCode == PluginErrors.IdInvalid, result.ErrorCode + " " + result.Detail);
        r.AddTrue("门 3 说明写出占用的 id", result.Detail.Contains(ValidId, StringComparison.Ordinal), result.Detail);
    }

    /// <summary>门 4：zxm 下限高于宿主 → E104。</summary>
    private static void GateFourZxmMismatch(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "bad-zxm", "版本不够", ValidId, "示例", ">=9.0.0", "[1]", Files("Hello.cs"), string.Empty);
        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 4 zxm 不包含宿主拒收", !result.Passed && result.ErrorCode == PluginErrors.VersionMismatch, result.ErrorCode + " " + result.Detail);
        r.AddTrue("门 4 说明带宿主版本", result.Detail.Contains(PluginManifest.HostVersion, StringComparison.Ordinal), result.Detail);

        string weird = BuildPackage(root, "weird-zxm", "怪写法", ValidId, "示例", "^0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        PluginGateResult weirdResult = PluginGate.Check(weird, null);
        r.AddTrue("门 4 不认识的 zxm 写法拒收", !weirdResult.Passed && weirdResult.ErrorCode == PluginErrors.VersionMismatch, weirdResult.ErrorCode + " " + weirdResult.Detail);
    }

    /// <summary>门 5：loader 没有宿主认识的取值 → E104。</summary>
    private static void GateFiveUnknownLoader(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "bad-loader", "加载器不认识", ValidId, "示例", ">=0.5.0", "[2]", Files("Hello.cs"), string.Empty);
        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 5 loader 不认识的取值拒收", !result.Passed && result.ErrorCode == PluginErrors.VersionMismatch, result.ErrorCode + " " + result.Detail);
    }

    /// <summary>门 6：直接构造越界视图（65 条目 / 单条 300 KB / ../evil.cs），不依赖 PluginSource 前置。</summary>
    private static void GateSixOversized(SuiteResult r)
    {
        var many = new List<PluginPackageFile>(); // 65 个条目，超 64
        for (int i = 0; i < 65; i++) many.Add(new PluginPackageFile("f" + i.ToString("D2") + ".cs", 16));
        PluginGateResult manyResult = PluginGate.Evaluate(View(many), null);
        r.AddTrue("门 6 65 条目拒收", !manyResult.Passed && manyResult.ErrorCode == PluginErrors.PackageUnsafe, manyResult.ErrorCode + " " + manyResult.Detail);
        r.AddTrue("门 6 条目说明含 64", manyResult.Detail.Contains("64", StringComparison.Ordinal), manyResult.Detail);

        var big = new List<PluginPackageFile> { new("Hello.cs", PluginSource.MaxFileBytes + 1) };
        PluginGateResult bigResult = PluginGate.Evaluate(View(big), null);
        r.AddTrue("门 6 单文件超 256 KB 拒收", !bigResult.Passed && bigResult.ErrorCode == PluginErrors.PackageUnsafe, bigResult.ErrorCode + " " + bigResult.Detail);

        var traversal = new List<PluginPackageFile> { new("../evil.cs", 16) };
        PluginGateResult traversalResult = PluginGate.Evaluate(View(traversal), null);
        r.AddTrue("门 6 ../ 路径拒收", !traversalResult.Passed && traversalResult.ErrorCode == PluginErrors.PackageUnsafe, traversalResult.ErrorCode + " " + traversalResult.Detail);

        var heavy = new List<PluginPackageFile>(); // 9 × 250 KB ≈ 2.25 MB，超总量
        for (int i = 0; i < 9; i++) heavy.Add(new PluginPackageFile("h" + i + ".cs", 250 * 1024));
        PluginGateResult heavyResult = PluginGate.Evaluate(View(heavy), null);
        r.AddTrue("门 6 总量超 2 MB 拒收", !heavyResult.Passed && heavyResult.ErrorCode == PluginErrors.PackageUnsafe, heavyResult.ErrorCode + " " + heavyResult.Detail);
    }

    /// <summary>门 7：files 列了包里没有的路径 → E102。</summary>
    private static void GateSevenMissingFile(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "missing-file", "缺文件", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs", "Ghost.cs"), string.Empty, skip: "Ghost.cs");
        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 7 缺文件拒收", !result.Passed && result.ErrorCode == PluginErrors.ManifestInvalid, result.ErrorCode + " " + result.Detail);
        r.AddTrue("门 7 说明写出缺的路径", result.Detail.Contains("Ghost.cs", StringComparison.Ordinal), result.Detail);
    }

    /// <summary>门 8：声明了 decl 但 api=0 → E122。</summary>
    private static void GateEightDeclWithoutApi(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "decl-no-api", "契约无 api", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs", "Api.cs"),
            ",\"provides\":{\"decl\":[\"Api.cs\"]}");
        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 8 有 decl 无 api 拒收", !result.Passed && result.ErrorCode == PluginErrors.DeclApiMismatch, result.ErrorCode + " " + result.Detail);
    }

    /// <summary>多门同时坏：断言最先那道门说话，而不是打开阶段一律 E105。</summary>
    private static void MultipleFaults(SuiteResult r, string root)
    {
        string many = ManyFiles(66); // 66 个源码条目，第 6 道门必然越界

        string badId = BuildPackage(root, "multi-bad-id", "多条坏", "Demo_Plugin", "示例", ">=0.5.0", "[1]", many, string.Empty);
        PluginGateResult idResult = PluginGate.Check(badId, null);
        r.AddTrue("多门坏：id 非法 + 66 条目 → E103", !idResult.Passed && idResult.ErrorCode == PluginErrors.IdInvalid, idResult.ErrorCode + " " + idResult.Detail);

        string badZxm = BuildPackage(root, "multi-bad-zxm", "多条坏", ValidId, "示例", "^1.0.0", "[1]", many, string.Empty);
        PluginGateResult zxmResult = PluginGate.Check(badZxm, null);
        r.AddTrue("多门坏：zxm 写法坏 + 66 条目 → E104", !zxmResult.Passed && zxmResult.ErrorCode == PluginErrors.VersionMismatch, zxmResult.ErrorCode + " " + zxmResult.Detail);

        string badName = BuildPackage(root, "multi-bad-name", new string('长', 41), ValidId, "示例", ">=0.5.0", "[1]", many, string.Empty);
        PluginGateResult nameResult = PluginGate.Check(badName, null);
        r.AddTrue("多门坏：name 41 字 + 66 条目 → E102", !nameResult.Passed && nameResult.ErrorCode == PluginErrors.ManifestInvalid, nameResult.ErrorCode + " " + nameResult.Detail);

        string dir = Path.Combine(root, "multi-bad-json"); // 坏 JSON 只能手搭：BuildPackage 永远写合法清单
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{\"name\":\"坏\",", Encoding.UTF8);
        for (int i = 0; i < 66; i++) File.WriteAllText(Path.Combine(dir, "J" + i + ".cs"), "// j", Encoding.UTF8);
        PluginGateResult jsonResult = PluginGate.Check(dir, null);
        r.AddTrue("多门坏：坏 JSON + 66 条目 → E102 不是 E105", !jsonResult.Passed && jsonResult.ErrorCode == PluginErrors.ManifestInvalid, jsonResult.ErrorCode + " " + jsonResult.Detail);
    }

    /// <summary>生成 count 条一级目录源码路径的 files 字面量。</summary>
    private static string ManyFiles(int count)
    {
        var paths = new string[count]; // F0.cs … F<count-1>.cs
        for (int i = 0; i < count; i++) paths[i] = "F" + i + ".cs";
        return Files(paths);
    }

    /// <summary>P2-3：300 MB 的超限文件只量不读，分配量必须远小于文件大小。</summary>
    private static void OversizedDirectoryIsNotRead(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "huge", "巨型文件", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        string huge = Path.Combine(dir, "Huge.cs");
        using (FileStream stream = File.Create(huge)) stream.SetLength(300L * 1024 * 1024); // 稀疏文件，不必真写 300 MB

        long before = GC.GetTotalAllocatedBytes(precise: true);
        PluginSource? source = PluginSource.OpenDirectory(dir, out string code, out string detail, deferLimits: true);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        r.AddTrue("300 MB 目录：延迟模式仍打开成功", source is not null, code + " " + detail);
        r.AddTrue("300 MB 目录：记 1 条容量违规", source is not null && source.LimitViolations.Count == 1, source is null ? "(null)" : string.Join(" | ", source.LimitViolations));
        r.AddTrue("300 MB 目录：分配量远小于 300 MB", allocated < 60L * 1024 * 1024, "分配 " + (allocated / 1024 / 1024) + " MB");
        r.Note("[实测] 300 MB 目录 OpenDirectory(deferLimits) 分配 " + (allocated / 1024 / 1024) + " MB，体积违规 "
            + (source?.LimitViolations.Count ?? 0) + " 条");

        PluginSource? strict = PluginSource.OpenDirectory(dir, out string strictCode, out _);
        r.AddTrue("300 MB 目录：默认模式拒收", strict is null && strictCode == PluginErrors.PackageUnsafe, strictCode);
    }

    /// <summary>门 7：files 列了 .dll 且包里真有时，说明是预编译产物，不谎报「不在包里」。</summary>
    private static void GateSevenPrecompiledDll(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "prebuilt", "预编译", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        File.WriteAllText(Path.Combine(dir, "Legacy.dll"), "MZ", Encoding.UTF8);
        File.WriteAllText(Path.Combine(dir, "plugin.json"),
            Json("预编译", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs", "Legacy.dll"), string.Empty), Encoding.UTF8);

        PluginGateResult result = PluginGate.Check(dir, null);
        r.AddTrue("门 7 dll 拒收", !result.Passed && result.ErrorCode == PluginErrors.ManifestInvalid, result.ErrorCode + " " + result.Detail);
        r.AddTrue("门 7 dll 文案是预编译产物", result.Detail.Contains("预编译产物", StringComparison.Ordinal), result.Detail);
    }

    /// <summary>
    /// 门 7 的四类「没收录进内容」：链接文件 / 链接目录下 / 超限被丢弃的源码 / 预编译产物。
    /// 每种都断言 Present 与 Seen 的组合，再断言门 7 的文案不会谎报「不在包里」。
    /// </summary>
    private static void GateSevenLinksAndLimits(SuiteResult r, string root)
    {
        // ① 文件符号链接：名字出现过（Seen），内容不收录（Present）
        string linkDir = BuildPackage(root, "link-file", "链接文件", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        string target = Path.Combine(linkDir, "Hello.cs");
        string link = Path.Combine(linkDir, "Link.cs");
        File.CreateSymbolicLink(link, target);
        File.WriteAllText(Path.Combine(linkDir, "plugin.json"),
            Json("链接文件", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs", "Link.cs"), string.Empty), Encoding.UTF8);

        PluginSource? linkSource = PluginSource.OpenDirectory(linkDir, out string linkCode, out string linkDetail, deferLimits: true);
        r.AddTrue("链接文件：Seen 为真", linkSource is not null && linkSource.Seen("Link.cs"), linkCode + " " + linkDetail);
        r.AddTrue("链接文件：Present 为假", linkSource is not null && !linkSource.Present("Link.cs"), linkCode + " " + linkDetail);

        PluginGateResult linkResult = PluginGate.Check(linkDir, null);
        r.AddTrue("门 7 链接文件拒收", !linkResult.Passed && linkResult.ErrorCode == PluginErrors.ManifestInvalid,
            linkResult.ErrorCode + " " + linkResult.Detail);
        r.AddTrue("门 7 链接文件文案是符号链接", linkResult.Detail.Contains("符号链接", StringComparison.Ordinal), linkResult.Detail);

        // ② 目录联接：整枝跳过，走「位于符号链接目录下」这条
        string junctionDir = BuildPackage(root, "junction-dir", "链接目录", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        string realDir = Path.Combine(junctionDir, "real");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(Path.Combine(realDir, "Deep.cs"), "// deep", Encoding.UTF8);
        Directory.CreateSymbolicLink(Path.Combine(junctionDir, "linked"), realDir);
        File.WriteAllText(Path.Combine(junctionDir, "plugin.json"),
            Json("链接目录", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs", "linked/Deep.cs"), string.Empty), Encoding.UTF8);

        PluginSource? junctionSource = PluginSource.OpenDirectory(junctionDir, out string junctionCode, out string junctionDetail, deferLimits: true);
        r.AddTrue("链接目录：记下被跳过的目录", junctionSource is not null && junctionSource.BlockedDirectories.Count == 1,
            junctionSource is null ? junctionCode : string.Join(" | ", junctionSource.BlockedDirectories));
        r.AddTrue("链接目录：Present 为假", junctionSource is not null && !junctionSource.Present("linked/Deep.cs"), junctionCode + " " + junctionDetail);

        PluginGateResult junctionResult = PluginGate.Check(junctionDir, null);
        r.AddTrue("门 7 链接目录拒收", !junctionResult.Passed && junctionResult.ErrorCode == PluginErrors.ManifestInvalid,
            junctionResult.ErrorCode + " " + junctionResult.Detail);
        r.AddTrue("门 7 链接目录文案不谎报不在包里",
            junctionResult.Detail.Contains("符号链接目录", StringComparison.Ordinal)
            && !junctionResult.Detail.Contains("不在包里", StringComparison.Ordinal), junctionResult.Detail);

        // ③ 超限被丢弃的源码：Seen 真、Present 假，门 6 先按容量说话
        string bigDir = BuildPackage(root, "oversized-src", "超限源码", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs", "Big.cs"), string.Empty);
        using (FileStream stream = File.Create(Path.Combine(bigDir, "Big.cs"))) stream.SetLength(300L * 1024 * 1024);

        PluginSource? bigSource = PluginSource.OpenDirectory(bigDir, out string bigCode, out string bigDetail, deferLimits: true);
        r.AddTrue("超限源码：Seen 为真", bigSource is not null && bigSource.Seen("Big.cs"), bigCode + " " + bigDetail);
        r.AddTrue("超限源码：Present 为假", bigSource is not null && !bigSource.Present("Big.cs"), bigCode + " " + bigDetail);

        PluginGateResult bigResult = PluginGate.Check(bigDir, null);
        r.AddTrue("超限源码：门 6 给 E105", !bigResult.Passed && bigResult.ErrorCode == PluginErrors.PackageUnsafe,
            bigResult.ErrorCode + " " + bigResult.Detail);

        // ④ 预编译产物：Seen 真、Present 假，门 7 说预编译产物
        string dllDir = BuildPackage(root, "prebuilt-seen", "预编译存在性", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty);
        File.WriteAllText(Path.Combine(dllDir, "Legacy.dll"), "MZ", Encoding.UTF8);

        PluginSource? dllSource = PluginSource.OpenDirectory(dllDir, out string dllCode, out string dllDetail, deferLimits: true);
        r.AddTrue("预编译产物：Seen 为真", dllSource is not null && dllSource.Seen("Legacy.dll"), dllCode + " " + dllDetail);
        r.AddTrue("预编译产物：Present 为假", dllSource is not null && !dllSource.Present("Legacy.dll"), dllCode + " " + dllDetail);
    }

    /// <summary>全通过：八道门都过，且未列进 files 的源码只提示不失败。</summary>
    private static void AllGatesPass(SuiteResult r, string root)
    {
        string dir = BuildPackage(root, "good", "正常插件", ValidId, "示例插件", ">=0.5.0 <1.0.0", "[1]", Files("Hello.cs", "Api.cs"),
            ",\"provides\":{\"api\":1,\"decl\":[\"Api.cs\"]}");
        File.WriteAllText(Path.Combine(dir, "Extra.cs"), "// 没进 files", Encoding.UTF8); // 未列出的源码：只提示

        PluginGateResult result = PluginGate.Check(dir, new[] { "core" });
        r.AddTrue("八道门全通过", result.Passed, result.ErrorCode + " " + result.Detail);
        r.AddTrue("通过时带出清单", result.Manifest is not null && result.Manifest.Id == ValidId, result.Manifest?.Id ?? "(null)");
        r.AddTrue("通过时带出包来源", result.Source is not null, result.Source?.Location ?? "(null)");
        r.AddTrue("未列进 files 的源码只提示", result.Warnings.Count == 1, "提示数 " + result.Warnings.Count);
        r.AddTrue("提示写出文件名", result.Warnings.Count == 1 && result.Warnings[0].Contains("Extra.cs", StringComparison.Ordinal), result.Warnings.Count == 1 ? result.Warnings[0] : "(无)");
    }

    /// <summary>版本范围三条口径（§6）。</summary>
    private static void VersionRangeCases(SuiteResult r)
    {
        bool ten = VersionRange.InRange("0.5.0", ">=0.10.0");
        r.AddTrue("InRange(0.5.0, >=0.10.0) 为假", !ten, "实际 " + ten);

        VersionRange caret = VersionRange.Parse("^0.5.0");
        r.AddTrue("^0.5.0 不认识", !caret.IsSupported, "IsSupported=" + caret.IsSupported + " Text=" + caret.Text);

        bool window = VersionRange.InRange("0.5.0", ">=0.5.0 <1.0.0");
        r.AddTrue("InRange(0.5.0, >=0.5.0 <1.0.0) 为真", window, "实际 " + window);

        bool exact = VersionRange.InRange("0.5.0", "0.5.0");
        r.AddTrue("精确写法命中", exact, "实际 " + exact);
        bool below = VersionRange.InRange("0.5.0", ">=0.5.0 <0.5.0");
        r.AddTrue("空区间不命中", !below, "实际 " + below);
    }

    private static PluginPackageView View(IReadOnlyList<PluginPackageFile> files)
    {
        return new PluginPackageView
        {
            ManifestPath = "plugin.json",
            ManifestText = Json("越界包", ValidId, "示例", ">=0.5.0", "[1]", Files("Hello.cs"), string.Empty),
            Files = files,
        };
    }

    private static string Files(params string[] paths)
    {
        var parts = new List<string>();
        foreach (string path in paths) parts.Add("{\"path\":\"" + path + "\"}");
        return "[" + string.Join(",", parts) + "]";
    }

    private static string Json(string name, string id, string description, string zxm, string loader, string files, string extra)
    {
        return "{\"name\":\"" + name + "\",\"id\":\"" + id + "\",\"description\":\"" + description
            + "\",\"zxm\":\"" + zxm + "\",\"loader\":" + loader + ",\"files\":" + files + extra + "}";
    }

    /// <summary>写一个目录形态的包：清单 + files 里每个 .cs 都真的落盘（skip 指定的那条故意不落盘）。</summary>
    private static string BuildPackage(string root, string folder, string name, string id, string description,
        string zxm, string loader, string filesLiteral, string extra, string? skip = null)
    {
        string dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        string manifest = Json(name, id, description, zxm, loader, filesLiteral, extra);
        File.WriteAllText(Path.Combine(dir, "plugin.json"), manifest, Encoding.UTF8);
        int from = 0; // 逐个把 files 里的路径落盘
        while (true)
        {
            int start = filesLiteral.IndexOf("\"path\":\"", from, StringComparison.Ordinal);
            if (start < 0) break;
            start += "\"path\":\"".Length;
            int end = filesLiteral.IndexOf('"', start);
            if (end < 0) break;
            string relative = filesLiteral[start..end];
            from = end;
            if (string.Equals(relative, skip, StringComparison.Ordinal)) continue;
            string target = Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "// " + relative, Encoding.UTF8);
        }

        return dir;
    }
}
