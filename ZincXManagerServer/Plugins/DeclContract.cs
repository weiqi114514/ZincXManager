using System; // 提供 Array、StringComparison、StringSplitOptions
using System.Collections.Generic; // 提供 Dictionary、List、HashSet、IReadOnlyList
using System.Globalization; // 提供 CultureInfo
using System.Linq; // 提供 Any、OfType
using System.Text; // 提供 Encoding
using Microsoft.CodeAnalysis; // 提供 Diagnostic、DiagnosticSeverity、SyntaxTree
using Microsoft.CodeAnalysis.CSharp; // 提供 CSharpParseOptions、CSharpSyntaxTree、LanguageVersion、SyntaxKind
using Microsoft.CodeAnalysis.CSharp.Syntax; // 提供 CompilationUnitSyntax、各 DeclarationSyntax

namespace ZincXManagerServer.Plugins;

/// <summary>一份待扫描的源文件（路径只用于报错与注入定位，不进编译）。</summary>
internal sealed class DeclFile
{
    /// <summary>构造待扫描文件。</summary>
    internal DeclFile(string path, string text)
    {
        Path = path;
        Text = text;
    }

    /// <summary>相对包内路径。</summary>
    internal string Path { get; }

    /// <summary>源文本。</summary>
    internal string Text { get; }
}

/// <summary>一处 [assembly: Export("命名空间")] 标记。</summary>
internal sealed class ExportMarker
{
    /// <summary>构造导出标记。</summary>
    internal ExportMarker(string name, string path)
    {
        Namespace = name;
        Path = path;
    }

    /// <summary>标记里的命名空间全名，由作者逐字写出。</summary>
    internal string Namespace { get; }

    /// <summary>标记所在的包内路径，报错用。</summary>
    internal string Path { get; }
}

/// <summary>契约类型的形态：白名单里的四种。</summary>
internal enum ContractKind
{
    /// <summary>interface。</summary>
    Interface,

    /// <summary>enum。</summary>
    Enum,

    /// <summary>sealed class。</summary>
    DataClass,

    /// <summary>sealed record。</summary>
    DataRecord,

    /// <summary>delegate 声明。</summary>
    Delegate,
}

/// <summary>导出命名空间里声明的一个类型。</summary>
internal sealed class DeclType
{
    /// <summary>构造类型信息。</summary>
    /// <param name="name">类型名。</param>
    /// <param name="space">所在导出命名空间。</param>
    /// <param name="kind">契约形态。</param>
    internal DeclType(string name, string space, ContractKind kind)
    {
        Name = name;
        Namespace = space;
        Kind = kind;
    }

    /// <summary>类型名。</summary>
    internal string Name { get; }

    /// <summary>所在命名空间，空串表示全局。</summary>
    internal string Namespace { get; }

    /// <summary>契约形态。</summary>
    internal ContractKind Kind { get; }

    /// <summary>全名，形如 QqBot.IGreeter。</summary>
    internal string FullName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
}

/// <summary>一处违规：错误码加中文说明。</summary>
internal sealed class DeclViolation
{
    /// <summary>构造违规。</summary>
    /// <param name="errorCode">E122 导出标记问题，或 E160 契约形态问题。</param>
    /// <param name="detail">给人看的原因。</param>
    internal DeclViolation(string errorCode, string detail)
    {
        ErrorCode = errorCode;
        Detail = detail;
    }

    /// <summary>E122 或 E160。</summary>
    internal string ErrorCode { get; }

    /// <summary>给人看的原因。</summary>
    internal string Detail { get; }
}

/// <summary>导出扫描结果；ErrorCode 为空表示通过。</summary>
internal sealed class DeclCheckResult
{
    /// <summary>错误码，通过时为空串。</summary>
    internal string ErrorCode { get; private set; } = string.Empty;

    /// <summary>失败原因，通过时为空串。</summary>
    internal string Detail { get; private set; } = string.Empty;

    /// <summary>导出命名空间里登记的类型，按出现顺序。</summary>
    internal IReadOnlyList<DeclType> Types { get; private set; } = Array.Empty<DeclType>();

    /// <summary>导出命名空间（去重、保序），注入与 using 提示都用它。</summary>
    internal IReadOnlyList<string> Namespaces { get; private set; } = Array.Empty<string>();

    /// <summary>注入用的契约源码：只留导出命名空间，且已剥掉导出标记。</summary>
    internal IReadOnlyList<string> Texts { get; private set; } = Array.Empty<string>();

    /// <summary>包里出现过的全部命名空间（含未导出的），供消费者侧判「用了没导出的命名空间」。</summary>
    internal IReadOnlyList<string> DeclaredNamespaces { get; private set; } = Array.Empty<string>();

    /// <summary>是否通过。</summary>
    internal bool Passed => ErrorCode.Length == 0;

    /// <summary>置为失败。</summary>
    internal DeclCheckResult Fail(DeclViolation violation)
    {
        ErrorCode = violation.ErrorCode;
        Detail = violation.Detail;
        return this;
    }

