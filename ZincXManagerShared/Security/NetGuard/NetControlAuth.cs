using System.Globalization;  // CultureInfo
using System.Security.Cryptography;  // SHA256、HMACSHA256、CryptographicOperations
using System.Text;  // Encoding

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>签名和验证聊天网络控制请求。</summary>
public static class NetControlAuth
{
    /// <summary>允许请求时间偏离服务端时间的秒数。</summary>
    public const int AllowedSkewSeconds = 300;

    /// <summary>返回请求的 HMAC-SHA256 小写十六进制签名。</summary>
    public static string Sign(string secret, string method, string path, long unixSeconds, ReadOnlySpan<byte> body)
        => Convert.ToHexStringLower(ComputeMac(secret, method, path, unixSeconds, body));

    /// <summary>验证时间窗口与请求签名。</summary>
    public static bool Verify(string secret, string method, string path, long unixSeconds, ReadOnlySpan<byte> body,
        string? signature, long nowUnixSeconds)
    {
        if (string.IsNullOrEmpty(secret) || signature is not { Length: 64 }) return false;
        // 用宽整数计算差值，避免无效的时间戳绕过时间窗口。
        var difference = (Int128)unixSeconds - nowUnixSeconds;
        if (difference < -AllowedSkewSeconds || difference > AllowedSkewSeconds) return false;

        Span<byte> supplied = stackalloc byte[32];
        if (Convert.FromHexString(signature, supplied, out _, out var written) != System.Buffers.OperationStatus.Done
            || written != supplied.Length) return false;

        return CryptographicOperations.FixedTimeEquals(supplied, ComputeMac(secret, method, path, unixSeconds, body));
    }

    private static byte[] ComputeMac(string secret, string method, string path, long unixSeconds, ReadOnlySpan<byte> body)
    {
        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(body));
        var canonical = $"{method.ToUpperInvariant()}\n{path}\n{unixSeconds.ToString(CultureInfo.InvariantCulture)}\n{bodyHash}";
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(canonical));
    }
}
