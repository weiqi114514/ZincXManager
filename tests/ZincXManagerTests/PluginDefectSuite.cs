using System; // Exception、StringComparison、Convert
using System.Collections; // IEnumerable：反射拿到的残留列表
using System.Collections.Generic; // List、IReadOnlyList
using System.IO; // File、Path、Directory
using System.Linq; // Any、Select
using System.Reflection; // MethodInfo、BindingFlags
using System.Runtime.CompilerServices; // ITuple：反射返回的 ValueTuple
using System.Text; // UTF8Encoding
using System.Threading.Tasks; // Task
using ZincXManagerServer.Plugins; // DeclContract、DeclFile、PluginConfigStore、PluginErrors、PluginLoadContext、PluginRegistry
using ZincXManagerShared.Command; // CommandHandler：走真实命令分发。
using ZincXManagerShared.Logging; // Logger：捕获控制台拒绝原因。

namespace ZincXManagerTests;

/// <summary>
/// 套件 46:插件审查缺陷回归。逐条钉住本轮修掉的缺陷,防止回退。
/// <para>覆盖:导出命名空间跨文件绕过(E160)、配置中文名标记 &amp;(含旧 # 兼容)、卸载残留账目跨 Stop、
/// 宿主程序集不进插件编译引用集。纯进程内,不起 ZXMS。</para>
/// </summary>
public static class PluginDefectSuite
{
    /// <summary>跨文件用例的插件 id,必须等于导出命名空间第一段。</summary>
    private const string CrossFileId = "s46cross";

