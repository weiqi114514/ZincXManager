using System; // 提供 StringComparison、StringComparer、ArgumentException
using System.Collections.Generic; // 提供 List、IReadOnlyList
using System.Collections.Immutable; // 提供 ImmutableArray
using System.IO; // 提供 File、FileStream、MemoryStream、Path、Directory
using System.Linq; // 提供 OrderBy、ThenBy、Where
using System.Reflection; // 提供 Assembly、ConstructorInfo、GetCustomAttribute
using System.Runtime.InteropServices; // 提供 RuntimeEnvironment
using System.Security.Cryptography; // 提供 SHA256
using System.Text; // 提供 Encoding、StringBuilder
using System.Threading; // 提供 CancellationToken、CancellationTokenSource
using Microsoft.CodeAnalysis; // 提供 Diagnostic、MetadataReference、SyntaxTree
using Microsoft.CodeAnalysis.CSharp; // 提供 CSharpCompilation、CSharpParseOptions、LanguageVersion、SyntaxKind
using Microsoft.CodeAnalysis.CSharp.Syntax; // 提供 CompilationUnitSyntax、GlobalStatementSyntax、MethodDeclarationSyntax
using ZincXManager.PluginApi; // 提供 IZxmPlugin、ZxmPluginAttribute、ZxmServiceAttribute
using ZincXManager.PluginApi.Generator; // 提供插件源生成器的三个生成器类型
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel、LogLine

namespace ZincXManagerServer.Plugins;

/// <summary>一次编译的结果；失败带错误码与中文说明，成功带程序集字节。</summary>
internal sealed class PluginCompileResult
{
    /// <summary>是否编译成功（含缓存命中）。</summary>
    internal bool Success { get; init; }

    /// <summary>失败时的错误码。</summary>
    internal string? ErrorCode { get; init; }

    /// <summary>失败时的中文说明。</summary>
    internal string? Detail { get; init; }

    /// <summary>成功时的程序集字节，交给装配上下文加载。</summary>
    internal byte[]? AssemblyBytes { get; init; }

    /// <summary>源码哈希全文，诊断与缓存都用它。</summary>
    internal string SourceHash { get; init; } = string.Empty;

    /// <summary>是否来自磁盘缓存。</summary>
    internal bool CacheHit { get; init; }

    /// <summary>本次编译总耗时（毫秒）。</summary>
    internal long ElapsedMilliseconds { get; init; }
}

