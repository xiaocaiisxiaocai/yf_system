using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

public sealed partial class OutsourceIpmsSyncService
{
    private readonly SemaphoreSlim manualWake = new(0, 1);

    // Persist the scope and actor, never login credentials. Completed batches are excluded on restart.
    internal sealed record ManualJob(string RunId, ulong ActorId, string EmployeeNo, bool Selected, bool IncludeClosed,
        ulong[] Ids, ulong AfterId = 0, int Processed = 0, int Changed = 0, int Closed = 0, int Missing = 0,
        OutsourceSyncReport? Checkpoint = null, ulong[]? FailedIds = null);

    public async Task<OutsourceSyncStatusResponse> SyncNowAsync(CurrentUser actor, OutsourceSyncRequest request, CancellationToken ct)
    {
        var ids = request.ItemIds?.Distinct().ToArray();
        if (ids is { Length: > MaximumManualItems }) throw ApiException.BadRequest($"一次最多同步 {MaximumManualItems} 条");
        if (ids is { Length: 0 }) ids = null;
        if (request.RetryRunId != null && ids != null) throw ApiException.BadRequest("重试失败项时不能同时指定工令");
        // Only an explicit list requires list access. A retry's scope comes exclusively from the server.
        var selected = ids != null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            await AuthorizeManualSyncAsync(db, actor, selected, ct);
            var vendors = await OutsourceVendorScope.LoadAsync(db, actor.Id, ct);
            if (!selected) vendors.RequireAll();
            await EnsureRowAsync(db, ct);
            var state = (await db.OutsourceSyncState.FromSqlRaw("SELECT * FROM outsource_sync_state WHERE id=1 FOR UPDATE")
                .AsNoTracking().ToArrayAsync(ct)).Single();
            if (state.ManualJobJson != null || state.LeaseUntil > await DbClock.UtcNowAsync(db, ct, 3))
                throw ApiException.Conflict("IPMS 同步正在进行，请稍后再试");
            if (request.RetryRunId != null)
            {
                await AccessService.RequirePermissionAsync(db.Database.Connection(), db.Database.RequireTransaction(), actor, OutsourcePermissions.SyncView, ct);
                if (request.RetryRunId != state.RunId || state.RetryIdsJson == null)
                    throw ApiException.Conflict("同步结果已更新，请刷新后重试");
                ids = JsonSerializer.Deserialize<ulong[]>(state.RetryIdsJson)!;
                if (ids.Length == 0) throw ApiException.BadRequest("没有可重试的失败工令");
            }

            var includeClosed = ids != null && await AccessService.IsSystemAdminAsync(db.Database.Connection(), db.Database.RequireTransaction(), actor.Id, ct);
            var scope = vendors.Items(db.OutsourceItems.AsNoTracking());
            if (ids != null)
            {
                scope = scope.Where(x => ids.Contains(x.Id));
                if (!includeClosed && await scope.AnyAsync(x => x.ClosedAt != null, ct))
                    throw ApiException.Forbidden("仅系统管理员可以刷新已完成的工令");
            }
            else scope = scope.Where(x => x.ClosedAt == null);
            var frozen = await scope.OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(ct);
            if (!vendors.All && ids is not null && frozen.Length != ids.Length) throw ApiException.Forbidden();
            if (ids != null && frozen.Length == 0) throw ApiException.Conflict("所选工令已不存在，请刷新后再试");
            var runId = Guid.NewGuid().ToString("N");
            var job = JsonSerializer.Serialize(new ManualJob(runId, actor.Id, actor.EmployeeNo, selected || includeClosed, includeClosed, frozen));
            var live = JsonSerializer.Serialize(new OutsourceSyncLive("排队中", null, 0, frozen.Length, 0, 0, 0));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outsource_sync_state SET manual_job_json={job}, live_json={live}, run_id={runId},
                    last_started_at=UTC_TIMESTAMP(3), last_trigger='MANUAL', lease_until=NULL, retry_ids_json=NULL
                WHERE id=1
                """, ct);
            await tx.CommitAsync(ct);
        }
        // Once committed the task must run even if the browser disconnects before receiving its response.
        try { return await OperatorStatusAsync(actor, true, ct); }
        finally
        {
            try { manualWake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
        }
    }

    internal async Task<Outcome?> DrainManualAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var connectionString = db.Database.GetConnectionString()!;
        if (!await db.OutsourceSyncState.AnyAsync(x => x.Id == 1 && x.ManualJobJson != null, ct)) return null;
        // A dedicated non-pooled connection avoids starving the application pool. A process crash releases the lock.
        await using var connection = new MySqlConnection(new MySqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(ct);
        await using var lease = await MySqlNamedLock.TryAcquireAsync(connection, MySqlNamedLock.Name("ipms-manual", connection.Database), 0, ct);
        if (lease == null) return null;
        var json = await db.OutsourceSyncState.Where(x => x.Id == 1).Select(x => x.ManualJobJson).SingleAsync(ct);
        if (json == null) return null;
        var job = JsonSerializer.Deserialize<ManualJob>(json)!;
        var actor = new CurrentUser(job.ActorId, job.EmployeeNo, UserTypes.Internal, null);
        return await RunAsync("MANUAL", actor, job.Ids, null, ct, job, connection);
    }

    private async Task ManualLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await DrainManualAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Manual IPMS sync worker failed."); }
            await manualWake.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
    }
}
