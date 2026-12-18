using System; // 基础类型 / 常用静态方法
using System.Collections.Generic; // 列表、字典
using System.Globalization; // CultureInfo：内存体积按不变文化格式化
using System.IO; // 目录枚举与路径拼接
using System.Linq; // Any、Where、Select 与 ToArray
using System.Reflection; // Assembly
using System.Runtime.CompilerServices; // NoInlining
using System.Threading.Tasks; // Parallel：预热并发编包
using ZincXManager.PluginApi; // IZxmPlugin、IPluginService
using ZincXManagerServer.Modules; // ModuleRegistry：插件系统的启用判据
using ZincXManagerShared.Command; // CommandHandler
using ZincXManagerShared.FileIO; // ZFile
using ZincXManagerShared.Logging; // Logger、LogLevel
using ZincXManagerShared.Modules; // ModuleIds.FuncPlugin

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 插件注册表：发现 Plugin/ 下的包、校验依赖、编译并加载插件，以及注册 plugins 命令。
/// <para>启动与 reload 都会重扫插件目录；其它入口不枚举文件系统。</para>
/// <para>本类不做业务判断，也不直接编解码协议；失败一律记日志并落成状态。</para>
/// </summary>
internal static class PluginRegistry
{
    /// <summary>插件目录名，相对 ZXMS 进程所在目录。</summary>
    internal const string DirectoryName = "Plugin";

    /// <summary>注册的命令名。</summary>
    internal const string CommandName = "plugins";

    /// <summary>裸名重载命令；带 id 时只重编重载一个。</summary>
    internal const string ReloadCommandName = "reload";

    /// <summary>物理关闭后缀：zip 原名加上它即视为关闭；目录形态不改名。</summary>
    internal const string DisabledSuffix = ".dis";

    /// <summary>强制关闭参数：<c>plugins disable &lt;id&gt; -f</c>。</summary>
    private const string ForceFlag = "-f";

    /// <summary>重载目标缺包时的状态补充说明。</summary>
    private const string MissingPackageDetail = "包已不在 Plugin 目录";

    /// <summary>模块关闭或半加载时的统一提示，与 <see cref="PrintStatus"/> 同一句。</summary>
    private const string DisabledNotice = "[plugin] 插件系统未启用（模块 fn.plugin 关闭）";

    /// <summary>预热并发度（02-修改方案 T9）：4 路并发编「开的」包，编完再逐个 Load。</summary>
    private const int WarmupWorkers = 4;

    /// <summary>未回收提示，与 01-方案 §11.2 同一句。</summary>
    private const string ResidueNotice = "⚠ 已关闭但未回收";

    /// <summary>包已不在磁盘、实例还没卸的提示：不算「已关闭」，只把真相摆出来。</summary>
    private const string OrphanNotice = "⚠ 磁盘已无此包，实例仍在运行";

    /// <summary>开+关并存的拒收文案（01-方案 §2 末两行：fail-closed 按关处理）。</summary>
    private const string OpenCloseConflictText = "开+关并存（按关处理，拒绝加载）";

    /// <summary>内置模块编号全集：插件 id 不许与它们同名（01-方案 §4 门 3）。</summary>
    private static readonly string[] BuiltinReservedIds = BuildBuiltinReservedIds();

    /// <summary>把 <see cref="ModuleCatalog"/> 的编号摊平成一维数组，门 3 直接吃。</summary>
    /// <returns>内置模块编号；顺序与目录清单一致。</returns>
    private static string[] BuildBuiltinReservedIds()
    {
        string[] ids = new string[ModuleCatalog.All.Count];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = ModuleCatalog.All[i].Id;
        }

