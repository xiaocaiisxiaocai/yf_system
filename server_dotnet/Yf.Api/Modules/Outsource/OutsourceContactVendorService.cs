using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Oem.Common;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Read-only contact sheet for the ODM/OEM vendor portal (/api/v1/oem/contacts): only the signed-in vendor's own sheet,
/// no internal user ids, employee numbers or internal notes.
/// </summary>
public sealed class OutsourceContactVendorService(IDbContextFactory<YfDbContext> dbFactory, OemAuditWriter audit)
{
    /// <summary>The vendor edits the sheet's header note (URL, department managers…) of its own company; nothing else on the sheet.</summary>
    public async Task<OemContactSheetResponse> SaveHeaderNoteAsync(
        OemActor actor, OutsourceSheetHeaderNoteUpdate request, CancellationToken ct)
    {
        var text = OutsourceContactService.NormalizeText(request.HeaderNote, OutsourceContactService.MaximumHeaderNoteLength, "表头说明");
        // Same lease the internal writers take (on its own connection, before any transaction), so a first-time insert cannot race.
        await using var leaseDb = await dbFactory.CreateDbContextAsync(ct);
        await leaseDb.Database.OpenConnectionAsync(ct);
        await using var lease = await MySqlNamedLock.TryAcquireAsync(
            leaseDb.Database.Connection(), MySqlNamedLock.Name("contact-sheets", leaseDb.Database.Connection().Database), 10, ct)
            ?? throw ApiException.Conflict("联络表正在更新，请稍后重试");
        await using (var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct))
        {
            var account = await RequireVendorAsync(uow, actor, ct);
            if (request.DepartmentId is ulong departmentId)
            {
                var department = await uow.Db.OutsourceContactDepartments
                    .FromSqlInterpolated($"SELECT * FROM outsource_contact_departments WHERE id={departmentId} AND vendor_id={account.CompanyId} FOR UPDATE")
                    .SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("部门不存在");
                if (request.ExpectedVersion is { } expected && expected != department.Version)
                    throw ApiException.VersionConflict("联络表数据已被他人修改，请刷新后重试");
                department.VendorHeaderNote = text;
                department.Version++;
                await uow.Db.SaveChangesAsync(ct);
                await audit.WriteAsync(uow, account, "OUTSOURCE_CONTACT_SHEET", "oem_company", account.CompanyId,
                    new { targetName = "厂商表头说明", operation = "VENDOR_HEADER_NOTE", side = "VENDOR", departmentId, length = text.Length }, ct);
                await uow.CommitAsync(ct);
                return await GetAsync(actor, ct);
            }
            var sheet = await uow.Db.OutsourceVendorContactSheets
                .FromSqlInterpolated($"SELECT * FROM outsource_vendor_contact_sheets WHERE vendor_id={account.CompanyId} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (sheet is null)
            {
                if (request.ExpectedVersion is > 0) throw ApiException.VersionConflict("联络表数据已被他人修改，请刷新后重试");
                uow.Db.OutsourceVendorContactSheets.Add(new OutsourceVendorContactSheet
                {
                    VendorId = account.CompanyId, HeaderNote = "", VendorHeaderNote = text, Version = 1, UpdatedBy = null, UpdatedAt = uow.Now,
                });
            }
            else
            {
                if (request.ExpectedVersion is { } expected && expected != sheet.Version)
                    throw ApiException.VersionConflict("联络表数据已被他人修改，请刷新后重试");
                sheet.VendorHeaderNote = text;
                sheet.Version += 1;
                sheet.UpdatedBy = null;
                sheet.UpdatedAt = uow.Now;
            }
            await uow.Db.SaveChangesAsync(ct);
            await audit.WriteAsync(uow, account, "OUTSOURCE_CONTACT_SHEET", "oem_company", account.CompanyId,
                new { targetName = "厂商表头说明", operation = "VENDOR_HEADER_NOTE", side = "VENDOR", length = text.Length }, ct);
            await uow.CommitAsync(ct);
        }
        return await GetAsync(actor, ct);
    }

