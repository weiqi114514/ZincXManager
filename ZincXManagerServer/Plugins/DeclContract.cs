using System; // 提供 Array、StringComparison
using System.Collections.Generic; // 提供 List、HashSet、IReadOnlyList
using System.Globalization; // 提供 CultureInfo
using System.Linq; // 提供 Any、First
using System.Text; // 提供 Encoding
using Microsoft.CodeAnalysis; // 提供 Diagnostic、DiagnosticSeverity、SyntaxTree
using Microsoft.CodeAnalysis.CSharp; // 提供 CSharpSyntaxTree、CSharpParseOptions、LanguageVersion、SyntaxKind
using Microsoft.CodeAnalysis.CSharp.Syntax; // 提供各 DeclarationSyntax

namespace ZincXManagerServer.Plugins;

/// <summary>一份 decl 源文件（路径只用于报错，不进编译）。</summary>
internal sealed class DeclFile
{
    /// <summary>构造 decl 文件。</summary>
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

/// <summary>decl 里声明的一个类型。</summary>
internal sealed class DeclType
{
    /// <summary>构造类型信息。</summary>
    internal DeclType(string name, string space, bool isInterface)
    {
        Name = name;
        Namespace = space;
        IsInterface = isInterface;
    }

    /// <summary>类型名。</summary>
    internal string Name { get; }

    /// <summary>所在命名空间，空串表示全局。</summary>
    internal string Namespace { get; }

    /// <summary>是否是 interface：interface 允许方法签名。</summary>
    internal bool IsInterface { get; }

    /// <summary>全名，形如 QqBot.IGreeter。</summary>
    internal string FullName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
}

/// <summary>一处违规：错误码加中文说明。</summary>
internal sealed class DeclViolation
{
    /// <summary>构造违规。</summary>
    internal DeclViolation(string errorCode, string detail)
    {
        ErrorCode = errorCode;
        Detail = detail;
    }

    /// <summary>规则 ①②③ 归 E120，规则 ④ 归 E121。</summary>
    internal string ErrorCode { get; }

    /// <summary>给人看的原因。</summary>
    internal string Detail { get; }
}

/// <summary>decl 检查结果；ErrorCode 为空表示通过。</summary>
internal sealed class DeclCheckResult
{
    /// <summary>错误码，通过时为空串。</summary>
    internal string ErrorCode { get; private set; } = string.Empty;

    /// <summary>失败原因，通过时为空串。</summary>
    internal string Detail { get; private set; } = string.Empty;

    /// <summary>按出现顺序声明的类型。</summary>
    internal IReadOnlyList<DeclType> Types { get; private set; } = Array.Empty<DeclType>();

    /// <summary>出现过的命名空间（去重、保序），供生成 using。</summary>
    internal IReadOnlyList<string> Namespaces { get; private set; } = Array.Empty<string>();

    /// <summary>原始 decl 源文本，按文件顺序，注入时逐份追加。</summary>
    internal IReadOnlyList<string> Texts { get; private set; } = Array.Empty<string>();

    /// <summary>参与检查的文件数。</summary>
    internal int FileCount { get; private set; }

    /// <summary>decl 总字节数（UTF-8）。</summary>
    internal int TotalBytes { get; private set; }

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
    internal DeclCheckResult Keep(IReadOnlyList<DeclType> types, IReadOnlyList<string> namespaces, IReadOnlyList<string> texts, int fileCount, int totalBytes)
    {
        Types = types;
        Namespaces = namespaces;
        Texts = texts;
        FileCount = fileCount;
        TotalBytes = totalBytes;
        return this;
    }
}

/// <summary>一个已过门禁前置能提供的 decl；PhysicallyOpen 为假表示进程里已物理关闭。</summary>
internal sealed class DeclProvider
{
    /// <summary>构造前置 decl 提供者。</summary>
    internal DeclProvider(string pluginId, IReadOnlyList<string> texts, IReadOnlyList<string> namespaces, bool physicallyOpen)
    {
        PluginId = pluginId;
        Texts = texts;
        Namespaces = namespaces;
        PhysicallyOpen = physicallyOpen;
    }

    /// <summary>前置插件 id。</summary>
    internal string PluginId { get; }

    /// <summary>它的 decl 源文本。</summary>
    internal IReadOnlyList<string> Texts { get; }

    /// <summary>它声明的命名空间。</summary>
    internal IReadOnlyList<string> Namespaces { get; }

    /// <summary>是否仍物理打开；关闭时不注入，目标走等待依赖。</summary>
    internal bool PhysicallyOpen { get; }
}

/// <summary>目标插件编译时需要的 decl 注入产物。</summary>
internal sealed class DeclInjection
{
    /// <summary>是否可以直接编译。</summary>
    internal bool Ready { get; private init; }

