using System;  // IDisposable、DateTimeOffset、TimeSpan、Func
using System.Globalization;  // CultureInfo
using System.Net;  // HttpStatusCode
using System.Net.Http;  // HttpClient、HttpRequestMessage、ByteArrayContent、SocketsHttpHandler
using System.Net.Http.Headers;  // MediaTypeHeaderValue
using System.Text.Json;  // Utf8JsonWriter
using System.Buffers;  // ArrayBufferWriter
using System.Threading;  // CancellationTokenSource、CancellationToken、Interlocked
using System.Threading.Channels;  // Channel、BoundedChannelOptions
using System.Threading.Tasks;  // Task
using ZincXManagerShared.Logging;  // Logger、LogLevel
using ZincXManagerShared.Security.NetGuard;  // NetControlAuth、NetPolicySnapshot

namespace ZincXManagerServer.Chat;

/// <summary>串行向本机聊天宿主推送完整网络策略。</summary>
internal sealed class ChatNetPolicyClient : IDisposable
{
    private const string PolicyPath = "/_net/policy";
    private readonly Channel<NetPolicySnapshot> _pending = Channel.CreateBounded<NetPolicySnapshot>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest,
        AllowSynchronousContinuations = false,
    });
    private readonly CancellationTokenSource _stop = new();
    private readonly string _secret;
    private readonly Uri _endpoint;
    private readonly Func<NetPolicySnapshot> _getLatest;
    private readonly Task _worker;
    private int _disposed;

    /// <summary>启动后台推送队列。</summary>
    internal ChatNetPolicyClient(int port, string secret, Func<NetPolicySnapshot> getLatest)
    {
        _secret = secret;
        _endpoint = new UriBuilder("http", "127.0.0.1", port, PolicyPath).Uri;
        _getLatest = getLatest;
        _worker = Task.Run(SendPendingAsync);
    }

    /// <summary>排队推送快照，尚未发送的旧快照可以被覆盖。</summary>
    internal void Push(NetPolicySnapshot snapshot) => _pending.Writer.TryWrite(snapshot);

    private async Task SendPendingAsync()
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(2),
        };
        var cancellation = _stop.Token;
        try
        {
            await foreach (var queued in _pending.Reader.ReadAllAsync(cancellation))
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    // 启动补推和重复封禁可能与守卫的事件交错，以发送时的策略为准。
                    var latest = _getLatest();
                    await SendPolicyAsync(client, ReferenceEquals(latest, queued) ? queued : latest, cancellation);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送异常：{ex.GetType().Name}，名单变更后重试");
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    private async Task SendPolicyAsync(HttpClient client, NetPolicySnapshot snapshot, CancellationToken cancellation)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteStartArray("areas");
                foreach (var area in snapshot.Areas) json.WriteStringValue(area);
                json.WriteEndArray();
                json.WriteStartArray("blacklist");
                foreach (var address in snapshot.Blacklist) json.WriteStringValue(address);
                json.WriteEndArray();
                json.WriteEndObject();
            }

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new ByteArrayContent(buffer.WrittenMemory.ToArray()),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-ZXM-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("X-ZXM-Signature", NetControlAuth.Sign(_secret, "POST", PolicyPath, timestamp, buffer.WrittenSpan));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                Logger.Log(LogLevel.Error, "[网络] 聊天策略推送失败：HTTP 401，请核对 chatsecret");
            else if (response.StatusCode != HttpStatusCode.OK)
                Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送失败：HTTP {(int)response.StatusCode}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            Logger.Log(LogLevel.Error, "[网络] 聊天策略推送超时：2 秒内未收到响应，名单变更后重试");
        }
        catch (HttpRequestException ex)
        {
            Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送失败：{ex.HttpRequestError}");
        }
    }

    /// <summary>停止接收快照，取消未完成的推送。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _pending.Writer.TryComplete();
        _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try
        {
            await _stop.CancelAsync();
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[网络] 取消聊天策略推送失败：{ex.GetType().Name}");
        }

        try
        {
            await _worker;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送线程异常退出：{ex.GetType().Name}");
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
