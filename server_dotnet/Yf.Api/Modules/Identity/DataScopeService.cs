using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Identity;

/// <summary>Business domains whose records carry an independent data range.</summary>
public static class DataScopeDomains
{
    public const string Project = "project";
    public const string OemTransfer = "oem_transfer";
    public const string Announcement = "announcement";

    public static readonly string[] All = [Project, OemTransfer, Announcement];

    public static bool IsValid(string? domain) => domain is Project or OemTransfer or Announcement;

    public static string Label(string domain) => domain switch
    {
        Project => "项目",
        OemTransfer => "ODM/OEMA 传递单",
        Announcement => "公告管理",
        _ => domain,
    };
}

/// <summary>
/// Whose records an account may see: only its own (SELF), its own organisation and every organisation below
/// it (ORG), or everyone (ALL). This is deliberately not a permission code: changing a range is data, not code.
/// </summary>
public static class DataScopeValues
{
    public const string Self = "SELF";
    public const string Org = "ORG";
    public const string All = "ALL";
    /// <summary>
    /// A stored setting only: the chosen organisations and everything below them. It resolves to <see cref="Org"/>
    /// with those organisations, so every query that reads a resolved range already handles it.
    /// </summary>
    public const string Orgs = "ORGS";

    public static bool IsValid(string? scope) => scope is Self or Org or Orgs or All;

    public static int Rank(string scope) => scope switch
    {
        All => 2,
        Org or Orgs => 1,
        Self => 0,
        _ => -1,
    };

    public static string Label(string scope) => scope switch
    {
        Self => "仅与我相关",
        Org => "本组织及下级",
        Orgs => "指定组织",
        All => "全部",
        _ => scope,
    };
}

/// <param name="Scope">One of <see cref="DataScopeValues"/>.</param>
/// <param name="OrgIds">The organisation subtree for <see cref="DataScopeValues.Org"/>; empty otherwise.</param>
public sealed record DataScopeResolution(string Scope, IReadOnlySet<ulong> OrgIds)
{
    public bool IsAll => Scope == DataScopeValues.All;
    public bool IsOrg => Scope == DataScopeValues.Org;
    public bool IsSelf => Scope == DataScopeValues.Self;
}

/// <summary>
/// Resolves the effective data range of an account: an explicit per-user override wins over the role default,
/// and an account that leads an organisation without an explicit setting keeps the historical ORG behaviour.
/// </summary>
public static class DataScopeService
{
    private static readonly IReadOnlySet<ulong> NoOrgs = new HashSet<ulong>();
    internal static readonly string[] AnnouncementPermissions =
        ["announcement:publish", "announcement:withdraw", "announcement:pin", "announcement:reads", "announcement:delete"];

    public static async Task<DataScopeResolution> ResolveAsync(
        YfDbContext db, ulong userId, string domain, CancellationToken ct) =>
        (await ResolveManyAsync(db, [userId], domain, ct))[userId];

    /// <summary>
    /// Resolves several accounts at once so the realtime audience does not issue one query per connection. This is
    /// the only implementation: <see cref="ResolveAsync"/> goes through it so a single account and a whole audience
    /// can never disagree. The organisation tree is read only when somebody actually needs it.
    /// </summary>
    public static async Task<IReadOnlyDictionary<ulong, DataScopeResolution>> ResolveManyAsync(
        YfDbContext db, IReadOnlyCollection<ulong> userIds, string domain, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0) return new Dictionary<ulong, DataScopeResolution>();
        var overrides = await db.UserDataScopes.AsNoTracking()
            .Where(setting => Enumerable.Contains(ids, setting.UserId) && setting.Domain == domain)
            .ToDictionaryAsync(setting => setting.UserId, setting => setting.Scope, ct);
        var roleDefaults = await RoleDefaultRowsAsync(db, ids, domain, ct);
        // An explicit override wins over the active role's default; either one settles the account without
        // looking at the organisation tree.
        var settled = new Dictionary<ulong, string>(ids.Length);
        foreach (var id in ids)
        {
            var scope = overrides.GetValueOrDefault(id);
            if (!DataScopeValues.IsValid(scope)) scope = roleDefaults.GetValueOrDefault(id);
            if (DataScopeValues.IsValid(scope)) settled[id] = scope!;
        }
        // An explicit 指定组织 keeps the organisations chosen at the level that supplied the setting.
        var fromUser = ids.Where(id => overrides.GetValueOrDefault(id) == DataScopeValues.Orgs).ToArray();
        var fromRole = ids.Where(id => !DataScopeValues.IsValid(overrides.GetValueOrDefault(id))
            && settled.GetValueOrDefault(id) == DataScopeValues.Orgs).ToArray();
        var chosen = await ChosenOrgsAsync(db, fromUser, fromRole, domain, ct);
        if (settled.Count == ids.Length && !settled.Values.Contains(DataScopeValues.Org)
            && !settled.Values.Contains(DataScopeValues.Orgs))
        {
            return ids.ToDictionary(id => id, id => new DataScopeResolution(settled[id], NoOrgs));
        }

