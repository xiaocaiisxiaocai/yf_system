using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Identity;

namespace Yf.Api.Modules.Outsource;

public sealed record OutsourceVendorScopeResponse(
    ulong Version, bool All, ulong[] VendorIds, OutsourceVendorResponse[] Vendors, bool CanGrantAll);

public sealed record OutsourceVendorScopeUpdate(
    [property: JsonRequired] ulong ExpectedVersion, [property: JsonRequired] bool All,
    [property: JsonRequired] ulong[] VendorIds);

public sealed record OutsourceVendorScopeBatchPreview([property: JsonRequired] ulong[] UserIds);
public sealed record OutsourceVendorScopeBatchUser(ulong UserId, ulong Version, bool All, ulong[] VendorIds);
public sealed record OutsourceVendorScopeBatchResponse(OutsourceVendorScopeBatchUser[] Users, OutsourceVendorResponse[] Vendors, bool CanGrantAll);
public sealed record OutsourceVendorScopeBatchTarget([property: JsonRequired] ulong UserId, [property: JsonRequired] ulong ExpectedVersion);
public sealed record OutsourceVendorScopeBatchUpdate(
    [property: JsonRequired] OutsourceVendorScopeBatchTarget[] Users, [property: JsonRequired] bool All,
    [property: JsonRequired] ulong[] VendorIds);

/// <summary>
/// Internal outsourcing access only. Vendor portal access uses the vendor's authenticated company identity.
/// ALL and an empty selection are distinct. A deleted company can never turn a selection into ALL.
/// </summary>
internal sealed record OutsourceVendorScope(bool All, ulong[] VendorIds, ulong Version)
{
    private sealed class ScopeRow
    {
        public string VendorIds { get; set; } = "";
        public ulong Version { get; set; }
    }

    internal static async Task<OutsourceVendorScope> LoadAsync(YfDbContext context, ulong userId, CancellationToken ct)
    {
        var row = await context.Database.SqlQuery<ScopeRow>(
            $"SELECT vendor_ids AS VendorIds, version AS Version FROM outsource_vendor_scopes WHERE user_id={userId}")
            .SingleOrDefaultAsync(ct);
        if (row is null || row.VendorIds == "*") return new(true, [], row?.Version ?? 0);
        if (await AccessService.IsSystemAdminAsync(context.Database.Connection(), context.Database.Transaction(), userId, ct))
            return new(true, [], row.Version);
        return new(false, JsonSerializer.Deserialize<ulong[]>(row.VendorIds) ?? [], row.Version);
    }

    internal void Require(ulong? vendorId)
    {
        if (!All && (vendorId is not ulong id || !VendorIds.Contains(id))) throw ApiException.Forbidden("厂商不在授权范围内");
    }

    internal void RequireAll()
    {
        if (!All) throw ApiException.Forbidden("该操作需要全部厂商范围");
    }

    internal IQueryable<OutsourceItem> Items(IQueryable<OutsourceItem> items) =>
        All ? items : items.Where(x => VendorIds.Contains(x.VendorId));

    internal async Task RequireItemAsync(YfDbContext context, ulong id, CancellationToken ct)
    {
        if (!await Items(context.OutsourceItems.AsNoTracking()).AnyAsync(x => x.Id == id, ct))
            throw ApiException.NotFound("外协记录不存在或已被删除");
    }

    internal void RequireCovers(bool all, ulong[] ids)
    {
        if (!All && (all || ids.Except(VendorIds).Any())) throw ApiException.Forbidden("不能分配或修改超出本人厂商范围的授权");
    }
}

