using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Announcements;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Who may change which department of a contact sheet. <c>outsource:contact_manage</c> only says that someone maintains contact sheets;
/// a sheet department stands for an organisation department, and only that department's members (people in it or in one of its
/// sections) may change it. System administrators change every department, including ones not tied to an organisation yet.
/// </summary>
internal sealed record ContactScope(bool IsAdministrator, ulong? OrgId)
{
    public bool Covers(ulong? departmentOrgId) =>
        IsAdministrator || (departmentOrgId is ulong id && OrgId == id);

    public void Require(ulong? departmentOrgId)
    {
        if (!Covers(departmentOrgId)) throw ApiException.Forbidden("只能修改本部门的对接联络表");
    }

    public void RequireAdministrator()
    {
        if (!IsAdministrator) throw ApiException.Forbidden("该操作涉及整份联络表，仅系统管理员可以执行");
    }
}

public sealed partial class OutsourceContactService
{
    private static async Task<ContactScope> ScopeAsync(YfDbContext context, CurrentUser actor, CancellationToken ct)
    {
        var transaction = context.Database.CurrentTransaction is null ? null : context.Database.RequireTransaction();
        var administrator = await AccessService.IsSystemAdminAsync(context.Database.Connection(), transaction, actor.Id, ct);
        if (administrator) return new ContactScope(true, null);
        var own = await AnnouncementOrganization.DepartmentAsync(context, actor.Id, ct);
        return new ContactScope(false, own?.Id);
    }

    /// <summary>The organisation of the department a row sits in; null for a row that belongs to no department (administrators only).</summary>
    private static async Task<ulong?> OrgOfRowAsync(YfDbContext context, OutsourceVendorContactRow row, CancellationToken ct) =>
        row.DepartmentId is ulong departmentId
            ? await context.OutsourceContactDepartments.AsNoTracking().Where(d => d.Id == departmentId).Select(d => d.OrgId).SingleOrDefaultAsync(ct)
            : null;

    /// <summary>The organisation departments the caller may add to a vendor's sheet.</summary>
    public async Task<OutsourceContactOrgOption[]> ListOrgDepartmentsAsync(CurrentUser actor, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeReadAsync(context, actor, ct);
        var scope = await ScopeAsync(context, actor, ct);
        var departments = context.Departments.AsNoTracking().Where(d => d.Kind == "DEPARTMENT" && d.Status == AccountStatuses.Active);
        if (!scope.IsAdministrator) departments = departments.Where(d => d.Id == scope.OrgId);
        return await departments.OrderBy(d => d.Name).ThenBy(d => d.Id)
            .Select(d => new OutsourceContactOrgOption(d.Id, d.Name)).ToArrayAsync(ct);
    }
}
