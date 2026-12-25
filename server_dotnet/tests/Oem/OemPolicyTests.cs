using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Yf.Api.Modules.Oem.Policies;
using Yf.Api.Modules.Oem.Transfers;

namespace Yf.Api.Tests.Oem;

/// <summary>Approval templates, retention templates and OEM parameter pages over HTTP.</summary>
public sealed class OemPolicyTests
{
    [Fact]
    public void ValidationSettingsReplaceScannerAndVirusDatabaseSettings()
    {
        var settings = new OemSettings(new Dictionary<string, string?>
        {
            [OemSettingCatalog.ValidationMaxRetries] = "7",
        });
        Assert.Equal(7, settings.ValidationMaxRetries);
        Assert.All(OemSettingCatalog.All.Where(item => item.Key.Contains("archive_", StringComparison.Ordinal)),
            item => Assert.True(item.Key.StartsWith("oem.validation.", StringComparison.Ordinal), item.Key));
        Assert.DoesNotContain(OemSettingCatalog.All, item => item.Key.StartsWith("oem.scan.", StringComparison.Ordinal));
        Assert.False(OemSettingCatalog.TryGet("oem.scan.max_signature_age_hours", out _));
        Assert.False(OemSettingCatalog.TryGet("oem.scan.block_on_stale_signatures", out _));
    }

    [Fact(Timeout = 180_000)]
    public async Task FlowTemplatesAreValidatedScopedPreviewedAndVersioned()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var org = await host.CreateOrgPathAsync("电装", ct);
        var otherOrg = await host.CreateOrgPathAsync("机加", ct);
        var leader = await host.CreateInternalUserAsync("dz_leader", "Leader#2026x", ["oem:flow_approve"], org.Section, ct);
        var sender = await host.CreateInternalUserAsync("dz_sender", "Sender#2026x", ["oem:transfer_create"], org.Section, ct);
        var reviewer = await host.CreateInternalUserAsync("qa_reviewer", "Review#2026x", ["oem:flow_approve"], otherOrg.Section, ct);
        var noPermission = await host.CreateInternalUserAsync("no_perm", "NoPerm#2026x", [], otherOrg.Section, ct);
        var directStaff = await host.CreateInternalUserAsync("dept_direct", "Direct#2026x", ["oem:transfer_create"], org.Department, ct);

        // The seeded default template exists and routes to the section leader.
        var templates = (await admin.GetAsync("/api/v1/oem/flow-templates", ct).Ok()).AsArray();
        var defaultTemplate = Assert.Single(templates)!;
        Assert.True(defaultTemplate["isDefault"]!.GetValue<bool>());

        // Preview: no leader configured yet -> explained failure.
        var preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={sender}", ct).Ok();
        Assert.False(preview["ok"]!.GetValue<bool>());
        Assert.Contains("未配置主管", preview["reason"]!.GetValue<string>());
        await admin.PutAsync($"/api/v1/admin/departments/{org.Section}/leader", new { leaderUserId = leader }, ct).Ok();
        preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={sender}", ct).Ok();
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.Equal("dz_leader", preview["nodes"]![0]!["approvers"]![0]!["employeeNo"]!.GetValue<string>());

        // Leader sending with the default template: SKIP policy -> no approval needed.
        preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={leader}", ct).Ok();
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.False(preview["requiresApproval"]!.GetValue<bool>());

        // Staff directly under a department are above section level: no approval, even with no leader on the chain.
        preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={directStaff}", ct).Ok();
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.False(preview["requiresApproval"]!.GetValue<bool>());
        Assert.Equal("ABOVE_SECTION", preview["nodes"]![0]!["skipReason"]!.GetValue<string>());
        var departmentLeader = await host.CreateInternalUserAsync("dz_dept_leader", "Leader#2026x", ["oem:flow_approve"], org.Department, ct);
        await admin.PutAsync($"/api/v1/admin/departments/{org.Department}/leader", new { leaderUserId = departmentLeader }, ct).Ok();
        // A section leader is a supervisor: the superior node is skipped even when the department has a leader.
        preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={leader}", ct).Ok();
        Assert.False(preview["requiresApproval"]!.GetValue<bool>());
        Assert.True(preview["nodes"]![0]!["skipped"]!.GetValue<bool>());
        await admin.PutAsync($"/api/v1/admin/departments/{org.Department}/leader", new { leaderUserId = (ulong?)null }, ct).Ok();

