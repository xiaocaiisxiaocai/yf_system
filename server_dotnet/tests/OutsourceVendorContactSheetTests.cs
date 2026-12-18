using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Yf.Api.Modules.Outsource;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

/// <summary>Per-vendor contact sheets: permissions, free rows, free-text people cells, 串接工作 copy, portal isolation.</summary>
public sealed class OutsourceVendorContactSheetTests
{
    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string Json(JsonNode node) => node.ToJsonString(Unescaped);
    private const string Base = "/api/v1/outsource/contacts";

    /// <summary>The organisation department (kind DEPARTMENT) with this name; created under a test division when it does not exist yet.</summary>
    internal static async Task<ulong> OrgDepartmentAsync(OemTestHost host, string name, CancellationToken ct)
    {
        await using var conn = await host.OpenAsync(ct);
        var existing = await conn.ExecuteScalarAsync<ulong?>("SELECT id FROM departments WHERE kind = 'DEPARTMENT' AND name = @name", new { name });
        if (existing is ulong id) return id;
        var division = await conn.ExecuteScalarAsync<ulong?>("SELECT id FROM departments WHERE kind = 'DIVISION' ORDER BY id LIMIT 1")
            ?? await conn.ExecuteScalarAsync<ulong>(
                "INSERT INTO departments(name,parent_id,kind,sort_no,status) VALUES('联络测试事业部',NULL,'DIVISION',0,'ACTIVE'); SELECT LAST_INSERT_ID();");
        return await conn.ExecuteScalarAsync<ulong>(
            "INSERT INTO departments(name,parent_id,kind,sort_no,status) VALUES(@name,@division,'DEPARTMENT',0,'ACTIVE'); SELECT LAST_INSERT_ID();",
            new { name, division });
    }

    /// <summary>Adds the organisation department to the vendor's sheet (when it is not there yet) and returns the sheet.</summary>
    internal static async Task<JsonNode> EnsureDepartmentAsync(OemTestHost host, ApiClient client, ulong company, string name, CancellationToken ct)
    {
        var sheet = await client.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        if (sheet["departments"]!.AsArray().Any(d => d!["name"]!.GetValue<string>() == name)) return sheet;
        var orgId = await OrgDepartmentAsync(host, name, ct);
        return await client.PostAsync($"{Base}/vendors/{company}/departments",
            new { orgId, expectedSheetVersion = sheet["version"]!.GetValue<uint>() }, ct).Ok();
    }

    [Fact(Timeout = 240_000)]
    public async Task SheetsAreIsolatedPerVendorAndEnforcePermissionRules()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendorA = await host.CreateVendorAsync(admin, "联络厂商A", "vs_va", ct);
        var vendorB = await host.CreateVendorAsync(admin, "联络厂商B", "vs_vb", ct);
        var companyA = await host.CompanyIdOfAsync("vs_va", ct);
        var companyB = await host.CompanyIdOfAsync("vs_vb", ct);

