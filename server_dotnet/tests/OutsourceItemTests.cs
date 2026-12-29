using System.IO.Compression;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Dapper;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Outsource.Ipms;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

/// <summary>Import, list, edit, delete and export of the outsourcing list (外协清单契约 → 汇入 / 采购编辑与删除 / 页面).</summary>
public sealed class OutsourceItemTests
{
    [Fact]
    public void ListQueryAcceptsMultipleChoicesAndKeepsLegacySingleChoices()
    {
        static OutsourceItemQuery Parse(params (string Name, string Value)[] values)
        {
            var request = new DefaultHttpContext().Request;
            request.QueryString = QueryString.Create(values.Select(value => new KeyValuePair<string, string?>(value.Name, value.Value)));
            return OutsourceItemQuery.From(request);
        }

        var multi = Parse(("vendorId", "1,2,1"), ("status", "NORMAL, PAUSED"), ("sendStatus", "UNSENT,SENT"),
            ("sortField", "machineModel"), ("sortOrder", "desc"));
        Assert.Equal([1UL, 2UL], multi.VendorIds);
        Assert.Equal(["NORMAL", "PAUSED"], multi.Statuses);
        Assert.Equal(["UNSENT", "SENT"], multi.SendStatuses);
        Assert.Equal(("machineModel", true), (multi.SortField, multi.SortDescending));

        var single = Parse(("vendorId", "2"), ("status", "NORMAL"), ("sendStatus", "UNSENT"));
        Assert.Equal((2UL, "NORMAL", "UNSENT"), (single.VendorId, single.Status, single.SendStatus));
        Assert.Null(single.SortField);
        Assert.Equal(400, Assert.Throws<ApiException>(() => Parse(("status", "NORMAL,WRONG"))).Status);
    }

    private sealed class StubIpms : IIpmsClient
    {
        public Dictionary<string, IpmsWorkOrder> Orders { get; } = new(StringComparer.Ordinal);
        public bool Unavailable { get; set; }
        public Task<bool> IsConfiguredAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<IReadOnlyDictionary<string, IpmsWorkOrder>> LookupAsync(IReadOnlyCollection<string> workOrderNos, CancellationToken ct)
        {
            if (Unavailable) throw new IpmsUnavailableException("IPMS 暂时无法连接，请稍后再试");
            IReadOnlyDictionary<string, IpmsWorkOrder> found = workOrderNos.Where(Orders.ContainsKey)
                .ToDictionary(no => no, no => Orders[no], StringComparer.Ordinal);
            return Task.FromResult(found);
        }

        public void Add(string no, bool closed = false) => Orders[no] = new(
            no, "超穎(泰國)", "ST-201L", "机构甲", "电控乙", new DateOnly(2026, 9, 30),
            1, new DateOnly(2026, 12, 31), closed, Supervisor: "主管丙");
    }

