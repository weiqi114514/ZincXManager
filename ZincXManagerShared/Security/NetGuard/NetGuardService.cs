using System.Net;  // IPAddress
using ZincXManagerShared.Logging;  // Logger、LogLevel

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>发布网络策略，并在名单变更后通知订阅者。</summary>
public sealed class NetGuardService : IDisposable
{
    private readonly object _sync = new();
    private readonly NetConnectStore _store;
    private readonly IpCountryDb _countryDb;
    private readonly Queue<NetPolicySnapshot> _pendingChanges = new();
    private NetConnectionPolicy _policy;
    private bool _publishing;

    /// <summary>创建守卫；守卫接管国家库的释放。</summary>
    public NetGuardService(NetConnectStore store, IpCountryDb countryDb, IReadOnlyList<string> areas)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _countryDb = countryDb ?? throw new ArgumentNullException(nameof(countryDb));
        _policy = new NetConnectionPolicy(areas, _store.Snapshot(), _countryDb);
    }

    /// <summary>策略更新或自动封禁后发送的有序快照。</summary>
    public event Action<NetPolicySnapshot>? PolicyChanged;

    /// <summary>当前允许的有序地区名单。</summary>
    public IReadOnlyList<string> Areas => Snapshot().Areas;

    /// <summary>按当前策略判定远端地址。</summary>
    public NetAccessDecision Evaluate(IPAddress? address) => Volatile.Read(ref _policy).Evaluate(address);

    /// <summary>获取当前策略的不可变快照。</summary>
    public NetPolicySnapshot Snapshot() => Volatile.Read(ref _policy).Snapshot;

    /// <summary>替换地区名单；无效输入不会替换原策略。</summary>
    public void ReplaceAreas(IReadOnlyList<string> normalizedAreas)
    {
        bool publish;
        lock (_sync) publish = UpdatePolicy(normalizedAreas);
        if (publish) PublishChanges();
    }

    /// <summary>校验并持久化手动封禁。</summary>
    public NetConnectResult AddManual(string input) => ChangeManual(input, remove: false);

    /// <summary>校验并持久化手动解封。</summary>
    public NetConnectResult RemoveManual(string input) => ChangeManual(input, remove: true);

    /// <summary>封禁发送超大声明负载的来源。</summary>
    public NetConnectResult BanOversize(IPAddress address, uint declaredLength)
    {
        var normalized = IpAddressUtil.Normalize(address);
        if (normalized is null)
            return new(NetConnectStatus.InvalidAddress, "", "远端 IP 无效，无法封禁。");

        NetConnectResult result;
        bool publish;
        lock (_sync)
        {
            result = _store.AddAutomatic(normalized.ToString());
            publish = UpdatePolicy(_policy.Snapshot.Areas);
        }
        Logger.Log(LogLevel.Warning, $"[网络] 自动封禁 {normalized}，声明负载 {declaredLength} 字节，状态 {result.Status}。");
        if (publish) PublishChanges();
        return result;
    }

    /// <summary>获取当前有序黑名单。</summary>
    public IReadOnlyList<string> ListBlacklist() => Snapshot().Blacklist;

    /// <summary>清除策略订阅并释放国家库。</summary>
    public void Dispose()
    {
        PolicyChanged = null;
        _countryDb.Dispose();
    }

    private NetConnectResult ChangeManual(string input, bool remove)
    {
        NetConnectResult result;
        var publish = false;
        lock (_sync)
        {
            result = remove ? _store.RemoveManual(input) : _store.AddManual(input);
            if (result.Status is NetConnectStatus.Added or NetConnectStatus.Removed)
                publish = UpdatePolicy(_policy.Snapshot.Areas);
        }
        if (publish) PublishChanges();
        return result;
    }

    private bool UpdatePolicy(IReadOnlyList<string> areas)
    {
        var policy = new NetConnectionPolicy(areas, _store.Snapshot(), _countryDb);
        Volatile.Write(ref _policy, policy);
        _pendingChanges.Enqueue(policy.Snapshot);
        if (_publishing) return false;
        _publishing = true;
        return true;
    }

    private void PublishChanges()
    {
        // 串行发布快照，避免并发变更使聊天宿主退回旧策略。
        while (true)
        {
            NetPolicySnapshot snapshot;
            lock (_sync)
            {
                if (!_pendingChanges.TryDequeue(out snapshot!))
                {
                    _publishing = false;
                    return;
                }
            }
            if (PolicyChanged is not { } handlers) continue;
            foreach (Action<NetPolicySnapshot> handler in handlers.GetInvocationList())
            {
                try { handler(snapshot); }
                catch (Exception ex) { Logger.Log(LogLevel.Error, $"[网络] 策略变更回调失败：{ex.Message}"); }
            }
        }
    }
}
