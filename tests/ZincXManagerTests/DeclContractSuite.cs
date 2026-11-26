using System; // Exception、StringComparison
using System.Collections.Generic; // List、Array
using System.Linq; // Select
using System.Threading.Tasks; // Task
using Microsoft.CodeAnalysis.CSharp; // CSharpSyntaxTree、LanguageVersion
using Microsoft.CodeAnalysis.CSharp.Syntax; // CompilationUnitSyntax
using ZincXManagerServer.Plugins; // DeclContract、DeclFile、DeclProvider、PluginErrors、PluginManifest

namespace ZincXManagerTests;

/// <summary>
/// 套件 37:契约。F 版把「契约文件」换成「导出标记 + 命名空间」模型:
/// 标记扫描、形态白名单、注入产物、消费者 using 校验各走一遍,另加旧契约里删掉的规则的反证。
/// 纯进程内语法分析,不起 ZXMS。
/// </summary>
public static class DeclContractSuite
{
    private const string PluginId = "demo_plugin";

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static async Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "37 契约(导出标记 / 形态 / 注入 / using)" };
        results.Add(r);

        try
        {
            MarkerParsing(r);
            StripAttributes(r);
            ContractOnly(r);
            ContractShapes(r);
            TypeCollection(r);
            InjectionTexts(r);
            ResolveCases(r);
            ConsumerUsings(r);
            Markerless(r);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
        }

        await Task.CompletedTask;
    }

    /// <summary>导出标记扫描:认 assembly 级、认缩写与全名、认多条;参数不是字面量的单独计数。</summary>
    private static void MarkerParsing(SuiteResult r)
    {
        IReadOnlyList<ExportMarker> one = DeclContract.ParseExportMarkers(
            "[assembly: Export(\"demo_plugin\")]\nnamespace demo_plugin { }");
        r.AddTrue("单条标记被扫到", one.Count == 1, one.Count.ToString());
        r.AddTrue("标记命名空间取值正确", one.Count == 1 && one[0].Namespace == "demo_plugin",
            one.Count == 0 ? "(空)" : one[0].Namespace);
        r.AddTrue("文本重载的路径是占位串", one.Count == 1 && one[0].Path == "<源文本>",
            one.Count == 0 ? "(空)" : one[0].Path);

        IReadOnlyList<ExportMarker> two = DeclContract.ParseExportMarkers(
            "[assembly: Export(\"demo_plugin\"), Export(\"demo_plugin.extra\")]");
        r.AddTrue("一个特性列表里两条标记都算", two.Count == 2, two.Count.ToString());
        r.AddTrue("第二条标记命名空间正确", two.Count == 2 && two[1].Namespace == "demo_plugin.extra",
            two.Count < 2 ? "(缺)" : two[1].Namespace);

        IReadOnlyList<ExportMarker> full = DeclContract.ParseExportMarkers(
            "[assembly: ZincXManager.PluginApi.ExportAttribute(\"demo_plugin\")]");
        r.AddTrue("写全名带 Attribute 后缀也认", full.Count == 1, full.Count.ToString());

        IReadOnlyList<ExportMarker> plain = DeclContract.ParseExportMarkers(
            "namespace demo_plugin { public interface IContract { } }");
        r.AddTrue("没有标记时返回空表", plain.Count == 0, plain.Count.ToString());

        IReadOnlyList<ExportMarker> none = DeclContract.ParseExportMarkers(
            "[Export(\"demo_plugin\")]\npublic class Host { }");
        r.AddTrue("没写 assembly: 的 Export 不计入", none.Count == 0, none.Count.ToString());

        CompilationUnitSyntax noArguments = Root("[assembly: Export()]");
        IReadOnlyList<ExportMarker> noArgMarkers = DeclContract.ParseExportMarkers(noArguments, "src/a.cs", out int noArgBad);
        r.AddTrue("Export 无参数 → 计入坏标记", noArgBad == 1, noArgBad.ToString());
        r.AddTrue("Export 无参数不产出标记", noArgMarkers.Count == 0, noArgMarkers.Count.ToString());

        CompilationUnitSyntax identifier = Root("[assembly: Export(Name)]");
        IReadOnlyList<ExportMarker> idMarkers = DeclContract.ParseExportMarkers(identifier, "src/a.cs", out int idBad);
        r.AddTrue("参数是标识符 → 计入坏标记", idBad == 1, idBad.ToString());
        r.AddTrue("参数是标识符不产出标记", idMarkers.Count == 0, idMarkers.Count.ToString());

        CompilationUnitSyntax mixed = Root(
            "[assembly: Export(\"demo_plugin\")]\n[assembly: Export(Name)]\nnamespace demo_plugin { }");
        IReadOnlyList<ExportMarker> mixedMarkers = DeclContract.ParseExportMarkers(mixed, "src/b.cs", out int mixedBad);
        r.AddTrue("好坏标记混排:坏的有 1 处", mixedBad == 1, mixedBad.ToString());
        r.AddTrue("好坏标记混排:好的仍产出 1 条", mixedMarkers.Count == 1, mixedMarkers.Count.ToString());
        r.AddTrue("标记路径取传入的包内路径", mixedMarkers.Count == 1 && mixedMarkers[0].Path == "src/b.cs",
            mixedMarkers.Count == 0 ? "(空)" : mixedMarkers[0].Path);

        IReadOnlyList<ExportMarker> empty = DeclContract.ParseExportMarkers("[assembly: Export(\"\")]");
        r.AddTrue("空串标记照样扫出来(由 CollectExports 判 E122)",
            empty.Count == 1 && empty[0].Namespace.Length == 0, empty.Count.ToString());
    }

    /// <summary>剥标记:只剥 assembly 级的 Export,无标记时原样返回同一个实例。</summary>
    private static void StripAttributes(SuiteResult r)
    {
        CompilationUnitSyntax marked = Root(
            "using System;\n[assembly: Export(\"demo_plugin\")]\nnamespace demo_plugin { public interface IContract { } }");
        CompilationUnitSyntax stripped = DeclContract.StripExportAttributes(marked);
        string text = stripped.ToFullString();
        r.AddTrue("剥掉后不再出现 Export", !text.Contains("Export", StringComparison.Ordinal), text);
        r.AddTrue("剥掉后 using 保留", text.Contains("using System;", StringComparison.Ordinal), text);
        r.AddTrue("剥掉后命名空间保留", text.Contains("namespace demo_plugin", StringComparison.Ordinal), text);

        CompilationUnitSyntax none = Root("namespace demo_plugin { public interface IContract { } }");
        CompilationUnitSyntax unchanged = DeclContract.StripExportAttributes(none);
        r.AddTrue("没有标记时返回同一个实例", ReferenceEquals(none, unchanged));

        CompilationUnitSyntax typeLevel = Root(
            "namespace demo_plugin { [Export(\"x\")] public sealed class Data { } }");
        CompilationUnitSyntax keptTypeLevel = DeclContract.StripExportAttributes(typeLevel);
        r.AddTrue("类型上的 Export 不剥(只认 assembly 级)",
            keptTypeLevel.ToFullString().Contains("\"x\"", StringComparison.Ordinal), keptTypeLevel.ToFullString());
    }

    /// <summary>只做形态与命名空间存在性判定,不碰标记。</summary>
    private static void ContractOnly(SuiteResult r)
    {
        CompilationUnitSyntax root = Root(
            "namespace demo_plugin { public interface IContract { string Greet(string who); } }");
        DeclViolation? ok = DeclContract.CheckContractOnly(root, new[] { "demo_plugin" });
        r.AddTrue("合法导出命名空间 → null(通过)", ok is null, ok?.Detail ?? "(null)");

        DeclViolation? noSpace = DeclContract.CheckContractOnly(root, new[] { "demo_plugin.missing" });
        r.AddTrue("命名空间不存在 → E122", noSpace?.ErrorCode == PluginErrors.DeclApiMismatch,
            noSpace?.ErrorCode ?? "(null)");
        r.AddTrue("命名空间不存在文案逐字",
            noSpace?.Detail == "导出标记 demo_plugin.missing：包里没有这个命名空间", noSpace?.Detail ?? "(null)");

        DeclViolation? emptyList = DeclContract.CheckContractOnly(root, Array.Empty<string>());
        r.AddTrue("空的导出列表 → null(通过)", emptyList is null, emptyList?.Detail ?? "(null)");

        CompilationUnitSyntax two = Root(
            "namespace demo_plugin { public interface IContract { } }\n"
            + "namespace demo_plugin.bad { public class NotSealed { } }");
        DeclViolation? second = DeclContract.CheckContractOnly(two, new[] { "demo_plugin", "demo_plugin.bad" });
        r.AddTrue("第二个命名空间违规时报第二个", second?.ErrorCode == PluginErrors.ContractShape,
            second?.ErrorCode ?? "(null)");
        r.AddTrue("第二个命名空间违规文案指向它",
            second?.Detail == "导出命名空间 demo_plugin.bad 里的 NotSealed 不是契约类型（未 sealed）。实现请放到不导出的命名空间。",
            second?.Detail ?? "(null)");

        CompilationUnitSyntax nested = Root(
            "namespace demo_plugin { namespace inner { public interface IX { } } }");
        DeclViolation? nestedViolation = DeclContract.CheckContractOnly(nested, new[] { "demo_plugin" });
        r.AddTrue("导出命名空间里嵌子命名空间 → E160", nestedViolation?.ErrorCode == PluginErrors.ContractShape,
            nestedViolation?.ErrorCode ?? "(null)");
        r.AddTrue("嵌套命名空间的文案是 member.Kind() 原值",
            nestedViolation?.Detail == "导出命名空间 demo_plugin 里的 NamespaceDeclaration 不是契约类型。实现请放到不导出的命名空间。",
            nestedViolation?.Detail ?? "(null)");
    }

    /// <summary>形态白名单:四种放行、其余一律 E160,文案逐字。</summary>
    private static void ContractShapes(SuiteResult r)
    {
        ExpectShape(r, "接口 → 放行", "public interface IContract { }", null, null);
        ExpectShape(r, "枚举 → 放行", "public enum Level { Low, High }", null, null);
        ExpectShape(r, "sealed class 纯自动属性 → 放行",
            "public sealed class Data { public string Name { get; } }", null, null);
        r.AddTrue("sealed class 的 init 访问器也算自动属性 → 放行",
            DeclContract.CheckContractOnly(
                Root("namespace demo_plugin { public sealed class Data { public string Name { get; init; } } }"),
                new[] { "demo_plugin" }) is null,
            "导出命名空间 demo_plugin 里的 Data.Name 不是 get/init 自动属性");
        ExpectShape(r, "sealed record → 放行", "public sealed record Note(string Text);", null, null);
        ExpectShape(r, "delegate → 放行", "public delegate void Notify(string text);", null, null);
        ExpectShape(r, "struct(没 sealed 也能写)→ E160 指名 StructDeclaration",
            "public struct Point { public int X; }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 StructDeclaration 不是契约类型。实现请放到不导出的命名空间。");
        ExpectShape(r, "未 sealed 的 class → E160",
            "public class NotSealed { public string Name { get; init; } }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 NotSealed 不是契约类型（未 sealed）。实现请放到不导出的命名空间。");
        ExpectShape(r, "record struct → E160 理由是 record struct",
            "public record struct Box(string Name);", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Box 不是契约类型（record struct）。实现请放到不导出的命名空间。");
        ExpectShape(r, "非 sealed record → E160",
            "public record Note(string Text);", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Note 不是契约类型（未 sealed）。实现请放到不导出的命名空间。");
        ExpectShape(r, "接口带字段 → E160", "public interface IContract { int Count; }",
            PluginErrors.ContractShape, "导出命名空间 demo_plugin 里的 IContract.Count 是字段");
        ExpectShape(r, "接口带可写属性 → E160", "public interface IContract { string Name { get; set; } }",
            PluginErrors.ContractShape, "导出命名空间 demo_plugin 里的 IContract.Name 不是 get-only 属性");
        ExpectShape(r, "接口带 init 属性 → 放行(init 不算可写,与数据契约同口径)",
            "public interface IContract { string Name { get; init; } }", null, null);
        ExpectShape(r, "接口带 get-only 属性 → 放行(生成器会产出 get:名 通道)", "public interface IContract { string Name { get; } }", null, null);
        ExpectShape(r, "接口带事件 → E160(跨插件没有反向回调)", "public interface IContract { event System.Action Done; }",
            PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 IContract.Done 是事件，跨插件不支持。跨插件只有单向调用通道，没有反向回调；请改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage");
        ExpectShape(r, "接口带嵌套类 → E160 文案指名成员种类",
            "public interface IContract { sealed class Nested { } }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 IContract 里有 ClassDeclaration，接口只许字段以外的契约成员");
        ExpectShape(r, "数据契约带方法 → E160", "public sealed class Data { public void Go() { } }",
            PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Go() 是方法，实现请放到不导出的命名空间。");
        ExpectShape(r, "数据契约带构造体 → E160",
            "public sealed class Data { public Data() { } public string Name { get; init; } }",
            PluginErrors.ContractShape, "导出命名空间 demo_plugin 里的 Data 有构造体，数据契约只许自动属性");
        ExpectShape(r, "数据契约带可变字段 → E160",
            "public sealed class Data { public int Count; }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Count 不是只读字段");
        ExpectShape(r, "数据契约带只读字段 → 放行",
            "public sealed class Data { public readonly int Count; }", null, null);
        ExpectShape(r, "数据契约带 const → 放行", "public sealed class Data { public const int Max = 3; }", null, null);
        ExpectShape(r, "数据契约带表达式体属性 → E160(不是自动属性)",
            "public sealed class Data { public int Count => 3; }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Count 不是 get/init 自动属性");
        ExpectShape(r, "数据契约带手写 get 体 → E160",
            "public sealed class Data { public int Count { get { return 3; } } }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data.Count 不是 get/init 自动属性");
        ExpectShape(r, "数据契约带事件 → E160 走兜底分支",
            "public sealed class Data { public event System.Action Done; }", PluginErrors.ContractShape,
            "导出命名空间 demo_plugin 里的 Data 里有 EventFieldDeclaration，数据契约只许自动属性与只读字段");
    }

    /// <summary>导出命名空间里登记的类型:名字、命名空间、形态、全名,并按全名去重。</summary>
    private static void TypeCollection(SuiteResult r)
    {
        string source = "[assembly: Export(\"demo_plugin\")]\n"
            + "namespace demo_plugin\n{\n"
            + "    public interface IGreeter { string Greet(string who); }\n"
            + "    public enum Level { Low, High }\n"
            + "    public sealed class Data { public string Name { get; } }\n"
            + "    public sealed record Note(string Text);\n"
            + "    public delegate void Notify(string text);\n"
            + "}\n";
        DeclCheckResult check = DeclContract.CollectExports(PluginId, new[] { new DeclFile("decl.cs", source) });
        r.AddTrue("五种契约类型全部通过", check.Passed, check.ErrorCode + " " + check.Detail);
        r.AddTrue("登记到 5 个类型", check.Types.Count == 5, check.Types.Count.ToString());
        r.AddTrue("接口的形态是 Interface",
            check.Types.Any(t => t.Name == "IGreeter" && t.Kind == ContractKind.Interface),
            Describe(check.Types));
        r.AddTrue("枚举的形态是 Enum",
            check.Types.Any(t => t.Name == "Level" && t.Kind == ContractKind.Enum), Describe(check.Types));
        r.AddTrue("sealed class 的形态是 DataClass",
            check.Types.Any(t => t.Name == "Data" && t.Kind == ContractKind.DataClass), Describe(check.Types));
        r.AddTrue("sealed record 的形态是 DataRecord",
            check.Types.Any(t => t.Name == "Note" && t.Kind == ContractKind.DataRecord), Describe(check.Types));
        r.AddTrue("delegate 的形态是 Delegate",
            check.Types.Any(t => t.Name == "Notify" && t.Kind == ContractKind.Delegate), Describe(check.Types));
        r.AddTrue("全名 = 命名空间 + 类型名",
            check.Types.Any(t => t.FullName == "demo_plugin.IGreeter"), Describe(check.Types));
        r.AddTrue("导出命名空间只有 1 个",
            check.Namespaces.Count == 1 && check.Namespaces[0] == "demo_plugin", Describe(check.Namespaces));

        DeclCheckResult same = DeclContract.CollectExports(PluginId,
            new[]
            {
                new DeclFile("a.cs", "[assembly: Export(\"demo_plugin\")]\nnamespace demo_plugin { public interface IC { } }"),
                new DeclFile("b.cs", "namespace demo_plugin { public interface IC { } }"),
            });
        r.AddTrue("跨文件同名类型只登记一次", same.Types.Count == 1, same.Types.Count.ToString());
        r.AddTrue("跨文件重复标记只算一个命名空间", same.Namespaces.Count == 1, same.Namespaces.Count.ToString());

        DeclCheckResult noFiles = DeclContract.CollectExports(PluginId, Array.Empty<DeclFile>());
        r.AddTrue("包里没有 .cs → 通过", noFiles.Passed, noFiles.ErrorCode + " " + noFiles.Detail);
        r.AddTrue("没有 .cs 时不登记类型", noFiles.Types.Count == 0, noFiles.Types.Count.ToString());
    }

    /// <summary>注入文本:只留导出命名空间、剥掉标记、带上顶层 using;未导出的命名空间不进。</summary>
    private static void InjectionTexts(SuiteResult r)
    {
        string source = "using System;\n[assembly: Export(\"demo_plugin\")]\n"
            + "namespace demo_plugin { public interface IGreeter { string Greet(string who); } }\n"
            + "namespace demo_plugin.impl { public sealed class Impl { public void Run() { } } }\n"
            + "namespace other { public sealed class Hidden { } }\n";
        DeclCheckResult check = DeclContract.CollectExports(PluginId, new[] { new DeclFile("decl.cs", source) });
        r.AddTrue("单文件多命名空间 → 通过", check.Passed, check.ErrorCode + " " + check.Detail);
        r.AddTrue("注入文本 1 份", check.Texts.Count == 1, check.Texts.Count.ToString());
        if (check.Texts.Count != 1) { return; }

        string text = check.Texts[0];
        r.AddTrue("注入文本不含导出标记", !text.Contains("Export", StringComparison.Ordinal), text);
        r.AddTrue("注入文本含导出命名空间", text.Contains("namespace demo_plugin", StringComparison.Ordinal), text);
        r.AddTrue("注入文本不含实现命名空间",
            !text.Contains("demo_plugin.impl", StringComparison.Ordinal), text);
        r.AddTrue("注入文本不含第三方命名空间", !text.Contains("namespace other", StringComparison.Ordinal), text);
        r.AddTrue("注入文本带上顶层 using", text.Contains("using System;", StringComparison.Ordinal), text);
        r.AddTrue("注入文本不含实现类名 Impl", !text.Contains("Impl", StringComparison.Ordinal), text);

        r.AddTrue("声明命名空间收集到 3 个", check.DeclaredNamespaces.Count == 3,
            string.Join(",", check.DeclaredNamespaces));
        r.AddTrue("声明命名空间含未导出的实现命名空间",
            check.DeclaredNamespaces.Contains("demo_plugin.impl", StringComparer.Ordinal),
            string.Join(",", check.DeclaredNamespaces));

        DeclCheckResult onlyImpl = DeclContract.CollectExports(PluginId,
            new[] { new DeclFile("impl.cs", "namespace elsewhere { public sealed class X { public int A { get; init; } } }") });
        r.AddTrue("只有非契约命名空间 → 通过", onlyImpl.Passed, onlyImpl.ErrorCode + " " + onlyImpl.Detail);
        r.AddTrue("没有导出命名空间时不产注入文本", onlyImpl.Texts.Count == 0, onlyImpl.Texts.Count.ToString());

        DeclCheckResult noMarkerFile = DeclContract.CollectExports(PluginId,
            new[]
            {
                new DeclFile("a.cs", "[assembly: Export(\"demo_plugin\")]\nnamespace demo_plugin { public interface IC { } }"),
                new DeclFile("b.cs", "namespace demo_plugin.impl { public sealed class Impl { public void Run() { } } }"),
            });
        r.AddTrue("没有标记的文件不参与注入", noMarkerFile.Texts.Count == 1, noMarkerFile.Texts.Count.ToString());
        r.AddTrue("没有标记的文件仍算在声明命名空间里",
            noMarkerFile.DeclaredNamespaces.Contains("demo_plugin.impl", StringComparer.Ordinal),
            string.Join(",", noMarkerFile.DeclaredNamespaces));
    }

    /// <summary>注入清单:按 requires 顺序,前置没导出就跳过,前置物理关闭则整包等待。</summary>
    private static void ResolveCases(SuiteResult r)
    {
        PluginManifest consumer = Manifest("consumer");

        DeclInjection none = DeclContract.Resolve(consumer, Array.Empty<DeclProvider>());
        r.AddTrue("无 requires → Ready", none.Ready);
        r.AddTrue("无 requires → 无注入文本", none.DeclTexts.Count == 0, none.DeclTexts.Count.ToString());
        r.AddTrue("无 requires → 无 using 提示", none.Usings.Count == 0, none.Usings.Count.ToString());
        r.AddTrue("可编译时状态文案是空串", none.StatusText.Length == 0, none.StatusText);
        r.AddTrue("可编译时没有挡路的插件", none.BlockedPluginId is null, none.BlockedPluginId ?? "(null)");

        PluginManifest withUpstream = Manifest("consumer", Upstream("upstream", ">=1.0.0"));
        DeclInjection missing = DeclContract.Resolve(withUpstream, Array.Empty<DeclProvider>());
        r.AddTrue("前置没提供者 → 跳过注入,不挡编译", missing.Ready);
        r.AddTrue("前置没提供者 → 无注入文本", missing.DeclTexts.Count == 0, missing.DeclTexts.Count.ToString());

        DeclProvider emptyTexts = new("upstream", Array.Empty<string>(), new[] { "upstream.api" }, true);
        DeclInjection blank = DeclContract.Resolve(withUpstream, new[] { emptyTexts });
        r.AddTrue("前置没有导出 → 跳过注入", blank.Ready);
        r.AddTrue("前置没有导出 → 不产 using", blank.Usings.Count == 0, blank.Usings.Count.ToString());

        DeclProvider provider = new("upstream", new[] { "namespace upstream.api { }" }, new[] { "upstream.api" }, true);
        DeclInjection ok = DeclContract.Resolve(withUpstream, new[] { provider });
        r.AddTrue("正常前置 → Ready", ok.Ready);
        r.AddTrue("正常前置 → 注入 1 份文本", ok.DeclTexts.Count == 1, ok.DeclTexts.Count.ToString());
        r.AddTrue("正常前置 → 注入文本原样", ok.DeclTexts.Count == 1 && ok.DeclTexts[0] == "namespace upstream.api { }",
            ok.DeclTexts.Count == 0 ? "(空)" : ok.DeclTexts[0]);
        r.AddTrue("正常前置 → 提示 1 条 using", ok.Usings.Count == 1, ok.Usings.Count.ToString());
        r.AddTrue("using 提示形如 using 命名空间;",
            ok.Usings.Count == 1 && ok.Usings[0] == "using upstream.api;",
            ok.Usings.Count == 0 ? "(空)" : ok.Usings[0]);

        DeclProvider closed = new("upstream", new[] { "namespace upstream.api { }" }, new[] { "upstream.api" }, false);
        DeclInjection blocked = DeclContract.Resolve(withUpstream, new[] { closed });
        r.AddTrue("前置物理关闭 → 不可编译", !blocked.Ready);
        r.AddTrue("前置物理关闭 → 挡路 id 是前置", blocked.BlockedPluginId == "upstream",
            blocked.BlockedPluginId ?? "(null)");
        r.AddTrue("前置物理关闭 → 状态文案逐字",
            blocked.StatusText == "临时禁用：上游已关闭 upstream", blocked.StatusText);
        r.AddTrue("前置物理关闭 → 不注入文本", blocked.DeclTexts.Count == 0, blocked.DeclTexts.Count.ToString());

        PluginManifest two = Manifest("consumer", Upstream("a_upstream", ">=1.0.0"), Upstream("b_upstream", ">=1.0.0"));
        DeclProvider first = new("a_upstream", new[] { "namespace a_upstream.api { }" }, new[] { "a_upstream.api" }, true);
        DeclProvider second = new("b_upstream", new[] { "namespace b_upstream.api { }" }, new[] { "b_upstream.api" }, true);
        DeclInjection ordered = DeclContract.Resolve(two, new[] { second, first });
        r.AddTrue("两个前置 → 注入 2 份", ordered.DeclTexts.Count == 2, ordered.DeclTexts.Count.ToString());
        r.AddTrue("注入顺序跟 requires 走,不跟提供者顺序",
            ordered.DeclTexts.Count == 2 && ordered.DeclTexts[0] == "namespace a_upstream.api { }",
            ordered.DeclTexts.Count == 0 ? "(空)" : ordered.DeclTexts[0]);
        r.AddTrue("两个前置 → 2 条 using", ordered.Usings.Count == 2, ordered.Usings.Count.ToString());

        DeclProvider shared = new("a_upstream",
            new[] { "namespace shared.api { }", "namespace a_upstream.api { }" },
            new[] { "shared.api", "a_upstream.api" }, true);
        DeclProvider sharedToo = new("b_upstream",
            new[] { "namespace shared.api { }" }, new[] { "shared.api" }, true);
        DeclInjection deduped = DeclContract.Resolve(two, new[] { shared, sharedToo });
        r.AddTrue("同名命名空间只提示一次 using",
            deduped.Usings.Count(u => u == "using shared.api;") == 1,
            string.Join(" | ", deduped.Usings));

        PluginManifest blockedLater = Manifest("consumer", Upstream("a_upstream", ">=1.0.0"), Upstream("off_upstream", ">=1.0.0"));
        DeclProvider off = new("off_upstream", new[] { "namespace off_upstream.api { }" }, new[] { "off_upstream.api" }, false);
        DeclInjection later = DeclContract.Resolve(blockedLater, new[] { first, off });
        r.AddTrue("第二个前置关闭同样整包等待", !later.Ready);
        r.AddTrue("第二个前置关闭时报它", later.BlockedPluginId == "off_upstream", later.BlockedPluginId ?? "(null)");
    }

    /// <summary>消费者 using 校验:用了没导出的 E160,用了没在 requires 声明的 E161,别名与 static 跳过。</summary>
    private static void ConsumerUsings(SuiteResult r)
    {
        PluginManifest consumer = Manifest("consumer");
        DeclProvider provider = new("upstream", new[] { "namespace upstream.api { }" }, new[] { "upstream.api" }, true)
        {
            Declared = new[] { "upstream.api", "upstream.impl" },
        };

        CompilationUnitSyntax ok = Root("using upstream.api;\nnamespace consumer { }");
        DeclViolation? okViolation = DeclContract.CheckConsumerUsings(ok, Manifest("consumer", Upstream("upstream", ">=1.0.0")), new[] { provider });
        r.AddTrue("用了已声明前置的导出命名空间 → null(通过)", okViolation is null, okViolation?.Detail ?? "(null)");

        DeclViolation? undeclared = DeclContract.CheckConsumerUsings(ok, consumer, new[] { provider });
        r.AddTrue("用了前置导出但没在 requires 声明 → E161",
            undeclared?.ErrorCode == PluginErrors.UsingUndeclared, undeclared?.ErrorCode ?? "(null)");
        r.AddTrue("E161 文案逐字", undeclared?.Detail == "using upstream.api 但 requires 里没有 upstream",
            undeclared?.Detail ?? "(null)");

        CompilationUnitSyntax hidden = Root("using upstream.impl;\nnamespace consumer { }");
        DeclViolation? hiddenViolation = DeclContract.CheckConsumerUsings(
            hidden, Manifest("consumer", Upstream("upstream", ">=1.0.0")), new[] { provider });
        r.AddTrue("用了前置没导出的命名空间 → E160",
            hiddenViolation?.ErrorCode == PluginErrors.ContractShape, hiddenViolation?.ErrorCode ?? "(null)");
        r.AddTrue("E160 文案逐字",
            hiddenViolation?.Detail == "消费者 using 了前置没导出的命名空间 upstream.impl：契约请放进导出命名空间里",
            hiddenViolation?.Detail ?? "(null)");

        DeclViolation? hiddenNoRequires = DeclContract.CheckConsumerUsings(hidden, consumer, new[] { provider });
        r.AddTrue("没声明 requires 也先报 E160(未导出优先于未声明)",
            hiddenNoRequires?.ErrorCode == PluginErrors.ContractShape, hiddenNoRequires?.ErrorCode ?? "(null)");

        CompilationUnitSyntax staticUsing = Root("using static upstream.api.Helper;\nnamespace consumer { }");
        DeclViolation? staticViolation = DeclContract.CheckConsumerUsings(
            staticUsing, consumer, new[] { provider });
        r.AddTrue("using static 不构成跨插件引用 → 跳过", staticViolation is null, staticViolation?.Detail ?? "(null)");

        CompilationUnitSyntax alias = Root("using Alias = upstream.api;\nnamespace consumer { }");
        DeclViolation? aliasViolation = DeclContract.CheckConsumerUsings(alias, consumer, new[] { provider });
        r.AddTrue("using 别名 → 跳过", aliasViolation is null, aliasViolation?.Detail ?? "(null)");

        CompilationUnitSyntax systemOnly = Root("using System;\nnamespace consumer { }");
        DeclViolation? systemViolation = DeclContract.CheckConsumerUsings(systemOnly, consumer, new[] { provider });
        r.AddTrue("普通 using 与前置无关 → 跳过", systemViolation is null, systemViolation?.Detail ?? "(null)");

        DeclViolation? noProviders = DeclContract.CheckConsumerUsings(ok, consumer, Array.Empty<DeclProvider>());
        r.AddTrue("没有前置时任何 using 都放行", noProviders is null, noProviders?.Detail ?? "(null)");

        CompilationUnitSyntax global = Root("global using upstream.api;\nnamespace consumer { }");
        DeclViolation? globalViolation = DeclContract.CheckConsumerUsings(global, consumer, new[] { provider });
        r.AddTrue("global using 也纳入校验", globalViolation?.ErrorCode == PluginErrors.UsingUndeclared,
            globalViolation?.ErrorCode ?? "(null)");
    }

    /// <summary>
    /// 一个标记都没有的分支。方案 02:160 要求「id 命名空间里只放契约类型」报 E122;
    /// 纯执行插件里的 sealed 实现类带方法,形态检查当场否决,所以不算契约,走放行路径。
    /// </summary>
    private static void Markerless(SuiteResult r)
    {
        DeclCheckResult pureImpl = DeclContract.CollectExports(PluginId,
            new[] { new DeclFile("impl.cs", "namespace demo_plugin { public sealed class Impl { public void Run() { } } }") });
        r.AddTrue("无标记的纯执行插件(sealed class 带方法) → 通过(不算契约形状)",
            pureImpl.Passed, pureImpl.ErrorCode + " " + pureImpl.Detail);

        DeclCheckResult nonSealedImpl = DeclContract.CollectExports(PluginId,
            new[] { new DeclFile("impl.cs", "namespace demo_plugin { public class Impl { public void Run() { } } }") });
        r.AddTrue("无标记 + 非 sealed 实现类 → 通过(形态检查当场放过)",
            nonSealedImpl.Passed, nonSealedImpl.ErrorCode + " " + nonSealedImpl.Detail);

        DeclCheckResult elsewhereOnly = DeclContract.CollectExports(PluginId,
            new[] { new DeclFile("impl.cs", "namespace demo_plugin.impl { public interface IC { } }") });
        r.AddTrue("无标记 + 第一段是 id 的子命名空间里全是契约类型 → E122(方案 02:160)",
            elsewhereOnly.ErrorCode == PluginErrors.DeclApiMismatch,
            elsewhereOnly.ErrorCode + " " + elsewhereOnly.Detail);
        r.AddTrue("无标记缺标记的文案逐字",
            elsewhereOnly.Detail == "decl 里没有任何导出标记：demo_plugin.impl 里只放了契约类型，缺 [assembly: Export(\"demo_plugin.impl\")]",
            elsewhereOnly.Detail);

        DeclCheckResult emptySource = DeclContract.CollectExports(PluginId, new[] { new DeclFile("empty.cs", string.Empty) });
        r.AddTrue("空源码 → 通过", emptySource.Passed, emptySource.ErrorCode + " " + emptySource.Detail);
        r.AddTrue("空源码不登记类型", emptySource.Types.Count == 0, emptySource.Types.Count.ToString());
    }

    /// <summary>构造一份导出命名空间下的单类型源码并断言 CheckContractOnly 的结果。</summary>
    private static void ExpectShape(SuiteResult r, string name, string body, string? expectedCode, string? expectedDetail)
    {
        CompilationUnitSyntax root = Root("namespace demo_plugin { " + body + " }");
        DeclViolation? violation = DeclContract.CheckContractOnly(root, new[] { "demo_plugin" });
        bool codeOk = violation?.ErrorCode == expectedCode; // 错误码是否命中(都为 null 也算命中)
        bool detailOk = expectedDetail is null || violation?.Detail == expectedDetail; // 文案是否逐字命中
        r.AddTrue(name, codeOk, violation is null ? "(通过)" : violation.ErrorCode + " " + violation.Detail);
        if (expectedDetail is not null)
        {
            r.AddTrue(name + " 文案逐字", detailOk, "实际：" + (violation?.Detail ?? "(null)") + " 期望：" + expectedDetail);
        }
    }

    /// <summary>把类型表折成一行,断言失败时能看见实际内容。</summary>
    private static string Describe(IReadOnlyList<DeclType> types)
    {
        return string.Join(",", types.Select(t => t.Name + ":" + t.Kind));
    }

    /// <summary>把命名空间表折成一行,断言失败时能看见实际内容。</summary>
    private static string Describe(IReadOnlyList<string> spaces)
    {
        return string.Join(",", spaces);
    }

    /// <summary>把一段源码解析成编译单元根。</summary>
    private static CompilationUnitSyntax Root(string text)
    {
        return CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Latest))
            .GetCompilationUnitRoot();
    }

    /// <summary>造一条 requires 片段。</summary>
    private static string Upstream(string id, string version)
    {
        return "{\"id\":\"" + id + "\",\"version\":\"" + version + "\"}";
    }

    /// <summary>造一份合法清单,requires 由调用方给片段。</summary>
    private static PluginManifest Manifest(string id, params string[] requires)
    {
        string json = "{\"name\":\"套件用例\",\"id\":\"" + id + "\",\"version\":\"1.0.0\","
            + "\"description\":\"契约用例\",\"zxm\":\">=0.5.0\",\"loader\":[1],"
            + "\"requires\":[" + string.Join(",", requires) + "],"
            + "\"files\":[{\"path\":\"main.cs\"}]}";
        PluginManifest? manifest = PluginManifest.TryParse(json, out string code, out string detail);
        if (manifest is null)
        {
            throw new InvalidOperationException("清单构造失败：" + code + " " + detail);
        }

        return manifest;
    }
}
