using System.Buffers;  // OperationStatus
using System.Globalization;  // CultureInfo
using System.Security.Cryptography;  // SHA256、HMACSHA256、CryptographicOperations、RandomNumberGenerator
using System.Text;  // Encoding

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>签名和验证聊天网络控制请求。</summary>
public static class NetControlAuth
{
    /// <summary>允许请求时间偏离服务端时间的秒数。</summary>
    public const int AllowedSkewSeconds = 300;

    /// <summary>控制密钥的最少字符数。</summary>
    public const int MinimumSecretLength = 32;

    /// <summary>聊天宿主接收控制密钥的环境变量名。</summary>
    public const string SecretEnvironmentVariable = "ZXM_NET_CONTROL_SECRET";

    /// <summary>请求时间戳的请求头名。</summary>
    public const string TimestampHeader = "X-ZXM-Timestamp";

    /// <summary>随机数的请求头名。</summary>
    public const string NonceHeader = "X-ZXM-Nonce";

    /// <summary>请求签名的请求头名。</summary>
    public const string SignatureHeader = "X-ZXM-Signature";

    private const int NonceBytes = 16;

    /// <summary>返回 16 字节随机数的 32 字符小写十六进制文本。</summary>
    public static string CreateNonce() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(NonceBytes));

    /// <summary>检查随机数是否为 32 字符小写十六进制文本。</summary>
    public static bool IsValidNonce(string? nonce)
    {
        if (nonce is not { Length: NonceBytes * 2 }) return false;
        foreach (var character in nonce)
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    /// <summary>返回请求的 HMAC-SHA256 小写十六进制签名。</summary>
    public static string Sign(string secret, string method, string path, long unixSeconds, string nonce, ReadOnlySpan<byte> body)
    {
        if (!IsValidNonce(nonce)) throw new ArgumentException("随机数须为 32 字符小写十六进制文本。", nameof(nonce));
        return Convert.ToHexStringLower(ComputeMac(secret, method, path, unixSeconds, nonce, body));
    }

    /// <summary>验证随机数格式、时间窗口和请求签名。</summary>
    public static bool Verify(string secret, string method, string path, long unixSeconds, string? nonce, ReadOnlySpan<byte> body,
        string? signature, long nowUnixSeconds)
    {
        if (string.IsNullOrEmpty(secret) || nonce is null || !IsValidNonce(nonce) || signature is not { Length: 64 }
            || !IsTimestampAllowed(unixSeconds, nowUnixSeconds)) return false;

        Span<byte> supplied = stackalloc byte[32];
        if (Convert.FromHexString(signature, supplied, out _, out var written) != OperationStatus.Done
            || written != supplied.Length) return false;

        return CryptographicOperations.FixedTimeEquals(supplied, ComputeMac(secret, method, path, unixSeconds, nonce, body));
    }

    /// <summary>检查时间戳是否处于允许的偏差范围。</summary>
    internal static bool IsTimestampAllowed(long unixSeconds, long nowUnixSeconds)
    {
        // 用宽整数计算差值，避免时间戳溢出。
        var difference = (Int128)unixSeconds - nowUnixSeconds;
        return difference >= -AllowedSkewSeconds && difference <= AllowedSkewSeconds;
    }

    private static byte[] ComputeMac(string secret, string method, string path, long unixSeconds, string nonce, ReadOnlySpan<byte> body)
    {
        var bodyHash = Convert.ToHexStringLower(SHA256.HashData(body));
        var canonical = $"{method.ToUpperInvariant()}\n{path}\n{unixSeconds.ToString(CultureInfo.InvariantCulture)}\n{nonce}\n{bodyHash}";
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(canonical));
    }
}
