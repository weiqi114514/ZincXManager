using System; // Array、StringComparison
using System.Collections.Generic; // List
using System.Linq; // Where、Any
using System.Threading.Tasks; // Task
using Microsoft.CodeAnalysis; // DiagnosticSeverity、SyntaxTree
using Microsoft.CodeAnalysis.CSharp; // CSharpCompilation、CSharpSyntaxTree、CSharpCompilationOptions
using ZincXManagerServer.Plugins; // DeclContract、DeclFile、DeclProvider、PluginManifest

namespace ZincXManagerTests;

/// <summary>
/// 套件 36:decl 契约。四条规则的判定、符号可见性注入产物、上游物理关闭的等待文案，
/// 外加 3000 行与特性 / 嵌套类型 / 泛型方法三类边界。
/// </summary>
public static class DeclContractSuite
{
    /// <summary>跑一遍，结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "37 decl 契约(四条规则 + 注入产物)" };
        results.Add(r);
        try
        {
            LegalDecl(r);
            MethodBodyRejected(r);
            MutableStaticRejected(r);
            TypeCountBoundary(r);
            MemberCountBoundary(r);
            SymbolVisibility(r);
            UpstreamClosed(r);
            LongDecl(r);
            AttributeNestedAndGeneric(r);
            ShapeAndParseRejects(r);
        }
        catch (Exception ex)
        {
            r.Fatal = "套件异常：" + ex;
        }

