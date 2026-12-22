using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Outsource.Ipms;

namespace Yf.Api.Tests;

/// <summary>Daily and manual IPMS synchronization of the outsourcing list (外协清单契约 → IPMS 同步).</summary>
public sealed class OutsourceSyncTests
{
    private sealed class StubIpms : IIpmsClient
    {
        public Dictionary<string, IpmsWorkOrder> Orders { get; } = new(StringComparer.Ordinal);
        public bool Unavailable { get; set; }
        public Func<CancellationToken, Task>? DuringLookup { get; set; }
        public Task<bool> IsConfiguredAsync(CancellationToken ct) => Task.FromResult(true);

        public async Task<IReadOnlyDictionary<string, IpmsWorkOrder>> LookupAsync(IReadOnlyCollection<string> workOrderNos, CancellationToken ct)
        {
            if (Unavailable) throw new IpmsUnavailableException("IPMS 暂时无法连接，请稍后再试");
            if (DuringLookup is { } action) await action(ct);
            return workOrderNos.Where(Orders.ContainsKey)
                .ToDictionary(no => no, no => Orders[no], StringComparer.Ordinal);
        }

        public void Add(string no) => Orders[no] = new(
            no, "超穎(泰國)", "ST-201L", "机构甲", "电控乙", new DateOnly(2026, 9, 30),
            1, new DateOnly(2026, 12, 31), false);
    }