    /// <summary>填入扫描结果。</summary>
    internal DeclCheckResult Keep(IReadOnlyList<DeclType> types, IReadOnlyList<string> namespaces,
        IReadOnlyList<string> texts, IReadOnlyList<string> declared)
    {
        Types = types;
        Namespaces = namespaces;
        Texts = texts;
        DeclaredNamespaces = declared;
        return this;
    }
}

/// <summary>一个已过门禁前置能提供的契约；PhysicallyOpen 为假表示进程里已物理关闭。</summary>
internal sealed class DeclProvider
{
    /// <summary>构造前置契约提供者。</summary>
    /// <param name="pluginId">前置插件 id。</param>
    /// <param name="texts">已剥标记、只留导出命名空间的契约源码。</param>
    /// <param name="namespaces">导出命名空间。</param>
    /// <param name="physicallyOpen">是否仍物理打开。</param>
    internal DeclProvider(string pluginId, IReadOnlyList<string> texts, IReadOnlyList<string> namespaces, bool physicallyOpen)
    {
        PluginId = pluginId;
        Texts = texts;
        Namespaces = namespaces;
        PhysicallyOpen = physicallyOpen;
    }

    /// <summary>前置插件 id。</summary>
    internal string PluginId { get; }

    /// <summary>它的契约源码。</summary>
    internal IReadOnlyList<string> Texts { get; }

    /// <summary>它导出的命名空间。</summary>
    internal IReadOnlyList<string> Namespaces { get; }

    /// <summary>包里出现过的全部命名空间（含未导出），只用于 E160 的友好文案；不填则该规则不生效。</summary>
    internal IReadOnlyList<string> Declared { get; init; } = Array.Empty<string>();

    /// <summary>是否仍物理打开；关闭时不注入，目标走等待依赖。</summary>
    internal bool PhysicallyOpen { get; }
}

/// <summary>目标插件编译时需要的契约注入产物。</summary>
internal sealed class DeclInjection
{
    /// <summary>是否可以直接编译。</summary>
    internal bool Ready { get; private init; }

    /// <summary>要追加到 syntaxTrees 的契约源文本，按 requires 数组顺序。</summary>
    internal IReadOnlyList<string> DeclTexts { get; private init; } = Array.Empty<string>();

    /// <summary>建议追加的 using 行，形如 using QqBot;。</summary>
    internal IReadOnlyList<string> Usings { get; private init; } = Array.Empty<string>();

    /// <summary>挡住编译的前置 id，未挡住时为 null。</summary>
    internal string? BlockedPluginId { get; private init; }

    /// <summary>对外状态文案；可编译时为空串。</summary>
    internal string StatusText { get; private init; } = string.Empty;

    /// <summary>可以编译的产物。</summary>
    internal static DeclInjection Ok(List<string> texts, List<string> usings) =>
        new() { Ready = true, DeclTexts = texts, Usings = usings };

    /// <summary>前置物理关闭：不注入、不编译，给出等待依赖文案。</summary>
    internal static DeclInjection Blocked(string targetId, string upstreamId) =>
        new()
        {
            Ready = false,
            BlockedPluginId = upstreamId,
            StatusText = new PluginState(targetId, PluginStateKind.WaitingDeps) { UpstreamId = upstreamId }.Describe()
        };
}

/// <summary>
/// 契约：导出标记（[assembly: Export]）的扫描、契约形态白名单的判定，
/// 以及目标编译时的契约注入清单。导出单位是命名空间，不是文件。
/// </summary>
internal static class DeclContract
{
    /// <summary>解析口径，与编译器一致。</summary>
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    /// <summary>导出特性简名，写不写 Attribute 后缀都认。</summary>
    private const string ExportAttributeName = "Export";

    /// <summary>从一段源码里取导出标记；参数不是字符串字面量的标记不计入，由 CollectExports 判 E122。</summary>
    /// <param name="text">源文本。</param>
    /// <returns>标记序列；没有标记时为空表。</returns>
    internal static IReadOnlyList<ExportMarker> ParseExportMarkers(string text)
    {
        CompilationUnitSyntax root = CSharpSyntaxTree
            .ParseText(text, ParseOptions)
            .GetCompilationUnitRoot();
        return ParseExportMarkers(root, "<源文本>", out _);
    }

    /// <summary>
    /// 扫编译单元里的 [assembly: Export("命名空间")]。
    /// 只认字符串字面量参数：写着常量表达式的标记无法在零执行前提下取到命名空间。
    /// </summary>
    /// <param name="root">编译单元根。</param>
    /// <param name="path">包内路径，报错用。</param>
    /// <param name="malformed">写了导出特性但参数不是字符串字面量的处数。</param>
    /// <returns>标记序列。</returns>
    internal static IReadOnlyList<ExportMarker> ParseExportMarkers(CompilationUnitSyntax root, string path,
        out int malformed)
    {
        var markers = new List<ExportMarker>();
        malformed = 0;
        foreach (AttributeListSyntax list in root.DescendantNodes().OfType<AttributeListSyntax>())
        {
            if (!IsAssemblyList(list))
            {
                continue;
            }

            foreach (AttributeSyntax attribute in list.Attributes)
            {
                if (!IsExportAttribute(attribute))
                {
                    continue;
                }

                string? name = LiteralArgument(attribute);
                if (name is null)
                {
                    malformed++;
                    continue;
                }

                markers.Add(new ExportMarker(name, path));
            }
        }

        return markers;
    }

