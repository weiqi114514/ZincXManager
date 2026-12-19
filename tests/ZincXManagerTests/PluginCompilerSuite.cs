using System; // StringComparison、InvalidOperationException、Action
using System.Collections.Generic; // List、IReadOnlyList
using System.IO; // Directory、File、Path、TextWriter、StringWriter
using System.IO.Compression; // ZipArchive、ZipArchiveMode（只有测试造包，生产侧不许直接读 zip）
using System.Reflection; // Assembly
using System.Runtime.CompilerServices; // MethodImplAttribute、MethodImplOptions
using System.Runtime.Loader; // AssemblyLoadContext：宿主版本探针要把副本载进独立可回收上下文
using System.Text; // UTF8Encoding、StringBuilder、Encoding
using System.Threading; // CancellationToken
using System.Threading.Tasks; // Task
using ZincXManager.PluginApi; // IZxmPlugin
using ZincXManagerServer.Plugins; // PluginCompiler、PluginCompileResult、PluginSource、PluginManifest、PluginLoadContext、PluginHost、PluginEntryDiscovery
using ZincXManagerShared.Logging; // Logger、LogLevel

namespace ZincXManagerTests;

/// <summary>
/// 插件编译套件（F 版十步管线）：清单自校验、通道、缓存、注入面收敛、框架引用集、入口发现。
/// <para>包都是现场造的临时 zip 或临时目录，编译产物只在内存里过一遍，不落进仓库。</para>
/// <para>F 版删掉了限额、行数上限、禁用 API 扫描与编译超时，因此原来那几组用例改成证明「现在确实不管」。</para>
/// </summary>
public static partial class PluginCompilerSuite
{
    /// <summary>跑编译管线的验收断言。</summary>
    /// <param name="results">汇总结果列表。</param>
    public static Task RunAsync(List<SuiteResult> results)
    {
        var r = new SuiteResult { Name = "35 插件编译：十步管线 + 注入面 + 引用集 + 缓存（T7）" };
        results.Add(r);

        // 缓存与契约工具落在插件根上一级的 Temp（插件方面.md:3）：把本轮插件根放进独立父目录，避免跨轮共用父级 Temp 命中旧缓存
        string runDir = Path.Combine(Path.GetTempPath(), "zxm-plugin-compiler", Guid.NewGuid().ToString("N")[..8]);
        string root = Path.Combine(runDir, "Plugin");
        Directory.CreateDirectory(root);

        Guard(r, "框架引用集", () => RunFrameworkCase(r, root));
        Guard(r, "引用集复用", () => RunReferenceReuseCase(r));
        Guard(r, "hello 编译与加载", () => RunHelloCase(r, root));
        Guard(r, "全量 TPA 不再拦 System.Console", () => RunConsoleAllowedCase(r, root));
        Guard(r, "程序集写进 files 被拦", () => RunAssemblyInFilesCase(r, root));
        Guard(r, "同类型重复常量", () => RunDuplicateConstCase(r, root));
        Guard(r, "长源码无上限", () => RunLongSourceCase(r, root));
        Guard(r, "缓存命中", () => RunCacheCase(r, root));
        Guard(r, "契约程序集回退", () => RunContractFallbackCase(r, root));
        Guard(r, "清单路径自校验", () => RunManifestPathGuardCase(r, root));
        Guard(r, "清单声明的文件不在包内", () => RunMissingDeclaredFileCase(r, root));
        Guard(r, "清单必须在包的根目录", () => RunRootManifestCase(r, root));
        Guard(r, "注入面收敛 FilterForExport", () => RunFilterForExportCase(r));
        Guard(r, "消费者 using 校验", () => RunConsumerUsingCase(r, root));
        Guard(r, "失败日志文案 LogFailure", () => RunLogFailureCase(r));
        Guard(r, "生成器错误折成 E130", () => RunGeneratorErrorCase(r, root));
        Guard(r, "程序形态判为入口不可用", () => RunProgramShapeCase(r, root));
        Guard(r, "入口发现", () => RunEntryCases(r, root));
        Guard(r, "缓存键含宿主版本", () => RunHostVersionCacheKeyCase(r, root));
        Guard(r, ".cache 不可写只警告", () => RunCacheUnwritableCase(r, root));
        Guard(r, "失败记录环形缓冲", () => RunDiagnosticsRingCase(r));
        Guard(r, "失败记录四件套排版", () => RunDiagnosticsLayoutCase(r));
        Guard(r, "缓存原子写与并发替换", () => RunAtomicCacheCases(r, root));
        Guard(r, "清单/路径换行回显单行", () => RunCompilerNewlineEchoCases(r, root));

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

    /// <summary>框架引用集取运行时全量 TPA；取不到时点名原因。</summary>
    private static void RunFrameworkCase(SuiteResult r, string root)
    {
        _ = new PluginCompiler(root); // 构造不建引用集，Lazy 在首次编译时才落地
        IReadOnlyList<string> missing = PluginCompiler.MissingFrameworkAssemblies;
        int count = PluginCompiler.FrameworkReferenceItems.Count;
        string names = missing.Count == 0 ? "无" : string.Join(",", missing);

        r.Add("引用集条目非空", count > 0, $"{count} 项，缺 {missing.Count} 项：{names}");
        r.Add("TPA 缺失项里没有 TRUSTED_PLATFORM_ASSEMBLIES",
            !missing.Contains("TRUSTED_PLATFORM_ASSEMBLIES"), $"缺 {names}");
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

    /// <summary>hello：编译成功 → 载入 → Enter 打出 hello world。</summary>
    private static void RunHelloCase(SuiteResult r, string root)
    {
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
        r.Add("hello 源码指纹非空", result.SourceHash.Length > 0, result.SourceHash);
        if (!result.Success) return;

        // 装载在独立帧里，用例帧只拿宿主与字符串（帧规则见 GeneratorSuite 类头）
        (PluginHost host, string output) = StartHelloOnce(result.AssemblyBytes!, manifest);
        r.Add("载入后控制台出现 [hello] hello world",
            output.Contains("[hello] hello world", StringComparison.Ordinal), Tail(output));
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

    /// <summary>F 版给的是运行时全量 TPA，System.Console 不再是白名单外，必须编得过去。</summary>
    private static void RunConsoleAllowedCase(SuiteResult r, string root)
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

        r.Add("引用 System.Console 现在能编译", result.Success, $"{result.ErrorCode} {result.Detail}");
        r.Add("不再因为禁用 API 回 E130", result.ErrorCode != PluginErrors.CompileError, result.ErrorCode ?? "无错误码");
    }

    /// <summary>
    /// 把 .dll 写进 files[]：先判通道混用，再收集源码，确保 E144 可达。
    /// </summary>
    private static void RunAssemblyInFilesCase(SuiteResult r, string root)
    {
        const string id = "chmixed";
        string zip = CreateZip(root, id, "src/x.dll", "not a real assembly");
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("通道混用包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "src/x.dll");
        PluginCompileResult result = new PluginCompiler(root).Compile(
            manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("files 里写 .dll 被拦下", !result.Success, result.ErrorCode ?? "却成功了");
        r.Add("通道混用可达：错误码是 E144", result.ErrorCode == PluginErrors.ChannelMixed, result.ErrorCode ?? "null");
        r.Add("通道混用文案点名程序集路径",
            (result.Detail ?? string.Empty).Contains("清单把程序集 src/x.dll 当成源码声明，与包内 lib/ 通道混用", StringComparison.Ordinal),
            result.Detail ?? "（无文案）");
        r.Add("没有产出程序集字节", result.AssemblyBytes is null, result.AssemblyBytes?.Length.ToString() ?? "null");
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
        r.Add("诊断路径是合成名而不是本机绝对路径",
            (result.Detail ?? string.Empty).Contains(id + ".zip!", StringComparison.Ordinal) &&
            !(result.Detail ?? string.Empty).Contains(root, StringComparison.OrdinalIgnoreCase),
            Tail(result.Detail ?? string.Empty));
    }

    /// <summary>F 版没有源码行数上限：两万多行也应当编得过去。</summary>
    private static void RunLongSourceCase(SuiteResult r, string root)
    {
        const string id = "toolong";
        var builder = new StringBuilder(20001 * 12);
        for (int i = 0; i < 20000; i++)
        {
            builder.Append("// padding line ").Append(i).Append('\n');
        }

        builder.Append(HelloSource);
        string zip = CreateZip(root, id, "F0.cs", builder.ToString());
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("toolong 包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "F0.cs");
        PluginCompileResult result = new PluginCompiler(root).Compile(
            manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("两万多行不再触发限额", result.Success, result.Success ? $"{result.ElapsedMilliseconds} ms" : $"{result.ErrorCode} {result.Detail}");
        r.Add("长源码也能出程序集", result.AssemblyBytes is { Length: > 0 }, result.AssemblyBytes?.Length.ToString() ?? "null");
    }

    /// <summary>同一份源码第二次编译必须走缓存，产物与首次完全一致。</summary>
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

        r.Add("首跑不是缓存命中", !first.CacheHit, $"CacheHit={first.CacheHit}");

        PluginCompileResult second = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
        r.Add("第二次命中缓存", second.CacheHit, $"CacheHit={second.CacheHit}");
        r.Add("缓存命中不再重复编译（50 ms 内）", second.ElapsedMilliseconds <= 50, $"{second.ElapsedMilliseconds} ms");
        r.Add("两次产物字节一致", first.AssemblyBytes is not null && second.AssemblyBytes is not null &&
            first.AssemblyBytes.AsSpan().SequenceEqual(second.AssemblyBytes), $"{second.SourceHash[..8]}");
        string cacheDirectory = Path.GetFullPath(Path.Combine(root, "..", "Temp", ".cache"));
        r.Add("缓存文件落在 Temp\\.cache 目录",
            File.Exists(Path.Combine(cacheDirectory, id + "-" + second.SourceHash[..8] + ".dll")), cacheDirectory);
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

        // 拿文件当插件根的父级：下面建 Temp\.tools 必抛 IOException，用来验证回退而不是抛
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
        r.Add("日志说明 Temp/.tools 不可写并改用宿主目录",
            output.Contains("Temp/.tools 不可写，改用宿主目录", StringComparison.Ordinal), Tail(output));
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

    /// <summary>清单声明了包内读不到的路径：第 1 步收源码时就回 E101。</summary>
    private static void RunMissingDeclaredFileCase(SuiteResult r, string root)
    {
        const string id = "missfile";
        string zip = CreateZip2(root, id, ("notes.txt", "只是备注"));
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("缺文件用例的包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "notes.txt");
        PluginCompileResult result = new PluginCompiler(root).Compile(
            manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("声明了包内收不到的路径 → E101", result.ErrorCode == PluginErrors.PackageBroken, result.ErrorCode ?? "却成功了");
        r.Add("文案点名声明的路径",
            (result.Detail ?? string.Empty).Contains("清单里声明的 notes.txt 不在包内", StringComparison.Ordinal),
            result.Detail ?? "（无文案）");
        r.Add("失败时没有写缓存产物", result.AssemblyBytes is null, result.AssemblyBytes?.Length.ToString() ?? "null");
    }

    /// <summary>
    /// F 版清单只认包根：一层包装目录（wrapper/plugin.json）不再被找到；
    /// 清单在根上的目录包必须正常编译。
    /// </summary>
    private static void RunRootManifestCase(SuiteResult r, string root)
    {
        // 1. 包装目录包：清单在 wrapper/ 下 → 找不到
        string wrapped = Path.Combine(root, "wrapperpkg");
        string wrapper = Path.Combine(wrapped, "wrapper");
        Directory.CreateDirectory(Path.Combine(wrapper, "src"));
        File.WriteAllText(Path.Combine(wrapper, "plugin.json"), WrapperManifestJson, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(wrapper, "src", "x.cs"), WrapperSource, new UTF8Encoding(false));

        PluginSource? wrappedSource = PluginSource.OpenDirectory(wrapped, out string wrappedCode, out string wrappedDetail);
        if (wrappedSource is null)
        {
            r.Add("包装目录包能打开", false, $"{wrappedCode} {wrappedDetail}");
        }
        else
        {
            bool found = wrappedSource.TryFindManifest(out string manifestPath, out string findDetail);
            r.Add("包装目录包不再找到清单", !found, $"found={found} path={manifestPath} {findDetail}");
            r.Add("文案写明清单必须在根目录",
                findDetail.Contains("清单必须在包的根目录", StringComparison.Ordinal), findDetail);
        }

        // 2. 清单在根上的目录包 → 正常编译
        string flat = Path.Combine(root, "flatpkg");
        Directory.CreateDirectory(Path.Combine(flat, "src"));
        File.WriteAllText(Path.Combine(flat, "plugin.json"), FlatManifestJson, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(flat, "src", "x.cs"), WrapperSource, new UTF8Encoding(false));

        PluginSource? flatSource = PluginSource.OpenDirectory(flat, out string flatCode, out string flatDetail);
        if (flatSource is null)
        {
            r.Add("根清单目录包能打开", false, $"{flatCode} {flatDetail}");
            return;
        }

        bool flatFound = flatSource.TryFindManifest(out string flatPath, out string flatFindDetail);
        r.Add("根清单目录包能找到清单", flatFound && flatPath == "plugin.json", $"{flatPath} {flatFindDetail}");
        if (!flatFound) return;

        PluginManifest? manifest = PluginManifest.TryParse(FlatManifestJson, out string parseCode, out string parseDetail);
        if (manifest is null)
        {
            r.Add("根清单可解析", false, $"{parseCode} {parseDetail}");
            return;
        }

        manifest.PackagePath = flat;
        PluginCompileResult compiled = new PluginCompiler(root).Compile(
            manifest, flatSource, flatPath, Array.Empty<string>(), CancellationToken.None);
        r.Add("根清单目录包编译成功", compiled.Success, $"{compiled.ErrorCode} {compiled.Detail}");
        r.Add("目录包首跑不是缓存命中", !compiled.CacheHit, $"CacheHit={compiled.CacheHit}");
        r.Add("目录包也给出源码指纹", compiled.SourceHash.Length > 0, compiled.SourceHash);
    }

    /// <summary>注入面收敛：只留 [assembly: Export] 点名的命名空间成员，标记本身剥掉。</summary>
    private static void RunFilterForExportCase(SuiteResult r)
    {
        string? filtered = PluginCompiler.FilterForExport(TwoNamespaceDecl);
        r.Add("注入树只留导出命名空间",
            filtered is not null && filtered.Contains("IThing", StringComparison.Ordinal), Tail(filtered ?? "（null）"));
        r.Add("同包内的非导出命名空间被丢掉",
            filtered is null || !filtered.Contains("Secret", StringComparison.Ordinal), Tail(filtered ?? "（null）"));
        r.Add("标记本身被剥掉",
            filtered is null || !filtered.Contains("assembly: Export", StringComparison.Ordinal), Tail(filtered ?? "（null）"));

        string? noMarker = PluginCompiler.FilterForExport(TwoNamespaceDecl_NoMarker);
        r.Add("上游没剥标记时按原样注入",
            noMarker is not null && noMarker.Contains("Secret", StringComparison.Ordinal), Tail(noMarker ?? "（null）"));

        string? blank = PluginCompiler.FilterForExport("   ");
        r.Add("空白契约返回 null（整棵树跳过）", blank is null, blank ?? "（非 null）");

        string? noMatch = PluginCompiler.FilterForExport(MarkerWithoutNamespace);
        r.Add("标记点名的命名空间不存在时返回 null（整棵树跳过）", noMatch is null, noMatch ?? "（非 null）");
    }

    /// <summary>消费者 using 校验走真实编译链路：using 前置声明过但没导出的命名空间给 E160，using 导出面但 requires 没声明给 E161。</summary>
    private static void RunConsumerUsingCase(SuiteResult r, string root)
    {
        // 前置只导出 qqbot；qqbot.impl 在 decl 里声明过，但不在导出面里
        var provider = new DeclProvider("qqbot", new[] { QqbotDecl }, new[] { "qqbot" }, true)
        {
            Declared = new[] { "qqbot", "qqbot.impl" },
        };

        PluginCompileResult hidden = CompileWithProviders(root, "usehidden", "main.cs", UseHiddenNamespaceSource,
            Upstream("qqbot"), provider);
        // 生产文案是「没导出」（DeclContract.CheckConsumerUsings），断言对准它
        r.Add("消费者 using 前置没导出的命名空间 → E160",
            !hidden.Success && hidden.ErrorCode == PluginErrors.ContractShape
            && (hidden.Detail ?? string.Empty).Contains("qqbot.impl", StringComparison.Ordinal)
            && (hidden.Detail ?? string.Empty).Contains("没导出", StringComparison.Ordinal),
            Describe(hidden, null));

        PluginCompileResult undeclared = CompileWithProviders(root, "useundeclared", "main.cs", UseExportNamespaceSource,
            null, provider);
        r.Add("消费者 using 导出面但 requires 没声明 → E161",
            !undeclared.Success && undeclared.ErrorCode == PluginErrors.UsingUndeclared
            && (undeclared.Detail ?? string.Empty).Contains("requires 里没有 qqbot", StringComparison.Ordinal),
            Describe(undeclared, null));
    }

    /// <summary>走真实管线编译，并把前置契约同时当作注入面传进去（与真机 injection.DeclTexts 一致）。</summary>
    private static PluginCompileResult CompileWithProviders(
        string root, string id, string fileName, string text, string? requires, DeclProvider? provider)
    {
        string zip = CreateZip(root, id, fileName, text);
        PluginSource? source = PluginSource.OpenZip(zip, out string openCode, out string openDetail);
        if (source is null) throw new InvalidOperationException($"{openCode} {openDetail}");

        PluginManifest manifest = Manifest(id, requires, fileName);
        IReadOnlyList<string> injectedDecls = provider?.Texts ?? Array.Empty<string>(); // 真机上这份文本由 injection.DeclTexts 提供
        IReadOnlyList<DeclProvider>? providers = provider is null ? null : new[] { provider };
        var compiler = new PluginCompiler(root);
        PluginCompileResult compiled = null!;
        _ = CaptureConsole(() =>
            compiled = compiler.Compile(manifest, source, "plugin.json", injectedDecls, providers, CancellationToken.None));
        return compiled;
    }

    /// <summary>失败统一出口的日志文案：带 id 用 [plugin:id]，空 id 退化成 [plugin]。</summary>
    private static void RunLogFailureCase(SuiteResult r)
    {
        string withId = CaptureConsole(() => PluginCompiler.LogFailure("logme", PluginErrors.CompileError, "细节甲"));
        r.Add("带 id 的失败日志带前缀与错误码",
            withId.Contains("[plugin:logme] 编译失败 E130：细节甲", StringComparison.Ordinal), Tail(withId));

        string withoutId = CaptureConsole(() => PluginCompiler.LogFailure(string.Empty, PluginErrors.PackageBroken, "细节乙"));
        r.Add("空 id 的失败日志退化成 [plugin]",
            withoutId.Contains("[plugin] 编译失败 E101：细节乙", StringComparison.Ordinal), Tail(withoutId));
        r.Add("空 id 时不留下 [plugin:] 空前缀",
            !withoutId.Contains("[plugin:]", StringComparison.Ordinal), Tail(withoutId));
    }

    /// <summary>生成器诊断里的 Error 折成 E130，文案点名类名与原因。</summary>
    private static void RunGeneratorErrorCase(SuiteResult r, string root)
    {
        const string id = "genbad";
        string zip = CreateZip(root, id, "G0.cs", ServiceWithoutContractSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("生成器用例包可打开", false, $"{code} {detail}");
            return;
        }

        PluginManifest manifest = BuildManifest(id, "G0.cs");
        PluginCompileResult result = new PluginCompiler(root).Compile(
            manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("生成器报错 → 编译失败", !result.Success, result.ErrorCode ?? "却成功了");
        r.Add("生成器报错折成 E130", result.ErrorCode == PluginErrors.CompileError, result.ErrorCode ?? "null");
        r.Add("文案点名没有实现接口的服务类",
            (result.Detail ?? string.Empty).Contains("没有实现任何接口", StringComparison.Ordinal) &&
            (result.Detail ?? string.Empty).Contains("GenBad", StringComparison.Ordinal), Tail(result.Detail ?? string.Empty));
        r.Add("生成器报错不产出程序集", result.AssemblyBytes is null, result.AssemblyBytes?.Length.ToString() ?? "null");
    }

    /// <summary>程序形态：Main 与顶层语句都在编译期拦成 E143，文案必须是中文。</summary>
    private static void RunProgramShapeCase(SuiteResult r, string root)
    {
        (PluginCompileResult mainCompile, string mainOutput) = CompileOnly(root, "withmain", "E0.cs", MainShapeSource);
        string mainDetail = mainCompile.Detail ?? string.Empty;
        r.Add("有 Main 判为入口不可用", mainCompile.ErrorCode == PluginErrors.EntryNotConstructible, mainDetail);
        r.Add("Main 文案是中文且写明 Main",
            mainDetail.Contains("Main", StringComparison.Ordinal) &&
            mainDetail.Contains("插件源码不允许", StringComparison.Ordinal), Tail(mainDetail));
        r.Add("Main 文案不透出 CS8805", !mainDetail.Contains("CS8805", StringComparison.Ordinal), Tail(mainDetail));
        r.Add("程序形态失败留了日志行 E143",
            mainOutput.Contains("编译失败 " + PluginErrors.EntryNotConstructible, StringComparison.Ordinal), Tail(mainOutput));

        (PluginCompileResult topCompile, string topOutput) = CompileOnly(root, "toplevel", "E0.cs", TopLevelSource);
        string topDetail = topCompile.Detail ?? string.Empty;
        r.Add("顶层语句判为入口不可用", topCompile.ErrorCode == PluginErrors.EntryNotConstructible, topDetail);
        r.Add("顶层语句文案写明顶层语句",
            topDetail.Contains("顶层语句", StringComparison.Ordinal) &&
            topDetail.Contains("插件源码不允许", StringComparison.Ordinal), Tail(topDetail));
        r.Add("顶层语句失败留了日志行 E143",
            topOutput.Contains("编译失败 " + PluginErrors.EntryNotConstructible, StringComparison.Ordinal), Tail(topOutput));
    }

    /// <summary>入口发现：E141 / E142 / E143 / 未 sealed 只 warn。</summary>
    private static void RunEntryCases(SuiteResult r, string root)
    {
        // 1. 一个实现都没有
        (PluginCompileResult c1, PluginEntryResult? e1, string output1) = CompileAndDiscover(root, "noentry", "E0.cs", NotAPluginSource);
        r.Add("E141 没有任何 IZxmPlugin 实现",
            c1.Success && e1 is { Success: false, ErrorCode: PluginErrors.EntryMissing }, Describe(c1, e1));
        r.Add("文案写明找不到入口",
            (e1?.Detail ?? string.Empty).Contains("没有任何类实现 IZxmPlugin", StringComparison.Ordinal), e1?.Detail ?? "（无文案）");
        r.Add("发现入口的日志行是 Error 级",
            output1.Contains("找不到插件入口", StringComparison.Ordinal), Tail(output1));

        // 2. 两个入口
        (PluginCompileResult c2, PluginEntryResult? e2, string output2) = CompileAndDiscover(root, "twice", "E0.cs", MultipleEntrySource);
        string detail2 = e2?.Detail ?? c2.Detail ?? string.Empty;
        r.Add("E142 入口不唯一", c2.Success && e2 is { Success: false, ErrorCode: PluginErrors.EntryMultiple }, Describe(c2, e2));
        r.Add("E142 文案列出两个类名",
            detail2.Contains("EntryOne", StringComparison.Ordinal) && detail2.Contains("EntryTwo", StringComparison.Ordinal), Tail(detail2));
        r.Add("入口失败留了日志行 E142",
            output2.Contains("编译失败 " + PluginErrors.EntryMultiple, StringComparison.Ordinal), Tail(output2));

        // 3. 有入口但拿不到公开无参构造
        (PluginCompileResult c3, PluginEntryResult? e3, string output3) = CompileAndDiscover(root, "noctor", "E0.cs", NoCtorSource);
        r.Add("E143 无公开无参构造",
            c3.Success && e3 is { Success: false, ErrorCode: PluginErrors.EntryNotConstructible }, Describe(c3, e3));
        r.Add("E143 文案写明没有公开无参构造",
            (e3?.Detail ?? string.Empty).Contains("没有公开无参构造", StringComparison.Ordinal), e3?.Detail ?? "（无文案）");
        r.Add("入口失败留了日志行 E143",
            output3.Contains("编译失败 " + PluginErrors.EntryNotConstructible, StringComparison.Ordinal), Tail(output3));

        // 4. 未 sealed 且没有 [ZxmPlugin]：只 warn，不影响加载
        (PluginCompileResult c4, PluginEntryResult? e4, string output4) = CompileAndDiscover(root, "unsealed", "E0.cs", UnsealedSource);
        r.Add("未 sealed 且无标记仍找到入口", c4.Success && e4 is { Success: true }, Describe(c4, e4));
        r.Add("未 sealed 标记为 warn", e4?.WarnUnsealed == true, $"WarnUnsealed={e4?.WarnUnsealed}");
        r.Add("未 sealed 打了 warn 日志", output4.Contains("未 sealed", StringComparison.Ordinal), Tail(output4));
        r.Add("入口就绪写了日志", output4.Contains("入口就绪", StringComparison.Ordinal), Tail(output4));
    }

    /// <summary>编译一个源码包并做入口发现；编译失败时入口结论为 null。</summary>
    private static (PluginCompileResult Compile, PluginEntryResult? Entry, string Output) CompileAndDiscover(
        string root, string id, string fileName, string text)
    {
        (PluginCompileResult compiled, string compileOutput) = CompileOnly(root, id, fileName, text);
        if (!compiled.Success || compiled.AssemblyBytes is null)
        {
            return (compiled, null, compileOutput);
        }

        byte[] bytes = compiled.AssemblyBytes;
        PluginEntryResult? entry = null;
        string discoverOutput = CaptureConsole(() => entry = DiscoverInTempContext(id, bytes));
        return (compiled, entry, compileOutput + discoverOutput);
    }

    /// <summary>只编译不发现入口。</summary>
    private static (PluginCompileResult Compile, string Output) CompileOnly(string root, string id, string fileName, string text)
    {
        string zip = CreateZip(root, id, fileName, text);
        PluginSource? source = PluginSource.OpenZip(zip, out string openCode, out string openDetail);
        if (source is null) throw new InvalidOperationException($"{openCode} {openDetail}");

        PluginManifest manifest = BuildManifest(id, fileName);
        var compiler = new PluginCompiler(root);
        PluginCompileResult compiled = null!;
        string output = CaptureConsole(() =>
            compiled = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None));
        return (compiled, output);
    }

    /// <summary>独立帧里载入并发现入口：Assembly 局部引用留给这一帧，不污染用例栈。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginEntryResult DiscoverInTempContext(string id, byte[] bytes)
    {
        var loadContext = new PluginLoadContext(id);
        Assembly assembly = loadContext.LoadFromBytes(bytes);
        return PluginEntryDiscovery.Discover(assembly, id);
    }

    private static string Describe(PluginCompileResult compile, PluginEntryResult? entry)
    {
        if (entry is not null)
        {
            return entry.Success ? $"入口 {entry.EntryType?.FullName}" : $"{entry.ErrorCode} {entry.Detail}";
        }

        return $"{compile.ErrorCode} {compile.Detail}";
    }

    private static PluginManifest BuildManifest(string id, params string[] files) => Manifest(id, null, files);

    /// <summary>造一份清单，requires 由调用方给片段；null 表示 requires 为空表。</summary>
    private static PluginManifest Manifest(string id, string? requires, params string[] files)
    {
        var builder = new StringBuilder();
        builder.Append("{\"name\":\"").Append(id).Append("\",\"id\":\"").Append(id)
            .Append("\",\"version\":\"1.0.0\",\"description\":\"编译测试\",\"zxm\":\">=0.5.0\",\"loader\":[1],")
            .Append("\"requires\":[").Append(requires ?? string.Empty).Append("],\"files\":[");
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

    /// <summary>造一条 requires 片段。</summary>
    private static string Upstream(string id) => "{\"id\":\"" + id + "\",\"version\":\">=1.0.0\"}";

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

    private static IZxmPlugin CreateInstance(Assembly assembly)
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

    /// <summary>第四行访问 System.Console：F 版全量 TPA，必须编得过去。</summary>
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

    /// <summary>包装目录包清单：清单在 wrapper/ 下，F 版只认包根。</summary>
    private const string WrapperManifestJson = """
    {"name":"wrapperdir","id":"wrapperdir","version":"1.0.0","description":"一层包装目录包","zxm":">=0.5.0","loader":[1],"requires":[],"files":[{"path":"src/x.cs"}]}
    """;

    /// <summary>根清单目录包：清单就在包根上。</summary>
    private const string FlatManifestJson = """
    {"name":"flatdir","id":"flatdir","version":"1.0.0","description":"清单在根上的目录包","zxm":">=0.5.0","loader":[1],"requires":[],"files":[{"path":"src/x.cs"}]}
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

    /// <summary>注入面用例：两个命名空间，只有 Demo 被导出。</summary>
    private const string TwoNamespaceDecl = """
    [assembly: ZincXManager.PluginApi.Export("Demo")]

    namespace Demo
    {
        public interface IThing
        {
            string Get();
        }
    }

    namespace Other
    {
        public sealed class Secret
        {
            public int Value() => 1;
        }
    }
    """;

    /// <summary>注入面用例：同样两个命名空间，但没有导出标记。</summary>
    private const string TwoNamespaceDecl_NoMarker = """
    namespace Demo
    {
        public interface IThing
        {
            string Get();
        }
    }

    namespace Other
    {
        public sealed class Secret
        {
            public int Value() => 1;
        }
    }
    """;

    /// <summary>注入面用例：有标记，但成员不在标记点名的命名空间里。</summary>
    private const string MarkerWithoutNamespace = """
    [assembly: ZincXManager.PluginApi.Export("Demo")]

    namespace Other
    {
        public sealed class Secret
        {
            public int Value() => 1;
        }
    }
    """;

    /// <summary>生成器用例：[ZxmService] 打在没有接口实现的类上，生成器报 ZXMGEN010。</summary>
    private const string ServiceWithoutContractSource = """
    using ZincXManager.PluginApi;

    [ZxmService("genbad")]
    public sealed class GenBad
    {
        public string Echo(string text) => text;
    }

    public sealed class GenPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>入口发现用例：一个 IZxmPlugin 实现都没有。</summary>
    private const string NotAPluginSource = """
    public static class Helper
    {
        public static int Value() => 1;
    }
    """;

    /// <summary>入口发现用例：两个入口。</summary>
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

    /// <summary>入口发现用例：只有带参构造。</summary>
    private const string NoCtorSource = """
    using ZincXManager.PluginApi;

    public sealed class HelloPlugin : IZxmPlugin
    {
        public HelloPlugin(int seed) { _ = seed; }
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>程序形态用例：带 Main，说明写成了可执行程序。</summary>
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

    /// <summary>程序形态用例：顶层语句。</summary>
    private const string TopLevelSource = """
    System.Console.WriteLine("x");
    """;

    /// <summary>入口发现用例：未 sealed 且没有 [ZxmPlugin]。</summary>
    private const string UnsealedSource = """
    using ZincXManager.PluginApi;

    public class HelloPlugin : IZxmPlugin
    {
        public IPluginService? Enter(IPluginContext ctx) => null;
        public void Exit() { }
    }
    """;

    /// <summary>消费者 using 用例：前置只在 qqbot 下导出，qqbot.impl 是没导出的实现命名空间。</summary>
    private const string QqbotDecl = """
    [assembly: ZincXManager.PluginApi.Export("qqbot")]

    namespace qqbot
    {
        public interface IBot
        {
            string Name();
        }
    }

    namespace qqbot.impl
    {
        public sealed class BotImpl
        {
            public string Name() => "ed";
        }
    }
    """;

    /// <summary>消费者 using 用例：写的是前置声明过但没导出的命名空间。</summary>
    private const string UseHiddenNamespaceSource = """
    using qqbot.impl;

    namespace usehidden { }
    """;

    /// <summary>消费者 using 用例：写的是前置导出面里的命名空间。</summary>
    private const string UseExportNamespaceSource = """
    using qqbot;

    namespace useundeclared { }
    """;

    /// <summary>没有前置的查询口。</summary>
    private sealed class NoDependencies : IPluginDependencySource
    {
        public IPluginService? FindService(string pluginId) => null;

        public PluginState? FindState(string pluginId) => null;
    }

    // ------------------------------------------------------------------
    // T9 缓存键含宿主版本：行为级证明。产品侧 HostVersion 是 Lazy 只读，没有注入缝，
    // 所以把宿主程序集复制一份、把元数据里那段 InformationalVersion 同长度改写，
    // 再在独立可回收上下文里跑同一条公开路径，看 .cache 里落下的文件名变不变。
    // ------------------------------------------------------------------

    /// <summary>缓存键必须含宿主版本：同源码、换宿主版本，缓存文件名就得换。</summary>
    /// <param name="r">本套件结果。</param>
    /// <param name="root">本轮临时根目录。</param>
    private static void RunHostVersionCacheKeyCase(SuiteResult r, string root)
    {
        const string id = "hostkey";
        string zip = CreateManifestZip(root, id, ManifestText(id, "Src.cs"), "Src.cs", CacheSource);
        string manifestJson = ManifestText(id, "Src.cs");

        // 同一份输入先在默认上下文里跑两遍：确定性对照，排除随机因素
        ProbeResult baseFirst = ProbeHostVersion(typeof(PluginCompiler).Assembly, "default-root-1", zip, manifestJson);
        ProbeResult baseSecond = ProbeHostVersion(typeof(PluginCompiler).Assembly, "default-root-2", zip, manifestJson);
        r.Add("宿主版本探针：默认上下文两次的宿主版本相同",
            baseFirst.Host.Length > 0 && string.Equals(baseFirst.Host, baseSecond.Host, StringComparison.Ordinal),
            baseFirst.Host + " / " + baseSecond.Host);
        r.Add("宿主版本探针：默认上下文两次的源码哈希相同",
            baseFirst.Hash.Length > 0 && string.Equals(baseFirst.Hash, baseSecond.Hash, StringComparison.Ordinal),
            DescribeProbe(baseFirst, baseSecond));
        if (baseFirst.Hash.Length == 0 || baseSecond.Hash.Length == 0) return;

        string patchedRoot = Path.Combine(root, "host-copy");
        string patchedDll = CopyWithPatchedVersion(patchedRoot, out int replaced);
        r.Add("宿主版本探针：宿主程序集副本里版本串只命中一处（同长度改写才安全）",
            replaced == 1, "命中 " + replaced + " 处");

        string patchedHost;
        ProbeResult patched;
        // AssemblyLoadContext 不实现 IDisposable，只有 Unload()；用 try/finally 保证探针上下文一定卸掉
        var context = new AssemblyLoadContext("zxm-host-version-probe", isCollectible: true);
        try
        {
            Assembly patchedAssembly = context.LoadFromAssemblyPath(patchedDll);
            patchedHost = ReadHostVersionOf(patchedAssembly);
            patched = ProbeHostVersion(patchedAssembly, "patched-root", zip, manifestJson);
        }
        finally
        {
            context.Unload();
        }

        r.Add("宿主版本探针：改写后读到的宿主版本确实变了",
            patchedHost.Length > 0 && !string.Equals(patchedHost, baseFirst.Host, StringComparison.Ordinal),
            $"原 {baseFirst.Host} → 改 {patchedHost}");
        r.Add("缓存键：同一份源码在宿主版本不同时源码哈希不同",
            patched.Hash.Length > 0 && !string.Equals(patched.Hash, baseFirst.Hash, StringComparison.Ordinal),
            $"{baseFirst.Hash[..8]} vs {patched.Hash[..8]}");
        r.Add("缓存键：两次都编译成功（差异只来自哈希，不是一侧编译失败）",
            baseFirst.Success && patched.Success, DescribeProbe(baseFirst, patched));

        string baseFile = Path.GetFileName(baseFirst.CacheFiles.Count > 0 ? baseFirst.CacheFiles[0] : string.Empty);
        string patchedFile = patched.CacheFiles.Count > 0 ? Path.GetFileName(patched.CacheFiles[0]) : string.Empty;
        r.Add("缓存文件名：两侧都按 <id>-<8位>.dll 落盘",
            baseFile.Length > 0 && patchedFile.Length > 0, $"默认「{baseFile}」/ 改写「{patchedFile}」");
        r.Add("缓存文件名：宿主版本不同 → 实际落盘的缓存文件名不同",
            baseFile.Length > 0 && patchedFile.Length > 0
            && !string.Equals(baseFile, patchedFile, StringComparison.Ordinal),
            $"默认「{baseFile}」/ 改写「{patchedFile}」");
        r.Add("缓存文件名：文件名里的 8 位就是各自源码哈希的前 8 位",
            baseFile.StartsWith(id + "-", StringComparison.Ordinal) && baseFile.Contains(baseFirst.Hash[..8], StringComparison.Ordinal)
            && patchedFile.StartsWith(id + "-", StringComparison.Ordinal) && patchedFile.Contains(patched.Hash[..8], StringComparison.Ordinal),
            $"默认「{baseFile}」← {baseFirst.Hash[..8]} / 改写「{patchedFile}」← {patched.Hash[..8]}");
        r.Note("[实测] 宿主版本 " + baseFirst.Host + " → " + patchedHost + "；缓存 " + baseFile + " → " + patchedFile);
    }

    /// <summary>把宿主程序集复制到临时目录，并把其中的 InformationalVersion 同长度改写。</summary>
    /// <param name="destination">副本目录。</param>
    /// <param name="replaced">实际替换的处数，应当恰好 1。</param>
    /// <returns>改写后的程序集路径。</returns>
    /// <remarks>只改字符串堆里那一段字节，长度不变，元数据偏移全不动；副本只在本用例的临时目录里。</remarks>
    private static string CopyWithPatchedVersion(string destination, out int replaced)
    {
        Directory.CreateDirectory(destination);
        string sourcePath = Path.Combine(AppContext.BaseDirectory, "ZincXManagerServer.dll");
        string targetPath = Path.Combine(destination, "ZincXManagerServer.dll");
        File.Copy(sourcePath, targetPath, overwrite: true);

        string version = ReadHostVersionOf(typeof(PluginCompiler).Assembly);
        byte[] bytes = File.ReadAllBytes(targetPath);
        byte[] needle = Encoding.ASCII.GetBytes(version);
        string patchedText = PatchSignature(version);
        byte[] replacement = Encoding.ASCII.GetBytes(patchedText);

        replaced = 0;
        for (int at = 0; at <= bytes.Length - needle.Length; at++)
        {
            bool hit = true;
            for (int i = 0; i < needle.Length; i++)
            {
                if (bytes[at + i] != needle[i])
                {
                    hit = false;
                    break;
                }
            }

            if (!hit) continue;
            Array.Copy(replacement, 0, bytes, at, replacement.Length);
            replaced++;
        }

        File.WriteAllBytes(targetPath, bytes);
        return targetPath;
    }

    /// <summary>同长度、必定不同的版本串：首字母换一个，其余照抄。</summary>
    /// <param name="version">原版本串。</param>
    /// <returns>改写后的版本串。</returns>
    private static string PatchSignature(string version)
    {
        char head = version[0];
        char swapped = head == 'z' ? 'y' : 'z';
        return swapped + version[1..];
    }

    /// <summary>读某个程序集副本里的宿主版本（剥掉 SourceLink 的 +提交哈希）。</summary>
    /// <param name="assembly">程序集。</param>
    /// <returns>版本串；读不到返回空串。</returns>
    private static string ReadHostVersionOf(Assembly assembly)
    {
        string? raw = assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        int plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    /// <summary>一次探针结果：宿主版本、源码哈希、是否成功、Temp\.cache 里本次哈希对应的产物。</summary>
    /// <param name="Host">宿主版本。</param>
    /// <param name="Hash">源码哈希全文。</param>
    /// <param name="Success">编译是否成功。</param>
    /// <param name="Detail">失败说明或成功字节数。</param>
    /// <param name="CacheFiles">Temp\.cache 里文件名含本次源码哈希前 8 位的缓存文件（两个探针共用同一临时根，必须按哈希区分）。</param>
    private sealed record ProbeResult(string Host, string Hash, bool Success, string Detail, IReadOnlyList<string> CacheFiles);

    /// <summary>在指定程序集里走一遍真实的「打开包 → 解析清单 → 编译」，读回宿主版本与缓存落盘。</summary>
    /// <param name="assembly">承载 PluginCompiler 的程序集（默认上下文或改写过的副本）。</param>
    /// <param name="pluginsRootName">插件根目录名，两个探针各用一个，免得互相命中缓存。</param>
    /// <param name="zip">插件包路径。</param>
    /// <param name="manifestJson">包内清单原文。</param>
    /// <returns>探针结果。</returns>
    /// <remarks>全程走产品自己的 public/internal 路径，只用反射点名内部类型，不复制任何产品逻辑。</remarks>
    private static ProbeResult ProbeHostVersion(Assembly assembly, string pluginsRootName, string zip, string manifestJson)
    {
        string pluginsRoot = Path.Combine(Path.GetDirectoryName(zip)!, pluginsRootName);
        Directory.CreateDirectory(pluginsRoot);

        Type compilerType = assembly.GetType("ZincXManagerServer.Plugins.PluginCompiler", throwOnError: true)!;
        Type sourceType = assembly.GetType("ZincXManagerServer.Plugins.PluginSource", throwOnError: true)!;
        Type manifestType = assembly.GetType("ZincXManagerServer.Plugins.PluginManifest", throwOnError: true)!;

        string host = ReadHostVersionOf(assembly);

        object?[] openArgs = { zip, null, null };
        object? source = sourceType.GetMethod("OpenZip", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, openArgs);
        object?[] parseArgs = { manifestJson, null, null };
        object? manifest = manifestType.GetMethod("TryParse", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, parseArgs);
        if (source is null || manifest is null)
        {
            return new ProbeResult(host, string.Empty, false, $"包或清单打不开：{openArgs[1]} {parseArgs[1]}", Array.Empty<string>());
        }

        object compiler = Activator.CreateInstance(compilerType,
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new object[] { pluginsRoot }, null)!;
        MethodInfo compile = compilerType.GetMethod("Compile", BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { manifestType, sourceType, typeof(string), typeof(IReadOnlyList<string>), typeof(CancellationToken) }, null)!;
        object result = compile.Invoke(compiler, new[] { manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None })!;

        Type resultType = result.GetType();
        bool success = (bool)resultType.GetProperty("Success", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(result)!;
        string hash = (string)resultType.GetProperty("SourceHash", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(result)!;
        object? bytes = resultType.GetProperty("AssemblyBytes", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(result);
        string errorCode = resultType.GetProperty("ErrorCode", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(result) as string ?? string.Empty;
        string detail = success ? $"{(bytes is byte[] image ? image.Length : 0)} 字节" : errorCode;

        string cacheDirectory = Path.Combine(Path.GetDirectoryName(pluginsRoot)!, "Temp", ".cache");
        var files = new List<string>();
        if (Directory.Exists(cacheDirectory) && hash.Length >= 8)
        {
            foreach (string file in Directory.GetFiles(cacheDirectory))
            {
                if (Path.GetFileName(file).Contains(hash[..8], StringComparison.Ordinal)) files.Add(file);
            }
        }
        return new ProbeResult(host, hash, success, detail, files);
    }

    /// <summary>把两条探针结果压成一行证据。</summary>
    /// <param name="left">第一条。</param>
    /// <param name="right">第二条。</param>
    /// <returns>一行文本。</returns>
    private static string DescribeProbe(ProbeResult left, ProbeResult right) =>
        $"{left.Host}/{left.Detail}/{(left.Hash.Length == 0 ? "无哈希" : left.Hash[..8])} vs " +
        $"{right.Host}/{right.Detail}/{(right.Hash.Length == 0 ? "无哈希" : right.Hash[..8])}";

    /// <summary>造一个 plugin.json 就是完整清单的包：探针那边要真去解析清单原文。</summary>
    /// <param name="root">包所在目录。</param>
    /// <param name="id">插件 id。</param>
    /// <param name="manifestJson">完整清单文本。</param>
    /// <param name="fileName">包内源码文件名。</param>
    /// <param name="text">源码。</param>
    /// <returns>zip 路径。</returns>
    private static string CreateManifestZip(string root, string id, string manifestJson, string fileName, string text)
    {
        string zipPath = Path.Combine(root, id + ".zip");
        using var stream = File.Create(zipPath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "plugin.json", manifestJson);
        WriteEntry(archive, fileName, text);
        return zipPath;
    }

    /// <summary>拼一份九字段清单文本（与 <see cref="Manifest"/> 同口径，但返回原文而不是解析结果）。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="files">清单声明的源码文件。</param>
    /// <returns>清单 JSON 文本。</returns>
    private static string ManifestText(string id, params string[] files)
    {
        var builder = new StringBuilder();
        builder.Append("{\"name\":\"").Append(id).Append("\",\"id\":\"").Append(id)
            .Append("\",\"version\":\"1.0.0\",\"description\":\"编译测试\",\"zxm\":\">=0.5.0\",\"loader\":[1],")
            .Append("\"requires\":[],\"files\":[");
        for (int i = 0; i < files.Length; i++)
        {
            if (i > 0) builder.Append(',');
            builder.Append("{\"path\":\"").Append(files[i]).Append("\"}");
        }

        builder.Append("]}");
        return builder.ToString();
    }

    /// <summary>Temp\.cache 不可写（同名文件占位）：只警告、不命中缓存、照样编译和进入。</summary>
    /// <param name="r">本套件结果。</param>
    /// <param name="root">本轮临时根目录。</param>
    /// <remarks>
    /// 产品侧 WriteCache 的注释就写着「.cache 只读、或被同名文件占位都走这条」（缓存目录在插件根上一级的 Temp\.cache），
    /// 占位文件是最稳的构造：Windows 上改 ACL 要提权，改只读属性对新建文件不生效。
    /// </remarks>
    private static void RunCacheUnwritableCase(SuiteResult r, string root)
    {
        const string id = "uncache";
        // 独占父目录：别的用例已经在 root\Temp 落过缓存目录，占位文件必须放在一个还没建过 Temp 的父级下
        string pluginsRoot = Path.Combine(root, "uncache-parent", "plugins");
        Directory.CreateDirectory(pluginsRoot);
        string zip = CreateZip(pluginsRoot, id, "Hello.cs", HelloSource);
        PluginSource? source = PluginSource.OpenZip(zip, out string code, out string detail);
        if (source is null)
        {
            r.Add("不可写缓存用例的包可打开", false, $"{code} {detail}");
            return;
        }

        // 用同名文件占住 Temp\.cache：Directory.CreateDirectory 会抛 IOException，被产品 catch 成一条 Warn
        string cacheDirectory = Path.GetFullPath(Path.Combine(pluginsRoot, "..", "Temp", ".cache"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheDirectory)!);
        string cachePath = cacheDirectory;
        File.WriteAllText(cachePath, "占位：让缓存目录建不出来", new UTF8Encoding(false));

        PluginManifest manifest = BuildManifest(id, "Hello.cs");
        var compiler = new PluginCompiler(pluginsRoot);
        string firstRun = CaptureConsole(() => _ = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None));
        PluginCompileResult first = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);

        r.Add("缓存不可写：编译照样成功", first.Success, first.Success ? $"{first.AssemblyBytes!.Length} 字节" : $"{first.ErrorCode} {first.Detail}");
        r.Add("缓存不可写：只警告一条「编译缓存写入失败（不影响加载，本次按未命中处理）」",
            firstRun.Contains("编译缓存写入失败（不影响加载，本次按未命中处理）", StringComparison.Ordinal), Tail(firstRun));
        r.Add("缓存不可写：警告里点名 Temp\\.cache 下的目标文件",
            firstRun.Contains(cacheDirectory, StringComparison.Ordinal), Tail(firstRun));
        r.Add("缓存不可写：CacheHit 为 false（没读到缓存）", !first.CacheHit, $"CacheHit={first.CacheHit}");
        r.Add("缓存不可写：占位文件还在，产品没有把它删掉",
            File.Exists(cachePath) && new FileInfo(cachePath).Length > 0, cachePath);
        if (!first.Success) return;

        // 插件照常进入：装载、发现入口、Enter 打出它自己那句日志
        (PluginHost host, string output) = StartHelloOnce(first.AssemblyBytes!, manifest);
        r.Add("缓存不可写：插件照常进入并执行 Enter", output.Contains("[uncache] hello world", StringComparison.Ordinal), Tail(output));
        ExitHostQuiet(host);

        // 第二次也不命中：占位还在，缓存写不进去
        PluginCompileResult second = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
        r.Add("缓存不可写：第二次仍然不是缓存命中", second.Success && !second.CacheHit, $"CacheHit={second.CacheHit}");

        // 撤掉占位后恢复：缓存能写、能命中，证明上面那条 Warn 只跟目录建不出来有关
        File.Delete(cachePath);
        PluginCompileResult third = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
        PluginCompileResult fourth = compiler.Compile(manifest, source, "plugin.json", Array.Empty<string>(), CancellationToken.None);
        string expected = Path.Combine(cacheDirectory, id + "-" + third.SourceHash[..8] + ".dll");
        r.Add("缓存不可写：撤掉占位后缓存又能落盘", File.Exists(expected), expected);
        r.Add("缓存不可写：撤掉占位后第三次之后的编译真的命中缓存", fourth.CacheHit, $"CacheHit={fourth.CacheHit}");
    }

    /// <summary>环形缓冲：写 21 条只留 20 条，留的是最新的那 20 条，累计数照实记。</summary>
    /// <param name="r">本套件结果。</param>
    private static void RunDiagnosticsRingCase(SuiteResult r)
    {
        long before = PluginDiagnostics.TotalRecorded;
        for (int i = 1; i <= 21; i++)
        {
            PluginDiagnostics.Record("ringprobe", PluginErrors.CompileError, "第 " + i + " 条");
        }

        IReadOnlyList<PluginDiagnostic> snapshot = PluginDiagnostics.Snapshot();
        r.Add("环形缓冲：容量常量是 20", PluginDiagnostics.Capacity == 20, PluginDiagnostics.Capacity.ToString());
        r.Add("环形缓冲：写 21 条后快照只剩 20 条", snapshot.Count == 20, "实际 " + snapshot.Count);
        r.Add("环形缓冲：丢的是最旧那条（队首是第 2 条）",
            snapshot.Count == 20 && string.Equals(snapshot[0].Message, "第 2 条", StringComparison.Ordinal),
            snapshot.Count == 0 ? "快照为空" : snapshot[0].Message);
        r.Add("环形缓冲：队尾是最后写进去的那条（第 21 条）",
            snapshot.Count == 20 && string.Equals(snapshot[19].Message, "第 21 条", StringComparison.Ordinal),
            snapshot.Count == 0 ? "快照为空" : snapshot[19].Message);
        r.Add("环形缓冲：中间顺序按写入顺序保留",
            snapshot.Count == 20 && string.Equals(snapshot[1].Message, "第 3 条", StringComparison.Ordinal)
            && string.Equals(snapshot[18].Message, "第 20 条", StringComparison.Ordinal),
            snapshot.Count < 3 ? "快照太短" : snapshot[1].Message + " … " + snapshot[18].Message);
        r.Add("环形缓冲：累计数照实加 21（不因淘汰而回退）",
            PluginDiagnostics.TotalRecorded == before + 21, $"前 {before} / 后 {PluginDiagnostics.TotalRecorded}");

        // 再写 5 条：累计继续涨，快照还是 20，队首换成第 7 条
        for (int i = 22; i <= 26; i++)
        {
            PluginDiagnostics.Record("ringprobe", PluginErrors.CompileError, "第 " + i + " 条");
        }

        IReadOnlyList<PluginDiagnostic> again = PluginDiagnostics.Snapshot();
        r.Add("环形缓冲：继续写 5 条后仍是 20 条且队首是第 7 条",
            again.Count == 20 && string.Equals(again[0].Message, "第 7 条", StringComparison.Ordinal),
            again.Count == 0 ? "快照为空" : again[0].Message);
        r.Add("环形缓冲：累计数再涨 5", PluginDiagnostics.TotalRecorded == before + 26,
            $"前 {before} / 后 {PluginDiagnostics.TotalRecorded}");
    }

    /// <summary>三种 Record 重载与四件套排版：有位置、无位置、批量三路各走一遍。</summary>
    /// <param name="r">本套件结果。</param>
    private static void RunDiagnosticsLayoutCase(SuiteResult r)
    {
        // 1. 只有码与说明（拿不到源码位置的那一类，例如卸载残留）
        var lines = new List<string>();
        new PluginDiagnostic { PluginId = "noloc", Code = PluginErrors.UnloadResidue, Message = "退出后内存未释放" }.AppendLines(lines);
        r.Add("排版：无位置条目的首行是「[id] 码 中文名」",
            lines.Count > 0 && string.Equals(lines[0], "[noloc] E164 卸载残留", StringComparison.Ordinal),
            string.Join(" / ", lines));
        r.Add("排版：无位置条目不补空行也不补脱字符（首行 + 说明行，共两行）",
            lines.Count == 2 && string.Equals(lines[1], "  退出后内存未释放", StringComparison.Ordinal)
            && !lines[0].Contains("^", StringComparison.Ordinal),
            string.Join(" / ", lines));

        // 2. 完整四件套（编译期诊断）：位置、源码行、脱字符、说明
        lines.Clear();
        new PluginDiagnostic
        {
            PluginId = "full",
            Code = PluginErrors.CompileError,
            Location = "full.zip!Plugin.cs(14,13)",
            SourceLine = "            ctx.Log(message, \"多了一个参数\");",
            Column = 12,
            Message = "CS1501 「Log」方法没有采用 2 个参数的重载",
        }.AppendLines(lines);
        r.Add("排版：四件套共 5 行", lines.Count == 5, string.Join(" / ", lines));
        r.Add("排版：首行是码与中文名", lines.Count > 0 && string.Equals(lines[0], "[full] E130 编译失败", StringComparison.Ordinal),
            lines.Count == 0 ? "空" : lines[0]);
        r.Add("排版：位置行缩进两格", lines.Count > 1 && string.Equals(lines[1], "  full.zip!Plugin.cs(14,13)", StringComparison.Ordinal),
            lines.Count < 2 ? "空" : lines[1]);
        r.Add("排版：源码行缩进四格", lines.Count > 2 && string.Equals(lines[2], "    " + "            ctx.Log(message, \"多了一个参数\");", StringComparison.Ordinal),
            lines.Count < 3 ? "空" : lines[2]);
        r.Add("排版：脱字符对齐到 4+列号", lines.Count > 3 && string.Equals(lines[3], "    " + new string(' ', 12) + "^", StringComparison.Ordinal),
            lines.Count < 4 ? "空" : "「" + lines[3] + "」");
        r.Add("排版：说明行缩进两格", lines.Count > 4 && lines[4].StartsWith("  CS1501", StringComparison.Ordinal),
            lines.Count < 5 ? "空" : lines[4]);

        // 3. 批量重载：三条一起进，顺序与入参一致，跨行说明按行拆开、CRLF 与空行都收拾掉
        var batch = new List<PluginDiagnostic>
        {
            new() { PluginId = "batch_a", Code = PluginErrors.EntryMissing, Message = "找不到入口类" },
            new() { PluginId = "batch_b", Code = PluginErrors.CompileError, Message = "第一行\r\n\r\n第二行" },
            new() { PluginId = "batch_c", Code = PluginErrors.UnloadResidue },
        };
        long before = PluginDiagnostics.TotalRecorded;
        PluginDiagnostics.Record(batch);
        IReadOnlyList<PluginDiagnostic> snapshot = PluginDiagnostics.Snapshot();
        r.Add("排版：批量重载一次加三条",
            PluginDiagnostics.TotalRecorded == before + 3, $"前 {before} / 后 {PluginDiagnostics.TotalRecorded}");
        int tail = snapshot.Count - 3;
        r.Add("排版：批量条目按入参顺序落在队列尾部",
            tail >= 0 && string.Equals(snapshot[tail].PluginId, "batch_a", StringComparison.Ordinal)
            && string.Equals(snapshot[tail + 2].PluginId, "batch_c", StringComparison.Ordinal), DescribeTail(snapshot));

        lines.Clear();
        snapshot[tail + 1].AppendLines(lines);
        r.Add("排版：跨行说明按行拆成多条缩进两格的说明行（空行被丢掉）",
            lines.Count == 3 && lines[1].StartsWith("  第一行", StringComparison.Ordinal) && lines[2].StartsWith("  第二行", StringComparison.Ordinal),
            string.Join(" / ", lines));
        r.Add("排版：空行与 CRLF 都被收拾掉（不留 \\r）",
            Array.TrueForAll(lines.ToArray(), line => !line.Contains('\r')), string.Join(" / ", lines));

        // 4. 三种重载都真的进了缓冲区：单条条目、单条串参、批量各取一条证据
        PluginDiagnostics.Record(new PluginDiagnostic { PluginId = "entryprobe", Code = PluginErrors.EntryMissing, Message = "单条条目重载" });
        IReadOnlyList<PluginDiagnostic> afterEntry = PluginDiagnostics.Snapshot();
        r.Add("重载：单条条目重载落进来的条目在队尾",
            afterEntry.Count > 0 && string.Equals(afterEntry[^1].PluginId, "entryprobe", StringComparison.Ordinal),
            afterEntry.Count == 0 ? "快照为空" : afterEntry[^1].PluginId);

        long beforeString = PluginDiagnostics.TotalRecorded;
        PluginDiagnostics.Record("stringprobe", PluginErrors.EntryMissing, "串参重载");
        IReadOnlyList<PluginDiagnostic> afterString = PluginDiagnostics.Snapshot();
        r.Add("重载：串参重载真的记了一条（累计数 +1 且队尾是它）",
            PluginDiagnostics.TotalRecorded == beforeString + 1
            && afterString.Count > 0 && string.Equals(afterString[^1].PluginId, "stringprobe", StringComparison.Ordinal),
            $"前 {beforeString} / 后 {PluginDiagnostics.TotalRecorded} / 队尾 {afterString[^1].PluginId}");
    }

    /// <summary>把快照尾部的三条压成一行证据。</summary>
    /// <param name="snapshot">快照。</param>
    /// <returns>一行文本。</returns>
    private static string DescribeTail(IReadOnlyList<PluginDiagnostic> snapshot)
    {
        var parts = new List<string>();
        for (int i = Math.Max(0, snapshot.Count - 3); i < snapshot.Count; i++)
        {
            parts.Add(snapshot[i].PluginId + "/" + snapshot[i].Code);
        }

        return string.Join(" / ", parts);
    }
}
