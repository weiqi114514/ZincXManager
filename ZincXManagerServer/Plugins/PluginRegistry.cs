using System; // 基础类型 / 常用静态方法
using System.Collections.Generic; // 列表、字典
using System.IO; // 目录枚举与路径拼接
using System.Reflection; // Assembly
using System.Runtime.CompilerServices; // NoInlining
using ZincXManager.PluginApi; // IZxmPlugin、IPluginService
using ZincXManagerServer.Modules; // ModuleRegistry：插件系统的启用判据
using ZincXManagerShared.Command; // CommandHandler
using ZincXManagerShared.FileIO; // ZFile
using ZincXManagerShared.Logging; // Logger、LogLevel
using ZincXManagerShared.Modules; // ModuleIds.FuncPlugin

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 插件注册表：发现 plugins/ 下的包、过门禁、排依赖图、逐个编译并启动宿主，以及 plugins 命令。
/// <para>只在 <see cref="StartAt"/> 里查一次目录；其它入口一律不碰文件系统枚举。</para>
/// <para>本类不做业务判断，也不直接编解码协议；失败一律记日志并落成状态。</para>
/// </summary>
internal static class PluginRegistry
{
    /// <summary>插件目录名，相对 ZXMS 进程所在目录。</summary>
    internal const string DirectoryName = "plugins";

    /// <summary>注册的命令名。</summary>
    internal const string CommandName = "plugins";

    private static readonly object _gate = new(); // 保护下面四个集合与 _started
    private static readonly List<PluginHost> _hosts = new(); // 已进入的宿主，按启动顺序
    private static readonly List<string> _startOrder = new(); // 实际进入成功的 id，按启动顺序
    private static readonly List<PluginState> _states = new(); // 全部发现结果，含被拒与等待依赖
    private static readonly Dictionary<string, PluginManifest> _manifests = new(StringComparer.Ordinal); // id → 清单
    private static readonly Dictionary<string, PluginSource> _sources = new(StringComparer.Ordinal); // id → 包内容
    private static readonly Dictionary<string, PluginGateResult> _gates = new(StringComparer.Ordinal); // id → 门禁结果
    private static readonly Dictionary<string, List<string>> _declTexts = new(StringComparer.Ordinal); // id → decl 源文本
    private static readonly Dictionary<string, List<string>> _declNamespaces = new(StringComparer.Ordinal); // id → decl 命名空间
    private static readonly DependencySource _dependencies = new(); // 给宿主用的前置查询口
    private static string _root = string.Empty; // plugins 根目录绝对路径
    private static bool _started; // 已启动过：重复 Start 直接忽略

    /// <summary>已启动的宿主，按启动顺序。</summary>
    internal static IReadOnlyList<PluginHost> Hosts
    {
        get
        {
            lock (_gate)
            {
                return _hosts.ToArray();
            }
        }
    }

    /// <summary>实际进入成功的插件 id，按启动顺序；用于验收启动次序，不做业务判断。</summary>
    internal static IReadOnlyList<string> StartOrder
    {
        get
        {
            lock (_gate)
            {
                return _startOrder.ToArray();
            }
        }
    }

    /// <summary>全部发现结果，含被拒与等待依赖。</summary>
    internal static IReadOnlyList<PluginState> States
    {
        get
        {
            lock (_gate)
            {
                return _states.ToArray();
            }
        }
    }

    /// <summary>本次启动使用的 plugins 根目录；未启动时为空串。</summary>
    internal static string PluginRoot
    {
        get
        {
            lock (_gate)
            {
                return _root;
            }
        }
    }

    /// <summary>按进程目录下的 <c>plugins</c> 启动插件系统。</summary>
    /// <param name="config">服务端配置；本版插件根目录固定在进程目录下，参数留着给将来取配置键。</param>
    /// <remarks>
    /// 启用判据由调用方 Program.cs 判：<c>!IsDisabled(fn.plugin) &amp;&amp; !IsHalf(fn.plugin)</c>。
    /// 不能用 <c>ModuleRegistry.IsOn</c>：它查的是已装配的 ServerModule 表（ModuleRegistry.cs:89），
    /// 插件系统没有 ServerModule 实例，用 IsOn 会恒为 false，插件系统永远起不来；
    /// 将来若给 fn.plugin 补了 ServerModule，判据必须换回 IsOn，否则口径会漂。
    /// <c>fn.plugin:half</c> 按不启动处理。
    /// </remarks>
    internal static void Start(ZFile? config = null)
    {
        _ = config;
        StartAt(Path.Combine(AppContext.BaseDirectory, DirectoryName));
    }