    /// <summary>
    /// 契约形态判定：每个导出命名空间都必须存在，且里面只许契约白名单里的四种形态。
    /// 实现类放进来会变成每个消费者各拿一份状态，编译期没有任何报错，所以在生产者侧拦下。
    /// </summary>
    /// <param name="root">编译单元根。</param>
    /// <param name="exportNamespaces">标记出来的导出命名空间。</param>
    /// <returns>null 表示通过。</returns>
    internal static DeclViolation? CheckContractOnly(CompilationUnitSyntax root, IReadOnlyList<string> exportNamespaces)
    {
        Dictionary<string, List<BaseNamespaceDeclarationSyntax>> spaces = NamespacesOf(root);
        foreach (string wanted in exportNamespaces)
        {
            if (!spaces.TryGetValue(wanted, out List<BaseNamespaceDeclarationSyntax>? declarations))
            {
                return new DeclViolation(PluginErrors.DeclApiMismatch, $"导出标记 {wanted}：包里没有这个命名空间");
            }

            // 同一命名空间允许拆成多个声明，逐个验，漏一个就是跨文件绕过
            foreach (BaseNamespaceDeclarationSyntax declaration in declarations)
            {
                DeclViolation? violation = CheckExportMembers(declaration.Members, wanted);
                if (violation is not null)
                {
                    return violation;
                }
            }
        }

        return null;
    }

    /// <summary>剥掉 [assembly: Export(...)]：注入时契约类型不需要、也不能带这个标记。</summary>
    /// <param name="root">编译单元根。</param>
    /// <returns>去掉导出标记后的编译单元；没有标记时原样返回。</returns>
    internal static CompilationUnitSyntax StripExportAttributes(CompilationUnitSyntax root)
    {
        List<AttributeListSyntax> marked = root.DescendantNodes().OfType<AttributeListSyntax>()
            .Where(IsAssemblyList)
            .Where(list => list.Attributes.Any(IsExportAttribute))
            .ToList();
        if (marked.Count == 0)
        {
            return root;
        }

        return root.RemoveNodes(marked, SyntaxRemoveOptions.KeepNoTrivia) ?? root;
    }

    /// <summary>
    /// 扫一个包里的全部 .cs：取导出标记、验命名空间、验契约形态，产出注入文本。
    /// 输入是包内所有源码而不是清单列出的契约文件，作者因此不必在清单里重复写一遍。
    /// </summary>
    /// <param name="pluginId">插件 id，导出命名空间第一段必须等于它。</param>
    /// <param name="files">包内全部 .cs。</param>
    /// <returns>扫描结果；失败时带 E122 或 E160。</returns>
    internal static DeclCheckResult CollectExports(string pluginId, IReadOnlyList<DeclFile> files)
    {
        var result = new DeclCheckResult();
        var markers = new List<ExportMarker>();
        var trees = new List<(DeclFile File, CompilationUnitSyntax Root)>(files.Count);
        int malformed = 0; // 导出特性参数不是字符串字面量的处数
        foreach (DeclFile file in files)
        {
            CompilationUnitSyntax root = CSharpSyntaxTree
                .ParseText(file.Text, ParseOptions, file.Path, Encoding.UTF8)
                .GetCompilationUnitRoot();
            trees.Add((file, root));
            int fileMalformed; // 本文件里的坏标记处数
            IReadOnlyList<ExportMarker> found = ParseExportMarkers(root, file.Path, out fileMalformed);
            malformed += fileMalformed;
            markers.AddRange(found);
        }

        if (malformed > 0)
        {
            return result.Fail(new DeclViolation(PluginErrors.DeclApiMismatch,
                "导出标记的参数必须是字符串字面量，例如 [assembly: Export(\"" + pluginId + "\")]"));
        }

        if (markers.Count == 0)
        {
            return WithoutMarkers(result, pluginId, trees);
        }

        var namespaces = new List<string>(); // 去重后的导出命名空间
        foreach (ExportMarker marker in markers)
        {
            if (marker.Namespace.Length == 0)
            {
                return result.Fail(new DeclViolation(PluginErrors.DeclApiMismatch,
                    $"导出标记的命名空间是空串：{marker.Path}"));
            }

            if (!FirstSegmentEquals(marker.Namespace, pluginId))
            {
                return result.Fail(new DeclViolation(PluginErrors.DeclApiMismatch,
                    $"导出命名空间 {marker.Namespace} 必须以插件 id 开头（{pluginId}）"));
            }

            if (!namespaces.Contains(marker.Namespace, StringComparer.Ordinal))
            {
                namespaces.Add(marker.Namespace);
            }
        }

        var declared = CollectDeclared(trees); // 包里出现过的全部命名空间（含未导出）

        // 命名空间可能分散在多个 .cs 里，也可能在同一文件里拆成多段声明。
        // 只留第一个声明节点等于让后面的非法成员隐形：这里按命名空间收全部声明节点。
        var spaces = new Dictionary<string, List<BaseNamespaceDeclarationSyntax>>(StringComparer.Ordinal);
        foreach ((DeclFile file, CompilationUnitSyntax root) in trees)
        {
            foreach (KeyValuePair<string, List<BaseNamespaceDeclarationSyntax>> pair in NamespacesOf(root))
            {
                if (!spaces.TryGetValue(pair.Key, out List<BaseNamespaceDeclarationSyntax>? declarations))
                {
                    spaces[pair.Key] = new List<BaseNamespaceDeclarationSyntax>(pair.Value);
                    continue;
                }

                declarations.AddRange(pair.Value);
            }
        }

        foreach (string wanted in namespaces)
        {
            if (!spaces.TryGetValue(wanted, out List<BaseNamespaceDeclarationSyntax>? declarations))
            {
                return result.Fail(new DeclViolation(PluginErrors.DeclApiMismatch,
                    $"导出标记 {wanted}：包里没有这个命名空间"));
            }

            foreach (BaseNamespaceDeclarationSyntax declaration in declarations)
            {
                DeclViolation? violation = CheckExportMembers(declaration.Members, wanted);
                if (violation is not null)
                {
                    return result.Fail(violation);
                }
            }
        }

        var types = new List<DeclType>();
        foreach ((DeclFile file, CompilationUnitSyntax root) in trees)
        {
            CollectTypes(root, namespaces, types);
        }

        // 注入按命名空间而不是按文件：同一个导出命名空间可能拆在多个文件里，
        // 只收带标记的那份会让消费者少拿到一半契约。
        var texts = new List<string>();
        foreach ((DeclFile file, CompilationUnitSyntax root) in trees)
        {
            string? text = BuildInjection(root, namespaces);
            if (text is not null)
            {
                texts.Add(text);
            }
        }

        return result.Keep(types, namespaces, texts, declared);
    }

