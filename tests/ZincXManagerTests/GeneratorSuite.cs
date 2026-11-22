using System;                                    // 提供 Guid / Activator / Func / StringComparison
using System.Collections.Generic;                // 提供 Dictionary / IReadOnlyDictionary
using System.IO;                                 // 提供 Path / Directory / File / StringWriter
using System.Reflection;                         // 提供 Assembly / BindingFlags
using System.Text;                               // 提供 UTF8Encoding
using System.Threading;                          // 提供 CancellationToken
using ZincXManager.PluginApi;                    // 提供 IZxmPlugin / IPluginService / PluginDependencyException
using ZincXManagerServer.Plugins;                // 提供 PluginCompiler / PluginSource / PluginHost / PluginLoadContext
using ZincXManagerShared.Logging;                // 提供 Logger / LogLevel

namespace ZincXManagerTests;

/// <summary>套件 39：插件源生成器（服务包装、跨插件代理、依赖通道、产物确定性）。</summary>
public static class GeneratorSuite
{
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
            RunNoProxyCase(r, root);
            RunDeterministicCase(r, root);
            RunUnsupportedCase(r, root);
            RunExamplesCase(r, root);
        }
        catch (Exception ex)
        {
            // 一条用例炸掉不能吞掉整张表
            r.Add("套件异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    /// <summary>A 侧：[ZxmService] 生成服务包装，Invoke 打到真实方法。</summary>
    private static void RunServiceCase(SuiteResult r, string root)
    {
        try
        {
            bool started = TryStartService(root, out PluginHost? host, out PluginLoadContext? context, out IPluginService? service);
            r.Add("A 侧 [ZxmService] 编译并进入运行中", started, started ? string.Empty : LastBuildDetail);
            if (!started || host is null || service is null) return;

            try
            {
                string result = service.Invoke("Send", "[\"g\",\"hi\"]");
                r.Add("Invoke 打到真实方法（回 g:hi）", result == "\"g:hi\"", result);
                r.Add("生成的服务类带插件 id", service.PluginId == "qbotsvc", service.PluginId);
                r.Add("生成的服务类带 api 版本", service.ApiVersion == 2, service.ApiVersion.ToString());
                r.Add("空参数串按空数组归一", service.Invoke("Ping", string.Empty) == "\"pong\"", service.Invoke("Ping", string.Empty));

                string missing = string.Empty;
                try
                {
                    service.Invoke("Nope", "[]");
                }
                catch (MissingMethodException ex)
                {
                    missing = ex.Message;
                }

                r.Add("未知方法回 MissingMethodException", missing.Contains("没有这个方法", StringComparison.Ordinal), missing);
            }
            finally
            {
                host.Exit();
                context?.Dispose();
            }
        }
        catch (Exception ex)
        {
            r.Add("A 侧用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>B 侧：[ZxmProxy] 生成代理，ctx.Service 调用回到 A。</summary>
    private static void RunProxyCase(SuiteResult r, string root)
    {
        try
        {
            bool started = TryStartService(root, out PluginHost? serviceHost, out PluginLoadContext? serviceContext, out IPluginService? service);
            r.Add("B 侧前置：A 插件已运行", started, started ? string.Empty : LastBuildDetail);
            if (!started || service is null) return;

            try
            {
                string package = Path.Combine(root, "welcomer");
                Write(package, "plugin.json", ProxyManifestJson);
                Write(package, "src/welcome.cs", ProxySource);

                PluginCompileResult? compiled = CompilePackage(root, package, new[] { ContractSource }, out PluginManifest? manifest, out string output);
                r.Add("B 侧 [ZxmProxy] 编译成功", compiled is { Success: true }, Describe(compiled));
                if (compiled?.AssemblyBytes is null || manifest is null) return;

                using var context = new PluginLoadContext("welcomer");
                Assembly assembly = context.LoadFromBytes(compiled.AssemblyBytes);
                PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.ProvidesApi, manifest.Id);
                r.Add("B 侧入口就绪", entry.Success && entry.EntryType is not null, entry.Detail ?? string.Empty);
                if (entry.EntryType is null) return;

                IReadOnlyDictionary<string, Func<IPluginService, object>> factories = ReadProxyFactories(assembly);
                r.Add("生成器产出代理工厂", factories.Count == 1, string.Join(",", factories.Keys));
                r.Add("工厂键是 pluginId|接口全名", factories.ContainsKey("qbotsvc|QqBot.IQqBot"), string.Join(",", factories.Keys));

                var instance = (IZxmPlugin)Activator.CreateInstance(entry.EntryType)!;
                using var host = new PluginHost(manifest, context, instance, new SingleServiceSource("qbotsvc", service), factories);
                bool entered = false;
                var outcome = new string[2];
                string log = CaptureConsole(() =>
                {
                    entered = host.TryEnter(out string code, out string detail);
                    outcome[0] = code;
                    outcome[1] = detail;
                });
                r.Add("B 侧 Enter 成功", entered, entered ? string.Empty : $"{outcome[0]} {outcome[1]}");
                r.Add("B 侧经代理调回 A（日志 proxy:g:hi）", log.Contains("[plugin:welcomer] proxy:g:hi", StringComparison.Ordinal), Tail(log, 300));
                _ = output;
            }
            finally
            {
                serviceHost?.Exit();
                serviceContext?.Dispose();
            }
        }
        catch (Exception ex)
        {
            r.Add("B 侧用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>B 侧没写 [ZxmProxy] 就调 Service：必须 NoProxy。</summary>
    private static void RunNoProxyCase(SuiteResult r, string root)
    {
        try
        {
            bool started = TryStartService(root, out PluginHost? serviceHost, out PluginLoadContext? serviceContext, out IPluginService? service);
            r.Add("NoProxy 用例前置：A 插件已运行", started, started ? string.Empty : LastBuildDetail);
            if (!started || service is null) return;

            try
            {
                string package = Path.Combine(root, "noproxy");
                Write(package, "plugin.json", NoProxyManifestJson);
                Write(package, "src/plain.cs", NoProxySource);

                PluginCompileResult? compiled = CompilePackage(root, package, new[] { ContractSource }, out PluginManifest? manifest, out string output);
                r.Add("没写 [ZxmProxy] 也能编译（代理不进源码）", compiled is { Success: true }, Describe(compiled));
                if (compiled?.AssemblyBytes is null || manifest is null) return;

                using var context = new PluginLoadContext("noproxy");
                Assembly assembly = context.LoadFromBytes(compiled.AssemblyBytes);
                r.Add("没写 [ZxmProxy] 不产代理工厂", ReadProxyFactories(assembly).Count == 0, "计数");

                PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.ProvidesApi, manifest.Id);
                if (entry.EntryType is null)
                {
                    r.Add("没写 [ZxmProxy] 的入口就绪", false, entry.Detail ?? string.Empty);
                    return;
                }

                var instance = (IZxmPlugin)Activator.CreateInstance(entry.EntryType)!;
                using var host = new PluginHost(manifest, context, instance, new SingleServiceSource("qbotsvc", service));
                bool entered = false;
                var outcome = new string[2];
                PluginDependencyException? failure = null;
                CaptureConsole(() =>
                {
                    try
                    {
                        entered = host.TryEnter(out string code, out string detail);
                        outcome[0] = code;
                        outcome[1] = detail;
                    }
                    catch (PluginDependencyException ex)
                    {
                        failure = ex;
                    }
                });

                string detail = outcome[1] ?? string.Empty;
                bool noProxy = failure?.Reason == DependencyFailure.NoProxy
                    || detail.Contains("NoProxy", StringComparison.OrdinalIgnoreCase)
                    || detail.Contains("代理", StringComparison.Ordinal);
                r.Add("没写 [ZxmProxy] 调 Service 抛 NoProxy", !entered && noProxy,
                    failure is null ? $"{outcome[0]} {detail}" : $"{failure.Reason} {failure.Message}");
                _ = output;
            }
            finally
            {
                serviceHost?.Exit();
                serviceContext?.Dispose();
            }
        }
        catch (Exception ex)
        {
            r.Add("NoProxy 用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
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

    private static string LastBuildDetail = string.Empty;

    /// <summary>仓库外的两个示例包必须真能编译（示例坏了比没有更糟）。</summary>
    private static void RunExamplesCase(SuiteResult r, string root)
    {
        const string examples = @"E:\AICHAT\zxm-plugin-plan\examples";
        string servicePackage = Path.Combine(examples, "qqbot");
        string proxyPackage = Path.Combine(examples, "welcome");
        if (!Directory.Exists(servicePackage) || !Directory.Exists(proxyPackage))
        {
            r.Note("示例目录不在，跳过 examples 编译校验");
            return;
        }

        try
        {
            PluginCompileResult? service = CompilePackage(root, servicePackage, Array.Empty<string>(), out PluginManifest? serviceManifest, out string output);
            r.Add("示例 qqbot 编译成功", service is { Success: true }, Describe(service));
            r.Note($"qqbot 清单 provides.api = {serviceManifest?.ProvidesApi.ToString() ?? "无"}");

            string declPath = Path.Combine(servicePackage, "contract", "qqbot.decl.cs");
            string decl = File.Exists(declPath) ? File.ReadAllText(declPath) : string.Empty;
            PluginCompileResult? proxy = CompilePackage(root, proxyPackage, new[] { decl }, out PluginManifest? proxyManifest, out string proxyOutput);
            r.Add("示例 welcome 编译成功（靠注入 decl）", proxy is { Success: true }, Describe(proxy));
            _ = output;
            _ = proxyOutput;
            if (proxy?.AssemblyBytes is null) return;

            using var context = new PluginLoadContext("welcome-example");
            Assembly assembly = context.LoadFromBytes(proxy.AssemblyBytes);
            IReadOnlyDictionary<string, Func<IPluginService, object>> factories = ReadProxyFactories(assembly);
            r.Add("示例 welcome 产出一个代理工厂", factories.Count == 1, string.Join(",", factories.Keys));
            r.Add("示例 welcome 的工厂键指向 qqbot 契约",
                factories.ContainsKey("qqbot|QqBot.Contract.IQqBot"), string.Join(",", factories.Keys));
            _ = proxyManifest;
        }
        catch (Exception ex)
        {
            r.Add("示例编译用例异常", false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>编译 A 侧插件并进入运行中。</summary>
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
        PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.ProvidesApi, manifest.Id);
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

    /// <summary>读生成器产出的代理工厂表。</summary>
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
        string cache = Path.Combine(root, ".cache");
        if (Directory.Exists(cache)) Directory.Delete(cache, recursive: true);
    }

    private static void Write(string packageDir, string relativePath, string text)
    {
        string full = Path.Combine(packageDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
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

    private const string ContractSource = """
        namespace QqBot;

        public interface IQqBot
        {
            string Send(string channel, string text);

            string Ping();
        }
        """;

    private const string ServiceSource = """
        using ZincXManager.PluginApi;

        namespace QqBot;

        [ZxmService("qbotsvc", Api = 2)]
        public sealed class QqBotService : IQqBot
        {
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

    private const string ProxySource = """
        using ZincXManager.PluginApi;

        namespace Welcome;

        [ZxmProxy("qbotsvc")]
        public sealed class WelcomePlugin : IZxmPlugin
        {
            public IPluginService? Enter(IPluginContext ctx)
            {
                IQqBot bot = ctx.Service<IQqBot>("qbotsvc");
                ctx.Log("proxy:" + bot.Send("g", "hi"));
                return null;
            }

            public void Exit()
            {
            }
        }
        """;

    private const string NoProxySource = """
        using ZincXManager.PluginApi;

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

    private const string UnsupportedSource = """
        using ZincXManager.PluginApi;

        namespace Bad;

        public interface IThing
        {
            object Get(string key);
        }

        [ZxmService("badsvc", Api = 1)]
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

    private const string ServiceManifestJson = """
        {
          "name": "QQ Bot 服务",
          "id": "qbotsvc",
          "description": "把 QQ 机器人能力暴露给别的插件",
          "zxm": ">=0.5.0",
          "loader": [1],
          "provides": { "api": 2 },
          "files": [
            { "path": "src/contract.cs", "desc": "契约接口" },
            { "path": "src/svc.cs", "desc": "服务与入口" }
          ]
        }
        """;

    private const string ProxyManifestJson = """
        {
          "name": "欢迎语",
          "id": "welcomer",
          "description": "通过代理调用 QQ 机器人",
          "zxm": ">=0.5.0",
          "loader": [1],
          "requires": [ { "id": "qbotsvc", "api": ">=2.0.0" } ],
          "files": [ { "path": "src/welcome.cs", "desc": "入口" } ]
        }
        """;

    private const string NoProxyManifestJson = """
        {
          "name": "没写代理",
          "id": "noproxy",
          "description": "缺 [ZxmProxy] 的负例",
          "zxm": ">=0.5.0",
          "loader": [1],
          "requires": [ { "id": "qbotsvc", "api": ">=2.0.0" } ],
          "files": [ { "path": "src/plain.cs", "desc": "入口" } ]
        }
        """;

    private const string BadManifestJson = """
        {
          "name": "不支持的服务",
          "id": "badsvc",
          "description": "返回 object 的服务",
          "zxm": ">=0.5.0",
          "loader": [1],
          "provides": { "api": 1 },
          "files": [ { "path": "src/bad.cs", "desc": "服务与入口" } ]
        }
        """;
}
