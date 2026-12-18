using System.Net;  // IPAddress、IPEndPoint
using Microsoft.AspNetCore.Connections;  // ConnectionContext、ConnectionDelegate
using ZincXManagerShared.Logging;  // Logger
using ZincXManagerShared.Security.NetGuard;  // IpAddressUtil、NetDenyReason
using SharedLogLevel = ZincXManagerShared.Logging.LogLevel;  // 共享日志等级

namespace ZincXManagerChat;

/// <summary>在 Kestrel 读取 HTTP 之前判定和登记连接。</summary>
internal sealed class NetChatConnectionGate
{
    private const long RejectionLogIntervalMilliseconds = 1_000;
    private readonly NetChatGuardState _state;
    private readonly NetChatConnectionRegistry _registry;
    private long _nextRejectionLogAt;

    /// <summary>装配聊天口连接门卫。</summary>
    internal NetChatConnectionGate(NetChatGuardState state, NetChatConnectionRegistry registry)
    {
        _state = state;
        _registry = registry;
    }

    /// <summary>包装下一层连接处理器，覆盖整个连接生命周期。</summary>
    internal ConnectionDelegate Wrap(ConnectionDelegate next) => connection => HandleAsync(connection, next);

    private async Task HandleAsync(ConnectionContext connection, ConnectionDelegate next)
    {
        var address = IpAddressUtil.Normalize((connection.RemoteEndPoint as IPEndPoint)?.Address);
        if (address is null)
        {
            Reject(connection, null, NetDenyReason.InvalidRemote);
            return;
        }

        var decision = _state.Evaluate(address);
        if (!decision.Allowed)
        {
            Reject(connection, address, decision.Reason);
            return;
        }

        _registry.Register(connection, address.ToString());
        try
        {
            // 首次判定与登记之间可能已经更换策略。
            decision = _state.Evaluate(address);
            if (!decision.Allowed)
            {
                Reject(connection, address, decision.Reason);
                return;
            }
            await next(connection);
        }
        finally
        {
            _registry.Remove(connection);
        }
    }

    private void Reject(ConnectionContext connection, IPAddress? address, NetDenyReason reason)
    {
        NetChatConnectionRegistry.Abort(connection);

        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _nextRejectionLogAt);
        if (now >= next && Interlocked.CompareExchange(ref _nextRejectionLogAt, now + RejectionLogIntervalMilliseconds, next) == next)
            Logger.Log(SharedLogLevel.Warning, $"[NetGuard] 拒绝聊天连接，来源={address?.ToString() ?? "未知"}，原因={reason}。");
    }
}
