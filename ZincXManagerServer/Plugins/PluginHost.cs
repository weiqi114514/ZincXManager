using System; // 提供 ArgumentNullException、IDisposable、InvalidOperationException
using System.Collections.Generic; // 提供 IReadOnlyDictionary、IReadOnlyList
using System.Runtime.CompilerServices; // 提供 MethodImpl、MethodImplOptions
using System.Threading; // 提供 Monitor
using ZincXManager.PluginApi; // 提供 IZxmPlugin、IPluginContext、IPluginService、PluginIdentity、PluginDependencyException、DependencyFailure
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 宿主向插件暴露的前置服务查询口：Require 只问它，不直接碰注册表，避免循环依赖。
/// </summary>
internal interface IPluginDependencySource
{
    /// <summary>取一个前置正在运行的服务；不可用返回 null。</summary>
    /// <param name="pluginId">前置插件 id。</param>
    IPluginService? FindService(string pluginId);

    /// <summary>取一个前置的当前状态；未发现该 id 返回 null。</summary>
    /// <param name="pluginId">前置插件 id。</param>
    PluginState? FindState(string pluginId);
}

/// <summary>
/// 一个已载入插件的运行宿主：Enter/Exit 生命周期、Track 撤销清单、日志输出与依赖获取。
/// <para>本类不判断包是否该加载，那是门禁与注册表的职责。</para>
/// </summary>
internal sealed class PluginHost : IDisposable
{
    /// <summary>日志单行上限，含 [plugin:&lt;id&gt;] 前缀；超出部分截掉并追加「…」。</summary>
    internal const int LogMaxChars = 500;

    private readonly PluginManifest _manifest; // 清单，提供 id、显示名、对外 api 与 requires
    private IPluginDependencySource? _dependencies; // 前置查询口，退出时置空：它可能持有别的插件实例
    private IReadOnlyDictionary<string, Func<IPluginService, object>>? _proxyFactories; // 生成器产出的代理工厂，键为 pluginId|接口全名，兼容只写 pluginId；委托指向插件程序集，退出时必须置空
    private readonly PluginIdentity _identity; // 交给插件的身份
    private readonly object _gate = new(); // 保护 _resources 与 _exiting
    private readonly List<IDisposable> _resources = new(); // 按登记顺序保存，撤销时逆序
    private PluginLoadContext? _loadContext; // 装配上下文，退出时由本类卸下并置空
    private IZxmPlugin? _instance; // 插件入口实例，退出时置空，否则装配上下文回收不掉
    private bool _exiting; // Exit 已开始：之后 Track 一律拒绝
    private bool _forced; // 强制关闭已开始：与 Exit 的排他协议分开，因为 Exit 可能永远出不了结论
    private bool? _unloadedCleanly; // 卸载结果，用于幂等返回
    private IPluginService? _service; // Enter 返回的服务
    private readonly PluginConfigStore _config; // 配置面：只持有字符串与文件路径，退出后访问不会碰到插件类型
    private readonly PluginDataStore _data; // 数据面：同上，只持有路径与建目录状态

    /// <summary>建立一个插件宿主。</summary>
    /// <param name="manifest">已通过门禁的清单。</param>
    /// <param name="loadContext">已载入插件程序集的装配上下文。</param>
    /// <param name="instance">插件入口实例。</param>
    /// <param name="dependencies">前置查询口。</param>
    /// <param name="proxyFactories">代理工厂表，可为 null（没有源生成器产物时）。</param>
    /// <param name="imageBytes">程序集字节加包内 lib 字节，供 plugins mem 记账；宿主自己不知道就别传。</param>
    internal PluginHost(
        PluginManifest manifest,
        PluginLoadContext loadContext,
        IZxmPlugin instance,
        IPluginDependencySource dependencies,
        IReadOnlyDictionary<string, Func<IPluginService, object>>? proxyFactories = null,
        long imageBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(loadContext);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(dependencies);

        _manifest = manifest;
        _loadContext = loadContext;
        _instance = instance;
        _dependencies = dependencies;
        ImageBytes = imageBytes;
        _proxyFactories = proxyFactories ?? new Dictionary<string, Func<IPluginService, object>>(StringComparer.Ordinal);
        // F 版没有 api 世代号：身份只有 id 与显示名两面，契约面由 [assembly: Export] 的命名空间描述
        _identity = new PluginIdentity(manifest.Id, manifest.Name);
        // 两个 store 都在构造期就备好：Exit 之后命令层仍可能读该插件的配置，收住比空引用便宜
        _config = PluginConfigStore.For(manifest.Id);
        _data = PluginDataStore.For(manifest.Id);
        State = new PluginState(manifest.Id, PluginStateKind.Compiling);
    }

