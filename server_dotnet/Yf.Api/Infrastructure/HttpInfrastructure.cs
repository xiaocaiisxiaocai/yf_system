using MySqlConnector;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Text.Json;
using System.Globalization;

namespace Yf.Api.Infrastructure;

public static class ClientIp
{
    public static string Resolve(HttpContext context, AppOptions options)
    {
        var remote = context.Connection.RemoteIpAddress;
        var peer = remote?.ToString() ?? "unknown";
        if (!options.TrustLoopbackProxy || remote is null || !IPAddress.IsLoopback(remote)) return peer;
        var raw = context.Request.Headers["X-Forwarded-For"].ToString();
        return IsCanonical(raw) ? raw : peer;
    }

    /// <summary>A trusted proxy connected without saying who the client is, so the address from
    /// <see cref="Resolve"/> is the proxy itself and proves nothing about which network the caller is on.</summary>
    public static bool IsForwardingUnknown(HttpContext context, AppOptions options) =>
        options.TrustLoopbackProxy && context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote)
        && !IsCanonical(context.Request.Headers["X-Forwarded-For"].ToString());

    private static bool IsCanonical(string raw) =>
        IPAddress.TryParse(raw, out var forwarded) && forwarded.ToString() == raw;
}

/// <summary>The body of every error response. RequestId is present only for unexpected (500) errors.</summary>
public sealed record ApiErrorResponse(
    int Code,
    string Message,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? RequestId = null);

public sealed class ApiErrorMiddleware(RequestDelegate next, ILogger<ApiErrorMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try { await next(context); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            var error = exception switch
            {
                ApiException api => api,
                JsonException => ApiException.BadRequest("请求格式不正确"),
                BadHttpRequestException bad => new ApiException(bad.StatusCode, 40001, "请求格式不正确"),
                IOException io when (io.HResult & 0xffff) is 0x70 or 0x27 =>
                    new ApiException(StatusCodes.Status507InsufficientStorage, 50701, "存储空间不足，请联系管理员"),
                MySqlException sql when sql.Number == 1062 => ApiException.Conflict("数据已存在，请刷新后重试"),
                DbUpdateException { InnerException: MySqlException { Number: 1062 } } => ApiException.Conflict("数据已存在，请刷新后重试"),
                // A row this write points at was deleted by a concurrent request (a read receipt against a deleted project).
                MySqlException { Number: 1452 } or DbUpdateException { InnerException: MySqlException { Number: 1452 } }
                    => ApiException.Conflict("相关内容已被删除或变更，请刷新后重试"),
                // InnoDB rolled the statement or transaction back; nothing was committed and a retry is safe.
                MySqlException { Number: 1205 or 1213 } or DbUpdateException { InnerException: MySqlException { Number: 1205 or 1213 } }
                    or InvalidOperationException { InnerException: MySqlException { Number: 1205 or 1213 } } => ApiException.Busy(),
                _ => new ApiException(500, 50000, "服务器内部错误")
            };
            context.Response.StatusCode = error.Status;
            if (error.Status == 500)
            {
                // Log the full exception (message and inner exceptions) server-side. The path is logged
                // without its query string, which may carry the realtime hub's access_token.
                logger.LogError(exception, "Request {TraceId} {Method} {Path} failed; database code {DatabaseCode}",
                    context.TraceIdentifier, context.Request.Method, context.Request.Path.Value,
                    (exception as MySqlException)?.Number);
                // The request id matches the log entry above and the requestId in audit records, so a
                // user can report it without the response exposing any internal detail.
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorResponse(error.Code, error.Message, context.TraceIdentifier), context.RequestAborted);
                return;
            }
            // The client gets the friendly message only; the failure it stands for would otherwise be lost.
            if (exception is ApiException { InnerException: { } cause })
                logger.LogWarning(cause, "Request {TraceId} {Method} {Path} was answered {Status}: {Message}",
                    context.TraceIdentifier, context.Request.Method, context.Request.Path.Value, error.Status, error.Message);
            await context.Response.WriteAsJsonAsync(new ApiErrorResponse(error.Code, error.Message), context.RequestAborted);
        }
    }
}

public static class QueryValues
{
    /// <summary>Escape character for patterns built by <see cref="ContainsPattern"/>; pass it to EF.Functions.Like.</summary>
    public const string LikeEscape = @"\";

    /// <summary>A LIKE pattern that matches <paramref name="term"/> literally, so user input such as "50%" or "a_b" is not treated as wildcards.</summary>
    public static string ContainsPattern(string term) =>
        "%" + term.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";

    public static ulong? OptionalUInt64(HttpRequest request, string name) => OptionalUInt64(request.Query, name);

    public static ulong? OptionalUInt64(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out var values)) return null;
        if (values.Count != 1 || !ulong.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            throw ApiException.BadRequest("请求参数错误: " + name);
        return value;
    }

    /// <summary>An optional ISO-8601 instant (UTC when it carries no offset); an empty value means "not supplied".</summary>
    public static DateTime? OptionalInstant(HttpRequest request, string name)
    {
        if (!request.Query.TryGetValue(name, out var values)) return null;
        if (values.Count != 1) throw ApiException.BadRequest("请求参数错误: " + name);
        if (values[0]!.Length == 0) return null;
        if (!DateTime.TryParse(values[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var value))
            throw ApiException.BadRequest("请求参数错误: " + name);
        return DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    public const uint DefaultPageSize = 100;
    private const uint MaximumPageSize = 500;

    public static (ulong Page, uint Size, ulong Offset) Page(HttpRequest request) => Page(request.Query);

    public static (ulong Page, uint Size, ulong Offset) Page(IQueryCollection query)
    {
        var p = OptionalUInt64(query, "page") ?? 1;
        var requestedSize = OptionalUInt64(query, "pageSize");
        if (requestedSize > uint.MaxValue) throw ApiException.BadRequest("请求参数错误: pageSize");
        return NormalizePage(p, requestedSize);
    }

    internal static (ulong Page, uint Size, ulong Offset) NormalizePage(ulong page, ulong? requestedSize)
    {
        var size = (uint)Math.Clamp(requestedSize ?? DefaultPageSize, 1UL, MaximumPageSize);
        var actualPage = Math.Clamp(page, 1UL, ulong.MaxValue / size);
        return (actualPage, size, (actualPage - 1) * size);
    }
}
