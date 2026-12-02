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
}
