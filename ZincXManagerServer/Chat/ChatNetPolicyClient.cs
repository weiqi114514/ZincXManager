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
    private readonly TimeSpan _initialRetryDelay;
    private readonly TimeSpan _maxRetryDelay;
    private readonly TimeSpan _requestTimeout;
    private readonly Task _worker;
    private int _disposed;

    private enum SendOutcome { Success, Retryable, Permanent }

    private readonly record struct SendResult(SendOutcome Outcome, string Detail = "", HttpStatusCode? StatusCode = null);

    /// <summary>启动后台推送队列。</summary>
    internal ChatNetPolicyClient(int port, string secret, Func<NetPolicySnapshot> getLatest)
        : this(port, secret, getLatest, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2))
    {
    }

    /// <summary>按指定退避和请求超时启动后台推送队列。</summary>
    internal ChatNetPolicyClient(int port, string secret, Func<NetPolicySnapshot> getLatest,
        TimeSpan initialRetryDelay, TimeSpan maxRetryDelay, TimeSpan requestTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initialRetryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRetryDelay, initialRetryDelay);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRetryDelay, TimeSpan.FromMilliseconds(uint.MaxValue - 1));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requestTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(requestTimeout, TimeSpan.FromMilliseconds(int.MaxValue));

        _secret = secret;
        _endpoint = new UriBuilder("http", "127.0.0.1", port, PolicyPath).Uri;
        _getLatest = getLatest;
        _initialRetryDelay = initialRetryDelay;
        _maxRetryDelay = maxRetryDelay;
        _requestTimeout = requestTimeout;
        _worker = Task.Run(SendPendingAsync);
    }

    /// <summary>等待后台推送队列退出。</summary>
    internal Task Completion => _worker;

    /// <summary>排队推送快照，尚未发送的旧快照可以被覆盖。</summary>
    internal void Push(NetPolicySnapshot snapshot) => _pending.Writer.TryWrite(snapshot);

    private async Task SendPendingAsync()
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = _requestTimeout,
        };
        var cancellation = _stop.Token;
        NetPolicySnapshot? settled = null;
        var retryDelay = _initialRetryDelay;
        SendResult? lastFailure = null;
        try
        {
            while (await _pending.Reader.WaitToReadAsync(cancellation))
            {
                // 通知只负责唤醒；守卫为每次变更发布新的不可变快照。
                _pending.Reader.TryRead(out _);
                var snapshot = _getLatest();
                if (ReferenceEquals(snapshot, settled)) continue;

                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var result = await SendPolicyAsync(client, snapshot, cancellation);
                    var delay = retryDelay;
                    switch (result.Outcome)
                    {
                        case SendOutcome.Success:
                            if (lastFailure.HasValue) Logger.Log(LogLevel.Info, "[网络] 聊天策略推送已恢复。");
                            lastFailure = null;
                            retryDelay = _initialRetryDelay;
                            settled = snapshot;
                            break;
                        case SendOutcome.Retryable:
                            if (lastFailure?.Outcome != SendOutcome.Retryable)
                                Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送失败（{result.Detail}），重试中。");
                            lastFailure = result;
                            retryDelay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _maxRetryDelay.Ticks));
                            break;
                        case SendOutcome.Permanent:
                            var checkSecret = IsAuthorizationFailure(result.StatusCode);
                            if (lastFailure?.Outcome != SendOutcome.Permanent ||
                                checkSecret != IsAuthorizationFailure(lastFailure?.StatusCode))
                            {
                                var action = checkSecret ? "核对控制口密钥后重启。" : "策略变更后再推送。";
                                Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送失败（{result.Detail}），{action}");
                            }
                            lastFailure = result;
                            settled = snapshot;
                            break;
                    }

                    _pending.Reader.TryRead(out _);
                    var latest = _getLatest();
                    if (!ReferenceEquals(latest, snapshot))
                    {
                        snapshot = latest;
                        continue;
                    }

                    if (result.Outcome != SendOutcome.Retryable) break;
                    await WaitForRetryAsync(snapshot, delay, cancellation);
                    snapshot = _getLatest();
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[网络] 聊天策略推送线程异常退出：{ex.GetType().Name}");
        }
    }

    private static bool IsAuthorizationFailure(HttpStatusCode? statusCode)
        => statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;

    private async Task WaitForRetryAsync(NetPolicySnapshot attempted, TimeSpan delay, CancellationToken cancellation)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        wait.CancelAfter(delay);
        try
        {
            while (ReferenceEquals(_getLatest(), attempted) && await _pending.Reader.WaitToReadAsync(wait.Token))
                _pending.Reader.TryRead(out _);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && wait.IsCancellationRequested)
        {
            // 退避到期后重读策略，使用新随机数重签请求。
        }
    }

    private async Task<SendResult> SendPolicyAsync(HttpClient client, NetPolicySnapshot snapshot, CancellationToken cancellation)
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
            var nonce = NetControlAuth.CreateNonce();
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = new ByteArrayContent(buffer.WrittenMemory.ToArray()),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add(NetControlAuth.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add(NetControlAuth.NonceHeader, nonce);
            request.Headers.Add(NetControlAuth.SignatureHeader,
                NetControlAuth.Sign(_secret, HttpMethod.Post.Method, PolicyPath, timestamp, nonce, buffer.WrittenSpan));
            cancellation.ThrowIfCancellationRequested();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if (response.StatusCode == HttpStatusCode.OK) return new(SendOutcome.Success);

            var status = (int)response.StatusCode;
            return new(status is 408 or 429 or (>= 500 and <= 599) ? SendOutcome.Retryable : SendOutcome.Permanent,
                $"HTTP {status}", response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(SendOutcome.Retryable, "请求超时");
        }
        catch (HttpRequestException ex)
        {
            return new(SendOutcome.Retryable, ex.HttpRequestError.ToString());
        }
        catch (Exception ex)
        {
            return new(SendOutcome.Permanent, ex.GetType().Name);
        }
    }

    /// <summary>停止接收快照，取消未完成的推送。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _ = StopAsync();
        _pending.Writer.TryComplete();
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
