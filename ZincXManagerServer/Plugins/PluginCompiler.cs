using System; // 提供 StringComparison、StringComparer、ArgumentException
using System.Collections.Generic; // 提供 List、IReadOnlyList
using System.Collections.Immutable; // 提供 ImmutableArray
using System.IO; // 提供 File、MemoryStream、Path、Directory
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
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel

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
/// <para>十步顺序固定（§4.8）：限额 → 通道 → 哈希 → 缓存 → 语法树 → 诊断 → 禁用 API → Emit → 写缓存 → 返回字节。</para>
/// <para>本类不判断包该不该加载，也不实例化插件。</para>
/// </summary>
internal sealed class PluginCompiler
{
    /// <summary>编译放宽：v1 只认源码通道，语言版本跟随运行时。</summary>
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Default, DocumentationMode.None, SourceCodeKind.Regular);

    /// <summary>框架引用集只建一次；每次新建 MetadataReference 约 300 ms，复用约 30 ms。</summary>
    private static readonly Lazy<FrameworkReferenceSet> FrameworkReferences =
        new(BuildFrameworkReferences, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>编译超时上限。</summary>
    /// <summary>单次编译的取消上限；用例可注入更短的值验证超时路径。</summary>
    internal TimeSpan CompileTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private static int _frameworkSetBuilds; // 引用集真实构建次数，用例据此证明 Lazy 只建一次

    /// <summary>框架引用集构建次数；Lazy 生效时全程只增一次。</summary>
    internal static int FrameworkSetBuilds => Volatile.Read(ref _frameworkSetBuilds);

    /// <summary>框架引用集条目；跨编译是同一批实例。</summary>
    internal static IReadOnlyList<MetadataReference> FrameworkReferenceItems => FrameworkReferences.Value.Items;

    /// <summary>单包源码总行数上限。</summary>
    internal const int MaxSourceLines = 20000;

    /// <summary>诊断文案最多列几条，超出的折叠成计数。</summary>
    private const int MaxDiagnosticsShown = 5;

    private readonly string _pluginRoot; // plugins 根目录，工具的所在处
    private readonly Lazy<ContractReferenceResult> _contractReference; // 契约程序集引用，首次编译时落地

    /// <summary>建立编译器。</summary>
    /// <param name="pluginRoot">plugins 根目录绝对路径。</param>
    internal PluginCompiler(string pluginRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginRoot);
        _pluginRoot = pluginRoot;
        _contractReference = new(() => EnsureContractReference(pluginRoot), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>plugins 根目录。</summary>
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
    internal PluginCompileResult Compile(
        PluginManifest manifest,
        PluginSource source,
        string manifestPath,
        IReadOnlyList<string> injectedDecls,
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

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CompileTimeout);
        CancellationToken token = timeout.Token;

        try
        {
            // 第 1 步：限额。条目数、单文件、总字节在 PluginSource 打开时已卡，这里只剩行数
            if (!CollectSources(manifest, source, manifestPath, out List<(string Path, string Text)> files, out PluginCompileResult? limitFailure))
            {
                return limitFailure!;
            }

            // 第 2 步：通道混用。清单声明了 .dll 就是预编译通道，与源码通道不可混
            if (IsChannelMixed(manifest, out string? channelDetail))
            {
                return Fail(manifest.Id, PluginErrors.CompileChannelMixed, channelDetail!, stopwatch);
            }

            // 第 3 步：源码哈希
            string sourceHash = ComputeSourceHash(manifest, source, manifestPath, files, injectedDecls);
            token.ThrowIfCancellationRequested();

            // 第 4 步：查缓存
            string cacheDirectory = Path.Combine(_pluginRoot, ".cache");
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
            try
            {
                foreach ((string path, string text) in files)
                {
                    token.ThrowIfCancellationRequested();
                    trees.Add(CSharpSyntaxTree.ParseText(text, ParseOptions, SyntheticPath(manifest.Id, source.Kind, path), Encoding.UTF8, token));
                }

                foreach (string decl in injectedDecls)
                {
                    token.ThrowIfCancellationRequested();
                    trees.Add(CSharpSyntaxTree.ParseText(decl, ParseOptions, SyntheticPath(manifest.Id, source.Kind, "decl.cs"), Encoding.UTF8, token));
                }
            }
            catch (OperationCanceledException)
            {
                return Fail(manifest.Id, PluginErrors.CompileTimeout, $"编译超过 {CompileTimeout.TotalSeconds:0} 秒未完成", stopwatch);
            }

            // 第 5.1 步：前置 decl 的命名空间转成 global using
            // 每棵语法树是独立编译单元，普通 using 不跨树，单独塞一棵树等于没写
            if (BuildGlobalUsings(manifest.Id, source.Kind, injectedDecls) is SyntaxTree usingsTree)
            {
                trees.Add(usingsTree);
            }

            // 第 5.5 步：程序形态。有 Main 或顶层语句说明写成了可执行程序，中文文案直接报原因
            if (HasProgramShape(trees, out string? shapeDetail))
            {
                return Fail(manifest.Id, PluginErrors.EntryNotConstructible, shapeDetail!, stopwatch);
            }

            // 第 6 步：建编译并取诊断
            ContractReferenceResult contractResult = _contractReference.Value;
            if (contractResult.Reference is null)
            {
                return Fail(manifest.Id, PluginErrors.CompileError, contractResult.FailureDetail ?? "契约程序集不可用，无法编译插件", stopwatch);
            }

            MetadataReference contract = contractResult.Reference;

            var references = new List<MetadataReference>(FrameworkReferences.Value.Items.Count + 1);
            references.AddRange(FrameworkReferences.Value.Items);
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
            if (CollectGeneratorErrors(manifest.Id, generatorDiagnostics, out string? generatorError))
            {
                return Fail(manifest.Id, PluginErrors.CompileError, generatorError!, stopwatch);
            }

            compilation = (CSharpCompilation)generatedCompilation;

            if (CollectDiagnostics(compilation, token, out string? errorText))
            {
                return Fail(manifest.Id, PluginErrors.CompileError, errorText!, stopwatch);
            }

            // 第 7 步：禁用 API 扫描（T10 接 BannedApi.cs，当前恒为 null）
            if (ScanBannedApis(compilation, token) is string banned)
            {
                return Fail(manifest.Id, PluginErrors.BannedReflection, banned, stopwatch);
            }

            // 第 8 步：Emit 到内存
            byte[] assemblyBytes;
            try
            {
                using var output = new MemoryStream();
                var emit = compilation.Emit(output, cancellationToken: token);
                if (!emit.Success)
                {
                    string text = FormatDiagnostics(emit.Diagnostics);
                    return Fail(manifest.Id, PluginErrors.CompileError, text, stopwatch);
                }

                assemblyBytes = output.ToArray();
            }
            catch (OperationCanceledException)
            {
                return Fail(manifest.Id, PluginErrors.CompileTimeout, $"编译超过 {CompileTimeout.TotalSeconds:0} 秒未完成", stopwatch);
            }

            // 第 9 步：写缓存；失败不致命，只警告
            WriteCache(cacheDirectory, cachePath, assemblyBytes);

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
            return Fail(manifest.Id, PluginErrors.CompileTimeout, $"编译超过 {CompileTimeout.TotalSeconds:0} 秒未完成", stopwatch);
        }
    }

    /// <summary>按清单收集源码文本，并卡总行数。</summary>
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
        int totalLines = 0; // 所有 .cs 行数之和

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
                    Detail = $"清单里声明的 {entry.Path} 不在包内",
                    ElapsedMilliseconds = 0
                };
                return false;
            }

            files.Add((entry.Path, text));
            totalLines += CountLines(text);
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

        if (totalLines > MaxSourceLines)
        {
            string detail = $"源码总行数 {totalLines} 超过上限 {MaxSourceLines}";
            LogFailure(manifest.Id, PluginErrors.CompileTooManyLines, detail);
            failure = new PluginCompileResult
            {
                Success = false,
                ErrorCode = PluginErrors.CompileTooManyLines,
                Detail = detail,
                ElapsedMilliseconds = 0
            };
            return false;
        }

        return true;
    }

    /// <summary>清单声明了 .dll 就属于预编译通道，与源码通道不可混用。</summary>
    private static bool IsChannelMixed(PluginManifest manifest, out string? detail)
    {
        detail = null;
        bool hasSource = false; // 有 .cs
        bool hasBinary = false; // 有 .dll
        foreach (PluginFileEntry entry in manifest.Files)
        {
            if (entry.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) hasSource = true;
            if (entry.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) hasBinary = true;
        }

        if (hasSource && hasBinary)
        {
            detail = "包里同时有源码与预编译程序集，v1 只支持源码通道";
            return true;
        }

        if (hasBinary && !hasSource)
        {
            detail = "预编译程序集通道尚未开放，请提供 .cs 源码";
            return true;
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
        IReadOnlyList<string> injectedDecls)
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

        builder.Append("--manifest--\n");
        builder.Append(source.ReadText(manifestPath) ?? string.Empty).Append('\n');
        // 宿主 loader 契约版本；宿主语义变化时缓存必须全失效。T9 复核。
        builder.Append("--loader--\n").Append(PluginGate.LoaderVersion).Append('\n');
        builder.Append("--compiler--\n").Append(CompilerVersion).Append('\n');

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(digest);
    }

    /// <summary>Roslyn 编译器包版本，参与哈希：升级编译器必须让缓存失效。</summary>
    private static string CompilerVersion => typeof(CSharpCompilation).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static bool TryReadCache(string cachePath, out byte[]? bytes)
    {
        bytes = null;
        try
        {
            if (!File.Exists(cachePath)) return false;
            bytes = File.ReadAllBytes(cachePath);
            return bytes.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存读不动就当没命中，重新编译
            return false;
        }
    }

    private void WriteCache(string cacheDirectory, string cachePath, byte[] assemblyBytes)
    {
        try
        {
            Directory.CreateDirectory(cacheDirectory);
            File.WriteAllBytes(cachePath, assemblyBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存只是加速手段，写不进去不影响本次结果
            Logger.Log(LogLevel.Warning, $"[plugin] 编译缓存写入失败（不影响加载）：{cachePath} —— {ex.Message}");
        }
    }

    /// <summary>诊断转 E130 文案；只列错误，路径用合成名（本来就没有绝对路径，仍做一次防御性清洗）。</summary>
    private bool CollectDiagnostics(CSharpCompilation compilation, CancellationToken token, out string? errorText)
    {
        errorText = null;
        var errors = compilation.GetDiagnostics(token)
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .OrderBy(static d => d.Location.SourceTree?.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static d => d.Location.SourceSpan.Start)
            .ToList();
        if (errors.Count == 0) return false;

        errorText = FormatDiagnostics(errors);
        return true;
    }

    /// <summary>生成器诊断分级处理：Warning 转日志（不阻断编译，作者仍要看见），Error 转 E130 文案。</summary>
    /// <remarks>Error 与 Warning 共用同一套格式化，位置就是作者文件与行，别另写一套。</remarks>
    /// <param name="pluginId">插件 id，用于日志前缀。</param>
    /// <param name="diagnostics">生成器返回的诊断。</param>
    /// <param name="errorText">错误文案。</param>
    /// <returns>有错误则真。</returns>
    private bool CollectGeneratorErrors(string pluginId, ImmutableArray<Diagnostic> diagnostics, out string? errorText)
    {
        errorText = null;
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
        return true;
    }

    /// <summary>把诊断列表拼成多行文案；超过上限折叠计数。</summary>
    /// <param name="diagnostics">已排序的诊断。</param>
    /// <returns>中文文案。</returns>
    private string FormatDiagnostics(IEnumerable<Diagnostic> diagnostics)
    {
        var lines = new List<string>();
        int total = 0; // 错误总数，超过展示上限时给计数
        foreach (Diagnostic diagnostic in diagnostics)
        {
            total++;
            if (lines.Count >= MaxDiagnosticsShown) continue;
            lines.Add(Sanitize(diagnostic.ToString()));
        }

        if (total > lines.Count)
        {
            lines.Add($"…另有 {total - lines.Count} 条错误未列出");
        }

        return string.Join('\n', lines);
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

    /// <summary>把注入 decl 里的 using 提成 global using；跨树可见性只能这么给。</summary>
    /// <param name="pluginId">插件 id，用于合成路径。</param>
    /// <param name="kind">包形态，决定合成路径前缀。</param>
    /// <param name="injectedDecls">注入的 decl 源码。</param>
    /// <returns>using 树；没有可转的 using 时返回 null。</returns>
    private static SyntaxTree? BuildGlobalUsings(string pluginId, PluginSourceKind kind,
        IReadOnlyList<string> injectedDecls)
    {
        var namespaces = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string decl in injectedDecls)
        {
            // decl 源码一般直接声明命名空间；作者的源码文件看不到它的类型，只能靠 global using 抬出来
            SyntaxNode declRoot = CSharpSyntaxTree.ParseText(decl, ParseOptions).GetRoot();
            foreach (FileScopedNamespaceDeclarationSyntax fileScoped in declRoot.DescendantNodes().OfType<FileScopedNamespaceDeclarationSyntax>())
            {
                namespaces.Add(fileScoped.Name.ToString());
            }

            foreach (NamespaceDeclarationSyntax blockScoped in declRoot.DescendantNodes().OfType<NamespaceDeclarationSyntax>())
            {
                namespaces.Add(blockScoped.Name.ToString());
            }

            foreach (string raw in decl.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length <= 7 || !line.StartsWith("using ", StringComparison.Ordinal) ||
                    !line.EndsWith(';'))
                {
                    continue;
                }

                // 别名与 static 导入不跨树等价，跳过
                if (line.StartsWith("using static ", StringComparison.Ordinal) || line.Contains('='))
                {
                    continue;
                }

                string space = line.Substring(6, line.Length - 7).Trim();
                if (space.Length > 0)
                {
                    namespaces.Add(space);
                }
            }
        }

        if (namespaces.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder(namespaces.Count * 24);
        foreach (string space in namespaces)
        {
            text.Append("global using ").Append(space).AppendLine(";");
        }

        return CSharpSyntaxTree.ParseText(text.ToString(), ParseOptions,
            SyntheticPath(pluginId, kind, "usings.cs"), Encoding.UTF8);
    }

    /// <summary>失败统一出口：写一行 Error 日志；插件 id 为空时前缀退化成 [plugin]。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="code">E1xx 错误码。</param>
    /// <param name="detail">中文说明。</param>
    internal static void LogFailure(string pluginId, string code, string detail)
    {
        string prefix = string.IsNullOrEmpty(pluginId) ? "[plugin]" : $"[plugin:{pluginId}]";
        Logger.Log(LogLevel.Error, $"{prefix} 编译失败 {code}：{detail}");
    }

    private PluginCompileResult Fail(string pluginId, string errorCode, string detail, System.Diagnostics.Stopwatch stopwatch)
    {
        LogFailure(pluginId, errorCode, detail);
        return new PluginCompileResult
        {
            Success = false,
            ErrorCode = errorCode,
            Detail = detail,
            ElapsedMilliseconds = stopwatch.ElapsedMilliseconds
        };
    }

    /// <summary>
    /// 禁用 API 扫描的接入点；T10 用 BannedApi.cs 补实现，当前一律放行。
    /// </summary>
    private static string? ScanBannedApis(CSharpCompilation compilation, CancellationToken token)
    {
        _ = compilation;
        _ = token;
        return null;
    }

    /// <summary>契约程序集引用的解析结果：失败时引用为 null，原因写进 FailureDetail。</summary>
    private readonly record struct ContractReferenceResult(MetadataReference? Reference, string? FailureDetail);

    /// <summary>
    /// 把契约程序集落到 plugins/.tools 并建引用。目录只读时回落宿主目录；两处都不可用只回原因不抛，
    /// 由调用方折成 E130——插件系统其余部分还要能用，不能因为缓存目录不可写就整体瘫痪。
    /// </summary>
    private static ContractReferenceResult EnsureContractReference(string pluginRoot)
    {
        const string ContractFileName = "ZincXManager.PluginApi.dll"; // 与 PluginLoadContext 的契约名一致
        string sourcePath = Path.Combine(AppContext.BaseDirectory, ContractFileName);
        if (!File.Exists(sourcePath))
        {
            string missing = $"宿主目录里找不到契约程序集：{sourcePath}";
            Logger.Log(LogLevel.Error, $"[plugin] 契约程序集不可用：{missing}");
            return new ContractReferenceResult(null, $"契约程序集不可用：{missing}");
        }

        string preferredDirectory = Path.Combine(pluginRoot, ".tools");
        if (TryStageContract(sourcePath, preferredDirectory, out string? preferredDetail, out MetadataReference? preferredReference))
        {
            return new ContractReferenceResult(preferredReference, null);
        }

        Logger.Log(LogLevel.Warning, $"[plugin] plugins/.tools 不可写，改用宿主目录：{preferredDetail}");
        if (TryStageContract(sourcePath, AppContext.BaseDirectory, out string? fallbackDetail, out MetadataReference? fallbackReference))
        {
            return new ContractReferenceResult(fallbackReference, null);
        }

        string detail = $"契约程序集不可用：plugins/.tools（{preferredDetail}）；宿主目录（{fallbackDetail}）";
        Logger.Log(LogLevel.Error, $"[plugin] {detail}");
        return new ContractReferenceResult(null, detail);
    }

    /// <summary>在一个目录里落地契约程序集并建引用；失败回原因而不是抛。</summary>
    private static bool TryStageContract(string sourcePath, string directory, out string? failureDetail, out MetadataReference? reference)
    {
        failureDetail = null;
        reference = null;
        string targetPath = Path.Combine(directory, Path.GetFileName(sourcePath));

        try
        {
            Directory.CreateDirectory(directory);
            bool needCopy = !File.Exists(targetPath) || !SameFileVersion(sourcePath, targetPath); // 目标缺失或版本不同都要覆盖
            if (needCopy)
            {
                // 先写临时文件再替换，避免半截文件被下一次加载
                string staging = targetPath + ".tmp";
                File.Copy(sourcePath, staging, overwrite: true);
                File.Move(staging, targetPath, overwrite: true);
                Logger.Log(LogLevel.Info, $"[plugin] 契约程序集就位：{sourcePath} → {targetPath}（版本 {ReadVersion(targetPath)}）");
            }
            else
            {
                Logger.Log(LogLevel.Debug, $"[plugin] 契约程序集已就位：{targetPath}（版本 {ReadVersion(targetPath)}）");
            }

            reference = MetadataReference.CreateFromFile(targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            failureDetail = $"{targetPath} —— {ex.Message}";
            return false;
        }
    }

    private static bool SameFileVersion(string sourcePath, string targetPath)
    {
        if (!File.Exists(sourcePath)) return false;
        return ReadVersion(sourcePath) == ReadVersion(targetPath);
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

    /// <summary>框架引用集；只从运行时目录取，ref pack 与 runtime 混用会 CS0518。</summary>
    private sealed class FrameworkReferenceSet
    {
        internal FrameworkReferenceSet(IReadOnlyList<MetadataReference> items, IReadOnlyList<string> missing)
        {
            Items = items;
            Missing = missing;
        }

        internal IReadOnlyList<MetadataReference> Items { get; }

        internal IReadOnlyList<string> Missing { get; }
    }

    private static FrameworkReferenceSet BuildFrameworkReferences()
    {
        Interlocked.Increment(ref _frameworkSetBuilds);

        // 规范写「13 框架 + 1 契约 = 14 项」，但逐字名单只列了 12 个框架名；按名单实现，契约由实例单独装
        string[] names =
        {
            "System.Runtime.dll",
            "System.Private.CoreLib.dll",
            "System.Collections.dll",
            "System.Collections.Immutable.dll",
            "System.Linq.dll",
            "System.Text.dll",
            "System.Text.Json.dll",
            "System.Text.RegularExpressions.dll",
            "System.Memory.dll",
            "System.Threading.dll",
            "System.Threading.Tasks.dll",
            "netstandard.dll"
        };

        string runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        var items = new List<MetadataReference>(names.Length);
        var missing = new List<string>();
        foreach (string name in names)
        {
            string path = Path.Combine(runtimeDirectory, name);
            if (File.Exists(path))
            {
                items.Add(MetadataReference.CreateFromFile(path));
            }
            else
            {
                missing.Add(name);
            }
        }

        if (missing.Count > 0)
        {
            // 缺项必须点名，不能只说「少了几项」
            Logger.Log(LogLevel.Warning,
                $"[plugin] 运行时目录缺以下框架程序集，已跳过：{string.Join("、", missing)}（目录 {runtimeDirectory}）");
        }

        Logger.Log(LogLevel.Debug, $"[plugin] 框架引用集就绪：{items.Count} 项（{runtimeDirectory}）");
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
    /// <param name="providesApi">清单里的 provides.api。</param>
    /// <param name="pluginId">插件 id，用于日志；空串时前缀退化成 [plugin]。</param>
    /// <returns>入口结论；失败带错误码与中文说明。</returns>
    internal static PluginEntryResult Discover(Assembly assembly, int providesApi, string pluginId)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(pluginId);

        Type[] types = ReadTypes(assembly);
        var entries = new List<Type>(2);
        var serviceTypes = new List<(Type Type, int Api)>(2);
        for (int i = 0; i < types.Length; i++)
        {
            Type type = types[i];
            if (type.IsClass && !type.IsAbstract && typeof(IZxmPlugin).IsAssignableFrom(type))
            {
                entries.Add(type);
            }

            if (type.GetCustomAttribute<ZxmServiceAttribute>() is ZxmServiceAttribute service)
            {
                serviceTypes.Add((type, service.Api));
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

        // 清单与源码声明必须先对齐，否则后面所有跨插件调用都建在错的 api 上
        for (int i = 0; i < serviceTypes.Count; i++)
        {
            (Type type, int api) = serviceTypes[i];
            if (api != providesApi)
            {
                return PluginEntryResult.Fail(pluginId, PluginErrors.ApiDrift,
                    $"api 声明漂移：{type.FullName} 的 [ZxmService] 写着 api {api}，清单 provides.api 为 {providesApi}");
            }
        }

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
    private static Type[] ReadTypes(Assembly assembly)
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
