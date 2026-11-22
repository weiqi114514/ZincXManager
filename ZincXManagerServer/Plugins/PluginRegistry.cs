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

            ReadDecl(manifest, gate);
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

    /// <summary>读并校验一个包的 decl；不通过就落成被拒状态。</summary>
    private static void ReadDecl(PluginManifest manifest, PluginGateResult gate)
    {
        if (manifest.ProvidesDecl.Count == 0)
        {
            return;
        }

        PluginSource? source = gate.Source;
        if (source is null)
        {
            MarkRejected(manifest.Id, PluginErrors.PackageBroken, "门禁结果里没有包内容，读不到 decl");
            return;
        }

        List<DeclFile> files = new();
        foreach (string relativePath in manifest.ProvidesDecl)
        {
            string? text = source.ReadText(relativePath);
            if (text is null)
            {
                MarkRejected(manifest.Id, PluginErrors.DeclInvalid, $"decl 文件读不到：{relativePath}");
                return;
            }

            files.Add(new DeclFile(relativePath, text));
        }

        DeclCheckResult check = DeclContract.Check(files);
        if (!check.Passed)
        {
            MarkRejected(manifest.Id, check.ErrorCode, check.Detail);
            return;
        }

        lock (_gate)
        {
            _declTexts[manifest.Id] = new List<string>(check.Texts);
            _declNamespaces[manifest.Id] = new List<string>(check.Namespaces);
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

        PluginHost host = CreateHost(manifest, compiled.AssemblyBytes);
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

        Logger.Log(LogLevel.Info, $"[plugin] {id} 已进入（api {manifest.ProvidesApi}，{compiled.ElapsedMilliseconds} ms）");
    }

    /// <summary>载入程序集并构造宿主；程序集引用留在独立栈帧里，避免回落到调用方。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PluginHost CreateHost(PluginManifest manifest, byte[] assemblyBytes)
    {
        var loadContext = new PluginLoadContext(manifest.Id);
        Assembly assembly = loadContext.LoadFromBytes(assemblyBytes);
        PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.ProvidesApi, manifest.Id);
        if (!entry.Success || entry.EntryType is null)
        {
            throw new InvalidOperationException($"入口不可用：{entry.ErrorCode} {entry.Detail}");
        }

        if (Activator.CreateInstance(entry.EntryType) is not IZxmPlugin instance)
        {
            throw new InvalidOperationException("入口实例不是 IZxmPlugin");
        }

        return new PluginHost(manifest, loadContext, instance, _dependencies);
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

    /// <summary>插件对外 api 版本，形如 api1；未过门禁的显示 -。</summary>
    private static string VersionOf(string id)
    {
        lock (_gate)
        {
            return _manifests.TryGetValue(id, out PluginManifest? manifest) ? $"api{manifest.ProvidesApi}" : "-";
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
