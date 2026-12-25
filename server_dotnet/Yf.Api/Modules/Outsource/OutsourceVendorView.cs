using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Oem.Common;

namespace Yf.Api.Modules.Outsource;

/// <summary>One column of the vendor list and export.</summary>
public sealed record OutsourceVendorColumn(string Key, string Title);

/// <summary>One outsourcing record as its vendor sees it, with display values and the handoff state.</summary>
public sealed record OutsourceVendorRow(ulong Id, string Status, bool Closed, bool ElectricalHandoff, bool CanElectricalHandoff,
    IReadOnlyDictionary<string, string?> Values, int FileCount = 0, int PurgedFileCount = 0);

public sealed record OutsourceVendorPageResponse(
    OutsourceVendorColumn[] Columns, IReadOnlyList<OutsourceVendorRow> List, ulong Total, ulong Page, uint PageSize);

public sealed record OutsourceElectricalHandoffRequest(
    [property: JsonRequired] bool Handoff, [property: JsonRequired] bool Expected, string? SignerName);

/// <summary>
/// The outsourcing list and electrical handoff action in the ODM/OEMA portal. Vendors access records assigned to their company.
/// </summary>
public sealed class OutsourceVendorViewService(IDbContextFactory<YfDbContext> dbFactory, OemAuditWriter audit, OutsourceMailSignal mailSignal,
    OutsourceFunctionSpecService functionSpecs)
{
    internal const string SerialKey = "serialNo";

    public async Task<OutsourceVendorPageResponse> ListAsync(OemActor actor, HttpRequest request, CancellationToken ct)
    {
        var (page, size, offset) = QueryValues.Page(request);
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var (db, reference, items, companyId) = await FilteredAsync(uow, actor, request, ct);
        var total = (ulong)await items.LongCountAsync(ct);
        var rows = await items.OrderBy(x => x.SerialNo).ThenBy(x => x.Id).Page(offset, size).ToArrayAsync(ct);
        await reference.LoadValuesAsync(db, rows, ct);
        var counts = await OutsourceFiles.CountsAsync(db, rows.Select(x => x.Id).ToArray(), companyId, ct);
        var spec = await OutsourceVendorSpecRule.LoadAsync(db, companyId, ct);
        var shown = ShownColumns(reference, spec);
        OutsourceVendorColumn[] columns = [new(SerialKey, "序号"), .. shown.Select(column => new OutsourceVendorColumn(column.Key, column.Label))];
        return new(columns, rows.Select(item => Row(reference, spec, shown, reference.Json(item), counts.GetValueOrDefault(item.Id))).ToArray(),
            total, page, size);
    }

    public async Task<OutsourceItemFilesResponse> FilesAsync(OemActor actor, ulong id, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var account = await RequireVendorAsync(uow, actor, ct);
        var db = uow.Db;
        if (!await db.OutsourceItems.AnyAsync(x => x.Id == id && x.VendorId == account.CompanyId, ct))
            throw ApiException.NotFound("外协记录不存在或已被删除");
        return new(true, await OutsourceFiles.ListAsync(db, id, account.CompanyId, canOpen: true, ct));
    }

    /// <summary>
    /// The 功能规范书 of one of the vendor's records, unless its 外发类型 keeps it from vendors (<see cref="OutsourceVendorSpecRule"/>).
    /// </summary>
    public async Task<OutsourceFunctionSpecResponse> FunctionSpecAsync(OemActor actor, ulong id, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var (workOrderNo, canPreview, canDownload) = await VendorWorkOrderAsync(uow, actor, id, ct);
        var response = await OutsourceFunctionSpecService.ListAsync(uow.Db, workOrderNo, ct);
        response = response with { CanPreview = canPreview, CanDownload = canDownload };
        return canPreview ? functionSpecs.WarmUp(workOrderNo, response) : response;
    }

    public async Task<OutsourceFunctionSpecContent> OpenFunctionSpecAsync(OemActor actor, ulong id, ulong fileId, CancellationToken ct)
    {
        string workOrderNo;
        await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct))
        {
            (workOrderNo, var canPreview, _) = await VendorWorkOrderAsync(uow, actor, id, ct);
            if (!canPreview) throw ApiException.Forbidden("该工令的功能规范书不允许厂商预览");
        }
        return await functionSpecs.OpenAsync(workOrderNo, fileId, ct);
    }

    public async Task<(OutsourceFunctionSpecContent Content, bool CanPreview)> ListFunctionSpecArchiveAsync(
        OemActor actor, ulong id, ulong fileId, CancellationToken ct)
    {
        string workOrderNo;
        bool canPreview;
        await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct))
            (workOrderNo, canPreview, _) = await VendorWorkOrderAsync(uow, actor, id, ct);
        return (await functionSpecs.ArchiveForOrderAsync(workOrderNo, fileId, ct), canPreview);
    }

    public async Task<OutsourceFunctionSpecContent> DownloadFunctionSpecAsync(OemActor actor, ulong id, ulong fileId, CancellationToken ct)
    {
        string workOrderNo;
        await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct))
        {
            (workOrderNo, _, var canDownload) = await VendorWorkOrderAsync(uow, actor, id, ct);
            if (!canDownload) throw ApiException.Forbidden("该工令的功能规范书不允许厂商下载");
        }
        return await functionSpecs.DownloadAsync(workOrderNo, fileId, ct);
    }

    private static async Task<(string WorkOrderNo, bool CanPreview, bool CanDownload)> VendorWorkOrderAsync(OemUnitOfWork uow, OemActor actor, ulong id, CancellationToken ct)
    {
        var account = await RequireVendorAsync(uow, actor, ct);
        var item = await uow.Db.OutsourceItems.AsNoTracking().Where(x => x.Id == id && x.VendorId == account.CompanyId)
            .Select(x => new { x.WorkOrderNo, x.TypeCode }).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("外协记录不存在或已被删除");
        var rule = await OutsourceVendorSpecRule.LoadAsync(uow.Db, account.CompanyId, ct);
        if (!rule.Shows(item.TypeCode))
            throw ApiException.Forbidden(OutsourceVendorSpecRule.HiddenMessage);
        return (item.WorkOrderNo, rule.CanPreview(item.TypeCode), rule.CanDownload(item.TypeCode));
    }

    /// <summary>
    /// The records the list shows with the same keyword and completed filter, all pages
    /// (vendor columns, rows coloured by status, no yellow change marks).
    /// </summary>
    public async Task<OutsourceExport> ExportAsync(OemActor actor, HttpRequest request, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var (db, reference, items, companyId) = await FilteredAsync(uow, actor, request, ct);
        if (await items.CountAsync(ct) > OutsourceItemService.MaximumExportRows)
            throw ApiException.BadRequest($"一次最多导出 {OutsourceItemService.MaximumExportRows} 条，请缩小筛选范围");
        var rows = await items.OrderBy(x => x.SerialNo).ThenBy(x => x.Id).ToArrayAsync(ct);
        await reference.LoadValuesAsync(db, rows, ct);
        var spec = await OutsourceVendorSpecRule.LoadAsync(db, companyId, ct);
        var content = OutsourceWorkbook.Build(rows.Select(reference.Json).ToArray(), null,
            reference.Layout.WorkbookFields(vendor: true)
                .Where(field => spec.ColumnShown || field.Key != OutsourceBuiltInFields.FunctionSpecKey)
                .Select(field => field.Key switch
                {
                    OutsourceBuiltInFields.ElectricalHandoffKey => field with { Value = item => HandoffAvailable(reference, item) ? field.Value(item) : null },
                    OutsourceBuiltInFields.FunctionSpecKey => field with { Value = item => spec.Shows(item.TypeCode) ? field.Value(item) : null },
                    _ => field,
                }).ToArray(), OutsourceWorkbook.Purpose.VendorExport);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var fileName = $"外协清单_{today}.xlsx";
        await audit.WriteAsync(uow, actor, "OUTSOURCE_EXPORT", "oem_company", companyId,
            new { targetName = "外发工令清单", fileName, rows = rows.Length }, ct);
        return new(content, fileName);
    }

    public async Task<OutsourceVendorRow> SetElectricalHandoffAsync(
        OemActor actor, ulong id, OutsourceElectricalHandoffRequest request, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        if (await OemAuthorizer.RecheckAsync(uow, actor, ct) is not OemAccountActor account)
            throw ApiException.Forbidden("仅外发厂商可以操作");

        var db = uow.Db;
        var item = await db.OutsourceItems
            .FromSqlInterpolated($"SELECT * FROM outsource_items WHERE id={id} AND vendor_id={account.CompanyId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("外协记录不存在或已被删除");
        if (item.ClosedAt is not null) throw ApiException.BadRequest("已完成的记录不能操作");
        if (item.ElectricalHandoff != request.Expected)
            throw ApiException.VersionConflict("数据已被他人修改，请刷新后重试");
        if (request.Handoff == request.Expected) throw ApiException.BadRequest("请选择不同的转交状态");

        var reference = await OutsourceReference.LoadAsync(db, ct);
        if (request.Handoff && !reference.AllowsElectricalHandoff(account.CompanyId))
            throw ApiException.BadRequest("该厂商未开通转迅得电控");

        var signer = request.SignerName?.Trim();
        if (string.IsNullOrEmpty(signer)) throw ApiException.BadRequest("请填写签名（操作人姓名）");
        if (signer.EnumerateRunes().Count() > 32) throw ApiException.BadRequest("签名不能超过 32 个字符");

        var now = await uow.RefreshNowAsync(ct);
        var change = new AuditChange(OutsourceBuiltInFields.ElectricalHandoffKey, OutsourceBuiltInFields.ElectricalHandoffLabel,
            OutsourceBuiltInFields.YesNo(item.ElectricalHandoff), OutsourceBuiltInFields.YesNo(request.Handoff));
        item.ElectricalHandoff = request.Handoff;
        item.ElectricalHandoffAt = now;
        item.ElectricalHandoffSigner = signer;
        OutsourceHistory.Add(db, item.Id, [change], OutsourceHistory.Vendor, null, account.AccountId, signer);
        await db.SaveChangesAsync(ct);

        await reference.LoadValuesAsync(db, [item], ct);
        var updated = reference.Json(item);
        var counts = await OutsourceFiles.CountsAsync(db, [item.Id], account.CompanyId, ct);
        var spec = await OutsourceVendorSpecRule.LoadAsync(db, account.CompanyId, ct);
        var response = Row(reference, spec, ShownColumns(reference, spec), updated, counts.GetValueOrDefault(item.Id));
        var mailQueued = await OutsourceMailService.QueueElectricalHandoffAsync(db, updated, account.AccountId, signer, now, ct);
        await audit.WriteAsync(uow, account,
            request.Handoff ? "OUTSOURCE_ELECTRICAL_HANDOFF" : "OUTSOURCE_ELECTRICAL_HANDOFF_WITHDRAW",
            "outsource_item", item.Id, new { targetName = item.WorkOrderNo, signerName = signer, mailQueued, changes = new[] { change } }, ct);
        await uow.CommitAsync(ct);
        if (mailQueued) mailSignal.Wake();
        return response;
    }

    private static async Task<OemAccountActor> RequireVendorAsync(OemUnitOfWork uow, OemActor actor, CancellationToken ct) =>
        await OemAuthorizer.RecheckAsync(uow, actor, ct) as OemAccountActor
            ?? throw ApiException.Forbidden("外协清单请在外协模块中查看");

    private static async Task<(YfDbContext Db, OutsourceReference Reference, IQueryable<OutsourceItem> Items, ulong CompanyId)> FilteredAsync(
        OemUnitOfWork uow, OemActor actor, HttpRequest request, CancellationToken ct)
    {
        var keyword = request.Query["keyword"].ToString().Trim();
        var includeClosed = string.Equals(request.Query["includeClosed"], "true", StringComparison.OrdinalIgnoreCase);
        // Rechecks the account, its company and its session; only vendor accounts have a list here.
        var account = await RequireVendorAsync(uow, actor, ct);
        var db = uow.Db;
        var reference = await OutsourceReference.LoadAsync(db, ct);
        var items = db.OutsourceItems.AsNoTracking().Where(x => x.VendorId == account.CompanyId);
        if (!includeClosed) items = items.Where(x => x.ClosedAt == null);
        if (keyword.Length > 0)
        {
            var pattern = QueryValues.ContainsPattern(keyword);
            // A column kept from vendors must not be searchable either, or its value can be probed character by character.
            var searchCustomer = reference.Layout.VendorColumns.Any(column => column.Key == "customer");
            var searchModel = reference.Layout.VendorColumns.Any(column => column.Key == "machineModel");
            var byShortName = searchCustomer ? reference.CustomersWithShortNameContaining(keyword) : [];
            items = items.Where(x => EF.Functions.Like(x.WorkOrderNo, pattern, QueryValues.LikeEscape)
                || (searchCustomer && (EF.Functions.Like(x.Customer!, pattern, QueryValues.LikeEscape) || byShortName.Contains(x.Customer!)))
                || (searchModel && EF.Functions.Like(x.MachineModel!, pattern, QueryValues.LikeEscape)));
        }
        return (db, reference, items, account.CompanyId);
    }

    /// <summary>Handing off is offered (and its state shown) unless the vendor has not been switched on for it and the item is not already handed off.</summary>
    private static bool HandoffAvailable(OutsourceReference reference, OutsourceItemResponse item) =>
        item.ElectricalHandoff || reference.AllowsElectricalHandoff(item.VendorId);

    /// <summary>The vendor-visible columns, without 功能规范书 for a vendor whose every type keeps it from vendors.</summary>
    private static OutsourceFieldLayout.Column[] ShownColumns(OutsourceReference reference, OutsourceVendorSpecRule spec) =>
        reference.Layout.VendorColumns.Where(column => spec.ColumnShown || column.Key != OutsourceBuiltInFields.FunctionSpecKey).ToArray();

    private static OutsourceVendorRow Row(OutsourceReference reference, OutsourceVendorSpecRule spec, IEnumerable<OutsourceFieldLayout.Column> columns,
        OutsourceItemResponse item, (int FileCount, int PurgedFileCount) counts)
    {
        var handoffAvailable = HandoffAvailable(reference, item);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
            { [SerialKey] = item.SerialNo.ToString(CultureInfo.InvariantCulture) };
        foreach (var column in columns)
            values[column.Key] = column.Key switch
            {
                OutsourceBuiltInFields.ElectricalHandoffKey when !handoffAvailable => null,
                OutsourceBuiltInFields.FunctionSpecKey when !spec.Shows(item.TypeCode) => null,
                _ => column.Value(item),
            };
        return new(item.Id, item.Status, item.Closed, item.ElectricalHandoff, !item.Closed && handoffAvailable,
            values, counts.FileCount, counts.PurgedFileCount);
    }
}

