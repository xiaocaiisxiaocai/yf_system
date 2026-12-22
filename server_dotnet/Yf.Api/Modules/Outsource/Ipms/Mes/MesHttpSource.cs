using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yf.Api.Modules.Outsource.Ipms.Mes;

/// <summary>
/// Reads the 迅得二期 IPMS MES monitoring list over HTTP: logs in with the configured account, keeps the token in memory,
/// and logs in again once when MES rejects it. Messages and exceptions never carry the account, password or token.
/// The login response shape (<c>data.token</c>) and the "not logged in" signals (HTTP 401/403 or JSON code 401/403)
/// are assumptions to confirm against the real system; see the plan's Task 6.
/// </summary>
public sealed partial class MesHttpSource(HttpClient http, IpmsOptions options, IMesSettings settings, TimeSpan? pageTimeoutOverride = null)
    : IMesSource, IIpmsTaskSource
{
    private const string LoginPath = "/xyj-admin/r/login";
    private const string DataPath = "/xyj-twxd-mes/r/xdSalesOrder/queryByMesMonitor";
    /// <summary>业务中心 → 工单查询 (sales order items): the only place IPMS exposes the customer short name.</summary>
    private const string CustomersPath = "/xyj-twxd-mes/r/xdSalesOrderItem/querySalesOrderItems";
    private const string Unavailable = "IPMS 暂时无法连接，请稍后再试";
    private const string NoAddress = "IPMS 地址尚未设定";
    private const string NoAccount = "IPMS 账号或密码尚未设定";

    // The gate guards the shared token only. Requests run side by side: a specification export takes IPMS 15–20 s and must not
    // hold up the listing queries of a sync (or each other without limit), and exports have slots of their own so one is always
    // free for a person who opens a specification while the background is generating others.
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim queries = new(6, 6);
    private readonly SemaphoreSlim exports = new(2, 2);
    private string? token;
    /// <summary>The connection <see cref="token"/> belongs to; another address, account or password means another session.</summary>
    private MesConnection? session;

    public Task<MesPage> FetchPageAsync(int page, int pageSize, CancellationToken ct) =>
        QueryAsync(DataPath, DataBody(page, pageSize), Parse, ct);

    public Task<MesCustomerPage> FetchCustomersPageAsync(int page, int pageSize, CancellationToken ct) =>
        QueryAsync(CustomersPath, PageBody(page, pageSize), ParseCustomers, ct);

    /// <summary>
    /// Waits before a query is sent again after its connection failed (refused, reset or closed half way). Kept short: when
    /// IPMS is really down, every work order of the running batch still waits this long before it is reported.
    /// </summary>
    private static readonly TimeSpan[] ReconnectDelays = [TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(2)];

    /// <summary>
    /// Posts one query with the shared session, logging in again once when IPMS rejects the token. Queries only read, so one
    /// whose connection failed is sent again; an answer from IPMS (an HTTP or business error, no match) and a timeout are not.
    /// </summary>
    private Task<T> QueryAsync<T>(string path, JsonNode? body, Func<HttpStatusCode, string, T> parse, CancellationToken ct) =>
        WithSessionAsync<T>(async (baseUrl, sessionToken, token) =>
        {
            var (status, text) = await PostAsync(baseUrl, path, body, sessionToken, token);
            if (IsAuthFailure(status, text)) return (true, default!);
            if (status != HttpStatusCode.OK) throw new IpmsUnavailableException($"IPMS 请求失败（HTTP {(int)status}）");
            return (false, parse(status, text));
        }, ct, reconnect: true);

    /// <summary>
    /// Runs <paramref name="call"/> with the shared session under the per-page timeout; a call reporting an authentication
    /// failure is retried once after logging in again.
    /// </summary>
    private async Task<T> WithSessionAsync<T>(Func<string, string, CancellationToken, Task<(bool AuthFailed, T Value)>> call, CancellationToken ct,
        SemaphoreSlim? slots = null, bool reconnect = false)
    {
        await (slots ??= queries).WaitAsync(ct);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(pageTimeoutOverride ?? TimeSpan.FromSeconds(options.MesPageTimeoutSeconds));
            try
            {
                // All tries share the one timeout, so reconnecting never makes a call last longer than it may.
                for (var (rejected, dropped) = (0, 0); rejected < 2;)
                {
                    try
                    {
                        var (baseUrl, sessionToken) = await EnsureSessionAsync(timeout.Token);
                        var (authFailed, value) = await call(baseUrl, sessionToken, timeout.Token);
                        if (!authFailed) return value;
                        await ForgetAsync(sessionToken, timeout.Token); // expired or kicked: log in again once
                        rejected++;
                    }
                    catch (HttpRequestException) when (reconnect && dropped < ReconnectDelays.Length)
                    {
                        await Task.Delay(ReconnectDelays[dropped++], timeout.Token);
                    }
                }
                throw new IpmsUnavailableException("IPMS 登录后仍被拒绝，请检查账号权限");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IpmsUnavailableException("IPMS 请求超时");
            }
            catch (HttpRequestException error)
            {
                throw new IpmsUnavailableException(Unavailable) { Diagnostic = IpmsUnavailableException.DiagnosticOf(error) };
            }
        }
        finally { slots.Release(); }
    }

    /// <summary>The shared token, logging in first when there is none. The gate covers only this state, never a request.</summary>
    private async Task<(string BaseUrl, string Token)> EnsureSessionAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var connection = await RequireConnectionAsync(ct);
            if (connection != session) { token = null; session = connection; }
            token ??= await LoginAsync(connection, ct);
            return (connection.BaseUrl!, token);
        }
        finally { gate.Release(); }
    }

    /// <summary>Drops the token a call was rejected with, unless a concurrent call already replaced it.</summary>
    private async Task ForgetAsync(string rejected, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { if (token == rejected) token = null; }
        finally { gate.Release(); }
    }

    private async Task<MesConnection> RequireConnectionAsync(CancellationToken ct)
    {
        var connection = await settings.ConnectionAsync(ct);
        if (string.IsNullOrWhiteSpace(connection.BaseUrl)) throw new IpmsUnavailableException(NoAddress);
        if (!connection.Complete) throw new IpmsUnavailableException(NoAccount);
        return connection;
    }

    public async Task<MesTestResult> TestAsync(MesConnection connection, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        MesTestResult Failed(string message) => new(false, message, null, (int)started.ElapsedMilliseconds);
        if (string.IsNullOrWhiteSpace(connection.BaseUrl)) return Failed(NoAddress);
        if (!connection.Complete) return Failed(NoAccount);
        var url = connection.BaseUrl.Trim();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(pageTimeoutOverride ?? TimeSpan.FromSeconds(options.MesPageTimeoutSeconds));
        try
        {
            var testToken = await LoginAsync(connection with { BaseUrl = url }, timeout.Token, testingSettings: true);
            var (status, body) = await PostAsync(url, DataPath, DataBody(1, 1), testToken, timeout.Token);
            if (IsAuthFailure(status, body)) return Failed("IPMS 登录后仍被拒绝，请检查账号的 MES 模块权限");
            var page = Parse(status, body);
            return new(true, $"连接成功，IPMS MES 监控共 {page.Total} 笔", page.Total, (int)started.ElapsedMilliseconds);
        }
        catch (IpmsUnavailableException unavailable) { return Failed(unavailable.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Failed(Unavailable); }
        catch (HttpRequestException) { return Failed(Unavailable); }
    }

    private async Task<string> LoginAsync(MesConnection connection, CancellationToken ct, bool testingSettings = false)
    {
        var body = new JsonObject
        {
            ["account"] = connection.Account, ["password"] = connection.Password, ["captcha"] = "",
            ["usertype"] = 0, ["yzmState"] = 0, ["suffix"] = "",
        };
        var (status, text) = await PostAsync(connection.BaseUrl!, LoginPath, body, null, ct);
        if (!testingSettings && status != HttpStatusCode.OK)
            throw new IpmsUnavailableException($"IPMS 登录失败（HTTP {(int)status}）");
        if (!TryParse(text, out var root))
        {
            if (!testingSettings) throw new IpmsUnavailableException("IPMS 登录接口返回了无法识别的数据");
            throw new IpmsUnavailableException($"IPMS 登录接口没有回应（HTTP {(int)status}），请确认地址是接口地址（如 http://主机:6001）");
        }
        // The IPMS web client reads data.token.token; a plain data.token string is accepted as well.
        if (status == HttpStatusCode.OK && Code(root) == 200 && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("token", out var token))
        {
            var value = token.ValueKind == JsonValueKind.Object && token.TryGetProperty("token", out var inner) ? inner : token;
            if (value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString())) return value.GetString()!;
        }
        // A sync failure is visible to list readers. Never persist upstream login text there.
        if (!testingSettings) throw new IpmsUnavailableException("IPMS 登录失败，请检查账号和密码");
        // Only the interactive connection test shows a redacted diagnostic.
        var reason = root.TryGetProperty("msg", out var msg) && msg.ValueKind == JsonValueKind.String ? msg.GetString()?.Trim() : null;
        if (!string.IsNullOrEmpty(reason) && !string.IsNullOrEmpty(connection.Password)) reason = reason.Replace(connection.Password, "***", StringComparison.Ordinal);
        throw new IpmsUnavailableException(string.IsNullOrEmpty(reason) ? "IPMS 登录失败，请检查账号和密码"
            : $"IPMS 登录失败：{(reason.Length > 100 ? reason[..100] : reason)}");
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(string baseUrl, string path, JsonNode? body, string? tokenValue, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + path) { Content = JsonContent.Create(body) };
        if (tokenValue is not null) request.Headers.Add("token", tokenValue);
        using var response = await http.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>The 工单查询 list as its page sends it: no filters, so every work order.</summary>
    private static JsonObject PageBody(int page, int pageSize) => new()
    {
        ["pageBean"] = new JsonObject { ["page"] = page, ["pageSize"] = pageSize, ["showTotal"] = true, ["summary"] = new JsonArray() },
        ["queryComplaint"] = new JsonObject(),
        ["params"] = new JsonObject(),
        ["querys"] = new JsonArray(),
        ["selfDate"] = new JsonObject(),
        ["sorter"] = new JsonArray(),
        ["countFlag"] = false,
        ["dataAuthority"] = false,
        ["permissionsGroup"] = false,
    };

    private static JsonObject DataBody(int page, int pageSize) => new()
    {
        ["pageBean"] = new JsonObject { ["page"] = page, ["pageSize"] = pageSize, ["showTotal"] = true, ["summary"] = new JsonArray() },
        ["queryComplaint"] = new JsonObject(),
        ["params"] = new JsonObject(),
        ["querys"] = new JsonArray
        {
            // No outMachineStatus filter: both 未出机 and 已出机 work orders are mirrored.
            Query("productionStatus", "1", "2", "0"),
        },
        ["selfDate"] = new JsonObject(),
        ["sorter"] = new JsonArray(),
        ["countFlag"] = false,
        ["dataAuthority"] = false,
        ["permissionsGroup"] = false,
    };

    private static JsonObject Query(string property, params string[] values) => new()
    {
        ["hasInitValue"] = false, ["operation"] = "IN", ["property"] = property, ["relation"] = "AND",
        ["value"] = new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
    };

    private static bool IsAuthFailure(HttpStatusCode status, string body) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        || (TryParse(body, out var root) && Code(root) is 401 or 403);

    private static MesPage Parse(HttpStatusCode status, string body)
    {
        if (status != HttpStatusCode.OK || !TryParse(body, out var root) || Code(root) != 200
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("total", out var totalValue) || !TryInt(totalValue, out var total))
            throw new IpmsUnavailableException("IPMS 返回了无法识别的数据");
        var result = new List<MesRow>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var no = row.ValueKind == JsonValueKind.Object && row.TryGetProperty("workOrder", out var w)
                ? w.ValueKind switch { JsonValueKind.String => w.GetString(), JsonValueKind.Number => w.GetRawText(), _ => null }
                : null;
            if (string.IsNullOrWhiteSpace(no)) throw new IpmsUnavailableException("IPMS 返回了无法识别的数据");
            result.Add(new(no.Trim(), row.GetRawText()));
        }
        return new(total, result);
    }

    private static MesCustomerPage ParseCustomers(HttpStatusCode status, string body)
    {
        if (status != HttpStatusCode.OK || !TryParse(body, out var root) || Code(root) != 200
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("total", out var totalValue) || !TryInt(totalValue, out var total))
            throw new IpmsUnavailableException("IPMS 返回了无法识别的数据");
        static string? Text(JsonElement row, string name) =>
            row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        return new(total, rows.EnumerateArray().Select(row => new MesCustomerRow(Text(row, "customerName"), Text(row, "customerShortName"))).ToArray());
    }

    private static bool TryParse(string text, out JsonElement root)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            root = doc.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            root = default;
            return false;
        }
    }

    private static int Code(JsonElement root) =>
        root.TryGetProperty("code", out var code) && TryInt(code, out var value) ? value : -1;

    private static bool TryInt(JsonElement value, out int result)
    {
        result = 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out result),
            JsonValueKind.String => int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out result),
            _ => false,
        };
    }
}