        // Node validation: an approver without oem:flow_approve is rejected.
        await admin.PostAsync("/api/v1/oem/flow-templates", new
        {
            name = "电装专用", isDefault = false,
            nodes = new[] { new { name = "质量会签", approverSource = "SPECIFIED_USERS", approvalMode = "ALL", selfPolicy = "BLOCK", enabled = true, approverUserIds = new[] { reviewer, noPermission }, fallbackUserIds = Array.Empty<ulong>() } },
        }, ct).Status(HttpStatusCode.BadRequest);
        // A specified-user node that falls back to designated approvers still needs some.
        await admin.PostAsync("/api/v1/oem/flow-templates", new
        {
            name = "电装专用", isDefault = false,
            nodes = new[] { new { name = "质量", approverSource = "SPECIFIED_USERS", approvalMode = "ANY", selfPolicy = "DESIGNATED", enabled = true, approverUserIds = new[] { reviewer }, fallbackUserIds = Array.Empty<ulong>() } },
        }, ct).Status(HttpStatusCode.BadRequest);

        var created = await admin.PostAsync("/api/v1/oem/flow-templates", new
        {
            name = "电装专用", isDefault = false, departmentIds = new[] { org.Department },
            nodes = new object[]
            {
                new { name = "课别主管", approverSource = "DIRECT_LEADER", approvalMode = "SINGLE", selfPolicy = "DESIGNATED", enabled = true, approverUserIds = Array.Empty<ulong>(), fallbackUserIds = new[] { reviewer } },
                new { name = "质量确认", approverSource = "SPECIFIED_USERS", approvalMode = "ANY", selfPolicy = "BLOCK", enabled = true, approverUserIds = new[] { reviewer }, fallbackUserIds = Array.Empty<ulong>() },
            },
        }, ct).Ok();
        var templateId = created.Id();
        Assert.Equal(2, created["nodes"]!.AsArray().Count);

        // The superior node ignores the submitted self policy and fallbacks: a supervisor sending skips it.
        Assert.Equal("SKIP", created["nodes"]![0]!["selfPolicy"]!.GetValue<string>());
        Assert.Empty(created["nodes"]![0]!["fallbacks"]!.AsArray());

        // The department-scoped template now applies to the sender; the leader sending skips every node,
        // the specified reviewer included.
        preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={sender}", ct).Ok();
        Assert.Equal(templateId, preview["template"]!.Id());
        Assert.Equal(org.Department, preview["matchedScope"]!.Id());
        Assert.Equal("qa_reviewer", preview["nodes"]![1]!["approvers"]![0]!["employeeNo"]!.GetValue<string>());
        preview = await admin.GetAsync($"/api/v1/oem/flow-templates/preview?userId={leader}", ct).Ok();
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.False(preview["requiresApproval"]!.GetValue<bool>());
        Assert.All(preview["nodes"]!.AsArray(), node => Assert.True(node!["skipped"]!.GetValue<bool>()));

        // Another template cannot claim the same organisation.
        await admin.PostAsync("/api/v1/oem/flow-templates", new
        {
            name = "冲突模板", isDefault = false, departmentIds = new[] { org.Department },
            nodes = new[] { new { name = "主管", approverSource = "DIRECT_LEADER", approvalMode = "SINGLE", selfPolicy = "SKIP", enabled = true, approverUserIds = Array.Empty<ulong>(), fallbackUserIds = Array.Empty<ulong>() } },
        }, ct).Status(HttpStatusCode.Conflict);
        await admin.PostAsync("/api/v1/oem/flow-templates", new
        {
            name = "机加专用", isDefault = false, departmentIds = new[] { otherOrg.Department },
            nodes = new[] { new { name = "主管", approverSource = "DIRECT_LEADER", approvalMode = "SINGLE", selfPolicy = "SKIP", enabled = true, approverUserIds = Array.Empty<ulong>(), fallbackUserIds = Array.Empty<ulong>() } },
        }, ct).Ok();