    /// <summary>要追加到 syntaxTrees 的 decl 源文本，按 requires 数组顺序。</summary>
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

/// <summary>decl 契约：四条规则的静态检查，以及目标编译时的 decl 注入清单。</summary>
internal static class DeclContract
{
    /// <summary>decl 文件数上限。</summary>
    internal const int MaxFiles = 3;

    /// <summary>decl 总字节上限。</summary>
    internal const int MaxTotalBytes = 64 * 1024;

    /// <summary>decl 类型数上限。</summary>
    internal const int MaxTypes = 20;

    /// <summary>单个类型的成员数上限。</summary>
    internal const int MaxMembersPerType = 40;

    /// <summary>decl 里唯一允许的特性简名。</summary>
    private const string AllowedAttribute = "ZxmService";

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest); // 解析口径，与编译器一致

    /// <summary>检查一组 decl 文件：规则 ①②③ 归 E120，规则 ④ 归 E121。</summary>
    internal static DeclCheckResult Check(IReadOnlyList<DeclFile> files)
    {
        var result = new DeclCheckResult();
        if (files.Count > MaxFiles)
        {
            return result.Fail(new DeclViolation(PluginErrors.DeclTooLarge, $"decl 文件超过 {MaxFiles} 个（当前 {files.Count} 个）"));
        }

        int totalBytes = 0; // decl 总字节
        foreach (DeclFile file in files)
        {
            totalBytes += Encoding.UTF8.GetByteCount(file.Text);
        }

        if (totalBytes > MaxTotalBytes)
        {
            return result.Fail(new DeclViolation(PluginErrors.DeclTooLarge, $"decl 总量超过 {MaxTotalBytes / 1024} KB（当前 {totalBytes} 字节）"));
        }

        var scan = new Scan();
        var texts = new List<string>(files.Count);
        foreach (DeclFile file in files)
        {
            SyntaxTree tree = CSharpSyntaxTree.ParseText(file.Text, ParseOptions, file.Path, Encoding.UTF8);
            foreach (Diagnostic diagnostic in tree.GetDiagnostics())
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    return result.Fail(new DeclViolation(PluginErrors.DeclInvalid, $"{file.Path} 不是合法 C#：{diagnostic.GetMessage(CultureInfo.InvariantCulture)}"));
                }
            }

            texts.Add(file.Text);
            DeclViolation? violation = Walk(tree.GetCompilationUnitRoot().Members, string.Empty, scan);
            if (violation is not null)
            {
                return result.Fail(violation);
            }
        }

