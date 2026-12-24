using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Identity;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Projects;

namespace Yf.Api.Modules.Admin;

/// <summary>
/// The delegation ceiling for data ranges (数据范围与权限拆分契约 §3). A non-administrator may not leave anybody with
/// a range that sees records the actor cannot see. ORG is compared by the organisations it really covers, not only
/// by its level: an ORG manager cannot hand another division an ORG range.
/// <para>
/// Every grant path takes a snapshot before writing and checks the accounts again after its writes, inside the same
/// transaction. Range, role, organisation and leadership can change together, and only the final state shows the
/// range an account actually ends up with; a refused check rolls the whole request back.
/// </para>
/// <para>
/// The same ceiling covers obtaining somebody else's login: resetting a password, enabling an account and opening a
/// supplier account all hand over the records that account sees. Call those checks inside the write transaction,
/// after the management gate.
/// </para>
/// </summary>
internal static class DataScopeCeiling
{
    internal const string WiderThanActorMessage = "不能授予超出自身数据范围的范围";
    internal const string VendorRangeWiderMessage = "对方的外发厂商范围超出您的范围，不能重置其密码或启用账号";
    internal const string SupplierProjectsHiddenMessage = "需能查看该供应商的全部项目，才能新增、启用其账号或重置密码";

    internal sealed class Snapshot
    {
        internal bool Unlimited { get; init; }
        internal Dictionary<string, DataScopeResolution> Grantor { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, IReadOnlyDictionary<ulong, DataScopeResolution>> Before { get; } = new(StringComparer.Ordinal);
    }

    private static readonly DataScopeResolution NoRange = new(DataScopeValues.Self, new HashSet<ulong>());

    /// <summary>Records the actor's ranges and the current ranges of the accounts the write may change.</summary>
    internal static async Task<Snapshot> CaptureAsync(
        YfDbContext context, CurrentUser actor, IReadOnlyCollection<ulong> targetIds, CancellationToken ct)
    {
        if (await AccessService.IsSystemAdminAsync(
                context.Database.Connection(), context.Database.Transaction(), actor.Id, ct))
            return new Snapshot { Unlimited = true };
        var snapshot = new Snapshot();
        foreach (var domain in DataScopeDomains.All)
        {
            snapshot.Grantor[domain] = await DataScopeService.ResolveAsync(context, actor.Id, domain, ct);
            snapshot.Before[domain] = await DataScopeService.ResolveManyAsync(context, targetIds, domain, ct);
        }
        return snapshot;
    }

    /// <summary>
    /// After the writes: every account whose range was set explicitly, or now sees more than before, must stay
    /// inside the actor's range. Narrowing and unchanged ranges are always allowed. Accounts missing from the
    /// snapshot (just created) count as having had no range.
    /// </summary>
    internal static async Task EnsureAsync(
        YfDbContext context, Snapshot snapshot, IReadOnlyCollection<ulong> targetIds,
        IReadOnlyCollection<string> explicitDomains, CancellationToken ct)
    {
        if (snapshot.Unlimited || targetIds.Count == 0) return;
        foreach (var domain in DataScopeDomains.All)
        {
            var grantor = snapshot.Grantor[domain];
            var before = snapshot.Before[domain];
            var after = await DataScopeService.ResolveManyAsync(context, targetIds, domain, ct);
            var explicitlySet = explicitDomains.Contains(domain);
            foreach (var (userId, range) in after)
            {
                var previous = before.GetValueOrDefault(userId) ?? NoRange;
                if ((explicitlySet || !DataScopeService.Covers(previous, range))
                    && !DataScopeService.Covers(grantor, range))
                    throw ApiException.Forbidden(WiderThanActorMessage);
            }
        }
    }

    /// <summary>
    /// Before an internal account's password is reset or the account is enabled: a non-administrator must cover
    /// every data range of that account and, when it holds an outsourcing permission, its outsourcing vendor range.
    /// </summary>
    internal static async Task EnsureCoversAccountAsync(
        YfDbContext context, CurrentUser actor, ulong targetId, CancellationToken ct)
    {
        var connection = context.Database.Connection();
        var transaction = context.Database.RequireTransaction();
        if (await AccessService.IsSystemAdminAsync(connection, transaction, actor.Id, ct)) return;
        foreach (var domain in DataScopeDomains.All)
        {
            var ranges = await DataScopeService.ResolveManyAsync(context, [actor.Id, targetId], domain, ct);
            if (!DataScopeService.Covers(ranges[actor.Id], ranges[targetId]))
                throw ApiException.Forbidden(
                    $"对方的「{DataScopeDomains.Label(domain)}」数据范围超出您的范围，不能重置其密码或启用账号");
        }
        // The vendor range defaults to every vendor and limits outsourcing data only, so it is compared just for
        // accounts that can reach that data.
        var codes = await AccessService.PermissionCodesAsync(connection, transaction, targetId, ct);
        if (!codes.Any(code => code.StartsWith("outsource:", StringComparison.Ordinal))) return;
        var own = await OutsourceVendorScope.LoadAsync(context, actor.Id, ct);
        if (own.All) return;
        var target = await OutsourceVendorScope.LoadAsync(context, targetId, ct);
        if (target.All || target.VendorIds.Except(own.VendorIds).Any())
            throw ApiException.Forbidden(VendorRangeWiderMessage);
    }

    /// <summary>
    /// A supplier login shows every project of its company, so a non-administrator may open, enable or reset one
    /// only while the project list's own visibility rule shows them all of those projects. A company without
    /// projects is not restricted.
    /// </summary>
    internal static async Task EnsureSeesSupplierProjectsAsync(
        YfDbContext context, CurrentUser actor, ulong supplierId, CancellationToken ct)
    {
        var connection = context.Database.Connection();
        var transaction = context.Database.Transaction();
        if (await AccessService.IsSystemAdminAsync(connection, transaction, actor.Id, ct)) return;
        var projects = context.Projects.AsNoTracking().Where(project => project.SupplierId == supplierId);
        if (!await projects.AnyAsync(ct)) return;
        if (!await AccessService.HasPermissionAsync(connection, transaction, actor.Id, "project:view", ct))
            throw ApiException.Forbidden(SupplierProjectsHiddenMessage);
        var visible = await ProjectAccessService.VisibleQueryAsync(context, actor, ct);
        if (await projects.AnyAsync(project => !visible.Any(seen => seen.Id == project.Id), ct))
            throw ApiException.Forbidden(SupplierProjectsHiddenMessage);
    }
}
