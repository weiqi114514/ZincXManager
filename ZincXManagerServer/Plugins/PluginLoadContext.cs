using System; // 提供 ArgumentNullException、IDisposable、WeakReference、GC
using System.IO; // 提供 MemoryStream
using System.Reflection; // 提供 Assembly、AssemblyName
using System.Runtime.CompilerServices; // 提供 MethodImpl、MethodImplOptions.NoInlining
using System.Runtime.Loader; // 提供 AssemblyLoadContext
using ZincXManagerShared.Logging; // 提供 Logger、LogLevel

namespace ZincXManagerServer.Plugins;

/// <summary>
/// 一个插件的可回收装配上下文：插件程序集只从内存字节载入，契约程序集一律交回默认上下文（P1）。
/// <para>卸载是协作式的：先断强引用，再 Unload + 两轮回收，最后用弱引用判定是否真的回收。</para>
/// </summary>
internal sealed class PluginLoadContext : IDisposable
{
    /// <summary>契约程序集名；对它的加载请求必须回 null，全进程才只有一份类型实例。</summary>
    internal const string ContractAssemblyName = "ZincXManager.PluginApi";

    private readonly string _pluginId; // 插件 id，只用于日志

    // 只弱引用 ALC：卸载后 IsAlive 才反映真实回收情况，而不是被自己的字段钉住
    private readonly WeakReference _contextRef;
    private PluginLoadContextCore? _core; // 强引用 ALC；卸载时置 null
    private Assembly? _assembly; // 插件主程序集；卸载时置 null
    private bool _unloaded; // 卸载只做一次

    /// <summary>为一个插件建立装配上下文。</summary>
    /// <param name="pluginId">插件 id，只用于日志与上下文命名。</param>
    internal PluginLoadContext(string pluginId)
    {
        _pluginId = pluginId ?? throw new ArgumentNullException(nameof(pluginId));
        var core = new PluginLoadContextCore(_pluginId);
        _core = core;
        // trackResurrection：上下文被终结器链短暂复活时仍算存活，避免误判成功
        _contextRef = new WeakReference(core, trackResurrection: true);
    }

    /// <summary>插件 id。</summary>
    internal string PluginId => _pluginId;

    /// <summary>已载入的插件主程序集；未载入或已卸载时为 null。</summary>
    internal Assembly? Assembly => _assembly;

    /// <summary>装配上下文是否仍活着；卸载并真回收后为 false。</summary>
    internal bool IsAlive => _contextRef.IsAlive;

    /// <summary>是否已执行过卸载。</summary>
    internal bool IsUnloaded => _unloaded;

    /// <summary>从内存字节载入插件主程序集。</summary>
    /// <param name="image">编译产物字节，由 PluginCompiler.Emit 给出。</param>
    /// <returns>载入后的程序集。</returns>
    /// <exception cref="InvalidOperationException">上下文已卸载。</exception>
    internal Assembly LoadFromBytes(byte[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (_unloaded)
        {
            throw new InvalidOperationException($"插件 {_pluginId} 的装配上下文已卸载，不能再载入程序集");
        }

        if (image.Length == 0)
        {
            throw new ArgumentException("插件程序集字节为空", nameof(image));
        }

        PluginLoadContextCore core = _core
            ?? throw new InvalidOperationException($"插件 {_pluginId} 的装配上下文不存在");
        using MemoryStream stream = new(image, writable: false);
        _assembly = core.LoadFromStream(stream);
        return _assembly;
    }

    /// <summary>
    /// 卸载：断强引用 → Unload → 两轮回收，返回上下文是否真的被回收。
    /// <para>返回 false 即卸载残留，调用方必须如实显示，不许当成功。</para>
    /// </summary>
    internal bool Unload()
    {
        if (_unloaded)
        {
            return VerifyCollected(_contextRef);
        }

        _unloaded = true;
        ReleaseCore();

        if (!VerifyCollected(_contextRef))
        {
            Logger.Log(LogLevel.Warning, $"[plugin:{_pluginId}] 卸载残留：内存未释放，重启后彻底卸载");
            return false;
        }

        return true;
    }

    /// <summary>
    /// 回收与判定都必须在这个独立帧里做：判定帧一旦持有程序集或上下文引用，就永远判成残留。
    /// </summary>
    /// <param name="contextRef">只弱引用装配上下文。</param>
    /// <returns>是否已真的回收。</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool VerifyCollected(WeakReference contextRef)
    {
        // 终结器队列常常把回收拖到下一轮；阻塞式回收才当轮就能判
        for (int round = 0; round < 10 && contextRef.IsAlive; round++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return !contextRef.IsAlive;
    }

    /// <inheritdoc />
    public void Dispose() => Unload();

    /// <summary>
    /// 丢掉对 ALC 与程序集的全部强引用后再 Unload。
    /// <para>必须 NoInlining：内联进调用方会让局部变量在本方法返回后仍被根引用，避免误判残留。</para>
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReleaseCore()
    {
        PluginLoadContextCore? core = _core;
        _core = null;
        _assembly = null;
        core?.Unload();
    }

    /// <summary>真正的可回收上下文：只负责分离契约程序集，其余一律交回默认上下文。</summary>
    private sealed class PluginLoadContextCore : AssemblyLoadContext
    {
        /// <summary>建立一个可回收的插件上下文。</summary>
        /// <param name="pluginId">插件 id，用于上下文名。</param>
        internal PluginLoadContextCore(string pluginId)
            : base($"plugin:{pluginId}", isCollectible: true)
        {
        }

        /// <summary>
        /// 依赖解析：契约程序集必须返回 null（P1），交回默认上下文，否则各 ALC 各有一份类型实例。
        /// <para>插件编译成单程序集，其余依赖不在白名单内，同样交回默认上下文。</para>
        /// </summary>
        /// <param name="assemblyName">请求的程序集名。</param>
        /// <returns>一律 null，表示委托默认上下文。</returns>
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, ContractAssemblyName, StringComparison.Ordinal))
            {
                return null;
            }

            return null;
        }
    }
}
