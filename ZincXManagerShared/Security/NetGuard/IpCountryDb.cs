using System.Net;  // IPAddress
using System.Security.Cryptography;  // SHA256
using MaxMind.Db;  // Reader、MapKeyAttribute
using ZincXManagerShared.Logging;  // Logger、LogLevel

namespace ZincXManagerShared.Security.NetGuard;

/// <summary>返回库状态与查到的地区码。</summary>
/// <param name="DatabaseAvailable">本次查询是否可用。</param>
/// <param name="CountryCode">官方地区码；无记录为空。</param>
public readonly record struct CountryLookupResult(bool DatabaseAvailable, string? CountryCode);

/// <summary>按 IP 只读查询 GeoLite2 或 GeoIP2 国家库。</summary>
public sealed class IpCountryDb : IDisposable
{
    /// <summary>随附国家库的 SHA-256 摘要，与 NOTICE 一致。</summary>
    internal const string BundledDatabaseSha256 = "9b4005b7b5ffc2d5dc30cf61cac28785b84190b187cc5236052b0c7fbb29947c";

    private readonly object _sync = new();
    private Reader? _reader;

    /// <summary>在程序目录内定位默认国家库。</summary>
    public static string DefaultDatabasePath => Path.Combine(AppContext.BaseDirectory, "Data", "GeoLite2-Country.mmdb");

    /// <summary>打开国家库；默认路径的库必须通过完整性校验。</summary>
    public IpCountryDb(string? databasePath = null) : this(databasePath, null) { }

    /// <summary>打开国家库，可指定期望的 SHA-256 摘要。</summary>
    internal IpCountryDb(string? databasePath, string? expectedSha256)
    {
        databasePath ??= DefaultDatabasePath;
        Reader? reader = null;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (expectedSha256 is null && string.Equals(Path.GetFullPath(databasePath), DefaultDatabasePath, comparison))
                expectedSha256 = BundledDatabaseSha256;

            reader = expectedSha256 is null ? new Reader(databasePath) : OpenVerified(databasePath, expectedSha256);
            if (reader.Metadata.DatabaseType is not ("GeoLite2-Country" or "GeoIP2-Country"))
                throw new InvalidDataException("数据库类型不是国家库。");
            _reader = reader;
        }
        catch (Exception ex)
        {
            DisposeReader(reader);
            Logger.Log(LogLevel.Warning, $"[网络] 国家库不可用：{ex.Message}");
        }
    }

    private static Reader OpenVerified(string databasePath, string expectedSha256)
    {
        using var stream = File.OpenRead(databasePath);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GeoLite2 哈希与随附记录不符。");

        // 使用校验过的文件句柄，避免重新按路径打开被替换的文件。
        stream.Position = 0;
        return new Reader(stream);
    }

    /// <summary>国家库是否已打开且未发生查询错误。</summary>
    public bool IsAvailable
    {
        get { lock (_sync) return _reader is not null; }
    }

    /// <summary>查询 IP 所在地区；不使用注册地址作为替代。</summary>
    public CountryLookupResult Lookup(IPAddress address)
    {
        lock (_sync)
        {
            if (_reader is null) return default;
            if (IpAddressUtil.Normalize(address) is not { } normalized) return new(true, null);
            try
            {
                var code = _reader.Find<CountryRecord>(normalized)?.Country?.IsoCode;
                return new(true, code is not null && AreaList.IsOfficial(code) ? code.ToUpperInvariant() : null);
            }
            catch (Exception ex)
            {
                ReleaseReader();
                Logger.Log(LogLevel.Error, $"[网络] 查询国家库失败：{ex.Message}");
                return default;
            }
        }
    }

    /// <summary>关闭数据库读取器。</summary>
    public void Dispose()
    {
        lock (_sync) ReleaseReader();
    }

    private void ReleaseReader()
    {
        var reader = _reader;
        _reader = null;
        DisposeReader(reader);
    }

    private static void DisposeReader(Reader? reader)
    {
        try { reader?.Dispose(); }
        catch (Exception ex) { Logger.Log(LogLevel.Error, $"[网络] 关闭国家库失败：{ex.Message}"); }
    }
}

/// <summary>只解码国家库中的实际位置。</summary>
internal sealed class CountryRecord
{
    /// <summary>地址所在国家或地区。</summary>
    [MapKey("country")]
    public CountryLocation? Country { get; init; }
}

/// <summary>国家库中的地区标识。</summary>
internal sealed class CountryLocation
{
    /// <summary>ISO 3166-1 二字母码。</summary>
    [MapKey("iso_code")]
    public string? IsoCode { get; init; }
}
