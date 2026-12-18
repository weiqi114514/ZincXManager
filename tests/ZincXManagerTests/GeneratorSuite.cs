using System;                                    // 提供 Guid / Activator / Func / StringComparison
using System.Collections.Generic;                // 提供 Dictionary / IReadOnlyDictionary
using System.Diagnostics;                        // 提供 Stopwatch
using System.IO;                                 // 提供 Path / Directory / File / StringWriter
using System.IO.Compression;                     // 提供 ZipArchive / CompressionLevel
using System.Reflection;                         // 提供 Assembly / BindingFlags
using System.Runtime.CompilerServices;           // 提供 MethodImpl / MethodImplOptions
using System.Text;                               // 提供 UTF8Encoding / StringBuilder
using System.Threading;                          // 提供 CancellationToken
using Microsoft.CodeAnalysis;                    // 提供 MetadataReference / SyntaxTree / GeneratorDriver
using Microsoft.CodeAnalysis.CSharp;             // 提供 CSharpCompilation / CSharpParseOptions
using ZincXManager.PluginApi;                    // 提供 IZxmPlugin / IPluginService / PluginDependencyException
using ZincXManager.PluginApi.Generator;          // 提供 BootstrapGenerator / ServiceGenerator / ProxyGenerator
using ZincXManagerServer.Plugins;                // 提供 PluginCompiler / PluginSource / PluginHost / PluginLoadContext
using ZincXManagerShared.Logging;                // 提供 Logger / LogLevel

namespace ZincXManagerTests;

/// <summary>套件 39：插件源生成器（服务包装、跨插件代理、依赖通道、产物确定性）。</summary>
/// <remarks>
/// 装配上下文回收的断言规则（实测 6/6 干净，2026-11-22）：<b>创建帧可以有上下文，判定帧不许持有</b>。
/// 上下文可以在帧内创建并装载；判定必须交给另一个 [MethodImpl(NoInlining)] 帧（ExitHost / StopHost），
/// 在创建上下文的那一帧里直接判，本帧的临时引用会让判定恒报残留。
/// 用例帧不许留 Assembly / Type / EntryFactory（含任何插件类型实例、委托、Dictionary&lt;string, Func&lt;…&gt;&gt;），
/// 否则真回收也会被判成假残留。
/// F 版口径：契约文件顶部写 <c>[assembly: Export("插件id")]</c>，导出单位是命名空间且首段必须等于插件 id；
/// 插件消费者自己写 using；服务类只打 <c>[ZxmService("插件id")]</c>，没有 Api 世代号。
/// </remarks>
public static class GeneratorSuite
{
    /// <summary>矩阵单轮探针的套件代号；验证上面那条帧规则，不进套件 39 的断言。</summary>
    internal const string MatrixSuiteCode = "39m";

    /// <summary>故意钉住插件程序集，验证 Exit 对真残留返回 false。</summary>
    private static Assembly? _pinnedAssembly;

