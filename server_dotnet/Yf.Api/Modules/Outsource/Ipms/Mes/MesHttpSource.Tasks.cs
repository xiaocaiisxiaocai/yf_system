using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Yf.Api.Modules.Outsource.Ipms.Mes;

/// <summary>
/// 生产任务单-研发 and 功能规范书, read the way the IPMS pages read them (captured 2026-12-15):
/// the task list filters <c>workOrder IN (…)</c> and <c>processNode IN (研发-机构, 研发-电控)</c> in one request; the
/// specification dialog reads its header by <c>workId</c> and its items by <c>specificationId</c> + <c>workId</c>; its
/// 导出 button posts the <c>xd2-salesItem-funStaModel</c> template to <c>excelTemplate/exportWithData</c>.
/// </summary>
public sealed partial class MesHttpSource
{
    internal const string MechanicalProcess = "研发-机构";
    internal const string ElectricalProcess = "研发-电控";
    private const string TasksPath = "/xyj-twxd-mes/r/xdProductionTask/query";
    private const string SpecLabelPath = "/xyj-twxd-mes/r/xdSalesOrderItem/findFunStaBookOrderItemLabel?salesOrderItemId=";
    private const string SpecItemsPath = "/xyj-admin/r/sysFunStaBookVersionTitle/modelTitleOptionBodyQuery";
    private const string SpecExportPath = "/xyj-admin/excelTemplate/exportWithData";
    /// <summary>The 附件 item of a specification.</summary>
    private const string AttachmentTitleType = "5";
    private const int TaskPageSize = 500;
    private const int MaximumTaskPages = 20;
    /// <summary>Attachments come from a plain file server and may be large; they get far more time than a query.</summary>
    private static readonly TimeSpan AttachmentTimeout = TimeSpan.FromMinutes(10);
    private const string Malformed = "IPMS 返回了无法识别的数据";
    private const string IncompleteTasks = "IPMS 返回的任务单不完整";

    async Task<bool> IIpmsTaskSource.IsConfiguredAsync(CancellationToken ct) => (await settings.ConnectionAsync(ct)).Complete;

    public async Task<IReadOnlyList<IpmsProductionTask>> FetchProductionTasksAsync(IReadOnlyCollection<string> workOrderNos, CancellationToken ct)
    {
        var wanted = workOrderNos.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        var result = new List<IpmsProductionTask>();
        if (wanted.Length == 0) return result;
        for (var page = 1; page <= MaximumTaskPages; page++)
        {
            var body = new JsonObject
            {
                ["pageBean"] = new JsonObject { ["page"] = page, ["pageSize"] = TaskPageSize, ["showTotal"] = true, ["summary"] = new JsonArray() },
                ["queryComplaint"] = new JsonObject(),
                ["params"] = new JsonObject(),
                ["querys"] = new JsonArray { Query("workOrder", wanted), Query("processNode", MechanicalProcess, ElectricalProcess) },
                ["selfDate"] = new JsonObject(),
                ["sorter"] = new JsonArray(),
                ["countFlag"] = false,
                ["dataAuthority"] = false,
                ["permissionsGroup"] = false,
            };
            var (total, rows) = await QueryAsync(TasksPath, body, ParseTasks, ct);
            result.AddRange(rows);
            if (result.Count == total) return result;
            // A truncated page must not replace previously fetched tasks with an empty listing.
            if (rows.Count == 0 || result.Count > total) throw new IpmsUnavailableException(IncompleteTasks);
        }
        throw new IpmsUnavailableException(IncompleteTasks);
    }

    private static (int Total, IReadOnlyList<IpmsProductionTask> Rows) ParseTasks(HttpStatusCode status, string body)
    {
        var (total, rows) = Rows(status, body);
        var result = new List<IpmsProductionTask>(rows.Count);
        foreach (var row in rows)
        {
            var id = Text(row, "id");
            var no = Text(row, "workOrder");
            var process = Text(row, "processNode");
            if (id is null || no is null || process is null) throw new IpmsUnavailableException(Malformed);
            result.Add(new(id, no, process, Text(row, "chargeUser"), Text(row, "taskdetailsperson"),
                Text(row, "specificationId"), Text(row, "specification"), Text(row, "workId")));
        }
        return (total, result);
    }