        return Task.CompletedTask;
    }

    /// <summary>验收基线:interface + sealed class + enum + namespace 全过。</summary>
    private static void LegalDecl(SuiteResult r)
    {
        const string text = """
            using System;
            namespace QqBot;
            public interface IGreeter
            {
                string Greet();
            }

            [ZxmService("qqbot")]
            public sealed class Greeter
            {
                public int Count { get; set; }
                public string Name { get; set; } = "";
            }

            public enum Level
            {
                Low,
                High
            }
            """;
        DeclCheckResult result = DeclContract.Check(new[] { PackDecl(text) });
        r.AddTrue("合法 decl：通过", result.Passed, result.ErrorCode + " " + result.Detail);
        r.AddTrue("合法 decl：三个类型", result.Types.Count == 3, "Types=" + result.Types.Count);
        r.AddTrue("合法 decl：命名空间 QqBot", result.Namespaces.Contains("QqBot"), string.Join(",", result.Namespaces));
        r.AddTrue("合法 decl：IGreeter 归 interface", result.Types.Any(x => x.FullName == "QqBot.IGreeter" && x.IsInterface), Shape(result));
        r.Note("[实测] 合法 decl 类型表：" + Shape(result));
    }

    /// <summary>验收 1:sealed class 里有方法体 → E120。</summary>
    private static void MethodBodyRejected(SuiteResult r)
    {
        const string text = """
            namespace QqBot;
            public sealed class Greeter
            {
                public string Greet() => "hi";
            }
            """;
        DeclCheckResult result = DeclContract.Check(new[] { PackDecl(text) });
        r.AddTrue("方法体：错误码 E120", result.ErrorCode == PluginErrors.DeclInvalid, result.ErrorCode);
        r.AddTrue("方法体：说明里有方法名", result.Detail.Contains("Greet", StringComparison.Ordinal), result.Detail);
        r.Note("[实测] 方法体被拒的 decl 片段：public sealed class Greeter { public string Greet() => \"hi\"; }");
        r.Note("[实测] 方法体错误串：" + result.Detail);
    }

    /// <summary>验收 2:static int _x → E120；static readonly 过。</summary>
    private static void MutableStaticRejected(SuiteResult r)
    {
        const string bad = """
            namespace QqBot;
            public sealed class Cache
            {
                static int _x;
            }
            """;
        DeclCheckResult rejected = DeclContract.Check(new[] { PackDecl(bad) });
        r.AddTrue("可变 static：错误码 E120", rejected.ErrorCode == PluginErrors.DeclInvalid, rejected.ErrorCode);
        r.AddTrue("可变 static：说明里有字段名", rejected.Detail.Contains("_x", StringComparison.Ordinal), rejected.Detail);
        r.Note("[实测] 可变 static 的 decl 片段：static int _x;");
        r.Note("[实测] 可变 static 错误串：" + rejected.Detail);

        const string good = """
            namespace QqBot;
            public sealed class Cache
            {
                static readonly int _y = 1;
                const int _z = 2;
            }
            """;
        DeclCheckResult passed = DeclContract.Check(new[] { PackDecl(good) });
        r.AddTrue("只读 static：通过", passed.Passed, passed.ErrorCode + " " + passed.Detail);
    }

    /// <summary>验收 3:20 个类型必须过、21 个必须拒（E121）。</summary>
    private static void TypeCountBoundary(SuiteResult r)
    {
        DeclCheckResult twenty = DeclContract.Check(new[] { PackDecl(TypesSource(20)) });
        r.AddTrue("20 个类型：通过", twenty.Passed, twenty.ErrorCode + " " + twenty.Detail);
        r.AddTrue("20 个类型：数对", twenty.Types.Count == 20, "Types=" + twenty.Types.Count);

        DeclCheckResult twentyOne = DeclContract.Check(new[] { PackDecl(TypesSource(21)) });
        r.AddTrue("21 个类型：错误码 E121", twentyOne.ErrorCode == PluginErrors.DeclTooLarge, twentyOne.ErrorCode);
        r.AddTrue("21 个类型：说明里有 20", twentyOne.Detail.Contains("20", StringComparison.Ordinal), twentyOne.Detail);
        r.Note("[实测] 类型声明表(21)：" + TypesSource(21).Replace("\n", " ⏎ ", StringComparison.Ordinal));
        r.Note("[实测] 21 个类型错误串：" + twentyOne.Detail);
    }

    /// <summary>规则 ④ 的成员数：40 过、41 拒。</summary>
    private static void MemberCountBoundary(SuiteResult r)
    {
        DeclCheckResult forty = DeclContract.Check(new[] { PackDecl(MembersSource(40)) });
        r.AddTrue("40 个成员：通过", forty.Passed, forty.ErrorCode + " " + forty.Detail);
        DeclCheckResult fortyOne = DeclContract.Check(new[] { PackDecl(MembersSource(41)) });
        r.AddTrue("41 个成员：错误码 E121", fortyOne.ErrorCode == PluginErrors.DeclTooLarge, fortyOne.ErrorCode);
        r.AddTrue("41 个成员：说明里有 40", fortyOne.Detail.Contains("上限 40", StringComparison.Ordinal), fortyOne.Detail);
    }

    /// <summary>验收 4:符号可见性产物 + 真编译一遍 using QqBot。</summary>
    private static void SymbolVisibility(SuiteResult r)
    {
        const string decl = """
            namespace QqBot;
            public interface IGreeter
            {
                string Greet();
            }
            """;
        PluginManifest target = Manifest("b", "[{\"id\":\"qqbot\",\"api\":\">=1\"}]");
        var provider = new DeclProvider("qqbot", new[] { decl }, new[] { "QqBot" }, physicallyOpen: true);
        DeclInjection injection = DeclContract.Resolve(target, new[] { provider });
        r.AddTrue("注入：可以编译", injection.Ready, "Ready=" + injection.Ready);
        r.AddTrue("注入：带上前置 decl", injection.DeclTexts.Count == 1, "DeclTexts=" + injection.DeclTexts.Count);
        r.AddTrue("注入：给出 using QqBot;", injection.Usings.Contains("using QqBot;"), string.Join(" ", injection.Usings));
        r.AddTrue("注入：没有状态文案", injection.StatusText.Length == 0, injection.StatusText);

        // 真编一遍：decl 树 + B 自己的源码，B 直接 using QqBot 并实现接口
        const string consumer = """
            using QqBot;
            namespace B;
            public sealed class Greeter : IGreeter
            {
                public string Greet() => "hi";
            }
            """;
        IReadOnlyList<string> errors = Compile(new[] { decl, consumer });
        r.AddTrue("注入：using QqBot 真编译通过", errors.Count == 0, string.Join(" | ", errors.Take(3)));
        r.Note("[实测] 注入产物 Usings：" + string.Join(" ", injection.Usings));
        r.Note("[实测] B 侧真编译诊断数：" + errors.Count);
    }

    /// <summary>验收 5:前置物理关闭 → 不编译，文案逐字。</summary>
    private static void UpstreamClosed(SuiteResult r)
    {
        const string decl = """
            namespace QqBot;
            public interface IGreeter
            {
                string Greet();
            }
            """;
        PluginManifest target = Manifest("b", "[{\"id\":\"qqbot\",\"api\":\">=1\"}]");
        var provider = new DeclProvider("qqbot", new[] { decl }, new[] { "QqBot" }, physicallyOpen: false);
        DeclInjection injection = DeclContract.Resolve(target, new[] { provider });
        r.AddTrue("物理关闭：不编译", !injection.Ready, "Ready=" + injection.Ready);
        r.AddTrue("物理关闭：写出上游 id", injection.BlockedPluginId == "qqbot", injection.BlockedPluginId ?? "(null)");
        r.AddTrue("物理关闭：不注入 decl", injection.DeclTexts.Count == 0, "DeclTexts=" + injection.DeclTexts.Count);
        r.AddTrue("物理关闭：文案逐字", injection.StatusText == "等待依赖：上游已关闭 qqbot", injection.StatusText);
        r.Note("[实测] 物理关闭状态串：" + injection.StatusText);
    }

    /// <summary>边界 6:3000 行必须有确定结论——同大小 63 KB 过、超 64 KB 拒。</summary>
    private static void LongDecl(SuiteResult r)
    {
        string small = LongSource(3000, "//"); // 约 6 KB
        DeclCheckResult passed = DeclContract.Check(new[] { PackDecl(small) });
        r.AddTrue("3000 行 63KB 内：通过", passed.Passed, passed.ErrorCode + " " + passed.Detail);
        r.AddTrue("3000 行 63KB 内：行数够", CountLines(small) >= 3000, "行=" + CountLines(small));

        string big = LongSource(3000, "/// 这里是一段很长的契约说明文字，用来把 decl 推到 64 KB 以上"); // 约 180 KB
        DeclCheckResult rejected = DeclContract.Check(new[] { PackDecl(big) });
        r.AddTrue("3000 行超 64KB：错误码 E121", rejected.ErrorCode == PluginErrors.DeclTooLarge, rejected.ErrorCode);
        r.AddTrue("3000 行超 64KB：说明里有 64 KB", rejected.Detail.Contains("64 KB", StringComparison.Ordinal), rejected.Detail);
        r.Note("[实测] 3000 行小样本字节=" + passed.TotalBytes + "，大样本字节=" + rejected.TotalBytes);
        r.Note("[实测] 3000 行超限错误串：" + rejected.Detail);
    }

    /// <summary>边界 7:特性、嵌套类型、泛型方法逐条判定。</summary>
    private static void AttributeNestedAndGeneric(SuiteResult r)
    {
        DeclCheckResult zxmService = DeclContract.Check(new[] { PackDecl("public sealed class S { }\n[ZxmService(\"qqbot\")] public sealed class T { }") });
        r.AddTrue("特性 [ZxmService]：通过", zxmService.Passed, zxmService.ErrorCode + " " + zxmService.Detail);

        DeclCheckResult other = DeclContract.Check(new[] { PackDecl("[System.Serializable] public sealed class S { }") });
        r.AddTrue("特性 [System.Serializable]：E120", other.ErrorCode == PluginErrors.DeclInvalid, other.ErrorCode);
        r.AddTrue("特性 说明里有特性名", other.Detail.Contains("Serializable", StringComparison.Ordinal), other.Detail);

        DeclCheckResult nested = DeclContract.Check(new[] { PackDecl("public sealed class S { public sealed class Inner { } }") });
        r.AddTrue("嵌套类型：E120", nested.ErrorCode == PluginErrors.DeclInvalid, nested.ErrorCode);
        r.AddTrue("嵌套类型：说明里有 Inner", nested.Detail.Contains("Inner", StringComparison.Ordinal), nested.Detail);

        DeclCheckResult generic = DeclContract.Check(new[] { PackDecl("public interface IGeneric { T Echo<T>(T value); }") });
        r.AddTrue("interface 里泛型方法：通过", generic.Passed, generic.ErrorCode + " " + generic.Detail);

        DeclCheckResult genericInClass = DeclContract.Check(new[] { PackDecl("public sealed class S { T Echo<T>(T value) => value; }") });
        r.AddTrue("sealed class 里泛型方法：E120", genericInClass.ErrorCode == PluginErrors.DeclInvalid, genericInClass.ErrorCode);
        r.AddTrue("sealed class 泛型方法：说明提方法名", genericInClass.Detail.Contains("Echo", StringComparison.Ordinal), genericInClass.Detail);
    }

    /// <summary>形状与解析：非 sealed class、struct、语法错、重名、文件数超限。</summary>
    private static void ShapeAndParseRejects(SuiteResult r)
    {
        DeclCheckResult open = DeclContract.Check(new[] { PackDecl("public class S { }") });
        r.AddTrue("非 sealed class：E120", open.ErrorCode == PluginErrors.DeclInvalid, open.ErrorCode);
        r.AddTrue("非 sealed class：说明里有 sealed", open.Detail.Contains("sealed", StringComparison.Ordinal), open.Detail);

        DeclCheckResult valueType = DeclContract.Check(new[] { PackDecl("public struct Point { }") });
        r.AddTrue("顶层 struct：E120", valueType.ErrorCode == PluginErrors.DeclInvalid, valueType.ErrorCode);
        r.AddTrue("顶层 struct：说明里有 StructDeclaration", valueType.Detail.Contains("StructDeclaration", StringComparison.Ordinal), valueType.Detail);

        DeclCheckResult broken = DeclContract.Check(new[] { PackDecl("public interface IBad {") });
        r.AddTrue("语法错：E120", broken.ErrorCode == PluginErrors.DeclInvalid, broken.ErrorCode);
        r.AddTrue("语法错：说明里有不是合法 C#", broken.Detail.Contains("不是合法 C#", StringComparison.Ordinal), broken.Detail);

        DeclCheckResult duplicate = DeclContract.Check(new[] { PackDecl("public interface IDup { }\npublic interface IDup { }") });
        r.AddTrue("重名类型：E120", duplicate.ErrorCode == PluginErrors.DeclInvalid, duplicate.ErrorCode);
        r.AddTrue("重名类型：说明里有重复声明", duplicate.Detail.Contains("重复声明", StringComparison.Ordinal), duplicate.Detail);

        DeclCheckResult tooManyFiles = DeclContract.Check(new[]
        {
            new DeclFile("a.cs", "public interface IA { }"),
            new DeclFile("b.cs", "public interface IB { }"),
            new DeclFile("c.cs", "public interface IC { }"),
            new DeclFile("d.cs", "public interface ID { }")
        });
        r.AddTrue("4 个 decl 文件：E121", tooManyFiles.ErrorCode == PluginErrors.DeclTooLarge, tooManyFiles.ErrorCode);
        r.AddTrue("4 个文件：说明里有个数", tooManyFiles.Detail.Contains("4 个", StringComparison.Ordinal), tooManyFiles.Detail);
    }

    /// <summary>把一段 decl 源码包成单文件，路径固定 decl.cs（辅助方法，避免与类型名混淆）。</summary>
    private static DeclFile PackDecl(string text) => new("decl.cs", text);

    /// <summary>用编译器同一套框架引用真编一次，返回错误诊断。</summary>
    private static IReadOnlyList<string> Compile(IReadOnlyList<string> sources)
    {
        var trees = new List<SyntaxTree>(sources.Count); // 待编译语法树
        foreach (string source in sources)
        {
            trees.Add(CSharpSyntaxTree.ParseText(source));
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            "decl-visibility-probe",
            trees,
            PluginCompiler.FrameworkReferenceItems,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.GetMessage())
            .ToList();
    }

    /// <summary>造 N 个 interface，每个一行。</summary>
    private static string TypesSource(int count)
    {
        var lines = new List<string>(count); // 声明行
        for (int i = 1; i <= count; i++)
        {
            lines.Add("public interface I" + i + " { }");
        }

        return string.Join("\n", lines);
    }

    /// <summary>造一个 interface，里面 N 个只读属性。</summary>
    private static string MembersSource(int count)
    {
        var lines = new List<string>(count + 2) { "public interface IWide", "{" }; // 声明行
        for (int i = 1; i <= count; i++)
        {
            lines.Add("    int P" + i + " { get; }");
        }

        lines.Add("}");
        return string.Join("\n", lines);
    }

    /// <summary>造够 3000 行：一个 interface 加若干注释行。</summary>
    private static string LongSource(int fillerLines, string filler)
    {
        var lines = new List<string>(fillerLines + 3) { "public interface ILong", "{", "    int P1 { get; }", "}" }; // 声明行
        for (int i = 0; i < fillerLines; i++)
        {
            lines.Add(filler);
        }

        return string.Join("\n", lines);
    }

    /// <summary>数行数。</summary>
    private static int CountLines(string text) => text.Split('\n').Length;

    /// <summary>类型表拼成一行，失败时给人看。</summary>
    private static string Shape(DeclCheckResult result) => string.Join(",", result.Types.Select(x => x.FullName));

    /// <summary>造一份最小清单，requires 用传入的 JSON 数组。</summary>
    private static PluginManifest Manifest(string id, string requires)
    {
        string json = "{\"name\":\"" + id + "\",\"id\":\"" + id + "\",\"description\":\"示例\"," +
                      "\"zxm\":\">=0.0.0\",\"loader\":[1],\"provides\":{\"api\":1}," +
                      "\"requires\":" + requires + ",\"files\":[{\"path\":\"Main.cs\"}]}";
        PluginManifest? manifest = PluginManifest.TryParse(json, out string errorCode, out string detail);
        if (manifest is null)
        {
            throw new InvalidOperationException("造清单失败：" + errorCode + " " + detail);
        }

        return manifest;
    }
}
