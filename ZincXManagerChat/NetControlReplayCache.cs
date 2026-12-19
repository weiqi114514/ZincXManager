using ZincXManagerShared.Security.NetGuard;  // NetControlAuth

namespace ZincXManagerChat;

/// <summary>记录已通过验签的控制请求随机数。</summary>
internal sealed class NetControlReplayCache
{
    private const int DefaultCapacity = 4096;
    private readonly object _sync = new();
    private readonly HashSet<string> _nonces = new(StringComparer.Ordinal);
    private readonly PriorityQueue<string, long> _expirations = new();
    private readonly TimeProvider _clock;
    private readonly int _capacity;

    /// <summary>设置缓存的时钟和条目上限。</summary>
    internal NetControlReplayCache(TimeProvider? clock = null, int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _clock = clock ?? TimeProvider.System;
        _capacity = capacity;
    }

    /// <summary>获取验签使用的当前 Unix 秒数。</summary>
    internal long GetCurrentUnixSeconds() => _clock.GetUtcNow().ToUnixTimeSeconds();

    /// <summary>登记已验签的随机数。重复、过期或缓存已满时拒绝登记。</summary>
    internal bool TryRemember(string nonce, long requestUnixSeconds)
    {
        lock (_sync)
        {
            var now = GetCurrentUnixSeconds();
            // 验签和登记之间可能跨秒，不能登记已经离开时间窗口的请求。
            if (!NetControlAuth.IsTimestampAllowed(requestUnixSeconds, now)) return false;

            // 截止秒仍在验签窗口内，过了截止秒才清理。
            while (_expirations.TryPeek(out var expiredNonce, out var expiresAt) && expiresAt < now)
            {
                _expirations.Dequeue();
                _nonces.Remove(expiredNonce);
            }

            if (_nonces.Count >= _capacity || !_nonces.Add(nonce)) return false;

            _expirations.Enqueue(nonce, Math.Max(requestUnixSeconds, now) + NetControlAuth.AllowedSkewSeconds);
            return true;
        }
    }
}