    /// <summary>插件 id。</summary>
    internal string Id => _manifest.Id;

    /// <summary>本插件的状态；宿主在 Enter/Exit 时自行推进。</summary>
    internal PluginState State { get; }

    /// <summary>Enter 返回的服务；未进入或已退出时为 null。</summary>
    internal IPluginService? Service => _service;

    /// <summary>本宿主的装配上下文；只给注册表在卸载失败后记残留账目用，Exit 之后为 null。</summary>
    internal PluginLoadContext? LoadContext
    {
        get
        {
            lock (_gate)
            {
                return _loadContext;
            }
        }
    }

    /// <summary>本宿主的体积口径（程序集字节 + 包内 lib 字节），plugins mem 报残留时要照样算。</summary>
    internal long ImageBytes { get; }

    /// <summary>退出是否已开始。</summary>
    internal bool IsExiting
    {
        get
        {
            lock (_gate)
            {
                return _exiting;
            }
        }
    }

    /// <summary>
    /// 调用插件 Enter；异常一律收住并转成错误码，不让宿主崩。
    /// </summary>
    /// <param name="errorCode">失败时的错误码。</param>
    /// <param name="detail">失败时的中文说明。</param>
    /// <returns>进入成功返回 true。</returns>
    internal bool TryEnter(out string errorCode, out string detail)
    {
        errorCode = PluginErrors.EnterFailed;
        detail = string.Empty;

        IZxmPlugin? instance;
        lock (_gate)
        {
            if (_exiting || _forced || _instance is null)
            {
                detail = "已退出，不能再进入";
                return false;
            }

            instance = _instance;
        }

        var context = new HostContext(this);
        try
        {
            _service = instance.Enter(context);
        }
        catch (PluginDependencyException ex)
        {
            // 依赖不可用属于启动前置条件不满足，与真正的 Enter 崩溃分开记
            errorCode = PluginErrors.DependencyMissing;
            detail = $"依赖 {ex.PluginId} 不可用（{ex.Reason}）：{ex.Message}";
            State.Kind = PluginStateKind.CompileFailed;
            State.ErrorCode = errorCode;
            State.Detail = detail;
            Logger.Log(LogLevel.Error, $"[plugin:{Id}] Enter 失败：{detail}");
            return false;
        }
        catch (Exception ex)
        {
            detail = $"{ex.GetType().Name}: {ex.Message}";
            State.Kind = PluginStateKind.CompileFailed;
            State.ErrorCode = errorCode;
            State.Detail = detail;
            Logger.Log(LogLevel.Error, $"[plugin:{Id}] Enter 抛异常：{detail}");
            return false;
        }

        State.Kind = PluginStateKind.Running;
        State.ErrorCode = null;
        State.Detail = null;
        Logger.Log(LogLevel.Info, $"[plugin:{Id}] 已进入");
        return true;
    }

    /// <summary>
    /// 按契约顺序退出：插件 Exit → IDisposable.Dispose → Track 逆序撤销 → 卸载装配上下文。
    /// <para>任何一步抛异常都不中断后续撤销，最多记一条 Error。</para>
    /// </summary>
    /// <returns>装配上下文是否真被回收；false 即卸载残留。</returns>
    internal bool Exit()
    {
        lock (_gate)
        {
            if (_unloadedCleanly.HasValue)
            {
                return _unloadedCleanly.Value;
            }

            if (_exiting)
            {
                // 已有线程在拆解：等它出结论，两个调用方必须拿到同一个值
                while (_unloadedCleanly is null)
                {
                    Monitor.Wait(_gate);
                }

                return _unloadedCleanly.Value;
            }

            _exiting = true;
        }

        // 顺序按方案 §8 第 8 步：插件 Exit → 插件自身 Dispose → 逆序清 Track，最后才卸上下文。
        // 每一步都在独立栈帧里跑，Exit 帧不许持有插件类型实例，否则回收判定会误判残留。
        ExitPlugin();
        DisposeTrackedResources();

        bool freed;
        try
        {
            freed = ShutdownCore();
        }
        catch (Exception ex)
        {
            // 卸载阶段异常同样不能把进程留在半退出状态
            Logger.Log(LogLevel.Error, $"[plugin:{Id}] 卸载装配上下文失败：{ex.GetType().Name}: {ex.Message}");
            freed = false;
        }

        lock (_gate)
        {
            if (_unloadedCleanly is null)
            {
                // 结论只写一次：强制关闭已先写过结论的，这里不许覆盖
                _unloadedCleanly = freed;

                if (freed)
                {
                    State.Kind = PluginStateKind.Stopped;
                    State.ErrorCode = null;
                    State.Detail = null;
                }
                else
                {
                    // 如实显示：卸载残留只有重启才能彻底解决
                    State.Kind = PluginStateKind.Residue;
                    State.ErrorCode = PluginErrors.UnloadResidue;
                    State.Detail = "内存未释放，重启后彻底卸载";
                }
            }
            else
            {
                // 已有结论，以先到的为准：两个调用方的返回值必须一致
                freed = _unloadedCleanly.Value;
            }

            Monitor.PulseAll(_gate);
        }

        Logger.Log(freed ? LogLevel.Info : LogLevel.Warning,
            $"[plugin:{Id}] {(freed ? "已退出并卸载" : "退出但装配上下文未回收")}");
        return freed;
    }

