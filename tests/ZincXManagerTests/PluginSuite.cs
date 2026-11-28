using System; // StringComparison、IDisposable、InvalidOperationException
using System.Collections.Generic; // List、Dictionary
using System.Diagnostics; // Process
using System.IO; // Directory、File、Path
using System.IO.Compression; // ZipArchive、ZipArchiveMode
using System.Linq; // Where、Select、Take
using System.Reflection; // Assembly、MethodImplOptions
using System.Runtime.CompilerServices; // MethodImpl
using System.Text; // Encoding、UTF8Encoding
using System.Threading; // Thread、ManualResetEventSlim
using System.Threading.Tasks; // Task
using Microsoft.CodeAnalysis; // MetadataReference、Diagnostic、DiagnosticSeverity
using Microsoft.CodeAnalysis.CSharp; // CSharpCompilation、CSharpParseOptions、LanguageVersion
using Microsoft.CodeAnalysis.Emit; // EmitResult
using ZincXManager.PluginApi; // IZxmPlugin、IPluginService、IPluginContext、PluginDependencyException
using ZincXManagerServer.Plugins; // PluginHost、PluginLoadContext、PluginManifest、PluginErrors、PluginStateKind
using ZincXManagerShared.Logging; // Logger、LogLevel

namespace ZincXManagerTests;

/// <summary>
/// 插件运行时套件（§5 T6）：装配上下文、宿主骨架、日志与 Track 撤销。
/// <para>插件程序集由套件在临时目录现场 dotnet build 生成，不往仓库放二进制资产。</para>
/// <para>Enter/Exit/Service 的失败路径用套件内自建的假插件覆盖，不再额外编译。</para>
/// </summary>
public static class PluginSuite
{
    private const string PluginId = "hello"; // 测试插件 id
    private static byte[]? _pluginBytes; // 只构建一次的插件程序集
    private static string _buildDetail = string.Empty; // 构建失败时的诊断尾部
    private static Assembly? _pinnedAssembly; // 故意钉住的插件程序集，用来稳定复现 E164

    /// <summary>跑 T6 的验收。</summary>
    /// <param name="results">汇总结果列表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "32 插件运行时：ALC + 宿主 + Log + Track（T6）" };
        results.Add(r);

        byte[]? bytes = EnsurePluginAssembly(out string buildDetail);
        if (bytes is null)
        {
            r.Add("测试插件构建", false, buildDetail);
            return Task.CompletedTask;
        }

        r.Add("测试插件构建", true, $"{bytes.Length} 字节");
        byte[] pluginBytes = bytes;

        // 每条用例各自兜异常：runner 是跑完才打印总表，漏出去一条会让所有人的结论一起消失
        Guard(r, "日志与 Enter", () => RunLogCases(r, pluginBytes));
        Guard(r, "Track 撤销", () => RunTrackCases(r, pluginBytes));
        Guard(r, "Enter 与退出门槛", () => RunEnterFailureCases(r));
        Guard(r, "退出顺序与异常兜底", () => RunExitOrderCases(r));
        Guard(r, "P1 契约同一性", () => RunP1Case(r, pluginBytes));
        Guard(r, "卸载回收", () => RunUnloadCase(r, pluginBytes));
        Guard(r, "卸载残留 E164", () => RunResidueCase(r, pluginBytes));
        Guard(r, "依赖获取", () => RunRequireCases(r, pluginBytes));
        Guard(r, "lib/ 路由", () => RunLibRoutingCases(r));

