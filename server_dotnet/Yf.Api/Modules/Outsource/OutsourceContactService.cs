using System.Data;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Per-vendor contact sheets (外协管理设定 → 厂商与账号): one sheet per ODM/OEMA vendor with unified columns,
/// free rows and a 串接工作 text; every cell, the people cells included, is free text.
/// </summary>
public sealed partial class OutsourceContactService(IDbContextFactory<YfDbContext> dbFactory, AuditService audit)
{
    private const int MaximumPeopleTextLength = 2000;
    private const int MaximumRowsPerSheet = 200;
    internal const int MaximumHandoffLength = 4000;
    internal const int MaximumHeaderNoteLength = 2000;
    private const string VersionConflictMessage = "联络表数据已被他人修改，请刷新后重试";

    private static async Task<MySqlNamedLock> LockContactWritesAsync(
        YfDbContext context, CurrentUser actor, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        // Serialize writes to the sheets. The caller keeps the lease until commit or rollback.
        await context.Database.OpenConnectionAsync(ct);
        var connection = context.Database.Connection();
        return await MySqlNamedLock.TryAcquireAsync(connection, MySqlNamedLock.Name("contact-sheets", connection.Database), 10, ct)
            ?? throw ApiException.Conflict("联络表正在更新，请稍后重试");
    }

