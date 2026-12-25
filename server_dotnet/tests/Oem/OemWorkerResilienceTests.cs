using Dapper;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Approval;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Maintenance;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Oem.Uploads;
using Yf.Api.Modules.Oem.Validation;
using static Yf.Api.Tests.Oem.OemTransferFlowTests;

namespace Yf.Api.Tests.Oem;

/// <summary>Background-job resilience: shutdown release, poisoned-item isolation, storage debris and session-table cleanup.</summary>
public sealed class OemWorkerResilienceTests
{
    [Fact]
    public void ItemBackoffSuppressesAFailingItemAndForgetsItAfterSuccess()
    {
        var now = new DateTime(2026, 10, 6, 0, 0, 0, DateTimeKind.Utc);
        var backoff = new OemItemBackoff<ulong>(() => now);
        backoff.Failed(7);
        Assert.Equal([7UL], backoff.Suppressed());
        now = now.AddSeconds(31);
        Assert.Empty(backoff.Suppressed());
        backoff.Failed(7);
        now = now.AddSeconds(45);
        Assert.Equal([7UL], backoff.Suppressed()); // the second failure doubles the delay to 60 s
        backoff.Succeeded(7);
        Assert.Empty(backoff.Suppressed());
    }

    [Fact(Timeout = 240_000)]
    public async Task ReleasedValidationClaimIsImmediatelyClaimableAndStaleReleasesAreFenced()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var transferId = TransferId(await CreateOutboundAsync(world, "停机释放", ct));
        var fileId = (await host.UploadAsync(world.Sender, transferId, "release.pdf", OemTestHost.Pdf("release"), ct)).Id();
        ulong jobId;
        await using (var conn = await host.OpenAsync(ct))
            jobId = await conn.ExecuteScalarAsync<ulong>("SELECT id FROM oem_file_scan_jobs WHERE file_id=@fileId", new { fileId });

        var validation = host.Service<OemFileValidationService>();
        var claim = await validation.ClaimAsync(jobId, ct);
        Assert.NotNull(claim);
        var factory = host.Service<IDbContextFactory<YfDbContext>>();
        await using (var context = await factory.CreateDbContextAsync(ct))
        {
            var running = await context.OemFileScanJobs.AsNoTracking().SingleAsync(job => job.Id == jobId, ct);
            Assert.Equal(ValidationJobStatuses.Running, running.Status);
            Assert.NotNull(running.LeaseUntil);
            Assert.Equal(ValidationStatuses.Validating,
                await context.OemTransferFiles.Where(file => file.Id == fileId).Select(file => file.ScanStatus).SingleAsync(ct));
        }

        await validation.ReleaseAsync(claim!);
        await using (var context = await factory.CreateDbContextAsync(ct))
        {
            var released = await context.OemFileScanJobs.AsNoTracking().SingleAsync(job => job.Id == jobId, ct);
            Assert.Equal(ValidationJobStatuses.Pending, released.Status);
            Assert.Null(released.LeaseOwner);
            Assert.Null(released.LeaseUntil);
            Assert.Null(released.NextAttemptAt);
            Assert.Equal(0, released.AttemptCount);
            Assert.Equal(claim!.Version + 1, released.ConcurrencyVersion);
            Assert.Equal(ValidationStatuses.Pending,
                await context.OemTransferFiles.Where(file => file.Id == fileId).Select(file => file.ScanStatus).SingleAsync(ct));
        }

        // A second claim wins; the first (stale) claim can neither release nor complete it.
        var second = await validation.ClaimAsync(jobId, ct);
        Assert.NotNull(second);
        await validation.ReleaseAsync(claim!);
        await using (var context = await factory.CreateDbContextAsync(ct))
        {
            var job = await context.OemFileScanJobs.AsNoTracking().SingleAsync(item => item.Id == jobId, ct);
            Assert.Equal(ValidationJobStatuses.Running, job.Status);
            Assert.Equal(second!.Version, job.ConcurrencyVersion);
        }
        await validation.ReleaseAsync(second!);

        await host.RunOemJobsAsync(ct);
        await using (var conn = await host.OpenAsync(ct))
            Assert.Equal("AVAILABLE", await conn.ExecuteScalarAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id=@fileId", new { fileId }));
    }

    [Fact(Timeout = 240_000)]
    public async Task AFailedResultWriteHandsTheLeaseBackInsteadOfHoldingItUntilItExpires()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var transferId = TransferId(await CreateOutboundAsync(world, "写库失败", ct));
        var promoted = (await host.UploadAsync(world.Sender, transferId, "promote.pdf", OemTestHost.Pdf("promote"), ct)).Id();
        var validation = host.Service<OemFileValidationService>();
        await using var conn = await host.OpenAsync(ct);

