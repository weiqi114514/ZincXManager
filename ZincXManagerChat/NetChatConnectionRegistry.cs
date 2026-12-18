using System.Collections.Concurrent;  // ConcurrentDictionary
using Microsoft.AspNetCore.Connections;  // ConnectionContext

namespace ZincXManagerChat;

/// <summary>按连接对象保存真实来源地址和中止句柄。</summary>
internal sealed class NetChatConnectionRegistry
{
    private readonly ConcurrentDictionary<ConnectionContext, string> _connections = new();

    /// <summary>登记已规范化来源地址的连接。</summary>
    internal void Register(ConnectionContext connection, string address) => _connections[connection] = address;

    /// <summary>移除已退出门卫的连接。</summary>
    internal void Remove(ConnectionContext connection) => _connections.TryRemove(connection, out _);

    /// <summary>中止命中完整黑名单的连接，包括重复封禁的地址。</summary>
    internal void AbortByIp(IReadOnlyList<string> blacklist)
    {
        if (blacklist.Count == 0) return;

        var blockedAddresses = new HashSet<string>(blacklist, StringComparer.Ordinal);
        foreach (var (connection, address) in _connections.ToArray())
        {
            if (blockedAddresses.Contains(address)) Abort(connection);
        }
    }

    /// <summary>中止传输；连接先于清退关闭时无需报错。</summary>
    internal static void Abort(ConnectionContext connection)
    {
        try { connection.Abort(); }
        catch (ObjectDisposedException) { }
    }
}