        await host.CreateInternalUserAsync("vs_reader", "Reader#2026", ["outsource:contact_view"], null, ct);
        await host.CreateInternalUserAsync("vs_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var reader = await host.LoginInternalAsync("vs_reader", "Reader#2026", ct);
        var manager = admin;

        // Without the outsourcing list or sheet maintenance nothing of a sheet can be read.
        await host.CreateInternalUserAsync("vs_outsider", "Outsider#2026", ["dashboard"], null, ct);
        var outsider = await host.LoginInternalAsync("vs_outsider", "Outsider#2026", ct);
        foreach (var path in new[] { $"{Base}/vendors/{companyA}/sheet", $"{Base}/vendors/{companyA}/export", $"{Base}/vendors", $"{Base}/org-departments" })
            await outsider.GetAsync(path, ct).Status(HttpStatusCode.Forbidden);

        // Fresh vendors start with an empty sheet; a missing vendor is 404.
        var empty = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Empty(empty["rows"]!.AsArray());
        Assert.False(empty["canManage"]!.GetValue<bool>());
        await reader.GetAsync($"{Base}/vendors/999999/sheet", ct).Status(HttpStatusCode.NotFound);

        // Readers cannot write.
        await reader.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "X" }, ct).Status(HttpStatusCode.Forbidden);
        await reader.PutAsync($"{Base}/vendors/{companyA}/header-note", new { headerNote = "x" }, ct).Status(HttpStatusCode.Forbidden);

        // Create rows; the people cells are plain text.
        var row = await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new
        {
            project = "电控项目", groupChat = "A群", remark = "备注", internalNote = "内部", handoff = "1.先对图\n2.再试做",
            internalWindow = "窗口甲\n电话：13800000001", internalManager = "电控课", vendorWindow = "厂商A窗口\n电话：13900000001",
        }, ct).Ok();
        await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "" }, ct).Status(HttpStatusCode.BadRequest);
        await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "太长", internalWindow = new string('x', 2001) }, ct).Status(HttpStatusCode.BadRequest);

        // Edit with optimistic version; stale version conflicts.
        var version = row["version"]!.GetValue<uint>();
        var edited = await manager.PutAsync($"{Base}/vendors/{companyA}/rows/{row.Id()}", new
        {
            project = "电控项目2", groupChat = "A群", remark = "备注", internalNote = "内部",
            internalWindow = "窗口甲\n电话：13800000001", internalManager = "电控课", vendorWindow = "厂商A窗口\n电话：13900000001", expectedVersion = version,
        }, ct).Ok();
        Assert.Equal("电控项目2", edited["project"]!.GetValue<string>());
        await manager.PutAsync($"{Base}/vendors/{companyA}/rows/{row.Id()}", new { project = "旧", expectedVersion = version }, ct).Status(HttpStatusCode.Conflict);
        // A row of another vendor is not reachable through this vendor's route.
        await manager.PutAsync($"{Base}/vendors/{companyB}/rows/{row.Id()}", new { project = "越权", expectedVersion = edited["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.NotFound);

        var sheet = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Equal("窗口甲\n电话：13800000001", sheet["rows"]![0]!["internalWindow"]!.GetValue<string>());

        // 串接工作 is each row's own text; copying another vendor's sheet carries it along with the internal side of the rows.
        Assert.Equal("1.先对图\n2.再试做", sheet["rows"]![0]!["handoff"]!.GetValue<string>());
        await manager.PostAsync($"{Base}/vendors/{companyA}/copy", new { sourceVendorId = companyA }, ct).Status(HttpStatusCode.BadRequest);
        var copied = await manager.PostAsync($"{Base}/vendors/{companyB}/copy", new { sourceVendorId = companyA }, ct).Ok();
        var copiedRow = Assert.Single(copied["rows"]!.AsArray())!;
        Assert.Equal("1.先对图\n2.再试做", copiedRow["handoff"]!.GetValue<string>());
        Assert.Equal("电控项目2", copiedRow["project"]!.GetValue<string>());
        Assert.Equal("窗口甲\n电话：13800000001", copiedRow["internalWindow"]!.GetValue<string>());
        Assert.Equal("电控课", copiedRow["internalManager"]!.GetValue<string>());
        Assert.Equal("", copiedRow["vendorWindow"]!.GetValue<string>());
        Assert.Equal("", copiedRow["remark"]!.GetValue<string>());
        // Editing B's copy leaves A untouched.
        await manager.PostAsync($"{Base}/vendors/{companyB}/cells",
            new { edits = new[] { new { rowId = copiedRow.Id(), expectedVersion = copiedRow["version"]!.GetValue<uint>(), field = "handoff", text = "B 专用" } } }, ct).Ok();
        var sheetA = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Equal("1.先对图\n2.再试做", sheetA["rows"]![0]!["handoff"]!.GetValue<string>());

        // Duplicate / reorder / delete.
        var dup = await manager.PostAsync($"{Base}/vendors/{companyA}/rows/{row.Id()}/duplicate", new { }, ct).Ok();
        var ids = new[] { dup.Id(), row.Id() };
        await manager.PutAsync($"{Base}/vendors/{companyA}/rows/order", new { rowIds = ids }, ct).Ok();
        await manager.PutAsync($"{Base}/vendors/{companyA}/rows/order", new { rowIds = new[] { row.Id() } }, ct).Status(HttpStatusCode.Conflict);
        var ordered = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Equal(dup.Id(), ordered["rows"]![0]!.Id());
        await manager.DeleteAsync($"{Base}/vendors/{companyA}/rows/{dup.Id()}?expectedVersion={dup["version"]!.GetValue<uint>() + 5}", ct).Status(HttpStatusCode.Conflict);
        await manager.DeleteAsync($"{Base}/vendors/{companyA}/rows/{dup.Id()}?expectedVersion={dup["version"]!.GetValue<uint>()}", ct).Ok();

        // A contact reader cannot export and a work order reader cannot even list contacts.
        await reader.GetAsync($"{Base}/vendors/{companyA}/export", ct).Status(HttpStatusCode.Forbidden);
        await host.CreateInternalUserAsync("vs_items", "Reader#2026", ["outsource:view"], null, ct);
        var itemsOnly = await host.LoginInternalAsync("vs_items", "Reader#2026", ct);
        foreach (var path in new[] { $"{Base}/vendors/{companyA}/sheet", $"{Base}/vendors/{companyA}/export", $"{Base}/vendors", $"{Base}/org-departments" })
            await itemsOnly.GetAsync(path, ct).Status(HttpStatusCode.Forbidden);
        await host.CreateInternalUserAsync("vs_exporter", "Reader#2026", ["outsource:contact_view", "outsource:contact_export"], null, ct);
        var exporter = await host.LoginInternalAsync("vs_exporter", "Reader#2026", ct);
        using var export = await exporter.Http.GetAsync($"{Base}/vendors/{companyA}/export", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);

        // Vendor portal: own sheet only, no internal ids/notes.
        var portalA = await vendorA.GetAsync("/api/v1/oem/contacts", ct).Ok();
        var portalJson = Json(portalA);
        Assert.Equal("1.先对图\n2.再试做", portalA["rows"]![0]!["handoff"]!.GetValue<string>());
        Assert.Single(portalA["rows"]!.AsArray());
        Assert.DoesNotContain("内部", portalJson, StringComparison.Ordinal);        // internal note never exposed
        Assert.DoesNotContain("employeeNo", portalJson, StringComparison.Ordinal);
        Assert.DoesNotContain("B 专用", portalJson, StringComparison.Ordinal);
        var portalB = await vendorB.GetAsync("/api/v1/oem/contacts", ct).Ok();
        Assert.Equal("B 专用", portalB["rows"]![0]!["handoff"]!.GetValue<string>());
        Assert.DoesNotContain("厂商A窗口", Json(portalB), StringComparison.Ordinal);
        await admin.GetAsync("/api/v1/oem/contacts", ct).Status(HttpStatusCode.Forbidden);
        using var vendorExport = await vendorA.Http.GetAsync("/api/v1/oem/contacts/export", ct);
        Assert.Equal(HttpStatusCode.OK, vendorExport.StatusCode);
    }

    [Fact(Timeout = 240_000)]
    public async Task ExcelImportPlansRowsAndIsPermissionChecked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "导入厂商", "vi_v", ct);
        var company = await host.CompanyIdOfAsync("vi_v", ct);
        await host.CreateInternalUserAsync("vi_reader", "Reader#2026", ["outsource:contact_view"], null, ct);
        await host.CreateInternalUserAsync("vi_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var reader = await host.LoginInternalAsync("vi_reader", "Reader#2026", ct);
        var manager = admin;
        var rows = new object[]
        {
            new { rowNumber = 3, project = "机台A", internalWindow = "窗口甲\n电话：13800000009\n\n新人乙\n电话：13800000002", internalManager = "电控课",
                  groupChat = "A群", remark = "备注", internalNote = "内部", vendorWindow = "厂商联络\n电话：13900000001", handoff = "1.先对图\n2.再试做" },
            new { rowNumber = 4, project = "", internalWindow = "窗口甲" },
            new { rowNumber = 5, project = "机台B", internalWindow = new string('x', 2001) },
            new { rowNumber = 6, project = "机台C", internalWindow = "新人乙\n电话：13800000002" },
        };
        var request = new { rows, replaceRows = false };

        await reader.PostAsync($"{Base}/vendors/{company}/import/preview", request, ct).Status(HttpStatusCode.Forbidden);
        await reader.PostAsync($"{Base}/vendors/{company}/import", request, ct).Status(HttpStatusCode.Forbidden);
        await manager.PostAsync($"{Base}/vendors/999999/import/preview", request, ct).Status(HttpStatusCode.NotFound);
        await manager.PostAsync($"{Base}/vendors/{company}/import/preview", new { rows = new object[0] }, ct).Status(HttpStatusCode.BadRequest);

        var preview = await manager.PostAsync($"{Base}/vendors/{company}/import/preview", request, ct).Ok();
        Assert.Equal(2, preview["ready"]!.GetValue<int>());
        Assert.Equal(2, preview["invalid"]!.GetValue<int>());
        Assert.Equal("READY", preview["rows"]![0]!["status"]!.GetValue<string>());
        // Preview writes nothing.
        Assert.Empty((await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok())["rows"]!.AsArray());

        var result = await manager.PostAsync($"{Base}/vendors/{company}/import", request, ct).Ok();
        Assert.Equal(2, result["created"]!.GetValue<int>());
        Assert.Equal(2, result["failed"]!.GetValue<int>());
        var sheet = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        var imported = sheet["rows"]!.AsArray();
        Assert.Equal(2, imported.Count);
        var a = imported[0]!;
        Assert.Equal("机台A", a["project"]!.GetValue<string>());
        Assert.Equal("内部", a["internalNote"]!.GetValue<string>());
        Assert.Equal("窗口甲\n电话：13800000009\n\n新人乙\n电话：13800000002", a["internalWindow"]!.GetValue<string>());
        Assert.Equal("电控课", a["internalManager"]!.GetValue<string>());
        Assert.Equal("厂商联络\n电话：13900000001", a["vendorWindow"]!.GetValue<string>());
        Assert.Equal("1.先对图\n2.再试做", a["handoff"]!.GetValue<string>());

        // Replacing swaps the rows.
        var replace = await manager.PostAsync($"{Base}/vendors/{company}/import",
            new { rows = new object[] { new { rowNumber = 3, project = "唯一行", internalWindow = "新人乙" } }, replaceRows = true }, ct).Ok();
        Assert.Equal(1, replace["created"]!.GetValue<int>());
        var after = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("唯一行", Assert.Single(after["rows"]!.AsArray())!["project"]!.GetValue<string>());
    }

    [Fact(Timeout = 240_000)]
    public async Task SpreadsheetEditsSaveCellsMergeCellsAndKeepTheHeaderNote()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "表格厂商", "vc_v", ct);
        var company = await host.CompanyIdOfAsync("vc_v", ct);
        await host.CreateInternalUserAsync("vc_reader", "Reader#2026", ["outsource:contact_view"], null, ct);
        await host.CreateInternalUserAsync("vc_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var reader = await host.LoginInternalAsync("vc_reader", "Reader#2026", ct);
        var manager = admin;
        var r1 = await manager.PostAsync($"{Base}/vendors/{company}/rows", new { project = "甲" }, ct).Ok();
        var r2 = await manager.PostAsync($"{Base}/vendors/{company}/rows", new { project = "乙" }, ct).Ok();

        // 表头说明 is one text for the sheet; only managers write it.
        await reader.PutAsync($"{Base}/vendors/{company}/header-note", new { headerNote = "x" }, ct).Status(HttpStatusCode.Forbidden);
        var noted = await manager.PutAsync($"{Base}/vendors/{company}/header-note", new { headerNote = "网址：http://example.invalid\n部门主管：周" }, ct).Ok();
        Assert.Equal("网址：http://example.invalid\n部门主管：周", noted["headerNote"]!.GetValue<string>());

        object Edit(JsonNode row, string field, string? text = null, bool? merge = null) =>
            new { rowId = row.Id(), expectedVersion = row["version"]!.GetValue<uint>(), field, text, merge };

        // Text cells: the second row repeating the cell above merges with it automatically; the first never merges upwards.
        await reader.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(r1, "groupChat", "同一个群") } }, ct).Status(HttpStatusCode.Forbidden);
        var sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells",
            new { edits = new[] { Edit(r1, "groupChat", "同一个群"), Edit(r2, "groupChat", "同一个群") } }, ct).Ok();
        var rows = sheet["rows"]!.AsArray();
        Assert.Equal("同一个群", rows[1]!["groupChat"]!.GetValue<string>());
        Assert.Equal(0, rows[0]!["mergeUp"]!.GetValue<int>() & 8);
        Assert.Equal(8, rows[1]!["mergeUp"]!.GetValue<int>() & 8);
        r1 = rows[0]!;
        r2 = rows[1]!;

        // A stale row version conflicts; so do unknown columns, a blank project and the same cell twice.
        await manager.PostAsync($"{Base}/vendors/{company}/cells",
            new { edits = new[] { new { rowId = r1.Id(), expectedVersion = 1u, field = "remark", text = "旧" } } }, ct).Status(HttpStatusCode.Conflict);
        await manager.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(r1, "nope", "x") } }, ct).Status(HttpStatusCode.BadRequest);
        await manager.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(r1, "project", "  ") } }, ct).Status(HttpStatusCode.BadRequest);
        await manager.PostAsync($"{Base}/vendors/{company}/cells",
            new { edits = new[] { Edit(r1, "remark", "a"), Edit(r1, "remark", "b") } }, ct).Status(HttpStatusCode.BadRequest);

        // People cells are plain text too: an edit stores it as typed.
        sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[]
            {
                Edit(r1, "internalWindow", "新人\n电话：13800000100"),
                Edit(r1, "vendorWindow", "厂商人\n电话：13900000100"),
            },
        }, ct).Ok();
        rows = sheet["rows"]!.AsArray();
        Assert.Equal("新人\n电话：13800000100", rows[0]!["internalWindow"]!.GetValue<string>());
        Assert.Equal("厂商人\n电话：13900000100", rows[0]!["vendorWindow"]!.GetValue<string>());

        // Merging a people cell fills the lower cell with the same text and marks it merged; clearing the mark unmerges.
        sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { Edit(rows[1]!, "internalWindow", "新人\n电话：13800000100", merge: true) },
        }, ct).Ok();
        rows = sheet["rows"]!.AsArray();
        Assert.Equal(2, rows[1]!["mergeUp"]!.GetValue<int>() & 2);
        sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(rows[1]!, "internalWindow", merge: false) } }, ct).Ok();
        Assert.Equal(0, sheet["rows"]![1]!["mergeUp"]!.GetValue<int>() & 2);
        using var export = await manager.Http.GetAsync($"{Base}/vendors/{company}/export", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);

        // Import carries the header note and merges repeated text cells.
        var imported = await manager.PostAsync($"{Base}/vendors/{company}/import", new
        {
            rows = new object[]
            {
                new { rowNumber = 3, project = "丙", groupChat = "群" },
                new { rowNumber = 4, project = "丁", groupChat = "群", mergeUp = 0 },
            },
            replaceRows = true, headerNote = "导入的表头说明",
        }, ct).Ok();
        Assert.Equal(2, imported["created"]!.GetValue<int>());
        var after = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("导入的表头说明", after["headerNote"]!.GetValue<string>());
        Assert.Equal(8, after["rows"]![1]!["mergeUp"]!.GetValue<int>() & 8);
        Assert.Equal("导入的表头说明", (await vendor.GetAsync("/api/v1/oem/contacts", ct).Ok())["headerNote"]!.GetValue<string>());
    }

    [Fact(Timeout = 240_000)]
    public async Task VendorEditsItsHeaderNoteAndOwnProjectNamesButNothingElse()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "厂商自改", "vp_v", ct);
        var other = await host.CreateVendorAsync(admin, "另一厂商", "vp_o", ct);
        var company = await host.CompanyIdOfAsync("vp_v", ct);
        var otherCompany = await host.CompanyIdOfAsync("vp_o", ct);
        await host.CreateInternalUserAsync("vp_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;
        await manager.PostAsync($"{Base}/vendors/{company}/rows", new { project = "电控" }, ct).Ok();
        await manager.PostAsync($"{Base}/vendors/{company}/rows", new { project = "机构" }, ct).Ok();
        await manager.PostAsync($"{Base}/vendors/{otherCompany}/rows", new { project = "别家" }, ct).Ok();

        // Header note: the vendor writes it with the sheet version; a stale version conflicts; internal staff see it.
        var mine = await vendor.GetAsync("/api/v1/oem/contacts", ct).Ok();
        var version = mine["version"]!.GetValue<uint>();
        var saved = await vendor.PutAsync("/api/v1/oem/contacts/header-note", new { headerNote = "网址：http://vendor.invalid", expectedVersion = version }, ct).Ok();
        Assert.Equal("网址：http://vendor.invalid", saved["vendorHeaderNote"]!.GetValue<string>());
        Assert.Equal("", saved["headerNote"]!.GetValue<string>());
        await vendor.PutAsync("/api/v1/oem/contacts/header-note", new { headerNote = "旧", expectedVersion = version }, ct).Status(HttpStatusCode.Conflict);
        var internalView = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("网址：http://vendor.invalid", internalView["vendorHeaderNote"]!.GetValue<string>());
        Assert.Equal("", internalView["headerNote"]!.GetValue<string>());
        // Internal staff keep their own note apart from the vendor's, and can also write the vendor-side one.
        var ours = await manager.PutAsync($"{Base}/vendors/{company}/header-note", new { headerNote = "我们的说明" }, ct).Ok();
        Assert.Equal("我们的说明", ours["headerNote"]!.GetValue<string>());
        Assert.Equal("网址：http://vendor.invalid", ours["vendorHeaderNote"]!.GetValue<string>());
        Assert.Equal("我们的说明", (await vendor.GetAsync("/api/v1/oem/contacts", ct).Ok())["headerNote"]!.GetValue<string>());

        // Project names: the vendor sets its own name on its rows; the internal project stays; the internal sheet shows both.
        var rows = saved["rows"]!.AsArray();
        var target = new[] { new { rowId = rows[0]!["id"]!.GetValue<ulong>(), expectedVersion = rows[0]!["version"]!.GetValue<uint>() } };
        var named = await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects", new { rows = target, vendorProject = "E-Ctrl" }, ct).Ok();
        Assert.Equal("电控", named["rows"]![0]!["project"]!.GetValue<string>());
        Assert.Equal("E-Ctrl", named["rows"]![0]!["vendorProject"]!.GetValue<string>());
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects", new { rows = target, vendorProject = "X" }, ct).Status(HttpStatusCode.Conflict);
        internalView = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("E-Ctrl", internalView["rows"]![0]!["vendorProject"]!.GetValue<string>());

        // Another vendor's row can never be written, and an over-long name is refused.
        var foreign = (await other.GetAsync("/api/v1/oem/contacts", ct).Ok())["rows"]![0]!;
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects",
            new { rows = new[] { new { rowId = foreign["id"]!.GetValue<ulong>(), expectedVersion = foreign["version"]!.GetValue<uint>() } }, vendorProject = "越权" }, ct)
            .Status(HttpStatusCode.Conflict);
        var fresh = (await vendor.GetAsync("/api/v1/oem/contacts", ct).Ok())["rows"]![0]!;
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects",
            new { rows = new[] { new { rowId = fresh["id"]!.GetValue<ulong>(), expectedVersion = fresh["version"]!.GetValue<uint>() } }, vendorProject = new string('长', 65) }, ct)
            .Status(HttpStatusCode.BadRequest);
    }

    [Fact(Timeout = 180_000)]
    public async Task MigrationDoesNotCreateAnyDepartment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await SchemaShapeTests.SchemaDatabaseScope.CreateOrSkipAsync("contact_dept_mig", ct);
        await database.InitializeWithMigrationsAsync(ct);
        await using var context = await EfTestSupport.DbContextFactory(database.Options).CreateDbContextAsync(ct);
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("20261203071504_MoveElectricalHandoffColumnAfterVendor", ct);
        await using (var conn = await database.Database.OpenAsync(ct))
            await conn.ExecuteAsync("""
                INSERT INTO oem_companies(id,name,status,created_by,created_at,updated_at)
                  VALUES(922001,'培训厂商','ACTIVE',1,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3));
                """);

        await migrator.MigrateAsync(targetMigration: null, ct);

        await using var after = await database.Database.OpenAsync(ct);
        Assert.Equal(0, await after.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_contact_departments"));
        Assert.Equal(0, await after.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_contact_columns"));
    }


    [Fact(Timeout = 240_000)]
    public async Task EmptyVendorReadStaysEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "空表厂商", "vs_empty", ct);
        var company = await host.CompanyIdOfAsync("vs_empty", ct);
        await host.CreateInternalUserAsync("vs_empty_reader", "Reader#2026", ["outsource:contact_view"], null, ct);
        var reader = await host.LoginInternalAsync("vs_empty_reader", "Reader#2026", ct);

        var first = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Empty(first["departments"]!.AsArray());
        Assert.Empty(first["rows"]!.AsArray());

        var second = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Empty(second["departments"]!.AsArray());
        await using var conn = await host.OpenAsync(ct);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM outsource_contact_departments WHERE vendor_id = @company", new { company }));
    }

    [Fact(Timeout = 240_000)]
    public async Task DepartmentsCanBeAddedRenamedReorderedAndDeletedPerVendor()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "部门厂商", "vs_dept", ct);
        var company = await host.CompanyIdOfAsync("vs_dept", ct);
        await host.CreateInternalUserAsync("vs_dept_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;

        var sheet = await EnsureDepartmentAsync(host, manager, company, "电控", ct);
        var electrical = Assert.Single(sheet["departments"]!.AsArray())!;
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("""
                UPDATE outsource_contact_columns c
                JOIN outsource_contact_departments d ON d.id = c.department_id
                SET c.name = '窗口甲'
                WHERE d.vendor_id = @company AND c.side = 'INTERNAL' AND c.name = '窗口'
                """, new { company });

        var created = await EnsureDepartmentAsync(host, manager, company, "机构", ct);
        var mechanism = created["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "机构")!;
        Assert.Empty(mechanism["rows"]!.AsArray());
        Assert.Equal("窗口", mechanism["internalColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "people" && c["sortNo"]!.GetValue<int>() == 20)!["name"]!.GetValue<string>());
        Assert.Equal("窗口甲", created["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!
            ["internalColumns"]!.AsArray().Single(c => c!["sortNo"]!.GetValue<int>() == 20)!["name"]!.GetValue<string>());
        await using (var conn = await host.OpenAsync(ct))
        {
            var detail = await conn.ExecuteScalarAsync<string>(
                "SELECT detail FROM audit_logs WHERE action = 'OUTSOURCE_CONTACT_DEPARTMENT' AND target_id = @company ORDER BY id DESC LIMIT 1",
                new { company });
            Assert.Contains("机构", detail, StringComparison.Ordinal);
            Assert.Contains("add", detail, StringComparison.Ordinal);
        }

        // The default 迅得 title is built from the department name and follows a rename of the organisation; a typed title would not.
        Assert.Equal("迅得机构窗口", mechanism["internalTitle"]!.GetValue<string>());
        var orgId = mechanism["orgId"]!.GetValue<ulong>();
        await admin.PutAsync($"/api/v1/admin/departments/{orgId}", new { name = "机构乙", parentId = (ulong?)null, sortNo = 0 }, ct).Status(HttpStatusCode.BadRequest);
        await using (var conn = await host.OpenAsync(ct))
        {
            var parentId = await conn.ExecuteScalarAsync<ulong>("SELECT parent_id FROM departments WHERE id = @orgId", new { orgId });
            await admin.PutAsync($"/api/v1/admin/departments/{orgId}", new { name = "机构乙", parentId, sortNo = 0 }, ct).Ok();
        }
        var followed = await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        mechanism = followed["departments"]!.AsArray().Single(d => d!["id"]!.GetValue<ulong>() == mechanism["id"]!.GetValue<ulong>())!;
        Assert.Equal("机构乙", mechanism["name"]!.GetValue<string>());
        Assert.Equal("迅得机构乙窗口", mechanism["internalTitle"]!.GetValue<string>());

        var renamed = await manager.PutAsync($"{Base}/vendors/{company}/departments/{mechanism["id"]!.GetValue<ulong>()}", new
        {
            internalTitle = "迅得机构窗口",
            vendorTitle = "机构厂商窗口",
            headerNote = "机构说明",
            vendorHeaderNote = "厂商机构说明",
            expectedVersion = mechanism["version"]!.GetValue<uint>(),
        }, ct).Ok();
        var renamedDepartment = renamed["departments"]!.AsArray().Single(d => d!["id"]!.GetValue<ulong>() == mechanism["id"]!.GetValue<ulong>())!;
        Assert.Equal("迅得机构窗口", renamedDepartment["internalTitle"]!.GetValue<string>());

        var ordered = await manager.PutAsync($"{Base}/vendors/{company}/departments/order",
            new { departmentIds = new[] { mechanism["id"]!.GetValue<ulong>(), electrical["id"]!.GetValue<ulong>() } }, ct).Ok();
        Assert.Equal("机构乙", ordered["departments"]![0]!["name"]!.GetValue<string>());

        ulong rowId;
        await using (var conn = await host.OpenAsync(ct))
        {
            rowId = await conn.ExecuteScalarAsync<ulong>("""
                INSERT INTO outsource_vendor_contact_rows
                  (vendor_id, department_id, sort_no, project, internal_note, internal_window, internal_manager, vendor_window, vendor_manager, vendor_project, handoff, group_chat, remark, merge_up, version, created_at, updated_at)
                VALUES (@company, @departmentId, 10, '机构项目', '', '', '', '', '', '', '', '', '', 0, 1, UTC_TIMESTAMP(3), UTC_TIMESTAMP(3));
                SELECT LAST_INSERT_ID();
                """, new { company, departmentId = mechanism["id"]!.GetValue<ulong>() });
            await conn.ExecuteAsync("""
                INSERT INTO outsource_contact_cells (row_id, column_id, text, merge_up)
                SELECT @rowId, c.id, '机构项目', 0
                FROM outsource_contact_columns c
                WHERE c.department_id = @departmentId AND c.kind = 'project'
                """, new { rowId, departmentId = mechanism["id"]!.GetValue<ulong>() });
        }

        await manager.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{company}/departments/{mechanism["id"]!.GetValue<ulong>()}",
            new { expectedVersion = renamedDepartment["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.BadRequest);
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_vendor_contact_rows WHERE id = @rowId", new { rowId }));
        var removed = await manager.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{company}/departments/{mechanism["id"]!.GetValue<ulong>()}",
            new { expectedVersion = renamedDepartment["version"]!.GetValue<uint>(), confirm = true }, ct).Ok();
        Assert.Single(removed["departments"]!.AsArray());
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_vendor_contact_rows WHERE id = @rowId", new { rowId }));

        var last = removed["departments"]![0]!;
        var cleared = await manager.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{company}/departments/{last["id"]!.GetValue<ulong>()}",
            new { expectedVersion = last["version"]!.GetValue<uint>(), confirm = true }, ct).Ok();
        Assert.Empty(cleared["departments"]!.AsArray());

        for (var n = 1; n <= 20; n++)
            await EnsureDepartmentAsync(host, manager, company, "部门" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        var overflow = await OrgDepartmentAsync(host, "超限", ct);
        var latest = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        await manager.PostAsync($"{Base}/vendors/{company}/departments",
            new { orgId = overflow, expectedSheetVersion = latest["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.BadRequest);
    }

    [Fact(Timeout = 240_000)]
    public async Task ColumnsCanBeAddedRenamedMovedAndDeletedPerDepartment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "列厂商甲", "vs_col_a", ct);
        await host.CreateVendorAsync(admin, "列厂商乙", "vs_col_b", ct);
        var companyA = await host.CompanyIdOfAsync("vs_col_a", ct);
        var companyB = await host.CompanyIdOfAsync("vs_col_b", ct);
        await host.CreateInternalUserAsync("vs_col_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;

        var sheetA = await EnsureDepartmentAsync(host, manager, companyA, "电控", ct);
        var sheetB = await EnsureDepartmentAsync(host, manager, companyB, "电控", ct);
        var electrical = sheetA["departments"]![0]!;
        var mechanism = (await EnsureDepartmentAsync(host, manager, companyA, "机构", ct))["departments"]!
            .AsArray().Single(d => d!["name"]!.GetValue<string>() == "机构")!;
        var beforeMechanism = mechanism["internalColumns"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToArray();
        var beforeOther = sheetB["departments"]![0]!["internalColumns"]!.AsArray().Select(c => c!["id"]!.GetValue<ulong>()).ToArray();

        var added = await manager.PostAsync($"{Base}/vendors/{companyA}/departments/{electrical["id"]!.GetValue<ulong>()}/columns",
            new { side = "INTERNAL", expectedVersion = electrical["version"]!.GetValue<uint>() }, ct).Ok();
        var electricalAfter = added["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        var created = electricalAfter["internalColumns"]!.AsArray().Last()!;
        Assert.Equal("people", created["kind"]!.GetValue<string>());
        Assert.Equal("窗口2", created["name"]!.GetValue<string>());
        Assert.Equal(beforeMechanism, added["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "机构")!
            ["internalColumns"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToArray());
        var other = await manager.GetAsync($"{Base}/vendors/{companyB}/sheet", ct).Ok();
        Assert.Equal(beforeOther, other["departments"]![0]!["internalColumns"]!.AsArray().Select(c => c!["id"]!.GetValue<ulong>()).ToArray());
        await using (var conn = await host.OpenAsync(ct))
        {
            var detail = await conn.ExecuteScalarAsync<string>(
                "SELECT detail FROM audit_logs WHERE action = 'OUTSOURCE_CONTACT_COLUMN' AND target_id = @companyA ORDER BY id DESC LIMIT 1",
                new { companyA });
            Assert.Contains("add", detail, StringComparison.Ordinal);
            Assert.Contains("窗口2", detail, StringComparison.Ordinal);
        }

        var project = electricalAfter["internalColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "project")!;
        await manager.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{companyA}/columns/{project["id"]!.GetValue<ulong>()}",
            new { expectedVersion = electricalAfter["version"]!.GetValue<uint>(), confirm = true }, ct).Status(HttpStatusCode.BadRequest);

        var renamed = await manager.PutAsync($"{Base}/vendors/{companyA}/columns/{created["id"]!.GetValue<ulong>()}",
            new { name = "值班窗口", expectedVersion = electricalAfter["version"]!.GetValue<uint>() }, ct).Ok();
        var renamedElectrical = renamed["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        Assert.Equal("值班窗口", renamedElectrical["internalColumns"]!.AsArray().Single(c => c!["id"]!.GetValue<ulong>() == created["id"]!.GetValue<ulong>())!["name"]!.GetValue<string>());

        var ids = renamedElectrical["internalColumns"]!.AsArray().Select(c => c!["id"]!.GetValue<ulong>()).ToArray();
        var moved = await manager.PutAsync($"{Base}/vendors/{companyA}/departments/{electrical["id"]!.GetValue<ulong>()}/columns/order",
            new { side = "INTERNAL", columnIds = ids.Reverse().ToArray(), expectedVersion = renamedElectrical["version"]!.GetValue<uint>() }, ct).Ok();
        var movedElectrical = moved["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        Assert.Equal(ids.Reverse().ToArray(), movedElectrical["internalColumns"]!.AsArray().Select(c => c!["id"]!.GetValue<ulong>()).ToArray());

        ulong rowId;
        var chat = movedElectrical["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "群聊名")!;
        await using (var conn = await host.OpenAsync(ct))
        {
            rowId = await conn.ExecuteScalarAsync<ulong>("""
                INSERT INTO outsource_vendor_contact_rows
                  (vendor_id, department_id, sort_no, project, internal_note, internal_window, internal_manager, vendor_window, vendor_manager, vendor_project, handoff, group_chat, remark, merge_up, version, created_at, updated_at)
                VALUES (@companyA, @departmentId, 10, '甲', '', '', '', '', '', '', '', '群', '', 0, 1, UTC_TIMESTAMP(3), UTC_TIMESTAMP(3));
                SELECT LAST_INSERT_ID();
                """, new { companyA, departmentId = electrical["id"]!.GetValue<ulong>() });
            await conn.ExecuteAsync(
                "INSERT INTO outsource_contact_cells (row_id, column_id, text, merge_up) VALUES (@rowId, @columnId, '群', 0)",
                new { rowId, columnId = chat["id"]!.GetValue<ulong>() });
        }
        var deleted = await manager.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{companyA}/columns/{chat["id"]!.GetValue<ulong>()}",
            new { expectedVersion = movedElectrical["version"]!.GetValue<uint>(), confirm = true }, ct).Ok();
        var afterDelete = deleted["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        Assert.DoesNotContain(afterDelete["internalColumns"]!.AsArray(), c => c!["name"]!.GetValue<string>() == "群聊名");
        var row = Assert.Single(afterDelete["rows"]!.AsArray())!;
        Assert.DoesNotContain(row["cells"]!.AsArray(), c => c!["columnId"]!.GetValue<ulong>() == chat["id"]!.GetValue<ulong>());

        var version = afterDelete["version"]!.GetValue<uint>();
        for (var n = afterDelete["internalColumns"]!.AsArray().Count; n < 20; n++)
        {
            var more = await manager.PostAsync($"{Base}/vendors/{companyA}/departments/{electrical["id"]!.GetValue<ulong>()}/columns",
                new { side = "INTERNAL", expectedVersion = version }, ct).Ok();
            var current = more["departments"]!.AsArray().Single(d => d!["id"]!.GetValue<ulong>() == electrical["id"]!.GetValue<ulong>())!;
            version = current["version"]!.GetValue<uint>();
        }
        await manager.PostAsync($"{Base}/vendors/{companyA}/departments/{electrical["id"]!.GetValue<ulong>()}/columns",
            new { side = "INTERNAL", expectedVersion = version }, ct).Status(HttpStatusCode.BadRequest);
    }

    [Fact(Timeout = 240_000)]
    public async Task CellsSaveByColumnAndRowsAppearOnBothSides()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "格子厂商", "vs_cell", ct);
        var company = await host.CompanyIdOfAsync("vs_cell", ct);
        await host.CreateInternalUserAsync("vs_cell_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;
        var sheet = await EnsureDepartmentAsync(host, manager, company, "电控", ct);
        var department = sheet["departments"]![0]!;
        var departmentId = department["id"]!.GetValue<ulong>();
        var created = await manager.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows",
            new { project = "BOM" }, ct).Ok();
        var row = Assert.Single(created["departments"]![0]!["rows"]!.AsArray())!;
        var columns = created["departments"]![0]!;
        string Cell(string side, string name) =>
            row["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == columns[side]!.AsArray().Single(col => col!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<ulong>())!["text"]!.GetValue<string>();
        Assert.Equal("BOM", Cell("internalColumns", "项目"));
        Assert.Equal("", Cell("vendorColumns", "窗口"));
        Assert.Equal("", Cell("vendorColumns", "主管"));

        var windowId = columns["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!["id"]!.GetValue<ulong>();
        var text = "曹士兰\n电话：15928346006\n邮箱：cao@example.invalid\n微信：cao";
        var saved = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = row["id"]!.GetValue<ulong>(), columnId = windowId, expectedVersion = row["version"]!.GetValue<uint>(), text } },
        }, ct).Ok();
        var savedRow = saved["departments"]![0]!["rows"]![0]!;
        Assert.Equal(text, savedRow["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == windowId)!["text"]!.GetValue<string>());
        await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = row["id"]!.GetValue<ulong>(), columnId = windowId, expectedVersion = row["version"]!.GetValue<uint>(), text = "过期" } },
        }, ct).Status(HttpStatusCode.Conflict, 40903);
        var unchanged = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal(text, unchanged["departments"]![0]!["rows"]![0]!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == windowId)!["text"]!.GetValue<string>());

        var chatId = columns["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "群聊名")!["id"]!.GetValue<ulong>();
        var withSecond = await manager.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows", new { project = "机构" }, ct).Ok();
        var second = withSecond["departments"]![0]!["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<ulong>() != row["id"]!.GetValue<ulong>())!;
        var merged = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = second["id"]!.GetValue<ulong>(), columnId = chatId, expectedVersion = second["version"]!.GetValue<uint>(), text = "甲群", merge = true } },
        }, ct).Ok();
        var mergedRow = merged["departments"]![0]!["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<ulong>() == second["id"]!.GetValue<ulong>())!;
        Assert.True(mergedRow["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == chatId)!["mergeUp"]!.GetValue<bool>());
        var split = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = second["id"]!.GetValue<ulong>(), columnId = chatId, expectedVersion = mergedRow["version"]!.GetValue<uint>(), merge = false } },
        }, ct).Ok();
        var splitCell = split["departments"]![0]!["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<ulong>() == second["id"]!.GetValue<ulong>())!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == chatId)!;
        Assert.False(splitCell["mergeUp"]!.GetValue<bool>());
        Assert.Equal("甲群", splitCell["text"]!.GetValue<string>());

        // Left/right merge: a cell may be merged with its left neighbour on the same side; the project column never merges sideways.
        var managerId = columns["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "主管")!["id"]!.GetValue<ulong>();
        var firstRow = split["departments"]![0]!["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<ulong>() == row["id"]!.GetValue<ulong>())!;
        var sideways = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = firstRow["id"]!.GetValue<ulong>(), columnId = managerId, expectedVersion = firstRow["version"]!.GetValue<uint>(), mergeLeft = true } },
        }, ct).Ok();
        var sidewaysRow = sideways["departments"]![0]!["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<ulong>() == firstRow["id"]!.GetValue<ulong>())!;
        var sidewaysCell = sidewaysRow["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == managerId)!;
        Assert.True(sidewaysCell["mergeLeft"]!.GetValue<bool>());
        Assert.False(sidewaysCell["mergeUp"]!.GetValue<bool>());
        await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = firstRow["id"]!.GetValue<ulong>(), columnId = windowId, expectedVersion = sidewaysRow["version"]!.GetValue<uint>(), mergeLeft = true } },
        }, ct).Status(HttpStatusCode.BadRequest); // 窗口's left neighbour is the project column
        var unmerged = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = firstRow["id"]!.GetValue<ulong>(), columnId = managerId, expectedVersion = sidewaysRow["version"]!.GetValue<uint>(), mergeLeft = false } },
        }, ct).Ok();
        Assert.False(unmerged["departments"]![0]!["rows"]!.AsArray().Single(r => r!["id"]!.GetValue<ulong>() == firstRow["id"]!.GetValue<ulong>())!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == managerId)!["mergeLeft"]!.GetValue<bool>());

        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("""
                INSERT INTO outsource_vendor_contact_rows
                  (vendor_id, department_id, sort_no, project, internal_note, internal_window, internal_manager, vendor_window, vendor_manager, vendor_project, handoff, group_chat, remark, merge_up, version, created_at, updated_at)
                SELECT @company, @departmentId, 1000 + n.n, CONCAT('填充', n.n), '', '', '', '', '', '', '', '', '', 0, 1, UTC_TIMESTAMP(3), UTC_TIMESTAMP(3)
                FROM (
                  SELECT a.n + b.n * 10 AS n FROM
                    (SELECT 0 AS n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9) a
                    JOIN (SELECT 0 AS n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9 UNION SELECT 10 UNION SELECT 11 UNION SELECT 12 UNION SELECT 13 UNION SELECT 14 UNION SELECT 15 UNION SELECT 16 UNION SELECT 17 UNION SELECT 18 UNION SELECT 19) b
                ) n
                WHERE n.n < 199
                """, new { company, departmentId });
        await manager.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows",
            new { project = "超限" }, ct).Status(HttpStatusCode.BadRequest);
    }

    [Fact(Timeout = 240_000)]
    public async Task CopyToVendorsFillsMissingOrReplacesAndRollsBackTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "复制来源", "vs_copy_src", ct);
        await host.CreateVendorAsync(admin, "复制补齐", "vs_copy_fill", ct);
        await host.CreateVendorAsync(admin, "复制溢出", "vs_copy_full", ct);
        await host.CreateVendorAsync(admin, "复制替换", "vs_copy_replace", ct);
        var source = await host.CompanyIdOfAsync("vs_copy_src", ct);
        var fill = await host.CompanyIdOfAsync("vs_copy_fill", ct);
        var full = await host.CompanyIdOfAsync("vs_copy_full", ct);
        var replace = await host.CompanyIdOfAsync("vs_copy_replace", ct);
        await host.CreateInternalUserAsync("vs_copy_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;

        var sourceSheet = await EnsureDepartmentAsync(host, manager, source, "电控", ct);
        var sourceElectrical = sourceSheet["departments"]![0]!;
        await manager.PutAsync($"{Base}/vendors/{source}/departments/{sourceElectrical["id"]!.GetValue<ulong>()}", new
        {
            internalTitle = "来源迅得", vendorTitle = "来源厂商", headerNote = "来源说明", vendorHeaderNote = "来源厂商说明",
            expectedVersion = sourceElectrical["version"]!.GetValue<uint>(),
        }, ct).Ok();
        var window = sourceElectrical["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!;
        await manager.PutAsync($"{Base}/vendors/{source}/columns/{window["id"]!.GetValue<ulong>()}",
            new { name = "窗口甲", expectedVersion = sourceElectrical["version"]!.GetValue<uint>() + 1 }, ct).Ok();
        var sourceRow = (await manager.PostAsync($"{Base}/vendors/{source}/departments/{sourceElectrical["id"]!.GetValue<ulong>()}/rows",
            new { project = "电控项目" }, ct).Ok())["departments"]![0]!["rows"]![0]!;
        await manager.PostAsync($"{Base}/vendors/{source}/cells", new
        {
            edits = new[]
            {
                new { rowId = sourceRow["id"]!.GetValue<ulong>(), columnId = window["id"]!.GetValue<ulong>(), expectedVersion = sourceRow["version"]!.GetValue<uint>(), text = "曹士兰\n电话：15900000001" },
            },
        }, ct).Ok();
        var withMechanism = await EnsureDepartmentAsync(host, manager, source, "机构", ct);
        var mechanism = withMechanism["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "机构")!;
        await manager.PostAsync($"{Base}/vendors/{source}/departments/{mechanism["id"]!.GetValue<ulong>()}/rows",
            new { project = "机构项目" }, ct).Ok();

        var fillSheet = await EnsureDepartmentAsync(host, manager, fill, "电控", ct);
        var fillElectrical = fillSheet["departments"]![0]!;
        var fillWindow = fillElectrical["vendorColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!;
        var fillInternalWindow = fillElectrical["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!;
        await manager.PutAsync($"{Base}/vendors/{fill}/columns/{fillInternalWindow["id"]!.GetValue<ulong>()}",
            new { name = "窗口乙", expectedVersion = fillElectrical["version"]!.GetValue<uint>() }, ct).Ok();
        var fillRow = (await manager.PostAsync($"{Base}/vendors/{fill}/departments/{fillElectrical["id"]!.GetValue<ulong>()}/rows",
            new { project = "原项目" }, ct).Ok())["departments"]![0]!["rows"]![0]!;
        await manager.PostAsync($"{Base}/vendors/{fill}/cells", new
        {
            edits = new[] { new { rowId = fillRow["id"]!.GetValue<ulong>(), columnId = fillWindow["id"]!.GetValue<ulong>(), expectedVersion = fillRow["version"]!.GetValue<uint>(), text = "保留人员\n电话：13900000001" } },
        }, ct).Ok();
        await EnsureDepartmentAsync(host, manager, full, "电控", ct);
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("""
                INSERT INTO outsource_vendor_contact_rows
                  (vendor_id, department_id, sort_no, project, internal_note, internal_window, internal_manager, vendor_window, vendor_manager, vendor_project, handoff, group_chat, remark, merge_up, version, created_at, updated_at)
                SELECT @full, d.id, n.n, CONCAT('满', n.n), '', '', '', '', '', '', '', '', '', 0, 1, UTC_TIMESTAMP(3), UTC_TIMESTAMP(3)
                FROM outsource_contact_departments d
                JOIN (
                  SELECT a.n + b.n * 10 AS n FROM
                    (SELECT 0 AS n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9) a
                    JOIN (SELECT 0 AS n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9 UNION SELECT 10 UNION SELECT 11 UNION SELECT 12 UNION SELECT 13 UNION SELECT 14 UNION SELECT 15 UNION SELECT 16 UNION SELECT 17 UNION SELECT 18 UNION SELECT 19) b
                ) n ON n.n < 200
                WHERE d.vendor_id = @full
                """, new { full });

        await manager.PostAsync($"{Base}/vendors/{source}/copy-to",
            new { targetVendorIds = new[] { fill, full }, mode = "fillMissing" }, ct).Status(HttpStatusCode.BadRequest);
        var untouched = await manager.GetAsync($"{Base}/vendors/{fill}/sheet", ct).Ok();
        Assert.Single(untouched["departments"]!.AsArray());
        Assert.Equal("窗口乙", untouched["departments"]![0]!["internalColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "people" && c["sortNo"]!.GetValue<int>() == 20)!["name"]!.GetValue<string>());
        Assert.Contains(untouched["departments"]![0]!["rows"]![0]!["cells"]!.AsArray(), c => c!["text"]!.GetValue<string>().Contains("保留人员", StringComparison.Ordinal));

        var filled = await manager.PostAsync($"{Base}/vendors/{source}/copy-to",
            new { targetVendorIds = new[] { fill }, mode = "fillMissing" }, ct).Ok();
        Assert.Contains(fill, filled["copiedVendorIds"]!.AsArray().Select(id => id!.GetValue<ulong>()));
        var filledSheet = await manager.GetAsync($"{Base}/vendors/{fill}/sheet", ct).Ok();
        var filledElectrical = filledSheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        Assert.Equal("窗口乙", filledElectrical["internalColumns"]!.AsArray().Single(c => c!["sortNo"]!.GetValue<int>() == 20 && c["kind"]!.GetValue<string>() == "people")!["name"]!.GetValue<string>());
        Assert.Contains(filledElectrical["rows"]![0]!["cells"]!.AsArray(), c => c!["text"]!.GetValue<string>().Contains("保留人员", StringComparison.Ordinal));
        var filledMechanism = filledSheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "机构")!;
        Assert.Equal("机构项目", filledMechanism["rows"]![0]!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == filledMechanism["internalColumns"]!.AsArray().Single(col => col!["kind"]!.GetValue<string>() == "project")!["id"]!.GetValue<ulong>())!["text"]!.GetValue<string>());
        Assert.Equal("", filledMechanism["rows"]![0]!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == filledMechanism["vendorColumns"]!.AsArray().Single(col => col!["name"]!.GetValue<string>() == "窗口")!["id"]!.GetValue<ulong>())!["text"]!.GetValue<string>());

        await manager.GetAsync($"{Base}/vendors/{replace}/sheet", ct).Ok();
        var replaced = await manager.PostAsync($"{Base}/vendors/{source}/copy-to",
            new { targetVendorIds = new[] { replace }, mode = "replace" }, ct).Ok();
        Assert.Contains(replace, replaced["copiedVendorIds"]!.AsArray().Select(id => id!.GetValue<ulong>()));
        var replacedSheet = await manager.GetAsync($"{Base}/vendors/{replace}/sheet", ct).Ok();
        var replacedElectrical = replacedSheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        Assert.Equal("来源迅得", replacedElectrical["internalTitle"]!.GetValue<string>());
        Assert.Equal("来源说明", replacedElectrical["headerNote"]!.GetValue<string>());
        Assert.Equal("", replacedElectrical["vendorHeaderNote"]!.GetValue<string>());
        Assert.Equal("窗口甲", replacedElectrical["internalColumns"]!.AsArray().Single(c => c!["sortNo"]!.GetValue<int>() == 20 && c["kind"]!.GetValue<string>() == "people")!["name"]!.GetValue<string>());
        Assert.Contains(replacedElectrical["rows"]![0]!["cells"]!.AsArray(), c => c!["text"]!.GetValue<string>().Contains("曹士兰", StringComparison.Ordinal));
        Assert.Equal("", replacedElectrical["rows"]![0]!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == replacedElectrical["vendorColumns"]!.AsArray().Single(col => col!["name"]!.GetValue<string>() == "窗口")!["id"]!.GetValue<ulong>())!["text"]!.GetValue<string>());
    }

    [Fact(Timeout = 240_000)]
    public async Task DepartmentWorkbookExportsEachDepartmentAndImportRejectsABadHeader()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "导入厂商", "vs_book", ct);
        var company = await host.CompanyIdOfAsync("vs_book", ct);
        await host.CreateInternalUserAsync("vs_book_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;
        await EnsureDepartmentAsync(host, manager, company, "机构", ct);
        using var export = await manager.Http.GetAsync($"{Base}/vendors/{company}/export", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var bytes = await export.Content.ReadAsByteArrayAsync(ct);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes), System.IO.Compression.ZipArchiveMode.Read);
        var workbook = await new StreamReader(zip.GetEntry("xl/workbook.xml")!.Open()).ReadToEndAsync(ct);
        Assert.DoesNotContain("name=\"电控\"", workbook, StringComparison.Ordinal);
        Assert.Contains("name=\"机构\"", workbook, StringComparison.Ordinal);
        foreach (var entry in zip.Entries.Where(entry => entry.FullName.StartsWith("xl/worksheets/", StringComparison.Ordinal)))
        {
            var xml = await new StreamReader(entry.Open()).ReadToEndAsync(ct);
            Assert.DoesNotContain("内部备注", xml, StringComparison.Ordinal);
        }

        await OrgDepartmentAsync(host, "电控", ct);
        await OrgDepartmentAsync(host, "生产", ct);
        var preview = await manager.PostAsync($"{Base}/vendors/{company}/import/preview", new
        {
            sheets = new[] { new { name = "电控", headers = new[] { "错了" }, rows = new[] { new[] { "不会写入" } } } },
        }, ct).Ok();
        Assert.Equal("INVALID", preview["rows"]![0]!["status"]!.GetValue<string>());
        var still = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.DoesNotContain(still["departments"]!.AsArray(), d => d!["name"]!.GetValue<string>() == "电控");
        Assert.Empty(still["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "机构")!["rows"]!.AsArray());

        string[] headers = ["项目", "窗口", "主管", "群聊名", "串接工作", "", "厂商项目名", "窗口", "主管", "备注"];
        await manager.PostAsync($"{Base}/vendors/{company}/import", new
        {
            sheets = new[] { new { name = "生产", headers, rows = new[] { new[] { "生产项目", "", "", "", "", "", "", "", "", "" } } } },
        }, ct).Ok();
        var imported = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        var production = imported["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "生产")!;
        Assert.Equal("生产项目", production["rows"]![0]!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == production["internalColumns"]!.AsArray().Single(col => col!["kind"]!.GetValue<string>() == "project")!["id"]!.GetValue<ulong>())!["text"]!.GetValue<string>());
    }

    [Fact(Timeout = 240_000)]
    public async Task PortalReadsBothSidesAndCannotWritePeopleCells()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "门户厂商", "vs_portal", ct);
        var company = await host.CompanyIdOfAsync("vs_portal", ct);
        await host.CreateInternalUserAsync("vs_portal_mgr", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], null, ct);
        var manager = admin;
        var sheet = await EnsureDepartmentAsync(host, manager, company, "电控", ct);
        var department = sheet["departments"]![0]!;
        var row = (await manager.PostAsync($"{Base}/vendors/{company}/departments/{department["id"]!.GetValue<ulong>()}/rows",
            new { project = "门户项目" }, ct).Ok())["departments"]![0]!["rows"]![0]!;
        var windowId = department["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!["id"]!.GetValue<ulong>();
        await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = row["id"]!.GetValue<ulong>(), columnId = windowId, expectedVersion = row["version"]!.GetValue<uint>(), text = "曹士兰\n电话：15900000009" } },
        }, ct).Ok();

        var portal = await vendor.GetAsync("/api/v1/oem/contacts", ct).Ok();
        var portalDepartment = Assert.Single(portal["departments"]!.AsArray())!;
        Assert.Equal("电控", portalDepartment["name"]!.GetValue<string>());
        Assert.Contains(portalDepartment["internalColumns"]!.AsArray(), c => c!["name"]!.GetValue<string>() == "项目");
        Assert.Contains(portalDepartment["vendorColumns"]!.AsArray(), c => c!["name"]!.GetValue<string>() == "厂商项目名");
        Assert.DoesNotContain(portalDepartment["internalColumns"]!.AsArray().Concat(portalDepartment["vendorColumns"]!.AsArray()), c => c!["name"]!.GetValue<string>() == "内部备注");

        var noted = await vendor.PutAsync("/api/v1/oem/contacts/header-note", new
        {
            headerNote = "门户说明", departmentId = department["id"]!.GetValue<ulong>(), expectedVersion = portalDepartment["version"]!.GetValue<uint>(),
        }, ct).Ok();
        Assert.Equal("门户说明", noted["departments"]![0]!["vendorHeaderNote"]!.GetValue<string>());

        await vendor.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = row["id"]!.GetValue<ulong>(), columnId = windowId, expectedVersion = 2u, text = "越权" } },
        }, ct).Status(HttpStatusCode.Forbidden);
        var unchanged = await manager.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Contains(unchanged["departments"]![0]!["rows"]![0]!["cells"]!.AsArray(), c => c!["text"]!.GetValue<string>().Contains("曹士兰", StringComparison.Ordinal));

        var people = department["vendorColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!;
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects", new
        {
            columnId = people["id"]!.GetValue<ulong>(),
            rows = new[] { new { rowId = row["id"]!.GetValue<ulong>(), expectedVersion = 2u } },
            vendorProject = "不能写窗口",
        }, ct).Status(HttpStatusCode.BadRequest);

        var projectColumn = department["vendorColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "vendorProject")!;
        await host.CreateVendorAsync(admin, "另一门户厂商", "vs_portal_other", ct);
        var otherSheet = await EnsureDepartmentAsync(host, manager, await host.CompanyIdOfAsync("vs_portal_other", ct), "电控", ct);
        var foreignColumn = otherSheet["departments"]![0]!["vendorColumns"]!.AsArray()
            .Single(c => c!["kind"]!.GetValue<string>() == "vendorProject")!;
        var ownRow = portalDepartment["rows"]![0]!;
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects", new
        {
            columnId = foreignColumn["id"]!.GetValue<ulong>(),
            rows = new[] { new { rowId = ownRow["id"]!.GetValue<ulong>(), expectedVersion = ownRow["version"]!.GetValue<uint>() } },
            vendorProject = "不属于本表的列",
        }, ct).Status(HttpStatusCode.BadRequest);
        await manager.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{company}/columns/{projectColumn["id"]!.GetValue<ulong>()}",
            new { expectedVersion = noted["departments"]![0]!["version"]!.GetValue<uint>(), confirm = true }, ct).Ok();
        var fresh = await vendor.GetAsync("/api/v1/oem/contacts", ct).Ok();
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects", new
        {
            rows = new[] { new { rowId = fresh["departments"]![0]!["rows"]![0]!["id"]!.GetValue<ulong>(), expectedVersion = fresh["departments"]![0]!["rows"]![0]!["version"]!.GetValue<uint>() } },
            vendorProject = "没有这一列",
        }, ct).Status(HttpStatusCode.BadRequest);
    }

    [Fact(Timeout = 300_000)]
    public async Task DepartmentMembersOnlyEditTheirOwnDepartmentsContactSheet()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "部门权限厂商", "vs_scope_a", ct);
        await host.CreateVendorAsync(admin, "部门权限厂商乙", "vs_scope_b", ct);
        var company = await host.CompanyIdOfAsync("vs_scope_a", ct);
        var otherCompany = await host.CompanyIdOfAsync("vs_scope_b", ct);
        var control = await OrgDepartmentAsync(host, "电控", ct);
        var purchase = await OrgDepartmentAsync(host, "采购", ct);
        ulong section;
        await using (var conn = await host.OpenAsync(ct))
            section = await conn.ExecuteScalarAsync<ulong>(
                "INSERT INTO departments(name,parent_id,kind,sort_no,status) VALUES('电控一课',@control,'SECTION',0,'ACTIVE'); SELECT LAST_INSERT_ID();", new { control });
        string[] codes = ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"];
        await host.CreateInternalUserAsync("vs_scope_ctrl", "Manager#2026", codes, control, ct);
        await host.CreateInternalUserAsync("vs_scope_sec", "Manager#2026", codes, section, ct);
        await host.CreateInternalUserAsync("vs_scope_buy", "Manager#2026", codes, purchase, ct);
        await host.CreateInternalUserAsync("vs_scope_none", "Manager#2026", codes, null, ct);
        await host.CreateInternalUserAsync("vs_scope_read", "Manager#2026", ["outsource:contact_view"], control, ct);
        var ctrl = await host.LoginInternalAsync("vs_scope_ctrl", "Manager#2026", ct);
        var sec = await host.LoginInternalAsync("vs_scope_sec", "Manager#2026", ct);
        var buy = await host.LoginInternalAsync("vs_scope_buy", "Manager#2026", ct);
        var none = await host.LoginInternalAsync("vs_scope_none", "Manager#2026", ct);
        var reader = await host.LoginInternalAsync("vs_scope_read", "Manager#2026", ct);

        // Each person is offered only their own department; an administrator is offered every active one.
        string[] Names(JsonNode options) => options.AsArray().Select(o => o!["name"]!.GetValue<string>()).ToArray();
        Assert.Equal(["电控"], Names(await ctrl.GetAsync($"{Base}/org-departments", ct).Ok()));
        Assert.Equal(["电控"], Names(await sec.GetAsync($"{Base}/org-departments", ct).Ok()));
        Assert.Equal(["采购"], Names(await buy.GetAsync($"{Base}/org-departments", ct).Ok()));
        Assert.Empty((await none.GetAsync($"{Base}/org-departments", ct).Ok()).AsArray());
        Assert.Contains("电控", Names(await admin.GetAsync($"{Base}/org-departments", ct).Ok()));
        Assert.Contains("采购", Names(await admin.GetAsync($"{Base}/org-departments", ct).Ok()));

        // Adding a department: only one's own, only an organisation department, never twice.
        var empty = await ctrl.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        var version = empty["version"]!.GetValue<uint>();
        await ctrl.PostAsync($"{Base}/vendors/{company}/departments", new { orgId = purchase, expectedSheetVersion = version }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PostAsync($"{Base}/vendors/{company}/departments", new { orgId = section, expectedSheetVersion = version }, ct).Status(HttpStatusCode.Forbidden);
        await none.PostAsync($"{Base}/vendors/{company}/departments", new { orgId = control, expectedSheetVersion = version }, ct).Status(HttpStatusCode.Forbidden);
        await reader.PostAsync($"{Base}/vendors/{company}/departments", new { orgId = control, expectedSheetVersion = version }, ct).Status(HttpStatusCode.Forbidden);
        await admin.PostAsync($"{Base}/vendors/{company}/departments", new { orgId = section, expectedSheetVersion = version }, ct).Status(HttpStatusCode.BadRequest);
        await admin.PostAsync($"{Base}/vendors/{company}/departments", new { name = "手打部门", expectedSheetVersion = version }, ct).Status(HttpStatusCode.BadRequest);
        var added = await ctrl.PostAsync($"{Base}/vendors/{company}/departments", new { orgId = control, expectedSheetVersion = version }, ct).Ok();
        await ctrl.PostAsync($"{Base}/vendors/{company}/departments",
            new { orgId = control, expectedSheetVersion = added["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.BadRequest);
        var both = await buy.PostAsync($"{Base}/vendors/{company}/departments",
            new { orgId = purchase, expectedSheetVersion = added["version"]!.GetValue<uint>() }, ct).Ok();
        var controlDepartment = both["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        var purchaseDepartment = both["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "采购")!;
        Assert.Equal(control, controlDepartment["orgId"]!.GetValue<ulong>());

        // The sheet tells each viewer which departments they can change.
        bool CanManage(JsonNode sheet, string name) =>
            sheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == name)!["canManage"]!.GetValue<bool>();
        var ctrlView = await ctrl.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.True(CanManage(ctrlView, "电控"));
        Assert.False(CanManage(ctrlView, "采购"));
        Assert.True(CanManage(await sec.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "电控"));
        Assert.True(CanManage(await buy.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "采购"));
        var readerView = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.False(CanManage(readerView, "电控"));
        Assert.True(CanManage(await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "采购"));

        // Rows, cells, columns, titles: own department yes (a member of its section too), another department no.
        ulong Id(JsonNode department) => department["id"]!.GetValue<ulong>();
        var controlRows = await ctrl.PostAsync($"{Base}/vendors/{company}/departments/{Id(controlDepartment)}/rows", new { project = "电控项目" }, ct).Ok();
        await ctrl.PostAsync($"{Base}/vendors/{company}/departments/{Id(purchaseDepartment)}/rows", new { project = "越权" }, ct).Status(HttpStatusCode.Forbidden);
        var purchaseRows = await buy.PostAsync($"{Base}/vendors/{company}/departments/{Id(purchaseDepartment)}/rows", new { project = "采购项目" }, ct).Ok();
        var controlNow = controlRows["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        var purchaseNow = purchaseRows["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "采购")!;
        var controlRow = controlNow["rows"]![0]!;
        var purchaseRow = purchaseNow["rows"]![0]!;
        var controlWindow = controlNow["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!["id"]!.GetValue<ulong>();
        var purchaseWindow = purchaseNow["internalColumns"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "窗口")!["id"]!.GetValue<ulong>();
        object Edit(JsonNode row, ulong column, string text) =>
            new { rowId = row["id"]!.GetValue<ulong>(), columnId = column, expectedVersion = row["version"]!.GetValue<uint>(), text };
        await sec.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(controlRow, controlWindow, "电控窗口") } }, ct).Ok();
        await ctrl.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(purchaseRow, purchaseWindow, "越权") } }, ct).Status(HttpStatusCode.Forbidden);
        await buy.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(controlRow, controlWindow, "越权") } }, ct).Status(HttpStatusCode.Forbidden);
        // One forbidden cell rejects the whole save.
        var fresh = await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        var freshControl = fresh["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!["rows"]![0]!;
        var freshPurchase = fresh["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "采购")!["rows"]![0]!;
        await ctrl.PostAsync($"{Base}/vendors/{company}/cells",
            new { edits = new[] { Edit(freshControl, controlWindow, "不应写入"), Edit(freshPurchase, purchaseWindow, "越权") } }, ct).Status(HttpStatusCode.Forbidden);
        var afterReject = await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("电控窗口", afterReject["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!["rows"]![0]!["cells"]!.AsArray()
            .Single(c => c!["columnId"]!.GetValue<ulong>() == controlWindow)!["text"]!.GetValue<string>());
        await admin.PostAsync($"{Base}/vendors/{company}/cells", new { edits = new[] { Edit(freshPurchase, purchaseWindow, "管理员可改") } }, ct).Ok();

        await ctrl.PostAsync($"{Base}/vendors/{company}/departments/{Id(purchaseDepartment)}/columns",
            new { side = "INTERNAL", expectedVersion = purchaseNow["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PutAsync($"{Base}/vendors/{company}/columns/{purchaseWindow}",
            new { name = "越权", expectedVersion = purchaseNow["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PutAsync($"{Base}/vendors/{company}/departments/{Id(purchaseDepartment)}", new
        {
            internalTitle = "越权", vendorTitle = "越权", headerNote = "", vendorHeaderNote = "", expectedVersion = purchaseNow["version"]!.GetValue<uint>(),
        }, ct).Status(HttpStatusCode.Forbidden);
        var titled = await ctrl.PutAsync($"{Base}/vendors/{company}/departments/{Id(controlDepartment)}", new
        {
            internalTitle = "电控自己的标题", vendorTitle = controlNow["vendorTitle"]!.GetValue<string>(), headerNote = "", vendorHeaderNote = "",
            expectedVersion = controlNow["version"]!.GetValue<uint>(),
        }, ct).Ok();
        Assert.Equal("电控", titled["departments"]!.AsArray().Single(d => Id(d!) == Id(controlDepartment))!["name"]!.GetValue<string>());
        await ctrl.SendAsync(HttpMethod.Delete, $"{Base}/vendors/{company}/departments/{Id(purchaseDepartment)}",
            new { expectedVersion = purchaseNow["version"]!.GetValue<uint>(), confirm = true }, ct).Status(HttpStatusCode.Forbidden);

        // The tab order is shared: someone who maintains a department of the sheet may rearrange it, anyone else may not.
        ulong[] reversed = [Id(purchaseDepartment), Id(controlDepartment)];
        await none.PutAsync($"{Base}/vendors/{company}/departments/order", new { departmentIds = reversed }, ct).Status(HttpStatusCode.Forbidden);
        await buy.PutAsync($"{Base}/vendors/{company}/departments/order", new { departmentIds = reversed }, ct).Ok();

        // Whole-sheet operations (department-less rows, sheet notes, importing rows, copying a whole sheet) stay with administrators.
        await ctrl.PostAsync($"{Base}/vendors/{company}/rows", new { project = "无部门" }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PutAsync($"{Base}/vendors/{company}/header-note", new { headerNote = "x" }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PostAsync($"{Base}/vendors/{company}/import", new { rows = new[] { new { rowNumber = 1, project = "导入" } } }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PostAsync($"{Base}/vendors/{otherCompany}/copy", new { sourceVendorId = company }, ct).Status(HttpStatusCode.Forbidden);
        await ctrl.PostAsync($"{Base}/vendors/{company}/copy-to", new { targetVendorIds = new[] { otherCompany }, mode = "replace" }, ct).Status(HttpStatusCode.Forbidden);
        await none.PostAsync($"{Base}/vendors/{company}/copy-to", new { targetVendorIds = new[] { otherCompany }, mode = "fillMissing" }, ct).Status(HttpStatusCode.BadRequest);

        // Filling in missing departments copies only the caller's own one.
        await ctrl.PostAsync($"{Base}/vendors/{company}/copy-to", new { targetVendorIds = new[] { otherCompany }, mode = "fillMissing" }, ct).Ok();
        var copied = await admin.GetAsync($"{Base}/vendors/{otherCompany}/sheet", ct).Ok();
        var copiedDepartment = Assert.Single(copied["departments"]!.AsArray())!;
        Assert.Equal("电控", copiedDepartment["name"]!.GetValue<string>());
        Assert.Equal(control, copiedDepartment["orgId"]!.GetValue<ulong>());

        // Excel import goes by department name against the organisation and the caller's own department.
        string[] headers = ["项目", "窗口", "主管", "群聊名", "串接工作", "", "厂商项目名", "窗口", "主管", "备注"];
        var denied = await ctrl.PostAsync($"{Base}/vendors/{company}/import/preview",
            new { sheets = new[] { new { name = "采购", headers, rows = new[] { new[] { "x", "", "", "", "", "", "", "", "", "" } } } } }, ct).Ok();
        Assert.Equal("INVALID", denied["rows"]![0]!["status"]!.GetValue<string>());
        var unknown = await admin.PostAsync($"{Base}/vendors/{company}/import/preview",
            new { sheets = new[] { new { name = "不存在的部门", headers, rows = new[] { new[] { "x", "", "", "", "", "", "", "", "", "" } } } } }, ct).Ok();
        Assert.Equal("INVALID", unknown["rows"]![0]!["status"]!.GetValue<string>());

        // An organisation department that sits in a contact sheet cannot be deleted or turned into another level.
        ulong empty2;
        await using (var conn = await host.OpenAsync(ct))
        {
            var parent = await conn.ExecuteScalarAsync<ulong>("SELECT parent_id FROM departments WHERE id = @control", new { control });
            empty2 = await conn.ExecuteScalarAsync<ulong>(
                "INSERT INTO departments(name,parent_id,kind,sort_no,status) VALUES('只在联络表',@parent,'DEPARTMENT',0,'ACTIVE'); SELECT LAST_INSERT_ID();", new { parent });
        }
        var latest = await admin.GetAsync($"{Base}/vendors/{otherCompany}/sheet", ct).Ok();
        await admin.PostAsync($"{Base}/vendors/{otherCompany}/departments",
            new { orgId = empty2, expectedSheetVersion = latest["version"]!.GetValue<uint>() }, ct).Ok();
        await admin.DeleteAsync($"/api/v1/admin/departments/{empty2}", ct).Status(HttpStatusCode.BadRequest);
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM departments WHERE id = @empty2", new { empty2 }));
    }

    /// <summary>Each row of the first worksheet as its cell texts, by column index.</summary>
    private static async Task<List<Dictionary<int, string>>> FirstSheetRowsAsync(HttpResponseMessage response, CancellationToken ct) =>
        (await FirstSheetAsync(response, ct)).Rows;

    /// <summary>The first worksheet: each row as its cell texts by column index, and its merged ranges (such as "A5:A7").</summary>
    private static async Task<(List<Dictionary<int, string>> Rows, HashSet<string> Merges)> FirstSheetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(ct)));
        var xml = System.Xml.Linq.XDocument.Load(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        static int Column(string reference) => reference.TakeWhile(char.IsLetter).Aggregate(0, (n, c) => n * 26 + c - 'A' + 1) - 1;
        var rows = xml.Descendants(ns + "row").Select(row => row.Elements(ns + "c").ToDictionary(
            c => Column((string)c.Attribute("r")!), c => string.Concat(c.Descendants(ns + "t").Select(t => t.Value)))).ToList();
        return (rows, xml.Descendants(ns + "mergeCell").Select(m => (string)m.Attribute("ref")!).ToHashSet());
    }

    /// <summary>
    /// The sheet's columns as the import reads them back: the names row (sheet row 2) with the 姓名 | 联系方式 pair under a people
    /// column (sheet row 3) counted as one column. Starts holds each column's first Excel column.
    /// </summary>
    private static (string[] Headers, int[] Starts) ExportedColumns(List<Dictionary<int, string>> rows)
    {
        var (names, subtitles) = (rows[1], rows[2]);
        var width = names.Keys.Concat(subtitles.Keys).Max() + 1;
        var headers = new List<string>();
        var starts = new List<int>();
        for (var c = 0; c < width; c++)
        {
            headers.Add(names.GetValueOrDefault(c, ""));
            starts.Add(c);
            if (subtitles.GetValueOrDefault(c) == "姓名" && subtitles.GetValueOrDefault(c + 1) == "联系方式") c++;
        }
        while (headers[^1].Length == 0) { headers.RemoveAt(headers.Count - 1); starts.RemoveAt(starts.Count - 1); }
        return ([.. headers], [.. starts]);
    }

    private static string CellRef(int column, int row) => $"{(char)('A' + column)}{row}";

    [Fact(Timeout = 240_000)]
    public async Task ExportsWriteEveryCellAndThePortalCopyShowsTheVendorsProjectName()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "导出厂商", "vs_export", ct);
        var company = await host.CompanyIdOfAsync("vs_export", ct);
        var sheet = await EnsureDepartmentAsync(host, admin, company, "电控", ct);
        var department = sheet["departments"]![0]!;
        var departmentId = department["id"]!.GetValue<ulong>();
        var internalColumns = department["internalColumns"]!.AsArray();
        var vendorColumns = department["vendorColumns"]!.AsArray();
        ulong ColumnId(JsonArray columns, string name) => columns.Single(c => c!["name"]!.GetValue<string>() == name)!["id"]!.GetValue<ulong>();

        var row = (await admin.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows", new { project = "导出项目" }, ct).Ok())
            ["departments"]![0]!["rows"]![0]!;
        var rowId = row["id"]!.GetValue<ulong>();
        row = (await admin.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[]
            {
                new { rowId, columnId = ColumnId(internalColumns, "窗口"), expectedVersion = row["version"]!.GetValue<uint>(), text = Window },
                new { rowId, columnId = ColumnId(vendorColumns, "窗口"), expectedVersion = row["version"]!.GetValue<uint>(), text = "厂商窗口甲" },
            },
        }, ct).Ok())["departments"]![0]!["rows"]![0]!;
        await vendor.PutAsync("/api/v1/oem/contacts/vendor-projects", new
        {
            rows = new[] { new { rowId, expectedVersion = row["version"]!.GetValue<uint>() } }, vendorProject = "厂商叫法",
        }, ct).Ok();

        // Internal export: side titles, column names in the sheet's order, 姓名 | 联系方式 under every people column, the 表头说明
        // row, then the project as one block of Excel rows: one contact line per row, the other cells merged down the block.
        using var internalResponse = await admin.Http.GetAsync($"{Base}/vendors/{company}/export", ct);
        var (rows, merges) = await FirstSheetAsync(internalResponse, ct);
        var (headers, starts) = ExportedColumns(rows);
        string[] names = [.. internalColumns.Select(c => c!["name"]!.GetValue<string>()), "", .. vendorColumns.Select(c => c!["name"]!.GetValue<string>())];
        Assert.Equal(names, headers);
        int At(string name, bool vendorSide = false) => starts[vendorSide ? Array.IndexOf(names, name, internalColumns.Count + 1) : Array.IndexOf(names, name)];
        var (window, vendorWindow, project, vendorProject) = (At("窗口"), At("窗口", true), At("项目"), At("厂商项目名", true));
        Assert.Equal(("姓名", "联系方式"), (rows[2][window], rows[2][window + 1]));
        Assert.Equal(("姓名", "联系方式"), (rows[2][vendorWindow], rows[2][vendorWindow + 1]));
        Assert.Contains($"{CellRef(window, 2)}:{CellRef(window + 1, 2)}", merges);
        Assert.Contains($"{CellRef(project, 2)}:{CellRef(project, 3)}", merges);
        Assert.StartsWith("表头说明：", rows[3][0], StringComparison.Ordinal);

        // 曹士兰 has two contact lines and 钱七 none, so the block is three rows (sheet rows 5–7).
        Assert.Equal(7, rows.Count);
        var block = rows.Skip(4).ToArray();
        Assert.Equal("导出项目", block[0][project]);
        Assert.All(block.Skip(1), line => Assert.Equal("", line.GetValueOrDefault(project, "")));
        Assert.Equal(["曹士兰", "", "钱七"], block.Select(line => line.GetValueOrDefault(window, "")));
        Assert.Equal(["电话：15900000009", "邮箱：cao@example.invalid", ""], block.Select(line => line.GetValueOrDefault(window + 1, "")));
        Assert.Equal("厂商窗口甲", block[0][vendorWindow]);
        Assert.Equal("厂商叫法", block[0][vendorProject]);
        Assert.Contains($"{CellRef(project, 5)}:{CellRef(project, 7)}", merges);
        Assert.Contains($"{CellRef(window, 5)}:{CellRef(window, 6)}", merges);
        Assert.Contains($"{CellRef(vendorWindow, 5)}:{CellRef(vendorWindow, 7)}", merges);
        Assert.Contains($"{CellRef(vendorWindow + 1, 5)}:{CellRef(vendorWindow + 1, 7)}", merges);

        // The vendor's own copy names the project the vendor's way and still carries the people cells.
        using var portalResponse = await vendor.Http.GetAsync("/api/v1/oem/contacts/export", ct);
        var portalRows = await FirstSheetRowsAsync(portalResponse, ct);
        Assert.Equal("厂商叫法", portalRows[4][project]);
        Assert.Equal(("曹士兰", "电话：15900000009"), (portalRows[4][window], portalRows[4][window + 1]));
    }

    private const string Window = "曹士兰\n电话：15900000009\n邮箱：cao@example.invalid\n\n钱七";

    [Fact(Timeout = 240_000)]
    public async Task ADepartmentMemberImportsTheExportedSheetBackIntoTheirOwnDepartmentOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "回导厂商", "vs_roundtrip", ct);
        var company = await host.CompanyIdOfAsync("vs_roundtrip", ct);
        var control = await OrgDepartmentAsync(host, "电控", ct);
        await OrgDepartmentAsync(host, "采购", ct);
        await host.CreateInternalUserAsync("vs_rt_ctrl", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage", "outsource:contact_export"], control, ct);
        var member = await host.LoginInternalAsync("vs_rt_ctrl", "Manager#2026", ct);
        await EnsureDepartmentAsync(host, admin, company, "采购", ct);
        var sheet = await EnsureDepartmentAsync(host, member, company, "电控", ct);
        var department = sheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        await member.PostAsync($"{Base}/vendors/{company}/departments/{department["id"]!.GetValue<ulong>()}/rows", new { project = "旧项目" }, ct).Ok();

        // The columns exactly as the import reads the exported header rows back, minus the blank trailing cells a spreadsheet drops.
        using var export = await member.Http.GetAsync($"{Base}/vendors/{company}/export", ct);
        var headers = ExportedColumns(await FirstSheetRowsAsync(export, ct)).Headers;
        string[] Row(string project) => headers.Select((_, i) => i == 0 ? project : "").ToArray();
        object Sheet(string name, params string[] projects) => new
        {
            name, headers, headerNote = "说明", vendorHeaderNote = "", rows = projects.Select(Row).ToArray(),
        };
        object[] sheets = [Sheet("电控", "新项目一", "新项目二"), Sheet("采购", "越权项目")];

        var preview = await member.PostAsync($"{Base}/vendors/{company}/import/preview", new { sheets }, ct).Ok();
        Assert.Equal(["READY", "INVALID"], preview["rows"]!.AsArray().Select(r => r!["status"]!.GetValue<string>()));
        var imported = await member.PostAsync($"{Base}/vendors/{company}/import", new { sheets }, ct).Ok();
        Assert.Equal((2, 1), (imported["created"]!.GetValue<int>(), imported["failed"]!.GetValue<int>()));

        var after = await member.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        string[] Projects(string name)
        {
            var d = after["departments"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!;
            var project = d["internalColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "project")!["id"]!.GetValue<ulong>();
            return d["rows"]!.AsArray().Select(r => r!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == project)!["text"]!.GetValue<string>()).ToArray();
        }
        Assert.Equal(["新项目一", "新项目二"], Projects("电控"));
        Assert.Empty(Projects("采购"));
        Assert.Equal("说明", after["departments"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "电控")!["headerNote"]!.GetValue<string>());
    }
    [Fact(Timeout = 240_000)]
    public async Task DepartmentImportKeepsAnExistingDepartmentWhenACellIsInvalidAuditsAndRefusesDuplicateSheets()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "导入校验厂商", "vs_import_guard", ct);
        var company = await host.CompanyIdOfAsync("vs_import_guard", ct);
        await OrgDepartmentAsync(host, "电控", ct);
        var sheet = await EnsureDepartmentAsync(host, admin, company, "电控", ct);
        var department = sheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        await admin.PostAsync($"{Base}/vendors/{company}/departments/{department["id"]!.GetValue<ulong>()}/rows", new { project = "保留项目" }, ct).Ok();

        using var export = await admin.Http.GetAsync($"{Base}/vendors/{company}/export", ct);
        var headers = ExportedColumns(await FirstSheetRowsAsync(export, ct)).Headers;
        string[] Row(string project, string handoff = "") => headers.Select((_, i) => i == 0 ? project : i == 4 ? handoff : "").ToArray();
        object Sheet(string name, params string[][] rows) => new { name, headers, headerNote = "", vendorHeaderNote = "", rows };

        // One oversized cell rejects its whole department; the rows already there stay.
        var tooLong = new string('长', OutsourceContactService.MaximumHandoffLength + 1);
        var rejected = await admin.PostAsync($"{Base}/vendors/{company}/import",
            new { sheets = new[] { Sheet("电控", Row("新项目"), Row("另一个", tooLong)) } }, ct).Ok();
        Assert.Equal((0, 1), (rejected["created"]!.GetValue<int>(), rejected["failed"]!.GetValue<int>()));
        var kept = await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        var keptDepartment = kept["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == "电控")!;
        var projectColumn = keptDepartment["internalColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "project")!["id"]!.GetValue<ulong>();
        Assert.Equal("保留项目", keptDepartment["rows"]![0]!["cells"]!.AsArray().Single(c => c!["columnId"]!.GetValue<ulong>() == projectColumn)!["text"]!.GetValue<string>());

        // The same department twice in one file is ambiguous, and too many rows are refused up front.
        await admin.PostAsync($"{Base}/vendors/{company}/import/preview",
            new { sheets = new[] { Sheet("电控", Row("甲")), Sheet("电控", Row("乙")) } }, ct).Status(HttpStatusCode.BadRequest);
        var many = Enumerable.Range(0, OutsourceContactService.MaximumImportRows + 1).Select(i => Row($"项目{i}")).ToArray();
        await admin.PostAsync($"{Base}/vendors/{company}/import", new { sheets = new[] { Sheet("电控", many) } }, ct).Status(HttpStatusCode.BadRequest);

        // A good import is audited with its outcome.
        var ok = await admin.PostAsync($"{Base}/vendors/{company}/import", new { sheets = new[] { Sheet("电控", Row("新项目")) } }, ct).Ok();
        Assert.Equal(1, ok["created"]!.GetValue<int>());
        await using var conn = await host.OpenAsync(ct);
        var detail = await conn.ExecuteScalarAsync<string>(
            "SELECT detail FROM audit_logs WHERE action = 'OUTSOURCE_CONTACT_SHEET' AND target_id = @company ORDER BY id DESC LIMIT 1", new { company });
        Assert.Contains("IMPORT", detail, StringComparison.Ordinal);
        Assert.Contains("电控", detail, StringComparison.Ordinal);
    }
}
