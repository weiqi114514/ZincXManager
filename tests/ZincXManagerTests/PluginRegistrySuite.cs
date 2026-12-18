using System; // Guid、Environment、StringComparison、Action
using System.Collections.Generic; // List
using System.IO; // Path、Directory、File、TextWriter、StringWriter
using System.IO.Compression; // ZipArchive、ZipArchiveMode：命令层要真的改名 zip 包
using System.Reflection; // MethodInfo：命令表分发入口是私有方法
using System.Text; // UTF8Encoding、Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // PluginRegistry、PluginManifest、DependencyGraph、GraphReject、DependencyGraphResult、PluginState、PluginStateKind、PluginErrors
using ZincXManagerServer.Command; // ZxmsCommands：config <插件ID> 的入口与插件配置模式逐行处理
using ZincXManagerShared.Command; // CommandHandler：注册与最长前缀分发走真命令表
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
            BuiltinIdCollision(r, root);
            OpenCloseConflict(r, root);
            WaitingDeps(r, root, marker);
            ProductionProxyWiring(r, root, marker);
            ReloadAllRescans(r, root, marker);
            ReloadAllHotReloadGate(r, root, marker);
            ReloadOneFailsKeepsOld(r, root, marker);
            HotReloadGate(r, root, marker);
            DisableCascadeAndEnable(r, root, marker);
            DisableForceAndMemory(r, root, marker);
            WarmupCacheAndStorage(r, root);
            MemoryResidueAndPluginConfig(r, root, marker);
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

    /// <summary>① plugins 目录不存在：不抛、自动建根目录（插件方面.md:10）、Host 数为 0。</summary>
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
        r.Add("空目录：自动创建插件根目录", Directory.Exists(pluginRoot), Directory.Exists(pluginRoot) ? "目录已创建" : "目录仍不存在");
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

    /// <summary>⑧ 同 id 两个包（按 manifest id 判，2026-12-05 定案）：一份都不进，E103 点名两个路径。</summary>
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

        PluginState? state = FindState("same");
        r.Add("id 占用：一份都不进（Host 为 0）", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("id 占用：错误码是 E103", state is not null && state.ErrorCode == PluginErrors.IdInvalid,
            state?.ErrorCode ?? "null");
        r.Add("id 占用：状态是 Rejected", state is not null && state.Kind == PluginStateKind.Rejected,
            state?.Kind.ToString() ?? "null");
        r.Add("id 占用：文案点名两个包路径",
            state is not null && (state.Detail ?? string.Empty).Contains("dup_one", StringComparison.Ordinal)
                && (state.Detail ?? string.Empty).Contains("dup_two", StringComparison.Ordinal),
            state?.Detail ?? "null");
        r.Add("id 占用：启动顺序里没有 same",
            !PluginRegistry.StartOrder.Contains("same"), "实际 " + string.Join(" → ", PluginRegistry.StartOrder));
        r.Add("id 占用：日志含「未通过检查：E103」",
            output.Contains("[plugin] same 未通过检查：E103", StringComparison.Ordinal), Tail(output));
        r.Note("[实测] id 占用 " + (state?.Describe() ?? "null") + " / " + (state?.Detail ?? "null"));

        PluginRegistry.Stop();
    }

    /// <summary>⑧b 撞内置模块编号（01-方案 §4 门 3）：id=chat 必须报 E103，不进宿主。</summary>
    private static void BuiltinIdCollision(SuiteResult r, string root)
    {
        string pluginRoot = Path.Combine(root, "builtin-root");
        WritePlugin(pluginRoot, "chat", "chat", requires: null, version: "1.0.0");

        string output = CaptureConsole(() =>
        {
            bool started = PluginRegistry.StartAt(pluginRoot);
            r.Add("撞内置 id：StartAt 返回 true", started, "返回 " + started);
        });

        PluginState? state = FindState("chat");
        r.Add("撞内置 id：Host 数为 0（没有进入）", PluginRegistry.Hosts.Count == 0, "实际 " + PluginRegistry.Hosts.Count);
        r.Add("撞内置 id：错误码是 E103", state is not null && state.ErrorCode == PluginErrors.IdInvalid,
            state?.ErrorCode ?? "null");
        r.Add("撞内置 id：状态是 Rejected", state is not null && state.Kind == PluginStateKind.Rejected,
            state?.Kind.ToString() ?? "null");
        r.Add("撞内置 id：日志含「未通过检查：E103」",
            output.Contains("[plugin] chat 未通过检查：E103", StringComparison.Ordinal), Tail(output));
        r.Add("撞内置 id：文案是「id 已被占用：chat」",
            output.Contains("id 已被占用：chat", StringComparison.Ordinal), Tail(output));
        r.Note("[实测] 撞内置 id " + (state?.Describe() ?? "null") + " / " + (state?.Detail ?? "null"));
        foreach (string line in output.Split('\n'))
        {
            if (line.Contains("[plugin] chat 未通过检查：E103", StringComparison.Ordinal))
            {
                r.Note("[实测] 日志原文：" + line.Trim());
            }
        }

        PluginRegistry.Stop();
    }

    /// <summary>⑧c 开+关并存（01-方案 §2）：同名 .zip 与 .zip.dis 必须报 E103，不许静默当开。</summary>
    private static void OpenCloseConflict(SuiteResult r, string root)
    {
        string pluginRoot = Path.Combine(root, "conflict-root");
        WriteZipPlugin(pluginRoot, "dual", requires: null, hotReload: false);
        File.WriteAllText(Path.Combine(pluginRoot, "dual.zip.dis"), string.Empty, new UTF8Encoding(false));

        string output = CaptureConsole(() =>
        {
            bool started = PluginRegistry.StartAt(pluginRoot);
            r.Add("开+关并存：StartAt 返回 true", started, "返回 " + started);
        });

        PluginState? state = FindState("dual");
        r.Add("开+关并存：Host 数为 0（按关处理，不加载）", PluginRegistry.Hosts.Count == 0,
            "实际 " + PluginRegistry.Hosts.Count);
        r.Add("开+关并存：错误码是 E103", state is not null && state.ErrorCode == PluginErrors.IdInvalid,
            state?.ErrorCode ?? "null");
        r.Add("开+关并存：文案说明并存并按关处理",
            state is not null && (state.Detail ?? string.Empty).Contains("开+关并存", StringComparison.Ordinal),
            state?.Detail ?? "null");
        r.Add("开+关并存：日志含「未通过检查：E103」",
            output.Contains("[plugin] dual 未通过检查：E103", StringComparison.Ordinal), Tail(output));
        r.Note("[实测] 开+关并存 " + (state?.Describe() ?? "null") + " / " + (state?.Detail ?? "null"));
        foreach (string line in output.Split('\n'))
        {
            if (line.Contains("[plugin] dual 未通过检查：E103", StringComparison.Ordinal))
            {
                r.Note("[实测] 日志原文：" + line.Trim());
            }
        }

        PluginRegistry.Stop();
    }

    /// <summary>⑨ 上游编译失败：下游落成 WaitingDeps 并写「临时禁用：上游编译失败 prod（E130）」。</summary>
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
        r.Add("等待前置：原因记成 UpstreamCompileFailed",
            consumer is not null && consumer.Reason == WaitingReason.UpstreamCompileFailed,
            consumer?.Reason.ToString() ?? "null");
        r.Add("等待前置：Describe 逐字「临时禁用：上游编译失败 prod（E130）」",
            consumer is not null && string.Equals(consumer.Describe(), "临时禁用：上游编译失败 prod（E130）", StringComparison.Ordinal),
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

    /// <summary>⑪ reload 无参：重扫目录，重启后新丢进来的包被编译并进入。</summary>
    /// <param name="r">总表。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void ReloadAllRescans(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "reload-all-root");
        WritePlugin(pluginRoot, "alpha", "alpha", requires: null, version: "1.0.0", hotReload: true);
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("reload 全量：StartAt 返回 true", started, "返回 " + started);
        r.Add("reload 全量：启动时只有 1 个包", PluginRegistry.Hosts.Count == 1,
            "实际 " + PluginRegistry.Hosts.Count);

        // 新包在启动之后才落盘：只有重扫目录才会被发现
        WriteZipPlugin(pluginRoot, "latecomer", requires: null, hotReload: true);

        string output = RunCommand("reload");
        r.Add("reload 全量：输出「重扫完成：发现 2 个包，运行 2 个」",
            output.Contains("重扫完成：发现 2 个包，运行 2 个", StringComparison.Ordinal), Tail(output));
        r.Add("reload 全量：新包运行中",
            FindState("latecomer")?.Kind == PluginStateKind.Running, DescribeAll());
        r.Add("reload 全量：两个宿主都在跑", PluginRegistry.Hosts.Count == 2,
            "实际 " + PluginRegistry.Hosts.Count);
        r.Add("reload 全量：老包真的重启了（Enter 写第 2 次、Exit 写 1 次）",
            CountOf(ReadLines(marker), "enter alpha") == 2 && CountOf(ReadLines(marker), "exit alpha") == 1,
            string.Join(" | ", ReadLines(marker)));
        r.Note("[实测] reload 全量 " + Tail(output));

        PluginRegistry.Stop();
    }

    /// <summary>裸 reload 逐个检查 hotReload：false 跳过并报 info，true 正常重载，三种组合都覆盖。</summary>
    /// <param name="r">总表。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void ReloadAllHotReloadGate(SuiteResult r, string root, string marker)
    {
        string allowedRoot = Path.Combine(root, "reload-all-allowed-root");
        WritePlugin(allowedRoot, "allowone", "allowone", requires: null, version: "1.0.0", hotReload: true);
        WritePlugin(allowedRoot, "allowtwo", "allowtwo", requires: null, version: "1.0.0", hotReload: true);
        if (File.Exists(marker)) File.Delete(marker);
        r.Add("裸 reload 全允许：StartAt 返回 true", PluginRegistry.StartAt(allowedRoot), DescribeAll());
        string allowedOutput = RunCommand("reload");
        r.Add("裸 reload 全允许：两个插件都重载（Enter 各 2 次、Exit 各 1 次）",
            CountOf(ReadLines(marker), "enter allowone") == 2 && CountOf(ReadLines(marker), "exit allowone") == 1
            && CountOf(ReadLines(marker), "enter allowtwo") == 2 && CountOf(ReadLines(marker), "exit allowtwo") == 1,
            string.Join(" | ", ReadLines(marker)));
        r.Add("裸 reload 全允许：输出没有跳过热重载的提示",
            !allowedOutput.Contains("已跳过重载", StringComparison.Ordinal), Tail(allowedOutput));
        r.Note("[实测] 裸 reload 全允许 " + Tail(allowedOutput));
        PluginRegistry.Stop();

        string mixedRoot = Path.Combine(root, "reload-all-mixed-root");
        WritePlugin(mixedRoot, "onep", "onep", requires: null, version: "1.0.0", hotReload: true);
        WritePlugin(mixedRoot, "offp", "offp", requires: null, version: "1.0.0", hotReload: false);
        if (File.Exists(marker)) File.Delete(marker);
        r.Add("裸 reload 部分不允许：StartAt 返回 true 且两个都运行",
            PluginRegistry.StartAt(mixedRoot) && PluginRegistry.Hosts.Count == 2 && AllRunning(), DescribeAll());
        PluginHost? keptHost = PluginRegistry.Hosts.SingleOrDefault(host => host.Id == "offp");
        string mixedOutput = RunCommand("reload");
        PluginHost? hostAfter = PluginRegistry.Hosts.SingleOrDefault(host => host.Id == "offp");
        r.Add("裸 reload 部分不允许：允许的插件重载（Enter 2 次、Exit 1 次）",
            CountOf(ReadLines(marker), "enter onep") == 2 && CountOf(ReadLines(marker), "exit onep") == 1,
            string.Join(" | ", ReadLines(marker)));
        r.Add("裸 reload 部分不允许：不允许的插件没重载（Enter 仍 1 次、Exit 0 次）",
            CountOf(ReadLines(marker), "enter offp") == 1 && CountOf(ReadLines(marker), "exit offp") == 0,
            string.Join(" | ", ReadLines(marker)));
        r.Add("裸 reload 部分不允许：不允许的插件仍是运行中且宿主对象未换",
            FindState("offp")?.Kind == PluginStateKind.Running && keptHost is not null && ReferenceEquals(keptHost, hostAfter),
            DescribeAll());
        r.Add("裸 reload 部分不允许：输出有 offp 的 info 跳过原因",
            mixedOutput.Contains("[plugin] offp 已跳过重载：hotReload 为 false，不允许热重载", StringComparison.Ordinal)
            && !mixedOutput.Contains("[plugin] onep 已跳过重载", StringComparison.Ordinal), Tail(mixedOutput));
        r.Note("[实测] 裸 reload 部分不允许 " + Tail(mixedOutput));
        PluginRegistry.Stop();

        string noneRoot = Path.Combine(root, "reload-all-none-root");
        WritePlugin(noneRoot, "noone", "noone", requires: null, version: "1.0.0", hotReload: false);
        WritePlugin(noneRoot, "notwo", "notwo", requires: null, version: "1.0.0", hotReload: false);
        if (File.Exists(marker)) File.Delete(marker);
        r.Add("裸 reload 全不允许：StartAt 返回 true 且两个都运行",
            PluginRegistry.StartAt(noneRoot) && PluginRegistry.Hosts.Count == 2 && AllRunning(), DescribeAll());
        string noneOutput = RunCommand("reload");
        r.Add("裸 reload 全不允许：两个插件都没重载（Enter 各 1 次、Exit 0 次）",
            CountOf(ReadLines(marker), "enter noone") == 1 && CountOf(ReadLines(marker), "exit noone") == 0
            && CountOf(ReadLines(marker), "enter notwo") == 1 && CountOf(ReadLines(marker), "exit notwo") == 0,
            string.Join(" | ", ReadLines(marker)));
        r.Add("裸 reload 全不允许：两个插件仍运行且没报命令失败",
            PluginRegistry.Hosts.Count == 2 && AllRunning()
            && !noneOutput.Contains("命令失败", StringComparison.Ordinal), Tail(noneOutput));
        r.Add("裸 reload 全不允许：两个插件各有一条 info 跳过原因",
            noneOutput.Contains("[plugin] noone 已跳过重载：hotReload 为 false，不允许热重载", StringComparison.Ordinal)
            && noneOutput.Contains("[plugin] notwo 已跳过重载：hotReload 为 false，不允许热重载", StringComparison.Ordinal),
            Tail(noneOutput));
        r.Note("[实测] 裸 reload 全不允许 " + Tail(noneOutput));
        PluginRegistry.Stop();
    }
    /// <summary>⑫ reload 带 id：源码改坏后编译失败，旧实例继续服役（不卸载、不重进）。</summary>
    /// <param name="r">总表。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void ReloadOneFailsKeepsOld(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "reload-one-root");
        WriteZipPlugin(pluginRoot, "steady", requires: null, hotReload: true);
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("reload 单个：StartAt 返回 true", started, "返回 " + started);
        r.Add("reload 单个：启动即运行中",
            FindState("steady")?.Kind == PluginStateKind.Running, DescribeAll());
        r.Add("reload 单个：Enter 写了 1 次", CountOf(ReadLines(marker), "enter steady") == 1,
            string.Join(" | ", ReadLines(marker)));

        // 改坏源码：没有导出契约，门 2/3/4 照样过，编译期折 E130
        CreateZip(Path.Combine(pluginRoot, "steady.zip"), new Dictionary<string, byte[]>
        {
            ["plugin.json"] = new UTF8Encoding(false).GetBytes(ManifestJson("steady", requires: null, version: "1.0.0", hotReload: true)),
            ["Plugin.cs"] = new UTF8Encoding(false).GetBytes(BrokenSource),
        });

        string output = RunCommand("reload", "steady");
        r.Add("reload 单个：编译失败打 E130", output.Contains("编译失败：E130", StringComparison.Ordinal), Tail(output));
        r.Add("reload 单个：文案带「旧实例继续服役」", output.Contains("旧实例继续服役", StringComparison.Ordinal), Tail(output));
        r.Add("reload 单个：旧实例仍是运行中且宿主还在",
            FindState("steady")?.Kind == PluginStateKind.Running && PluginRegistry.Hosts.Count == 1, DescribeAll());
        r.Add("reload 单个：旧实例没被卸（Exit 0 次、Enter 仍 1 次）",
            CountOf(ReadLines(marker), "exit steady") == 0 && CountOf(ReadLines(marker), "enter steady") == 1,
            string.Join(" | ", ReadLines(marker)));
        r.Note("[实测] reload 单个 " + Tail(output));

        PluginRegistry.Stop();
    }

    /// <summary>⑬ hotReload 门：false 时 reload 与 enable 逐字被拒，disable 与 -f 永远放行。</summary>
    /// <param name="r">总表。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void HotReloadGate(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "hot-gate-root");
        WriteZipPlugin(pluginRoot, "strict", requires: null, hotReload: false);
        if (File.Exists(marker)) File.Delete(marker);

        string zipPath = Path.Combine(pluginRoot, "strict.zip");
        string disabledPath = zipPath + PluginRegistry.DisabledSuffix;

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("热重载门：hotReload 为 false 也照常启动", started && FindState("strict")?.Kind == PluginStateKind.Running,
            "返回 " + started + " / " + DescribeAll());

        string reloadOutput = RunCommand("reload", "strict");
        r.Add("热重载门：reload 被拒且文案逐字",
            reloadOutput.Contains("该插件不允许热重载（strict 的 plugin.json 里 hotReload 为 false），请重启 ZXMS", StringComparison.Ordinal),
            Tail(reloadOutput));
        r.Add("热重载门：reload 被拒后仍是运行中、包名没动",
            FindState("strict")?.Kind == PluginStateKind.Running && PluginRegistry.Hosts.Count == 1
            && File.Exists(zipPath) && !File.Exists(disabledPath), DescribeAll());

        string enableOutput = RunCommand("plugins", "enable", "strict");
        r.Add("热重载门：enable 被拒且文案逐字",
            enableOutput.Contains("strict 不允许运行期加载（plugin.json 里 hotReload 为 false），请重启 ZXMS", StringComparison.Ordinal),
            Tail(enableOutput));
        r.Add("热重载门：enable 被拒不改动任何文件",
            File.Exists(zipPath) && !File.Exists(disabledPath),
            "原件 " + File.Exists(zipPath) + " / .dis " + File.Exists(disabledPath));

        string disableOutput = RunCommand("plugins", "disable", "strict");
        r.Add("热重载门：disable 不受 hotReload 限制，照样改名",
            File.Exists(disabledPath) && !File.Exists(zipPath),
            "原件 " + File.Exists(zipPath) + " / .dis " + File.Exists(disabledPath));
        r.Add("热重载门：disable 后状态是已关闭",
            FindState("strict")?.Kind == PluginStateKind.Stopped, DescribeAll());
        r.Add("热重载门：disable 输出带改名结果",
            disableOutput.Contains("已改名为 strict.zip.dis", StringComparison.Ordinal), Tail(disableOutput));

        string enableAgain = RunCommand("plugins", "enable", "strict");
        r.Add("热重载门：关闭后 enable 仍被拒，文件保持 .dis",
            enableAgain.Contains("不允许运行期加载（plugin.json 里 hotReload 为 false）", StringComparison.Ordinal)
            && File.Exists(disabledPath) && !File.Exists(zipPath), Tail(enableAgain));

        PluginRegistry.Stop();
    }

    /// <summary>⑭ disable 改名 + 下游级联进「临时禁用：上游已关闭」，enable 后下游自动回运行中。</summary>
    /// <param name="r">总表。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void DisableCascadeAndEnable(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "cascade-root");
        WriteZipPlugin(pluginRoot, "upstream", requires: null, hotReload: true);
        WriteZipPlugin(pluginRoot, "downstream", """[ { "id": "upstream", "version": ">=1.0.0" } ]""", hotReload: true);
        if (File.Exists(marker)) File.Delete(marker);

        string upstreamZip = Path.Combine(pluginRoot, "upstream.zip");
        string upstreamDis = upstreamZip + PluginRegistry.DisabledSuffix;

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("级联：StartAt 返回 true 且两个都运行中",
            started && PluginRegistry.Hosts.Count == 2 && AllRunning(),
            "返回 " + started + " / " + DescribeAll());

        string disableOutput = RunCommand("plugins", "disable", "upstream");
        r.Add("级联：上游包改名为 upstream.zip.dis",
            File.Exists(upstreamDis) && !File.Exists(upstreamZip),
            "原件 " + File.Exists(upstreamZip) + " / .dis " + File.Exists(upstreamDis));
        r.Add("级联：输出带「已改名为 upstream.zip.dis」",
            disableOutput.Contains("已改名为 upstream.zip.dis", StringComparison.Ordinal), Tail(disableOutput));
        r.Add("级联：上游状态是已关闭",
            FindState("upstream")?.Kind == PluginStateKind.Stopped, DescribeAll());

        PluginState? downstream = FindState("downstream");
        r.Add("级联：下游落成 WaitingDeps", downstream is not null && downstream.Kind == PluginStateKind.WaitingDeps,
            downstream?.Kind.ToString() ?? "没找到");
        r.Add("级联：下游文案逐字「临时禁用：上游已关闭 upstream」",
            downstream is not null && string.Equals(downstream.Describe(), "临时禁用：上游已关闭 upstream", StringComparison.Ordinal),
            downstream?.Describe() ?? "null");
        r.Add("级联：下游宿主真的被卸掉（不是只改状态字符串）",
            PluginRegistry.Hosts.Count == 0 && PluginRegistry.StartOrder.Count == 0,
            "Host " + PluginRegistry.Hosts.Count + " / StartOrder " + PluginRegistry.StartOrder.Count);
        r.Add("级联：下游的 Exit 被调用过",
            CountOf(ReadLines(marker), "exit downstream") == 1, string.Join(" | ", ReadLines(marker)));
        r.Note("[实测] 级联 " + (downstream?.Describe() ?? "null") + " / " + Tail(disableOutput));

        string enableOutput = RunCommand("plugins", "enable", "upstream");
        r.Add("级联：装回原名 upstream.zip",
            File.Exists(upstreamZip) && !File.Exists(upstreamDis),
            "原件 " + File.Exists(upstreamZip) + " / .dis " + File.Exists(upstreamDis));
        r.Add("级联：上游回到运行中",
            FindState("upstream")?.Kind == PluginStateKind.Running, DescribeAll());
        r.Add("级联：下游自动回运行中（一次拓扑传播，没重启）",
            FindState("downstream")?.Kind == PluginStateKind.Running && PluginRegistry.Hosts.Count == 2,
            DescribeAll());
        r.Add("级联：下游重新 Enter 写了第 2 次",
            CountOf(ReadLines(marker), "enter downstream") == 2, string.Join(" | ", ReadLines(marker)));
        r.Add("级联：enable 输出带装回结果",
            enableOutput.Contains("已装回 upstream.zip", StringComparison.Ordinal), Tail(enableOutput));

        PluginRegistry.Stop();
    }

    /// <summary>⑮ disable -f 跳过作者 Exit、状态由 ForceExit 收口；mem 逐行格式；目录形态关闭跨 reload 保留。</summary>
    /// <param name="r">总表。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径。</param>
    private static void DisableForceAndMemory(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "force-mem-root");
        WriteZipPlugin(pluginRoot, "forcedone", requires: null, hotReload: true);
        WriteZipPlugin(pluginRoot, "memtarget", requires: null, hotReload: true);
        WritePlugin(pluginRoot, "dirclosed", "dirclosed", requires: null, version: "1.0.0", hotReload: true);
        if (File.Exists(marker)) File.Delete(marker);

        string forcedZip = Path.Combine(pluginRoot, "forcedone.zip");
        string forcedDis = forcedZip + PluginRegistry.DisabledSuffix;
        string dirPath = Path.Combine(pluginRoot, "dirclosed");

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("-f 与 mem：StartAt 返回 true 且三个都运行中",
            started && PluginRegistry.Hosts.Count == 3 && AllRunning(),
            "返回 " + started + " / " + DescribeAll());

        string memOutput = RunCommand("plugins", "mem");
        string memRow = MemRow(memOutput, "forcedone");
        r.Add("mem：运行中的插件一行「  <id> <体积>」，不带未回收提示",
            memRow.Length > 0 && !memRow.Contains("未回收", StringComparison.Ordinal),
            Tail(memOutput));
        r.Add("mem：体积列写成 KB 或 MB（不是旧的 状态= / 宿主= 逐行）",
            MemSizeLike(memRow), memRow);
        r.Add("mem：收尾有合计行",
            LineStartingWith(memOutput, "合计 ").Length > 3, Tail(memOutput));
        r.Note("[实测] mem " + memRow);

        string forceOutput = RunCommand("plugins", "disable", "forcedone", "-f");
        r.Add("-f：包改名为 forcedone.zip.dis",
            File.Exists(forcedDis) && !File.Exists(forcedZip),
            "原件 " + File.Exists(forcedZip) + " / .dis " + File.Exists(forcedDis));
        r.Add("-f：输出带「已强制关闭」",
            forceOutput.Contains("强制关闭", StringComparison.Ordinal), Tail(forceOutput));

        PluginState? forced = FindState("forcedone");
        r.Add("-f：状态由 ForceExit 收口（StoppedForced 或 Residue）",
            forced is not null && (forced.Kind == PluginStateKind.StoppedForced || forced.Kind == PluginStateKind.Residue),
            forced?.Kind.ToString() ?? "没找到");
        r.Add("-f：Detail 没被命令层覆盖成「物理关闭：包已改名为 .dis」",
            forced is not null && !string.Equals(forced.Detail, "物理关闭：包已改名为 " + PluginRegistry.DisabledSuffix, StringComparison.Ordinal),
            forced?.Detail ?? "null");
        r.Add("-f：跳过了作者的 Exit（标记文件里没有 exit forcedone）",
            CountOf(ReadLines(marker), "exit forcedone") == 0, string.Join(" | ", ReadLines(marker)));
        r.Add("-f：另一个插件不受影响，仍在跑",
            FindState("memtarget")?.Kind == PluginStateKind.Running && PluginRegistry.Hosts.Count == 2, DescribeAll());

        string memAfter = RunCommand("plugins", "mem");
        string memRowAfter = MemRow(memAfter, "forcedone");
        r.Add("mem：关闭后那一行要么已回收不列，要么带「已关闭但未回收」",
            memRowAfter.Length == 0 || memRowAfter.Contains("已关闭但未回收", StringComparison.Ordinal),
            memRowAfter.Length == 0 ? "(已回收，未列出)" : memRowAfter);
        r.Note("[实测] mem 关闭后 " + LineStartingWith(memAfter, "[plugin] forcedone"));
        r.Note("[实测] -f " + Tail(forceOutput));

        // 目录形态改不了名：关闭只落内存态，而且要跨 reload 保留
        string dirOutput = RunCommand("plugins", "disable", "dirclosed");
        r.Add("目录形态：包没有改名（原件还在、没有 .dis）",
            Directory.Exists(dirPath) && !Directory.Exists(dirPath + PluginRegistry.DisabledSuffix),
            "原件 " + Directory.Exists(dirPath) + " / .dis " + Directory.Exists(dirPath + PluginRegistry.DisabledSuffix));
        r.Add("目录形态：输出带「不能改名，已标记内存态关闭」",
            dirOutput.Contains("不能改名，已标记内存态关闭", StringComparison.Ordinal), Tail(dirOutput));
        r.Add("目录形态：状态是已关闭",
            FindState("dirclosed")?.Kind == PluginStateKind.Stopped, DescribeAll());

        string reloadOutput = RunCommand("reload");
        r.Add("目录形态：reload 之后仍是关闭（内存态没被重扫洗掉）",
            FindState("dirclosed")?.Kind == PluginStateKind.Stopped,
            FindState("dirclosed")?.Describe() ?? "没找到");
        r.Add("目录形态：reload 输出带「目录形态的关闭状态已保留：dirclosed」",
            reloadOutput.Contains("目录形态的关闭状态已保留：dirclosed", StringComparison.Ordinal), Tail(reloadOutput));
        r.Note("[实测] 目录形态 " + (FindState("dirclosed")?.Describe() ?? "null"));

        string dirEnable = RunCommand("plugins", "enable", "dirclosed");
        r.Add("目录形态：enable 取消标记并回到运行中",
            FindState("dirclosed")?.Kind == PluginStateKind.Running, DescribeAll());
        r.Add("目录形态：enable 输出带「取消内存态关闭标记」",
            dirEnable.Contains("取消内存态关闭标记", StringComparison.Ordinal), Tail(dirEnable));

        PluginRegistry.Stop();
    }

    /// <summary>通过命令表原文驱动一条命令，返回这一轮的控制台输出。</summary>
    /// <param name="parts">命令与参数，例如 <c>plugins disable upstream -f</c>。</param>
    /// <returns>日志文本。</returns>
    /// <remarks>
    /// 走 CommandHandler.Dispatch 而不是直调 PluginRegistry 的私有方法：命令名与最长前缀匹配
    /// 也在这条链路上，绕过去就测不到注册是否接对。
    /// </remarks>
    private static string RunCommand(params string[] parts)
    {
        CommandHandler handler = new();
        PluginRegistry.RegisterCommands(handler);
        MethodInfo dispatch = typeof(CommandHandler).GetMethod("Dispatch", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CommandHandler 里找不到私有方法 Dispatch");
        return CaptureConsole(() => dispatch.Invoke(handler, new object[] { parts }));
    }

    /// <summary>取 plugins mem 里某个插件那一行（行首 id + 空格）；没有返回空串。</summary>
    /// <param name="text">控制台全文。</param>
    /// <param name="id">插件 id。</param>
    /// <returns>去掉行首缩进后的整行。</returns>
    private static string MemRow(string text, string id)
    {
        foreach (string raw in text.Split('\n'))
        {
            string trimmed = raw.TrimEnd('\r').TrimStart();
            if (trimmed.StartsWith(id + " ", StringComparison.Ordinal)) return trimmed;
        }

        return string.Empty;
    }

    /// <summary>体积列只该出现 KB 或 MB，不该退回旧的 状态= / 宿主= 逐行排版。</summary>
    /// <param name="row">mem 的一行。</param>
    /// <returns>是否像一行体积。</returns>
    private static bool MemSizeLike(string row) =>
        (row.Contains(" KB", StringComparison.Ordinal) || row.Contains(" MB", StringComparison.Ordinal))
        && !row.Contains("状态=", StringComparison.Ordinal);

    /// <summary>取第一条以给定前缀开头的行；没有返回空串。</summary>
    /// <param name="text">控制台全文。</param>
    /// <param name="prefix">行首前缀。</param>
    /// <returns>整行文本。</returns>
    private static string LineStartingWith(string text, string prefix)
    {
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            int at = line.IndexOf(prefix, StringComparison.Ordinal);
            if (at >= 0) return line[at..];
        }

        return string.Empty;
    }

    /// <summary>编译不过的源码：入口类完整，Enter 里引用了不存在的名字。</summary>
    private const string BrokenSource = """
    using ZincXManager.PluginApi;  // IZxmPlugin、IPluginContext、IPluginService

    public sealed class BrokenPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => 不存在的名字;

        public void Exit()
        {
        }
    }
    """;

    /// <summary>把自己钉在内存里的插件：Enter 起的常驻线程以实例方法为入口，因此线程持有插件实例。</summary>
    /// <remarks>
    /// 「已关闭但未回收」那一行只有真残留才出得来，靠命令硬凑不出来。钉住的手段必须是线程持实例：
    /// 静态字段不行——类型从没被调用静态成员时静态构造根本不跑，线程压根不会起。
    /// 线程是后台线程，不挡测试进程退出；代价只是这个插件的装配上下文在整个进程里不回收。
    /// </remarks>
    private const string PinnedSource = """
    using System.Threading;        // Thread、Thread.Sleep
    using ZincXManager.PluginApi;  // IZxmPlugin、IPluginContext、IPluginService

    public sealed class PinnedPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx)
        {
            var keeper = new Thread(Keep) { IsBackground = true };
            keeper.Start();
            return null;
        }

        public void Exit()
        {
        }

        private void Keep()
        {
            while (true)
            {
                Thread.Sleep(1000);
            }
        }
    }
    """;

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
    /// <param name="hotReload">清单 hotReload；默认 false，需要跑 reload / enable 的用例显式打开。</param>
    private static void WritePlugin(string pluginRoot, string directoryName, string id, string? requires, string version,
        bool hotReload = false)
    {
        string directory = Path.Combine(pluginRoot, directoryName);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), ManifestJson(id, requires, version, hotReload: hotReload),
            new UTF8Encoding(false));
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

    /// <summary>写一个 zip 形态的插件包：清单 + 源码压进 <c>{id}.zip</c>。</summary>
    /// <param name="pluginRoot">包根目录。</param>
    /// <param name="id">插件 id，同时是 zip 文件名。</param>
    /// <param name="requires">requires 数组文本，null 表示不写。</param>
    /// <param name="hotReload">清单 hotReload 字段。</param>
    private static void WriteZipPlugin(string pluginRoot, string id, string? requires, bool hotReload)
    {
        string manifest = ManifestJson(id, requires, "1.0.0", hotReload: hotReload);
        CreateZip(Path.Combine(pluginRoot, id + ".zip"), new Dictionary<string, byte[]>
        {
            ["plugin.json"] = new UTF8Encoding(false).GetBytes(manifest),
            ["Plugin.cs"] = new UTF8Encoding(false).GetBytes(PluginSource),
        });
    }

    /// <summary>造一个 zip；测试侧写完即释放句柄，改名才不会被占用。</summary>
    /// <param name="path">zip 路径。</param>
    /// <param name="entries">包内条目，键是包内相对路径。</param>
    private static void CreateZip(string path, IDictionary<string, byte[]> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (KeyValuePair<string, byte[]> pair in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
            using Stream entryStream = entry.Open();
            entryStream.Write(pair.Value, 0, pair.Value.Length);
        }
    }

    /// <summary>拼一份九字段清单。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="requires">requires 数组文本，null 表示不写。</param>
    /// <param name="version">清单 version。</param>
    /// <param name="files">files 数组文本，null 用默认的单文件。</param>
    /// <param name="hotReload">hotReload 字段；不写时缺省 false，这里只在要放行时显式写 true。</param>
    private static string ManifestJson(string id, string? requires, string version, string? files = null,
        bool hotReload = false)
    {
        return $$"""
        {
          "name": "{{id}}",
          "id": "{{id}}",
          "version": "{{version}}",
          "description": "套件 38 的测试插件",
          "zxm": ">=0.0.0",
          "loader": [ 1 ],
          "hotReload": {{(hotReload ? "true" : "false")}},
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

    /// <summary>T9 预热与编译缓存 + T12 新排版与环形缓冲 + T12b/T12c 两个存储面。</summary>
    /// <param name="r">本套件结果。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <remarks>
    /// 这五项都不需要真机：缓存文件落在插件根上一级的 Temp\.cache（插件方面.md:3），存储面读的是 Config/ 与 Data/Plugin/&lt;id&gt;，
    /// 路径口径由 PluginPaths 一处定义，测试直接对着这三个位置核。
    /// </remarks>
    private static void WarmupCacheAndStorage(SuiteResult r, string root)
    {
        string warmRoot = Path.Combine(root, "warmup-root");
        WritePlugin(warmRoot, "warmone", "warmone", requires: null, version: "1.0.0", hotReload: true);
        WritePlugin(warmRoot, "warmtwo", "warmtwo", requires: null, version: "1.0.0", hotReload: true);
        WritePlugin(warmRoot, "warmoff", "warmoff", requires: null, version: "1.0.0", hotReload: false);

        // 预热：首启 cache miss，缓存文件真的落盘
        string firstRun = CaptureConsole(() => PluginRegistry.StartAt(warmRoot));
        r.Add("预热：日志有「开始预热：3 个包，并发 4」",
            firstRun.Contains("开始预热：3 个包，并发 4", StringComparison.Ordinal), Tail(firstRun));
        r.Add("预热：首启全是 cache miss",
            firstRun.Contains("warmone 预热完成：cache miss", StringComparison.Ordinal)
            && firstRun.Contains("预热结束：cache hit 0，cache miss 3", StringComparison.Ordinal), Tail(firstRun));
        string cacheDirectory = Path.GetFullPath(Path.Combine(warmRoot, "..", "Temp", ".cache"));
        string[] cachedFiles = Directory.Exists(cacheDirectory) ? Directory.GetFiles(cacheDirectory, "*.dll") : Array.Empty<string>();
        // 同一套件前几组用的插件根也在 root 下，根上一级的 Temp\.cache 是共享的：按三个预热 id 的前缀挑出本次产物
        string[] warmCached = Array.FindAll(cachedFiles, path =>
        {
            string name = Path.GetFileName(path);
            return name.StartsWith("warmone-", StringComparison.Ordinal)
                || name.StartsWith("warmtwo-", StringComparison.Ordinal)
                || name.StartsWith("warmoff-", StringComparison.Ordinal);
        });
        r.Add("预热：Temp\\.cache 里三个包各落一个 dll", warmCached.Length == 3,
            "实际 " + warmCached.Length + " 个：" + string.Join(" / ", Array.ConvertAll(warmCached, Path.GetFileName)) + "（目录 " + cacheDirectory + " 共 " + cachedFiles.Length + " 个）");
        r.Add("预热：缓存文件名是 <id>-<8位>.dll",
            warmCached.Length == 3 && Array.TrueForAll(warmCached, path =>
            {
                string name = Path.GetFileNameWithoutExtension(path);
                int dash = name.LastIndexOf('-');
                return dash > 0 && name.Length - dash - 1 == 8;
            }), string.Join(" / ", Array.ConvertAll(warmCached, Path.GetFileName)));
        r.Add("预热：预热结束后三个都运行中", PluginRegistry.Hosts.Count == 3 && AllRunning(), DescribeAll());

        // 列表：hotReload=false 的行尾带 (不热重载)
        string listOutput = RunCommand("plugins");
        string offRow = PluginLine(listOutput, "warmoff");
        r.Add("列表：hotReload 为 false 的行尾带「(不热重载)」",
            offRow.Contains("(不热重载)", StringComparison.Ordinal), offRow.Length == 0 ? Tail(listOutput) : offRow);
        r.Add("列表：hotReload 为 true 的行不带「(不热重载)」",
            !PluginLine(listOutput, "warmone").Contains("(不热重载)", StringComparison.Ordinal),
            PluginLine(listOutput, "warmone"));

        // 二启：缓存命中
        PluginRegistry.Stop();
        string secondRun = CaptureConsole(() => PluginRegistry.StartAt(warmRoot));
        r.Add("预热：二启日志是 cache hit 3 / miss 0",
            secondRun.Contains("预热结束：cache hit 3，cache miss 0", StringComparison.Ordinal), Tail(secondRun));
        r.Add("预热：二启每包都报 cache hit",
            secondRun.Contains("预热完成：cache hit", StringComparison.Ordinal), Tail(secondRun));

        // 预热命中的同时，编译器自己那一行也要出，耗时必须是毫秒数
        string cacheHitLine = LineStartingWith(secondRun, "[plugin:warmone] 编译缓存命中，耗时");
        string hitMsText = cacheHitLine.Length == 0
            ? string.Empty
            : cacheHitLine["[plugin:warmone] 编译缓存命中，耗时 ".Length..].Replace(" ms", string.Empty);
        r.Add("预热：二启带编译器级「编译缓存命中，耗时 N ms」",
            int.TryParse(hitMsText, out int hitMs) && hitMs >= 0,
            cacheHitLine.Length == 0 ? Tail(secondRun) : cacheHitLine);
        PluginRegistry.Stop();

        // errors：真实编译失败的条目带四件套（码 + 位置 + 源码行 + 脱字符）
        string brokenRoot = Path.Combine(root, "diag-root");
        WritePlugin(brokenRoot, "diagone", "diagone", requires: null, version: "1.0.0");
        string compilesBefore = File.ReadAllText(Path.Combine(brokenRoot, "diagone", "Plugin.cs"));
        File.WriteAllText(Path.Combine(brokenRoot, "diagone", "Plugin.cs"),
            compilesBefore.Replace("return null;", "return 不存在的名字;", StringComparison.Ordinal),
            new UTF8Encoding(false));

        PluginRegistry.StartAt(brokenRoot);
        string brokenErrors = RunCommand("plugins", "errors");
        r.Add("errors：编译失败条目带码与中文名", brokenErrors.Contains("E130 编译失败", StringComparison.Ordinal), Tail(brokenErrors));
        r.Add("errors：带包内路径:行:列",
            ErrorLocationLine(brokenErrors).Contains("Plugin.cs:", StringComparison.Ordinal), ErrorLocationLine(brokenErrors));
        r.Add("errors：带源码行与脱字符",
            brokenErrors.Contains("不存在的名字", StringComparison.Ordinal)
            && brokenErrors.Contains("^", StringComparison.Ordinal), Tail(brokenErrors));

        // errors：环形缓冲只留最近 20 条（直接打 Record，测缓冲本身，不依赖某个编译点重复触发）
        // 命令只在插件系统起来时可读，所以这一组放在 Stop() 之前
        for (int i = 0; i < 22; i++)
        {
            PluginDiagnostics.Record(new PluginDiagnostic
            {
                PluginId = "fifoprobe",
                Code = PluginErrors.CompileError,
                Message = "第 " + (i + 1) + " 次",
            });
        }

        IReadOnlyList<PluginDiagnostic> snapshot = PluginDiagnostics.Snapshot();
        r.Add("errors：快照最多留 20 条",
            snapshot.Count == PluginDiagnostics.Capacity,
            "实际 " + snapshot.Count + " / 容量 " + PluginDiagnostics.Capacity);
        r.Add("errors：留下的是最后 20 条（队首第 3 次、队尾第 22 次）",
            snapshot.Count == PluginDiagnostics.Capacity
            && snapshot[0].Message == "第 3 次" && snapshot[snapshot.Count - 1].Message == "第 22 次",
            snapshot.Count == 0 ? "快照为空" : snapshot[0].Message + " → " + snapshot[snapshot.Count - 1].Message);
        r.Add("errors：累计条数大于快照条数（旧记录被丢）",
            PluginDiagnostics.TotalRecorded > snapshot.Count,
            "累计 " + PluginDiagnostics.TotalRecorded + " / 快照 " + snapshot.Count);

        string fullErrors = RunCommand("plugins", "errors");
        r.Add("errors：满之后输出带「这里只列最近 20 次」",
            fullErrors.Contains("这里只列最近 20 次", StringComparison.Ordinal), Tail(fullErrors));
        PluginRegistry.Stop();

        // T12c 数据面：路径口径 Data/Plugin/<id>
        PluginDataStore dataStore = PluginDataStore.For("qqbot");
        r.Add("数据面：Directory 等于 Data/Plugin/<id>",
            string.Equals(dataStore.Directory, PluginPaths.DataDirectory("qqbot"), StringComparison.Ordinal),
            dataStore.Directory);
        PluginDataStore badData = PluginDataStore.For("..");
        r.Add("数据面：非法 id 返回空路径且不可用", !badData.IsUsable && badData.Directory.Length == 0, badData.Reason);

        // T12b 配置面：写读往返、只改已有键、中文名读 &中文名
        string configId = "cfgprobe" + Guid.NewGuid().ToString("N")[..6];
        string configPath = PluginPaths.ConfigFile(configId);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, "端口=9000 #服务端口\n名字=群机器人\n", new UTF8Encoding(false));
        PluginConfigStore configStore = PluginConfigStore.For(configId);
        r.Add("配置面：读得到已有的键", string.Equals(configStore.Get("端口"), "9000", StringComparison.Ordinal),
            configStore.Get("端口") ?? "null");
        r.Add("配置面：中文名读文件行尾的 #中文名",
            string.Equals(configStore.ChineseName("端口"), "服务端口", StringComparison.Ordinal),
            configStore.ChineseName("端口"));
        configStore.Set("端口", "9090");
        r.Add("配置面：能改写已有键",
            string.Equals(configStore.Get("端口"), "9090", StringComparison.Ordinal), configStore.Get("端口") ?? "null");
        r.Add("配置面：改完落盘成一項一行的键值对",
            File.Exists(configPath)
            && File.ReadAllText(configPath, Encoding.UTF8).Contains("端口=9090", StringComparison.Ordinal),
            File.Exists(configPath) ? File.ReadAllText(configPath, Encoding.UTF8) : "文件不存在");
        r.Add("配置面：改键不丢中文名",
            File.Exists(configPath)
            && File.ReadAllText(configPath, Encoding.UTF8).Contains("端口=9090 &服务端口", StringComparison.Ordinal),
            File.Exists(configPath) ? File.ReadAllText(configPath, Encoding.UTF8) : "文件不存在");
        r.Add("配置面：.tmp 中间文件不残留", !File.Exists(configPath + ".tmp"), "存在 .tmp");
        configStore.Set("新键", "值");
        r.Add("配置面：插件侧可以新增键（控制台的限制在命令层）",
            string.Equals(configStore.Get("新键"), "值", StringComparison.Ordinal), configStore.Get("新键") ?? "null");
        configStore.Set("端口", null);
        r.Add("配置面：Set(key, null) 删掉这个键", configStore.Get("端口") is null, configStore.Get("端口") ?? "null");

        PluginConfigStore badConfig = PluginConfigStore.For("../etc");
        r.Add("配置面：id 含路径分隔符时不可用（不许跳出 Config 目录）",
            !badConfig.IsUsable && badConfig.FilePath.Length == 0, badConfig.Reason);
    }

    /// <summary>T12 的「已关闭但未回收」行与「已回收不列」+ T12b 的 config &lt;插件ID&gt; 两个入口。</summary>
    /// <param name="r">本套件结果。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <param name="marker">标记文件路径，插件的 Enter/Exit 写进它。</param>
    /// <remarks>
    /// 未回收那一条不用构造假状态：插件自己起一个常驻线程把自己钉住，宿主卸载判定必然失败，
    /// 这条路径就是那一行提示的来由。config &lt;插件ID&gt; 注册在 ZxmsCommands（要 20 多个注入依赖），
    /// 这里只调它的私有入口与 internal 的逐行处理，文案仍取自产品代码，测试不另抄一份。
    /// </remarks>
    private static void MemoryResidueAndPluginConfig(SuiteResult r, string root, string marker)
    {
        string pluginRoot = Path.Combine(root, "residue-root");
        WriteFilePackage(pluginRoot, "pinone", ManifestJson("pinone", requires: null, version: "1.0.0", hotReload: true),
            new Dictionary<string, string> { ["Plugin.cs"] = PinnedSource });
        WritePlugin(pluginRoot, "cleanone", "cleanone", requires: null, version: "1.0.0", hotReload: true);
        WriteFilePackage(pluginRoot, "brokenone", ManifestJson("brokenone", requires: null, version: "1.0.0"),
            new Dictionary<string, string> { ["Plugin.cs"] = BrokenSource });
        if (File.Exists(marker)) File.Delete(marker);

        bool started = PluginRegistry.StartAt(pluginRoot);
        r.Add("mem 未回收：StartAt 返回 true，两个能进的都运行中，编译失败的落 CompileFailed",
            started && FindState("pinone")?.Kind == PluginStateKind.Running
            && FindState("cleanone")?.Kind == PluginStateKind.Running
            && FindState("brokenone")?.Kind == PluginStateKind.CompileFailed,
            "返回 " + started + " / " + DescribeAll());

        string memRunning = RunCommand("plugins", "mem");
        string pinRow = MemRow(memRunning, "pinone");
        r.Add("mem 未回收：运行中的行不带未回收提示",
            pinRow.Length > 0 && !pinRow.Contains("未回收", StringComparison.Ordinal),
            pinRow.Length == 0 ? Tail(memRunning) : pinRow);
        r.Add("mem 未回收：从没进过宿主的编译失败包不列也不计",
            MemRow(memRunning, "brokenone").Length == 0, Tail(memRunning));

        string disablePin = RunCommand("plugins", "disable", "pinone");
        r.Add("mem 未回收：被线程钉住的包关闭后状态是 Residue",
            FindState("pinone")?.Kind == PluginStateKind.Residue, FindState("pinone")?.Describe() ?? "没找到");
        r.Add("mem 未回收：关闭输出自己承认装配上下文没回收",
            disablePin.Contains("但装配上下文未回收", StringComparison.Ordinal), Tail(disablePin));

        string disableClean = RunCommand("plugins", "disable", "cleanone");
        r.Add("mem 未回收：干净关闭的包状态是已关闭",
            FindState("cleanone")?.Kind == PluginStateKind.Stopped, FindState("cleanone")?.Describe() ?? "没找到");

        string memAfter = RunCommand("plugins", "mem");
        string leakedRow = MemRow(memAfter, "pinone");
        r.Add("mem 未回收：未回收那一行带「⚠ 已关闭但未回收」",
            leakedRow.Contains("已关闭但未回收", StringComparison.Ordinal),
            leakedRow.Length == 0 ? Tail(memAfter) : leakedRow);
        r.Add("mem 未回收：已回收干净的包不列",
            MemRow(memAfter, "cleanone").Length == 0, Tail(memAfter));

        // 合计必须等于唯一显示那一行的体积：既证明「只算显示项」，也证明未回收的照样计入
        string[] leakedParts = leakedRow.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string leakedSize = leakedParts.Length >= 3 ? leakedParts[1] + " " + leakedParts[2] : string.Empty;
        string totalLine = LineStartingWith(memAfter, "合计 ");
        r.Add("mem 未回收：合计等于唯一显示行的体积（未回收的计入、已回收的不计）",
            leakedSize.Length > 0 && string.Equals(totalLine, "合计 " + leakedSize, StringComparison.Ordinal),
            "行「" + leakedRow + "」/ 合计「" + totalLine + "」");
        r.Note("[实测] mem 未回收 " + leakedRow + " / " + totalLine);
        r.Note("[实测] 干净关闭 " + Tail(disableClean));

        // T12b：config <未知 id> 只提示一行，不动任何状态
        string unknownId = "zzz-没有这个插件";
        string unknownOutput = CaptureConsole(() => CallEnterPluginConfig(unknownId));
        r.Add("config：未知 id 提示逐字",
            unknownOutput.Contains("没有这个插件:" + unknownId + "(输入 plugins 看插件清单)", StringComparison.Ordinal),
            Tail(unknownOutput));
        r.Add("config：未知 id 不把配置模式打开", !ZxmsCommands.PluginConfigActive,
            "Active=" + ZxmsCommands.PluginConfigActive);

        // T12b：config <已有 id> 进交互模式，只能改文件里已有的键
        string configId = "cleanone";
        string configPath = PluginPaths.ConfigFile(configId);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, "端口=9000 #服务端口\n名字=群机器人\n", new UTF8Encoding(false));
        PluginConfigStore store = PluginConfigStore.For(configId);
        r.Add("config：插件先写进文件的键读得到",
            string.Equals(store.Get("端口"), "9000", StringComparison.Ordinal), store.Get("端口") ?? "null");

        string enterOutput = CaptureConsole(() => CallEnterPluginConfig(configId));
        r.Add("config：进交互模式先打该插件的配置表，首行逐字",
            enterOutput.Contains("插件配置项(" + configId + ";只能改已有的键,不能增删):", StringComparison.Ordinal),
            Tail(enterOutput));
        r.Add("config：配置表列头照全局配置模式的五列",
            enterOutput.Contains("中文名", StringComparison.Ordinal)
            && enterOutput.Contains("键名", StringComparison.Ordinal)
            && enterOutput.Contains("当前值", StringComparison.Ordinal)
            && enterOutput.Contains("类型", StringComparison.Ordinal)
            && enterOutput.Contains("作用", StringComparison.Ordinal),
            Tail(enterOutput));
        r.Add("配置表：中文名读旧写法 #中文名",
            enterOutput.Contains("服务端口", StringComparison.Ordinal)
            && enterOutput.Contains("数字", StringComparison.Ordinal)
            && enterOutput.Contains("字符串", StringComparison.Ordinal),
            Tail(enterOutput));
        r.Add("config：进交互模式带退出提示",
            enterOutput.Contains("已进入插件配置模式(" + configId + "):输入 <键名|中文名> <键值> 修改,输入 exitc 退出",
                StringComparison.Ordinal),
            Tail(enterOutput));
        r.Add("config：交互模式真的开着", ZxmsCommands.PluginConfigActive,
            "Active=" + ZxmsCommands.PluginConfigActive);

        string setOutput = CaptureConsole(() => ZxmsCommands.HandlePluginConfigLine("端口 9090"));
        r.Add("config：改已有的键，值落到该插件的配置面",
            string.Equals(store.Get("端口"), "9090", StringComparison.Ordinal), store.Get("端口") ?? "null");
        r.Add("config：改键的日志逐字带新值",
            setOutput.Contains("端口(服务端口)已设置为 9090", StringComparison.Ordinal), Tail(setOutput));

        byte[] beforeRejectedSet = File.ReadAllBytes(configPath);
        string rejectedOutput = CaptureConsole(() => ZxmsCommands.HandlePluginConfigLine("端口 50 %"));
        r.Add("config：拒写输出原因且不报已设置",
            rejectedOutput.Contains("端口 未写入：", StringComparison.Ordinal)
            && rejectedOutput.Contains("[plugin:cleanone] 配置值", StringComparison.Ordinal)
            && !rejectedOutput.Contains("已设置为", StringComparison.Ordinal)
            && store.Get("端口") == "9090"
            && beforeRejectedSet.SequenceEqual(File.ReadAllBytes(configPath)), Tail(rejectedOutput));
        r.Note("[实测] 控制台拒写 " + Tail(rejectedOutput));

        string cnOutput = CaptureConsole(() => ZxmsCommands.HandlePluginConfigLine("名字 新名字"));
        r.Add("config：用中文名也能改键",
            string.Equals(store.Get("名字"), "新名字", StringComparison.Ordinal), store.Get("名字") ?? "null");

        string newKeyOutput = CaptureConsole(() => ZxmsCommands.HandlePluginConfigLine("新键 1"));
        r.Add("config：不许新增键，提示逐字且真的没写进去",
            newKeyOutput.Contains("没有这个配置项:新键", StringComparison.Ordinal) && store.Get("新键") is null,
            Tail(newKeyOutput));

        string exitOutput = CaptureConsole(() => ZxmsCommands.HandlePluginConfigLine("exitc"));
        r.Add("config：exitc 退出交互模式",
            !ZxmsCommands.PluginConfigActive && exitOutput.Contains("已退出插件配置模式", StringComparison.Ordinal),
            Tail(exitOutput));

        try
        {
            if (File.Exists(configPath)) File.Delete(configPath);
        }
        catch (IOException)
        {
            // 删不掉只影响测试目录整洁，不影响结论
        }
    }

    /// <summary>调 ZxmsCommands 的私有入口 <c>config &lt;插件ID&gt;</c>；它挂在 20 多个注入依赖的命令表上，测试只借这一句。</summary>
    /// <param name="id">插件 id。</param>
    private static void CallEnterPluginConfig(string id)
    {
        MethodInfo method = typeof(ZxmsCommands).GetMethod("EnterPluginConfig", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ZxmsCommands 里找不到私有方法 EnterPluginConfig");
        method.Invoke(null, new object[] { id });
    }

    /// <summary>取插件列表里某个插件那一行（行首是 <c>[plugin] &lt;id&gt;</c>）；没有返回空串。</summary>
    /// <param name="text">控制台全文。</param>
    /// <param name="id">插件 id。</param>
    /// <returns>整行文本。</returns>
    private static string PluginLine(string text, string id)
    {
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r').TrimStart();
            if (line.StartsWith("[plugin] " + id + " ", StringComparison.Ordinal)) return line;
        }

        return string.Empty;
    }

    /// <summary>取 errors 输出里第一条缩进两格的位置行（包内路径:行:列）。</summary>
    /// <param name="text">控制台全文。</param>
    /// <returns>整行文本；没有返回空串。</returns>
    private static string ErrorLocationLine(string text)
    {
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("  ", StringComparison.Ordinal) && line.Contains("Plugin.cs:", StringComparison.Ordinal))
            {
                return line.Trim();
            }
        }

        return string.Empty;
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
