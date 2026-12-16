using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Admin;

public sealed record UserScopePreviewRequest(
    [property: JsonRequired] ulong RoleId, [property: JsonRequired] ulong DepartmentId,
    ulong? UserId = null, IReadOnlyList<DataScopeEntry>? Scopes = null,
    IReadOnlyList<PermissionOverride>? PermissionOverrides = null);

public sealed record UserScopePreviewResponse(
    string Domain, string EffectiveScope, string EffectiveScopeLabel, string Source, string[] OrganizationNames, string ScopeVersion);

public sealed partial class UserService
{
    /// <summary>Resolve the proposed profile without persisting a role, a membership or a permission.</summary>
    public async Task<UserScopePreviewResponse[]> PreviewScopesAsync(
        CurrentUser actor, UserScopePreviewRequest request, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var connection = db.Database.Connection();
        await AccessService.RequirePermissionAsync(connection, db.Database.RequireTransaction(), actor,
            request.UserId.HasValue ? "user:manage" : "user:create", ct);
        var id = request.UserId ?? 0;
        if (request.UserId.HasValue && !await db.Users.AnyAsync(u => u.Id == id && u.UserType == UserTypes.Internal, ct))
            throw ApiException.NotFound();
        if (request.UserId.HasValue) await RequireUserReadAsync(db, actor, ct);
        var version = await AuthorizationStamp.ScopeVersionAsync(db, request.RoleId, ct);
        var newRole = !request.UserId.HasValue || !await db.UserRoles.AnyAsync(x => x.UserId == id && x.RoleId == request.RoleId, ct);
        if ((newRole && request.UserId.HasValue) || request.Scopes is not null || request.PermissionOverrides is not null)
            await AccessService.RequirePermissionAsync(connection, db.Database.RequireTransaction(), actor, "user:grant", ct);
        if (newRole)
        {
            if (!(await permissionCeiling.GetManageableRoleIdsAsync(connection, db.Database.RequireTransaction(), actor, [request.RoleId], ct)).Contains(request.RoleId))
                throw ApiException.Forbidden();
            await EnsureRoleAssignableAsync(db, request.RoleId, ct);
        }
        await DepartmentService.EnsureActiveAsync(db, request.DepartmentId, ct);
        var role = await db.Roles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.RoleId && x.Status == AccountStatuses.Active, ct);
        var admin = role is { IsBuiltIn: true, Name: BuiltInRoleNames.SystemAdministrator };
        var roleId = role?.Id ?? 0;
        var local = await db.UserDataScopes.Where(x => x.UserId == id).ToDictionaryAsync(x => x.Domain, x => x.Scope, ct);
        var ownOrgs = await DataScopeOrgs.UserOrgsAsync(db, id, ct);
        var defaults = await db.RoleDataScopes.Where(x => x.RoleId == roleId).ToDictionaryAsync(x => x.Domain, x => x.Scope, ct);
        var roleOrgs = await DataScopeOrgs.RoleOrgsAsync(db, roleId, ct);
        if (request.Scopes is not null)
        {
            if (request.Scopes.Any(x => x is null)) throw ApiException.BadRequest("数据范围不能为空");
            ValidateScopeEntries(request.Scopes);
        }
        var changes = request.Scopes?.ToDictionary(x => x.Domain) ?? [];
        var manager = admin || await PreviewAnnouncementManagerAsync(db, id, roleId, request.PermissionOverrides, ct);
        var organizations = await db.Departments.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.ParentId, x.Status, x.LeaderAccountId, x.Kind, x.Name }).ToArrayAsync(ct);
        var tree = new DataScopeService.ScopeTree(organizations.Select(x =>
            new DataScopeService.OrgNode(x.Id, x.ParentId, x.Status, x.LeaderAccountId, x.Kind)).ToArray());
        return DataScopeDomains.All.Select(domain =>
        {
            var change = changes.GetValueOrDefault(domain);
            var personal = change is not null ? change.Scope : local.GetValueOrDefault(domain);
            var inherited = defaults.GetValueOrDefault(domain);
            var fixedRange = admin && domain == DataScopeDomains.OemTransfer;
            var scope = fixedRange ? DataScopeValues.All : tree.Scope(domain, id, personal ?? inherited, manager);
            var chosen = personal is null ? roleOrgs[domain] : change?.OrgIds ?? ownOrgs[domain];
            var range = tree.Resolve(domain, id, scope, request.DepartmentId, chosen);
            var source = fixedRange ? "系统管理员" : personal is not null ? "个人指定"
                : inherited is not null ? "角色默认" : !range.IsOrg ? "系统默认"
                : domain == DataScopeDomains.Announcement ? "公告权限默认" : "主管默认";
            var names = organizations.Where(x => range.OrgIds.Contains(x.Id)
                && (domain != DataScopeDomains.Announcement || x.Kind == "DEPARTMENT")).Select(x => x.Name).ToArray();
            return new UserScopePreviewResponse(domain, range.Scope, DataScopeValues.Label(scope), source, names, version);
        }).ToArray();
    }

    private static async Task<bool> PreviewAnnouncementManagerAsync(YfDbContext db, ulong id, ulong roleId,
        IReadOnlyList<PermissionOverride>? changes, CancellationToken ct)
    {
        if (changes is not null && (changes.Count > 500 || changes.Any(x => x is null
            || x.Effect is not (PermissionEffects.Grant or PermissionEffects.Deny))
            || changes.Select(x => x.PermissionId).Distinct().Count() != changes.Count))
            throw ApiException.BadRequest("个人权限调整无效");
        var effects = changes?.ToDictionary(x => x.PermissionId, x => x.Effect)
            ?? await db.UserPermissionOverrides.Where(x => x.UserId == id).ToDictionaryAsync(x => x.PermissionId, x => x.Effect, ct);
        var management = await db.Permissions.Where(p => Enumerable.Contains(DataScopeService.AnnouncementPermissions, p.Code))
            .Select(p => new { p.Id, FromRole = db.RolePermissions.Any(x => x.RoleId == roleId && x.PermissionId == p.Id) })
            .ToArrayAsync(ct);
        return management.Any(p => effects.TryGetValue(p.Id, out var effect) ? effect == PermissionEffects.Grant : p.FromRole);
    }
}