        // The verdict commits, then recording the promotion fails.
        await conn.ExecuteAsync("""
            CREATE TRIGGER trg_test_promotion BEFORE UPDATE ON oem_file_promotions FOR EACH ROW
            BEGIN
              IF NEW.status = 'COMPLETED' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'promotion write refused'; END IF;
            END
            """);
        Assert.Equal(0, await validation.RunOnceAsync(ct));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM oem_file_promotions WHERE file_id=@promoted AND status='PREPARED' AND lease_until IS NULL", new { promoted }));
        await conn.ExecuteAsync("DROP TRIGGER trg_test_promotion");
        Assert.Equal(1, await host.Service<OemPromotionService>().RunOnceAsync(ct));

        // Recording the verdict itself fails: the job goes back to the queue.
        var queued = (await host.UploadAsync(world.Sender, transferId, "verdict.pdf", OemTestHost.Pdf("verdict"), ct)).Id();
        await conn.ExecuteAsync("""
            CREATE TRIGGER trg_test_verdict BEFORE INSERT ON audit_logs FOR EACH ROW
            BEGIN
              IF NEW.action = 'OEM_VALIDATION_RESULT' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'verdict write refused'; END IF;
            END
            """);
        Assert.Equal(0, await validation.RunOnceAsync(ct));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM oem_file_scan_jobs WHERE file_id=@queued AND status='PENDING' AND lease_until IS NULL", new { queued }));
        await conn.ExecuteAsync("DROP TRIGGER trg_test_verdict");
    }

    [Fact(Timeout = 240_000)]
    public async Task APoisonedDraftDoesNotBlockTheOtherDraftsFromExpiring()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var poisoned = TransferId(await CreateOutboundAsync(world, "坏草稿", ct));
        var healthy = TransferId(await CreateOutboundAsync(world, "好草稿", ct));
        Assert.True(poisoned < healthy);
        await using (var conn = await host.OpenAsync(ct))
        {
            await conn.ExecuteAsync("UPDATE oem_transfers SET updated_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY WHERE id IN @ids",
                new { ids = new[] { poisoned, healthy } });
            await conn.ExecuteAsync($"""
                CREATE TRIGGER trg_test_poison_draft BEFORE UPDATE ON oem_transfers FOR EACH ROW
                BEGIN
                  IF OLD.id = {poisoned} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'poisoned draft'; END IF;
                END
                """);
        }

        var purge = host.Service<OemPurgeService>();
        var transfers = host.Service<OemTransferService>();
        Assert.Equal(1, await purge.ExpireDraftsAsync(transfers, ct));
        // The poisoned row is backed off instead of failing the batch again.
        Assert.Equal(0, await purge.ExpireDraftsAsync(transfers, ct));

        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal("DRAFT", await conn.ExecuteScalarAsync<string>("SELECT lifecycle_status FROM oem_transfers WHERE id=@poisoned", new { poisoned }));
            Assert.Equal("ABANDONED", await conn.ExecuteScalarAsync<string>("SELECT lifecycle_status FROM oem_transfers WHERE id=@healthy", new { healthy }));
            await conn.ExecuteAsync("DROP TRIGGER trg_test_poison_draft");
        }
    }

    [Fact(Timeout = 240_000)]
    public async Task APoisonedUploadSessionDoesNotBlockTheOtherSessionsFromExpiring()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var transferId = TransferId(await CreateOutboundAsync(world, "过期上传", ct));
        async Task<string> StartUploadAsync(string name) =>
            (await world.Sender.PostAsync($"/api/v1/oem/transfers/{transferId}/uploads/init", new { fileName = name, fileSize = 100UL }, ct).Ok())
            ["sessionId"]!.GetValue<string>();
        var poisoned = await StartUploadAsync("bad.pdf");
        var healthy = await StartUploadAsync("good.pdf");
        await using var conn = await host.OpenAsync(ct);
        await conn.ExecuteAsync("UPDATE oem_upload_sessions SET expires_at=UTC_TIMESTAMP(3) - INTERVAL IF(id=@poisoned,20,10) MINUTE", new { poisoned });
        await conn.ExecuteAsync($"""
            CREATE TRIGGER trg_test_poison_session BEFORE UPDATE ON oem_upload_sessions FOR EACH ROW
            BEGIN
              IF OLD.id = '{poisoned}' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'poisoned session'; END IF;
            END
            """);

        var uploads = host.Service<OemUploadService>();
        Assert.Equal(1, await uploads.ExpireStaleSessionsAsync(ct));
        Assert.Equal(0, await uploads.ExpireStaleSessionsAsync(ct));
        Assert.Equal("EXPIRED", await conn.ExecuteScalarAsync<string>("SELECT status FROM oem_upload_sessions WHERE id=@healthy", new { healthy }));
        Assert.Equal("UPLOADING", await conn.ExecuteScalarAsync<string>("SELECT status FROM oem_upload_sessions WHERE id=@poisoned", new { poisoned }));
        await conn.ExecuteAsync("DROP TRIGGER trg_test_poison_session");
    }

    [Fact(Timeout = 240_000)]
    public async Task APoisonedApprovalDoesNotStopTheOthersFromBeingRevalidated()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        async Task<ulong> SendAsync(string title)
        {
            var draft = await CreateOutboundAsync(world, title, ct);
            await host.UploadAsync(world.Sender, TransferId(draft), "a.pdf", OemTestHost.Pdf(title), ct);
            await world.Sender.PostAsync($"/api/v1/oem/transfers/{TransferId(draft)}/send", new { version = Version(draft) + 1 }, ct).Ok();
            return TransferId(draft);
        }
        var poisoned = await SendAsync("坏审批");
        var healthy = await SendAsync("好审批");
        await host.RunOemJobsAsync(ct);
        await world.Admin.PutAsync($"/api/v1/admin/users/{world.LeaderId}/status", new { status = "DISABLED" }, ct).Ok();
        await using var conn = await host.OpenAsync(ct);
        await conn.ExecuteAsync($"""
            CREATE TRIGGER trg_test_poison_approval BEFORE INSERT ON audit_logs FOR EACH ROW
            BEGIN
              IF NEW.action = 'OEM_APPROVAL_BLOCKED' AND NEW.target_id = {poisoned} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'poisoned approval'; END IF;
            END
            """);

        var approvals = host.Service<OemApprovalService>();
        Assert.Equal(1, await approvals.RevalidateActiveInstancesAsync(ct));
        Assert.Equal(healthy, await conn.ExecuteScalarAsync<ulong>("SELECT target_id FROM audit_logs WHERE action='OEM_APPROVAL_BLOCKED'"));
        await conn.ExecuteAsync("DROP TRIGGER trg_test_poison_approval");
        Assert.Equal(1, await approvals.RevalidateActiveInstancesAsync(ct));
    }

    [Fact(Timeout = 240_000)]
    public async Task AfterARestoreAPoisonedFileKeepsTheMarkerAndTheOrphansUntilARetrySucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "恢复后核对", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var transferId = TransferId(draft);
        var poisoned = (await host.UploadAsync(world.Vendor, transferId, "bad.pdf", OemTestHost.Pdf("bad"), ct)).Id();
        var healthy = (await host.UploadAsync(world.Vendor, transferId, "good.pdf", OemTestHost.Pdf("good"), ct)).Id();
        Assert.True(poisoned < healthy);
        var oemRoot = Path.Combine(host.StorageRoot, "oem");
        await using var conn = await host.OpenAsync(ct);
        foreach (var path in await conn.QueryAsync<string>("SELECT storage_path FROM oem_transfer_files WHERE transfer_id=@transferId", new { transferId }))
            File.Delete(Path.Combine(oemRoot, path));
        var orphan = Path.Combine(oemRoot, "available", "ab", Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        await File.WriteAllTextAsync(orphan, "uploaded after the backup", ct);
        await conn.ExecuteAsync($"""
            CREATE TRIGGER trg_test_poison_file BEFORE UPDATE ON oem_transfer_files FOR EACH ROW
            BEGIN
              IF OLD.id = {poisoned} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'poisoned file'; END IF;
            END
            """);
        await OemReconcileService.MarkRestoredAsync(new AppDb(host.Service<AppOptions>()), ct);

        const string marker = "SELECT cfg_value FROM system_configs WHERE cfg_key='oem.storage.reconcile_required'";
        const string status = "SELECT payload_status FROM oem_transfer_files WHERE id=@id";
        var reconcile = host.Service<OemReconcileService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reconcile.RunOnceAsync(ct));
        Assert.Equal("MISSING_UNVERIFIED", await conn.ExecuteScalarAsync<string>(status, new { id = healthy }));
        Assert.NotEqual("", await conn.ExecuteScalarAsync<string>(marker));
        Assert.True(File.Exists(orphan));

        await conn.ExecuteAsync("DROP TRIGGER trg_test_poison_file");
        await reconcile.RunOnceAsync(ct);
        Assert.Equal("MISSING_UNVERIFIED", await conn.ExecuteScalarAsync<string>(status, new { id = poisoned }));
        Assert.Equal("", await conn.ExecuteScalarAsync<string>(marker));
        Assert.False(File.Exists(orphan));
    }

    [Fact(Timeout = 240_000)]
    public async Task AStrayFileInTheUploadsAreaDoesNotStopUploadCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var uploads = Path.Combine(host.StorageRoot, "oem", "uploads");
        Directory.CreateDirectory(uploads);
        var stray = Path.Combine(uploads, "stray.txt");
        var freshStray = Path.Combine(uploads, "fresh.txt");
        var staleSession = Path.Combine(uploads, Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(staleSession);
        await File.WriteAllTextAsync(Path.Combine(staleSession, "0.part"), "chunk", ct);
        await File.WriteAllTextAsync(stray, "debris", ct);
        await File.WriteAllTextAsync(freshStray, "recent", ct);
        var old = DateTime.UtcNow.AddDays(-7);
        File.SetLastWriteTimeUtc(stray, old);
        File.SetLastWriteTimeUtc(Path.Combine(staleSession, "0.part"), old);
        Directory.SetLastWriteTimeUtc(staleSession, old);

        await host.Service<OemReconcileService>().RoutineCheckAsync(ct);

        Assert.False(File.Exists(stray));
        Assert.False(Directory.Exists(staleSession));
        Assert.True(File.Exists(freshStray));
    }

    [Fact(Timeout = 240_000)]
    public async Task SessionCleanupRemovesOnlyLongExpiredTokensAndFinishedDownloadSessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        await host.LoginOemAsync("vendor_out", "Vendor#2026", ct);

        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "清理会话", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var fileId = (await host.UploadAsync(world.Vendor, TransferId(draft), "session.pdf", OemTestHost.Pdf("session"), ct)).Id();
        await world.Vendor.VendorSendAsync(TransferId(draft), Version(draft) + 1, ct).Ok();
        await host.RunOemJobsAsync(ct);
        var oldSession = (await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Ok())["downloadSessionId"]!.GetValue<string>();
        var liveSession = (await world.Viewer.PostAsync($"/api/v1/oem/files/{fileId}/download-sessions", null, ct).Ok())["downloadSessionId"]!.GetValue<string>();

        ulong accountId;
        ulong[] tokenIds;
        await using (var conn = await host.OpenAsync(ct))
        {
            accountId = await conn.ExecuteScalarAsync<ulong>("SELECT id FROM oem_accounts WHERE employee_no='vendor_out'");
            tokenIds = (await conn.QueryAsync<ulong>("SELECT id FROM oem_refresh_tokens WHERE account_id=@accountId ORDER BY id", new { accountId })).ToArray();
            Assert.True(tokenIds.Length >= 2);
            await conn.ExecuteAsync("""
                UPDATE oem_refresh_tokens SET expires_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY,
                    session_expires_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY, revoked=1 WHERE id=@id
                """, new { id = tokenIds[0] });
            await conn.ExecuteAsync("""
                UPDATE oem_download_sessions SET status='COMPLETED', completed_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY,
                    absolute_deadline=UTC_TIMESTAMP(3) - INTERVAL 40 DAY WHERE id=@oldSession
                """, new { oldSession });
            await conn.ExecuteAsync("""
                INSERT INTO oem_download_ranges(session_id, start_offset, end_offset) VALUES(@oldSession, 0, 9)
                """, new { oldSession });
        }

        var removed = await host.Service<OemSessionCleanupService>().RunOnceAsync(ct);
        Assert.Equal(2, removed);
        await using (var conn = await host.OpenAsync(ct))
        {
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_refresh_tokens WHERE id=@id", new { id = tokenIds[0] }));
            Assert.Equal(tokenIds.Length - 1, await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM oem_refresh_tokens WHERE account_id=@accountId", new { accountId }));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_download_sessions WHERE id=@oldSession", new { oldSession }));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_download_ranges WHERE session_id=@oldSession", new { oldSession }));
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM oem_download_sessions WHERE id=@liveSession", new { liveSession }));
        }
        Assert.Equal(0, await host.Service<OemSessionCleanupService>().RunOnceAsync(ct));
    }
}
