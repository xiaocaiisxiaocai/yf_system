using System.Net;
using System.Net.Http.Headers;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Delivery;
using Yf.Api.Modules.Oem.Maintenance;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Oem.Transfers;
using static Yf.Api.Tests.Oem.OemTransferFlowTests;

namespace Yf.Api.Tests.Oem;

/// <summary>Downloads, receipts, purge, draft expiry, restore reconciliation and the OEM audit view.</summary>
public sealed class OemDeliveryTests
{
    [Fact]
    public async Task DedicatedOemStorageRootRejectsAReparsePoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var sandbox = Path.Combine(Path.GetTempPath(), "yf_oem_root_link_" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(sandbox, "outside");
        var link = Path.Combine(sandbox, "oem");
        var sentinel = Path.Combine(target, "keep.bin");
        Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(sentinel, "keep", ct);
        try
        {
            Directory.CreateSymbolicLink(link, target);
            var storage = new OemStorage(new AppOptions { OemStorageRoot = link });

            Assert.Throws<InvalidOperationException>(() => storage.Root());
            Assert.Equal("keep", await File.ReadAllTextAsync(sentinel, ct));
        }
        finally
        {
            if (Directory.Exists(link)
                && (new DirectoryInfo(link).Attributes & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(link, recursive: false);
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: false);
        }
    }

    [Theory]
    [InlineData("pdf", 1024UL, true)]
    [InlineData("PDF", 1024UL, true)]
    [InlineData("xlsx", 1024UL, true)]
    [InlineData("docx", 1024UL, true)]
    [InlineData("pptx", 1024UL, true)]
    [InlineData("png", 1024UL, true)]
    [InlineData("doc", 1024UL, false)]
    [InlineData("ppt", 1024UL, false)]
    [InlineData("step", 1024UL, false)]
    [InlineData("zip", 1024UL, false)]
    [InlineData("", 1024UL, false)]
    [InlineData("pdf", 50UL * 1024 * 1024 + 1, false)]
    public void OnlyFormatsTheBrowserCanShowAreOfferedForPreview(string extension, ulong size, bool expected) =>
        Assert.Equal(expected, OemPreviewFormats.IsPreviewable(extension, size));

    [Theory]
    [InlineData("pdf", "application/pdf")]
    [InlineData(".PDF", "application/pdf")]
    [InlineData("png", "image/png")]
    [InlineData("jpg", "image/jpeg")]
    [InlineData("jpeg", "image/jpeg")]
    [InlineData("xls", "application/vnd.ms-excel")]
    [InlineData("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("xlsm", "application/vnd.ms-excel.sheet.macroEnabled.12")]
    [InlineData("xlsb", "application/vnd.ms-excel.sheet.binary.macroEnabled.12")]
    [InlineData("pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation")]
    [InlineData("docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("step", "application/octet-stream")]
    [InlineData("html", "application/octet-stream")]
    [InlineData(null, "application/octet-stream")]
    public void PreviewContentTypeUsesNormalizedExtensionMapping(string? extension, string expected) =>
        Assert.Equal(expected, OemPreviewFormats.ContentTypeFor(extension));

    [Fact(Timeout = 240_000)]
    public async Task PreviewRejectsNonPreviewableExtensionsUsesNormalizedContentTypeAndReturnsGoneWhenFileIsMissingOnDisk()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);

        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "预览校验", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var transferId = TransferId(draft);
        var stepFile = await host.UploadAsync(world.Vendor, transferId, "part.step",
            System.Text.Encoding.ASCII.GetBytes("ISO-10303-21;\nEND-ISO-10303-21;\n"), ct);
        var pdfFile = await host.UploadAsync(world.Vendor, transferId, "drawing.pdf", OemTestHost.Pdf("preview-regression"), ct);
        draft = await world.Vendor.GetAsync($"/api/v1/oem/transfers/{transferId}", ct).Ok();
        await world.Vendor.VendorSendAsync(transferId, Version(draft), ct).Ok();
        await host.RunOemJobsAsync(ct);

        var stepId = stepFile.Id();
        var pdfId = pdfFile.Id();

        // Non-previewable formats are rejected with 400 and never audited as previews.
        var rejected = await world.Viewer.GetAsync($"/api/v1/oem/files/{stepId}/content", ct).Status(HttpStatusCode.BadRequest);
        Assert.Equal("该文件格式不支持在线预览，请下载后查看", rejected.Json!["message"]!.GetValue<string>());

        // Preview uses the normalized extension MIME mapping rather than raw stored mime_type.
        string storagePath;
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET mime_type='text/html' WHERE id=@pdfId", new { pdfId });
            storagePath = (await conn.ExecuteScalarAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE id=@pdfId", new { pdfId }))!;
        }
        using (var ok = await world.Viewer.Http.GetAsync($"/api/v1/oem/files/{pdfId}/content", ct))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("application/pdf", ok.Content.Headers.ContentType?.MediaType);
        }

        // If the physical file vanishes on disk, preview returns 410 instead of 500.
        File.Delete(Path.Combine(host.StorageRoot, "oem", storagePath));
        await world.Viewer.GetAsync($"/api/v1/oem/files/{pdfId}/content", ct).Status(HttpStatusCode.Gone, 41003);
    }

    [Fact]
    public void RangesMergeWithoutDoubleCountingAndParseStrictly()
    {
        var set = new ByteRangeSet();
        set.Add(0, 9);
        set.Add(0, 9);
        set.Add(20, 29);
        Assert.False(set.Covers(30));
        set.Add(10, 19);
        Assert.True(set.Covers(30));
        Assert.Single(set.Ranges);

        Assert.Equal(new ByteRange(0, 99), ByteRange.Parse(null, 100, out _));
        Assert.Equal(new ByteRange(90, 99), ByteRange.Parse("bytes=-10", 100, out _));
        Assert.Equal(new ByteRange(50, 99), ByteRange.Parse("bytes=50-", 100, out _));
        Assert.Equal(new ByteRange(10, 99), ByteRange.Parse("bytes=10-500", 100, out _));
        ByteRange.Parse("bytes=0-1,5-6", 100, out var multi);
        Assert.True(multi);
        ByteRange.Parse("bytes=100-", 100, out var beyond);
        Assert.True(beyond);
    }

    private static async Task<(ulong TransferId, ulong FileId, byte[] Content)> ReleasedInboundAsync(OutboundWorld world, CancellationToken ct)
    {
        var content = OemTestHost.Pdf(new string('d', 4000));
        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "回传工装", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var file = await world.Host.UploadAsync(world.Vendor, TransferId(draft), "fixture.pdf", content, ct);
        await world.Vendor.VendorSendAsync(TransferId(draft), Version(draft) + 1, ct).Ok();
        await world.Host.RunOemJobsAsync(ct);
        return (TransferId(draft), file.Id(), content);
    }

    private static async Task<HttpResponseMessage> DownloadAsync(ApiClient client, ulong fileId, string? range, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/oem/files/{fileId}/download");
        if (range is not null) request.Headers.Range = RangeHeaderValue.Parse(range);
        return await client.Http.SendAsync(request, ct);
    }

    [Fact(Timeout = 240_000)]
    public async Task ViewerPreviewAndDownloadAreIndependentAndRecheckedWhenReusingADownloadGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var (transferId, fileId, _) = await ReleasedInboundAsync(world, ct);
        var filePath = $"/api/v1/oem/files/{fileId}";

        async Task CheckViewerAsync(bool preview, bool download)
        {
            var detail = await world.Viewer.GetAsync($"/api/v1/oem/transfers/{transferId}", ct).Ok();
            var file = Assert.Single(detail["files"]!.AsArray())!;
            Assert.Equal(preview, file["previewable"]!.GetValue<bool>());
            Assert.Equal(download, file["downloadable"]!.GetValue<bool>());
            var list = (await world.Viewer.GetAsync("/api/v1/oem/transfers", ct).Ok())["list"]!.AsArray();
            var row = Assert.Single(list, item => item!.Id() == transferId)!;
            Assert.Equal(preview ? 1 : 0, row["previewableCount"]!.GetValue<int>());
            Assert.Equal(download ? 1 : 0, row["downloadableCount"]!.GetValue<int>());
            await world.Viewer.GetAsync($"{filePath}/content", ct).Status(preview ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
        }

        // Change the notified viewer's role after release. Their membership in the original audience stays fixed.
        await using var conn = await host.OpenAsync(ct);
        var roleId = await conn.ExecuteScalarAsync<ulong>("SELECT ur.role_id FROM user_roles ur JOIN users u ON u.id=ur.user_id WHERE u.employee_no='zp_viewer'");
        Assert.Equal(1, await conn.ExecuteAsync("""
            DELETE FROM role_permissions WHERE role_id=@roleId
                AND permission_id=(SELECT id FROM permissions WHERE code='oem:file_preview')
            """, new { roleId }));
        await CheckViewerAsync(preview: false, download: true);
        await world.Viewer.PostAsync($"{filePath}/download-sessions", null, ct).Ok();
        using (var first = await DownloadAsync(world.Viewer, fileId, "bytes=0-99", ct))
            Assert.Equal(HttpStatusCode.PartialContent, first.StatusCode);

        Assert.Equal(1, await conn.ExecuteAsync("""
            UPDATE role_permissions SET permission_id=(SELECT id FROM permissions WHERE code='oem:file_preview')
            WHERE role_id=@roleId AND permission_id=(SELECT id FROM permissions WHERE code='oem:file_download')
            """, new { roleId }));
        await CheckViewerAsync(preview: true, download: false);
        using (var resumed = await DownloadAsync(world.Viewer, fileId, "bytes=100-", ct))
            Assert.Equal(HttpStatusCode.Forbidden, resumed.StatusCode);
        await world.Viewer.PostAsync($"{filePath}/download-sessions", null, ct).Status(HttpStatusCode.Forbidden);
        Assert.Null(await conn.ExecuteScalarAsync<DateTime?>(
            "SELECT first_recipient_download_at FROM oem_transfer_files WHERE id=@fileId", new { fileId }));
    }

    [Fact(Timeout = 240_000)]
    public async Task OnlyACompleteRecipientDownloadCountsAsReceiptAndStartsTheGracePeriod()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        // A newly created policy becomes the unified active policy for new transfers.
        await world.Admin.PostAsync("/api/v1/oem/retention-templates",
            new { name = "下载后一小时", mode = "AFTER_FIRST_RECEIPT", receiptGraceMinutes = 60 }, ct).Ok();
        var (transferId, fileId, content) = await ReleasedInboundAsync(world, ct);

        // Sender-side reads (the vendor itself) and previews never count.
        await world.Vendor.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Ok();
        using (var own = await DownloadAsync(world.Vendor, fileId, null, ct)) Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var preview = await world.Viewer.GetAsync($"/api/v1/oem/files/{fileId}/content", ct);
        Assert.Equal(HttpStatusCode.OK, preview.Status);
        await using (var conn = await host.OpenAsync(ct))
            Assert.Null(await conn.ExecuteScalarAsync<DateTime?>("SELECT first_recipient_download_at FROM oem_transfer_files WHERE id=@fileId", new { fileId }));

        // A download without the grant cookie is refused; the grant is scoped to the file path.
        using (var anonymous = await DownloadAsync(host.Anonymous(), fileId, null, ct)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var started = await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Ok();
        Assert.Equal("DOWNLOAD", started["purpose"]!.GetValue<string>());
        using (var first = await DownloadAsync(world.Viewer, fileId, "bytes=0-99", ct))
        {
            Assert.Equal(HttpStatusCode.PartialContent, first.StatusCode);
            Assert.Equal(content[..100], await first.Content.ReadAsByteArrayAsync(ct));
        }
        using (var repeat = await DownloadAsync(world.Viewer, fileId, "bytes=0-99", ct)) Assert.Equal(HttpStatusCode.PartialContent, repeat.StatusCode);
        using (var invalid = await DownloadAsync(world.Viewer, fileId, "bytes=0-1,5-6", ct)) Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalid.StatusCode);
        var status = (await world.Viewer.GetAsync($"/api/v1/oem/files/{fileId}/download-status", ct).Ok()).AsArray()[0]!;
        Assert.Equal("STARTED", status["status"]!.GetValue<string>());
        Assert.Equal(100UL, status["deliveredBytes"]!.GetValue<ulong>());

        using (var rest = await DownloadAsync(world.Viewer, fileId, $"bytes=100-{content.Length - 1}", ct))
            Assert.Equal(content[100..], await rest.Content.ReadAsByteArrayAsync(ct));
        status = (await world.Viewer.GetAsync($"/api/v1/oem/files/{fileId}/download-status", ct).Ok()).AsArray()[0]!;
        Assert.Equal("COMPLETED", status["status"]!.GetValue<string>());

        await using var db = await host.OpenAsync(ct);
        var row = await db.QuerySingleAsync<(DateTime? Receipt, DateTime? Due, string Realm)>(
            "SELECT first_recipient_download_at, purge_due_at, first_recipient_realm FROM oem_transfer_files WHERE id=@fileId", new { fileId });
        Assert.NotNull(row.Receipt);
        Assert.Equal("internal", row.Realm);
        Assert.InRange((row.Due!.Value - row.Receipt!.Value).TotalMinutes, 59.9, 60.1);
        Assert.Equal(1, await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_FILE_FIRST_RECEIPT'"));
        Assert.Contains(await db.QueryAsync<string>("SELECT event_type FROM email_outbox"), type => type == "OEM_TRANSFER_RELEASED");
        _ = transferId;
    }

    [Fact(Timeout = 240_000)]
    public async Task SavingTheRetentionPolicyRecomputesEveryReleasedTransferAndFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        // Released while the policy is "keep": no purge time yet.
        var (transferId, fileId, _) = await ReleasedInboundAsync(world, ct);
        var id = new { fileId, transferId };
        await using var db = await host.OpenAsync(ct);
        const string Sql = "SELECT f.purge_due_at AS Due, f.purge_reason AS Reason, t.released_at AS Released, t.expires_at AS Expires, t.retention_mode AS Mode " +
            "FROM oem_transfer_files f JOIN oem_transfers t ON t.id=f.transfer_id WHERE f.id=@fileId";
        var before = await db.QuerySingleAsync<(DateTime? Due, string? Reason, DateTime? Released, DateTime? Expires, string? Mode)>(Sql, id);
        Assert.Null(before.Due);
        Assert.Equal("KEEP", before.Mode);

        // 5 days after release, applied to the transfer that is already released.
        var five = await world.Admin.PostAsync("/api/v1/oem/retention-templates",
            new { name = "发布后 5 天", mode = "AFTER_RELEASE", releaseTtlMinutes = 5 * 24 * 60 }, ct).Ok();
        var row = await db.QuerySingleAsync<(DateTime? Due, string? Reason, DateTime? Released, DateTime? Expires, string? Mode)>(Sql, id);
        Assert.Equal("AFTER_RELEASE", row.Mode);
        Assert.Equal("RETENTION", row.Reason);
        Assert.Equal(row.Released!.Value.AddDays(5), row.Due!.Value, TimeSpan.FromSeconds(1));
        Assert.Equal(row.Due, row.Expires);
        var detail = await world.Viewer.GetAsync($"/api/v1/oem/transfers/{transferId}", ct).Ok();
        Assert.Equal(five.Id(), detail["retention"]!["templateId"]!.GetValue<ulong>());
        Assert.Equal(5 * 24 * 60U, detail["retention"]!["releaseTtlMinutes"]!.GetValue<uint>());

        // Editing the same policy to 10 days moves the deadline out again.
        five = await world.Admin.PutAsync($"/api/v1/oem/retention-templates/{five.Id()}", new
        {
            name = "发布后 5 天", mode = "AFTER_RELEASE", releaseTtlMinutes = 10 * 24 * 60, status = "ACTIVE", version = five["version"]!.GetValue<ulong>(),
        }, ct).Ok();
        row = await db.QuerySingleAsync<(DateTime? Due, string? Reason, DateTime? Released, DateTime? Expires, string? Mode)>(Sql, id);
        Assert.Equal(row.Released!.Value.AddDays(10), row.Due!.Value, TimeSpan.FromSeconds(1));

        // A shorter period makes the file overdue at once: it is refused immediately and the purge worker removes it.
        await db.ExecuteAsync("UPDATE oem_transfers SET released_at=UTC_TIMESTAMP(3) - INTERVAL 2 DAY WHERE id=@transferId", id);
        const string previewPath = "/api/v1/oem/retention-templates/impact";
        var proposed = new { name = "发布后 5 天", mode = "AFTER_RELEASE", releaseTtlMinutes = 60 };
        await world.Viewer.PostAsync(previewPath, proposed, ct).Status(HttpStatusCode.Forbidden);
        var impact = await world.Admin.PostAsync(previewPath, proposed, ct).Ok();
        Assert.Equal(1, impact["transfers"]!.GetValue<int>());
        Assert.Equal(1, impact["files"]!.GetValue<int>());
        Assert.Equal(1, impact["immediatelyDue"]!.GetValue<int>());
        Assert.Equal(row.Due, await db.ExecuteScalarAsync<DateTime?>("SELECT purge_due_at FROM oem_transfer_files WHERE id=@fileId", id));
        five = await world.Admin.PutAsync($"/api/v1/oem/retention-templates/{five.Id()}", new
        {
            name = "发布后 5 天", mode = "AFTER_RELEASE", releaseTtlMinutes = 60, status = "ACTIVE", version = five["version"]!.GetValue<ulong>(),
        }, ct).Ok();
        await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Status(HttpStatusCode.Gone);
        Assert.Equal(1, await host.Service<OemPurgeService>().RunOnceAsync(ct));

        // Files that already carry another purge reason are never touched by a policy change.
        await db.ExecuteAsync("UPDATE oem_transfer_files SET payload_status='AVAILABLE', purged_at=NULL, purge_reason='BLOCKED', purge_due_at=@due WHERE id=@fileId; " +
            "UPDATE oem_transfers SET files_purged=0 WHERE id=@transferId",
            new { fileId, transferId, due = DateTime.UtcNow.AddDays(3) });
        await world.Admin.PutAsync($"/api/v1/oem/retention-templates/{five.Id()}", new
        {
            name = "发布后 5 天", mode = "KEEP", status = "ACTIVE", version = five["version"]!.GetValue<ulong>(),
        }, ct).Ok();
        row = await db.QuerySingleAsync<(DateTime? Due, string? Reason, DateTime? Released, DateTime? Expires, string? Mode)>(Sql, id);
        Assert.Equal("BLOCKED", row.Reason);
        Assert.NotNull(row.Due);
        Assert.Equal("KEEP", row.Mode);
        Assert.Null(row.Expires);
    }

    [Fact(Timeout = 240_000)]
    public async Task TransferListSplitsLatestFromPurgedHistoryAndFiltersBySenderAndTime()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        await world.Admin.PostAsync("/api/v1/oem/retention-templates",
            new { name = "发布后一天", mode = "AFTER_RELEASE", releaseTtlMinutes = 1440 }, ct).Ok();
        var (olderId, olderFile, _) = await ReleasedInboundAsync(world, ct);
        var (newerId, _, _) = await ReleasedInboundAsync(world, ct);
        static ulong[] Ids(System.Text.Json.Nodes.JsonNode page) => page["list"]!.AsArray().Select(item => item!.Id()).ToArray();

        // Newest submission first; the summary carries when the files expire.
        var latest = await world.Admin.GetAsync("/api/v1/oem/transfers", ct).Ok();
        Assert.Equal([newerId, olderId], Ids(latest));
        Assert.NotNull(latest["list"]![0]!["purgeDueAt"]);
        Assert.Empty(Ids(await world.Admin.GetAsync("/api/v1/oem/transfers?scope=purged", ct).Ok()));
        await world.Admin.GetAsync("/api/v1/oem/transfers?scope=other", ct).Status(HttpStatusCode.BadRequest);

        // Sender filter: vendor account name; an unknown name matches nothing.
        Assert.Equal(2, Ids(await world.Admin.GetAsync("/api/v1/oem/transfers?sender=vendor_out", ct).Ok()).Length);
        Assert.Empty(Ids(await world.Admin.GetAsync("/api/v1/oem/transfers?sender=nobody-here", ct).Ok()));
        // Submit time range: sentFrom inclusive, sentTo exclusive.
        var tomorrow = Uri.EscapeDataString(DateTime.UtcNow.AddDays(1).ToString("O"));
        Assert.Empty(Ids(await world.Admin.GetAsync($"/api/v1/oem/transfers?sentFrom={tomorrow}", ct).Ok()));
        Assert.Equal(2, Ids(await world.Admin.GetAsync($"/api/v1/oem/transfers?sentTo={tomorrow}", ct).Ok()).Length);
        await world.Admin.GetAsync("/api/v1/oem/transfers?sentFrom=not-a-date", ct).Status(HttpStatusCode.BadRequest);

        // Once every file is really deleted the transfer moves to the history tab; the other one stays.
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET purge_due_at=UTC_TIMESTAMP(3) - INTERVAL 1 MINUTE WHERE id=@olderFile", new { olderFile });
        Assert.Equal(1, await host.Service<OemPurgeService>().RunOnceAsync(ct));
        Assert.Equal([olderId], Ids(await world.Admin.GetAsync("/api/v1/oem/transfers?scope=purged", ct).Ok()));
        Assert.Equal([newerId], Ids(await world.Admin.GetAsync("/api/v1/oem/transfers?scope=latest", ct).Ok()));
        Assert.Equal([newerId], Ids(await world.Admin.GetAsync("/api/v1/oem/transfers", ct).Ok()));
        var history = await world.Admin.GetAsync("/api/v1/oem/transfers?scope=purged", ct).Ok();
        Assert.NotNull(history["list"]![0]!["purgeDueAt"]);
        Assert.Equal(1, history["list"]![0]!["purgedCount"]!.GetValue<int>());
    }