        // Optimistic concurrency and default-template rules.
        var version = created["version"]!.GetValue<ulong>();
        await admin.PutAsync($"/api/v1/oem/flow-templates/{templateId}/definition", new
        {
            name = "电装专用改", status = "ACTIVE", isDefault = false, version,
            departmentIds = new[] { otherOrg.Department },
            nodes = new[] { new { name = "不应落库", approverSource = "SPECIFIED_USERS", approvalMode = "ANY", selfPolicy = "BLOCK", enabled = true, approverUserIds = new[] { reviewer }, fallbackUserIds = Array.Empty<ulong>() } },
        }, ct).Status(HttpStatusCode.Conflict);
        var unchanged = await admin.GetAsync($"/api/v1/oem/flow-templates/{templateId}", ct).Ok();
        Assert.Equal(version, unchanged["version"]!.GetValue<ulong>());
        Assert.Equal("课别主管", unchanged["nodes"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(org.Department, unchanged["scopes"]![0]!.Id());

        var replaced = await admin.PutAsync($"/api/v1/oem/flow-templates/{templateId}/definition", new
        {
            name = "电装专用", status = "ACTIVE", isDefault = false, version,
            departmentIds = new[] { org.Department },
            nodes = new object[]
            {
                new { name = "课别主管", approverSource = "DIRECT_LEADER", approvalMode = "SINGLE", selfPolicy = "DESIGNATED", enabled = true, approverUserIds = Array.Empty<ulong>(), fallbackUserIds = new[] { reviewer } },
                new { name = "质量确认", approverSource = "SPECIFIED_USERS", approvalMode = "ANY", selfPolicy = "BLOCK", enabled = true, approverUserIds = new[] { reviewer }, fallbackUserIds = Array.Empty<ulong>() },
            },
        }, ct).Ok();
        version = replaced["version"]!.GetValue<ulong>();
        await admin.PutAsync($"/api/v1/oem/flow-templates/{templateId}/scopes", new { departmentIds = new[] { org.Section }, version = version + 5 }, ct)
            .Status(HttpStatusCode.Conflict);
        var rescoped = await admin.PutAsync($"/api/v1/oem/flow-templates/{templateId}/scopes", new { departmentIds = new[] { org.Section }, version }, ct).Ok();
        Assert.Equal(version + 1, rescoped["version"]!.GetValue<ulong>());
        await admin.PutAsync($"/api/v1/oem/flow-templates/{defaultTemplate.Id()}",
            new { name = defaultTemplate["name"]!.GetValue<string>(), status = "DISABLED", isDefault = true, version = defaultTemplate["version"]!.GetValue<ulong>() }, ct)
            .Status(HttpStatusCode.BadRequest);
        var promoted = await admin.PutAsync($"/api/v1/oem/flow-templates/{templateId}",
            new { name = "电装专用", status = "ACTIVE", isDefault = true, version = version + 1 }, ct).Ok();
        Assert.True(promoted["isDefault"]!.GetValue<bool>());
        var list = (await admin.GetAsync("/api/v1/oem/flow-templates", ct).Ok()).AsArray();
        Assert.Single(list, item => item!["isDefault"]!.GetValue<bool>());

        // Only holders of oem:flow_template_manage may see or change templates.
        var senderClient = await host.LoginInternalAsync("dz_sender", "Sender#2026x", ct);
        await senderClient.GetAsync("/api/v1/oem/flow-templates", ct).Status(HttpStatusCode.Forbidden);
        var approverOptions = (await admin.GetAsync("/api/v1/oem/approver-options?keyword=reviewer", ct).Ok()).AsArray();
        Assert.Single(approverOptions);
    }

    [Fact(Timeout = 180_000)]
    public async Task RetentionTemplatesAndParameterPagesEnforceTheirOwnPermissions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);

