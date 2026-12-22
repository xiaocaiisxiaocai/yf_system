using Dapper;
using System.Text.Json;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Maintenance;
using Yf.Api.Modules.Oem.Transfers;
using static Yf.Api.Tests.Oem.OemTransferFlowTests;

namespace Yf.Api.Tests.Oem;

/// <summary>A temporarily unavailable OEM volume must not mark files lost; purge removes the old storage root's copy first.</summary>
public sealed class OemStorageSafetyTests
{
    private static async Task<(ulong FileId, string Path)[]> ReleasedInboundFilesAsync(OemTestHost host, OutboundWorld world, int count, CancellationToken ct)
    {
        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "批量回传", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var id = TransferId(draft);
        for (var index = 0; index < count; index++)
            await host.UploadAsync(world.Vendor, id, $"bulk-{index}.pdf", OemTestHost.Pdf("bulk" + index), ct);
        var detail = await world.Vendor.GetAsync($"/api/v1/oem/transfers/{id}", ct).Ok();
        await world.Vendor.VendorSendAsync(id, Version(detail), ct).Ok();
        await host.RunOemJobsAsync(ct);
        await using var conn = await host.OpenAsync(ct);
        return (await conn.QueryAsync<(ulong FileId, string Path)>(
            "SELECT id AS FileId, storage_path AS Path FROM oem_transfer_files WHERE transfer_id=@id ORDER BY id", new { id })).ToArray();
    }

    private static async Task<string[]> PayloadStatusesAsync(OemTestHost host, IEnumerable<ulong> fileIds, CancellationToken ct)
    {
        await using var conn = await host.OpenAsync(ct);
        return (await conn.QueryAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id IN @ids ORDER BY id", new { ids = fileIds.ToArray() })).ToArray();
    }

    private static async Task<int> SuspectAlertsAsync(OemTestHost host, CancellationToken ct)
    {
        await using var conn = await host.OpenAsync(ct);
        return await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_RECONCILE_STORAGE_SUSPECT'");
    }

    [Fact(Timeout = 240_000)]
    public async Task RoutineCheckMarksNothingLostWhileTheVolumeIsUnreadableOrFilesVanishInBulk()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var files = await ReleasedInboundFilesAsync(host, world, OemReconcileService.MassLossMinimumFiles, ct);
        Assert.Equal(OemReconcileService.MassLossMinimumFiles, files.Length);
        var ids = files.Select(file => file.FileId).ToArray();
        Assert.All(await PayloadStatusesAsync(host, ids, ct), status => Assert.Equal("AVAILABLE", status));
        var oemRoot = Path.Combine(host.StorageRoot, "oem");
        string Absolute(string relative) => Path.Combine(oemRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        var backups = files.ToDictionary(file => file.FileId, file => File.ReadAllBytes(Absolute(file.Path)));
        var reconcile = host.Service<OemReconcileService>();

        // The area holding the files is not there (an unmounted or half-restored volume): nothing is marked.
        var available = Path.Combine(oemRoot, "available");
        var parked = Path.Combine(oemRoot, "available-parked");
        Directory.Move(available, parked);
        Assert.Equal(0, await reconcile.RoutineCheckAsync(ct));
        Directory.Move(parked, available);
        Assert.All(await PayloadStatusesAsync(host, ids, ct), status => Assert.Equal("AVAILABLE", status));
        Assert.Equal(1, await SuspectAlertsAsync(host, ct));

        // A sound check clears the outage, so the next one is alerted again.
        Assert.Equal(0, await reconcile.RoutineCheckAsync(ct));
        foreach (var file in files) File.Delete(Absolute(file.Path));
        Assert.Equal(0, await reconcile.RoutineCheckAsync(ct));
        Assert.All(await PayloadStatusesAsync(host, ids, ct), status => Assert.Equal("AVAILABLE", status));
        Assert.Equal(2, await SuspectAlertsAsync(host, ct));

        // Below the mass-loss threshold a loss is still flagged, as before.
        foreach (var file in files) File.WriteAllBytes(Absolute(file.Path), backups[file.FileId]);
        foreach (var file in files.Take(OemReconcileService.MassLossMinimumFiles - 1)) File.Delete(Absolute(file.Path));
        Assert.Equal(OemReconcileService.MassLossMinimumFiles - 1, await reconcile.RoutineCheckAsync(ct));
        var statuses = await PayloadStatusesAsync(host, ids, ct);
        Assert.Equal(OemReconcileService.MassLossMinimumFiles - 1, statuses.Count(status => status == "STORAGE_LOST"));
        Assert.Single(statuses, status => status == "AVAILABLE");
        Assert.Equal(2, await SuspectAlertsAsync(host, ct));
    }

    [Fact(Timeout = 240_000)]
    public async Task SpecificationCacheSweepRemovesOnlyStaleUnreferencedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var cache = Directory.CreateDirectory(Path.Combine(host.StorageRoot, "oem", "ipms-specs")).FullName;
        string Put(string name, bool stale = true)
        {
            var path = Path.Combine(cache, name);
            File.WriteAllText(path, "x");
            if (stale) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
            return path;
        }
        static string Id(char digit) => new(digit, 32);
        string[] kept =
        [
            Put(Id('1') + ".pdf"), Put(Id('2') + ".dwg"), Put(Id('2') + ".dwg.preview.dxf"),
            Put(Id('3') + ".pdf"), Put(Id('4') + ".pdf"), Put(Id('5') + ".pdf", stale: false), Put("notes.txt"),
        ];
        string[] removed = [Put(Id('6') + ".pdf"), Put(Id('6') + ".pdf.preview.dxf"), Put(Id('1') + ".pdf.part")];
        await using var conn = await host.OpenAsync(ct);
        await conn.ExecuteAsync($$"""
            INSERT INTO mes_function_specs(work_order_no,specification_id,work_id,label_json,approved,fingerprint,fetched_at,export_path)
            VALUES('SWEEP','S','W','{}',1,'fp',UTC_TIMESTAMP(3),'ipms-specs/{{Id('1')}}.pdf');
            INSERT INTO mes_function_spec_files(work_order_no,sort,file_name,url,cache_path)
            VALUES('SWEEP',0,'a.dwg','u','ipms-specs/{{Id('2')}}.dwg');
            INSERT INTO mes_function_spec_revisions(work_order_no,fingerprint,snapshot,archived_at)
            VALUES('SWEEP','old','{"Spec":{"ExportPath":"ipms-specs/{{Id('3')}}.pdf"},"Files":[{"CachePath":"ipms-specs/{{Id('4')}}.pdf"},{"CachePath":null}]}',UTC_TIMESTAMP(3));
            """);
        var reconcile = host.Service<OemReconcileService>();

        await conn.ExecuteAsync("INSERT INTO mes_function_spec_revisions(work_order_no,fingerprint,snapshot,archived_at) VALUES('BROKEN','x','{',UTC_TIMESTAMP(3))");
        Assert.Equal(0, await reconcile.SweepSpecCacheAsync(ct));
        Assert.All(removed, path => Assert.True(File.Exists(path)));

        await conn.ExecuteAsync("DELETE FROM mes_function_spec_revisions WHERE work_order_no='BROKEN'");
        Assert.Equal(removed.Length, await reconcile.SweepSpecCacheAsync(ct));
        Assert.All(kept, path => Assert.True(File.Exists(path), path));
        Assert.All(removed, path => Assert.False(File.Exists(path), path));
    }

