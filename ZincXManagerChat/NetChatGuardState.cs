using System.Net;  // IPAddress
using ZincXManagerShared.Security.NetGuard;  // AreaList、IpCountryDb、NetAccessDecision、NetConnectionPolicy

namespace ZincXManagerChat;

/// <summary>发布聊天连接策略，并清退黑名单连接。</summary>
internal sealed class NetChatGuardState
{
    private readonly object _updateLock = new();
    private readonly IpCountryDb _countryDatabase;
    private readonly NetChatConnectionRegistry _registry;
    private NetConnectionPolicy _policy;

    /// <summary>使用宿主持有的国家库装配策略状态。</summary>
    internal NetChatGuardState(NetConnectionPolicy policy, IpCountryDb countryDatabase, NetChatConnectionRegistry registry)
    {
        _policy = policy;
        _countryDatabase = countryDatabase;
        _registry = registry;
    }

    /// <summary>按当前策略判定远端地址。</summary>
    internal NetAccessDecision Evaluate(IPAddress? address) => Volatile.Read(ref _policy).Evaluate(address);

    /// <summary>校验并替换完整策略；无效输入保留原策略。</summary>
    internal bool ApplyPolicy(IReadOnlyList<string> areas, IReadOnlyList<string> blacklist, out string error)
    {
        // 空名单拒绝公网连接，但仍需同步和执行黑名单。
        if (areas.Any(area => !AreaList.IsOfficial(area.Trim())))
        {
            error = "地区名单含无效地区码，只能填写 ISO 官方二字母码。";
            return false;
        }

        NetConnectionPolicy updated;
        try
        {
            updated = new NetConnectionPolicy(areas, blacklist, _countryDatabase);
        }
        catch (ArgumentException)
        {
            error = "黑名单含无效地址，只填 IPv4 或 IPv6 地址。";
            return false;
        }

        lock (_updateLock)
        {
            // 先发布策略；未出现在清退快照中的新连接会在登记后复检。
            Volatile.Write(ref _policy, updated);
            _registry.AbortByIp(updated.Snapshot.Blacklist);
        }
        error = "";
        return true;
    }
}
