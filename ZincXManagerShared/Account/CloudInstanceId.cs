using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ZincXManagerShared.Account;

/// <summary>一次云厂商元数据请求。Headers 的键按不区分大小写处理。</summary>
public sealed class CloudMetadataRequest
{
    public CloudMetadataRequest(string method, string url, IReadOnlyDictionary<string, string>? headers = null)
    {
        Method = method ?? throw new ArgumentNullException(nameof(method));
        Url = url ?? throw new ArgumentNullException(nameof(url));
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not null)
            foreach (var pair in headers) copy[pair.Key] = pair.Value;
        Headers = copy;
    }

    public string Method { get; }
    public string Url { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
}

/// <summary>一次云厂商元数据响应。</summary>
public sealed class CloudMetadataResponse
{
    public CloudMetadataResponse(int statusCode, IReadOnlyDictionary<string, string>? headers, string body)
    {
        StatusCode = statusCode;
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not null)
            foreach (var pair in headers) copy[pair.Key] = pair.Value;
        Headers = copy;
        Body = body ?? "";
    }

    public int StatusCode { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public string Body { get; }

    public bool TryGetHeader(string name, out string value)
    {
        foreach (var pair in Headers)
        {
            if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
            value = pair.Value;
            return true;
        }
        value = "";
        return false;
    }
}

/// <summary>云元数据请求的传输层。生产实现只访问云厂商链路本地地址，测试可注入假实现。</summary>
public interface ICloudMetadataTransport
{
    Task<CloudMetadataResponse?> SendAsync(CloudMetadataRequest request, CancellationToken cancellationToken);
}

/// <summary>基于 HttpClient 的云元数据传输;不走系统代理,连接和单次请求都有短超时。</summary>
public sealed class HttpCloudMetadataTransport : ICloudMetadataTransport
{
    public static HttpCloudMetadataTransport Shared { get; } = new();

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(500);
    private readonly HttpClient _client;

    public HttpCloudMetadataTransport()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(350),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<CloudMetadataResponse?> SendAsync(CloudMetadataRequest request, CancellationToken cancellationToken)
    {
        // 预算已耗尽或调用方已取消时不再发起新请求,避免白白等待连接超时。
        if (cancellationToken.IsCancellationRequested) return null;
        try
        {
            using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Url);
            foreach (var header in request.Headers)
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers) headers[header.Key] = string.Join(",", header.Value);
            foreach (var header in response.Content.Headers) headers[header.Key] = string.Join(",", header.Value);
            return new CloudMetadataResponse((int)response.StatusCode, headers, body);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>一家云厂商的实例 ID 读取器。只从该厂商的元数据端点读取并校验响应。</summary>
public interface ICloudInstanceIdSource
{
    string Name { get; }
    Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken);
}

/// <summary>按顺序尝试多家云厂商的元数据端点;单个厂商失败或返回格式不对只跳过,绝不抛异常。</summary>
public sealed class CloudInstanceIdProvider : IVerifiedCloudInstanceIdProvider
{
    public static CloudInstanceIdProvider Shared { get; } = new(HttpCloudMetadataTransport.Shared, CloudInstanceIdSources.Default);

    /// <summary>一次云探测所有来源合计的总预算;在途请求在截止点被取消。</summary>
    public static readonly TimeSpan TotalBudget = TimeSpan.FromMilliseconds(1600);
    private readonly ICloudMetadataTransport _transport;
    private readonly IReadOnlyList<ICloudInstanceIdSource> _sources;

    public CloudInstanceIdProvider(ICloudMetadataTransport transport, IEnumerable<ICloudInstanceIdSource>? sources = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        var list = new List<ICloudInstanceIdSource>();
        if (sources is null) list.AddRange(CloudInstanceIdSources.Default);
        else list.AddRange(sources);
        _sources = list;
    }

    /// <summary>同步兼容入口;受总预算约束,预算内拿不到返回 null,不抛异常。</summary>
    public string? GetVerifiedInstanceId()
    {
        try { return DetectAsync(CancellationToken.None).GetAwaiter().GetResult(); }
        catch { return null; }
    }

    /// <summary>异步入口;预算耗尽、调用方取消或没有可用来源时返回 null。</summary>
    public Task<string?> GetVerifiedInstanceIdAsync(CancellationToken cancellationToken = default) => DetectAsync(cancellationToken);

    /// <summary>在总预算内按顺序尝试各来源;截止点取消在途请求,预算耗尽或调用方取消时返回 null。</summary>
    public async Task<string?> DetectAsync(CancellationToken cancellationToken = default)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TotalBudget);
        foreach (var source in _sources)
        {
            if (budget.IsCancellationRequested) break;
            try
            {
                var instanceId = await source.TryGetInstanceIdAsync(_transport, budget.Token).ConfigureAwait(false);
                instanceId = instanceId?.Trim();
                if (!string.IsNullOrEmpty(instanceId)) return instanceId;
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // 单个来源不可用不影响后面的来源
            }
        }
        return null;
    }
}

/// <summary>内置云厂商来源;顺序按常见程度排列,但每个来源都只认自己的端点/请求头/响应格式。</summary>
public static class CloudInstanceIdSources
{
    public static IReadOnlyList<ICloudInstanceIdSource> Default { get; } = new ICloudInstanceIdSource[]
    {
        new AliyunMetadataSource(),
        new TencentMetadataSource(),
        new HuaweiOpenStackSource(),
        new AwsImdsSource(),
        new AzureImdsSource(),
        new GcpMetadataSource()
    };
}

/// <summary>阿里云 ECS:100.100.100.200/latest/meta-data/instance-id。</summary>
public sealed class AliyunMetadataSource : ICloudInstanceIdSource
{
    public string Name => "阿里云 ECS";