    [Theory(Timeout = 240_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReappearingContentRestoresOnlyItsStorageStateAndAuditOnce(bool available)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var draft = await world.Vendor.PostAsync("/api/v1/oem/transfers", new { title = "找回文件", outsourceItemId = world.OutsourceItemId }, ct).Ok();
        var transferId = TransferId(draft);
        await host.UploadAsync(world.Vendor, transferId, "restored.pdf", OemTestHost.Pdf("restored"), ct);
        var detail = await world.Vendor.GetAsync($"/api/v1/oem/transfers/{transferId}", ct).Ok();
        await world.Vendor.VendorSendAsync(transferId, Version(detail), ct).Ok();
        if (available) await host.RunOemJobsAsync(ct);
        await using var conn = await host.OpenAsync(ct);
        var (fileId, relative) = await conn.QuerySingleAsync<(ulong FileId, string Path)>(
            "SELECT id AS FileId, storage_path AS Path FROM oem_transfer_files WHERE transfer_id=@transferId", new { transferId });
        var absolute = Path.Combine(host.StorageRoot, "oem", relative.Replace('/', Path.DirectorySeparatorChar));
        var original = await File.ReadAllBytesAsync(absolute, ct);
        var purgeBefore = await conn.QuerySingleAsync<(DateTime? Due, string? Reason)>(
            "SELECT purge_due_at AS Due,purge_reason AS Reason FROM oem_transfer_files WHERE id=@fileId", new { fileId });
        File.Delete(absolute);
        var reconcile = host.Service<OemReconcileService>();
        Assert.Equal(1, await reconcile.RoutineCheckAsync(ct));
        Assert.Equal("STORAGE_LOST", await conn.ExecuteScalarAsync<string>(
            "SELECT payload_status FROM oem_transfer_files WHERE id=@fileId", new { fileId }));
        var lifecycle = await conn.ExecuteScalarAsync<string>(
            "SELECT lifecycle_status FROM oem_transfers WHERE id=@transferId", new { transferId });
        Assert.Equal(available ? "RELEASED" : "BLOCKED", lifecycle);
        // BLOCKED files were outside the on-disk purge schedule; recovery fills that existing retention.
        if (!available)
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET purge_due_at=NULL,purge_reason=NULL WHERE id=@fileId", new { fileId });

        await File.WriteAllBytesAsync(absolute, original, ct);
        Assert.Equal(1, await reconcile.RoutineCheckAsync(ct));
        var recovered = await conn.QuerySingleAsync<(string Status, DateTime? Due, string? Reason)>(
            "SELECT payload_status AS Status,purge_due_at AS Due,purge_reason AS Reason FROM oem_transfer_files WHERE id=@fileId", new { fileId });
        Assert.Equal(available ? "AVAILABLE" : "QUARANTINED", recovered.Status);
        if (available)
        {
            Assert.Equal(purgeBefore.Due, recovered.Due);
            Assert.Equal(purgeBefore.Reason, recovered.Reason);
        }
        else
        {
            Assert.NotNull(recovered.Due);
            Assert.Equal("BLOCKED", recovered.Reason);
        }
        Assert.Equal(lifecycle, await conn.ExecuteScalarAsync<string>(
            "SELECT lifecycle_status FROM oem_transfers WHERE id=@transferId", new { transferId }));
        var audit = await conn.QuerySingleAsync<string>("SELECT detail FROM audit_logs WHERE action='OEM_FILE_STORAGE_RESTORED'");
        using (var document = JsonDocument.Parse(audit))
        {
            Assert.Equal(available ? "available" : "quarantine", document.RootElement.GetProperty("area").GetString());
            Assert.False(document.RootElement.TryGetProperty("path", out _));
            Assert.False(document.RootElement.TryGetProperty("storagePath", out _));
        }
        Assert.Equal(0, await reconcile.RoutineCheckAsync(ct));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_FILE_STORAGE_RESTORED'"));
    }

    [Fact(Timeout = 240_000)]
    public async Task ReappearingFileOnAbandonedDraftIsScheduledForPurge()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var draft = await CreateOutboundAsync(world, "废弃草稿找回", ct);
        var transferId = TransferId(draft);
        await host.UploadAsync(world.Sender, transferId, "abandoned.pdf", OemTestHost.Pdf("abandoned"), ct);
        await host.RunOemJobsAsync(ct);

        await using var conn = await host.OpenAsync(ct);
        var (fileId, relative) = await conn.QuerySingleAsync<(ulong FileId, string Path)>(
            "SELECT id AS FileId, storage_path AS Path FROM oem_transfer_files WHERE transfer_id=@transferId", new { transferId });
        var absolute = Path.Combine(host.StorageRoot, "oem", relative.Replace('/', Path.DirectorySeparatorChar));
        var original = await File.ReadAllBytesAsync(absolute, ct);
        File.Delete(absolute);

        var reconcile = host.Service<OemReconcileService>();
        Assert.Equal(1, await reconcile.RoutineCheckAsync(ct));
        Assert.Equal("STORAGE_LOST", await conn.ExecuteScalarAsync<string>(
            "SELECT payload_status FROM oem_transfer_files WHERE id=@fileId", new { fileId }));

        // Abandon the draft while its file is STORAGE_LOST: SchedulePurgeAsync skips non-on-disk files, leaving purge_due_at null.
        await conn.ExecuteAsync("UPDATE oem_transfers SET updated_at=UTC_TIMESTAMP(3) - INTERVAL 40 DAY WHERE id=@transferId", new { transferId });
        Assert.Equal(1, await host.Service<OemPurgeService>().ExpireDraftsAsync(host.Service<OemTransferService>(), ct));
        Assert.Equal("ABANDONED", await conn.ExecuteScalarAsync<string>(
            "SELECT lifecycle_status FROM oem_transfers WHERE id=@transferId", new { transferId }));
        Assert.Null(await conn.ExecuteScalarAsync<DateTime?>(
            "SELECT purge_due_at FROM oem_transfer_files WHERE id=@fileId", new { fileId }));

        // When the file reappears on disk, reconcile restores it AND schedules immediate purge on the abandoned draft.
        await File.WriteAllBytesAsync(absolute, original, ct);
        Assert.Equal(1, await reconcile.RoutineCheckAsync(ct));
        var recovered = await conn.QuerySingleAsync<(string Status, DateTime? Due, string? Reason)>(
            "SELECT payload_status AS Status, purge_due_at AS Due, purge_reason AS Reason FROM oem_transfer_files WHERE id=@fileId", new { fileId });
        Assert.Equal("AVAILABLE", recovered.Status);
        Assert.NotNull(recovered.Due);
        Assert.Equal(PurgeReasons.DraftExpired, recovered.Reason);

        Assert.Equal(1, await host.Service<OemPurgeService>().RunOnceAsync(ct));
        Assert.False(File.Exists(absolute));
        Assert.Equal("PURGED", await conn.ExecuteScalarAsync<string>(
            "SELECT payload_status FROM oem_transfer_files WHERE id=@fileId", new { fileId }));
    }

