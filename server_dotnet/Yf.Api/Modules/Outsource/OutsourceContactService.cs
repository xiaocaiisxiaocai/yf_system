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
    // 2. ROWS
    // =========================================================================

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

    // =========================================================================
    // 3. HELPERS
    // =========================================================================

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
