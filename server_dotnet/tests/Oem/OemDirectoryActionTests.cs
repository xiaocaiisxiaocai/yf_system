using System.Net;
using Dapper;

namespace Yf.Api.Tests.Oem;

public sealed class OemDirectoryActionTests
{
    [Fact(Timeout = 240_000)]
    public async Task BatchVendorScopeUsesEachVersionAndNeverAppliesOnlyPartOfTheSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        const string batch = "/api/v1/admin/users/vendor-scope/batch";
        const string users = "/api/v1/admin/users";
        const string password = "BatchScope#2026";
        var first = await host.CreateInternalUserAsync("scope_one", password, ["outsource:view"], null, ct);
        var second = await host.CreateInternalUserAsync("scope_two", password, ["outsource:view"], null, ct);
        var vendor = (await admin.PostAsync("/api/v1/oem/companies", new { name = "批量范围测试厂商" }, ct).Ok()).Id();
        var preview = await admin.PostAsync(batch + "/preview", new { userIds = new[] { first, second } }, ct).Ok();
        Assert.True(preview["canGrantAll"]!.GetValue<bool>());
        Assert.Contains(preview["vendors"]!.AsArray(), row => row!.Id() == vendor);
        Assert.Equal([first, second], preview["users"]!.AsArray().Select(row => row!.Id("userId")));
        Assert.All(preview["users"]!.AsArray(), row => Assert.Equal(0UL, row!.Id("version")));
        await admin.PostAsync(batch + "/preview", new { userIds = new[] { first, first } }, ct).Status(HttpStatusCode.BadRequest);
        await admin.PostAsync(batch + "/preview", new { userIds = new[] { first, 1UL } }, ct).Status(HttpStatusCode.Forbidden);

        object Batch(ulong firstVersion, ulong secondVersion) => new
        {
            users = new[] { new { userId = first, expectedVersion = firstVersion }, new { userId = second, expectedVersion = secondVersion } },
            all = false, vendorIds = new[] { vendor },
        };
        await admin.PutAsync($"{users}/{second}/vendor-scope", new
        {
            expectedVersion = 0, all = false, vendorIds = Array.Empty<ulong>(),
        }, ct).Ok();

        await admin.PutAsync(batch, Batch(0, 0), ct).Status(HttpStatusCode.Conflict);
        var unchanged = await admin.GetAsync($"{users}/{first}/vendor-scope", ct).Ok();
        Assert.True(unchanged["all"]!.GetValue<bool>());
        Assert.Equal(0UL, unchanged.Id("version"));
        await admin.PutAsync(batch, Batch(0, 1), ct).Ok();
        await admin.PutAsync(batch, Batch(1, 2), ct).Ok(); // no-op does not advance either version
        var saved = await admin.PostAsync(batch + "/preview", new { userIds = new[] { first, second } }, ct).Ok();
        Assert.Equal([1UL, 2UL], saved["users"]!.AsArray().Select(row => row!.Id("version")));
        Assert.All(saved["users"]!.AsArray(), row => Assert.Equal(vendor, Assert.Single(row!["vendorIds"]!.AsArray())!.GetValue<ulong>()));
        await using var conn = await host.OpenAsync(ct);
        Assert.Equal(3, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='USER_OUTSOURCE_VENDOR_SCOPE'"));
    }

