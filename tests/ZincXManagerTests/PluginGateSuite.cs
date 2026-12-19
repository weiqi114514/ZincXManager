using System; // Exception、Guid、StringComparison
using System.Collections.Generic; // List
using System.IO; // Path、Directory、File
using System.Linq; // Contains、Select
using System.Text; // StringBuilder、Encoding、UTF8Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginGate、PluginManifest、VersionRange、PluginErrors、DeclContract

namespace ZincXManagerTests;

/// <summary>
/// 套件 33:插件门禁。F 版只剩五道门(读包 / 清单 / 身份 / 契约),每道门一条失败例加边界例;
/// 旧门 6(限额)、旧门 7(files 一致性 / 预编译 dll / 符号链接)、旧门 8(decl 必 api>0)已删,
/// 这里用正面用例证明它们真的不再拦人。包用临时目录与视图两种方式构造,不起 ZXMS。
/// </summary>
public static partial class PluginGateSuite
{
    private const string ValidId = "demo_plugin";

    private static readonly UTF8Encoding _utf8NoBom = new(encoderShouldEmitUTF8Identifier: false); // 清单与源码统一 UTF-8 无 BOM

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static async Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "33 插件门禁(五道门 + 版本范围)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            GateOneBrokenPackage(r, root);
            GateTwoManifestFields(r);
            GateThreeBadId(r);
            GateThreeReservedId(r);
            GateFourZxmMismatch(r);
            GateFiveUnknownLoader(r);
            GateSixContractMarkers(r);
            GateSixContractShapes(r);
            GateSevenWithoutMarkers(r);
            RemovedDoors(r, root);
            MultipleFaults(r);
            MultiFilePackage(r, root);
            AllGatesPass(r, root);
            VersionRangeCases(r);
            ManifestLineBreakCases(r, root);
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