    [Theory]
    [InlineData("02:00", null, "2026-11-09T17:59:00Z", false)] // 01:59 business time
    [InlineData("02:00", null, "2026-11-09T18:00:00Z", true)]  // 02:00 business time
    [InlineData("02:00", "2026-11-10", "2026-11-09T20:00:00Z", false)] // already ran today
    [InlineData("02:00", "2026-11-09", "2026-11-09T20:00:00Z", true)]
    [InlineData("23:30", "2026-11-09", "2026-11-10T15:00:00Z", false)] // 23:00 business time
    public void ScheduledRunIsDueOncePerBusinessDayAfterTheConfiguredTime(string time, string? scheduledFor, string utcNow, bool due)
    {
        var last = scheduledFor is null ? (DateOnly?)null : DateOnly.Parse(scheduledFor, System.Globalization.CultureInfo.InvariantCulture);
        var now = DateTime.Parse(utcNow, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(due, OutsourceIpmsSyncService.IsDue(time, last, now, out _));
    }

    [Fact(Timeout = 180_000)]
    public async Task SyncReportRequiresExplicitReadEvenForOperatorsAndSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("sync_view", ct);
        var (buyer, viewer) = await SetupActorsAsync(database, ct);
        var sync = new OutsourceIpmsSyncService(EfTestSupport.DbContextFactory(database.Options),
            new AuditService([]), new StubIpms(), new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance);
        await sync.StatusAsync(buyer, ct);
        await database.ExecuteAsync("""
            DELETE FROM role_permissions WHERE role_id=81;
            INSERT INTO role_permissions(role_id,permission_id) SELECT 81,id FROM permissions WHERE code='outsource:sync_view';
            UPDATE outsource_sync_state SET last_error='private failure', last_processed=7, run_id='run-private' WHERE id=1;
            """, ct);
        Assert.Equal("private failure", (await sync.StatusAsync(viewer, ct)).LastError);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(viewer, new(null), ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SetScheduleAsync(viewer, new(false), ct))).Status);
        await database.ExecuteAsync("""
            DELETE FROM role_permissions WHERE role_id=81;
            INSERT INTO role_permissions(role_id,permission_id) SELECT 81,id FROM permissions WHERE code='outsource:ipms_settings';
            """, ct);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.StatusAsync(viewer, ct))).Status);
        static void Hidden(OutsourceSyncStatusResponse status)
        {
            Assert.Null(status.LastError);
            Assert.Null(status.LastReport);
            Assert.Null(status.Live);
            Assert.Null(status.RunId);
            Assert.Null(status.LastStartedAt);
            Assert.Equal(0, status.LastProcessed);
            Assert.Equal(0, status.PendingImports);
        }
        Hidden(await sync.ControlAsync(viewer, ct));
        Hidden(await sync.SetScheduleAsync(viewer, new(false), ct));
        Hidden(await sync.SetSyncTimeAsync(viewer, new("04:35"), ct));
        await database.ExecuteAsync("""
            DELETE FROM role_permissions WHERE role_id=81;
            INSERT INTO role_permissions(role_id,permission_id) SELECT 81,id FROM permissions
              WHERE code IN ('outsource:view','outsource:sync','outsource:sync_all');
            """, ct);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.StatusAsync(viewer, ct))).Status);
        Hidden(await sync.ControlAsync(viewer, ct));
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(viewer, new(null, "run-private"), ct))).Status);
        var queued = await sync.SyncNowAsync(viewer, new(null), ct);
        Assert.True(queued.Running);
        Hidden(queued);
        Assert.NotNull((await sync.StatusAsync(buyer, ct)).RunId);
        await database.ExecuteAsync("INSERT INTO role_permissions(role_id,permission_id) SELECT 81,id FROM permissions WHERE code='outsource:sync_view'", ct);
        Assert.NotNull((await sync.StatusAsync(viewer, ct)).Live);
        await database.ExecuteAsync("INSERT INTO outsource_vendor_scopes(user_id,vendor_ids,version) VALUES(9812,'[]',1)", ct);
        var limited = await sync.StatusAsync(viewer, ct);
        Assert.True(limited.VendorRestricted);
        Hidden(limited);
    }

    [Fact(Timeout = 180_000)]
    public async Task SyncRefreshesOpenItemsAndOnlyFlagsSentOnesForNotice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_sync", ct);
        var (buyer, viewer) = await SetupActorsAsync(database, ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var sync = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance);

        var vendor = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var type = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, type, ct, vendorIds: [vendor.Id]);
        foreach (var no in new[] { "A1", "B1", "C1", "D1", "E1" }) ipms.Add(no);
        var imported = await items.ImportAsync(buyer, new(new[] { "A1", "B1", "C1", "D1", "E1", "F1" }
            .Select((no, index) => new OutsourceImportRow(index + 2, "2026-11-04", no, "鼎亚", "OEMA")).ToArray()), ct);
        Assert.Equal((6, 0, 0), (imported.Created, imported.Skipped, imported.Failed));
        var pendingImport = imported.Rows.Single(x => x.Key == "F1");
        Assert.Equal(("CREATED", "IPMS 暂无资料，可先导入，后续同步补齐"), (pendingImport.Status, pendingImport.Message));
        var repeated = await items.ImportAsync(buyer, new([new(2, "2026-11-04", "F1", "鼎亚", "OEMA")]), ct);
        Assert.Equal((0, 1, 0), (repeated.Created, repeated.Skipped, repeated.Failed));
        await database.ExecuteAsync("UPDATE outsource_items SET send_status='SENT' WHERE work_order_no IN ('A1','C1','E1')", ct);
        OutsourceItemResponse Row(IEnumerable<OutsourceItemResponse> rows, string no) => rows.Single(x => x.WorkOrderNo == no);
        var before = (await items.ListAsync(buyer, Query(true), 1, 20, 0, ct)).List;
        var pending = Row(before, "F1");
        Assert.Equal((vendor.Id, type.Id, new DateOnly(2026, 11, 4), "NORMAL", "UNSENT"),
            (pending.VendorId, pending.TypeId, pending.OutsourceDate, pending.Status, pending.SendStatus));
        Assert.Null(pending.Customer);
        Assert.Null(pending.MachineModel);
        Assert.Null(pending.MechanicalOwner);
        Assert.Null(pending.ElectricalOwner);
        Assert.Null(pending.WorkOrderIssuedOn);
        Assert.Null(pending.Quantity);
        Assert.Null(pending.OriginalDueDate);
        Assert.Null(pending.LatestDueDate);
        Assert.Null(pending.IpmsSyncedAt);

        // IPMS moves its due date and the owner: the owner is synced, 最新交期 follows the new IPMS date and 原始交期 stays.
        ipms.Orders["A1"] = ipms.Orders["A1"] with { DueDate = new DateOnly(2027, 1, 15), MechanicalOwner = "新执行人" };
        ipms.Orders["B1"] = ipms.Orders["B1"] with { Quantity = 2 };
        // A sent item that IPMS reports shipped (出机状态 已出机) closes, even with a vendor-visible change in the same pass.
        ipms.Orders["C1"] = ipms.Orders["C1"] with { Closed = true, Quantity = 5 };
        ipms.Orders.Remove("D1");
        ipms.Add("F1");

        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(viewer, new(null), ct))).Status);
        // The HTTP request only persists the work. A second request cannot replace it.
        var queued = await sync.SyncNowAsync(buyer, new(null), ct);
        Assert.True(queued.Running);
        Assert.False(string.IsNullOrWhiteSpace(queued.RunId));
        Assert.NotNull(queued.Live);
        Assert.Equal(0, queued.Live.Processed);
        Assert.Null(queued.LastReport);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(buyer, new([pending.Id]), ct))).Status);
        Assert.Equal(queued.RunId, (await sync.StatusAsync(viewer, ct)).RunId);

        // Simulate a worker disappearing mid-lookup. Its job survives and a fresh worker
        // resumes the same run. A contending worker cannot consume a job already in progress.
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ipms.DuringLookup = token =>
        {
            stopped.Cancel();
            return Task.FromCanceled(token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sync.DrainManualAsync(stopped.Token));
        var interruptedJob = await sync.StatusAsync(viewer, ct);
        Assert.True(interruptedJob.Running);
        Assert.Equal(queued.RunId, interruptedJob.RunId);
        using var replacement = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance);
        OutsourceSyncStatusResponse? live = null;
        OutsourceIpmsSyncService.Outcome? competingRun = null;
        ipms.DuringLookup = async token =>
        {
            ipms.DuringLookup = null;
            live = await sync.StatusAsync(viewer, token);
            competingRun = await sync.DrainManualAsync(token);
        };
        var resumed = await replacement.DrainManualAsync(ct);
        ipms.DuringLookup = null;
        Assert.Null(competingRun);
        Assert.NotNull(resumed);
        Assert.Null(resumed.Error);
        Assert.NotNull(live);
        Assert.True(live.Running);
        Assert.Equal(queued.RunId, live.RunId);
        Assert.NotNull(live.Live);
        Assert.False(string.IsNullOrWhiteSpace(live.Live.Stage));
        Assert.NotEqual(queued.Live.Stage, live.Live.Stage);
        Assert.Equal((6, 0, 0, 0, 0), (live.Live.Total, live.Live.Processed, live.Live.Succeeded, live.Live.Failed, live.Live.Missing));
        Assert.Null(await sync.DrainManualAsync(ct));
        var status = await sync.StatusAsync(buyer, ct);
        Assert.Equal(queued.RunId, status.RunId);
        Assert.Null(status.Live);
        Assert.Equal((6, 4, 1, 1, (string?)null, "MANUAL"),
            (status.LastProcessed, status.LastChanged, status.LastClosed, status.LastMissing, status.LastError, status.LastTrigger));
        Assert.NotNull(status.LastReport);
        Assert.Equal((6, 5, 0, 0), (status.LastReport.Total, status.LastReport.Succeeded, status.LastReport.Failed, status.LastReport.Unprocessed));
        Assert.Equal("D1", Assert.Single(status.LastReport.Issues).WorkOrderNo);
        Assert.NotNull(status.LastSuccessAt);
        Assert.False(status.Running);

        var after = (await items.ListAsync(buyer, Query(true), 1, 20, 0, ct)).List;
        var filled = Row(after, "F1");
        Assert.Equal((pending.Id, pending.SerialNo, pending.VendorId, pending.TypeId, pending.OutsourceDate, pending.SendStatus),
            (filled.Id, filled.SerialNo, filled.VendorId, filled.TypeId, filled.OutsourceDate, filled.SendStatus));
        Assert.Equal(("超穎(泰國)", "ST-201L", "机构甲", "电控乙", new DateOnly(2026, 9, 30), 1),
            (filled.Customer, filled.MachineModel, filled.MechanicalOwner, filled.ElectricalOwner, filled.WorkOrderIssuedOn, filled.Quantity));
        Assert.Equal((new DateOnly(2026, 12, 31), new DateOnly(2026, 12, 31)), (filled.OriginalDueDate, filled.LatestDueDate));
        Assert.NotNull(filled.IpmsSyncedAt);
        var filledHistory = await items.ChangesAsync(viewer, filled.Id, ct);
        Assert.Contains(filledHistory, change => change.Field == "originalDueDate" && change.OldValue is null);
        Assert.Contains(filledHistory, change => change.Field == "latestDueDate" && change.OldValue is null);
        var a = Row(after, "A1");
        Assert.Equal((new DateOnly(2027, 1, 15), new DateOnly(2026, 12, 31), "新执行人", "PENDING_NOTICE"), (a.LatestDueDate, a.OriginalDueDate, a.MechanicalOwner, a.SendStatus));
        var aHistory = await items.ChangesAsync(viewer, a.Id, ct);
        Assert.Contains(aHistory, change => change.Field == "latestDueDate" && change.OldValue == "2026-12-31" && change.NewValue == "2027-01-15");
        Assert.DoesNotContain(aHistory, change => change.Field == "originalDueDate" && change.OldValue is not null);
        Assert.Contains(aHistory, change => change.Field == "ipmsDueDate" && change.OldValue == "2026-12-31" && change.NewValue == "2027-01-15" && change.Source == "IPMS_MANUAL");
        Assert.Contains(aHistory, change => change.Field == "ipmsDueDate" && change.OldValue is null && change.NewValue == "2026-12-31" && change.Source == "IMPORT");
        var b = Row(after, "B1");
        Assert.Equal((2, "UNSENT"), (b.Quantity, b.SendStatus));
        var c = Row(after, "C1");
        // A closing item is never mailed again, so it does not wait for a notice; the history records the completion.
        Assert.Equal((true, 5, "SENT"), (c.Closed, c.Quantity, c.SendStatus));
        var completion = Assert.Single((await items.ChangesAsync(viewer, c.Id, ct)).Where(x => x.Field == "completed"));
        Assert.Equal(("完成状态", "未完成", "已完成", "IPMS_MANUAL", "采购"), (completion.Label, completion.OldValue, completion.NewValue, completion.Source, completion.ActorName));
        Assert.Equal(Row(before, "D1").UpdatedAt, Row(after, "D1").UpdatedAt);
        // An unchanged item records the sync time but keeps its edit version and send status.
        var e = Row(after, "E1");
        Assert.Equal((Row(before, "E1").UpdatedAt, "SENT"), (e.UpdatedAt, e.SendStatus));
        Assert.NotEqual(Row(before, "E1").IpmsSyncedAt, e.IpmsSyncedAt);
        Assert.NotEqual(Row(before, "A1").UpdatedAt, a.UpdatedAt);
        Assert.DoesNotContain((await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List, x => x.WorkOrderNo == "C1");

        // Each changed IPMS field is kept in the item's history with its source and the person who synced.
        var ownerHistory = Assert.Single((await items.ChangesAsync(viewer, a.Id, ct)).Where(x => x.Source != "IMPORT" && x.Field == "mechanicalOwner"));
        Assert.Equal(("mechanicalOwner", "机构执行人", "机构甲", "新执行人", "IPMS_MANUAL", "采购"),
            (ownerHistory.Field, ownerHistory.Label, ownerHistory.OldValue, ownerHistory.NewValue, ownerHistory.Source, ownerHistory.ActorName));
        var quantityHistory = Assert.Single((await items.ChangesAsync(viewer, b.Id, ct)).Where(x => x.Source != "IMPORT"));
        Assert.Equal(("quantity", "1", "2"), (quantityHistory.Field, quantityHistory.OldValue, quantityHistory.NewValue));
        Assert.Empty((await items.ChangesAsync(viewer, e.Id, ct)).Where(x => x.Source != "IMPORT"));

        // Closed items are no longer synchronized; a second run changes nothing.
        var again = await sync.RunManualToCompletionAsync(buyer, new(null), ct);
        Assert.Equal((5, 0, 0, 1), (again.LastProcessed, again.LastChanged, again.LastClosed, again.LastMissing));
        var selected = await sync.RunManualToCompletionAsync(buyer, new([a.Id]), ct);
        Assert.Equal(1, selected.LastProcessed);

        // An outage keeps the data and records the error; the last success time stays.
        ipms.Unavailable = true;
        var outage = await sync.SyncNowAsync(buyer, new(null), ct);
        Assert.True(outage.Running);
        var failure = await sync.DrainManualAsync(ct);
        Assert.NotNull(failure);
        Assert.Equal("IPMS 暂时无法连接，请稍后再试", failure.Error);
        var failed = await sync.StatusAsync(viewer, ct);
        Assert.False(failed.Running);
        Assert.Equal(outage.RunId, failed.RunId);
        Assert.Equal(5, failed.Retryable);
        Assert.NotNull(failed.LastReport);
        Assert.Equal((5, 0, 5), (failed.LastReport.Total, failed.LastReport.Succeeded, failed.LastReport.Failed));
        Assert.Equal(5, failed.LastReport.Issues.Length);
        Assert.All(failed.LastReport.Issues, issue => Assert.Equal("工令资料", issue.Stage));
        Assert.Equal(("IPMS 暂时无法连接，请稍后再试", selected.LastSuccessAt), (failed.LastError, failed.LastSuccessAt));
        Assert.Equal("新执行人", Row((await items.ListAsync(buyer, Query(true), 1, 20, 0, ct)).List, "A1").MechanicalOwner);
        ipms.Unavailable = false;

        // A retry targets the failed snapshot only. New work orders must not be swept into the retry.
        ipms.Add("NEW");
        var added = await items.ImportAsync(buyer, new([new(2, "2026-11-04", "NEW", "鼎亚", "OEMA")]), ct);
        Assert.Equal(1, added.Created);
        var retried = await sync.RunManualToCompletionAsync(buyer, new(null, failed.RunId), ct);
        Assert.NotEqual(failed.RunId, retried.RunId);
        Assert.Equal(5, retried.LastProcessed);
        Assert.Equal(0, retried.Retryable);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(buyer, new(null, failed.RunId), ct))).Status);
        Assert.Equal(retried.RunId, (await sync.StatusAsync(viewer, ct)).RunId);

        // A run in progress blocks another one.
        await database.ExecuteAsync("UPDATE outsource_sync_state SET lease_until=UTC_TIMESTAMP(3) + INTERVAL 5 MINUTE WHERE id=1", ct);
        Assert.True((await sync.StatusAsync(viewer, ct)).Running);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(buyer, new(null), ct))).Status);
        await database.ExecuteAsync("UPDATE outsource_sync_state SET last_started_at=UTC_TIMESTAMP(3), lease_until=UTC_TIMESTAMP(3)-INTERVAL 1 SECOND WHERE id=1", ct);
        var interrupted = await sync.StatusAsync(viewer, ct);
        Assert.False(interrupted.Running);
        Assert.Contains("未收到完成结果", interrupted.LastError);
        Assert.Null(interrupted.LastReport);
        Assert.Null(interrupted.LastFinishedAt);
        Assert.Equal(retried.LastSuccessAt, interrupted.LastSuccessAt);
        await database.ExecuteAsync("UPDATE outsource_sync_state SET lease_until=NULL WHERE id=1", ct);

    }

    private static async Task<(CurrentUser Buyer, CurrentUser Viewer)> SetupActorsAsync(
        SchemaShapeTests.SchemaDatabaseScope database, CancellationToken ct)
    {
        // A separate connection commits the permission change while the IPMS request is in flight.
        database.Options.ConnectionString = new MySqlConnectionStringBuilder(database.Options.ConnectionString) { MaximumPoolSize = 2 }.ConnectionString;
        await database.InitializeBusinessFixtureAsync(ct);
        // These scenarios predate 变更时需通知: every vendor-visible column starts a notice (the migration default marks only 状态 and 外发厂商).
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (80,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (81,'外协查看',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 80,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO role_permissions(role_id,permission_id) SELECT 81,id FROM permissions WHERE code IN ('outsource:view','outsource:history','outsource:sync_view');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9811,'os_sync_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9812,'os_sync_viewer','unused','主管','viewer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9811,80),(9812,81);
            """, ct);
        var buyer = new CurrentUser(9811, "os_sync_buyer", "INTERNAL", null);
        var viewer = new CurrentUser(9812, "os_sync_viewer", "INTERNAL", null);
        return (buyer, viewer);
    }

    [Fact(Timeout = 180_000)]
    public async Task UnchangedItemsShareOneWriteWithoutHidingAConcurrentEdit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_sync_unchanged", ct);
        var (buyer, viewer) = await SetupActorsAsync(database, ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var sync = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance);
        var vendor = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var type = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, type, ct, vendorIds: [vendor.Id]);
        string[] numbers = ["A1", "B1", "C1", "D1"];
        foreach (var no in numbers) ipms.Add(no);
        await items.ImportAsync(buyer, new(numbers.Select((no, index) => new OutsourceImportRow(index + 2, "2026-11-04", no, "鼎亚", "OEMA")).ToArray()), ct);
        await database.ExecuteAsync("UPDATE outsource_items SET ipms_synced_at='2026-11-01', updated_at=updated_at", ct);
        async Task<Dictionary<string, OutsourceItemResponse>> RowsAsync() =>
            (await items.ListAsync(viewer, Query(true), 1, 20, 0, ct)).List.ToDictionary(x => x.WorkOrderNo);
        var before = await RowsAsync();

        // B1 is edited and C1 deleted after the run read them; D1 really changes in IPMS.
        ipms.Orders["D1"] = ipms.Orders["D1"] with { Quantity = 9 };
        ipms.DuringLookup = token => database.ExecuteAsync("""
            UPDATE outsource_items SET remark='刚刚编辑', updated_at=updated_at + INTERVAL 1 SECOND WHERE work_order_no='B1';
            DELETE FROM outsource_items WHERE work_order_no='C1'
            """, token);
        var outcome = await sync.RunAsync("SCHEDULED", null, null, new DateOnly(2026, 11, 10), ct);
        Assert.Equal((4, 1), (outcome!.Processed, outcome.Changed));
        var after = await RowsAsync();
        Assert.Equal(before["A1"].UpdatedAt, after["A1"].UpdatedAt);
        Assert.NotEqual(before["A1"].IpmsSyncedAt, after["A1"].IpmsSyncedAt);
        Assert.Equal((before["B1"].IpmsSyncedAt, "刚刚编辑"), (after["B1"].IpmsSyncedAt, after["B1"].Remark));
        Assert.Equal(9, after["D1"].Quantity);
        var report = (await sync.StatusAsync(viewer, ct)).LastReport!;
        Assert.Equal((2, 2), (report.Succeeded, report.Failed));
        Assert.Equal(["B1", "C1"], report.Issues.Select(x => x.WorkOrderNo).Order());
    }

    [Fact(Timeout = 180_000)]
    public async Task ScheduledSyncAndQueuedWorkRecheckPermissions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_schedule", ct);
        var (buyer, viewer) = await SetupActorsAsync(database, ct);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var sync = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance);

        var vendor = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var type = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, type, ct, vendorIds: [vendor.Id]);
        ipms.Add("A1");
        ipms.Orders["A1"] = ipms.Orders["A1"] with { MechanicalOwner = "新执行人" };
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "A1", "鼎亚", "OEMA")]), ct);
        var a = (await items.ListAsync(viewer, Query(true), 1, 20, 0, ct)).List.Single();

        // The scheduled run happens once per business day.
        var day = new DateOnly(2026, 11, 10);
        Assert.NotNull(await sync.RunAsync("SCHEDULED", null, null, day, ct));
        Assert.Null(await sync.RunAsync("SCHEDULED", null, null, day, ct));
        Assert.Equal("SCHEDULED", (await sync.StatusAsync(viewer, ct)).LastTrigger);

        // Sync time: settings permission and HH:mm only.
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() => sync.SetSyncTimeAsync(buyer, new("25:00"), ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SetSyncTimeAsync(viewer, new("03:30"), ct))).Status);
        Assert.Equal("03:30", (await sync.SetSyncTimeAsync(buyer, new("03:30"), ct)).SyncTime);
        Assert.Equal("03:30", (await sync.StatusAsync(viewer, ct)).SyncTime);

        // The daily update can be stopped and started again; only the settings permission may switch it.
        Assert.True((await sync.StatusAsync(viewer, ct)).ScheduleEnabled);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SetScheduleAsync(viewer, new(false), ct))).Status);
        Assert.False((await sync.SetScheduleAsync(buyer, new(false), ct)).ScheduleEnabled);
        Assert.False((await sync.StatusAsync(viewer, ct)).ScheduleEnabled);
        Assert.True((await sync.SetScheduleAsync(buyer, new(true), ct)).ScheduleEnabled);
        ipms.DuringLookup = token => database.ExecuteAsync("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id
            WHERE rp.role_id=80 AND p.code='outsource:import'
            """, token);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => items.ImportAsync(buyer,
            new([new(2, "2026-11-04", "REVOKED", "鼎亚", "OEMA")]), ct))).Status);
        Assert.DoesNotContain((await items.ListAsync(viewer, Query(true), 1, 20, 0, ct)).List, x => x.WorkOrderNo == "REVOKED");

        ipms.Orders["A1"] = ipms.Orders["A1"] with { MechanicalOwner = "另一个执行人" };
        ipms.DuringLookup = token => database.ExecuteAsync("""
            DELETE rp FROM role_permissions rp JOIN permissions p ON p.id=rp.permission_id
            WHERE rp.role_id=80 AND p.code='outsource:view'
            """, token);
        Assert.True((await sync.SyncNowAsync(buyer, new([a.Id]), ct)).Running);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.DrainManualAsync(ct))).Status);
        Assert.Equal("新执行人", (await items.ListAsync(viewer, Query(true), 1, 20, 0, ct)).List.Single().MechanicalOwner);
        ipms.DuringLookup = null;
        // Without list access, a settings operator with manage can still run a full sync.
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(buyer, new([a.Id]), ct))).Status);
        Assert.Equal("MANUAL", (await sync.RunManualToCompletionAsync(buyer, new(null), ct)).LastTrigger);
    }

    [Fact(Timeout = 180_000)]
    public async Task IpmsSupervisorQueuesSentItemsOnlyWhenVendorsSeeIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("sync_supervisor", ct);
        await database.InitializeAsync(ct);
        // These scenarios predate 变更时需通知: every vendor-visible column starts a notice (the migration default marks only 状态 and 外发厂商).
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("""
            UPDATE users SET must_change_password=0 WHERE employee_no='admin';
            UPDATE outsource_fields SET vendor_visible=(field_key='supervisor')
              WHERE field_key IN ('mechanicalOwner','electricalOwner','supervisor');
            """, ct);
        var (buyer, ipms, items, sync, mails, vendor) = await SupervisorScenarioAsync(database, "主管同步测试厂", ct);
        string[] orders = ["DIFFERENT", "SAME", "CLEARED"];
        foreach (var no in orders) ipms.Orders[no] = Order(no, "甲主管");
        var imported = await items.ImportAsync(buyer, new(orders.Select((no, i) =>
            new OutsourceImportRow(i + 2, "2026-11-04", no, vendor, "OEMA")).ToArray()), ct);
        Assert.Equal(orders.Length, imported.Created);
        var before = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List;
        Assert.All(before, item => Assert.Equal("甲主管", item.Supervisor));
        var ids = before.Select(item => item.Id).ToArray();
        var preview = await mails.PreviewAsync(buyer, new(ids), ct);
        await mails.SendAsync(buyer, new(ids, preview.Fingerprint, "supervisor-first-notice", null), ct);

        // 机构课别 is IPMS's 研发-机构 任务负责人: only its own change counts, a hidden owner change does not.
        ipms.Orders["DIFFERENT"] = ipms.Orders["DIFFERENT"] with { Supervisor = "乙主管" };
        ipms.Orders["SAME"] = ipms.Orders["SAME"] with { MechanicalOwner = "机构丙" };
        ipms.Orders["CLEARED"] = ipms.Orders["CLEARED"] with { Supervisor = null };
        await sync.RunManualToCompletionAsync(buyer, new(ids), ct);
        var after = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.ToDictionary(item => item.WorkOrderNo);
        Assert.Equal(("乙主管", "PENDING_NOTICE"), (after["DIFFERENT"].Supervisor, after["DIFFERENT"].SendStatus));
        Assert.Equal(("机构丙", "甲主管", "SENT"), (after["SAME"].MechanicalOwner, after["SAME"].Supervisor, after["SAME"].SendStatus));
        Assert.Equal((null, "PENDING_NOTICE"), (after["CLEARED"].Supervisor, after["CLEARED"].SendStatus));

        // A column vendors cannot see is refreshed without a notice.
        await database.ExecuteAsync("UPDATE outsource_fields SET vendor_visible=0 WHERE field_key='supervisor'", ct);
        ipms.Orders["SAME"] = ipms.Orders["SAME"] with { Supervisor = "丙主管" };
        await sync.RunManualToCompletionAsync(buyer, new(ids), ct);
        var hidden = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single(item => item.WorkOrderNo == "SAME");
        Assert.Equal(("丙主管", "SENT"), (hidden.Supervisor, hidden.SendStatus));

        // A work order outside the MES monitoring list still takes 机构课别 and the owners from its 生产任务单 tasks; the rest stays.
        ipms.Orders.Remove("SAME");
        await database.ExecuteAsync("""
            INSERT INTO mes_production_tasks(task_id,work_order_no,process_node,charge_user,detail_person,fetched_at) VALUES
              ('71','SAME','研发-机构','丁主管','机构丁',UTC_TIMESTAMP(3)),('72','SAME','研发-电控','周银平','电控丁',UTC_TIMESTAMP(3));
            """, ct);
        await sync.RunManualToCompletionAsync(buyer, new(ids), ct);
        var taskOnly = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single(item => item.WorkOrderNo == "SAME");
        Assert.Equal(("丁主管", "机构丁", "电控丁", "ST-201L", 1), (taskOnly.Supervisor, taskOnly.MechanicalOwner, taskOnly.ElectricalOwner,
            taskOnly.MachineModel, taskOnly.Quantity));
    }

    [Fact(Timeout = 180_000)]
    public async Task SentItemsAdoptTheirFirstIpmsSupervisorWithoutANotice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("sync_legacy_section", ct);
        await database.InitializeAsync(ct);
        // These scenarios predate 变更时需通知: every vendor-visible column starts a notice (the migration default marks only 状态 and 外发厂商).
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("UPDATE users SET must_change_password=0 WHERE employee_no='admin'", ct);
        var (buyer, ipms, items, sync, mails, vendor) = await SupervisorScenarioAsync(database, "旧快照测试厂", ct);
        ipms.Orders["LEGACY"] = Order("LEGACY", "甲主管");
        await items.ImportAsync(buyer, new([new OutsourceImportRow(2, "2026-11-04", "LEGACY", vendor, "OEMA")]), ct);
        var id = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single().Id;
        var preview = await mails.PreviewAsync(buyer, new([id]), ct);
        await mails.SendAsync(buyer, new([id], preview.Fingerprint, "legacy-first-notice", null), ct);

        // What an upgraded database holds: the new column is empty and the mailed value is marked as a legacy baseline.
        await database.ExecuteAsync($"UPDATE outsource_items SET supervisor=NULL WHERE id={id}", ct);
        await database.ExecuteAsync(Yf.Api.Infrastructure.Migrations.AddOutsourceProductionTasksAndFunctionSpecs.MarkLegacySupervisorSql, ct);
        Assert.DoesNotContain("supervisor", (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single().ChangedFields ?? []);
        ipms.Orders["LEGACY"] = ipms.Orders["LEGACY"] with { Supervisor = "乙主管" };
        await sync.RunManualToCompletionAsync(buyer, new([id]), ct);
        var synced = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single();
        Assert.Equal(("乙主管", "SENT"), (synced.Supervisor, synced.SendStatus));
        Assert.DoesNotContain("supervisor", synced.ChangedFields ?? []);

        // The baseline now follows IPMS, so a later real change is still noticed.
        ipms.Orders["LEGACY"] = ipms.Orders["LEGACY"] with { Supervisor = "丙主管" };
        // A fresh hosted service consumes the durable request without the original browser or a manual drain.
        var queued = await sync.SyncNowAsync(buyer, new([id]), ct);
        using var worker = new OutsourceIpmsSyncService(EfTestSupport.DbContextFactory(database.Options), new AuditService([]),
            ipms, new AppOptions { WorkerEnabled = false }, NullLogger<OutsourceIpmsSyncService>.Instance);
        await worker.StartAsync(ct);
        try
        {
            OutsourceSyncStatusResponse status;
            do
            {
                await Task.Delay(250, ct);
                status = await sync.StatusAsync(buyer, ct);
            } while (status.Running);
            Assert.Equal(queued.RunId, status.RunId);
            Assert.Null(status.LastError);
            Assert.Equal(1, status.LastReport!.Succeeded);
        }
        finally { await worker.StopAsync(ct); }
        Assert.Equal("PENDING_NOTICE", (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single().SendStatus);
    }

    private static IpmsWorkOrder Order(string no, string? supervisor) => new(
        no, "超穎(泰國)", "ST-201L", "机构甲", "电控乙", new DateOnly(2026, 9, 30), 1, new DateOnly(2026, 12, 31), false, supervisor);

    private static async Task<(CurrentUser Buyer, StubIpms Ipms, OutsourceItemService Items, OutsourceIpmsSyncService Sync,
        OutsourceMailService Mails, string Vendor)> SupervisorScenarioAsync(SchemaShapeTests.SchemaDatabaseScope database, string vendorName,
        CancellationToken ct)
    {
        var buyer = new CurrentUser(1, "admin", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var ipms = new StubIpms();
        var settings = new OutsourceSettingsService(factory, audit);
        var vendor = await OutsourceTestVendors.CreateAsync(factory, vendorName, ct);
        await OutsourceTestVendors.AddOutsourceEmailAsync(factory, vendor.Id, "vendor@example.invalid", ct);
        var type = await settings.CreateTypeAsync(buyer, new("OEMA", "进料制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, type, ct, vendorIds: [vendor.Id]);
        return (buyer, ipms, new OutsourceItemService(factory, audit, ipms),
            new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance),
            new OutsourceMailService(factory, audit, new OutsourceMailSignal()), vendor.Name);
    }

    [Fact(Timeout = 180_000)]
    public async Task ShippedItemsCloseAtSyncAndThenStayOutOfTheListEditsAndSync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_done", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (80,'外协采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (81,'外协查看',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 80,id FROM permissions WHERE code LIKE 'outsource%';
            INSERT INTO role_permissions(role_id,permission_id) SELECT 81,id FROM permissions WHERE code IN ('outsource:view','outsource:history','outsource:sync_view');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9821,'os_done_buyer','unused','采购','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9822,'os_done_viewer','unused','主管','viewer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9821,80),(9822,81);
            """, ct);
        var buyer = new CurrentUser(9821, "os_done_buyer", "INTERNAL", null);
        var viewer = new CurrentUser(9822, "os_done_viewer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var items = new OutsourceItemService(factory, audit, ipms);
        var sync = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance);
        var vendor = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var type = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        await settings.UpdateTypeSettingsAsync(buyer, type, ct, vendorIds: [vendor.Id]);
        ipms.Add("A1"); ipms.Add("B1");
        await items.ImportAsync(buyer, new([new(2, "2026-11-04", "A1", "鼎亚", "OEMA"), new(3, "2026-11-04", "B1", "鼎亚", "OEMA")]), ct);
        await database.ExecuteAsync("UPDATE outsource_items SET send_status='SENT' WHERE work_order_no='B1'", ct);

        // The import transaction queues exactly these records. A failure leaves the work
        // pending, even when the next attempt is made by another worker instance.
        await using var queue = await factory.CreateDbContextAsync(ct);
        ipms.Unavailable = true;
        Assert.NotNull((await sync.DrainImportsAsync(queue, ct))?.Error);
        ipms.Unavailable = false;
        ipms.Orders["A1"] = ipms.Orders["A1"] with { Supervisor = "机构一课" };
        // One failed listing leaves just that work order queued. Its successfully fetched fields still apply.
        var source = new OutsourceFunctionSpecTests.FakeTasks();
        source.Tasks.Add(new("21", "B1", "研发-机构", "负责人", null, "missing", "规范书", "W2"));
        var specs = new OutsourceFunctionSpecService(factory, new Yf.Api.Modules.Oem.Storage.OemStorage(database.Options),
            source, NullLogger<OutsourceFunctionSpecService>.Instance);
        var restarted = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance, specs);
        Assert.Equal(2, (await restarted.DrainImportsAsync(queue, ct))?.Processed);
        var partial = await restarted.StatusAsync(viewer, ct);
        Assert.NotNull(partial.LastReport);
        Assert.Equal((1, 1, 1, 1), (partial.LastReport.TaskCount, partial.LastReport.Succeeded, partial.LastReport.Failed, partial.PendingImports));
        Assert.Equal("B1", Assert.Single(partial.LastReport.Issues).WorkOrderNo);
        Assert.Null(await restarted.DrainImportsAsync(queue, ct));
        source.Tasks.Clear();
        var retry = new OutsourceIpmsSyncService(factory, audit, ipms, new AppOptions(), NullLogger<OutsourceIpmsSyncService>.Instance, specs);
        Assert.Equal(1, (await retry.DrainImportsAsync(queue, ct))?.Processed);
        Assert.Equal(0, (await retry.StatusAsync(viewer, ct)).PendingImports);
        Assert.Null(await retry.DrainImportsAsync(queue, ct));
        var imported = (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Single(x => x.WorkOrderNo == "A1");
        Assert.Equal("机构一课", imported.Supervisor);
        Assert.Contains(await items.ChangesAsync(viewer, imported.Id, ct), x => x.Source == "IPMS_IMPORT" && x.Field == "supervisor");

        // IPMS reports A1 shipped: the sync closes it (hidden by default, history says so, no vendor is told).
        ipms.Orders["A1"] = ipms.Orders["A1"] with { Closed = true };
        var run = await sync.RunManualToCompletionAsync(buyer, new(null), ct);
        Assert.Equal((2, 1), (run.LastProcessed, run.LastClosed));
        Assert.Equal(["B1"], (await items.ListAsync(buyer, Query(false), 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        var closed = (await items.ListAsync(buyer, Query(true), 1, 20, 0, ct)).List.Single(x => x.WorkOrderNo == "A1");
        Assert.True(closed.Closed);
        Assert.Equal(["已完成"], (await items.ChangesAsync(viewer, closed.Id, ct)).Where(x => x.Field == "completed").Select(x => x.NewValue));

        // A closed item can no longer be edited, and the IPMS sync leaves it alone.
        var edit = await Assert.ThrowsAsync<ApiException>(() => items.UpdateAsync(buyer, closed.Id,
            new("2026-11-05", vendor.Id, null, "备注", "NORMAL", closed.UpdatedAt), ct));
        Assert.Equal((409, "已完成的记录不能修改"), (edit.Status, edit.Message));
        ipms.Orders["A1"] = ipms.Orders["A1"] with { Quantity = 9 };
        Assert.Equal(1, (await sync.RunManualToCompletionAsync(buyer, new(null), ct)).LastProcessed);

        // A buyer with every outsource permission is still not a system administrator.
        var beforeDenied = await sync.StatusAsync(buyer, ct);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => sync.SyncNowAsync(buyer, new([closed.Id]), ct))).Status);
        var afterDenied = await sync.StatusAsync(buyer, ct);
        Assert.Equal(beforeDenied.LastFinishedAt, afterDenied.LastFinishedAt);
        Assert.Null(afterDenied.LastError);
        await database.ExecuteAsync("UPDATE user_roles SET role_id=(SELECT id FROM roles WHERE is_built_in=1 AND name='系统管理员') WHERE user_id=9822", ct);
        var admin = viewer;
        ipms.Orders["A1"] = ipms.Orders["A1"] with { Closed = false, ElectricalOwner = "新电控" };
        var refreshed = await sync.RunManualToCompletionAsync(admin, new([closed.Id]), ct);
        Assert.Equal((1, 1, 0), (refreshed.LastProcessed, refreshed.LastChanged, refreshed.LastClosed));
        var final = (await items.ListAsync(buyer, Query(true), 1, 20, 0, ct)).List.Single(x => x.Id == closed.Id);
        Assert.Equal((true, "新电控", closed.SendStatus), (final.Closed, final.ElectricalOwner, final.SendStatus));
        Assert.Single((await items.ChangesAsync(viewer, closed.Id, ct)).Where(x => x.Field == "completed"));
    }

    private static OutsourceItemQuery Query(bool includeClosed) => new(null, null, null, null, null, null, null, includeClosed);
}

internal static class OutsourceManualSyncTestExtensions
{
    internal static async Task<OutsourceSyncStatusResponse> RunManualToCompletionAsync(this OutsourceIpmsSyncService service,
        CurrentUser actor, OutsourceSyncRequest request, CancellationToken ct)
    {
        var queued = await service.SyncNowAsync(actor, request, ct);
        Assert.True(queued.Running);
        Assert.False(string.IsNullOrWhiteSpace(queued.RunId));
        var outcome = await service.DrainManualAsync(ct);
        Assert.NotNull(outcome);
        Assert.Null(outcome.Error);
        var status = await service.StatusAsync(actor, ct);
        Assert.False(status.Running);
        Assert.Equal(queued.RunId, status.RunId);
        return status;
    }
}