    public async Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
    {
        var response = await transport.SendAsync(new CloudMetadataRequest("GET", "http://100.100.100.200/latest/meta-data/instance-id"), cancellationToken).ConfigureAwait(false);
        if (response is null || response.StatusCode != 200) return null;
        var id = response.Body.Trim();
        if (id.Length is < 6 or > 64 || !id.StartsWith("i-", StringComparison.Ordinal)) return null;
        for (var i = 2; i < id.Length; i++)
            if (!char.IsAsciiLetterOrDigit(id[i]) && id[i] != '-') return null;
        return id;
    }
}

/// <summary>腾讯云 CVM:169.254.0.23/latest/meta-data/instance-id。</summary>
public sealed class TencentMetadataSource : ICloudInstanceIdSource
{
    public string Name => "腾讯云 CVM";

    public async Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
    {
        var response = await transport.SendAsync(new CloudMetadataRequest("GET", "http://169.254.0.23/latest/meta-data/instance-id"), cancellationToken).ConfigureAwait(false);
        if (response is null || response.StatusCode != 200) return null;
        var id = response.Body.Trim();
        if (id.Length is < 8 or > 64 || !id.StartsWith("ins-", StringComparison.Ordinal)) return null;
        for (var i = 4; i < id.Length; i++)
            if (!char.IsAsciiLetterOrDigit(id[i])) return null;
        return id;
    }
}

/// <summary>华为云/OpenStack:169.254.169.254/openstack/latest/meta_data.json 的 uuid。</summary>
public sealed class HuaweiOpenStackSource : ICloudInstanceIdSource
{
    public string Name => "华为云/OpenStack";

    public async Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
    {
        var response = await transport.SendAsync(new CloudMetadataRequest("GET", "http://169.254.169.254/openstack/latest/meta_data.json"), cancellationToken).ConfigureAwait(false);
        if (response is null || response.StatusCode != 200) return null;
        try
        {
            using var document = JsonDocument.Parse(response.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "uuid", "instance_id" })
            {
                if (!document.RootElement.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) continue;
                var id = value.GetString()?.Trim();
                if (Guid.TryParse(id, out var guid) && guid != Guid.Empty) return guid.ToString("D");
            }
        }
        catch (JsonException)
        {
        }
        return null;
    }
}

/// <summary>AWS EC2:IMDSv2 令牌 + instance-id。</summary>
public sealed class AwsImdsSource : ICloudInstanceIdSource
{
    public string Name => "AWS EC2";

    public async Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
    {
        var tokenResponse = await transport.SendAsync(new CloudMetadataRequest(
            "PUT",
            "http://169.254.169.254/latest/api/token",
            new Dictionary<string, string> { ["X-aws-ec2-metadata-token-ttl-seconds"] = "21600" }),
            cancellationToken).ConfigureAwait(false);
        if (tokenResponse is null || tokenResponse.StatusCode != 200) return null;
        var token = tokenResponse.Body.Trim();
        if (token.Length is < 16 or > 4096) return null;

        var response = await transport.SendAsync(new CloudMetadataRequest(
            "GET",
            "http://169.254.169.254/latest/meta-data/instance-id",
            new Dictionary<string, string> { ["X-aws-ec2-metadata-token"] = token }),
            cancellationToken).ConfigureAwait(false);
        if (response is null || response.StatusCode != 200) return null;
        var id = response.Body.Trim();
        return IsAwsInstanceId(id) ? id : null;
    }

    private static bool IsAwsInstanceId(string value)
    {
        if (value.Length is < 10 or > 34 || !value.StartsWith("i-", StringComparison.Ordinal)) return false;
        for (var i = 2; i < value.Length; i++)
            if (!Uri.IsHexDigit(value[i])) return false;
        return true;
    }
}

/// <summary>Azure IMDS:Metadata:true 请求头 + compute/vmId。</summary>
public sealed class AzureImdsSource : ICloudInstanceIdSource
{
    public string Name => "Azure VM";

    public async Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
    {
        var response = await transport.SendAsync(new CloudMetadataRequest(
            "GET",
            "http://169.254.169.254/metadata/instance/compute/vmId?api-version=2021-02-01&format=text",
            new Dictionary<string, string> { ["Metadata"] = "true" }),
            cancellationToken).ConfigureAwait(false);
        if (response is null || response.StatusCode != 200) return null;
        var id = response.Body.Trim();
        return Guid.TryParse(id, out var guid) && guid != Guid.Empty ? guid.ToString("D") : null;
    }
}

/// <summary>GCP:Metadata-Flavor: Google 请求头与响应头 + instance/id。</summary>
public sealed class GcpMetadataSource : ICloudInstanceIdSource
{
    public string Name => "Google Cloud";

    public async Task<string?> TryGetInstanceIdAsync(ICloudMetadataTransport transport, CancellationToken cancellationToken)
    {
        var response = await transport.SendAsync(new CloudMetadataRequest(
            "GET",
            "http://169.254.169.254/computeMetadata/v1/instance/id",
            new Dictionary<string, string> { ["Metadata-Flavor"] = "Google" }),
            cancellationToken).ConfigureAwait(false);
        if (response is null || response.StatusCode != 200) return null;
        if (!response.TryGetHeader("Metadata-Flavor", out var flavor) || !flavor.Equals("Google", StringComparison.OrdinalIgnoreCase)) return null;
        var id = response.Body.Trim();
        if (id.Length is < 1 or > 32) return null;
        foreach (var ch in id)
            if (!char.IsAsciiDigit(ch)) return null;
        return id;
    }
}
