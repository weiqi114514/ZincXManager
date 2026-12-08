using System; // 提供 Array、StringComparison
using System.Collections.Generic; // 提供 List、HashSet、IReadOnlyList
using System.Linq; // 提供 OfType、Any、FirstOrDefault
using Microsoft.CodeAnalysis; // 提供 SyntaxNode
using Microsoft.CodeAnalysis.CSharp; // 提供 CSharpSyntaxTree、SyntaxKind
using Microsoft.CodeAnalysis.CSharp.Syntax; // 提供 C# 语法节点
using Microsoft.CodeAnalysis.Text; // 提供 TextSpan

namespace ZincXManagerServer.Plugins;

/// <summary>插件死循环扫描模式。</summary>
internal enum DeadLoopMode
{
    /// <summary>只扫 Enter 方法体。默认档。</summary>
    EnterOnly,
    /// <summary>扫全部 .cs 全文，跳过独立线程体里的命中。严格档。</summary>
    WholeFile,
}

/// <summary>在编译前扫描插件死循环。</summary>
internal static class PluginDeadLoopScan
{
    /// <summary>扫描口径。由启动阶段按 config.ini 的 plugin.deadloop 设置，缺项按 WholeFile。</summary>
    internal static DeadLoopMode Mode { get; set; } = DeadLoopMode.WholeFile;

    /// <summary>扫描插件源码。命中时返回 E146 说明，否则返回 null。</summary>
    internal static string? Scan(PluginPackageView view, string pluginId) => Scan(view, pluginId, out _);

    /// <summary>扫描插件源码，并返回疑似线程上下文的警告。</summary>
    internal static string? Scan(PluginPackageView view, string pluginId, out IReadOnlyList<string> warnings)
    {
        DeadLoopMode mode = Mode;
        var foundWarnings = new List<string>();
        warnings = foundWarnings;
        foreach (PluginPackageFile file in view.Files)
        {
            if (!file.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || file.Text.Length == 0) continue;
            SyntaxNode root = CSharpSyntaxTree.ParseText(file.Text).GetRoot();
            SyntaxNode[] nodes = root.DescendantNodes().ToArray();
            MethodDeclarationSyntax[] methods = nodes.OfType<MethodDeclarationSyntax>().ToArray();
            var declaredTypes = new HashSet<string>(nodes.OfType<TypeDeclarationSyntax>().Select(type => type.Identifier.ValueText), StringComparer.Ordinal);
            var threadBodies = new List<TextSpan>();
            var uncertainBodies = new List<TextSpan>();
            var factoryCallbacks = new List<InvocationExpressionSyntax>();
            if (mode == DeadLoopMode.EnterOnly)
            {
                var unresolvedThreads = new List<SyntaxNode>();
                CollectEntryThreadBodies(nodes, methods, declaredTypes, threadBodies, uncertainBodies, factoryCallbacks, unresolvedThreads);
                foreach (SyntaxNode unresolved in unresolvedThreads)
                    foundWarnings.Add($"{file.Path} 的 {GetMethodName(unresolved)} 里有 {Display(unresolved)} 疑似线程，看不清线程体，未判定为死循环");
            }
            else
            {
                SyntaxNode? unresolved = CollectThreadBodies(nodes, methods, declaredTypes, threadBodies, uncertainBodies, factoryCallbacks);
                if (unresolved is not null) return UnresolvedThreadDetail(file.Path, unresolved, pluginId);
            }

            foreach (InvocationExpressionSyntax factory in factoryCallbacks)
                foundWarnings.Add($"{file.Path} 的 {GetName(factory.Expression)} 返回的委托被当作线程体，看不清内容");
            bool warned = factoryCallbacks.Count > 0;
            foreach (SyntaxNode node in nodes)
            {
                string? loop = DescribeLoop(node);
                if (loop is null) continue;
                if (mode == DeadLoopMode.EnterOnly && !IsInsideEntry(node)) continue;
                if (threadBodies.Any(range => range.Contains(node.Span))) continue;

                if (uncertainBodies.Any(range => range.Contains(node.Span)))
                {
                    if (!warned) foundWarnings.Add($"{file.Path} 有循环在疑似线程上下文里，未判定为死循环");
                    warned = true;
                    continue;
                }

                if (mode == DeadLoopMode.EnterOnly)
                    return $"{file.Path} 的 Enter 里有 {loop}：Enter 在主线程跑，循环不退出就锁死服务端。确认要跑就 plugins enable {pluginId} -f";
                return WholeFileDetail(file.Path, node, loop, pluginId);
            }
        }

        return null;
    }