        await admin.PostAsync("/api/v1/oem/retention-templates", new { name = "下载后删除", mode = "AFTER_FIRST_RECEIPT", releaseTtlMinutes = 60, receiptGraceMinutes = 60 }, ct)
            .Status(HttpStatusCode.BadRequest);
        var created = await admin.PostAsync("/api/v1/oem/retention-templates",
            new { name = "下载后 1 天或 7 天内删除", mode = "FIRST_RECEIPT_OR_DEADLINE", releaseTtlMinutes = 7 * 24 * 60, receiptGraceMinutes = 24 * 60 }, ct).Ok();
        Assert.Contains("最迟发布 7 天", created["summary"]!.GetValue<string>());

        // Creating a policy makes it the only active policy and keeps older rows as disabled history.
        var keep = (await admin.GetAsync("/api/v1/oem/retention-templates", ct).Ok()).AsArray().Single(item => item!["mode"]!.GetValue<string>() == "KEEP")!;
        Assert.Equal("DISABLED", keep["status"]!.GetValue<string>());
        var options = (await admin.GetAsync("/api/v1/oem/retention-template-options", ct).Ok()).AsArray();
        Assert.Equal([created.Id()], options.Select(item => item!.Id()));

        // Enabling one policy atomically disables the previous policy, and the only active policy cannot be disabled.
        var activatedKeep = await admin.PutAsync($"/api/v1/oem/retention-templates/{keep.Id()}", new
        {
            name = "不自动删除", mode = "KEEP", status = "ACTIVE", version = keep["version"]!.GetValue<ulong>(),
        }, ct).Ok();
        var createdAfterSwitch = (await admin.GetAsync("/api/v1/oem/retention-templates", ct).Ok()).AsArray()
            .Single(item => item!.Id() == created.Id())!;
        Assert.Equal("DISABLED", createdAfterSwitch["status"]!.GetValue<string>());
        await admin.PutAsync($"/api/v1/oem/retention-templates/{keep.Id()}", new
        {
            name = "不自动删除", mode = "KEEP", status = "DISABLED", version = activatedKeep["version"]!.GetValue<ulong>(),
        }, ct).Status(HttpStatusCode.BadRequest);

        // Legacy duplicate-active data is read deterministically by lowest id, then the next management write repairs it.
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE oem_retention_templates SET status='ACTIVE' WHERE id=@id", new { id = created.Id() });
        options = (await admin.GetAsync("/api/v1/oem/retention-template-options", ct).Ok()).AsArray();
        Assert.Equal([keep.Id()], options.Select(item => item!.Id()));
        var repaired = await admin.PutAsync($"/api/v1/oem/retention-templates/{created.Id()}", new
        {
            name = createdAfterSwitch["name"]!.GetValue<string>(), mode = "FIRST_RECEIPT_OR_DEADLINE",
            releaseTtlMinutes = 7 * 24 * 60, receiptGraceMinutes = 24 * 60,
            status = "ACTIVE", version = createdAfterSwitch["version"]!.GetValue<ulong>(),
        }, ct).Ok();
        Assert.Equal("ACTIVE", repaired["status"]!.GetValue<string>());
        options = (await admin.GetAsync("/api/v1/oem/retention-template-options", ct).Ok()).AsArray();
        Assert.Equal([created.Id()], options.Select(item => item!.Id()));