        return result.Keep(scan.Types, scan.Namespaces, texts, files.Count, totalBytes);
    }

    /// <summary>按 requires 顺序收集要注入的 decl；前置物理关闭就整包等待依赖。</summary>
    internal static DeclInjection Resolve(PluginManifest target, IReadOnlyList<DeclProvider> providers)
    {
        var texts = new List<string>(); // 要注入的 decl 文本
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
                continue; // 前置没有 decl：走普通依赖路径，不注入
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

    /// <summary>逐成员走一遍：命名空间递归，类型按形状分派。</summary>
    private static DeclViolation? Walk(SyntaxList<MemberDeclarationSyntax> members, string container, Scan scan)
    {
        foreach (MemberDeclarationSyntax member in members)
        {
            DeclViolation? violation;
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax space:
                    string inner = Qualify(container, space.Name.ToString()); // 递归用的容器名
                    scan.AddNamespace(inner);
                    violation = Walk(space.Members, inner, scan);
                    if (violation is not null)
                    {
                        return violation;
                    }

                    continue;
                case InterfaceDeclarationSyntax contract:
                    string contractName = Qualify(container, contract.Identifier.Text); // 契约全名
                    violation = CheckAttributes(contract.AttributeLists, contractName)
                        ?? CheckMembers(contract.Members, contractName, allowMethods: true)
                        ?? scan.Register(contract.Identifier.Text, container, isInterface: true);
                    if (violation is not null)
                    {
                        return violation;
                    }

                    continue;
                case ClassDeclarationSyntax service:
                    string serviceName = Qualify(container, service.Identifier.Text); // 服务类全名
                    violation = CheckAttributes(service.AttributeLists, serviceName);
                    if (violation is null && !service.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.SealedKeyword)))
                    {
                        violation = new DeclViolation(PluginErrors.DeclInvalid, $"{serviceName} 必须是 sealed class");
                    }

                    violation ??= CheckMembers(service.Members, serviceName, allowMethods: false);
                    violation ??= scan.Register(service.Identifier.Text, container, isInterface: false);
                    if (violation is not null)
                    {
                        return violation;
                    }

                    continue;
                case EnumDeclarationSyntax values:
                    string enumName = Qualify(container, values.Identifier.Text); // 枚举全名
                    violation = CheckAttributes(values.AttributeLists, enumName);
                    if (violation is null && values.Members.Count > MaxMembersPerType)
                    {
                        violation = new DeclViolation(PluginErrors.DeclTooLarge, $"{enumName} 成员 {values.Members.Count} 个，上限 {MaxMembersPerType}");
                    }

                    violation ??= scan.Register(values.Identifier.Text, container, isInterface: false);
                    if (violation is not null)
                    {
                        return violation;
                    }

                    continue;
                default:
                    return new DeclViolation(PluginErrors.DeclInvalid, $"decl 顶层只许 interface / sealed class / enum / namespace / using，发现 {member.Kind()}");
            }
        }

        return null;
    }

    /// <summary>类型体四项：成员数、方法、嵌套类型、可变 static 字段。</summary>
    private static DeclViolation? CheckMembers(SyntaxList<MemberDeclarationSyntax> members, string owner, bool allowMethods)
    {
        if (members.Count > MaxMembersPerType)
        {
            return new DeclViolation(PluginErrors.DeclTooLarge, $"{owner} 成员 {members.Count} 个，上限 {MaxMembersPerType}");
        }

        foreach (MemberDeclarationSyntax member in members)
        {
            switch (member)
            {
                case MethodDeclarationSyntax method when !allowMethods:
                    return new DeclViolation(PluginErrors.DeclInvalid, $"{owner} 里不许声明方法：{method.Identifier.Text}");
                case BaseTypeDeclarationSyntax nestedType:
                    return new DeclViolation(PluginErrors.DeclInvalid, $"{owner} 里不许再声明类型：{nestedType.Identifier.Text}");
                case DelegateDeclarationSyntax nestedDelegate:
                    return new DeclViolation(PluginErrors.DeclInvalid, $"{owner} 里不许再声明类型：{nestedDelegate.Identifier.Text}");
                case FieldDeclarationSyntax field when IsMutableStatic(field):
                    return new DeclViolation(PluginErrors.DeclInvalid, $"{owner} 里的 static 字段必须是 readonly 或 const：{field.Declaration.Variables.First().Identifier.Text}");
                default:
                    continue;
            }
        }

        return null;
    }

    /// <summary>static 且非 readonly 且非 const 的字段就是可变全局状态。</summary>
    private static bool IsMutableStatic(FieldDeclarationSyntax field)
    {
        bool isStatic = field.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword)); // 是否 static
        bool isFixed = field.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.ReadOnlyKeyword) || modifier.IsKind(SyntaxKind.ConstKeyword)); // 是否 readonly/const
        return isStatic && !isFixed;
    }

    /// <summary>decl 里只允许 ZxmService 一个特性（带不带 Attribute 后缀都认）。</summary>
    private static DeclViolation? CheckAttributes(SyntaxList<AttributeListSyntax> lists, string owner)
    {
        foreach (AttributeListSyntax list in lists)
        {
            foreach (AttributeSyntax attribute in list.Attributes)
            {
                string name = attribute.Name.ToString(); // 特性书写名
                string bare = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name; // 去掉后缀的简名
                if (!string.Equals(bare, AllowedAttribute, StringComparison.Ordinal))
                {
                    return new DeclViolation(PluginErrors.DeclInvalid, $"{owner} 上的特性 {name} 不允许：decl 只允许 [{AllowedAttribute}]");
                }
            }
        }

        return null;
    }

    /// <summary>拼全名，全局命名空间不补点。</summary>
    private static string Qualify(string container, string name) => container.Length == 0 ? name : container + "." + name;

    /// <summary>扫描过程中累积的类型与命名空间。</summary>
    private sealed class Scan
    {
        /// <summary>已登记类型，按出现顺序。</summary>
        internal List<DeclType> Types { get; } = new();

        /// <summary>已出现命名空间，去重保序。</summary>
        internal List<string> Namespaces { get; } = new();

        private readonly HashSet<string> _namespaces = new(StringComparer.Ordinal); // 命名空间去重
        private readonly HashSet<string> _names = new(StringComparer.Ordinal); // 类型全名去重

        /// <summary>登记命名空间。</summary>
        internal void AddNamespace(string space)
        {
            if (space.Length > 0 && _namespaces.Add(space))
            {
                Namespaces.Add(space);
            }
        }

        /// <summary>登记类型：重名 E120，超过 20 个 E121。</summary>
        internal DeclViolation? Register(string name, string space, bool isInterface)
        {
            string fullName = Qualify(space, name); // 类型全名
            if (!_names.Add(fullName))
            {
                return new DeclViolation(PluginErrors.DeclInvalid, $"类型重复声明：{fullName}");
            }

            if (Types.Count >= MaxTypes)
            {
                return new DeclViolation(PluginErrors.DeclTooLarge, $"decl 里声明的类型超过上限 {MaxTypes} 个（第 {Types.Count + 1} 个是 {fullName}）");
            }

            Types.Add(new DeclType(name, space, isInterface));
            return null;
        }
    }
}
