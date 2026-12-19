using System.Globalization;  // CultureInfo、NumberStyles
using System.Net;  // IPAddress
using System.Text.Json;  // JsonDocument、JsonElement、JsonException、JsonValueKind
using ZincXManagerShared.Logging;  // Logger
using ZincXManagerShared.Security.NetGuard;  // IpAddressUtil、NetControlAuth
using SharedLogLevel = ZincXManagerShared.Logging.LogLevel;  // 共享日志等级

namespace ZincXManagerChat;

/// <summary>隔离回环控制端点，接收 ZXMS 签名的策略快照。</summary>
internal static class NetChatPolicyEndpoints
{
    private const string HealthPath = "/_net/health";
    private const string PolicyPath = "/_net/policy";
    private const int MaxBodyBytes = 1024 * 1024;

    /// <summary>将控制路径限定在独立回环端口；拒绝控制口上的聊天请求。</summary>
    internal static void Register(WebApplication app, int controlPort, string controlSecret, NetChatGuardState state,
        NetControlReplayCache? replayCache = null)
    {
        var cache = replayCache ?? new NetControlReplayCache();
        app.Use(next => async context =>
        {
            var path = context.Request.Path;
            if (context.Connection.LocalPort != controlPort)
            {
                if (path.StartsWithSegments("/_net", StringComparison.OrdinalIgnoreCase))
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                else
                    await next(context);
                return;
            }

            var address = IpAddressUtil.Normalize(context.Connection.RemoteIpAddress);
            if (address is not null && IPAddress.IsLoopback(address))
            {
                if (path.Value == HealthPath && HttpMethods.IsGet(context.Request.Method))
                {
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync("ok", context.RequestAborted);
                    return;
                }

                if (path.Value == PolicyPath && HttpMethods.IsPost(context.Request.Method))
                {
                    await ApplyPolicyAsync(context, controlSecret, state, cache);
                    return;
                }
            }
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        });
    }

    private static async Task ApplyPolicyAsync(HttpContext context, string controlSecret, NetChatGuardState state,
        NetControlReplayCache replayCache)
    {
        var request = context.Request;
        var timestamp = request.Headers[NetControlAuth.TimestampHeader];
        var signature = request.Headers[NetControlAuth.SignatureHeader];
        var nonceHeader = request.Headers[NetControlAuth.NonceHeader];
        if (nonceHeader.Count != 1 || nonceHeader[0] is not { } nonce || !NetControlAuth.IsValidNonce(nonce))
        {
            RejectUnauthorized(context, "随机数缺失或格式错误");
            return;
        }

        if (timestamp.Count != 1 || signature.Count != 1 || signature[0] is not { Length: 64 }
            || !long.TryParse(timestamp[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            RejectUnauthorized(context, "签名校验失败");
            return;
        }

        if (request.ContentLength > MaxBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        using var body = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var available = Math.Min(buffer.Length, MaxBodyBytes - (int)body.Length + 1);
            var count = await request.Body.ReadAsync(buffer.AsMemory(0, available), context.RequestAborted);
            if (count == 0) break;
            if (body.Length + count > MaxBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }
            body.Write(buffer, 0, count);
        }

        var payload = body.GetBuffer().AsMemory(0, (int)body.Length);
        if (!NetControlAuth.Verify(controlSecret, HttpMethods.Post, PolicyPath, seconds, nonce, payload.Span,
                signature[0], replayCache.GetCurrentUnixSeconds()))
        {
            RejectUnauthorized(context, "签名校验失败");
            return;
        }

        if (!replayCache.TryRemember(nonce, seconds))
        {
            RejectUnauthorized(context, "随机数重复、请求过期或缓存已满");
            return;
        }

        List<string> areas;
        List<string> blacklist;
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryReadStrings(root, "areas", out areas)
                || !TryReadStrings(root, "blacklist", out blacklist))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!state.ApplyPolicy(areas, blacklist, out var error))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(error, context.RequestAborted);
            return;
        }

        Logger.Log(SharedLogLevel.Info, "[NetGuard] 已应用 ZXMS 聊天连接策略。");
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("{\"ok\":true}", context.RequestAborted);
    }

    private static bool TryReadStrings(JsonElement root, string propertyName, out List<string> values)
    {
        values = [];
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } value) return false;
            values.Add(value);
        }
        return true;
    }

    private static void RejectUnauthorized(HttpContext context, string reason)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        Logger.Log(SharedLogLevel.Warning, $"[NetGuard] 拒绝策略更新，{reason}。");
    }
}
