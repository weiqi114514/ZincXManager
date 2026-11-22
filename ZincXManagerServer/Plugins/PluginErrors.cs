namespace ZincXManagerServer.Plugins;

/// <summary>
/// 插件错误码常量：分类段冻结（E10x–E16x），只许在段内加编号。
/// </summary>
internal static class PluginErrors
{
    // ── E10x 包 / 清单 ─────────────────────────────────────────────
    /// <summary>E101 包损坏（读不出 / 解压失败 / 清单文件缺失）。</summary>
    /// <remarks>E102 清单非法（JSON 语法、字段集与类型）；E105 包不安全（限额、路径越界）。</remarks>
    internal const string PackageBroken = "E101";

    /// <summary>清单非法：字段类型错、未知字段、files 路径缺失。</summary>
    internal const string ManifestInvalid = "E102";

    /// <summary>id 非法或与已发现的插件重复。</summary>
    internal const string IdInvalid = "E103";

    /// <summary>版本范围不包含当前服务端或契约版本。</summary>
    internal const string VersionMismatch = "E104";

    /// <summary>包不安全：条目、体积、路径深度或路径穿越检查不通过。</summary>
    internal const string PackageUnsafe = "E105";

    // ── E11x 依赖 ─────────────────────────────────────────────────
    /// <summary>依赖成环，涉及的插件一个都不加载。</summary>
    internal const string DependencyCycle = "E110";

    /// <summary>requires 指向的包不存在。</summary>
    internal const string DependencyMissing = "E111";

    /// <summary>前置声明的 api 与 requires 的范围不相交。</summary>
    internal const string DependencyRange = "E112";

    /// <summary>requires 指向自己。</summary>
    internal const string DependencySelf = "E113";

    /// <summary>同一 id 在同一条 requires 里重复声明。</summary>
    internal const string DependencyDuplicate = "E114";

    // ── E12x decl ─────────────────────────────────────────────────
    /// <summary>声明契约文件不合法：结构、mutable static 或不许出现的方法体。</summary>
    internal const string DeclInvalid = "E120";

    /// <summary>声明契约超限：文件数、字节数、类型数或成员数。</summary>
    internal const string DeclTooLarge = "E121";

    /// <summary>声明了 decl 却没有 provides.api，或两者不一致。</summary>
    internal const string DeclApiMismatch = "E122";

    // ── E13x 编译 ─────────────────────────────────────────────────
    /// <summary>编译失败：语法错误、语义错误或命中禁用 API。</summary>
    internal const string CompileError = "E130";

    /// <summary>源码超出行数上限。</summary>
    internal const string CompileTooManyLines = "E131";

    /// <summary>编译超时。</summary>
    internal const string CompileTimeout = "E132";

    /// <summary>通道混用：同一插件既走源码又带预编译程序集。</summary>
    internal const string CompileChannelMixed = "E133";

    // ── E14x 入口 / 契约 ──────────────────────────────────────────
    /// <summary>找不到入口：没有实现 IZxmPlugin 的公开类。</summary>
    internal const string EntryMissing = "E141";

    /// <summary>入口不唯一：多于一个实现 IZxmPlugin 的公开类。</summary>
    internal const string EntryMultiple = "E142";

    /// <summary>入口不可实例化：无公开无参构造，或本身是程序（Main / 顶层语句）。</summary>
    internal const string EntryNotConstructible = "E143";

    /// <summary>api 声明漂移：[ZxmService] 的 Api 与清单 provides.api 不一致。</summary>
    internal const string ApiDrift = "E144";

    /// <summary>没有代理：调用方缺少 [ZxmProxy] 声明或前置没有 decl。</summary>
    // 运行期 NoProxy 走 DependencyFailure 枚举（PluginHost.cs），本码用于码表对齐；Invoke 路径由 T9 实现。
    internal const string NoProxy = "E145";

    // ── E15x 禁用 API ─────────────────────────────────────────────
    /// <summary>反射。</summary>
    internal const string BannedReflection = "E150";

    /// <summary>P/Invoke 与 unsafe 外部调用。</summary>
    internal const string BannedPInvoke = "E151";

    /// <summary>进程退出。</summary>
    internal const string BannedProcessExit = "E152";

    /// <summary>线程与定时器。</summary>
    internal const string BannedThreading = "E153";

    /// <summary>Task.Run 与并行库。</summary>
    internal const string BannedTaskRun = "E154";

    /// <summary>自行加载程序集。</summary>
    internal const string BannedAssemblyLoad = "E155";

    /// <summary>GC 与 AppDomain 操作。</summary>
    internal const string BannedGc = "E156";

    // ── E16x 运行 ─────────────────────────────────────────────────
    /// <summary>Enter 抛异常。</summary>
    internal const string EnterFailed = "E161";

    /// <summary>Invoke 抛异常。</summary>
    // 运行期 NoProxy 走 DependencyFailure 枚举（PluginHost.cs），本码用于码表对齐；Invoke 路径由 T9 实现。
    internal const string InvokeFailed = "E162";

    /// <summary>卸载残留：Unload 后 IsAlive 仍为真。</summary>
    internal const string UnloadResidue = "E163";

    // ── 跨层共用文案（门 2 与依赖图共用同一句，防止两处漂移）───────────
    /// <summary>自依赖文案模板，占位 0 = 插件 id。</summary>
    internal const string SelfDependencyText = "requires 里不能依赖自己：{0}";

    /// <summary>requires 内重复声明文案模板，占位 0 = 前置 id。</summary>
    internal const string DuplicateRequiresText = "requires 里重复声明同一个前置：{0}";
}
