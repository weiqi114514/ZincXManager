namespace ZincXManagerServer.Plugins;

/// <summary>插件在生命周期里的位置；与五档对外文案一一对应。</summary>
internal enum PluginStateKind
{
    /// <summary>已发现，尚未走完门禁。</summary>
    Discovered,

    /// <summary>被拒：包坏、清单非法或版本不符，终态直到文件变化。</summary>
    Rejected,

    /// <summary>等待依赖：上游不可用，本包不编译、不加载。</summary>
    WaitingDeps,

    /// <summary>待编译：门禁与依赖都过，等编译。</summary>
    Compiling,

    /// <summary>运行中。</summary>
    Running,

    /// <summary>已关闭：物理关闭后缀，不加载。</summary>
    Stopped,

    /// <summary>编译失败：保留旧实例继续跑。</summary>
    CompileFailed,

    /// <summary>卸载残留：ALC 未真正回收，需要重启。</summary>
    Residue,

    /// <summary>已关闭（物理，强制）：跳过作者 Exit/Dispose/Track，只卸装配上下文。</summary>
    /// <remarks>排在末尾：已有的状态数值一个都不动，落盘与旧日志里的数字不会错位。</remarks>
    StoppedForced
}

/// <summary>等待依赖的成因；决定 <see cref="PluginState.Describe"/> 用哪一条冻结文案。</summary>
internal enum WaitingReason
{
    /// <summary>未指明成因：按「上游已关闭」输出，兼容只填 UpstreamId 的老产出点。</summary>
    Unspecified,

    /// <summary>前置根本没装。</summary>
    MissingUpstream,

    /// <summary>前置被物理关闭。</summary>
    UpstreamClosed,

    /// <summary>前置版本落在 requires 范围之外。</summary>
    VersionMismatch,

    /// <summary>前置自己编译失败。</summary>
    UpstreamCompileFailed,

    /// <summary>前置因缺依赖被临时禁用，本包跟着等。</summary>
    UpstreamTemporarilyDisabled
}

/// <summary>单个插件的状态与对外文案。</summary>
internal sealed class PluginState
{
    /// <summary>插件 id。</summary>
    internal string Id { get; }

    /// <summary>当前状态。</summary>
    internal PluginStateKind Kind { get; set; }

    /// <summary>错误码，未失败时为 null。</summary>
    internal string? ErrorCode { get; set; }

    /// <summary>给人看的补充说明，可为 null。</summary>
    internal string? Detail { get; set; }

    /// <summary>等待依赖时指向的上游 id。</summary>
    internal string? UpstreamId { get; set; }

    /// <summary>等待依赖的成因；决定文案走哪一条。</summary>
    internal WaitingReason Reason { get; set; }

    /// <summary>版本不符时前置的实际版本号。</summary>
    internal string? UpstreamVersion { get; set; }

    /// <summary>版本不符时 requires 里写的版本范围。</summary>
    internal string? RequiredVersion { get; set; }

    /// <summary>构造状态。</summary>
    internal PluginState(string id, PluginStateKind kind)
    {
        Id = id;
        Kind = kind;
    }

    /// <summary>生成五档对外文案；文案逐字冻结，改动会破坏运维文档与断言。</summary>
    internal string Describe()
    {
        return Kind switch
        {
            PluginStateKind.Running => "运行中",
            PluginStateKind.CompileFailed => $"编译失败：{ErrorCode ?? PluginErrors.CompileError}",
            PluginStateKind.Compiling => "待编译",
            PluginStateKind.Stopped => "已关闭（物理）",
            PluginStateKind.StoppedForced => "已关闭（物理，强制）",
            PluginStateKind.Rejected => $"未通过检查：{ErrorCode ?? PluginErrors.ManifestInvalid}",
            PluginStateKind.WaitingDeps => DescribeWaitingDeps(),
            PluginStateKind.Residue => "卸载残留（内存未释放，重启后彻底卸载）",
            _ => "待编译"
        };
    }

    /// <summary>
    /// 等待依赖的五条文案：逐字照 01-方案 §13，运维文档与用例按这些字面值断言。
    /// </summary>
    /// <returns>一行中文。</returns>
    private string DescribeWaitingDeps()
    {
        return Reason switch
        {
            WaitingReason.MissingUpstream => $"临时禁用：缺前置 {UpstreamId}",
            WaitingReason.UpstreamClosed => $"临时禁用：上游已关闭 {UpstreamId}",
            WaitingReason.VersionMismatch => $"临时禁用：前置 {UpstreamId} 版本 {UpstreamVersion}，要求 {RequiredVersion}",
            WaitingReason.UpstreamCompileFailed => $"临时禁用：上游编译失败 {UpstreamId}（E130）",
            WaitingReason.UpstreamTemporarilyDisabled => $"临时禁用：上游临时禁用 {UpstreamId}",

            // 只管了 UpstreamId 的产出点（含 DeclContract.Blocked）走这条：它判的就是前置物理关闭
            _ => $"临时禁用：上游已关闭 {UpstreamId}"
        };
    }
}