    /// <summary>按 requires 顺序收集要注入的契约；前置物理关闭就整包等待依赖。</summary>
    /// <param name="target">消费者清单，requires 就是注入清单。</param>
    /// <param name="providers">已过门禁的前置及其契约。</param>
    /// <returns>注入产物或等待依赖。</returns>
    internal static DeclInjection Resolve(PluginManifest target, IReadOnlyList<DeclProvider> providers)
    {
        var texts = new List<string>(); // 要注入的契约文本
        var usings = new List<string>(); // 要提示的 using 行
        var seenNamespaces = new HashSet<string>(StringComparer.Ordinal); // 去重后的命名空间
        foreach (PluginRequirement requirement in target.Requires)
        {
            DeclProvider? provider = null;
            foreach (DeclProvider candidate in providers)
            {
                if (string.Equals(candidate.PluginId, requirement.Id, StringComparison.Ordinal))
                {
                    provider = candidate;
                    break;
                }
            }

            if (provider is null || provider.Texts.Count == 0)
            {
                continue; // 前置没有导出：走普通依赖路径，不注入
            }

            if (!provider.PhysicallyOpen)
            {
                return DeclInjection.Blocked(target.Id, provider.PluginId);
            }

            texts.AddRange(provider.Texts);
            foreach (string space in provider.Namespaces)
            {
                if (seenNamespaces.Add(space))
                {
                    usings.Add("using " + space + ";");
                }
            }
        }

        return DeclInjection.Ok(texts, usings);
    }