    private Task WriteAuditAsync(YfDbContext context, ulong actorId, string action, string targetType, ulong? targetId, object detail, CancellationToken ct) =>
        audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actorId,
            action, targetType, targetId, detail, null, ct);

    // =========================================================================
    // 1. READ & EXPORT
    // =========================================================================

    private static async Task<CurrentUser> AuthorizeSheetWriteAsync(
        YfDbContext context, CurrentUser actor, ulong vendorId, CancellationToken ct)
    {
        var current = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct,
            OutsourcePermissions.ContactView, OutsourcePermissions.ContactManage);
        (await OutsourceVendorScope.LoadAsync(context, current.Id, ct)).Require(vendorId);
        return current;
    }

    internal static Task AuthorizeSheetReadAsync(YfDbContext context, CurrentUser actor, CancellationToken ct) =>
        OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.ContactView);

    public async Task<OutsourceVendorSheetResponse> GetSheetAsync(CurrentUser actor, ulong vendorId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await AuthorizeSheetReadAsync(context, actor, ct);
        (await OutsourceVendorScope.LoadAsync(context, actor.Id, ct)).Require(vendorId);
        var codes = await AccessService.PermissionCodesAsync(context.Database.Connection(), null, actor.Id, ct);
        var canManage = codes.Contains(OutsourcePermissions.ContactManage, StringComparer.Ordinal);
        return await LoadSheetAsync(context, actor, vendorId, canManage, ct);
    }

    /// <summary>The columns a newly created department starts with. Renames on another department are not copied.</summary>
    internal static readonly (string Side, string Name, string Kind, int SortNo)[] StandardColumns =
    [
        ("INTERNAL", "项目", "project", 10),
        ("INTERNAL", "窗口", "people", 20),
        ("INTERNAL", "主管", "people", 30),
        ("INTERNAL", "群聊名", "text", 40),
        ("INTERNAL", "串接工作", "text", 50),
        ("VENDOR", "厂商项目名", "vendorProject", 10),
        ("VENDOR", "窗口", "people", 20),
        ("VENDOR", "主管", "people", 30),
        ("VENDOR", "备注", "text", 40),
    ];

    /// <summary>The vendors a sheet can be copied from (every ODM/OEMA company, by name).</summary>
    public async Task<OutsourceContactVendorOption[]> ListVendorsAsync(CurrentUser actor, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await AuthorizeSheetReadAsync(context, actor, ct);
        var allowed = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        return await context.OemCompanies.AsNoTracking().Where(v => allowed.All || allowed.VendorIds.Contains(v.Id))
            .OrderBy(v => v.SortNo).ThenBy(v => v.Id)
            .Select(v => new OutsourceContactVendorOption(v.Id, v.Name, v.Status)).ToArrayAsync(ct);
    }

    public async Task<OutsourceExport> ExportAsync(CurrentUser actor, ulong vendorId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.ContactView, OutsourcePermissions.ContactExport);
        (await OutsourceVendorScope.LoadAsync(context, actor.Id, ct)).Require(vendorId);
        var sheet = await LoadSheetAsync(context, actor, vendorId, false, ct);
        var bytes = OutsourceSheetExport.BuildDepartments(sheet);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyyMMdd");
        var fileName = $"对接联络表_{sheet.VendorName}_{today}.xlsx";
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        await audit.WriteAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id,
            "OUTSOURCE_CONTACT_EXPORT", "oem_company", vendorId,
            new { targetName = sheet.VendorName, fileName }, null, ct);
        await transaction.CommitAsync(ct);
        return new(bytes, fileName);
    }

    private static async Task<OutsourceVendorSheetResponse> LoadSheetAsync(
        YfDbContext context, CurrentUser actor, ulong vendorId, bool canManage, CancellationToken ct)
    {
        // Load the header, rows, columns and cells from the same revision, including on export.
        await using var snapshot = context.Database.CurrentTransaction is null
            ? await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var scope = canManage ? await ScopeAsync(context, actor, ct) : null;
        var vendorName = await context.OemCompanies.AsNoTracking()
            .Where(v => v.Id == vendorId).Select(v => v.Name).SingleOrDefaultAsync(ct)
            ?? throw ApiException.NotFound("厂商不存在");
        var sheet = await context.OutsourceVendorContactSheets.AsNoTracking().SingleOrDefaultAsync(s => s.VendorId == vendorId, ct);
        var rows = await context.OutsourceVendorContactRows.AsNoTracking()
            .Where(r => r.VendorId == vendorId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToArrayAsync(ct);
        var departments = await context.OutsourceContactDepartments.AsNoTracking()
            .Where(d => d.VendorId == vendorId).OrderBy(d => d.SortNo).ThenBy(d => d.Id).ToArrayAsync(ct);
        var departmentIds = departments.Select(d => d.Id).ToArray();
        var columns = departmentIds.Length == 0
            ? []
            : await context.OutsourceContactColumns.AsNoTracking()
                .Where(c => departmentIds.Contains(c.DepartmentId)).OrderBy(c => c.SortNo).ThenBy(c => c.Id).ToArrayAsync(ct);
        var rowIds = rows.Select(r => r.Id).ToArray();
        var cells = rowIds.Length == 0
            ? []
            : await context.OutsourceContactCells.AsNoTracking().Where(c => rowIds.Contains(c.RowId)).ToArrayAsync(ct);
        var departmentResponses = departments.Select(d =>
        {
            var ownColumns = columns.Where(c => c.DepartmentId == d.Id).ToArray();
            var ownColumnIds = ownColumns.Select(c => c.Id).ToHashSet();
            return new OutsourceContactDepartmentResponse(
                d.Id, d.Name, d.Version, d.InternalTitle, d.VendorTitle, d.HeaderNote, d.VendorHeaderNote,
                ownColumns.Where(c => c.Side == "INTERNAL").Select(c => new OutsourceContactColumnResponse(c.Id, c.Name, c.Kind, c.SortNo)).ToArray(),
                ownColumns.Where(c => c.Side == "VENDOR").Select(c => new OutsourceContactColumnResponse(c.Id, c.Name, c.Kind, c.SortNo)).ToArray(),
                rows.Where(r => r.DepartmentId == d.Id).Select(r => new OutsourceContactDepartmentRowResponse(
                    r.Id, r.Version,
                    cells.Where(c => c.RowId == r.Id && ownColumnIds.Contains(c.ColumnId))
                        .Select(c => new OutsourceContactCellResponse(c.ColumnId, c.Text, c.MergeUp != 0, c.MergeLeft != 0)).ToArray())).ToArray(),
                d.OrgId, scope?.Covers(d.OrgId) ?? false);
        }).ToArray();
        if (snapshot is not null) await snapshot.CommitAsync(ct);
        return new(vendorId, vendorName, sheet?.HeaderNote ?? "", sheet?.VendorHeaderNote ?? "", sheet?.Version ?? 0, rows.Select(ToResponse).ToArray(), canManage, departmentResponses);
    }

    private static OutsourceSheetRowResponse ToResponse(OutsourceVendorContactRow r) => new(
        r.Id, r.SortNo, r.Project, r.InternalNote, r.GroupChat, r.Remark, r.Version, r.MergeUp,
        r.InternalWindow, r.InternalManager, r.VendorWindow, r.VendorManager, r.VendorProject, r.Handoff);

    // =========================================================================
    // 2. 串接工作 (per-vendor text) & COPY FROM ANOTHER VENDOR
    // =========================================================================

    public Task<OutsourceVendorSheetResponse> SaveHeaderNoteAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetHeaderNoteUpdate request, CancellationToken ct) =>
        SaveSheetTextAsync(actor, vendorId, request.ExpectedVersion,
            request.VendorSide ? null : NormalizeText(request.HeaderNote, MaximumHeaderNoteLength, "表头说明"),
            request.VendorSide ? NormalizeText(request.HeaderNote, MaximumHeaderNoteLength, "厂商表头说明") : null, ct);

    /// <summary>Saves the sheet-level header notes (ours or the vendor's); a null text stays as it is.</summary>
    private async Task<OutsourceVendorSheetResponse> SaveSheetTextAsync(
        CurrentUser actor, ulong vendorId, uint? expectedVersion, string? headerNote, string? vendorHeaderNote, CancellationToken ct)
    {
        var text = headerNote ?? vendorHeaderNote ?? "";
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        (await ScopeAsync(context, actor, ct)).RequireAdministrator();
        await RequireVendorAsync(context, vendorId, ct);

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var sheet = await context.OutsourceVendorContactSheets
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={vendorId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (sheet is null)
        {
            if (expectedVersion is > 0) throw ApiException.VersionConflict(VersionConflictMessage);
            context.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
            {
                VendorId = vendorId, HeaderNote = headerNote ?? "", VendorHeaderNote = vendorHeaderNote ?? "", Version = 1, UpdatedBy = actor.Id, UpdatedAt = now,
            });
        }
        else
        {
            if (expectedVersion is { } v && v != sheet.Version) throw ApiException.VersionConflict(VersionConflictMessage);
            if (headerNote is not null) sheet.HeaderNote = headerNote;
            if (vendorHeaderNote is not null) sheet.VendorHeaderNote = vendorHeaderNote;
            sheet.Version += 1;
            sheet.UpdatedBy = actor.Id;
            sheet.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new { targetName = vendorHeaderNote is null ? "表头说明" : "厂商表头说明", operation = vendorHeaderNote is null ? "HEADER_NOTE" : "VENDOR_HEADER_NOTE", length = text.Length }, ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> CopyFromAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetCopyRequest request, CancellationToken ct)
    {
        if (request.SourceVendorId == vendorId) throw ApiException.BadRequest("请选择其他厂商作为复制来源");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        (await ScopeAsync(context, actor, ct)).RequireAdministrator();
        await RequireVendorAsync(context, vendorId, ct);
        await RequireVendorAsync(context, request.SourceVendorId, ct);

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var copiedRows = 0;
        {
            var target = await context.OutsourceVendorContactRows
                .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
                .ToListAsync(ct);
            if (request.ReplaceRows)
            {
                await context.OutsourceVendorContactRows.Where(r => r.VendorId == vendorId).ExecuteDeleteAsync(ct);
                target.Clear();
            }
            var source = await context.OutsourceVendorContactRows.AsNoTracking()
                .Where(r => r.VendorId == request.SourceVendorId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToArrayAsync(ct);
            if (target.Count + source.Length > MaximumRowsPerSheet)
                throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");
            // Only the internal side is shared between vendors: vendor people and the vendor-facing remark belong to one vendor.
            var sort = target.Select(r => r.SortNo).DefaultIfEmpty(0).Max();
            foreach (var row in source)
            {
                sort += 10;
                var copy = new OutsourceVendorContactRow
                {
                    VendorId = vendorId, SortNo = sort, Project = row.Project, InternalNote = row.InternalNote,
                    InternalWindow = row.InternalWindow, InternalManager = row.InternalManager,
                    GroupChat = row.GroupChat, Handoff = row.Handoff, Remark = "", MergeUp = row.MergeUp & ContactCells.InternalBits,
                    Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
                };
                context.OutsourceVendorContactRows.Add(copy);
                copiedRows++;
            }
            await context.SaveChangesAsync(ct);
        }

        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_SHEET", "oem_company", vendorId,
            new { targetName = "复制其他厂商联络表", operation = "COPY", request.SourceVendorId, request.ReplaceRows, copiedRows }, ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    // =========================================================================
    // 3. ROWS
    // =========================================================================

    public async Task<OutsourceSheetRowResponse> CreateRowAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetRowUpsert request, CancellationToken ct)
    {
        var fields = ValidateRowFields(request);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        (await ScopeAsync(context, actor, ct)).RequireAdministrator();
        await RequireVendorAsync(context, vendorId, ct);

        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct);
        if (rows.Count >= MaximumRowsPerSheet) throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var entity = new OutsourceVendorContactRow
        {
            VendorId = vendorId, SortNo = rows.Select(r => r.SortNo).DefaultIfEmpty(0).Max() + 10,
            Project = fields.Project, InternalNote = fields.InternalNote, GroupChat = fields.GroupChat, Remark = fields.Remark,
            InternalWindow = fields.InternalWindow, InternalManager = fields.InternalManager,
            VendorWindow = fields.VendorWindow, VendorManager = fields.VendorManager, VendorProject = fields.VendorProject, Handoff = fields.Handoff,
            Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
        };
        context.OutsourceVendorContactRows.Add(entity);
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", entity.Id,
            new { targetName = entity.Project, operation = "CREATE", vendorId }, ct);
        await tx.CommitAsync(ct);
        return ToResponse(entity);
    }

    public async Task<OutsourceSheetRowResponse> UpdateRowAsync(
        CurrentUser actor, ulong vendorId, ulong rowId, OutsourceSheetRowUpsert request, CancellationToken ct)
    {
        var fields = ValidateRowFields(request);
        var expected = request.ExpectedVersion ?? throw ApiException.BadRequest("缺少行版本，请刷新后重试");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);

        var row = await LockRowAsync(context, vendorId, rowId, ct);
        (await ScopeAsync(context, actor, ct)).Require(await OrgOfRowAsync(context, row, ct));
        if (row.Version != expected) throw ApiException.VersionConflict(VersionConflictMessage);

        row.Project = fields.Project;
        row.InternalNote = fields.InternalNote;
        row.GroupChat = fields.GroupChat;
        row.Remark = fields.Remark;
        row.InternalWindow = fields.InternalWindow;
        row.InternalManager = fields.InternalManager;
        row.VendorWindow = fields.VendorWindow;
        row.VendorManager = fields.VendorManager;
        if (request.VendorProject is not null) row.VendorProject = fields.VendorProject;
        if (request.Handoff is not null) row.Handoff = fields.Handoff;
        row.Version += 1;
        row.UpdatedBy = actor.Id;
        row.UpdatedAt = await DbClock.UtcNowAsync(context, ct, 3);
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", rowId,
            new { targetName = row.Project, operation = "UPDATE", vendorId }, ct);
        await tx.CommitAsync(ct);
        return ToResponse(row);
    }

    public async Task<EmptyResponse> DeleteRowAsync(
        CurrentUser actor, ulong vendorId, ulong rowId, uint expectedVersion, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        await DeleteRowCoreAsync(context, actor, await ScopeAsync(context, actor, ct), vendorId, rowId, Checked(expectedVersion), ct);
        await tx.CommitAsync(ct);
        return EmptyResponse.Instance;
    }

    private async Task DeleteRowCoreAsync(
        YfDbContext context, CurrentUser actor, ContactScope scope, ulong vendorId, ulong rowId, ExpectedVersion expectedVersion, CancellationToken ct)
    {
        var row = await LockRowAsync(context, vendorId, rowId, ct);
        scope.Require(await OrgOfRowAsync(context, row, ct));
        expectedVersion.Require(row.Version);
        // A department row has one cell per column, and cells reference their row without cascading.
        await context.OutsourceContactCells.Where(c => c.RowId == rowId).ExecuteDeleteAsync(ct);
        await context.OutsourceVendorContactRows.Where(x => x.Id == rowId).ExecuteDeleteAsync(ct);
        ForgetDeleted(context, [rowId], []);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", rowId,
            new { targetName = row.Project, operation = "DELETE", vendorId }, ct);
    }

    public async Task<OutsourceSheetRowResponse> DuplicateRowAsync(
        CurrentUser actor, ulong vendorId, ulong rowId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        var source = await LockRowAsync(context, vendorId, rowId, ct);
        (await ScopeAsync(context, actor, ct)).Require(await OrgOfRowAsync(context, source, ct));
        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} ORDER BY sort_no, id FOR UPDATE")
            .ToListAsync(ct);
        if (rows.Count >= MaximumRowsPerSheet) throw ApiException.BadRequest($"每家厂商最多 {MaximumRowsPerSheet} 行联络行");

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var copy = new OutsourceVendorContactRow
        {
            VendorId = vendorId, SortNo = 0, Project = source.Project, InternalNote = source.InternalNote,
            GroupChat = source.GroupChat, Remark = source.Remark, Version = 1, UpdatedBy = actor.Id, CreatedAt = now, UpdatedAt = now,
            InternalWindow = source.InternalWindow, InternalManager = source.InternalManager,
            VendorWindow = source.VendorWindow, VendorManager = source.VendorManager, VendorProject = source.VendorProject, Handoff = source.Handoff,
        };
        rows.Insert(rows.FindIndex(r => r.Id == rowId) + 1, copy);
        for (var i = 0; i < rows.Count; i++) rows[i].SortNo = (i + 1) * 10;
        context.OutsourceVendorContactRows.Add(copy);
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "outsource_vendor_contact_row", copy.Id,
            new { targetName = copy.Project, operation = "DUPLICATE", sourceRowId = rowId, vendorId }, ct);
        await tx.CommitAsync(ct);
        return ToResponse(copy);
    }

    public async Task<EmptyResponse> ReorderRowsAsync(
        CurrentUser actor, ulong vendorId, OutsourceSheetRowOrderRequest request, CancellationToken ct)
    {
        var ids = request.RowIds ?? throw ApiException.BadRequest("请提供行顺序");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await AuthorizeSheetWriteAsync(context, actor, vendorId, ct);
        (await ScopeAsync(context, actor, ct)).RequireAdministrator();
        var rows = await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct);
        if (ids.Length != rows.Count || ids.Distinct().Count() != ids.Length || !ids.ToHashSet().SetEquals(rows.Select(r => r.Id)))
            throw ApiException.VersionConflict(VersionConflictMessage);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        for (var i = 0; i < ids.Length; i++)
        {
            var row = rows.Single(r => r.Id == ids[i]);
            row.SortNo = (i + 1) * 10;
            row.UpdatedBy = actor.Id;
            row.UpdatedAt = now;
        }
        await context.SaveChangesAsync(ct);
        await WriteAuditAsync(context, actor.Id, "OUTSOURCE_CONTACT_ROW_EDIT", "oem_company", vendorId,
            new { targetName = "联络表行顺序", operation = "REORDER", count = ids.Length }, ct);
        await tx.CommitAsync(ct);
        return EmptyResponse.Instance;
    }

    // =========================================================================
    // 4. HELPERS
    // =========================================================================

    private sealed record RowFields(
        string Project, string InternalNote, string GroupChat, string Remark,
        string InternalWindow, string InternalManager, string VendorWindow, string VendorManager, string VendorProject, string Handoff);

    private static RowFields ValidateRowFields(OutsourceSheetRowUpsert request)
    {
        var project = request.Project?.Trim() ?? "";
        if (project.Length == 0 || project.EnumerateRunes().Count() > 64)
            throw ApiException.BadRequest("项目不能为空且不超过 64 个字符");
        return new(
            project,
            NormalizeText(request.InternalNote, 1000, "内部备注"),
            NormalizeText(request.GroupChat, 200, "群聊名"),
            NormalizeText(request.Remark, 1000, "备注"),
            NormalizeText(request.InternalWindow, MaximumPeopleTextLength, "内部窗口"),
            NormalizeText(request.InternalManager, MaximumPeopleTextLength, "内部主管"),
            NormalizeText(request.VendorWindow, MaximumPeopleTextLength, "厂商窗口"),
            NormalizeText(request.VendorManager, MaximumPeopleTextLength, "厂商主管"),
            NormalizeText(request.VendorProject, 64, "厂商项目名"),
            NormalizeText(request.Handoff, MaximumHandoffLength, "串接工作"));
    }

    internal static string NormalizeText(string? value, int max, string label)
    {
        var text = (value ?? "").Replace("\r\n", "\n").Trim();
        if (text.EnumerateRunes().Count() > max) throw ApiException.BadRequest($"{label}不超过 {max} 个字符");
        return text;
    }

    private static async Task RequireVendorAsync(YfDbContext context, ulong vendorId, CancellationToken ct)
    {
        if (!await context.OemCompanies.AsNoTracking().AnyAsync(v => v.Id == vendorId, ct))
            throw ApiException.NotFound("厂商不存在");
    }

    private static async Task<OutsourceVendorContactRow> LockRowAsync(YfDbContext context, ulong vendorId, ulong rowId, CancellationToken ct) =>
        await context.OutsourceVendorContactRows
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_rows WHERE id={rowId} AND vendor_id={vendorId} FOR UPDATE")
            .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("联络行不存在或已被删除");
}