    /// <summary>跑一遍,结果追加到 results。</summary>
    /// <param name="results">总表。</param>
    public static async Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "46 插件缺陷回归(跨文件契约 / 配置标记 / 残留 / 引用集)" };
        results.Add(r);

        try
        {
            CrossFileContract(r);
            ConfigMarkAndLegacy(r);
            RunConfigMarkerCases(r);
            ResidueAcrossStop(r);
            HostAssembliesExcluded(r);
            EnableMissingDependency(r);
            RejectUnavailableUpstreamAtEveryEntry(r);
            KeepHostedStateWhenUpstreamUnavailable(r);
        }
        catch (Exception ex)
        {
            r.Fatal = ex.GetType().Name + ": " + ex.Message;
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// 第 4 道门按命名空间收集:标记写在 A 文件、非法声明写在 B 文件的同一命名空间里也必须拒收。
    /// 修之前只按单文件判,第二个文件里没有标记就被当成「没导出」放行。
    /// </summary>
    private static void CrossFileContract(SuiteResult r)
    {
        // 1. 非法声明(带方法的 sealed 类)躲在第二个文件
        DeclCheckResult hidden = DeclContract.CollectExports(CrossFileId, new[]
        {
            new DeclFile("a.cs", "[assembly: ZincXManager.PluginApi.Export(\"" + CrossFileId + "\")]\nnamespace " + CrossFileId + " { public interface IContract { string Get(); } }"),
            new DeclFile("b.cs", "namespace " + CrossFileId + " { public sealed class Sneaky { public void Run() { } } }"),
        });
        r.Add("跨文件：标记在 a.cs、非法类在 b.cs → E160",
            !hidden.Passed && hidden.ErrorCode == PluginErrors.ContractShape,
            hidden.ErrorCode + " " + (hidden.Detail ?? "(null)"));
        r.Add("跨文件：文案点名越界的类 Sneaky",
            (hidden.Detail ?? string.Empty).Contains("Sneaky", StringComparison.Ordinal),
            hidden.Detail ?? "(null)");
        r.Add("跨文件：失败时不登记任何导出类型", hidden.Types.Count == 0, hidden.Types.Count.ToString());

        // 2. 同一命名空间拆两文件、两份都是合法契约 → 通过,且类型合并
        DeclCheckResult legal = DeclContract.CollectExports(CrossFileId, new[]
        {
            new DeclFile("a.cs", "[assembly: ZincXManager.PluginApi.Export(\"" + CrossFileId + "\")]\nnamespace " + CrossFileId + " { public interface IContract { string Get(); } }"),
            new DeclFile("b.cs", "namespace " + CrossFileId + " { public enum Color { Red } }"),
        });
        r.Add("跨文件：两份都是合法契约 → 通过", legal.Passed, legal.ErrorCode + " " + (legal.Detail ?? "(null)"));
        r.Add("跨文件：两个文件的类型都登记进导出面", legal.Types.Count == 2,
            string.Join(",", legal.Types.Select(t => t.Name + ":" + t.Kind)));

        // 3. 第二个文件放 delegate（允许的形态）也不能被误杀
        DeclCheckResult withDelegate = DeclContract.CollectExports(CrossFileId, new[]
        {
            new DeclFile("a.cs", "[assembly: ZincXManager.PluginApi.Export(\"" + CrossFileId + "\")]\nnamespace " + CrossFileId + " { public interface IContract { string Get(); } }"),
            new DeclFile("b.cs", "namespace " + CrossFileId + " { public delegate void Callback(int value); }"),
        });
        r.Add("跨文件：delegate 写在第二个文件仍通过", withDelegate.Passed,
            withDelegate.ErrorCode + " " + (withDelegate.Detail ?? "(null)"));
        r.Add("跨文件：delegate 也计入导出类型", withDelegate.Types.Count == 2, withDelegate.Types.Count.ToString());
    }

    /// <summary>
    /// 配置中文名标记是 &amp;（2026-12-06 口径）；旧文件里的「空白 + # + 汉字」仍要读回中文名，
    /// 而 #fff 这类值不能被当成元数据。
    /// </summary>
    private static void ConfigMarkAndLegacy(SuiteResult r)
    {
        string markId = "s46cfgmark";
        string legacyId = "s46cfglegacy";
        string markFile = PluginPaths.ConfigFile(markId);
        string legacyFile = PluginPaths.ConfigFile(legacyId);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(markFile)!);
            File.WriteAllText(markFile,
                "端口=9090 &服务端口\n名字=群机器人 &群名 改了要重启\n; 分号整行注释\n# 井号整行注释\n颜色=#fff\n",
                new UTF8Encoding(false));
            PluginConfigStore mark = PluginConfigStore.For(markId);
            r.Add("& 标记：中文名读得回", mark.ChineseName("端口") == "服务端口", mark.ChineseName("端口"));
            r.Add("& 标记：值本身不带中文名", mark.Get("端口") == "9090", mark.Get("端口") ?? "(null)");
            r.Add("& 标记：中文名后的提示不进中文名", mark.ChineseName("名字") == "群名 改了要重启", mark.ChineseName("名字"));
            r.Add("& 标记：整行 # / ; 注释不算配置项", mark.Items.Count == 3, mark.Items.Count.ToString());
            r.Add("#fff 这类值不被当元数据", mark.Get("颜色") == "#fff", mark.Get("颜色") ?? "(null)");

            // 落盘必须写成 &，读回仍一致（中文名不丢）
            mark.Set("新增", "7");
            string saved = File.ReadAllText(markFile, Encoding.UTF8);
            r.Add("落盘写法是「值 &中文名」", saved.Contains("&服务端口", StringComparison.Ordinal), Tail(saved));
            PluginConfigStore reread = ReopenStore(markId);
            r.Add("写盘后重新读回中文名不丢", reread.ChineseName("端口") == "服务端口", reread.ChineseName("端口"));
            r.Add("写盘后值仍是纯值", reread.Get("端口") == "9090", reread.Get("端口") ?? "(null)");

            // 旧写法 #中文名 仍要能读
            File.WriteAllText(legacyFile, "端口=9090 #服务端口\n", new UTF8Encoding(false));
            PluginConfigStore legacy = PluginConfigStore.For(legacyId);
            r.Add("旧写法 #中文名：值切干净", legacy.Get("端口") == "9090", legacy.Get("端口") ?? "(null)");
            r.Add("旧写法 #中文名：中文名读得回", legacy.ChineseName("端口") == "服务端口", legacy.ChineseName("端口"));
        }
        finally
        {
            DeleteQuiet(markFile);
            DeleteQuiet(legacyFile);
            ForgetStore(markId);
            ForgetStore(legacyId);
        }
    }

    /// <summary>拒绝元数据形态，逐条隔离键并核对拒写后的内存、文件与重读结果。</summary>
    private static void RunConfigMarkerCases(SuiteResult r)
    {
        const string id = "s46cfgguard";
        string file = PluginPaths.ConfigFile(id);
        try
        {
            PluginConfigStore store = PluginConfigStore.For(id);
            (string Title, string Value)[] rejected =
            {
                ("tab 空白 + &", "a\t&b"),
                ("全角空格 + &", "a\u3000&b"),
                ("& 开头", "&x"),
                ("% 开头", "%d"),
                ("空格 + %", "50 %"),
                ("空格 + &", "a &b"),
                ("旧写法 #中文", "a #中文"),
                ("旧写法 #中", "a #中"),
            };
            for (int index = 0; index < rejected.Length; index++)
            {
                var item = rejected[index];
                string key = "rejected" + index;
                string newKey = "new" + index;
                store.Set(key, "旧值");
                byte[] before = File.ReadAllBytes(file);
                store.Set(key, item.Value);
                string? current = store.Get(key);
                bool accepted = store.TrySet(newKey, item.Value, out string? reason);
                byte[] after = File.ReadAllBytes(file);
                bool newMissing = store.Get(newKey) is null;
                store = ReopenStore(id);
                string? reread = store.Get(key);
                bool diskMissing = store.Get(newKey) is null;
                string detail = $"CASE|reject-value|input={ProbeText(item.Value)}|accepted={accepted}|get={current}|bytes={before.Length}/{after.Length}|unchanged={before.SequenceEqual(after)}|newMissing={newMissing}|reread={reread}|diskMissing={diskMissing}|reason={reason}";
                r.Add("配置守卫：" + item.Title + " 拒写且保留旧值与文件",
                    !accepted && current == "旧值" && reread == "旧值"
                    && before.SequenceEqual(after) && newMissing && diskMissing, detail);
                r.Note(detail);
            }

            string[] allowed = { "50%", "http://x/?a=1&b=2", "base #fff", "main #1", "#fff #00ff00" };
            for (int index = 0; index < allowed.Length; index++)
            {
                string value = allowed[index];
                string key = "allowed" + index;
                bool accepted = store.TrySet(key, value, out string? reason);
                string? current = store.Get(key);
                store = ReopenStore(id);
                string? reread = store.Get(key);
                string detail = $"CASE|allow-value|input={ProbeText(value)}|accepted={accepted}|get={current}|reread={reread}|reason={reason ?? "无"}";
                r.Add("配置守卫：普通值放行 " + value,
                    accepted && current == value && reread == value, detail);
                r.Note(detail);
            }

            string[] allowedKeys = { "&k", "%k", "a\t&b", "a\u3000&b", "a %b", "a&b", "a%b", "k#1" };
            foreach (string key in allowedKeys)
            {
                bool accepted = store.TrySet(key, "新值", out string? reason);
                string? current = store.Get(key);
                string saved = File.ReadAllText(file, Encoding.UTF8);
                store = ReopenStore(id);
                string? reread = store.Get(key);
                bool exactLine = saved.Split('\n').Contains(key + "=新值", StringComparer.Ordinal);
                string detail = $"CASE|allow-key|input={ProbeText(key)}|accepted={accepted}|get={current}|reread={reread}|exactLine={exactLine}|reason={reason ?? "无"}";
                r.Add("配置守卫：普通键放行「" + ProbeText(key) + "」",
                    accepted && current == "新值" && reread == "新值" && exactLine, detail);
                r.Note(detail);
            }

            string[] keys = { "a=b", " k", "k ", "k\u3000", "#k", ";k" };
            for (int index = 0; index < keys.Length; index++)
            {
                string key = keys[index];
                string sentinel = "sentinel" + index;
                store.Set(sentinel, "旧值");
                byte[] before = File.ReadAllBytes(file);
                bool accepted = store.TrySet(key, "新值", out string? reason);
                byte[] after = File.ReadAllBytes(file);
                bool newMissing = store.Get(key) is null;
                store = ReopenStore(id);
                bool diskMissing = store.Get(key) is null;
                string? reread = store.Get(sentinel);
                string detail = $"CASE|reject-key|input={ProbeText(key)}|accepted={accepted}|bytes={before.Length}/{after.Length}|unchanged={before.SequenceEqual(after)}|newMissing={newMissing}|reread={reread}|diskMissing={diskMissing}|reason={reason}";
                r.Add("配置守卫：拒绝违规键名「" + key + "」",
                    !accepted && newMissing && diskMissing && reread == "旧值"
                    && before.SequenceEqual(after) && (reason ?? "").Contains("配置键", StringComparison.Ordinal), detail);
                r.Note(detail);
            }

            const string fixture = "; 分号注释\n# 井号注释\n#k=1\nnormal=旧值\n";
            string[] preservedLines = { "; 分号注释", "# 井号注释", "#k=1" };
            foreach (string key in new[] { "#k", ";k" })
            {
                File.WriteAllText(file, fixture, new UTF8Encoding(false));
                store = ReopenStore(id);
                byte[] before = File.ReadAllBytes(file);
                bool accepted = store.TrySet(key, "新值", out string? reason);
                byte[] after = File.ReadAllBytes(file);
                bool linesPresent = preservedLines.All(line => File.ReadAllText(file, Encoding.UTF8)
                    .Split('\n').Contains(line, StringComparer.Ordinal));
                store = ReopenStore(id);
                bool acceptedAfterReopen = store.TrySet(key, "新值", out _);
                byte[] afterReopen = File.ReadAllBytes(file);
                bool linesAfterReopen = preservedLines.All(line => File.ReadAllText(file, Encoding.UTF8)
                    .Split('\n').Contains(line, StringComparer.Ordinal));
                string detail = $"CASE|guard-before-load|input={key}|accepted={accepted}|unchanged={before.SequenceEqual(after)}|lines={linesPresent}|reopenAccepted={acceptedAfterReopen}|reopenUnchanged={before.SequenceEqual(afterReopen)}|reopenLines={linesAfterReopen}|reason={reason}";
                r.Add("配置守卫：加载前拒绝「" + key + "」并保留原文",
                    !accepted && !acceptedAfterReopen && linesPresent && linesAfterReopen
                    && before.SequenceEqual(after) && before.SequenceEqual(afterReopen), detail);
                r.Note(detail);
            }
        }
        finally
        {
            DeleteQuiet(file);
            ForgetStore(id);
        }
    }

    /// <summary>把探针中的不可见空白写成可核对的文本。</summary>
    private static string ProbeText(string text) => text.Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\u3000", "\\u3000", StringComparison.Ordinal);

    /// <summary>
    /// 卸载残留账目在 reload 那次 Stop(preserveClosed: true) 之后必须还在:
    /// 清 _states 不能把残留一起抹掉，否则 plugins mem 报不出来。
    /// </summary>
    private static void ResidueAcrossStop(SuiteResult r)
    {
        Type registry = typeof(PluginRegistry);
        MethodInfo? record = registry.GetMethod("RecordResidueLocked", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo? stopPreserve = registry.GetMethod("Stop", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(bool) }, null);
        MethodInfo? stopAll = registry.GetMethod("Stop", BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
        MethodInfo? outside = registry.GetMethod("ResiduesOutsideStatesLocked", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? hosts = registry.GetField("_hosts", BindingFlags.NonPublic | BindingFlags.Static);
        if (record is null || stopPreserve is null || stopAll is null || outside is null || hosts is null)
        {
            r.Add("残留账目的内部成员可反射到", false, "RecordResidueLocked / Stop(bool) / Stop() / ResiduesOutsideStatesLocked / _hosts 有缺");
            return;
        }

        r.Add("残留账目的内部成员可反射到", true, "五处都在");

        const string pinId = "s46pin";
        var context = new PluginLoadContext(pinId);
        try
        {
            record.Invoke(null, new object?[] { pinId, context, 4096L });
            record.Invoke(null, new object?[] { pinId, context, 4096L }); // 同一上下文只记一次
            r.Add("同一装配上下文只记一笔残留", CountResidue(outside, pinId) == 1, CountResidue(outside, pinId).ToString());

            int hostCount = ((IList?)hosts.GetValue(null))?.Count ?? -1;
            if (hostCount != 0)
            {
                r.Note("前面套件还有 " + hostCount + " 个宿主，跳过 Stop 跨代用例");
            }
            else
            {
                stopPreserve.Invoke(null, new object?[] { true });
                r.Add("Stop(preserveClosed: true) 后残留仍可见", CountResidue(outside, pinId) == 1,
                    CountResidue(outside, pinId).ToString());
                r.Add("Stop(preserveClosed: true) 后体积保留 4096", ResidueBytes(outside, pinId) == 4096L,
                    ResidueBytes(outside, pinId).ToString());

                stopAll.Invoke(null, null);
                r.Add("进程级 Stop() 后残留账目清空", CountResidue(outside, pinId) == 0, CountResidue(outside, pinId).ToString());
            }
        }
        finally
        {
            GC.KeepAlive(context);
        }
    }

    /// <summary>宿主程序集（Server / Client / OServer / 可执行体）不许进插件的编译引用集。</summary>
    private static void HostAssembliesExcluded(SuiteResult r)
    {
        IReadOnlyList<string> referenceItems = PluginCompiler.FrameworkReferenceItems
            .Select(item => item.Display ?? string.Empty)
            .ToArray();
        string[] forbidden = { "ZincXManagerServer.dll", "ZincXManagerServer.exe", "ZincXManagerOServer.dll", "ZincXManagerClient.dll" };
        foreach (string name in forbidden)
        {
            bool present = referenceItems.Any(path => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));
            r.Add("编译引用集不含宿主程序集 " + name, !present, present ? "命中了" : "未命中");
        }

        r.Add("编译引用集仍然非空", referenceItems.Count > 0, referenceItems.Count.ToString());
    }

    /// <summary>缺前置、上游关闭和版本不符在普通与强制启用时都拒绝进入。</summary>
    private static void EnableMissingDependency(SuiteResult r)
    {
        RunEnableDependencyCase(r, "missing", "临时禁用：缺前置 ghost");
        RunEnableDependencyCase(r, "closed", "临时禁用：上游已关闭 ghost");
        RunEnableDependencyCase(r, "version", "临时禁用：前置 ghost 版本 1.0.0，要求 >=2.0.0");
    }

    /// <summary>从启动状态对比启用后的状态，并检查编译与进入副作用。</summary>
    private static void RunEnableDependencyCase(SuiteResult r, string scenario, string expected)
    {
        const string id = "s46missing";
        const string markerVariable = "ZXM_S46_ENTER_MARKER";
        // 独立父目录：新缓存根是插件根上一级的 Temp\.cache，独占父目录才能保证前后快照只含本次产物
        string parent = Path.Combine(Path.GetTempPath(), "zxm-enable-dependency-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(parent, "plugins");
        string directory = Path.Combine(root, id);
        string marker = Path.Combine(root, "entered.txt");
        string? previousMarker = Environment.GetEnvironmentVariable(markerVariable);
        TextWriter previousOutput = Console.Out;
        bool previousEcho = Logger.EchoToConsole;
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "plugin.json"), """
                { "name":"s46missing", "id":"s46missing", "version":"1.0.0",
                  "description":"缺前置启用探针", "zxm":">=0.0.0", "loader":[1], "hotReload":true,
                  "requires":[{"id":"ghost","version":">=1.0.0"}], "files":[{"path":"Plugin.cs"}] }
                """, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(directory, "Plugin.cs"), """
                using System; // Environment。
                using System.IO; // File。
                using ZincXManager.PluginApi; // 插件契约。
                public sealed class MissingPlugin : IZxmPlugin
                {
                    public IPluginService? Enter(IPluginContext context)
                    {
                        File.WriteAllText(Environment.GetEnvironmentVariable("ZXM_S46_ENTER_MARKER")!, "entered");
                        return null;
                    }
                    public void Exit() { }
                }
                """, new UTF8Encoding(false));
            if (scenario != "missing")
            {
                string manifestFile = Path.Combine(directory, "plugin.json");
                if (scenario == "version")
                {
                    File.WriteAllText(manifestFile, File.ReadAllText(manifestFile).Replace(">=1.0.0", ">=2.0.0", StringComparison.Ordinal), new UTF8Encoding(false));
                }

                string upstream = Path.Combine(root, "ghost");
                Directory.CreateDirectory(upstream);
                File.WriteAllText(Path.Combine(upstream, "plugin.json"), """
                    { "name":"ghost", "id":"ghost", "version":"1.0.0", "description":"前置探针",
                      "zxm":">=0.0.0", "loader":[1], "hotReload":true, "requires":[], "files":[{"path":"Plugin.cs"}] }
                    """, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(upstream, "Plugin.cs"), """
                    using ZincXManager.PluginApi;
                    public sealed class UpstreamPlugin : IZxmPlugin
                    {
                        public IPluginService? Enter(IPluginContext context) => null;
                        public void Exit() { }
                    }
                    """, new UTF8Encoding(false));
                if (scenario == "closed")
                {
                    FieldInfo closed = typeof(PluginRegistry).GetField("_closedInMemory", BindingFlags.NonPublic | BindingFlags.Static)!;
                    ((HashSet<string>)closed.GetValue(null)!).Add("ghost");
                }
            }

            Environment.SetEnvironmentVariable(markerVariable, marker);
            PluginRegistry.StartAt(root);
            r.Add(scenario + " 启用：启动状态是临时禁用", PluginRegistry.States.Any(state =>
                state.Id == id && state.Kind == PluginStateKind.WaitingDeps && state.Describe() == expected));
            string cacheDirectory = Path.GetFullPath(Path.Combine(root, "..", "Temp", ".cache"));
            string[] cacheBefore = Directory.Exists(cacheDirectory)
                ? Directory.GetFiles(cacheDirectory) : Array.Empty<string>();
            bool beforeHasTarget = Array.Exists(cacheBefore, file =>
                Path.GetFileName(file).StartsWith(id + "-", StringComparison.Ordinal));

            CommandHandler handler = new();
            PluginRegistry.RegisterCommands(handler);
            MethodInfo dispatch = typeof(CommandHandler).GetMethod("Dispatch", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("找不到命令分发入口");
            foreach (bool force in new[] { false, true })
            {
                using var output = new StringWriter();
                Console.SetOut(output);
                Logger.EchoToConsole = true;
                dispatch.Invoke(handler, new object[] { force ? new[] { "plugins", "enable", id, "-f" } : new[] { "plugins", "enable", id } });
                Console.SetOut(previousOutput);
                string log = output.ToString();
                string mode = force ? "enable -f" : "enable";
                PluginState? state = PluginRegistry.States.FirstOrDefault(item => item.Id == id);
                string[] cacheAfter = Directory.Exists(cacheDirectory)
                    ? Directory.GetFiles(cacheDirectory) : Array.Empty<string>();
                r.Add(scenario + " 启用：" + mode + " 拒绝且未进入",
                    state?.Kind == PluginStateKind.WaitingDeps && state.Describe() == expected
                    && !PluginRegistry.StartOrder.Contains(id) && !PluginRegistry.Hosts.Any(host => host.Id == id)
                    && !beforeHasTarget && cacheBefore.SequenceEqual(cacheAfter)
                    && !log.Contains("[plugin:" + id + "] 编译", StringComparison.Ordinal)
                    && log.Contains("未进入：" + expected, StringComparison.Ordinal), log);
                r.Note("[实测 " + mode + "] " + log.Trim());
            }
        }
        finally
        {
            Console.SetOut(previousOutput);
            Logger.EchoToConsole = previousEcho;
            Environment.SetEnvironmentVariable(markerVariable, previousMarker);
            PluginRegistry.Stop();
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>枚举启动、启用、单包重载和等待依赖热加载，确认编译失败的上游阻止进入。</summary>
    private static void RejectUnavailableUpstreamAtEveryEntry(SuiteResult r)
    {
        const string id = "s46consumer";
        const string expected = "临时禁用：上游编译失败 broken（E130）";
        const string markerVariable = "ZXM_S46_RELOAD_MARKER";
        // 独占父目录：Temp\.cache 与 Temp\.tools 在插件根上一级，快照要连它们一起盯住
        string parent = Path.Combine(Path.GetTempPath(), "zxm-reload-dependency-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(parent, "plugins");
        string marker = Path.Combine(root, "entered.txt");
        string? previousMarker = Environment.GetEnvironmentVariable(markerVariable);
        TextWriter previousOutput = Console.Out;
        bool previousEcho = Logger.EchoToConsole;
        try
        {
            foreach (string pluginId in new[] { "broken", id })
            {
                string directory = Path.Combine(root, pluginId);
                Directory.CreateDirectory(directory);
                string requires = pluginId == id ? "[{\"id\":\"broken\",\"version\":\">=1.0.0\"}]" : "[]";
                File.WriteAllText(Path.Combine(directory, "plugin.json"),
                    "{\"name\":\"" + pluginId + "\",\"id\":\"" + pluginId
                    + "\",\"version\":\"1.0.0\",\"description\":\"激活入口探针\",\"zxm\":\">=0.0.0\","
                    + "\"loader\":[1],\"hotReload\":true,\"requires\":" + requires + ",\"files\":[{\"path\":\"Plugin.cs\"}]}",
                    new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(directory, "Plugin.cs"), pluginId == "broken"
                    ? "using ZincXManager.PluginApi; public sealed class Broken : IZxmPlugin { public IPluginService? Enter(IPluginContext c) => MissingType.Value; public void Exit() {} }"
                    : """
                      using System; // Environment。
                      using System.IO; // File。
                      using ZincXManager.PluginApi; // 插件契约。
                      public sealed class Consumer : IZxmPlugin
                      {
                          public IPluginService? Enter(IPluginContext context)
                          {
                              File.WriteAllText(Environment.GetEnvironmentVariable("ZXM_S46_RELOAD_MARKER")!, "entered");
                              return null;
                          }
                          public void Exit() { }
                      }
                      """, new UTF8Encoding(false));
            }

            Environment.SetEnvironmentVariable(markerVariable, marker);
            Logger.EchoToConsole = true;
            using (var output = new StringWriter())
            {
                Console.SetOut(output);
                PluginRegistry.StartAt(root);
                Console.SetOut(previousOutput);
                PluginState upstream = PluginRegistry.States.Single(state => state.Id == "broken");
                PluginState consumer = PluginRegistry.States.Single(state => state.Id == id);
                r.Add("启动入口：上游编译失败", upstream.Kind == PluginStateKind.CompileFailed, upstream.Describe());
                r.Add("启动入口：消费者保持临时禁用", consumer.Kind == PluginStateKind.WaitingDeps && consumer.Describe() == expected, consumer.Describe());
                r.Add("启动入口：无宿主且 Enter 未执行", !PluginRegistry.Hosts.Any(host => host.Id == id)
                    && !PluginRegistry.StartOrder.Contains(id) && !File.Exists(marker));
                r.Add("启动入口：日志说明未进入", output.ToString().Contains("未进入：" + expected, StringComparison.Ordinal), output.ToString());
                r.Note($"START broken = {upstream.Kind} | {upstream.Describe()}\nSTART consumer = {consumer.Kind} | {consumer.Describe()}");
                r.Note("启动入口例外：StartAt 在 Launch 前并发预热，允许创建编译缓存和 .tools；预热不建宿主、不执行 Enter。后续入口按预热后的字节与时间戳核对。");
            }

            CommandHandler handler = new();
            PluginRegistry.RegisterCommands(handler);
            MethodInfo dispatch = typeof(CommandHandler).GetMethod("Dispatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
            MethodInfo launchWaiting = typeof(PluginRegistry).GetMethod("LaunchWaiting", BindingFlags.NonPublic | BindingFlags.Static)!;
            foreach (string entry in new[] { "enable", "enable -f", "reload", "热加载" })
            {
                string[] before = SnapshotPluginFiles(root);
                using var output = new StringWriter();
                Console.SetOut(output);
                if (entry == "热加载")
                {
                    launchWaiting.Invoke(null, new object[] { new PluginCompiler(root) });
                }
                else
                {
                    string[] command = entry switch
                    {
                        "reload" => new[] { "reload", id },
                        "enable -f" => new[] { "plugins", "enable", id, "-f" },
                        _ => new[] { "plugins", "enable", id },
                    };
                    dispatch.Invoke(handler, new object[] { command });
                }

                Console.SetOut(previousOutput);
                string log = output.ToString();
                PluginState state = PluginRegistry.States.Single(item => item.Id == id);
                bool hostsAbsent = !PluginRegistry.Hosts.Any(host => host.Id == id) && !PluginRegistry.StartOrder.Contains(id);
                bool markerAbsent = !File.Exists(marker);
                bool filesUnchanged = before.SequenceEqual(SnapshotPluginFiles(root));
                r.Add(entry + " 入口：拒绝且文案不变", state.Kind == PluginStateKind.WaitingDeps && state.Describe() == expected, state.Describe());
                r.Add(entry + " 入口：无宿主", hostsAbsent);
                r.Add(entry + " 入口：Enter 未执行且无 marker", markerAbsent);
                r.Add(entry + " 入口：包、缓存与 .tools 字节和时间戳不变", filesUnchanged);
                r.Add(entry + " 入口：日志含未进入", log.Contains("未进入：" + expected, StringComparison.Ordinal), log);
                r.Add(entry + " 入口：未执行编译", !log.Contains("[plugin:" + id + "] 编译", StringComparison.Ordinal), log);
                for (int query = 1; query <= 2; query++)
                {
                    PluginState queried = PluginRegistry.States.Single(item => item.Id == id);
                    r.Add(entry + " 入口：连查 " + query + " 状态与副作用稳定",
                        queried.Kind == PluginStateKind.WaitingDeps && queried.Describe() == expected
                        && !PluginRegistry.Hosts.Any(host => host.Id == id) && !File.Exists(marker)
                        && before.SequenceEqual(SnapshotPluginFiles(root)), queried.Describe());
                }

                r.Note(entry + "_LOG_BEGIN\n" + log.Trim() + "\n" + entry + "_LOG_END\n"
                    + $"AFTER consumer = {state.Kind} | {state.Describe()}\nAFTER marker={!markerAbsent}\nAFTER hostsContainsConsumer={!hostsAbsent}\nAFTER filesUnchanged={filesUnchanged}");
            }
        }
        finally
        {
            Console.SetOut(previousOutput);
            Logger.EchoToConsole = previousEcho;
            Environment.SetEnvironmentVariable(markerVariable, previousMarker);
            PluginRegistry.Stop();
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }
    }

    /// <summary>上游重新进入失败时保留存活下游的运行状态，确保关闭命令仍能级联卸载。</summary>
    private static void KeepHostedStateWhenUpstreamUnavailable(SuiteResult r)
    {
        const string upstreamId = "s46liveup";
        const string id = "s46livechild";
        const string failureVariable = "ZXM_S46_FAIL_ENTER";
        string root = Path.Combine(Path.GetTempPath(), "zxm-live-dependency-" + Guid.NewGuid().ToString("N"));
        string? previousFailure = Environment.GetEnvironmentVariable(failureVariable);
        TextWriter previousOutput = Console.Out;
        bool previousEcho = Logger.EchoToConsole;
        try
        {
            Environment.SetEnvironmentVariable(failureVariable, null);
            foreach (string pluginId in new[] { upstreamId, id })
            {
                string directory = Path.Combine(root, pluginId);
                Directory.CreateDirectory(directory);
                string requires = pluginId == id ? "[{\"id\":\"" + upstreamId + "\",\"version\":\">=1.0.0\"}]" : "[]";
                File.WriteAllText(Path.Combine(directory, "plugin.json"),
                    "{\"name\":\"" + pluginId + "\",\"id\":\"" + pluginId
                    + "\",\"version\":\"1.0.0\",\"description\":\"存活宿主探针\",\"zxm\":\">=0.0.0\","
                    + "\"loader\":[1],\"hotReload\":true,\"requires\":" + requires + ",\"files\":[{\"path\":\"Plugin.cs\"}]}",
                    new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(directory, "Plugin.cs"), """
                    using System; // Environment、InvalidOperationException。
                    using ZincXManager.PluginApi; // 插件契约。
                    public sealed class Probe : IZxmPlugin
                    {
                        public IPluginService? Enter(IPluginContext context)
                        {
                            if (context.Self.Id == "s46liveup" && Environment.GetEnvironmentVariable("ZXM_S46_FAIL_ENTER") == "1")
                                throw new InvalidOperationException("探针进入失败");
                            return null;
                        }
                        public void Exit() { }
                    }
                    """, new UTF8Encoding(false));
            }

            PluginRegistry.StartAt(root);
            object? host = PluginRegistry.Hosts.SingleOrDefault(item => item.Id == id);
            r.Add("存活重载：初始下游宿主运行", host is not null && PluginRegistry.States.Single(item => item.Id == id).Kind == PluginStateKind.Running);
            MethodInfo stopHosts = typeof(PluginRegistry).GetMethod("StopHosts", BindingFlags.NonPublic | BindingFlags.Static)!;
            MethodInfo launch = typeof(PluginRegistry).GetMethod("Launch", BindingFlags.NonPublic | BindingFlags.Static)!;
            MethodInfo why = typeof(PluginRegistry).GetMethod("WhyCannotActivate", BindingFlags.NonPublic | BindingFlags.Static)!;
            var closed = (HashSet<string>)typeof(PluginRegistry).GetField("_closedInMemory", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            closed.Add(upstreamId);
            string? graphReason = (string?)why.Invoke(null, new object[] { id });
            closed.Remove(upstreamId);
            r.Add("存活重载：图拒绝仍返回关闭原因且保留宿主状态", graphReason == "临时禁用：上游已关闭 " + upstreamId
                && PluginRegistry.States.Single(item => item.Id == id).Kind == PluginStateKind.Running
                && ReferenceEquals(host, PluginRegistry.Hosts.SingleOrDefault(item => item.Id == id)), graphReason ?? "(null)");
            r.Note("HOSTED_GRAPH reason=" + graphReason + " | state=" + PluginRegistry.States.Single(item => item.Id == id).Describe());
            stopHosts.Invoke(null, new object[] { new[] { upstreamId }, false });
            Environment.SetEnvironmentVariable(failureVariable, "1");
            launch.Invoke(null, new object?[] { new PluginCompiler(root), upstreamId, null });
            PluginState upstream = PluginRegistry.States.Single(item => item.Id == upstreamId);
            r.Add("存活重载：上游 Enter 失败后无宿主", !PluginRegistry.Hosts.Any(item => item.Id == upstreamId), upstream.Describe());
            upstream.Kind = PluginStateKind.WaitingDeps;
            upstream.Reason = WaitingReason.UpstreamTemporarilyDisabled;
            string? reason = (string?)why.Invoke(null, new object[] { id });
            r.Add("存活重载：WaitingDeps 返回上游未就绪", reason == "临时禁用：上游未就绪 " + upstreamId, reason ?? "(null)");

            CommandHandler handler = new();
            PluginRegistry.RegisterCommands(handler);
            MethodInfo dispatch = typeof(CommandHandler).GetMethod("Dispatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
            using var output = new StringWriter();
            Console.SetOut(output);
            Logger.EchoToConsole = true;
            dispatch.Invoke(handler, new object[] { new[] { "reload", id } });
            Console.SetOut(previousOutput);
            PluginState state = PluginRegistry.States.Single(item => item.Id == id);
            r.Add("存活重载：拒绝后状态与宿主保留", state.Kind == PluginStateKind.Running
                && ReferenceEquals(host, PluginRegistry.Hosts.SingleOrDefault(item => item.Id == id)), state.Describe());
            r.Add("存活重载：日志保留拒绝原因", output.ToString().Contains("未进入：", StringComparison.Ordinal), output.ToString());
            dispatch.Invoke(handler, new object[] { new[] { "plugins", "disable", upstreamId } });
            r.Add("存活重载：disable 仍级联卸载下游", !PluginRegistry.Hosts.Any(item => item.Id == id)
                && PluginRegistry.States.Single(item => item.Id == id).Kind == PluginStateKind.WaitingDeps);
            r.Note("HOSTED_FALLBACK reason=" + reason + " | reload=" + output.ToString().Trim());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Logger.EchoToConsole = previousEcho;
            Environment.SetEnvironmentVariable(failureVariable, previousFailure);
            PluginRegistry.Stop();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>记录插件根与上一级 Temp（.cache/.tools）全部文件的字节与写入时间，识别拒绝路径的写盘副作用。</summary>
    private static string[] SnapshotPluginFiles(string root)
    {
        string parent = Path.GetDirectoryName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!;
        var rows = new List<string>();
        foreach (string baseDir in new[] { root, Path.Combine(parent, "Temp") })
        {
            if (!Directory.Exists(baseDir)) continue;
            foreach (string path in Directory.GetFiles(baseDir, "*", SearchOption.AllDirectories).OrderBy(path => path, StringComparer.Ordinal))
            {
                rows.Add(Path.GetRelativePath(parent, path) + "|" + File.GetLastWriteTimeUtc(path).Ticks + "|"
                    + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows.ToArray();
    }

    /// <summary>按 id 数残留条目。</summary>
    private static int CountResidue(MethodInfo outside, string id) => ResidueRows(outside, id).Count;

    /// <summary>取某个 id 的残留体积合计。</summary>
    private static long ResidueBytes(MethodInfo outside, string id) =>
        ResidueRows(outside, id).Sum(row => Convert.ToInt64(row.Item2));

    /// <summary>反射调用残留查询，按 id 过滤成 (id, bytes) 表。</summary>
    private static List<(string Id, long Bytes)> ResidueRows(MethodInfo outside, string id)
    {
        var rows = new List<(string, long)>();
        if (outside.Invoke(null, null) is not IEnumerable items)
        {
            return rows;
        }

        foreach (object item in items)
        {
            if (item is not ITuple tuple || tuple.Length < 2)
            {
                continue;
            }

            if (tuple[0] is string rowId && tuple[1] is long bytes && string.Equals(rowId, id, StringComparison.Ordinal))
            {
                rows.Add((rowId, bytes));
            }
        }

        return rows;
    }

    /// <summary>丢掉配置面的进程内缓存，逼下一次读盘。</summary>
    private static void ForgetStore(string id)
    {
        FieldInfo? map = typeof(PluginConfigStore).GetField("Stores", BindingFlags.NonPublic | BindingFlags.Static);
        if (map?.GetValue(null) is IDictionary stores)
        {
            stores.Remove(id);
        }
    }

    /// <summary>重新拿一份配置面（先清缓存，模拟重启后读盘）。</summary>
    private static PluginConfigStore ReopenStore(string id)
    {
        ForgetStore(id);
        return PluginConfigStore.For(id);
    }

    /// <summary>删文件，删不掉也不影响用例结论。</summary>
    private static void DeleteQuiet(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 测试产物清理失败不算用例失败
        }
    }

    /// <summary>失败取证时截尾，别把整份文件打进总表。</summary>
    private static string Tail(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length <= 300 ? trimmed : "…" + trimmed[^300..];
    }
}