    /// <summary>在指定根目录启动插件系统；重复调用只生效一次。</summary>
    /// <param name="pluginRoot">plugins 根目录绝对路径。</param>
    /// <returns>首次启动返回 true；已经启动过返回 false。</returns>
    internal static bool StartAt(string pluginRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginRoot);

        lock (_gate)
        {
            if (_started)
            {
                Logger.Log(LogLevel.Warning, "[plugin] 插件系统已经启动过，重复启动被忽略");
                return false;
            }

            _started = true;
            _root = pluginRoot;
        }

        if (!Directory.Exists(pluginRoot))
        {
            Logger.Log(LogLevel.Info, $"[plugin] 没有插件目录：{pluginRoot}，按空目录处理（不创建目录）");
            return true;
        }

        Logger.Log(LogLevel.Info, $"[plugin] 插件目录：{pluginRoot}");

        // 只在这一次枚举目录；Start 之后全程不再碰文件系统
        List<string> packages = CollectPackages(pluginRoot);
        Dictionary<string, PluginGateResult> passed = new(StringComparer.Ordinal);
        List<PluginManifest> manifests = new();
        List<string> reserved = new();

        foreach (string package in packages)
        {
            PluginGateResult gate = PluginGate.Check(package, reserved);
            if (!gate.Passed)
            {
                string rejectedId = gate.Manifest?.Id ?? Path.GetFileNameWithoutExtension(package); // 报错用名字兜底
                MarkRejected(rejectedId, gate.ErrorCode, gate.Detail);
                continue;
            }

            PluginManifest manifest = gate.Manifest!;
            reserved.Add(manifest.Id);
            passed[manifest.Id] = gate;
            manifests.Add(manifest);

            foreach (string warning in gate.Warnings)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] {manifest.Id}：{warning}");
            }

            RecordContracts(manifest, gate);
        }

        DependencyGraphResult graph = DependencyGraph.Build(manifests);
        foreach (GraphReject reject in graph.Rejects)
        {
            MarkRejected(reject.Id, reject.ErrorCode, reject.Reason);
        }

        lock (_gate)
        {
            foreach (string id in passed.Keys)
            {
                _manifests[id] = passed[id].Manifest!;
                _sources[id] = passed[id].Source!;
                _gates[id] = passed[id];
            }
        }

        PluginCompiler compiler = new(pluginRoot);
        foreach (string id in graph.Order)
        {
            Launch(compiler, id);
        }

        Logger.Log(LogLevel.Info, $"[plugin] 本次启动：发现 {packages.Count} 个包，运行 {Hosts.Count} 个，其余见 plugins 命令");
        return true;
    }

    /// <summary>停止并卸载全部插件：逆序退出，置空静态集合；单个失败不影响其它。</summary>
    /// <remarks>启用判据同 <see cref="Start"/>：模块关闭时从未启动，Stop 只做清空，不碰模块状态。</remarks>
    internal static void Stop()
    {
        lock (_gate)
        {
            for (int i = _hosts.Count - 1; i >= 0; i--)
            {
                PluginHost host = _hosts[i];
                try
                {
                    if (host.Exit())
                    {
                        host.State.Kind = PluginStateKind.Stopped;
                        host.State.Detail = null;
                    }
                    else
                    {
                        host.State.Kind = PluginStateKind.Residue;
                        host.State.Detail = "退出后内存未释放";
                    }
                }
                catch (Exception ex)
                {
                    host.State.Kind = PluginStateKind.Residue;
                    host.State.Detail = ex.Message;
                    Logger.Log(LogLevel.Error, $"[plugin] {host.Id} 退出时抛异常：{ex.Message}");
                }
            }

            _hosts.Clear();
            _startOrder.Clear();
            _states.Clear();
            _manifests.Clear();
            _sources.Clear();
            _gates.Clear();
            _declTexts.Clear();
            _declNamespaces.Clear();
            _started = false;
        }
    }

    /// <summary>注册 plugins 命令，由接线方在装配命令表时调用。</summary>
    /// <param name="cmd">命令表。</param>
    internal static void RegisterCommands(CommandHandler cmd)
    {
        ArgumentNullException.ThrowIfNull(cmd);
        cmd.Register(CommandName, _ => PrintStatus(), "列出插件与状态", CommandName);
    }

    /// <summary>枚举 plugins 根目录下的 zip 与解包目录；点开头的（.cache / .tools）跳过。</summary>
    private static List<string> CollectPackages(string pluginRoot)
    {
        List<string> packages = new();
        foreach (FileSystemInfo info in new DirectoryInfo(pluginRoot).EnumerateFileSystemInfos())
        {
            if (info.Name.StartsWith('.'))
            {
                continue;
            }

            if (info is DirectoryInfo)
            {
                packages.Add(info.FullName);
                continue;
            }

            if (string.Equals(info.Extension, ".zip", StringComparison.OrdinalIgnoreCase))
            {
                packages.Add(info.FullName);
            }
        }

        packages.Sort(StringComparer.Ordinal);
        return packages;
    }

    /// <summary>
    /// 记下门 4 已经算好的契约面：导出命名空间与注入文本都从 <see cref="PluginGateResult"/> 取。
    /// </summary>
    /// <param name="manifest">已过门禁的清单。</param>
    /// <param name="gate">门禁结果，契约面在门 4 里已扫过一遍。</param>
    /// <remarks>这里不再自己扫包：同一件事扫两遍必然出现两套口径，门 4 的结果就是唯一口径。</remarks>
    private static void RecordContracts(PluginManifest manifest, PluginGateResult gate)
    {
        if (gate.ContractTexts.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            _declTexts[manifest.Id] = new List<string>(gate.ContractTexts);
            _declNamespaces[manifest.Id] = new List<string>(gate.ExportNamespaces);
        }
    }

    /// <summary>编译并启动一个插件；任一步失败都落成对应状态，不抛出。</summary>
    private static void Launch(PluginCompiler compiler, string id)
    {
        PluginManifest manifest;
        PluginSource source;
        string manifestPath;
        lock (_gate)
        {
            manifest = _manifests[id];
            source = _sources[id];
            manifestPath = _gates[id].ManifestPath;
        }

        DeclInjection injection = DeclContract.Resolve(manifest, BuildProviders());
        if (!injection.Ready)
        {
            AddState(new PluginState(id, PluginStateKind.WaitingDeps)
            {
                UpstreamId = injection.BlockedPluginId,
                Reason = WaitingReason.UpstreamClosed,
                Detail = injection.StatusText,
            });
            Logger.Log(LogLevel.Warning, $"[plugin] {id}：{injection.StatusText}");
            return;
        }

        PluginCompileResult compiled = compiler.Compile(manifest, source, manifestPath, injection.DeclTexts, default);
        if (!compiled.Success)
        {
            AddState(new PluginState(id, PluginStateKind.CompileFailed)
            {
                ErrorCode = compiled.ErrorCode,
                Detail = compiled.Detail,
            });
            Logger.Log(LogLevel.Warning,
                $"[plugin] {id} 编译失败：{compiled.ErrorCode} {compiled.Detail}（{compiled.ElapsedMilliseconds} ms）");
            return;
        }

        if (compiled.AssemblyBytes is null)
        {
            AddState(new PluginState(id, PluginStateKind.CompileFailed) { ErrorCode = PluginErrors.CompileError, Detail = "编译成功但没有程序集字节" });
            Logger.Log(LogLevel.Error, $"[plugin] {id} 编译成功却没有程序集字节，已跳过");
            return;
        }

        // 载入与契约校验；任一步不通过都在方法内卸掉装配上下文，这里只落状态，不往 _hosts 里放半成品
        PluginHost? host = CreateHost(manifest, compiled.AssemblyBytes, out string rejectCode, out string rejectDetail);
        if (host is null)
        {
            MarkRejected(id, rejectCode, rejectDetail);
            return;
        }

        if (!host.TryEnter(out string errorCode, out string detail))
        {
            host.State.ErrorCode = errorCode;
            host.State.Detail = detail;
            AddState(host.State);
            LookupState(id).Kind = PluginStateKind.CompileFailed;
            Logger.Log(LogLevel.Error, $"[plugin] {id} 进入失败：{errorCode} {detail}");
            lock (_gate)
            {
                _hosts.Add(host); // 交给 Stop 统一 Exit，避免装配上下文泄漏
            }

            return;
        }

        host.State.Kind = PluginStateKind.Running;
        lock (_gate)
        {
            _hosts.Add(host);
            _startOrder.Add(id);
            _states.RemoveAll(state => string.Equals(state.Id, id, StringComparison.Ordinal));
            _states.Add(host.State);
        }

        Logger.Log(LogLevel.Info, $"[plugin] {id} 已进入（{compiled.ElapsedMilliseconds} ms）");
    }

    /// <summary>载入程序集、校验契约标记并构造宿主；失败时卸掉装配上下文，不留半成品。</summary>
    /// <param name="manifest">已过门禁的清单。</param>
    /// <param name="assemblyBytes">编译产物字节。</param>
    /// <param name="errorCode">失败时的错误码。</param>
    /// <param name="detail">失败时的中文原因。</param>
    /// <returns>可进入的宿主；失败返回 null。</returns>
    /// <remarks>程序集引用留在独立栈帧里，避免回落到调用方；失败路径一律先 Unload 再返回。</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost? CreateHost(PluginManifest manifest, byte[] assemblyBytes, out string errorCode, out string detail)
    {
        var loadContext = new PluginLoadContext(manifest.Id);
        try
        {
            Assembly assembly = loadContext.LoadFromBytes(assemblyBytes);
            PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.Id);
            if (!entry.Success || entry.EntryType is null)
            {
                errorCode = entry.ErrorCode ?? PluginErrors.EntryMissing;
                detail = entry.Detail ?? "入口不可用";
                loadContext.Unload();
                return null;
            }

            // E145 双向校验：契约标记与实现必须互相对应，校验不过就在实例化之前收住
            if (VerifyServiceMarkers(assembly, manifest.Id) is string mismatch)
            {
                errorCode = PluginErrors.ProxyMismatch;
                detail = mismatch;
                loadContext.Unload();
                return null;
            }

            if (Activator.CreateInstance(entry.EntryType) is not IZxmPlugin instance)
            {
                errorCode = PluginErrors.EntryNotConstructible;
                detail = $"入口实例不是 IZxmPlugin：{entry.EntryType.FullName}";
                loadContext.Unload();
                return null;
            }

            errorCode = string.Empty;
            detail = string.Empty;
            return new PluginHost(manifest, loadContext, instance, _dependencies, ReadProxyFactories(assembly));
        }
        catch (Exception ex)
        {
            // 载入期异常（缺依赖程序集、构造抛错…）同样要收住，否则一个坏包能把整轮启动带崩
            errorCode = PluginErrors.EnterFailed;
            detail = $"{ex.GetType().Name}：{ex.Message}";
            loadContext.Unload();
            return null;
        }
    }

    /// <summary>
    /// 读插件程序集里生成的代理工厂表；没有生成物（包内没写 [ZxmProxy]）时返回空表。
    /// </summary>
    /// <param name="assembly">插件编译产物。</param>
    /// <returns>键为 pluginId|接口全名 的工厂表，永不为 null。</returns>
    /// <remarks>
    /// 必须 NoInlining：调用方帧里不能留装配上下文或程序集引用，否则卸载判定会误判残留。
    /// 生成器把表放在 <c>ZincXManager.PluginApi.Generated.PluginBootstrap.ProxyFactories</c>，直接强引用不到（生成器仅在插件编译单元里出现），只能反射读取。
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyDictionary<string, Func<IPluginService, object>> ReadProxyFactories(Assembly assembly)
    {
        var table = new Dictionary<string, Func<IPluginService, object>>(StringComparer.Ordinal); // 复制成宿主自己的表，卸载后不留插件侧引用
        Type? bootstrap = assembly.GetType("ZincXManager.PluginApi.Generated.PluginBootstrap", throwOnError: false);
        if (bootstrap?.GetField("ProxyFactories", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null)
            is IDictionary<string, Func<IPluginService, object>> generated)
        {
            foreach (KeyValuePair<string, Func<IPluginService, object>> pair in generated)
            {
                table[pair.Key] = pair.Value;
            }
        }

        return table;
    }

    /// <summary>
    /// E145 双向校验：<c>[ZxmService(id)]</c> 的类必须实现本包导出的契约接口，实现导出接口的类必须打标记。
    /// </summary>
    /// <param name="assembly">插件的编译产物。</param>
    /// <param name="pluginId">插件 id，也是导出命名空间的第一段。</param>
    /// <returns>null 表示通过；否则是中文原因。</returns>
    /// <remarks>
    /// 只在生产者侧判：导出接口定义在自己的程序集里，身份比较不跨装配上下文。
    /// 标记按属性全名比对而不是反射实例，避免插件程序集解析到另一份契约程序集时判假。
    /// </remarks>
    private static string? VerifyServiceMarkers(Assembly assembly, string pluginId)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t is not null).Select(t => t!).ToArray();
        }

        IReadOnlyList<string> exportedNamespaces = ExportedNamespaces(assembly);
        var exported = new List<Type>(); // 本包导出的契约接口
        foreach (Type type in types)
        {
            if (!type.IsInterface || !type.IsPublic)
            {
                continue;
            }

            string space = type.Namespace ?? string.Empty;
            foreach (string candidate in exportedNamespaces)
            {
                if (string.Equals(candidate, space, StringComparison.Ordinal))
                {
                    exported.Add(type);
                    break;
                }
            }
        }

        var marked = new List<Type>(); // 打了 [ZxmService(本包 id)] 的类
        foreach (Type type in types)
        {
            if (!type.IsClass || type.IsAbstract)
            {
                continue;
            }

            if (HasServiceMarker(type, pluginId))
            {
                marked.Add(type);
            }
        }

        foreach (Type type in marked)
        {
            bool implementsContract = false; // 该实现类是否落在导出契约上
            foreach (Type contract in exported)
            {
                if (contract.IsAssignableFrom(type))
                {
                    implementsContract = true;
                    break;
                }
            }

            if (!implementsContract)
            {
                return $"{type.FullName} 打了 [ZxmService(\"{pluginId}\")] 却没有实现任何导出接口";
            }
        }

        foreach (Type type in types)
        {
            if (!type.IsClass || type.IsAbstract)
            {
                continue;
            }

            Type? contract = null; // 该实现类命中的导出契约
            foreach (Type candidate in exported)
            {
                if (candidate.IsAssignableFrom(type))
                {
                    contract = candidate;
                    break;
                }
            }

            if (contract is null || marked.Contains(type))
            {
                continue;
            }

            return $"实现了 {contract.FullName} 却没有 [ZxmService(\"{pluginId}\")]";
        }

        return null;
    }

    /// <summary>取程序集上的 <c>[assembly: Export("命名空间")]</c> 名单。</summary>
    /// <param name="assembly">插件产物。</param>
    /// <returns>导出命名空间；没有标记时为空表。</returns>
    private static IReadOnlyList<string> ExportedNamespaces(Assembly assembly)
    {
        var namespaces = new List<string>();
        foreach (CustomAttributeData attribute in assembly.GetCustomAttributesData())
        {
            if (!string.Equals(attribute.AttributeType.FullName, typeof(ExportAttribute).FullName, StringComparison.Ordinal))
            {
                continue;
            }

            if (attribute.ConstructorArguments.Count == 1 &&
                attribute.ConstructorArguments[0].Value is string name &&
                name.Length > 0 &&
                !namespaces.Contains(name, StringComparer.Ordinal))
            {
                namespaces.Add(name);
            }
        }

        return namespaces;
    }

    /// <summary>类型是否打了指向本包的 <c>[ZxmService]</c>。</summary>
    /// <param name="type">待判类型。</param>
    /// <param name="pluginId">插件 id。</param>
    /// <returns>命中为 true。</returns>
    private static bool HasServiceMarker(Type type, string pluginId)
    {
        foreach (CustomAttributeData attribute in type.GetCustomAttributesData())
        {
            if (!string.Equals(attribute.AttributeType.FullName, typeof(ZxmServiceAttribute).FullName, StringComparison.Ordinal))
            {
                continue;
            }

            // 指向别家 id 的标记是消费者侧的写法，不参与生产者校验
            if (attribute.ConstructorArguments.Count == 1 &&
                attribute.ConstructorArguments[0].Value is string owner &&
                string.Equals(owner, pluginId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>按当前运行状态构造前置 decl 提供者。</summary>
    private static List<DeclProvider> BuildProviders()
    {
        List<DeclProvider> providers = new();
        lock (_gate)
        {
            foreach ((string id, List<string> texts) in _declTexts)
            {
                bool open = _hosts.Exists(host => string.Equals(host.Id, id, StringComparison.Ordinal));
                providers.Add(new DeclProvider(id, texts, _declNamespaces[id], open));
            }
        }

        return providers;
    }

    /// <summary>把一次发现失败落成状态并记日志。</summary>
    private static void MarkRejected(string id, string errorCode, string detail)
    {
        AddState(new PluginState(id, PluginStateKind.Rejected) { ErrorCode = errorCode, Detail = detail });
        Logger.Log(LogLevel.Warning, $"[plugin] {id} 未通过检查：{errorCode} {detail}");
    }

    /// <summary>追加一条状态；同一 id 只留最后一次。</summary>
    private static void AddState(PluginState state)
    {
        lock (_gate)
        {
            _states.RemoveAll(existing => string.Equals(existing.Id, state.Id, StringComparison.Ordinal));
            _states.Add(state);
        }
    }

    /// <summary>取已记录的状态；没有则新建一条。</summary>
    private static PluginState LookupState(string id)
    {
        lock (_gate)
        {
            foreach (PluginState state in _states)
            {
                if (string.Equals(state.Id, id, StringComparison.Ordinal))
                {
                    return state;
                }
            }
        }

        return new PluginState(id, PluginStateKind.Discovered);
    }

    /// <summary>plugins 命令：每个插件一行，空目录一行提示。</summary>
    private static void PrintStatus()
    {
        // 模块关着或半加载时插件系统没启动，说清楚比让服主以为「没有插件」更有用
        if (ModuleRegistry.IsDisabled(ModuleIds.FuncPlugin) || ModuleRegistry.IsHalf(ModuleIds.FuncPlugin))
        {
            Logger.Log(LogLevel.Info, "[plugin] 插件系统未启用（模块 fn.plugin 关闭）");
            return;
        }

        IReadOnlyList<PluginState> states = States;
        if (states.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[plugin] 没有发现插件");
            return;
        }

        string[] lines = new string[states.Count];
        for (int i = 0; i < states.Count; i++)
        {
            PluginState state = states[i];
            lines[i] = $"[plugin] {state.Id} {VersionOf(state.Id)} {state.Describe()}";
        }

        Logger.Log(LogLevel.Info, string.Join('\n', lines), LogLayout.NewLine);
    }

    /// <summary>插件自身版本号，形如 0.2.1；未过门禁的显示 -。</summary>
    /// <remarks>F 版没有 api 世代号，插件的 version 就是唯一版本概念。</remarks>
    private static string VersionOf(string id)
    {
        lock (_gate)
        {
            return _manifests.TryGetValue(id, out PluginManifest? manifest) ? manifest.Version : "-";
        }
    }

    /// <summary>宿主的前置查询口：只读注册表，不反向依赖宿主。</summary>
    private sealed class DependencySource : IPluginDependencySource
    {
        /// <summary>取正在运行的前置服务；未运行返回 null。</summary>
        public IPluginService? FindService(string pluginId)
        {
            lock (_gate)
            {
                foreach (PluginHost host in _hosts)
                {
                    if (string.Equals(host.Id, pluginId, StringComparison.Ordinal))
                    {
                        return host.Service;
                    }
                }
            }

            return null;
        }

        /// <summary>取前置当前状态；没发现返回 null。</summary>
        public PluginState? FindState(string pluginId)
        {
            lock (_gate)
            {
                foreach (PluginState state in _states)
                {
                    if (string.Equals(state.Id, pluginId, StringComparison.Ordinal))
                    {
                        return state;
                    }
                }
            }

            return null;
        }
    }
}