    [Fact(Timeout = 240_000)]
    public async Task ReappearingContentWithTheSameSizeButDifferentHashStaysStorageLost()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var (fileId, relative) = Assert.Single(await ReleasedInboundFilesAsync(host, world, 1, ct));
        var absolute = Path.Combine(host.StorageRoot, "oem", relative.Replace('/', Path.DirectorySeparatorChar));
        var changed = await File.ReadAllBytesAsync(absolute, ct);
        File.Delete(absolute);
        var reconcile = host.Service<OemReconcileService>();
        Assert.Equal(1, await reconcile.RoutineCheckAsync(ct));
        changed[0] ^= 1;
        await File.WriteAllBytesAsync(absolute, changed, ct);

        Assert.Equal(0, await reconcile.RoutineCheckAsync(ct));
        Assert.Equal(["STORAGE_LOST"], await PayloadStatusesAsync(host, [fileId], ct));
        await using var conn = await host.OpenAsync(ct);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM audit_logs WHERE action='OEM_FILE_STORAGE_RESTORED'"));
    }

    [Fact(Timeout = 240_000)]
    public async Task PurgeRemovesTheOldRootCopyFirstAndStaysPendingWhileAnyCopyRemains()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OemTestHost.StartAsync(ct);
        var world = await OutboundWorldAsync(host, ct);
        var (fileId, relative) = Assert.Single(await ReleasedInboundFilesAsync(host, world, 1, ct));
        var options = host.Service<AppOptions>();
        var oldRoot = Path.Combine(host.StorageRoot, "oem-old");
        var local = relative.Replace('/', Path.DirectorySeparatorChar);
        var current = Path.Combine(host.StorageRoot, "oem", local);
        var old = Path.Combine(oldRoot, local);
        Directory.CreateDirectory(Path.GetDirectoryName(old)!);
        // A copy in the old root that cannot be deleted (a directory stands where the file should be).
        Directory.CreateDirectory(old);
        await using (var conn = await host.OpenAsync(ct))
            await conn.ExecuteAsync("UPDATE oem_transfer_files SET purge_due_at=UTC_TIMESTAMP(3) - INTERVAL 1 MINUTE WHERE id=@fileId", new { fileId });

        options.OemStorageFallbackRoot = oldRoot;
        try
        {
            var purge = host.Service<OemPurgeService>();
            // The old root is handled first and its failure stops the purge: the new root's copy stays, so a
            // migration cannot copy anything back, and the row is not reported as purged.
            Assert.Equal(0, await purge.RunOnceAsync(ct));
            Assert.True(File.Exists(current), "the current copy must outlive a failed delete of the old copy");
            await using (var conn = await host.OpenAsync(ct))
            {
                Assert.Equal("PURGE_PENDING", await conn.ExecuteScalarAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id=@fileId", new { fileId }));
                await conn.ExecuteAsync("UPDATE oem_transfer_files SET purge_next_attempt_at=NULL WHERE id=@fileId", new { fileId });
            }

            // With a deletable old copy next to the current one, a retry removes both and only then marks it purged.
            Directory.Delete(old);
            File.Copy(current, old);
            Assert.Equal(1, await purge.RunOnceAsync(ct));
            Assert.False(File.Exists(current));
            Assert.False(File.Exists(old));
            await using var verify = await host.OpenAsync(ct);
            Assert.Equal("PURGED", await verify.ExecuteScalarAsync<string>("SELECT payload_status FROM oem_transfer_files WHERE id=@fileId", new { fileId }));
        }
        finally
        {
            options.OemStorageFallbackRoot = null;
            try { Directory.Delete(oldRoot, recursive: true); } catch { }
        }
    }
}
