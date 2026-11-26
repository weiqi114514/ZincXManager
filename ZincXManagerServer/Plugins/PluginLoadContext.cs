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
    internal const string ContractAssemblyName = "ZincXManager.PluginApi";

    private readonly string _pluginId; // 插件 id，只用于日志

    /// <summary>
    /// 包内 lib/ 下的 dll：键为不带扩展名的程序集名（OrdinalIgnoreCase），值为绝对路径。
    /// 空表表示该包没有 lib 库（zip 形态或包内无 lib），Load 一律交回默认上下文。
    /// </summary>
    private readonly IReadOnlyDictionary<string, string> _libAssemblies;

    // 只弱引用 ALC：卸载后 IsAlive 才反映真实回收情况，而不是被自己的字段钉住
    private readonly WeakReference _contextRef;
    private PluginLoadContextCore? _core; // 强引用 ALC；卸载时置 null
    private Assembly? _assembly; // 插件主程序集；卸载时置 null
    private bool _unloaded; // 卸载只做一次

    /// <summary>为一个插件建立装配上下文。</summary>
    /// <param name="pluginId">插件 id，只用于日志与上下文命名。</param>
    /// <param name="libAssemblies">lib 程序集名→绝对路径映射；键 = 不带扩展名的程序集名，可为 null 或空表。</param>
    internal PluginLoadContext(string pluginId, IReadOnlyDictionary<string, string>? libAssemblies = null)
    {
        _pluginId = pluginId ?? throw new ArgumentNullException(nameof(pluginId));
        _libAssemblies = libAssemblies ?? new Dictionary<string, string>();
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

    /// <summary>
    /// 由包内 lib/ 登记的相对路径构造「程序集名 → 绝对路径」映射，供运行期 Load 按需命中。
    /// <para>键 = 不带扩展名的程序集名（大小写不敏感，与 Load 的 TryGetValue 一致）；值 = 包根下的绝对路径。</para>
    /// <para>只有目录形态的包才有真实目录可比对；zip 形态拿不到解包目录，回空表并留一条 Warn，不许把 zip 里的 dll 落成半个路径。</para>
    /// <para>lib dll 不参与编译引用集，本映射只在运行期被 <see cref="PluginLoadContextCore.Load"/> 命中。</para>
    /// </summary>
    /// <param name="source">已打开的包来源；null 表示该 id 没有登记包，按无 lib 处理。</param>
    /// <param name="packagePath">包根：目录形态是目录绝对路径，zip 形态是 zip 文件路径。</param>
    /// <returns>程序集名 → 绝对路径；永不为 null。</returns>
    internal static IReadOnlyDictionary<string, string> BuildLibMap(PluginSource? source, string packagePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // 程序集名大小写不敏感
        if (source is null || source.Libraries.Count == 0) return map;

        // zip 形态没有真实目录：登记了 lib/ 也载不动，回空表并让服主看得见原因
        if (source.Kind != PluginSourceKind.Directory)
        {
            Logger.Log(LogLevel.Warning, "lib/*.dll 仅目录形态插件支持运行期加载：" + source.Location);
            return map;
        }

        // 包根：调用方给的包路径优先，空串时退回来源登记的目录绝对路径
        string root = string.IsNullOrEmpty(packagePath) ? source.Location : packagePath;
        if (string.IsNullOrEmpty(root))
        {
            Logger.Log(LogLevel.Warning, "lib/*.dll 仅目录形态插件支持运行期加载：" + source.Location);
            return map;
        }

        foreach (string relative in source.Libraries)
        {
            string name = Path.GetFileNameWithoutExtension(relative);
            if (name.Length == 0) continue;
            // 同名多份（lib/A.dll 与 lib/sub/A.dll）只认先登记的那份，后一份不覆盖
            if (!map.ContainsKey(name)) map[name] = Path.GetFullPath(Path.Combine(root, relative));
        }

        return map;
    }

    /// <summary>
    /// 真正的可回收上下文：三段路由 —— 契约程序集交回默认上下文，lib/ 命中自己包里的份，
    /// 其余一律交回默认上下文。
    /// </summary>
    private sealed class PluginLoadContextCore : AssemblyLoadContext
    {
        private readonly IReadOnlyDictionary<string, string> _libAssemblies; // 程序集名→绝对路径，空表=没有 lib

        /// <summary>建立一个可回收的插件上下文。</summary>
        /// <param name="pluginId">插件 id，用于上下文名。</param>
        /// <param name="libAssemblies">lib 程序集映射；键 = 不带扩展名的程序集名。</param>
        internal PluginLoadContextCore(string pluginId, IReadOnlyDictionary<string, string> libAssemblies)
            : base($"plugin:{pluginId}", isCollectible: true)
        {
            _libAssemblies = libAssemblies ?? throw new ArgumentNullException(nameof(libAssemblies));
        }

        /// <summary>
        /// 依赖解析，三段路由（F 版 §八，顺序固定）：
        /// <para>① 契约程序集名 → null，交回默认上下文，全进程只一份契约类型实例；</para>
        /// <para>② 包内 lib/ 下的同名 dll → LoadFromAssemblyPath 载自己的份，各 ALC 各自版本互不串；</para>
        /// <para>③ 其余 → null，交回默认上下文（TPA 解析）。</para>
        /// <para>lib dll 不参与编译引用集（PluginCompiler 的引用里没有它们），只在运行期被这里命中。</para>
        /// </summary>
        /// <param name="assemblyName">请求的程序集名。</param>
        /// <returns>契约与未命中时 null（委托默认上下文）；lib 命中时插件自己的程序集。</returns>
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // ① 契约名：必须回 null，否则各 ALC 各有一份类型实例，契约面直接碎掉
            if (string.Equals(assemblyName.Name, ContractAssemblyName, StringComparison.Ordinal))
            {
                return null;
            }

            // ② lib/ 命中：载入插件包里自己的那份 dll
            if (assemblyName.Name is not null
                && _libAssemblies.TryGetValue(assemblyName.Name, out string? path))
            {
                return LoadFromAssemblyPath(path);
            }

            // ③ 其余依赖：交回默认上下文
            return null;
        }
    }
}
