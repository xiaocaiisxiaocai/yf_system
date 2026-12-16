using System.Net;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

public sealed class SystemPermissionBoundaryTests
{
    [Fact(Timeout = 180_000)]
    public async Task MaintenanceImportSettingsRetryAndManualBackupAreIndependent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        async Task<ApiClient> WithPermissions(string name, params string[] permissions)
        {
            const string password = "Boundary#2026";
            await host.CreateInternalUserAsync(name, password, permissions, null, ct);
            return await host.LoginInternalAsync(name, password, ct);
        }

        const string api = "/api/v1/admin";
        var reader = await WithPermissions("ops_view", "backup:view", "storage:view", "config:manage",
            "supplier:manage", "supplier:account");
        var writer = await WithPermissions("ops_write", "backup:view", "backup:manage", "mail:manage", "config:manage",
            "supplier:account_import", "supplier:contact_import");
        var runner = await WithPermissions("ops_run", "backup:view", "backup:run", "mail:manage", "mail:retry");
        var backup = new { enabled = false, backupTime = "03:25", retentionCount = 9 };
        await reader.GetAsync($"{api}/storage-locations", ct).Ok();
        await reader.PostAsync($"{api}/storage-locations/COLLAB/retry", null, ct).Status(HttpStatusCode.Forbidden);
        await writer.GetAsync($"{api}/storage-locations", ct).Status(HttpStatusCode.Forbidden);
        await reader.GetAsync($"{api}/database-backup", ct).Ok();
        await reader.PutAsync($"{api}/database-backup/settings", backup, ct).Status(HttpStatusCode.Forbidden);
        await reader.PostAsync($"{api}/database-backup/run", null, ct).Status(HttpStatusCode.Forbidden);
        await writer.PutAsync($"{api}/database-backup/settings", backup, ct).Ok();
        await writer.PostAsync($"{api}/database-backup/run", null, ct).Status(HttpStatusCode.Forbidden);
        await runner.PutAsync($"{api}/database-backup/settings", backup, ct).Status(HttpStatusCode.Forbidden);
        // An authorized manual run reaches the missing-directory check without executing any external tool.
        var noDirectory = await runner.PostAsync($"{api}/database-backup/run", null, ct).Status(HttpStatusCode.BadRequest);
        Assert.Contains("备份目录", noDirectory.Json!.ToJsonString(new() { Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        const string configs = api + "/system/configs";
        var previous = (await reader.GetAsync(configs, ct).Ok()).AsArray();
        Assert.DoesNotContain(previous, row => row!["key"]!.GetValue<string>().StartsWith("notify.", StringComparison.Ordinal));
        var upload = previous.Single(row => row!["key"]!.GetValue<string>() == "upload.max_file_size")!["value"]!.GetValue<string>();
        var changed = upload == "1048576" ? "2097152" : "1048576";
        var rule = new { key = "notify.enabled", value = "false" };
        await reader.PutAsync(configs, new { items = new[] { new { key = "upload.max_file_size", value = changed }, rule } }, ct)
            .Status(HttpStatusCode.Forbidden);
        var after = (await reader.GetAsync(configs, ct).Ok()).AsArray();
        Assert.Equal(upload, after.Single(row => row!["key"]!.GetValue<string>() == "upload.max_file_size")!["value"]!.GetValue<string>());
        await runner.PutAsync(configs, new { items = new[] { rule } }, ct).Status(HttpStatusCode.Forbidden);
        await writer.PutAsync(configs, new { items = new[] { rule } }, ct).Ok();
        await writer.PostAsync($"{api}/system/mail-retry", null, ct).Status(HttpStatusCode.Forbidden);
        await runner.PostAsync($"{api}/system/mail-retry", null, ct).Ok();

        var supplierId = (await reader.PostAsync($"{api}/suppliers", new { name = "导入授权核对" }, ct).Ok()).Id();
        var contact = new { rowNumber = 2, name = "窗口", email = "supplier@example.invalid" };
        await reader.PostAsync($"{api}/suppliers/{supplierId}/contacts", new { contact.name, contact.email }, ct).Ok();
        var account = new { rowNumber = 2, employeeNo = "ops_view", initialPassword = "Boundary#2026" };
        // Even duplicate-only batches must pass both grants before returning row outcomes.
        foreach (var client in new[] { reader, writer })
        {
            await client.PostAsync($"{api}/suppliers/{supplierId}/contacts/import", new { rows = new[] { contact } }, ct)
                .Status(HttpStatusCode.Forbidden);
            await client.PostAsync($"{api}/suppliers/{supplierId}/accounts/import", new { rows = new[] { account } }, ct)
                .Status(HttpStatusCode.Forbidden);
        }
        var importer = await WithPermissions("ops_import", "supplier:account", "supplier:manage",
            "supplier:account_import", "supplier:contact_import");
        var contacts = await importer.PostAsync($"{api}/suppliers/{supplierId}/contacts/import", new { rows = new[] { contact } }, ct).Ok();
        var accounts = await importer.PostAsync($"{api}/suppliers/{supplierId}/accounts/import", new { rows = new[] { account } }, ct).Ok();
        Assert.Equal(1, contacts["skipped"]!.GetValue<int>());
        Assert.Equal(1, accounts["skipped"]!.GetValue<int>());
    }
}
