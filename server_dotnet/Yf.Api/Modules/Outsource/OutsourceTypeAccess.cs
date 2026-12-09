using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Admin;

namespace Yf.Api.Modules.Outsource;

/// <summary>The actions that can be limited to named owners per outsourcing type.</summary>
internal static class OutsourceTypeActions
{
    internal const string Import = "IMPORT";
    internal const string Send = "SEND";
}

/// <summary>
/// Which outsourcing types one account may import or send (外协清单契约 → 外发类型分管). A type with no owner for the action
/// stays open to everyone holding the action's permission; otherwise the account must be one of the named owners. System administrators are never limited. Types are keyed by code, disabled ones included, so items
/// of a retired type keep their owners; an item whose type is not in the dictionary is not limited here.
/// </summary>
internal sealed class OutsourceTypeAccess
{
    private readonly Dictionary<string, string> blocked;

    private OutsourceTypeAccess(Dictionary<string, string> blocked) => this.blocked = blocked;

    /// <summary>The codes of the types this account may not act on (for SQL filters).</summary>
    public string[] BlockedCodes => [.. blocked.Values];

    public bool Allows(string? typeCode) =>
        OutsourceReference.Normalize(typeCode) is not { } key || !blocked.ContainsKey(key);

    /// <summary>Refuses the whole request when any of the items is of a type someone else sends.</summary>
    public void RequireSend(IEnumerable<OutsourceItem> items)
    {
        var denied = items.Where(x => !Allows(x.TypeCode)).Select(x => x.WorkOrderNo).ToArray();
        if (denied.Length > 0)
            throw ApiException.Forbidden($"工令 {string.Join("、", denied.Take(10))}{(denied.Length > 10 ? $" 等 {denied.Length} 笔" : "")} 的外发类型由其他人员发送");
    }

    public static async Task<OutsourceTypeAccess> LoadAsync(YfDbContext context, ulong userId, string action, CancellationToken ct)
    {
        var owners = await context.OutsourceTypeOwnerUsers.AsNoTracking().Where(x => x.Action == action)
            .Select(x => new { x.TypeId, x.UserId }).ToArrayAsync(ct);
        if (owners.Length == 0) return new([]);

        var isAdmin = await context.UserRoles.AsNoTracking().Where(x => x.UserId == userId)
            .Join(context.Roles.Where(x => x.Status == AccountStatuses.Active && x.IsBuiltIn && x.Name == BuiltInRoleNames.SystemAdministrator),
                x => x.RoleId, x => x.Id, (_, role) => role.Id).AnyAsync(ct);
        if (isAdmin) return new([]);

        var allowed = owners.Where(x => x.UserId == userId).Select(x => x.TypeId).ToHashSet();
        var blockedIds = owners.Select(x => x.TypeId).Distinct().Where(id => !allowed.Contains(id)).ToArray();
        if (blockedIds.Length == 0) return new([]);
        var codes = await context.OutsourceTypes.AsNoTracking().Where(x => blockedIds.Contains(x.Id))
            .Select(x => x.Code).ToArrayAsync(ct);
        return new(codes.ToDictionary(code => OutsourceReference.Normalize(code)!, code => code, StringComparer.Ordinal));
    }
}