        // OEM accounts see the same single effective option.
        var companyId = (await admin.PostAsync("/api/v1/oem/companies", new { name = "厂商C" }, ct).Ok()).Id();
        await admin.PostAsync($"/api/v1/oem/companies/{companyId}/accounts",
            new { employeeNo = "vendor_c", password = "Vendor#2026" }, ct).Ok();
        var vendor = await host.LoginOemAsync("vendor_c", "Vendor#2026", ct);
        await vendor.PutAsync("/api/v1/oem/auth/password", new { oldPassword = "Vendor#2026", newPassword = "Vendor#2027x" }, ct).Ok();
        vendor = await host.LoginOemAsync("vendor_c", "Vendor#2027x", ct);
        options = (await vendor.GetAsync("/api/v1/oem/retention-template-options", ct).Ok()).AsArray();
        Assert.Equal([created.Id()], options.Select(item => item!.Id()));
        await vendor.GetAsync("/api/v1/oem/retention-templates", ct).Status(HttpStatusCode.Forbidden);

        // File-policy and notify pages are separate permissions and separate key groups.
        await host.CreateInternalUserAsync("file_admin", "FileAdm#2026x", ["oem:file_policy_manage"], null, ct);
        var fileAdmin = await host.LoginInternalAsync("file_admin", "FileAdm#2026x", ct);
        var files = (await fileAdmin.GetAsync("/api/v1/oem/file-policies", ct).Ok()).AsArray();
        Assert.Contains(files, item => item!["key"]!.GetValue<string>() == "oem.upload.max_file_size");
        Assert.DoesNotContain(files, item => item!["key"]!.GetValue<string>().StartsWith("oem.notify", StringComparison.Ordinal));
        Assert.Contains(files, item => item!["key"]!.GetValue<string>() == OemSettingCatalog.ValidationMaxRetries);
        Assert.DoesNotContain(files, item => item!["key"]!.GetValue<string>().StartsWith("oem.scan.", StringComparison.Ordinal));
        await fileAdmin.GetAsync("/api/v1/oem/notify-policies", ct).Status(HttpStatusCode.Forbidden);
        var updated = (await fileAdmin.PutAsync("/api/v1/oem/file-policies",
            new { items = new[] { new { key = "oem.upload.allowed_exts.oem_to_internal", value = "STEP, pdf" } } }, ct).Ok()).AsArray();
        Assert.Equal("pdf,step", updated.Single(item => item!["key"]!.GetValue<string>() == "oem.upload.allowed_exts.oem_to_internal")!["value"]!.GetValue<string>());
        await fileAdmin.PutAsync("/api/v1/oem/file-policies", new { items = new[] { new { key = "oem.notify.enabled", value = "false" } } }, ct)
            .Status(HttpStatusCode.BadRequest);
        await fileAdmin.PutAsync("/api/v1/oem/file-policies", new { items = new[] { new { key = "oem.storage.reconcile_required", value = "x" } } }, ct)
            .Status(HttpStatusCode.BadRequest);
        await fileAdmin.PutAsync("/api/v1/oem/file-policies", new { items = new[] { new { key = OemSettingCatalog.ValidationMaxRetries, value = "99" } } }, ct)
            .Status(HttpStatusCode.BadRequest);
        var validation = (await fileAdmin.PutAsync("/api/v1/oem/file-policies",
            new { items = new[] { new { key = OemSettingCatalog.ValidationMaxRetries, value = "7" } } }, ct).Ok()).AsArray();
        Assert.Equal("7", validation.Single(item => item!["key"]!.GetValue<string>() == OemSettingCatalog.ValidationMaxRetries)!["value"]!.GetValue<string>());
        var notify = (await admin.PutAsync("/api/v1/oem/notify-policies", new { items = new[] { new { key = "oem.notify.event.receipt", value = "true" } } }, ct).Ok()).AsArray();
        Assert.Equal("true", notify.Single(item => item!["key"]!.GetValue<string>() == "oem.notify.event.receipt")!["value"]!.GetValue<string>());
    }

    [Fact(Timeout = 240_000)]
    public async Task SavingAPolicyMatchesTheStrategyForEveryModeAndSkipsPurgedTransfers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var admin = await host.LoginAdminAsync(ct);
        var companyId = (await admin.PostAsync("/api/v1/oem/companies", new { name = "厂商R" }, ct).Ok()).Id();
        await using var db = await host.OpenAsync(ct);
        // 71001 pending; 71002 released, one file downloaded and one not; 71003 released with one purged and one lost file;
        // 71004 released with every file purged.
        await db.ExecuteAsync("""
            INSERT INTO oem_transfers(id,direction,oem_company_id,title,lifecycle_status,retention_template_id,retention_mode,
                sent_at,released_at,files_purged,created_at,updated_at,concurrency_version)
            SELECT s.id,'INTERNAL_TO_OEM',@companyId,'策略应用',s.status,t.id,'KEEP',s.sent,s.released,s.purged,s.sent,s.sent,5
            FROM (SELECT 71001 AS id,'SEALED' AS status,UTC_TIMESTAMP(3) - INTERVAL 1 DAY AS sent,NULL AS released,0 AS purged
                  UNION ALL SELECT 71002,'RELEASED',UTC_TIMESTAMP(3) - INTERVAL 3 DAY,UTC_TIMESTAMP(3) - INTERVAL 2 DAY,0
                  UNION ALL SELECT 71003,'RELEASED',UTC_TIMESTAMP(3) - INTERVAL 3 DAY,UTC_TIMESTAMP(3) - INTERVAL 2 DAY,0
                  UNION ALL SELECT 71004,'RELEASED',UTC_TIMESTAMP(3) - INTERVAL 9 DAY,UTC_TIMESTAMP(3) - INTERVAL 8 DAY,1) s
            JOIN oem_retention_templates t ON t.mode='KEEP';
            INSERT INTO oem_transfer_files(id,transfer_id,original_name,stored_name,ext,size_bytes,sha256,storage_path,payload_status,
                scan_status,first_recipient_download_at,purge_due_at,purge_reason,purge_attempt_count,concurrency_version,created_at,updated_at)
            SELECT s.id,s.transfer_id,'a.pdf',CONCAT('s',s.id),'pdf',1,REPEAT('a',64),CONCAT('p/',s.id),s.payload,'VALID',s.receipt,s.due,s.reason,
                0,5,UTC_TIMESTAMP(3),UTC_TIMESTAMP(3)
            FROM (SELECT 72001 AS id,71001 AS transfer_id,'QUARANTINED' AS payload,NULL AS receipt,NULL AS due,NULL AS reason
                  UNION ALL SELECT 72002,71002,'AVAILABLE',UTC_TIMESTAMP(3) - INTERVAL 1 DAY,NULL,NULL
                  UNION ALL SELECT 72003,71002,'AVAILABLE',NULL,NULL,NULL
                  UNION ALL SELECT 72004,71002,'AVAILABLE',NULL,UTC_TIMESTAMP(3) + INTERVAL 9 DAY,'BLOCKED'
                  UNION ALL SELECT 72005,71003,'PURGED',NULL,UTC_TIMESTAMP(3) - INTERVAL 1 DAY,'RETENTION'
                  UNION ALL SELECT 72006,71003,'STORAGE_LOST',NULL,NULL,NULL
                  UNION ALL SELECT 72007,71004,'PURGED',NULL,UTC_TIMESTAMP(3) - INTERVAL 7 DAY,'RETENTION') s;
            """, new { companyId });
        const string UntouchedSql = "SELECT id,purge_due_at,purge_reason,concurrency_version,updated_at FROM oem_transfer_files WHERE id NOT IN(72002,72003) ORDER BY id";
        const string EndedSql = "SELECT retention_template_id,retention_mode,release_ttl_minutes,expires_at,concurrency_version,updated_at FROM oem_transfers WHERE id=71004";
        var untouchedFiles = (await db.QueryAsync<(ulong, DateTime?, string?, ulong, DateTime)>(UntouchedSql)).ToArray();
        var ended = await db.QuerySingleAsync<(ulong, string, uint?, DateTime?, ulong, DateTime)>(EndedSql);

        const uint Day = 24 * 60;
        // Shorter and longer than the time already passed, so both ends of "earliest" and both sides of now are hit.
        (string Mode, uint? Ttl, uint? Grace, int Files, int Due)[] policies =
        [
            (RetentionModes.AfterRelease, 5 * Day, null, 2, 0),
            (RetentionModes.AfterFirstReceipt, null, 60, 2, 1),
            (RetentionModes.FirstReceiptOrDeadline, 10 * Day, 3 * Day, 2, 0),
            (RetentionModes.FirstReceiptOrDeadline, Day, 3 * Day, 2, 2),
            (RetentionModes.Keep, null, null, 2, 0),
        ];
        var version = 5UL;
        foreach (var policy in policies)
        {
            var body = new { name = $"策略{version}", mode = policy.Mode, releaseTtlMinutes = policy.Ttl, receiptGraceMinutes = policy.Grace };
            var impact = await admin.PostAsync("/api/v1/oem/retention-templates/impact", body, ct).Ok();
            Assert.Equal((3, policy.Files, policy.Due),
                (impact["transfers"]!.GetValue<int>(), impact["files"]!.GetValue<int>(), impact["immediatelyDue"]!.GetValue<int>()));
            var saved = await admin.PostAsync("/api/v1/oem/retention-templates", body, ct).Ok();
            version++;
            // The save reports what the preview promised, and nothing is left to change.
            var audited = System.Text.Json.Nodes.JsonNode.Parse((await db.QuerySingleAsync<string>(
                "SELECT detail FROM audit_logs WHERE action='OEM_RETENTION_TEMPLATE_CREATE' ORDER BY id DESC LIMIT 1")))!.ToJsonString();
            Assert.Contains($"\"files\":{policy.Files}", audited, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"\"immediatelyDue\":{policy.Due}", audited, StringComparison.OrdinalIgnoreCase);
            var after = await admin.PostAsync("/api/v1/oem/retention-templates/impact", body, ct).Ok();
            Assert.Equal(0, after["transfers"]!.GetValue<int>() + after["files"]!.GetValue<int>());

            var snapshot = new RetentionSnapshot(policy.Mode, policy.Ttl, policy.Grace);
            var transfers = (await db.QueryAsync<(ulong Id, ulong Template, string Mode, uint? Ttl, uint? Grace, DateTime? Released, DateTime? Expires, ulong Version)>(
                "SELECT id,retention_template_id,retention_mode,release_ttl_minutes,receipt_grace_minutes,released_at,expires_at,concurrency_version FROM oem_transfers WHERE id IN(71001,71002,71003)")).ToArray();
            Assert.Equal(3, transfers.Length);
            Assert.All(transfers, transfer =>
            {
                Assert.Equal((saved.Id(), policy.Mode, policy.Ttl, policy.Grace, version),
                    (transfer.Template, transfer.Mode, transfer.Ttl, transfer.Grace, transfer.Version));
                Assert.Equal(transfer.Released is DateTime at ? snapshot.Strategy.ExpiresAt(snapshot, at) : null, transfer.Expires);
            });
            var released = transfers.Single(transfer => transfer.Id == 71002);
            foreach (var file in await db.QueryAsync<(DateTime? Receipt, DateTime? Due, string? Reason, ulong Version)>(
                "SELECT first_recipient_download_at,purge_due_at,purge_reason,concurrency_version FROM oem_transfer_files WHERE id IN(72002,72003)"))
            {
                var due = snapshot.Strategy.InitialPurgeDue(snapshot, released.Released!.Value);
                if (file.Receipt is DateTime receipt) due = snapshot.Strategy.PurgeDueAfterFirstReceipt(snapshot, due, released.Expires, receipt);
                Assert.Equal((due, due is null ? null : PurgeReasons.Retention), (file.Due, file.Reason));
            }
            Assert.Equal(untouchedFiles, (await db.QueryAsync<(ulong, DateTime?, string?, ulong, DateTime)>(UntouchedSql)).ToArray());
            Assert.Equal(ended, await db.QuerySingleAsync<(ulong, string, uint?, DateTime?, ulong, DateTime)>(EndedSql));
        }
    }
}
