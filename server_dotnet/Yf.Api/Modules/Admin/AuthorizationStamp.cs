using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Admin;

/// <summary>
/// Fingerprint only editable state. Login timestamps and password hashes never enter the token.
/// Re-read under the management gate, in the same transaction as the write. Page reads are batched.
/// </summary>
internal static class AuthorizationStamp
{
    internal static string OrganizationVersion(IEnumerable<Department> nodes) =>
        Hash(nodes.OrderBy(d => d.Id).Select(d => new { d.Id, d.Name, d.ParentId, d.LeaderAccountId, d.Status, d.Kind }).ToArray());

    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static void Check(string? expected, string actual)
    {
        if (expected is not null && !StringComparer.Ordinal.Equals(expected, actual))
            throw ApiException.VersionConflict("资料或权限已被其他管理员修改，请重新打开后核对变更");
    }

    internal static async Task<string> ScopeVersionAsync(YfDbContext db, ulong roleId, CancellationToken ct)
    {
        var role = await db.Roles.Where(r => r.Id == roleId).Select(r => new { r.Id, r.Status, r.IsBuiltIn, r.Name }).SingleOrDefaultAsync(ct);
        var grants = await db.RolePermissions.Where(p => p.RoleId == roleId).OrderBy(p => p.PermissionId).Select(p => p.PermissionId).ToArrayAsync(ct);
        var defaults = await db.RoleDataScopes.Where(x => x.RoleId == roleId).OrderBy(x => x.Domain).Select(x => new { x.Domain, x.Scope }).ToArrayAsync(ct);
        var orgs = await db.RoleDataScopeOrgs.Where(x => x.RoleId == roleId).OrderBy(x => x.Domain).ThenBy(x => x.OrgId).Select(x => new { x.Domain, x.OrgId }).ToArrayAsync(ct);
        return Hash(new { role, grants, defaults, orgs, Tree = await OrganizationVersionAsync(db, ct) });
    }

    internal static async Task<string> OrganizationVersionAsync(YfDbContext db, CancellationToken ct) =>
        Hash(await db.Departments.OrderBy(d => d.Id)
            .Select(d => new { d.Id, d.Name, d.ParentId, d.LeaderAccountId, d.Status, d.Kind }).ToArrayAsync(ct));

    public static async Task<Dictionary<ulong, (string Version, RoleOverrideCount[] Counts)>> RolesAsync(YfDbContext db, ulong[] ids,
        ILookup<ulong, ulong> permissions, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var scopes = (await db.RoleDataScopes.AsNoTracking().Where(x => ids.Contains(x.RoleId))
            .OrderBy(x => x.Domain).Select(x => new { x.RoleId, x.Domain, x.Scope }).ToArrayAsync(ct)).ToLookup(x => x.RoleId);
        var orgs = (await db.RoleDataScopeOrgs.AsNoTracking().Where(x => ids.Contains(x.RoleId))
            .OrderBy(x => x.Domain).ThenBy(x => x.OrgId).Select(x => new { x.RoleId, x.Domain, x.OrgId }).ToArrayAsync(ct)).ToLookup(x => x.RoleId);
        var members = (await db.UserRoles.Where(x => ids.Contains(x.RoleId))
            .OrderBy(x => x.UserId).Select(x => new { x.UserId, x.RoleId }).ToArrayAsync(ct)).ToLookup(x => x.RoleId, x => x.UserId);
        var exceptions = (await (from member in db.UserRoles
                                join adjustment in db.UserPermissionOverrides on member.UserId equals adjustment.UserId
                                where ids.Contains(member.RoleId)
                                orderby member.UserId, adjustment.PermissionId
                                select new { member.RoleId, member.UserId, adjustment.PermissionId, adjustment.Effect })
            .ToArrayAsync(ct)).ToLookup(x => x.RoleId);
        var tree = await OrganizationVersionAsync(db, ct);
        return ids.ToDictionary(id => id, id => (
            Hash(new { id, Permissions = permissions[id].Order(), Scopes = scopes[id], Orgs = orgs[id],
                Members = members[id], Exceptions = exceptions[id], tree }),
            exceptions[id].GroupBy(x => x.PermissionId).Select(group => new RoleOverrideCount(group.Key,
                group.Count(x => x.Effect == PermissionEffects.Grant), group.Count(x => x.Effect == PermissionEffects.Deny))).ToArray()));
    }

    public static async Task<Dictionary<ulong, string>> UsersAsync(YfDbContext db, IReadOnlyList<User> users,
        ILookup<ulong, ulong> roles, CancellationToken ct)
    {
        if (users.Count == 0) return [];
        var ids = users.Select(x => x.Id).ToArray();
        var scopes = (await db.UserDataScopes.AsNoTracking().Where(x => ids.Contains(x.UserId))
            .OrderBy(x => x.Domain).Select(x => new { x.UserId, x.Domain, x.Scope }).ToArrayAsync(ct)).ToLookup(x => x.UserId);
        var orgs = (await db.UserDataScopeOrgs.AsNoTracking().Where(x => ids.Contains(x.UserId))
            .OrderBy(x => x.Domain).ThenBy(x => x.OrgId).Select(x => new { x.UserId, x.Domain, x.OrgId }).ToArrayAsync(ct)).ToLookup(x => x.UserId);
        var overrides = (await db.UserPermissionOverrides.AsNoTracking().Where(x => ids.Contains(x.UserId))
            .OrderBy(x => x.PermissionId).Select(x => new { x.UserId, x.PermissionId, x.Effect }).ToArrayAsync(ct)).ToLookup(x => x.UserId);
        var owners = (await db.OutsourceTypeOwnerUsers.AsNoTracking().Where(x => ids.Contains(x.UserId))
            .OrderBy(x => x.Action).ThenBy(x => x.TypeId).Select(x => new { x.UserId, x.Action, x.TypeId }).ToArrayAsync(ct)).ToLookup(x => x.UserId);
        return users.ToDictionary(x => x.Id, x => Hash(new
        {
            x.Id, x.RealName, x.Email, x.Status, x.NetworkScope, x.DepartmentId, Roles = roles[x.Id].Order(),
            Scopes = scopes[x.Id], Orgs = orgs[x.Id], Overrides = overrides[x.Id], Owners = owners[x.Id]
        }));
    }
}
