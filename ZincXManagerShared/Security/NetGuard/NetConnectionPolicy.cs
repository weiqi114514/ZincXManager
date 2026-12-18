using System.Net;  // IPAddress

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>网络接入判定的原因。</summary>
public enum NetDenyReason
{
    /// <summary>公网地区在名单内。</summary>
    None,
    /// <summary>内网或回环地址。</summary>
    AllowedLocal,
    /// <summary>地址命中黑名单。</summary>
    Blacklisted,
    /// <summary>地区不在名单内。</summary>
    CountryNotAllowed,
    /// <summary>国家库没有地区记录。</summary>
    UnknownLocation,
    /// <summary>国家库不可用。</summary>
    DatabaseUnavailable,
    /// <summary>没有有效的远端地址。</summary>
    InvalidRemote,
    /// <summary>连接地区配置无效。</summary>
    ConfigurationInvalid,
}

/// <summary>返回接入结果、原因和地区码。</summary>
/// <param name="Allowed">是否允许接入。</param>
/// <param name="Reason">判定原因。</param>
/// <param name="CountryCode">查到的地区码；无记录为空。</param>
public readonly record struct NetAccessDecision(bool Allowed, NetDenyReason Reason, string? CountryCode);

/// <summary>按输入顺序保存地区名单和黑名单的只读副本。</summary>
public sealed record NetPolicySnapshot
{
    /// <summary>复制两份名单，避免调用方修改内部策略。</summary>
    public NetPolicySnapshot(IReadOnlyList<string> areas, IReadOnlyList<string> blacklist)
    {
        Areas = Array.AsReadOnly(areas.ToArray());
        Blacklist = Array.AsReadOnly(blacklist.ToArray());
    }

    /// <summary>有序地区名单。</summary>
    public IReadOnlyList<string> Areas { get; }

    /// <summary>有序黑名单。</summary>
    public IReadOnlyList<string> Blacklist { get; }
}

/// <summary>按黑名单、内网范围和公网地区判断接入。</summary>
public sealed class NetConnectionPolicy
{
    private readonly IpCountryDb? _countryDb;
    private readonly HashSet<string> _areas;
    private readonly HashSet<string> _blacklist;

    /// <summary>创建策略；地区名单为空或国家库不可用时拒绝公网接入。</summary>
    public NetConnectionPolicy(IReadOnlyList<string> areas, IEnumerable<string> blacklist, IpCountryDb? countryDb = null)
    {
        ArgumentNullException.ThrowIfNull(areas);
        ArgumentNullException.ThrowIfNull(blacklist);
        IReadOnlyList<string> normalizedAreas = Array.Empty<string>();
        if (areas.Count != 0 && !AreaList.TryParse(string.Join(',', areas), out normalizedAreas, out var areaError))
            throw new ArgumentException(areaError, nameof(areas));

        _countryDb = countryDb;
        _areas = new HashSet<string>(normalizedAreas, StringComparer.Ordinal);
        _blacklist = new HashSet<string>(StringComparer.Ordinal);
        var orderedBlacklist = new List<string>();
        foreach (var input in blacklist)
        {
            if (!IpAddressUtil.TryNormalizeText(input, out var canonical, out var addressError))
                throw new ArgumentException(addressError, nameof(blacklist));
            if (_blacklist.Add(canonical)) orderedBlacklist.Add(canonical);
        }
        Snapshot = new NetPolicySnapshot(normalizedAreas, orderedBlacklist);
    }

    /// <summary>返回此策略的有序名单。</summary>
    public NetPolicySnapshot Snapshot { get; }

    /// <summary>判定远端地址是否允许接入。</summary>
    public NetAccessDecision Evaluate(IPAddress? address)
    {
        var normalized = IpAddressUtil.Normalize(address);
        if (normalized is null) return new(false, NetDenyReason.InvalidRemote, null);
        if (_blacklist.Contains(normalized.ToString())) return new(false, NetDenyReason.Blacklisted, null);
        if (IpAddressUtil.IsLocal(normalized)) return new(true, NetDenyReason.AllowedLocal, null);
        if (_areas.Count == 0) return new(false, NetDenyReason.ConfigurationInvalid, null);

        var lookup = _countryDb?.Lookup(normalized) ?? default;
        if (!lookup.DatabaseAvailable) return new(false, NetDenyReason.DatabaseUnavailable, null);
        if (lookup.CountryCode is not { } code) return new(false, NetDenyReason.UnknownLocation, null);
        return _areas.Contains(code)
            ? new(true, NetDenyReason.None, code)
            : new(false, NetDenyReason.CountryNotAllowed, code);
    }
}