        await Task.CompletedTask;
    }

    /// <summary>第 1 道门:路径不存在、坏 zip、目录里没清单、包装目录,全部 E101,文案逐字。</summary>
    private static void GateOneBrokenPackage(SuiteResult r, string root)
    {
        string nope = Path.Combine(root, "nothere");
        PluginGateResult missing = PluginGate.Check(nope, null);
        r.AddTrue("路径既不是文件也不是目录 → 失败", !missing.Passed, missing.ErrorCode);
        r.AddTrue("路径不存在给 E101", missing.ErrorCode == PluginErrors.PackageBroken, missing.ErrorCode);
        r.AddTrue("路径不存在文案逐字", missing.Detail == "既不是文件也不是目录：" + nope, missing.Detail);

        string badZip = Path.Combine(root, "broken.zip");
        File.WriteAllBytes(badZip, new byte[] { 0x00, 0x01, 0x02, 0x03 });
        PluginGateResult broken = PluginGate.Check(badZip, null);
        r.AddTrue("坏 zip 给 E101", broken.ErrorCode == PluginErrors.PackageBroken, broken.ErrorCode);
        r.AddTrue("坏 zip 文案以固定前缀开头",
            broken.Detail.StartsWith("读不到或解不开 zip：", StringComparison.Ordinal), broken.Detail);

        string noManifest = Path.Combine(root, "no-manifest");
        Directory.CreateDirectory(noManifest);
        File.WriteAllText(Path.Combine(noManifest, "a.cs"), "// a", _utf8NoBom);
        PluginGateResult noFile = PluginGate.Check(noManifest, null);
        r.AddTrue("目录里没清单给 E101", noFile.ErrorCode == PluginErrors.PackageBroken, noFile.ErrorCode);
        r.AddTrue("目录里没清单文案逐字", noFile.Detail == "清单必须在包的根目录", noFile.Detail);

        string wrapped = Path.Combine(root, "wrapped");
        Directory.CreateDirectory(Path.Combine(wrapped, "inner"));
        File.WriteAllText(Path.Combine(wrapped, "inner", "plugin.json"), Json(), _utf8NoBom);
        PluginGateResult wrap = PluginGate.Check(wrapped, null);
        r.AddTrue("包装目录同样 E101(清单不在根)", wrap.ErrorCode == PluginErrors.PackageBroken, wrap.ErrorCode);
        r.AddTrue("包装目录文案逐字", wrap.Detail == "清单必须在包的根目录", wrap.Detail);

        string bomDir = Path.Combine(root, "bom-manifest");
        Directory.CreateDirectory(bomDir);
        File.WriteAllBytes(Path.Combine(bomDir, "plugin.json"),
            new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(Json())).ToArray());
        PluginGateResult bom = PluginGate.Check(bomDir, null);
        r.AddTrue("目录形态清单带 BOM → E101", bom.ErrorCode == PluginErrors.PackageBroken, bom.ErrorCode);
        r.AddTrue("目录形态清单 BOM 文案逐字", bom.Detail == "清单必须是 UTF-8 无 BOM：plugin.json", bom.Detail);
    }

    /// <summary>第 2 道门:9 字段的必填、类型、取值,以及方案新增约束,全部 E102。</summary>
    private static void GateTwoManifestFields(SuiteResult r)
    {
        Expect(r, "缺 name", Json(drop: "name"), PluginErrors.ManifestInvalid, "缺少必填字段：name");
        Expect(r, "name 非字符串", Json(name: "123"), PluginErrors.ManifestInvalid, "name 必须是字符串");
        Expect(r, "name 超 40 字", Json(name: "\"" + new string('长', 41) + "\""), PluginErrors.ManifestInvalid,
            "name 长度必须在 1–40 字（当前 41 字）");
        Expect(r, "name 空串", Json(name: "\"\""), PluginErrors.ManifestInvalid,
            "name 长度必须在 1–40 字（当前 0 字）");
        Expect(r, "description 超 500 字", Json(description: "\"" + new string('长', 501) + "\""),
            PluginErrors.ManifestInvalid, "description 长度不能超过 500 字（当前 501 字）");
        Expect(r, "version 不是三段整数", Json(version: "\"1.0\""), PluginErrors.ManifestInvalid,
            "version 必须是三段整数：0.3.1（当前 1.0）");
        Expect(r, "version 带字母", Json(version: "\"1.0.0a\""), PluginErrors.ManifestInvalid,
            "version 必须是三段整数：0.3.1（当前 1.0.0a）");
        Expect(r, "loader 不是数组", Json(loader: "1"), PluginErrors.ManifestInvalid, "loader 必须是数组");
        Expect(r, "loader 元素不是整数", Json(loader: "[\"1\"]"), PluginErrors.ManifestInvalid,
            "loader 的元素必须是整数");
        Expect(r, "hotReload 非布尔", Json(hotReload: "\"yes\""), PluginErrors.ManifestInvalid,
            "hotReload 必须是 true 或 false");
        Expect(r, "files 不是数组", Json(files: "\"main.cs\""), PluginErrors.ManifestInvalid, "files 必须是数组");
        Expect(r, "files 元素不是对象", Json(files: "[\"main.cs\"]"), PluginErrors.ManifestInvalid,
            "files 的元素必须是对象");
        Expect(r, "files 未知字段", Json(files: "[{\"path\":\"main.cs\",\"desc2\":\"x\"}]"),
            PluginErrors.ManifestInvalid, "files 里不认识的字段：desc2");
        Expect(r, "files 空数组(裁决 65)", Json(files: "[]"), PluginErrors.ManifestInvalid, "files 至少要 1 项");
        Expect(r, "files 缺 path", Json(files: "[{\"desc\":\"说明\"}]"), PluginErrors.ManifestInvalid,
            "缺少必填字段：path");
        Expect(r, "files[].desc 非字符串", Json(files: "[{\"path\":\"main.cs\",\"desc\":1}]"),
            PluginErrors.ManifestInvalid, "files[].desc 必须是字符串");
        Expect(r, "requires 元素不是对象", Json(requires: "[\"a\"]"), PluginErrors.ManifestInvalid,
            "requires 的元素必须是对象");
        Expect(r, "requires 缺 version", Json(requires: "[{\"id\":\"upstream\"}]"), PluginErrors.ManifestInvalid,
            "requires 缺少必填字段：version");
        Expect(r, "requires 未知字段", Json(requires: "[{\"id\":\"upstream\",\"version\":\">=1.0.0\",\"api\":1}]"),
            PluginErrors.ManifestInvalid, "requires 里不认识的字段：api");
        Expect(r, "provides 已删", Json(extra: "\"provides\":{\"api\":1}"), PluginErrors.ManifestInvalid,
            "不认识的字段：provides");
        Expect(r, "JSON 语法错", "{", PluginErrors.ManifestInvalid, null);
        Expect(r, "顶层非对象", "[]", PluginErrors.ManifestInvalid, "plugin.json 顶层必须是对象");
        Expect(r, "空清单", "   ", PluginErrors.ManifestInvalid, "plugin.json 是空的");
        Expect(r, "null 清单", null, PluginErrors.ManifestInvalid, "plugin.json 是空的");

        PluginManifest? good = PluginManifest.TryParse(Json(), out string code, out string detail);
        r.AddTrue("合法清单解析成功", good is not null, code + " " + detail);
        r.AddTrue("合法清单成功后不留失败码", good is not null && code.Length == 0 && detail.Length == 0,
            "code=" + code + " detail=" + detail);
        if (good is null) { return; }

        r.AddTrue("hotReload 缺省为 false", !good.HotReload);
        r.AddTrue("loader 解析成整数表", good.Loaders.Count == 1 && good.Loaders[0] == 1,
            string.Join(",", good.Loaders));
        r.AddTrue("files 解析出 1 项", good.Files.Count == 1 && good.Files[0].Path == "main.cs",
            string.Join(",", good.Files.Select(f => f.Path)));
        r.AddTrue("requires 为空表", good.Requires.Count == 0, good.Requires.Count.ToString());
        r.AddTrue("PackagePath 过门之前是空串(不在清单里)", good.PackagePath.Length == 0, good.PackagePath);

        PluginManifest? hot = PluginManifest.TryParse(Json(hotReload: "true"), out code, out detail);
        r.AddTrue("hotReload true 解析成功", hot is not null, code + " " + detail);
        r.AddTrue("hotReload true 保留", hot is not null && hot.HotReload);
    }

    /// <summary>第 3 道门:id 正则,四类不合法各一条加两条边界,全部 E103。</summary>
    private static void GateThreeBadId(SuiteResult r)
    {
        string pattern = "id 不合法（要求 ^[a-z][a-z0-9_]{1,31}$）：";
        Expect(r, "id 大写开头", Json(id: "\"Demo_Plugin\""), PluginErrors.IdInvalid, pattern + "Demo_Plugin");
        Expect(r, "id 只有 1 个字符", Json(id: "\"d\""), PluginErrors.IdInvalid, pattern + "d");
        Expect(r, "id 超过 32 字符", Json(id: "\"a" + new string('b', 32) + "\""), PluginErrors.IdInvalid,
            pattern + "a" + new string('b', 32));
        Expect(r, "id 带横杠", Json(id: "\"demo-plugin\""), PluginErrors.IdInvalid, pattern + "demo-plugin");
        Expect(r, "id 带点", Json(id: "\"demo.plugin\""), PluginErrors.IdInvalid, pattern + "demo.plugin");
        string maxId = "a" + new string('b', 31); // 正则上界 32 字符的合法 id
        Expect(r, "id 正好 32 字符(边界)", Json(id: "\"" + maxId + "\""), string.Empty, null,
            ContractSource(maxId));
        Expect(r, "id 正好 2 字符(下界)", Json(id: "\"ab\""), string.Empty, null, ContractSource("ab"));
        Expect(r, "id 含下划线", Json(id: "\"demo_plugin\""), string.Empty, null);
    }

    /// <summary>第 3 道门:id 与内置模块或已发现插件撞车,E103。</summary>
    private static void GateThreeReservedId(SuiteResult r)
    {
        PluginGateResult clash = PluginGate.Evaluate(
            View(Json(), ContractSource()), new[] { "core", ValidId }, null);
        r.AddTrue("id 撞保留名单 → 失败", !clash.Passed, clash.ErrorCode);
        r.AddTrue("id 撞保留名单给 E103", clash.ErrorCode == PluginErrors.IdInvalid, clash.ErrorCode);
        r.AddTrue("id 撞保留名单文案逐字", clash.Detail == "id 已被占用：" + ValidId, clash.Detail);

        PluginGateResult free = PluginGate.Evaluate(
            View(Json(), ContractSource()), new[] { "core", "other_plugin" }, null);
        r.AddTrue("id 不在保留名单 → 通过", free.Passed, free.ErrorCode + " " + free.Detail);
        r.AddTrue("reservedIds 为 null 时跳过撞车判定",
            PluginGate.Evaluate(View(Json(), ContractSource()), null, null).Passed);
    }

    /// <summary>第 2 道门的语义部分:zxm 写法与宿主版本,E104。</summary>
    private static void GateFourZxmMismatch(SuiteResult r)
    {
        Expect(r, "zxm 用 ^ 写法", Json(zxm: "\"^0.5.0\""), PluginErrors.VersionMismatch,
            "zxm 写法不认识（只支持 0.5.0 / >=0.5.0 / >=0.5.0 <1.0.0）：^0.5.0");
        Expect(r, "zxm 下限高于宿主", Json(zxm: "\">=1.0.0\""), PluginErrors.VersionMismatch,
            "需要 zxm >=1.0.0，当前 " + PluginManifest.HostVersion);
        Expect(r, "zxm 上限低于宿主", Json(zxm: "\">=0.1.0 <0.5.0\""), PluginErrors.VersionMismatch,
            "需要 zxm >=0.1.0 <0.5.0，当前 " + PluginManifest.HostVersion);
        Expect(r, "zxm 精确写成宿主版本", Json(zxm: "\"" + PluginManifest.HostVersion + "\""), string.Empty, null);
        Expect(r, "zxm 写成两段", Json(zxm: "\"0.5\""), PluginErrors.VersionMismatch,
            "zxm 写法不认识（只支持 0.5.0 / >=0.5.0 / >=0.5.0 <1.0.0）：0.5");
        Expect(r, "zxm 区间含宿主版本", Json(zxm: "\">=0.5.0 <1.0.0\""), string.Empty, null);
    }

    /// <summary>loader:只认 1,有任意一个 1 就放行(裁决 13)。</summary>
    private static void GateFiveUnknownLoader(SuiteResult r)
    {
        Expect(r, "loader 只有 2", Json(loader: "[2]"), PluginErrors.VersionMismatch,
            "loader 只支持 1，清单写的是：2");
        Expect(r, "loader 空数组", Json(loader: "[]"), PluginErrors.VersionMismatch,
            "loader 只支持 1，清单写的是：");
        Expect(r, "loader 两个都不认识", Json(loader: "[2,3]"), PluginErrors.VersionMismatch,
            "loader 只支持 1，清单写的是：2,3");
        Expect(r, "loader [1,2] 放行", Json(loader: "[1,2]"), string.Empty, null);
        Expect(r, "loader [2,1] 放行(不要求顺序)", Json(loader: "[2,1]"), string.Empty, null);
        Expect(r, "loader [1,1] 放行(重复不影响)", Json(loader: "[1,1]"), string.Empty, null);
    }

    /// <summary>第 4 道门的标记部分:参数非字面量、空串、第一段、命名空间不存在,全部 E122。</summary>
    private static void GateSixContractMarkers(SuiteResult r)
    {
        Expect(r, "导出标记参数不是字符串字面量",
            Json(), PluginErrors.DeclApiMismatch,
            "导出标记的参数必须是字符串字面量，例如 [assembly: Export(\"" + ValidId + "\")]",
            "[assembly: Export(MarkerName)]\n"
            + "namespace demo_plugin { public interface IContract { } }");
        Expect(r, "导出标记命名空间是空串",
            Json(), PluginErrors.DeclApiMismatch, "导出标记的命名空间是空串：src/main.cs",
            "[assembly: Export(\"\")]\n"
            + "namespace demo_plugin { public interface IContract { } }");
        Expect(r, "导出命名空间第一段不是 id",
            Json(), PluginErrors.DeclApiMismatch,
            "导出命名空间 other.space 必须以插件 id 开头（" + ValidId + "）",
            "[assembly: Export(\"other.space\")]\n"
            + "namespace other.space { public interface IContract { } }");
        Expect(r, "导出命名空间在包里不存在",
            Json(), PluginErrors.DeclApiMismatch,
            "导出标记 demo_plugin.missing：包里没有这个命名空间",
            "[assembly: Export(\"demo_plugin.missing\")]\n"
            + "namespace demo_plugin { public interface IContract { } }");
        Expect(r, "导出命名空间第一段大小写不同也认(忽略大小写)",
            Json(), string.Empty, null,
            "[assembly: Export(\"Demo_Plugin.Contract\")]\n"
            + "namespace Demo_Plugin.Contract { public interface IContract { } }");
        Expect(r, "写全名 ExportAttribute 也认",
            Json(), string.Empty, null,
            "[assembly: ZincXManager.PluginApi.ExportAttribute(\"demo_plugin\")]\n"
            + "namespace demo_plugin { public interface IContract { } }");
    }

    /// <summary>第 4 道门的形态部分:非白名单成员一律 E160,文案逐字。</summary>
    private static void GateSixContractShapes(SuiteResult r)
    {
        string marker = "[assembly: Export(\"" + ValidId + "\")]\n";

        Expect(r, "导出命名空间里放未 sealed 的类", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 NotSealed 不是契约类型（未 sealed）。实现请放到不导出的命名空间。",
            marker + "namespace demo_plugin { public class NotSealed { public string X { get; init; } } }");
        Expect(r, "导出命名空间里放 record struct", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Box 不是契约类型（record struct）。实现请放到不导出的命名空间。",
            marker + "namespace demo_plugin { public record struct Box(string Name); }");
        Expect(r, "sealed 数据契约里写方法", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Go() 是方法，实现请放到不导出的命名空间。",
            marker + "namespace demo_plugin { public sealed class Data { public string Name { get; } "
            + "public void Go() { } } }");
        Expect(r, "sealed 数据契约里写构造体", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data 有构造体，数据契约只许自动属性",
            marker + "namespace demo_plugin { public sealed class Data { public Data() { } "
            + "public string Name { get; } } }");
        Expect(r, "sealed 数据契约里写可变字段", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Count 不是只读字段",
            marker + "namespace demo_plugin { public sealed class Data { public int Count; } }");
        Expect(r, "sealed 数据契约里写非自动属性", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Name 不是 get/init 自动属性",
            marker + "namespace demo_plugin { public sealed class Data { "
            + "public string Name { get { return \"x\"; } } } }");
        Expect(r, "接口里写字段", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 IContract.Count 是字段",
            marker + "namespace demo_plugin { public interface IContract { int Count; } }");
        Expect(r, "接口里写可写属性", Json(), PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 IContract.Name 不是 get-only 属性",
            marker + "namespace demo_plugin { public interface IContract { string Name { get; set; } } }");
        Expect(r, "接口里有方法签名 → 通过", Json(), string.Empty, null,
            marker + "namespace demo_plugin { public interface IContract { string Greet(string who); } }");
        Expect(r, "sealed record 纯自动属性 → 通过", Json(), string.Empty, null,
            marker + "namespace demo_plugin { public sealed record Note(string Text); }");
        Expect(r, "枚举 → 通过", Json(), string.Empty, null,
            marker + "namespace demo_plugin { public enum Level { Low, High } }");
        Expect(r, "delegate → 通过", Json(), string.Empty, null,
            marker + "namespace demo_plugin { public delegate void Notify(string text); }");
        Expect(r, "sealed 数据契约只读字段 → 通过", Json(), string.Empty, null,
            marker + "namespace demo_plugin { public sealed class Data { public readonly int Count; } }");
    }

    /// <summary>
    /// 一个标记都没有的分支:方案要求「id 命名空间里只放契约类型」报 E122。
    /// 纯执行插件(sealed 实现类带方法)先被形态检查否决,不算契约形状,所以走放行路径。
    /// </summary>
    private static void GateSevenWithoutMarkers(SuiteResult r)
    {
        DeclCheckResult noMarker = DeclContract.CollectExports(ValidId,
            new[] { new DeclFile("decl.cs", "namespace demo_plugin { public interface IContract { } }") });
        r.AddTrue("无标记但 id 命名空间里全是契约类型 → E122(方案 02:160)",
            noMarker.ErrorCode == PluginErrors.DeclApiMismatch, noMarker.ErrorCode + " " + noMarker.Detail);
        r.AddTrue("无标记缺标记的文案逐字",
            noMarker.Detail
            == "decl 里没有任何导出标记：demo_plugin 里只放了契约类型，缺 [assembly: Export(\"demo_plugin\")]",
            noMarker.Detail);

        DeclCheckResult implOnly = DeclContract.CollectExports(ValidId,
            new[] { new DeclFile("impl.cs",
                "namespace demo_plugin { public sealed class Impl { public void Run() { } } }") });
        r.AddTrue("无标记的纯执行插件(sealed 实现类带方法) → 通过(不算契约形状)",
            implOnly.Passed, implOnly.ErrorCode + " " + implOnly.Detail);

        DeclCheckResult empty = DeclContract.CollectExports(ValidId,
            new[] { new DeclFile("empty.cs",
                "namespace elsewhere { public sealed class X { public int A { get; init; } } }") });
        r.AddTrue("没有任何 id 命名空间 → 通过(纯执行插件放行路径)",
            empty.Passed, empty.ErrorCode + " " + empty.Detail);
        r.AddTrue("通过时导出命名空间为空表", empty.Namespaces.Count == 0, empty.Namespaces.Count.ToString());
        r.AddTrue("通过时注入文本为空表", empty.Texts.Count == 0, empty.Texts.Count.ToString());
        r.AddTrue("通过时仍收集到声明过的命名空间",
            empty.DeclaredNamespaces.Count == 1 && empty.DeclaredNamespaces[0] == "elsewhere",
            string.Join(",", empty.DeclaredNamespaces));

        DeclCheckResult noFiles = DeclContract.CollectExports(ValidId, Array.Empty<DeclFile>());
        r.AddTrue("包里没有 .cs → 通过", noFiles.Passed, noFiles.ErrorCode + " " + noFiles.Detail);
    }

    /// <summary>旧门 6 / 门 7 已删:files 指向不存在的路径、包里有预编译 dll、符号链接、超大文件,都不再拒收。</summary>
    private static void RemovedDoors(SuiteResult r, string root)
    {
        string missingFile = Path.Combine(root, "missing-file");
        Directory.CreateDirectory(missingFile);
        File.WriteAllText(Path.Combine(missingFile, "plugin.json"),
            Json(files: Files("main.cs", "ghost.cs")), _utf8NoBom);
        File.WriteAllText(Path.Combine(missingFile, "main.cs"), ContractSource(), _utf8NoBom);
        PluginGateResult ghost = PluginGate.Check(missingFile, null);
        r.AddTrue("files 指向不存在路径仍过门(旧门 7 已删,改由编译期 E130)",
            ghost.Passed, ghost.ErrorCode + " " + ghost.Detail);

        string withDll = Path.Combine(root, "with-dll");
        Directory.CreateDirectory(withDll);
        File.WriteAllText(Path.Combine(withDll, "plugin.json"),
            Json(files: Files("main.cs", "helper.dll")), _utf8NoBom);
        File.WriteAllText(Path.Combine(withDll, "main.cs"), ContractSource(), _utf8NoBom);
        File.WriteAllBytes(Path.Combine(withDll, "helper.dll"), new byte[] { 0x4D, 0x5A });
        PluginGateResult dll = PluginGate.Check(withDll, null);
        r.AddTrue("包里有预编译 dll 仍过门(旧门 7 的 dll 禁用已删)", dll.Passed, dll.ErrorCode + " " + dll.Detail);

        string bigDir = Path.Combine(root, "big-dir");
        Directory.CreateDirectory(bigDir);
        File.WriteAllText(Path.Combine(bigDir, "plugin.json"), Json(), _utf8NoBom);
        File.WriteAllText(Path.Combine(bigDir, "main.cs"), ContractSource(), _utf8NoBom);
        File.WriteAllText(Path.Combine(bigDir, "blob.cs"),
            "namespace demo_plugin { }\n" + new string(' ', 3 * 1024 * 1024), _utf8NoBom);
        PluginGateResult big = PluginGate.Check(bigDir, null);
        r.AddTrue("单文件 3 MB 仍过门(旧门 6 的限额已删)", big.Passed, big.ErrorCode + " " + big.Detail);

        string linkRoot = Path.Combine(root, "with-link");
        string outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(linkRoot);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "leak.cs"),
            "namespace demo_plugin { public interface ILeak { } }", _utf8NoBom);
        File.WriteAllText(Path.Combine(linkRoot, "plugin.json"), Json(), _utf8NoBom);
        File.WriteAllText(Path.Combine(linkRoot, "main.cs"), ContractSource(), _utf8NoBom);
        bool linked = false; // 符号链接是否创建成功(需要权限,建不出来不算用例失败)
        string why = string.Empty; // 创建失败原因
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(linkRoot, "jump"), outside);
            linked = true;
        }
        catch (Exception ex)
        {
            why = ex.Message;
        }

        PluginGateResult link = PluginGate.Check(linkRoot, null);
        r.AddTrue("包内有符号链接目录不拒收(旧门 7 已删)", link.Passed, link.ErrorCode + " " + link.Detail);
        if (linked)
        {
            PluginSource? source = PluginSource.OpenDirectory(linkRoot, out _, out _);
            r.AddTrue("符号链接目录下的文件照样收录", source is not null && source.Seen("jump/leak.cs"));
        }
        else
        {
            r.Note("[环境] 符号链接创建失败,跳过收录断言：" + why);
        }

        r.AddTrue("门禁不再产提示(旧门 7 的提示已删)", link.Warnings.Count == 0,
            string.Join(" | ", link.Warnings));
    }

    /// <summary>多错并存:按门的顺序报第一个错,后面那道门不再执行。</summary>
    private static void MultipleFaults(SuiteResult r)
    {
        PluginGateResult both = PluginGate.Evaluate(
            View(Json(id: "\"Bad-Id\"", extra: "\"provides\":{\"api\":1}"), ContractSource()), null, null);
        r.AddTrue("清单错 + id 错 → 报清单错(门 2 在门 3 前)",
            both.ErrorCode == PluginErrors.ManifestInvalid, both.ErrorCode);
        r.AddTrue("清单错 + id 错 → 文案指向 provides",
            both.Detail.Contains("provides", StringComparison.Ordinal), both.Detail);

        PluginGateResult idAndDecl = PluginGate.Evaluate(
            View(Json(id: "\"Bad-Id\""), "namespace demo_plugin { public class NotSealed { } }"), null, null);
        r.AddTrue("id 错 + 契约形态错 → 报 id 错(门 3 在门 4 前)",
            idAndDecl.ErrorCode == PluginErrors.IdInvalid, idAndDecl.ErrorCode);
        r.AddTrue("id 错时契约结果没被填", idAndDecl.ExportNamespaces.Count == 0,
            idAndDecl.ExportNamespaces.Count.ToString());
        r.AddTrue("id 错时清单已被第 2 道门解析(结果里带得出来)", idAndDecl.Manifest is not null,
            idAndDecl.Manifest?.Id ?? "(null)");

        PluginGateResult cleared = PluginGate.Evaluate(View(Json(), ContractSource()), null, null);
        r.AddTrue("通过时 ErrorCode 是空串", cleared.ErrorCode.Length == 0, cleared.ErrorCode);
        r.AddTrue("通过时 Detail 是空串", cleared.Detail.Length == 0, cleared.Detail);
        r.AddTrue("通过时 Warnings 为空", cleared.Warnings.Count == 0, string.Join(" | ", cleared.Warnings));
    }

    /// <summary>五道门全通过:真实目录走 Check,验证清单、导出、注入文本、声明命名空间都填对了。</summary>
    private static void AllGatesPass(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "pass");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"),
            Json(files: Files("src/contract.cs")), _utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "src", "contract.cs"),
            ContractSource() + "namespace demo_plugin.impl { public sealed class Impl { public void Run() { } } }\n",
            _utf8NoBom);

        PluginGateResult gate = PluginGate.Check(dir, new[] { "core" });
        r.AddTrue("全通过例通过", gate.Passed, gate.ErrorCode + " " + gate.Detail);
        r.AddTrue("全通过例带出清单", gate.Manifest is not null);
        r.AddTrue("全通过例清单 id 是 demo_plugin", gate.Manifest?.Id == ValidId, gate.Manifest?.Id ?? "(null)");
        r.AddTrue("全通过例清单路径是根 plugin.json", gate.ManifestPath == "plugin.json", gate.ManifestPath);
        r.AddTrue("全通过例带出来源", gate.Source is not null);
        r.AddTrue("全通过例把来源路径写进 PackagePath",
            gate.Manifest?.PackagePath == dir, gate.Manifest?.PackagePath ?? "(null)");
        r.AddTrue("全通过例导出 1 个命名空间",
            gate.ExportNamespaces.Count == 1 && gate.ExportNamespaces[0] == ValidId,
            string.Join(",", gate.ExportNamespaces));
        r.AddTrue("全通过例注入文本 1 份", gate.ContractTexts.Count == 1, gate.ContractTexts.Count.ToString());
        r.AddTrue("全通过例注入文本已剥掉导出标记",
            gate.ContractTexts.Count == 1 && !gate.ContractTexts[0].Contains("Export", StringComparison.Ordinal),
            gate.ContractTexts.Count == 0 ? "(空)" : gate.ContractTexts[0]);
        r.AddTrue("全通过例注入文本只留导出命名空间",
            gate.ContractTexts.Count == 1
            && !gate.ContractTexts[0].Contains("demo_plugin.impl", StringComparison.Ordinal),
            gate.ContractTexts.Count == 0 ? "(空)" : gate.ContractTexts[0]);
        r.AddTrue("全通过例声明命名空间含未导出的那个",
            gate.DeclaredNamespaces.Contains("demo_plugin.impl", StringComparer.Ordinal),
            string.Join(",", gate.DeclaredNamespaces));
        r.AddTrue("全通过例 Warnings 为空", gate.Warnings.Count == 0, string.Join(" | ", gate.Warnings));

        string manifestAsPackage = Path.Combine(dir, "plugin.json");
        PluginGateResult wrongForm = PluginGate.Check(manifestAsPackage, null);
        r.AddTrue("把清单文件本身当成包路径 → 走 zip 分支失败(E101)",
            wrongForm.ErrorCode == PluginErrors.PackageBroken, wrongForm.ErrorCode + " " + wrongForm.Detail);

        string zip = Path.Combine(root, "pass.zip");
        CreateZip(zip, new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["plugin.json"] = Encoding.UTF8.GetBytes(Json(files: Files("src/contract.cs"))),
            ["src/contract.cs"] = Encoding.UTF8.GetBytes(ContractSource()),
        });
        PluginGateResult zipPass = PluginGate.Check(zip, null);
        r.AddTrue("zip 形态同样全通过", zipPass.Passed, zipPass.ErrorCode + " " + zipPass.Detail);
        r.AddTrue("zip 形态 PackagePath 是 zip 路径",
            zipPass.Manifest?.PackagePath == zip, zipPass.Manifest?.PackagePath ?? "(null)");
    }

    /// <summary>
    /// 导出标记与契约命名空间分散在不同 .cs 的包应当照常过门。
    /// 第 4 道门按包判而不是按文件判,这条断言就是它的反证,失败即产品缺陷。
    /// </summary>
    private static void MultiFilePackage(SuiteResult r, string root)
    {
        string dir = Path.Combine(root, "multifile");
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"),
            Json(files: Files("src/contract.cs", "src/impl.cs")), _utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "src", "contract.cs"), ContractSource(), _utf8NoBom);
        File.WriteAllText(Path.Combine(dir, "src", "impl.cs"),
            "namespace demo_plugin.impl { public sealed class Impl { public void Run() { } } }", _utf8NoBom);

        PluginGateResult gate = PluginGate.Check(dir, null);
        r.AddTrue("标记与契约分文件也过门(第 4 道门按包判)", gate.Passed, gate.ErrorCode + " " + gate.Detail);
        r.AddTrue("分文件包导出 1 个命名空间",
            gate.ExportNamespaces.Count == 1 && gate.ExportNamespaces[0] == ValidId,
            string.Join(",", gate.ExportNamespaces));
        r.AddTrue("分文件包注入文本 1 份", gate.ContractTexts.Count == 1, gate.ContractTexts.Count.ToString());
    }

    /// <summary>版本范围只认三种写法,Contains 的边界逐条走一遍。</summary>
    private static void VersionRangeCases(SuiteResult r)
    {
        VersionRange exact = VersionRange.Parse("0.5.0");
        r.AddTrue("精确 0.5.0 认作支持", exact.IsSupported, exact.Text);
        r.AddTrue("精确 0.5.0 含自身", exact.Contains("0.5.0"));
        r.AddTrue("精确 0.5.0 不含更高版本", !exact.Contains("0.5.1"));
        r.AddTrue("精确 0.5.0 不含更低版本", !exact.Contains("0.4.9"));

        VersionRange lower = VersionRange.Parse(">=0.5.0");
        r.AddTrue(">=0.5.0 认作支持", lower.IsSupported, lower.Text);
        r.AddTrue(">=0.5.0 含更高版本", lower.Contains("0.9.9"));
        r.AddTrue(">=0.5.0 含自身", lower.Contains("0.5.0"));
        r.AddTrue(">=0.5.0 不含更低版本", !lower.Contains("0.4.0"));

        VersionRange both = VersionRange.Parse(">=0.5.0 <1.0.0");
        r.AddTrue("区间写法认作支持", both.IsSupported, both.Text);
        r.AddTrue("区间含下界", both.Contains("0.5.0"));
        r.AddTrue("区间含中间值", both.Contains("0.9.9"));
        r.AddTrue("区间不含上界(上界开区间)", !both.Contains("1.0.0"));
        r.AddTrue("区间不含低于下界", !both.Contains("0.4.0"));

        r.AddTrue("^ 写法不支持", !VersionRange.Parse("^0.5.0").IsSupported);
        r.AddTrue("~ 写法不支持", !VersionRange.Parse("~0.5.0").IsSupported);
        r.AddTrue("* 写法不支持", !VersionRange.Parse("0.5.*").IsSupported);
        r.AddTrue("裸 < 写法不支持", !VersionRange.Parse("<1.0.0").IsSupported);
        r.AddTrue("裸 > 写法不支持", !VersionRange.Parse(">0.5.0").IsSupported);
        r.AddTrue("两段版本不支持", !VersionRange.Parse("0.5").IsSupported);
        r.AddTrue("空串不支持", !VersionRange.Parse(string.Empty).IsSupported);
        r.AddTrue("null 不支持", !VersionRange.Parse(null).IsSupported);
        r.AddTrue("不支持的写法 Contains 恒假", !VersionRange.Parse("^0.5.0").Contains("0.5.0"));
        r.AddTrue("非法版本号 Contains 为假", !VersionRange.Parse(">=0.5.0").Contains("abc"));
        r.AddTrue("InRange 静态口径与 Parse 一致", VersionRange.InRange("0.9.9", ">=0.5.0 <1.0.0"));
        r.AddTrue("InRange 对不支持的写法返回假", !VersionRange.InRange("0.5.0", "^0.5.0"));
        r.AddTrue("Text 保留原文", both.Text == ">=0.5.0 <1.0.0", both.Text);
        r.AddTrue("Parse 不抛异常(非法输入也返回对象)", VersionRange.Parse("!!!").IsSupported == false);
    }

    /// <summary>跑一次门禁并断言结果;expectedDetail 为 null 时只断言错误码与成败。</summary>
    private static void Expect(SuiteResult r, string name, string? manifestText, string expectedCode,
        string? expectedDetail, params string[] sources)
    {
        string[] packageSources = sources.Length == 0 ? new[] { ContractSource() } : sources; // 包内 .cs
        PluginGateResult result = PluginGate.Evaluate(View(manifestText, packageSources), null, null);
        bool codeOk = result.ErrorCode == expectedCode; // 错误码是否命中
        bool passOk = expectedCode.Length == 0 ? result.Passed : !result.Passed; // 成败是否符合预期
        bool detailOk = expectedDetail is null || result.Detail == expectedDetail; // 文案是否逐字命中

        string label = expectedCode.Length == 0 ? " → 通过" : " → " + expectedCode; // 用例名后缀
        r.AddTrue(name + label, codeOk && passOk,
            "实际 " + (result.ErrorCode.Length == 0 ? "(通过)" : result.ErrorCode) + " " + result.Detail);
        if (expectedDetail is not null)
        {
            r.AddTrue(name + " 文案逐字", detailOk, "实际：" + result.Detail + " 期望：" + expectedDetail);
        }
    }

    /// <summary>构造清单 JSON;值都是原样片段,drop 里的字段名整条不写。</summary>
    private static string Json(
        string name = "\"演示插件\"",
        string id = "\"" + ValidId + "\"",
        string version = "\"1.0.0\"",
        string description = "\"套件用例\"",
        string zxm = "\">=0.5.0\"",
        string loader = "[1]",
        string? hotReload = null,
        string requires = "[]",
        string files = "",
        string? drop = null,
        string? extra = null)
    {
        string filesValue = files.Length == 0 ? Files("main.cs") : files; // 空串表示用默认 files
        List<string>? dropped = drop is null
            ? null
            : drop.Split(',', StringSplitOptions.TrimEntries).ToList();

        List<string> parts = new(); // 各字段的原文片段
        void Push(string key, string value)
        {
            if (dropped is not null && dropped.Contains(key, StringComparer.Ordinal)) { return; }
            parts.Add("\"" + key + "\":" + value);
        }

        Push("name", name);
        Push("id", id);
        Push("version", version);
        Push("description", description);
        Push("zxm", zxm);
        Push("loader", loader);
        if (hotReload is not null) { Push("hotReload", hotReload); }
        Push("requires", requires);
        Push("files", filesValue);
        if (extra is not null) { parts.Add(extra); }

        return "{" + string.Join(",", parts) + "}";
    }

    /// <summary>生成 files 数组的 JSON,元素是只带 path 的对象。</summary>
    private static string Files(params string[] paths)
    {
        List<string> items = new(); // 每个 files 元素
        foreach (string path in paths) { items.Add("{\"path\":\"" + path + "\"}"); }
        return "[" + string.Join(",", items) + "]";
    }

    /// <summary>造一个能过第 4 道门的源码:导出标记加一个契约接口;id 跟随清单改。</summary>
    private static string ContractSource(string id = ValidId)
    {
        return "[assembly: Export(\"" + id + "\")]\n"
            + "namespace " + id + "\n{\n"
            + "    public interface IGreeter\n    {\n        string Greet(string who);\n    }\n}\n";
    }

    /// <summary>用视图喂包,不碰文件系统;每个源码给一个独立路径。</summary>
    private static PluginPackageView View(string? manifestText, params string[] sources)
    {
        List<PluginPackageFile> files = new(); // 包内 .cs 条目
        for (int i = 0; i < sources.Length; i++)
        {
            string path = i == 0 ? "src/main.cs" : "src/more" + i + ".cs"; // 报错文案里出现的包内路径
            files.Add(new PluginPackageFile(path, sources[i].Length, sources[i]));
        }

        return new PluginPackageView
        {
            ManifestPath = "plugin.json",
            ManifestText = manifestText ?? string.Empty,
            Files = files,
        };
    }

    /// <summary>用内存构造 zip,避免测试依赖外部素材。</summary>
    private static void CreateZip(string path, IDictionary<string, byte[]> entries)
    {
        using FileStream stream = File.Create(path); // 测试侧写文件,写完即释放
        using var archive = new System.IO.Compression.ZipArchive(
            stream, System.IO.Compression.ZipArchiveMode.Create);
        foreach (KeyValuePair<string, byte[]> pair in entries)
        {
            System.IO.Compression.ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
            using Stream entryStream = entry.Open();
            entryStream.Write(pair.Value, 0, pair.Value.Length);
        }
    }
}