    private static void CollectEntryThreadBodies(SyntaxNode[] nodes, MethodDeclarationSyntax[] methods, HashSet<string> declaredTypes,
        List<TextSpan> threadBodies, List<TextSpan> uncertainBodies, List<InvocationExpressionSyntax> factoryCallbacks, List<SyntaxNode> unresolvedThreads) =>
        CollectThreadBodies(nodes, methods, declaredTypes, threadBodies, uncertainBodies, factoryCallbacks, unresolvedThreads);

    private static SyntaxNode? CollectThreadBodies(SyntaxNode[] nodes, MethodDeclarationSyntax[] methods, HashSet<string> declaredTypes,
        List<TextSpan> threadBodies, List<TextSpan> uncertainBodies, List<InvocationExpressionSyntax> factoryCallbacks, List<SyntaxNode>? unresolvedThreads = null)
    {
        LocalFunctionStatementSyntax[] localFunctions = nodes.OfType<LocalFunctionStatementSyntax>().ToArray();
        VariableDeclaratorSyntax[] variables = nodes.OfType<VariableDeclaratorSyntax>().ToArray();
        var knownBodies = new List<SyntaxNode>();
        var uncertainCallbacks = new List<SyntaxNode>();
        foreach (SyntaxNode node in nodes)
        {
            // Enter 档不把普通回调当线程；WholeFile 档保留疑似线程的宽松放行。
            if (TryGetThreadCallback(node, declaredTypes, out ExpressionSyntax? callback))
            {
                // 无回调参数的 Timer 构造没有可扫描的回调。
                if (callback is null) continue;
                callback = Unwrap(callback);
                if (TryGetAnonymousBody(callback) is SyntaxNode body)
                {
                    knownBodies.Add(body);
                    continue;
                }

                if (callback is InvocationExpressionSyntax factory)
                {
                    if (GetName(factory.Expression) is string factoryName)
                        CollectNamedTargets(factory.Expression, factoryName, methods, localFunctions, uncertainCallbacks);
                    if (unresolvedThreads is null || IsInsideEntry(factory)) factoryCallbacks.Add(factory);
                    continue;
                }

                string? methodName = GetName(callback);
                if (methodName is null)
                {
                    bool resolved = callback is ObjectCreationExpressionSyntax wrapper
                        && GetCallbackArgument(wrapper.ArgumentList) is ExpressionSyntax wrapped
                        && CollectUncertainCallback(wrapped, methods, localFunctions, variables, uncertainCallbacks);
                    if (!resolved && unresolvedThreads is not null)
                    {
                        uncertainBodies.Add(callback.Span);
                        if (IsInsideEntry(callback)) unresolvedThreads.Add(callback);
                    }
                    continue;
                }
                SyntaxNode[] localBodies = FindLocalBodies(localFunctions, methodName, callback).ToArray();
                if (localBodies.Length > 0)
                {
                    uncertainCallbacks.AddRange(localBodies);
                    continue;
                }

                MethodDeclarationSyntax[] matches = FindMethods(methods, methodName, callback).ToArray();
                if (matches.Length > 0)
                {
                    foreach (MethodDeclarationSyntax match in matches)
                    {
                        if (match.Body is not null) knownBodies.Add(match.Body);
                        else if (match.ExpressionBody is not null) knownBodies.Add(match.ExpressionBody.Expression);
                    }

                    if (matches.Any(match => match.Body is not null || match.ExpressionBody is not null)) continue;
                }

                if (CollectUncertainCallback(callback, methods, localFunctions, variables, uncertainCallbacks)) continue;
                if (unresolvedThreads is null) return callback;
                uncertainBodies.Add(callback.Span);
                if (IsInsideEntry(callback)) unresolvedThreads.Add(callback);
                continue;
            }

            if (unresolvedThreads is not null) continue;
            if (node is InvocationExpressionSyntax invocation)
            {
                foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
                    CollectUncertainCallback(argument.Expression, methods, localFunctions, variables, uncertainCallbacks);

                CollectReflectionTarget(invocation, methods, uncertainCallbacks);
            }
            else if (node is BaseObjectCreationExpressionSyntax creation && creation.ArgumentList is not null)
            {
                foreach (ArgumentSyntax argument in creation.ArgumentList.Arguments)
                    CollectUncertainCallback(argument.Expression, methods, localFunctions, variables, uncertainCallbacks);
            }
        }

        foreach (SyntaxNode body in knownBodies)
        {
            AwaitExpressionSyntax[] awaits = body.DescendantNodesAndSelf().OfType<AwaitExpressionSyntax>().ToArray();
            if (awaits.Length == 0)
            {
                threadBodies.Add(body.Span);
                continue;
            }

            uncertainCallbacks.Add(body);
            foreach (AwaitExpressionSyntax awaited in awaits)
            {
                if (Unwrap(awaited.Expression) is InvocationExpressionSyntax call && GetName(call.Expression) is string name)
                    CollectNamedTargets(call.Expression, name, methods, localFunctions, uncertainCallbacks);
            }
        }

        var visited = new HashSet<TextSpan>();
        foreach (SyntaxNode body in knownBodies) CollectLocalCalls(body, localFunctions, uncertainCallbacks);
        for (int index = 0; index < uncertainCallbacks.Count; index++)
        {
            SyntaxNode body = uncertainCallbacks[index];
            if (!visited.Add(body.Span)) continue;
            uncertainBodies.Add(body.Span);
            CollectLocalCalls(body, localFunctions, uncertainCallbacks);
        }

        return null;
    }

