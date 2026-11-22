using System; // StringComparison、StringSplitOptions
using System.Collections.Generic; // List
using System.Linq; // Select、ToArray
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // DependencyGraph、PluginManifest、PluginErrors

namespace ZincXManagerTests;

/// <summary>
/// 套件 34:依赖图。环 / 缺失 / 范围不符 / 同层字典序 / 自依赖 / 重复声明六路，
/// 外加一条不变式：每个输入 id 要么进 Order、要么进 Rejects。
/// </summary>
public static class DependencyGraphSuite
{
    /// <summary>跑一遍，结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "34 依赖图(拓扑序 + 拒收)" };
        results.Add(r);
        try
        {
            CycleRejectsAll(r);
            MissingDependency(r);
            RangeMismatch(r);
            RequiresOrderIrrelevant(r);
            SelfDependency(r);
            DuplicateRequirement(r);
            ChainOrderAndCoverage(r);
            CascadeAfterUpstreamRejected(r);
        }
        catch (Exception ex)
        {
            r.Fatal = "套件异常：" + ex;
        }

        return Task.CompletedTask;
    }

    /// <summary>验收 1:a → b → c → a 全拒，文案逐字。</summary>
    private static void CycleRejectsAll(SuiteResult r)
    {
        DependencyGraphResult result = DependencyGraph.Build(new[]
        {
            Man("a", Req("b")),
            Man("b", Req("c")),
            Man("c", Req("a")),
        });
        GraphReject? reject = result.RejectOf("a");
        r.AddTrue("环：Order 为空", result.Order.Count == 0, "Order.Count=" + result.Order.Count);
        r.AddTrue("环：三个都被拒", result.Rejects.Count == 3, "Rejects=" + result.Rejects.Count);
        r.AddTrue("环：a/b/c 都在 Rejects", result.IsRejected("a") && result.IsRejected("b") && result.IsRejected("c"), Ids(result));
        r.AddTrue("环：错误码 E110", reject is not null && reject.ErrorCode == PluginErrors.DependencyCycle, reject?.ErrorCode ?? "(null)");
        r.AddTrue("环：路径逐字 a → b → c → a", reject is not null && reject.Reason.Contains("拒绝加载：检测到循环依赖 a → b → c → a", StringComparison.Ordinal), reject?.Reason ?? "(null)");
        r.AddTrue("环：第二行逐字", reject is not null && reject.Reason.Contains("涉及的 3 个插件都不会被加载。请断开其中一条 requires。", StringComparison.Ordinal), reject?.Reason ?? "(null)");
        r.Note("[实测] 环原文：" + (reject?.Reason.Replace("\n", " ⏎ ", StringComparison.Ordinal) ?? "(null)"));
        r.Note("[实测] 环 Rejects：" + string.Join(" | ", result.Rejects.Select(x => x.ToString())));
    }

    /// <summary>验收 2:缺 qqbot。</summary>
    private static void MissingDependency(SuiteResult r)
    {
        DependencyGraphResult result = DependencyGraph.Build(new[]
        {
            Man("main", Req("qqbot")),
        });
        GraphReject? reject = result.RejectOf("main");
        r.AddTrue("缺失：main 被拒", reject is not null, "rejects=" + result.Rejects.Count);
        r.AddTrue("缺失：错误码 E111", reject is not null && reject.ErrorCode == PluginErrors.DependencyMissing, reject?.ErrorCode ?? "(null)");
        r.AddTrue("缺失：原因含「缺失 qqbot」", reject is not null && reject.Reason.Contains("缺失 qqbot", StringComparison.Ordinal), reject?.Reason ?? "(null)");
        r.AddTrue("缺失：Order 为空", result.Order.Count == 0, "Order.Count=" + result.Order.Count);
        r.Note("[实测] 缺失原文：" + (reject?.Reason ?? "(null)"));
    }

    /// <summary>验收 3:需要 ">=2 <3"、实际 api=1。</summary>
    private static void RangeMismatch(SuiteResult r)
    {
        DependencyGraphResult result = DependencyGraph.Build(new[]
        {
            Man("lib", "[]", api: 1),
            Man("main", ReqWith("lib", ">=2 <3")),
        });
        GraphReject? reject = result.RejectOf("main");
        r.AddTrue("范围：main 被拒", reject is not null, "rejects=" + result.Rejects.Count);
        r.AddTrue("范围：错误码 E112", reject is not null && reject.ErrorCode == PluginErrors.DependencyRange, reject?.ErrorCode ?? "(null)");
        r.AddTrue("范围：原因含需要的 >=2 <3", reject is not null && reject.Reason.Contains(">=2 <3", StringComparison.Ordinal), reject?.Reason ?? "(null)");
        r.AddTrue("范围：原因含实际的裸 1", reject is not null && reject.Reason.Contains("实际 1", StringComparison.Ordinal) && !reject.Reason.Contains("1.0.0", StringComparison.Ordinal), reject?.Reason ?? "(null)");
        r.AddTrue("范围：lib 仍可加载", result.RejectOf("lib") is null && result.Order.Contains("lib"), "Order=" + result.OrderText());
        r.Note("[实测] 范围原文：" + (reject?.Reason ?? "(null)"));
    }

    /// <summary>验收 4:打乱 requires 数组顺序，Order 不变。</summary>
    private static void RequiresOrderIrrelevant(SuiteResult r)
    {
        string[] build = { "alpha", "beta" }; // 两个无前置的插件，同层
        DependencyGraphResult first = DependencyGraph.Build(new[]
        {
            Man("delta", Req("gamma")),
            Man("gamma", ReqTwo("alpha", "beta")),
            Man(build[0], "[]"),
            Man(build[1], "[]"),
        });
        DependencyGraphResult second = DependencyGraph.Build(new[]
        {
            Man("delta", Req("gamma")),
            Man("gamma", ReqTwo("beta", "alpha")),
            Man(build[1], "[]"),
            Man(build[0], "[]"),
        });
        r.AddTrue("顺序无关：两次 Order 相同", first.OrderText() == second.OrderText(), $"第一次[{first.OrderText()}] 第二次[{second.OrderText()}]");
        r.AddTrue("顺序无关：Order 为 alpha → beta → gamma → delta", first.OrderText() == "alpha → beta → gamma → delta", first.OrderText());
        r.Note("[实测] 第一份 Order（gamma.requires = alpha,beta）：" + first.OrderText());
        r.Note("[实测] 第二份 Order（gamma.requires = beta,alpha）：" + second.OrderText());
    }

    /// <summary>验收 5 之一：自依赖 → E113。</summary>
    private static void SelfDependency(SuiteResult r)
    {
        DependencyGraphResult result = DependencyGraph.Build(new[] { Man("solo", Req("solo")) });
        GraphReject? reject = result.RejectOf("solo");
        r.AddTrue("自依赖：错误码 E113", reject is not null && reject.ErrorCode == PluginErrors.DependencySelf, reject?.ErrorCode ?? "(null)");
        r.AddTrue("自依赖：文案与门 2 同一句", reject is not null && reject.Reason == "requires 里不能依赖自己：solo", reject?.Reason ?? "(null)");
    }

    /// <summary>验收 5 之二：requires 里重复声明同一个前置 → E114。</summary>
    private static void DuplicateRequirement(SuiteResult r)
    {
        DependencyGraphResult result = DependencyGraph.Build(new[]
        {
            Man("lib", "[]", api: 1),
            Man("dup", ReqTwo("lib", "lib")),
        });
        GraphReject? reject = result.RejectOf("dup");
        r.AddTrue("重复声明：错误码 E114", reject is not null && reject.ErrorCode == PluginErrors.DependencyDuplicate, reject?.ErrorCode ?? "(null)");
        r.AddTrue("重复声明：文案与门 2 同一句", reject is not null && reject.Reason == "requires 里重复声明同一个前置：lib", reject?.Reason ?? "(null)");
    }

    /// <summary>链式顺序 + 不变式：每个 id 要么进 Order、要么进 Rejects。</summary>
    private static void ChainOrderAndCoverage(SuiteResult r)
    {
        PluginManifest[] input =
        {
            Man("a", Req("b")),
            Man("b", Req("c")),
            Man("c", "[]"),
            Man("gone", Req("nobody")),
        };
        DependencyGraphResult result = DependencyGraph.Build(input);
        r.AddTrue("链：Order 为 c → b → a", result.OrderText() == "c → b → a", result.OrderText());
        r.AddTrue("覆盖：Order + Rejects 等于输入个数", result.Order.Count + result.Rejects.Count == input.Length, $"Order={result.Order.Count} Rejects={result.Rejects.Count} 输入={input.Length}");
        r.AddTrue("覆盖：没被拒的都在 Order 里", result.Order.Count == 3, "Order.Count=" + result.Order.Count);
    }

    /// <summary>上游被拒时下游跟着被拒，且沿用上游错误码。</summary>
    private static void CascadeAfterUpstreamRejected(SuiteResult r)
    {
        DependencyGraphResult result = DependencyGraph.Build(new[]
        {
            Man("app", Req("main")),
            Man("main", Req("qqbot")),
        });
        GraphReject? app = result.RejectOf("app");
        r.AddTrue("级联：app 被拒", app is not null, "rejects=" + result.Rejects.Count);
        r.AddTrue("级联：沿用上游 E111", app is not null && app.ErrorCode == PluginErrors.DependencyMissing, app?.ErrorCode ?? "(null)");
        r.AddTrue("级联：原因写出上游 id", app is not null && app.Reason.Contains("上游不可用：main", StringComparison.Ordinal), app?.Reason ?? "(null)");
        r.AddTrue("级联：Order 为空", result.Order.Count == 0, result.OrderText());
    }

    /// <summary>拼一条 requires 元素，api 缺省 >=0.0.0。</summary>
    private static string ReqElement(string id, string api = ">=0.0.0") => $"{{\"id\":\"{id}\",\"api\":\"{api}\"}}";

    /// <summary>拼一个单元素 requires 数组，可带 api 范围。</summary>
    private static string ReqWith(string id, string api) => "[" + ReqElement(id, api) + "]";

    /// <summary>拼一个两元素 requires 数组，顺序就是数组顺序。</summary>
    private static string ReqTwo(string first, string second) => "[" + ReqElement(first) + "," + ReqElement(second) + "]";

    /// <summary>拼 requires 数组，元素按调用顺序。</summary>
    private static string Req(params string[] ids)
    {
        string[] elements = new string[ids.Length]; // 要拼进去的元素
        for (int i = 0; i < ids.Length; i++) elements[i] = ReqElement(ids[i]);
        return "[" + string.Join(",", elements) + "]";
    }

    /// <summary>用清单 JSON 造一个过门形态的 PluginManifest，尽力而为，解析失败直接抛。</summary>
    private static PluginManifest Man(string id, string requires, int api = 0)
    {
        string json = "{\"name\":\"" + id + "\",\"id\":\"" + id + "\",\"description\":\"示例\"," +
                      "\"zxm\":\">=0.0.0\",\"loader\":[1],\"provides\":{\"api\":" + api + "}," +
                      "\"requires\":" + requires + ",\"files\":[{\"path\":\"Main.cs\"}]}";
        PluginManifest? manifest = PluginManifest.TryParse(json, out string errorCode, out string detail);
        if (manifest is null) throw new InvalidOperationException("造清单失败：" + errorCode + " " + detail);
        return manifest;
    }

    /// <summary>把被拒 id 拼成一行，失败时给人看。</summary>
    private static string Ids(DependencyGraphResult result) => string.Join(",", result.Rejects.Select(x => x.Id));
}
