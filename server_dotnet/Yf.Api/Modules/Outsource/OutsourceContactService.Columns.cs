using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceContactService
{
    private const int MaximumColumnsPerSide = 20;

    public async Task<OutsourceVendorSheetResponse> CreateColumnAsync(
        CurrentUser actor, ulong vendorId, ulong departmentId, OutsourceColumnCreate request, CancellationToken ct)
    {
        var side = NormalizeSide(request.Side);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var department = await LockDepartmentAsync(context, vendorId, departmentId, ct);
        (await ScopeAsync(context, actor, ct)).Require(department.OrgId);
        if (request.ExpectedVersion != department.Version) throw ApiException.VersionConflict(VersionConflictMessage);
        var columns = await context.OutsourceContactColumns.Where(c => c.DepartmentId == departmentId && c.Side == side).ToListAsync(ct);
        if (columns.Count >= MaximumColumnsPerSide) throw ApiException.BadRequest($"每一侧最多 {MaximumColumnsPerSide} 列");
        var names = columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var name = "窗口";
        if (names.Contains(name))
        {
            var n = 2;
            while (names.Contains("窗口" + n.ToString(System.Globalization.CultureInfo.InvariantCulture))) n++;
            name = "窗口" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var column = new OutsourceContactColumn
        {
            DepartmentId = departmentId,
            Side = side,
            Name = name,
            Kind = "people",
            SortNo = columns.Select(c => c.SortNo).DefaultIfEmpty(0).Max() + 10,
        };
        context.OutsourceContactColumns.Add(column);
        department.Version++;
        await context.SaveChangesAsync(ct);
        await WriteColumnAuditAsync(context, actor.Id, vendorId, departmentId, column.Id, name, "add", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> RenameColumnAsync(
        CurrentUser actor, ulong vendorId, ulong columnId, OutsourceColumnRename request, CancellationToken ct)
    {
        var name = NormalizeColumnName(request.Name);
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var column = await context.OutsourceContactColumns.SingleOrDefaultAsync(c => c.Id == columnId, ct)
            ?? throw ApiException.NotFound("列不存在");
        var department = await LockDepartmentAsync(context, vendorId, column.DepartmentId, ct);
        (await ScopeAsync(context, actor, ct)).Require(department.OrgId);
        if (request.ExpectedVersion != department.Version) throw ApiException.VersionConflict(VersionConflictMessage);
        var taken = await context.OutsourceContactColumns.AnyAsync(
            c => c.DepartmentId == column.DepartmentId && c.Side == column.Side && c.Id != column.Id && c.Name == name, ct);
        if (taken) throw ApiException.BadRequest("已有同名列");
        column.Name = name;
        department.Version++;
        await context.SaveChangesAsync(ct);
        await WriteColumnAuditAsync(context, actor.Id, vendorId, department.Id, column.Id, name, "rename", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> ReorderColumnsAsync(
        CurrentUser actor, ulong vendorId, ulong departmentId, OutsourceColumnOrder request, CancellationToken ct)
    {
        var side = NormalizeSide(request.Side);
        var ids = request.ColumnIds ?? throw ApiException.BadRequest("请提供列顺序");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var department = await LockDepartmentAsync(context, vendorId, departmentId, ct);
        (await ScopeAsync(context, actor, ct)).Require(department.OrgId);
        if (request.ExpectedVersion != department.Version) throw ApiException.VersionConflict(VersionConflictMessage);
        var columns = await context.OutsourceContactColumns.Where(c => c.DepartmentId == departmentId && c.Side == side).ToListAsync(ct);
        if (ids.Length != columns.Count || ids.Distinct().Count() != ids.Length || !ids.ToHashSet().SetEquals(columns.Select(c => c.Id)))
            throw ApiException.VersionConflict(VersionConflictMessage);
        for (var i = 0; i < ids.Length; i++)
            columns.Single(c => c.Id == ids[i]).SortNo = (i + 1) * 10;
        department.Version++;
        await context.SaveChangesAsync(ct);
        await WriteColumnAuditAsync(context, actor.Id, vendorId, departmentId, null, null, "order", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    public async Task<OutsourceVendorSheetResponse> DeleteColumnAsync(
        CurrentUser actor, ulong vendorId, ulong columnId, OutsourceColumnDelete request, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var writeLock = await LockContactWritesAsync(context, actor, ct);
        await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct, OutsourcePermissions.ContactManage);
        var column = await context.OutsourceContactColumns.SingleOrDefaultAsync(c => c.Id == columnId, ct)
            ?? throw ApiException.NotFound("列不存在");
        var department = await LockDepartmentAsync(context, vendorId, column.DepartmentId, ct);
        (await ScopeAsync(context, actor, ct)).Require(department.OrgId);
        if (request.ExpectedVersion != department.Version) throw ApiException.VersionConflict(VersionConflictMessage);
        if (column.Kind == "project") throw ApiException.BadRequest("项目列不能删除");
        if (!request.Confirm) throw ApiException.BadRequest("请确认后再删除列");
        await context.OutsourceContactCells.Where(c => c.ColumnId == columnId).ExecuteDeleteAsync(ct);
        context.OutsourceContactColumns.Remove(column);
        department.Version++;
        await context.SaveChangesAsync(ct);
        await WriteColumnAuditAsync(context, actor.Id, vendorId, department.Id, columnId, column.Name, "delete", ct);
        await tx.CommitAsync(ct);
        return await LoadSheetAsync(context, actor, vendorId, true, ct);
    }

    private static string NormalizeSide(string? side)
    {
        var text = (side ?? "").Trim();
        if (text is not ("INTERNAL" or "VENDOR")) throw ApiException.BadRequest("请选择迅得或外包一侧");
        return text;
    }

    private static string NormalizeColumnName(string? name)
    {
        var text = (name ?? "").Trim();
        if (text.Length is < 1 or > 32) throw ApiException.BadRequest("列名需为 1 到 32 个字");
        return text;
    }

    private static async Task<OutsourceContactDepartment> LockDepartmentAsync(
        YfDbContext context, ulong vendorId, ulong departmentId, CancellationToken ct)
    {
        var department = await context.OutsourceContactDepartments
            .FromSqlInterpolated($"SELECT * FROM outsource_contact_departments WHERE id={departmentId} AND vendor_id={vendorId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        return department ?? throw ApiException.NotFound("部门不存在");
    }

    private Task WriteColumnAuditAsync(
        YfDbContext context, ulong actorId, ulong vendorId, ulong departmentId, ulong? columnId, string? column, string action, CancellationToken ct) =>
        WriteAuditAsync(context, actorId, "OUTSOURCE_CONTACT_COLUMN", "oem_company", vendorId,
            new { vendorId, departmentId, columnId, column, action }, ct);
}