    private static bool TryGetThreadCallback(SyntaxNode node, HashSet<string> declaredTypes, out ExpressionSyntax? callback)
    {
        callback = null;
        if (node is ObjectCreationExpressionSyntax creation && IsThreadType(creation.Type, declaredTypes))
        {
            callback = GetCallbackArgument(creation.ArgumentList);
            return true;
        }

        if (node is ImplicitObjectCreationExpressionSyntax implicitCreation && IsImplicitThreadCreation(implicitCreation, declaredTypes))
        {
            callback = GetCallbackArgument(implicitCreation.ArgumentList);
            return true;
        }

        if (node is not InvocationExpressionSyntax invocation || invocation.Expression is not MemberAccessExpressionSyntax member)
            return false;

        string name = member.Name.Identifier.ValueText;
        string? receiver = GetName(member.Expression);
        bool known = (name == "Run" && receiver == "Task")
            || (name == "StartNew" && member.Expression is MemberAccessExpressionSyntax factory
                && factory.Name.Identifier.ValueText == "Factory" && GetName(factory.Expression) == "Task")
            || (name == "QueueUserWorkItem" && receiver == "ThreadPool");
        if (known) callback = GetCallbackArgument(invocation.ArgumentList);
        return known;
    }

    private static ExpressionSyntax? GetCallbackArgument(ArgumentListSyntax? list)
    {
        if (list is null) return null;
        return list.Arguments.FirstOrDefault(argument => argument.NameColon?.Name.Identifier.ValueText is
            "start" or "action" or "function" or "callBack" or "callback")?.Expression
            ?? list.Arguments.FirstOrDefault()?.Expression;
    }

    private static bool IsThreadType(TypeSyntax? type, HashSet<string> declaredTypes) =>
        GetName(type) is string name && name is "Thread" or "Timer" && !declaredTypes.Contains(name);