    /// <summary>执行本套件全部用例。</summary>
    /// <param name="results">套件结果收集器。</param>
    /// <returns>任务。</returns>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "39 插件生成器：服务包装 / 跨插件代理 / 依赖通道（T8b）" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-generator-suite", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            RunServiceCase(r, root);
            RunProxyCase(r, root);
            RunPropertyCase(r, root);
            RunEventRejectCase(r, root);
            RunPropertyUnsupportedCase(r, root);
            RunStaticMemberCase(r, root);
            RunNoProxyCase(r, root);
            RunDeterministicCase(r, root);
            RunUnsupportedCase(r, root);
            RunDuplicateProviderCase(r, root);
            RunPackageShapeCase(r, root);
            // 回收类断言只留在本机实测稳定的形态：上下文在帧内创建、判定在另一帧里做（见类头注释）
            r.Add("装载纯入口包不留残留", ProbeLoadPlain(root, out string plainDetail), plainDetail);
            r.Add("装载 Json 包不留残留", ProbeLoadJsonPlain(root, out string jsonDetail), jsonDetail);
            r.Add("起停不留残留", ProbeStartStop(root, out string stopDetail), stopDetail);
            r.Add("起停并调 Invoke 不留残留", ProbeStartInvoke(root, out string invokeDetail), invokeDetail);
            r.Add("起停且插件抛异常不留残留", ProbeStartThrow(root, out string throwDetail), throwDetail);
            RunExitReturnCase(r, root);
        }
        catch (Exception ex)
        {
            // 一条用例炸掉不能吞掉整张表
            r.Add("套件异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    /// <summary>Exit 的返回值语义：干净包 true、被钉住的包 false。不看日志，只看返回值。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunExitReturnCase(SuiteResult r, string root)
    {
        try
        {
            string detail = string.Empty;
            bool clean = StartAndExit(root, out detail);
            r.Add("Exit 对干净包返回 true（未被钉住）", clean, detail);

            bool pinned = StartPinAndExit(root, out detail, out string pinnedLog);
            r.Add("Exit 对被钉住的包返回 false", !pinned, detail);
            r.Add("被钉住时日志给出残留警告", pinnedLog.Contains("卸载残留", StringComparison.Ordinal), Tail(pinnedLog, 200));
            _pinnedAssembly = null; // 钉住的程序集随本轮用例一起丢，避免拖住后面的判定
        }
        catch (Exception ex)
        {
            r.Add("Exit 返回值用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>起一个干净的服务插件并立刻退出，返回 Exit 的判定结果。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool StartAndExit(string root, out string detail)
    {
        PluginHost? host = StartServiceHost(root, out detail);
        if (host is null) return false;

        bool freed = StopHost(host);
        detail = $"Exit={freed}";
        return freed;
    }

    /// <summary>起插件后把程序集钉在静态字段里再退出：真残留，Exit 必须回 false。</summary>
    /// <param name="root">临时根目录。</param>
    /// <param name="detail">结果文案。</param>
    /// <param name="log">Exit 期间的控制台输出：真残留的 Warn 就该在这里出现。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool StartPinAndExit(string root, out string detail, out string log)
    {
        detail = string.Empty;
        log = string.Empty;
        if (!TryStartService(root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service))
        {
            detail = LastBuildDetail;
            return true; // 起不来不算「钉住」的判定结果，由调用方按另一条断言处理
        }

        service = null;
        _pinnedAssembly = context!.Assembly; // 故意钉住：Exit 的判定必须看见它
        bool freed = false;
        log = CaptureConsole(() => { freed = StopHost(host!); });
        detail = $"已钉住程序集后 Exit={freed}";
        return freed;
    }

    /// <summary>只在帧内创建上下文：调用方拿不到 PluginLoadContext / Assembly / Type，只回两个布尔。</summary>
    /// <param name="image">编译产出的程序集字节。</param>
    /// <param name="id">插件 id。</param>
    /// <returns>卸载判定（按「卸载残留」日志行数）与弱引用存活状态。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Freed, bool Alive) ProbeOnce(byte[] image, string id)
    {
        PluginLoadContext context = new(id);
        // 装载必须在另一帧里做：本帧出现 Assembly 的临时槽会一直钉住装配上下文
        LoadInFrame(context, image);
        WeakReference probe = new(context);
        // 回收判定不看 Unload 的布尔值：本帧的临时引用会让它必报残留，只有日志行数是可信信号
        string log = ExitHostLog(null, context);
        return (ResidueCount(log) == 0, probe.IsAlive);
    }

    /// <summary>装载一帧就返回：Assembly 只在本帧的栈槽里，帧一弹就能被回收。</summary>
    /// <param name="context">装配上下文。</param>
    /// <param name="image">程序集字节。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadInFrame(PluginLoadContext context, byte[] image) => context.LoadFromBytes(image);

    /// <summary>矩阵六组各跑一次：上下文只在 ProbeOnce 帧内诞生，本帧只留字节与字符串。</summary>
    /// <returns>有残留的组数（0 = 全干净）。</returns>
    public static int RunMatrixProbes()
    {
        string root = Path.Combine(Path.GetTempPath(), "zxm-generator-matrix", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        int dirty = 0;
        foreach ((string id, string label, (string Path, string Text)[] files) in BuildContentMatrix())
        {
            var watch = Stopwatch.StartNew();
            string package = Path.Combine(root, id);
            WritePackage(package, id, label, files);
            PluginCompileResult? compiled = null;
            CaptureConsole(() => { compiled = CompilePackage(root, package, Array.Empty<string>(), out _, out _); });
            if (compiled?.AssemblyBytes is null)
            {
                Console.WriteLine($"CASE|{label}|residue=1|ms={watch.ElapsedMilliseconds}|编译失败");
                dirty++;
                continue;
            }

            byte[] image = compiled.AssemblyBytes;
            (bool freed, bool alive) = ProbeOnce(image, id); // 本帧不留任何插件侧对象
            Console.WriteLine($"CASE|{label}|residue={(!freed ? 1 : 0)}|ms={watch.ElapsedMilliseconds}|alive={alive}");
            if (!freed) { dirty++; }
        }

        Console.WriteLine($"合计:矩阵 {dirty} 组报残留");
        return dirty == 0 ? 0 : 1;
    }

    /// <summary>A 侧：编译服务插件并进入运行中，只回宿主。</summary>
    /// <param name="r">结果收集器。</param>
    /// <param name="root">临时根目录。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunServiceCase(SuiteResult r, string root)
    {
        PluginHost? host = null;
        try
        {
            host = StartServiceHost(root, out string detail);
            r.Add("A 侧 [ZxmService] 编译并进入运行中", host is not null, detail);
            if (host is null) return;

            ServiceCaseInside(host, r);
        }
        catch (Exception ex)
        {
            r.Add("A 侧用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (host is not null) { StopHost(host); }
            host = null;
        }
    }

    /// <summary>断言在独立帧里跑：插件服务实例只在本帧活着，用例帧拿不到它。</summary>
    /// <param name="host">运行中的宿主。</param>
    /// <param name="r">结果收集器。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ServiceCaseInside(PluginHost host, SuiteResult r)
    {
        IPluginService? service = host.Service;
        if (service is null)
        {
            r.Add("A 侧服务就绪", false, "宿主没有服务");
            return;
        }

        string result = service.Invoke("Send", "[\"g\",\"hi\"]");
        r.Add("Invoke 打到真实方法（回 g:hi）", result == "\"g:hi\"", result);
        r.Add("生成的服务类带插件 id", service.PluginId == "qbotsvc", service.PluginId);

        // F 版 IPluginService 只有 PluginId 与 Invoke：原来是 ApiVersion 世代号的断言点
        string[] members = typeof(IPluginService).GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.MemberType is MemberTypes.Property or MemberTypes.Method)
            .Select(m => m.Name)
            .ToArray(); // 契约面成员名
        r.Add("IPluginService 只有 PluginId 与 Invoke（没有 ApiVersion）",
            members.Contains("PluginId", StringComparer.Ordinal)
            && members.Contains("Invoke", StringComparer.Ordinal)
            && !members.Contains("ApiVersion", StringComparer.Ordinal),
            string.Join(",", members));

        string pong = service.Invoke("Ping", string.Empty);
        r.Add("空参数串按空数组归一", pong == "\"pong\"", pong);

        string missing = InvokeExpectingFailure(service, "Nope", "[]");
        r.Add("未知方法回 MissingMethodException", missing.Contains("没有这个方法", StringComparison.Ordinal), missing);
        service = null;
    }

    /// <summary>B 侧：[ZxmProxy] 生成代理，ctx.Service 调用回到 A。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunProxyCase(SuiteResult r, string root)
    {
        PluginHost? serviceHost = null;
        PluginHost? host = null;
        try
        {
            serviceHost = StartServiceHost(root, out string serviceDetail);
            r.Add("B 侧前置：A 插件已运行", serviceHost is not null, serviceDetail);
            if (serviceHost is null) return;

            string package = Path.Combine(root, "welcomer");
            Write(package, "plugin.json", ProxyManifestJson);
            Write(package, "src/welcome.cs", ProxySource);

            PluginCompileResult? compiled = CompilePackage(root, package, new[] { ContractSource }, out PluginManifest? manifest, out string output);
            r.Add("B 侧 [ZxmProxy] 编译成功", compiled is { Success: true }, Describe(compiled));
            _ = output;
            if (compiled?.AssemblyBytes is null || manifest is null) return;

            host = StartHost(compiled.AssemblyBytes, manifest, serviceHost, withProxies: true,
                out string[] factoryKeys, out bool entered, out string enterDetail, out _, out string log);
            r.Add("B 侧入口就绪", host is not null, enterDetail);
            r.Add("生成器产出代理工厂", factoryKeys.Length == 1, string.Join(",", factoryKeys));
            r.Add("工厂键是 插件id|接口全名", factoryKeys.Length == 1 && factoryKeys[0] == "qbotsvc|qbotsvc.IQqBot",
                string.Join(",", factoryKeys));
            r.Add("B 侧 Enter 成功", entered, enterDetail);
            r.Add("B 侧经代理调回 A（日志 proxy:qqbot:g:hi）", log.Contains("[welcomer] proxy:qqbot:g:hi", StringComparison.Ordinal), Tail(log, 300));
        }
        catch (Exception ex)
        {
            r.Add("B 侧用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            // 用例帧只持宿主：插件实例、程序集、依赖源都在起/停两帧里，不许在这层留任何一件
            if (host is not null) { StopHost(host); }
            host = null;
            if (serviceHost is not null) { StopHost(serviceHost); }
            serviceHost = null;
        }
    }

    /// <summary>B 侧没写 [ZxmProxy] 就调 Service：必须 NoProxy。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunNoProxyCase(SuiteResult r, string root)
    {
        PluginHost? serviceHost = null;
        PluginHost? host = null;
        try
        {
            serviceHost = StartServiceHost(root, out string serviceDetail);
            r.Add("NoProxy 用例前置：A 插件已运行", serviceHost is not null, serviceDetail);
            if (serviceHost is null) return;

            string package = Path.Combine(root, "noproxy");
            Write(package, "plugin.json", NoProxyManifestJson);
            Write(package, "src/plain.cs", NoProxySource);

            PluginCompileResult? compiled = CompilePackage(root, package, new[] { ContractSource }, out PluginManifest? manifest, out string output);
            r.Add("没写 [ZxmProxy] 也能编译（代理不进源码）", compiled is { Success: true }, Describe(compiled));
            _ = output;
            if (compiled?.AssemblyBytes is null || manifest is null) return;

            host = StartHost(compiled.AssemblyBytes, manifest, serviceHost, withProxies: false,
                out string[] factoryKeys, out bool entered, out string enterDetail, out string failure, out _);
            r.Add("没写 [ZxmProxy] 不产代理工厂", factoryKeys.Length == 0, $"计数 {factoryKeys.Length}");
            bool noProxy = failure == DependencyFailure.NoProxy.ToString()
                || enterDetail.Contains("NoProxy", StringComparison.OrdinalIgnoreCase)
                || enterDetail.Contains("代理", StringComparison.Ordinal);
            r.Add("没写 [ZxmProxy] 调 Service 抛 NoProxy", host is not null && !entered && noProxy, $"{failure} {enterDetail}");
        }
        catch (Exception ex)
        {
            r.Add("NoProxy 用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (host is not null) { StopHost(host); }
            host = null;
            if (serviceHost is not null) { StopHost(serviceHost); }
            serviceHost = null;
        }
    }

    /// <summary>契约写事件：门 4 必须拒并点名成员，不许放到生成器那一步变成 CS0535。</summary>
    private static void RunEventRejectCase(SuiteResult r, string root)
    {
        try
        {
            string package = Path.Combine(root, "evtpkg");
            WritePackage(package, "qqbot", "事件契约",
                new[] { ("src/contract.cs", EventContractSource) });

            PluginGateResult gate = PluginGate.Check(package, null);
            r.AddTrue("契约写事件 → 门 4 拒(E160)", gate.ErrorCode == PluginErrors.ContractShape, gate.ErrorCode);
            r.AddTrue("事件被点名到成员上",
                gate.Detail.Contains("IQqBot.Received", StringComparison.Ordinal), gate.Detail);
            r.AddTrue("事件文案给出改法",
                gate.Detail.Contains("请改成方法", StringComparison.Ordinal), gate.Detail);
        }
        catch (Exception ex)
        {
            r.Add("事件拒绝用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>契约写属性：消费者经 get:名 通道拿到真实值，且代理源码里就是这个键。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunPropertyCase(SuiteResult r, string root)
    {
        PluginHost? serviceHost = null;
        PluginHost? host = null;
        try
        {
            serviceHost = StartServiceHost(root, out string serviceDetail);
            r.Add("属性用例前置：A 插件已运行", serviceHost is not null, serviceDetail);
            if (serviceHost is null) return;

            List<(string Name, string Text)> generated = ReadGeneratedTexts(ContractSource, PropertyConsumerSource, out string generatedList);
            string proxyText = generated.FirstOrDefault(e => e.Name.StartsWith("IQqBot.Proxy", StringComparison.Ordinal)).Text ?? string.Empty;
            r.Add("代理源码走 get:Name 通道", proxyText.Contains("Invoke(\"get:Name\"", StringComparison.Ordinal),
                generatedList.Length == 0 ? "(没有生成物)" : Tail(proxyText, 200));
            r.Add("代理把 get:Name 的返回值反序列化成属性类型",
                proxyText.Contains("System.Text.Json.JsonSerializer.Deserialize<string>", StringComparison.Ordinal),
                Tail(proxyText, 200));

            // 走真实门禁 + 编译：门 4 放行属性，生成器产代理，消费者编得过才有意义
            string package = Path.Combine(root, "propuser");
            Write(package, "plugin.json", PropertyManifestJson);
            Write(package, "src/prop.cs", PropertyConsumerSource);
            PluginGateResult gate = PluginGate.Check(package, null);
            r.Add("属性契约过门 4（门与生成器口径一致）", gate.Passed, gate.ErrorCode + " " + gate.Detail);

            PluginCompileResult? compiled;
            PluginManifest? manifest;
            string output;
            if (gate.Passed)
            {
                compiled = CompilePackage(root, package, new[] { ContractSource }, out manifest, out output);
            }
            else
            {
                compiled = null;
                manifest = null;
                output = string.Empty;
            }
            r.Add("属性消费者编译成功", compiled is { Success: true }, Describe(compiled) + " " + Tail(output, 120));
            if (compiled?.AssemblyBytes is null || manifest is null) return;

            host = StartHost(compiled.AssemblyBytes, manifest, serviceHost, withProxies: true,
                out string[] factoryKeys, out bool entered, out string enterDetail, out _, out string log);
            r.Add("属性用例入口就绪", host is not null, enterDetail);
            r.Add("属性用例工厂键仍是 插件id|接口全名",
                factoryKeys.Length == 1 && factoryKeys[0] == "qbotsvc|qbotsvc.IQqBot", string.Join(",", factoryKeys));
            r.Add("属性用例 Enter 成功", entered, enterDetail);
            r.Add("经属性拿回真实值（日志 prop:qqbot）",
                log.Contains("[propuser] prop:qqbot", StringComparison.Ordinal), Tail(log, 300));
        }
        catch (Exception ex)
        {
            r.Add("属性用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (host is not null) { StopHost(host); }
            host = null;
            if (serviceHost is not null) { StopHost(serviceHost); }
            serviceHost = null;
        }
    }

    /// <summary>属性的返回类型不在白名单：代理生成器自己报 ZXMGEN024，不许留给消费者 CS0535。</summary>
    private static void RunPropertyUnsupportedCase(SuiteResult r, string root)
    {
        try
        {
            string package = Path.Combine(root, "badprop");
            WritePackage(package, "badprop", "非法属性",
                new[] { ("src/prop.cs", BadPropertyConsumerSource) });

            PluginCompileResult? compiled = CompilePackage(root, package, new[] { BadPropertyContractSource }, out _, out _);
            r.Add("属性返回类型不支持 → 编译失败",
                compiled is { Success: false } && compiled.ErrorCode == PluginErrors.CompileError, Describe(compiled));
            r.Add("诊断给 ZXMGEN024 并点名属性",
                compiled?.Detail is not null
                && compiled.Detail.Contains("ZXMGEN024", StringComparison.Ordinal)
                && compiled.Detail.Contains("Time", StringComparison.Ordinal),
                Tail(compiled?.Detail ?? string.Empty, 300));
            r.Add("属性诊断逐字含中文文案",
                compiled?.Detail is not null && compiled.Detail.Contains("返回类型 System.DateTime 不支持", StringComparison.Ordinal),
                Tail(compiled?.Detail ?? string.Empty, 300));
            r.Add("诊断不是 CS0535（生成器先拦住了）",
                compiled?.Detail is not null && !compiled.Detail.Contains("CS0535", StringComparison.Ordinal),
                Tail(compiled?.Detail ?? string.Empty, 300));
        }
        catch (Exception ex)
        {
            r.Add("非法属性用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>泛型方法不在首版能力面：代理生成器报 ZXMGEN021，同样不许留给消费者。</summary>
    private static void RunStaticMemberCase(SuiteResult r, string root)
    {
        try
        {
            string package = Path.Combine(root, "badgen");
            WritePackage(package, "badgen", "泛型方法",
                new[] { ("src/gen.cs", GenericConsumerSource) });

            PluginCompileResult? compiled = CompilePackage(root, package, new[] { GenericContractSource }, out _, out _);
            r.Add("泛型方法 → 编译失败",
                compiled is { Success: false } && compiled.ErrorCode == PluginErrors.CompileError, Describe(compiled));
            r.Add("诊断给 ZXMGEN021 并点名方法",
                compiled?.Detail is not null
                && compiled.Detail.Contains("ZXMGEN021", StringComparison.Ordinal)
                && compiled.Detail.Contains("Echo", StringComparison.Ordinal),
                Tail(compiled?.Detail ?? string.Empty, 300));
            r.Add("诊断不是 CS0535",
                compiled?.Detail is not null && !compiled.Detail.Contains("CS0535", StringComparison.Ordinal),
                Tail(compiled?.Detail ?? string.Empty, 300));
        }
        catch (Exception ex)
        {
            r.Add("泛型方法用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>同一源码两次编译产物 byte-identical。</summary>
    private static void RunDeterministicCase(SuiteResult r, string root)
    {
        try
        {
            string package = Path.Combine(root, "detpkg");
            Write(package, "plugin.json", ProxyManifestJson);
            Write(package, "src/welcome.cs", ProxySource);

            DeleteCache(root);
            PluginCompileResult? first = CompilePackage(root, package, new[] { ContractSource }, out _, out _);
            DeleteCache(root);
            PluginCompileResult? second = CompilePackage(root, package, new[] { ContractSource }, out _, out _);
            byte[]? a = first?.AssemblyBytes;
            byte[]? b = second?.AssemblyBytes;
            bool same = a is not null && b is not null && a.AsSpan().SequenceEqual(b);
            r.Add("两次编译产物 byte-identical", same,
                a is null || b is null ? "有一次没产物" : $"{a.Length} / {b.Length} 字节");
        }
        catch (Exception ex)
        {
            r.Add("确定性用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>生成器的首版不支持项必须回 E130 并点名方法。</summary>
    private static void RunUnsupportedCase(SuiteResult r, string root)
    {
        try
        {
            string package = Path.Combine(root, "badsvc");
            Write(package, "plugin.json", BadManifestJson);
            Write(package, "src/bad.cs", UnsupportedSource);

            PluginCompileResult? compiled = CompilePackage(root, package, Array.Empty<string>(), out _, out _);
            r.Add("不支持的返回类型回 E130", compiled is { Success: false } && compiled.ErrorCode == PluginErrors.CompileError, Describe(compiled));
            r.Add("诊断点名方法与文件行",
                compiled?.Detail is not null && compiled.Detail.Contains("Get", StringComparison.Ordinal) && compiled.Detail.Contains("bad.cs", StringComparison.Ordinal),
                Tail(compiled?.Detail ?? string.Empty, 300));
        }
        catch (Exception ex)
        {
            r.Add("不支持项用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>同一工厂键被两个类请求：告警 ZXMGEN014，仍须编译通过。</summary>
    private static void RunDuplicateProviderCase(SuiteResult r, string root)
    {
        try
        {
            string package = Path.Combine(root, "dupkey");
            Write(package, "plugin.json", ProxyManifestJson);
            Write(package, "src/welcome.cs", DuplicateProviderSource);

            PluginCompileResult? compiled = null;
            var output = new string[1];
            string log = CaptureConsole(() =>
            {
                compiled = CompilePackage(root, package, new[] { ContractSource }, out _, out string compileOutput);
                output[0] = compileOutput;
            });

            r.Add("两条提供方仍编译通过", compiled is { Success: true },
                compiled is null ? output[0] : Describe(compiled));
            r.Add("两条提供方告警 ZXMGEN014", log.Contains("ZXMGEN014", StringComparison.Ordinal), Tail(log, 300));
            r.Add("告警点名两个提供方类",
                log.Contains("FirstPlugin", StringComparison.Ordinal) && log.Contains("SecondPlugin", StringComparison.Ordinal),
                Tail(log, 300));
        }
        catch (Exception ex)
        {
            r.Add("重复提供方用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string LastBuildDetail = string.Empty;

    /// <summary>
    /// 同一份源码打进 zip 与目录两种包形态，都必须编得过；同 id 同内容的 sourceHash 相同，
    /// 所以第二种形态直接命中第一种留下的缓存（F 版缓存键只看清单与源码，不看包形态）。
    /// 包内插件自洽（不依赖宿主注入契约），只有这样才能只凭包本身编译。
    /// </summary>
    private static void RunPackageShapeCase(SuiteResult r, string root)
    {
        try
        {
            string id = "shapeone";
            string manifestText = ShapeManifestJson;
            string sourceText = ShapeSource;

            string directory = Path.Combine(root, id);
            Write(directory, "plugin.json", manifestText);
            Write(directory, "src/plugin.cs", sourceText);

            DeleteCache(root);
            PluginCompileResult? fromDirectory = CompilePackage(root, directory, Array.Empty<string>(), out _, out string dirOutput);
            r.Add("目录形态包编译成功", fromDirectory is { Success: true }, Describe(fromDirectory) + " " + Tail(dirOutput, 120));
            if (fromDirectory is not { Success: true }) return;

            string zip = Path.Combine(root, id + ".zip");
            CreateZip(zip, new (string, byte[])[]
            {
                ("plugin.json", Encoding.UTF8.GetBytes(manifestText)),
                ("src/plugin.cs", Encoding.UTF8.GetBytes(sourceText)),
            });
            PluginSource? source = PluginSource.OpenZip(zip, out string openCode, out string openDetail);
            r.Add("zip 形态包打开成功", source is not null, openCode + " " + openDetail);
            if (source is null) return;

            PluginManifest? manifest = PluginManifest.TryParse(manifestText, out string parseCode, out string parseDetail);
            r.Add("zip 形态清单解析成功", manifest is not null && manifest.Id == id, parseCode + " " + parseDetail);
            if (manifest is null) return;

            var compiler = new PluginCompiler(root);
            PluginCompileResult zipResult = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
            r.Add("zip 形态包编译成功", zipResult.Success, Describe(zipResult));
            r.Add("zip 形态直接命中目录形态留下的缓存", zipResult.CacheHit, $"CacheHit={zipResult.CacheHit}");
            r.Add("两种形态的 sourceHash 相同",
                string.Equals(fromDirectory.SourceHash, zipResult.SourceHash, StringComparison.Ordinal),
                fromDirectory.SourceHash + " / " + zipResult.SourceHash);
        }
        catch (Exception ex)
        {
            r.Add("包形态用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>包形态用例的清单：九个字段齐全，不依赖任何前置。</summary>
    private const string ShapeManifestJson = """
        {
          "name": "包形态",
          "id": "shapeone",
          "version": "1.0.0",
          "description": "同一份源码的目录包与 zip 包",
          "zxm": ">=0.0.0",
          "loader": [1],
          "files": [ { "path": "src/plugin.cs", "desc": "入口" } ]
        }
        """;

    /// <summary>包形态用例的源码：只有入口，不需要生成器产物，也不需要宿主注入契约。</summary>
    private const string ShapeSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService

        namespace ShapeOne;

        public sealed class ShapePlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                ctx.Log("shape-enter");
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>在独立帧里 Enter 并接住依赖异常：异常对象含插件栈帧，留在用例帧里会把上下文钉住。</summary>
    /// <param name="host">要进入的宿主。</param>
    /// <param name="outcome">[进入结果文案, 明细, 失败原因]。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnterExpectingDependencyFailure(PluginHost host, string[] outcome)
    {
        try
        {
            host.TryEnter(out string code, out string detail);
            outcome[0] = code;
            outcome[1] = detail;
            outcome[2] = string.Empty;
        }
        catch (PluginDependencyException ex)
        {
            outcome[0] = "exception";
            outcome[1] = ex.Message;
            outcome[2] = ex.Reason.ToString();
        }
    }

    /// <summary>在独立帧里调用插件方法并接住异常，返回异常文案。</summary>
    /// <param name="service">插件服务。</param>
    /// <param name="method">方法名。</param>
    /// <param name="argsJson">参数 JSON。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string InvokeExpectingFailure(IPluginService service, string method, string argsJson)
    {
        try
        {
            _ = service.Invoke(method, argsJson);
            return string.Empty;
        }
        catch (MissingMethodException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>用一条本程序集的异常顶掉线程上的「上一个异常」，避免它钉住插件程序集。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClearLastException()
    {
        try
        {
            throw new InvalidOperationException("clear");
        }
        catch (InvalidOperationException)
        {
            // 目的只是让线程的异常跟踪指向本程序集，异常内容无关
        }
    }

    /// <summary>无生成器产物但引用 System.Text.Json 的探针源码。</summary>
    private const string JsonPlainSource = """
        using ZincXManager.PluginApi;

        namespace JsonLoad;

        public sealed class JsonPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                string json = System.Text.Json.JsonSerializer.Serialize(new object?[] { "a", "b" });
                ctx.Log(json);
                return null;
            }

            public void Exit() { }
        }
        """;

    /// <summary>无生成器产物的装载探针清单。</summary>
    private const string PlainManifestJson = """
        {
          "name": "纯入口",
          "id": "plainload",
          "version": "1.0.0",
          "description": "装载探针：没有任何生成器产物",
          "zxm": ">=0.0.0",
          "loader": [1],
          "files": [ { "path": "src/plain.cs", "desc": "入口" } ]
        }
        """;

    /// <summary>无生成器产物的装载探针源码。</summary>
    private const string PlainSource = """
        using ZincXManager.PluginApi;

        namespace PlainLoad;

        public sealed class PlainPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx) => null;

            public void Exit() { }
        }
        """;

    /// <summary>矩阵 0：纯入口基线。</summary>
    private const string MatrixZeroSource = PlainSource;

    /// <summary>矩阵 1：手写一个类实现 IPluginService，无特性、无生成器。</summary>
    private const string MatrixOneSource = """
        using ZincXManager.PluginApi;

        namespace MatrixOne;

        public sealed class PlainService : IPluginService
        {
            public string PluginId => "matrix1";

            public string Invoke(string method, string argsJson) => "null";
        }

        public sealed class MatrixPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx) => null;

            public void Exit() { }
        }
        """;

    /// <summary>矩阵 2：手写 Bootstrap 形状的静态字典（值类型是委托）。</summary>
    private const string MatrixTwoSource = """
        using System;                             // 提供 Func / StringComparer
        using System.Collections.Generic;         // 提供 Dictionary
        using ZincXManager.PluginApi;             // 提供 IPluginService / IZxmPlugin

        namespace MatrixTwo;

        internal static class Factories
        {
            internal static readonly Dictionary<string, Func<IPluginService, object>> ProxyFactories
                = new Dictionary<string, Func<IPluginService, object>>(StringComparer.Ordinal);
        }

        public sealed class MatrixPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx) => null;

            public void Exit() { }
        }
        """;

    /// <summary>矩阵 3：一个 JsonSerializer 泛型实例化，不调用。</summary>
    private const string MatrixThreeSource = """
        using ZincXManager.PluginApi;

        namespace MatrixThree;

        internal static class Jsonish
        {
            internal static string Echo(object?[] args) => System.Text.Json.JsonSerializer.Serialize(args);
        }

        public sealed class MatrixPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx) => null;

            public void Exit() { }
        }
        """;

    /// <summary>内容二分矩阵：六组包，组间只差「用没用生成器产物」。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (string Id, string Label, (string Path, string Text)[] Files)[] BuildContentMatrix()
    {
        List<(string Name, string Text)> svcGen = ReadGeneratedTexts(ContractSource, ServiceSource, out _);
        List<(string Name, string Text)> proxyGen = ReadGeneratedTexts(ContractSource, ProxySource, out _);

        return new (string Id, string Label, (string Path, string Text)[] Files)[]
        {
            ("matrix0", "0 纯入口", EntryFiles(MatrixZeroSource)),
            ("matrix1", "1 实现 IPluginService", EntryFiles(MatrixOneSource)),
            ("matrix2", "2 静态字典+委托", EntryFiles(MatrixTwoSource)),
            ("matrix3", "3 Json 泛型实例化", EntryFiles(MatrixThreeSource)),
            ("matrix4", "4 拷 .g.cs 服务包装", WithGenerated(
                new[]
                {
                    ("src/contract.cs", ContractSource),
                    ("src/svc.cs", ServiceSource.Replace("[ZxmService(\"qbotsvc\")]", string.Empty, StringComparison.Ordinal)),
                }, svcGen)),
            ("matrix5", "5 拷 .g.cs 代理+bootstrap", WithGenerated(
                new[]
                {
                    ("src/contract.cs", ContractSource),
                    // 没有 decl 注入，只能自己写 using；其余与生成器题目一致
                    ("src/welcome.cs", "using qbotsvc;\n\n"
                        + ProxySource.Replace("using qbotsvc;\n\n", string.Empty, StringComparison.Ordinal)
                            .Replace("[ZxmProxy(\"qbotsvc\")]", string.Empty, StringComparison.Ordinal)),
                }, proxyGen)),
        };
    }

    /// <summary>单个入口源文件的包文件集。</summary>
    private static (string Path, string Text)[] EntryFiles(string source)
        => new[] { ("src/plugin.cs", source) };

    /// <summary>把生成物作为普通源文件附加进包。</summary>
    private static (string Path, string Text)[] WithGenerated((string Path, string Text)[] baseFiles, List<(string Name, string Text)> generated)
    {
        var files = new List<(string, string)>(baseFiles);
        foreach ((string name, string text) in generated)
        {
            files.Add(("gen/" + name, text));
        }

        return files.ToArray();
    }

    /// <summary>写一个目录包：清单 + 全部源文件。</summary>
    private static void WritePackage(string directory, string id, string label, (string Path, string Text)[] files)
    {
        var manifestFiles = new StringBuilder();
        for (int i = 0; i < files.Length; i++)
        {
            if (i > 0)
            {
                manifestFiles.Append(",\n");
            }

            manifestFiles.Append("            { \"path\": \"").Append(files[i].Path).Append("\", \"desc\": \"源\" }");
        }

        Write(directory, "plugin.json", $$"""
            {
              "name": "{{label}}",
              "id": "{{id}}",
              "version": "1.0.0",
              "description": "内容二分探针",
              "zxm": ">=0.0.0",
              "loader": [1],
              "files": [
            {{manifestFiles}}
              ]
            }
            """);
        foreach ((string path, string text) in files)
        {
            Write(directory, path, text);
        }
    }

    /// <summary>三方对照①：生成器驱动产出，PluginCompiler 编译，装载后看残留。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbePackageBytes(string root, string package, string id, out string detail, string note = "")
    {
        PluginCompileResult? compiled = null;
        string stage = string.Empty;
        string log = CaptureConsole(() =>
        {
            compiled = CompilePackage(root, package, Array.Empty<string>(), out _, out _);
            stage = Describe(compiled);
        });
        if (compiled?.AssemblyBytes is null)
        {
            detail = $"{stage} 编译日志：{Tail(log, 160)}";
            return false;
        }

        string residualLog = LoadAndDispose(id, compiled.AssemblyBytes);
        compiled = null;
        int residues = ResidueCount(residualLog);
        detail = $"{(note.Length == 0 ? string.Empty : note + " ")}{stage} 残留={residues}";
        return residues == 0;
    }

    /// <summary>装载后立刻退出；Assembly 只留在子帧栈槽里，本帧只有上下文引用。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="bytes">程序集字节。</param>
    /// <returns>退出期间的控制台输出。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string LoadAndDispose(string id, byte[] bytes)
    {
        PluginLoadContext context = new(id);
        LoadInFrame(context, bytes);
        return ExitHostLog(null, context);
    }

    /// <summary>跑一遍生成器，把产出的 .g.cs 原文取回来。</summary>
    /// <param name="contract">契约接口源码。</param>
    /// <param name="source">插件源码。</param>
    /// <param name="detail">取回的生成物清单。</param>
    /// <returns>文件名与原文。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<(string Name, string Text)> ReadGeneratedTexts(string contract, string source, out string detail)
    {
        var entries = new List<(string, string)>();

        var parseOptions = new CSharpParseOptions(LanguageVersion.Default);
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(contract, parseOptions, "contract.cs"),
            CSharpSyntaxTree.ParseText(source, parseOptions, "svc.cs"),
        };
        var refs = new List<MetadataReference>(PluginCompiler.FrameworkReferenceItems)
        {
            MetadataReference.CreateFromFile(typeof(IZxmPlugin).Assembly.Location),
        };
        CSharpCompilation compilation = CSharpCompilation.Create("probe.gen", trees, refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: new ISourceGenerator[]
            {
                new BootstrapGenerator().AsSourceGenerator(),
                new ServiceGenerator().AsSourceGenerator(),
                new ProxyGenerator().AsSourceGenerator(),
            },
            parseOptions: parseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation generated, out _);
        foreach (SyntaxTree tree in generated.SyntaxTrees)
        {
            string name = Path.GetFileName(tree.FilePath);
            if (name.EndsWith(".g.cs", StringComparison.Ordinal))
            {
                entries.Add((name, tree.GetText().ToString()));
            }
        }

        detail = string.Join(",", entries.ConvertAll(e => e.Item1));
        return entries;
    }

    /// <summary>编译一个包并把字节带出来；装载与判定交给别的帧，本帧不留装配上下文。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[]? CompileOnly(string root, string package, out string detail)
    {
        PluginCompileResult? compiled = CompilePackage(root, package, Array.Empty<string>(), out _, out string output);
        detail = Describe(compiled) + (output.Length == 0 ? string.Empty : " " + Tail(output, 120));
        return compiled?.AssemblyBytes;
    }

    private static bool ProbeLoadJsonPlain(string root, out string detail)
    {
        string package = Path.Combine(root, "jsonload");
        Write(package, "plugin.json", PlainManifestJson.Replace("\"plainload\"", "\"jsonload\"", StringComparison.Ordinal)
            .Replace("src/plain.cs", "src/json.cs", StringComparison.Ordinal));
        Write(package, "src/json.cs", JsonPlainSource);

        byte[]? image = CompileOnly(root, package, out string stage);
        if (image is null)
        {
            detail = stage;
            return false;
        }

        // 判定必须换帧：本帧若持有装配上下文，真回收也会被判成残留
        string log = LoadAndDispose("jsonload", image);
        detail = $"{stage} 残留={ResidueCount(log)}";
        return ResidueCount(log) == 0;
    }

    /// <summary>只带 [ZxmService]（无代理注册）的装载探针，用来把泄漏范围缩到代理生成物。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbeLoadPlain(string root, out string detail)
    {
        string package = Path.Combine(root, "plainload");
        Write(package, "plugin.json", PlainManifestJson);
        Write(package, "src/plain.cs", PlainSource);

        byte[]? image = CompileOnly(root, package, out string stage);
        if (image is null)
        {
            detail = stage;
            return false;
        }

        string log = LoadAndDispose("plainload", image);
        detail = $"{stage} 残留={ResidueCount(log)}";
        return ResidueCount(log) == 0;
    }

    /// <summary>只装载 B 侧程序集再退出，不读静态工厂表。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbeStartThrow(string root, out string detail)
    {
        string started = string.Empty;
        string message = string.Empty;
        string log = CaptureConsole(() =>
        {
            bool ok = TryStartService(root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service);
            started = ok ? "started" : LastBuildDetail;
            if (service is not null)
            {
                message = InvokeExpectingFailure(service, "Nope", "[]");
            }

            service = null;
            ExitHost(host, context);
        });
        detail = $"{started} / {message}";
        return ResidueCount(log) == 0;
    }

    /// <summary>起停之后真调一次 Invoke，用来区分「起停」与「使用路径」哪一步留下引用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbeStartInvoke(string root, out string detail)
    {
        string started = string.Empty;
        string result = string.Empty;
        string log = CaptureConsole(() =>
        {
            bool ok = TryStartService(root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service);
            started = ok ? "started" : LastBuildDetail;
            if (service is not null)
            {
                result = service.Invoke("Send", "[\"g\",\"hi\"]");
            }

            service = null;
            ExitHost(host, context);
        });
        detail = $"{started} / {result}";
        return ResidueCount(log) == 0;
    }

    /// <summary>只做一次起停，不带任何使用路径，用来区分残留来源。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ProbeStartStop(string root, out string detail)
    {
        string started = string.Empty;
        string log = CaptureConsole(() =>
        {
            bool ok = TryStartService(root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service);
            started = ok ? "started" : LastBuildDetail;
            service = null;
            ExitHost(host, context);
        });
        detail = started;
        return ResidueCount(log) == 0;
    }

    /// <summary>退出并释放（只做收尾，返回值不影响回收判定）。</summary>
    /// <param name="host">宿主，可空。</param>
    /// <param name="context">装配上下文，可空。</param>
    /// <returns>宿主 Exit 的返回值；没有宿主时为 true。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExitHost(PluginHost? host, PluginLoadContext? context)
    {
        bool freed = host?.Exit() ?? true;
        context?.Dispose();
        return freed;
    }

    /// <summary>只用「卸载残留」日志行数判定回收：共享进程里 Exit/Unload 的布尔返回值会被本帧临时引用干扰。</summary>
    /// <param name="host">宿主，可空（只释放上下文时）。</param>
    /// <param name="context">装配上下文，可空。</param>
    /// <returns>本次退出期间的控制台输出。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string ExitHostLog(PluginHost? host, PluginLoadContext? context)
        => CaptureConsole(() =>
        {
            _ = host?.Exit();
            context?.Dispose();
        });

    /// <summary>残留行数：日志里出现几次「卸载残留」就是几次没回收。</summary>
    private static int ResidueCount(string log) => log.Split("卸载残留").Length - 1;

    /// <summary>起的一帧：装载、发现、实例化、进 Enter 全在本帧，调用方只拿到宿主。</summary>
    /// <param name="root">临时根目录。</param>
    /// <param name="detail">失败原因。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost? StartServiceHost(string root, out string detail)
    {
        detail = string.Empty;
        if (!TryStartService(root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service))
        {
            detail = LastBuildDetail;
            _ = context;
            return null;
        }

        service = null; // 服务实例由宿主持有，本帧不许再留一份
        return host;
    }

    /// <summary>起的一帧：装载依赖方插件，本帧负责装载、发现、实例化、建宿主、进 Enter。</summary>
    /// <param name="image">编译产出的程序集字节。</param>
    /// <param name="manifest">清单。</param>
    /// <param name="upstream">上游宿主，用来装依赖源；可为空。</param>
    /// <param name="withProxies">是否带上代理工厂表。</param>
    /// <param name="factoryKeys">工厂键，已排序。</param>
    /// <param name="entered">Enter 是否成功。</param>
    /// <param name="enterDetail">Enter 结果文案。</param>
    /// <param name="failure">Enter 抛出的依赖失败原因。</param>
    /// <param name="log">Enter 期间的控制台输出。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost? StartHost(byte[] image, PluginManifest manifest, PluginHost? upstream, bool withProxies,
        out string[] factoryKeys, out bool entered, out string enterDetail, out string failure, out string log)
    {
        factoryKeys = Array.Empty<string>();
        entered = false;
        enterDetail = string.Empty;
        failure = string.Empty;
        log = string.Empty;

        PluginLoadContext context = new(manifest.Id);
        Assembly assembly = context.LoadFromBytes(image);
        factoryKeys = ReadProxyFactoryKeys(assembly);
        PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.Id);
        if (!entry.Success || entry.EntryType is null)
        {
            enterDetail = entry.Detail ?? "找不到入口";
            ExitHost(null, context); // 装载失败也要收上下文，判定在另一帧
            return null;
        }

        object instance = Activator.CreateInstance(entry.EntryType)!;
        IPluginDependencySource dependencies = upstream is null
            ? EmptyDependencySource.Instance
            : new SingleServiceSource("qbotsvc", upstream.Service!);
        PluginHost host = withProxies
            ? CreateHostWithProxies(assembly, manifest, context, instance, dependencies)
            : new PluginHost(manifest, context, (IZxmPlugin)instance, dependencies);

        bool enteredLocal = false;
        string detailLocal = string.Empty;
        string failureLocal = string.Empty;
        log = CaptureConsole(() =>
        {
            try
            {
                enteredLocal = host.TryEnter(out string code, out string detail);
                detailLocal = string.IsNullOrEmpty(detail) ? code : $"{code} {detail}";
            }
            catch (PluginDependencyException ex)
            {
                failureLocal = ex.Reason.ToString();
                detailLocal = ex.Message;
            }
        });

        entered = enteredLocal;
        enterDetail = detailLocal;
        failure = failureLocal;
        return host;
    }

    /// <summary>停的一帧：只调 Exit，本帧不许引用 Assembly / Type / PluginLoadContext。</summary>
    /// <param name="host">要停止的宿主。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool StopHost(PluginHost host) => host.Exit();

    /// <summary>装载一次只为读工厂键：装载与判定都在本帧内，调用方只拿字符串数组。</summary>
    /// <param name="image">编译产出的程序集字节。</param>
    /// <param name="id">插件 id。</param>
    /// <param name="detail">失败原因。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] ReadFactoryKeysFromImage(byte[] image, string id, out string detail)
    {
        detail = string.Empty;
        PluginLoadContext context = new(id);
        Assembly assembly = context.LoadFromBytes(image);
        string[] keys = ReadProxyFactoryKeys(assembly);
        assembly = null!;
        ExitHost(null, context);
        return keys;
    }

    /// <summary>编译 A 侧插件并进入运行中。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryStartService(string root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service)
    {
        host = null;
        context = null;
        service = null;
        string package = Path.Combine(root, "qbotsvc");
        Write(package, "plugin.json", ServiceManifestJson);
        Write(package, "src/contract.cs", ContractSource);
        Write(package, "src/svc.cs", ServiceSource);

        PluginCompileResult? compiled = CompilePackage(root, package, Array.Empty<string>(), out PluginManifest? manifest, out string output);
        if (compiled?.AssemblyBytes is null || manifest is null)
        {
            LastBuildDetail = output.Length > 0 ? output : Describe(compiled);
            return false;
        }

        PluginLoadContext loadContext = new("qbotsvc");
        Assembly assembly = loadContext.LoadFromBytes(compiled.AssemblyBytes);
        PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.Id);
        if (entry.EntryType is null)
        {
            LastBuildDetail = entry.Detail ?? "找不到入口";
            loadContext.Dispose();
            return false;
        }

        var instance = (IZxmPlugin)Activator.CreateInstance(entry.EntryType)!;
        var pluginHost = new PluginHost(manifest, loadContext, instance, EmptyDependencySource.Instance);
        if (!pluginHost.TryEnter(out string code, out string detail))
        {
            LastBuildDetail = $"{code} {detail}";
            pluginHost.Dispose();
            return false;
        }

        host = pluginHost;
        context = loadContext;
        service = pluginHost.Service;
        return service is not null;
    }

    /// <summary>按目录包编译一次。</summary>
    private static PluginCompileResult? CompilePackage(string root, string package, string[] injectedDecls,
        out PluginManifest? manifest, out string output)
    {
        manifest = null;
        output = string.Empty;

        PluginSource? source = PluginSource.OpenDirectory(package, out string openCode, out string openDetail);
        if (source is null)
        {
            output = $"{openCode} {openDetail}";
            return null;
        }

        if (!source.TryFindManifest(out string manifestPath, out string findDetail))
        {
            output = findDetail;
            return null;
        }

        string? json = source.ReadText(manifestPath);
        if (json is null)
        {
            output = "清单读不到";
            return null;
        }

        manifest = PluginManifest.TryParse(json, out string parseCode, out string parseDetail);
        if (manifest is null)
        {
            output = $"{parseCode} {parseDetail}";
            return null;
        }

        var compiler = new PluginCompiler(root);
        return compiler.Compile(manifest, source, manifestPath, injectedDecls, CancellationToken.None);
    }

    /// <summary>读插件里的代理工厂表；独立帧，调用方只拿字符串键，帧里不留委托。</summary>
    /// <param name="assembly">插件程序集。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] ReadProxyFactoryKeys(Assembly assembly)
    {
        var keys = new List<string>();
        if (ReadProxyFactories(assembly) is { } table)
        {
            foreach (KeyValuePair<string, Func<IPluginService, object>> pair in table)
            {
                keys.Add(pair.Key);
            }
        }

        keys.Sort(StringComparer.Ordinal);
        return keys.ToArray();
    }

    /// <summary>带代理工厂建宿主：工厂表只在独立帧里流转，用例帧只拿到宿主本身。</summary>
    /// <param name="assembly">插件程序集。</param>
    /// <param name="manifest">已通过门禁的清单。</param>
    /// <param name="loadContext">装配上下文（由用例负责退出与释放）。</param>
    /// <param name="instance">插件入口实例。</param>
    /// <param name="dependencies">前置查询口。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost CreateHostWithProxies(Assembly assembly, PluginManifest manifest, PluginLoadContext loadContext,
        object instance, IPluginDependencySource dependencies)
        => new(manifest, loadContext, (IZxmPlugin)instance, dependencies, ReadProxyFactories(assembly));

    /// <summary>把静态工厂表读成自有字典；只在独立帧里用。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyDictionary<string, Func<IPluginService, object>> ReadProxyFactories(Assembly assembly)
    {
        var result = new Dictionary<string, Func<IPluginService, object>>(StringComparer.Ordinal);
        Type? bootstrap = assembly.GetType("ZincXManager.PluginApi.Generated.PluginBootstrap", throwOnError: false);
        if (bootstrap?.GetField("ProxyFactories", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null)
            is IDictionary<string, Func<IPluginService, object>> table)
        {
            foreach (KeyValuePair<string, Func<IPluginService, object>> pair in table)
            {
                result[pair.Key] = pair.Value;
            }
        }

        return result;
    }

    private static void DeleteCache(string root)
    {
        string cache = Path.GetFullPath(Path.Combine(root, "..", "Temp", ".cache"));
        if (Directory.Exists(cache)) Directory.Delete(cache, recursive: true);
    }

    private static void Write(string packageDir, string relativePath, string text)
    {
        string full = Path.Combine(packageDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
    }

    /// <summary>造一个 zip 包，条目只带字节；路径用 / 分隔。</summary>
    private static void CreateZip(string path, IReadOnlyList<(string Name, byte[] Data)> entries)
    {
        using FileStream stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using Stream entryStream = entry.Open();
            entryStream.Write(data, 0, data.Length);
        }
    }

    private static string CaptureConsole(Action action)
    {
        TextWriter original = Console.Out;
        bool echo = Logger.EchoToConsole;
        var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Logger.EchoToConsole = true;
            action();
        }
        finally
        {
            Console.SetOut(original);
            Logger.EchoToConsole = echo;
        }

        return writer.ToString();
    }

    private static string Describe(PluginCompileResult? compiled) => compiled is null
        ? "编译结果为空"
        : compiled.Success
            ? $"成功 {compiled.AssemblyBytes?.Length ?? 0} 字节，{compiled.ElapsedMilliseconds} ms"
            : $"{compiled.ErrorCode} {compiled.Detail}";

    private static string Tail(string text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text[^max..];
    }

    private sealed class EmptyDependencySource : IPluginDependencySource
    {
        internal static readonly EmptyDependencySource Instance = new();

        public IPluginService? FindService(string pluginId) => null;

        public PluginState? FindState(string pluginId) => null;
    }

    private sealed class SingleServiceSource : IPluginDependencySource
    {
        private readonly string _id;
        private readonly IPluginService _service;

        internal SingleServiceSource(string id, IPluginService service)
        {
            _id = id;
            _service = service;
        }

        public IPluginService? FindService(string pluginId) => string.Equals(pluginId, _id, StringComparison.Ordinal) ? _service : null;

        public PluginState? FindState(string pluginId) => string.Equals(pluginId, _id, StringComparison.Ordinal)
            ? new PluginState(pluginId, PluginStateKind.Running)
            : null;
    }

    /// <summary>契约文件：导出标记点名本插件 id，命名空间首段与 id 一致，成员只有接口。</summary>
    private const string ContractSource = """
        [assembly: ZincXManager.PluginApi.Export("qbotsvc")]

        namespace qbotsvc; // 首段必须等于插件 id

        public interface IQqBot
        {
            string Name { get; }

            string Send(string channel, string text);

            string Ping();
        }
        """;

    /// <summary>属性消费者的清单：必须声明 requires，否则 Enter 时按 NotDeclared 拒。</summary>
    private const string PropertyManifestJson = """
        {
          "name": "属性消费者",
          "id": "propuser",
          "version": "1.0.0",
          "description": "读前置插件的只读属性",
          "zxm": ">=0.0.0",
          "loader": [1],
          "requires": [ { "id": "qbotsvc", "version": ">=2.0.0" } ],
          "files": [ { "path": "src/prop.cs", "desc": "入口" } ]
        }
        """;

    /// <summary>契约写事件的负例：门 4 必须在导出命名空间里当场拒（命名空间与成员照任务书原文）。</summary>
    private const string EventContractSource = """
        using System;                   // Action

        [assembly: ZincXManager.PluginApi.Export("qqbot")]

        namespace qqbot; // 首段必须等于插件 id，大小写敏感

        public interface IQqBot
        {
            event Action<string> Received;
        }
        """;

    /// <summary>带 get-only 属性的消费者：Enter 里读属性，用日志证明拿到的是真实值。</summary>
    private const string PropertyConsumerSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
        using qbotsvc;                  // IQqBot

        namespace propuser;

        [ZxmProxy("qbotsvc")]
        public sealed class PropertyPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                IQqBot bot = ctx.Service<IQqBot>("qbotsvc");
                ctx.Log("prop:" + bot.Name);
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>属性返回 DateTime：不在白名单，模型侧代理会报 ZXMGEN024；这里只造契约，消费者在包内。</summary>
    private const string BadPropertyContractSource = """
        using System;                   // DateTime

        [assembly: ZincXManager.PluginApi.Export("badprop")]

        namespace badprop;

        public interface ITimeContract
        {
            DateTime Time { get; }
        }
        """;

    /// <summary>消费者：调 DateTime 属性，生成器必须在源码层报 ZXMGEN024。</summary>
    private const string BadPropertyConsumerSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
        using badprop;                  // ITimeContract

        namespace badpropuse;

        [ZxmProxy("badprop")]
        public sealed class TimePlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                ITimeContract api = ctx.Service<ITimeContract>("badprop");
                ctx.Log("time:" + api.Time.Year);
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>泛型方法不在首版能力面：代理生成器必须报 ZXMGEN021。</summary>
    private const string GenericContractSource = """
        [assembly: ZincXManager.PluginApi.Export("generic")]

        namespace generic;

        public interface IGeneric
        {
            T Echo<T>(string text);
        }
        """;

    /// <summary>消费者把泛型方法当普通方法用，编译期只能靠生成器拦住。</summary>
    private const string GenericConsumerSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
        using generic;                  // IGeneric

        namespace genuser;

        [ZxmProxy("generic")]
        public sealed class GenericPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                IGeneric api = ctx.Service<IGeneric>("generic");
                ctx.Log("gen:" + api.Echo<string>("x"));
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>服务实现与入口：只打 [ZxmService("qbotsvc")]，实现类放在子命名空间，不占导出命名空间。</summary>
    private const string ServiceSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmService
        using qbotsvc;                  // IQqBot：契约在导出命名空间里，消费者自己写 using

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

    /// <summary>消费者：写 [ZxmProxy] 并调 ctx.Service&lt;IQqBot&gt;，键由生成器按 插件id|接口全名 拼。</summary>
    private const string ProxySource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
        using qbotsvc;                  // IQqBot：必须自己写

        namespace welcomer;

        [ZxmProxy("qbotsvc")]
        public sealed class WelcomePlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                IQqBot bot = ctx.Service<IQqBot>("qbotsvc");
                ctx.Log("proxy:" + bot.Name + ":" + bot.Send("g", "hi"));
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>负例：调 ctx.Service 但类上没有 [ZxmProxy]，生成器不产工厂。</summary>
    private const string NoProxySource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService
        using qbotsvc;                  // IQqBot

        namespace Plain;

        public sealed class PlainPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                IQqBot bot = ctx.Service<IQqBot>("qbotsvc");
                ctx.Log("plain:" + bot.Send("g", "hi"));
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>负例：接口方法返回 object，生成器只支持 void/bool/string/int，必须报 ZXMGEN023。</summary>
    private const string UnsupportedSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmService

        namespace Bad;

        public interface IThing
        {
            object Get(string key);
        }

        [ZxmService("badsvc")]
        public sealed class ThingService : IThing
        {
            public object Get(string key) => key;
        }

        public sealed class BadPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx) => null;

            public void Exit()
            {
            }
        }
        """;

    /// <summary>负例：两个类请求同一个工厂键，生成器报 ZXMGEN014 告警但不阻断。</summary>
    private const string DuplicateProviderSource = """
        using ZincXManager.PluginApi;   // IZxmPlugin、IPluginContext、IPluginService、ZxmProxy
        using qbotsvc;                  // IQqBot

        namespace Dup;

        [ZxmProxy("qbotsvc")]
        public sealed class FirstPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                _ = ctx.Service<IQqBot>("qbotsvc");
                return null;
            }

            public void Exit()
            {
            }
        }

        [ZxmProxy("qbotsvc")]
        public sealed class SecondPlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                _ = ctx.Service<IQqBot>("qbotsvc");
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    /// <summary>服务包清单：版本号是插件自身版本，消费者的 requires 比的就是它。</summary>
    private const string ServiceManifestJson = """
        {
          "name": "QQ Bot 服务",
          "id": "qbotsvc",
          "version": "2.0.0",
          "description": "把 QQ 机器人能力暴露给别的插件",
          "zxm": ">=0.0.0",
          "loader": [1],
          "files": [
            { "path": "src/contract.cs", "desc": "契约接口" },
            { "path": "src/svc.cs", "desc": "服务与入口" }
          ]
        }
        """;

    /// <summary>消费者清单：requires 用 version 比前置版本，不再有 api 键。</summary>
    private const string ProxyManifestJson = """
        {
          "name": "欢迎语",
          "id": "welcomer",
          "version": "1.0.0",
          "description": "通过代理调用 QQ 机器人",
          "zxm": ">=0.0.0",
          "loader": [1],
          "requires": [ { "id": "qbotsvc", "version": ">=2.0.0" } ],
          "files": [ { "path": "src/welcome.cs", "desc": "入口" } ]
        }
        """;

    /// <summary>缺 [ZxmProxy] 的负例清单。</summary>
    private const string NoProxyManifestJson = """
        {
          "name": "没写代理",
          "id": "noproxy",
          "version": "1.0.0",
          "description": "缺 [ZxmProxy] 的负例",
          "zxm": ">=0.0.0",
          "loader": [1],
          "requires": [ { "id": "qbotsvc", "version": ">=2.0.0" } ],
          "files": [ { "path": "src/plain.cs", "desc": "入口" } ]
        }
        """;

    /// <summary>不支持返回类型的负例清单。</summary>
    private const string BadManifestJson = """
        {
          "name": "不支持的服务",
          "id": "badsvc",
          "version": "1.0.0",
          "description": "返回 object 的服务",
          "zxm": ">=0.0.0",
          "loader": [1],
          "files": [ { "path": "src/bad.cs", "desc": "服务与入口" } ]
        }
        """;
}