    public async Task<OemContactSheetResponse> GetAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var account = await RequireVendorAsync(uow, actor, ct);
        return await LoadAsync(uow.Db, account.CompanyId, ct);
    }

    /// <summary>The vendor sets its own name for one or more of its rows (a merged cell covers several); an empty name falls back to the internal project name.</summary>
    public async Task<OemContactSheetResponse> SaveVendorProjectAsync(
        OemActor actor, OemVendorProjectUpdate request, CancellationToken ct)
    {
        var edits = request.Rows ?? [];
        if (edits.Length == 0) throw ApiException.BadRequest("没有要保存的项目");
        if (edits.Length > 200 || edits.Select(e => e.RowId).Distinct().Count() != edits.Length) throw ApiException.BadRequest("项目行不正确");
        var text = OutsourceContactService.NormalizeText(request.VendorProject, 64, "项目名");
        // Same lease the internal writers take (on its own connection, before any transaction), so a first-time insert cannot race.
        await using var leaseDb = await dbFactory.CreateDbContextAsync(ct);
        await leaseDb.Database.OpenConnectionAsync(ct);
        await using var lease = await MySqlNamedLock.TryAcquireAsync(
            leaseDb.Database.Connection(), MySqlNamedLock.Name("contact-sheets", leaseDb.Database.Connection().Database), 10, ct)
            ?? throw ApiException.Conflict("联络表正在更新，请稍后重试");
        await using (var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct))
        {
            var account = await RequireVendorAsync(uow, actor, ct);
            var ids = edits.Select(e => e.RowId).ToArray();
            var rows = await uow.Db.OutsourceVendorContactRows
                .Where(r => r.VendorId == account.CompanyId && ids.Contains(r.Id)).ToListAsync(ct);
            if (rows.Count != ids.Length) throw ApiException.VersionConflict("联络表数据已被他人修改，请刷新后重试");
            OutsourceContactColumn? requested = null;
            if (request.ColumnId is ulong columnId)
            {
                requested = await uow.Db.OutsourceContactColumns.SingleOrDefaultAsync(c => c.Id == columnId
                    && uow.Db.OutsourceContactDepartments.Any(d => d.Id == c.DepartmentId && d.VendorId == account.CompanyId), ct)
                    ?? throw ApiException.BadRequest("该列已不在");
                if (requested.Kind != "vendorProject" || requested.Side != "VENDOR"
                    || rows.Any(row => row.DepartmentId != requested.DepartmentId))
                    throw ApiException.BadRequest("厂商只能修改同一部门的厂商项目名");
            }
            foreach (var row in rows)
            {
                if (row.Version != edits.Single(e => e.RowId == row.Id).ExpectedVersion)
                    throw ApiException.VersionConflict("联络表数据已被他人修改，请刷新后重试");
                if (requested is null && row.DepartmentId is null)
                {
                    row.VendorProject = text;
                    row.Version += 1;
                    row.UpdatedBy = null;
                    row.UpdatedAt = uow.Now;
                    continue;
                }
                var column = requested ?? await uow.Db.OutsourceContactColumns.FirstOrDefaultAsync(
                    c => c.DepartmentId == row.DepartmentId && c.Side == "VENDOR" && c.Kind == "vendorProject"
                        && uow.Db.OutsourceContactDepartments.Any(d => d.Id == c.DepartmentId && d.VendorId == account.CompanyId), ct)
                    ?? throw ApiException.BadRequest("该列已不在");
                if (column.Kind != "vendorProject") throw ApiException.BadRequest("厂商只能修改自己的项目名");
                var cell = await uow.Db.OutsourceContactCells.SingleOrDefaultAsync(c => c.RowId == row.Id && c.ColumnId == column.Id, ct)
                    ?? uow.Db.OutsourceContactCells.Add(new OutsourceContactCell { RowId = row.Id, ColumnId = column.Id }).Entity;
                cell.Text = text;
                row.VendorProject = text;
                row.Version += 1;
                row.UpdatedBy = null;
                row.UpdatedAt = uow.Now;
            }
            await uow.Db.SaveChangesAsync(ct);
            await audit.WriteAsync(uow, account, "OUTSOURCE_CONTACT_ROW_EDIT", "oem_company", account.CompanyId,
                new { targetName = "厂商项目名", operation = "VENDOR_PROJECT", side = "VENDOR", rows = rows.Count }, ct);
            await uow.CommitAsync(ct);
        }
        return await GetAsync(actor, ct);
    }

    public async Task<OutsourceExport> ExportAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var account = await RequireVendorAsync(uow, actor, ct);
        var sheet = await LoadAsync(uow.Db, account.CompanyId, ct);
        var bytes = OutsourceSheetExport.BuildDepartments(new OutsourceVendorSheetResponse(
            account.CompanyId, sheet.VendorName, sheet.HeaderNote, sheet.VendorHeaderNote, sheet.Version, [], false, sheet.Departments),
            preferVendorProject: true);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyyMMdd");
        var fileName = $"对接联络表_{today}.xlsx";
        await audit.WriteAsync(uow, account, "OUTSOURCE_CONTACT_EXPORT", "oem_company", account.CompanyId,
            new { targetName = sheet.VendorName, fileName }, ct);
        return new(bytes, fileName);
    }

    private static async Task<OemAccountActor> RequireVendorAsync(OemUnitOfWork uow, OemActor actor, CancellationToken ct) =>
        await OemAuthorizer.RecheckAsync(uow, actor, ct) as OemAccountActor
            ?? throw ApiException.Forbidden("对接联络表请在外协模块中查看");

    private static async Task<OemContactSheetResponse> LoadAsync(YfDbContext db, ulong companyId, CancellationToken ct)
    {
        // Name, text and rows must come from one read view.
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var vendorName = await db.OemCompanies.AsNoTracking().Where(c => c.Id == companyId).Select(c => c.Name).SingleAsync(ct);
        var texts = await db.OutsourceVendorContactSheets.AsNoTracking()
            .Where(s => s.VendorId == companyId).Select(s => new { s.HeaderNote, s.VendorHeaderNote, s.Version }).SingleOrDefaultAsync(ct);
        var headerNote = texts?.HeaderNote ?? "";
        var vendorHeaderNote = texts?.VendorHeaderNote ?? "";
        var version = texts?.Version ?? 0u;
        var rows = await db.OutsourceVendorContactRows.AsNoTracking()
            .Where(r => r.VendorId == companyId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToArrayAsync(ct);
        var departments = await db.OutsourceContactDepartments.AsNoTracking()
            .Where(d => d.VendorId == companyId).OrderBy(d => d.SortNo).ThenBy(d => d.Id).ToArrayAsync(ct);
        var departmentIds = departments.Select(d => d.Id).ToArray();
        var columns = departmentIds.Length == 0 ? [] : await db.OutsourceContactColumns.AsNoTracking()
            .Where(c => departmentIds.Contains(c.DepartmentId)).OrderBy(c => c.SortNo).ThenBy(c => c.Id).ToArrayAsync(ct);
        var rowIds = rows.Select(r => r.Id).ToArray();
        var cells = rowIds.Length == 0 ? [] : await db.OutsourceContactCells.AsNoTracking().Where(c => rowIds.Contains(c.RowId)).ToArrayAsync(ct);
        var departmentResponses = departments.Select(d =>
        {
            var own = columns.Where(c => c.DepartmentId == d.Id).ToArray();
            var ownIds = own.Select(c => c.Id).ToHashSet();
            return new OutsourceContactDepartmentResponse(
                d.Id, d.Name, d.Version, d.InternalTitle, d.VendorTitle, d.HeaderNote, d.VendorHeaderNote,
                own.Where(c => c.Side == "INTERNAL").Select(c => new OutsourceContactColumnResponse(c.Id, c.Name, c.Kind, c.SortNo)).ToArray(),
                own.Where(c => c.Side == "VENDOR").Select(c => new OutsourceContactColumnResponse(c.Id, c.Name, c.Kind, c.SortNo)).ToArray(),
                rows.Where(r => r.DepartmentId == d.Id).Select(r => new OutsourceContactDepartmentRowResponse(
                    r.Id, r.Version,
                    cells.Where(c => c.RowId == r.Id && ownIds.Contains(c.ColumnId))
                        .Select(c => new OutsourceContactCellResponse(c.ColumnId, c.Text, c.MergeUp != 0, c.MergeLeft != 0)).ToArray())).ToArray());
        }).ToArray();
        var flat = rows.Select(r => new OemSheetRowResponse(
            r.Id, r.Project, r.GroupChat, r.Remark, r.MergeUp,
            r.InternalWindow, r.InternalManager, r.VendorWindow, r.VendorManager, r.VendorProject, r.Version, r.Handoff)).ToArray();
        return new(vendorName, headerNote, vendorHeaderNote, version, flat, departmentResponses);
    }
}
