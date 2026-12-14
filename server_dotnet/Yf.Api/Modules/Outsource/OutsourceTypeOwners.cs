using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Which accounts own an outsourcing type for importing and for sending (外协清单契约 → 外发类型分管). The lists are kept on the
/// account (the user edit dialog) and only displayed read-only on the type page.
/// </summary>
internal static class OutsourceTypeOwners
{
    internal sealed class Lookup(ILookup<(ulong TypeId, string Action), OutsourceTypeOwnerResponse> rows)
    {
        public OutsourceTypeOwnerResponse[] Of(ulong typeId, string action) =>
            rows[(typeId, action)].OrderBy(x => x.RealName, StringComparer.Ordinal).ThenBy(x => x.UserId).ToArray();
    }

    public static async Task<Lookup> ForTypesAsync(YfDbContext context, ulong? typeId, CancellationToken ct)
    {
        var rows = await context.OutsourceTypeOwnerUsers.AsNoTracking().Where(x => typeId == null || x.TypeId == typeId)
            .Join(context.Users, owner => owner.UserId, user => user.Id,
                (owner, user) => new { owner.TypeId, owner.Action, owner.UserId, user.RealName, user.Status })
            .ToArrayAsync(ct);
        return new(rows.ToLookup(x => (x.TypeId, x.Action), x => new OutsourceTypeOwnerResponse(x.UserId, x.RealName, x.Status)));
    }

    public static async Task<UserOutsourceTypesResponse> ForUserAsync(YfDbContext context, ulong userId, CancellationToken ct)
    {
        var options = await context.OutsourceTypes.AsNoTracking().OrderBy(x => x.SortNo).ThenBy(x => x.Id)
            .Select(x => new OutsourceTypeOptionResponse(x.Id, x.Code, x.Name, x.Status)).ToArrayAsync(ct);
        var owned = await context.OutsourceTypeOwnerUsers.AsNoTracking().Where(x => x.UserId == userId).ToArrayAsync(ct);
        ulong[] Of(string action) => owned.Where(x => x.Action == action).Select(x => x.TypeId).Order().ToArray();
        var last = await context.OutsourceTypeOwnerUsers.AsNoTracking().Where(x => x.UserId == userId &&
            !context.OutsourceTypeOwnerUsers.Any(y => y.TypeId == x.TypeId && y.Action == x.Action && y.UserId != userId))
            .Select(x => new { x.Action, x.TypeId }).ToArrayAsync(ct);
        ulong[] Last(string action) => last.Where(x => x.Action == action).Select(x => x.TypeId).Order().ToArray();
        return new(options, Of(OutsourceTypeActions.Import), Of(OutsourceTypeActions.Send),
            Last(OutsourceTypeActions.Import), Last(OutsourceTypeActions.Send));
    }

    /// <summary>
    /// Replaces the types this account owns for each action whose list is given (null keeps what is stored). The caller owns the
    /// transaction and has checked that the actor may change outsourcing settings; returns the audit changes.
    /// </summary>
    public static async Task<AuditChange[]> ApplyForUserAsync(
        YfDbContext context, ulong userId, ulong[]? importTypeIds, ulong[]? sendTypeIds, CancellationToken ct,
        IReadOnlyList<ulong>? confirmedImport = null, IReadOnlyList<ulong>? confirmedSend = null)
    {
        var changes = new List<AuditChange>();
        foreach (var (action, field, label, requested) in new[]
        {
            (OutsourceTypeActions.Import, "outsourceImportTypes", "导入分工", importTypeIds),
            (OutsourceTypeActions.Send, "outsourceSendTypes", "发送分工", sendTypeIds),
        })
        {
            if (requested is null) continue;
            var before = await context.OutsourceTypeOwnerUsers.Where(x => x.UserId == userId && x.Action == action)
                .Select(x => x.TypeId).ToArrayAsync(ct);
            var after = requested.Distinct().ToArray();
            if (before.ToHashSet().SetEquals(after)) continue;
            var added = after.Except(before).ToArray();
            if (added.Length > 0 && await context.OutsourceTypes.CountAsync(x => added.Contains(x.Id), ct) != added.Length)
                throw ApiException.BadRequest("所选外发类型不存在，请刷新后重新选择");

            var confirmed = action == OutsourceTypeActions.Import ? confirmedImport : confirmedSend;
            var uncheckedRemovals = before.Except(after).Except(confirmed ?? []).ToArray();
            if (uncheckedRemovals.Length > 0 && await context.OutsourceTypeOwnerUsers.AnyAsync(x =>
                x.UserId == userId && x.Action == action && uncheckedRemovals.Contains(x.TypeId)
                && !context.OutsourceTypeOwnerUsers.Any(y => y.TypeId == x.TypeId && y.Action == x.Action && y.UserId != userId), ct))
                throw ApiException.VersionConflict($"移除最后一名负责人将开放{label}，请刷新后确认");
            var beforeText = await DescribeAsync(context, before, ct);
            await context.OutsourceTypeOwnerUsers.Where(x => x.UserId == userId && x.Action == action).ExecuteDeleteAsync(ct);
            context.OutsourceTypeOwnerUsers.AddRange(after.Select(id => new OutsourceTypeOwnerUser { TypeId = id, Action = action, UserId = userId }));
            await context.SaveChangesAsync(ct);
            changes.Add(new(field, label, beforeText, await DescribeAsync(context, after, ct)));
        }
        return changes.ToArray();
    }

    private static async Task<string> DescribeAsync(YfDbContext context, ulong[] typeIds, CancellationToken ct)
    {
        if (typeIds.Length == 0) return "无";
        var codes = await context.OutsourceTypes.AsNoTracking().Where(x => typeIds.Contains(x.Id))
            .OrderBy(x => x.SortNo).ThenBy(x => x.Id).Select(x => x.Code).ToArrayAsync(ct);
        return string.Join("、", codes);
    }
}