        return Task.CompletedTask;
    }

    /// <summary>单条用例兜底：异常转成一条失败断言，不往 runner 外抛。</summary>
    private static void Guard(SuiteResult r, string label, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            r.Add($"{label} 抛异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Enter 里打四行日志：hello world、null、1000 字符、身份。</summary>
    private static void RunLogCases(SuiteResult r, byte[] bytes)
    {
        // 不 using：Exit 内部已经卸载装配上下文，重复 Dispose 只会多打一条残留噪音
        PluginHost host = NewHost(bytes);

        string output = CaptureConsole(() =>
        {
            bool entered = host.TryEnter(out string code, out string detail);
            r.Add("Enter 成功", entered, entered ? string.Empty : code + " " + detail);
        });

        r.Add("控制台出现 [plugin:hello] hello world",
            output.Contains("[plugin:hello] hello world", StringComparison.Ordinal), Tail(output));

        r.Add("Log(null) 写 (null) 且不抛",
            output.Contains("[plugin:hello] (null)", StringComparison.Ordinal), Tail(output));

        // 500 字符 + 「…」：只在插件 id 之后取正文，前缀里还有时间与线程名
        int lineLength = LongestMarkedLineLength(output, "[plugin:hello] ", out bool endsWithEllipsis);
        r.Add("Log(1000 字符) 含前缀截断到 500 + …", lineLength == 501 && endsWithEllipsis,
            $"实际 {lineLength}（含前缀），以…结尾={endsWithEllipsis}");

        // 身份由宿主给：F 版只有 id 与显示名两面，没有 api 世代号
        r.Add("Self 身份为 hello/Hello",
            output.Contains("[plugin:hello] self:hello:Hello", StringComparison.Ordinal), Tail(output));

        r.Add("Enter 后状态为运行中", host.State.Kind == PluginStateKind.Running, host.State.Describe());
        r.Add("Enter 后 IsExiting 为 false", !host.IsExiting, host.IsExiting.ToString());
        r.Add("插件返回 null 时宿主 Service 为 null", host.Service is null, host.Service?.GetType().FullName ?? "null");

        host.Exit();
        r.Add("Exit 后 IsExiting 为 true", host.IsExiting, host.IsExiting.ToString());
    }

    /// <summary>Track 的逆序、异常与退出门槛。</summary>
    private static void RunTrackCases(SuiteResult r, byte[] bytes)
    {
        (bool freed, PluginStateKind kindAfterExit, bool threwExitTrack, List<string> order) = TrackRoundTrip(bytes);
        _ = freed;
        r.Add("Exit 后两个副作用都撤销", order.Count == 2, string.Join(",", order));
        r.Add("撤销顺序为逆序 b→a", order.Count == 2 && order[0] == "b" && order[1] == "a",
            string.Join(",", order));
        r.Add("Exit 后状态为已关闭（未残留）", kindAfterExit == PluginStateKind.Stopped, kindAfterExit.ToString());
        r.Add("Exit 后 Track 抛 InvalidOperationException", threwExitTrack, string.Empty);

        r.Add("Track(null) 抛 ArgumentNullException", NullTrackRoundTrip(bytes), string.Empty);

        bool throwingOk = ThrowingTrackRoundTrip(bytes, out List<string> order3);
        r.Add("单个副作用抛异常不影响其余撤销", throwingOk, string.Join(",", order3));

        // 两线程同时 Exit：拆解只许发生一次
        int exitCount = 0; // 插件 Exit 的实际调用次数
        bool firstResult = false; // 先到线程拿到的结论
        bool secondResult = false; // 后到线程拿到的结论
        PluginStateKind concurrentKind = PluginStateKind.Compiling;
        string exitOutput = CaptureConsole(() =>
        {
            (exitCount, firstResult, secondResult, concurrentKind) = ConcurrentExitRoundTrip(bytes);
        });

        // 插件自己打的 plugin-exit 就是 Exit 调用次数，静态字段随装配上下文一起卸载读不到
        int logged = CountOccurrences(exitOutput, "[plugin:hello] plugin-exit");
        r.Add("并发 Exit 只拆解一次", logged == 1 && exitCount == 1,
            $"插件 Exit 调用 {exitCount} 次，日志出现 {logged} 次");
        r.Add("并发 Exit 两个返回值一致", firstResult == secondResult, $"{firstResult}/{secondResult}");
        r.Add("并发 Exit 后状态唯一且不是运行中", concurrentKind != PluginStateKind.Running,
            concurrentKind.ToString());
    }

    /// <summary>Enter 失败要落 E163/依赖码，退出之后不许再进入。</summary>
    private static void RunEnterFailureCases(SuiteResult r)
    {
        (string code, string detail, PluginStateKind kind, string? stateCode) = EnterThrowsRoundTrip();
        r.Add("Enter 抛异常 → E163", code == PluginErrors.EnterFailed, $"{code} {detail}");
        r.Add("Enter 抛异常 detail 形如「类型名: 消息」",
            detail.StartsWith("InvalidOperationException: ", StringComparison.Ordinal), detail);
        r.Add("Enter 抛异常后状态为编译失败", kind == PluginStateKind.CompileFailed, kind.ToString());
        r.Add("Enter 抛异常后状态码为 E163", stateCode == PluginErrors.EnterFailed, stateCode ?? "null");

        (string depCode, string depDetail, PluginStateKind depKind, string? depStateCode) = EnterDependencyFailRoundTrip();
        r.Add("Enter 抛依赖异常 → 依赖缺失码", depCode == PluginErrors.DependencyMissing, $"{depCode} {depDetail}");
        r.Add("Enter 抛依赖异常 detail 含前置与原因",
            depDetail.Contains("依赖 qqbot 不可用（NotFound）", StringComparison.Ordinal), depDetail);
        r.Add("Enter 抛依赖异常后状态为编译失败", depKind == PluginStateKind.CompileFailed, depKind.ToString());
        r.Add("Enter 抛依赖异常后状态码为依赖缺失码", depStateCode == PluginErrors.DependencyMissing,
            depStateCode ?? "null");

        (bool reEntered, string reEnterCode, string reEnterDetail) = ReEnterAfterExitRoundTrip();
        r.Add("Exit 后 TryEnter 被拒", !reEntered, reEntered.ToString());
        r.Add("Exit 后 TryEnter 回 E163", reEnterCode == PluginErrors.EnterFailed, $"{reEnterCode} {reEnterDetail}");
        r.Add("Exit 后 TryEnter detail 为「已退出，不能再进入」", reEnterDetail == "已退出，不能再进入", reEnterDetail);
    }

    /// <summary>退出顺序：插件 Exit → IDisposable.Dispose → 逆序 Track；异常一律兜住。</summary>
    private static void RunExitOrderCases(SuiteResult r)
    {
        string output = CaptureConsole(() =>
        {
            (bool freed, List<string> order) = NoisyExitRoundTrip();
            r.Add("插件 Exit/Dispose 抛异常仍返回已回收", freed, freed.ToString());
            r.Add("插件 Exit/Dispose 抛异常仍撤销其余副作用",
                order.Count == 2 && order[0] == "b" && order[1] == "a", string.Join(",", order));
        });

        r.Add("插件 Exit 的异常被记录且不外抛",
            output.Contains("[plugin:hello] Exit 抛异常", StringComparison.Ordinal), Tail(output));
        r.Add("插件 Dispose 的异常被记录且不外抛",
            output.Contains("[plugin:hello] Dispose 抛异常", StringComparison.Ordinal), Tail(output));
        r.Add("副作用撤销的异常被记录且不外抛",
            output.Contains("[plugin:hello] 撤销资源抛异常", StringComparison.Ordinal), Tail(output));
    }

    /// <summary>整轮生命周期封闭在独立栈帧：调用方不留插件引用，卸载判定才准。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Freed, PluginStateKind Kind, bool ThrewExitTrack, List<string> Order) TrackRoundTrip(
        byte[] bytes)
    {
        var order = new List<string>(); // 撤销顺序
        PluginHost host = NewHost(bytes);
        if (!host.TryEnter(out string code, out string detail))
        {
            _ = code;
            _ = detail;
            return (false, host.State.Kind, false, order);
        }

        host.Track(new Recorder(order, "a"));
        host.Track(new Recorder(order, "b"));
        bool freed = ExitHost(host);
        PluginStateKind kind = host.State.Kind;
        bool threw = false; // Exit 之后的 Track 必须被拒
        try
        {
            host.Track(new Recorder(order, "late"));
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        return (freed, kind, threw, order);
    }

    /// <summary>退出放在独立帧：用例栈槽里的插件临时引用会让回收判定误判残留。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExitHost(PluginHost host) => host.Exit();

    /// <summary>Track(null) 必须抛 ArgumentNullException。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool NullTrackRoundTrip(byte[] bytes)
    {
        PluginHost host = NewHost(bytes);
        host.TryEnter(out _, out _);
        try
        {
            host.Track(null!);
            return false;
        }
        catch (ArgumentNullException)
        {
            return true;
        }
        finally
        {
            host.Exit();
        }
    }

    /// <summary>单个 Dispose 抛异常不影响其余撤销。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ThrowingTrackRoundTrip(byte[] bytes, out List<string> order)
    {
        order = new List<string>();
        PluginHost host = NewHost(bytes);
        host.TryEnter(out _, out _);
        host.Track(new Recorder(order, "first"));
        host.Track(new ThrowingRecorder());
        host.Track(new Recorder(order, "third"));
        host.Exit();
        return order.Count == 2 && order[0] == "third" && order[1] == "first";
    }

    /// <summary>两个线程同时 Exit，校验拆解独占与结论一致。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int ExitCount, bool First, bool Second, PluginStateKind Kind) ConcurrentExitRoundTrip(byte[] bytes)
    {
        PluginHost host = NewHost(bytes);
        if (!host.TryEnter(out _, out _))
        {
            return (0, false, false, host.State.Kind);
        }

        bool first = false; // 先到线程的结果
        bool second = false; // 后到线程的结果
        using var start = new ManualResetEventSlim(false);

        var one = new Thread(() =>
        {
            start.Wait();
            first = host.Exit();
        })
        { IsBackground = true };
        var two = new Thread(() =>
        {
            start.Wait();
            second = host.Exit();
        })
        { IsBackground = true };

        one.Start();
        two.Start();
        start.Set();
        one.Join();
        two.Join();

        // Exit 次数由插件日志外部统计，这里返回占位让调用方按日志判定
        return (1, first, second, host.State.Kind);
    }

    /// <summary>Enter 抛普通异常：宿主必须回 E163 并落编译失败状态。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Code, string Detail, PluginStateKind Kind, string? StateCode) EnterThrowsRoundTrip()
    {
        PluginHost host = NewHost(new ThrowingPlugin());
        host.TryEnter(out string code, out string detail);
        PluginState state = host.State;
        (string, string, PluginStateKind, string?) result = (code, detail, state.Kind, state.ErrorCode);
        host.Exit();
        return result;
    }

    /// <summary>Enter 抛依赖异常：宿主必须回依赖缺失码。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Code, string Detail, PluginStateKind Kind, string? StateCode) EnterDependencyFailRoundTrip()
    {
        PluginHost host = NewHost(new DependentFailPlugin());
        host.TryEnter(out string code, out string detail);
        PluginState state = host.State;
        (string, string, PluginStateKind, string?) result = (code, detail, state.Kind, state.ErrorCode);
        host.Exit();
        return result;
    }

    /// <summary>退出之后再 TryEnter 必须被拒。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Entered, string Code, string Detail) ReEnterAfterExitRoundTrip()
    {
        PluginHost host = NewHost(new QuietPlugin());
        host.TryEnter(out _, out _);
        host.Exit();
        bool entered = host.TryEnter(out string code, out string detail);
        return (entered, code, detail);
    }

    /// <summary>插件 Exit 与 Dispose 都抛异常，副作用仍要按逆序撤销。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Freed, List<string> Order) NoisyExitRoundTrip()
    {
        var order = new List<string>(); // 撤销顺序
        PluginHost host = NewHost(new NoisyExitPlugin());
        host.TryEnter(out _, out _);
        host.Track(new Recorder(order, "a"));
        host.Track(new ThrowingRecorder());
        host.Track(new Recorder(order, "b"));
        bool freed = host.Exit();
        return (freed, order);
    }

    /// <summary>统计某段文本里子串出现次数。</summary>
    private static int CountOccurrences(string text, string needle)
    {
        int count = 0; // 命中次数
        int index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    /// <summary>为单个用例新建宿主（独立装配上下文，避免上一例卸载后失效）。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost NewHost(byte[] bytes, PluginManifest? manifest = null,
        IPluginDependencySource? dependencies = null,
        IReadOnlyDictionary<string, Func<IPluginService, object>>? proxyFactories = null)
    {
        var alc = new PluginLoadContext(PluginId);
        LoadOnly(alc, bytes);
        return new PluginHost(manifest ?? Manifest(), alc, Instantiate(alc), dependencies ?? new FakeDependencies(),
            proxyFactories);
    }

    /// <summary>用套件自建假插件新建宿主，不额外编译程序集。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost NewHost(IZxmPlugin instance, PluginManifest? manifest = null,
        IPluginDependencySource? dependencies = null)
    {
        var alc = new PluginLoadContext(PluginId);
        return new PluginHost(manifest ?? Manifest(), alc, instance, dependencies ?? new FakeDependencies());
    }

    /// <summary>载入放在独立帧：程序集临时引用不回落到会做卸载判定的调用方栈槽。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadOnly(PluginLoadContext loadContext, byte[] bytes)
    {
        Assembly assembly = loadContext.LoadFromBytes(bytes);
        GC.KeepAlive(assembly);
    }

    /// <summary>取插件实例放在独立栈帧：Assembly 引用不回落到调用方栈槽。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IZxmPlugin Instantiate(PluginLoadContext loadContext)
    {
        Assembly assembly = loadContext.Assembly ?? throw new InvalidOperationException("装配上下文没有程序集");
        return CreateInstance(assembly);
    }

    /// <summary>P1：两个装配上下文各自加载同一程序集，IZxmPlugin 必须是同一个类型对象。</summary>
    private static void RunP1Case(SuiteResult r, byte[] bytes)
    {
        // 不 using：本例要留住 Type 引用做同一性比较，卸载只会留下一句残留噪音
        var first = new PluginLoadContext("hello-one");
        var second = new PluginLoadContext("hello-two");
        first.LoadFromBytes(bytes);
        second.LoadFromBytes(bytes);

        Type contract = typeof(IZxmPlugin);
        Type? fromFirst = FindInterface(first.Assembly!, contract);
        Type? fromSecond = FindInterface(second.Assembly!, contract);

        r.Add("P1：第一份插件程序集解析到宿主同一个 IZxmPlugin", ReferenceEquals(fromFirst, contract),
            fromFirst?.AssemblyQualification() ?? "null");
        r.Add("P1：第二份插件程序集解析到宿主同一个 IZxmPlugin", ReferenceEquals(fromSecond, contract),
            fromSecond?.AssemblyQualification() ?? "null");

        IZxmPlugin instance = CreateInstance(first.Assembly!);
        string instanceName = instance.GetType().FullName ?? string.Empty;
        r.Add("宿主可直接把插件实例当 IZxmPlugin 用", instance is not null, instanceName);
    }

    /// <summary>插件类型实现的同全名接口，用于判断是否解析到宿主那份契约。</summary>
    private static Type? FindInterface(Assembly assembly, Type contract)
    {
        foreach (Type type in assembly.GetTypes())
        {
            if (type.IsAbstract) continue;
            foreach (Type candidate in type.GetInterfaces())
            {
                if (candidate.FullName == contract.FullName) return candidate;
            }
        }

        return null;
    }

    /// <summary>卸载后装配上下文必须被回收。</summary>
    private static void RunUnloadCase(SuiteResult r, byte[] bytes)
    {
        (bool aliveBefore, bool freed, bool aliveAfter) = UnloadInIsolation(bytes);
        r.Add("卸载前装配上下文存活", aliveBefore, string.Empty);
        r.Add("卸载返回已回收", freed, string.Empty);
        r.Add("卸载后 IsAlive == false", !aliveAfter, string.Empty);
    }

    /// <summary>钉住程序集后退出必须落 E164 残留，不许当成已关闭。</summary>
    private static void RunResidueCase(SuiteResult r, byte[] bytes)
    {
        try
        {
            (bool freed, PluginStateKind kind, string? code, string? detail) = ResidueInIsolation(bytes);
            r.Add("被钉住时 Exit 返回未回收", !freed, freed.ToString());
            r.Add("被钉住后状态为卸载残留", kind == PluginStateKind.Residue, kind.ToString());
            r.Add("残留状态码为 E164", code == PluginErrors.UnloadResidue, code ?? "null");
            r.Add("残留 detail 为「内存未释放，重启后彻底卸载」", detail == "内存未释放，重启后彻底卸载",
                detail ?? "null");
        }
        finally
        {
            // 定位字段必须清掉，否则后续用例与本进程的回收判定都会被这一条污染
            _pinnedAssembly = null;
        }
    }

    /// <summary>回收判定放在独立帧：钉住引用只存在于静态字段与这一帧。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Freed, PluginStateKind Kind, string? Code, string? Detail) ResidueInIsolation(byte[] bytes)
    {
        var alc = new PluginLoadContext("hello-residue");
        LoadOnly(alc, bytes);
        _pinnedAssembly = alc.Assembly; // 故意钉住 → 回收判定必为残留
        PluginHost host = new PluginHost(Manifest(), alc, Instantiate(alc), new FakeDependencies());
        host.TryEnter(out _, out _);
        bool freed = host.Exit();
        PluginState state = host.State;
        return (freed, state.Kind, state.ErrorCode, state.Detail);
    }

    /// <summary>Require 的失败分类与 Service&lt;T&gt; 的代理门槛。</summary>
    private static void RunRequireCases(SuiteResult r, byte[] bytes)
    {
        var dependencies = new FakeDependencies();
        PluginHost host = NewHost(bytes, Manifest(), dependencies);
        host.TryEnter(out _, out _);

        r.Add("Require 未声明的 id → NotDeclared",
            ReasonOf(() => host.Require("qqbot")) == DependencyFailure.NotDeclared,
            Describe(ReasonOf(() => host.Require("qqbot"))));

        dependencies.States["qqbot"] = new PluginState("qqbot", PluginStateKind.Stopped);
        PluginHost hostDeclared = NewHost(bytes, ManifestWithRequires(), dependencies);
        r.Add("Require 已声明但被物理关闭 → Disabled",
            ReasonOf(() => hostDeclared.Require("qqbot")) == DependencyFailure.Disabled,
            Describe(ReasonOf(() => hostDeclared.Require("qqbot"))));

        dependencies.States["qqbot"] = new PluginState("qqbot", PluginStateKind.CompileFailed);
        r.Add("Require 前置加载失败 → LoadFailed",
            ReasonOf(() => hostDeclared.Require("qqbot")) == DependencyFailure.LoadFailed,
            Describe(ReasonOf(() => hostDeclared.Require("qqbot"))));

        dependencies.States.Remove("qqbot");
        r.Add("Require 前置不存在 → NotFound",
            ReasonOf(() => hostDeclared.Require("qqbot")) == DependencyFailure.NotFound,
            Describe(ReasonOf(() => hostDeclared.Require("qqbot"))));

        dependencies.States["qqbot"] = new PluginState("qqbot", PluginStateKind.Running);
        r.Add("Require 前置运行但无服务 → Unavailable",
            ReasonOf(() => hostDeclared.Require("qqbot")) == DependencyFailure.Unavailable,
            Describe(ReasonOf(() => hostDeclared.Require("qqbot"))));

        // 没登记 [ZxmProxy] 生成的工厂：Service<T> 必须在 Require 之前就拒
        r.Add("Service<T> 没有代理工厂 → NoProxy",
            ReasonOf(() => hostDeclared.ServiceOf<FakeContract>("qqbot")) == DependencyFailure.NoProxy,
            Describe(ReasonOf(() => hostDeclared.ServiceOf<FakeContract>("qqbot"))));

        // 工厂存在但产出类型不符：必须报 ApiMismatch，不许当成功。
        // 注意 ServiceOf 的顺序是先查工厂再走 Require，所以前置本身必须真能取到服务，
        // 否则 Require 会先抛出 Unavailable，类型比对根本走不到。
        dependencies.Services["qqbot"] = new FakeService();
        var factories = new Dictionary<string, Func<IPluginService, object>>(StringComparer.Ordinal)
        {
            ["qqbot|" + typeof(FakeContract).FullName] = _ => new object(), // 故意给错类型
        };
        PluginHost hostProxy = NewHost(bytes, ManifestWithRequires(), dependencies, factories);
        hostProxy.TryEnter(out _, out _);
        r.Add("Service<T> 代理类型不符 → ApiMismatch",
            ReasonOf(() => hostProxy.ServiceOf<FakeContract>("qqbot")) == DependencyFailure.ApiMismatch,
            Describe(ReasonOf(() => hostProxy.ServiceOf<FakeContract>("qqbot"))));

        host.Exit();
        hostDeclared.Exit();
        hostProxy.Exit();

        // 退出之后取前置必须立即拒，不许去查依赖表
        r.Add("退出后 Require → Unavailable",
            ReasonOf(() => hostDeclared.Require("qqbot")) == DependencyFailure.Unavailable,
            Describe(ReasonOf(() => hostDeclared.Require("qqbot"))));
    }

    private static DependencyFailure? ReasonOf(Func<object> call)
    {
        try
        {
            _ = call();
            return null;
        }
        catch (PluginDependencyException ex)
        {
            return ex.Reason;
        }
    }

    private static string Describe(DependencyFailure? reason) => reason?.ToString() ?? "没有抛异常";

    /// <summary>
    /// lib/ 运行期路由证据：插件自带 lib/A.dll 且 TPA 无同名时命中自己那份；两个插件各带同名不同版本的
    /// Demo.dll 同时加载互不串，各调各的；lib/ 放契约名的假货仍走契约分支（宿主那份）；zip 形态同样能载。
    /// <para>测试程序集现场用 Roslyn 在内存编，不往仓库放二进制；lib 文件落临时目录，用例结束即删。</para>
    /// </summary>
    private static void RunLibRoutingCases(SuiteResult r)
    {
        string root = Path.Combine(Path.GetTempPath(), "zxm-lib-route-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            // ---------- ① 插件自带 lib/A.dll（TPA 里没有 A）→ 命中自己那份 ----------
            byte[] libOne = CompileAssembly("A", LibSource("1.0.0.0", "a-1.0"));
            string dirOne = NewPackageDir(root, "one", libOne, "A.dll");
            byte[] consumerOne = CompileAssembly("LibConsumer", LibConsumerSource, libOne);

            string outputOne = CaptureConsole(() =>
            {
                PluginSource? source = PluginSource.OpenDirectory(dirOne, out string code, out string detail);
                r.Add("目录包的 lib/A.dll 只登记进 Libraries",
                    source is not null && source.Libraries.Count == 1 && source.Libraries[0] == "lib/A.dll",
                    source is null ? code + " " + detail : string.Join("|", source.Libraries));
                r.Add("目录包的 lib/A.dll 不进 Entries",
                    source is not null && !source.Entries.Contains("lib/A.dll"), source is null ? "(null)" : string.Join("|", source.Entries));
                if (source is null) return;

                r.Add("目录包的 lib/A.dll 字节读进内存",
                    source.ReadLibrary("lib/A.dll") is byte[] bytes && bytes.Length == libOne.Length,
                    (source.ReadLibrary("lib/A.dll")?.Length ?? -1) + " vs " + libOne.Length);

                IReadOnlyDictionary<string, byte[]> map = PluginLoadContext.BuildLibMap(source);
                r.Add("BuildLibMap 的键是不带扩展名的程序集名", map.ContainsKey("A"), string.Join(",", map.Keys));
                map.TryGetValue("A", out byte[]? libImage);
                r.Add("BuildLibMap 的值是 dll 字节（不是路径）",
                    libImage is not null && libImage.Length == libOne.Length, (libImage?.Length ?? -1) + " 字节");
                if (libImage is null) return;

                var alc = new PluginLoadContext("lib-one", map);
                Assembly assembly = alc.LoadFromBytes(consumerOne);
                IZxmPlugin instance = CreateInstance(assembly);
                instance.Enter(new FakeContext());
                r.Add("A 从插件自己的 lib/A.dll 载入（Location 为空即内存载入）",
                    FindLoadedByName("A") is Assembly loadedA && string.IsNullOrEmpty(loadedA.Location),
                    FindLoadedByName("A")?.Location ?? "(未载入)");
            });

            r.Add("插件调用 lib/A.dll 里的方法拿到自己那份", outputOne.Contains("lib-who:a-1.0", StringComparison.Ordinal), Tail(outputOne));

            // ---------- ② 两插件各带同名不同版本的 Demo.dll 同时加载 → 各调各的 ----------
            byte[] demoThree = CompileAssembly("Demo", LibSource("3.0.0.0", "demo-3.0"));
            byte[] demoFour = CompileAssembly("Demo", LibSource("4.0.0.0", "demo-4.0"));
            string dirThree = NewPackageDir(root, "three", demoThree, "Demo.dll");
            string dirFour = NewPackageDir(root, "four", demoFour, "Demo.dll");
            byte[] consumerThree = CompileAssembly("LibConsumerThree", LibConsumerSource, demoThree);
            byte[] consumerFour = CompileAssembly("LibConsumerFour", LibConsumerSource, demoFour);

            string outputTwo = CaptureConsole(() =>
            {
                PluginSource? sourceThree = PluginSource.OpenDirectory(dirThree, out string code3, out string detail3);
                PluginSource? sourceFour = PluginSource.OpenDirectory(dirFour, out string code4, out string detail4);
                r.Add("两插件包各自登记了自己的 lib/Demo.dll",
                    sourceThree is not null && sourceFour is not null && sourceThree.Libraries.Count == 1 && sourceFour.Libraries.Count == 1,
                    code3 + " " + detail3 + " " + code4 + " " + detail4);
                if (sourceThree is null || sourceFour is null) return;

                var alcThree = new PluginLoadContext("lib-three", PluginLoadContext.BuildLibMap(sourceThree));
                var alcFour = new PluginLoadContext("lib-four", PluginLoadContext.BuildLibMap(sourceFour));
                IZxmPlugin three = CreateInstance(alcThree.LoadFromBytes(consumerThree));
                IZxmPlugin four = CreateInstance(alcFour.LoadFromBytes(consumerFour));
                three.Enter(new FakeContext());
                four.Enter(new FakeContext());

                IReadOnlyList<string> versions = FindLoadedVersions("Demo");
                r.Add("两份 Demo 同名程序集同时载入且版本不同",
                    versions.Contains("3.0.0.0") && versions.Contains("4.0.0.0"), string.Join(",", versions));
            });

            r.Add("第一插件拿到 3.0 那份 Demo", outputTwo.Contains("lib-who:demo-3.0", StringComparison.Ordinal), Tail(outputTwo));
            r.Add("第二插件拿到 4.0 那份 Demo", outputTwo.Contains("lib-who:demo-4.0", StringComparison.Ordinal), Tail(outputTwo));

            // ---------- ③ lib/ 放名叫契约程序集的假货 → 仍走契约分支 ----------
            string dirFake = NewPackageDir(root, "fake",
                CompileAssembly("ZincXManager.PluginApiFake", FakeContractSource), "ZincXManager.PluginApi.dll");
            File.Copy(Path.Combine(dirOne, "lib", "A.dll"), Path.Combine(dirFake, "lib", "A.dll"), overwrite: true); // 顺带带上真 lib，进入 Enter 才跑得动

            string outputThree = CaptureConsole(() =>
            {
                PluginSource? source = PluginSource.OpenDirectory(dirFake, out string code, out string detail);
                if (source is null)
                {
                    r.Add("假货包打开失败", false, code + " " + detail);
                    return;
                }

                IReadOnlyDictionary<string, byte[]> map = PluginLoadContext.BuildLibMap(source);
                r.Add("假契约名也被登记进映射（证明真的存在同名 lib）",
                    map.ContainsKey(PluginLoadContext.ContractAssemblyName), string.Join(",", map.Keys));
                byte[]? fakeImage = map.TryGetValue(PluginLoadContext.ContractAssemblyName, out byte[]? bytes) ? bytes : null;
                r.Add("映射里存的是假货的字节（不是在磁盘上现读路径）",
                    fakeImage is not null && fakeImage.Length > 0, (fakeImage?.Length ?? -1) + " 字节");

                var alc = new PluginLoadContext("lib-fake", map);
                Assembly assembly = alc.LoadFromBytes(consumerOne);
                Type? contract = FindInterface(assembly, typeof(IZxmPlugin));
                r.Add("契约名命中 lib 时仍解析到宿主那份 IZxmPlugin",
                    ReferenceEquals(contract, typeof(IZxmPlugin)),
                    contract?.AssemblyQualification() ?? "null");

                // 路由在 Load 里先判契约名再查映射，所以映射里有假货也不会被载入
                Assembly hostContract = typeof(IZxmPlugin).Assembly;
                bool fakeContractLoaded = AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                    string.Equals(a.GetName().Name, PluginLoadContext.ContractAssemblyName, StringComparison.Ordinal)
                    && !ReferenceEquals(a, hostContract));
                string zincxAssemblies = string.Join(",", AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => a.GetName().Name)
                    .Where(n => n is not null && n.StartsWith("ZincXManager", StringComparison.Ordinal)));
                r.Add("假契约所在的程序集一次都没被载入", !fakeContractLoaded, zincxAssemblies);
            });

            r.Add("假契约场景不执行插件代码（没有 lib-who 输出）",
                !outputThree.Contains("lib-who:", StringComparison.Ordinal), Tail(outputThree));

            // ---------- ④ zip 形态：也是从 ZipArchive 读字节，同样能路由 ----------
            string zip = Path.Combine(root, "libs.zip");
            CreateZipWithLibrary(zip, libOne);
            string outputZip = CaptureConsole(() =>
            {
                PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
                r.Add("zip 包 lib/A.dll 登记进 Libraries",
                    source is not null && source.Libraries.Count == 1, code + " " + detail);
                if (source is null) return;

                IReadOnlyDictionary<string, byte[]> map = PluginLoadContext.BuildLibMap(source);
                r.Add("zip 形态 BuildLibMap 拿到字节（不再回空表）", map.ContainsKey("A"), "键数 " + map.Count);

                var alc = new PluginLoadContext("lib-zip", map);
                Assembly assembly = alc.LoadFromBytes(consumerOne);
                IZxmPlugin instance = CreateInstance(assembly);
                instance.Enter(new FakeContext());
            });
            r.Add("zip 形态的 lib/A.dll 真的被用上", outputZip.Contains("lib-who:a-1.0", StringComparison.Ordinal), Tail(outputZip));
            r.Add("zip 形态不再打「仅目录形态支持」的 Warn",
                !outputZip.Contains("lib/*.dll 仅目录形态插件支持运行期加载", StringComparison.Ordinal), Tail(outputZip));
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
    }

    /// <summary>内存里编一个测试程序集：框架引用集 + 宿主契约 + 额外引用；失败直接抛。</summary>
    private static byte[] CompileAssembly(string assemblyName, string source, params byte[][] referencedImages)
    {
        var references = new List<MetadataReference>(PluginCompiler.FrameworkReferenceItems)
        {
            MetadataReference.CreateFromFile(typeof(IZxmPlugin).Assembly.Location),
        };
        foreach (byte[] image in referencedImages)
        {
            references.Add(MetadataReference.CreateFromImage(image));
        }

        var parseOptions = new CSharpParseOptions(LanguageVersion.Default);
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, parseOptions, assemblyName + ".cs") };
        CSharpCompilation compilation = CSharpCompilation.Create(assemblyName, trees, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        using var output = new MemoryStream();
        EmitResult emit = compilation.Emit(output);
        if (!emit.Success)
        {
            string errors = string.Join(" | ", emit.Diagnostics
                .Where(static d => d.Severity == DiagnosticSeverity.Error)
                .Take(3)
                .Select(static d => d.ToString()));
            throw new InvalidOperationException($"测试程序集 {assemblyName} 编译失败：{errors}");
        }

        return output.ToArray();
    }

    /// <summary>建一个目录形态的插件包：目录里只有 plugin.json 与 lib/ 下的一个 dll。</summary>
    private static string NewPackageDir(string root, string tag, byte[] libraryBytes, string libraryFileName)
    {
        string dir = Path.Combine(root, tag);
        Directory.CreateDirectory(Path.Combine(dir, "lib"));
        File.WriteAllText(Path.Combine(dir, "plugin.json"), "{}", new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(dir, "lib", libraryFileName), libraryBytes);
        return dir;
    }

    /// <summary>建一个 zip 形态的包：清单 + 一个 lib/ 下的真 dll（必须是能载入的程序集，现在 zip 的 lib 也会被真的用上）。</summary>
    private static void CreateZipWithLibrary(string path, byte[] libraryBytes)
    {
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        using (StreamWriter writer = new(archive.CreateEntry("plugin.json").Open(), new UTF8Encoding(false)))
        {
            writer.Write("{}");
        }

        ZipArchiveEntry entry = archive.CreateEntry("lib/A.dll");
        using Stream entryStream = entry.Open();
        entryStream.Write(libraryBytes, 0, libraryBytes.Length);
    }

    /// <summary>按程序集名找已载入的那份（同名多版本可能命中多个，这里只取第一个）。</summary>
    private static Assembly? FindLoadedByName(string assemblyName)
    {
        foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(loaded.GetName().Name, assemblyName, StringComparison.Ordinal)) return loaded;
        }

        return null;
    }

    /// <summary>列出当前进程里所有同名程序集的版本号，用来证明两份 Demo.dll 同时在场。</summary>
    private static IReadOnlyList<string> FindLoadedVersions(string assemblyName)
    {
        var versions = new List<string>();
        foreach (Assembly loaded in AppDomain.CurrentDomain.GetAssemblies())
        {
            AssemblyName name = loaded.GetName();
            if (!string.Equals(name.Name, assemblyName, StringComparison.Ordinal)) continue;
            versions.Add(name.Version?.ToString() ?? "(无版本)");
        }

        return versions;
    }

    /// <summary>被插件引用的库程序集源码：同一份类型形状，版本与返回值不同，用来证明按包取自己的份。</summary>
    private static string LibSource(string version, string who)
    {
        return "[assembly: System.Reflection.AssemblyVersion(\"" + version + "\")]\n"
            + "namespace LibA;\n"
            + "public static class Marker\n"
            + "{\n"
            + "    public static string Who() => \"" + who + "\";\n"
            + "}\n";
    }

    /// <summary>调用 lib/A.dll 里方法的插件源码；Enter 打一行日志就返回。</summary>
    private const string LibConsumerSource = """
    using ZincXManager.PluginApi;

    namespace LibConsumer;

    public sealed class LibConsumerPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx)
        {
            ctx.Log("lib-who:" + LibA.Marker.Who());
            return null;
        }

        public void Exit() { }
    }
    """;

    /// <summary>冒名契约程序集的假货源码：内部名不同，只靠文件名冒充契约。</summary>
    private const string FakeContractSource = """
    namespace FakeContract;

    public static class Marker
    {
        public const string Who = "fake-contract";
    }
    """;


    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool AliveBefore, bool Freed, bool AliveAfter) UnloadInIsolation(byte[] bytes)
    {
        var alc = new PluginLoadContext("hello-unload");
        LoadOnly(alc, bytes);
        bool aliveBefore = alc.IsAlive;
        bool freed = alc.Unload();
        bool aliveAfter = alc.IsAlive;
        alc.Dispose();
        return (aliveBefore, freed, aliveAfter);
    }

    private static IZxmPlugin CreateInstance(Assembly assembly)
    {
        foreach (Type type in assembly.GetTypes())
        {
            if (type.IsAbstract || !typeof(IZxmPlugin).IsAssignableFrom(type)) continue;
            if (Activator.CreateInstance(type) is IZxmPlugin instance) return instance;
        }

        throw new InvalidOperationException("插件程序集里没有可实例化的 IZxmPlugin");
    }

    private static PluginManifest Manifest()
    {
        return ParseManifest("""
        {
          "name": "Hello",
          "id": "hello",
          "version": "1.0.0",
          "description": "运行时测试插件",
          "zxm": ">=0.5.0",
          "loader": [1],
          "requires": [],
          "files": [ { "path": "Plugin.cs" } ]
        }
        """);
    }

    private static PluginManifest ManifestWithRequires()
    {
        return ParseManifest("""
        {
          "name": "Hello",
          "id": "hello",
          "version": "1.0.0",
          "description": "运行时测试插件",
          "zxm": ">=0.5.0",
          "loader": [1],
          "requires": [ { "id": "qqbot", "version": ">=1.0.0" } ],
          "files": [ { "path": "Plugin.cs" } ]
        }
        """);
    }

    private static PluginManifest ParseManifest(string json)
    {
        PluginManifest? manifest = PluginManifest.TryParse(json, out string code, out string detail);
        if (manifest is null) throw new InvalidOperationException($"测试清单不合法：{code} {detail}");
        manifest.PackagePath = "plugin.json";
        return manifest;
    }

    /// <summary>在临时目录构建测试插件（零 PackageReference，离线可还原）。</summary>
    private static byte[]? EnsurePluginAssembly(out string detail)
    {
        if (_pluginBytes is not null)
        {
            detail = _buildDetail;
            return _pluginBytes;
        }

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-suite", Guid.NewGuid().ToString("N")[..8]);
        string projectDirectory = Path.Combine(root, "HelloPlugin");
        string outputDirectory = Path.Combine(root, "out");
        Directory.CreateDirectory(projectDirectory);

        string contract = Path.Combine(AppContext.BaseDirectory, "ZincXManager.PluginApi.dll");
        string csproj = $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>disable</ImplicitUsings>
            <AssemblyName>HelloPlugin</AssemblyName>
            <EnableDefaultCompileItems>true</EnableDefaultCompileItems>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="ZincXManager.PluginApi">
              <HintPath>{contract}</HintPath>
              <Private>false</Private>
            </Reference>
          </ItemGroup>
        </Project>
        """;
        File.WriteAllText(Path.Combine(projectDirectory, "HelloPlugin.csproj"), csproj, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(projectDirectory, "Plugin.cs"), PluginSourceCode, new UTF8Encoding(false));

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = projectDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add("HelloPlugin.csproj");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("Release");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputDirectory);
        psi.ArgumentList.Add("--nologo");

        try
        {
            using Process process = Process.Start(psi) ?? throw new InvalidOperationException("dotnet 进程没起来");
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(60_000))
            {
                // 超时按失败报，不许静默跳过
                try { process.Kill(true); } catch { }
                detail = "构建测试插件超过 60 秒，已中止：" + Tail(stdout + stderr);
                return null;
            }

            if (process.ExitCode != 0)
            {
                detail = $"构建测试插件失败（exit {process.ExitCode}）：" + Tail(stderr + stdout);
                return null;
            }

            string dll = Path.Combine(outputDirectory, "HelloPlugin.dll");
            if (!File.Exists(dll))
            {
                detail = "构建成功但没找到 HelloPlugin.dll：" + Tail(stdout);
                return null;
            }

            _pluginBytes = File.ReadAllBytes(dll);
            _buildDetail = $"{_pluginBytes.Length} 字节，源码 {PluginSourceCode.Length} 字符";
            detail = _buildDetail;
            return _pluginBytes;
        }
        catch (Exception ex)
        {
            detail = "构建测试插件时异常：" + ex.Message;
            return null;
        }
    }

    /// <summary>测试插件源码：Enter 打四行日志并登记一个副作用。</summary>
    private const string PluginSourceCode = """
    using System;
    using ZincXManager.PluginApi;

    namespace HelloPlugin;

    public sealed class HelloPlugin : IZxmPlugin
    {
        public static int Disposed;

        private IPluginContext? _context; // Exit 里要用它打退出日志

        public IPluginService? Enter(IPluginContext ctx)
        {
            _context = ctx;
            ctx.Log("hello world");
            ctx.Log(null);
            ctx.Log(new string('x', 1000));
            ctx.Log("self:" + ctx.Self.Id + ":" + ctx.Self.DisplayName);
            ctx.Track(new Counter());
            return null;
        }

        public void Exit()
        {
            // Exit 次数只能靠日志计数：静态字段随装配上下文一起卸载
            _context?.Log("plugin-exit");
        }

        private sealed class Counter : IDisposable
        {
            public void Dispose() => Disposed++;
        }
    }
    """;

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

    /// <summary>含前缀的日志行长度，用于校验「含前缀 500 字符」截断。</summary>
    private static int LongestMarkedLineLength(string output, string marker, out bool endsWithEllipsis)
    {
        int best = -1; // 含前缀的长度
        endsWithEllipsis = false;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            int index = line.LastIndexOf(marker, StringComparison.Ordinal);
            if (index < 0) continue;
            string marked = line[index..];
            if (marked.Length <= best) continue;
            best = marked.Length;
            endsWithEllipsis = marked.EndsWith('…');
        }

        return best;
    }

    private static string Tail(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length <= 400 ? trimmed : "…" + trimmed[^400..];
    }

    /// <summary>记录撤销顺序的副作用。</summary>
    private sealed class Recorder : IDisposable
    {
        private readonly List<string> _order;
        private readonly string _name;

        internal Recorder(List<string> order, string name)
        {
            _order = order;
            _name = name;
        }

        public void Dispose() => _order.Add(_name);
    }

    /// <summary>撤销时抛异常的副作用。</summary>
    private sealed class ThrowingRecorder : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("故意抛：验证单个失败不影响其余");
    }

    /// <summary>Enter 就抛普通异常的插件。</summary>
    private sealed class ThrowingPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => throw new InvalidOperationException("故意抛");

        public void Exit() { }
    }

    /// <summary>Enter 抛依赖异常的插件。</summary>
    private sealed class DependentFailPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) =>
            throw new PluginDependencyException("qqbot", DependencyFailure.NotFound, "找不到");

        public void Exit() { }
    }

    /// <summary>Enter 正常、不登记任何副作用的插件。</summary>
    private sealed class QuietPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;

        public void Exit() { }
    }

    /// <summary>Exit 与 Dispose 都抛异常的插件。</summary>
    private sealed class NoisyExitPlugin : IZxmPlugin, IDisposable
    {
        public IPluginService? Enter(IPluginContext ctx) => null;

        public void Exit() => throw new InvalidOperationException("Exit 故意抛");

        public void Dispose() => throw new InvalidOperationException("Dispose 故意抛");
    }

    /// <summary>Service&lt;T&gt; 用的占位契约类型，只为拿到一个全名键。</summary>
    private sealed class FakeContract
    {
    }

    /// <summary>占位前置服务，只为让 Service&lt;T&gt; 走得到类型比对那一步。</summary>
    private sealed class FakeService : IPluginService
    {
        public string PluginId => "qqbot";

        public string Invoke(string method, string argsJson) => "null";
    }

    /// <summary>可编排的前置查询口。</summary>
    private sealed class FakeDependencies : IPluginDependencySource
    {
        internal Dictionary<string, PluginState> States { get; } = new(StringComparer.Ordinal);

        internal Dictionary<string, IPluginService> Services { get; } = new(StringComparer.Ordinal);

        public IPluginService? FindService(string pluginId) => Services.TryGetValue(pluginId, out IPluginService? service) ? service : null;

        public PluginState? FindState(string pluginId) => States.TryGetValue(pluginId, out PluginState? state) ? state : null;
    }

    /// <summary>占位上下文，仅用于编译期类型完整性。</summary>
    private sealed class FakeContext : IPluginContext
    {
        public PluginIdentity Self => new("hello", "Hello");

        public IPluginService Require(string pluginId) => throw new PluginDependencyException(pluginId, DependencyFailure.NotFound, "占位");

        public T Service<T>(string pluginId) where T : class =>
            throw new PluginDependencyException(pluginId, DependencyFailure.NoProxy, "占位");

        public void Track(IDisposable resource) => resource.Dispose();

        public void Log(string message) => Logger.Log(LogLevel.Info, "[plugin:hello] " + (message ?? "(null)"));

        public IPluginConfig Config { get; } = new PlaceholderConfig();

        public IPluginData Data { get; } = new PlaceholderData();

        /// <summary>占位配置：只存在内存里，不落盘。</summary>
        private sealed class PlaceholderConfig : IPluginConfig
        {
            private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

            public string? Get(string key) => _values.TryGetValue(key, out string? value) ? value : null;

            public void Set(string key, string? value) => _values[key] = value;
        }

        /// <summary>占位数据目录：给一个稳定路径，断言里不真写文件。</summary>
        private sealed class PlaceholderData : IPluginData
        {
            public string Directory { get; } = Path.Combine(Path.GetTempPath(), "zxm-fake-data", "hello");
        }
    }
}

internal static class ReflectionDisplay
{
    /// <summary>类型所在程序集的可读名，断言失败时看得清是不是同一份契约。</summary>
    internal static string AssemblyQualification(this Type type) => type.Assembly.FullName ?? type.FullName ?? "unknown";
}
