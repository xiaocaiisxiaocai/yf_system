using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;

namespace Yf.Api.Modules.Oem.Admin;

public sealed record OemCompanyExportRow(string Name, string? Remark, string Status,
    long AccountCount, long ActiveAccountCount, long ContactCount);
public sealed record OemAccountExportRow(string CompanyName, string EmployeeNo, string Status, DateTime? LastLoginAt);
public sealed record OemContactExportRow(string CompanyName, string Name, string? Email, int SortNo, string Status);

public sealed partial class OemDirectoryService
{
    private static IQueryable<OemCompany> FilterCompanies(OemUnitOfWork uow, string? keyword, string? status)
    {
        var query = uow.Db.OemCompanies.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var pattern = QueryValues.ContainsPattern(keyword.Trim());
            query = query.Where(company => EF.Functions.Like(company.Name, pattern, QueryValues.LikeEscape));
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = OemStatus.Normalize(status);
            query = query.Where(company => company.Status == normalized);
        }
        return query;
    }

    public async Task<OemCompanyExportRow[]> ExportCompaniesAsync(OemActor actor, string? keyword, string? status, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.CompanyManage, OemPermissions.CompanyExport, ct);
        var rows = await FilterCompanies(uow, keyword, status)
            .OrderBy(company => company.SortNo).ThenBy(company => company.Id)
            .Select(company => new OemCompanyExportRow(company.Name, company.Remark, company.Status,
                uow.Db.OemAccounts.LongCount(account => account.OemCompanyId == company.Id),
                uow.Db.OemAccounts.LongCount(account => account.OemCompanyId == company.Id && account.Status == OemStatus.Active),
                uow.Db.OemCompanyContacts.LongCount(contact => contact.OemCompanyId == company.Id)))
            .ToArrayAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_EXPORT", "oem_company", null, new { count = rows.Length }, ct);
        await uow.CommitAsync(ct);
        return rows;
    }

    public async Task<OemAccountExportRow[]> ExportAccountsAsync(OemActor actor, string? keyword, string? status, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.AccountManage, OemPermissions.AccountExport, ct);
        var rows = await (from company in FilterCompanies(uow, keyword, status)
                          join account in uow.Db.OemAccounts.AsNoTracking() on company.Id equals account.OemCompanyId
                          orderby company.SortNo, company.Id, account.Id
                          select new OemAccountExportRow(company.Name, account.EmployeeNo, account.Status, account.LastLoginAt))
            .ToArrayAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_ACCOUNT_EXPORT", "oem_account", null, new { count = rows.Length }, ct);
        await uow.CommitAsync(ct);
        return rows;
    }

    public async Task<OemContactExportRow[]> ExportContactsAsync(OemActor actor, string? keyword, string? status, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await RequireDirectoryActionAsync(uow, actor, OemPermissions.ContactManage, OemPermissions.ContactExport, ct);
        var rows = await (from company in FilterCompanies(uow, keyword, status)
                          join contact in uow.Db.OemCompanyContacts.AsNoTracking() on company.Id equals contact.OemCompanyId
                          orderby company.SortNo, company.Id, contact.SortNo, contact.Id
                          select new OemContactExportRow(company.Name, contact.Name, contact.Email, contact.SortNo, contact.Status))
            .ToArrayAsync(ct);
        await audit.WriteAsync(uow, current, "OEM_COMPANY_CONTACT_EXPORT", "oem_company_contact", null, new { count = rows.Length }, ct);
        await uow.CommitAsync(ct);
        return rows;
    }
}