    [Fact(Timeout = 180_000)]
    public async Task SyncDetailsHttpGrantsAreIndependentAndRevocable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        const string password = "Detail#2026";
        const string prefix = "/api/v1/outsource";
        var userId = await host.CreateInternalUserAsync("sync_reader", password, ["outsource:sync_view"], null, ct);
        var reader = await host.LoginInternalAsync("sync_reader", password, ct);
        await reader.GetAsync(prefix + "/sync-status", ct).Status(HttpStatusCode.OK);
        await reader.GetAsync(prefix + "/sync-control", ct).Status(HttpStatusCode.Forbidden);
        await reader.GetAsync(prefix + "/items", ct).Status(HttpStatusCode.Forbidden);
        await reader.PutAsync(prefix + "/settings/sync-schedule", new { enabled = false }, ct).Status(HttpStatusCode.Forbidden);
        await reader.PostAsync(prefix + "/items/sync", new { itemIds = new[] { 1 } }, ct).Status(HttpStatusCode.Forbidden);

        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("""
                UPDATE outsource_sync_state SET last_error='private batch error',last_processed=37 WHERE id=1;
                INSERT INTO user_permission_overrides(user_id,permission_id,effect)
                  SELECT @userId,id,'DENY' FROM permissions WHERE code='outsource:sync_view';
                """, new { userId });
        }
        await reader.GetAsync(prefix + "/sync-status", ct).Status(HttpStatusCode.Forbidden);

        foreach (var (name, permissions) in new (string, string[])[]
        {
            ("sync_operator", ["outsource:view", "outsource:sync", "outsource:sync_all"]),
            ("sync_config", ["outsource:ipms_settings"]),
        })
        {
            await host.CreateInternalUserAsync(name, password, permissions, null, ct);
            var client = await host.LoginInternalAsync(name, password, ct);
            await client.GetAsync(prefix + "/sync-status", ct).Status(HttpStatusCode.Forbidden);
            var control = await client.GetAsync(prefix + "/sync-control", ct).Ok();
            Assert.Null(control["lastError"]);
            Assert.Equal(0, control["lastProcessed"]!.GetValue<int>());
            Assert.DoesNotContain("private batch error", control.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task ItemEndpointsCheckViewAlongsideEachAction()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        const string password = "Items#2026";
        await host.CreateInternalUserAsync("oi_no_view", password,
            ["outsource", "outsource:import", "outsource:export", "outsource:delete", "outsource:file_view", "outsource:date_import"], null, ct);
        await host.CreateInternalUserAsync("oi_view_only", password, ["outsource:view"], null, ct);
        var noView = await host.LoginInternalAsync("oi_no_view", password, ct);
        var viewer = await host.LoginInternalAsync("oi_view_only", password, ct);
        const string prefix = "/api/v1/outsource";
        string[] sharedReads = ["/items", "/fields", "/settings/vendors", "/settings/types", "/settings/customers"];
        foreach (var path in sharedReads)
        {
            await noView.GetAsync(prefix + path, ct).Status(HttpStatusCode.Forbidden);
            await viewer.GetAsync(prefix + path, ct).Status(HttpStatusCode.OK);
        }
        await noView.PostAsync(prefix + "/items/query", new { keyword = "W1" }, ct).Status(HttpStatusCode.Forbidden);
        await viewer.PostAsync(prefix + "/items/query", new { keyword = "W1" }, ct).Status(HttpStatusCode.OK);
        foreach (var path in new[] { "/items/1/changes", "/items/1/files" })
            await noView.GetAsync(prefix + path, ct).Status(HttpStatusCode.Forbidden);

        var import = new OutsourceImportRequest([new(2, "2026-11-04", "W1", "鼎亚", "OEMA")]);
        var dates = new OutsourceDateImportRequest([new(2, "W1", "2026-11-20", null)]);
        var deletion = new OutsourceBatchDelete([new(1, DateTime.UtcNow)]);
        foreach (var reader in new[] { viewer, noView })
        {
            await reader.GetAsync(prefix + "/items/export", ct).Status(HttpStatusCode.Forbidden);
            await reader.PostAsync(prefix + "/items/export", new { }, ct).Status(HttpStatusCode.Forbidden);
            await reader.PostAsync(prefix + "/items/import/preview", import, ct).Status(HttpStatusCode.Forbidden);
            await reader.PostAsync(prefix + "/items/import", import, ct).Status(HttpStatusCode.Forbidden);
            await reader.PostAsync(prefix + "/items/batch-delete", deletion, ct).Status(HttpStatusCode.Forbidden);
            await reader.PostAsync(prefix + "/items/date-import/preview", dates, ct).Status(HttpStatusCode.Forbidden);
            await reader.PostAsync(prefix + "/items/date-import", dates, ct).Status(HttpStatusCode.Forbidden);
            foreach (var path in new[] { "/sync-status", "/sync-control", "/items/1/changes", "/items/1/files", "/items/1/function-spec", "/contacts/vendors", "/send-queue", "/settings/customers/missing", "/settings/default-cc", "/settings/cc-user-options" })
                await reader.GetAsync(prefix + path, ct).Status(HttpStatusCode.Forbidden);
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task ImportListEditDeleteAndExportFollowTheContract()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_items", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        // These scenarios predate 变更时需通知: every vendor-visible column starts a notice (the migration default marks only 状态 and 外发厂商).
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("""
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES
              (70,'生管',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (71,'采购',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP()),
              (72,'主管',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 70,id FROM permissions WHERE code IN ('outsource:view','outsource:import','outsource:import_update');
            INSERT INTO role_permissions(role_id,permission_id) SELECT 71,id FROM permissions WHERE code IN ('outsource:view','outsource:fill','outsource:sync','outsource:settings','outsource:field_settings','outsource:ipms_settings');
            INSERT INTO role_permissions(role_id,permission_id) SELECT 72,id FROM permissions WHERE code IN ('outsource:view','outsource:history','outsource:export');
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9711,'oi_planner','unused','生管甲','planner@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9712,'oi_buyer','unused','采购乙','buyer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)),
              (9713,'oi_viewer','unused','主管丙','viewer@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO user_roles(user_id,role_id) VALUES(9711,70),(9712,71),(9713,72);
            """, ct);
        var planner = new CurrentUser(9711, "oi_planner", "INTERNAL", null);
        var buyer = new CurrentUser(9712, "oi_buyer", "INTERNAL", null);
        var viewer = new CurrentUser(9713, "oi_viewer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var audit = new AuditService([]);
        var settings = new OutsourceSettingsService(factory, audit);
        var ipms = new StubIpms();
        var service = new OutsourceItemService(factory, audit, ipms);

        var dingya = await OutsourceTestVendors.CreateAsync(factory, "鼎亚", ct);
        var yuankong = await OutsourceTestVendors.CreateAsync(factory, "元控", ct);
        var retired = await OutsourceTestVendors.CreateAsync(factory, "停用厂", ct);
        await factory.CreateDbContext().OemCompanies.Where(x => x.Id == retired.Id).ExecuteUpdateAsync(x => x.SetProperty(c => c.Status, AccountStatuses.Disabled), ct);
        var oema = await settings.CreateTypeAsync(buyer, new("OEMA", "进料+制造", 1), ct);
        var odm = await settings.CreateTypeAsync(buyer, new("ODM-12345", "含售前售后", 2), ct);
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: [dingya.Id]);
        await settings.UpdateTypeSettingsAsync(buyer, odm, ct, vendorIds: [yuankong.Id]);

        ipms.Add("21089901");
        ipms.Add("21089961");
        ipms.Add("21090001");
        ipms.Add("21090101");
        ipms.Add("21090201", closed: true);
        ipms.Add("21090301");
        ipms.Add("21089902");
        OutsourceImportRequest Request(params (string Date, string No, string Vendor, string Type)[] rows) =>
            new(rows.Select((row, index) => new OutsourceImportRow(index + 2, row.Date, row.No, row.Vendor, row.Type)).ToArray());
        var request = Request(
            ("2026-11-04", "21089901", "鼎亚", "OEMA【进料+制造】"), ("2026-11-04", "21089961", "元控", "OEMA"), ("2026-11-04", "99999999", "鼎亚", "OEMA"),
            ("2026-11-04", "21090001", "鼎亚", "OEMA"), ("2026-11-05", "21090001", "鼎亚", "OEMA"), ("11/04/2026", "21090401", "鼎亚", "OEMA"),
            ("2026-11-04", "21090501", "不存在", "OEMA"), ("2026-11-04", "21090101", "鼎亚", "XYZ"), ("2026-11-04", "21090201", "鼎亚", "OEMA"),
            ("2026-11-04", "21090301", "停用厂", "OEMA"));

        var preview = await service.PreviewImportAsync(planner, request, ct);
        Assert.Equal((2, 2, 6), (preview.Ready, preview.Skipped, preview.Invalid));
        var messages = preview.Rows.ToDictionary(x => x.RowNumber, x => (x.Status, x.Message));
        Assert.Equal(("READY", null), messages[2]);
        Assert.Equal(("INVALID", "OEMA【进料+制造】 不可配元控"), messages[3]);
        Assert.Equal(("READY", "IPMS 暂无资料，可先导入，后续同步补齐"), messages[4]);
        var pending = preview.Rows.Single(x => x.RowNumber == 4);
        Assert.Equal(("鼎亚", "2026-11-04", "OEMA【进料+制造】"), (pending.VendorName, pending.OutsourceDate, pending.TypeLabel));
        Assert.Null(pending.Customer);
        Assert.Null(pending.MachineModel);
        Assert.Null(pending.Quantity);
        Assert.Null(pending.LatestDueDate);
        Assert.Empty((await service.ListAsync(viewer, Query(), 1, 20, 0, ct)).List);
        Assert.Equal("SKIPPED", messages[5].Status);
        Assert.Equal("SKIPPED", messages[6].Status);
        Assert.Equal(("INVALID", "外发日期格式不正确"), messages[7]);
        Assert.Equal(("INVALID", "外发厂商不在外协厂商目录中"), messages[8]);
        Assert.Equal(("INVALID", "外发类型「XYZ」不在字典中"), messages[9]);
        Assert.Equal(("INVALID", "IPMS 显示该工令已结案"), messages[10]);
        Assert.Equal(("INVALID", "外发厂商已停用"), messages[11]);
        var ready = preview.Rows.Single(x => x.RowNumber == 2);
        Assert.Equal(("超穎(泰國)", "OEMA【进料+制造】", new DateOnly(2026, 12, 31)), (ready.Customer, ready.TypeLabel, ready.LatestDueDate));

        // Only planners import; the confirmed import re-checks and stores only READY rows.
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => service.PreviewImportAsync(viewer, request, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => service.ImportAsync(buyer, request, ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => service.ExportAsync(planner, Query(), ct))).Status);
        // This missing order arrives in IPMS already closed between preview and confirmation.
        ipms.Add("99999999", closed: true);
        var imported = await service.ImportAsync(planner, request, ct);
        Assert.Equal((1, 2, 7), (imported.Created, imported.Skipped, imported.Failed));
        Assert.Equal("IPMS 显示该工令已结案", imported.Rows.Single(x => x.Key == "99999999").Message);
        var again = await service.ImportAsync(planner, Request(("2026-11-04", "21089901", "鼎亚", "OEMA"), ("2026-11-06", "21089902", "元控", "odm-12345")), ct);
        Assert.Equal((1, 1, 0), (again.Created, again.Skipped, again.Failed));
        Assert.Equal("SKIPPED", again.Rows.Single(x => x.Key == "21089901").Status);

        // An IPMS outage rejects the whole batch; nothing half-imported.
        ipms.Unavailable = true;
        var outage = await Assert.ThrowsAsync<ApiException>(() => service.PreviewImportAsync(planner, Request(("2026-11-04", "21090001", "鼎亚", "OEMA")), ct));
        Assert.Equal((503, "IPMS 暂时无法连接，请稍后再试"), (outage.Status, outage.Message));
        var commitOutage = await Assert.ThrowsAsync<ApiException>(() => service.ImportAsync(planner,
            Request(("2026-11-04", "21090001", "鼎亚", "OEMA"), ("2026-11-04", "new-absent", "鼎亚", "OEMA")), ct));
        Assert.Equal(503, commitOutage.Status);
        ipms.Unavailable = false;

        // 机构课别 is stored from IPMS (研发-机构 任务负责人) like the other IPMS columns.
        await database.ExecuteAsync(
            "UPDATE outsource_items SET supervisor=NULL,mechanical_owner=NULL,electrical_owner='机构甲' WHERE work_order_no='21089902'", ct);
        // List, filters and tab counts.
        var all = await service.ListAsync(viewer, Query(), 1, 20, 0, ct);
        Assert.Equal(2UL, all.Total);
        Assert.Equal("主管丙", all.List.Single(x => x.WorkOrderNo == "21089901").Supervisor);
        Assert.Null(all.List.Single(x => x.WorkOrderNo == "21089902").Supervisor);
        Assert.Equal(["21089902", "21089901"], all.List.Select(x => x.WorkOrderNo));
        Assert.All(all.List, item =>
        {
            Assert.False(item.ElectricalHandoff);
            Assert.Null(item.ElectricalHandoffAt);
            Assert.Null(item.ElectricalHandoffSigner);
        });
        var first = all.List.Single(x => x.WorkOrderNo == "21089901");
        Assert.Equal((OutsourceMatchStates.Ok, "鼎亚", new DateOnly(2026, 12, 31), "UNSENT", "NORMAL"),
            (first.MatchState, first.VendorName, first.OriginalDueDate, first.SendStatus, first.Status));
        Assert.Equal(oema.Id, first.TypeId);
        Assert.Equal(["21089902"], (await service.ListAsync(viewer, Query(vendorId: yuankong.Id), 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        Assert.Equal(["21089901"], (await service.ListAsync(viewer, Query(typeId: oema.Id), 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        Assert.Equal(["21089902"], (await service.ListAsync(viewer, Query(keyword: "089902"), 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        // Several types at once, and a column sort (empty cells last, either way).
        static OutsourceItemQuery Parsed(string name, string value)
        {
            var request = new DefaultHttpContext().Request;
            request.QueryString = QueryString.Create(name, value);
            return OutsourceItemQuery.From(request);
        }
        var bothTypes = OutsourceItemQuery.From(new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            { ["typeId"] = $"{oema.Id},{odm.Id}", ["sortField"] = "workOrderNo", ["sortOrder"] = "asc" }));
        Assert.Equal(["21089901", "21089902"], (await service.ListAsync(viewer, bothTypes, 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        Assert.Equal(["21089902", "21089901"], (await service.ListAsync(viewer, bothTypes with { SortDescending = true }, 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        Assert.Equal(["21089901"], (await service.ListAsync(viewer, Parsed("typeId", $"{oema.Id},999999"), 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo));
        var severalChoices = OutsourceItemQuery.From(new QueryCollection(new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["vendorId"] = $"{dingya.Id},{yuankong.Id}", ["status"] = "NORMAL,PAUSED", ["sendStatus"] = "UNSENT,SENT",
            ["sortField"] = "vendor", ["sortOrder"] = "desc",
        }));
        var severalPage = await service.ListAsync(viewer, severalChoices, 1, 1, 0, ct);
        Assert.Equal(2UL, severalPage.Total);
        Assert.Equal("21089901", Assert.Single(severalPage.List).WorkOrderNo);
        Assert.Equal("21089902", Assert.Single((await service.ListAsync(viewer, severalChoices, 2, 1, 1, ct)).List).WorkOrderNo);
        Assert.Empty((await service.ListAsync(viewer, severalChoices with { Statuses = ["PAUSED", "CANCELLED"] }, 1, 20, 0, ct)).List);
        Assert.Equal(400, Assert.Throws<ApiException>(() => Parsed("sortField", "remark")).Status);
        Assert.Equal(400, Assert.Throws<ApiException>(() => Parsed("typeId", "1,x")).Status);

        // Purchasing edits: version check, type/vendor guard, and a sent row becomes "pending notice". Someone with no
        // column of theirs (no manage permission, not named on any column) cannot edit.
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() =>
            service.UpdateAsync(viewer, first.Id, new("2026-11-04", dingya.Id, null, null, "PAUSED", first.UpdatedAt), ct))).Status);
        var stale = await Assert.ThrowsAsync<ApiException>(() =>
            service.UpdateAsync(buyer, first.Id, new("2026-11-04", dingya.Id, null, null, "PAUSED", first.UpdatedAt.AddSeconds(-1)), ct));
        Assert.Equal(40903, stale.Code);
        var mismatch = await Assert.ThrowsAsync<ApiException>(() =>
            service.UpdateAsync(buyer, first.Id, new("2026-11-04", yuankong.Id, null, null, "NORMAL", first.UpdatedAt), ct));
        Assert.Equal("工令 21089901：OEMA【进料+制造】 不可配元控", mismatch.Message);
        var paused = await service.UpdateAsync(buyer, first.Id, new("2026-11-08", dingya.Id, null, " 加急 ", "PAUSED", first.UpdatedAt), ct);
        Assert.Equal((new DateOnly(2026, 11, 8), "加急", "PAUSED", "UNSENT"), (paused.OutsourceDate, paused.Remark, paused.Status, paused.SendStatus));
        var edits = (await service.ChangesAsync(viewer, first.Id, ct)).Where(x => x.Source != "IMPORT");
        Assert.Equal(["outsourceDate", "remark", "status"], edits.Select(x => x.Field).Order(StringComparer.Ordinal));
        Assert.All(edits, x => Assert.Equal(("EDIT", "采购乙"), (x.Source, x.ActorName)));
        Assert.Equal(("正常", "暂停"), edits.Where(x => x.Field == "status").Select(x => (x.OldValue, x.NewValue)).Single());
        Assert.Equal(("外发日期", "2026-11-04", "2026-11-08"),
            edits.Where(x => x.Field == "outsourceDate").Select(x => (x.Label, x.OldValue, x.NewValue)).Single());
        await database.ExecuteAsync($"UPDATE outsource_items SET send_status='SENT' WHERE id={first.Id}", ct);
        var sent = (await service.ListAsync(buyer, Query(vendorId: dingya.Id), 1, 20, 0, ct)).List.Single();
        var noticed = await service.UpdateAsync(buyer, sent.Id, new("2026-11-08", dingya.Id, null, "", "PAUSED", sent.UpdatedAt), ct);
        Assert.Equal(("PENDING_NOTICE", (string?)null), (noticed.SendStatus, noticed.Remark));

        // Batch edits only change the given fields.
        var current = (await service.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        var batch = await service.BatchUpdateAsync(buyer, new(current.Select(x => new OutsourceItemVersion(x.Id, x.UpdatedAt)).ToArray(),
            null, null, null, null, "CANCELLED"), ct);
        Assert.All(batch.Items, x => Assert.Equal("CANCELLED", x.Status));
        Assert.Equal(new DateOnly(2026, 11, 8), batch.Items.Single(x => x.WorkOrderNo == "21089901").OutsourceDate);
        // A batch may change the date alone; every row keeps its own history entry (old and new date, who) and audit record.
        var dated = await service.BatchUpdateAsync(buyer, new(batch.Items.Select(x => new OutsourceItemVersion(x.Id, x.UpdatedAt)).ToArray(),
            "2026-11-20", null, null, null, null), ct);
        Assert.All(dated.Items, x => Assert.Equal((new DateOnly(2026, 11, 20), "CANCELLED"), (x.OutsourceDate, x.Status)));
        foreach (var before in batch.Items)
        {
            var change = (await service.ChangesAsync(viewer, before.Id, ct)).Single(x => x.Field == "outsourceDate" && x.NewValue == "2026-11-20");
            Assert.Equal(("EDIT", "采购乙", before.OutsourceDate.ToString("yyyy-MM-dd")), (change.Source, change.ActorName, change.OldValue));
        }
        Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() =>
            service.BatchUpdateAsync(buyer, new([new(first.Id, DateTime.UtcNow)], null, null, null, null, null), ct))).Status);

        // The mapping is resolved on read: removing it flags the item instead of changing its vendor.
        await settings.UpdateTypeSettingsAsync(buyer, oema, ct, vendorIds: []);
        Assert.Equal(OutsourceMatchStates.VendorMismatch,
            (await service.ListAsync(buyer, Query(vendorId: dingya.Id), 1, 20, 0, ct)).List.Single().MatchState);

        // Export: all columns, cancelled rows pale yellow.
        var export = await service.ExportAsync(viewer, Query(), ct);
        Assert.StartsWith("外协清单_", export.FileName, StringComparison.Ordinal);
        using (var zip = new ZipArchive(new MemoryStream(export.Content)))
        {
            using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            var sheet = await reader.ReadToEndAsync(ct);
            Assert.Contains("21089901", sheet, StringComparison.Ordinal);
            Assert.Contains("机构课别", sheet, StringComparison.Ordinal);
            Assert.Contains("主管丙", sheet, StringComparison.Ordinal);
            Assert.DoesNotContain("历史机构测试课", sheet, StringComparison.Ordinal);
            Assert.Contains("超穎(泰國)", sheet, StringComparison.Ordinal);
            Assert.Contains("<c r=\"A2\" s=\"7\"", sheet, StringComparison.Ordinal);
            Assert.Contains("<autoFilter ref=\"A1:", sheet, StringComparison.Ordinal);
            Assert.Contains("<row r=\"1\" ht=\"32\" customHeight=\"1\">", sheet, StringComparison.Ordinal);
            using var styleReader = new StreamReader(zip.GetEntry("xl/styles.xml")!.Open());
            var styles = await styleReader.ReadToEndAsync(ct);
            Assert.Equal(8, System.Text.RegularExpressions.Regex.Matches(styles, "borderId=\"1\"").Count);
            Assert.Contains("<cellXfs count=\"9\"><xf fillId=\"0\"/>", styles, StringComparison.Ordinal);
        }

        // Managing or importing does not grant deletion.
        var latest = (await service.ListAsync(buyer, Query(), 1, 20, 0, ct)).List;
        var sentRow = latest.Single(x => x.WorkOrderNo == "21089901");
        var unsentRow = latest.Single(x => x.WorkOrderNo == "21089902");
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() =>
            service.BatchDeleteAsync(planner, new([new(unsentRow.Id, unsentRow.UpdatedAt)]), ct))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() =>
            service.BatchDeleteAsync(buyer, new([new(unsentRow.Id, unsentRow.UpdatedAt)]), ct))).Status);
        await database.ExecuteAsync("INSERT INTO role_permissions(role_id,permission_id) SELECT 72,id FROM permissions WHERE code='outsource:delete'", ct);
        await service.BatchDeleteAsync(viewer, new([new(unsentRow.Id, unsentRow.UpdatedAt)]), ct);
        Assert.Equal(1UL, (await service.ListAsync(buyer, Query(), 1, 20, 0, ct)).Total);

        // Closed rows are hidden unless asked for and cannot be edited.
        await database.ExecuteAsync($"UPDATE outsource_items SET closed_at=UTC_TIMESTAMP(3) WHERE id={sentRow.Id}", ct);
        Assert.Equal(0UL, (await service.ListAsync(buyer, Query(), 1, 20, 0, ct)).Total);
        var closed = (await service.ListAsync(buyer, Query(includeClosed: true), 1, 20, 0, ct)).List.Single();
        Assert.True(closed.Closed);
        Assert.Equal("主管丙", closed.Supervisor);
        Assert.Equal("已完成的记录不能修改", (await Assert.ThrowsAsync<ApiException>(() =>
            service.UpdateAsync(buyer, closed.Id, new("2026-11-08", dingya.Id, null, null, "NORMAL", closed.UpdatedAt), ct))).Message);

        await using var connection = await database.Database.OpenAsync(ct);
        var actions = (await connection.QueryAsync<string>(
            "SELECT action FROM audit_logs WHERE action LIKE 'OUTSOURCE_ITEM_%' ORDER BY id")).ToArray();
        Assert.Equal(2, actions.Count(x => x == "OUTSOURCE_ITEM_IMPORT"));
        Assert.Equal(1, actions.Count(x => x == "OUTSOURCE_ITEM_DELETE"));
        Assert.Equal(6, actions.Count(x => x == "OUTSOURCE_ITEM_UPDATE"));
        // The batch date change is audited once per row, with the date as its only change.
        Assert.Equal(["2026-11-20", "2026-11-20"], await connection.QueryAsync<string>("""
            SELECT JSON_UNQUOTE(JSON_EXTRACT(detail,'$.changes[0].after')) FROM audit_logs
            WHERE action='OUTSOURCE_ITEM_UPDATE' AND JSON_LENGTH(detail,'$.changes')=1
              AND JSON_UNQUOTE(JSON_EXTRACT(detail,'$.changes[0].field'))='outsourceDate'
            """));
    }

    [Fact(Timeout = 180_000)]
    public async Task ListSortsByVendorThenNewestDateThenWorkOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_order", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        // These scenarios predate 变更时需通知: every vendor-visible column starts a notice (the migration default marks only 状态 and 外发厂商).
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("""
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9721,'oo_viewer','unused','查看甲','oo@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES(70,'查看清单',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 70,id FROM permissions WHERE code='outsource:view';
            INSERT INTO user_roles(user_id,role_id) VALUES(9721,70);
            """, ct);
        var viewer = new CurrentUser(9721, "oo_viewer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var service = new OutsourceItemService(factory, new AuditService([]), new StubIpms());
        var beta = await OutsourceTestVendors.CreateAsync(factory, "Beta", ct);
        var alpha = await OutsourceTestVendors.CreateAsync(factory, "Alpha", ct);
        await using (var context = factory.CreateDbContext())
        {
            uint serial = 0;
            void Add(string no, ulong vendorId, int day) => context.OutsourceItems.Add(new()
            {
                WorkOrderNo = no, SerialNo = ++serial, OutsourceDate = new DateOnly(2026, 11, day), VendorId = vendorId,
                Status = "NORMAL", SendStatus = "UNSENT", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            Add("B200", beta.Id, 20); Add("A300", alpha.Id, 10); Add("A102", alpha.Id, 12); Add("A101", alpha.Id, 12); Add("B100", beta.Id, 21);
            await context.SaveChangesAsync(ct);
        }

        var list = await service.ListAsync(viewer, Query(), 1, 20, 0, ct);
        Assert.Equal(["A101", "A102", "A300", "B100", "B200"], list.List.Select(x => x.WorkOrderNo));
        Assert.Equal(["A300", "B100"], (await service.ListAsync(viewer, Query(), 2, 2, 2, ct)).List.Select(x => x.WorkOrderNo));
    }

    [Fact(Timeout = 180_000)]
    public async Task WorkOrderTermsFilterThePagedListAndWorkbook()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("outsource_work_orders", ct);
        await database.InitializeBusinessFixtureAsync(ct);
        // These scenarios predate 变更时需通知: every vendor-visible column starts a notice (the migration default marks only 状态 and 外发厂商).
        await database.ExecuteAsync("UPDATE outsource_fields SET notify_on_change=1", ct);
        await database.ExecuteAsync("""
            INSERT INTO users(id,employee_no,password_hash,real_name,email,user_type,supplier_id,status,must_change_password,failed_login_attempts,created_at,updated_at) VALUES
              (9722,'wo_viewer','unused','查看甲','wo@example.invalid','INTERNAL',NULL,'ACTIVE',0,0,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
            INSERT INTO roles(id,name,is_built_in,status,created_at,updated_at) VALUES(70,'查看导出',0,'ACTIVE',UTC_TIMESTAMP(),UTC_TIMESTAMP());
            INSERT INTO role_permissions(role_id,permission_id) SELECT 70,id FROM permissions WHERE code IN ('outsource:view','outsource:export');
            INSERT INTO user_roles(user_id,role_id) VALUES(9722,70);
            """, ct);
        var viewer = new CurrentUser(9722, "wo_viewer", "INTERNAL", null);
        var factory = EfTestSupport.DbContextFactory(database.Options);
        var service = new OutsourceItemService(factory, new AuditService([]), new StubIpms());
        var alpha = await OutsourceTestVendors.CreateAsync(factory, "Alpha", ct);
        var beta = await OutsourceTestVendors.CreateAsync(factory, "Beta", ct);
        await using (var context = factory.CreateDbContext())
        {
            uint serial = 0;
            void Add(string no, string customer, ulong vendorId) => context.OutsourceItems.Add(new()
            {
                WorkOrderNo = no, SerialNo = ++serial, Customer = customer, VendorId = vendorId,
                OutsourceDate = new DateOnly(2026, 11, 20), Status = "NORMAL", SendStatus = "UNSENT",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            Add("WO-ALPHA-01", "Target", alpha.Id);
            Add("WO-BETA-02", "Target", beta.Id);
            Add("WO-BETA-03", "Other", alpha.Id);
            Add("WO-GAMMA-04", "Target", alpha.Id);
            Add("WO-WITH SPACE,COMMA-05", "Other", alpha.Id);
            Add("WO-LITERAL%06", "Other", alpha.Id);
            Add("WO-LITERAL_07", "Other", alpha.Id);
            Add("WO-LITERALX06", "Other", alpha.Id);
            Add("WO-LITERALX07", "Other", alpha.Id);
            await context.SaveChangesAsync(ct);
        }

        static OutsourceItemQuery Parse(string workOrders, string? keyword = null, ulong? vendorId = null)
        {
            var request = new DefaultHttpContext().Request;
            request.QueryString = QueryString.Create("workOrders", workOrders);
            if (keyword is not null) request.QueryString += QueryString.Create("keyword", keyword);
            if (vendorId is { } id) request.QueryString += QueryString.Create("vendorId", id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return OutsourceItemQuery.From(request);
        }

        var multiple = Parse("ALPHA, BETA GAMMA-MISSING");
        var firstPage = await service.ListAsync(viewer, multiple, 1, 2, 0, ct);
        Assert.Equal(3UL, firstPage.Total);
        Assert.Equal(["WO-ALPHA-01", "WO-BETA-03"], firstPage.List.Select(x => x.WorkOrderNo));
        var secondPage = await service.ListAsync(viewer, multiple, 2, 2, 2, ct);
        Assert.Equal("WO-BETA-02", Assert.Single(secondPage.List).WorkOrderNo);

        async Task<string[]> Orders(OutsourceItemQuery query) =>
            (await service.ListAsync(viewer, query, 1, 20, 0, ct)).List.Select(x => x.WorkOrderNo).ToArray();
        var combined = Parse("ALPHA, BETA", keyword: "Target", vendorId: alpha.Id);
        Assert.Equal(["WO-ALPHA-01"], await Orders(combined));
        Assert.Equal(["WO-GAMMA-04", "WO-WITH SPACE,COMMA-05"], await Orders(Parse(" WITH SPACE,COMMA \r\n\r\n GAMMA ")));
        // Wildcards match literally; the list order follows the database collation, so compare ordinally.
        Assert.Equal(["WO-LITERAL%06", "WO-LITERAL_07"], (await Orders(Parse("% _"))).OrderBy(x => x, StringComparer.Ordinal));

        var export = await service.ExportAsync(viewer, multiple, ct);
        using var zip = new ZipArchive(new MemoryStream(export.Content));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var sheet = await reader.ReadToEndAsync(ct);
        Assert.Contains("WO-ALPHA-01", sheet, StringComparison.Ordinal);
        Assert.Contains("WO-BETA-02", sheet, StringComparison.Ordinal);
        Assert.Contains("WO-BETA-03", sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("WO-GAMMA-04", sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("WO-LITERAL", sheet, StringComparison.Ordinal);

        // An explicit selection limits both totals and Excel, even when a filter names a different company.
        await database.ExecuteAsync($"INSERT INTO outsource_vendor_scopes(user_id,vendor_ids,version) VALUES(9722,'[{beta.Id}]',1)", ct);
        var limited = await service.ListAsync(viewer, multiple, 1, 20, 0, ct);
        Assert.Equal(1UL, limited.Total);
        Assert.Equal("WO-BETA-02", Assert.Single(limited.List).WorkOrderNo);
        Assert.Empty(await Orders(combined));
        using var scopedZip = new ZipArchive(new MemoryStream((await service.ExportAsync(viewer, multiple, ct)).Content));
        using var scopedReader = new StreamReader(scopedZip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var scopedSheet = await scopedReader.ReadToEndAsync(ct);
        Assert.Contains("WO-BETA-02", scopedSheet, StringComparison.Ordinal);
        Assert.DoesNotContain("WO-BETA-03", scopedSheet, StringComparison.Ordinal);
        await database.ExecuteAsync("UPDATE outsource_vendor_scopes SET vendor_ids='[]' WHERE user_id=9722", ct);
        Assert.Empty(await Orders(multiple));
    }

    private static OutsourceItemQuery Query(ulong? vendorId = null, ulong? typeId = null, string? keyword = null, bool includeClosed = false) =>
        new(vendorId, typeId is { } id ? [id] : null, null, null, null, null, keyword, includeClosed);
}
