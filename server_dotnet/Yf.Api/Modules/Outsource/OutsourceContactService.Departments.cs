using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    private const int MaximumDepartmentsPerVendor = 20;

    public async Task<OutsourceVendorSheetResponse> CreateDepartmentAsync(
        CurrentUser actor, ulong vendorId, OutsourceDepartmentCreate request, CancellationToken ct)
    {
        var orgId = request.OrgId ?? throw ApiException.BadRequest("请选择部门");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var scope = await ScopeAsync(context, actor, ct);
        scope.Require(orgId);
        var org = await context.Departments.AsNoTracking()
            .SingleOrDefaultAsync(d => d.Id == orgId && d.Kind == "DEPARTMENT" && d.Status == AccountStatuses.Active, ct)
            ?? throw ApiException.BadRequest("请选择组织架构中已启用的部门");
        var name = org.Name;
        await RequireVendorAsync(context, vendorId, ct);
        var sheet = await LockSheetAsync(context, vendorId, ct);
        var current = sheet?.Version ?? 0;
        if (request.ExpectedSheetVersion != current) throw ApiException.VersionConflict(VersionConflictMessage);
        var departments = await LockDepartmentsAsync(context, vendorId, ct);
        if (departments.Count >= MaximumDepartmentsPerVendor)
            throw ApiException.BadRequest($"每家厂商最多 {MaximumDepartmentsPerVendor} 个部门");
        if (departments.Any(d => d.OrgId == orgId || d.Name == name)) throw ApiException.BadRequest("该部门已在这家厂商的联络表里");

        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var vendorName = await context.OemCompanies.AsNoTracking().Where(v => v.Id == vendorId).Select(v => v.Name).SingleAsync(ct);
        var title = vendorName + "窗口";
        var department = new OutsourceContactDepartment
        {
            VendorId = vendorId,
            Name = name,
            OrgId = orgId,
            SortNo = departments.Select(d => d.SortNo).DefaultIfEmpty(0).Max() + 10,
            InternalTitle = DefaultInternalTitle(name),
            VendorTitle = title.Length <= 64 ? title : title[..64],
            HeaderNote = "",
            VendorHeaderNote = "",
            Version = 1,
        };
        context.OutsourceContactDepartments.Add(department);
        await context.SaveChangesAsync(ct);
        foreach (var column in StandardColumns)
            context.OutsourceContactColumns.Add(new OutsourceContactColumn
            {
                DepartmentId = department.Id,
                Side = column.Side,
                Name = column.Name,
                Kind = column.Kind,
                SortNo = column.SortNo,
            });
        TouchSheet(context, vendorId, sheet, actor.Id, now);
        await context.SaveChangesAsync(ct);
        await WriteDepartmentAuditAsync(context, actor.Id, vendorId, department.Id, name, "add", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    /// <summary>迅得侧默认标题：迅得 + 部门名 + 窗口（如「迅得电控研发窗口」），超长按列宽截断。</summary>
    internal static string DefaultInternalTitle(string departmentName)
    {
        var title = "迅得" + departmentName + "窗口";
        return title.Length <= 64 ? title : title[..64];
    }

    /// <summary>部门名不再写死「研发」之前的默认标题。</summary>
    internal const string LegacyInternalTitle = "迅得研发窗口";

    public async Task<OutsourceVendorSheetResponse> UpdateDepartmentAsync(
        CurrentUser actor, ulong vendorId, ulong departmentId, OutsourceDepartmentUpdate request, CancellationToken ct)
    {
        var internalTitle = NormalizeTitle(request.InternalTitle, "迅得表头");
        var vendorTitle = NormalizeTitle(request.VendorTitle, "厂商表头");
        var headerNote = NormalizeText(request.HeaderNote, MaximumHeaderNoteLength, "表头说明");
        var vendorHeaderNote = NormalizeText(request.VendorHeaderNote, MaximumHeaderNoteLength, "厂商表头说明");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var departments = await LockDepartmentsAsync(context, vendorId, ct);
        var department = departments.SingleOrDefault(d => d.Id == departmentId) ?? throw ApiException.NotFound("部门不存在");
        (await ScopeAsync(context, actor, ct)).Require(department.OrgId);
        if (request.ExpectedVersion != department.Version) throw ApiException.VersionConflict(VersionConflictMessage);
        department.InternalTitle = internalTitle;
        department.VendorTitle = vendorTitle;
        department.HeaderNote = headerNote;
        department.VendorHeaderNote = vendorHeaderNote;
        department.Version++;
        await context.SaveChangesAsync(ct);
        await WriteDepartmentAuditAsync(context, actor.Id, vendorId, department.Id, department.Name, "update", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> ReorderDepartmentsAsync(
        CurrentUser actor, ulong vendorId, OutsourceDepartmentOrder request, CancellationToken ct)
    {
        var ids = request.DepartmentIds ?? throw ApiException.BadRequest("请提供部门顺序");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var departments = await LockDepartmentsAsync(context, vendorId, ct);
        var scope = await ScopeAsync(context, actor, ct);
        // The order is shared by every department of the sheet; anyone who maintains one of them may rearrange the tabs.
        if (!departments.Any(d => scope.Covers(d.OrgId))) throw ApiException.Forbidden("只能调整含有本部门的联络表的部门顺序");
        if (ids.Length != departments.Count || ids.Distinct().Count() != ids.Length || !ids.ToHashSet().SetEquals(departments.Select(d => d.Id)))
            throw ApiException.VersionConflict(VersionConflictMessage);
        for (var i = 0; i < ids.Length; i++)
            departments.Single(d => d.Id == ids[i]).SortNo = (i + 1) * 10;
        await context.SaveChangesAsync(ct);
        await WriteDepartmentAuditAsync(context, actor.Id, vendorId, null, null, "order", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> DeleteDepartmentAsync(
        CurrentUser actor, ulong vendorId, ulong departmentId, OutsourceDepartmentDelete request, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var departments = await LockDepartmentsAsync(context, vendorId, ct);
        var department = departments.SingleOrDefault(d => d.Id == departmentId) ?? throw ApiException.NotFound("部门不存在");
        (await ScopeAsync(context, actor, ct)).Require(department.OrgId);
        if (request.ExpectedVersion != department.Version) throw ApiException.VersionConflict(VersionConflictMessage);
        var rowIds = await context.OutsourceVendorContactRows.Where(r => r.DepartmentId == departmentId).Select(r => r.Id).ToListAsync(ct);
        if (rowIds.Count > 0 && !request.Confirm) throw ApiException.BadRequest("该部门还有联络行，请确认后再删除");
        var columnIds = await context.OutsourceContactColumns.Where(c => c.DepartmentId == departmentId).Select(c => c.Id).ToListAsync(ct);
        if (columnIds.Count > 0)
            await context.OutsourceContactCells.Where(c => columnIds.Contains(c.ColumnId)).ExecuteDeleteAsync(ct);
        if (rowIds.Count > 0)
            await context.OutsourceVendorContactRows.Where(r => rowIds.Contains(r.Id)).ExecuteDeleteAsync(ct);
        await context.OutsourceContactColumns.Where(c => c.DepartmentId == departmentId).ExecuteDeleteAsync(ct);
        context.OutsourceContactDepartments.Remove(department);
        await context.SaveChangesAsync(ct);
        await WriteDepartmentAuditAsync(context, actor.Id, vendorId, departmentId, department.Name, "delete", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    private static string NormalizeTitle(string? title, string label)
    {
        var text = (title ?? "").Trim();
        if (text.Length is < 1 or > 64) throw ApiException.BadRequest($"{label}需为 1 到 64 个字");
        return text;
    }

    private static async Task<OutsourceVendorContactSheet?> LockSheetAsync(YfDbContext context, ulong vendorId, CancellationToken ct) =>
        await context.OutsourceVendorContactSheets
            .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={vendorId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);

    private static async Task<List<OutsourceContactDepartment>> LockDepartmentsAsync(YfDbContext context, ulong vendorId, CancellationToken ct) =>
        await context.OutsourceContactDepartments
            .FromSqlInterpolated($"SELECT * FROM outsource_contact_departments WHERE vendor_id={vendorId} FOR UPDATE")
            .ToListAsync(ct);

    private static void TouchSheet(
        YfDbContext context, ulong vendorId, OutsourceVendorContactSheet? sheet, ulong actorId, DateTime now)
    {
        if (sheet is null)
        {
            context.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
            {
                VendorId = vendorId, HeaderNote = "", VendorHeaderNote = "", Version = 1, UpdatedBy = actorId, UpdatedAt = now,
            });
            return;
        }
        sheet.Version++;
        sheet.UpdatedBy = actorId;
        sheet.UpdatedAt = now;
    }

    private Task WriteDepartmentAuditAsync(
        YfDbContext context, ulong actorId, ulong vendorId, ulong? departmentId, string? department, string action, CancellationToken ct) =>
        WriteAuditAsync(context, actorId, "OUTSOURCE_CONTACT_DEPARTMENT", "oem_company", vendorId,
            new { vendorId, departmentId, department, action }, ct);
}