    /// <summary>
    /// 强制关闭：不调用插件的 Exit 与 IDisposable.Dispose，也不逆序撤销 Track，只丢引用再卸装配上下文。
    /// </summary>
    /// <remarks>
    /// 存在的唯一理由是应对 Exit() 挂死（死循环）或 Exit()/Dispose() 抛异常把卸载挡住；一旦调用作者代码，
    /// 这两种场景要么把命令自己挂死，要么作者副作用已经发生，等于没有这个入口。
    /// 代价是插件自己登记的资源不会被清理，残留必然更多；此时状态如实标成残留，不假装回收干净。
    /// </remarks>
    /// <returns>装配上下文是否真被回收。</returns>
    internal bool ForceExit()
    {
        // 与 Exit 的排他协议刻意分开：Exit 可能永远出不了结论（作者死循环），等它就等于一起挂死。
        // 已有结论则直接返回，不动任何状态；否则只置 _forced 就走，不设 _exiting。
        lock (_gate)
        {
            if (_unloadedCleanly.HasValue)
            {
                return _unloadedCleanly.Value;
            }

            _forced = true;
        }

        // 与 Exit 的唯一差别就在这里：跳过 ExitPlugin 与 DisposeTrackedResources，只做减法
        DropReferences();

        bool freed;
        try
        {
            freed = ShutdownCore();
        }
        catch (Exception ex)
        {
            // 卸载阶段异常同样不能把进程留在半退出状态
            Logger.Log(LogLevel.Error, $"[plugin:{Id}] 强制关闭时卸载装配上下文失败：{ex.GetType().Name}: {ex.Message}");
            freed = false;
        }

        bool conclusion;
        lock (_gate)
        {
            // 先到者定音：Exit 或另一条 ForceExit 已经写了结论，这里不覆盖
            if (_unloadedCleanly is null)
            {
                _unloadedCleanly = freed;

                if (freed)
                {
                    State.Kind = PluginStateKind.StoppedForced;
                    State.ErrorCode = null;
                    State.Detail = null;
                }
                else
                {
                    // 如实显示：没调作者代码，残留只会比正常退出更多，不假装回收干净
                    State.Kind = PluginStateKind.Residue;
                    State.ErrorCode = PluginErrors.UnloadResidue;
                    State.Detail = "强制关闭后内存仍未释放，重启后彻底卸载";
                }

                Monitor.PulseAll(_gate);
            }

            // 返回已定案的那一份：本线程自己算的 freed 可能已被先到者推翻
            conclusion = _unloadedCleanly.Value;
        }

        if (conclusion)
        {
            Logger.Log(LogLevel.Info, $"[plugin:{Id}] 已强制关闭并卸载");
        }
        else
        {
            // 残留那一句 Warn 由 PluginLoadContext.Unload() 内部已打，这里不再重复第二遍
            Logger.Log(LogLevel.Warning, $"[plugin:{Id}] 强制关闭后装配上下文未回收");
        }

        return conclusion;
    }

