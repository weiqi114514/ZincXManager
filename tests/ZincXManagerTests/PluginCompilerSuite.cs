using System; // StringComparison、IDisposable、InvalidOperationException
using System.Collections.Generic; // List、IReadOnlyList
using System.IO; // Directory、File、Path、TextWriter、StringWriter
using System.IO.Compression; // ZipArchive、ZipArchiveMode（只有测试造包，生产侧不许直接读 zip）
using System.Reflection; // Assembly
using System.Runtime.CompilerServices; // MethodImplAttribute、MethodImplOptions
using System.Text; // UTF8Encoding
using System.Threading; // CancellationToken
using System.Threading.Tasks; // Task
using ZincXManager.PluginApi; // IZxmPlugin
using ZincXManagerServer.Plugins; // PluginCompiler、PluginCompileResult、PluginSource、PluginManifest、PluginLoadContext、PluginHost
using ZincXManagerShared.Logging; // Logger、LogLevel

namespace ZincXManagerTests;

/// <summary>
/// 插件编译套件（§5 T7）：限额、引用集、诊断文案、缓存命中。
/// <para>包都是现场造的临时 zip，编译产物只在内存里过一遍，不落进仓库。</para>
/// </summary>
public static class PluginCompilerSuite
{
    /// <summary>跑 T7 的验收断言。</summary>
    /// <param name="results">汇总结果列表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "35 插件编译：限额 + 引用集 + 诊断 + 缓存（T7）" };
        results.Add(r);

        string root = Path.Combine(Path.GetTempPath(), "zxm-plugin-compiler", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        Guard(r, "框架引用集", () => RunFrameworkCase(r, root));
        byte[]? helloAssembly = null;
        Guard(r, "hello 编译与加载", () => RunHelloCase(r, root, out helloAssembly));
        Guard(r, "禁止引用 System.Console", () => RunConsoleBannedCase(r, root));
        Guard(r, "同类型重复常量", () => RunDuplicateConstCase(r, root));
        Guard(r, "超行数限制", () => RunTooManyLinesCase(r, root));
        Guard(r, "缓存命中", () => RunCacheCase(r, root));
        Guard(r, "编译超时", () => RunTimeoutCase(r, root));
        Guard(r, "引用集复用", () => RunReferenceReuseCase(r));
        Guard(r, "契约程序集回退", () => RunContractFallbackCase(r, root));
        Guard(r, "一层包装目录包", () => RunWrapperDirectoryCase(r, root));
        Guard(r, "清单路径自校验", () => RunManifestPathGuardCase(r, root));
        Guard(r, "入口发现 T8", () => RunEntryCases(r, root));

        return Task.CompletedTask;
    }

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

    /// <summary>框架引用集只从运行时目录取，缺项必须报名字。</summary>
    private static void RunFrameworkCase(SuiteResult r, string root)
    {
        _ = new PluginCompiler(root); // 触发静态引用集初始化
        IReadOnlyList<string> missing = PluginCompiler.MissingFrameworkAssemblies;
        string names = missing.Count == 0 ? "无" : string.Join(",", missing);
        r.Add("引用集解析完成（缺项按 Warn 跳过）", true, $"缺 {missing.Count} 项：{names}");
    }

    /// <summary>九行 hello：编译成功 → 载入 → Enter 打出 hello world。</summary>
    private static void RunHelloCase(SuiteResult r, string root, out byte[]? assembly)
    {
        assembly = null;
        const string helloId = "hello";
        string zip = CreateZip(root, helloId, "Hello.cs", HelloSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string openCode, out string openDetail);
        if (source is null)
        {
            r.Add("hello 包可打开", false, $"{openCode} {openDetail}");
            return;
        }

        r.Add("hello 包可打开", true, $"{source.Entries.Count} 个条目");

        PluginManifest manifest = BuildManifest(helloId, "Hello.cs");
        var compiler = new PluginCompiler(root);
        PluginCompileResult result = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("hello 编译成功", result.Success, result.Success ? $"{result.AssemblyBytes!.Length} 字节" : $"{result.ErrorCode} {result.Detail}");
        if (!result.Success) return;

        assembly = result.AssemblyBytes;
        // 规范 §5 T7 写「hello（9 行源码）」，示例清单又写「hello 22 行」，两处矛盾；这里按最小插件理解
        r.Note("hello 行数口径：规范 9 行与示例 22 行矛盾，按「约 9 行的最小插件」验收");
        r.Add("hello 源码九行", HelloSource.TrimEnd('\n').Split('\n').Length == 9,
            $"{HelloSource.TrimEnd('\n').Split('\n').Length} 行");

        // 装载在独立帧里，用例帧只拿宿主与字符串；停在另一帧里做（帧规则见 GeneratorSuite 类头）
        (PluginHost host, string output) = StartHelloOnce(result.AssemblyBytes!, manifest);
        r.Add("载入后控制台出现 [plugin:hello] hello world",
            output.Contains("[plugin:hello] hello world", StringComparison.Ordinal), Tail(output));
        ExitHostQuiet(host);
    }

