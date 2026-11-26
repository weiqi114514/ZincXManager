using System; // Guid、Environment、StringComparison、Action
using System.Collections.Generic; // List
using System.IO; // Path、Directory、File、TextWriter、StringWriter
using System.Text; // UTF8Encoding、Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginRegistry、PluginManifest、DependencyGraph、GraphReject、DependencyGraphResult、PluginState、PluginStateKind、PluginErrors
using ZincXManagerShared.Logging; // Logger、LogLevel

namespace ZincXManagerTests;

/// <summary>
/// 套件 38:插件注册表。空目录、坏包、依赖顺序、停止、重复启动、依赖图拒收、id 占用、等待前置八组端到端用例。
/// 插件包用临时目录里的真实源码构造，走完整门禁 → 编译 → 装配 → Enter 链路。
/// </summary>
public static class PluginRegistrySuite
{
    private const string MarkerVariable = "ZXM_TEST_MARKER"; // 插件把 Enter/Exit 写进这个文件

    /// <summary>跑一遍，结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "38 插件注册表(发现 + 依赖图 + 启动顺序 + 停止)" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-registry-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            string marker = Path.Combine(root, "marker.txt");
            Environment.SetEnvironmentVariable(MarkerVariable, marker);

            EmptyRoot(r, Path.Combine(root, "absent"));
            BrokenPackage(r, root);
            DependencyOrder(r, root, marker);
            RepeatedStart(r, root, marker);
            GraphRejectsInMemory(r);
            CycleEndToEnd(r, root);
            ReservedIdCollision(r, root, marker);
            WaitingDeps(r, root, marker);
            ProductionProxyWiring(r, root, marker);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.Message;
            r.Note("[异常] " + ex);
            r.Add("套件 38 没有异常跑完", false, ex.GetType().Name + "：" + ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MarkerVariable, null);
            try { PluginRegistry.Stop(); } catch (Exception ex) { r.Note("[清理] Stop 抛异常：" + ex.Message); }
            TryDelete(root);
        }

        return Task.CompletedTask;
    }

    /// <summary>① plugins 目录不存在：不抛、不建目录、Host 数为 0。</summary>
    private static void EmptyRoot(SuiteResult r, string pluginRoot)
    {
        bool started;
        try
        {
            started = PluginRegistry.StartAt(pluginRoot);
            r.Add("空目录：StartAt 不抛异常", true, pluginRoot);
        }
        catch (Exception ex)
        {
            r.Add("空目录：StartAt 不抛异常", false, ex.GetType().Name + "：" + ex.Message);
            started = false;
        }

        r.Add("空目录：StartAt 返回 true（按空目录处理成功）", started, "返回 " + started);
        r.Add("空目录：Host 数为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("空目录：不创建目录", !Directory.Exists(pluginRoot), Directory.Exists(pluginRoot) ? "目录被创建了" : "目录仍不存在");
        r.Add("空目录：StartOrder 为空", PluginRegistry.StartOrder.Count == 0, "实际 " + PluginRegistry.StartOrder.Count);

        PluginRegistry.Stop();
        r.Add("空目录：Stop 后 Host 数仍为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
    }

    /// <summary>② 单个坏包（内容是文本不是 zip）：Rejected + E101，且带 id。</summary>
    private static void BrokenPackage(SuiteResult r, string root)
    {
        string pluginRoot = Path.Combine(root, "broken-root");
        Directory.CreateDirectory(pluginRoot);
        File.WriteAllText(Path.Combine(pluginRoot, "broken.zip"), "这不是 zip 包", new UTF8Encoding(false));

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("坏包：StartAt 返回 true（拒绝在包级别而不是启动失败）", started, "返回 " + started);
        r.Add("坏包：Host 数为 0（没有插件进入）", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);

        PluginState? state = FindState("broken");
        r.Add("坏包：States 里有一条 id=broken 的结果", state is not null, state is null ? "没找到" : state.Describe());
        r.Add("坏包：错误码是 E101", state is not null && state.ErrorCode == PluginErrors.PackageBroken, state?.ErrorCode ?? "null");
        r.Add("坏包：状态是 Rejected", state is not null && state.Kind == PluginStateKind.Rejected, state?.Kind.ToString() ?? "null");
        r.Add("坏包：文案是「未通过检查：E101」", state is not null && state.Describe().StartsWith("未通过检查：E101", StringComparison.Ordinal),
            state?.Describe() ?? "null");
        r.Note("[实测] 坏包 " + (state?.Describe() ?? "null") + " / " + (state?.Detail ?? "null"));

        PluginRegistry.Stop();
    }

    /// <summary>③ B requires A：启动顺序 A 先 B；④ Stop 后 Host 为 0 且 Exit 各一次、逆序。</summary>
    private static void DependencyOrder(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "order-root");
        WritePlugin(pluginRoot, "alpha", "alpha", requires: null, version: "1.0.0");
        WritePlugin(pluginRoot, "beta", "beta", requires: """[ { "id": "alpha", "version": ">=1.0.0" } ]""", version: "1.0.0");
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("依赖顺序：StartAt 返回 true", started, "返回 " + started);
        r.Add("依赖顺序：两个插件都运行", PluginRegistry.Hosts.Count == 2, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("依赖顺序：全部 Running", AllRunning(), DescribeAll());
        r.Add("依赖顺序：alpha 先于 beta", SequenceIsAlphaFirst(), "实际 " + string.Join(" → ", PluginRegistry.StartOrder));

        List<string> lines = ReadLines(marker);
        int enterAlpha = IndexOf(lines, "enter alpha");
        int enterBeta = IndexOf(lines, "enter beta");
        r.Add("依赖顺序：alpha 的 Enter 先写进标记文件", enterAlpha >= 0 && enterBeta > enterAlpha,
            string.Join(" | ", lines));
        r.Note("[实测] 启动顺序 " + string.Join(" → ", PluginRegistry.StartOrder) + "；标记行 " + string.Join(" | ", lines));

        PluginRegistry.Stop();
        r.Add("停止：Host 数为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("停止：StartOrder 清空", PluginRegistry.StartOrder.Count == 0, "实际 " + PluginRegistry.StartOrder.Count);
        r.Add("停止：连状态表一起清空", PluginRegistry.States.Count == 0, "实际 " + PluginRegistry.States.Count);

        List<string> afterStop = ReadLines(marker);
        r.Add("停止：每个插件 Exit 各调用一次",
            CountOf(afterStop, "exit alpha") == 1 && CountOf(afterStop, "exit beta") == 1,
            string.Join(" | ", afterStop));
        r.Add("停止：逆序退出（beta 先写）", IndexOf(afterStop, "exit beta") < IndexOf(afterStop, "exit alpha"),
            string.Join(" | ", afterStop));
        r.Note("[实测] 停止后标记行 " + string.Join(" | ", afterStop));
    }

    /// <summary>⑤ 重复 Start 不重复加载：第二次返回 false，Host 数与 Enter 次数不变；Stop 之后可再启动。</summary>
    private static void RepeatedStart(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "again-root");
        WritePlugin(pluginRoot, "alpha", "alpha", requires: null, version: "1.0.0");
        if (File.Exists(marker)) File.Delete(marker);

        bool first = PluginRegistry.StartAt(pluginRoot);
        r.Add("重复启动：第一次返回 true", first, "返回 " + first);
        r.Add("重复启动：第一次进入 1 个", PluginRegistry.Hosts.Count == 1, "实际 " + PluginRegistry.Hosts.Count);

        bool second = PluginRegistry.StartAt(pluginRoot);
        r.Add("重复启动：第二次返回 false", !second, "返回 " + second);
        r.Add("重复启动：Host 数仍是 1", PluginRegistry.Hosts.Count == 1, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("重复启动：Enter 仍只有 1 次", CountOf(ReadLines(marker), "enter alpha") == 1, string.Join(" | ", ReadLines(marker)));

        PluginRegistry.Stop();
        bool third = PluginRegistry.StartAt(pluginRoot);
        r.Add("重复启动：Stop 之后能重新启动", third && PluginRegistry.Hosts.Count == 1,
            "返回 " + third + "，Host 数 " + PluginRegistry.Hosts.Count);
        PluginRegistry.Stop();
    }

    /// <summary>⑥ 依赖图五种拒收：自依赖、重复声明、缺前置、版本不符、环（含上游被拒沿用错误码）。</summary>
    private static void GraphRejectsInMemory(SuiteResult r)
    {
        // 自依赖：requires 里点了自己
        PluginManifest self = ParseManifest("selfdep", "1.0.0", """[ { "id": "selfdep", "version": ">=1.0.0" } ]""");
        DependencyGraphResult selfResult = DependencyGraph.Build(new[] { self });
        GraphReject? selfReject = selfResult.RejectOf("selfdep");
        r.Add("依赖图：自依赖判 E113", selfReject is not null && selfReject.ErrorCode == PluginErrors.DependencySelf,
            selfReject?.ToString() ?? "没有被拒");
        r.Add("依赖图：自依赖文案是「requires 里不能依赖自己：selfdep」",
            selfReject is not null && string.Equals(selfReject.Reason, "requires 里不能依赖自己：selfdep", StringComparison.Ordinal),
            selfReject?.Reason ?? "null");

        // 重复声明：同一个前置写两次
        PluginManifest duplicate = ParseManifest("dupreq", "1.0.0",
            """[ { "id": "alpha", "version": ">=1.0.0" }, { "id": "alpha", "version": ">=1.0.0" } ]""");
        PluginManifest alphaOnce = ParseManifest("alpha", "1.0.0", "[]");
        DependencyGraphResult duplicateResult = DependencyGraph.Build(new[] { duplicate, alphaOnce });
        GraphReject? duplicateReject = duplicateResult.RejectOf("dupreq");
        r.Add("依赖图：重复声明判 E114", duplicateReject is not null && duplicateReject.ErrorCode == PluginErrors.DependencyDuplicate,
            duplicateReject?.ToString() ?? "没有被拒");
        r.Add("依赖图：重复声明文案是「requires 里重复声明同一个前置：alpha」",
            duplicateReject is not null && string.Equals(duplicateReject.Reason, "requires 里重复声明同一个前置：alpha", StringComparison.Ordinal),
            duplicateReject?.Reason ?? "null");

        // 缺前置：requires 指向包里不存在的 id
        PluginManifest missing = ParseManifest("needghost", "1.0.0", """[ { "id": "ghost", "version": ">=1.0.0" } ]""");
        DependencyGraphResult missingResult = DependencyGraph.Build(new[] { missing });
        GraphReject? missingReject = missingResult.RejectOf("needghost");
        r.Add("依赖图：缺前置判 E111", missingReject is not null && missingReject.ErrorCode == PluginErrors.DependencyMissing,
            missingReject?.ToString() ?? "没有被拒");
        r.Add("依赖图：缺前置文案是「缺前置 ghost」",
            missingReject is not null && string.Equals(missingReject.Reason, "缺前置 ghost", StringComparison.Ordinal),
            missingReject?.Reason ?? "null");

        // 版本不符：比较的是前置清单里的 version 字段
        PluginManifest lowAlpha = ParseManifest("alpha", "1.0.0", "[]");
        PluginManifest wantsTwo = ParseManifest("wantstwo", "1.0.0", """[ { "id": "alpha", "version": ">=2.0.0" } ]""");
        DependencyGraphResult rangeResult = DependencyGraph.Build(new[] { lowAlpha, wantsTwo });
        GraphReject? rangeReject = rangeResult.RejectOf("wantstwo");
        r.Add("依赖图：版本不符判 E112", rangeReject is not null && rangeReject.ErrorCode == PluginErrors.DependencyRange,
            rangeReject?.ToString() ?? "没有被拒");
        r.Add("依赖图：版本不符文案带上双方版本与要求",
            rangeReject is not null && string.Equals(rangeReject.Reason, "前置 alpha 版本 1.0.0，要求 >=2.0.0", StringComparison.Ordinal),
            rangeReject?.Reason ?? "null");

        // 环：a → b → a，文案按方案逐字两行
        PluginManifest cycleA = ParseManifest("a", "1.0.0", """[ { "id": "b", "version": ">=1.0.0" } ]""");
        PluginManifest cycleB = ParseManifest("b", "1.0.0", """[ { "id": "a", "version": ">=1.0.0" } ]""");
        DependencyGraphResult cycleResult = DependencyGraph.Build(new[] { cycleA, cycleB });
        GraphReject? cycleReject = cycleResult.RejectOf("a");
        r.Add("依赖图：环判 E110", cycleReject is not null && cycleReject.ErrorCode == PluginErrors.DependencyCycle,
            cycleReject?.ToString() ?? "没有被拒");
        r.Add("依赖图：环文案是两行且带完整链路",
            cycleReject is not null
            && cycleReject.Reason.Contains("拒绝加载：检测到循环依赖 a → b → a", StringComparison.Ordinal)
            && cycleReject.Reason.Contains("\n涉及的 2 个插件都不会被加载。请断开其中一条 requires。", StringComparison.Ordinal),
            cycleReject?.Reason ?? "null");
        r.Add("依赖图：环上两个成员各有一条拒收记录",
            cycleResult.IsRejected("a") && cycleResult.IsRejected("b") && cycleResult.Order.Count == 0,
            "Order " + cycleResult.OrderText() + " / 拒收 " + cycleResult.Rejects.Count + " 条");

        // 上游被拒：下游沿用上游错误码，并说明上游不可用
        PluginManifest gamma = ParseManifest("gamma", "1.0.0", """[ { "id": "b", "version": ">=1.0.0" } ]""");
        DependencyGraphResult upstreamResult = DependencyGraph.Build(new[] { cycleA, cycleB, gamma });
        GraphReject? gammaReject = upstreamResult.RejectOf("gamma");
        r.Add("依赖图：上游被拒的下游沿用上游错误码",
            gammaReject is not null && gammaReject.ErrorCode == PluginErrors.DependencyCycle,
            gammaReject?.ToString() ?? "没有被拒");
        r.Add("依赖图：上游被拒文案是「上游不可用：b（E110）」",
            gammaReject is not null && string.Equals(gammaReject.Reason, "上游不可用：b（E110）", StringComparison.Ordinal),
            gammaReject?.Reason ?? "null");
    }

    /// <summary>⑦ 环的两个包端到端走注册表：两个都 Rejected + E110，Host 为 0。</summary>
    private static void CycleEndToEnd(SuiteResult r, string root)
    {
        string pluginRoot = Path.Combine(root, "cycle-root");
        WritePlugin(pluginRoot, "cyc_a", "cyc_a", """[ { "id": "cyc_b", "version": ">=1.0.0" } ]""", version: "1.0.0");
        WritePlugin(pluginRoot, "cyc_b", "cyc_b", """[ { "id": "cyc_a", "version": ">=1.0.0" } ]""", version: "1.0.0");

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("环：StartAt 返回 true（拒收发生在图阶段）", started, "返回 " + started);
        r.Add("环：没有插件进入", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);

        PluginState? stateA = FindState("cyc_a");
        PluginState? stateB = FindState("cyc_b");
        r.Add("环：两个包都落成 Rejected",
            stateA is not null && stateA.Kind == PluginStateKind.Rejected
            && stateB is not null && stateB.Kind == PluginStateKind.Rejected,
            "cyc_a=" + (stateA?.Describe() ?? "null") + " / cyc_b=" + (stateB?.Describe() ?? "null"));
        r.Add("环：错误码是 E110",
            stateA is not null && stateA.ErrorCode == PluginErrors.DependencyCycle
            && stateB is not null && stateB.ErrorCode == PluginErrors.DependencyCycle,
            (stateA?.ErrorCode ?? "null") + "/" + (stateB?.ErrorCode ?? "null"));
        r.Add("环：状态文案带循环依赖链路",
            stateA is not null && (stateA.Detail ?? string.Empty).Contains("检测到循环依赖 cyc_a → cyc_b → cyc_a", StringComparison.Ordinal),
            stateA?.Detail ?? "null");
        r.Note("[实测] 环 " + (stateA?.Describe() ?? "null") + " / 详情 " + (stateA?.Detail ?? "null"));

        PluginRegistry.Stop();
    }

    /// <summary>⑧ 同 id 两个包：目录序在前的通过，后一个被拒 E103「id 已被占用」。</summary>
    private static void ReservedIdCollision(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "dup-root");
        WritePlugin(pluginRoot, "dup_one", "same", requires: null, version: "1.0.0");
        WritePlugin(pluginRoot, "dup_two", "same", requires: null, version: "1.0.0");
        if (File.Exists(marker)) File.Delete(marker);

        string output = CaptureConsole(() =>
        {
            bool started = PluginRegistry.StartAt(pluginRoot);
            r.Add("id 占用：StartAt 返回 true", started, "返回 " + started);
        });

        r.Add("id 占用：只进入 1 个插件", PluginRegistry.Hosts.Count == 1, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("id 占用：第二个包的拒收写了 E103 日志",
            output.Contains("[plugin] same 未通过检查：E103", StringComparison.Ordinal), Tail(output));
        r.Add("id 占用：拒收文案是「id 已被占用：same」",
            output.Contains("id 已被占用：same", StringComparison.Ordinal), Tail(output));
        r.Add("id 占用：启动顺序里只有一条 same",
            PluginRegistry.StartOrder.Count == 1 && string.Equals(PluginRegistry.StartOrder[0], "same", StringComparison.Ordinal),
            "实际 " + string.Join(" → ", PluginRegistry.StartOrder));

        // 状态表按 id 去重只留最后一次写入：先拒收、后进入，最终只剩 Running 一条
        PluginState? state = FindState("same");
        r.Add("id 占用：状态表按 id 去重，最终只留进入后的 Running 一条",
            state is not null && state.Kind == PluginStateKind.Running && PluginRegistry.States.Count == 1,
            (state?.Kind.ToString() ?? "null") + " / 状态条数 " + PluginRegistry.States.Count);
        r.Note("[实测] id 占用拒收只留在日志里，状态表被进入覆盖（见产品侧问题清单）；日志 " + Tail(output));

        PluginRegistry.Stop();
    }

    /// <summary>⑨ 上游编译失败：下游落成 WaitingDeps 并写「临时禁用：上游已关闭 prod」。</summary>
    private static void WaitingDeps(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "wait-root");
        WriteContractPlugin(pluginRoot, "prod");
        WritePlugin(pluginRoot, "cons", "cons", """[ { "id": "prod", "version": ">=1.0.0" } ]""", version: "1.0.0");
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("等待前置：StartAt 返回 true", started, "返回 " + started);
        r.Add("等待前置：上游编译失败，没有插件进入", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);

        PluginState? producer = FindState("prod");
        r.Add("等待前置：上游状态是 CompileFailed + E130",
            producer is not null && producer.Kind == PluginStateKind.CompileFailed && producer.ErrorCode == PluginErrors.CompileError,
            producer is null ? "没找到" : producer.Kind + " / " + (producer.ErrorCode ?? "null"));

        PluginState? consumer = FindState("cons");
        r.Add("等待前置：下游状态是 WaitingDeps", consumer is not null && consumer.Kind == PluginStateKind.WaitingDeps,
            consumer?.Kind.ToString() ?? "没找到");
        r.Add("等待前置：下游记下上游 id", consumer is not null && string.Equals(consumer.UpstreamId, "prod", StringComparison.Ordinal),
            consumer?.UpstreamId ?? "null");
        r.Add("等待前置：原因记成 UpstreamClosed",
            consumer is not null && consumer.Reason == WaitingReason.UpstreamClosed,
            consumer?.Reason.ToString() ?? "null");
        r.Add("等待前置：Describe 逐字「临时禁用：上游已关闭 prod」",
            consumer is not null && string.Equals(consumer.Describe(), "临时禁用：上游已关闭 prod", StringComparison.Ordinal),
            consumer?.Describe() ?? "null");
        r.Note("[实测] 等待前置 " + (consumer?.Describe() ?? "null") + " / 上游 " + (producer?.Describe() ?? "null"));

        PluginRegistry.Stop();
    }

    /// <summary>
    /// ⑩ 生产链路走代理：注册表自己读生成器产出的工厂表并交给宿主，消费者的 Enter 才能拿到强类型代理。
    /// </summary>
    /// <param name="results">总表（未用，保持签名一致）。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void ProductionProxyWiring(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "proxy-root");
        WriteFilePackage(pluginRoot, "qbotsvc", ProducerManifestJson, new Dictionary<string, string>
        {
            ["contracts/IQqBot.decl.cs"] = ProducerContract,
            ["src/QqBotService.cs"] = ProducerImpl,
        });
        WriteFilePackage(pluginRoot, "welcomer", ConsumerManifestJson, new Dictionary<string, string>
        {
            ["src/welcome.cs"] = ConsumerSource,
        });
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("生产链路：StartAt 返回 true", started, "返回 " + started);
        r.Add("生产链路：两个插件都运行（代理表没接上时消费者 Enter 会抛 NoProxy）",
            PluginRegistry.Hosts.Count == 2 && AllRunning(), DescribeAll());

        PluginState? consumer = FindState("welcomer");
        r.Add("生产链路：消费者状态是 Running", consumer is not null && consumer.Kind == PluginStateKind.Running,
            consumer?.Describe() ?? "没找到");

        List<string> lines = ReadLines(marker);
        r.Add("生产链路：代理读到前置的只读属性并调到真方法",
            IndexOf(lines, "proxy qqbot:g:hi") >= 0, string.Join(" | ", lines));
        r.Note("[实测] 标记行 " + string.Join(" | ", lines));

        PluginRegistry.Stop();
        r.Add("生产链路：停止后 Host 数为 0", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
    }

    /// <summary>写一个清单加若干文件（相对路径 → 内容）的插件包。</summary>
    /// <param name="pluginRoot">包根目录。</param>
    /// <param name="directoryName">包目录名。</param>
    /// <param name="manifestJson">清单 JSON 文本。</param>
    /// <param name="files">包内文件，键是相对路径。</param>
    private static void WriteFilePackage(string pluginRoot, string directoryName, string manifestJson, Dictionary<string, string> files)
    {
        string directory = Path.Combine(pluginRoot, directoryName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), manifestJson, new UTF8Encoding(false));
        foreach (KeyValuePair<string, string> file in files)
        {
            string path = Path.Combine(directory, file.Key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Value, new UTF8Encoding(false));
        }
    }

    /// <summary>写一个可编译的插件包（清单 + 源码），清单九字段齐全。</summary>
    /// <param name="pluginRoot">包根目录。</param>
    /// <param name="directoryName">包目录名，同 id 两份时用它区分目录。</param>
    /// <param name="id">清单 id。</param>
    /// <param name="requires">requires 数组文本，null 表示不写。</param>
    /// <param name="version">清单 version。</param>
    private static void WritePlugin(string pluginRoot, string directoryName, string id, string? requires, string version)
    {
        string directory = Path.Combine(pluginRoot, directoryName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), ManifestJson(id, requires, version), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "Plugin.cs"), PluginSource, new UTF8Encoding(false));
    }

    /// <summary>写一个「门 4 通过、编译不过」的包：导出契约成立，另一个命名空间里引用了不存在的名字。</summary>
    private static void WriteContractPlugin(string pluginRoot, string id)
    {
        string directory = Path.Combine(pluginRoot, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), ManifestJson(id, requires: null, version: "1.0.0"),
            new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(directory, "Plugin.cs"), ContractWithBadSource, new UTF8Encoding(false));
    }

    /// <summary>拼一份九字段清单。</summary>
    private static string ManifestJson(string id, string? requires, string version, string? files = null)
    {
        return $$"""
        {
          "name": "{{id}}",
          "id": "{{id}}",
          "version": "{{version}}",
          "description": "套件 38 的测试插件",
          "zxm": ">=0.0.0",
          "loader": [ 1 ],
          "files": {{files ?? """[ { "path": "Plugin.cs" } ]"""}}
          {{(requires is null ? string.Empty : ",\n  \"requires\": " + requires)}}
        }
        """;
    }

    /// <summary>只有清单没有文件系统的内存清单，供依赖图直接吃。</summary>
    private static PluginManifest ParseManifest(string id, string version, string requires)
    {
        string? json = ManifestJson(id, requires, version);
        PluginManifest? manifest = PluginManifest.TryParse(json, out string code, out string detail);
        if (manifest is null)
        {
            throw new InvalidOperationException($"套件 38 的清单解析失败：{code} {detail}");
        }

        return manifest;
    }

    /// <summary>插件源码：Enter / Exit 各写一行到标记文件，用来数调用次数与顺序。</summary>
    private const string PluginSource = """
    using System;                  // Environment
    using System.IO;               // File
    using ZincXManager.PluginApi;  // IZxmPlugin、IPluginContext、IPluginService

    public sealed class MarkPlugin : IZxmPlugin
    {
        private string _id = string.Empty;

        public IPluginService? Enter(IPluginContext ctx)
        {
            _id = ctx.Self.Id;
            Append("enter " + _id);
            return null;
        }

        public void Exit()
        {
            Append("exit " + _id);
        }

        private static void Append(string line)
        {
            string path = Environment.GetEnvironmentVariable("ZXM_TEST_MARKER") ?? string.Empty;
            if (path.Length > 0)
            {
                File.AppendAllText(path, line + "\n");
            }
        }
    }
    """;

    /// <summary>契约成立、实现引用了不存在的名字：门 4 只验导出命名空间的形态，编译阶段折 E130。</summary>
    /// <remarks>两个命名空间必须写成块式：一个文件只允许一条「文件式命名空间」声明。</remarks>
    private const string ContractWithBadSource = """
    [assembly: ZincXManager.PluginApi.Export("prod")]

    namespace prod // 首段必须等于插件 id，成员是接口，门 4 通过
    {
        public interface IProd
        {
            string Ping();
        }
    }

    namespace prod.bad // 不在导出名单里，门 4 不看它，编译期才失败
    {
        public static class Bad
        {
            public static int Value() => 不存在的名字;
        }
    }
    """;

    /// <summary>生产侧清单：导出 qqbot 契约，files 里两个源文件都要列。</summary>
    private const string ProducerManifestJson = """
        {
          "name": "机器人服务",
          "id": "qbotsvc",
          "version": "1.0.0",
          "description": "套件 38 的提供方",
          "zxm": ">=0.0.0",
          "loader": [ 1 ],
          "files": [
            { "path": "contracts/IQqBot.decl.cs", "desc": "契约" },
            { "path": "src/QqBotService.cs", "desc": "实现" }
          ]
        }
        """;

    /// <summary>消费侧清单：requires 指向 qbotsvc，版本区间必须能解析。</summary>
    private const string ConsumerManifestJson = """
        {
          "name": "欢迎语",
          "id": "welcomer",
          "version": "1.0.0",
          "description": "套件 38 的消费方",
          "zxm": ">=0.0.0",
          "loader": [ 1 ],
          "requires": [ { "id": "qbotsvc", "version": ">=1.0.0" } ],
          "files": [ { "path": "src/welcome.cs", "desc": "入口" } ]
        }
        """;

    /// <summary>导出契约：命名空间首段等于 id，成员是 get-only 属性与两个方法。</summary>
    private const string ProducerContract = """
        [assembly: ZincXManager.PluginApi.Export("qbotsvc")]

        namespace qbotsvc; // 首段必须等于插件 id

        public interface IQqBot
        {
            string Name { get; }

            string Send(string channel, string text);

            string Ping();
        }
        """;

    /// <summary>提供方实现：服务类打 [ZxmService]，入口返回生成器产出的包装。</summary>
    private const string ProducerImpl = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmService
        using qbotsvc;                  // IQqBot：契约在导出命名空间里

        namespace qbotsvc.impl;

        [ZxmService("qbotsvc")]
        public sealed class QqBotService : IQqBot
        {
            public string Name => "qqbot";

            public string Send(string channel, string text) => channel + ":" + text;

            public string Ping() => "pong";
        }

        public sealed class QqBotPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx) => new __QqBotServiceService(new QqBotService());

            public void Exit()
            {
            }
        }
        """;

    /// <summary>消费方：打 [ZxmProxy] 并调 ctx.Service，只有注册表把工厂表交给宿主才拿得到代理。</summary>
    private const string ConsumerSource = """
        using System;                  // Environment
        using System.IO;               // File
        using ZincXManager.PluginApi;  // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
        using qbotsvc;                 // IQqBot

        namespace welcomer;

        [ZxmProxy("qbotsvc")]
        public sealed class WelcomePlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                IQqBot bot = ctx.Service<IQqBot>("qbotsvc");
                Append("proxy " + bot.Name + ":" + bot.Send("g", "hi"));
                return null;
            }

            public void Exit()
            {
            }

            private static void Append(string line)
            {
                string path = Environment.GetEnvironmentVariable("ZXM_TEST_MARKER") ?? string.Empty;
                if (path.Length > 0)
                {
                    File.AppendAllText(path, line + "\n");
                }
            }
        }
        """;

    private static PluginState? FindState(string id)
    {
        foreach (PluginState state in PluginRegistry.States)
        {
            if (string.Equals(state.Id, id, StringComparison.Ordinal)) return state;
        }

        return null;
    }

    private static bool AllRunning()
    {
        if (PluginRegistry.States.Count == 0) return false;
        foreach (PluginState state in PluginRegistry.States)
        {
            if (state.Kind != PluginStateKind.Running) return false;
        }

        return true;
    }

    private static string DescribeAll()
    {
        var parts = new List<string>();
        foreach (PluginState state in PluginRegistry.States)
        {
            parts.Add(state.Id + "=" + state.Describe());
        }

        return parts.Count == 0 ? "没有发现结果" : string.Join(" / ", parts);
    }

    /// <summary>把 Logger 的输出同时引到临时控制台，注册表的拒收只落在日志里。</summary>
    /// <param name="action">要跑的动作。</param>
    /// <returns>日志文本。</returns>
    private static string CaptureConsole(Action action)
    {
        TextWriter original = Console.Out;
        bool originalEcho = Logger.EchoToConsole;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Logger.EchoToConsole = true;
            action();
        }
        finally
        {
            Logger.EchoToConsole = originalEcho;
            Console.SetOut(original);
        }

        return writer.ToString();
    }

    /// <summary>取文本尾部若干行，失败详情用。</summary>
    /// <param name="text">全文。</param>
    /// <returns>尾部文本。</returns>
    private static string Tail(string text)
    {
        string[] lines = text.Split('\n');
        int start = Math.Max(0, lines.Length - 12);
        var kept = new List<string>();
        for (int i = start; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (line.Length > 0) kept.Add(line);
        }

        return string.Join("\n", kept);
    }

    private static bool SequenceIsAlphaFirst()
    {
        IReadOnlyList<string> order = PluginRegistry.StartOrder;
        return order.Count == 2
            && string.Equals(order[0], "alpha", StringComparison.Ordinal)
            && string.Equals(order[1], "beta", StringComparison.Ordinal);
    }

    private static List<string> ReadLines(string path)
    {
        if (!File.Exists(path)) return new List<string>();
        var lines = new List<string>();
        foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
        {
            if (line.Length > 0) lines.Add(line.Trim());
        }

        return lines;
    }

    private static int IndexOf(List<string> lines, string wanted)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (string.Equals(lines[i], wanted, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    private static int CountOf(List<string> lines, string wanted)
    {
        int count = 0;
        foreach (string line in lines)
        {
            if (string.Equals(line, wanted, StringComparison.Ordinal)) count++;
        }

        return count;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 卸载后文件仍被占用的情形不影响结论，忽略
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }
}