    [Fact(Timeout = 240_000)]
    public async Task OutsourceRecipientAssignmentIsScopedAndOptIn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        const string companies = "/api/v1/oem/companies";
        const string contacts = "/api/v1/oem/company-contacts";
        var created = await admin.PostAsync(companies, new { name = "厂商甲" }, ct).Ok();
        var id = created.Id();
        Assert.False(created["hasOutsourceRecipients"]!.GetValue<bool>());
        var other = (await admin.PostAsync(companies, new { name = "厂商乙" }, ct).Ok()).Id();
        var list = $"{companies}/{id}/contacts";
        const string first = "one@vendor.test";
        const string second = "two@vendor.test";
        var a = await admin.PostAsync(list, new { name = "甲", email = first }, ct).Ok();
        Assert.False(a["outsourceRecipient"]!.GetValue<bool>());
        Assert.True(a["transferRecipient"]!.GetValue<bool>());
        var b = await admin.PostAsync(list, new { name = "第二位", email = second, outsourceRecipient = true }, ct).Ok();
        Assert.True(b["outsourceRecipient"]!.GetValue<bool>());
        var aUpdated = await admin.PutAsync($"{contacts}/{a.Id()}",
            new { name = "甲", email = first, outsourceRecipient = true }, ct).Ok();
        Assert.True(aUpdated["outsourceRecipient"]!.GetValue<bool>());
        Assert.All((await admin.GetAsync(list, ct).Ok()).AsArray(), contact =>
            Assert.True(contact!["outsourceRecipient"]!.GetValue<bool>()));

        const string password = "Contact#2026";
        var userId = await host.CreateInternalUserAsync("sync_staff", password, ["oem:contact_manage"], null, ct);
        var staff = await host.LoginInternalAsync("sync_staff", password, ct);
        await staff.PostAsync(list, new { name = "越权", email = first, outsourceRecipient = true }, ct).Status(HttpStatusCode.Forbidden);
        await staff.PutAsync($"{contacts}/{a.Id()}", new { name = "甲", email = second }, ct).Status(HttpStatusCode.Forbidden);
        await staff.PutAsync($"{contacts}/{a.Id()}", new { name = "甲", email = first, outsourceRecipient = false }, ct).Status(HttpStatusCode.Forbidden);
        await staff.SendAsync(HttpMethod.Delete, $"{contacts}/{b.Id()}", new { expectedEmail = second }, ct).Status(HttpStatusCode.Forbidden);
        await staff.PutAsync($"{contacts}/{a.Id()}", new { name = "新姓名", email = first }, ct).Ok();

        // 传递单通知 needs only contact maintenance; leaving it out keeps the stored value.
        var muted = await staff.PutAsync($"{contacts}/{a.Id()}", new { name = "新姓名", email = first, transferRecipient = false }, ct).Ok();
        Assert.False(muted["transferRecipient"]!.GetValue<bool>());
        Assert.True(muted["outsourceRecipient"]!.GetValue<bool>());
        muted = await staff.PutAsync($"{contacts}/{a.Id()}", new { name = "新姓名", email = first }, ct).Ok();
        Assert.False(muted["transferRecipient"]!.GetValue<bool>());
        var quiet = await staff.PostAsync(list, new { name = "不收通知", email = "quiet@vendor.test", transferRecipient = false }, ct).Ok();
        Assert.False(quiet["transferRecipient"]!.GetValue<bool>());
        await staff.SendAsync(HttpMethod.Delete, $"{contacts}/{quiet.Id()}", new { expectedEmail = "quiet@vendor.test" }, ct).Ok();

        await using var conn = await host.OpenAsync(ct);
        await conn.ExecuteAsync("""
            INSERT INTO user_permission_overrides(user_id,permission_id,effect)
            SELECT @userId,id,'GRANT' FROM permissions WHERE code IN ('outsource:settings','outsource:recipient_settings');
            INSERT INTO outsource_vendor_scopes(user_id,vendor_ids,version) VALUES(@userId,JSON_ARRAY(@other),1);
            """, new { userId, other });
        await staff.PostAsync(list, new { name = "超范围", email = first, outsourceRecipient = true }, ct).Status(HttpStatusCode.Forbidden);
        await staff.PostAsync($"{companies}/{other}/contacts", new { name = "授权范围内", email = first, outsourceRecipient = true }, ct).Ok();
        var directory = (await staff.GetAsync(companies, ct).Ok())["list"]!.AsArray();
        Assert.Null(directory.Single(row => row!.Id() == id)!["hasOutsourceRecipients"]);
        Assert.True(directory.Single(row => row!.Id() == other)!["hasOutsourceRecipients"]!.GetValue<bool>());

