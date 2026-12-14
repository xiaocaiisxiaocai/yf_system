using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Admin;

/// <summary>The organisation lists behind 指定组织 (ORGS) ranges, for roles and for accounts.</summary>
internal static class DataScopeOrgs
{
    private const int MaximumOrgs = 100;

    public static void Validate(DataScopeEntry entry)
    {
        if (entry.Scope == DataScopeValues.Orgs)
        {
            if (entry.OrgIds is not { Count: > 0 } || entry.OrgIds.Count > MaximumOrgs)
                throw ApiException.BadRequest($"指定组织需选择 1~{MaximumOrgs} 个组织");
        }
        else if (entry.OrgIds is { Count: > 0 }) throw ApiException.BadRequest("只有指定组织范围可以带组织列表");
    }

    /// <summary>
    /// The chosen organisations must exist and, for anyone but a system administrator, lie inside what the actor can
    /// see. Call before writing.
    /// </summary>
    public static async Task EnsureChoosableAsync(YfDbContext context, CurrentUser actor,
        IReadOnlyList<DataScopeEntry> entries, CancellationToken ct)
    {
        foreach (var entry in entries.Where(entry => entry.Scope == DataScopeValues.Orgs))
        {
            var ids = entry.OrgIds!.Distinct().ToArray();
            if (await context.Departments.CountAsync(x => Enumerable.Contains(ids, x.Id), ct) != ids.Length)
                throw ApiException.BadRequest("所选组织不存在");
            if (await AccessService.IsSystemAdminAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id, ct))
                continue;
            var own = await DataScopeService.ResolveAsync(context, actor.Id, entry.Domain, ct);
            if (!own.IsAll && !(own.IsOrg && ids.All(own.OrgIds.Contains)))
                throw ApiException.Forbidden(DataScopeCeiling.WiderThanActorMessage);
        }
    }

    public static async Task WriteUserAsync(YfDbContext context, ulong userId, IReadOnlyList<DataScopeEntry> entries, CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            await context.UserDataScopeOrgs.Where(x => x.UserId == userId && x.Domain == entry.Domain).ExecuteDeleteAsync(ct);
            if (entry.Scope == DataScopeValues.Orgs)
                context.UserDataScopeOrgs.AddRange(entry.OrgIds!.Distinct()
                    .Select(id => new UserDataScopeOrg { UserId = userId, Domain = entry.Domain, OrgId = id }));
        }
        await context.SaveChangesAsync(ct);
    }

    public static async Task WriteRoleAsync(YfDbContext context, ulong roleId, IReadOnlyList<DataScopeEntry> entries, CancellationToken ct)
    {
        foreach (var entry in entries)
        {
            await context.RoleDataScopeOrgs.Where(x => x.RoleId == roleId && x.Domain == entry.Domain).ExecuteDeleteAsync(ct);
            if (entry.Scope == DataScopeValues.Orgs)
                context.RoleDataScopeOrgs.AddRange(entry.OrgIds!.Distinct()
                    .Select(id => new RoleDataScopeOrg { RoleId = roleId, Domain = entry.Domain, OrgId = id }));
        }
        await context.SaveChangesAsync(ct);
    }

    public static async Task<ILookup<string, ulong>> UserOrgsAsync(YfDbContext context, ulong userId, CancellationToken ct) =>
        (await context.UserDataScopeOrgs.AsNoTracking().Where(x => x.UserId == userId)
            .OrderBy(x => x.OrgId).Select(x => new { x.Domain, x.OrgId }).ToArrayAsync(ct))
        .ToLookup(x => x.Domain, x => x.OrgId);

    public static async Task<ILookup<string, ulong>> RoleOrgsAsync(YfDbContext context, ulong roleId, CancellationToken ct) =>
        (await context.RoleDataScopeOrgs.AsNoTracking().Where(x => x.RoleId == roleId)
            .OrderBy(x => x.OrgId).Select(x => new { x.Domain, x.OrgId }).ToArrayAsync(ct))
        .ToLookup(x => x.Domain, x => x.OrgId);

    /// <summary>Audit view of stored ranges: 指定组织 also names the organisations, so a changed list shows up.</summary>
    public static async Task<Dictionary<string, string>> DescribeForAuditAsync(YfDbContext context,
        IReadOnlyDictionary<string, string> scopes, ILookup<string, ulong> orgs, CancellationToken ct)
    {
        var ids = orgs.SelectMany(group => group).Distinct().ToArray();
        var names = ids.Length == 0 ? [] : await context.Departments.AsNoTracking()
            .Where(x => Enumerable.Contains(ids, x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        return scopes.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key,
            x => x.Value == DataScopeValues.Orgs
                ? $"{x.Value}（{string.Join("、", orgs[x.Key].Select(id => names.GetValueOrDefault(id) ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture)))}）"
                : x.Value);
    }
}
