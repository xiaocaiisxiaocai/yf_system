using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Files;

public sealed class FilesMaintenanceService(
    AppDb db,
    AppOptions options,
    ILogger<FilesMaintenanceService> logger) : IHostedService, IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private Task? loop;
    private ulong verifyAfterBlobId;
    private string? orphanScanAfterPath;
    private string? orphanImageScanAfterPath;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.WorkerEnabled) loop = Task.Run(() => RunLoopAsync(stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        stopping.Cancel();
        if (loop is not null)
        {
            try { await loop.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* The caller stopped waiting; the loop is already cancelled. */ }
        }
    }

    public void Dispose() => stopping.Dispose();

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        while (!ct.IsCancellationRequested)
        {
            try { await RunGarbageCollectionAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "文件清理任务失败，将在下一周期重试"); }
            try { if (!await timer.WaitForNextTickAsync(ct)) break; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private bool Migrating => options.StorageRoots.Fallback is not null;

    internal async Task RunGarbageCollectionAsync(CancellationToken ct)
    {
        await RecoverAbandonedMergesAsync(ct);
        await ExpireUploadsAsync(ct);
        // During a storage migration, physical deletion, orphan scans and blob verification wait: they would race
        // the copy or judge a file missing that still sits in the old root. Soft-deleted content is retained anyway.
        // A migration may also start while this cycle runs, so every step re-checks before it begins.
        if (Migrating) return;
        await ResumePendingBlobGarbageCollectionAsync(ct);
        if (Migrating) return;
        await PurgeDeletedFilesAsync(ct);
        if (Migrating) return;
        await VerifyReferencedBlobFilesAsync(ct);
        if (Migrating) return;
        await PurgeOrphanBlobFilesAsync(ct);
        if (Migrating) return;
        await PurgeDeletedMessageImagesAsync(ct);
        if (Migrating) return;
        await PurgeOrphanMessageImagesAsync(ct);
        if (Migrating) return;
        PurgeTemporaryArchives(ct);
        if (Migrating) return;
        await PurgeOrphanUploadDirectoriesAsync(ct);
    }

    private async Task RecoverAbandonedMergesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        UploadSessionRow[] merging;
        await using (var context = EfDb.Use(conn))
        {
            var dbNow = await UploadService.DbNowAsync(context, ct);
            merging = (await context.UploadSessions.Where(session => session.Status == "MERGING").ToArrayAsync(ct))
                .Select(session => UploadService.ToRow(session, dbNow)).ToArray();
        }
        foreach (var candidate in merging)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var mergeLease = await MySqlNamedLock.TryAcquireAsync(
                    conn, UploadService.MergeLockName(conn, candidate.Id), 0, ct);
                if (mergeLease is null) continue;
                var expired = false;
                await using (var tx = await AppDb.BeginTransactionAsync(conn, ct))
                {
                    await using var context = EfDb.Use(conn, tx);
                    var current = await context.UploadSessions
                        .FromSqlInterpolated($"SELECT * FROM upload_sessions WHERE id={candidate.Id} FOR UPDATE")
                        .SingleOrDefaultAsync(ct);
                    if (current is null || current.Status != "MERGING")
                    {
                        await tx.CommitAsync(ct);
                        continue;
                    }
                    var dbNow = await UploadService.DbNowAsync(context, ct);
                    // A released session advisory lock no longer proves that hashing ended:
                    // MergeAsync intentionally has no DB connection during the file read.
                    if (!UploadService.MergeLeaseExpired(current.UpdatedAt, dbNow))
                    {
                        await tx.CommitAsync(ct);
                        continue;
                    }
                    var nextStatus = current.ExpiresAt <= dbNow ? "EXPIRED" : "UPLOADING";
                    var updatedAt = current.UpdatedAt >= dbNow ? current.UpdatedAt.AddSeconds(1) : dbNow;
                    var changed = await context.UploadSessions.Where(session => session.Id == current.Id
                            && session.Status == "MERGING" && session.UpdatedAt == current.UpdatedAt)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.Status, nextStatus)
                            .SetProperty(session => session.UpdatedAt, updatedAt), ct);
                    if (changed != 1)
                    {
                        await tx.CommitAsync(ct);
                        continue;
                    }
                    expired = nextStatus == "EXPIRED";
                    await tx.CommitAsync(ct);
                }
                if (expired)
                {
                    foreach (var root in FileStorage.Roots(options.StorageRoots))
                        FileStorage.DeleteDirectoryTree(root, FileStorage.SessionDirectory(FileStorage.Root(root), candidate.Id), ct);
                }
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "恢复失联文件合并失败 {SessionId}", candidate.Id);
            }
        }
    }

    private async Task ExpireUploadsAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        ExpiredUpload[] expired;
        await using (var context = EfDb.Use(conn))
        {
            var dbNow = await UploadService.DbNowAsync(context, ct);
            expired = await context.UploadSessions.Where(session => session.Status == "UPLOADING" && session.ExpiresAt <= dbNow)
                .Select(session => new ExpiredUpload { Id = session.Id }).ToArrayAsync(ct);
        }
        foreach (var session in expired)
        {
            int claimed;
            await using (var tx = await AppDb.BeginTransactionAsync(conn, ct))
            {
                await using var context = EfDb.Use(conn, tx);
                var dbNow = await UploadService.DbNowAsync(context, ct);
                claimed = await context.UploadSessions
                    .Where(item => item.Id == session.Id && item.Status == "UPLOADING" && item.ExpiresAt <= dbNow)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, "EXPIRED")
                        .SetProperty(item => item.UpdatedAt, dbNow), ct);
                await tx.CommitAsync(ct);
            }
            if (claimed != 1) continue;
            try
            {
                foreach (var configured in FileStorage.Roots(options.StorageRoots))
                {
                    var root = FileStorage.Root(configured);
                    FileStorage.DeleteDirectoryTree(root, FileStorage.SessionDirectory(root, session.Id), ct);
                }
            }
            catch (Exception error) { logger.LogWarning(error, "清理过期上传目录失败 {SessionId}", session.Id); }
        }
    }

    private async Task PurgeDeletedFilesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        DateTime cutoff;
        await using (var context = EfDb.Use(conn))
            cutoff = (await UploadService.DbNowAsync(context, ct)).AddDays(-30);
        ulong afterId = 0;
        while (true)
        {
            DeletedFile[] rows;
            await using (var context = EfDb.Use(conn))
                rows = await context.Files.Where(file => file.Id > afterId
                        && file.Status == FileStatuses.Deleted && file.DeletedAt != null && file.DeletedAt < cutoff)
                    .OrderBy(file => file.Id).Take(500)
                    .Select(file => new DeletedFile
                    {
                        Id = file.Id, BlobId = file.BlobId, Sha256 = file.Sha256, StoragePath = file.StoragePath
                    }).ToArrayAsync(ct);
            if (rows.Length == 0) return;
            foreach (var row in rows)
            {
                afterId = row.Id;
                try
                {
                    if (row.BlobId is not ulong blobId)
                        throw new InvalidOperationException("活动文件缺少 blob 引用，拒绝进入兼容清理路径");
                    await PurgeBlobFileAsync(conn, row, blobId, cutoff, ct);
                }
                catch (Exception error)
                {
                    logger.LogWarning(error, "拒绝或无法清理软删文件 {FileId}", row.Id);
                }
            }
        }
    }

    /// <summary>
    /// Re-hashes referenced blobs in keyset order with a per-cycle byte budget, so one maintenance cycle
    /// cannot saturate storage I/O; the cursor resumes on the next cycle. At least one blob is verified per
    /// cycle so a single blob larger than the budget still makes progress.
    /// </summary>
    internal async Task VerifyReferencedBlobFilesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        ReferencedBlob[] rows;
        await using (var context = EfDb.Use(conn))
            rows = await context.FileBlobs.AsNoTracking()
                .Where(blob => blob.Id > verifyAfterBlobId && blob.State == FileBlobStates.Ready
                    && context.Files.Any(file => file.BlobId == blob.Id && file.Status != "PURGED"))
                .OrderBy(blob => blob.Id).Take(100)
                .Select(blob => new ReferencedBlob(blob.Id, blob.Sha256, blob.SizeBytes, blob.StoragePath))
                .ToArrayAsync(ct);
        if (rows.Length == 0)
        {
            verifyAfterBlobId = 0;
            return;
        }
        var root = FileStorage.Root(options.StorageRoot);
        var budget = (ulong)options.BlobVerifyBytesPerCycle;
        ulong hashed = 0;
        var verified = 0;
        foreach (var blob in rows)
        {
            if (verified > 0 && hashed + blob.SizeBytes > budget) break;
            verifyAfterBlobId = blob.Id;
            verified++;
            hashed += blob.SizeBytes;
            try { await FileBlobStore.VerifyBoundPhysicalFileAsync(root, blob.StoragePath, blob.Sha256, blob.SizeBytes, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogError(error, "引用中的 blob 文件缺失或异常 {BlobId} {Sha256}", blob.Id, blob.Sha256);
            }
        }
    }

    internal ulong VerifyCursor => verifyAfterBlobId;
    internal string? OrphanScanCursor => orphanScanAfterPath;

    /// <summary>
    /// Sort key matching <see cref="EnumerateRegularFiles"/>'s depth-first order: a directory separator
    /// sorts before every file-name character, so a parent's subtree precedes its longer-named siblings.
    /// </summary>
    private static string ScanKey(string path) =>
        path.Replace(Path.DirectorySeparatorChar, '\u0001').Replace(Path.AltDirectorySeparatorChar, '\u0001');

    internal async Task PurgeOrphanBlobFilesAsync(CancellationToken ct)
    {
        var root = FileStorage.Root(options.StorageRoot);
        var blobRoot = Path.Combine(root, "blobs", "sha256");
        if (!Directory.Exists(blobRoot)) return;
        if ((File.GetAttributes(blobRoot) & FileAttributes.ReparsePoint) != 0)
        {
            logger.LogWarning("跳过 blob 根目录符号链接");
            return;
        }
        var cutoff = DateTime.UtcNow.AddHours(-24);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Resume strictly after the cursor by ordinal position, so a cursor file deleted in the
        // meantime (for example the orphan this scan just removed) does not restart the scan.
        var candidates = EnumerateRegularFiles(blobRoot, orphanScanAfterPath, ct).Take(100).ToArray();
        if (candidates.Length == 0)
        {
            orphanScanAfterPath = null;
            return;
        }
        orphanScanAfterPath = candidates[^1];

        await using var conn = await db.OpenAsync(ct);
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
            var sha256 = Path.GetFileName(path).ToLowerInvariant();
            try
            {
                sha256 = FileBlobStore.NormalizeSha256(sha256);
                var expected = FileBlobStore.AbsolutePath(root, sha256);
                if (!string.Equals(Path.GetFullPath(path), expected, comparison)) continue;
                await using var blobLease = await FileBlobStore.AcquireAsync(conn, [sha256], ct);
                await using var context = EfDb.Use(conn);
                if (await context.FileBlobs.AnyAsync(blob => blob.Sha256 == sha256, ct)) continue;
                var resolved = FileStorage.ResolveExistingFile(root, expected, ct);
                if (File.GetLastWriteTimeUtc(resolved) >= cutoff) continue;
                File.Delete(resolved);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "清理孤儿 blob 失败 {Path}", path);
            }
        }
    }

    private async Task PurgeBlobFileAsync(
        MySqlConnector.MySqlConnection conn, DeletedFile candidate, ulong blobId, DateTime cutoff, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(candidate.Sha256))
            throw new InvalidOperationException("blob 文件缺少 SHA-256，拒绝清理");
        await using var blobLease = await FileBlobStore.AcquireAsync(conn, [candidate.Sha256], ct);
        FileBlob? claimedBlob = null;
        await using (var tx = await AppDb.BeginTransactionAsync(conn, ct))
        await using (var context = EfDb.Use(conn, tx))
        {
            var file = await context.Files
                .FromSqlInterpolated($"SELECT * FROM files WHERE id={candidate.Id} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (file is null || file.Status != FileStatuses.Deleted
                || file.DeletedAt is null || file.DeletedAt >= cutoff || file.BlobId != blobId)
            {
                await tx.CommitAsync(ct);
                return;
            }
            var blob = await context.FileBlobs
                .FromSqlInterpolated($"SELECT * FROM file_blobs WHERE id={blobId} FOR UPDATE")
                .SingleAsync(ct);
            if (!blob.Sha256.Equals(FileBlobStore.NormalizeSha256(candidate.Sha256), StringComparison.Ordinal))
                throw new InvalidOperationException("文件与 blob 哈希记录不一致，拒绝清理");

            file.BlobId = null;
            var retainedForHistory = await context.FileCopyRefs.AnyAsync(reference =>
                reference.SourceFileId == file.Id || reference.TargetFileId == file.Id, ct);
            if (retainedForHistory) file.Status = "PURGED";
            else context.Files.Remove(file);
            await context.SaveChangesAsync(ct);

            if (!await context.Files.AnyAsync(other => other.BlobId == blob.Id, ct))
            {
                blob.State = FileBlobStates.GarbageCollectionPending;
                blob.GarbageCollectionStartedAt = await UploadService.DbNowAsync(context, ct);
                await context.SaveChangesAsync(ct);
                claimedBlob = blob;
            }
            await tx.CommitAsync(ct);
        }
        if (claimedBlob is not null)
            await FinalizePendingBlobAsync(conn, claimedBlob.Id, ct);
    }

    private async Task ResumePendingBlobGarbageCollectionAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        PendingBlob[] pending;
        await using (var context = EfDb.Use(conn))
            pending = await context.FileBlobs
                .Where(blob => blob.State == FileBlobStates.GarbageCollectionPending)
                .OrderBy(blob => blob.Id).Take(100)
                .Select(blob => new PendingBlob(blob.Id, blob.Sha256)).ToArrayAsync(ct);
        foreach (var candidate in pending)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var blobLease = await FileBlobStore.AcquireAsync(conn, [candidate.Sha256], ct);
                await FinalizePendingBlobAsync(conn, candidate.Id, ct);
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "恢复 blob 清理失败 {BlobId}", candidate.Id);
            }
        }
    }

    private async Task FinalizePendingBlobAsync(
        MySqlConnector.MySqlConnection conn, ulong blobId, CancellationToken ct)
    {
        await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
        await using var context = EfDb.Use(conn, tx);
        var blob = await context.FileBlobs
            .FromSqlInterpolated($"SELECT * FROM file_blobs WHERE id={blobId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (blob is null || blob.State != FileBlobStates.GarbageCollectionPending
            || await context.Files.AnyAsync(file => file.BlobId == blobId, ct))
        {
            await tx.CommitAsync(ct);
            return;
        }
        // A cycle that began before a storage migration may finish after it started: delete in every root.
        foreach (var root in FileStorage.Roots(options.StorageRoots))
            FileBlobStore.DeleteCanonicalFile(root, blob, ct);
        context.FileBlobs.Remove(blob);
        await context.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal async Task PurgeDeletedMessageImagesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        DateTime cutoff;
        await using (var clock = EfDb.Use(conn))
            cutoff = (await DbClock.UtcNowAsync(clock, ct)).AddDays(-30);
        ulong afterId = 0;
        while (true)
        {
            // Keyset batches bound memory and let later records progress past a damaged path.
            DeletedMessageImage[] candidates;
            await using (var scan = EfDb.Use(conn))
                candidates = await (from image in scan.MessageImages
                    join message in scan.Messages on image.MessageId equals message.Id
                    where image.Id > afterId && message.Status == "DELETED"
                        && message.DeletedAt != null && message.DeletedAt < cutoff
                    orderby image.Id
                    select new DeletedMessageImage(image.Id, image.MessageId)).Take(100).ToArrayAsync(ct);
            if (candidates.Length == 0) return;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                afterId = candidate.Id;
                try
                {
                    await using var tx = await AppDb.BeginTransactionAsync(conn, ct);
                    await using var context = EfDb.Use(conn, tx);
                    // Match the message-before-image order and recheck eligibility under locks.
                    var message = await context.Messages.FromSqlInterpolated(
                        $"SELECT * FROM messages WHERE id={candidate.MessageId} FOR UPDATE").SingleOrDefaultAsync(ct);
                    if (message is null || message.Status != "DELETED" || message.DeletedAt is null || message.DeletedAt >= cutoff)
                        continue;
                    var image = await context.MessageImages.FromSqlInterpolated(
                        $"SELECT * FROM message_images WHERE id={candidate.Id} FOR UPDATE").SingleOrDefaultAsync(ct);
                    if (image is null || image.MessageId != message.Id) continue;
                    if (await context.MessageImages.AnyAsync(other => other.Id != image.Id && other.StoragePath == image.StoragePath, ct))
                        throw new InvalidOperationException("留言图片存储路径被其他记录引用，拒绝清理");
                    var path = MessageImageCleanupPath(options.StorageRoot, image.StoragePath, ct);
                    try { File.Delete(path); }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    // Delete disk first. A crash before commit leaves a retryable missing-file row.
                    context.MessageImages.Remove(image);
                    await context.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    logger.LogWarning(error, "拒绝或无法清理已删除留言图片 {ImageId}", candidate.Id);
                }
            }
        }
    }

    internal string? OrphanImageScanCursor => orphanImageScanAfterPath;

    /// <summary>
    /// A message image is written to disk before its message commits, so a crash in between leaves a file no row
    /// points at. Removes images under <c>message-images</c> that no <c>message_images</c> row references and that
    /// are older than a 24 hour grace period (an upload whose transaction is still open is never that old).
    /// Scans in keyset batches like <see cref="PurgeOrphanBlobFilesAsync"/>, and does nothing during a storage
    /// migration, when the files may still sit in the old root and the rows' paths are resolved there.
    /// </summary>
    internal async Task PurgeOrphanMessageImagesAsync(CancellationToken ct)
    {
        if (Migrating) return;
        var root = FileStorage.Root(options.StorageRoot);
        var imageRoot = Path.Combine(root, "message-images");
        if (!Directory.Exists(imageRoot)) return;
        if ((File.GetAttributes(imageRoot) & FileAttributes.ReparsePoint) != 0)
        {
            logger.LogWarning("跳过留言图片根目录符号链接");
            return;
        }
        var cutoff = DateTime.UtcNow.AddHours(-24);
        var candidates = EnumerateRegularFiles(imageRoot, orphanImageScanAfterPath, ct).Take(100).ToArray();
        if (candidates.Length == 0)
        {
            orphanImageScanAfterPath = null;
            return;
        }
        orphanImageScanAfterPath = candidates[^1];

        await using var conn = await db.OpenAsync(ct);
        foreach (var path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (Migrating) return;
            try
            {
                if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                var storagePath = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                await using var context = EfDb.Use(conn);
                if (await context.MessageImages.AnyAsync(image => image.StoragePath == storagePath, ct)) continue;
                // Re-resolve through the symlink-refusing path check and re-read the age right before deleting.
                var resolved = MessageImageCleanupPath(options.StorageRoot, storagePath, ct);
                if (File.GetLastWriteTimeUtc(resolved) >= cutoff) continue;
                File.Delete(resolved);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "清理孤儿留言图片失败 {Path}", path);
            }
        }
    }

    private static string MessageImageCleanupPath(string configuredRoot, string storagePath, CancellationToken ct)
    {
        var root = FileStorage.Root(configuredRoot);
        var imageRoot = Path.Combine(root, "message-images");
        var path = FileStorage.EnsureLexicallyWithin(imageRoot, Path.Combine(root, storagePath), allowRoot: false);
        var current = root;
        foreach (var component in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            ct.ThrowIfCancellationRequested();
            current = Path.Combine(current, component);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("留言图片清理路径包含符号链接，拒绝清理");
            }
            catch (FileNotFoundException) { /* The path no longer exists, so there is no symbolic link to refuse. */ }
            catch (DirectoryNotFoundException) { /* Same as above. */ }
        }
        return path;
    }

    private sealed record DeletedMessageImage(ulong Id, ulong MessageId);

    private void PurgeTemporaryArchives(CancellationToken ct)
    {
        var root = FileStorage.Root(options.StorageRoot);
        var temp = Path.Combine(root, "tmp");
        if (!Directory.Exists(temp)) return;
        temp = FileStorage.ResolveExisting(root, temp, requireFile: false, ct);
        var cutoff = DateTime.UtcNow.AddHours(-24);
        // Batch downloads now stream; this only removes archives staged on disk by earlier versions.
        foreach (var path in Directory.EnumerateFiles(temp, "yf_files_*.zip", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            try { if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path); }
            catch (Exception error) { logger.LogWarning(error, "清理残留批量下载文件失败"); }
        }
    }

    private async Task PurgeOrphanUploadDirectoriesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var context = EfDb.Use(conn);
        var activeStatuses = new[] { "UPLOADING", "MERGING" };
        var active = (await context.UploadSessions.Where(session => Enumerable.Contains(activeStatuses, session.Status))
            .Select(session => session.Id).ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var root = FileStorage.Root(options.StorageRoot);
        var temp = Path.Combine(root, "tmp");
        if (!Directory.Exists(temp)) return;
        temp = FileStorage.ResolveExisting(root, temp, requireFile: false, ct);
        var cutoff = DateTime.UtcNow.AddHours(-24);
        foreach (var directory in Directory.EnumerateDirectories(temp, "*", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            var info = new DirectoryInfo(directory);
            if (active.Contains(info.Name) || info.LastWriteTimeUtc >= cutoff) continue;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                logger.LogWarning("跳过临时目录中的符号链接 {Directory}", info.Name);
                continue;
            }
            if (!Guid.TryParseExact(info.Name, "D", out _))
            {
                logger.LogWarning("跳过非上传会话命名的临时目录 {Directory}", info.Name);
                continue;
            }
            try
            {
                // The active set above is only a scan optimization. The lease and
                // second database read are the authority, so another IIS worker
                // cannot have its live merge directory removed from a stale snapshot.
                await using var mergeLease = await MySqlNamedLock.TryAcquireAsync(
                    conn, UploadService.MergeLockName(conn, info.Name), 0, ct);
                if (mergeLease is null) continue;
                var isNowActive = await context.UploadSessions.AnyAsync(
                    session => session.Id == info.Name && Enumerable.Contains(activeStatuses, session.Status), ct);
                if (isNowActive) continue;
                FileStorage.DeleteDirectoryTree(root, directory, ct);
            }
            catch (Exception error) { logger.LogWarning(error, "清理孤儿上传目录失败 {Directory}", info.Name); }
        }
    }

    /// <summary>
    /// Regular files under <paramref name="directory"/> in <see cref="ScanKey"/> order, starting strictly after
    /// <paramref name="afterPath"/> when given. A subtree that sorts entirely at or before the cursor is skipped
    /// without being opened, so resuming a scan costs the path down to the cursor instead of re-walking every
    /// directory before it (blobs fan out over up to 65,536 two-level directories).
    /// </summary>
    internal static IEnumerable<string> EnumerateRegularFiles(string directory, string? afterPath, CancellationToken ct) =>
        EnumerateRegularFilesAfter(directory, afterPath is null ? null : ScanKey(afterPath), ct);

    private static IEnumerable<string> EnumerateRegularFilesAfter(string directory, string? after, CancellationToken ct)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos()
                     .OrderBy(entry => entry.FullName, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (entry is DirectoryInfo child)
            {
                // Every key below the child starts with this prefix and sorts before the child's later siblings.
                var prefix = ScanKey(child.FullName) + '\u0001';
                string? nestedAfter = null;
                if (after is not null)
                {
                    if (after.StartsWith(prefix, StringComparison.Ordinal)) nestedAfter = after;
                    else if (string.CompareOrdinal(after, prefix) > 0) continue;
                }
                foreach (var nested in EnumerateRegularFilesAfter(child.FullName, nestedAfter, ct)) yield return nested;
            }
            else
            {
                if (after is not null && string.CompareOrdinal(ScanKey(entry.FullName), after) <= 0) continue;
                yield return entry.FullName;
            }
            // Everything after the first entry past the cursor sorts after it as well.
            after = null;
        }
    }

    private sealed class ExpiredUpload { public string Id { get; set; } = ""; }
    private sealed record PendingBlob(ulong Id, string Sha256);
    private sealed record ReferencedBlob(ulong Id, string Sha256, ulong SizeBytes, string StoragePath);
    private sealed class DeletedFile
    {
        public ulong Id { get; set; }
        public ulong? BlobId { get; set; }
        public string? Sha256 { get; set; }
        public string StoragePath { get; set; } = "";
    }
}