        return ids;
    }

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
    private static readonly Dictionary<string, (PluginManifest Manifest, PluginSource Source)> _closedZipSources = new(StringComparer.Ordinal); // 改名关闭的 zip：供 enable 找回原路径
    private static readonly Dictionary<string, PluginLoadContext> _loadContexts = new(StringComparer.Ordinal); // id → 装配上下文，供 plugins mem 报告存活
    private static readonly Dictionary<string, long> _imageSizes = new(StringComparer.Ordinal); // id → 程序集字节 + 包内 lib 字节，plugins mem 的体积口径
    private static readonly List<ResidueEntry> _residues = new(); // 已卸载但没回收的实例：热重载换下旧宿主后靠它记账，弱引用不钉住 ALC
    private static string _root = string.Empty; // 插件包根目录绝对路径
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

    /// <summary>本次启动使用的插件包根目录；未启动时为空串。</summary>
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

    /// <summary>按进程目录下的 <c>Plugin</c> 启动插件系统。</summary>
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

    /// <summary>确保插件包根目录存在。</summary>
    internal static bool TryEnsureRoot(string pluginRoot)
    {
        if (Directory.Exists(pluginRoot)) return true;

        try
        {
            Directory.CreateDirectory(pluginRoot);
            Logger.Log(LogLevel.Info, $"[plugin] 已创建插件目录：{pluginRoot}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Logger.Log(LogLevel.Error, $"[plugin] 创建插件目录失败：{pluginRoot}，{ex.Message}");
            return false;
        }
    }

    /// <summary>在指定根目录启动插件系统；重复调用只生效一次。</summary>
    /// <param name="pluginRoot">插件包根目录绝对路径。</param>
    /// <returns>首次启动返回 true；已经启动过、或模块没启用时返回 false。</returns>
    /// <remarks>
    /// 模块判据在 <see cref="Start"/> 的注释里由调用方负责，这里再拦一道：入口是 internal 的，
    /// 已有调用点直接调它（测试二十多处），只靠调用方判，多一个调用点就能把插件装进本该没有插件系统的进程。
    /// 模块关着 / 半加载时一个字节都不碰，也不改 <c>_started</c>，模块后来打开仍可正常启动。
    /// </remarks>
    internal static bool StartAt(string pluginRoot, HashSet<string>? keepHotReloadOff = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pluginRoot);

        if (ModuleOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return false;
        }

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

        if (!TryEnsureRoot(pluginRoot))
        {
            lock (_gate)
            {
                _lastPackageCount = 0;
            }

            return true;
        }

        Logger.Log(LogLevel.Info, $"[plugin] 插件目录：{pluginRoot}");

        Dictionary<string, PluginGateResult> packages = DiscoverPackages(pluginRoot, out _, out var failures);
        foreach ((string id, string code, string detail) in failures)
        {
            if (IsPreservedHotReloadOff(id, keepHotReloadOff))
            {
                continue;
            }

            MarkRejected(id, code, detail);
        }

        List<PluginManifest> manifests = new();
        HashSet<string> closed = SnapshotClosedZipIds();
        foreach ((string id, PluginGateResult gate) in packages)
        {
            if (IsPreservedHotReloadOff(id, keepHotReloadOff))
            {
                PluginManifest? keptManifest;
                lock (_gate)
                {
                    _manifests.TryGetValue(id, out keptManifest);
                }

                if (keptManifest is not null)
                {
                    manifests.Add(keptManifest);
                }

                continue;
            }

            ApplyGate(id, gate);
            if (!gate.Passed) continue;

            if (IsPhysicallyClosed(id, gate.Source!))
            {
                closed.Add(id);
                AddState(new PluginState(id, PluginStateKind.Stopped));
                continue;
            }

            manifests.Add(gate.Manifest!);
        }

        // 只影响这一句的名单：closed 参与 :214 的依赖判定，不能混进目录形态；目录形态的关闭记录在
        // _closedInMemory 里，不并进来用户跑 reload 就看不到「它还关着」。
        // 只认这次真正扫到的包，包删了留下的旧标记不会印出来。
        // zip 形态关闭是物理改名（.dis 看得见），不进这句；这句只说目录形态。
        List<string> retained = new();
        lock (_gate)
        {
            foreach (string id in _closedInMemory)
            {
                if (packages.ContainsKey(id))
                {
                    retained.Add(id);
                }
            }
        }

        if (retained.Count > 0)
        {
            Logger.Log(LogLevel.Info, $"[plugin] 目录形态的关闭状态已保留：{string.Join(",", retained)}");
        }

        DependencyGraphResult graph = DependencyGraph.Build(manifests);
        ApplyGraphRejects(graph);

        PluginCompiler compiler = new(pluginRoot);
        // Discover → Warmup → Load：先把能编的都并发编好（含写缓存），再按拓扑序逐个 Load。
        // 预热失败不拦启动，失败结果照样进表，Launch 拿到就按自己的失败路径落状态，不再重复编一次。
        Dictionary<string, PluginCompileResult> warmed = Warmup(compiler, graph.Order, keepHotReloadOff);
        foreach (string id in graph.Order)
        {
            if (keepHotReloadOff is not null && keepHotReloadOff.Contains(id))
            {
                continue;
            }

            Launch(compiler, id, warmed);
        }

        Logger.Log(LogLevel.Info, $"[plugin] 本次启动：发现 {packages.Count} 个包，运行 {Hosts.Count} 个，其余见 plugins 命令");
        return true;
    }

    /// <summary>预热：把「开的」包并发 4 编进内存并落缓存，供 <see cref="Launch"/> 直接复用。</summary>
    /// <param name="compiler">本次启动共用的编译器。</param>
    /// <param name="order">依赖图给的拓扑序，被拒的包不在里面。</param>
    /// <returns>id → 编译结果；只含真编过的包，失败结果也在表里。</returns>
    /// <remarks>
    /// 不等编译结果的包有三类：注入面被上游挡住（等 Launch 落等待依赖状态）、清单/包缺项、
    /// 以及预热期抛异常——这三类都跳过预热，交给 Launch 走原路径，预热绝不影响它们的状态。
    /// 注入面按「包里还有没有前置」判，不按「前置进没进」判：消费者比生产者先进不了，
    /// 但注入的是前置包里的契约原文，与前置在不在运行无关，编出来的字节一模一样。
    /// </remarks>
    private static Dictionary<string, PluginCompileResult> Warmup(PluginCompiler compiler, IReadOnlyList<string> order, HashSet<string>? keepHotReloadOff = null)
    {
        var warmed = new Dictionary<string, PluginCompileResult>(StringComparer.Ordinal);
        // 预热期间没有任何宿主进入，只有物理关闭会挡注入面：这一遍就是「开的包全预热」
        IReadOnlyList<DeclProvider> providers = BuildProviders(hostedOnly: false);
        List<(PluginManifest Manifest, PluginSource Source, string ManifestPath, DeclInjection Injection)> jobs = new();

        foreach (string id in order)
        {
            if (keepHotReloadOff is not null && keepHotReloadOff.Contains(id))
            {
                continue;
            }

            PluginManifest manifest;
            PluginSource source;
            string manifestPath;
            lock (_gate)
            {
                if (!_manifests.TryGetValue(id, out PluginManifest? found) || !_sources.TryGetValue(id, out PluginSource? foundSource))
                {
                    continue; // 门禁没过的包不在 order 里；真漏了也由 Launch 自己失败
                }

                manifest = found;
                source = foundSource;
                manifestPath = _gates[id].ManifestPath;
            }

            DeclInjection injection = DeclContract.Resolve(manifest, providers);
            if (!injection.Ready)
            {
                // 前置被物理关闭：预热不接管，Launch 会照原样落「临时禁用：上游已关闭」
                Logger.Log(LogLevel.Debug, $"[plugin] {id} 预热跳过（前置已关闭，交给加载阶段判定）：{injection.StatusText}");
                continue;
            }

            jobs.Add((manifest, source, manifestPath, injection));
        }

        if (jobs.Count == 0)
        {
            return warmed;
        }

        Logger.Log(LogLevel.Info, $"[plugin] 开始预热：{jobs.Count} 个包，并发 {WarmupWorkers}");
        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = WarmupWorkers }, job =>
        {
            PluginCompileResult compiled;
            try
            {
                compiled = compiler.Compile(job.Manifest, job.Source, job.ManifestPath, job.Injection.DeclTexts, providers, default);
            }
            catch (Exception ex)
            {
                // 预热只是加速：任何意外都只记一条 Warn，交给 Launch 现编现落状态
                Logger.Log(LogLevel.Warning,
                    $"[plugin] {job.Manifest.Id} 预热未完成（不影响启动，交给加载阶段现编）：{ex.GetType().Name}：{ex.Message}");
                return;
            }

            lock (warmed)
            {
                warmed[job.Manifest.Id] = compiled;
            }

            Logger.Log(LogLevel.Info, compiled.Success
                ? $"[plugin] {job.Manifest.Id} 预热完成：{(compiled.CacheHit ? "cache hit" : "cache miss")}，{compiled.AssemblyBytes?.Length ?? 0} 字节，{compiled.ElapsedMilliseconds} ms"
                : $"[plugin] {job.Manifest.Id} 预热失败：{compiled.ErrorCode}（不影响启动，稍后落状态）");
        });

        int hit = 0;
        int miss = 0;
        int failed = 0;
        foreach (PluginCompileResult compiled in warmed.Values)
        {
            if (!compiled.Success)
            {
                failed++;
            }
            else if (compiled.CacheHit)
            {
                hit++;
            }
            else
            {
                miss++;
            }
        }

        Logger.Log(LogLevel.Info, $"[plugin] 预热结束：cache hit {hit}，cache miss {miss}，编译失败 {failed}");
        return warmed;
    }

    /// <summary>停止并卸载全部插件：逆序退出，置空静态集合；单个失败不影响其它。</summary>
    /// <remarks>启用判据同 <see cref="Start"/>：模块关闭时从未启动，Stop 只做清空，不碰模块状态。</remarks>
    internal static void Stop() => Stop(preserveClosed: false);

    /// <summary>停止并卸载全部插件。</summary>
    /// <param name="preserveClosed">true 时保留目录形态关闭标记与残留账目。</param>
    private static void Stop(bool preserveClosed) => Stop(preserveClosed, keepIds: null);

    /// <summary>停止并卸载指定插件；<paramref name="keepIds"/> 里的 id 保留宿主与全部内存账目。</summary>
    /// <param name="preserveClosed">true 时保留目录形态关闭标记与残留账目。</param>
    /// <param name="keepIds">hotReload 为 false 的插件：裸 reload 时原样留在运行表里。</param>
    private static void Stop(bool preserveClosed, HashSet<string>? keepIds)
    {
        lock (_gate)
        {
            for (int i = _hosts.Count - 1; i >= 0; i--)
            {
                PluginHost host = _hosts[i];
                if (keepIds is not null && keepIds.Contains(host.Id))
                {
                    continue;
                }

                PluginLoadContext? context = host.LoadContext; // Exit 之后取不到，先在退出前抓住
                long bytes = host.ImageBytes;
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
                        RecordResidueLocked(host.Id, context, bytes);
                        PluginDiagnostics.Record(host.Id, PluginErrors.UnloadResidue, host.State.Detail);
                    }
                }
                catch (Exception ex)
                {
                    host.State.Kind = PluginStateKind.Residue;
                    host.State.Detail = ex.Message;
                    RecordResidueLocked(host.Id, context, bytes);
                    Logger.Log(LogLevel.Error, $"[plugin] {host.Id} 退出时抛异常：{ex.Message}");
                    PluginDiagnostics.Record(host.Id, PluginErrors.UnloadResidue, ex.Message);
                }
            }

            _hosts.RemoveAll(host => keepIds is null || !keepIds.Contains(host.Id));
            _startOrder.RemoveAll(id => keepIds is null || !keepIds.Contains(id));
            _states.RemoveAll(state => keepIds is null || !keepIds.Contains(state.Id));
            RemoveKeysNotKept(_manifests, keepIds);
            RemoveKeysNotKept(_sources, keepIds);
            RemoveKeysNotKept(_gates, keepIds);
            RemoveKeysNotKept(_declared, keepIds);
            RemoveKeysNotKept(_declTexts, keepIds);
            RemoveKeysNotKept(_declNamespaces, keepIds);
            RemoveKeysNotKept(_loadContexts, keepIds);
            RemoveKeysNotKept(_imageSizes, keepIds);
            if (!preserveClosed)
            {
                _closedInMemory.Clear();
                _closedZipSources.Clear();
            }

            if (preserveClosed)
            {
                // ReloadAll 走这条：残留账目必须跨过 Stop，否则重扫一次就把旧实例的账抹干净了
                PurgeResiduesLocked();
            }
            else
            {
                _residues.Clear(); // 进程级停止：残留已无从回收，账目跟着进程走
            }

            _lastPackageCount = 0;
            _started = false;
        }
    }

    /// <summary>删除字典里不在保留集合中的键；<paramref name="keepIds"/> 为 null 时清空。</summary>
    private static void RemoveKeysNotKept<TValue>(Dictionary<string, TValue> values, HashSet<string>? keepIds)
    {
        if (keepIds is null)
        {
            values.Clear();
            return;
        }

        foreach (string key in values.Keys.ToArray())
        {
            if (!keepIds.Contains(key))
            {
                values.Remove(key);
            }
        }
    }
    /// <summary>该 id 是否属于裸 reload 要原样保留的 hotReload=false 运行实例。</summary>
    private static bool IsPreservedHotReloadOff(string id, HashSet<string>? keepHotReloadOff)
    {
        if (keepHotReloadOff is null || !keepHotReloadOff.Contains(id))
        {
            return false;
        }

        lock (_gate)
        {
            return TryFindHostLocked(id) is not null;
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
            "plugins [info <id> | errors | mem | disable <id> [-f] | enable <id> [-f]]");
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
                string? id = FirstPositional(args, out bool force);
                if (id is null)
                {
                    PrintUsage();
                    return;
                }

                EnablePlugin(id, force);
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
    /// <summary>全量重扫：hotReload=false 的运行实例原样保留，其余插件先 Stop 再按登记根目录 StartAt。</summary>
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
        HashSet<string> skipped = new(StringComparer.Ordinal);
        lock (_gate)
        {
            root = _root;
            foreach ((string id, PluginManifest manifest) in _manifests)
            {
                if (!manifest.HotReload)
                {
                    skipped.Add(id);
                }
            }
        }

        if (string.IsNullOrEmpty(root))
        {
            Logger.Log(LogLevel.Warning, "[plugin] 插件根目录未登记，重扫被忽略");
            return;
        }

        List<string> skippedIds = new(skipped);
        skippedIds.Sort(StringComparer.Ordinal);
        foreach (string id in skippedIds)
        {
            Logger.Log(LogLevel.Info, $"[plugin] {id} 已跳过重载：hotReload 为 false，不允许热重载");
        }

        Stop(preserveClosed: true, skipped);
        if (!StartAt(root, skipped))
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

        PrintStatus();
    }
    /// <summary>重扫磁盘后重载指定插件，先恢复可用的前置。</summary>
    private static void ReloadOne(string id)
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        DependencyGraphResult graph = RescanForReload(id, out bool keepOld, out bool wasHotReloadable);
        PluginState? state;
        PluginGateResult? gate;
        lock (_gate)
        {
            state = TryFindStateLocked(id);
            _gates.TryGetValue(id, out gate);
        }

        if (keepOld || gate is null || !gate.Passed || graph.IsRejected(id))
        {
            if (state is null)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] 没有这个插件：{id}");
            }
            else if (state.Detail == MissingPackageDetail)
            {
                Logger.Log(LogLevel.Warning, $"[plugin] {id}：{MissingPackageDetail}");
            }

            PrintStatus();
            return;
        }

        PluginManifest fresh = gate.Manifest!;
        PluginSource freshSource = gate.Source!;
        if (!wasHotReloadable || !fresh.HotReload)
        {
            Logger.Log(LogLevel.Warning,
                $"[plugin] 该插件不允许热重载（{id} 的 plugin.json 里 hotReload 为 false），请重启 ZXMS");
            return;
        }

        if (IsUserClosed(id, freshSource, state))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 已关闭，先执行 plugins enable {id}");
            PrintStatus();
            return;
        }

        PluginCompiler compiler = new(_root);
        Dictionary<string, int> upstreamDepths = new(StringComparer.Ordinal);
        if (!CollectUpstreams(fresh, upstreamDepths, 0))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 前置超过 32 层，已停止重载");
            return;
        }

        foreach (string upstreamId in graph.Order)
        {
            if (upstreamId == id || !upstreamDepths.ContainsKey(upstreamId)) continue;
            PluginState upstream = LookupState(upstreamId);
            PluginManifest manifest = _manifests[upstreamId];
            if (!manifest.HotReload || IsUserClosed(upstreamId, _sources[upstreamId], upstream)) continue;
            if (upstream.Kind == PluginStateKind.Discovered || WaitsForUpstream(upstream))
            {
                Launch(compiler, upstreamId);
            }
        }

        if (WhyCannotActivate(id) is string reason)
        {
            Logger.Log(LogLevel.Warning, $"[plugin:{id}] 未进入：{reason}");
            PrintStatus();
            return;
        }

        DeclInjection injection = DeclContract.Resolve(fresh, BuildProviders());
        if (!injection.Ready)
        {
            // 上游关着的时候卸掉旧实例只会让服主失去一个还能跑的插件，什么也换不来
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 重载被挡：{injection.StatusText}，旧实例继续服役");
            PrintStatus();
            return;
        }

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
        PluginHost? host = CreateHost(fresh, freshSource, compiled.AssemblyBytes, out string rejectCode, out string rejectDetail);
        if (host is null)
        {
            if (state?.Kind == PluginStateKind.Running)
            {
                PluginDiagnostics.Record(id, rejectCode, rejectDetail);
                Logger.Log(LogLevel.Error, $"[plugin] {id} 重载失败：{rejectCode} {rejectDetail}，旧实例继续服役");
            }
            else
            {
                MarkRejected(id, rejectCode, rejectDetail);
            }
            PrintStatus();
            return;
        }

        List<(string Id, bool Freed)> stopped = StopHosts(new[] { id }, force: false);
        bool oldFreed = stopped.Count == 0 || stopped[0].Freed;

        if (!host.TryEnter(out string errorCode, out string detail))
        {
            Logger.Log(LogLevel.Error, $"[plugin] {id} 重载进入失败：{errorCode} {detail}");
            PluginDiagnostics.Record(id, errorCode, detail); // 与 Startup 的进入失败同口径进环形缓冲，两边都记就不会一边有记录一边没有
            bool recycled = DiscardFailedHost(host);
            AddState(new PluginState(id, PluginStateKind.CompileFailed)
            {
                ErrorCode = errorCode,
                Detail = recycled ? detail : detail + "；装配上下文未回收，重启后彻底卸载",
            });
            PrintStatus();
            return;
        }

        ApplyGate(id, gate);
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

    private static DependencyGraphResult RescanForReload(string targetId, out bool keepOld, out bool wasHotReloadable)
    {
        var packages = DiscoverPackages(_root, out var scannedPaths, out var failures);
        HashSet<string> closed = SnapshotClosedZipIds();
        List<PluginManifest> manifests = new();
        List<string> stop = new();
        PluginState? missingTarget = null;
        keepOld = false;
        lock (_gate)
        {
            wasHotReloadable = !_manifests.TryGetValue(targetId, out PluginManifest? previousManifest) || previousManifest.HotReload;
            foreach ((string id, PluginGateResult gate) in packages)
            {
                if (!gate.Passed) continue;
                if (IsUserClosed(id, gate.Source!, TryFindStateLocked(id)))
                {
                    closed.Add(id);
                    continue;
                }

                manifests.Add(gate.Manifest!);
            }

            if (!packages.ContainsKey(targetId) && !failures.Any(failure => failure.Id == targetId)
                && ((_sources.TryGetValue(targetId, out PluginSource? targetSource) && !scannedPaths.Contains(targetSource.Location))
                    || TryFindStateLocked(targetId)?.Detail == MissingPackageDetail))
            {
                // 只有本次重载的目标显示缺包，其余消失的包直接摘册。
                missingTarget = new PluginState(targetId, PluginStateKind.Stopped) { Detail = MissingPackageDetail };
            }

            // 只有本次目标缺包时保留 Stopped；其他消失的包都从状态表移除。
            // 同一路径的门禁失败保留旧实例。缺包或重复 id 仍由新依赖图判定。
            foreach (PluginHost host in _hosts)
            {
                string id = host.Id;
                PluginSource previousSource = _sources[id];
                if (!scannedPaths.Contains(previousSource.Location) || closed.Contains(id)
                    || failures.Any(failure => failure.Id == id && failure.Code == PluginErrors.IdInvalid)
                    || (packages.TryGetValue(id, out PluginGateResult? freshGate) && freshGate.Passed)
                    || packages.Values.Any(candidate => candidate.Source!.Location == previousSource.Location && candidate.Manifest!.Id != id)) continue;

                packages[id] = _gates[id];
                manifests.Add(_manifests[id]);
                keepOld |= id == targetId;
            }
        }

        DependencyGraphResult graph = DependencyGraph.Build(manifests);
        HashSet<string> ordered = new(graph.Order, StringComparer.Ordinal);
        lock (_gate)
        {
            for (int i = _hosts.Count - 1; i >= 0; i--)
            {
                if (!ordered.Contains(_hosts[i].Id)) stop.Add(_hosts[i].Id);
            }
        }

        StopHosts(stop, force: false);
        lock (_gate)
        {
            _manifests.Clear();
            _sources.Clear();
            _gates.Clear();
            foreach (string id in _declTexts.Keys.ToArray())
            {
                if (ordered.Contains(id) && TryFindHostLocked(id) is not null) continue;
                _declared.Remove(id);
                _declTexts.Remove(id);
                _declNamespaces.Remove(id);
            }

            _states.RemoveAll(state => !packages.ContainsKey(state.Id));
            foreach ((string id, PluginGateResult gate) in packages)
            {
                if (TryFindHostLocked(id) is not null)
                {
                    // 消费者仍须使用运行实例的契约，直到对应的新实例加载。
                    _manifests[id] = gate.Manifest!;
                    _sources[id] = gate.Source!;
                    _gates[id] = gate;
                }
                else
                {
                    ApplyGate(id, gate);
                }

                PluginState? previous = TryFindStateLocked(id);
                if (closed.Contains(id))
                {
                    if (previous?.Kind is not (PluginStateKind.Stopped or PluginStateKind.StoppedForced))
                    {
                        AddState(new PluginState(id, PluginStateKind.Stopped));
                    }
                }
                else if (gate.Passed && (previous is null || previous.Kind == PluginStateKind.Rejected || previous.Detail == MissingPackageDetail))
                {
                    AddState(new PluginState(id, PluginStateKind.Discovered));
                }
            }

            if (missingTarget is not null) AddState(missingTarget);
        }

        foreach ((string id, string code, string detail) in failures)
        {
            if (ordered.Contains(id))
            {
                Logger.Log(LogLevel.Warning, $"[plugin] {id} 重扫失败：{code} {detail}，旧实例继续服役");
                continue;
            }

            MarkRejected(id, code, detail);
        }

        ApplyGraphRejects(graph);
        keepOld &= ordered.Contains(targetId);
        return graph;
    }

    private static bool CollectUpstreams(PluginManifest manifest, Dictionary<string, int> upstreamDepths, int depth)
    {
        if (depth > 32) return false;
        if (upstreamDepths.TryGetValue(manifest.Id, out int seenDepth) && seenDepth >= depth) return true;
        upstreamDepths[manifest.Id] = depth;
        foreach (PluginRequirement requirement in manifest.Requires)
        {
            if (!CollectUpstreams(_manifests[requirement.Id], upstreamDepths, depth + 1)) return false;
        }

        return true;
    }

    /// <summary>仅由缺前置产生的等待状态允许在重扫时自动恢复。</summary>
    private static bool WaitsForUpstream(PluginState state) =>
        state.Kind == PluginStateKind.WaitingDeps && state.Reason is
            WaitingReason.MissingUpstream or WaitingReason.UpstreamClosed or WaitingReason.UpstreamTemporarilyDisabled;

    /// <summary>区分用户关闭与依赖等待。</summary>
    /// <remarks>
    /// WaitingDeps 且原因属于缺前置、上游关闭或上游未就绪时自动恢复；Stopped 与 StoppedForced 表示用户关闭。
    /// IsClosedLocked 检查 zip 的 .dis 与目录内存标记。只看状态不够：目录重扫后可能先变成 Discovered。
    /// </remarks>
    private static bool IsUserClosed(string id, PluginSource source, PluginState? state)
    {
        // 重扫可能将目录插件记成 Discovered，仍要检查 IsClosedLocked；单看状态会误拉起。
        return IsPhysicallyClosed(id, source) || state?.Kind == PluginStateKind.StoppedForced
            || (state?.Kind == PluginStateKind.Stopped && state.Detail != MissingPackageDetail);
    }

    /// <summary>记一笔卸载残留；同一装配上下文只记一次。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="context">没回收的装配上下文，null 表示拿不到，不记。</param>
    /// <param name="bytes">该实例的体积。</param>
    private static void RecordResidueLocked(string id, PluginLoadContext? context, long bytes)
    {
        if (context is null)
        {
            return;
        }

        foreach (ResidueEntry entry in _residues)
        {
            if (entry.Reference.TryGetTarget(out PluginLoadContext? existing) && ReferenceEquals(existing, context))
            {
                return;
            }
        }

        _residues.Add(new ResidueEntry(id, context, bytes));
    }

    /// <summary>清掉已经被回收的残留账目；调用方必须已持有 _gate。</summary>
    private static void PurgeResiduesLocked() =>
        _residues.RemoveAll(entry => !entry.Reference.TryGetTarget(out PluginLoadContext? context) || !context.IsAlive);

    /// <summary>还没回收、又没被任何状态行代表的残留实例，按 id 合并体积。</summary>
    /// <returns>id、体积、同 id 当前是否还有运行实例；调用方必须已持有 _gate。</returns>
    private static List<(string Id, long Bytes, bool Running)> ResiduesOutsideStatesLocked()
    {
        PurgeResiduesLocked();
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal); // id → 全部残留实例体积
        var running = new HashSet<string>(StringComparer.Ordinal); // 同 id 是否还有运行实例
        foreach (ResidueEntry entry in _residues)
        {
            if (!entry.Reference.TryGetTarget(out PluginLoadContext? context) || !context.IsAlive)
            {
                continue; // 真回收了就不再算残留，账目随 Purge 一起消失
            }

            if (_loadContexts.TryGetValue(entry.Id, out PluginLoadContext? current) && ReferenceEquals(current, context))
            {
                continue; // 这个上下文就是当前实例，状态行已经在报它
            }

            if (_states.Any(state => string.Equals(state.Id, entry.Id, StringComparison.Ordinal)
                    && state.Kind == PluginStateKind.Residue))
            {
                continue; // 用户关闭后的残留已有状态行，别重复列
            }

            sizes[entry.Id] = sizes.TryGetValue(entry.Id, out long sum) ? sum + entry.Bytes : entry.Bytes;
            if (_hosts.Any(host => string.Equals(host.Id, entry.Id, StringComparison.Ordinal)))
            {
                running.Add(entry.Id);
            }
        }

        var result = new List<(string Id, long Bytes, bool Running)>(sizes.Count);
        foreach ((string id, long bytes) in sizes)
        {
            result.Add((id, bytes, running.Contains(id)));
        }

        return result;
    }

    /// <summary>plugins mem：只列还占着内存的插件；已关闭且已回收的不列也不计入合计。</summary>
    /// <remarks>
    /// 装配上下文的存活只能看弱引用：宿主自己要卸载时才会 Unload，已经被移出注册表的宿主也还得回答这个。
    /// 体积口径是「程序集字节 + 包内 lib 字节」，不是托管堆实占：后者在进程里量不到，这里不假装知道。
    /// </remarks>
    private static void PrintMemory()
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        IReadOnlyList<PluginState> states = States;
        List<string> rows = new(states.Count + 2);
        long total = 0;
        foreach (PluginState state in states)
        {
            bool hosted;
            bool alive;
            long bytes;
            lock (_gate)
            {
                hosted = TryFindHostLocked(state.Id) is not null;
                alive = _loadContexts.TryGetValue(state.Id, out PluginLoadContext? context) && context.IsAlive;
                _imageSizes.TryGetValue(state.Id, out bytes);
            }

            bool running = hosted && state.Kind == PluginStateKind.Running;
            if (!running && !alive)
            {
                continue; // 没宿主也没留着装配上下文：已经回收干净，不列也不计合计
            }

            total += bytes;
            if (running)
            {
                rows.Add(PackageOnDisk(state.Id)
                    ? $"  {state.Id,-12} {FormatSize(bytes)}"
                    : $"  {state.Id,-12} {FormatSize(bytes)}   {OrphanNotice}");
                continue;
            }

            rows.Add($"  {state.Id,-12} {FormatSize(bytes)}   {ResidueNotice}");
        }

        // 热重载换下的旧实例不在状态表里：单靠状态行永远看不到它，这里按残留表补行
        List<(string Id, long Bytes, bool Running)> residues;
        lock (_gate)
        {
            residues = ResiduesOutsideStatesLocked();
        }

        foreach ((string id, long bytes, bool running) in residues)
        {
            total += bytes;
            rows.Add($"  {id,-12} {FormatSize(bytes)}   {ResidueNotice}" + (running ? "（旧实例）" : string.Empty));
        }

        if (rows.Count == 0)
        {
            Logger.Log(LogLevel.Info, states.Count == 0 ? "[plugin] 没有发现插件" : "[plugin] 没有占着内存的插件");
            return;
        }

        long orphan = 0;
        foreach (PluginState state in states)
        {
            bool hosted;
            long size;
            lock (_gate)
            {
                hosted = TryFindHostLocked(state.Id) is not null;
                _imageSizes.TryGetValue(state.Id, out size);
            }

            if (hosted && state.Kind == PluginStateKind.Running && !PackageOnDisk(state.Id))
            {
                orphan += size;
            }
        }

        List<string> lines = new(rows.Count + 4) { "插件内存", string.Empty };
        lines.AddRange(rows);
        lines.Add($"合计 {FormatSize(total)}");
        if (orphan > 0)
        {
            // 包没了实例还在跑：这份钱照实算在合计里，另外点一句，别让服主以为全是正常项
            lines.Add($"其中 {FormatSize(orphan)} 属于磁盘已无包的实例");
        }

        Logger.Log(LogLevel.Info, string.Join('\n', lines), LogLayout.NewLine);
    }

    /// <summary>体积文案：整 MB 一位小数；不足 0.05 MB 时退到 KB，不打出「0.0 MB」这种没信息量的行。</summary>
    /// <param name="bytes">字节数。</param>
    private static string FormatSize(long bytes)
    {
        double megabytes = bytes / 1024d / 1024d;
        return megabytes < 0.05d
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d:0.#} KB")
            : string.Create(CultureInfo.InvariantCulture, $"{megabytes:0.0} MB");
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
    /// <remarks>
    /// 读的是环形缓冲，不是状态表：失败过的插件可能已经修好或已经被移出状态表，但现场还得看得到那次失败。
    /// 只留最近 <see cref="PluginDiagnostics.Capacity"/> 条，超了就在这里说明累计次数，不假装看到了全部。
    /// </remarks>
    private static void PrintErrors()
    {
        if (PluginSystemOff())
        {
            Logger.Log(LogLevel.Info, DisabledNotice);
            return;
        }

        IReadOnlyList<PluginDiagnostic> entries = PluginDiagnostics.Snapshot();
        if (entries.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[plugin] 没有失败记录");
            return;
        }

        List<string> lines = new(entries.Count * 4);
        foreach (PluginDiagnostic entry in entries)
        {
            entry.AppendLines(lines);
        }

        long recorded = PluginDiagnostics.TotalRecorded;
        if (recorded > entries.Count)
        {
            lines.Add($"（累计 {recorded} 次失败，这里只列最近 {entries.Count} 次）");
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

        CloseOutcome outcome = ClosePackage(id, source);
        if (outcome == CloseOutcome.Failed)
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
                    state.Detail = outcome == CloseOutcome.AlreadyClosed
                        ? "已关闭：包此前已是 " + DisabledSuffix
                        : source.Kind == PluginSourceKind.Zip
                            ? "物理关闭：包已改名为 " + DisabledSuffix
                            : "内存态关闭：目录形态不能改名";
                }
            }
        }
        else
        {
            if (!force)
            {
                lock (_gate)
                {
                    PluginState? state = TryFindStateLocked(id);
                    if (state is not null && string.IsNullOrEmpty(state.Detail))
                    {
                        state.Detail = outcome == CloseOutcome.AlreadyClosed
                            ? "已关闭：包此前已是 " + DisabledSuffix
                            : source.Kind == PluginSourceKind.Zip
                                ? "物理关闭：包已改名为 " + DisabledSuffix
                                : "内存态关闭：目录形态不能改名";
                    }
                }
            }

            bool freed = stopped[0].Freed;
            Logger.Log(freed ? LogLevel.Info : LogLevel.Warning,
                $"[plugin] {id} 已{(force ? "强制" : "")}关闭" + (freed ? "" : "，但装配上下文未回收"));
        }

        CascadeClosed(new[] { id });
        PrintStatus();
    }

    /// <summary>启用一个插件：装回原名 → 重新过门禁 → 载入 → 一次拓扑传播把等待中的下游拉起来。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="force">跳过死循环扫描，其他门禁照常执行。</param>
    /// <remarks>加法受 hotReload 限制：false 的包在改名之前就被拒，不留半改半载的中间态。</remarks>
    private static void EnablePlugin(string id, bool force = false)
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
            if ((manifest is null || source is null) && _closedZipSources.TryGetValue(id, out var closed)
                && File.Exists(closed.Source.Location + DisabledSuffix))
            {
                manifest = closed.Manifest;
                source = closed.Source;
            }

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

        PluginGateResult gate = PluginGate.Check(source.Location, ReservedIdsExcept(id), skipDeadLoop: force);
        if (!gate.Passed || gate.Manifest!.Id != id)
        {
            if (gate.Passed) gate.Fail(PluginErrors.IdInvalid, $"插件 id 已改为 {gate.Manifest!.Id}");
            if (gate.ErrorCode == PluginErrors.DeadLoop && gate.Manifest?.Id == id)
            {
                ApplyGate(id, gate);
            }

            MarkRejected(id, gate.ErrorCode, gate.Detail);
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 启用失败：{gate.ErrorCode} {gate.Detail}");
            PrintStatus();
            return;
        }

        ApplyGate(id, gate);
        lock (_gate) _closedZipSources.Remove(id);

        PluginCompiler compiler = new(_root);
        Launch(compiler, id);
        if (force && LookupState(id).Kind == PluginStateKind.Running)
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 已按强制请求加载（跳过死循环检测）");
        }

        // 一次拓扑传播：等待中的下游全体重试，成功即回运行中，不重启进程
        LaunchWaiting(compiler);
        PrintStatus();
    }

    /// <summary>把包物理置为关闭：zip 改名为 <c>xxx.zip.dis</c>；目录形态改不了名，只记内存态。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="source">已登记的包来源。</param>
    /// <returns>关闭结果；<see cref="CloseOutcome.Failed"/> 时已打印原因，调用方就此收手。</returns>
    private static CloseOutcome ClosePackage(string id, PluginSource source)
    {
        if (source.Kind != PluginSourceKind.Zip)
        {
            lock (_gate)
            {
                _closedInMemory.Add(id);
            }

            Logger.Log(LogLevel.Info, $"[plugin] {id} 是目录形态的包，不能改名，已标记内存态关闭");
            return CloseOutcome.Closed;
        }

        string path = source.Location;
        string disabledPath = path + DisabledSuffix;
        if (File.Exists(disabledPath))
        {
            // 外部已经改过名：关闭的目标状态已经达成，实例照常要停，不能把命令吞在半路
            lock (_gate)
            {
                if (_manifests.TryGetValue(id, out PluginManifest? manifest))
                {
                    _closedZipSources[id] = (manifest, source);
                }
            }

            Logger.Log(LogLevel.Info, $"[plugin] {id} 的包已经是关闭状态：{Path.GetFileName(disabledPath)}");
            return CloseOutcome.AlreadyClosed;
        }

        if (!File.Exists(path))
        {
            Logger.Log(LogLevel.Warning, $"[plugin] {id} 的包不见了：{path}");
            return CloseOutcome.Failed;
        }

        if (!TryMovePackage(path, disabledPath, out string detail))
        {
            Logger.Log(LogLevel.Error, $"[plugin] {id} 改名失败：{detail}");
            return CloseOutcome.Failed;
        }

        lock (_gate) _closedZipSources[id] = (_manifests[id], source);

        Logger.Log(LogLevel.Info, $"[plugin] {id} 已改名为 {Path.GetFileName(disabledPath)}");
        return CloseOutcome.Closed;
    }

    /// <summary>关闭包的结果。</summary>
    private enum CloseOutcome
    {
        /// <summary>本次已把包置为关闭态（zip 改名成功或目录记下内存标记）。</summary>
        Closed,

        /// <summary>包此前已经是关闭态（外部改过名），实例仍需卸载。</summary>
        AlreadyClosed,

        /// <summary>关闭失败，调用方就此收手。</summary>
        Failed,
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
        List<PluginManifest> manifests = new();
        HashSet<string> waiting = new(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach ((string id, PluginManifest manifest) in _manifests)
            {
                PluginState? state = TryFindStateLocked(id);
                if (!_gates[id].Passed || IsUserClosed(id, _sources[id], state)) continue;
                manifests.Add(manifest);
                if (manifest.HotReload && state?.Kind == PluginStateKind.WaitingDeps) waiting.Add(id);
            }
        }

        if (waiting.Count == 0) return;
        foreach (string id in DependencyGraph.Build(manifests).Order)
        {
            if (waiting.Contains(id)) Launch(compiler, id);
        }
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
            // Exit 会把 _loadContext 置空：没回收的那份上下文与体积必须赶在退出前抓住
            PluginLoadContext? context = host.LoadContext;
            long bytes = host.ImageBytes;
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

            if (!freed)
            {
                // 重载会立刻用新实例覆盖状态行与 _loadContexts：不在这里记账，旧 ALC 就没人再提
                lock (_gate)
                {
                    RecordResidueLocked(host.Id, context, bytes);
                }

                PluginDiagnostics.Record(host.Id, PluginErrors.UnloadResidue, "退出后内存未释放");
            }

            results.Add((host.Id, freed));
        }

        return results;
    }

    /// <summary>丢掉一个没能进入的宿主：立刻拆解并摘掉注册表里的内存账目，不留半成品。</summary>
    /// <param name="host">进入失败的宿主，此时必然不在 <c>_hosts</c> 里。</param>
    /// <returns>装配上下文是否真被回收；false 表示残留，调用方要把这件事写进状态。</returns>
    /// <remarks>
    /// 进入失败的宿主既不能用、又占着装配上下文与体积账目：留在 <c>_hosts</c> 里等下次 Stop，
    /// 会让 <c>plugins mem</c> 把一份没跑起来的东西算进合计，也让状态表与宿主表各说一套。
    /// 这里在锁外调 Exit（作者代码可能慢），再把 <c>_loadContexts</c> / <c>_imageSizes</c> 的条目摘掉；
    /// 回收不干净的照实说，不假装干净。
    /// </remarks>
    private static bool DiscardFailedHost(PluginHost host)
    {
        PluginLoadContext? context = host.LoadContext; // Exit 之后取不到
        long bytes = host.ImageBytes;
        bool recycled;
        try
        {
            recycled = host.Exit();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[plugin] {host.Id} 进入失败后拆解抛异常：{ex.Message}");
            recycled = false;
        }

        if (!recycled)
        {
            // 真没收回来的就留着账目：plugins mem 会照实列成「已关闭但未回收」并计入合计，
            // 摘掉条目等于把占着的内存藏起来，宁可多一行也不要假数字
            lock (_gate)
            {
                RecordResidueLocked(host.Id, context, bytes);
            }

            Logger.Log(LogLevel.Warning, $"[plugin] {host.Id} 进入失败后装配上下文未回收，重启后彻底卸载");
            return false;
        }

        lock (_gate)
        {
            // Exit 已经 Unload 并回收，条目只剩一个死引用与体积账目：一起摘掉，plugins mem 不再算它
            _loadContexts.Remove(host.Id);
            _imageSizes.Remove(host.Id);
        }

        return true;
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
            _declTexts.Remove(id);
            _declNamespaces.Remove(id);
        }

        if (gate.Passed) RecordContracts(gate.Manifest!, gate);
    }

    /// <summary>包是否已被物理或内存态关闭。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="source">已登记的包来源。</param>
    /// <returns>已关闭返回 true。</returns>
    private static bool IsPhysicallyClosed(string id, PluginSource source)
    {
        lock (_gate)
        {
            return IsClosedLocked(id, source);
        }
    }

    /// <summary>锁内版本的关闭判定。调用方必须已持 <c>_gate</c>。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="source">已登记的包来源。</param>
    /// <returns>已关闭返回 true。</returns>
    private static bool IsClosedLocked(string id, PluginSource source)
    {
        if (_closedInMemory.Contains(id)) return true;
        if (source.Kind != PluginSourceKind.Zip) return false;
        return !File.Exists(source.Location) && File.Exists(source.Location + DisabledSuffix);
    }

    /// <summary>除自己以外的已登记 id + 内置模块编号，用作门 3 的保留名集合。</summary>
    /// <param name="id">本次要过门的插件 id。</param>
    /// <returns>保留名列表；内置编号永远在列，插件拿不到同名 id。</returns>
    private static List<string> ReservedIdsExcept(string id)
    {
        List<string> reserved = new(BuiltinReservedIds);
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
        if (ModuleOff())
        {
            return true;
        }

        lock (_gate)
        {
            return !_started;
        }
    }

    /// <summary>只看模块开关：<c>fn.plugin</c> 被列成关闭或半加载。</summary>
    /// <returns>模块没启用返回 true。</returns>
    /// <remarks>与 <see cref="PluginSystemOff"/> 分开：启动入口要判的只是模块，此时 <c>_started</c> 必然还是 false。</remarks>
    private static bool ModuleOff()
        => ModuleRegistry.IsDisabled(ModuleIds.FuncPlugin) || ModuleRegistry.IsHalf(ModuleIds.FuncPlugin);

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
        Logger.Log(LogLevel.Warning, "[plugin] 用法：plugins [info <id> | errors | mem | disable <id> [-f] | enable <id> [-f]]");
    }

    private static Dictionary<string, PluginGateResult> DiscoverPackages(string root, out HashSet<string> paths,
        out List<(string Id, string Code, string Detail)> failures)
    {
        Dictionary<string, PluginGateResult> candidates = new(StringComparer.Ordinal);
        paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        failures = new();
        if (!Directory.Exists(root))
        {
            lock (_gate) _lastPackageCount = 0;
            return candidates;
        }

        (List<string> packages, List<string> conflicts) = CollectPackages(root);
        lock (_gate) _lastPackageCount = packages.Count;
        foreach (string conflict in conflicts)
        {
            failures.Add((conflict, PluginErrors.IdInvalid,
                $"{conflict}.zip 与 {conflict}.zip{DisabledSuffix} 并存，{OpenCloseConflictText}"));
        }

        Dictionary<string, List<string>> owners = new(StringComparer.Ordinal);
        foreach (string path in packages)
        {
            paths.Add(path);
            PluginGateResult gate = PluginGate.Check(path, BuiltinReservedIds);
            string id = gate.Manifest?.Id ?? Path.GetFileNameWithoutExtension(path);
            if (!gate.Passed)
            {
                failures.Add((id, gate.ErrorCode, gate.Detail));
                // E146 已通过身份和契约检查，保留来源供 enable -f 重新检查。
                if (gate.ErrorCode != PluginErrors.DeadLoop || gate.Manifest is null || gate.Source is null) continue;
            }

            if (!owners.TryGetValue(id, out List<string>? copies))
            {
                copies = new List<string>();
                owners.Add(id, copies);
            }

            copies.Add(path);
            candidates.TryAdd(id, gate);
        }

        foreach ((string id, List<string> copies) in owners)
        {
            if (copies.Count < 2) continue;
            candidates.Remove(id);
            failures.Add((id, PluginErrors.IdInvalid, DuplicatePackageText(copies)));
        }

        return candidates;
    }

    private static HashSet<string> SnapshotClosedZipIds()
    {
        lock (_gate)
        {
            foreach ((string id, (PluginManifest Manifest, PluginSource Source) closed) in _closedZipSources.ToArray())
            {
                if (!File.Exists(closed.Source.Location) && File.Exists(closed.Source.Location + DisabledSuffix)) continue;
                _closedZipSources.Remove(id);
            }

            return new HashSet<string>(_closedZipSources.Keys, StringComparer.Ordinal);
        }
    }

    private static void ApplyGraphRejects(DependencyGraphResult graph)
    {
        foreach (GraphReject reject in graph.Rejects)
        {
            _ = WhyCannotActivate(reject.Id);
        }
    }

    /// <summary>统一判定所有激活入口；返回拒绝文案，允许激活时返回空值。判定只更新内存状态。</summary>
    private static string? WhyCannotActivate(string id)
    {
        var manifests = new List<PluginManifest>();
        var closed = SnapshotClosedZipIds();
        Dictionary<string, PluginGateResult> packages;
        PluginManifest manifest;
        bool hosted;
        lock (_gate)
        {
            hosted = TryFindHostLocked(id) is not null;
            packages = new Dictionary<string, PluginGateResult>(_gates, StringComparer.Ordinal);
            if (!packages.TryGetValue(id, out PluginGateResult? targetGate) || !targetGate.Passed)
            {
                return TryFindStateLocked(id)?.Describe() ?? $"没有这个插件：{id}";
            }

            manifest = targetGate.Manifest!;
            foreach ((string candidateId, PluginGateResult gate) in packages)
            {
                if (!gate.Passed) continue;
                if (candidateId != id && IsUserClosed(candidateId, gate.Source!, TryFindStateLocked(candidateId)))
                {
                    closed.Add(candidateId);
                    continue;
                }

                manifests.Add(gate.Manifest!);
            }
        }

        DependencyGraphResult graph = DependencyGraph.Build(manifests);
        if (graph.RejectOf(id) is GraphReject reject)
        {
            PluginState refusal;
            if (FirstClosedRequirement(manifest, closed) is string closedUpstream)
            {
                refusal = new PluginState(id, PluginStateKind.WaitingDeps) { UpstreamId = closedUpstream, Reason = WaitingReason.UpstreamClosed };
                if (!hosted) MarkWaitingUpstream(id, closedUpstream, WaitingReason.UpstreamClosed);
            }
            else if (reject.UpstreamId is string failedUpstream
                && packages.TryGetValue(failedUpstream, out PluginGateResult? failedGate) && !failedGate.Passed)
            {
                refusal = new PluginState(id, PluginStateKind.WaitingDeps) { UpstreamId = failedUpstream, Reason = WaitingReason.UpstreamTemporarilyDisabled };
                if (!hosted) MarkWaitingUpstream(id, failedUpstream, WaitingReason.UpstreamTemporarilyDisabled);
            }
            else if (reject.TemporarilyDisabled)
            {
                refusal = new PluginState(id, PluginStateKind.WaitingDeps)
                {
                    UpstreamId = reject.UpstreamId, UpstreamVersion = reject.UpstreamVersion, RequiredVersion = reject.RequiredVersion,
                    Reason = reject.ErrorCode == PluginErrors.DependencyRange ? WaitingReason.VersionMismatch : WaitingReason.MissingUpstream,
                };
                if (!hosted) MarkWaitingDeps(reject);
            }
            else if (reject.ErrorCode == PluginErrors.DependencyMissing && manifest.Requires.FirstOrDefault(requirement =>
                graph.RejectOf(requirement.Id)?.ErrorCode == PluginErrors.DependencyMissing) is { } blocked)
            {
                refusal = new PluginState(id, PluginStateKind.WaitingDeps) { UpstreamId = blocked.Id, Reason = WaitingReason.UpstreamTemporarilyDisabled };
                if (!hosted) MarkWaitingUpstream(id, blocked.Id, WaitingReason.UpstreamTemporarilyDisabled);
            }
            else
            {
                refusal = new PluginState(id, PluginStateKind.Rejected) { ErrorCode = reject.ErrorCode };
                if (!hosted) MarkRejected(id, reject.ErrorCode, reject.Reason);
            }

            return refusal.Describe();
        }

        lock (_gate)
        {
            foreach (PluginRequirement requirement in manifest.Requires)
            {
                if (TryFindHostLocked(requirement.Id) is not null) continue;
                WaitingReason reason = TryFindStateLocked(requirement.Id)?.Kind switch
                {
                    PluginStateKind.CompileFailed => WaitingReason.UpstreamCompileFailed,
                    PluginStateKind.WaitingDeps => WaitingReason.UpstreamTemporarilyDisabled,
                    _ => WaitingReason.UpstreamClosed,
                };
                if (!hosted) MarkWaitingUpstream(id, requirement.Id, reason);
                return new PluginState(id, PluginStateKind.WaitingDeps) { UpstreamId = requirement.Id, Reason = reason }.Describe();
            }
        }

        return null;
    }

    private static void MarkWaitingUpstream(string id, string upstream, WaitingReason reason)
    {
        var state = new PluginState(id, PluginStateKind.WaitingDeps) { UpstreamId = upstream, Reason = reason };
        state.Detail = state.Describe();
        AddState(state);
        Logger.Log(LogLevel.Warning, $"[plugin] {id}：{state.Detail}");
    }

    /// <summary>枚举插件包根目录下的 zip 与解包目录；跳过点开头的条目。</summary>
    /// <param name="pluginRoot">插件根目录。</param>
    /// <returns>
    /// <c>Packages</c> 要过门禁的包；<c>OpenCloseConflicts</c> 同名 <c>.zip</c> 与 <c>.zip.dis</c>
    /// 并存的包名（按关处理，不再进入门禁）。
    /// </returns>
    /// <remarks>
    /// 顺序只影响日志与状态的可读性，不影响判定：同一个 id 出现多份时由 <see cref="DuplicatePackageText"/>
    /// 整体拒收，不存在「谁先登记谁赢」（2026-12-05 废除目录优先）。
    /// 开+关并存必须报出来（01-方案 §2）：静默当「开」会让服主以为插件关着。
    /// </remarks>
    private static (List<string> Packages, List<string> OpenCloseConflicts) CollectPackages(string pluginRoot)
    {
        List<string> directories = new();
        List<string> zips = new();
        List<string> conflicts = new();
        foreach (FileSystemInfo info in new DirectoryInfo(pluginRoot).EnumerateFileSystemInfos())
        {
            if (info.Name.StartsWith('.'))
            {
                continue;
            }

            if (info is DirectoryInfo)
            {
                if (info.Name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                directories.Add(info.FullName);
                continue;
            }

            if (!string.Equals(info.Extension, ".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.Exists(info.FullName + DisabledSuffix))
            {
                conflicts.Add(Path.GetFileNameWithoutExtension(info.Name)); // 同名的开与关并存
                continue;
            }

            zips.Add(info.FullName);
        }

        directories.Sort(StringComparer.Ordinal);
        zips.Sort(StringComparer.Ordinal);
        conflicts.Sort(StringComparer.Ordinal);

        List<string> packages = new(directories.Count + zips.Count); // 目录在前、zip 在后
        packages.AddRange(directories);
        packages.AddRange(zips);
        return (packages, conflicts);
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
    /// <param name="compiler">本次启动共用的编译器。</param>
    /// <param name="id">插件 id。</param>
    /// <param name="warmed">预热结果；命中就直接用它的字节，不再编第二次。</param>
    private static void Launch(PluginCompiler compiler, string id, IReadOnlyDictionary<string, PluginCompileResult>? warmed = null)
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

        if (WhyCannotActivate(id) is string reason)
        {
            Logger.Log(LogLevel.Warning, $"[plugin:{id}] 未进入：{reason}");
            return;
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

        PluginCompileResult compiled;
        if (warmed is not null && warmed.TryGetValue(id, out PluginCompileResult? prepared))
        {
            compiled = prepared; // 预热已经把字节和缓存都备好，这里只落状态
        }
        else
        {
            compiled = compiler.Compile(manifest, source, manifestPath, injection.DeclTexts, BuildProviders(), default);
        }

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
        PluginHost? host = CreateHost(manifest, source, compiled.AssemblyBytes, out string rejectCode, out string rejectDetail);
        if (host is null)
        {
            MarkRejected(id, rejectCode, rejectDetail);
            return;
        }

        if (!host.TryEnter(out string errorCode, out string detail))
        {
            Logger.Log(LogLevel.Error, $"[plugin] {id} 进入失败：{errorCode} {detail}");
            PluginDiagnostics.Record(id, errorCode, detail); // 这条不走 PluginCompiler.LogFailure，得自己进环形缓冲
            bool recycled = DiscardFailedHost(host);
            AddState(new PluginState(id, PluginStateKind.CompileFailed)
            {
                ErrorCode = errorCode,
                Detail = recycled ? detail : detail + "；装配上下文未回收，重启后彻底卸载",
            });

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
    private static PluginHost? CreateHost(PluginManifest manifest, PluginSource source, byte[] assemblyBytes, out string errorCode, out string detail)
    {
        // 字节取自包来源本身：zip 与目录一条路，不需要解包目录
        IReadOnlyDictionary<string, byte[]> libMap = PluginLoadContext.BuildLibMap(source);
        var loadContext = new PluginLoadContext(manifest.Id, libMap);
        long imageBytes = assemblyBytes.Length;
        foreach (byte[] library in libMap.Values)
        {
            imageBytes += library.Length; // 包内 lib 也压在插件自己的装配上下文里，算进体积
        }

        try
        {
            Assembly assembly = loadContext.LoadFromBytes(assemblyBytes);
            PluginEntryResult entry = PluginEntryDiscovery.Discover(assembly, manifest.Id);
            if (!entry.Success || entry.EntryType is null)
            {
                errorCode = entry.ErrorCode ?? PluginErrors.EntryMissing;
                detail = entry.Detail ?? "入口不可用";
                UnloadOrRecord(manifest.Id, loadContext, imageBytes);
                return null;
            }

            // E145 双向校验：契约标记与实现必须互相对应，校验不过就在实例化之前收住
            if (VerifyServiceMarkers(assembly, manifest.Id) is string mismatch)
            {
                errorCode = PluginErrors.ProxyMismatch;
                detail = mismatch;
                UnloadOrRecord(manifest.Id, loadContext, imageBytes);
                return null;
            }

            if (Activator.CreateInstance(entry.EntryType) is not IZxmPlugin instance)
            {
                errorCode = PluginErrors.EntryNotConstructible;
                detail = $"入口实例不是 IZxmPlugin：{entry.EntryType.FullName}";
                UnloadOrRecord(manifest.Id, loadContext, imageBytes);
                return null;
            }

            errorCode = string.Empty;
            detail = string.Empty;

            // 记一份装配上下文：宿主自己不暴露 ALC，而 plugins mem 要如实回答「装了没回收」，只有这里拿得到
            lock (_gate)
            {
                _loadContexts[manifest.Id] = loadContext;
                _imageSizes[manifest.Id] = imageBytes;
            }

            return new PluginHost(manifest, loadContext, instance, _dependencies, ReadProxyFactories(assembly), imageBytes);
        }
        catch (Exception ex)
        {
            // 载入期异常（缺依赖程序集、构造抛错…）同样要收住，否则一个坏包能把整轮启动带崩
            errorCode = PluginErrors.EnterFailed;
            detail = $"{ex.GetType().Name}：{ex.Message}";
            UnloadOrRecord(manifest.Id, loadContext, imageBytes);
            return null;
        }
    }

    /// <summary>卸载失败路径：真没回收就记一笔残留，不让它从账目里消失。</summary>
    /// <param name="id">插件 id。</param>
    /// <param name="loadContext">要卸载的装配上下文。</param>
    /// <param name="bytes">该实例体积。</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnloadOrRecord(string id, PluginLoadContext loadContext, long bytes)
    {
        loadContext.Unload();
        if (!loadContext.IsAlive)
        {
            return;
        }

        lock (_gate)
        {
            RecordResidueLocked(id, loadContext, bytes);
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
    /// <param name="hostedOnly">
    /// true = 只有已经进入的宿主才算开放（加载期的口径）；
    /// false = 包还在就算开放，用于预热：这时还没有任何宿主进入，但契约原文已经读到了。
    /// </param>
    private static List<DeclProvider> BuildProviders(bool hostedOnly = true)
    {
        List<DeclProvider> providers = new();
        lock (_gate)
        {
            foreach ((string id, List<string> texts) in _declTexts)
            {
                bool open;
                if (hostedOnly)
                {
                    open = _hosts.Exists(host => string.Equals(host.Id, id, StringComparison.Ordinal));
                }
                else
                {
                    open = !_sources.TryGetValue(id, out PluginSource? source) || !IsClosedLocked(id, source);
                }

                IReadOnlyList<string> declared = _declared.TryGetValue(id, out List<string>? names)
                    ? names
                    : Array.Empty<string>(); // 没记过的老条目退回空集：只影响 E160 的友好文案，不影响加载
                providers.Add(new DeclProvider(id, texts, _declNamespaces[id], open) { Declared = declared });
            }
        }

        return providers;
    }

    /// <summary>
    /// 同一个 id 出现多份时的拒收文案（01-方案 §2）：点名每一个包路径。
    /// </summary>
    /// <param name="owners">所有出现该 id 的包路径（绝对路径）。</param>
    /// <returns>形如 <c>出现多份：chat.zip（开）、chat-backup.zip（开）</c> 的一行。</returns>
    /// <remarks>
    /// 路径按相对 plugins 根目录给，服主拿它去删包；绝对路径太长，控制台一行放不下。
    /// 关闭态的 <c>.zip{DisabledSuffix}</c> 在 <see cref="CollectPackages"/> 里就被跳过、目录形态不能改名，
    /// 所以进到这里的包恒为「开」——「关」只可能出现在开+关并存那条文案里。
    /// </remarks>
    private static string DuplicatePackageText(IReadOnlyList<string> owners)
    {
        List<string> parts = new(owners.Count);
        foreach (string owner in owners)
        {
            parts.Add(RelativeToRoot(owner) + "（开）");
        }

        parts.Sort(StringComparer.Ordinal);
        return "出现多份：" + string.Join("、", parts);
    }

    /// <summary>把包的绝对路径截成相对 plugins 根目录的一段，只给日志和状态文案用。</summary>
    /// <param name="packagePath">包的绝对路径。</param>
    /// <returns>相对路径；不在根目录下时原样返回。</returns>
    private static string RelativeToRoot(string packagePath)
    {
        string root = _root;
        if (root.Length == 0)
        {
            return packagePath;
        }

        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return packagePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? packagePath[prefix.Length..] : packagePath;
    }

    /// <summary>把一次发现失败落成状态并记日志。</summary>
    private static void MarkRejected(string id, string errorCode, string detail)
    {
        AddState(new PluginState(id, PluginStateKind.Rejected) { ErrorCode = errorCode, Detail = detail });
        Logger.Log(LogLevel.Warning, $"[plugin] {id} 未通过检查：{errorCode} {detail}");
        PluginDiagnostics.Record(id, errorCode, detail); // 门禁/依赖拒收不进编译管线，得自己进环形缓冲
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
        List<(string Id, long Bytes, bool Running)> residues;
        lock (_gate)
        {
            residues = ResiduesOutsideStatesLocked();
        }

        if (states.Count == 0 && residues.Count == 0)
        {
            Logger.Log(LogLevel.Info, "[plugin] 没有发现插件");
            return;
        }

        List<string> lines = new(states.Count + residues.Count);
        foreach (PluginState state in states)
        {
            string status = state.Detail == MissingPackageDetail
                ? $"{state.Describe()}：{state.Detail}"
                : state.Kind == PluginStateKind.Running && !PackageOnDisk(state.Id)
                    ? $"{state.Describe()}：{OrphanNotice}"
                    : state.Describe();
            lines.Add($"[plugin] {state.Id} {VersionOf(state.Id)} {status}"
                + (HotReloadOf(state.Id) ? string.Empty : " (不热重载)"));
        }

        // 状态表会随重载被新实例整行替换，旧实例只能从这里补一行，否则服主看不到残留
        foreach ((string id, long bytes, bool running) in residues)
        {
            string detail = running ? $"旧实例，仍在运行，{FormatSize(bytes)}" : $"旧实例，{FormatSize(bytes)}";
            lines.Add($"[plugin] {id} {VersionOf(id)} {ResidueNotice}（{detail}）");
        }

        Logger.Log(LogLevel.Info, string.Join('\n', lines), LogLayout.NewLine);
    }

    /// <summary>包是否还在磁盘上。</summary>
    /// <param name="id">插件 id。</param>
    /// <returns>来源路径还在（含改名为 <c>.dis</c> 的关闭态）返回 true；查不到来源也返回 true。</returns>
    /// <remarks>
    /// 只在 <c>plugins</c> 列表里回答「此刻磁盘上还有没有这个包」：包被外部删掉或改名时，实例还跑着，
    /// 状态却仍写「运行中」，服主会以为它还能重载。这里只读文件系统，不改任何状态、不卸任何实例。
    /// </remarks>
    private static bool PackageOnDisk(string id)
    {
        string? location;
        lock (_gate)
        {
            location = _sources.TryGetValue(id, out PluginSource? source) ? source.Location : null;
        }

        if (string.IsNullOrEmpty(location))
        {
            return true; // 没有来源记录就无从判断，不拿它去吓人
        }

        return Directory.Exists(location) || File.Exists(location) || File.Exists(location + DisabledSuffix);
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

    /// <summary>这个插件允许不许热重载：清单缺省是允许，读不到清单也按允许算。</summary>
    /// <remarks>列表上标一句「(不热重载)」，服主才不用靠 reload 报错才知道。</remarks>
    private static bool HotReloadOf(string id)
    {
        lock (_gate)
        {
            return !_manifests.TryGetValue(id, out PluginManifest? manifest) || manifest.HotReload;
        }
    }

    /// <summary>一笔卸载残留：插件 id、装配上下文弱引用、体积。</summary>
    /// <remarks>必须用弱引用：残留表自己持强引用就会把 ALC 钉死，永远回收不掉，IsAlive 也就永远为真。</remarks>
    private sealed class ResidueEntry
    {
        internal ResidueEntry(string id, PluginLoadContext context, long bytes)
        {
            Id = id;
            Reference = new WeakReference<PluginLoadContext>(context);
            Bytes = bytes;
        }

        internal string Id { get; }

        internal WeakReference<PluginLoadContext> Reference { get; }

        internal long Bytes { get; }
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
