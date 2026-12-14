using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Identity;

public sealed class PermissionService
{
    public async Task<IReadOnlyList<string>> GetCodesAsync(MySqlConnection conn, MySqlTransaction? tx, ulong userId, CancellationToken ct)
    {
        return await AccessService.PermissionCodesAsync(conn, tx, userId, ct);
    }

    public async Task EnsureGrantableAsync(MySqlConnection conn, MySqlTransaction tx, CurrentUser actor,
        IReadOnlyCollection<ulong> ids, CancellationToken ct, IReadOnlySet<string>? exemptCodes = null)
    {
        AccessService.RequireInternal(actor);
        if (await AccessService.IsSystemAdminAsync(conn, tx, actor.Id, ct)) return;
        var distinct = ids.Distinct().ToArray();
        var owned = await GetCodesAsync(conn, tx, actor.Id, ct);
        await using var context = EfDb.Use(conn, tx);
        var requested = distinct.Length == 0
            ? Array.Empty<PermissionGuard>()
            : await context.Permissions.Where(permission => Enumerable.Contains(distinct, permission.Id))
                .Select(permission => new PermissionGuard(permission.Id, permission.Code, permission.Type)).ToArrayAsync(ct);
        if (requested.Length != distinct.Length) throw ApiException.Forbidden();
        // Module headings are not grants: nobody holds them, so they never limit what can be managed.
        EnsureCodesGrantable(owned, requested.Where(x => x.Type != "MENU").Select(x => x.Code), exemptCodes);
    }

    internal async Task EnsureCodesGrantableAsync(MySqlConnection conn, MySqlTransaction tx, CurrentUser actor,
        IReadOnlyCollection<string> codes, CancellationToken ct, IReadOnlySet<string>? exemptCodes = null)
    {
        AccessService.RequireInternal(actor);
        if (await AccessService.IsSystemAdminAsync(conn, tx, actor.Id, ct)) return;
        var owned = await GetCodesAsync(conn, tx, actor.Id, ct);
        EnsureCodesGrantable(owned, codes, exemptCodes);
    }

    public async Task EnsureManageRoleAsync(MySqlConnection conn, MySqlTransaction tx, CurrentUser actor, ulong roleId, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        if (await AccessService.IsSystemAdminAsync(conn, tx, actor.Id, ct)) return;
        await using var context = EfDb.Use(conn, tx);
        var role = await context.Roles.SingleOrDefaultAsync(role => role.Id == roleId, ct);
        if (role is null) throw ApiException.NotFound();
        if (role.IsBuiltIn && role.Name == BuiltInRoleNames.SystemAdministrator) throw ApiException.Forbidden();
        var supplierRestricted = role.IsBuiltIn && role.Name == PermissionDelegationPolicy.SupplierRoleName
            || await context.UserRoles.Where(userRole => userRole.RoleId == roleId)
                .Join(context.Users, userRole => userRole.UserId, user => user.Id, (_, user) => user.UserType)
                .AnyAsync(userType => userType == UserTypes.Supplier, ct);
        var ids = await context.RolePermissions.Where(rolePermission => rolePermission.RoleId == roleId)
            .Select(rolePermission => rolePermission.PermissionId).ToArrayAsync(ct);
        await EnsureGrantableAsync(conn, tx, actor, ids, ct,
            supplierRestricted ? PermissionDelegationPolicy.SupplierExclusivePermissionCodes : null);
    }

    public async Task<IReadOnlySet<ulong>> GetManageableRoleIdsAsync(MySqlConnection conn, MySqlTransaction? tx, CurrentUser actor, IReadOnlyCollection<ulong> roleIds, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        var distinct = roleIds.Distinct().ToArray();
        if (distinct.Length == 0) return new HashSet<ulong>();
        await using var context = EfDb.Use(conn, tx);
        if (await AccessService.IsSystemAdminAsync(conn, tx, actor.Id, ct))
            return (await context.Roles.Where(role => Enumerable.Contains(distinct, role.Id)).Select(role => role.Id).ToArrayAsync(ct)).ToHashSet();
        var owned = (await GetCodesAsync(conn, tx, actor.Id, ct)).ToArray();
        var supplierExemptions = PermissionDelegationPolicy.SupplierExclusivePermissionCodes.ToArray();
        var manageable = await context.Roles
            .Where(role => Enumerable.Contains(distinct, role.Id)
                && !(role.IsBuiltIn && role.Name == BuiltInRoleNames.SystemAdministrator)
                && !context.RolePermissions.Where(rolePermission => rolePermission.RoleId == role.Id)
                    .Join(context.Permissions.Where(permission => permission.Type != "MENU"), rolePermission => rolePermission.PermissionId, permission => permission.Id, (_, permission) => permission.Code)
                    .Any(code => !Enumerable.Contains(owned, code)
                        && !(Enumerable.Contains(supplierExemptions, code)
                            && (role.IsBuiltIn && role.Name == PermissionDelegationPolicy.SupplierRoleName
                                || context.UserRoles.Where(userRole => userRole.RoleId == role.Id)
                                    .Join(context.Users, userRole => userRole.UserId, user => user.Id, (_, user) => user.UserType)
                                    .Any(userType => userType == UserTypes.Supplier)))))
            .Select(role => role.Id).ToArrayAsync(ct);
        return manageable.ToHashSet();
    }

    public async Task EnsureManageUserAsync(MySqlConnection conn, MySqlTransaction tx, CurrentUser actor, ulong userId, CancellationToken ct)
    {
        AccessService.RequireInternal(actor);
        if (await AccessService.IsSystemAdminAsync(conn, tx, actor.Id, ct)) return;
        await using var context = EfDb.Use(conn, tx);
        var roleIds = await context.UserRoles.Where(userRole => userRole.UserId == userId).Select(userRole => userRole.RoleId).ToArrayAsync(ct);
        foreach (var roleId in roleIds)
            await EnsureManageRoleAsync(conn, tx, actor, roleId, ct);
        // Personal grants count too: nobody manages an account that was given something they do not hold.
        var granted = await context.UserPermissionOverrides.Where(item => item.UserId == userId && item.Effect == PermissionEffects.Grant)
            .Join(context.Permissions, item => item.PermissionId, permission => permission.Id, (_, permission) => permission.Code)
            .ToArrayAsync(ct);
        if (granted.Length > 0) await EnsureCodesGrantableAsync(conn, tx, actor, granted, ct);
    }

    private static void EnsureCodesGrantable(IReadOnlyCollection<string> owned, IEnumerable<string> requested,
        IReadOnlySet<string>? exemptCodes)
    {
        if (requested.Any(code => exemptCodes?.Contains(code) != true && !owned.Contains(code, StringComparer.Ordinal)))
            throw ApiException.Forbidden();
    }

    private sealed record PermissionGuard(ulong Id, string Code, string Type);
}