        await admin.PutAsync($"{contacts}/{a.Id()}", new { name = "新姓名", email = first, outsourceRecipient = false }, ct).Ok();
        await admin.SendAsync(HttpMethod.Delete, $"{contacts}/{b.Id()}", new { expectedEmail = first }, ct).Status(HttpStatusCode.Conflict);
        await admin.SendAsync(HttpMethod.Delete, $"{contacts}/{b.Id()}", new { expectedEmail = second }, ct).Ok();
        Assert.False(Assert.Single((await admin.GetAsync(list, ct).Ok()).AsArray())!["outsourceRecipient"]!.GetValue<bool>());
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_COMPANY_CONTACT_DELETE' AND target_id<>@quiet", new { quiet = quiet.Id().ToString() }));
    }

    [Fact(Timeout = 180_000)]
    public async Task DirectoryActionsRequireBothManagementAndTheSpecificGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        const string companyName = "目录动作权限厂商";
        const string root = "/api/v1/oem";
        var companyId = (await admin.PostAsync($"{root}/companies", new { name = companyName }, ct).Ok()).Id();
        var directory = $"{root}/companies/{companyId}";
        var accountId = (await admin.PostAsync($"{directory}/accounts",
            new { employeeNo = "dir_vendor", password = "Vendor#2026" }, ct).Ok()).Id();
        await admin.PostAsync($"{directory}/contacts", new { name = "窗口甲", email = "vendor@example.test" }, ct).Ok();

        string[] management = ["oem:account_manage", "oem:company_manage", "oem:contact_manage"];
        string[] actions = ["oem:account_reset", "oem:account_status", "oem:account_import", "oem:company_import",
            "oem:contact_import", "oem:account_export", "oem:company_export", "oem:contact_export", "oem:recipient_manage"];
        foreach (var (name, grants) in new[] { ("dir_manage", management), ("dir_action", actions) })
        {
            await host.CreateInternalUserAsync(name, "Manager#2026", grants, null, ct);
            var user = await host.LoginInternalAsync(name, "Manager#2026", ct);
            foreach (var path in new[] { "companies/export", "accounts/export", "company-contacts/export", "internal-recipients" })
                await user.GetAsync($"{root}/{path}", ct).Status(HttpStatusCode.Forbidden);
            await user.PutAsync($"{root}/internal-recipients/1", new { removed = true }, ct).Status(HttpStatusCode.Forbidden);
            await user.PostAsync($"{root}/internal-recipients/restore", new { userIds = new[] { 1 } }, ct).Status(HttpStatusCode.Forbidden);
            await user.PutAsync($"{root}/accounts/{accountId}/password", new { newPassword = "Reset#2026" }, ct).Status(HttpStatusCode.Forbidden);
            await user.PutAsync($"{root}/accounts/{accountId}/status", new { status = "DISABLED" }, ct).Status(HttpStatusCode.Forbidden);
            await user.PostAsync($"{root}/companies/import", new
            {
                rows = new[] { new { rowNumber = 2, name = "目录新厂商" } },
            }, ct).Status(HttpStatusCode.Forbidden);
            await user.PostAsync($"{directory}/accounts/import", new
            {
                rows = new[] { new { rowNumber = 2, companyName, employeeNo = "dir_new", initialPassword = "Vendor#2026" } },
            }, ct).Status(HttpStatusCode.Forbidden);
            await user.PostAsync($"{directory}/contacts/import", new
            {
                rows = new[] { new { rowNumber = 2, companyName, name = "窗口乙", email = "contact@example.test" } },
            }, ct).Status(HttpStatusCode.Forbidden);
        }

        await host.CreateInternalUserAsync("dir_export", "Manager#2026", [.. management, "oem:account_export"], null, ct);
        var exporter = await host.LoginInternalAsync("dir_export", "Manager#2026", ct);
        var only = Assert.Single((await exporter.GetAsync($"{root}/accounts/export?keyword={Uri.EscapeDataString(companyName)}&status=ACTIVE", ct).Ok()).AsArray())!;
        Assert.Equal("dir_vendor", only["employeeNo"]!.GetValue<string>());
        Assert.Equal(companyName, only["companyName"]!.GetValue<string>());
        Assert.DoesNotContain(only.AsObject(), field => field.Key is not ("companyName" or "employeeNo" or "status" or "lastLoginAt"));
        Assert.Empty((await exporter.GetAsync($"{root}/accounts/export?status=DISABLED", ct).Ok()).AsArray());
        await exporter.GetAsync($"{root}/companies/export", ct).Status(HttpStatusCode.Forbidden);
        await exporter.GetAsync($"{root}/company-contacts/export", ct).Status(HttpStatusCode.Forbidden);
        var query = $"?keyword={Uri.EscapeDataString(companyName)}";
        var company = Assert.Single((await admin.GetAsync($"{root}/companies/export{query}", ct).Ok()).AsArray())!;
        Assert.Equal(1, company["accountCount"]!.GetValue<long>());
        var contact = Assert.Single((await admin.GetAsync($"{root}/company-contacts/export{query}", ct).Ok()).AsArray())!;
        Assert.Equal("窗口甲", contact["name"]!.GetValue<string>());
    }

    [Fact(Timeout = 180_000)]
    public async Task VendorListShowsAccountNamesOnlyToThoseWhoMayReadAccounts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        const string root = "/api/v1/oem";
        const string companyName = "列表账号厂商";
        var companyId = (await admin.PostAsync($"{root}/companies", new { name = companyName }, ct).Ok()).Id();
        await admin.PostAsync($"{root}/companies/{companyId}/accounts", new { employeeNo = "list_vendor_b", password = "Vendor#2026" }, ct).Ok();
        var disabled = (await admin.PostAsync($"{root}/companies/{companyId}/accounts", new { employeeNo = "list_vendor_a", password = "Vendor#2026" }, ct).Ok()).Id();
        await admin.PutAsync($"{root}/accounts/{disabled}/status", new { status = "DISABLED" }, ct).Ok();
        const string emptyName = "列表无账号厂商";
        await admin.PostAsync($"{root}/companies", new { name = emptyName }, ct).Ok();

        async Task<System.Text.Json.Nodes.JsonObject> RowAsync(ApiClient client, string name) =>
            Assert.Single((await client.GetAsync($"{root}/companies?keyword={Uri.EscapeDataString(name)}", ct).Ok())["list"]!.AsArray())!.AsObject();

        foreach (var (user, grants) in new[] { ("list_view", new[] { "oem:directory_view" }), ("list_account", new[] { "oem:account_manage" }) })
        {
            await host.CreateInternalUserAsync(user, "Manager#2026", grants, null, ct);
            var client = await host.LoginInternalAsync(user, "Manager#2026", ct);
            // Creation order, disabled accounts included: the same set the account tab lists.
            Assert.Equal(new[] { "list_vendor_b", "list_vendor_a" },
                (await RowAsync(client, companyName))["accountNames"]!.AsArray().Select(name => name!.GetValue<string>()).ToArray());
            Assert.Empty((await RowAsync(client, emptyName))["accountNames"]!.AsArray());
        }

        await host.CreateInternalUserAsync("list_contact", "Manager#2026", ["oem:contact_manage"], null, ct);
        var contactOnly = await host.LoginInternalAsync("list_contact", "Manager#2026", ct);
        var row = await RowAsync(contactOnly, companyName);
        Assert.False(row.ContainsKey("accountNames"));
        Assert.Equal(2, row["accountCount"]!.GetValue<long>());
    }
}
