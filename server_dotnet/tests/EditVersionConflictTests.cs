using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Yf.Api.Tests.Oem;

namespace Yf.Api.Tests;

/// <summary>
/// Saves based on an outdated form (并发与错误响应契约 → expectedVersion) over HTTP. Outsourcing types and supplier contacts
/// are covered in <see cref="OutsourceSettingsTests"/> and <see cref="SupplierContactTests"/>.
/// </summary>
public sealed class EditVersionConflictTests
{
    [Fact(Timeout = 240_000)]
    public async Task RolesSuppliersAndOemDirectoryRefuseASaveBasedOnAnOutdatedForm()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        await using var conn = await host.OpenAsync(ct);

        const string roles = "/api/v1/admin/roles";
        await CheckAsync(roles, roles, "roles", "ROLE_UPDATE",
            (name, version) => new { name, description = "说明", expectedVersion = version });

        const string suppliers = "/api/v1/admin/suppliers";
        await CheckAsync(suppliers, suppliers, "suppliers", "SUPPLIER_UPDATE",
            (name, version) => new { name, remark = "备注", expectedVersion = version });

        const string companies = "/api/v1/oem/companies";
        var companyId = await CheckAsync(companies, companies, "oem_companies", "OEM_COMPANY_UPDATE",
            (name, version) => new { name, remark = "备注", expectedVersion = version });

        await admin.PutAsync($"{companies}/{companyId}/status", new { status = "ACTIVE" }, ct).Ok();
        await CheckAsync($"{companies}/{companyId}/contacts", "/api/v1/oem/company-contacts", "oem_company_contacts", "OEM_COMPANY_CONTACT_UPDATE",
            (name, version) => new { name, email = "contact@example.invalid", sortNo = 1, expectedVersion = version });

        async Task<ulong> CheckAsync(string listUrl, string itemUrl, string table, string auditAction, Func<string, string?, object> body)
        {
            var id = (await admin.PostAsync(listUrl, body("初始名称", null), ct).Ok()).Id();
            var opened = await ListedVersionAsync();

            // Switching the status is not part of the form, so an open form stays valid.
            await admin.PutAsync($"{itemUrl}/{id}/status", new { status = "DISABLED" }, ct).Ok();
            Assert.Equal(opened, await ListedVersionAsync());

            var saved = await admin.PutAsync($"{itemUrl}/{id}", body("他人已改", opened), ct).Ok();
            Assert.NotEqual(opened, Version(saved));
            Assert.Equal(await ListedVersionAsync(), Version(saved));

            await admin.PutAsync($"{itemUrl}/{id}", body("旧表单", opened), ct).Status(HttpStatusCode.Conflict, 40903);
            Assert.Equal("他人已改", await NameAsync());
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM audit_logs WHERE action=@auditAction AND target_id=@id", new { auditAction, id }));

            // Reopened on the current version the save goes through; a client that sends no version is not checked.
            await admin.PutAsync($"{itemUrl}/{id}", body("重新打开后保存", Version(saved)), ct).Ok();
            await admin.PutAsync($"{itemUrl}/{id}", body("不带版本", null), ct).Ok();
            Assert.Equal("不带版本", await NameAsync());
            return id;

            Task<string?> NameAsync() => conn.ExecuteScalarAsync<string>($"SELECT name FROM {table} WHERE id=@id", new { id });

            async Task<string> ListedVersionAsync()
            {
                var response = await admin.GetAsync($"{listUrl}?pageSize=100", ct).Ok();
                var rows = response as JsonArray ?? response["list"]!.AsArray();
                return Version(rows.Single(row => row!.Id() == id)!);
            }
        }
    }

    private static string Version(JsonNode node) => node["version"]!.GetValue<string>();
}
