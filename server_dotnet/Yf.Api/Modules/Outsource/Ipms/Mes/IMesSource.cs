namespace Yf.Api.Modules.Outsource.Ipms.Mes;

/// <summary>One MES monitoring row: the work-order number plus the row exactly as MES returned it.</summary>
public sealed record MesRow(string WorkOrderNo, string RawJson);

/// <summary>One page of the MES monitoring list; <see cref="Total"/> is MES's count over all pages.</summary>
public sealed record MesPage(int Total, IReadOnlyList<MesRow> Rows);

/// <summary>Customer full and short name of one row of the IPMS 工单查询 list (sales order items).</summary>
public sealed record MesCustomerRow(string? CustomerName, string? CustomerShortName);

/// <summary>One page of the 工单查询 list reduced to its customer names; <see cref="Total"/> counts all rows.</summary>
public sealed record MesCustomerPage(int Total, IReadOnlyList<MesCustomerRow> Rows);

/// <summary>Outcome of a connection test: nothing was written, and <see cref="Message"/> never carries credentials.</summary>
public sealed record MesTestResult(bool Ok, string Message, int? Total, int ElapsedMs);

/// <summary>
/// How to reach the IPMS MES module right now: values saved on the settings page win over <c>App:Ipms</c>.
/// <see cref="Password"/> is a secret: never logged, stored only encrypted, never returned by the API.
/// </summary>
public sealed record MesConnection(string? BaseUrl, string Account, string Password)
{
    public bool Complete => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Account) && !string.IsNullOrEmpty(Password);

    /// <summary>Never prints the account or password (the generated record text would).</summary>
    public override string ToString() => $"MesConnection {{ BaseUrl = {BaseUrl} }}";
}

/// <summary>The current IPMS connection (address, account, password).</summary>
public interface IMesSettings
{
    Task<MesConnection> ConnectionAsync(CancellationToken ct);
}

/// <summary>
/// One task row of IPMS 生产任务单-研发 (<c>xdProductionTask</c>): 任务负责人 is <see cref="ChargeUser"/>, 作业事项责任人 is
/// <see cref="DetailPerson"/>; <see cref="SpecificationId"/> and <see cref="WorkId"/> locate the work order's 功能规范书.
/// </summary>
public sealed record IpmsProductionTask(string TaskId, string WorkOrderNo, string ProcessNode, string? ChargeUser, string? DetailPerson,
    string? SpecificationId, string? SpecificationName, string? WorkId);

/// <summary>One file of the 功能规范书's 附件 item, as an absolute download address on the IPMS file server.</summary>
public sealed record IpmsSpecAttachment(string FileName, string Url);

/// <summary>
/// What the 功能规范书 dialog shows for one work order: the header (needed to export it, kept as IPMS returned it), its
/// attachments, and a fingerprint of the whole content so a changed specification invalidates a cached export.
/// </summary>
public sealed record IpmsSpecDetail(string LabelJson, bool Approved, IReadOnlyList<IpmsSpecAttachment> Attachments, string Fingerprint);

/// <summary>A downloaded file: the name IPMS gave it (export only) and its media type.</summary>
public sealed record IpmsDownload(string? FileName, string? ContentType, long Length);

/// <summary>
/// The IPMS calls behind 生产任务单-研发 and 功能规范书. Kept apart from <see cref="IMesSource"/> (the mirror's paged
/// list) so mirror fakes need not implement them. Failures surface as <see cref="IpmsUnavailableException"/>.
/// </summary>
public interface IIpmsTaskSource
{
    /// <summary>Whether the address, account and password are set; unconfigured calls throw.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken ct);

    /// <summary>The 研发-机构 / 研发-电控 tasks of the given work orders, in one query per batch (IPMS is slow per request, not per row).</summary>
    Task<IReadOnlyList<IpmsProductionTask>> FetchProductionTasksAsync(IReadOnlyCollection<string> workOrderNos, CancellationToken ct);

    Task<IpmsSpecDetail> FetchSpecAsync(string specificationId, string workId, CancellationToken ct);

    /// <summary>Writes the specification as the dialog's 导出 button produces it (a PDF once approved, else a workbook).</summary>
    Task<IpmsDownload> DownloadSpecExportAsync(string specificationId, string workId, string labelJson, Stream destination, long maximumBytes,
        CancellationToken ct);

    /// <summary>Writes one attachment; only addresses on the IPMS host are fetched.</summary>
    Task<IpmsDownload> DownloadAttachmentAsync(string url, Stream destination, long maximumBytes, CancellationToken ct);

    /// <summary>
    /// Writes an Office attachment (legacy .doc) as the PDF IPMS's own preview service (kkFileView) makes of it, logo and layout
    /// intact. The service converts on first request and keeps the result, so the first call can take a while.
    /// </summary>
    Task<IpmsDownload> DownloadAttachmentPdfAsync(string url, Stream destination, long maximumBytes, CancellationToken ct);
}

/// <summary>Reads the MES monitoring list page by page. Failures surface as <see cref="IpmsUnavailableException"/>.</summary>
public interface IMesSource
{
    /// <summary>
    /// Logs in afresh with <paramref name="connection"/> (never reusing or replacing the shared session) and fetches one
    /// row from page 1. Never throws for a MES failure.
    /// </summary>
    Task<MesTestResult> TestAsync(MesConnection connection, CancellationToken ct);

    /// <summary><paramref name="page"/> starts at 1. Throws <see cref="IpmsUnavailableException"/> when MES cannot answer.</summary>
    Task<MesPage> FetchPageAsync(int page, int pageSize, CancellationToken ct);

    /// <summary>
    /// One page of the 工单查询 list (customer full and short names only), with the same login as the monitoring list.
    /// Throws <see cref="IpmsUnavailableException"/> when IPMS cannot answer.
    /// </summary>
    Task<MesCustomerPage> FetchCustomersPageAsync(int page, int pageSize, CancellationToken ct);
}
