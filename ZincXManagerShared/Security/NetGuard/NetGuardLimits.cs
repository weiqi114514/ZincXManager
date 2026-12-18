namespace ZincXManagerShared.Security.NetGuard;

/// <summary>声明负载长度对应的处置。</summary>
public enum OversizeDisposition
{
    /// <summary>允许读取负载。</summary>
    Allow,
    /// <summary>只关闭当前连接。</summary>
    Disconnect,
    /// <summary>封禁来源 IP。</summary>
    AutoBan,
}

/// <summary>统一包负载的读取上限和自动封禁阈值。</summary>
public static class NetGuardLimits
{
    /// <summary>包负载读取上限为 10 MiB。</summary>
    public const uint NormalPayloadLimit = 10u * 1024u * 1024u;

    /// <summary>声明负载不小于 200 MiB 时封禁来源。</summary>
    public const uint AutoBanPayloadLength = 200u * 1024u * 1024u;

    /// <summary>按声明负载长度为包分类。</summary>
    public static OversizeDisposition Classify(uint declaredLength) => declaredLength switch
    {
        <= NormalPayloadLimit => OversizeDisposition.Allow,
        < AutoBanPayloadLength => OversizeDisposition.Disconnect,
        _ => OversizeDisposition.AutoBan,
    };
}
