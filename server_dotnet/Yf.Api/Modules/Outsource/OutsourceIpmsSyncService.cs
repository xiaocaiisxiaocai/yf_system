using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Outsource.Ipms;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Refreshes the IPMS snapshot of open outsourcing items once a day at the configured business time, and on demand.
/// Changes never send mail: an item already sent to its vendor only becomes PENDING_NOTICE for purchasing to review.
/// A failed run keeps the existing data and waits for the next schedule or a manual run. See 外协清单契约 → IPMS 同步.
/// </summary>
public sealed class OutsourceIpmsSyncService(
    IDbContextFactory<YfDbContext> dbFactory,
    AuditService audit,
    IIpmsClient ipms,
    AppOptions options,
    ILogger<OutsourceIpmsSyncService> logger,
    OutsourceFunctionSpecService? functionSpecs = null) : BackgroundService
{
    internal const int BatchSize = 200;
    internal const int MaximumManualItems = 500;
    internal const string DefaultSyncTime = "03:30";
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);
    private const int LeaseMinutes = 10;

    internal sealed record Outcome(int Processed, int Changed, int Closed, int Missing, string? Error);

    // ---- API ----

    public async Task<OutsourceSyncStatusResponse> StatusAsync(CurrentUser actor, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await OutsourceItemService.AuthorizeAnyReadAsync(context, actor, ct, OutsourcePermissions.View, OutsourcePermissions.IpmsSettings);
        return await StatusAsync(context, ct);
    }

    public async Task<OutsourceSyncStatusResponse> SetSyncTimeAsync(CurrentUser actor, OutsourceSyncTimeRequest request, CancellationToken ct)
    {
        var time = request.SyncTime?.Trim() ?? "";
        if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw ApiException.BadRequest("同步时间格式需为 HH:mm");
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var connection = context.Database.Connection();
        var tx = context.Database.RequireTransaction();
        actor = await AccessService.LockActorAsync(connection, tx, actor, ct);
        AccessService.RequireInternal(actor);
        await AccessService.RequirePermissionAsync(connection, tx, actor, OutsourcePermissions.IpmsSettings, ct);
        await EnsureRowAsync(context, ct);
        var before = await context.OutsourceSyncState.AsNoTracking().Where(x => x.Id == 1).Select(x => x.SyncTime).SingleAsync(ct);
        if (before != time)
        {
            await context.OutsourceSyncState.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.SyncTime, time), ct);
            await audit.WriteAsync(connection, tx, actor.Id, "OUTSOURCE_SYNC_TIME", "outsource_settings", null, new
            {
                targetName = "IPMS 同步时间",
                changes = AuditChange.OnlyChanged(new AuditChange("syncTime", "每日同步时间", before, time)),
            }, null, ct);
        }
        await transaction.CommitAsync(ct);
        return await StatusAsync(context, ct);
    }

    /// <summary>Starts or stops the daily update; a run already under way finishes, and manual syncs work either way.</summary>
    public async Task<OutsourceSyncStatusResponse> SetScheduleAsync(CurrentUser actor, ScheduleSwitchRequest request, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var connection = context.Database.Connection();
        var tx = context.Database.RequireTransaction();
        actor = await AccessService.LockActorAsync(connection, tx, actor, ct);
        AccessService.RequireInternal(actor);
        await AccessService.RequirePermissionAsync(connection, tx, actor, OutsourcePermissions.IpmsSettings, ct);
        await EnsureRowAsync(context, ct);
        var before = await context.OutsourceSyncState.AsNoTracking().Where(x => x.Id == 1).Select(x => x.ScheduleEnabled).SingleAsync(ct);
        if (before != request.Enabled)
        {
            await context.OutsourceSyncState.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScheduleEnabled, request.Enabled), ct);
            await audit.WriteAsync(connection, tx, actor.Id, "OUTSOURCE_SYNC_SCHEDULE", "outsource_settings", null, new
            {
                targetName = "更新外协清单定时任务",
                changes = AuditChange.OnlyChanged(new AuditChange("scheduleEnabled", "定时任务", before ? "开启" : "停止", request.Enabled ? "开启" : "停止")),
            }, null, ct);
        }
        await transaction.CommitAsync(ct);
        return await StatusAsync(context, ct);
    }

    /// <summary>Runs a sync now for the selected open items (or all of them) and returns the resulting status.</summary>
    public async Task<OutsourceSyncStatusResponse> SyncNowAsync(CurrentUser actor, OutsourceSyncRequest request, CancellationToken ct)
    {
        var ids = request.ItemIds?.Distinct().ToArray();
        if (ids is { Length: > MaximumManualItems }) throw ApiException.BadRequest($"一次最多同步 {MaximumManualItems} 条");
        var outcome = await RunAsync("MANUAL", actor, ids is { Length: > 0 } ? ids : null, null, ct)
            ?? throw ApiException.Conflict("IPMS 同步正在进行，请稍后再试");
        if (outcome.Error is not null) throw ApiException.Unavailable(outcome.Error);
        return await StatusAsync(actor, ct);
    }

    // ---- run ----

    /// <summary>
    /// One synchronization pass. Returns null when another run holds the lease (or, for a scheduled run, today's run
    /// already started). Item updates are compare-and-set on <c>updated_at</c>, so a concurrent purchasing edit wins and
    /// the item is refreshed on the next run.
    /// </summary>
    internal async Task<Outcome?> RunAsync(string trigger, CurrentUser? actor, ulong[]? itemIds, DateOnly? scheduledFor, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        // Leave connections available to the task/specification and mirror readers between transactions.
        var (claimed, includeClosed) = await TryClaimAsync(context, trigger, actor, itemIds, scheduledFor, ct);
        if (!claimed) return null;

        int processed = 0, changed = 0, closed = 0, missing = 0;
        string? error = null;
        ApiException? authorizationError = null;
        var progress = new OutsourceSyncProgress();
        try
        {
            var vendorKeys = (await OutsourceFieldLayout.LoadAsync(context, ct)).NoticeKeys;
            var scope = context.OutsourceItems.AsNoTracking().Where(x => (includeClosed || x.ClosedAt == null)
                && (itemIds == null || itemIds.Contains(x.Id)) && (trigger != "IMPORT" || x.IpmsRefreshToken != null));
            progress.Total = await scope.CountAsync(ct);
            ulong afterId = 0;
            while (true)
            {
                var batch = await scope.Where(x => x.Id > afterId)
                    .OrderBy(x => x.Id).Take(BatchSize).ToArrayAsync(ct);
                if (batch.Length == 0) break;
                afterId = batch[^1].Id;
                var numbers = batch.Select(x => x.WorkOrderNo).ToArray();
                progress.BeginBatch(numbers);
                if (functionSpecs is not null)
                    await functionSpecs.SyncAsync(numbers, () => RenewLeaseAsync(context, ct), ct, force: trigger != "SCHEDULED", progress: progress);
                progress.Stage = "工令资料";
                var found = trigger == "IMPORT" ? await ipms.LookupForImportAsync(numbers, ct) : await ipms.LookupAsync(numbers, ct);
                var byNo = found.Values.ToDictionary(x => x.WorkOrderNo, StringComparer.OrdinalIgnoreCase);
                foreach (var order in await TaskOnlyOrdersAsync(context, batch.Where(x => !byNo.ContainsKey(x.WorkOrderNo)).ToArray(), ct))
                    byNo[order.WorkOrderNo] = order;
                var now = await DbClock.UtcNowAsync(context, ct, 3);
                var snapshots = await EffectiveSnapshotsAsync(context, batch, byNo, now, ct);
                progress.Stage = "工令写入";
                foreach (var item in batch)
                {
                    processed++;
                    if (!byNo.TryGetValue(item.WorkOrderNo, out var order))
                    {
                        if (!progress.HasFailed(item.WorkOrderNo)) missing++;
                        progress.Complete(item.WorkOrderNo, false);
                        continue;
                    }
                    var result = await ApplyAsync(context, item, order, snapshots[item.Id], now,
                        trigger switch
                        {
                            "SCHEDULED" => OutsourceHistory.IpmsScheduled,
                            "IMPORT" => OutsourceHistory.IpmsImport,
                            _ => OutsourceHistory.IpmsManual,
                        },
                        actor, itemIds is not null, vendorKeys, ct);
                    if (!result.Applied) progress.Fail(item.WorkOrderNo, progress.Stage, "同步期间工令已被修改或删除");
                    progress.Complete(item.WorkOrderNo, true);
                    if (result.Changed) changed++;
                    if (result.Closed) closed++;
                }
                foreach (var group in batch.Where(x => x.IpmsRefreshToken != null && !progress.HasFailed(x.WorkOrderNo))
                    .GroupBy(x => x.IpmsRefreshToken))
                {
                    var completed = group.Select(x => x.Id).ToArray();
                    var token = group.Key;
                    await context.OutsourceItems.Where(x => completed.Contains(x.Id) && x.IpmsRefreshToken == token)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.IpmsRefreshToken, (string?)null)
                            .SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct);
                }
                await RenewLeaseAsync(context, ct);
                if (batch.Length < BatchSize) break;
            }
            // A specification failure still permits the successful task data to be applied.
            if (progress.Failed > 0) error = $"有 {progress.Failed} 笔工令同步失败，请查看同步明细";
        }
        catch (IpmsUnavailableException unavailable)
        {
            error = unavailable.Message;
            progress.FailBatch(error);
        }
        catch (ApiException denied) when (denied.Status == 403)
        {
            error = denied.Message;
            authorizationError = denied;
        }
        catch (OperationCanceledException)
        {
            // A pass that stopped half way must not be recorded as a success.
            error = "同步被中断";
            throw;
        }
        catch (Exception unexpected)
        {
            error = "同步失败，请稍后重试";
            logger.LogWarning(unexpected, "Outsourcing IPMS sync failed.");
        }
        finally
        {
            // Release even when cancelled so the next run is not blocked for the lease period.
            var errorText = error;
            var reportJson = System.Text.Json.JsonSerializer.Serialize(progress.Report());
            await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outsource_sync_state
                SET lease_until=NULL, last_finished_at=UTC_TIMESTAMP(3),
                    last_success_at=CASE WHEN {errorText} IS NULL THEN UTC_TIMESTAMP(3) ELSE last_success_at END,
                    last_error={errorText}, last_processed={processed}, last_changed={changed},
                    last_closed={closed}, last_missing={missing}, last_report_json={reportJson}
                WHERE id=1
                """, CancellationToken.None);
        }
        await context.Database.OpenConnectionAsync(ct);
        await audit.WriteAsync(context.Database.Connection(), null, actor?.Id, "OUTSOURCE_IPMS_SYNC", "outsource_item", null, new
        {
            targetName = "IPMS 同步", trigger, processed, changed, closed, missing, error,
            selected = itemIds?.Length,
        }, null, ct);
        if (authorizationError is not null) throw authorizationError;
        return new(processed, changed, closed, missing, error);
    }

    private static async Task<(bool Claimed, bool IncludeClosed)> TryClaimAsync(YfDbContext context, string trigger, CurrentUser? actor, ulong[]? itemIds,
        DateOnly? scheduledFor, CancellationToken ct)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (actor is not null) await AuthorizeManualSyncAsync(context, actor, itemIds is not null, ct);
        // Denied requests must not replace the last completed run's report.
        var includeClosed = actor is not null && itemIds is not null &&
            (await OutsourceEditor.LoadAsync(context, actor.Id, ct)).IsSystemAdmin;
        if (actor is not null && itemIds is not null && !includeClosed &&
            await context.OutsourceItems.AnyAsync(x => itemIds.Contains(x.Id) && x.ClosedAt != null, ct))
            throw ApiException.Forbidden("仅系统管理员可以刷新已完成的工令");
        await EnsureRowAsync(context, ct);
        var claimed = scheduledFor is { } day
            ? await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outsource_sync_state
                SET lease_until=UTC_TIMESTAMP(3) + INTERVAL {LeaseMinutes} MINUTE, last_started_at=UTC_TIMESTAMP(3),
                    last_trigger={trigger}, scheduled_for={day}
                WHERE id=1 AND (lease_until IS NULL OR lease_until < UTC_TIMESTAMP(3))
                  AND (scheduled_for IS NULL OR scheduled_for < {day})
                """, ct)
            : await context.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE outsource_sync_state
                SET lease_until=UTC_TIMESTAMP(3) + INTERVAL {LeaseMinutes} MINUTE, last_started_at=UTC_TIMESTAMP(3), last_trigger={trigger}
                WHERE id=1 AND (lease_until IS NULL OR lease_until < UTC_TIMESTAMP(3))
                """, ct);
        await transaction.CommitAsync(ct);
        return (claimed != 0, includeClosed);
    }

    private static async Task AuthorizeManualSyncAsync(YfDbContext context, CurrentUser actor, bool selected, CancellationToken ct)
    {
        actor = await OutsourceItemService.AuthorizeWriteAsync(context, actor, ct);
        var grants = await AccessService.PermissionCodesAsync(context.Database.Connection(), context.Database.RequireTransaction(), actor.Id, ct);
        // Only the settings page can run a full sync without list access.
        var canChooseScope = grants.Contains(OutsourcePermissions.View) || (!selected && grants.Contains(OutsourcePermissions.IpmsSettings));
        if (!grants.Contains(OutsourcePermissions.Sync) || !canChooseScope)
            throw ApiException.Forbidden();
    }

    // A previously imported Excel fallback fills only gaps in this snapshot. Existing records
    // without these values keep ordinary IPMS replacement semantics, including cleared fields.
    private static async Task<Dictionary<ulong, OutsourceItem>> EffectiveSnapshotsAsync(YfDbContext db, OutsourceItem[] batch,
        IReadOnlyDictionary<string, IpmsWorkOrder> orders, DateTime now, CancellationToken ct)
    {
        var snapshots = new Dictionary<ulong, OutsourceItem>();
        foreach (var item in batch)
        {
            if (!orders.TryGetValue(item.WorkOrderNo, out var order)) continue;
            var next = new OutsourceItem();
            OutsourceItemService.ApplyIpms(next, order, now);
            snapshots.Add(item.Id, next);
        }
        if (snapshots.Count == 0) return snapshots;
        var ids = snapshots.Keys.ToArray();
        var fallbacks = await (from value in db.OutsourceItemValues
                               join field in db.OutsourceFields on value.FieldId equals field.Id
                               where ids.Contains(value.ItemId) && field.BuiltIn
                               select new { value.ItemId, field.FieldKey, field.Label, value.Value }).ToArrayAsync(ct);
        foreach (var fallback in fallbacks)
            OutsourceItemService.FillMissingIpmsValue(snapshots[fallback.ItemId], fallback.FieldKey, fallback.Value, fallback.Label);
        return snapshots;
    }

    private const string SupervisorKey = "supervisor";

    /// <summary>
    /// A work order outside the MES monitoring list may still have 生产任务单-研发 tasks: it then keeps every other value
    /// as stored and takes only 机构课别 and the two owners from its tasks.
    /// </summary>
    private static async Task<IpmsWorkOrder[]> TaskOnlyOrdersAsync(YfDbContext context, OutsourceItem[] missing, CancellationToken ct)
    {
        if (missing.Length == 0) return [];
        var numbers = missing.Select(x => x.WorkOrderNo).ToArray();
        var tasks = (await context.MesProductionTasks.AsNoTracking().Where(x => numbers.Contains(x.WorkOrderNo)).ToArrayAsync(ct))
            .ToLookup(x => x.WorkOrderNo, StringComparer.OrdinalIgnoreCase);
        return missing.Where(item => tasks[item.WorkOrderNo].Any())
            .Select(item => Ipms.Mes.MesMirrorIpmsClient.WithTasks(new IpmsWorkOrder(item.WorkOrderNo, item.Customer, item.MachineModel,
                item.MechanicalOwner, item.ElectricalOwner, item.WorkOrderIssuedOn, item.Quantity, item.IpmsDueDate, false, item.Supervisor),
                tasks[item.WorkOrderNo]))
            .ToArray();
    }

    private sealed record ItemResult(bool Applied, bool Changed, bool Closed);

    private static async Task<ItemResult> ApplyAsync(YfDbContext context, OutsourceItem item, IpmsWorkOrder order, OutsourceItem next, DateTime now,
        string source, CurrentUser? actor, bool selected, IReadOnlySet<string> vendorKeys, CancellationToken ct)
    {
        // A work order imported before IPMS data exists gets its first due date here.
        var originalDue = item.OriginalDueDate ?? order.DueDate;
        var latestDue = OutsourceItemService.LatestDueAfterIpms(item, originalDue, order.DueDate);
        var ipmsDue = order.DueDate ?? item.IpmsDueDate;
        var fieldChanges = AuditChange.OnlyChanged(
            new AuditChange("customer", "", item.Customer, next.Customer),
            new AuditChange("machineModel", "", item.MachineModel, next.MachineModel),
            new AuditChange("supervisor", "", item.Supervisor, next.Supervisor),
            new AuditChange("mechanicalOwner", "", item.MechanicalOwner, next.MechanicalOwner),
            new AuditChange("electricalOwner", "", item.ElectricalOwner, next.ElectricalOwner),
            new AuditChange("workOrderIssuedOn", "", item.WorkOrderIssuedOn, next.WorkOrderIssuedOn),
            new AuditChange("quantity", "", item.Quantity, next.Quantity),
            new AuditChange("originalDueDate", "", item.OriginalDueDate, originalDue),
            new AuditChange("latestDueDate", "", item.LatestDueDate, latestDue),
            new AuditChange("ipmsDueDate", "", item.IpmsDueDate, ipmsDue));
        // A shipped work order (出机状态 已出机) closes the item; the history says so like a manual completion did.
        var closing = item.ClosedAt is null && order.Closed;
        AuditChange[] changes = closing
            ? [.. fieldChanges, new AuditChange("completed", "完成状态", OutsourceItemService.CompletionLabel(false), OutsourceItemService.CompletionLabel(true))]
            : fieldChanges;
        var changed = changes.Length > 0;
        DateTime? closedAt = closing ? now : item.ClosedAt;
        // A sent item whose snapshot still holds the legacy 机构课别 marker adopts the IPMS value as its baseline: it was never
        // told an IPMS 机构课别, so the first one is not a change for the vendor (2026-12-15 migration).
        var snapshot = OutsourceChangeMarks.LastNoticeValues(item);
        string? rebased = null;
        if (snapshot is not null && snapshot.GetValueOrDefault(SupervisorKey) == OutsourceWorkbook.LegacyBaseline)
        {
            snapshot[SupervisorKey] = next.Supervisor;
            rebased = System.Text.Json.JsonSerializer.Serialize(snapshot);
        }

        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (actor is null) await AccessService.LockBusinessAsync(context.Database.Connection(), context.Database.RequireTransaction(), ct);
        else await AuthorizeManualSyncAsync(context, actor, selected, ct);
        if (item.ClosedAt is not null && (actor is null || !selected || !(await OutsourceEditor.LoadAsync(context, actor.Id, ct)).IsSystemAdmin))
            throw ApiException.Forbidden("仅系统管理员可以刷新已完成的工令");
        if (rebased is not null)
            await context.OutsourceItems.Where(x => x.Id == item.Id && x.LastSentSnapshot == item.LastSentSnapshot)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSentSnapshot, rebased).SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct);
        var row = context.OutsourceItems.Where(x => x.Id == item.Id && x.UpdatedAt == item.UpdatedAt && x.ClosedAt == item.ClosedAt);
        int updated;
        if (changed)
        {
            // A sent item with new IPMS data the vendor sees waits for purchasing to notify the vendor; nothing is mailed here.
            // A closing item is never mailed again, so it does not wait for a notice either.
            var noticeNeeded = closedAt is null && changes.Any(x => vendorKeys.Contains(x.Field) && !(rebased is not null && x.Field == SupervisorKey));
            var sendStatus = noticeNeeded && item.SendStatus == OutsourceSendStatuses.Sent ? OutsourceSendStatuses.PendingNotice : item.SendStatus;
            updated = await row.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Customer, next.Customer).SetProperty(x => x.MachineModel, next.MachineModel)
                .SetProperty(x => x.Supervisor, next.Supervisor).SetProperty(x => x.MechanicalOwner, next.MechanicalOwner)
                .SetProperty(x => x.ElectricalOwner, next.ElectricalOwner).SetProperty(x => x.WorkOrderIssuedOn, next.WorkOrderIssuedOn)
                .SetProperty(x => x.Quantity, next.Quantity)
                .SetProperty(x => x.LatestDueDate, latestDue).SetProperty(x => x.OriginalDueDate, originalDue)
                .SetProperty(x => x.IpmsDueDate, ipmsDue)
                .SetProperty(x => x.SendStatus, sendStatus).SetProperty(x => x.IpmsSyncedAt, now)
                .SetProperty(x => x.ClosedAt, closedAt), ct);
        }
        else
        {
            // Nothing changed: record the sync time without bumping the edit version (updated_at stays as is).
            updated = await row.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IpmsSyncedAt, now).SetProperty(x => x.ClosedAt, closedAt).SetProperty(x => x.IpmsDueDate, ipmsDue)
                .SetProperty(x => x.UpdatedAt, x => x.UpdatedAt), ct);
        }
        if (updated > 0 && changes.Length > 0)
        {
            OutsourceHistory.Add(context, item.Id, changes, source, actor?.Id);
            await context.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return new(updated > 0, updated > 0 && changed, updated > 0 && closing);
    }

    // ---- schedule ----

    /// <summary>Whether the scheduled run for the current business day (UTC+8) is due.</summary>
    internal static bool IsDue(string syncTime, DateOnly? scheduledFor, DateTime utcNow, out DateOnly businessDay)
    {
        var local = utcNow.AddHours(8);
        businessDay = DateOnly.FromDateTime(local);
        if (!TimeOnly.TryParseExact(syncTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) at = new(3, 30);
        return TimeOnly.FromDateTime(local) >= at && (scheduledFor is null || scheduledFor < businessDay);
    }

    // Recheck tokens inside the shared sync lease. Rotate past failing rows so later imports are not starved.
    private ulong importCursor;
    private DateTime retryImportsAfter;
    internal async Task<Outcome?> DrainImportsAsync(YfDbContext context, CancellationToken ct)
    {
        var pending = context.OutsourceItems.AsNoTracking().Where(x => x.IpmsRefreshToken != null && x.ClosedAt == null);
        var ids = await pending.Where(x => x.Id > importCursor).OrderBy(x => x.Id).Select(x => x.Id).Take(BatchSize).ToArrayAsync(ct);
        if (ids.Length == 0 && importCursor != 0)
        {
            // Newer IDs can still run immediately. Do not force-fetch a failing batch every minute.
            if (DateTime.UtcNow < retryImportsAfter) return null;
            ids = await pending.OrderBy(x => x.Id).Select(x => x.Id).Take(BatchSize).ToArrayAsync(ct);
        }
        if (ids.Length == 0) return null;
        var outcome = await RunAsync("IMPORT", null, ids, null, ct);
        if (outcome is not null)
        {
            importCursor = ids[^1];
            if (outcome.Error is not null) retryImportsAfter = DateTime.UtcNow.AddMinutes(10);
        }
        return outcome;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        using var timer = new PeriodicTimer(ScanInterval);
        do
        {
            try
            {
                if (!await ipms.IsConfiguredAsync(stoppingToken)) continue;
                await using var context = await dbFactory.CreateDbContextAsync(stoppingToken);
                await EnsureRowAsync(context, stoppingToken);
                var state = await context.OutsourceSyncState.AsNoTracking().SingleAsync(x => x.Id == 1, stoppingToken);
                var now = await DbClock.UtcNowAsync(context, stoppingToken, 3);
                var outcome = state.ScheduleEnabled && IsDue(state.SyncTime, state.ScheduledFor, now, out var day)
                    ? await RunAsync("SCHEDULED", null, null, day, stoppingToken)
                    : await DrainImportsAsync(context, stoppingToken);
                if (outcome is not null)
                    logger.LogInformation("Outsourcing IPMS sync: {Processed} processed, {Changed} changed, {Closed} closed, {Missing} missing, error {Error}.",
                        outcome.Processed, outcome.Changed, outcome.Closed, outcome.Missing, outcome.Error);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Outsourcing IPMS sync scheduler failed; retrying next cycle."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    // ---- helpers ----

    private static Task RenewLeaseAsync(YfDbContext context, CancellationToken ct) => context.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE outsource_sync_state SET lease_until=UTC_TIMESTAMP(3) + INTERVAL {LeaseMinutes} MINUTE WHERE id=1", ct);

    private static Task EnsureRowAsync(YfDbContext context, CancellationToken ct) =>
        context.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO outsource_sync_state(id,sync_time) VALUES(1,{DefaultSyncTime}) ON DUPLICATE KEY UPDATE id=1", ct);

    private async Task<OutsourceSyncStatusResponse> StatusAsync(YfDbContext context, CancellationToken ct)
    {
        await EnsureRowAsync(context, ct);
        var state = await context.OutsourceSyncState.AsNoTracking().SingleAsync(x => x.Id == 1, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var running = state.LeaseUntil is { } lease && lease > now;
        // A process crash cannot run the finally block. Do not attribute the previous result to the expired run.
        var interrupted = !running && state.LeaseUntil != null && state.LastStartedAt is { } start
            && (state.LastFinishedAt == null || start > state.LastFinishedAt);
        return new(state.SyncTime, state.ScheduleEnabled, await ipms.IsConfiguredAsync(ct), running,
            Utc(state.LastStartedAt), interrupted ? null : Utc(state.LastFinishedAt), Utc(state.LastSuccessAt),
            interrupted ? "同步任务已过期，未收到完成结果，请检查后台服务并重新同步" : state.LastError, state.LastTrigger,
            interrupted ? 0 : state.LastProcessed, interrupted ? 0 : state.LastChanged,
            interrupted ? 0 : state.LastClosed, interrupted ? 0 : state.LastMissing,
            running || interrupted || state.LastReportJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<OutsourceSyncReport>(state.LastReportJson),
            await context.OutsourceItems.CountAsync(x => x.IpmsRefreshToken != null && x.ClosedAt == null, ct), options.WorkerEnabled);
    }

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
