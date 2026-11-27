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

    /// <summary>裸名重载命令；带 id 时只重编重载一个。</summary>
    internal const string ReloadCommandName = "reload";

    /// <summary>物理关闭后缀：zip 原名加上它即视为关闭；目录形态不改名。</summary>
    internal const string DisabledSuffix = ".dis";

    /// <summary>强制关闭参数：<c>plugins disable &lt;id&gt; -f</c>。</summary>
    private const string ForceFlag = "-f";

    /// <summary>模块关闭或半加载时的统一提示，与 <see cref="PrintStatus"/> 同一句。</summary>
    private const string DisabledNotice = "[plugin] 插件系统未启用（模块 fn.plugin 关闭）";

    private static readonly object _gate = new(); // 保护下面四个集合与 _started
    private static readonly List<PluginHost> _hosts = new(); // 已进入的宿主，按启动顺序
    private static readonly List<string> _startOrder = new(); // 实际进入成功的 id，按启动顺序
    private static readonly List<PluginState> _states = new(); // 全部发现结果，含被拒与等待依赖
    private static readonly Dictionary<string, PluginManifest> _manifests = new(StringComparer.Ordinal); // id → 清单
    private static readonly Dictionary<string, PluginSource> _sources = new(StringComparer.Ordinal); // id → 包内容
    private static readonly Dictionary<string, PluginGateResult> _gates = new(StringComparer.Ordinal); // id → 门禁结果
    private static readonly Dictionary<string, List<string>> _declTexts = new(StringComparer.Ordinal); // id → decl 源文本
    private static readonly Dictionary<string, List<string>> _declared = new(StringComparer.Ordinal); // id → 包里出现过的全部命名空间（含未导出），供 E160 文案
    private static readonly Dictionary<string, List<string>> _declNamespaces = new(StringComparer.Ordinal); // id → decl 命名空间
    private static readonly DependencySource _dependencies = new(); // 给宿主用的前置查询口
    private static readonly HashSet<string> _closedInMemory = new(StringComparer.Ordinal); // 目录形态关闭的 id：不能改名，只记内存态
    private static readonly Dictionary<string, PluginLoadContext> _loadContexts = new(StringComparer.Ordinal); // id → 装配上下文，供 plugins mem 报告存活
    private static string _root = string.Empty; // plugins 根目录绝对路径
    private static bool _started; // 已启动过：重复 Start 直接忽略
    private static int _lastPackageCount; // 最近一次扫描到多少个包，供 reload 汇报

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
            lock (_gate)
            {
                _lastPackageCount = 0;
            }

            Logger.Log(LogLevel.Info, $"[plugin] 没有插件目录：{pluginRoot}，按空目录处理（不创建目录）");
            return true;
        }

        Logger.Log(LogLevel.Info, $"[plugin] 插件目录：{pluginRoot}");

        // 只在这一次枚举目录；Start 之后全程不再碰文件系统
        List<string> packages = CollectPackages(pluginRoot);
        lock (_gate)
        {
            _lastPackageCount = packages.Count;
        }
        Dictionary<string, PluginGateResult> passed = new(StringComparer.Ordinal);
        List<PluginManifest> manifests = new();
        List<string> reserved = new();

        foreach (string package in packages)
        {
            PluginGateResult gate = PluginGate.Check(package, reserved);
            if (!gate.Passed)
            {
                // 同 id 的 zip 与目录共存：目录优先，zip 让位并留一条 Warn。
                // 目录与目录、zip 与 zip 撞车不适用这条规则——那是真的 id 占用，照常按 E103 拒收。
                if (gate.Manifest is not null
                    && string.Equals(gate.ErrorCode, PluginErrors.IdInvalid, StringComparison.Ordinal)
                    && !Directory.Exists(package)
                    && passed.TryGetValue(gate.Manifest.Id, out PluginGateResult? winner)
                    && Directory.Exists(winner.Source?.Location))
                {
                    Logger.Log(LogLevel.Warning, $"[plugin] {gate.Manifest.Id}：已忽略同名 zip 包（改用目录）：{Path.GetFileName(package)}");
                    continue;
                }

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
            if (reject.TemporarilyDisabled)
            {
                MarkWaitingDeps(reject);
                continue;
            }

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
            _declared.Clear();
            _declTexts.Clear();
            _declNamespaces.Clear();
            _closedInMemory.Clear();
            _loadContexts.Clear();
            _lastPackageCount = 0;
            _started = false;
        }
    }

    /// <summary>注册 plugins 命令，由接线方在装配命令表时调用。</summary>
    /// <param name="cmd">命令表。</param>
    /// <remarks>
    /// 命令名最长前缀匹配：<c>plugins</c> 收全部子命令，<c>reload</c> 是裸名命令，与 <c>plugins</c> 同级。
    /// </remarks>
    internal static void RegisterCommands(CommandHandler cmd)
    {
        ArgumentNullException.ThrowIfNull(cmd);

        cmd.Register(CommandName, DispatchPluginCommand, "列出插件与状态（info / errors / mem / disable / enable）",
            "plugins [info <id> | errors | mem | disable <id> [-f] | enable <id>]");
        cmd.Register(ReloadCommandName, DispatchReloadCommand, "重扫插件目录并全量重算；带 id 只重编重载一个",
            "reload [<id>]");
    }

    /// <summary>plugins 命令入口：无参列全表，其余按子命令分发。</summary>
    /// <param name="args">命令名之后的参数段。</param>
    /// <remarks>
    /// 异常一律在这里收住并打成一条 Error：CommandHandler 的兜底只写「执行命令出错」，
    /// 排查时看不到是哪一步炸的，插件系统的状态也不在日志里。
    /// </remarks>
    private static void DispatchPluginCommand(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintStatus();
                return;
            }

            if (Matches(args[0], "mem"))
            {
                PrintMemory();
                return;
            }

            if (Matches(args[0], "info"))
            {
                string? infoId = FirstPositional(args, out _);
                if (infoId is null)
                {
                    PrintUsage();
                    return;
                }

                PrintInfo(infoId);
                return;
            }

            if (Matches(args[0], "errors"))
            {
                PrintErrors();
                return;
            }

            if (Matches(args[0], "disable"))
            {
                string? id = FirstPositional(args, out bool force);
                if (id is null)
                {
                    PrintUsage();
                    return;
                }

                DisablePlugin(id, force);
                return;
            }

            if (Matches(args[0], "enable"))
            {
                string? id = FirstPositional(args, out _);
                if (id is null)
                {
                    PrintUsage();
                    return;
                }

                EnablePlugin(id);
                return;
            }

            PrintUsage();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[plugin] 命令失败：{ex}");
        }
    }

    /// <summary>reload 命令入口：无参重扫全量，带 id 只重编重载一个。</summary>
    /// <param name="args">命令名之后的参数段。</param>
    private static void DispatchReloadCommand(string[] args)
    {
        try
        {
            if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
            {
                ReloadOne(args[0]);
                return;
            }

            ReloadAll();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[plugin] 命令失败：{ex}");
        }
    }

    /// <summary>全量重扫：先 Stop 再按登记的根目录重新 StartAt，依赖级联由启动顺序自然完成。</summary>
    /// <remarks>
    /// <c>_started</c> 会把重复启动挡回去，所以必须先 Stop；根目录在 Stop 之前取出，Stop 之后就地重算。
    /// </remarks>
    private static void ReloadAll()
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        string root;
        HashSet<string> memoryClosed;
        lock (_gate)
        {
            root = _root;
            memoryClosed = new HashSet<string>(_closedInMemory, StringComparer.Ordinal);
        }

        if (string.IsNullOrEmpty(root))
        {
            Logger.Log(LogLevel.Warning, "[plugin] 插件根目录未登记，重扫被忽略");
            return;
        }

        Stop();
        if (!StartAt(root))
        {
            Logger.Log(LogLevel.Warning, "[plugin] 重扫未执行：插件系统已经在运行");
            return;
        }

        int packages;
        int running;
        lock (_gate)
        {
            packages = _lastPackageCount;
            running = _hosts.Count;
        }

        Logger.Log(LogLevel.Info, $"[plugin] 重扫完成：发现 {packages} 个包，运行 {running} 个");

        // 目录形态的包改不了名：关闭状态只活在内存里，而 Stop 已经清空，这里按快照补回去
        ReapplyClosedInMemory(memoryClosed);
        PrintStatus();
    }

    /// <summary>单个重载：从磁盘重开包 → 重新编译 → 卸旧装新；任一步失败都让旧实例继续服役。</summary>
    /// <param name="id">插件 id。</param>
    /// <remarks>
    /// 必须重开包：包内容在 StartAt 时就读进了内存，不回读磁盘等于拿旧源码重编，缓存会直接命中，
    /// 作者改过的文件永远不生效。
    /// </remarks>
    private static void ReloadOne(string id)
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        PluginManifest? manifest;
        PluginSource? source;
        lock (_gate)
        {
            manifest = _manifests.TryGetValue(id, out PluginManifest? known) ? known : null;
            source = _sources.TryGetValue(id, out PluginSource? knownSource) ? knownSource : null;
        }

        if (manifest is null || source is null)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] 没有这个插件：{id}");
            PrintStatus();
            return;
        }

        // 加法受 hotReload 限制：false 的包只许重启加载
        if (!manifest.HotReload)
        {
            Logger.Log(LogLevel.Warning,
                $"[plugin] 该插件不允许热重载（{id} 的 plugin.json 里 hotReload 为 false），请重启 ZXMS");
            return;
        }

        if (IsPhysicallyClosed(id, source))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 已关闭，先执行 plugins enable {id}");
            PrintStatus();
            return;
        }

        PluginGateResult gate = PluginGate.Check(source.Location, ReservedIdsExcept(id));
        if (!gate.Passed)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 重扫失败：{gate.ErrorCode} {gate.Detail}，旧实例继续服役");
            PrintStatus();
            return;
        }

        PluginManifest fresh = gate.Manifest!;
        PluginSource freshSource = gate.Source!;
        DeclInjection injection = DeclContract.Resolve(fresh, BuildProviders());
        if (!injection.Ready)
        {
            // 上游关着的时候卸掉旧实例只会让服主失去一个还能跑的插件，什么也换不来
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 重载被挡：{injection.StatusText}，旧实例继续服役");
            PrintStatus();
            return;
        }

        PluginCompiler compiler = new(_root);
        PluginCompileResult compiled = compiler.Compile(fresh, freshSource, gate.ManifestPath, injection.DeclTexts, BuildProviders(), default);
        if (!compiled.Success || compiled.AssemblyBytes is null)
        {
            string code = compiled.ErrorCode ?? PluginErrors.CompileError;
            string compileDetail = compiled.Detail ?? "编译成功但没有程序集字节";
            Logger.Log(LogLevel.Warning,
                $"[plugin] {id} 编译失败：{code} {compileDetail}（{compiled.ElapsedMilliseconds} ms），旧实例继续服役");
            PrintStatus();
            return;
        }

        // 新实例先造出来再动旧的：构造失败或契约不符时，旧实例还能继续服役
        PluginHost? host = CreateHost(fresh, compiled.AssemblyBytes, out string rejectCode, out string rejectDetail);
        if (host is null)
        {
            MarkRejected(id, rejectCode, rejectDetail);
            Logger.Log(LogLevel.Error, $"[plugin] {id} 重载失败：{rejectCode} {rejectDetail}，旧实例继续服役");
            PrintStatus();
            return;
        }

        ApplyGate(id, gate);

        List<(string Id, bool Freed)> stopped = StopHosts(new[] { id }, force: false);
        bool oldFreed = stopped.Count == 0 || stopped[0].Freed;

        if (!host.TryEnter(out string errorCode, out string detail))
        {
            host.State.ErrorCode = errorCode;
            host.State.Detail = detail;
            host.State.Kind = PluginStateKind.CompileFailed;
            AddState(host.State);
            _ = host.Exit();
            Logger.Log(LogLevel.Error, $"[plugin] {id} 重载进入失败：{errorCode} {detail}");
            PrintStatus();
            return;
        }

        lock (_gate)
        {
            _hosts.Add(host);
            _startOrder.Add(id);
            _states.RemoveAll(state => string.Equals(state.Id, id, StringComparison.Ordinal));
            _states.Add(host.State);
        }

        Logger.Log(oldFreed ? LogLevel.Info : LogLevel.Warning,
            $"[plugin] {id} 已重新加载（编译 {compiled.ElapsedMilliseconds} ms"
            + $"，旧实例{(oldFreed ? "已卸载" : "卸载残留")}）");
        PrintStatus();
    }

    /// <summary>plugins mem：每个插件一行，如实回答宿主还在不在、装配上下文回收了没。</summary>
    /// <remarks>
    /// 装配上下文的存活只能看弱引用：宿主自己要卸载时才会 Unload，已经被移出注册表的宿主也还得回答这个。
    /// </remarks>
    private static void PrintMemory()
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        IReadOnlyList<PluginState> states = States;
        if (states.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[plugin] 没有发现插件");
            return;
        }

        List<string> lines = new(states.Count);
        foreach (PluginState state in states)
        {
            bool hosted;
            bool alive;
            lock (_gate)
            {
                hosted = TryFindHostLocked(state.Id) is not null;
                alive = _loadContexts.TryGetValue(state.Id, out PluginLoadContext? context) && context.IsAlive;
            }

            lines.Add($"[plugin] {state.Id} 状态={state.Describe()} 宿主={(hosted ? "有" : "无")}"
                + $" 装配上下文={(alive ? "存活" : "已回收")}");
        }

        Logger.Log(LogLevel.Info, string.Join('\n', lines), LogLayout.NewLine);
    }

    /// <summary><c>plugins info &lt;id&gt;</c>：只八项，不显示状态、包路径、入口类与 files 清单。</summary>
    /// <param name="id">插件 id。</param>
    /// <remarks>八项口径见 01-方案 §11.1；没有的项一律打「无」，空段落也保留，服主能确认「真的没有」。</remarks>
    private static void PrintInfo(string id)
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        PluginManifest? manifest;
        IReadOnlyList<string> libraries;
        List<PluginManifest> everyone = new(); // 后置段只按清单找，状态另取快照
        Dictionary<string, PluginStateKind> kinds = new(StringComparer.Ordinal); // id → 状态，同一把锁里取，避免与清单错位
        lock (_gate)
        {
            manifest = _manifests.TryGetValue(id, out PluginManifest? known) ? known : null;
            libraries = _sources.TryGetValue(id, out PluginSource? source) ? source.Libraries : Array.Empty<string>();
            everyone.AddRange(_manifests.Values);
            foreach (PluginState state in _states)
            {
                kinds[state.Id] = state.Kind;
            }
        }

        if (manifest is null)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] 没有这个插件：{id}");
            return;
        }

        List<string> lines = new()
        {
            $"{manifest.Name}（{manifest.Id}）",
            string.Empty,
            "简介       " + (string.IsNullOrEmpty(manifest.Description) ? "无" : manifest.Description),
            "版本       " + manifest.Version,
            "加载器版本 " + string.Join(" / ", manifest.Loaders.Select(loader => loader + ".0")),
            "热重载     " + (manifest.HotReload ? "允许" : "不允许"),
            string.Empty,
            "前置"
        };

        if (manifest.Requires.Count == 0)
        {
            lines.Add("  无");
        }
        else
        {
            foreach (PluginRequirement requirement in manifest.Requires)
            {
                lines.Add("  " + requirement.Id + "      " + requirement.Version);
            }
        }

        lines.Add(string.Empty);
        lines.Add("后置");
        List<string> dependents = new();
        foreach (PluginManifest other in everyone)
        {
            if (string.Equals(other.Id, manifest.Id, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (PluginRequirement requirement in other.Requires)
            {
                if (!string.Equals(requirement.Id, manifest.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                // 不可用的后置照常列出，尾巴标一句，服主能分清「没装」与「装了没跑」；
                // 运行中 / 待编译 / 卸载残留不加：它们要么在跑，要么即将跑
                bool disabled = kinds.TryGetValue(other.Id, out PluginStateKind kind)
                    && kind is PluginStateKind.Stopped or PluginStateKind.StoppedForced or PluginStateKind.WaitingDeps
                        or PluginStateKind.Rejected or PluginStateKind.CompileFailed;
                dependents.Add("  " + other.Id + "      " + requirement.Version + (disabled ? " (已禁用)" : string.Empty));
                break;
            }
        }

        if (dependents.Count == 0)
        {
            lines.Add("  无");
        }
        else
        {
            lines.AddRange(dependents);
        }

        lines.Add(string.Empty);
        lines.Add("包含库");
        if (libraries.Count == 0)
        {
            lines.Add("  无");
        }
        else
        {
            foreach (string library in libraries)
            {
                lines.Add("  " + library);
            }
        }

        Logger.Log(LogLevel.Info, string.Join('\n', lines), LogLayout.NewLine);
    }

    /// <summary><c>plugins errors</c>：最近失败的四件套，码 + 中文名 + 位置 + 源码行 + 脱字符。</summary>
    /// <remarks>位置与源码行由编译期诊断直接带在 Detail 里，这里只做缩进，不重新拼。</remarks>
    private static void PrintErrors()
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        List<string> lines = new(); // 只收有错误码且有位置的三类终态
        foreach (PluginState state in States)
        {
            if (state.ErrorCode is null)
            {
                continue;
            }

            if (state.Kind is not (PluginStateKind.Rejected or PluginStateKind.CompileFailed or PluginStateKind.Residue))
            {
                continue;
            }

            lines.Add($"[{state.Id}] {state.ErrorCode} {PluginErrors.Describe(state.ErrorCode)}");
            if (string.IsNullOrEmpty(state.Detail))
            {
                continue;
            }

            foreach (string detailLine in state.Detail.Split('\n'))
            {
                lines.Add("  " + detailLine.TrimEnd('\r'));
            }
        }

        if (lines.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[plugin] 没有失败记录");
            return;
        }

        Logger.Log(LogLevel.Info, string.Join('\n', lines), LogLayout.NewLine);
    }

    /// <summary>关闭一个插件：物理改名（目录形态只记内存态）→ 当场卸载 → 下游沿 requires 级联。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="force">true 走 <see cref="PluginHost.ForceExit"/>，跳过作者的退出代码。</param>
    /// <remarks>减法不受 hotReload 限制：hotReload 为 false 的包照样关得掉，这正是它的用途。</remarks>
    private static void DisablePlugin(string id, bool force)
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        PluginSource? source;
        lock (_gate)
        {
            source = _sources.TryGetValue(id, out PluginSource? known) ? known : null;
        }

        if (source is null)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] 没有这个插件：{id}");
            PrintStatus();
            return;
        }

        if (!ClosePackage(id, source))
        {
            PrintStatus();
            return;
        }

        // 当场卸载；-f 不碰作者代码，状态由 ForceExit 自己收口，这里不许覆盖 Kind 与 Detail
        List<(string Id, bool Freed)> stopped = StopHosts(new[] { id }, force);
        if (stopped.Count == 0)
        {
            // 没有宿主（编译失败 / 等待依赖）：物理状态改了，内存状态也要跟着说清楚
            lock (_gate)
            {
                PluginState? state = TryFindStateLocked(id);
                if (state is not null)
                {
                    state.Kind = force ? PluginStateKind.StoppedForced : PluginStateKind.Stopped;
                    state.ErrorCode = null;
                    state.Detail = "物理关闭：包已改名为 " + DisabledSuffix;
                }
            }
        }
        else
        {
            bool freed = stopped[0].Freed;
            Logger.Log(freed ? LogLevel.Info : LogLevel.Warning,
                $"[plugin] {id} 已{(force ? "强制" : "")}关闭" + (freed ? "" : "，但装配上下文未回收"));
        }

        CascadeClosed(new[] { id });
        PrintStatus();
    }

    /// <summary>启用一个插件：装回原名 → 重新过门禁 → 载入 → 一次拓扑传播把等待中的下游拉起来。</summary>
    /// <param name="id">插件 id。</param>
    /// <remarks>加法受 hotReload 限制：false 的包在改名之前就被拒，不留半改半载的中间态。</remarks>
    private static void EnablePlugin(string id)
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        PluginManifest? manifest;
        PluginSource? source;
        bool hosted;
        lock (_gate)
        {
            manifest = _manifests.TryGetValue(id, out PluginManifest? known) ? known : null;
            source = _sources.TryGetValue(id, out PluginSource? knownSource) ? knownSource : null;
            hosted = TryFindHostLocked(id) is not null;
        }

        if (manifest is null || source is null)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] 没有这个插件：{id}");
            PrintStatus();
            return;
        }

        // 加法受 hotReload 限制：false 的包只许重启加载；改名之前就拒，不改动任何文件
        if (!manifest.HotReload)
        {
            Logger.Log(LogLevel.Warning,
                $"[plugin] {id} 不允许运行期加载（plugin.json 里 hotReload 为 false），请重启 ZXMS");
            return;
        }

        if (hosted)
        {
            Logger.Log(LogLevel.Info, $"[plugin] {id} 已经在运行，不需要启用");
            return;
        }

        if (!OpenPackage(id, source))
        {
            PrintStatus();
            return;
        }

        PluginGateResult gate = PluginGate.Check(source.Location, ReservedIdsExcept(id));
        if (!gate.Passed)
        {
            MarkRejected(id, gate.ErrorCode, gate.Detail);
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 启用失败：{gate.ErrorCode} {gate.Detail}");
            PrintStatus();
            return;
        }

        ApplyGate(id, gate);

        PluginCompiler compiler = new(_root);
        Launch(compiler, id);

        // 一次拓扑传播：等待中的下游全体重试，成功即回运行中，不重启进程
        LaunchWaiting(compiler);
        PrintStatus();
    }

    /// <summary>把包物理置为关闭：zip 改名为 <c>xxx.zip.dis</c>；目录形态改不了名，只记内存态。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="source">已登记的包来源。</param>
    /// <returns>true 表示可以继续卸载；false 表示已打印原因，调用方就此收手。</returns>
    private static bool ClosePackage(string id, PluginSource source)
    {
        if (source.Kind != PluginSourceKind.Zip)
        {
            lock (_gate)
            {
                _closedInMemory.Add(id);
            }

            Logger.Log(LogLevel.Info, $"[plugin] {id} 是目录形态的包，不能改名，已标记内存态关闭");
            return true;
        }

        string path = source.Location;
        string disabledPath = path + DisabledSuffix;
        if (File.Exists(disabledPath))
        {
            Logger.Log(LogLevel.Info, $"[plugin] {id} 的包已经是关闭状态：{Path.GetFileName(disabledPath)}");
            return false;
        }

        if (!File.Exists(path))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 的包不见了：{path}");
            return false;
        }

        if (!TryMovePackage(path, disabledPath, out string detail))
        {
            Logger.Log(LogLevel.Error, $"[plugin] {id} 改名失败：{detail}");
            return false;
        }

        Logger.Log(LogLevel.Info, $"[plugin] {id} 已改名为 {Path.GetFileName(disabledPath)}");
        return true;
    }

    /// <summary>把包装回原名；已经开着就当没事。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="source">已登记的包来源。</param>
    /// <returns>true 表示可以继续加载；false 表示已打印原因。</returns>
    private static bool OpenPackage(string id, PluginSource source)
    {
        bool memoryClosed;
        lock (_gate)
        {
            memoryClosed = _closedInMemory.Remove(id);
        }

        if (memoryClosed)
        {
            Logger.Log(LogLevel.Info, $"[plugin] {id} 取消内存态关闭标记");
            return true;
        }

        if (source.Kind != PluginSourceKind.Zip)
        {
            return true; // 目录形态本来就没改过名
        }

        string path = source.Location;
        string disabledPath = path + DisabledSuffix;
        if (!File.Exists(disabledPath))
        {
            if (File.Exists(path))
            {
                return true; // 包在原位，只是没在跑（例如上一次编译失败）
            }

            Logger.Log(LogLevel.Warning, $"[plugin] {id} 的包不在原位，找不回来：{path}");
            return false;
        }

        if (File.Exists(path))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 装回失败：原名已存在 {Path.GetFileName(path)}");
            return false;
        }

        if (!TryMovePackage(disabledPath, path, out string detail))
        {
            Logger.Log(LogLevel.Error, $"[plugin] {id} 装回失败：{detail}");
            return false;
        }

        Logger.Log(LogLevel.Info, $"[plugin] {id} 已装回 {Path.GetFileName(path)}");
        return true;
    }

    /// <summary>沿 requires 级联：上游一关，仍在运行的下游全部卸掉并落成「临时禁用：上游已关闭」。</summary>
    /// <param name="closedIds">已经关闭的上游 id。</param>
    /// <remarks>
    /// 必须真的卸掉宿主，不能只改状态字符串：宿主留着的话，重新启用时会再起一个同名实例，
    /// 而 <see cref="BuildProviders"/> 按宿主存在判前置开放，状态与事实会打架。
    /// </remarks>
    private static void CascadeClosed(IReadOnlyCollection<string> closedIds)
    {
        HashSet<string> closed = new(StringComparer.Ordinal);
        foreach (string id in closedIds)
        {
            closed.Add(id);
        }

        while (true)
        {
            List<(string Id, string Upstream)> found = new(); // 本轮新判出的从属插件
            lock (_gate)
            {
                foreach ((string candidateId, PluginManifest manifest) in _manifests)
                {
                    if (closed.Contains(candidateId)) continue;
                    if (TryFindStateLocked(candidateId)?.Kind != PluginStateKind.Running) continue;

                    string? upstream = FirstClosedRequirement(manifest, closed);
                    if (upstream is null) continue;

                    found.Add((candidateId, upstream));
                    closed.Add(candidateId); // 先记闭，后续轮次不再重复挑到它
                }
            }

            if (found.Count == 0)
            {
                return;
            }

            List<string> ids = new(found.Count);
            foreach ((string id, _) in found)
            {
                ids.Add(id);
            }

            StopHosts(ids, force: false);

            lock (_gate)
            {
                foreach ((string id, string upstream) in found)
                {
                    PluginState? state = TryFindStateLocked(id);
                    if (state is null) continue;
                    state.Kind = PluginStateKind.WaitingDeps;
                    state.ErrorCode = null;
                    state.UpstreamId = upstream;
                    state.Reason = WaitingReason.UpstreamClosed;
                    state.Detail = $"临时禁用：上游已关闭 {upstream}";
                }
            }

            foreach ((string id, string upstream) in found)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] {id}：临时禁用：上游已关闭 {upstream}");
            }
        }
    }

    /// <summary>把当前全部等待依赖的插件按拓扑序重试一遍；就一次传播，不重启。</summary>
    /// <param name="compiler">本次重算用的编译器。</param>
    private static void LaunchWaiting(PluginCompiler compiler)
    {
        List<string> waiting = new();
        List<PluginManifest> manifests = new();
        lock (_gate)
        {
            foreach ((string id, PluginManifest manifest) in _manifests)
            {
                manifests.Add(manifest);
                if (TryFindStateLocked(id)?.Kind == PluginStateKind.WaitingDeps)
                {
                    waiting.Add(id);
                }
            }
        }

        if (waiting.Count == 0)
        {
            return;
        }

        DependencyGraphResult graph = DependencyGraph.Build(manifests);
        List<string> ordered = new(waiting.Count);
        foreach (string id in graph.Order)
        {
            if (waiting.Contains(id)) ordered.Add(id);
        }

        // 图里被拒的（成环、缺前置）也要试一次：Launch 自己会把失败落成状态
        foreach (string id in waiting)
        {
            if (!ordered.Contains(id)) ordered.Add(id);
        }

        foreach (string id in ordered)
        {
            Launch(compiler, id);
        }
    }

    /// <summary>重扫之后按快照把目录形态的关闭状态补回去：改不了名就得靠内存态，否则 reload 等于偷偷启用。</summary>
    /// <param name="snapshot">重扫前的内存关闭集合。</param>
    private static void ReapplyClosedInMemory(HashSet<string> snapshot)
    {
        if (snapshot.Count == 0)
        {
            return;
        }

        List<string> affected = new(); // 重扫时又被拉起来、需要再关掉的那些
        foreach (string id in snapshot)
        {
            lock (_gate)
            {
                if (!_manifests.ContainsKey(id)) continue;
                _closedInMemory.Add(id);
            }

            affected.Add(id);
        }

        if (affected.Count == 0)
        {
            return;
        }

        StopHosts(affected, force: false);
        lock (_gate)
        {
            foreach (string id in affected)
            {
                PluginState? state = TryFindStateLocked(id);
                if (state is null) continue;
                state.Kind = PluginStateKind.Stopped;
                state.ErrorCode = null;
                state.Detail = "目录形态的包不能改名，已按内存态关闭";
            }
        }

        CascadeClosed(affected);
        Logger.Log(LogLevel.Info, $"[plugin] 目录形态的关闭状态已保留：{string.Join(",", affected)}");
    }

    /// <summary>把若干宿主从注册表摘掉再退出；退出在锁外跑，作者代码可能在 Exit 里做慢活。</summary>
    /// <param name="ids">要退出的插件 id。</param>
    /// <param name="force">true 走强制关闭。</param>
    /// <returns>每个真退出了的 id 与其装配上下文是否回收。</returns>
    private static List<(string Id, bool Freed)> StopHosts(IEnumerable<string> ids, bool force)
    {
        List<PluginHost> victims = new(); // 先在锁内摘干净，再在锁外逐个退
        lock (_gate)
        {
            foreach (string id in ids)
            {
                PluginHost? host = TryFindHostLocked(id);
                if (host is null) continue;
                victims.Add(host);
                _hosts.Remove(host);
                _startOrder.RemoveAll(entry => string.Equals(entry, id, StringComparison.Ordinal));
            }
        }

        var results = new List<(string, bool)>(victims.Count);
        foreach (PluginHost host in victims)
        {
            bool freed;
            try
            {
                freed = force ? host.ForceExit() : host.Exit();
            }
            catch (Exception ex)
            {
                // 作者代码抛异常不许把命令带崩，也不许把状态留成运行中
                Logger.Log(LogLevel.Error, $"[plugin] {host.Id} 退出时抛异常：{ex.Message}");
                freed = false;
            }

            results.Add((host.Id, freed));
        }

        return results;
    }

    /// <summary>把一次过门禁的结果写进注册表，顺便换掉旧的契约面。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="gate">本次门禁结果。</param>
    private static void ApplyGate(string id, PluginGateResult gate)
    {
        lock (_gate)
        {
            _manifests[id] = gate.Manifest!;
            _sources[id] = gate.Source!;
            _gates[id] = gate;

            // 先清旧的注入面：新版删掉的导出命名空间不许留在表里继续提供契约
            _declared.Remove(id);
            _declNamespaces.Remove(id);
        }

        RecordContracts(gate.Manifest!, gate);
    }

    /// <summary>包是否已被物理或内存态关闭。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="source">已登记的包来源。</param>
    /// <returns>已关闭返回 true。</returns>
    private static bool IsPhysicallyClosed(string id, PluginSource source)
    {
        lock (_gate)
        {
            if (_closedInMemory.Contains(id)) return true;
        }

        if (source.Kind != PluginSourceKind.Zip) return false;
        return !File.Exists(source.Location) && File.Exists(source.Location + DisabledSuffix);
    }

    /// <summary>除自己以外的已登记 id，用作门 3 的保留名集合。</summary>
    /// <param name="id">本次要过门的插件 id。</param>
    /// <returns>保留名列表。</returns>
    private static List<string> ReservedIdsExcept(string id)
    {
        List<string> reserved = new();
        lock (_gate)
        {
            foreach (string known in _manifests.Keys)
            {
                if (!string.Equals(known, id, StringComparison.Ordinal))
                {
                    reserved.Add(known);
                }
            }
        }

        return reserved;
    }

    /// <summary>取状态对象；调用方必须已持有 <c>_gate</c>。</summary>
    /// <param name="id">插件 id。</param>
    /// <returns>找不到返回 null。</returns>
    private static PluginState? TryFindStateLocked(string id)
    {
        foreach (PluginState state in _states)
        {
            if (string.Equals(state.Id, id, StringComparison.Ordinal))
            {
                return state;
            }
        }

        return null;
    }

    /// <summary>取宿主；调用方必须已持有 <c>_gate</c>。</summary>
    /// <param name="id">插件 id。</param>
    /// <returns>没有在跑返回 null。</returns>
    private static PluginHost? TryFindHostLocked(string id)
    {
        foreach (PluginHost host in _hosts)
        {
            if (string.Equals(host.Id, id, StringComparison.Ordinal))
            {
                return host;
            }
        }

        return null;
    }

    /// <summary>清单的 requires 里第一个落在关闭集合里的上游。</summary>
    /// <param name="manifest">待判清单。</param>
    /// <param name="closed">已关闭的 id 集合。</param>
    /// <returns>命中的上游 id；没有返回 null。</returns>
    private static string? FirstClosedRequirement(PluginManifest manifest, HashSet<string> closed)
    {
        foreach (PluginRequirement requirement in manifest.Requires)
        {
            if (closed.Contains(requirement.Id))
            {
                return requirement.Id;
            }
        }

        return null;
    }

    /// <summary>同一卷内改名；失败给中文原因，不抛出。</summary>
    /// <param name="from">原路径。</param>
    /// <param name="to">目标路径。</param>
    /// <param name="detail">失败原因。</param>
    /// <returns>成功返回 true。</returns>
    private static bool TryMovePackage(string from, string to, out string detail)
    {
        try
        {
            File.Move(from, to);
            detail = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            detail = ex.Message;
            return false;
        }
    }

    /// <summary>第一个非开关参数，<c>-f</c> 出现在任意位置都识别。</summary>
    /// <param name="args">命令名之后的参数段。</param>
    /// <param name="force">是否出现 <c>-f</c>。</param>
    /// <returns>位置参数；没给返回 null。</returns>
    private static string? FirstPositional(string[] args, out bool force)
    {
        force = false;
        string? positional = null; // 取第一个位置参数，不抢占后面的
        for (int i = 1; i < args.Length; i++)
        {
            if (Matches(args[i], ForceFlag))
            {
                force = true;
                continue;
            }

            positional ??= args[i];
        }

        return positional;
    }

    /// <summary>插件系统是否没启用：模块关闭、半加载，或从未启动。</summary>
    /// <returns>没启用返回 true。</summary>
    private static bool PluginSystemOff()
    {
        if (ModuleRegistry.IsDisabled(ModuleIds.FuncPlugin) || ModuleRegistry.IsHalf(ModuleIds.FuncPlugin))
        {
            return true;
        }

        lock (_gate)
        {
            return !_started;
        }
    }

    /// <summary>子命令比较：与命令表一致忽略大小写。</summary>
    /// <param name="value">实际参数。</param>
    /// <param name="expected">期望写法。</param>
    /// <returns>相同返回 true。</returns>
    private static bool Matches(string value, string expected)
    {
        return string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>用法一行。</summary>
    private static void PrintUsage()
    {
        Logger.Log(LogLevel.Warning, "[plugin] 用法：plugins [info <id> | errors | mem | disable <id> [-f] | enable <id>]");
    }

    /// <summary>枚举 plugins 根目录下的 zip 与解包目录；点开头的（.cache / .tools）跳过。</summary>
    /// <remarks>
    /// 目录形态排在 zip 之前：同 id 共存时先登记的那份胜出，所以排序本身决定了「目录赢」。
    /// 这条顺序在发现阶段就定死，门禁与启动顺序都只是照排。
    /// </remarks>
    private static List<string> CollectPackages(string pluginRoot)
    {
        List<string> directories = new();
        List<string> zips = new();
        foreach (FileSystemInfo info in new DirectoryInfo(pluginRoot).EnumerateFileSystemInfos())
        {
            if (info.Name.StartsWith('.'))
            {
                continue;
            }

            if (info is DirectoryInfo)
            {
                directories.Add(info.FullName);
                continue;
            }

            if (string.Equals(info.Extension, ".zip", StringComparison.OrdinalIgnoreCase))
            {
                zips.Add(info.FullName);
            }
        }

        directories.Sort(StringComparer.Ordinal);
        zips.Sort(StringComparer.Ordinal);

        List<string> packages = new(directories.Count + zips.Count); // 目录在前、zip 在后
        packages.AddRange(directories);
        packages.AddRange(zips);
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
            _declared[manifest.Id] = new List<string>(gate.DeclaredNamespaces);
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

        PluginCompileResult compiled = compiler.Compile(manifest, source, manifestPath, injection.DeclTexts, BuildProviders(), default);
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
        PluginSource? source;
        lock (_gate)
        {
            _sources.TryGetValue(manifest.Id, out source); // 门禁已过的 id 一定登记过；失败时为 null，按无 lib 处理
        }

        // 包根用包路径（目录形态即目录绝对路径），不是插件 id；zip 形态没有真实目录，BuildLibMap 会回空表
        IReadOnlyDictionary<string, string> libMap = PluginLoadContext.BuildLibMap(source, manifest.PackagePath);
        var loadContext = new PluginLoadContext(manifest.Id, libMap);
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

            // 记一份装配上下文：宿主自己不暴露 ALC，而 plugins mem 要如实回答「装了没回收」，只有这里拿得到
            lock (_gate)
            {
                _loadContexts[manifest.Id] = loadContext;
            }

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
                IReadOnlyList<string> declared = _declared.TryGetValue(id, out List<string>? names)
                    ? names
                    : Array.Empty<string>(); // 没记过的老条目退回空集：只影响 E160 的友好文案，不影响加载
                providers.Add(new DeclProvider(id, texts, _declNamespaces[id], open) { Declared = declared });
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

    /// <summary>把「缺前置 / 版本不符」落成等待依赖：这类不改包、不落盘，补齐前置下次启动就自动恢复。</summary>
    /// <param name="reject">图阶段给的临时禁用记录。</param>
    private static void MarkWaitingDeps(GraphReject reject)
    {
        WaitingReason reason = string.Equals(reject.ErrorCode, PluginErrors.DependencyRange, StringComparison.Ordinal)
            ? WaitingReason.VersionMismatch
            : WaitingReason.MissingUpstream;
        AddState(new PluginState(reject.Id, PluginStateKind.WaitingDeps)
        {
            ErrorCode = reject.ErrorCode,
            Detail = "临时禁用：" + reject.Reason,
            UpstreamId = reject.UpstreamId,
            UpstreamVersion = reject.UpstreamVersion,
            RequiredVersion = reject.RequiredVersion,
            Reason = reason,
        });
        Logger.Log(LogLevel.Warning, $"[plugin] {reject.Id}：临时禁用：{reject.Reason}");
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