    /// <summary>
    /// 独立栈帧里丢掉宿主手里的实例与 Track 清单引用，不调用任何作者代码。
    /// </summary>
    /// <remarks>
    /// 这里刻意不调 Exit 与 Dispose：本入口正是给「它们挂死或抛异常」准备的，再调一次等于没有入口。
    /// 但引用必须丢干净，实例与 Track 条目都是插件类型，留着会把装配上下文钉住，回收判定必然失败。
    /// 代价是插件登记的资源不会被撤销，残留由调用方按 State 如实呈现。
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DropReferences()
    {
        lock (_gate)
        {
            _instance = null;
            _resources.Clear();
        }
    }

    /// <summary>
    /// 独立栈帧里调用插件 Exit 与自身的 Dispose，然后断开实例引用。
    /// </summary>
    /// <remarks>
    /// 两件事放在同一个不含 await 的小帧里做：实例只在这一帧存活，退出后立刻释放引用。
    /// 插件没实现 IDisposable 时跳过，不报错。
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ExitPlugin()
    {
        IZxmPlugin? instance;
        lock (_gate)
        {
            instance = _instance;
            _instance = null;
        }

        if (instance is null)
        {
            return;
        }

        try
        {
            instance.Exit();
        }
        catch (Exception ex)
        {
            // 契约要求实现里不许抛；真抛了也继续走 Dispose 与卸载
            Logger.Log(LogLevel.Error, $"[plugin:{Id}] Exit 抛异常：{ex.GetType().Name}: {ex.Message}");
        }

        if (instance is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                // 单个 Dispose 抛异常不影响 Track 清理与卸载
                Logger.Log(LogLevel.Error, $"[plugin:{Id}] Dispose 抛异常：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 独立栈帧里逆序撤销插件登记的副作用：Track 里可能有插件类型实例，Exit 帧不许持有。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DisposeTrackedResources()
    {
        IDisposable[] snapshot;
        lock (_gate)
        {
            snapshot = _resources.ToArray();
            _resources.Clear();
        }

        // 逆序撤销：后登记的先撤销，与插件内资源依赖方向相反
        for (int i = snapshot.Length - 1; i >= 0; i--)
        {
            try
            {
                snapshot[i].Dispose();
            }
            catch (Exception ex)
            {
                // 一条撤销失败不挡其余条目
                Logger.Log(LogLevel.Error, $"[plugin:{Id}] 撤销资源抛异常：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// 独立栈帧里断开宿主持有的全部插件引用再卸载：宿主对象被外部持有时残留判定仍要准。
    /// </summary>
    /// <returns>装配上下文是否真被回收。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ShutdownCore()
    {
        _service = null;
        // 依赖口与代理工厂委托都指向插件程序集：不置空会把上下文钉住
        _dependencies = null;
        _proxyFactories = null;
        PluginLoadContext? loadContext = _loadContext;
        _loadContext = null;
        if (loadContext is null) return true;
        return loadContext.Unload();
    }

    /// <inheritdoc />
    public void Dispose() => Exit();

    /// <summary>登记一个可撤销副作用。</summary>
    /// <param name="resource">要登记的资源。</param>
    /// <exception cref="ArgumentNullException">resource 为 null。</exception>
    /// <exception cref="InvalidOperationException">退出已开始。</exception>
    internal void Track(IDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_gate)
        {
            if (_exiting || _forced)
            {
                throw new InvalidOperationException($"插件 {Id} 已开始退出，不能再登记副作用");
            }

            _resources.Add(resource);
        }
    }

    /// <summary>写一行日志；null 记 (null)，含前缀超长截断加「…」。</summary>
    /// <param name="message">一行文本。</param>
    internal void WriteLog(string? message)
    {
        // 规范要求「含前缀」共 500 字符，所以先拼整行再判长度，超出的前缀与正文一起被截
        string line = $"[plugin:{Id}] {message ?? "(null)"}";
        if (line.Length > LogMaxChars)
        {
            line = string.Concat(line.AsSpan(0, LogMaxChars), "…");
        }

        // 截断与拼接都是纯局部操作，Logger 自身保证多线程安全
        Logger.Log(LogLevel.Info, line);
    }

    /// <summary>按 id 取前置服务；失败一律抛 PluginDependencyException。</summary>
    /// <param name="pluginId">前置插件 id。</param>
    internal IPluginService Require(string pluginId)
    {
        ArgumentNullException.ThrowIfNull(pluginId);
        IPluginDependencySource dependencies = _dependencies ?? throw new PluginDependencyException(pluginId, DependencyFailure.Unavailable,
            $"插件 {Id} 已退出，不能再取前置 {pluginId}");
        if (!IsDeclared(pluginId))
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.NotDeclared,
                $"插件 {Id} 没有在 requires 里声明 {pluginId}");
        }

        PluginState? upstream = dependencies.FindState(pluginId);
        if (upstream is null)
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.NotFound,
                $"前置插件 {pluginId} 不存在");
        }

        if (upstream.Kind is PluginStateKind.Stopped or PluginStateKind.StoppedForced)
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.Disabled,
                $"前置插件 {pluginId} 已被物理关闭");
        }

        if (upstream.Kind is PluginStateKind.Rejected or PluginStateKind.CompileFailed)
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.LoadFailed,
                $"前置插件 {pluginId} 加载失败：{upstream.Describe()}");
        }

        IPluginService? service = dependencies.FindService(pluginId);
        if (service is null)
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.Unavailable,
                $"前置插件 {pluginId} 尚未提供可用服务：{upstream.Describe()}");
        }

        return new ObservedService(pluginId, service);
    }

    /// <summary>为裸调用与生成代理记录前置服务异常，不改变调用结果。</summary>
    private sealed class ObservedService(string pluginId, IPluginService service) : IPluginService
    {
        /// <inheritdoc />
        public string PluginId => service.PluginId;

        /// <inheritdoc />
        public string Invoke(string method, string argsJson)
        {
            try
            {
                return service.Invoke(method, argsJson);
            }
            catch (Exception ex)
            {
                string detail = $"Invoke {method} 失败：{ex.GetType().FullName}: {ex.Message}";
                PluginDiagnostics.Record(pluginId, PluginErrors.InvokeFailed, detail);
                Logger.Log(LogLevel.Error, $"[plugin:{pluginId}] {PluginErrors.InvokeFailed} {detail}");
                throw;
            }
        }
    }

    /// <summary>取前置的强类型代理；调用方类上没有 [ZxmProxy] 时抛 NoProxy。</summary>
    /// <typeparam name="T">声明契约接口；源生成器产出的代理实现它。</typeparam>
    /// <param name="pluginId">前置插件 id。</param>
    internal T ServiceOf<T>(string pluginId) where T : class
    {
        ArgumentNullException.ThrowIfNull(pluginId);

        // 先判代理声明：没写 [ZxmProxy] 的类连查依赖的资格都没有，报错也更贴近原因
        // 生成器按 pluginId|接口全名 登记；旧形态只写 pluginId，留作兼容
        Func<IPluginService, object>? factory;
        string interfaceKey = pluginId + "|" + typeof(T).FullName;
        IReadOnlyDictionary<string, Func<IPluginService, object>>? factories = _proxyFactories;
        if (factories is null ||
            (!factories.TryGetValue(interfaceKey, out factory) &&
             !factories.TryGetValue(pluginId, out factory)))
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.NoProxy,
                $"插件 {Id} 没有 [ZxmProxy(\"{pluginId}\")] 声明，拿不到 {typeof(T).Name} 的强类型代理");
        }

        IPluginService service = Require(pluginId);
        if (factory(service) is not T proxy)
        {
            throw new PluginDependencyException(pluginId, DependencyFailure.ApiMismatch,
                $"前置插件 {pluginId} 的代理类型与 {typeof(T).Name} 不符");
        }

        return proxy;
    }

    private bool IsDeclared(string pluginId)
    {
        IReadOnlyList<PluginRequirement> requires = _manifest.Requires;
        for (int i = 0; i < requires.Count; i++)
        {
            if (string.Equals(requires[i].Id, pluginId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>交给插件的上下文实现；一切能力都转回宿主，不另存状态。</summary>
    private sealed class HostContext : IPluginContext
    {
        private readonly PluginHost _host; // 唯一拥有者

        internal HostContext(PluginHost host) => _host = host;

        /// <inheritdoc />
        public PluginIdentity Self => _host._identity;

        /// <inheritdoc />
        public IPluginService Require(string pluginId) => _host.Require(pluginId);

        /// <inheritdoc />
        public T Service<T>(string pluginId) where T : class => _host.ServiceOf<T>(pluginId);

        /// <inheritdoc />
        public void Track(IDisposable resource) => _host.Track(resource);

        /// <inheritdoc />
        public IPluginConfig Config => _host._config;

        /// <inheritdoc />
        public IPluginData Data => _host._data;

        /// <inheritdoc />
        public void Log(string message) => _host.WriteLog(message);
    }
}