    public async Task<IpmsSpecDetail> FetchSpecAsync(string specificationId, string workId, CancellationToken ct)
    {
        var label = await QueryAsync(SpecLabelPath + Uri.EscapeDataString(workId), null, ParseData, ct);
        var body = new JsonObject
        {
            ["pageBean"] = new JsonObject { ["page"] = 1, ["pageSize"] = 500, ["showTotal"] = true, ["summary"] = new JsonArray() },
            ["queryComplaint"] = new JsonObject(),
            ["params"] = new JsonObject(),
            ["querys"] = new JsonArray
            {
                new JsonObject
                {
                    ["hasInitValue"] = false, ["operation"] = "EQUAL", ["property"] = "modelVersionId", ["relation"] = "AND",
                    ["value"] = specificationId,
                },
            },
            ["selfDate"] = new JsonObject { ["businessId"] = workId },
            ["sorter"] = new JsonArray(),
            ["countFlag"] = false,
            ["dataAuthority"] = false,
            ["permissionsGroup"] = false,
        };
        var (rows, rawRows) = await QueryAsync(SpecItemsPath, body, (status, text) =>
        {
            var (total, parsed) = Rows(status, text);
            if (parsed.Count != total) throw new IpmsUnavailableException("IPMS 返回的规范书详情不完整");
            return (parsed, JsonSerializer.Serialize(parsed));
        }, ct);
        var attachments = new List<IpmsSpecAttachment>();
        foreach (var row in rows.Where(row => Text(row, "titleType") == AttachmentTitleType))
        {
            if (Text(row, "optionJson") is not { } option || !TryParse(option, out var parsed)
                || !parsed.TryGetProperty("body", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in entries.EnumerateArray())
            {
                // Each entry's modelBody is itself JSON: {"fileName": "...", "url": "http://host:port/yyyy/MM/dd/name"}.
                if (Text(entry, "modelBody") is not { } file || !TryParse(file, out var link)) continue;
                if (Text(link, "fileName") is { } name && Text(link, "url") is { } url) attachments.Add(new(name, url));
            }
        }
        var labelRoot = JsonDocument.Parse(label).RootElement;
        var approved = Text(labelRoot, "orderApplyState") == "3";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(label + "\n" + rawRows))).ToLowerInvariant();
        return new(label, approved, attachments, fingerprint);
    }

    public Task<IpmsDownload> DownloadSpecExportAsync(string specificationId, string workId, string labelJson, Stream destination,
        long maximumBytes, CancellationToken ct)
    {
        var body = ExportBody(specificationId, workId, labelJson);
        return WithSessionAsync(async (baseUrl, sessionToken, token) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + SpecExportPath) { Content = JsonContent.Create(body) };
            request.Headers.Add("token", sessionToken);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not null && type.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                // A JSON answer is an error (or a rejected token), never the file.
                var text = await response.Content.ReadAsStringAsync(token);
                if (IsAuthFailure(response.StatusCode, text)) return (true, default(IpmsDownload)!);
                throw new IpmsUnavailableException("IPMS 导出功能规范书失败");
            }
            if (response.StatusCode != HttpStatusCode.OK) throw new IpmsUnavailableException("IPMS 导出功能规范书失败");
            var length = await CopyLimitedAsync(response, destination, maximumBytes, token);
            return (false, new IpmsDownload(FileNameOf(response.Content.Headers.ContentDisposition), type, length));
        }, ct, exports);
    }

    public async Task<IpmsDownload> DownloadAttachmentAsync(string url, Stream destination, long maximumBytes, CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct);
        // The address comes from IPMS data: never let it point this server anywhere but the IPMS host itself.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https")
            || !Uri.TryCreate(connection.BaseUrl, UriKind.Absolute, out var ipms)
            || !string.Equals(target.Host, ipms.Host, StringComparison.OrdinalIgnoreCase))
            throw new IpmsUnavailableException("附件地址不在 IPMS 服务器上");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AttachmentTimeout);
        try
        {
            using var response = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new IpmsUnavailableException("IPMS 上已找不到该附件");
            if (response.StatusCode != HttpStatusCode.OK) throw new IpmsUnavailableException(Unavailable);
            var length = await CopyLimitedAsync(response, destination, maximumBytes, timeout.Token);
            return new(null, response.Content.Headers.ContentType?.MediaType, length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IpmsUnavailableException(Unavailable); }
        catch (HttpRequestException error) { throw new IpmsUnavailableException(Unavailable) { Diagnostic = IpmsUnavailableException.DiagnosticOf(error) }; }
    }

    public async Task<IpmsDownload> DownloadAttachmentPdfAsync(string url, Stream destination, long maximumBytes, CancellationToken ct)
    {
        var connection = await RequireConnectionAsync(ct);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https")
            || !Uri.TryCreate(connection.BaseUrl, UriKind.Absolute, out var ipms)
            || !string.Equals(target.Host, ipms.Host, StringComparison.OrdinalIgnoreCase))
            throw new IpmsUnavailableException("附件地址不在 IPMS 服务器上");
        var previewRoot = new UriBuilder(ipms.Scheme, ipms.Host, options.MesPreviewPort, "/preview/").Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AttachmentTimeout);
        try
        {
            // The IPMS page sends the plain address, base64 encoded; the answer is a page naming the converted PDF.
            var request = new Uri(previewRoot, "onlinePreview?url=" + Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(url))));
            var page = await http.GetStringAsync(request, timeout.Token);
            var match = PreviewPdf().Match(page);
            if (!match.Success)
            {
                var reason = PreviewReason().Match(page) is { Success: true } found ? Regex.Replace(found.Groups[1].Value, "<[^>]+>|\\s+", " ").Trim() : null;
                throw new IpmsUnavailableException(string.IsNullOrEmpty(reason) ? "IPMS 预览服务无法转换该文件" : $"IPMS 预览服务无法转换该文件：{reason}");
            }
            // Only a PDF the preview service itself serves is fetched.
            if (!Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var pdf)
                || !string.Equals(pdf.Host, ipms.Host, StringComparison.OrdinalIgnoreCase) || pdf.Port != previewRoot.Port)
                throw new IpmsUnavailableException("IPMS 预览服务返回了无法识别的结果");
            using var response = await http.GetAsync(pdf, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode != HttpStatusCode.OK) throw new IpmsUnavailableException("IPMS 预览服务没有生成 PDF");
            var length = await CopyLimitedAsync(response, destination, maximumBytes, timeout.Token);
            return new(null, "application/pdf", length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IpmsUnavailableException(Unavailable); }
        catch (HttpRequestException error) { throw new IpmsUnavailableException(Unavailable) { Diagnostic = IpmsUnavailableException.DiagnosticOf(error) }; }
    }

    [GeneratedRegex(@"var url = '([^']+\.pdf)'")]
    private static partial Regex PreviewPdf();

    [GeneratedRegex(@"<span>(.*?)</span>", RegexOptions.Singleline)]
    private static partial Regex PreviewReason();

    /// <summary>The body the dialog's 导出 button sends (configureTemplateImpl → exportgetParams).</summary>
    internal static JsonObject ExportBody(string specificationId, string workId, string labelJson)
    {
        var label = JsonNode.Parse(labelJson) as JsonObject ?? new JsonObject();
        JsonNode? Value(string name) => label.TryGetPropertyValue(name, out var value) ? value?.DeepClone() : null;
        JsonObject Variable(string field, JsonNode? value) => new() { ["fieldName"] = field, ["value"] = value };
        var applyId = Value("applyId")?.ToString();
        return new JsonObject
        {
            ["excelTemplateCode"] = "xd2-salesItem-funStaModel",
            ["excelTemplateId"] = "897756826324434944",
            ["params"] = new JsonObject
            {
                ["ExportFunStaBookVO"] = new JsonArray
                {
                    new JsonObject { ["fieldName"] = "modelVersionId", ["value"] = specificationId },
                    new JsonObject { ["fieldName"] = "businessId", ["value"] = workId },
                },
                ["XyjTaskHistory"] = new JsonArray
                {
                    new JsonObject { ["fieldName"] = "processId", ["value"] = string.IsNullOrEmpty(applyId) ? "0" : applyId },
                },
            },
            ["variables"] = new JsonArray
            {
                Variable("deviceModels", Value("deviceModels")),
                Variable("deviceName", Value("deviceName")),
                Variable("workCommandCode", Value("workCommandCode")),
                Variable("itemNum", Value("item")),
                Variable("deviceNum", Value("deviceNum")),
                Variable("deliveryDate", Value("deliveryDate")),
                Variable("actualCustomerShortName", Value("actualCustomerShortName")),
                Variable("manufacturingProcess", Value("manufacturingProcess")),
                Variable("actualFactory", ""),
                Variable("contactName", Value("orderContactName")),
                Variable("memo", ""),
                Variable("salesmanName", Value("salesmanName")),
                Variable("actualCustomerName", Value("actualCustomerName")),
                Variable("createTime", Value("orderCreateTime")),
            },
            // An approved specification exports as the signed PDF, otherwise as a workbook.
            ["exportType"] = Value("orderApplyState")?.ToString() == "3" ? "2" : "1",
            ["onePage"] = false,
        };
    }

    private static async Task<long> CopyLimitedAsync(HttpResponseMessage response, Stream destination, long maximumBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is > 0 and var declared && declared > maximumBytes) throw TooLarge(maximumBytes);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maximumBytes) throw TooLarge(maximumBytes);
            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return total;
    }

    private static IpmsUnavailableException TooLarge(long maximumBytes) =>
        new($"文件超过 {maximumBytes / 1024 / 1024} MB，无法读取");

    internal static string? FileNameOf(ContentDispositionHeaderValue? disposition)
    {
        var name = disposition?.FileNameStar ?? disposition?.FileName;
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim().Trim('"');
        try { name = Uri.UnescapeDataString(name); } catch (UriFormatException) { /* keep the raw name */ }
        name = Path.GetFileName(name.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static JsonElement ResponseData(HttpStatusCode status, string body)
    {
        if (status != HttpStatusCode.OK || !TryParse(body, out var root)) throw new IpmsUnavailableException(Malformed);
        var code = Code(root);
        // Some IPMS business errors arrive with HTTP 200. Keep only the numeric code.
        if (code == -1) throw new IpmsUnavailableException(Malformed);
        if (code != 200) throw new IpmsUnavailableException($"IPMS 请求失败（业务代码 {code}）");
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new IpmsUnavailableException(Malformed);
        return data;
    }

    private static string ParseData(HttpStatusCode status, string body) => ResponseData(status, body).GetRawText();

    private static (int Total, IReadOnlyList<JsonElement> Rows) Rows(HttpStatusCode status, string body)
    {
        var data = ResponseData(status, body);
        if (!data.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("total", out var totalValue) || !TryInt(totalValue, out var total) || total < 0)
            throw new IpmsUnavailableException(Malformed);
        return (total, rows.EnumerateArray().ToArray());
    }

    private static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;
}
