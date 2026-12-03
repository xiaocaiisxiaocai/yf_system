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
            foreach (var row in rows)
            {
                if (row.Version != edits.Single(e => e.RowId == row.Id).ExpectedVersion)
                    throw ApiException.VersionConflict("联络表数据已被他人修改，请刷新后重试");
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
        var lines = sheet.Rows.Select(r => new OutsourceSheetExport.Line(
            r.VendorProject.Length > 0 ? r.VendorProject : r.Project, "", r.GroupChat, r.Remark, r.MergeUp,
            r.InternalWindow, r.InternalManager, r.VendorWindow, r.VendorManager, "", r.Handoff)).ToArray();
        var bytes = OutsourceSheetExport.Build(sheet.VendorName, sheet.VendorHeaderNote, lines, includeInternalNote: false);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyyMMdd");
        return new(bytes, $"对接联络表_{today}.xlsx");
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
        if (rows.Length == 0) return new(vendorName, headerNote, vendorHeaderNote, version, []);

        return new(vendorName, headerNote, vendorHeaderNote, version, rows.Select(r => new OemSheetRowResponse(
            r.Id, r.Project, r.GroupChat, r.Remark, r.MergeUp,
            r.InternalWindow, r.InternalManager, r.VendorWindow, r.VendorManager, r.VendorProject, r.Version, r.Handoff)).ToArray());
    }
}
