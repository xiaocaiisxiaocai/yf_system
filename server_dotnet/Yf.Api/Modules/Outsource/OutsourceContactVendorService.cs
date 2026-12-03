using System.Data;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Read-only contact sheet for the ODM/OEM vendor portal (/api/v1/oem/contacts): only the signed-in vendor's own sheet,
/// active people only, no internal user ids, employee numbers or internal notes.
/// </summary>
public sealed class OutsourceContactVendorService(IDbContextFactory<YfDbContext> dbFactory)
{
    public async Task<OemContactSheetResponse> GetAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var account = await RequireVendorAsync(uow, actor, ct);
        return await LoadAsync(uow.Db, account.CompanyId, ct);
    }

    public async Task<OutsourceExport> ExportAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var account = await RequireVendorAsync(uow, actor, ct);
        var sheet = await LoadAsync(uow.Db, account.CompanyId, ct);
        var lines = sheet.Rows.Select(r => new OutsourceSheetExport.Line(
            r.Project, "", r.GroupChat, r.Remark, r.MergeUp,
            ToExport(r.InternalWindow), ToExport(r.InternalManager), ToExport(r.VendorWindow), ToExport(r.VendorManager))).ToArray();
        var bytes = OutsourceSheetExport.Build(sheet.VendorName, sheet.HandoffText, sheet.HeaderNote, lines, includeInternalNote: false);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)).ToString("yyyyMMdd");
        return new(bytes, $"对接联络表_{today}.xlsx");
    }

    private static OutsourceSheetExport.Person[] ToExport(OemSheetPersonResponse[] people) =>
        people.Select(p => new OutsourceSheetExport.Person(p.Name, p.Phone, p.Email, p.Wechat)).ToArray();

    private static async Task<OemAccountActor> RequireVendorAsync(OemUnitOfWork uow, OemActor actor, CancellationToken ct) =>
        await OemAuthorizer.RecheckAsync(uow, actor, ct) as OemAccountActor
            ?? throw ApiException.Forbidden("对接联络表请在外协模块中查看");

    private static async Task<OemContactSheetResponse> LoadAsync(YfDbContext db, ulong companyId, CancellationToken ct)
    {
        // Name, text, rows and people must come from one read view.
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var vendorName = await db.OemCompanies.AsNoTracking().Where(c => c.Id == companyId).Select(c => c.Name).SingleAsync(ct);
        var texts = await db.OutsourceVendorContactSheets.AsNoTracking()
            .Where(s => s.VendorId == companyId).Select(s => new { s.HandoffText, s.HeaderNote }).SingleOrDefaultAsync(ct);
        var handoff = texts?.HandoffText ?? "";
        var headerNote = texts?.HeaderNote ?? "";
        var rows = await db.OutsourceVendorContactRows.AsNoTracking()
            .Where(r => r.VendorId == companyId).OrderBy(r => r.SortNo).ThenBy(r => r.Id).ToArrayAsync(ct);
        if (rows.Length == 0) return new(vendorName, handoff, headerNote, []);

        var rowIds = rows.Select(r => r.Id).ToArray();
        var links = await (
            from link in db.OutsourceVendorContactRowPeople.AsNoTracking()
            where rowIds.Contains(link.RowId)
            join p in db.OutsourceContactPeople.AsNoTracking() on link.PersonId equals p.Id
            where p.Status == AccountStatuses.Active
                && (p.ScopeType == ContactPersonScopes.Internal
                    || (p.ScopeType == ContactPersonScopes.Vendor && p.VendorId == companyId))
            orderby link.SortNo, p.Id
            select new { link.RowId, link.Slot, Person = new OemSheetPersonResponse(p.Kind, p.Name, p.Phone, p.Email, p.Wechat) }
        ).ToArrayAsync(ct);

        OemSheetPersonResponse[] Slot(ulong rowId, string slot) =>
            links.Where(x => x.RowId == rowId && x.Slot == slot).Select(x => x.Person).ToArray();

        return new(vendorName, handoff, headerNote, rows.Select(r => new OemSheetRowResponse(
            r.Id, r.Project, r.GroupChat, r.Remark, r.MergeUp,
            Slot(r.Id, ContactSlots.InternalWindow), Slot(r.Id, ContactSlots.InternalManager),
            Slot(r.Id, ContactSlots.VendorWindow), Slot(r.Id, ContactSlots.VendorManager))).ToArray());
    }
}