        // Only managers receive an implicit announcement range. Ordinary accounts keep their existing
        // delegation ceilings even when assigned to a different department.
        var managerIds = domain == DataScopeDomains.Announcement && settled.Count < ids.Length
            ? (await AccessService.EffectivePermissionGrants(db)
                .Where(grant => Enumerable.Contains(ids, grant.UserId)
                    && Enumerable.Contains(AnnouncementPermissions, grant.Code))
                .Select(grant => grant.UserId).Distinct().ToArrayAsync(ct)).ToHashSet()
            : [];
        var tree = await LoadTreeAsync(db, ct);
        var scopes = ids.ToDictionary(id => id, id =>
            tree.Scope(domain, id, settled.GetValueOrDefault(id), managerIds.Contains(id)));
        var orgUsers = ids.Where(id => scopes[id] == DataScopeValues.Org).ToArray();
        var memberships = orgUsers.Length == 0
            ? new Dictionary<ulong, ulong?>()
            : await db.Users.AsNoTracking().Where(user => Enumerable.Contains(orgUsers, user.Id))
                .ToDictionaryAsync(user => user.Id, user => user.DepartmentId, ct);
        return ids.ToDictionary(id => id, id => tree.Resolve(domain, id, scopes[id],
            memberships.GetValueOrDefault(id), chosen.GetValueOrDefault(id) ?? []));
    }

    // Both the editor's draft and live queries resolve a membership against the same active tree.
    internal sealed record OrgNode(ulong Id, ulong? ParentId, string Status, ulong? LeaderAccountId, string Kind);

    internal static async Task<ScopeTree> LoadTreeAsync(YfDbContext db, CancellationToken ct) =>
        new(await db.Departments.AsNoTracking()
            .Select(d => new OrgNode(d.Id, d.ParentId, d.Status, d.LeaderAccountId, d.Kind)).ToArrayAsync(ct));

    internal sealed class ScopeTree
    {
        private readonly HashSet<ulong> active;
        private readonly ILookup<ulong, ulong> children;
        private readonly ILookup<ulong, ulong> ledByUser;
        private readonly Dictionary<ulong, ulong> sectionParents;

        internal ScopeTree(OrgNode[] departments)
        {
            active = departments.Where(d => d.Status == AccountStatuses.Active).Select(d => d.Id).ToHashSet();
            children = departments.Where(d => d.ParentId.HasValue).ToLookup(d => d.ParentId!.Value, d => d.Id);
            ledByUser = departments.Where(d => d.LeaderAccountId.HasValue && active.Contains(d.Id))
                .ToLookup(d => d.LeaderAccountId!.Value, d => d.Id);
            sectionParents = departments.Where(d => d.Kind == "SECTION" && d.ParentId.HasValue && active.Contains(d.Id))
                .ToDictionary(d => d.Id, d => d.ParentId!.Value);
        }

        internal string Scope(string domain, ulong userId, string? configured, bool announcementManager)
        {
            if (DataScopeValues.IsValid(configured)) return configured!;
            var expand = domain == DataScopeDomains.Announcement ? announcementManager : ledByUser[userId].Any();
            return expand ? DataScopeValues.Org : DataScopeValues.Self;
        }

        internal DataScopeResolution Resolve(string domain, ulong userId, string scope, ulong? departmentId,
            IEnumerable<ulong> chosen)
        {
            if (scope == DataScopeValues.Orgs) return new(DataScopeValues.Org, Subtree(chosen, active, children));
            if (scope != DataScopeValues.Org) return new(scope, NoOrgs);
            var roots = ledByUser[userId];
            if (departmentId is ulong own)
                roots = roots.Append(domain == DataScopeDomains.Announcement ? sectionParents.GetValueOrDefault(own, own) : own);
            return new(DataScopeValues.Org, Subtree(roots, active, children));
        }
    }

    /// <summary>The organisations picked for each account: its own setting's, or its active role's.</summary>
    private static async Task<Dictionary<ulong, ulong[]>> ChosenOrgsAsync(
        YfDbContext db, ulong[] fromUser, ulong[] fromRole, string domain, CancellationToken ct)
    {
        if (fromUser.Length == 0 && fromRole.Length == 0) return [];
        var own = fromUser.Length == 0 ? [] : await db.UserDataScopeOrgs.AsNoTracking()
            .Where(row => Enumerable.Contains(fromUser, row.UserId) && row.Domain == domain)
            .Select(row => new { row.UserId, row.OrgId }).ToArrayAsync(ct);
        var inherited = fromRole.Length == 0 ? [] : await (
            from userRole in db.UserRoles
            join role in db.Roles on userRole.RoleId equals role.Id
            where Enumerable.Contains(fromRole, userRole.UserId) && role.Status == AccountStatuses.Active
            join row in db.RoleDataScopeOrgs on role.Id equals row.RoleId
            where row.Domain == domain
            select new { userRole.UserId, row.OrgId }).ToArrayAsync(ct);
        return own.Concat(inherited).GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key, group => group.Select(row => row.OrgId).Distinct().ToArray());
    }

    internal static IQueryable<ulong> AnnouncementManagerRoles(YfDbContext db) =>
        from grant in db.RolePermissions
        join permission in db.Permissions on grant.PermissionId equals permission.Id
        where Enumerable.Contains(AnnouncementPermissions, permission.Code)
        select grant.RoleId;

    /// <summary>The widest active role default per account; an account may be bound to more than one role row.</summary>
    private static async Task<IReadOnlyDictionary<ulong, string>> RoleDefaultRowsAsync(
        YfDbContext db, ulong[] ids, string domain, CancellationToken ct)
    {
        var rows = await (
            from userRole in db.UserRoles
            join role in db.Roles on userRole.RoleId equals role.Id
            where Enumerable.Contains(ids, userRole.UserId) && role.Status == AccountStatuses.Active
            join setting in db.RoleDataScopes on role.Id equals setting.RoleId
            where setting.Domain == domain
            select new { userRole.UserId, setting.Scope }).ToArrayAsync(ct);
        return rows.Where(row => DataScopeValues.Rank(row.Scope) >= 0)
            .GroupBy(row => row.UserId)
            .ToDictionary(group => group.Key,
                group => group.OrderByDescending(row => DataScopeValues.Rank(row.Scope)).First().Scope);
    }

    private static HashSet<ulong> Subtree(
        IEnumerable<ulong> roots, IReadOnlySet<ulong> activeOrgs, ILookup<ulong, ulong> children)
    {
        var visited = new HashSet<ulong>();
        var pending = new Queue<ulong>(roots);
        while (pending.TryDequeue(out var id))
        {
            // A disabled organisation grants no authority over itself or its descendants.
            if (!activeOrgs.Contains(id) || !visited.Add(id)) continue;
            foreach (var child in children[id]) pending.Enqueue(child);
        }
        return visited;
    }

    /// <summary>
    /// Internal accounts whose current organisation falls inside <paramref name="orgIds"/>. Disabled accounts are
    /// included on purpose: transfers they sent or were notified about stay visible to their supervisor after they
    /// leave, which is the historical behaviour the old organisation query had.
    /// </summary>
    public static async Task<ulong[]> OrgUserIdsAsync(
        YfDbContext db, IReadOnlySet<ulong> orgIds, CancellationToken ct)
    {
        if (orgIds.Count == 0) return [];
        var ids = orgIds.ToArray();
        return await db.Users.AsNoTracking()
            .Where(user => user.UserType == UserTypes.Internal
                && user.DepartmentId != null && Enumerable.Contains(ids, user.DepartmentId.Value))
            .Select(user => user.Id).ToArrayAsync(ct);
    }

    /// <summary>Compares levels only: a range value nobody may assign above their own level.</summary>
    public static bool CanGrant(string grantorScope, string targetScope) =>
        DataScopeValues.Rank(targetScope) >= 0
        && DataScopeValues.Rank(targetScope) <= DataScopeValues.Rank(grantorScope);

    /// <summary>
    /// Whether <paramref name="holder"/> sees at least everything <paramref name="range"/> sees: ALL covers every
    /// range, SELF is covered by any range, and ORG is covered only by ALL or by an ORG whose organisations include
    /// every organisation the other one covers.
    /// </summary>
    public static bool Covers(DataScopeResolution holder, DataScopeResolution range) =>
        holder.IsAll
        || range.IsSelf
        || range.IsOrg && holder.IsOrg && range.OrgIds.IsSubsetOf(holder.OrgIds);
}
