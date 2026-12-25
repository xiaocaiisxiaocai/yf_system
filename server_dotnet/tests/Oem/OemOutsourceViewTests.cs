using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.SystemManagement;

namespace Yf.Api.Tests.Oem;

/// <summary>The outsourcing list in the ODM/OEMA vendor portal (外协清单契约 → 厂商查看).</summary>
public sealed class OemOutsourceViewTests
{
    [Fact(Timeout = 240_000)]
    public async Task SpecificationDownloadsRecheckBothRealmsAndKeepTheOriginalBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "图纸下载", "dl_vendor", ct);
        var company = await host.CompanyIdOfAsync("dl_vendor", ct);
        var other = await host.CreateVendorAsync(admin, "其他厂商", "dl_other", ct);
        const string types = "/api/v1/outsource/settings/types";
        var type = await admin.PostAsync(types, new { code = "DRAW", name = "图纸", sortNo = 1, vendorIds = new[] { company } }, ct).Ok();
        Assert.True(type["vendorSpecDownloadable"]!.GetValue<bool>());
        var id = await host.CreateOutsourceItemAsync(company, "DRAW01", ct);
        var root = Directory.CreateDirectory(Path.Combine(host.StorageRoot, "oem", "ipms-specs")).FullName;
        var bytes = OemTestHost.Pdf("download-test");
        await File.WriteAllBytesAsync(Path.Combine(root, "drawing.pdf"), bytes, ct);
        var zip = Path.Combine(root, "assembly.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            await using var stream = archive.CreateEntry("folder/part.dwg").Open();
            await stream.WriteAsync(bytes, ct);
        }
        ulong attachment;
        await using (var conn = await host.OpenAsync(ct))
        {
            attachment = await conn.ExecuteScalarAsync<ulong>("""
                UPDATE outsource_items SET type_code='DRAW' WHERE id=@id;
                INSERT INTO mes_function_specs(work_order_no,specification_id,specification_name,work_id,label_json,approved,
                    fingerprint,fetched_at,export_path,export_file_name,export_size,export_cached_at)
                VALUES ('DRAW01','1','图纸','2','{}',1,'f',UTC_TIMESTAMP(3),'ipms-specs/drawing.pdf','drawing.pdf',@size,UTC_TIMESTAMP(3));
                INSERT INTO mes_function_spec_files(work_order_no,sort,file_name,url,cache_path,cache_size,cached_at)
                VALUES ('DRAW01',1,'assembly.zip','test','ipms-specs/assembly.zip',@archiveSize,UTC_TIMESTAMP(3));
                SELECT LAST_INSERT_ID();
                """, new { id, size = bytes.Length, archiveSize = new FileInfo(zip).Length });
        }
        var portal = $"/api/v1/oem/outsource-items/{id}/function-spec";
        var staff = $"/api/v1/outsource/items/{id}/function-spec";
        const string download = "/files/0/download";
        async Task Download(ApiClient client, string path, byte[] expected, string name)
        {
            using var response = await client.Http.GetAsync(path, ct);
            response.EnsureSuccessStatusCode();
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Contains(name, response.Content.Headers.ContentDisposition?.ToString() ?? "", StringComparison.Ordinal);
            Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync(ct));
        }
        Assert.True((await vendor.GetAsync(portal, ct).Ok())["canDownload"]!.GetValue<bool>());
        await Download(vendor, portal + download, bytes, "drawing.pdf");
        await other.GetAsync(portal + download, ct).Status(HttpStatusCode.NotFound);
        var file = $"{portal}/files/{attachment}";
        await Download(vendor, file + "/download", await File.ReadAllBytesAsync(zip, ct), "assembly.zip");
        var listing = await vendor.GetAsync(file + "/archive", ct).Ok();
        var entry = $"{file}/archive/1/download?version=";
        var member = entry + listing["version"]!.GetValue<string>();
        await Download(vendor, member, bytes, "part.dwg");
        await vendor.GetAsync(entry + new string('0', 64), ct).Status(HttpStatusCode.Conflict);

        var viewerId = await host.CreateInternalUserAsync("dl_view", "Viewer#2026", ["outsource:view", "outsource:spec_view"], null, ct);
        var viewer = await host.LoginInternalAsync("dl_view", "Viewer#2026", ct);
        Assert.False((await viewer.GetAsync(staff, ct).Ok())["canDownload"]!.GetValue<bool>());
        await viewer.GetAsync(staff + download, ct).Status(HttpStatusCode.Forbidden);
        var batch = new { fileIds = new ulong[] { 0, attachment, attachment } };
        await viewer.PostAsync(staff + "/batch-download", batch, ct).Status(HttpStatusCode.Forbidden);
        await other.PostAsync(portal + "/batch-download", batch, ct).Status(HttpStatusCode.NotFound);
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("""
                INSERT INTO user_permission_overrides(user_id,permission_id,effect)
                SELECT @viewerId,id,'GRANT' FROM permissions WHERE code='outsource:spec_download'
                UNION ALL SELECT @viewerId,id,'DENY' FROM permissions WHERE code='outsource:spec_view'
                """, new { viewerId });
        await admin.PutAsync($"{types}/{type.Id()}", new { code = "DRAW", name = "图纸", sortNo = 1, vendorSpecDownloadable = false }, ct).Ok();
        Assert.False((await vendor.GetAsync(portal, ct).Ok())["canDownload"]!.GetValue<bool>());
        using (var preview = await vendor.Http.GetAsync(portal + "/files/0/content", ct))
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        await vendor.GetAsync(portal + download, ct).Status(HttpStatusCode.Forbidden);
        await vendor.GetAsync(member, ct).Status(HttpStatusCode.Forbidden);
        await vendor.PostAsync(portal + "/batch-download", batch, ct).Status(HttpStatusCode.Forbidden);
        var staffListing = await viewer.GetAsync(staff, ct).Ok();
        Assert.False(staffListing["canPreview"]!.GetValue<bool>());
        Assert.True(staffListing["canDownload"]!.GetValue<bool>());
        var page = await viewer.GetAsync("/api/v1/outsource/items", ct).Ok();
        Assert.Equal("图纸", Assert.Single(page["list"]!.AsArray())!["functionSpec"]!.GetValue<string>());
        await viewer.GetAsync(staff + "/files/0/content", ct).Status(HttpStatusCode.Forbidden);
        await Download(viewer, staff + download, bytes, "drawing.pdf");
        await admin.PutAsync($"{types}/{type.Id()}", new { code = "DRAW", name = "图纸", sortNo = 1, vendorSpecVisible = false }, ct).Ok();
        await vendor.GetAsync(portal + download, ct).Status(HttpStatusCode.Forbidden);
        await Download(admin, staff + download, bytes, "drawing.pdf");
        await admin.PutAsync($"{types}/{type.Id()}", new { code = "DRAW", name = "图纸", sortNo = 1, vendorSpecVisible = false, vendorSpecDownloadable = true }, ct).Ok();
        var downloadOnly = await vendor.GetAsync(portal, ct).Ok();
        Assert.False(downloadOnly["canPreview"]!.GetValue<bool>());
        Assert.True(downloadOnly["canDownload"]!.GetValue<bool>());
        await vendor.GetAsync(portal + "/files/0/content", ct).Status(HttpStatusCode.Forbidden);
        await vendor.GetAsync(file + "/archive/1/content?version=" + listing["version"]!.GetValue<string>(), ct).Status(HttpStatusCode.Forbidden);
        using (var directory = await vendor.Http.GetAsync(file + "/archive", ct))
        {
            directory.EnsureSuccessStatusCode();
            Assert.False(directory.Headers.Contains("X-Spec-Ticket"));
        }
        await Download(vendor, portal + download, bytes, "drawing.pdf");
        await Download(vendor, member, bytes, "part.dwg");
        await viewer.PostAsync(staff + "/batch-download", new { fileIds = Array.Empty<ulong>() }, ct).Status(HttpStatusCode.BadRequest);
        await viewer.PostAsync(staff + "/batch-download", new { fileIds = new ulong[] { 0, ulong.MaxValue } }, ct)
            .Status(HttpStatusCode.NotFound);
        foreach (var (client, path) in new[] { (viewer, staff), (vendor, portal) })
        {
            using var response = await client.Http.PostAsJsonAsync(path + "/batch-download", batch, ct);
            response.EnsureSuccessStatusCode();
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
            using var archive = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(ct)));
            Assert.Equal(["drawing.pdf", "assembly.zip"], archive.Entries.Select(entry => entry.FullName));
            for (var i = 0; i < archive.Entries.Count; i++)
            {
                await using var input = archive.Entries[i].Open();
                using var extracted = new MemoryStream();
                await input.CopyToAsync(extracted, ct);
                Assert.Equal(i == 0 ? bytes : await File.ReadAllBytesAsync(zip, ct), extracted.ToArray());
            }
        }
        await using var db = await host.OpenAsync(ct);
        // The last response can reach the client before the server commits the delivery result.
        const string successes = """
            SELECT COUNT(*) FROM audit_logs WHERE action='OEM_SPEC_DOWNLOAD'
                AND JSON_UNQUOTE(JSON_EXTRACT(detail,'$.result'))='success'
            """;
        for (var retry = 0; retry < 30 && await db.ExecuteScalarAsync<int>(successes) < 11; retry++)
            await Task.Delay(100, ct);
        Assert.Equal(11, await db.ExecuteScalarAsync<int>(successes));
    }

    [Fact(Timeout = 180_000)]
    public async Task VendorsReadRecordsForTheirOwnCompany()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "外协代工甲", "os_vendor_a", ct);
        var other = await host.CreateVendorAsync(admin, "外协代工乙", "os_vendor_b", ct);
        var companyA = await host.CompanyIdOfAsync("os_vendor_a", ct);
        var companyB = await host.CompanyIdOfAsync("os_vendor_b", ct);
        await using (var enable = await host.OpenAsync(ct))
            await enable.ExecuteAsync("UPDATE oem_companies SET allow_electrical_handoff=1 WHERE id IN (@companyA, @companyB)", new { companyA, companyB });
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("""
                INSERT INTO outsource_customer_aliases(full_name,short_name,manual,updated_at) VALUES('超穎电子股份有限公司','超穎',1,UTC_TIMESTAMP(3));
                INSERT INTO outsource_items(work_order_no,serial_no,outsource_date,vendor_id,customer,machine_model,status,remark,closed_at,created_by) VALUES
                  ('A2',2,'2026-11-04',@a,'超穎电子股份有限公司','ST-201L','PAUSED','内部也可见的备注',NULL,1),
                  ('A1',1,'2026-11-03',@a,'其他客户','ST-100','NORMAL',NULL,NULL,1),
                  ('A3',3,'2026-11-05',@a,'其他客户','ST-300','NORMAL',NULL,UTC_TIMESTAMP(3),1),
                  ('B1',4,'2026-11-04',@b,'超穎电子股份有限公司','ST-201L','NORMAL',NULL,NULL,1);
                """, new { a = companyA, b = companyB });
        }

        // 是否有RobotV is internal by default; 备注 is hidden on the field settings page here.
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE outsource_fields SET vendor_visible=0 WHERE field_key='remark'");

        // Only the vendor's own open records, by serial number, with the columns shown to vendors.
        var page = await vendor.GetAsync("/api/v1/oem/outsource-items", ct).Ok();
        Assert.Equal(2UL, page["total"]!.GetValue<ulong>());
        var list = page["list"]!.AsArray();
        Assert.Equal(["A1", "A2"], list.Select(x => x!["values"]!["workOrderNo"]!.GetValue<string>()));
        var a2 = list[1]!;
        Assert.Equal(("PAUSED", "超穎", "暂停", "外协代工甲"), (a2["status"]!.GetValue<string>(),
            a2["values"]!["customer"]!.GetValue<string>(), a2["values"]!["status"]!.GetValue<string>(), a2["values"]!["vendor"]!.GetValue<string>()));
        var columns = page["columns"]!.AsArray().Select(x => x!["key"]!.GetValue<string>()).ToArray();
        Assert.Equal(["serialNo", "outsourceDate", "status", "workOrderNo", "customer", "machineModel", "files"], columns.Take(7));
        Assert.Equal("vendor", columns[columns.ToList().IndexOf("electricalHandoff") - 1]);
        Assert.False(a2["electricalHandoff"]!.GetValue<bool>());
        Assert.Equal("否", a2["values"]!["electricalHandoff"]!.GetValue<string>());
        Assert.DoesNotContain("sendStatus", columns);
        Assert.DoesNotContain(columns, key => key is "importedBy" or "modifiedBy" or "hasRobotV" or "remark");
        Assert.Null(a2["values"]!["remark"]);

        // Keyword (work order, customer full or short name, model) and completed records on request.
        Assert.Equal(["A2"], (await vendor.GetAsync("/api/v1/oem/outsource-items?keyword=超穎", ct).Ok())["list"]!.AsArray()
            .Select(x => x!["values"]!["workOrderNo"]!.GetValue<string>()));
        Assert.Equal(3UL, (await vendor.GetAsync("/api/v1/oem/outsource-items?includeClosed=true", ct).Ok())["total"]!.GetValue<ulong>());

        // A column kept from vendors cannot be searched either, so its values cannot be probed.
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE outsource_fields SET vendor_visible=0 WHERE field_key IN ('customer','machineModel')");
        foreach (var hidden in new[] { "超穎", "ST-201L" })
            Assert.Equal(0UL, (await vendor.GetAsync($"/api/v1/oem/outsource-items?keyword={hidden}", ct).Ok())["total"]!.GetValue<ulong>());
        Assert.Equal(1UL, (await vendor.GetAsync("/api/v1/oem/outsource-items?keyword=A2", ct).Ok())["total"]!.GetValue<ulong>());
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE outsource_fields SET vendor_visible=1 WHERE field_key IN ('customer','machineModel')");

        // The other vendor sees only its own record; internal staff use the outsourcing module, not this view.
        Assert.Equal(["B1"], (await other.GetAsync("/api/v1/oem/outsource-items", ct).Ok())["list"]!.AsArray()
            .Select(x => x!["values"]!["workOrderNo"]!.GetValue<string>()));
        await admin.GetAsync("/api/v1/oem/outsource-items", ct).Status(HttpStatusCode.Forbidden);

        // Export: the same filter and visible columns as the portal, over all pages.
        using var export = await vendor.Http.GetAsync("/api/v1/oem/outsource-items/export?keyword=ST", ct);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", export.Content.Headers.ContentType?.MediaType);
        var sheet = await SheetAsync(export, ct);
        Assert.Contains(Cell("A1"), sheet, StringComparison.Ordinal);
        Assert.Contains(Cell("A2"), sheet, StringComparison.Ordinal);
        Assert.DoesNotContain(Cell("A3"), sheet, StringComparison.Ordinal);
        Assert.DoesNotContain(Cell("B1"), sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("内部也可见的备注", sheet, StringComparison.Ordinal);
        Assert.DoesNotContain("发送状态", sheet, StringComparison.Ordinal);
        Assert.Contains(Cell("超穎"), sheet, StringComparison.Ordinal);
        Assert.Contains(Cell("转迅得研发电控设计"), sheet, StringComparison.Ordinal);
        await admin.GetAsync("/api/v1/oem/outsource-items/export", ct).Status(HttpStatusCode.Forbidden);

        // The export leaves an audit row, and the OEM audit page lists it.
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM audit_logs WHERE action='OUTSOURCE_EXPORT' AND actor_realm='oem'"));
        var audit = await admin.GetAsync("/api/v1/oem/audit-logs?action=OUTSOURCE_EXPORT", ct).Ok();
        Assert.Equal(1UL, audit["total"]!.GetValue<ulong>());

        // A disabled vendor loses access at once.
        await admin.PutAsync($"/api/v1/oem/companies/{companyA}/status", new { status = "DISABLED" }, ct).Ok();
        await vendor.GetAsync("/api/v1/oem/outsource-items", ct).Status(HttpStatusCode.Unauthorized);
    }

    [Fact(Timeout = 180_000)]
    public async Task VendorHandoffNeedsTheVendorSwitchAndKeepsWithdrawalAvailable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "外协厂商", "type_handoff_vendor", ct);
        var company = await host.CompanyIdOfAsync("type_handoff_vendor", ct);
        const string typesPath = "/api/v1/outsource/settings/types";
        const string itemsPath = "/api/v1/oem/outsource-items";
        var type = new { code = "HANDOFF", name = "电控设定", sortNo = 1 };
        var typeId = (await admin.PostAsync(typesPath, type, ct).Ok()).Id();
        var inactive = new { code = "INACTIVE", name = "旧类型", sortNo = 2 };
        var inactiveTypeId = (await admin.PostAsync(typesPath, inactive, ct).Ok()).Id();
        await admin.PutAsync($"{typesPath}/{inactiveTypeId}",
            new { inactive.code, inactive.name, inactive.sortNo, status = "DISABLED" }, ct).Ok();
        var switchPath = $"/api/v1/oem/companies/{company}/electrical-handoff";
        await admin.PutAsync(switchPath, new { allow = true }, ct).Ok();

        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("""
                INSERT INTO outsource_items(work_order_no,serial_no,outsource_date,vendor_id,type_code,status,closed_at,created_by) VALUES
                  ('BLOCKED',1,'2026-11-04',@company,'handoff','NORMAL',NULL,1),
                  ('HANDED-OFF',2,'2026-11-04',@company,'HANDOFF','NORMAL',NULL,1),
                  ('EMPTY-TYPE',3,'2026-11-04',@company,NULL,'NORMAL',NULL,1),
                  ('UNKNOWN-TYPE',4,'2026-11-04',@company,'UNKNOWN','NORMAL',NULL,1),
                  ('INACTIVE-TYPE',5,'2026-11-04',@company,'INACTIVE','NORMAL',NULL,1),
                  ('CLOSED',6,'2026-11-04',@company,'HANDOFF','NORMAL',UTC_TIMESTAMP(3),1);
                """, new { company });
        }

        async Task<Dictionary<string, JsonNode>> RowsAsync() => (await vendor.GetAsync(itemsPath + "?includeClosed=true", ct).Ok())["list"]!
            .AsArray().ToDictionary(row => row!["values"]!["workOrderNo"]!.GetValue<string>(), row => row!);
        string HandoffPath(JsonNode row) => $"{itemsPath}/{row.Id()}/electrical-handoff";
        var handoff = new { expected = false, handoff = true, signerName = "转交签名" };
        var before = await RowsAsync();
        Assert.Equal(true, before["BLOCKED"]["canElectricalHandoff"]?.GetValue<bool>());
        Assert.Equal(false, before["CLOSED"]["canElectricalHandoff"]?.GetValue<bool>());
        Assert.Equal("否", before["CLOSED"]["values"]!["electricalHandoff"]!.GetValue<string>());
        var handedOff = await vendor.PostAsync(HandoffPath(before["HANDED-OFF"]), handoff, ct).Ok();
        Assert.True(handedOff["electricalHandoff"]!.GetValue<bool>());

        await admin.PutAsync(switchPath, new { allow = false }, ct).Ok();
        var after = await RowsAsync();
        var blocked = after["BLOCKED"];
        Assert.Equal(false, blocked["canElectricalHandoff"]?.GetValue<bool>());
        Assert.Null(blocked["values"]!["electricalHandoff"]);
        Assert.Null(after["CLOSED"]["values"]!["electricalHandoff"]);
        var blockedResult = await vendor.PostAsync(HandoffPath(blocked), handoff, ct).Status(HttpStatusCode.BadRequest);
        Assert.Equal("该厂商未开通转迅得电控", blockedResult.Json!["message"]!.GetValue<string>());
        using (var export = await vendor.Http.GetAsync(itemsPath + "/export?keyword=BLOCKED", ct))
        {
            var sheet = await SheetAsync(export, ct);
            Assert.Contains(Cell("BLOCKED"), sheet, StringComparison.Ordinal);
            Assert.DoesNotContain(Cell("否"), sheet, StringComparison.Ordinal);
        }

        Assert.Equal(true, after["HANDED-OFF"]["canElectricalHandoff"]?.GetValue<bool>());
        Assert.Equal("是", after["HANDED-OFF"]["values"]!["electricalHandoff"]!.GetValue<string>());
        var withdrawn = await vendor.PostAsync(HandoffPath(after["HANDED-OFF"]),
            new { expected = true, handoff = false, signerName = "撤回签名" }, ct).Ok();
        Assert.False(withdrawn["electricalHandoff"]!.GetValue<bool>());
        Assert.Equal(false, withdrawn["canElectricalHandoff"]?.GetValue<bool>());
        Assert.Null(withdrawn["values"]!["electricalHandoff"]);
        var final = await RowsAsync();
        Assert.False(final["BLOCKED"]["electricalHandoff"]!.GetValue<bool>());
        Assert.False(final["HANDED-OFF"]["electricalHandoff"]!.GetValue<bool>());
        Assert.Equal(false, final["HANDED-OFF"]["canElectricalHandoff"]?.GetValue<bool>());

        // Whatever the item's type is, the vendor switch alone decides.
        await admin.PutAsync(switchPath, new { allow = true }, ct).Ok();
        after = await RowsAsync();
        foreach (var legacy in new[] { "EMPTY-TYPE", "UNKNOWN-TYPE", "INACTIVE-TYPE" })
        {
            Assert.Equal(true, after[legacy]["canElectricalHandoff"]?.GetValue<bool>());
            var turned = await vendor.PostAsync(HandoffPath(after[legacy]), handoff, ct).Ok();
            Assert.True(turned["electricalHandoff"]!.GetValue<bool>());
        }
    }

    [Fact(Timeout = 180_000)]
    public async Task VendorHandoffIsScopedAndVersionedAndQueuesOnlyItsOwnModuleMail()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var vendor = await host.CreateVendorAsync(admin, "外协电控厂商", "handoff_vendor", ct);
        var other = await host.CreateVendorAsync(admin, "另一家厂商", "handoff_other", ct);
        var company = await host.CompanyIdOfAsync("handoff_vendor", ct);
        var otherCompany = await host.CompanyIdOfAsync("handoff_other", ct);
        await using (var enable = await host.OpenAsync(ct))
            await enable.ExecuteAsync("UPDATE oem_companies SET allow_electrical_handoff=1 WHERE id IN (@company, @otherCompany)", new { company, otherCompany });
        const string password = "HandoffCc#2026";
        var noticeUser = await host.CreateInternalUserAsync("notice_cc", password, [], null, ct);
        var handoffUser = await host.CreateInternalUserAsync("handoff_to", password, [], null, ct);
        var disabledUser = await host.CreateInternalUserAsync("handoff_disabled", password, [], null, ct);
        var blankEmailUser = await host.CreateInternalUserAsync("handoff_no_email", password, [], null, ct);
        const string ccPath = "/api/v1/outsource/settings/default-cc";
        await admin.PutAsync(ccPath, new
        {
            entries = new[] { new { userId = noticeUser, modules = new[] { "OUTSOURCE_NOTICE" } } }
                .Concat(new[] { handoffUser, disabledUser, blankEmailUser }
                    .Select(userId => new { userId, modules = new[] { "ELECTRICAL_HANDOFF" } })).ToArray(),
        }, ct).Ok();
        var type = new { code = "OEMA", name = "进料+制造", sortNo = 1 };
        var typeId = (await admin.PostAsync("/api/v1/outsource/settings/types", type, ct).Ok()).Id();
        await admin.PutAsync($"/api/v1/outsource/settings/types/{typeId}",
            new { type.code, type.name, type.sortNo, vendorIds = new[] { company } }, ct).Ok();

        ulong id, closedId, oemAccountId;
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("""
                UPDATE users SET status='DISABLED' WHERE id=@disabledUser;
                UPDATE users SET email='' WHERE id=@blankEmailUser;
                INSERT INTO oem_company_contacts(oem_company_id,name,email,sort_no,status,created_at,updated_at,outsource_recipient,transfer_recipient) VALUES
                  (@company,'外协甲','outsourcing@vendor.invalid',0,'DISABLED',UTC_TIMESTAMP(3),UTC_TIMESTAMP(3),1,0),
                  (@company,'外协重复','OUTSOURCING@vendor.invalid',0,'ACTIVE',UTC_TIMESTAMP(3),UTC_TIMESTAMP(3),1,0),
                  (@otherCompany,'外协乙','other@vendor.invalid',0,'ACTIVE',UTC_TIMESTAMP(3),UTC_TIMESTAMP(3),1,0);
                INSERT INTO outsource_customer_aliases(full_name,short_name,manual,updated_at)
                  VALUES('客户电控全称','客户简称',1,UTC_TIMESTAMP(3));
                INSERT INTO outsource_items(work_order_no,serial_no,outsource_date,vendor_id,customer,machine_model,type_code,status,
                  closed_at,created_by,modified_by,modified_at) VALUES
                  ('HANDOFF-1',1,'2026-11-04',@company,'客户电控全称','ST-201L','OEMA','PAUSED',NULL,1,1,'2026-11-07 02:03:04'),
                  ('HANDOFF-CLOSED',2,'2026-11-04',@company,NULL,NULL,'OEMA','NORMAL',UTC_TIMESTAMP(3),1,NULL,NULL),
                  ('HANDOFF-OTHER',3,'2026-11-04',@otherCompany,NULL,NULL,'OEMA','NORMAL',NULL,1,NULL,NULL);
                """, new { company, otherCompany, disabledUser, blankEmailUser });
            id = await conn.ExecuteScalarAsync<ulong>("SELECT id FROM outsource_items WHERE work_order_no='HANDOFF-1'");
            closedId = await conn.ExecuteScalarAsync<ulong>("SELECT id FROM outsource_items WHERE work_order_no='HANDOFF-CLOSED'");
            oemAccountId = await conn.ExecuteScalarAsync<ulong>("SELECT id FROM oem_accounts WHERE employee_no='handoff_vendor'");
        }

        var path = $"/api/v1/oem/outsource-items/{id}/electrical-handoff";
        var closedPath = $"/api/v1/oem/outsource-items/{closedId}/electrical-handoff";
        var handoff = new { expected = false, handoff = true, signerName = "  转交<签名>  " };
        await admin.PostAsync(path, handoff, ct).Status(HttpStatusCode.Forbidden);
        await other.PostAsync(path, handoff, ct).Status(HttpStatusCode.NotFound);
        var closed = await vendor.PostAsync(closedPath, handoff, ct).Status(HttpStatusCode.BadRequest);
        Assert.Equal("已完成的记录不能操作", closed.Json!["message"]!.GetValue<string>());
        var closedWithdraw = await vendor.PostAsync(closedPath, new { expected = true, handoff = false, signerName = "已结案" }, ct)
            .Status(HttpStatusCode.BadRequest);
        Assert.Equal("已完成的记录不能操作", closedWithdraw.Json!["message"]!.GetValue<string>());
        await vendor.PostAsync(path, new { expected = false, handoff = true }, ct).Status(HttpStatusCode.BadRequest);
        await vendor.PostAsync(path, handoff with { signerName = "   " }, ct).Status(HttpStatusCode.BadRequest);
        await vendor.PostAsync(path, handoff with { signerName = new string('字', 33) }, ct).Status(HttpStatusCode.BadRequest);
        await vendor.PostAsync(path, new { handoff = true, signerName = "必须提供期望值" }, ct).Status(HttpStatusCode.BadRequest);
        await vendor.PostAsync(path, new { expected = false, signerName = "必须提供目标值" }, ct).Status(HttpStatusCode.BadRequest);

        const string mailsPath = "/api/v1/outsource/mails";
        var itemIds = new[] { id };
        var preview = await admin.PostAsync(mailsPath + "/preview", new { itemIds }, ct).Ok();
        var originalNoticeId = (await admin.PostAsync(mailsPath + "/send",
            new { itemIds, fingerprint = preview["fingerprint"]!.GetValue<string>(), requestKey = "handoff-initial-notice" }, ct)
            .Ok())["mails"]![0]!.Id();
        string? snapshot;
        await using (var conn = await host.OpenAsync(ct))
            snapshot = await conn.ExecuteScalarAsync<string>("SELECT last_sent_snapshot FROM outsource_items WHERE id=@id", new { id });
        Assert.NotNull(snapshot);

        // Two identical requests against one expected value can persist and queue only one change.
        var attempted = await Task.WhenAll(vendor.PostAsync(path, handoff, ct), vendor.PostAsync(path, handoff, ct));
        var stale = Assert.Single(attempted, x => x.Status == HttpStatusCode.Conflict);
        Assert.Equal(40903, stale.Code);
        var turned = Assert.Single(attempted, x => x.Status == HttpStatusCode.OK).Expect(HttpStatusCode.OK);
        Assert.Equal(id, turned.Id());
        Assert.Equal("PAUSED", turned["status"]!.GetValue<string>());
        Assert.True(turned["electricalHandoff"]!.GetValue<bool>());
        Assert.Equal("是", turned["values"]!["electricalHandoff"]!.GetValue<string>());

        const string itemsPath = "/api/v1/outsource/items";
        var row = (await admin.GetAsync(itemsPath + "?keyword=HANDOFF-1", ct).Ok())["list"]![0]!;
        Assert.Equal("SENT", row["sendStatus"]!.GetValue<string>());
        Assert.True(row["electricalHandoff"]!.GetValue<bool>());
        Assert.Equal("转交<签名>", row["electricalHandoffSigner"]!.GetValue<string>());
        var turnedAt = row["electricalHandoffAt"]!.GetValue<DateTime>();
        Assert.DoesNotContain(row["changedFields"]?.AsArray().Select(x => x!.GetValue<string>()) ?? [], x => x == "electricalHandoff");
        var edited = await admin.PutAsync(itemsPath + "/" + id, new
        {
            vendorId = company, status = "PAUSED", expectedUpdatedAt = row["updatedAt"]!.GetValue<DateTime>(), electricalHandoff = false,
        }, ct).Ok();
        Assert.True(edited["electricalHandoff"]!.GetValue<bool>());
        await admin.PutAsync(itemsPath + "/batch", new
        {
            items = new[] { new { id, expectedUpdatedAt = edited["updatedAt"]!.GetValue<DateTime>() } },
            values = new { electricalHandoff = "false" },
        }, ct).Status(HttpStatusCode.BadRequest);

        using (var export = await admin.Http.GetAsync(itemsPath + "/export?keyword=HANDOFF-1", ct))
        {
            var sheet = await SheetAsync(export, ct);
            Assert.Contains(Cell("转迅得研发电控设计"), sheet, StringComparison.Ordinal);
            Assert.Contains(Cell("是"), sheet, StringComparison.Ordinal);
        }
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM audit_logs WHERE action='OUTSOURCE_EXPORT' AND (actor_realm IS NULL OR actor_realm<>'oem')"));

        var mail = Assert.Single((await admin.GetAsync(mailsPath, ct).Ok())["list"]!.AsArray(), x =>
            x!["kind"]!.GetValue<string>() == "ELECTRICAL_HANDOFF")!;
        var handoffMailId = mail.Id();
        Assert.Equal("QUEUED", mail["status"]!.GetValue<string>());
        Assert.Equal("【转迅得电控】外协电控厂商 工令 HANDOFF-1", mail["subject"]!.GetValue<string>());
        Assert.Equal("外协电控厂商（签名：转交<签名>）", mail["createdByName"]!.GetValue<string>());
        Assert.Equal(["HANDOFF-1"], mail["workOrderNos"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(mail["attachmentName"]);
        Assert.Equal([("TO", "handoff_to@example.invalid", "MODULE"), ("CC", "outsourcing@vendor.invalid", "VENDOR")],
            mail["recipients"]!.AsArray().Select(x =>
                (x!["kind"]!.GetValue<string>(), x["email"]!.GetValue<string>(), x["source"]!.GetValue<string>())));
        await admin.GetAsync($"{mailsPath}/{handoffMailId}/attachment", ct).Status(HttpStatusCode.NotFound);

        await using (var conn = await host.OpenAsync(ct))
        {
            var stored = await conn.QuerySingleAsync<(ulong ModifiedBy, DateTime ModifiedAt, string Snapshot)>(
                "SELECT modified_by,modified_at,last_sent_snapshot FROM outsource_items WHERE id=@id", new { id });
            Assert.Equal((1UL, new DateTime(2026, 11, 7, 2, 3, 4), snapshot), stored);
            var author = await conn.QuerySingleAsync<(ulong? Internal, ulong? Oem)>(
                "SELECT created_by,created_by_oem_account_id FROM outsource_mails WHERE id=@handoffMailId", new { handoffMailId });
            Assert.Equal(((ulong?)null, (ulong?)oemAccountId), author);
        }

        // The mail and sent snapshot still exclude the portal-visible field while its value is yes.
        var unchangedPreview = await admin.PostAsync(mailsPath + "/preview", new { itemIds }, ct).Ok();
        Assert.DoesNotContain("转迅得研发电控设计", unchangedPreview["mails"]![0]!["htmlBody"]!.GetValue<string>(), StringComparison.Ordinal);
        var noticeId = (await admin.PostAsync(mailsPath + "/send", new
        {
            itemIds, fingerprint = unchangedPreview["fingerprint"]!.GetValue<string>(), requestKey = "handoff-second-notice",
        }, ct).Ok())["mails"]![0]!.Id();
        using (var attachment = await admin.Http.GetAsync($"{mailsPath}/{noticeId}/attachment", ct))
        {
            var sheet = await SheetAsync(attachment, ct);
            Assert.DoesNotContain("转迅得研发电控设计", sheet, StringComparison.Ordinal);
        }

        var transport = new CaptureTransport { RefusedAddress = "handoff_to@example.invalid" };
        var smtp = new AppOptions
        {
            Smtp = new() { Host = "smtp.example.invalid", Port = 465, Username = "u", Password = "p", From = "noreply@example.invalid" },
        };
        var audit = host.Service<AuditService>();
        var worker = new OutsourceMailWorker(host.Service<IDbContextFactory<YfDbContext>>(),
            new SmtpSettingsService(host.Service<AppDb>(), smtp, audit), transport, host.Service<OutsourceMailSignal>(), smtp, audit,
            NullLogger<OutsourceMailWorker>.Instance);
        Assert.Equal(3, await worker.RunOnceAsync(ct));
        var failed = Assert.Single((await admin.GetAsync(mailsPath + "?status=FAILED", ct).Ok())["list"]!.AsArray())!;
        Assert.Equal(handoffMailId, failed.Id());
        await using (var conn = await host.OpenAsync(ct))
        {
            var sent = await conn.ExecuteScalarAsync<string>("SELECT last_sent_snapshot FROM outsource_items WHERE id=@id", new { id });
            Assert.DoesNotContain("electricalHandoff", sent, StringComparison.Ordinal);
            Assert.Equal("SENT", await conn.ExecuteScalarAsync<string>("SELECT send_status FROM outsource_items WHERE id=@id", new { id }));
            await conn.ExecuteAsync("UPDATE outsource_items SET status='CANCELLED' WHERE id=@id", new { id });
        }
        // Requeue the failed handoff with its original contents and recipients.
        var retried = await admin.PostAsync($"{mailsPath}/{handoffMailId}/retry", null, ct).Ok();
        Assert.Equal("QUEUED", retried["status"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(mail["recipients"], retried["recipients"]));
        Assert.True(JsonNode.DeepEquals(mail["subject"], retried["subject"]));

        var withdrawn = await vendor.PostAsync(path, new { expected = true, handoff = false, signerName = "撤回签名" }, ct).Ok();
        Assert.Equal("CANCELLED", withdrawn["status"]!.GetValue<string>());
        Assert.False(withdrawn["electricalHandoff"]!.GetValue<bool>());
        Assert.Equal("否", withdrawn["values"]!["electricalHandoff"]!.GetValue<string>());
        var withdrawnRow = (await admin.GetAsync(itemsPath + "?keyword=HANDOFF-1", ct).Ok())["list"]![0]!;
        Assert.Equal("SENT", withdrawnRow["sendStatus"]!.GetValue<string>());
        Assert.Equal("撤回签名", withdrawnRow["electricalHandoffSigner"]!.GetValue<string>());
        Assert.True(withdrawnRow["electricalHandoffAt"]!.GetValue<DateTime>() >= turnedAt);

        var records = (await admin.GetAsync(mailsPath, ct).Ok())["list"]!.AsArray();
        var withdrawMail = Assert.Single(records, x => x!["kind"]!.GetValue<string>() == "ELECTRICAL_HANDOFF_WITHDRAW")!;
        Assert.Equal("【撤回转迅得电控】外协电控厂商 工令 HANDOFF-1", withdrawMail["subject"]!.GetValue<string>());
        Assert.Equal("外协电控厂商（签名：撤回签名）", withdrawMail["createdByName"]!.GetValue<string>());
        Assert.Null(withdrawMail["attachmentName"]);
        Assert.True(JsonNode.DeepEquals(mail["recipients"], withdrawMail["recipients"]));
        Assert.Contains(records, x => x!.Id() == originalNoticeId);

        transport.RefusedAddress = null;
        var originalMessage = Assert.Single(transport.Messages, x => x.Subject == "【转迅得电控】外协电控厂商 工令 HANDOFF-1");
        transport.Messages.Clear();
        Assert.Equal(2, await worker.RunOnceAsync(ct));
        var message = Assert.Single(transport.Messages, x => x.Subject == "【转迅得电控】外协电控厂商 工令 HANDOFF-1");
        Assert.Equal(originalMessage.TextBody, message.TextBody);
        Assert.Equal(originalMessage.HtmlBody, message.HtmlBody);
        Assert.Equal("handoff_to@example.invalid", Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("outsourcing@vendor.invalid", Assert.Single(message.Cc.Mailboxes).Address);
        Assert.Empty(message.Attachments);
        foreach (var value in new[] { "HANDOFF-1", "客户简称", "ST-201L", "OEMA", "外协电控厂商", "转交<签名>",
            turnedAt.AddHours(8).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " (UTC+8)" })
            Assert.Contains(value, message.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("客户电控全称", message.TextBody, StringComparison.Ordinal);
        Assert.DoesNotContain("转交<签名>", message.HtmlBody, StringComparison.Ordinal);
        var withdrawal = Assert.Single(transport.Messages, x => x.Subject == "【撤回转迅得电控】外协电控厂商 工令 HANDOFF-1");
        Assert.Empty(withdrawal.Attachments);
        AssertHandoffLayout(message, "转交<签名>", turnedAt, "已由厂商签名转交迅得电控");
        AssertHandoffLayout(withdrawal, "撤回签名", withdrawnRow["electricalHandoffAt"]!.GetValue<DateTime>(), "签名撤回");

        // The vendor has withdrawn it since, so the handoff notice cannot be sent again even if it had failed.
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE outsource_mails SET status='FAILED' WHERE id=@handoffMailId", new { handoffMailId });
        var overtaken = await admin.PostAsync($"{mailsPath}/{handoffMailId}/retry", null, ct).Status(HttpStatusCode.Conflict);
        Assert.Equal("不能重新发送：工令 HANDOFF-1 的转交状态已改变。这封邮件已过时", overtaken.Json!["message"]!.GetValue<string>());

        // When the last eligible address is removed the item still changes, without creating a fifth mail.
        await admin.PutAsync(ccPath, new { entries = new[] { new { userId = noticeUser, modules = new[] { "OUTSOURCE_NOTICE" } } } }, ct).Ok();
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE outsource_items SET status='NORMAL' WHERE id=@id", new { id });
        var silent = await vendor.PostAsync(path, handoff with { signerName = "无收件人签名" }, ct).Ok();
        Assert.Equal("NORMAL", silent["status"]!.GetValue<string>());
        await using (var conn = await host.OpenAsync(ct))
        {
            var stored = await conn.QuerySingleAsync<(bool Handoff, string Signer, string SendStatus)>(
                "SELECT electrical_handoff,electrical_handoff_signer,send_status FROM outsource_items WHERE id=@id", new { id });
            Assert.Equal((true, "无收件人签名", "SENT"), stored);
            Assert.Equal(4, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM outsource_mails"));
            var changes = await conn.QueryAsync<(string Old, string New, string Source, ulong? Oem, string Signer)>("""
                SELECT old_value,new_value,source,actor_oem_account_id,signer_name
                FROM outsource_item_changes WHERE item_id=@id AND field='electricalHandoff' ORDER BY id
                """, new { id });
            Assert.Equal([("否", "是", "VENDOR", (ulong?)oemAccountId, "转交<签名>"),
                ("是", "否", "VENDOR", (ulong?)oemAccountId, "撤回签名"),
                ("否", "是", "VENDOR", (ulong?)oemAccountId, "无收件人签名")], changes);
            var audits = (await conn.QueryAsync<(string Action, ulong AccountId, string Detail)>("""
                SELECT action,actor_account_id,detail FROM audit_logs WHERE target_id=@targetId AND actor_realm='oem'
                  AND action IN ('OUTSOURCE_ELECTRICAL_HANDOFF','OUTSOURCE_ELECTRICAL_HANDOFF_WITHDRAW') ORDER BY id
                """, new { targetId = id.ToString() })).ToArray();
            Assert.Equal(["OUTSOURCE_ELECTRICAL_HANDOFF", "OUTSOURCE_ELECTRICAL_HANDOFF_WITHDRAW", "OUTSOURCE_ELECTRICAL_HANDOFF"],
                audits.Select(x => x.Action));
            Assert.All(audits, x => Assert.Equal(oemAccountId, x.AccountId));
            Assert.Equal([true, true, false], audits.Select(x => JsonNode.Parse(x.Detail)!["mailQueued"]!.GetValue<bool>()));
        }
    }

    private static void AssertHandoffLayout(MimeMessage message, string signer, DateTime occurredAt, string action)
    {
        var body = XElement.Parse(message.HtmlBody!);
        var paragraphs = body.Elements("p").Select(p => p.Value).ToArray();
        Assert.Equal("迅得电控同仁 您好：", paragraphs[0]);
        Assert.Contains(action, paragraphs[1], StringComparison.Ordinal);
        Assert.Equal("此邮件由系统发送。", paragraphs[^1]);

        string[] headers = ["工令", "客户", "机型", "外发类型", "外发厂商", "签名人", "操作时间"];
        var rows = body.Element("table")!.Elements("tr").ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(headers, rows[0].Elements("th").Select(cell => cell.Value));
        var values = rows[1].Elements("td").Select(cell => cell.Value).ToArray();
        Assert.Equal(headers.Length, values.Length);
        Assert.Equal(signer, values[^2]);
        var time = occurredAt.AddHours(8).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"{time} (UTC+8)", values[^1]);
        Assert.Contains(string.Join(" | ", headers), message.TextBody, StringComparison.Ordinal);
        Assert.Contains(string.Join(" | ", values), message.TextBody, StringComparison.Ordinal);
    }

    private sealed class CaptureTransport : IOutsourceMailTransport
    {
        public List<MimeMessage> Messages { get; } = [];
        public string? RefusedAddress { get; set; }

        public Task<OutsourceTransportResult> SendAsync(SmtpOptions options, MimeMessage message, CancellationToken ct)
        {
            Messages.Add(message);
            var rejected = message.To.Mailboxes.Select(x => x.Address).Where(x => x == RefusedAddress).ToArray();
            return Task.FromResult(new OutsourceTransportResult(rejected));
        }
    }

    private static async Task<string> SheetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(ct)));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return await reader.ReadToEndAsync(ct);
    }

    /// <summary>
    /// 外协清单契约 → 功能规范书按外发类型对厂商开放: a type switched off keeps the specification from its vendors only. A vendor
    /// with both kinds of types loses it per work order; a vendor whose every type is off loses the column. Staff are unaffected.
    /// </summary>
    [Fact(Timeout = 180_000)]
    public async Task TypesThatHideTheSpecificationHideItFromVendorsOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var mixed = await host.CreateVendorAsync(admin, "两种类型厂商", "spec_mixed", ct);
        var mixedCompany = await host.CompanyIdOfAsync("spec_mixed", ct);
        var hiddenOnly = await host.CreateVendorAsync(admin, "只做不可看厂商", "spec_hidden_only", ct);
        var hiddenOnlyCompany = await host.CompanyIdOfAsync("spec_hidden_only", ct);
        const string typesPath = "/api/v1/outsource/settings/types";
        var shown = await admin.PostAsync(typesPath, new { code = "SPECSHOWN", name = "可看类型", sortNo = 1, vendorIds = new[] { mixedCompany } }, ct).Ok();
        var hidden = await admin.PostAsync(typesPath, new
        {
            code = "SPECHIDDEN", name = "不可看类型", sortNo = 2, vendorIds = new[] { mixedCompany, hiddenOnlyCompany }, vendorSpecVisible = false,
        }, ct).Ok();
        Assert.True(shown["vendorSpecVisible"]!.GetValue<bool>());
        Assert.False(hidden["vendorSpecVisible"]!.GetValue<bool>());
        var hiddenId = hidden.Id();
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("""
                INSERT INTO outsource_items(work_order_no,serial_no,outsource_date,vendor_id,type_code,status,created_by) VALUES
                  ('SPEC-SHOWN',1,'2026-12-01',@mixed,'SPECSHOWN','NORMAL',1),
                  ('SPEC-HIDDEN',2,'2026-12-01',@mixed,'spechidden【旧名称】','NORMAL',1),
                  ('SPEC-NOTYPE',3,'2026-12-01',@mixed,NULL,'NORMAL',1),
                  ('SPEC-PLAIN',4,'2026-12-01',@mixed,'SPECSHOWN','NORMAL',1),
                  ('SPEC-HIDDEN-EMPTY',5,'2026-12-01',@mixed,'SPECHIDDEN','NORMAL',1),
                  ('SPEC-ONLY-HIDDEN',6,'2026-12-01',@hiddenOnly,'SPECHIDDEN','NORMAL',1),
                  ('SPEC-ONLY-NOTYPE',7,'2026-12-01',@hiddenOnly,NULL,'NORMAL',1),
                  ('SPEC-UNKNOWN',8,'2026-12-01',@mixed,'NOTINDICT','NORMAL',1);
                INSERT INTO mes_function_specs(work_order_no,specification_id,specification_name,work_id,label_json,approved,fingerprint,fetched_at) VALUES
                  ('SPEC-SHOWN','1','规范-甲','2','{}',0,'f',UTC_TIMESTAMP(3)),
                  ('SPEC-HIDDEN','3','规范-乙','4','{}',0,'f',UTC_TIMESTAMP(3)),
                  ('SPEC-NOTYPE','5','规范-丙','6','{}',0,'f',UTC_TIMESTAMP(3)),
                  ('SPEC-ONLY-HIDDEN','7','规范-丁','8','{}',0,'f',UTC_TIMESTAMP(3)),
                  ('SPEC-UNKNOWN','9','规范-戊','10','{}',0,'f',UTC_TIMESTAMP(3));
                """, new { mixed = mixedCompany, hiddenOnly = hiddenOnlyCompany });

        async Task<Dictionary<string, (ulong Id, string? Spec)>> InternalAsync(string query = "")
        {
            var page = await admin.GetAsync("/api/v1/outsource/items?pageSize=100" + query, ct).Ok();
            return page["list"]!.AsArray().ToDictionary(row => row!["workOrderNo"]!.GetValue<string>(),
                row => (row!["id"]!.GetValue<ulong>(), row["functionSpec"]?.GetValue<string>()));
        }
        async Task<(bool Column, Dictionary<string, string?> Specs)> PortalAsync(ApiClient client)
        {
            var page = await client.GetAsync("/api/v1/oem/outsource-items", ct).Ok();
            var column = page["columns"]!.AsArray().Any(x => x!["key"]!.GetValue<string>() == OutsourceBuiltInFields.FunctionSpecKey);
            var rows = page["list"]!.AsArray();
            // Without the column no row carries the value either.
            if (!column) Assert.All(rows, row => Assert.False(row!["values"]!.AsObject().ContainsKey(OutsourceBuiltInFields.FunctionSpecKey)));
            return (column, rows.ToDictionary(row => row!["values"]!["workOrderNo"]!.GetValue<string>(),
                row => row!["values"]![OutsourceBuiltInFields.FunctionSpecKey]?.GetValue<string>()));
        }

        // Internal staff with outsource:spec_view see every specification, whatever the type, and the name filter finds them all.
        var items = await InternalAsync();
        Assert.Equal(("规范-甲", "规范-乙", "规范-丙", "规范-丁"),
            (items["SPEC-SHOWN"].Spec, items["SPEC-HIDDEN"].Spec, items["SPEC-NOTYPE"].Spec, items["SPEC-ONLY-HIDDEN"].Spec));
        var filter = "&columnFilters=" + Uri.EscapeDataString("""{"functionSpec":"规范-"}""");
        Assert.Equal(["SPEC-HIDDEN", "SPEC-NOTYPE", "SPEC-ONLY-HIDDEN", "SPEC-SHOWN", "SPEC-UNKNOWN"], (await InternalAsync(filter)).Keys.Order(StringComparer.Ordinal));
        Assert.Null((await admin.GetAsync($"/api/v1/outsource/items/{items["SPEC-HIDDEN-EMPTY"].Id}/function-spec", ct).Ok())["name"]?.GetValue<string>());

        // A vendor with both kinds keeps the column and loses the specification of the hidden type's work orders only.
        var portal = await PortalAsync(mixed);
        Assert.True(portal.Column);
        // A missing or unknown type has no switch that opens it: it stays closed too.
        Assert.Equal(("规范-甲", null, null, null),
            (portal.Specs["SPEC-SHOWN"], portal.Specs["SPEC-HIDDEN"], portal.Specs["SPEC-NOTYPE"], portal.Specs["SPEC-UNKNOWN"]));
        foreach (var closed in new[] { "SPEC-NOTYPE", "SPEC-UNKNOWN" })
            await mixed.GetAsync($"/api/v1/oem/outsource-items/{items[closed].Id}/function-spec", ct).Status(HttpStatusCode.Forbidden);
        var refused = await mixed.GetAsync($"/api/v1/oem/outsource-items/{items["SPEC-HIDDEN"].Id}/function-spec", ct).Status(HttpStatusCode.Forbidden);
        Assert.Equal(OutsourceVendorSpecRule.HiddenMessage, refused.Json?["message"]?.GetValue<string>());
        await mixed.GetAsync($"/api/v1/oem/outsource-items/{items["SPEC-HIDDEN-EMPTY"].Id}/function-spec/files/{OutsourceFunctionSpecService.ExportFileId}/content", ct)
            .Status(HttpStatusCode.Forbidden);
        // A visible type passes the gate (this work order simply has no specification yet).
        Assert.Null((await mixed.GetAsync($"/api/v1/oem/outsource-items/{items["SPEC-PLAIN"].Id}/function-spec", ct).Ok())["name"]?.GetValue<string>());
        var mixedSheet = await SheetAsync(await mixed.Http.GetAsync("/api/v1/oem/outsource-items/export", ct), ct);
        Assert.Contains(Cell(OutsourceBuiltInFields.FunctionSpecLabel), mixedSheet, StringComparison.Ordinal);
        Assert.Contains(Cell("规范-甲"), mixedSheet, StringComparison.Ordinal);
        Assert.DoesNotContain("规范-乙", mixedSheet, StringComparison.Ordinal);

        // A vendor whose every type is hidden has no column, in the list or the export, and no route, even for a work order without a type.
        var only = await PortalAsync(hiddenOnly);
        Assert.False(only.Column);
        Assert.Equal(["SPEC-ONLY-HIDDEN", "SPEC-ONLY-NOTYPE"], only.Specs.Keys.Order(StringComparer.Ordinal));
        await hiddenOnly.GetAsync($"/api/v1/oem/outsource-items/{items["SPEC-ONLY-NOTYPE"].Id}/function-spec", ct).Status(HttpStatusCode.Forbidden);
        var onlySheet = await SheetAsync(await hiddenOnly.Http.GetAsync("/api/v1/oem/outsource-items/export", ct), ct);
        Assert.DoesNotContain(Cell(OutsourceBuiltInFields.FunctionSpecLabel), onlySheet, StringComparison.Ordinal);
        Assert.DoesNotContain("规范-丁", onlySheet, StringComparison.Ordinal);

        // Renaming a code that work orders carry would open or cut off their specification: refused. A change of case only is not a rename.
        await admin.PutAsync($"{typesPath}/{hiddenId}", new { code = "SPECOTHER", name = "不可看类型", sortNo = 2 }, ct).Status(HttpStatusCode.Conflict);
        await admin.PutAsync($"{typesPath}/{hiddenId}", new { code = "SpecHidden", name = "不可看类型", sortNo = 2 }, ct).Ok();
        var unused = await admin.PostAsync(typesPath, new { code = "SPECUNUSED", name = "没有工令", sortNo = 3 }, ct).Ok();
        await admin.PutAsync($"{typesPath}/{unused.Id()}", new { code = "SPECRENAMED", name = "没有工令", sortNo = 3 }, ct).Ok();

        // Leaving the switch out keeps it; disabling the type keeps hiding the specification from its vendors.
        var kept = await admin.PutAsync($"{typesPath}/{hiddenId}", new { code = "SPECHIDDEN", name = "不可看类型", sortNo = 2, status = "DISABLED" }, ct).Ok();
        Assert.Equal(("DISABLED", false), (kept["status"]!.GetValue<string>(), kept["vendorSpecVisible"]!.GetValue<bool>()));
        Assert.Null((await PortalAsync(mixed)).Specs["SPEC-HIDDEN"]);
        Assert.False((await PortalAsync(hiddenOnly)).Column);

        var opened = await admin.PutAsync($"{typesPath}/{hiddenId}", new { code = "SPECHIDDEN", name = "不可看类型", sortNo = 2, vendorSpecVisible = true }, ct).Ok();
        Assert.True(opened["vendorSpecVisible"]!.GetValue<bool>());
        Assert.Equal("规范-乙", (await PortalAsync(mixed)).Specs["SPEC-HIDDEN"]);
        var reopened = await PortalAsync(hiddenOnly);
        Assert.True(reopened.Column);
        Assert.Equal("规范-丁", reopened.Specs["SPEC-ONLY-HIDDEN"]);
        await using (var conn = await host.OpenAsync(ct))
        {
            var detail = await conn.ExecuteScalarAsync<string>("""
                SELECT detail FROM audit_logs WHERE action='OUTSOURCE_TYPE_UPDATE' AND target_id=@id ORDER BY id DESC LIMIT 1
                """, new { id = hiddenId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            var change = Assert.Single(JsonNode.Parse(detail!)!["changes"]!.AsArray(), item => item!["field"]!.GetValue<string>() == "vendorSpecVisible")!;
            Assert.Equal((OutsourceSettingsService.VendorSpecTitle, "不可看", "可看"),
                (change["label"]!.GetValue<string>(), change["before"]!.GetValue<string>(), change["after"]!.GetValue<string>()));
        }
    }

    private static string Cell(string text) => $"<t xml:space=\"preserve\">{text}</t>";
}
