using System.Net;

namespace Yf.Api.Tests.Oem;

public sealed class OemDirectoryActionTests
{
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
