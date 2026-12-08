using System;  // StringComparison
using System.Net;  // IPAddress
using System.Net.Sockets;  // AddressFamily

namespace ZincXManagerServer.Login;

/// <summary>管理账号免登录的同机判定:只认连接 IP 与账号存档里的基线,不看客户端自报值。</summary>
public static class AutoLoginGuard
{
    /// <summary>拿不到真实公网出口 IP:回环(127.0.0.0/8、::1)与链路本地(169.254.*、fe80::/10)。</summary>
    public static bool IsBlindIp(string fromIp)
    {
        if (!IPAddress.TryParse(fromIp, out var ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        // 未指定地址(0.0.0.0 / ::)说明拿不到对端真实地址,与回环同样处理
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal;
        }

        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
    }

    /// <summary>放行返回 null;不放行返回给客户端看的原因。</summary>
    public static string? Check(string fromIp, string machine, string lastMachine, string lastIp)
    {
        if (IsBlindIp(fromIp))
        {
            return "当前环境拿不到真实 IP,免登录不可用,请手输密码";
        }

        if (machine.Length == 0 || lastMachine.Length == 0
            || !string.Equals(machine, lastMachine, StringComparison.Ordinal))
        {
            return "不是上次登录的那台机器,免登录不可用,请输密码";
        }

        if (lastIp.Length == 0 || !string.Equals(fromIp, lastIp, StringComparison.Ordinal))
        {
            return "出口 IP 与上次登录不同,免登录不可用,请输密码";
        }

        return null;
    }
}