    /// <summary>装载 hello 并进入：装载、发现、实例化都在本帧，调用方只拿宿主与输出。</summary>
    /// <param name="image">编译产出的程序集字节。</param>
    /// <param name="manifest">清单。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (PluginHost Host, string Output) StartHelloOnce(byte[] image, PluginManifest manifest)
    {
        PluginLoadContext context = new("hello");
        Assembly assembly = context.LoadFromBytes(image);
        IZxmPlugin instance = CreateInstance(assembly);
        var host = new PluginHost(manifest, context, instance, new NoDependencies());
        string output = CaptureConsole(() => host.TryEnter(out _, out _));
        return (host, output);
    }

    /// <summary>在另一帧里调 Exit：本帧不许持有程序集或插件实例。</summary>
    /// <param name="host">要停止的宿主。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ExitHostQuiet(PluginHost host) => host.Exit();

    /// <summary>白名单外程序集必须诊断成 E130，且文案带转发到的程序集名与文件:行。</summary>
    private static void RunConsoleBannedCase(SuiteResult r, string root)
    {
        const string id = "consoleuser";
        string zip = CreateZip(root, id, "F0.cs", ConsoleSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("console 包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "F0.cs");
        var compiler = new PluginCompiler(root);
        PluginCompileResult result = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("引用 System.Console 编译失败", !result.Success, result.ErrorCode ?? "却成功了");
        r.Add("错误码是 E130", result.ErrorCode == PluginErrors.CompileError, result.ErrorCode ?? "null");
        string text = result.Detail ?? string.Empty;
        r.Add("文案含 System.Console, Version=10.0.0.0", text.Contains("System.Console, Version=10.0.0.0", StringComparison.Ordinal), Tail(text));
        r.Add("文案含包内相对路径与行号 F0.cs(3,",
            text.Contains(id + ".zip!F0.cs(3,", StringComparison.OrdinalIgnoreCase) && text.Contains("CS1069", StringComparison.Ordinal),
            Tail(text));
        r.Add("文案不含绝对路径", !text.Contains(root, StringComparison.OrdinalIgnoreCase), Tail(text));
    }

    /// <summary>两个文件往同一个 partial class 各写一个 const，必须报 E130。</summary>
    private static void RunDuplicateConstCase(SuiteResult r, string root)
    {
        const string id = "dupconst";
        string zip = CreateZip2(root, id, ("F0.cs", ConstSource0), ("F1.cs", ConstSource1));
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("dupconst 包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "F0.cs", "F1.cs");
        var compiler = new PluginCompiler(root);
        PluginCompileResult result = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("同类型重复常量编译失败", !result.Success, result.ErrorCode ?? "却成功了");
        r.Add("错误码是 E130", result.ErrorCode == PluginErrors.CompileError, result.ErrorCode ?? "null");
        r.Add("文案点名冲突成员 TONE",
            (result.Detail ?? string.Empty).Contains("TONE", StringComparison.Ordinal), Tail(result.Detail ?? string.Empty));
    }

    /// <summary>超过两万行必须 E131，且不许进编译器。</summary>
    private static void RunTooManyLinesCase(SuiteResult r, string root)
    {
        const string id = "toolong";
        var builder = new StringBuilder(20001 * 8);
        for (int i = 0; i < 20001; i++)
        {
            builder.Append('\n');
        }

        string zip = CreateZip(root, id, "F0.cs", builder.ToString());
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("toolong 包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "F0.cs");
        var compiler = new PluginCompiler(root);
        PluginCompileResult result = null!;
        string output = CaptureConsole(() =>
            result = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None));

        r.Add("两万零一行触发限额", result.ErrorCode == PluginErrors.CompileTooManyLines, result.ErrorCode ?? "null");
        r.Add("限额失败不带程序集", result.AssemblyBytes is null, result.AssemblyBytes?.Length.ToString() ?? "null");
        r.Add("限额失败留了日志行 E131", output.Contains("编译失败 " + PluginErrors.CompileTooManyLines, StringComparison.Ordinal), Tail(output));
    }

    /// <summary>同一份源码第二次编译必须走缓存且十毫秒内出结果。</summary>
    private static void RunCacheCase(SuiteResult r, string root)
    {
        const string id = "cacheme";
        string zip = CreateZip(root, id, "Hello.cs", CacheSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("cache 包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "Hello.cs");
        var compiler = new PluginCompiler(root);
        PluginCompileResult first = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
        r.Add("首次编译成功", first.Success, first.Success ? $"{first.ElapsedMilliseconds} ms" : $"{first.ErrorCode} {first.Detail}");
        if (!first.Success) return;

        PluginCompileResult second = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
        r.Add("第二次命中缓存", second.CacheHit, $"CacheHit={second.CacheHit}");
        r.Add("缓存命中十毫秒内完成", second.ElapsedMilliseconds <= 10, $"{second.ElapsedMilliseconds} ms");
        r.Add("两次产物字节一致", first.AssemblyBytes is not null && second.AssemblyBytes is not null &&
            first.AssemblyBytes.AsSpan().SequenceEqual(second.AssemblyBytes), $"{second.SourceHash[..8]}");
        r.Add("缓存文件落在 .cache 目录",
            File.Exists(Path.Combine(root, ".cache", id + "-" + second.SourceHash[..8] + ".dll")), Path.Combine(root, ".cache"));
    }

    /// <summary>注入 1 毫秒超时：必须返回 E132，而不是挂死或抛到调用方。</summary>
    private static void RunTimeoutCase(SuiteResult r, string root)
    {
        const string id = "slowone";
        var builder = new StringBuilder(6000 * 40);
        builder.Append("namespace Slow;\npublic static class Big\n{\n");
        for (int i = 0; i < 6000; i++)
        {
            builder.Append("    public static int V").Append(i).Append(" => ").Append(i).Append(";\n");
        }

        builder.Append("}\n");

        string zip = CreateZip(root, id, "F0.cs", builder.ToString());
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("slow 包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "F0.cs");
        var compiler = new PluginCompiler(root) { CompileTimeout = TimeSpan.FromMilliseconds(1) };
        PluginCompileResult result = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("超时返回 E132", result.ErrorCode == PluginErrors.CompileTimeout, result.ErrorCode ?? "null");
        r.Add("超时文案写明秒数", (result.Detail ?? string.Empty).Contains("秒", StringComparison.Ordinal), Tail(result.Detail ?? string.Empty));
        r.Add("超时立刻收住不挂死", result.ElapsedMilliseconds < 5000, $"{result.ElapsedMilliseconds} ms");
        r.Add("超时不产出程序集", result.AssemblyBytes is null, result.AssemblyBytes?.Length.ToString() ?? "null");
    }

    /// <summary>引用集跨编译复用同一批 MetadataReference（static Lazy 只建一次）。</summary>
    private static void RunReferenceReuseCase(SuiteResult r)
    {
        int before = PluginCompiler.FrameworkSetBuilds;
        IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference> first = PluginCompiler.FrameworkReferenceItems;
        IReadOnlyList<Microsoft.CodeAnalysis.MetadataReference> second = PluginCompiler.FrameworkReferenceItems;

        r.Add("两次取引用集是同一个列表实例", ReferenceEquals(first, second), $"{first.Count} 项");
        r.Add("首个引用是同一个 MetadataReference 实例",
            first.Count > 0 && ReferenceEquals(first[0], second[0]), first.Count > 0 ? first[0].Display ?? "（无路径）" : "空");
        r.Add("取引用集不再触发重建", PluginCompiler.FrameworkSetBuilds == before,
            $"构建次数 before={before} after={PluginCompiler.FrameworkSetBuilds}");
    }

    /// <summary>plugins 根不可写时回退宿主目录且不抛——只读部署是常态。</summary>
    private static void RunContractFallbackCase(SuiteResult r, string root)
    {
        const string id = "fallback";
        string zip = CreateZip(root, id, "Hello.cs", HelloSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("回退用例的包可打开", false, $"{code} {detail}");
            return;
        }

        // 拿文件当 plugins 根：下面建 .tools 必抛 IOException，用来验证回退而不是抛
        string blocker = Path.Combine(root, "blocker.txt");
        File.WriteAllText(blocker, "not a directory");
        string brokenRoot = Path.Combine(blocker, "plugins");

        PluginManifest manifest = BuildManifest(id, "Hello.cs");
        PluginCompileResult? result = null;
        string output = CaptureConsole(() => result = new PluginCompiler(brokenRoot).Compile(
            manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None));

        r.Add("plugins 根不可写时 Compile 不抛异常", result is not null, Tail(output));
        if (result is null) return;

        r.Add("回退宿主目录后编译成功", result.Success,
            result.Success ? $"{result.AssemblyBytes!.Length} 字节" : $"{result.ErrorCode} {result.Detail}");
        r.Add("日志说明 plugins/.tools 不可写并改用宿主目录",
            output.Contains("plugins/.tools 不可写，改用宿主目录", StringComparison.Ordinal), Tail(output));
        r.Add("没走 E130 兜底", result.ErrorCode != PluginErrors.CompileError, result.ErrorCode ?? "无错误码");
    }

    /// <summary>清单路径传错必须当场拦下回 E101，不能带着错基准继续解析源码。</summary>
    private static void RunManifestPathGuardCase(SuiteResult r, string root)
    {
        const string id = "badmanifest";
        string zip = CreateZip(root, id, "Hello.cs", HelloSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("清单路径用例的包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "Hello.cs");
        PluginCompileResult result = new PluginCompiler(root).Compile(
            manifest, source, "nope/plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("清单路径不一致回 E101", result.ErrorCode == PluginErrors.PackageBroken, result.ErrorCode ?? "却成功了");
        r.Add("文案写清不一致的路径",
            (result.Detail ?? string.Empty).Contains("清单路径与包内容不一致：nope/plugin.json", StringComparison.Ordinal),
            result.Detail ?? "（无文案）");
        r.Add("清单路径不一致不产出程序集", result.AssemblyBytes is null, result.AssemblyBytes is null ? "无" : "有");
    }

    /// <summary>一层包装目录包：plugin.json 在 wrapper/ 下，源码在 wrapper/src/。</summary>
    private static void RunWrapperDirectoryCase(SuiteResult r, string root)
    {
        string package = Path.Combine(root, "wrapperpkg");
        string wrapper = Path.Combine(package, "wrapper");
        Directory.CreateDirectory(Path.Combine(wrapper, "src"));
        File.WriteAllText(Path.Combine(wrapper, "plugin.json"), WrapperManifestJson, Encoding.UTF8);
        File.WriteAllText(Path.Combine(wrapper, "src", "x.cs"), WrapperSource, Encoding.UTF8);

        PluginSource? source = PluginSource.OpenDirectory(package, out string openCode, out string openDetail);
        if (source is null)
        {
            r.Add("一层包装目录包能打开", false, $"{openCode} {openDetail}");
            return;
        }

        bool found = source.TryFindManifest(out string manifestPath, out string findDetail);
        r.Add("一层包装目录包能找到清单", found && manifestPath == "wrapper/plugin.json", $"{manifestPath} {findDetail}");
        if (!found) return;

        PluginManifest? manifest = PluginManifest.TryParse(WrapperManifestJson, out string code, out string parseDetail);
        if (manifest is null)
        {
            r.Add("一层包装清单可解析", false, $"{code} {parseDetail}");
            return;
        }

        manifest.PackagePath = package; // 与 PluginGate 的赋值一致：包路径而非清单目录

        var compiler = new PluginCompiler(root);
        PluginCompileResult first = compiler.Compile(manifest, source, manifestPath, Array.Empty<string>(), CancellationToken.None);
        r.Add("一层包装目录包编译成功", first.Success, $"{first.ErrorCode} {first.Detail}");
        r.Add("首跑不是缓存命中", !first.CacheHit, $"CacheHit={first.CacheHit}");
        r.Add("源码指纹非空", first.SourceHash.Length > 0, first.SourceHash);
    }

    /// <summary>T8 六例：E141 / E142 / E143（构造与程序形态）/ 未 sealed warn / E144。</summary>
    private static void RunEntryCases(SuiteResult r, string root)
    {
        // 1. 一个实现都没有
        (PluginCompileResult c1, PluginEntryResult? e1, string output1) = CompileAndDiscover(root, "noentry", 1, "E0.cs", NotAPluginSource);
        r.Add("E141 没有任何 IZxmPlugin 实现",
            c1.Success && e1 is { Success: false, ErrorCode: PluginErrors.EntryMissing }, Describe(c1, e1));
        r.Add("入口失败留了日志行 E141",
            output1.Contains("编译失败 " + PluginErrors.EntryMissing, StringComparison.Ordinal), Tail(output1));

        // 2. 两个入口
        (PluginCompileResult c2, PluginEntryResult? e2, string output2) = CompileAndDiscover(root, "twice", 1, "E0.cs", MultipleEntrySource);
        string detail2 = e2?.Detail ?? c2.Detail ?? string.Empty;
        r.Add("E142 入口不唯一", c2.Success && e2 is { Success: false, ErrorCode: PluginErrors.EntryMultiple }, Describe(c2, e2));
        r.Add("E142 文案列出两个类名",
            detail2.Contains("EntryOne", StringComparison.Ordinal) && detail2.Contains("EntryTwo", StringComparison.Ordinal), Tail(detail2));
        r.Add("入口失败留了日志行 E142",
            output2.Contains("编译失败 " + PluginErrors.EntryMultiple, StringComparison.Ordinal), Tail(output2));

        // 3. 有入口但拿不到公开无参构造
        (PluginCompileResult c3, PluginEntryResult? e3, string output3) = CompileAndDiscover(root, "noctor", 1, "E0.cs", NoCtorSource);
        r.Add("E143 无公开无参构造",
            c3.Success && e3 is { Success: false, ErrorCode: PluginErrors.EntryNotConstructible }, Describe(c3, e3));
        r.Add("入口失败留了日志行 E143",
            output3.Contains("编译失败 " + PluginErrors.EntryNotConstructible, StringComparison.Ordinal), Tail(output3));

        // 4. 写成了可执行程序（Main）——必须中文文案，不许透出 CS8805
        (PluginCompileResult c4, PluginEntryResult? e4, string output4) = CompileAndDiscover(root, "withMain", 1, "E0.cs", MainShapeSource);
        string detail4 = c4.Detail ?? string.Empty;
        r.Add("E143 有 Main 判为不可实例化", c4.ErrorCode == PluginErrors.EntryNotConstructible, Describe(c4, e4));
        r.Add("E143 文案是中文且写明 Main",
            detail4.Contains("Main", StringComparison.Ordinal) && detail4.Contains("插件源码不允许", StringComparison.Ordinal), Tail(detail4));
        r.Add("E143 文案不透出 CS8805", !detail4.Contains("CS8805", StringComparison.Ordinal), Tail(detail4));
        r.Add("程序形态失败留了日志行 E143",
            output4.Contains("编译失败 " + PluginErrors.EntryNotConstructible, StringComparison.Ordinal), Tail(output4));

        // 5. 未 sealed 且没有 [ZxmPlugin]：只 warn，不影响加载
        (PluginCompileResult c5, PluginEntryResult? e5, string output5) =
            CompileAndDiscover(root, "unsealed", 1, "E0.cs", UnsealedSource);
        r.Add("未 sealed 且无标记仍找到入口", c5.Success && e5 is { Success: true }, Describe(c5, e5));
        r.Add("未 sealed 标记为 warn", e5?.WarnUnsealed == true, $"WarnUnsealed={e5?.WarnUnsealed}");
        r.Add("未 sealed 打了 warn 日志", output5.Contains("未 sealed", StringComparison.Ordinal), Tail(output5));

        // 6. [ZxmService] 写着 api 1，清单 provides.api 是 0
        (PluginCompileResult c6, PluginEntryResult? e6, string output6) = CompileAndDiscover(root, "svcdrift", 0, "E0.cs", ServiceDriftSource);
        r.Add("E144 服务声明与清单 api 漂移",
            c6.Success && e6 is { Success: false, ErrorCode: PluginErrors.ApiDrift }, Describe(c6, e6));
        r.Add("入口失败留了日志行 E144",
            output6.Contains("编译失败 " + PluginErrors.ApiDrift, StringComparison.Ordinal), Tail(output6));
    }

    /// <summary>编译一个源码包并做入口发现；编译失败时入口结论为 null。</summary>
    private static (PluginCompileResult Compile, PluginEntryResult? Entry, string Output) CompileAndDiscover(
        string root, string id, int providesApi, string fileName, string text)
    {
        string zip = CreateZip(root, id, fileName, text);
        PluginSource? source = PluginSource.OpenZip(zip, out string openCode, out string openDetail);
        if (source is null) throw new InvalidOperationException($"{openCode} {openDetail}");

        PluginManifest manifest = BuildManifestWithApi(id, providesApi, fileName);
        var compiler = new PluginCompiler(root);
        PluginCompileResult compiled = null!;
        string compileOutput = CaptureConsole(() =>
            compiled = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None));
        if (!compiled.Success || compiled.AssemblyBytes is null)
        {
            return (compiled, null, compileOutput);
        }

        byte[] bytes = compiled.AssemblyBytes;
        PluginEntryResult? entry = null;
        string discoverOutput = CaptureConsole(() => entry = DiscoverInTempContext(id, bytes, providesApi));
        return (compiled, entry, compileOutput + discoverOutput);
    }

    /// <summary>独立帧里载入并发现入口：Assembly 局部引用留给这一帧，不污染用例栈。</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static PluginEntryResult DiscoverInTempContext(string id, byte[] bytes, int providesApi)
    {
        var loadContext = new PluginLoadContext(id);
        System.Reflection.Assembly assembly = loadContext.LoadFromBytes(bytes);
        return PluginEntryDiscovery.Discover(assembly, providesApi, id);
    }

    private static string Describe(PluginCompileResult compile, PluginEntryResult? entry)
    {
        if (entry is not null)
        {
            return entry.Success ? $"入口 {entry.EntryType?.FullName}" : $"{entry.ErrorCode} {entry.Detail}";
        }

        return $"{compile.ErrorCode} {compile.Detail}";
    }

    private static PluginManifest BuildManifest(string id, params string[] files) =>
        BuildManifestWithApi(id, 1, files);

    private static PluginManifest BuildManifestWithApi(string id, int providesApi, params string[] files)
    {
        var builder = new StringBuilder();
        builder.Append("{\"name\":\"").Append(id).Append("\",\"id\":\"").Append(id)
            .Append("\",\"description\":\"编译测试\",\"zxm\":\">=0.5.0\",\"loader\":[1],")
            .Append("\"provides\":{\"api\":").Append(providesApi).Append(",\"decl\":[]},\"requires\":[],\"files\":[");
        for (int i = 0; i < files.Length; i++)
        {
            if (i > 0) builder.Append(',');
            builder.Append("{\"path\":\"").Append(files[i]).Append("\"}");
        }

        builder.Append("]}");

        PluginManifest? manifest = PluginManifest.TryParse(builder.ToString(), out string code, out string detail);
        if (manifest is null) throw new InvalidOperationException($"测试清单不合法：{code} {detail}");
        manifest.PackagePath = "plugin.json";
        return manifest;
    }

    private static string CreateZip(string root, string id, string fileName, string text) =>
        CreateZip2(root, id, (fileName, text));

    private static string CreateZip2(string root, string id, params (string Path, string Text)[] files)
    {
        string zipPath = Path.Combine(root, id + ".zip");
        using var stream = File.Create(zipPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "plugin.json", "{\"name\":\"" + id + "\"}");
        foreach ((string path, string text) in files)
        {
            WriteEntry(archive, path, text);
        }

        return zipPath;
    }

    private static void WriteEntry(ZipArchive archive, string path, string text)
    {
        ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static IZxmPlugin CreateInstance(System.Reflection.Assembly assembly)
    {
        foreach (Type type in assembly.GetTypes())
        {
            if (type.IsAbstract || !typeof(IZxmPlugin).IsAssignableFrom(type)) continue;
            if (Activator.CreateInstance(type) is IZxmPlugin instance) return instance;
        }

        throw new InvalidOperationException("编译产物里没有可实例化的 IZxmPlugin");
    }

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

    private static string Tail(string text)
    {
        string trimmed = text.Trim();
        return trimmed.Length <= 400 ? trimmed : "…" + trimmed[^400..];
    }

    /// <summary>九行最小插件：file-scoped namespace + 紧凑成员，无注释、无多余空行。</summary>
    private const string HelloSource = """
    using ZincXManager.PluginApi;

    namespace Hello;

    public sealed class HelloPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) { ctx.Log("hello world"); return null; }
        public void Exit() { }
    }

    """;

    /// <summary>第三行访问 System.Console：白名单外，必须诊断出来。</summary>
    private const string ConsoleSource = """
    public static class Bad
    {
        public static void Run() { System.Console.WriteLine("x"); }
    }
    """;

    private const string ConstSource0 = """
    public partial class C
    {
        public const int TONE = 1;
    }
    """;

    private const string ConstSource1 = """
    public partial class C
    {
        public const int TONE = 2;
    }
    """;

    /// <summary>缓存用例用的最小源码，与 hello 不同以保证独立哈希。</summary>
    private const string CacheSource = """
    public static class CacheOnly
    {
        public static int Value() => 7;
    }
    """;

    /// <summary>目录包清单：清单在 wrapper/ 下，源码声明为 src/x.cs（相对清单目录）。</summary>
    private const string WrapperManifestJson = """
    {"name":"wrapperdir","id":"wrapperdir","description":"一层包装目录包","zxm":">=0.5.0","loader":[1],"provides":{"api":1,"decl":[]},"requires":[],"files":[{"path":"src/x.cs"}]}
    """;

    /// <summary>目录包源码。</summary>
    private const string WrapperSource = """
    using ZincXManager.PluginApi;

    public sealed class WrapperPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;

        public void Exit() { }
    }
    """;

    /// <summary>T8 用例源码：一个 IZxmPlugin 实现都没有。</summary>
    private const string NotAPluginSource = """
    public static class Helper
    {
        public static int Value() => 1;
    }
    """;

    /// <summary>T8 用例源码：两个入口。</summary>
    private const string MultipleEntrySource = """
    using ZincXManager.PluginApi;

    public sealed class EntryOne : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }

    public sealed class EntryTwo : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>T8 用例源码：只有带参构造。</summary>
    private const string NoCtorSource = """
    using ZincXManager.PluginApi;

    public sealed class HelloPlugin : IZxmPlugin
    {
        public HelloPlugin(int seed) { _ = seed; }
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>T8 用例源码：带 Main，说明写成了可执行程序。</summary>
    private const string MainShapeSource = """
    using ZincXManager.PluginApi;

    public static class Program
    {
        public static void Main() { }
    }

    public sealed class HelloPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>T8 用例源码：未 sealed 且没有 [ZxmPlugin]。</summary>
    private const string UnsealedSource = """
    using ZincXManager.PluginApi;

    public class HelloPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>T8 用例源码：[ZxmService] 标了 api 1，清单写 0。</summary>
    private const string ServiceDriftSource = """
    using ZincXManager.PluginApi;

    public interface IDrift
    {
        string Echo(string text);
    }

    [ZxmService("svcdrift", Api = 1)]
    public sealed class DriftService : IDrift
    {
        public string Echo(string text) => text;
    }

    public sealed class HelloPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>没有前置的查询口。</summary>
    private sealed class NoDependencies : IPluginDependencySource
    {
        public IPluginService? FindService(string pluginId) => null;

        public PluginState? FindState(string pluginId) => null;
    }
}
