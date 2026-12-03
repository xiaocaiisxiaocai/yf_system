using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

/// <summary>Per-vendor contact sheets: permissions, free rows, people references, 串接工作 copy, portal isolation.</summary>
public sealed class OutsourceVendorContactSheetTests
{
    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string Json(JsonNode node) => node.ToJsonString(Unescaped);
    private const string Base = "/api/v1/outsource/contacts";

    [Fact(Timeout = 240_000)]
    public async Task SheetsAreIsolatedPerVendorAndEnforceSlotAndPermissionRules()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendorA = await host.CreateVendorAsync(admin, "联络厂商A", "vs_va", ct);
        var vendorB = await host.CreateVendorAsync(admin, "联络厂商B", "vs_vb", ct);
        var companyA = await host.CompanyIdOfAsync("vs_va", ct);
        var companyB = await host.CompanyIdOfAsync("vs_vb", ct);

        await host.CreateInternalUserAsync("vs_reader", "Reader#2026", ["outsource"], null, ct);
        await host.CreateInternalUserAsync("vs_mgr", "Manager#2026", ["outsource", "outsource:contact_manage"], null, ct);
        var reader = await host.LoginInternalAsync("vs_reader", "Reader#2026", ct);
        var manager = await host.LoginInternalAsync("vs_mgr", "Manager#2026", ct);

        // Fresh vendors start with an empty sheet; a missing vendor is 404.
        var empty = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Empty(empty["rows"]!.AsArray());
        Assert.False(empty["canManage"]!.GetValue<bool>());
        await reader.GetAsync($"{Base}/vendors/999999/sheet", ct).Status(HttpStatusCode.NotFound);

        // People master: internal person, a department without a fixed contact (no phone), a vendor-A person.
        var win = await manager.PostAsync($"{Base}/people", new { scopeType = "INTERNAL", name = "窗口甲", phone = "13800000001", wechat = "wx_a" }, ct).Ok();
        var dept = await manager.PostAsync($"{Base}/people", new { scopeType = "INTERNAL", kind = "DEPARTMENT", name = "电控课", phone = "" }, ct).Ok();
        var vPerson = await manager.PostAsync($"{Base}/people", new { scopeType = "VENDOR", vendorId = companyA, name = "厂商A窗口", phone = "13900000001" }, ct).Ok();
        var vPersonB = await manager.PostAsync($"{Base}/people", new { scopeType = "VENDOR", vendorId = companyB, name = "厂商B窗口", phone = "13900000002" }, ct).Ok();
        await manager.PostAsync($"{Base}/people", new { scopeType = "INTERNAL", name = "无电话人员", phone = "" }, ct).Status(HttpStatusCode.BadRequest);
        await manager.PostAsync($"{Base}/people", new { scopeType = "INTERNAL", name = "窗口甲", phone = "13800000099" }, ct).Status(HttpStatusCode.Conflict);

