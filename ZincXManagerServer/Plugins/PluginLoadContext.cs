using System; // 提供 ArgumentNullException、IDisposable、WeakReference、GC、StringComparison
using System.Collections.Generic; // 提供 IReadOnlyDictionary、EqualityComparer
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
    internal const string ContractAssemblyName = "ZincXManagerShared";

    private readonly string _pluginId; // 插件 id，只用于日志

    /// <summary>
    /// 包内 lib/ 下的 dll：键为不带扩展名的程序集名（OrdinalIgnoreCase），值为程序集字节。
    /// 空表表示该包没有 lib 库，Load 一律交回默认上下文。
    /// <para>用字节而不是路径：zip 形态没有解包目录，两种形态走同一条加载路径。</para>
    /// </summary>
    private readonly IReadOnlyDictionary<string, byte[]> _libAssemblies;

    // 只弱引用 ALC：卸载后 IsAlive 才反映真实回收情况，而不是被自己的字段钉住
    private readonly WeakReference _contextRef;
    private PluginLoadContextCore? _core; // 强引用 ALC；卸载时置 null
    private Assembly? _assembly; // 插件主程序集；卸载时置 null
    private bool _unloaded; // 卸载只做一次

    /// <summary>为一个插件建立装配上下文。</summary>
    /// <param name="pluginId">插件 id，只用于日志与上下文命名。</param>
    /// <param name="libAssemblies">lib 程序集名→字节映射；键 = 不带扩展名的程序集名，可为 null 或空表。</param>
    internal PluginLoadContext(string pluginId, IReadOnlyDictionary<string, byte[]>? libAssemblies = null)
    {
        _pluginId = pluginId ?? throw new ArgumentNullException(nameof(pluginId));
        _libAssemblies = libAssemblies ?? new Dictionary<string, byte[]>();
        var core = new PluginLoadContextCore(_pluginId, _libAssemblies);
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

    /// <summary>判断宿主与契约程序集名，统一编译引用和运行期路由的排除名单。</summary>
    // 友元程序集也不得从插件包加载，否则会获得 Shared 的内部访问权限。
    internal static bool IsHostAssembly(string? name) =>
        string.Equals(name, "ZincXManagerServer", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManagerOServer", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManagerClient", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManagerChat", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManagerTests", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManagerLockProbe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManagerLicTool", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "ZincXManager.PluginApi", StringComparison.OrdinalIgnoreCase); // 旧契约名：只用于挡旧插件包 lib/ 里的副本，新插件不要再用

    /// <summary>
    /// 由包内 lib/ 登记的 dll 构造「程序集名 → 字节」映射，供运行期 Load 按需命中。
    /// <para>键 = 不带扩展名的程序集名（大小写不敏感，与 Load 的 TryGetValue 一致）；值 = dll 字节。</para>
    /// <para>zip 与目录两种形态同一条路径：字节在打开包时已读进内存，不需要解包目录。</para>
    /// <para>lib dll 只在运行期被 <see cref="PluginLoadContextCore.Load"/> 命中。</para>
    /// </summary>
    /// <param name="source">已打开的包来源；null 表示该 id 没有登记包，按无 lib 处理。</param>
    /// <returns>程序集名 → 字节；永不为 null。</returns>
    internal static IReadOnlyDictionary<string, byte[]> BuildLibMap(PluginSource? source)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase); // 程序集名大小写不敏感
        if (source is null || source.Libraries.Count == 0) return map;

        foreach (string relative in source.Libraries)
        {
            string name = Path.GetFileNameWithoutExtension(relative);
            if (name.Length == 0 || IsHostAssembly(name)) continue;
            byte[]? bytes = source.ReadLibrary(relative);
            if (bytes is null) continue; // 登记了但取不到字节：跳过，让运行期回落到默认上下文
            // 同名多份（lib/A.dll 与 lib/sub/A.dll）只认先登记的那份，后一份不覆盖
            if (!map.ContainsKey(name)) map[name] = bytes;
        }

        return map;
    }

    /// <summary>
    /// 真正的可回收上下文：三段路由 —— 契约程序集交回默认上下文，lib/ 命中自己包里的份，
    /// 其余一律交回默认上下文。
    /// </summary>
    private sealed class PluginLoadContextCore : AssemblyLoadContext
    {
        private readonly IReadOnlyDictionary<string, byte[]> _libAssemblies; // 程序集名→字节，空表=没有 lib

        /// <summary>建立一个可回收的插件上下文。</summary>
        /// <param name="pluginId">插件 id，用于上下文名。</param>
        /// <param name="libAssemblies">lib 程序集映射；键 = 不带扩展名的程序集名，值 = dll 字节。</param>
        internal PluginLoadContextCore(string pluginId, IReadOnlyDictionary<string, byte[]> libAssemblies)
            : base($"plugin:{pluginId}", isCollectible: true)
        {
            _libAssemblies = libAssemblies ?? throw new ArgumentNullException(nameof(libAssemblies));
        }

        /// <summary>
        /// 依赖解析，三段路由（F 版 §八，顺序固定）：
        /// <para>① 契约程序集名 → null，交回默认上下文，全进程只一份契约类型实例；</para>
        /// <para>② 包内 lib/ 下的同名 dll → 从字节 LoadFromStream，各 ALC 各自版本互不串；</para>
        /// <para>③ 其余 → null，交回默认上下文（TPA 解析）。</para>
        /// <para>用字节而不是路径：zip 与目录两种形态一条路，也就不存在「zip 没有解包目录就载不动」。</para>
        /// </summary>
        /// <param name="assemblyName">请求的程序集名。</param>
        /// <returns>契约与未命中时 null（委托默认上下文）；lib 命中时插件自己的程序集。</returns>
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // 宿主与契约必须共用默认上下文，避免包内副本产生不同的类型身份。
            if (IsHostAssembly(assemblyName.Name))
            {
                return null;
            }

            // ② lib/ 命中：从包里那份 dll 的字节载入
            if (assemblyName.Name is not null
                && _libAssemblies.TryGetValue(assemblyName.Name, out byte[]? image))
            {
                using var stream = new MemoryStream(image, writable: false);
                return LoadFromStream(stream);
            }

            // ③ 其余依赖：交回默认上下文
            return null;
        }
    }
}