    /// <summary>
    /// 消费者侧的 using 校验：用了未导出的命名空间 → E160；
    /// 用了某个前置导出的命名空间却没在 requires 声明 → E161。
    /// 跨包，只能由宿主在装配全部包之后调用。
    /// </summary>
    /// <param name="root">消费者源码的编译单元根。</param>
    /// <param name="target">消费者清单，requires 是唯一允许的来源。</param>
    /// <param name="providers">全部已知前置的导出与声明情况。</param>
    /// <returns>null 表示通过。</returns>
    internal static DeclViolation? CheckConsumerUsings(CompilationUnitSyntax root, PluginManifest target,
        IReadOnlyList<DeclProvider> providers)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal); // 导出命名空间 → 所属插件 id
        var hidden = new HashSet<string>(StringComparer.Ordinal); // 声明过但没导出的命名空间
        foreach (DeclProvider provider in providers)
        {
            foreach (string space in provider.Namespaces)
            {
                owners[space] = provider.PluginId;
            }

            foreach (string space in provider.Declared)
            {
                if (!provider.Namespaces.Contains(space, StringComparer.Ordinal))
                {
                    hidden.Add(space);
                }
            }
        }

        var required = new HashSet<string>(StringComparer.Ordinal); // requires 里声明过的 id
        foreach (PluginRequirement requirement in target.Requires)
        {
            required.Add(requirement.Id);
        }

        foreach (UsingDirectiveSyntax directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) || directive.Alias is not null)
            {
                continue; // 别名与 static 导入不构成跨插件引用
            }

            string space = directive.Name?.ToString() ?? string.Empty; // using 后面的命名空间
            if (space.Length == 0)
            {
                continue;
            }

            if (hidden.Contains(space))
            {
                return new DeclViolation(PluginErrors.ContractShape,
                    $"消费者 using 了前置没导出的命名空间 {space}：契约请放进导出命名空间里");
            }

            if (owners.TryGetValue(space, out string? owner) && owner is not null && !required.Contains(owner))
            {
                return new DeclViolation(PluginErrors.UsingUndeclared,
                    $"using {space} 但 requires 里没有 {owner}");
            }
        }

        return null;
    }

    /// <summary>一个标记都没有：只有「命名空间第一段 = 插件 id 且里面全是契约类型」才判 E122。</summary>
    /// <param name="result">结果载体。</param>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="trees">解析过的源码。</param>
    /// <returns>结果。</returns>
    private static DeclCheckResult WithoutMarkers(DeclCheckResult result, string pluginId,
        IReadOnlyList<(DeclFile File, CompilationUnitSyntax Root)> trees)
    {
        var declared = CollectDeclared(trees);
        var spaces = new Dictionary<string, List<BaseNamespaceDeclarationSyntax>>(StringComparer.Ordinal);
        foreach ((DeclFile file, CompilationUnitSyntax root) in trees)
        {
            foreach (KeyValuePair<string, List<BaseNamespaceDeclarationSyntax>> pair in NamespacesOf(root))
            {
                if (!spaces.TryGetValue(pair.Key, out List<BaseNamespaceDeclarationSyntax>? declarations))
                {
                    spaces[pair.Key] = new List<BaseNamespaceDeclarationSyntax>(pair.Value);
                    continue;
                }

                declarations.AddRange(pair.Value);
            }
        }

        foreach ((string space, List<BaseNamespaceDeclarationSyntax> declarations) in spaces)
        {
            if (!FirstSegmentEquals(space, pluginId) || !LooksLikeContract(declarations))
            {
                continue;
            }

            return result.Fail(new DeclViolation(PluginErrors.DeclApiMismatch,
                $"decl 里没有任何导出标记：{space} 里只放了契约类型，缺 [assembly: Export(\"{space}\")]"));
        }

        return result.Keep(Array.Empty<DeclType>(), Array.Empty<string>(), Array.Empty<string>(), declared);
    }

    /// <summary>收集所有源码里出现过的命名空间（含未导出的），消费者侧判「用了没导出的」靠它。</summary>
    /// <param name="trees">解析过的源码。</param>
    /// <returns>去重保序的命名空间全名。</returns>
    private static List<string> CollectDeclared(IReadOnlyList<(DeclFile File, CompilationUnitSyntax Root)> trees)
    {
        var declared = new List<string>(); // 去重后的命名空间
        foreach ((DeclFile file, CompilationUnitSyntax root) in trees)
        {
            foreach (string space in NamespacesOf(root).Keys)
            {
                if (!declared.Contains(space, StringComparer.Ordinal))
                {
                    declared.Add(space);
                }
            }
        }

        return declared;
    }

    /// <summary>
    /// 命名空间里的成员全都过得了导出形态检查，才说明它「只放了契约类型、缺标记」。
    /// 直接复用 CheckExportMembers 而不是另写一套：形态口径只有一处，避免「带方法的 sealed class」
    /// 在这里被当成契约、到了门 4 又按 E160 判成实现类。
    /// </summary>
    /// <param name="declarations">同名命名空间的全部分段声明。</param>
    /// <returns>全是契约形状则真。</returns>
    private static bool LooksLikeContract(IReadOnlyList<BaseNamespaceDeclarationSyntax> declarations)
    {
        bool any = false;
        foreach (BaseNamespaceDeclarationSyntax declaration in declarations)
        {
            if (declaration.Members.Count == 0)
            {
                continue;
            }

            any = true;
            if (CheckExportMembers(declaration.Members, string.Empty) is not null)
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>注入文本：只留导出命名空间，并剥掉导出标记；空串表示没有可注入的内容。</summary>
    /// <param name="root">源码根。</param>
    /// <param name="exportNamespaces">导出命名空间。</param>
    /// <returns>可注入源码或 null。</returns>
    private static string? BuildInjection(CompilationUnitSyntax root, IReadOnlyList<string> exportNamespaces)
    {
        CompilationUnitSyntax stripped = StripExportAttributes(root);
        var kept = new List<string>(); // 每个导出命名空间的注入文本块
        foreach ((string full, List<BaseNamespaceDeclarationSyntax> declarations) in NamespacesOf(stripped))
        {
            if (!exportNamespaces.Contains(full, StringComparer.Ordinal))
            {
                continue; // 未导出的命名空间不注入：消费者拿不到它，也不会持有第二份状态
            }

            foreach (BaseNamespaceDeclarationSyntax declaration in declarations)
            {
                // 顶层声明原样搬；嵌套写法（namespace a { namespace b）在注入文本里够不着，重建成顶层全名块
                kept.Add(declaration.Parent == stripped
                    ? declaration.ToFullString().TrimEnd()
                    : RebuildNamespace(full, declaration));
            }
        }

        if (kept.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder();
        foreach (UsingDirectiveSyntax directive in stripped.DescendantNodes().OfType<UsingDirectiveSyntax>()
                     .Where(d => d.Parent == stripped))
        {
            text.AppendLine(directive.ToFullString().TrimEnd());
        }

        foreach (string block in kept)
        {
            text.AppendLine(block);
        }

        return text.ToString();
    }

    /// <summary>把嵌套声明的命名空间重建成顶层全名块。</summary>
    /// <param name="full">命名空间全名。</param>
    /// <param name="declaration">原始声明节点。</param>
    /// <returns>可拼进注入文本的命名空间块。</returns>
    private static string RebuildNamespace(string full, BaseNamespaceDeclarationSyntax declaration)
    {
        var text = new StringBuilder();
        text.AppendLine("namespace " + full);
        text.AppendLine("{");
        foreach (MemberDeclarationSyntax member in declaration.Members)
        {
            text.AppendLine(member.ToFullString().TrimEnd());
        }

        text.AppendLine("}");
        return text.ToString().TrimEnd();
    }

    /// <summary>登记导出命名空间里的契约类型；非白名单成员由 CheckExportMembers 拦，这里只登记能登记的。</summary>
    /// <param name="root">源码根。</param>
    /// <param name="exportNamespaces">导出命名空间。</param>
    /// <param name="types">登记区。</param>
    private static void CollectTypes(CompilationUnitSyntax root, IReadOnlyList<string> exportNamespaces,
        List<DeclType> types)
    {
        Dictionary<string, List<BaseNamespaceDeclarationSyntax>> spaces = NamespacesOf(root);
        foreach (string space in exportNamespaces)
        {
            if (!spaces.TryGetValue(space, out List<BaseNamespaceDeclarationSyntax>? declarations))
            {
                continue;
            }

            foreach (BaseNamespaceDeclarationSyntax declaration in declarations)
            {
                foreach (MemberDeclarationSyntax member in declaration.Members)
                {
                    (string? name, ContractKind kind) = Describe(member);
                    if (name is null)
                    {
                        continue;
                    }

                    if (!types.Any(existing => string.Equals(existing.FullName, space + "." + name, StringComparison.Ordinal)))
                    {
                        types.Add(new DeclType(name, space, kind));
                    }
                }
            }
        }
    }

    /// <summary>把一个成员折成类型名与形态；不是类型声明时返回 (null, ...)。</summary>
    /// <param name="member">成员。</param>
    /// <returns>类型名与形态。</returns>
    private static (string? Name, ContractKind Kind) Describe(MemberDeclarationSyntax member)
    {
        return member switch
        {
            InterfaceDeclarationSyntax value => (value.Identifier.Text, ContractKind.Interface),
            EnumDeclarationSyntax value => (value.Identifier.Text, ContractKind.Enum),
            ClassDeclarationSyntax value => (value.Identifier.Text, ContractKind.DataClass),
            RecordDeclarationSyntax value => (value.Identifier.Text, ContractKind.DataRecord),
            DelegateDeclarationSyntax value => (value.Identifier.Text, ContractKind.Delegate),
            _ => (null, ContractKind.DataClass),
        };
    }

    /// <summary>导出命名空间的成员逐个套契约白名单。</summary>
    /// <param name="members">命名空间成员。</param>
    /// <param name="owner">导出命名空间全名。</param>
    /// <returns>null 表示通过。</returns>
    private static DeclViolation? CheckExportMembers(SyntaxList<MemberDeclarationSyntax> members, string owner)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            switch (member)
            {
                case InterfaceDeclarationSyntax contract:
                    DeclViolation? interfaceViolation = CheckContractInterface(contract, owner);
                    if (interfaceViolation is not null) return interfaceViolation;
                    continue;
                case EnumDeclarationSyntax:
                    continue; // 枚举任意成员
                case DelegateDeclarationSyntax:
                    continue; // delegate 任意签名
                case ClassDeclarationSyntax data:
                    if (!data.Modifiers.Any(m => m.IsKind(SyntaxKind.SealedKeyword)))
                    {
                        return NotContract(owner, data.Identifier.Text, "未 sealed");
                    }

                    DeclViolation? classViolation = CheckDataBody(data.Members, owner, data.Identifier.Text);
                    if (classViolation is not null) return classViolation;
                    continue;
                case RecordDeclarationSyntax record:
                    if (record.Kind() != SyntaxKind.RecordDeclaration)
                    {
                        return NotContract(owner, record.Identifier.Text, "record struct");
                    }

                    if (!record.Modifiers.Any(m => m.IsKind(SyntaxKind.SealedKeyword)))
                    {
                        return NotContract(owner, record.Identifier.Text, "未 sealed");
                    }

                    DeclViolation? recordViolation = CheckDataBody(record.Members, owner, record.Identifier.Text);
                    if (recordViolation is not null) return recordViolation;
                    continue;
                default:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {member.Kind()} 不是契约类型。实现请放到不导出的命名空间。");
            }
        }

        return null;
    }

    /// <summary>契约接口：无字段、get-only 属性、方法签名或 default 实现；事件拒。</summary>
    /// <param name="contract">接口声明。</param>
    /// <param name="owner">导出命名空间。</param>
    /// <returns>null 表示通过。</returns>
    /// <remarks>
    /// 跨插件只有 IPluginService.Invoke 一条单向字符串通道，前置无法反向回调消费者，
    /// 事件的 add/remove 语义无处落地 —— 门 4 必须当场拒，否则消费者会在生成器产出的文件上报 CS0535。
    /// 规矩：门 4 放行的每种成员，生成器都必须能生成；生成器生成不了的，门 4 必须拒。
    /// </remarks>
    private static DeclViolation? CheckContractInterface(InterfaceDeclarationSyntax contract, string owner)
    {
        foreach (MemberDeclarationSyntax member in contract.Members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax field:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {contract.Identifier.Text}.{FirstName(field)} 是字段");
                case PropertyDeclarationSyntax property:
                    if (HasSettable(property))
                    {
                        return new DeclViolation(PluginErrors.ContractShape,
                            $"导出命名空间 {owner} 里的 {contract.Identifier.Text}.{property.Identifier.Text} 不是 get-only 属性");
                    }

                    continue;
                case MethodDeclarationSyntax:
                    continue; // 方法签名与 default 实现都可以
                case EventDeclarationSyntax evt:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {contract.Identifier.Text}.{evt.Identifier.Text} 是事件，跨插件不支持。" +
                        "跨插件只有单向调用通道，没有反向回调；请改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage");
                case EventFieldDeclarationSyntax evtField:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {contract.Identifier.Text}.{evtField.Declaration.Variables.FirstOrDefault()?.Identifier.Text ?? "事件"} 是事件，跨插件不支持。" +
                        "跨插件只有单向调用通道，没有反向回调；请改成方法（提供方收回调、消费者自己轮询），例如 Send 与 LastMessage");
                default:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {contract.Identifier.Text} 里有 {member.Kind()}，接口只许字段以外的契约成员");
            }
        }

        return null;
    }

    /// <summary>数据契约体：只许 get/init 自动属性与只读字段，无方法、无构造体。</summary>
    /// <param name="members">类型体成员。</param>
    /// <param name="owner">导出命名空间。</param>
    /// <param name="typeName">类型名。</param>
    /// <returns>null 表示通过。</returns>
    private static DeclViolation? CheckDataBody(SyntaxList<MemberDeclarationSyntax> members, string owner,
        string typeName)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax field:
                    if (!IsReadOnlyField(field))
                    {
                        return new DeclViolation(PluginErrors.ContractShape,
                            $"导出命名空间 {owner} 里的 {typeName}.{FirstName(field)} 不是只读字段");
                    }

                    continue;
                case PropertyDeclarationSyntax property:
                    if (HasSettable(property) || !IsAutoProperty(property))
                    {
                        return new DeclViolation(PluginErrors.ContractShape,
                            $"导出命名空间 {owner} 里的 {typeName}.{property.Identifier.Text} 不是 get/init 自动属性");
                    }

                    continue;
                case MethodDeclarationSyntax method:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {typeName}.{method.Identifier.Text}() 是方法，实现请放到不导出的命名空间。");
                case ConstructorDeclarationSyntax:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {typeName} 有构造体，数据契约只许自动属性");
                default:
                    return new DeclViolation(PluginErrors.ContractShape,
                        $"导出命名空间 {owner} 里的 {typeName} 里有 {member.Kind()}，数据契约只许自动属性与只读字段");
            }
        }

        return null;
    }

    /// <summary>非契约类型的统一文案：Grep 与文档都按这句对照。</summary>
    /// <param name="owner">导出命名空间。</param>
    /// <param name="name">类型名。</param>
    /// <param name="reason">原因，如 未 sealed。</param>
    /// <returns>违规。</returns>
    private static DeclViolation NotContract(string owner, string name, string reason)
    {
        return new DeclViolation(PluginErrors.ContractShape,
            $"导出命名空间 {owner} 里的 {name} 不是契约类型（{reason}）。实现请放到不导出的命名空间。");
    }

    /// <summary>有没有 set 访问器；init 是允许的写法，不算可写。</summary>
    /// <param name="property">属性声明。</param>
    /// <returns>有 set 则真。</returns>
    private static bool HasSettable(PropertyDeclarationSyntax property)
    {
        if (property.AccessorList is null)
        {
            return false; // 表达式体属性在接口里等于 get-only
        }

        foreach (AccessorDeclarationSyntax accessor in property.AccessorList.Accessors)
        {
            if (accessor.IsKind(SyntaxKind.SetAccessorDeclaration))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>自动属性：访问器没有方法体，也没有表达式体。</summary>
    /// <param name="property">属性声明。</param>
    /// <returns>是自动属性则真。</returns>
    private static bool IsAutoProperty(PropertyDeclarationSyntax property)
    {
        if (property.ExpressionBody is not null)
        {
            return false;
        }

        if (property.AccessorList is null)
        {
            return false;
        }

        foreach (AccessorDeclarationSyntax accessor in property.AccessorList.Accessors)
        {
            if (accessor.Body is not null || accessor.ExpressionBody is not null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>readonly 或 const 才算只读字段。</summary>
    /// <param name="field">字段声明。</param>
    /// <returns>只读则真。</returns>
    private static bool IsReadOnlyField(FieldDeclarationSyntax field)
    {
        return field.Modifiers.Any(m => m.IsKind(SyntaxKind.ReadOnlyKeyword) || m.IsKind(SyntaxKind.ConstKeyword));
    }

    /// <summary>取字段的第一个变量名，报错用。</summary>
    /// <param name="field">字段声明。</param>
    /// <returns>变量名。</returns>
    private static string FirstName(FieldDeclarationSyntax field)
    {
        return field.Declaration.Variables.FirstOrDefault()?.Identifier.Text ?? field.Kind().ToString();
    }

    /// <summary>特性列表是不是 [assembly: ...]。</summary>
    /// <param name="list">特性列表。</param>
    /// <returns>是程序集级特性则真。</returns>
    private static bool IsAssemblyList(AttributeListSyntax list)
    {
        return list.Target is not null && string.Equals(list.Target.Identifier.Text, "assembly", StringComparison.Ordinal);
    }

    /// <summary>特性是不是 Export（写不写 Attribute 后缀都认，允许全名）。</summary>
    /// <param name="attribute">特性。</param>
    /// <returns>是导出特性则真。</returns>
    private static bool IsExportAttribute(AttributeSyntax attribute)
    {
        string name = attribute.Name.ToString(); // 书写名，可能是全名
        int dot = name.LastIndexOf('.');
        string bare = dot >= 0 ? name[(dot + 1)..] : name;
        if (bare.EndsWith("Attribute", StringComparison.Ordinal))
        {
            bare = bare[..^"Attribute".Length];
        }

        return string.Equals(bare, ExportAttributeName, StringComparison.Ordinal);
    }

    /// <summary>取导出特性的字符串字面量参数；不是字面量时返回 null。</summary>
    /// <param name="attribute">特性。</param>
    /// <returns>命名空间实参或 null。</returns>
    private static string? LiteralArgument(AttributeSyntax attribute)
    {
        if (attribute.ArgumentList is null || attribute.ArgumentList.Arguments.Count == 0)
        {
            return null;
        }

        if (attribute.ArgumentList.Arguments[0].Expression is not LiteralExpressionSyntax literal)
        {
            return null;
        }

        return literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null;
    }

    /// <summary>收集整棵树里所有命名空间名到声明列表的映射；同名声明全部保留。</summary>
    /// <param name="root">编译单元根。</param>
    /// <returns>全名 → 该命名空间的全部声明节点。</returns>
    private static Dictionary<string, List<BaseNamespaceDeclarationSyntax>> NamespacesOf(CompilationUnitSyntax root)
    {
        var spaces = new Dictionary<string, List<BaseNamespaceDeclarationSyntax>>(StringComparer.Ordinal);
        CollectNamespaces(root.Members, string.Empty, spaces);
        return spaces;
    }

    /// <summary>递归收集命名空间，重名的只追加到同一个列表，不丢弃。</summary>
    /// <param name="members">当前成员列表。</param>
    /// <param name="container">外层命名空间。</param>
    /// <param name="spaces">收集区。</param>
    private static void CollectNamespaces(SyntaxList<MemberDeclarationSyntax> members, string container,
        Dictionary<string, List<BaseNamespaceDeclarationSyntax>> spaces)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            if (member is not BaseNamespaceDeclarationSyntax space)
            {
                continue;
            }

            string full = Qualify(container, space.Name.ToString()); // 命名空间全名
            if (!spaces.TryGetValue(full, out List<BaseNamespaceDeclarationSyntax>? declarations))
            {
                declarations = new List<BaseNamespaceDeclarationSyntax>();
                spaces[full] = declarations;
            }

            declarations.Add(space);
            CollectNamespaces(space.Members, full, spaces);
        }
    }

    /// <summary>命名空间第一段是否等于插件 id（忽略大小写）。</summary>
    /// <param name="space">命名空间全名。</param>
    /// <param name="pluginId">插件 id。</param>
    /// <returns>等于则真。</returns>
    private static bool FirstSegmentEquals(string space, string pluginId)
    {
        int dot = space.IndexOf('.');
        string first = dot >= 0 ? space[..dot] : space;
        return string.Equals(first, pluginId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>拼全名，全局命名空间不补点。</summary>
    /// <param name="container">外层全名。</param>
    /// <param name="name">短名。</param>
    /// <returns>全名。</returns>
    private static string Qualify(string container, string name) => container.Length == 0 ? name : container + "." + name;
}