    [Fact(Timeout = 240_000)]
    public async Task ExpiredFilesArePurgedFromDiskAndStayRecordedForAudit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        // A newly created policy becomes the unified active policy for new transfers.
        await world.Admin.PostAsync("/api/v1/oem/retention-templates",
            new { name = "发布后一天", mode = "AFTER_RELEASE", releaseTtlMinutes = 1440 }, ct).Ok();
        var (_, fileId, _) = await ReleasedInboundAsync(world, ct);
        string path;
        await using (var conn = await host.OpenAsync(ct))
        {
            path = Path.Combine(host.StorageRoot, "oem", (await conn.ExecuteScalarAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE id=@fileId", new { fileId }))!);
            Assert.True(File.Exists(path));
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET purge_due_at=UTC_TIMESTAMP(3) - INTERVAL 1 MINUTE WHERE id=@fileId", new { fileId });
        }
        // Past its purge time the file is refused immediately, before the purge worker runs.
        await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Status(HttpStatusCode.Gone);
        Assert.Equal(1, await host.Service<OemPurgeService>().RunOnceAsync(ct));
        Assert.False(File.Exists(path));
        ulong transferId;
        await using (var conn = await host.OpenAsync(ct))
            transferId = await conn.ExecuteScalarAsync<ulong>("SELECT transfer_id FROM oem_transfer_files WHERE id=@fileId", new { fileId });
        var detail = await world.Viewer.GetAsync($"/api/v1/oem/transfers/{transferId}", ct).Ok();
        Assert.Equal("RELEASED", detail["summary"]!["lifecycleStatus"]!.GetValue<string>());
        Assert.Equal(1, detail["summary"]!["purgedCount"]!.GetValue<int>());
        Assert.Equal("PURGED", detail["files"]![0]!["payloadStatus"]!.GetValue<string>());
        Assert.False(detail["files"]![0]!["downloadable"]!.GetValue<bool>());
    }

    [Fact(Timeout = 240_000)]
    public async Task RestoreReconciliationClosesContentMarksMissingFilesAndSetsUnknownOnesAside()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var (_, lostId, _) = await ReleasedInboundAsync(world, ct);
        var (_, keptId, _) = await ReleasedInboundAsync(world, ct);
        var oemRoot = Path.Combine(host.StorageRoot, "oem");
        await using (var conn = await host.OpenAsync(ct))
            File.Delete(Path.Combine(oemRoot, (await conn.ExecuteScalarAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE id=@lostId", new { lostId }))!));
        var orphanName = Guid.NewGuid().ToString("D");
        var orphan = Path.Combine(oemRoot, "available", "ab", orphanName);
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        await File.WriteAllTextAsync(orphan, "uploaded after the backup", ct);
        // Old enough for the routine cleanup, which must not reach the file where it is set aside.
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddDays(-7));

        await OemReconcileService.MarkRestoredAsync(new AppDb(host.Service<AppOptions>()), ct);
        await world.Viewer.PostAsync($"/api/v1/oem/files/{keptId}/download-sessions", null, ct).Status(HttpStatusCode.ServiceUnavailable);
        await host.Service<OemReconcileService>().RunOnceAsync(ct);

        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal("MISSING_UNVERIFIED", await conn.ExecuteScalarAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id=@lostId", new { lostId }));
            Assert.Equal("AVAILABLE", await conn.ExecuteScalarAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id=@keptId", new { keptId }));
            Assert.Equal("", await conn.ExecuteScalarAsync<string>("SELECT cfg_value FROM system_configs WHERE cfg_key='oem.storage.reconcile_required'"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_RECONCILE_ORPHAN_PURGED'"));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_RECONCILE_ORPHAN_ISOLATED'"));
            Assert.Contains(await conn.QueryAsync<string>("SELECT event_type FROM email_outbox"), type => type == "OEM_FILE_MISSING");
        }
        Assert.False(File.Exists(orphan));
        var aside = Assert.Single(Directory.GetFiles(Path.Combine(oemRoot, "restore-orphans"), orphanName, SearchOption.AllDirectories));
        Assert.EndsWith(Path.Combine("available", "ab", orphanName), aside);
        Assert.Equal("uploaded after the backup", await File.ReadAllTextAsync(aside, ct));
        await world.Viewer.PostAsync($"/api/v1/oem/files/{keptId}/download-sessions", null, ct).Ok();
        await world.Viewer.PostAsync($"/api/v1/oem/files/{lostId}/download-sessions", null, ct).Status(HttpStatusCode.Conflict);

        // In normal operation an unexpected loss is STORAGE_LOST.
        await using (var conn = await host.OpenAsync(ct))
            File.Delete(Path.Combine(oemRoot, (await conn.ExecuteScalarAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE id=@keptId", new { keptId }))!));
        await host.Service<OemReconcileService>().RunOnceAsync(ct);
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal("STORAGE_LOST", await conn.ExecuteScalarAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id=@keptId", new { keptId }));
        Assert.True(File.Exists(aside));
    }

    [Fact(Timeout = 240_000)]
    public async Task ContentSetAsideByARestoreMovesBackOnceTheDatabaseNamesItAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var (_, fileId, content) = await ReleasedInboundAsync(world, ct);
        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "续传中", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var init = await world.Vendor.PostAsync($"/api/v1/oem/transfers/{TransferId(draft)}/uploads/init",
            new { fileName = "later.pdf", fileSize = (ulong)content.Length }, ct).Ok();
        var sessionId = init["sessionId"]!.GetValue<string>();
        using (var chunk = await world.Vendor.Http.PutAsync($"/api/v1/oem/uploads/{sessionId}/chunks/0",
                   new ByteArrayContent(content[..Math.Min(content.Length, init["chunkSize"]!.GetValue<int>())]), ct))
            Assert.True(chunk.IsSuccessStatusCode);
        var oemRoot = Path.Combine(host.StorageRoot, "oem");
        var session = Path.Combine(oemRoot, "uploads", sessionId);
        var reconcile = host.Service<OemReconcileService>();
        string stored;
        await using (var conn = await host.OpenAsync(ct))
            stored = Path.GetFullPath(Path.Combine(oemRoot,
                (await conn.ExecuteScalarAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE id=@fileId", new { fileId }))!));
        // A specification file only the database before the restore knows about.
        var specName = new string('a', 32) + ".pdf";
        var spec = Path.Combine(Directory.CreateDirectory(Path.Combine(oemRoot, "ipms-specs")).FullName, specName);
        await File.WriteAllTextAsync(spec, "specification", ct);
        File.SetLastWriteTimeUtc(spec, DateTime.UtcNow.AddMinutes(-5));

        // The older database of the restore knows neither the file nor the upload.
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET payload_status='PURGED' WHERE id=@fileId", new { fileId });
            await conn.ExecuteAsync("UPDATE oem_upload_sessions SET status='ABORTED' WHERE id=@sessionId", new { sessionId });
        }
        await OemReconcileService.MarkRestoredAsync(new AppDb(host.Service<AppOptions>()), ct);
        await reconcile.RunOnceAsync(ct);
        Assert.False(File.Exists(stored));
        Assert.False(Directory.Exists(session));
        Assert.False(File.Exists(spec));

        // Back on the database that knows them: moved back before any job could judge them lost.
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET payload_status='AVAILABLE' WHERE id=@fileId", new { fileId });
            await conn.ExecuteAsync("UPDATE oem_upload_sessions SET status='UPLOADING' WHERE id=@sessionId", new { sessionId });
            await conn.ExecuteAsync("""
                INSERT INTO mes_function_specs(work_order_no,specification_id,work_id,label_json,approved,fingerprint,fetched_at,export_path)
                VALUES('RETURN','S','W','{}',1,'fp',UTC_TIMESTAMP(3),@path)
                """, new { path = "ipms-specs/" + specName });
        }
        await ((IOemStartupStep)reconcile).RunAsync(ct);

        Assert.True(File.Exists(Path.Combine(session, "0.part")));
        Assert.Equal("specification", await File.ReadAllTextAsync(spec, ct));
        Assert.Equal(content, await File.ReadAllBytesAsync(stored, ct));
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_RECONCILE_ORPHAN_RETURNED'"));
        await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Ok();
    }

    [Fact(Timeout = 240_000)]
    public async Task ASentTransferWhoseFileIsLostIsBlockedInsteadOfWaitingForever()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var oemRoot = Path.Combine(host.StorageRoot, "oem");

        async Task<(ulong TransferId, ulong FileId)> SentAsync(string title)
        {
            var draft = await CreateOutboundAsync(world, title, ct);
            var id = TransferId(draft);
            var fileId = (await host.UploadAsync(world.Sender, id, "lost.pdf", OemTestHost.Pdf(title), ct)).Id();
            draft = await world.Sender.GetAsync($"/api/v1/oem/transfers/{id}", ct).Ok();
            await world.Sender.PostAsync($"/api/v1/oem/transfers/{id}/send", new { version = Version(draft) }, ct).Ok();
            return (id, fileId);
        }

        var lost = await SentAsync("发送后丢失");
        // Left SEALED with a missing file by a run before this fix.
        var stranded = await SentAsync("早先已标记丢失");
        await host.RunOemJobsAsync(ct);
        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal("SEALED", await conn.ExecuteScalarAsync<string>("SELECT lifecycle_status FROM oem_transfers WHERE id=@id", new { id = lost.TransferId }));
            File.Delete(Path.Combine(oemRoot, (await conn.ExecuteScalarAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE id=@id", new { id = lost.FileId }))!));
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET payload_status='MISSING_UNVERIFIED' WHERE id=@id", new { id = stranded.FileId });
        }

        await host.Service<OemReconcileService>().RoutineCheckAsync(ct);

        await using (var conn = await host.OpenAsync(ct))
            foreach (var transferId in new[] { lost.TransferId, stranded.TransferId })
            {
                Assert.Equal("BLOCKED", await conn.ExecuteScalarAsync<string>("SELECT lifecycle_status FROM oem_transfers WHERE id=@transferId", new { transferId }));
                Assert.Equal(OemTransferProgression.MissingFilesReason,
                    await conn.ExecuteScalarAsync<string>("SELECT closed_reason FROM oem_transfers WHERE id=@transferId", new { transferId }));
            }
        // Nothing is in flight any more, so the vendor can be disabled.
        await world.Admin.PutAsync($"/api/v1/oem/companies/{world.CompanyId}/status", new { status = "DISABLED" }, ct).Ok();
    }

    [Fact(Timeout = 240_000)]
    public async Task OrphanCleanupNeverFollowsAReparsePointIntoCollaborationStorage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var oemRoot = Path.Combine(host.StorageRoot, "oem");
        var collaborationDirectory = Path.Combine(host.StorageRoot, "collab", "oem-reparse-regression");
        var sentinel = Path.Combine(collaborationDirectory, Guid.NewGuid().ToString("D"));
        var link = Path.Combine(oemRoot, "available", "external-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(collaborationDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        await File.WriteAllTextAsync(sentinel, "collaboration content must survive", ct);
        File.SetLastWriteTimeUtc(sentinel, DateTime.UtcNow.AddDays(-7));

        try
        {
            Directory.CreateSymbolicLink(link, collaborationDirectory);

            await host.Service<OemReconcileService>().RoutineCheckAsync(ct);

            Assert.True(File.Exists(sentinel));
            Assert.Equal("collaboration content must survive", await File.ReadAllTextAsync(sentinel, ct));
        }
        finally
        {
            if (Directory.Exists(link)
                && (new DirectoryInfo(link).Attributes & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(link, recursive: false);
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task StaleDraftsExpireAndTheOemAuditViewIsSeparate()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var draft = await CreateOutboundAsync(world, "久未发送", ct);
        await host.UploadAsync(world.Sender, TransferId(draft), "old.pdf", OemTestHost.Pdf("old"), ct);
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE oem_transfers SET updated_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY WHERE id=@id", new { id = TransferId(draft) });
        Assert.Equal(1, await host.Service<OemPurgeService>().ExpireDraftsAsync(host.Service<OemTransferService>(), ct));
        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal("ABANDONED", await conn.ExecuteScalarAsync<string>("SELECT lifecycle_status FROM oem_transfers WHERE id=@id", new { id = TransferId(draft) }));
            Assert.Equal("DRAFT_EXPIRED", await conn.ExecuteScalarAsync<string>("SELECT purge_reason FROM oem_transfer_files WHERE transfer_id=@id", new { id = TransferId(draft) }));
        }

        var oemLogs = (await world.Admin.GetAsync("/api/v1/oem/audit-logs?pageSize=100", ct).Ok())["list"]!.AsArray();
        Assert.Contains(oemLogs, row => row!["action"]!.GetValue<string>() == "OEM_TRANSFER_ABANDON");
        Assert.All(oemLogs, row => Assert.True(row!["action"]!.GetValue<string>().StartsWith("OEM_", StringComparison.Ordinal)
            || row["action"]!.GetValue<string>() == "DEPT_LEADER_CHANGE"));
        Assert.Contains(oemLogs, row => row!["actorRealm"]!.GetValue<string>() == "oem");
        await world.Viewer.GetAsync("/api/v1/oem/audit-logs", ct).Status(HttpStatusCode.Forbidden);

        // A keyword reads the JSON detail of every row it is given, so it searches the last 30 days by default
        // and refuses a range over 31 days, like the collaboration audit list.
        var keywordLogs = (await world.Admin.GetAsync("/api/v1/oem/audit-logs?keyword=TRANSFER_ABANDON", ct).Ok())["list"]!.AsArray();
        Assert.Contains(keywordLogs, row => row!["action"]!.GetValue<string>() == "OEM_TRANSFER_ABANDON");
        var wide = await world.Admin.GetAsync(
            "/api/v1/oem/audit-logs?keyword=TRANSFER&start=2026-01-01T00:00:00Z&end=2026-03-01T00:00:00Z", ct).Status(HttpStatusCode.BadRequest);
        Assert.Contains("31 天", wide.Body, StringComparison.Ordinal);
    }

    [Fact(Timeout = 240_000)]
    public async Task DraftExpiryRechecksFreshnessAfterTakingTheTransferLock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var draft = await CreateOutboundAsync(world, "并发编辑草稿", ct);
        var transferId = TransferId(draft);
        await using var blocker = await host.OpenAsync(ct);
        await blocker.ExecuteAsync("UPDATE oem_transfers SET updated_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY WHERE id=@transferId", new { transferId });
        await using var tx = await blocker.BeginTransactionAsync(ct);
        await blocker.ExecuteScalarAsync<ulong>("SELECT id FROM oem_transfers WHERE id=@transferId FOR UPDATE", new { transferId }, tx);

        var expiry = host.Service<OemPurgeService>().ExpireDraftsAsync(host.Service<OemTransferService>(), ct);
        // Condition-based: proceed once the expiry sweep is actually waiting on the transfer row lock.
        await LockWaitProbe.WaitForLockWaitAsync(host.ConnectionString, ct, expiry);
        Assert.False(expiry.IsCompleted);
        await blocker.ExecuteAsync("UPDATE oem_transfers SET updated_at=UTC_TIMESTAMP(3) WHERE id=@transferId", new { transferId }, tx);
        await tx.CommitAsync(ct);

        Assert.Equal(0, await expiry);
        await using var verify = await host.OpenAsync(ct);
        Assert.Equal("DRAFT", await verify.ExecuteScalarAsync<string>(
            "SELECT lifecycle_status FROM oem_transfers WHERE id=@transferId", new { transferId }));
    }

    [Fact(Timeout = 240_000)]
    public async Task DownloadCompletionTakesTheTransferLockBeforeItsLeaseAndPreservesTheReceipt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var (transferId, fileId, content) = await ReleasedInboundAsync(world, ct);
        var started = await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Ok();
        var sessionId = started["downloadSessionId"]!.GetValue<string>();
        OemDownloadSession session;
        OemTransferFile file;
        await using (var context = await host.Service<IDbContextFactory<YfDbContext>>().CreateDbContextAsync(ct))
        {
            session = await context.OemDownloadSessions.AsNoTracking().SingleAsync(item => item.Id == sessionId, ct);
            file = await context.OemTransferFiles.AsNoTracking().SingleAsync(item => item.Id == fileId, ct);
        }
        var leaseId = Guid.NewGuid().ToString("D");
        await using (var setup = await host.OpenAsync(ct))
            await setup.ExecuteAsync(@"INSERT INTO oem_download_leases
                (id,session_id,file_id,owner,started_at,last_progress_at,lease_until,hard_deadline,status)
                VALUES (@leaseId,@sessionId,@fileId,'test',UTC_TIMESTAMP(3),UTC_TIMESTAMP(3),
                    UTC_TIMESTAMP(3)+INTERVAL 5 MINUTE,UTC_TIMESTAMP(3)+INTERVAL 10 MINUTE,'ACTIVE')",
                new { leaseId, sessionId, fileId });

        await using var blocker = await host.OpenAsync(ct);
        await using var blockerTx = await blocker.BeginTransactionAsync(ct);
        await blocker.ExecuteScalarAsync<ulong>("SELECT id FROM oem_transfers WHERE id=@transferId FOR UPDATE", new { transferId }, blockerTx);
        var completion = host.Service<OemDeliveryService>().FinishAsync(
            leaseId, session, file, new ByteRange(0, (ulong)content.Length - 1), delivered: true, ct);

        await using (var observer = await host.OpenAsync(ct))
        {
            var waiting = false;
            for (var attempt = 0; attempt < 200 && !waiting; attempt++)
            {
                // MySQL 5.7 does not expose every row-lock wait through
                // INNODB_LOCK_WAITS. PROCESSLIST still shows the actual blocked
                // SELECT, which proves FinishAsync reached the transfer lock.
                waiting = await observer.ExecuteScalarAsync<int>(@"
                    SELECT COUNT(*) FROM information_schema.processlist
                    WHERE id <> CONNECTION_ID() AND db=DATABASE() AND command='Query'
                      AND info LIKE '%oem_transfers%' AND info LIKE '%FOR UPDATE%'") > 0;
                if (!waiting) await Task.Delay(25, ct);
            }
            Assert.True(waiting, "download completion did not reach the blocked transfer-row lock");
        }

        // If completion had locked the lease first, this creates the inverse
        // lease -> transfer / transfer -> lease cycle and MySQL aborts one side.
        Assert.Equal(leaseId, await blocker.ExecuteScalarAsync<string>(
            "SELECT id FROM oem_download_leases WHERE id=@leaseId FOR UPDATE", new { leaseId }, blockerTx));
        await blockerTx.CommitAsync(ct);
        await completion.WaitAsync(TimeSpan.FromSeconds(10), ct);

        await using var verify = await host.OpenAsync(ct);
        var recorded = await verify.QuerySingleAsync<(string Status, DateTime? Receipt, ulong Delivered)>(@"
            SELECT s.status AS Status,f.first_recipient_download_at AS Receipt,
                COALESCE(SUM(r.end_offset-r.start_offset+1),0) AS Delivered
            FROM oem_download_sessions s JOIN oem_transfer_files f ON f.id=s.file_id
            LEFT JOIN oem_download_ranges r ON r.session_id=s.id
            WHERE s.id=@sessionId GROUP BY s.id,f.id", new { sessionId });
        Assert.Equal("COMPLETED", recorded.Status);
        Assert.NotNull(recorded.Receipt);
        Assert.Equal((ulong)content.Length, recorded.Delivered);
    }
}