    private static bool IsImplicitThreadCreation(ImplicitObjectCreationExpressionSyntax creation, HashSet<string> declaredTypes)
    {
        TypeSyntax? type = creation.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } } => declaration.Type,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => property.Type,
            AssignmentExpressionSyntax assignment when assignment.Right == creation => FindAssignedType(assignment),
            _ => null,
        };
        return IsThreadType(type, declaredTypes);
    }

    private static TypeSyntax? FindAssignedType(AssignmentExpressionSyntax assignment)
    {
        ExpressionSyntax left = Unwrap(assignment.Left);
        string? name = left switch
        {
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
            _ => null,
        };
        if (name is null) return null;
        TypeDeclarationSyntax? owner = assignment.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (owner is null) return null;
        if (left is IdentifierNameSyntax)
        {
            VariableDeclaratorSyntax? local = owner.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .Where(variable => variable.Identifier.ValueText == name && variable.SpanStart < assignment.SpanStart
                    && variable.Parent?.Parent is LocalDeclarationStatementSyntax && IsInScope(variable, assignment))
                .OrderByDescending(variable => variable.SpanStart).FirstOrDefault();
            if (local?.Parent is VariableDeclarationSyntax declaration) return declaration.Type;
        }
        foreach (FieldDeclarationSyntax field in owner.Members.OfType<FieldDeclarationSyntax>())
        {
            if (field.Declaration.Variables.Any(variable => variable.Identifier.ValueText == name)) return field.Declaration.Type;
        }
        return owner.Members.OfType<PropertyDeclarationSyntax>().FirstOrDefault(property => property.Identifier.ValueText == name)?.Type;
    }

    private static bool CollectUncertainCallback(ExpressionSyntax expression, MethodDeclarationSyntax[] methods,
        LocalFunctionStatementSyntax[] localFunctions, VariableDeclaratorSyntax[] variables, List<SyntaxNode> bodies)
    {
        expression = Unwrap(expression);
        if (TryGetAnonymousBody(expression) is SyntaxNode body)
        {
            bodies.Add(body);
            return true;
        }

        string? name = GetName(expression);
        if (name is null) return false;
        int originalCount = bodies.Count;
        CollectNamedTargets(expression, name, methods, localFunctions, bodies);
        if (expression is IdentifierNameSyntax)
        {
            foreach (VariableDeclaratorSyntax variable in variables)
            {
                if (variable.Identifier.ValueText != name || variable.Initializer is null) continue;
                if (!IsInScope(variable, expression)) continue;
                ExpressionSyntax initializer = Unwrap(variable.Initializer.Value);
                if (TryGetAnonymousBody(initializer) is SyntaxNode delegateBody) bodies.Add(delegateBody);
                else if (GetName(initializer) is string target) CollectNamedTargets(initializer, target, methods, localFunctions, bodies);
            }
        }

        return bodies.Count > originalCount;
    }

    private static void CollectNamedTargets(ExpressionSyntax expression, string name, MethodDeclarationSyntax[] methods,
        LocalFunctionStatementSyntax[] localFunctions, List<SyntaxNode> bodies)
    {
        bodies.AddRange(FindLocalBodies(localFunctions, name, expression));
        foreach (MethodDeclarationSyntax method in FindMethods(methods, name, expression))
        {
            if (method.Body is not null) bodies.Add(method.Body);
            else if (method.ExpressionBody is not null) bodies.Add(method.ExpressionBody.Expression);
        }
    }

    private static IEnumerable<MethodDeclarationSyntax> FindMethods(MethodDeclarationSyntax[] methods, string name, SyntaxNode reference)
    {
        TypeDeclarationSyntax? owner = reference.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (reference is MemberAccessExpressionSyntax { Expression: not (ThisExpressionSyntax or BaseExpressionSyntax) } member)
        {
            string? receiver = GetName(member.Expression);
            return methods.Where(method => method.Identifier.ValueText == name
                && method.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Identifier.ValueText == receiver);
        }

        return methods.Where(method => method.Identifier.ValueText == name
            && method.FirstAncestorOrSelf<TypeDeclarationSyntax>() == owner);
    }

    private static IEnumerable<SyntaxNode> FindLocalBodies(LocalFunctionStatementSyntax[] functions, string name, SyntaxNode reference)
    {
        if (reference is MemberAccessExpressionSyntax) yield break;
        foreach (LocalFunctionStatementSyntax function in functions)
        {
            if (function.Identifier.ValueText != name || !IsInScope(function, reference)) continue;
            if (function.Body is not null) yield return function.Body;
            else if (function.ExpressionBody is not null) yield return function.ExpressionBody.Expression;
        }
    }

    private static bool IsInScope(SyntaxNode declaration, SyntaxNode reference)
    {
        SyntaxNode? scope = declaration.Ancestors().FirstOrDefault(node => node is BlockSyntax or TypeDeclarationSyntax);
        return scope?.Span.Contains(reference.Span) == true;
    }

    private static void CollectLocalCalls(SyntaxNode body, LocalFunctionStatementSyntax[] functions, List<SyntaxNode> uncertainCallbacks)
    {
        foreach (InvocationExpressionSyntax invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (GetName(invocation.Expression) is string name)
                uncertainCallbacks.AddRange(FindLocalBodies(functions, name, invocation.Expression));
        }
    }

    private static void CollectReflectionTarget(InvocationExpressionSyntax invocation, MethodDeclarationSyntax[] methods, List<SyntaxNode> bodies)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax member
            || member.Name.Identifier.ValueText is not ("GetMethod" or "CreateDelegate")) return;
        foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
        {
            string? name = Unwrap(argument.Expression) switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
                InvocationExpressionSyntax call when GetName(call.Expression) == "nameof"
                    => GetName(call.ArgumentList.Arguments.FirstOrDefault()?.Expression),
                _ => null,
            };
            if (name is null) continue;
            foreach (MethodDeclarationSyntax method in methods)
            {
                if (method.Identifier.ValueText == name && method.Body is not null) bodies.Add(method.Body);
            }
        }
    }

    private static SyntaxNode? TryGetAnonymousBody(ExpressionSyntax expression) => expression switch
    {
        LambdaExpressionSyntax lambda => lambda.Body,
        AnonymousMethodExpressionSyntax anonymous => anonymous.Block,
        _ => null,
    };

    private static string? GetName(SyntaxNode? node) => node switch
    {
        SimpleNameSyntax name => name.Identifier.ValueText,
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        NullableTypeSyntax nullable => GetName(nullable.ElementType),
        _ => null,
    };

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => Unwrap(parenthesized.Expression),
        CastExpressionSyntax cast => Unwrap(cast.Expression),
        PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression) => Unwrap(postfix.Operand),
        _ => expression,
    };

    // 静态扫描无法确认 break 必定执行，恒真循环仍按命中处理。
    private static string? DescribeLoop(SyntaxNode node) => node switch
    {
        WhileStatementSyntax loop when IsAlwaysTrue(loop.Condition) => $"while ({Display(loop.Condition)})",
        ForStatementSyntax { Condition: null, Declaration: null, Initializers.Count: 0, Incrementors.Count: 0 } => "for (;;)",
        DoStatementSyntax loop when IsAlwaysTrue(loop.Condition) => $"do {{ }} while ({Display(loop.Condition)})",
        _ => null,
    };

    private static bool IsAlwaysTrue(ExpressionSyntax condition) => UnwrapParentheses(condition) switch
    {
        LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.TrueLiteralExpression),
        PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.LogicalNotExpression)
            => UnwrapParentheses(prefix.Operand).IsKind(SyntaxKind.FalseLiteralExpression),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalAndExpression)
            => IsAlwaysTrue(UnwrapParentheses(binary.Left)) && IsAlwaysTrue(UnwrapParentheses(binary.Right)),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.LogicalOrExpression)
            => IsAlwaysTrue(UnwrapParentheses(binary.Left)) || IsAlwaysTrue(UnwrapParentheses(binary.Right)),
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.EqualsExpression)
            => EqualLiteralValues(UnwrapParentheses(binary.Left), UnwrapParentheses(binary.Right)),
        BinaryExpressionSyntax binary when binary.Kind() is SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
            or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
            => CompareIntegerLiterals(binary),
        _ => false,
    };

    private static bool CompareIntegerLiterals(BinaryExpressionSyntax binary)
    {
        if (UnwrapParentheses(binary.Left) is not LiteralExpressionSyntax leftLiteral
            || UnwrapParentheses(binary.Right) is not LiteralExpressionSyntax rightLiteral
            || !leftLiteral.IsKind(SyntaxKind.NumericLiteralExpression)
            || !rightLiteral.IsKind(SyntaxKind.NumericLiteralExpression)
            || leftLiteral.Token.Value is not (sbyte or byte or short or ushort or int or uint or long or ulong)
            || rightLiteral.Token.Value is not (sbyte or byte or short or ushort or int or uint or long or ulong)) return false;

        decimal left = Convert.ToDecimal(leftLiteral.Token.Value);
        decimal right = Convert.ToDecimal(rightLiteral.Token.Value);
        return binary.Kind() switch
        {
            SyntaxKind.GreaterThanExpression => left > right,
            SyntaxKind.GreaterThanOrEqualExpression => left >= right,
            SyntaxKind.LessThanExpression => left < right,
            SyntaxKind.LessThanOrEqualExpression => left <= right,
            _ => false,
        };
    }

    private static bool EqualLiteralValues(ExpressionSyntax left, ExpressionSyntax right) =>
        left is LiteralExpressionSyntax leftLiteral && right is LiteralExpressionSyntax rightLiteral
        && (leftLiteral.IsKind(SyntaxKind.TrueLiteralExpression) && rightLiteral.IsKind(SyntaxKind.TrueLiteralExpression)
            || leftLiteral.IsKind(SyntaxKind.NumericLiteralExpression) && rightLiteral.IsKind(SyntaxKind.NumericLiteralExpression)
            && Equals(leftLiteral.Token.Value, rightLiteral.Token.Value));

    private static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
        return expression;
    }

    private static string Display(SyntaxNode node) => node.NormalizeWhitespace().ToString();

    private static bool IsEntry(MethodDeclarationSyntax method)
    {
        if (method.Identifier.ValueText != "Enter" || method.ParameterList.Parameters.Count != 1) return false;
        string? typeName = method.ParameterList.Parameters[0].Type?.ToString().Replace("global::", string.Empty).TrimEnd('?');
        return typeName?.Split('.').LastOrDefault() == "IPluginContext";
    }

    private static bool IsInsideEntry(SyntaxNode node)
    {
        MethodDeclarationSyntax? method = node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        return method is not null && IsEntry(method)
            && (method.Body?.Span.Contains(node.Span) == true || method.ExpressionBody?.Span.Contains(node.Span) == true);
    }

    private static string GetMethodName(SyntaxNode node) =>
        node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText
        ?? node.Ancestors().OfType<LocalFunctionStatementSyntax>().FirstOrDefault()?.Identifier.ValueText
        ?? node.Ancestors().OfType<ConstructorDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText
        ?? GetAccessorName(node.Ancestors().OfType<AccessorDeclarationSyntax>().FirstOrDefault())
        ?? "方法体外";

    private static string? GetAccessorName(AccessorDeclarationSyntax? accessor) => accessor?.Parent?.Parent switch
    {
        PropertyDeclarationSyntax property => $"{property.Identifier.ValueText}.{accessor.Keyword.ValueText}",
        IndexerDeclarationSyntax => $"this.{accessor.Keyword.ValueText}",
        EventDeclarationSyntax eventDeclaration => $"{eventDeclaration.Identifier.ValueText}.{accessor.Keyword.ValueText}",
        _ => accessor?.Keyword.ValueText,
    };

    private static string UnresolvedThreadDetail(string path, SyntaxNode node, string pluginId) =>
        $"{path} 里有 {Display(node)} 疑似线程，看不清线程体：无法确认里面有没有死循环，按拒处理。确认要跑就 plugins enable {pluginId} -f";

    private static string WholeFileDetail(string path, SyntaxNode node, string hit, string pluginId) =>
        $"{path} 的 {GetMethodName(node)} 里有 {hit}：不在独立线程里，加载后锁死服务端主线程。确认要跑就 plugins enable {pluginId} -f";
}
