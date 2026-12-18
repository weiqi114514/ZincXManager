using System.Net;  // IPAddress
using System.Net.Sockets;  // AddressFamily

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>统一网络地址与黑名单地址的比较规则。</summary>
public static class IpAddressUtil
{
    /// <summary>映射 IPv4 地址，并移除 IPv6 接口作用域。</summary>
    public static IPAddress? Normalize(IPAddress? address) => address?.AddressFamily switch
    {
        AddressFamily.InterNetwork => address,
        AddressFamily.InterNetworkV6 when address.IsIPv4MappedToIPv6 => address.MapToIPv4(),
        AddressFamily.InterNetworkV6 when address.ScopeId != 0 => new IPAddress(address.GetAddressBytes()),
        AddressFamily.InterNetworkV6 => address,
        _ => null,
    };

    /// <summary>检查地址是否属于直接放行的内网或回环范围。</summary>
    public static bool IsLocal(IPAddress normalized)
    {
        var address = Normalize(normalized);
        if (address is null) return false;
        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var count)) return false;
        if (count == 4)
        {
            return bytes[0] is 10 or 127 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254);
        }
        return address.Equals(IPAddress.IPv6Loopback)
            || (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0x80)
            || (bytes[0] & 0xfe) == 0xfc;
    }

    /// <summary>只接受不带端口、前缀或作用域的 IP 字面量。</summary>
    public static bool TryNormalizeText(string? text, out string canonical, out string error)
    {
        canonical = "";
        error = "IP 地址无效，只填 IPv4 或 IPv6 地址。";
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value) || value.AsSpan().ContainsAny('/', '%', '[') || value.Contains(']'))
            return false;

        // IPAddress.TryParse 也接受缩写、八进制和十六进制 IPv4。
        var separator = value.LastIndexOf(':');
        if ((separator < 0 || value.Contains('.')) && !IsDottedDecimal(value.AsSpan(separator + 1)))
            return false;
        if (!IPAddress.TryParse(value, out var parsed) || Normalize(parsed) is not { } normalized)
            return false;

        canonical = normalized.ToString();
        error = "";
        return true;
    }

    private static bool IsDottedDecimal(ReadOnlySpan<char> value)
    {
        var count = 0;
        foreach (var range in value.Split('.'))
        {
            var part = value[range];
            if (part.Length is < 1 or > 3 || (part.Length > 1 && part[0] == '0')) return false;
            var number = 0;
            foreach (var digit in part)
            {
                if (!char.IsAsciiDigit(digit)) return false;
                number = number * 10 + digit - '0';
            }
            if (number > 255) return false;
            count++;
        }
        return count == 4;
    }
}
