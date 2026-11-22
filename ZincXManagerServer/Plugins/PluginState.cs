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
    Residue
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
            PluginStateKind.Rejected => $"未通过检查：{ErrorCode ?? PluginErrors.ManifestInvalid}",
            PluginStateKind.WaitingDeps => $"等待依赖：上游已关闭 {UpstreamId}",
            PluginStateKind.Residue => "卸载残留（内存未释放，重启后彻底卸载）",
            _ => "待编译"
        };
    }
}
