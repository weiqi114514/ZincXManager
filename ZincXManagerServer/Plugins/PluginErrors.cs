namespace ZincXManagerServer.Plugins;

/// <summary>
/// 插件错误码常量：码表以 F 版方案第十四节为准，一段只放一类，同值双义一律不许。
/// </summary>
internal static class PluginErrors
{
    // ── E10x 包 / 清单 ─────────────────────────────────────────────
    /// <summary>E101 包结构 / 编码 / 包装目录 / zip 损坏。</summary>
    internal const string PackageBroken = "E101";

    /// <summary>清单非法：JSON 语法、字段集不符、requires 缺必填、files 为空。</summary>
    internal const string ManifestInvalid = "E102";

    /// <summary>插件 id 非法、与内置重名或同 id 有多份。</summary>
    internal const string IdInvalid = "E103";

    /// <summary>zxm 范围不含当前版本，或 loader 不支持。</summary>
    internal const string VersionMismatch = "E104";

    // ── E11x 依赖 ─────────────────────────────────────────────────
    /// <summary>依赖成环，涉及的插件一个都不加载。</summary>
    internal const string DependencyCycle = "E110";

    /// <summary>requires 点名的前置不在本次发现结果里（方案码表漏列，本码在用）。</summary>
    internal const string DependencyMissing = "E111";

    /// <summary>前置自身版本不满足 requires 里写的范围（方案码表漏列，本码在用）。</summary>
    internal const string DependencyRange = "E112";

    /// <summary>requires 指向自己。</summary>
    internal const string DependencySelf = "E113";

    /// <summary>同一 id 在同一条 requires 里重复声明。</summary>
    internal const string DependencyDuplicate = "E114";

    // ── E12x decl / 契约标记 ──────────────────────────────────────
    /// <summary>导出标记缺失、标记的命名空间不存在、导出命名空间第一段不等于插件 id。</summary>
    /// <remarks>F 版删掉 E120（decl 结构违规）与 E121（decl 超限），形态问题统一落 E160。</remarks>
    internal const string DeclApiMismatch = "E122";

    // ── E13x 编译 ─────────────────────────────────────────────────
    /// <summary>编译失败：C# 诊断原样转述，去绝对路径。</summary>
    internal const string CompileError = "E130";

    // ── E14x 入口 / 契约 ──────────────────────────────────────────
    /// <summary>找不到入口：没有实现 IZxmPlugin 的公开类。</summary>
    internal const string EntryMissing = "E141";

    /// <summary>入口不唯一：多于一个实现 IZxmPlugin 的公开类。</summary>
    internal const string EntryMultiple = "E142";

    /// <summary>入口不可实例化：无公开无参构造，或本身是程序（Main / 顶层语句）。</summary>
    internal const string EntryNotConstructible = "E143";

    /// <summary>通道混用：清单把程序集当源码声明，<c>files[]</c> 包含 <c>.dll</c>。</summary>
    /// <remarks>程序集走 <c>lib/</c> 加载通道，不在源码通道声明。</remarks>
    internal const string ChannelMixed = "E144";

    /// <summary><c>[ZxmService]</c> 与实现不一致（双向）：有标记没实现、有实现没标记，都拒加载。</summary>
    /// <remarks>运行期 NoProxy 走 <c>DependencyFailure</c> 枚举（PluginHost.cs），加载期走本码。</remarks>
    internal const string ProxyMismatch = "E145";

    /// <summary>入口方法里有不会退出的循环：加载即占死主线程，整台服务端失去响应。</summary>
    /// <remarks>静态启发式判定，命中的包不编译也不加载；<c>plugins enable &lt;id&gt; -f</c> 是唯一放行方式。</remarks>
    internal const string DeadLoop = "E146";

    // ── E16x 契约与运行 ───────────────────────────────────────────
    /// <summary>契约形态违规：导出命名空间里放了实现类，或消费者用了未导出的命名空间。</summary>
    /// <remarks>与 E122 的分界：E122 管标记本身（缺标记、命名空间不存在、第一段不等于 id），E160 管标记之后的内容形态。</remarks>
    internal const string ContractShape = "E160";

    /// <summary>消费者用了某个前置导出的命名空间，却没在 requires 里声明该前置。</summary>
    internal const string UsingUndeclared = "E161";

    /// <summary>Invoke 抛异常。</summary>
    internal const string InvokeFailed = "E162";

    /// <summary>Enter 抛异常。</summary>
    /// <remarks>方案码表漏列；挪到 E163 是为了不抢 E161（用了未声明命名空间）。</remarks>
    internal const string EnterFailed = "E163";

    /// <summary>卸载残留：Unload 后 IsAlive 仍为真。</summary>
    internal const string UnloadResidue = "E164";

    // ── 跨层共用文案（门 2 与依赖图共用同一句，防止两处漂移）───────────
    /// <summary>自依赖文案模板，占位 0 = 插件 id。</summary>
    internal const string SelfDependencyText = "requires 里不能依赖自己：{0}";

    /// <summary>requires 内重复声明文案模板，占位 0 = 前置 id。</summary>
    internal const string DuplicateRequiresText = "requires 里重复声明同一个前置：{0}";

    /// <summary>码 → 中文名；<c>plugins errors</c> 的第一行靠它，服主不看码表也能读。</summary>
    /// <param name="code">错误码，如 <c>E130</c>。</param>
    /// <returns>中文名；不认识时回「未知错误」。</returns>
    internal static string Describe(string? code)
    {
        return code switch
        {
            PackageBroken => "包结构或编码有问题",
            ManifestInvalid => "清单非法",
            IdInvalid => "插件 id 非法、与内置重名或同 id 有多份",
            VersionMismatch => "版本或加载器不匹配",
            DependencyCycle => "依赖成环",
            DependencyMissing => "缺前置插件",
            DependencyRange => "前置版本不符",
            DependencySelf => "依赖了自己",
            DependencyDuplicate => "重复声明前置",
            DeclApiMismatch => "导出标记不对",
            CompileError => "编译失败",
            EntryMissing => "找不到入口类",
            EntryMultiple => "入口类不唯一",
            EntryNotConstructible => "入口类不能实例化",
            ChannelMixed => "清单把程序集当成源码声明（与 lib/ 通道混用）",
            ProxyMismatch => "服务标记与实现不一致",
            DeadLoop => "源码里有不会退出的循环",
            ContractShape => "契约形态违规",
            UsingUndeclared => "用了未声明的命名空间",
            InvokeFailed => "调用抛异常",
            EnterFailed => "进入抛异常",
            UnloadResidue => "卸载残留",
            _ => "未知错误"
        };
    }
}
