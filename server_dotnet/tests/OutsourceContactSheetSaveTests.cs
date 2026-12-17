using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

/// <summary>编辑 → 保存: one save replays every change of an editing session in one transaction, or writes nothing.</summary>
public sealed class OutsourceContactSheetSaveTests
{
    private const string Base = "/api/v1/outsource/contacts";

    private static JsonNode Department(JsonNode sheet, string name) =>
        sheet["departments"]!.AsArray().Single(d => d!["name"]!.GetValue<string>() == name)!;

    private static ulong ColumnId(JsonNode department, string side, string name) =>
        department[side]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!.Id();

    private static JsonNode Row(JsonNode department, string project)
    {
        var projectColumn = department["internalColumns"]!.AsArray().Single(c => c!["kind"]!.GetValue<string>() == "project")!.Id();
        return department["rows"]!.AsArray().Single(r => Text(r!, projectColumn) == project)!;
    }

    private static string Text(JsonNode row, ulong columnId) =>
        row["cells"]!.AsArray().SingleOrDefault(c => c!["columnId"]!.GetValue<ulong>() == columnId)?["text"]!.GetValue<string>() ?? "";

    private static object Version(JsonNode node) => new { id = node.Id(), version = node["version"]!.GetValue<uint>() };

    [Fact(Timeout = 240_000)]
    public async Task OneSaveAppliesEveryKindOfChangeInOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "保存厂商", "vs_save_all", ct);
        var company = await host.CompanyIdOfAsync("vs_save_all", ct);
        var mechanismOrg = await OutsourceVendorContactSheetTests.OrgDepartmentAsync(host, "机构", ct);
        await OutsourceVendorContactSheetTests.EnsureDepartmentAsync(host, admin, company, "电控", ct);
        var departmentId = Department(await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "电控").Id();
        await admin.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows", new { project = "BOM" }, ct).Ok();
        var sheet = await admin.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows", new { project = "旧行" }, ct).Ok();
        var electrical = Department(sheet, "电控");
        var bom = Row(electrical, "BOM");
        var old = Row(electrical, "旧行");
        var window = ColumnId(electrical, "internalColumns", "窗口");
        var chat = ColumnId(electrical, "internalColumns", "群聊名");

        long[] mechanismColumns = [-10, -11, -12, -13, -14, -15, -16, -17, -18]; // the standard columns, in their order
        var saved = await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            expectedSheetVersion = sheet["version"]!.GetValue<uint>(),
            departments = new[] { Version(electrical) },
            rows = new[] { Version(bom), Version(old) },
            operations = new object[]
            {
                new { kind = "addRow", departmentId = (long)departmentId, newId = -1L, project = "PLC" },
                new { kind = "addColumn", departmentId = (long)departmentId, side = "INTERNAL", newId = -2L },
                new { kind = "renameColumn", columnId = -2L, name = "值班窗口" },
                new
                {
                    kind = "cells",
                    cells = new object[]
                    {
                        new { rowId = -1L, columnId = (long)window, text = "张三\n电话：13800000000" },
                        new { rowId = (long)bom.Id(), columnId = -2L, text = "李四" },
                        new { rowId = (long)bom.Id(), columnId = (long)chat, text = "BOM 群" },
                    },
                },
                new { kind = "deleteRow", rowId = (long)old.Id() },
                new
                {
                    kind = "updateDepartment", departmentId = (long)departmentId,
                    internalTitle = "迅得电控窗口", vendorTitle = "保存厂商窗口", headerNote = "部门主管：周", vendorHeaderNote = "",
                },
                new { kind = "addDepartment", orgId = mechanismOrg, newId = -3L, newColumnIds = mechanismColumns },
                new { kind = "addRow", departmentId = -3L, newId = -4L, project = "机构项目" },
                new { kind = "cells", cells = new[] { new { rowId = -4L, columnId = -11L, text = "王五" } } },
                new { kind = "orderDepartments", order = new[] { -3L, (long)departmentId } },
            },
        }, ct).Ok();

        Assert.Equal(["机构", "电控"], saved["departments"]!.AsArray().Select(d => d!["name"]!.GetValue<string>()).ToArray());
        var after = Department(saved, "电控");
        Assert.Equal("部门主管：周", after["headerNote"]!.GetValue<string>());
        Assert.Equal("迅得电控窗口", after["internalTitle"]!.GetValue<string>());
        var duty = ColumnId(after, "internalColumns", "值班窗口");
        Assert.Equal(["BOM", "PLC"], after["rows"]!.AsArray().Select(r => Text(r!, ColumnId(after, "internalColumns", "项目"))).ToArray());
        Assert.Equal("李四", Text(Row(after, "BOM"), duty));
        Assert.Equal("BOM 群", Text(Row(after, "BOM"), chat));
        Assert.Equal("张三\n电话：13800000000", Text(Row(after, "PLC"), window));
        var mechanism = Department(saved, "机构");
        Assert.Equal("王五", Text(Row(mechanism, "机构项目"), ColumnId(mechanism, "internalColumns", "窗口")));

        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_vendor_contact_rows WHERE id = @id", new { id = old.Id() }));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_contact_cells WHERE row_id = @id", new { id = old.Id() }));
            // Every step is audited by the same rules as the single-change endpoints.
            var columnAudit = await conn.ExecuteScalarAsync<string>(
                "SELECT detail FROM audit_logs WHERE action = 'OUTSOURCE_CONTACT_COLUMN' AND target_id = @company ORDER BY id DESC LIMIT 1", new { company });
            Assert.Contains("rename", columnAudit, StringComparison.Ordinal);
            Assert.Contains("值班窗口", columnAudit, StringComparison.Ordinal);
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM audit_logs WHERE action = 'OUTSOURCE_CONTACT_ROW_EDIT' AND target_id = @id AND detail LIKE '%DELETE%'", new { id = old.Id() }));
        }

        // Within one save: cells edited and then their column deleted, a row added and then its department deleted. A department
        // with rows is deleted without a second confirmation: the page asked before saving.
        var bomAfter = Row(after, "BOM");
        var removed = await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            departments = new[] { Version(mechanism), Version(after) },
            rows = new[] { Version(bomAfter) },
            operations = new object[]
            {
                new { kind = "cells", cells = new[] { new { rowId = (long)bomAfter.Id(), columnId = (long)duty, text = "临时" } } },
                new { kind = "deleteColumn", columnId = (long)duty },
                new { kind = "addRow", departmentId = (long)mechanism.Id(), newId = -1L, project = "临时行" },
                new { kind = "deleteDepartment", departmentId = (long)mechanism.Id() },
            },
        }, ct).Ok();
        Assert.Equal(["电控"], removed["departments"]!.AsArray().Select(d => d!["name"]!.GetValue<string>()).ToArray());
        Assert.DoesNotContain(Department(removed, "电控")["internalColumns"]!.AsArray(), c => c!.Id() == duty);
        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_contact_cells WHERE column_id = @duty", new { duty }));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM outsource_vendor_contact_rows WHERE department_id = @id", new { id = mechanism.Id() }));
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task ASaveThatFailsAnywhereWritesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "回滚厂商", "vs_save_rollback", ct);
        var company = await host.CompanyIdOfAsync("vs_save_rollback", ct);
        await OutsourceVendorContactSheetTests.EnsureDepartmentAsync(host, admin, company, "电控", ct);
        var departmentId = Department(await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "电控").Id();
        var sheet = await admin.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows", new { project = "BOM" }, ct).Ok();
        var electrical = Department(sheet, "电控");
        var bom = Row(electrical, "BOM");
        var project = ColumnId(electrical, "internalColumns", "项目");
        var window = ColumnId(electrical, "internalColumns", "窗口");

        async Task AssertUnchangedAsync()
        {
            var now = Department(await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "电控");
            Assert.Equal(["BOM"], now["rows"]!.AsArray().Select(r => Text(r!, project)).ToArray());
            Assert.Equal("", Text(now["rows"]![0]!, window));
            Assert.Equal(electrical["internalColumns"]!.AsArray().Count, now["internalColumns"]!.AsArray().Count);
        }

        // A later step is invalid (the project name is cleared): the rows and columns added before it are rolled back too.
        await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            departments = new[] { Version(electrical) },
            rows = new[] { Version(bom) },
            operations = new object[]
            {
                new { kind = "addRow", departmentId = (long)departmentId, newId = -1L, project = "PLC" },
                new { kind = "addColumn", departmentId = (long)departmentId, side = "INTERNAL", newId = -2L },
                new { kind = "cells", cells = new[] { new { rowId = (long)bom.Id(), columnId = (long)window, text = "张三" } } },
                new { kind = "cells", cells = new[] { new { rowId = (long)bom.Id(), columnId = (long)project, text = "" } } },
            },
        }, ct).Status(HttpStatusCode.BadRequest);
        await AssertUnchangedAsync();

        // Someone else changed the row since the page started editing: 409/40903, nothing written.
        var changed = await admin.PostAsync($"{Base}/vendors/{company}/cells", new
        {
            edits = new[] { new { rowId = bom.Id(), columnId = window, expectedVersion = bom["version"]!.GetValue<uint>(), text = "别人" } },
        }, ct).Ok();
        await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            rows = new[] { Version(bom) },
            operations = new object[]
            {
                new { kind = "addRow", departmentId = (long)departmentId, newId = -1L, project = "PLC" },
                new { kind = "cells", cells = new[] { new { rowId = (long)bom.Id(), columnId = (long)window, text = "我的" } } },
            },
        }, ct).Status(HttpStatusCode.Conflict, 40903);
        var latest = Department(changed, "电控");
        Assert.Equal(["BOM"], (await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok())["departments"]![0]!["rows"]!.AsArray()
            .Select(r => Text(r!, project)).ToArray());

        // A changed row or department must come with its starting version, and a step may not use what an earlier step deleted.
        await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            operations = new object[] { new { kind = "cells", cells = new[] { new { rowId = (long)bom.Id(), columnId = (long)window, text = "无版本" } } } },
        }, ct).Status(HttpStatusCode.BadRequest);
        await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            operations = new object[] { new { kind = "renameColumn", columnId = (long)window, name = "无版本" } },
        }, ct).Status(HttpStatusCode.BadRequest);
        await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            rows = new[] { Version(Row(latest, "BOM")) },
            operations = new object[]
            {
                new { kind = "deleteRow", rowId = (long)bom.Id() },
                new { kind = "cells", cells = new[] { new { rowId = (long)bom.Id(), columnId = (long)window, text = "已删" } } },
            },
        }, ct).Status(HttpStatusCode.BadRequest);
        await admin.PostAsync($"{Base}/vendors/{company}/save", new
        {
            operations = new object[] { new { kind = "addRow", departmentId = (long)departmentId, newId = 5L, project = "正数编号" } },
        }, ct).Status(HttpStatusCode.BadRequest);
        await admin.PostAsync($"{Base}/vendors/{company}/save", new { operations = Array.Empty<object>() }, ct).Status(HttpStatusCode.BadRequest);
        var final = Department(await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "电控");
        Assert.Equal(["BOM"], final["rows"]!.AsArray().Select(r => Text(r!, project)).ToArray());
        Assert.Equal("别人", Text(final["rows"]![0]!, window));
    }

    [Fact(Timeout = 240_000)]
    public async Task AMemberSavesOnlyTheirOwnDepartment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "成员保存厂商", "vs_save_scope", ct);
        var company = await host.CompanyIdOfAsync("vs_save_scope", ct);
        var control = await OutsourceVendorContactSheetTests.OrgDepartmentAsync(host, "电控", ct);
        await OutsourceVendorContactSheetTests.OrgDepartmentAsync(host, "采购", ct);
        await host.CreateInternalUserAsync("vs_save_ctrl", "Manager#2026", ["outsource:contact_view", "outsource:contact_manage"], control, ct);
        var member = await host.LoginInternalAsync("vs_save_ctrl", "Manager#2026", ct);
        await OutsourceVendorContactSheetTests.EnsureDepartmentAsync(host, admin, company, "电控", ct);
        var sheet = await OutsourceVendorContactSheetTests.EnsureDepartmentAsync(host, admin, company, "采购", ct);
        var own = Department(sheet, "电控");
        var other = Department(sheet, "采购");

        // The step on the other department is refused, and the step on the member's own department before it is rolled back.
        await member.PostAsync($"{Base}/vendors/{company}/save", new
        {
            operations = new object[]
            {
                new { kind = "addRow", departmentId = (long)own.Id(), newId = -1L, project = "自己的" },
                new { kind = "addRow", departmentId = (long)other.Id(), newId = -2L, project = "越权" },
            },
        }, ct).Status(HttpStatusCode.Forbidden);
        var unchanged = await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok();
        Assert.All(unchanged["departments"]!.AsArray(), d => Assert.Empty(d!["rows"]!.AsArray()));

        var saved = await member.PostAsync($"{Base}/vendors/{company}/save", new
        {
            operations = new object[] { new { kind = "addRow", departmentId = (long)own.Id(), newId = -1L, project = "自己的" } },
        }, ct).Ok();
        Assert.Single(Department(saved, "电控")["rows"]!.AsArray());

        // Without the manage permission nothing can be saved.
        await host.CreateInternalUserAsync("vs_save_read", "Manager#2026", ["outsource:contact_view"], control, ct);
        var reader = await host.LoginInternalAsync("vs_save_read", "Manager#2026", ct);
        await reader.PostAsync($"{Base}/vendors/{company}/save", new
        {
            operations = new object[] { new { kind = "addRow", departmentId = (long)own.Id(), newId = -1L, project = "只读" } },
        }, ct).Status(HttpStatusCode.Forbidden);
    }

    [Fact(Timeout = 240_000)]
    public async Task DeletingADepartmentRowRemovesItsCells()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await host.CreateVendorAsync(admin, "删行厂商", "vs_save_delete", ct);
        var company = await host.CompanyIdOfAsync("vs_save_delete", ct);
        await OutsourceVendorContactSheetTests.EnsureDepartmentAsync(host, admin, company, "电控", ct);
        var departmentId = Department(await admin.GetAsync($"{Base}/vendors/{company}/sheet", ct).Ok(), "电控").Id();
        var sheet = await admin.PostAsync($"{Base}/vendors/{company}/departments/{departmentId}/rows", new { project = "BOM" }, ct).Ok();
        var row = Row(Department(sheet, "电控"), "BOM");

        // The row owns one cell per column; the single-row endpoint used to fail on them.
        await admin.DeleteAsync($"{Base}/vendors/{company}/rows/{row.Id()}?expectedVersion={row["version"]!.GetValue<uint>()}", ct).Ok();
        await using var conn = await host.OpenAsync(ct);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_contact_cells WHERE row_id = @id", new { id = row.Id() }));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_vendor_contact_rows WHERE id = @id", new { id = row.Id() }));
    }
}
