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
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static void Check(string? expected, string actual)
    {
        if (expected is not null && !StringComparer.Ordinal.Equals(expected, actual))
            throw ApiException.VersionConflict("资料或权限已被其他管理员修改，请重新打开后核对变更");
    }

    public static async Task<Dictionary<ulong, string>> RolesAsync(YfDbContext db, ulong[] ids,
        ILookup<ulong, ulong> permissions, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var scopes = (await db.RoleDataScopes.AsNoTracking().Where(x => ids.Contains(x.RoleId))
            .OrderBy(x => x.Domain).Select(x => new { x.RoleId, x.Domain, x.Scope }).ToArrayAsync(ct)).ToLookup(x => x.RoleId);
        var orgs = (await db.RoleDataScopeOrgs.AsNoTracking().Where(x => ids.Contains(x.RoleId))
            .OrderBy(x => x.Domain).ThenBy(x => x.OrgId).Select(x => new { x.RoleId, x.Domain, x.OrgId }).ToArrayAsync(ct)).ToLookup(x => x.RoleId);
        return ids.ToDictionary(id => id, id => Hash(new { id, Permissions = permissions[id].Order(), Scopes = scopes[id], Orgs = orgs[id] }));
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
