using System.Net;
using System.Text.Json;
using Dapper;

namespace Yf.Api.Tests.Oem;

public sealed class OemSpecAuditTests
{
    [Fact(Timeout = 180_000)]
    public async Task SpecHistoryHasIndependentGrantsAndFiltersBeforeAggregationAndPaging()
    {
        const string path = "/api/v1/oem/audit-logs";
        const string read = path + "?action=OEM_SPEC";
        const string downloads = path + "?action=OEM_SPEC_DOWNLOAD";
        const string file = "&itemId=9&fileId=11";
        const string password = "Audit#2026";
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var readerId = await host.CreateInternalUserAsync("spec_reader", password, ["outsource:spec_read_log"], null, ct);
        var downloadId = await host.CreateInternalUserAsync("spec_downloads", password, ["outsource:spec_download_log"], null, ct);
        await host.CreateInternalUserAsync("spec_general", password, ["oem:audit_view"], null, ct);
        var version = new string('A', 64);
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("""
                INSERT INTO outsource_vendor_scopes(user_id,vendor_ids,version)
                VALUES(@readerId,'[7]',1),(@downloadId,'[7]',1)
                """, new { readerId, downloadId });
            async Task Record(string action, int vendorId, string source, string result, bool member = false)
            {
                var payload = new Dictionary<string, object>
                {
                    ["itemId"] = 9, ["fileId"] = 11, ["vendorId"] = vendorId, ["source"] = source, ["result"] = result,
                };
                if (member)
                {
                    payload["entryId"] = 1;
                    payload["archiveVersion"] = version;
                }
                await conn.ExecuteAsync("""
                    INSERT INTO audit_logs(action,target_type,target_id,detail,created_at,actor_realm,actor_account_id)
                    VALUES(@action,'outsource_item','9',@detail,UTC_TIMESTAMP(),'oem',42)
                    """, new { action, detail = JsonSerializer.Serialize(payload) });
            }

            await Record("OEM_SPEC_PREVIEW", 7, "browser", "success");
            await Record("OEM_SPEC_PREVIEW", 7, "browser", "success");
            await Record("OEM_SPEC_PREVIEW", 7, "browser", "failure");
            await Record("OEM_SPEC_PREVIEW", 8, "browser", "success");
            await Record("OEM_SPEC_DOWNLOAD", 7, "server", "success");
            await Record("OEM_SPEC_DOWNLOAD", 7, "server", "failure");
            await Record("OEM_SPEC_DOWNLOAD", 7, "server", "success", member: true);
            await Record("OEM_SPEC_DOWNLOAD", 7, "browser", "success");
            await Record("OEM_SPEC_DOWNLOAD", 8, "server", "success");
        }

        var general = await host.LoginInternalAsync("spec_general", password, ct);
        await general.GetAsync(read, ct).Status(HttpStatusCode.Forbidden);
        await general.GetAsync(downloads, ct).Status(HttpStatusCode.Forbidden);
        foreach (var query in new[] { "?action=OEM_SPEC_PREVIEW", "?action=oem_spec_download", "?keyword=OEM_SPEC" })
            Assert.Empty((await general.GetAsync(path + query, ct).Ok())["list"]!.AsArray());

        var reader = await host.LoginInternalAsync("spec_reader", password, ct);
        await reader.GetAsync(path, ct).Status(HttpStatusCode.Forbidden);
        await reader.GetAsync(downloads, ct).Status(HttpStatusCode.Forbidden);
        var summary = Assert.Single((await reader.GetAsync(read + file, ct).Ok())["list"]!.AsArray());
        Assert.Equal(2, summary!["detail"]!["readCount"]!.GetValue<int>());

        var auditor = await host.LoginInternalAsync("spec_downloads", password, ct);
        await auditor.GetAsync(read, ct).Status(HttpStatusCode.Forbidden);
        var history = await auditor.GetAsync(downloads + file + "&pageSize=1", ct).Ok();
        Assert.Equal(2UL, history["total"]!.GetValue<ulong>());
        var latest = Assert.Single(history["list"]!.AsArray());
        Assert.Equal("failure", latest!["detail"]!["result"]!.GetValue<string>());
        var member = downloads + file + "&entryId=1&archiveVersion=";
        Assert.Single((await auditor.GetAsync(member + version, ct).Ok())["list"]!.AsArray());
        Assert.Empty((await auditor.GetAsync(member + new string('B', 64), ct).Ok())["list"]!.AsArray());
        await auditor.GetAsync(downloads + file + "&entryId=1", ct).Status(HttpStatusCode.BadRequest);
    }
}