        // Readers cannot write.
        await reader.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "X" }, ct).Status(HttpStatusCode.Forbidden);
        await reader.PutAsync($"{Base}/vendors/{companyA}/handoff", new { handoffText = "x" }, ct).Status(HttpStatusCode.Forbidden);

        // Create rows; slot side rules.
        var row = await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new
        {
            project = "电控项目", groupChat = "A群", remark = "备注", internalNote = "内部",
            internalWindow = new[] { win.Id() }, internalManager = new[] { dept.Id() }, vendorWindow = new[] { vPerson.Id() },
        }, ct).Ok();
        await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "错", vendorWindow = new[] { vPersonB.Id() } }, ct).Status(HttpStatusCode.BadRequest);
        await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "错", internalWindow = new[] { vPerson.Id() } }, ct).Status(HttpStatusCode.BadRequest);
        await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "" }, ct).Status(HttpStatusCode.BadRequest);

        // Edit with optimistic version; stale version conflicts.
        var version = row["version"]!.GetValue<uint>();
        var edited = await manager.PutAsync($"{Base}/vendors/{companyA}/rows/{row.Id()}", new
        {
            project = "电控项目2", groupChat = "A群", remark = "备注", internalNote = "内部",
            internalWindow = new[] { win.Id() }, internalManager = new[] { dept.Id() }, vendorWindow = new[] { vPerson.Id() }, expectedVersion = version,
        }, ct).Ok();
        Assert.Equal("电控项目2", edited["project"]!.GetValue<string>());
        await manager.PutAsync($"{Base}/vendors/{companyA}/rows/{row.Id()}", new { project = "旧", expectedVersion = version }, ct).Status(HttpStatusCode.Conflict);
        // A row of another vendor is not reachable through this vendor's route.
        await manager.PutAsync($"{Base}/vendors/{companyB}/rows/{row.Id()}", new { project = "越权", expectedVersion = edited["version"]!.GetValue<uint>() }, ct).Status(HttpStatusCode.NotFound);

        // Person edits propagate (reference, not copy); references list where it is used.
        await manager.PutAsync($"{Base}/people/{win.Id()}", new { scopeType = "INTERNAL", name = "窗口甲", phone = "13811110000" }, ct).Ok();
        var sheet = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Equal("13811110000", sheet["rows"]![0]!["internalWindow"]![0]!["phone"]!.GetValue<string>());
        var refs = await manager.GetAsync($"{Base}/people/{dept.Id()}/references", ct).Ok();
        Assert.Single(refs.AsArray());
        Assert.Equal("INTERNAL_MANAGER", refs[0]!["slot"]!.GetValue<string>());

        // 串接工作 is per vendor and can be copied to another vendor together with the internal side of the rows.
        var handoff = await manager.PutAsync($"{Base}/vendors/{companyA}/handoff", new { handoffText = "1.先对图\n2.再试做" }, ct).Ok();
        Assert.Equal("1.先对图\n2.再试做", handoff["handoffText"]!.GetValue<string>());
        await manager.PostAsync($"{Base}/vendors/{companyA}/copy", new { sourceVendorId = companyA }, ct).Status(HttpStatusCode.BadRequest);
        var copied = await manager.PostAsync($"{Base}/vendors/{companyB}/copy", new { sourceVendorId = companyA, includeRows = true, includeHandoff = true }, ct).Ok();
        Assert.Equal("1.先对图\n2.再试做", copied["handoffText"]!.GetValue<string>());
        var copiedRow = Assert.Single(copied["rows"]!.AsArray())!;
        Assert.Equal("电控项目2", copiedRow["project"]!.GetValue<string>());
        Assert.Single(copiedRow["internalWindow"]!.AsArray());
        Assert.Empty(copiedRow["vendorWindow"]!.AsArray());
        Assert.Equal("", copiedRow["remark"]!.GetValue<string>());
        // Editing B's copy leaves A untouched, and a department is referenced from both vendors.
        await manager.PutAsync($"{Base}/vendors/{companyB}/handoff", new { handoffText = "B 专用" }, ct).Ok();
        var sheetA = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Equal("1.先对图\n2.再试做", sheetA["handoffText"]!.GetValue<string>());
        Assert.Equal(2, (await manager.GetAsync($"{Base}/people/{dept.Id()}/references", ct).Ok()).AsArray().Count);

        // Duplicate / reorder / delete.
        var dup = await manager.PostAsync($"{Base}/vendors/{companyA}/rows/{row.Id()}/duplicate", new { }, ct).Ok();
        var ids = new[] { dup.Id(), row.Id() };
        await manager.PutAsync($"{Base}/vendors/{companyA}/rows/order", new { rowIds = ids }, ct).Ok();
        await manager.PutAsync($"{Base}/vendors/{companyA}/rows/order", new { rowIds = new[] { row.Id() } }, ct).Status(HttpStatusCode.Conflict);
        var ordered = await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok();
        Assert.Equal(dup.Id(), ordered["rows"]![0]!.Id());
        await manager.DeleteAsync($"{Base}/vendors/{companyA}/rows/{dup.Id()}?expectedVersion={dup["version"]!.GetValue<uint>() + 5}", ct).Status(HttpStatusCode.Conflict);
        await manager.DeleteAsync($"{Base}/vendors/{companyA}/rows/{dup.Id()}?expectedVersion={dup["version"]!.GetValue<uint>()}", ct).Ok();

        // Disabled people cannot be newly added; handover moves references to a successor.
        var successor = await manager.PostAsync($"{Base}/people", new { scopeType = "INTERNAL", name = "窗口乙", phone = "13800000003" }, ct).Ok();
        await manager.PostAsync($"{Base}/people/{win.Id()}/handover", new { targetPersonId = successor.Id() }, ct).Ok();
        Assert.Equal("窗口乙", (await reader.GetAsync($"{Base}/vendors/{companyA}/sheet", ct).Ok())["rows"]![0]!["internalWindow"]![0]!["name"]!.GetValue<string>());
        await manager.PutAsync($"{Base}/people/{successor.Id()}/status", new { status = "DISABLED" }, ct).Ok();
        await manager.PostAsync($"{Base}/vendors/{companyA}/rows", new { project = "新", internalWindow = new[] { successor.Id() } }, ct).Status(HttpStatusCode.BadRequest);

        // Excel export works for readers.
        using var export = await reader.Http.GetAsync($"{Base}/vendors/{companyA}/export", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);

        // Vendor portal: own sheet only, active people only, no internal ids/notes.
        var portalA = await vendorA.GetAsync("/api/v1/oem/contacts", ct).Ok();
        var portalJson = Json(portalA);
        Assert.Equal("1.先对图\n2.再试做", portalA["handoffText"]!.GetValue<string>());
        Assert.Single(portalA["rows"]!.AsArray());
        Assert.DoesNotContain("窗口乙", portalJson, StringComparison.Ordinal);      // disabled successor hidden
        Assert.DoesNotContain("内部", portalJson, StringComparison.Ordinal);        // internal note never exposed
        Assert.DoesNotContain("employeeNo", portalJson, StringComparison.Ordinal);
        Assert.DoesNotContain("B 专用", portalJson, StringComparison.Ordinal);
        var portalB = await vendorB.GetAsync("/api/v1/oem/contacts", ct).Ok();
        Assert.Equal("B 专用", portalB["handoffText"]!.GetValue<string>());
        Assert.DoesNotContain("厂商A窗口", Json(portalB), StringComparison.Ordinal);
        await admin.GetAsync("/api/v1/oem/contacts", ct).Status(HttpStatusCode.Forbidden);
        using var vendorExport = await vendorA.Http.GetAsync("/api/v1/oem/contacts/export", ct);
        Assert.Equal(HttpStatusCode.OK, vendorExport.StatusCode);
    }

    [Fact]
    public void PeopleTextParsesTheExportedCellFormat()
    {
        var people = Yf.Api.Modules.Outsource.OutsourceContactService.ParsePeopleText(
            "王小明\n电话：13800000001\n微信：wx_a\n\n电控课\n\n李大华\r\n电话:13800000002\r\n邮箱：li@example.com");
        Assert.Equal(["王小明", "电控课", "李大华"], people.Select(p => p.Name));
        Assert.Equal("13800000001", people[0].Phone);
        Assert.Equal("wx_a", people[0].Wechat);
        Assert.Equal("", people[1].Phone);
        Assert.Equal("li@example.com", people[2].Email);
        Assert.Empty(Yf.Api.Modules.Outsource.OutsourceContactService.ParsePeopleText("  \n "));
        Assert.Throws<Yf.Api.Infrastructure.ApiException>(() => Yf.Api.Modules.Outsource.OutsourceContactService.ParsePeopleText("王小明\n随便写的一行"));
    }

    [Fact]
    public void PeopleTextAcceptsCellsPastedStraightFromExcel()
    {
        var people = Yf.Api.Modules.Outsource.OutsourceContactService.ParsePeopleText(
            "黄玉兰\t电话：15928334696\n\t邮箱：yulan@example.com\n\t微信：\n李飞\t电话：1832784327\n\t邮箱：\n\t微信：");
        Assert.Equal(["黄玉兰", "李飞"], people.Select(p => p.Name));
        Assert.Equal("15928334696", people[0].Phone);
        Assert.Equal("yulan@example.com", people[0].Email);
        Assert.Equal("1832784327", people[1].Phone);
        Assert.Null(people[1].Email);
    }

    [Fact(Timeout = 240_000)]
    public async Task ExcelImportPlansReusesAndCreatesPeopleAndIsPermissionChecked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "导入厂商", "vi_v", ct);
        var company = await host.CompanyIdOfAsync("vi_v", ct);
        await host.CreateInternalUserAsync("vi_reader", "Reader#2026", ["outsource"], null, ct);
        await host.CreateInternalUserAsync("vi_mgr", "Manager#2026", ["outsource", "outsource:contact_manage"], null, ct);
        var reader = await host.LoginInternalAsync("vi_reader", "Reader#2026", ct);
        var manager = await host.LoginInternalAsync("vi_mgr", "Manager#2026", ct);
        await manager.PostAsync($"{Base}/people", new { scopeType = "INTERNAL", name = "窗口甲", phone = "13800000001" }, ct).Ok();

        var rows = new object[]
        {
            new { rowNumber = 3, project = "机台A", internalWindow = "窗口甲\n电话：13800000009\n\n新人乙\n电话：13800000002", internalManager = "电控课",
                  groupChat = "A群", remark = "备注", internalNote = "内部", vendorWindow = "厂商联络\n电话：13900000001" },
            new { rowNumber = 4, project = "", internalWindow = "窗口甲" },
            new { rowNumber = 5, project = "机台B", internalWindow = "随便写的一行\n无法识别" },
            new { rowNumber = 6, project = "机台C", internalWindow = "新人乙\n电话：13800000002" },
        };
        var request = new { rows, handoffText = "1.先对图\n2.再试做", replaceRows = false };

        await reader.PostAsync($"{Base}/vendors/{company}/import/preview", request, ct).Status(HttpStatusCode.Forbidden);
        await reader.PostAsync($"{Base}/vendors/{company}/import", request, ct).Status(HttpStatusCode.Forbidden);
        await manager.PostAsync($"{Base}/vendors/999999/import/preview", request, ct).Status(HttpStatusCode.NotFound);
        await manager.PostAsync($"{Base}/vendors/{company}/import/preview", new { rows = new object[0] }, ct).Status(HttpStatusCode.BadRequest);

        var preview = await manager.PostAsync($"{Base}/vendors/{company}/import/preview", request, ct).Ok();
        Assert.Equal(2, preview["ready"]!.GetValue<int>());
        Assert.Equal(2, preview["invalid"]!.GetValue<int>());
        var first = preview["rows"]![0]!;
        Assert.Equal("READY", first["status"]!.GetValue<string>());
        Assert.Contains("新人乙", first["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("窗口甲", first["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("沿用现有资料", first["message"]!.GetValue<string>(), StringComparison.Ordinal);
        // Preview writes nothing.
        Assert.Empty((await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok())["rows"]!.AsArray());

        var result = await manager.PostAsync($"{Base}/vendors/{company}/import", request, ct).Ok();
        Assert.Equal(2, result["created"]!.GetValue<int>());
        Assert.Equal(2, result["failed"]!.GetValue<int>());
        var sheet = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("1.先对图\n2.再试做", sheet["handoffText"]!.GetValue<string>());
        var imported = sheet["rows"]!.AsArray();
        Assert.Equal(2, imported.Count);
        var a = imported[0]!;
        Assert.Equal("机台A", a["project"]!.GetValue<string>());
        Assert.Equal("内部", a["internalNote"]!.GetValue<string>());
        // The existing person is referenced with its stored phone; the new person and the phone-less department are created once.
        Assert.Equal(["窗口甲", "新人乙"], a["internalWindow"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal("13800000001", a["internalWindow"]![0]!["phone"]!.GetValue<string>());
        Assert.Equal("DEPARTMENT", a["internalManager"]![0]!["kind"]!.GetValue<string>());
        Assert.Equal("厂商联络", a["vendorWindow"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(a["internalWindow"]![1]!["personId"]!.GetValue<ulong>(), imported[1]!["internalWindow"]![0]!["personId"]!.GetValue<ulong>());

        // Replacing swaps the rows but keeps the people.
        var replace = await manager.PostAsync($"{Base}/vendors/{company}/import",
            new { rows = new object[] { new { rowNumber = 3, project = "唯一行", internalWindow = "新人乙" } }, replaceRows = true }, ct).Ok();
        Assert.Equal(1, replace["created"]!.GetValue<int>());
        var after = await reader.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.Equal("唯一行", Assert.Single(after["rows"]!.AsArray())!["project"]!.GetValue<string>());
        Assert.Equal("1.先对图\n2.再试做", after["handoffText"]!.GetValue<string>());
    }

    [Fact(Timeout = 240_000)]
    public async Task SpreadsheetEditsSaveCellsMergeCellsAndKeepTheHeaderNote()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "表格厂商", "vc_v", ct);
        var company = await host.CompanyIdOfAsync("vc_v", ct);
        await host.CreateInternalUserAsync("vc_reader", "Reader#2026", ["outsource"], null, ct);
        await host.CreateInternalUserAsync("vc_mgr", "Manager#2026", ["outsource", "outsource:contact_manage"], null, ct);
        var reader = await host.LoginInternalAsync("vc_reader", "Reader#2026", ct);
        var manager = await host.LoginInternalAsync("vc_mgr", "Manager#2026", ct);
        var r1 = await manager.PostAsync($"{Base}/vendors/{company}/rows", new { project = "甲" }, ct).Ok();
        var r2 = await manager.PostAsync($"{Base}/vendors/{company}/rows", new { project = "乙" }, ct).Ok();

        // 表头说明 is one text for the sheet; only managers write it.
        await reader.PutAsync($"{Base}/vendors/{company}/header-note", new { headerNote = "x" }, ct).Status(HttpStatusCode.Forbidden);
        var noted = await manager.PutAsync($"{Base}/vendors/{company}/header-note", new { headerNote = "网址：http://example.invalid\n部门主管：周" }, ct).Ok();
        Assert.Equal("网址：http://example.invalid\n部门主管：周", noted["headerNote"]!.GetValue<string>());
        Assert.Equal("", noted["handoffText"]!.GetValue<string>());

        object Edit(JsonNode row, string field, string? text = null, ulong[]? ids = null, bool? merge = null) =>
            new { rowId = row.Id(), expectedVersion = row["version"]!.GetValue<uint>(), field, text, personIds = ids, merge };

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

        // People cells take the exported text: names are matched, new people created, and a cell that spells out other contact
        // data updates the shared profile. Another person's phone is refused.
        sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[]
            {
                Edit(r1, "internalWindow", "新人\n电话：13800000100"),
                Edit(r1, "vendorWindow", "厂商人\n电话：13900000100"),
            },
        }, ct).Ok();
        rows = sheet["rows"]!.AsArray();
        r1 = rows[0]!;
        var person = r1["internalWindow"]![0]!;
        Assert.Equal("新人", person["name"]!.GetValue<string>());
        Assert.Equal("VENDOR", r1["vendorWindow"]![0]!["scopeType"]!.GetValue<string>());
        sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells",
            new { edits = new[] { Edit(rows[1]!, "internalWindow", "新人\n电话：13800000100\n邮箱：n@example.com") } }, ct).Ok();
        rows = sheet["rows"]!.AsArray();
        Assert.Equal(person["personId"]!.GetValue<ulong>(), rows[1]!["internalWindow"]![0]!["personId"]!.GetValue<ulong>());
        Assert.Equal("n@example.com", rows[0]!["internalWindow"]![0]!["email"]!.GetValue<string>());
        await manager.PostAsync($"{Base}/vendors/{company}/cells",
            new { edits = new[] { Edit(rows[1]!, "internalManager", "另一人\n电话：13800000100") } }, ct).Status(HttpStatusCode.BadRequest);

        // Merging people cells fills the lower cell with the same people and marks it merged; clearing the mark unmerges.
        sheet = await manager.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { Edit(rows[1]!, "internalWindow", ids: [person["personId"]!.GetValue<ulong>()], merge: true) },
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
}
