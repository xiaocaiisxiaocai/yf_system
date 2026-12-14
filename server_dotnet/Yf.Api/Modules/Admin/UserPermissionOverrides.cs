using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Admin;

/// <summary>
/// Per-account adjustments of permissions (个人授予与扣减). An account's effective permissions are its role's plus its
/// GRANT overrides, minus its DENY overrides; a system administrator has everything and cannot be adjusted.
/// </summary>
internal static class UserPermissionOverrides
{
    /// <summary>
    /// Every grantable permission with how this account currently gets (or loses) it, or would with
    /// <paramref name="previewRoleId"/> as its role.
    /// </summary>
    public static async Task<UserAccessResponse> DescribeAsync(YfDbContext context, ulong userId, CancellationToken ct,
        ulong? previewRoleId = null)
    {
        var assigned = previewRoleId is ulong previewed
            ? context.Roles.Where(role => role.Id == previewed)
            : context.UserRoles.Where(x => x.UserId == userId)
                .Join(context.Roles, x => x.RoleId, role => role.Id, (_, role) => role);
        var roles = await assigned.AsNoTracking().ToArrayAsync(ct);
        var isAdministrator = roles.Any(role => role.Status == AccountStatuses.Active && role.IsBuiltIn
            && role.Name == BuiltInRoleNames.SystemAdministrator);
        var activeRoleIds = roles.Where(role => role.Status == AccountStatuses.Active).Select(role => role.Id).ToArray();
        var fromRole = (await (isAdministrator
            ? context.Permissions.Where(x => x.Type != "MENU").Select(x => x.Id)
            : context.RolePermissions.Where(x => Enumerable.Contains(activeRoleIds, x.RoleId)).Select(x => x.PermissionId))
            .ToArrayAsync(ct)).ToHashSet();
        var overrides = await context.UserPermissionOverrides.AsNoTracking().Where(x => x.UserId == userId)
            .ToDictionaryAsync(x => x.PermissionId, x => x.Effect, ct);
        var effective = (await AccessService.EffectivePermissionGrants(context).Where(x => x.UserId == userId)
            .Select(x => x.PermissionId).ToArrayAsync(ct)).ToHashSet();
        // 预览的角色还没保存，有效权限按同一规则现算：（角色 ∪ 授予）− 扣减，系统管理员不受扣减。
        bool Effective(ulong id) => previewRoleId is null
            ? effective.Contains(id)
            : (fromRole.Contains(id) || overrides.GetValueOrDefault(id) == PermissionEffects.Grant)
                && (isAdministrator || overrides.GetValueOrDefault(id) != PermissionEffects.Deny);
        var permissions = await context.Permissions.AsNoTracking()
            .OrderBy(x => x.SortNo).ThenBy(x => x.Id).ToArrayAsync(ct);
        return new(isAdministrator, roles.Select(x => x.Name).ToArray(), permissions.Select(x => new UserAccessPermission(
            x.Id, x.Code, x.Name, x.Type, x.ParentId, fromRole.Contains(x.Id), overrides.GetValueOrDefault(x.Id),
            x.Type != "MENU" && Effective(x.Id))).ToArray());
    }

    /// <summary>
    /// Replaces the account's overrides; returns the audit changes. The caller holds the management gate, has already
    /// checked that the actor may manage the account, and commits. A non-administrator may only add, change or remove
    /// an override for a permission they hold themselves.
    /// </summary>
    public static async Task<AuditChange[]> ApplyAsync(YfDbContext context, PermissionService permissions, CurrentUser actor,
        ulong userId, IReadOnlyList<PermissionOverride> requested, CancellationToken ct)
    {
        if (requested.Count > 500 || requested.Any(x => x is null)) throw ApiException.BadRequest("个人权限数量超过上限");
        if (requested.Select(x => x.PermissionId).Distinct().Count() != requested.Count)
            throw ApiException.BadRequest("个人权限不能重复");
        var wanted = requested.ToDictionary(x => x.PermissionId, x => x.Effect?.Trim().ToUpperInvariant() switch
        {
            PermissionEffects.Grant => PermissionEffects.Grant,
            PermissionEffects.Deny => PermissionEffects.Deny,
            _ => throw ApiException.BadRequest("个人权限只能是 GRANT 或 DENY"),
        });
        var current = await context.UserPermissionOverrides.Where(x => x.UserId == userId).ToArrayAsync(ct);
        var before = current.ToDictionary(x => x.PermissionId, x => x.Effect);
        var changed = before.Keys.Union(wanted.Keys)
            .Where(id => before.GetValueOrDefault(id) != wanted.GetValueOrDefault(id)).ToArray();
        if (changed.Length == 0) return [];

        if (userId == actor.Id) throw ApiException.BadRequest("不能调整自己的个人权限");
        var connection = context.Database.Connection();
        var transaction = context.Database.RequireTransaction();
        if (wanted.Count > 0 && await AccessService.IsSystemAdminAsync(connection, transaction, userId, ct))
            throw ApiException.BadRequest("系统管理员拥有全部权限，不能单独调整");
        var catalog = await context.Permissions.AsNoTracking().Where(x => Enumerable.Contains(changed, x.Id) && x.Type != "MENU")
            .ToDictionaryAsync(x => x.Id, ct);
        if (catalog.Count != changed.Length) throw ApiException.BadRequest("权限点不存在");
        await permissions.EnsureCodesGrantableAsync(connection, transaction, actor,
            catalog.Values.Select(x => x.Code).ToArray(), ct);

        context.UserPermissionOverrides.RemoveRange(current);
        await context.SaveChangesAsync(ct);
        context.UserPermissionOverrides.AddRange(wanted.Select(x => new UserPermissionOverride
        {
            UserId = userId, PermissionId = x.Key, Effect = x.Value,
        }));
        await context.SaveChangesAsync(ct);
        return changed.Order().Select(id => new AuditChange($"permission:{catalog[id].Code}", catalog[id].Name,
            Label(before.GetValueOrDefault(id)), Label(wanted.GetValueOrDefault(id)))).ToArray();
    }

    private static string Label(string? effect) => effect switch
    {
        PermissionEffects.Grant => "额外授予",
        PermissionEffects.Deny => "扣减",
        _ => "继承角色",
    };
}