/// <summary>
/// 源码编译管线：把插件包里的 .cs 编成内存程序集。
/// <para>十步顺序固定（§7）：通道检查 → 收集 files[] → sourceHash → 查缓存 → 每文件语法树 → 编译取诊断 → 注入面收敛 → Emit → 写缓存 → 返回字节。</para>
/// <para>本类不判断包该不该加载，也不实例化插件；没有限额、超时与禁用 API 扫描（F 版删净）。</para>
/// </summary>
internal sealed class PluginCompiler
{
    /// <summary>编译放宽：v1 只认源码通道，语言版本跟随运行时。</summary>
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Default, DocumentationMode.None, SourceCodeKind.Regular);

    /// <summary>框架引用集只建一次；每次新建 MetadataReference 约 300 ms，复用约 30 ms。</summary>
    private static readonly Lazy<FrameworkReferenceSet> FrameworkReferences =
        new(BuildFrameworkReferences, LazyThreadSafetyMode.ExecutionAndPublication);

    private static int _frameworkSetBuilds; // 引用集真实构建次数，用例据此证明 Lazy 只建一次

    /// <summary>插件契约程序集文件名；程序集名见 PluginLoadContext.ContractAssemblyName。</summary>
    private const string ContractFileName = "ZincXManagerShared.dll";

    /// <summary>框架引用集构建次数；Lazy 生效时全程只增一次。</summary>
    internal static int FrameworkSetBuilds => Volatile.Read(ref _frameworkSetBuilds);

    /// <summary>框架引用集条目；跨编译是同一批实例。</summary>
    internal static IReadOnlyList<MetadataReference> FrameworkReferenceItems => FrameworkReferences.Value.Items;

    /// <summary>诊断文案最多列几条，超出的折叠成计数。</summary>
    private const int MaxDiagnosticsShown = 5;

    private readonly string _pluginRoot; // 插件包根目录
    private readonly Lazy<ContractReferenceResult> _contractReference; // 契约程序集引用，首次编译时落地

    /// <summary>建立编译器。</summary>
    /// <param name="pluginRoot">插件包根目录绝对路径。</param>
    internal PluginCompiler(string pluginRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginRoot);
        _pluginRoot = pluginRoot;
        _contractReference = new(() => EnsureContractReference(pluginRoot), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>插件包根目录。</summary>
    internal string PluginRoot => _pluginRoot;

    /// <summary>取框架引用集；缺项名单原样给出，供诊断与汇报。</summary>
    internal static IReadOnlyList<string> MissingFrameworkAssemblies => FrameworkReferences.Value.Missing;

    /// <summary>编译一个插件包。</summary>
    /// <param name="manifest">已通过门禁的清单。</param>
    /// <param name="source">已读进内存的包内容。</param>
    /// <param name="manifestPath">
    /// 清单在包内的相对路径（如 <c>plugin.json</c> 或 <c>wrapper/plugin.json</c>）。包内相对路径一律以它的目录为基准，
    /// 不要把 <see cref="PluginManifest.PackagePath"/> 当结构字段——那是包（zip 文件或目录）的位置，不是清单目录。
    /// 将来接线的人必须把门禁结果里的 <c>ManifestPath</c> 原样传进来。
    /// </param>
    /// <param name="injectedDecls">要注入的前置 decl 源码，按依赖顺序。</param>
    /// <param name="cancellationToken">外部取消信号。</param>
    /// <remarks>不校验消费者 using 的入口；装配期一律走带 providers 的重载。</remarks>
    internal PluginCompileResult Compile(
        PluginManifest manifest,
        PluginSource source,
        string manifestPath,
        IReadOnlyList<string> injectedDecls,
        CancellationToken cancellationToken) =>
        Compile(manifest, source, manifestPath, injectedDecls, null, cancellationToken);

    /// <summary>编译一个插件包，并对作者源码逐文件做消费者 using 校验。</summary>
    /// <param name="manifest">已通过门禁的清单。</param>
    /// <param name="source">已读进内存的包内容。</param>
    /// <param name="manifestPath">
    /// 清单在包内的相对路径（如 <c>plugin.json</c> 或 <c>wrapper/plugin.json</c>）。包内相对路径一律以它的目录为基准，
    /// 不要把 <see cref="PluginManifest.PackagePath"/> 当结构字段——那是包（zip 文件或目录）的位置，不是清单目录。
    /// 将来接线的人必须把门禁结果里的 <c>ManifestPath</c> 原样传进来。
    /// </param>
    /// <param name="injectedDecls">要注入的前置 decl 源码，按依赖顺序。</param>
    /// <param name="providers">
    /// 全部已知前置的导出与声明情况；null 表示不校验消费者 using（单测与无前置场景用）。
    /// </param>
    /// <param name="cancellationToken">外部取消信号。</param>
    internal PluginCompileResult Compile(
        PluginManifest manifest,
        PluginSource source,
        string manifestPath,
        IReadOnlyList<string> injectedDecls,
        IReadOnlyList<DeclProvider>? providers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(injectedDecls);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew(); // 全流程计时，缓存命中也要报

        // 第 0 步：清单路径自校验。传错目录会让后面每一步都解析不到源码，先当场拦下
        if (string.IsNullOrEmpty(manifestPath) || source.ReadText(manifestPath) is null)
        {
            return Fail(manifest.Id, PluginErrors.PackageBroken, $"清单路径与包内容不一致：{manifestPath}", stopwatch);
        }

        CancellationToken token = cancellationToken;

        try
        {
            // 先判通道，避免程序集未登记为源码时掩盖 E144。
            if (IsChannelMixed(manifest, source, out string? channelDetail))
            {
                return Fail(manifest.Id, PluginErrors.ChannelMixed, channelDetail!, stopwatch);
            }

            // 第 2 步：收集清单声明的源码。包已整包读进内存，这里取不到只可能是清单写了包外的路径
            List<(string Path, string Text)> files;
            if (!CollectSources(manifest, source, manifestPath, out files, out PluginCompileResult? collectFailure))
            {
                // 这条老路径不打日志（清单写错位置由 plugins 状态表回答），但失败要进环形缓冲
                PluginDiagnostics.Record(manifest.Id, collectFailure!.ErrorCode ?? PluginErrors.PackageBroken,
                    collectFailure.Detail ?? string.Empty);
                return collectFailure;
            }

            // 指纹与元数据引用共用落地时读取的字节，避免同版本替换后命中错误缓存。
            ContractReferenceResult contractResult = _contractReference.Value;

            // 第 3 步：源码哈希
            string sourceHash = ComputeSourceHash(manifest, source, manifestPath, files, injectedDecls, contractResult.Fingerprint);
            token.ThrowIfCancellationRequested();

            // 第 4 步：查缓存
            string cacheDirectory = Path.Combine(ResolveTempDirectory(_pluginRoot), ".cache");
            string cachePath = Path.Combine(cacheDirectory, manifest.Id + "-" + sourceHash[..8] + ".dll");
            if (TryReadCache(cachePath, out byte[]? cached))
            {
                Logger.Log(LogLevel.Info, $"[plugin:{manifest.Id}] 编译缓存命中，耗时 {stopwatch.ElapsedMilliseconds} ms");
                return new PluginCompileResult
                {
                    Success = true,
                    AssemblyBytes = cached,
                    SourceHash = sourceHash,
                    CacheHit = true,
                    ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
                };
            }

            // 第 5 步：每文件一棵语法树，路径用合成名，诊断里不出现本机绝对路径
            var trees = new List<SyntaxTree>(files.Count + injectedDecls.Count);
            foreach ((string path, string text) in files)
            {
                token.ThrowIfCancellationRequested();
                trees.Add(CSharpSyntaxTree.ParseText(text, ParseOptions, SyntheticPath(manifest.Id, source.Kind, path), Encoding.UTF8, token));
            }

            // 第 5.1 步：消费者 using 校验。只查作者源码，注入的 decl 树是前置的契约，不查
            // 插件自己不算自己的前置：using 自己导出的命名空间是正常写法，不该自报 E161
            List<DeclProvider> otherProviders = providers is null
                ? new List<DeclProvider>()
                : providers.Where(provider => !string.Equals(provider.PluginId, manifest.Id, StringComparison.Ordinal)).ToList();
            if (otherProviders.Count > 0)
            {
                for (int index = 0; index < files.Count; index++)
                {
                    token.ThrowIfCancellationRequested();
                    CompilationUnitSyntax authorRoot = trees[index].GetCompilationUnitRoot(token);
                    DeclViolation? violation = DeclContract.CheckConsumerUsings(authorRoot, manifest, otherProviders);
                    if (violation is not null)
                    {
                        return Fail(manifest.Id, violation.ErrorCode, violation.Detail, stopwatch);
                    }
                }
            }

            // 注入面收敛：只把前置真正导出的命名空间塞进来，作者源码里写的 using 才能解析到
            foreach (string decl in injectedDecls)
            {
                token.ThrowIfCancellationRequested();
                string? trimmed = FilterForExport(decl);
                if (trimmed is null)
                {
                    continue; // 整份 decl 都不在导出面里，塞进来只会让消费者看见没承诺过的东西
                }

                trees.Add(CSharpSyntaxTree.ParseText(trimmed, ParseOptions, SyntheticPath(manifest.Id, source.Kind, "decl.cs"), Encoding.UTF8, token));
            }

            // 第 5.5 步：程序形态。有 Main 或顶层语句说明写成了可执行程序，中文文案直接报原因
            if (HasProgramShape(trees, out string? shapeDetail))
            {
                return Fail(manifest.Id, PluginErrors.EntryNotConstructible, shapeDetail!, stopwatch);
            }

            // 第 6 步：建编译并取诊断
            if (contractResult.Reference is null)
            {
                return Fail(manifest.Id, PluginErrors.CompileError, contractResult.FailureDetail ?? "契约程序集不可用，无法编译插件", stopwatch);
            }

            MetadataReference contract = contractResult.Reference;

            var references = new List<MetadataReference>(FrameworkReferences.Value.Items.Count + 1 + source.Libraries.Count);
            references.AddRange(FrameworkReferences.Value.Items);
            foreach (string relative in source.Libraries)
            {
                if (PluginLoadContext.IsHostAssembly(Path.GetFileNameWithoutExtension(relative))) continue;
                byte[]? libraryBytes = source.ReadLibrary(relative);
                if (libraryBytes is null) continue;
                // lib/ 里的 dll 就是编译依据：插件源码能 using 它们，才谈得上运行期按包加载自己那份
                references.Add(MetadataReference.CreateFromImage(libraryBytes));
            }

            references.Add(contract);

            CSharpCompilation compilation = CSharpCompilation.Create(
                assemblyName: "plugin." + manifest.Id,
                syntaxTrees: trees,
                references: references,
                options: new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release,
                    allowUnsafe: false,
                    deterministic: true,
                    nullableContextOptions: NullableContextOptions.Enable));

            // 第 6.1 步：驱动插件源生成器。生成器只看语法与语义，不做 I/O
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                generators: new ISourceGenerator[]
                {
                    new BootstrapGenerator().AsSourceGenerator(),
                    new ServiceGenerator().AsSourceGenerator(),
                    new ProxyGenerator().AsSourceGenerator()
                },
                parseOptions: ParseOptions);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation generatedCompilation,
                out ImmutableArray<Diagnostic> generatorDiagnostics);
            // 生成器静默不产出时最难查，这里留一行可对照的计数
            Logger.Log(LogLevel.Debug,
                $"[plugin:{manifest.Id}] 生成器：诊断 {generatorDiagnostics.Length} 条，产出 " +
                string.Join("、", generatedCompilation.SyntaxTrees.Select(static t => t.FilePath)
                    .Where(static p => p.EndsWith(".g.cs", StringComparison.Ordinal))));
            if (CollectGeneratorErrors(manifest.Id, generatorDiagnostics, out string? generatorError, out List<PluginDiagnostic> generatorEntries))
            {
                return Fail(manifest.Id, PluginErrors.CompileError, generatorError!, stopwatch, generatorEntries);
            }

            compilation = (CSharpCompilation)generatedCompilation;

            if (CollectDiagnostics(manifest.Id, compilation, token, out string? errorText, out List<PluginDiagnostic> errorEntries))
            {
                return Fail(manifest.Id, PluginErrors.CompileError, errorText!, stopwatch, errorEntries);
            }

            // 第 6 步的禁用 API 扫描随 F 版整段删除：没有白名单，也就没有要拦的调用

            // 第 7 步：Emit 到内存
            byte[] assemblyBytes;
            try
            {
                using var output = new MemoryStream();
                var emit = compilation.Emit(output, cancellationToken: token);
                if (!emit.Success)
                {
                    // 文案口径保持原样（原样吃 emit.Diagnostics）；环形缓冲只要错误那几条
                    string text = FormatDiagnostics(emit.Diagnostics);
                    List<Diagnostic> emitErrors = emit.Diagnostics
                        .Where(static d => d.Severity == DiagnosticSeverity.Error)
                        .ToList();
                    return Fail(manifest.Id, PluginErrors.CompileError, text, stopwatch,
                        BuildDiagnosticEntries(manifest.Id, PluginErrors.CompileError, emitErrors));
                }

                assemblyBytes = output.ToArray();
            }
            catch (OperationCanceledException)
            {
                return Fail(manifest.Id, PluginErrors.CompileError, "编译被取消", stopwatch);
            }

            // 第 9 步：写缓存；失败不致命，只警告
            WriteCache(cacheDirectory, cachePath, assemblyBytes, manifest.Id);

            // 第 10 步：返回字节
            Logger.Log(LogLevel.Info, $"[plugin:{manifest.Id}] 编译完成，{assemblyBytes.Length} 字节，耗时 {stopwatch.ElapsedMilliseconds} ms");
            return new PluginCompileResult
            {
                Success = true,
                AssemblyBytes = assemblyBytes,
                SourceHash = sourceHash,
                CacheHit = false,
                ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
            };
        }
        catch (OperationCanceledException)
        {
            return Fail(manifest.Id, PluginErrors.CompileError, "编译被取消", stopwatch);
        }
    }

    /// <summary>按清单收集源码文本；取不到源码就直接给出失败结果，由调用方原样返回。</summary>
    /// <param name="manifest">已过门禁的清单。</param>
    /// <param name="source">已读进内存的包。</param>
    /// <param name="manifestPath">清单在包内的路径，用来定源码基准目录。</param>
    /// <param name="files">清单声明的源码，路径保持包内相对形式。</param>
    /// <param name="failure">失败时填好的结果。</param>
    /// <returns>收集成功为 true。</returns>
    private static bool CollectSources(
        PluginManifest manifest,
        PluginSource source,
        string manifestPath,
        out List<(string Path, string Text)> files,
        out PluginCompileResult? failure)
    {
        files = new List<(string Path, string Text)>();
        failure = null;
        // 基准取「清单在包内的目录」：一层包装包（wrapper/plugin.json）时源码在 wrapper/src 下，
        // 用包路径当基准会把 src/x.cs 解析到包根，取不到文件
        string manifestDirectory = PluginSource.DirectoryOf(manifestPath);

        foreach (PluginFileEntry entry in manifest.Files)
        {
            string path = PluginSource.Resolve(manifestDirectory, entry.Path);
            string? text = source.ReadText(path);
            if (text is null)
            {
                failure = new PluginCompileResult
                {
                    Success = false,
                    ErrorCode = PluginErrors.PackageBroken,
                    Detail = $"清单里声明的 {LogLine.Single(entry.Path)} 不在包内",
                    ElapsedMilliseconds = 0
                };
                return false;
            }

            files.Add((entry.Path, text));
        }

        if (files.Count == 0)
        {
            failure = new PluginCompileResult
            {
                Success = false,
                ErrorCode = PluginErrors.EntryMissing,
                Detail = "清单里没有声明任何 .cs 源码",
                ElapsedMilliseconds = 0
            };
            return false;
        }

        return true;
    }

    /// <summary>
    /// 通道混用判据：源码通道只收 .cs，把 .dll 写进 files[] 就和包内 <c>lib/</c> 的加载通道打架。
    /// </summary>
    /// <param name="manifest">已过门禁的清单。</param>
    /// <param name="source">已读进内存的包。</param>
    /// <param name="detail">命中时的中文原因。</param>
    /// <returns>混用为 true。</returns>
    /// <remarks>预编译通道本身已开放（<see cref="PluginSource.Libraries"/> 只登记），所以不再「未开放」拦一道。</remarks>
    private static bool IsChannelMixed(PluginManifest manifest, PluginSource source, out string? detail)
    {
        _ = source; // 判据只看清单声明：lib/ 下的程序集由 ALC 加载，不进 files[]
        detail = null;
        foreach (PluginFileEntry entry in manifest.Files)
        {
            if (entry.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                detail = $"清单把程序集 {LogLine.Single(entry.Path)} 当成源码声明，与包内 lib/ 通道混用";
                return true;
            }
        }

        return false;
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        int lines = 1; // 无换行的单行也算一行
        foreach (char c in text)
        {
            if (c == '\n') lines++;
        }

        return lines;
    }

    /// <summary>把全部源码、decl、清单原文、宿主与编译器版本混成一个 SHA256。</summary>
    private static string ComputeSourceHash(
        PluginManifest manifest,
        PluginSource source,
        string manifestPath,
        List<(string Path, string Text)> files,
        IReadOnlyList<string> injectedDecls,
        string contractFingerprint)
    {
        var builder = new StringBuilder(); // 逐段拼，段间用显式分隔符防拼接歧义
        builder.Append("--files--\n");
        foreach ((string path, string text) in files)
        {
            builder.Append(path).Append('\n').Append(text).Append('\n');
        }

        builder.Append("--decl--\n");
        foreach (string decl in injectedDecls)
        {
            builder.Append(decl).Append('\n');
        }

        builder.Append("--libs--\n");
        foreach (string relative in source.Libraries)
        {
            byte[]? bytes = source.ReadLibrary(relative);
            // 库内容也进哈希：只写路径会让「同名 dll 换了实现」的包白白命中旧缓存
            builder.Append(relative).Append('\n')
                .Append(bytes is null ? "missing" : Convert.ToHexString(SHA256.HashData(bytes))).Append('\n');
        }

        builder.Append("--manifest--\n");
        builder.Append(source.ReadText(manifestPath) ?? string.Empty).Append('\n');
        // 契约程序集字节：换 ZincXManagerShared.dll 会改变插件可见的类型面，同名同版本替换也必须让缓存失效
        builder.Append("--contract--\n").Append(contractFingerprint).Append('\n');
        // 宿主 loader 契约版本；宿主语义变化时缓存必须全失效。T9 复核。
        builder.Append("--loader--\n").Append(PluginGate.LoaderVersion).Append('\n');
        // 宿主版本：换 ZXMS 版本后旧缓存必须失效，否则劣化写法编出的字节会跟着升级活下来（T9）
        builder.Append("--host--\n").Append(HostVersion).Append('\n');
        builder.Append("--compiler--\n").Append(CompilerVersion).Append('\n');

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(digest);
    }

    /// <summary>Roslyn 编译器包版本，参与哈希：升级编译器必须让缓存失效。</summary>
    private static string CompilerVersion => typeof(CSharpCompilation).Assembly.GetName().Version?.ToString() ?? "unknown";

    /// <summary>宿主版本，参与哈希：换 ZXMS 版本必须让缓存失效。</summary>
    /// <remarks>口径与用例席的 ReadSelfVersion 一致：取 InformationalVersion，切掉 SourceLink 追加的 <c>+提交哈希</c>。</remarks>
    private static readonly Lazy<string> _hostVersion = new(ReadHostVersion, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>宿主版本号（已剥提交哈希）。</summary>
    internal static string HostVersion => _hostVersion.Value;

    private static string ReadHostVersion()
    {
        Assembly assembly = typeof(PluginCompiler).Assembly;
        string? raw = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = assembly.GetName().Version?.ToString(); // 没写 InformationalVersion 时退回程序集版本
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }

        int plus = raw.IndexOf('+');
        return plus > 0 ? raw[..plus] : raw;
    }

    /// <summary>完整读取缓存文件，读取失败时返回未命中。</summary>
    internal static bool TryReadCache(string cachePath, out byte[]? bytes)
    {
        bytes = null;
        try
        {
            using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            long length = stream.Length;
            if (length <= 0 || length > Array.MaxLength) return false;

            byte[] buffer = new byte[(int)length];
            stream.ReadExactly(buffer);
            if (stream.ReadByte() != -1) return false;
            bytes = buffer;
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or NotSupportedException)
        {
            Logger.Log(LogLevel.Debug, LogLine.Single($"[plugin] 编译缓存读取失败：{cachePath} —— {ex.Message}"));
            return false;
        }
    }

    /// <summary>写入完整缓存后替换旧文件，写入失败不影响插件加载。</summary>
    internal static void WriteCache(string cacheDirectory, string cachePath, byte[] assemblyBytes, string pluginId)
    {
        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(cacheDirectory);
            string candidate = Path.Combine(cacheDirectory, $".{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryPath = candidate;
                stream.Write(assemblyBytes);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporaryPath, cachePath, overwrite: true);
            }
            catch (Exception ex) when (OperatingSystem.IsWindows()
                && ex is (IOException or UnauthorizedAccessException) && File.Exists(cachePath))
            {
                // Windows 拒绝覆盖仍打开的目标；缓存允许在删除和移入之间未命中。
                File.Delete(cachePath);
                File.Move(temporaryPath, cachePath);
            }

            temporaryPath = null;
            PruneStaleCacheEntries(cacheDirectory, pluginId, cachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 缓存只是加速手段，写不进去不影响本次结果（.cache 只读、或被同名文件占位都走这条）
            Logger.Log(LogLevel.Warning, LogLine.Single($"[plugin] 编译缓存写入失败（不影响加载，本次按未命中处理）：{cachePath} —— {ex.Message}"));
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    Logger.Log(LogLevel.Debug, LogLine.Single($"[plugin] 缓存临时文件删除失败：{temporaryPath} —— {ex.Message}"));
                }
            }
        }
    }

    /// <summary>
    /// 同一个插件只留当前这份缓存产物。
    /// <para>缓存文件名里的指纹包含 .tools 里契约程序集的字节哈希，每次重新铺 .tools 指纹就变一次，
    /// 旧产物再也命中不了；不清理它们只会让 .cache 不断堆积过期字节，跟着临时目录一起复制。</para>
    /// </summary>
    /// <param name="cacheDirectory">缓存目录。</param>
    /// <param name="pluginId">插件 id，缓存文件名前缀。</param>
    /// <param name="keepPath">刚写好的那份产物。</param>
    private static void PruneStaleCacheEntries(string cacheDirectory, string pluginId, string keepPath)
    {
        try
        {
            foreach (string stale in Directory.EnumerateFiles(cacheDirectory, pluginId + "-*.dll"))
            {
                if (string.Equals(stale, keepPath, StringComparison.OrdinalIgnoreCase)) { continue; }
                try
                {
                    File.Delete(stale);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 删不掉不影响编译结果，只是留着占位置
                    Logger.Log(LogLevel.Debug, $"[plugin:{pluginId}] 旧缓存删除失败（不影响本次）：{stale} —— {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            Logger.Log(LogLevel.Debug, $"[plugin:{pluginId}] 缓存目录扫描失败（不影响本次）：{cacheDirectory} —— {ex.Message}");
        }
    }

    /// <summary>诊断转 E130 文案；只列错误，路径用合成名（本来就没有绝对路径，仍做一次防御性清洗）。</summary>
    /// <param name="pluginId">插件 id，环形缓冲条目的归属。</param>
    /// <param name="compilation">已生成的编译。</param>
    /// <param name="token">取消标记。</param>
    /// <param name="errorText">错误文案，无错误时为 null。</param>
    /// <param name="entries">四件套条目，无错误时为空表。</param>
    /// <returns>有错误则真。</returns>
    private bool CollectDiagnostics(
        string pluginId,
        CSharpCompilation compilation,
        CancellationToken token,
        out string? errorText,
        out List<PluginDiagnostic> entries)
    {
        errorText = null;
        entries = new List<PluginDiagnostic>();
        var errors = compilation.GetDiagnostics(token)
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .OrderBy(static d => d.Location.SourceTree?.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static d => d.Location.SourceSpan.Start)
            .ToList();
        if (errors.Count == 0) return false;

        errorText = FormatDiagnostics(errors);
        entries = BuildDiagnosticEntries(pluginId, PluginErrors.CompileError, errors);
        return true;
    }

    /// <summary>生成器诊断分级处理：Warning 转日志（不阻断编译，作者仍要看见），Error 转 E130 文案。</summary>
    /// <remarks>Error 与 Warning 共用同一套格式化，位置就是作者文件与行，别另写一套。</remarks>
    /// <param name="pluginId">插件 id，用于日志前缀。</param>
    /// <param name="diagnostics">生成器返回的诊断。</param>
    /// <param name="errorText">错误文案。</param>
    /// <param name="entries">四件套条目。</param>
    /// <returns>有错误则真。</returns>
    private bool CollectGeneratorErrors(
        string pluginId,
        ImmutableArray<Diagnostic> diagnostics,
        out string? errorText,
        out List<PluginDiagnostic> entries)
    {
        errorText = null;
        entries = new List<PluginDiagnostic>();
        foreach (Diagnostic warning in diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Warning))
        {
            // 警告不阻断编译，但作者必须看得见（例如同一工厂键被两个类请求）
            Logger.Log(LogLevel.Warning, $"[plugin:{pluginId}] 生成器警告：{Sanitize(warning.ToString())}");
        }

        var errors = diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .OrderBy(static d => d.Location.SourceTree?.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static d => d.Location.SourceSpan.Start)
            .ToList();
        if (errors.Count == 0) return false;

        errorText = FormatDiagnostics(errors);
        entries = BuildDiagnosticEntries(pluginId, PluginErrors.CompileError, errors);
        return true;
    }

    /// <summary>把 Roslyn 诊断转成 <c>plugins errors</c> 要的四件套。</summary>
    /// <param name="pluginId">插件 id，条目的归属。</param>
    /// <param name="code">归到哪个错误码；编译诊断一律 E130。</param>
    /// <param name="diagnostics">已排序的诊断。</param>
    /// <returns>条目表，顺序与入参一致。</returns>
    private List<PluginDiagnostic> BuildDiagnosticEntries(string pluginId, string code, IEnumerable<Diagnostic> diagnostics)
    {
        var entries = new List<PluginDiagnostic>();
        foreach (Diagnostic diagnostic in diagnostics)
        {
            entries.Add(BuildDiagnosticEntry(pluginId, code, diagnostic));
        }

        return entries;
    }

    /// <summary>单条诊断 → 码 / 包内路径:行:列 / 源码行 / 脱字符。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="code">错误码。</param>
    /// <param name="diagnostic">Roslyn 诊断。</param>
    /// <remarks>
    /// 位置使用带 <c>Plugin/</c> 前缀的合成路径，行号与列号从 1 起。
    /// 取不到源码的条目只留错误码与说明。
    /// </remarks>
    private PluginDiagnostic BuildDiagnosticEntry(string pluginId, string code, Diagnostic diagnostic)
    {
        string location = string.Empty;
        string sourceLine = string.Empty;
        int column = 0;

        Location spot = diagnostic.Location;
        if (spot.IsInSource && spot.SourceTree is not null)
        {
            Microsoft.CodeAnalysis.Text.LinePositionSpan span = spot.GetLineSpan().Span;
            string file = spot.SourceTree.FilePath;
            if (file.Length > 0)
            {
                location = $"{PackageRootPrefix}{Sanitize(file)}:{span.Start.Line + 1}:{span.Start.Character + 1}";
            }

            Microsoft.CodeAnalysis.Text.SourceText text = spot.SourceTree.GetText();
            if (span.Start.Line >= 0 && span.Start.Line < text.Lines.Count)
            {
                sourceLine = text.Lines[span.Start.Line].ToString().TrimEnd();
                column = Math.Max(0, Math.Min(span.Start.Character, sourceLine.Length));
            }
        }

        return new PluginDiagnostic
        {
            PluginId = pluginId,
            Code = code,
            Location = location,
            SourceLine = sourceLine,
            Column = column,
            Message = Sanitize(diagnostic.Id + " " + diagnostic.GetMessage()),
        };
    }

    /// <summary>诊断路径的根前缀，例如 <c>Plugin/welcome.zip!src/…</c>。</summary>
    private const string PackageRootPrefix = "Plugin/";

    /// <summary>把诊断列表拼成多行文案：文件(行,列) + 错误码 + 源码行 + 脱字符；超过上限折叠计数。</summary>
    /// <param name="diagnostics">已排序的诊断。</param>
    /// <returns>中文文案。</returns>
    /// <remarks>
    /// 方案 §十五 第 4 条要求「E130 + 文件:行:列 + 源码行 + 脱字符」，所以每条诊断都要带出出错那一行原文，
    /// 并在列位置下方补 <c>^</c>。Roslyn 自带的 <c>Diagnostic.ToString()</c> 只有路径与行列，不满足这条。
    /// </remarks>
    private string FormatDiagnostics(IEnumerable<Diagnostic> diagnostics)
    {
        var lines = new List<string>();
        int total = 0; // 错误总数，超过展示上限时给计数
        foreach (Diagnostic diagnostic in diagnostics)
        {
            total++;
            if (lines.Count >= MaxDiagnosticsShown) continue;
            lines.Add(Sanitize(diagnostic.ToString()));
            AppendSourceLine(lines, diagnostic);
        }

        if (total > lines.Count)
        {
            lines.Add($"…另有 {total - lines.Count} 条错误未列出");
        }

        return string.Join('\n', lines);
    }

    /// <summary>补出诊断所在源码行与列位置下的脱字符；取不到源码时静默跳过。</summary>
    /// <param name="lines">已拼好的文案行。</param>
    /// <param name="diagnostic">诊断。</param>
    /// <remarks>
    /// 脱字符对齐按字符数算，制表符按一个字符计：宿主日志是纯文本终端，不做等宽补白。
    /// </remarks>
    private static void AppendSourceLine(List<string> lines, Diagnostic diagnostic)
    {
        Location location = diagnostic.Location;
        if (location.IsInSource == false || location.SourceTree is null)
        {
            return;
        }

        Microsoft.CodeAnalysis.Text.SourceText text = location.SourceTree.GetText();
        Microsoft.CodeAnalysis.Text.LinePositionSpan span = location.GetLineSpan().Span;
        int lineIndex = span.Start.Line;
        if (lineIndex < 0 || lineIndex >= text.Lines.Count)
        {
            return;
        }

        string sourceLine = text.Lines[lineIndex].ToString();
        if (sourceLine.Length == 0)
        {
            return;
        }

        lines.Add("  " + sourceLine.TrimEnd());
        int column = Math.Max(0, Math.Min(span.Start.Character, sourceLine.Length));
        lines.Add("  " + new string(' ', column) + "^");
    }

    /// <summary>防御性清洗：万一某个诊断带出本机目录，替换成占位符。</summary>
    private string Sanitize(string text) => text.Replace(_pluginRoot, "<plugins>", StringComparison.OrdinalIgnoreCase);

    /// <summary>语法树路径：zip 形态 "<id>.zip!<包内路径>"，目录形态 "<id>/!<包内路径>"。</summary>
    private static string SyntheticPath(string pluginId, PluginSourceKind kind, string relativePath)
    {
        return kind == PluginSourceKind.Zip
            ? pluginId + ".zip!" + relativePath
            : pluginId + "/!" + relativePath;
    }

    /// <summary>
    /// 把注入的契约源码收敛到它自己声明的导出命名空间：只留 <c>[assembly: Export("Ns")]</c> 点名的命名空间成员。
    /// </summary>
    /// <param name="declText">注入的契约源码（上游已剥掉标记本身）。</param>
    /// <returns>收敛后的源码；整份都不在导出面时返回 null，表示这棵注入树应当跳过。</returns>
    /// <remarks>
    /// 按语法节点重建而不是字符串删行：删行会连带删掉花括号、把后续代码块结构改坏，而 Roslyn 只认语法形状。
    /// 顶层 using 保留（它们在 <see cref="CompilationUnitSyntax.Usings"/> 里，不受成员裁剪影响），
    /// 所以消费者源码里的 <c>using QqBot;</c> 能解析到注入树里的类型。
    /// </remarks>
    internal static string? FilterForExport(string declText)
    {
        if (string.IsNullOrWhiteSpace(declText))
        {
            return null;
        }

        CompilationUnitSyntax root = CSharpSyntaxTree.ParseText(declText, ParseOptions).GetCompilationUnitRoot();
        IReadOnlyList<ExportMarker> markers = DeclContract.ParseExportMarkers(root, SyntheticPath("decl", PluginSourceKind.Zip, "decl.cs"), out _);
        if (markers.Count == 0)
        {
            return declText; // 上游没剥干净标记时按原样注入，形态问题由门 4 报 E122/E160，不在这里改判
        }

        var exported = new List<string>(markers.Count); // 标记点名的命名空间
        foreach (ExportMarker marker in markers)
        {
            if (!exported.Contains(marker.Namespace))
            {
                exported.Add(marker.Namespace);
            }
        }

        CompilationUnitSyntax stripped = DeclContract.StripExportAttributes(root);
        var kept = new List<MemberDeclarationSyntax>(stripped.Members.Count);
        foreach (MemberDeclarationSyntax member in stripped.Members)
        {
            if (IsExportedNamespace(member, exported))
            {
                kept.Add(member);
            }
        }

        if (kept.Count == 0)
        {
            return null;
        }

        return stripped.WithMembers(SyntaxFactory.List(kept)).ToFullString();
    }

    /// <summary>成员是否落在导出命名空间里；只有命名空间声明算容器，其它顶层成员一律丢弃。</summary>
    /// <param name="member">顶层成员。</param>
    /// <param name="exported">标记点名的命名空间集合。</param>
    /// <returns>落在导出面为 true。</returns>
    private static bool IsExportedNamespace(MemberDeclarationSyntax member, IReadOnlyList<string> exported)
    {
        string? space = member switch
        {
            FileScopedNamespaceDeclarationSyntax fileScoped => fileScoped.Name.ToString(),
            NamespaceDeclarationSyntax blockScoped => blockScoped.Name.ToString(),
            _ => null
        };

        if (space is null)
        {
            return false;
        }

        foreach (string candidate in exported)
        {
            // 导出单位是命名空间，声明同名前缀下的子命名空间不在导出面里
            if (string.Equals(candidate, space, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>失败统一出口：写一行 Error 日志，并把失败进环形缓冲（<c>plugins errors</c> 只读那里）。</summary>
    /// <param name="pluginId">插件 id；为空时前缀退化成 [plugin]。</param>
    /// <param name="code">E1xx 错误码。</param>
    /// <param name="detail">中文说明。</param>
    /// <param name="entries">能拆出源码位置的条目；给空则只记码与说明。</param>
    internal static void LogFailure(string pluginId, string code, string detail, IReadOnlyList<PluginDiagnostic>? entries = null)
    {
        string prefix = string.IsNullOrEmpty(pluginId) ? "[plugin]" : $"[plugin:{pluginId}]";
        Logger.Log(LogLevel.Error, LogLine.Single($"{prefix} 编译失败 {code}：{detail}"));

        if (entries is { Count: > 0 })
        {
            PluginDiagnostics.Record(entries);
            return;
        }

        PluginDiagnostics.Record(pluginId, code, detail);
    }

    private PluginCompileResult Fail(
        string pluginId,
        string errorCode,
        string detail,
        System.Diagnostics.Stopwatch stopwatch,
        IReadOnlyList<PluginDiagnostic>? entries = null)
    {
        LogFailure(pluginId, errorCode, detail, entries);
        return new PluginCompileResult
        {
            Success = false,
            ErrorCode = errorCode,
            Detail = detail,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
        };
    }

    /// <summary>契约程序集引用的解析结果：失败时引用为 null，原因写进 FailureDetail。</summary>
    private readonly record struct ContractReferenceResult(MetadataReference? Reference, string? FailureDetail, string Fingerprint);

    private static string ResolveTempDirectory(string pluginRoot) =>
        Path.GetFullPath(Path.Combine(pluginRoot, "..", "Temp"));

    /// <summary>
    /// 把契约程序集落到 Temp/.tools 并建引用。目录只读时回落宿主目录；两处都不可用只回原因不抛，
    /// 由调用方折成 E130——插件系统其余部分还要能用，不能因为缓存目录不可写就整体瘫痪。
    /// </summary>
    private static ContractReferenceResult EnsureContractReference(string pluginRoot)
    {
        string sourcePath = Path.Combine(AppContext.BaseDirectory, ContractFileName);
        string preferredDirectory = Path.Combine(ResolveTempDirectory(pluginRoot), ".tools");
        if (TryStageContract(sourcePath, preferredDirectory, out string? preferredDetail,
            out MetadataReference? preferredReference, out string preferredFingerprint))
        {
            return new ContractReferenceResult(preferredReference, null, preferredFingerprint);
        }

        Logger.Log(LogLevel.Warning, $"[plugin] Temp/.tools 不可写，改用宿主目录：{preferredDetail}");
        if (TryStageContract(sourcePath, AppContext.BaseDirectory, out string? fallbackDetail,
            out MetadataReference? fallbackReference, out string fallbackFingerprint))
        {
            return new ContractReferenceResult(fallbackReference, null, fallbackFingerprint);
        }

        string detail = $"契约程序集不可用：Temp/.tools（{preferredDetail}）；宿主目录（{fallbackDetail}）";
        Logger.Log(LogLevel.Error, $"[plugin] {detail}");
        string fingerprint = preferredFingerprint.StartsWith("unreadable:", StringComparison.Ordinal)
            ? preferredFingerprint : fallbackFingerprint;
        return new ContractReferenceResult(null, detail, fingerprint);
    }

    /// <summary>在一个目录里落地契约程序集并建引用；失败回原因而不是抛。</summary>
    private static bool TryStageContract(string sourcePath, string directory, out string? failureDetail,
        out MetadataReference? reference, out string fingerprint)
    {
        failureDetail = null;
        reference = null;
        fingerprint = "missing";
        string targetPath = Path.Combine(directory, Path.GetFileName(sourcePath));

        try
        {
            Directory.CreateDirectory(directory);
            bool needCopy = File.Exists(sourcePath)
                && (!File.Exists(targetPath) || !HasSameBytes(sourcePath, targetPath)); // 宿主副本缺失时仍可使用已落地的契约
            if (needCopy)
            {
                // 不同编译器可并发重铺同一契约，临时文件必须独占。
                string staging = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(sourcePath, staging, overwrite: true);
                    File.Move(staging, targetPath, overwrite: true);
                }
                finally
                {
                    try
                    {
                        File.Delete(staging);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Logger.Log(LogLevel.Warning, $"[plugin] 契约临时文件清理失败，请手动删除：{staging} —— {ex.Message}");
                    }
                }
                Logger.Log(LogLevel.Info, $"[plugin] 契约程序集就位：{sourcePath} → {targetPath}（版本 {ReadVersion(targetPath)}）");
            }
            else
            {
                Logger.Log(LogLevel.Debug, $"[plugin] 契约程序集已就位：{targetPath}（版本 {ReadVersion(targetPath)}）");
            }

            // 引用只认字节：落在磁盘上的那份可能被别的进程改写，也不该让编译依赖文件句柄寿命
            byte[] bytes = File.ReadAllBytes(targetPath);
            fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
            reference = MetadataReference.CreateFromImage(bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fingerprint = ex is FileNotFoundException or DirectoryNotFoundException
                ? "missing" : "unreadable:" + HostVersion;
            failureDetail = $"{targetPath} —— {ex.Message}";
            return false;
        }
    }

    /// <summary>比较契约字节，避免同版本重建后复用旧副本。</summary>
    private static bool HasSameBytes(string sourcePath, string targetPath)
    {
        if (new FileInfo(sourcePath).Length != new FileInfo(targetPath).Length) return false;
        using FileStream source = File.OpenRead(sourcePath);
        using FileStream target = File.OpenRead(targetPath);
        return SHA256.HashData(source).AsSpan().SequenceEqual(SHA256.HashData(target));
    }

    private static string ReadVersion(string path)
    {
        try
        {
            return System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion ?? string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>框架引用集；TPA 减去宿主与契约程序集（PluginLoadContext.IsHostAssembly）。</summary>
    private sealed class FrameworkReferenceSet
    {
        /// <summary>构造引用集。</summary>
        /// <param name="items">可用的元数据引用。</param>
        /// <param name="missing">点名出来的缺失项。</param>
        internal FrameworkReferenceSet(IReadOnlyList<MetadataReference> items, IReadOnlyList<string> missing)
        {
            Items = items;
            Missing = missing;
        }

        /// <summary>可用的元数据引用。</summary>
        internal IReadOnlyList<MetadataReference> Items { get; }

        /// <summary>点名出来的缺失项。</summary>
        internal IReadOnlyList<string> Missing { get; }
    }

    /// <summary>
    /// 建框架引用集：同版本 lib 或 TPA 减去宿主与契约程序集（PluginLoadContext.IsHostAssembly）。
    /// </summary>
    /// <returns>引用集；lib 与 TPA 均不可用时 Items 为空、Missing 点名原因。</returns>
    /// <remarks>
    /// TPA 保留完整运行时能力；通过 PluginLoadContext.IsHostAssembly 排除宿主与契约程序集，
    /// 避免插件绑定宿主副本导致类型不一致。契约程序集由独立引用提供。
    /// 单文件发布的 TPA 为空，只能靠 lib；lib 版本不符时先告警，仍用 lib 保住编译能力。
    /// </remarks>
    private static FrameworkReferenceSet BuildFrameworkReferences()
    {
        Interlocked.Increment(ref _frameworkSetBuilds);

        var items = new List<MetadataReference>();
        var missing = new List<string>();

        // 单文件发布的 TPA 为空，只能靠发布流程解包到 lib/ 的框架程序集。
        // lib 版本不符时先尝试全量 TPA；TPA 不可用时仍用 lib 保住编译能力。
        string libDirectory = Path.Combine(AppContext.BaseDirectory, "lib");
        string libVersion = string.Empty;
        Version hostVersion = Environment.Version;
        bool useLib = false;
        if (Directory.Exists(libDirectory))
        {
            libVersion = ReadVersion(Path.Combine(libDirectory, "System.Runtime.dll"));
            // 补丁版本可共享框架引用；跨主次版本可能绑定宿主不存在的程序集版本。
            useLib = Version.TryParse(libVersion, out Version? runtimeVersion)
                && runtimeVersion.Major == hostVersion.Major && runtimeVersion.Minor == hostVersion.Minor;
            if (!useLib)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] lib/ 与宿主运行时不符（lib={(libVersion.Length == 0 ? "未知" : libVersion)}，宿主={hostVersion}），本次回落全量 TPA：{libDirectory}");
            }
        }

        string[] libPaths = Directory.Exists(libDirectory)
            ? Directory.GetFiles(libDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            : Array.Empty<string>();
        void AddLibReferences()
        {
            foreach (string libPath in libPaths)
            {
                if (PluginLoadContext.IsHostAssembly(Path.GetFileNameWithoutExtension(libPath))) continue;
                try
                {
                    items.Add(MetadataReference.CreateFromImage(File.ReadAllBytes(libPath)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
                {
                    missing.Add(libPath);
                    Logger.Log(LogLevel.Warning, $"[plugin] 框架程序集不可用，已跳过：{libPath} —— {ex.Message}");
                }
            }

            if (missing.Count > 0)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] 框架引用集缺以下项，已跳过：{string.Join("、", missing)}");
            }

            Logger.Log(LogLevel.Debug, $"[plugin] 框架引用集就绪：{items.Count} 项（lib 目录，共 {libPaths.Length} 条）");
        }

        if (useLib && libPaths.Length > 0)
        {
            AddLibReferences();
            return new FrameworkReferenceSet(items, missing);
        }

        string tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty;
        if (tpa.Length == 0) missing.Add("TRUSTED_PLATFORM_ASSEMBLIES");
        string[] paths = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string path in paths)
        {
            if (PluginLoadContext.IsHostAssembly(Path.GetFileNameWithoutExtension(path))) continue;
            try
            {
                if (File.Exists(path))
                {
                    // 全量 TPA 走字节而不是 CreateFromFile：180 个程序集的文件句柄没必要一直挂着
                    items.Add(MetadataReference.CreateFromImage(File.ReadAllBytes(path)));
                }
                else
                {
                    missing.Add(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                // 单个程序集读不了不该让整包编译失败，点名后跳过；真缺了会在编译诊断里以 CS0246/CS0012 现形
                missing.Add(path);
                Logger.Log(LogLevel.Warning, $"[plugin] 框架程序集不可用，已跳过：{path} —— {ex.Message}");
            }
        }

        if (items.Count == 0)
        {
            if (libPaths.Length > 0)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] 单文件发布拿不到 TPA，lib/ 与宿主运行时不符（lib={(libVersion.Length == 0 ? "未知" : libVersion)}，宿主={hostVersion}），改用 lib 继续编译；插件运行期可能报 E163，请把 lib/ 换成与宿主同版本的框架程序集：{libDirectory}");
                AddLibReferences();
                return new FrameworkReferenceSet(items, missing);
            }

            Logger.Log(LogLevel.Warning, "[plugin] 框架引用集为空：未取得 TPA；检查 lib/ 是否完整并与宿主运行时同版本");
        }

        if (missing.Count > 0)
        {
            // 缺项必须点名，不能只说「少了几项」
            Logger.Log(LogLevel.Warning, $"[plugin] 框架引用集缺以下项，已跳过：{string.Join("、", missing)}");
        }

        Logger.Log(LogLevel.Debug, $"[plugin] 框架引用集就绪：{items.Count} 项（全量 TPA，共 {paths.Length} 条）");
        return new FrameworkReferenceSet(items, missing);
    }

    /// <summary>源码里出现 Main 或顶层语句就是可执行程序形态，插件不许这样写。</summary>
    private static bool HasProgramShape(IReadOnlyList<SyntaxTree> trees, out string? detail)
    {
        for (int i = 0; i < trees.Count; i++)
        {
            string path = trees[i].FilePath;
            CompilationUnitSyntax root = (CompilationUnitSyntax)trees[i].GetRoot();
            foreach (MemberDeclarationSyntax member in root.Members)
            {
                if (member is GlobalStatementSyntax)
                {
                    detail = $"插件源码不允许顶层语句（{path}）；入口请写成实现 IZxmPlugin 的类";
                    return true;
                }
            }

            foreach (MethodDeclarationSyntax method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (method.Identifier.ValueText == "Main" && method.Modifiers.Any(SyntaxKind.StaticKeyword))
                {
                    detail = $"插件源码不允许 Main 方法（{path}）；入口请写成实现 IZxmPlugin 的类";
                    return true;
                }
            }
        }

        detail = null;
        return false;
    }
}

/// <summary>入口发现的结论：失败带 E14x，成功带入口类型与「未 sealed 无标记」标记。</summary>
internal sealed class PluginEntryResult
{
    /// <summary>是否找到了唯一可实例化的入口。</summary>
    internal bool Success { get; init; }

    /// <summary>失败时的错误码 E141 / E142 / E143 / E144。</summary>
    internal string? ErrorCode { get; init; }

    /// <summary>失败时的中文说明。</summary>
    internal string? Detail { get; init; }

    /// <summary>成功时的入口类型，交给装配上下文实例化。</summary>
    internal Type? EntryType { get; init; }

    /// <summary>入口类未 sealed 且没有 [ZxmPlugin]：只记 warn，不影响加载。</summary>
    internal bool WarnUnsealed { get; init; }

    /// <summary>造一个失败结论，并统一写一行 Error 日志。</summary>
    /// <param name="pluginId">插件 id；空串时前缀退化成 [plugin]。</param>
    /// <param name="errorCode">E14x 错误码。</param>
    /// <param name="detail">中文说明。</param>
    internal static PluginEntryResult Fail(string pluginId, string errorCode, string detail)
    {
        PluginCompiler.LogFailure(pluginId, errorCode, detail);
        return new() { Success = false, ErrorCode = errorCode, Detail = detail };
    }
}

/// <summary>
/// 入口发现（§5 T8）：一个包里必须正好一个 IZxmPlugin 实现，且能公开无参实例化。
/// </summary>
internal static class PluginEntryDiscovery
{
    /// <summary>从编译产物里找入口；判定顺序 E141 → E142 → E144 → E143。</summary>
    /// <param name="assembly">编译产物所在的程序集。</param>
    /// <param name="pluginId">插件 id，用于日志；空串时前缀退化成 [plugin]。</param>
    /// <returns>入口结论；失败带错误码与中文说明。</returns>
    internal static PluginEntryResult Discover(Assembly assembly, string pluginId)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(pluginId);

        Type[] types = ReadTypes(assembly);
        var entries = new List<Type>(2);
        for (int i = 0; i < types.Length; i++)
        {
            Type type = types[i];
            if (type.IsClass && !type.IsAbstract && typeof(IZxmPlugin).IsAssignableFrom(type))
            {
                entries.Add(type);
            }
        }

        if (entries.Count == 0)
        {
            return PluginEntryResult.Fail(pluginId, PluginErrors.EntryMissing,
                "找不到插件入口：没有任何类实现 IZxmPlugin");
        }

        if (entries.Count > 1)
        {
            string names = string.Join("、", entries.Select(t => t.FullName).OrderBy(n => n, StringComparer.Ordinal));
            return PluginEntryResult.Fail(pluginId, PluginErrors.EntryMultiple,
                $"插件入口不唯一：{names}；一个包只允许一个 IZxmPlugin 实现");
        }

        Type entry = entries[0];

        if (!entry.IsPublic || entry.GetConstructor(Type.EmptyTypes) is null)
        {
            return PluginEntryResult.Fail(pluginId, PluginErrors.EntryNotConstructible,
                $"插件入口不可实例化：{entry.FullName} 没有公开无参构造");
        }

        bool warnUnsealed = !entry.IsSealed && entry.GetCustomAttribute<ZxmPluginAttribute>() is null;
        string prefix = string.IsNullOrEmpty(pluginId) ? "[plugin]" : $"[plugin:{pluginId}]";
        if (warnUnsealed)
        {
            // 只 warn：未 sealed 也能跑，只是宿主无法假定不会被继承出第二个入口
            Logger.Log(LogLevel.Warning,
                $"{prefix} 入口 {entry.FullName} 未 sealed 且没有 [ZxmPlugin] 标记，仍按入口加载");
        }

        Logger.Log(LogLevel.Info, $"{prefix} 入口就绪：{entry.FullName}");
        return new PluginEntryResult { Success = true, EntryType = entry, WarnUnsealed = warnUnsealed };
    }

    /// <summary>取全部类型；缺依赖时尽力取已载入的部分，不把整包判死在这里。</summary>
    internal static Type[] ReadTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null).Select(t => t!).ToArray();
        }
    }
}