public sealed class OutsourceVendorScopeService(
    IDbContextFactory<YfDbContext> dbFactory, PermissionService ceiling, AuditService audit)
{
    public async Task<OutsourceVendorScopeResponse> GetAsync(CurrentUser actor, ulong id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await AccessService.LockBusinessAsync(db.Database.Connection(), db.Database.RequireTransaction(), ct);
        var (currentActor, allowed) = await CheckActorAsync(db, actor, ct);
        var current = await CheckTargetAsync(db, currentActor, allowed, id, ct);
        var options = await VendorOptionsAsync(db, allowed, ct);
        await tx.CommitAsync(ct);
        return new(current.Version, current.All, current.VendorIds.Intersect(options.Select(x => x.Id)).ToArray(), options, allowed.All);
    }

    public async Task<OutsourceVendorScopeBatchResponse> PreviewBatchAsync(
        CurrentUser actor, OutsourceVendorScopeBatchPreview request, CancellationToken ct)
    {
        ValidateTargets(request.UserIds);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await AccessService.LockBusinessAsync(db.Database.Connection(), db.Database.RequireTransaction(), ct);
        var (currentActor, allowed) = await CheckActorAsync(db, actor, ct);
        var options = await VendorOptionsAsync(db, allowed, ct);
        var optionIds = options.Select(vendor => vendor.Id).ToHashSet();
        var users = new List<OutsourceVendorScopeBatchUser>(request.UserIds.Length);
        foreach (var id in request.UserIds)
        {
            var scope = await CheckTargetAsync(db, currentActor, allowed, id, ct);
            users.Add(new(id, scope.Version, scope.All, scope.VendorIds.Intersect(optionIds).ToArray()));
        }
        await tx.CommitAsync(ct);
        return new(users.ToArray(), options, allowed.All);
    }

    public Task<EmptyResponse> SaveAsync(CurrentUser actor, ulong id, OutsourceVendorScopeUpdate request, CancellationToken ct) =>
        SaveScopesAsync(actor, [new(id, request.ExpectedVersion)], request.All, request.VendorIds, ct);

    public Task<EmptyResponse> SaveBatchAsync(CurrentUser actor, OutsourceVendorScopeBatchUpdate request, CancellationToken ct)
    {
        if (request.Users is not { Length: > 0 and <= 100 } || request.Users.Any(user => user is null))
            throw ApiException.BadRequest("请选择 1 至 100 位用户");
        ValidateTargets(request.Users.Select(user => user.UserId).ToArray());
        return SaveScopesAsync(actor, request.Users, request.All, request.VendorIds, ct);
    }

    private async Task<EmptyResponse> SaveScopesAsync(
        CurrentUser actor, OutsourceVendorScopeBatchTarget[] targets, bool all, ulong[]? vendorIds, CancellationToken ct)
    {
        if (vendorIds is null || vendorIds.Length > 5000 || all && vendorIds.Length != 0)
            throw ApiException.BadRequest("厂商范围无效");
        var ids = vendorIds.Distinct().Order().ToArray();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var conn = db.Database.Connection();
        var transaction = db.Database.RequireTransaction();
        await AccessService.LockManagementAsync(conn, transaction, ct);
        var (currentActor, allowed) = await CheckActorAsync(db, actor, ct);
        allowed.RequireCovers(all, ids);
        if (ids.Length != 0 && await db.OemCompanies.CountAsync(x => ids.Contains(x.Id), ct) != ids.Length)
            throw ApiException.BadRequest("厂商已变化，请重新打开后再保存");
        var changes = new List<(ulong UserId, OutsourceVendorScope Current)>();
        foreach (var target in targets)
        {
            var current = await CheckTargetAsync(db, currentActor, allowed, target.UserId, ct);
            if (current.Version != target.ExpectedVersion)
                throw ApiException.VersionConflict("厂商范围已变化，请重新打开后再保存");
            if (current.All != all || !current.VendorIds.SequenceEqual(ids)) changes.Add((target.UserId, current));
        }
        var value = all ? "*" : JsonSerializer.Serialize(ids);
        foreach (var (id, current) in changes)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO outsource_vendor_scopes(user_id, vendor_ids, version) VALUES ({id}, {value}, 1)
                ON DUPLICATE KEY UPDATE vendor_ids=VALUES(vendor_ids), version=version+1
                """, ct);
            await audit.WriteAsync(conn, transaction, currentActor.Id, "USER_OUTSOURCE_VENDOR_SCOPE", "user", id,
                new { beforeAll = current.All, before = current.VendorIds, afterAll = all, after = ids }, null, ct);
        }
        await tx.CommitAsync(ct);
        return EmptyResponse.Instance;
    }

    private static void ValidateTargets(ulong[]? ids)
    {
        if (ids is not { Length: > 0 and <= 100 } || ids.Contains(0UL) || ids.Distinct().Count() != ids.Length)
            throw ApiException.BadRequest("请选择 1 至 100 位不重复的用户");
    }

    private static Task<OutsourceVendorResponse[]> VendorOptionsAsync(YfDbContext db, OutsourceVendorScope allowed, CancellationToken ct)
    {
        var companies = db.OemCompanies.AsNoTracking();
        if (!allowed.All) companies = companies.Where(x => allowed.VendorIds.Contains(x.Id));
        return companies.OrderBy(x => x.SortNo).ThenBy(x => x.Id)
            .Select(x => new OutsourceVendorResponse(x.Id, x.Name, x.Status)).ToArrayAsync(ct);
    }

    private static async Task<(CurrentUser Actor, OutsourceVendorScope Allowed)> CheckActorAsync(
        YfDbContext db, CurrentUser actor, CancellationToken ct)
    {
        var conn = db.Database.Connection();
        var transaction = db.Database.RequireTransaction();
        actor = await AccessService.RecheckActorAsync(conn, transaction, actor, ct);
        AccessService.RequireInternal(actor);
        var codes = await AccessService.PermissionCodesAsync(conn, transaction, actor.Id, ct);
        if (!codes.Contains("user:manage") || !codes.Contains("user:grant") || !codes.Contains("outsource:vendor_scope"))
            throw ApiException.Forbidden();
        return (actor, await OutsourceVendorScope.LoadAsync(db, actor.Id, ct));
    }

    private async Task<OutsourceVendorScope> CheckTargetAsync(
        YfDbContext db, CurrentUser actor, OutsourceVendorScope allowed, ulong id, CancellationToken ct)
    {
        var conn = db.Database.Connection();
        var transaction = db.Database.RequireTransaction();
        if (actor.Id == id) throw ApiException.Forbidden("不能调整自己的厂商范围");
        if (!await db.Users.AnyAsync(x => x.Id == id && x.UserType == UserTypes.Internal, ct)) throw ApiException.NotFound();
        if (await AccessService.IsSystemAdminAsync(conn, transaction, id, ct))
            throw ApiException.Forbidden("系统管理员固定拥有全部厂商范围");
        await ceiling.EnsureManageUserAsync(conn, transaction, actor, id, ct);
        var current = await OutsourceVendorScope.LoadAsync(db, id, ct);
        allowed.RequireCovers(current.All, current.VendorIds);
        return current;
    }
}