/// <summary>
/// Preview and download are independent, including for disabled types. Either action exposes the specification list.
/// A work order without a type, or with one the dictionary does not know, has no switch that opens it, so it stays closed.
/// </summary>
internal sealed class OutsourceVendorSpecRule
{
    internal const string HiddenMessage = "该工令的功能规范书不对厂商开放";

    private readonly HashSet<string> previewCodes;
    private readonly HashSet<string> downloadCodes;

    private OutsourceVendorSpecRule(HashSet<string> previewCodes, HashSet<string> downloadCodes, bool columnShown)
    {
        this.previewCodes = previewCodes;
        this.downloadCodes = downloadCodes;
        ColumnShown = columnShown;
    }

    /// <summary>False when the vendor is assigned to at least one type and every one of them keeps the specification from vendors.</summary>
    public bool ColumnShown { get; }

    /// <summary>Whether a work order of <paramref name="rawType"/> shows its specification to this vendor.</summary>
    public bool Shows(string? rawType) => CanPreview(rawType) || CanDownload(rawType);

    public bool CanPreview(string? rawType) =>
        ColumnShown && OutsourceReference.Normalize(rawType) is { } code && previewCodes.Contains(code);

    public bool CanDownload(string? rawType) =>
        ColumnShown && OutsourceReference.Normalize(rawType) is { } code && downloadCodes.Contains(code);

    public static async Task<OutsourceVendorSpecRule> LoadAsync(YfDbContext db, ulong vendorId, CancellationToken ct)
    {
        var types = await db.OutsourceTypes.AsNoTracking().Select(x => new { x.Id, x.Code, x.VendorSpecVisible, x.VendorSpecDownloadable }).ToArrayAsync(ct);
        var assigned = (await db.OutsourceTypeVendors.AsNoTracking().Where(x => x.VendorId == vendorId).Select(x => x.TypeId)
            .ToArrayAsync(ct)).ToHashSet();
        var own = types.Where(x => assigned.Contains(x.Id)).ToArray();
        return new(types.Where(x => x.VendorSpecVisible).Select(x => OutsourceReference.Normalize(x.Code)!).ToHashSet(StringComparer.Ordinal),
            types.Where(x => x.VendorSpecDownloadable).Select(x => OutsourceReference.Normalize(x.Code)!).ToHashSet(StringComparer.Ordinal),
            own.Length == 0 || own.Any(x => x.VendorSpecVisible || x.VendorSpecDownloadable));
    }
}
