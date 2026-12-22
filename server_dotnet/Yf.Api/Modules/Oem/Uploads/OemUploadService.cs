using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Delivery;
using Yf.Api.Modules.Oem.Policies;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Oem.Validation;

namespace Yf.Api.Modules.Oem.Uploads;

public sealed record OemUploadInit(string FileName, ulong FileSize, string? FileMd5);

/// <summary>
/// Chunked, resumable uploads into the OEM quarantine. Only the actual sender of a draft
/// may upload. Quotas are decided under the vendor row lock: per-file and per-transfer
/// size, concurrent sessions per vendor, and the vendor's online storage (which counts
/// files in both directions plus bytes reserved by unfinished uploads). A merged file is
/// always QUARANTINED + PENDING and gets a validation job; it is never directly available.
/// </summary>
public sealed partial class OemUploadService(
    IDbContextFactory<YfDbContext> dbFactory,
    AppDb appDb,
    OemStorage storage,
    OemAuditWriter audit,
    OemDownloadRateLimiter rateLimiter,
    ILogger<OemUploadService> logger)
{
    private readonly OemItemBackoff<string> expiryBackoff = new();
    /// <summary>
    /// Files of one vendor that may be waiting for or undergoing validation. The validation worker is a single
    /// queue, so a vendor that keeps uploading cannot be allowed to bury the others. Checked when a session is
    /// initialised; sessions already open may still add up to the concurrent-upload limit on top.
    /// </summary>
    internal const int MaxUnfinishedValidationsPerCompany = 100;

    /// <summary>Lets the client reject an unsupported file before any draft or upload session is created.</summary>
    public async Task<OemUploadRulesResponse> RulesAsync(OemActor actor, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var settings = await OemSettings.LoadAsync(uow.Db, ct);
        var direction = current is InternalOemActor ? TransferDirections.InternalToOem : TransferDirections.OemToInternal;
        return new OemUploadRulesResponse(settings.AllowedExtensions(direction).Order(StringComparer.Ordinal).ToArray());
    }

    public async Task<OemUploadSessionInitResponse> InitAsync(OemActor actor, ulong transferId, OemUploadInit request, CancellationToken ct)
    {
        rateLimiter.Require(actor, OemDownloadRateLimiter.UploadInitScope);
        var name = ValidateFileName(request.FileName);
        var extension = ExtensionOf(name);
        if (request.FileSize == 0) throw ApiException.BadRequest("空文件不可上传");
        if (request.FileMd5 is not null && !Md5Pattern().IsMatch(request.FileMd5)) throw ApiException.BadRequest("文件 MD5 摘要格式无效");
        var md5 = request.FileMd5?.ToLowerInvariant();
        storage.Root();

        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var transfer = await OemTransferProgression.LockTransferAsync(uow, transferId, ct);
        await OemTransferService.EnsureOwnDraftAsync(uow, current, transfer, ct);
        if (current is InternalOemActor) await EnsureDraftWriteAsync(uow, current, ct);
        var settings = await OemSettings.LoadAsync(uow.Db, ct);
        if (settings.ReconcileRequired) throw new ApiException(503, 50302, "系统正在进行存储核对，暂时不能上传");
        if (!settings.AllowedExtensions(transfer.Direction).Contains(extension)) throw ApiException.BadRequest($"不允许上传 .{extension} 类型的文件");
        if (request.FileSize > settings.MaxFileSize) throw ApiException.BadRequest($"文件超过大小上限 {settings.MaxFileSize / 1024 / 1024} MB");
        if (md5 is not null)
        {
            var resumable = await uow.Db.OemUploadSessions.AsNoTracking().Where(session => session.TransferId == transferId
                    && session.UploaderRealm == current.Realm && session.UploaderId == current.Id && session.FileName == name
                    && session.FileSize == request.FileSize && session.FileMd5 == md5 && session.Status == UploadStatuses.Uploading
                    && session.ExpiresAt > uow.Now)
                .OrderByDescending(session => session.CreatedAt).FirstOrDefaultAsync(ct);
            if (resumable is not null)
                return new OemUploadSessionInitResponse(resumable.Id, resumable.ChunkSize, resumable.TotalChunks, UploadedChunks(resumable), Resumed: true);
        }

        // Quota decisions for one vendor are serialised on the vendor row.
        await OemLocks.ForUpdate<OemCompany>(uow.Db, transfer.OemCompanyId).SingleAsync(ct);
        // The new session references the uploader; lock order transfer → company → account (see OemLocks).
        await OemAccountLock.ShareAsync(uow, current, ct);
        var onDisk = PayloadStatuses.OnDisk;
        var companyTransfers = uow.Db.OemTransfers.Where(item => item.OemCompanyId == transfer.OemCompanyId).Select(item => item.Id);
        var activeSessions = uow.Db.OemUploadSessions.Where(session => companyTransfers.Contains(session.TransferId)
            && ((session.Status == UploadStatuses.Uploading && session.ExpiresAt > uow.Now) || session.Status == UploadStatuses.Merging));
        if (await activeSessions.CountAsync(ct) >= settings.MaxConcurrentPerCompany)
            throw ApiException.Conflict("该厂商同时进行的上传过多，请稍后重试");
        var unfinishedValidations = await uow.Db.OemFileScanJobs
            .Where(job => job.Status == ValidationJobStatuses.Pending || job.Status == ValidationJobStatuses.Running)
            .Join(uow.Db.OemTransferFiles, job => job.FileId, file => file.Id, (job, file) => file.TransferId)
            .CountAsync(fileTransferId => companyTransfers.Contains(fileTransferId), ct);
        if (unfinishedValidations >= MaxUnfinishedValidationsPerCompany)
            throw ApiException.Conflict("该厂商等待校验的文件过多，请等待已上传文件校验完成后再继续上传");
        var storedBytes = (ulong)(await uow.Db.OemTransferFiles
            .Where(file => companyTransfers.Contains(file.TransferId) && Enumerable.Contains(onDisk, file.PayloadStatus))
            .SumAsync(file => (decimal?)file.SizeBytes, ct) ?? 0m);
        var reservedBytes = (ulong)(await activeSessions.SumAsync(session => (decimal?)session.ReservedBytes, ct) ?? 0m);
        if (storedBytes + reservedBytes + request.FileSize > settings.MaxStoragePerCompany)
            throw ApiException.Conflict("该厂商的在线存储配额不足，请等待已到期文件清理或联系管理员调整配额");
        var transferBytes = (ulong)(await OemTransferFiles.Members(uow.Db, transferId).Where(file => Enumerable.Contains(onDisk, file.PayloadStatus))
            .SumAsync(file => (decimal?)file.SizeBytes, ct) ?? 0m);
        var transferReserved = (ulong)(await activeSessions.Where(session => session.TransferId == transferId)
            .SumAsync(session => (decimal?)session.ReservedBytes, ct) ?? 0m);
        if (transferBytes + transferReserved + request.FileSize > settings.MaxTransferSize)
            throw ApiException.BadRequest($"单个传递单的附件总大小不能超过 {settings.MaxTransferSize / 1024 / 1024} MB");
        // Merging needs room for the chunks and the merged copy at the same time.
        storage.EnsureFreeSpace(checked(request.FileSize * 2));

        var chunkSize = settings.ChunkSize;
        var totalChunks = request.FileSize / chunkSize + (request.FileSize % chunkSize == 0 ? 0UL : 1UL);
        if (totalChunks > uint.MaxValue) throw ApiException.BadRequest("文件分片数量超出限制");
        var sessionId = Guid.NewGuid().ToString("D");
        var directory = storage.SessionDirectory(sessionId, create: true, ct);
        try
        {
            uow.Db.OemUploadSessions.Add(new OemUploadSession
            {
                Id = sessionId, TransferId = transferId, UploaderRealm = current.Realm, UploaderId = current.Id, FileName = name,
                FileSize = request.FileSize, FileMd5 = md5, ChunkSize = chunkSize, TotalChunks = (uint)totalChunks,
                TempDir = Path.GetRelativePath(storage.Root(), directory).Replace(Path.DirectorySeparatorChar, '/'),
                ReservedBytes = request.FileSize, Status = UploadStatuses.Uploading, ExpiresAt = uow.Now.Add(settings.UploadSessionTtl),
                CreatedAt = uow.Now, UpdatedAt = uow.Now,
            });
            await uow.Db.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await TryDeleteDirectoryAsync(directory);
            throw;
        }
        return new OemUploadSessionInitResponse(sessionId, chunkSize, (uint)totalChunks, Array.Empty<uint>(), Resumed: false);
    }

    public async Task<OemUploadSessionResponse> GetAsync(OemActor actor, string sessionId, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
        var session = await LoadOwnSessionAsync(uow, current, sessionId, forUpdate: false, ct);
        return new OemUploadSessionResponse(
            session.Id, session.Status, session.ChunkSize, session.TotalChunks, session.FileName, session.FileSize,
            session.Status == UploadStatuses.Uploading ? UploadedChunks(session) : [], session.ResultFileId,
            Expired: session.ExpiresAt <= uow.Now);
    }

    public async Task PutChunkAsync(OemActor actor, string sessionId, int index, HttpRequest request, CancellationToken ct)
    {
        if (index < 0) throw ApiException.BadRequest("分片序号越界");
        var declaredDigest = DeclaredChunkDigest(request);
        OemUploadSession session;
        await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct))
        {
            var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
            session = await LoadOwnSessionAsync(uow, current, sessionId, forUpdate: false, ct);
            if (current is InternalOemActor) await EnsureDraftWriteAsync(uow, current, ct);
            await OemSettings.EnsureStorageSettledAsync(uow.Db, "上传", ct);
            if (session.Status != UploadStatuses.Uploading) throw ApiException.Conflict("会话不可上传（可能已合并或放弃）");
            if (session.ExpiresAt <= uow.Now) throw ApiException.Conflict("上传会话已过期，请重新发起");
        }
        if ((uint)index >= session.TotalChunks) throw ApiException.BadRequest("分片序号越界");
        var expected = ExpectedChunkLength(session, (uint)index);
        if (request.ContentLength is long length && (ulong)length != expected)
            throw ApiException.BadRequest($"分片大小不符：期望 {expected}，实际 {length}");
        storage.EnsureFreeSpace(expected);
        var path = storage.ChunkPath(sessionId, (uint)index);
        storage.SessionDirectory(sessionId, create: true, ct);
        var temporary = path + $".{Guid.NewGuid():N}.uploading";
        var open = true;
        var writeFailed = false;
        try
        {
            var actualDigest = await WriteExactAsync(request.Body, temporary, expected, ct);
            // Checked before the chunk replaces anything: a mismatching body never becomes a chunk.
            if (declaredDigest is not null && !actualDigest.Equals(declaredDigest, StringComparison.Ordinal))
                throw ApiException.BadRequest("分片 SHA-256 校验失败");
            // The chunk replaces its predecessor under the session row lock, re-reading the status there: a merge
            // sets MERGING under the same lock and then reads the chunks, so once it has started no chunk can
            // change underneath it, and a swap that won the lock first is complete before the merge checks.
            await using var swap = await OemUnitOfWork.BeginAsync(dbFactory, ct);
            var locked = await LoadOwnSessionAsync(swap, actor, sessionId, forUpdate: true, ct);
            // Receiving the body holds no authorization locks. Recheck at publication, after any
            // wait for the session row, while the business gate still protects this transaction.
            await swap.RefreshNowAsync(ct);
            var uploader = await OemAuthorizer.RecheckAsync(swap, actor, ct);
            if (uploader is InternalOemActor) await EnsureDraftWriteAsync(swap, uploader, ct);
            if (locked.Status != UploadStatuses.Uploading) throw ApiException.Conflict("会话不可上传（可能已合并或放弃）");
            if (locked.ExpiresAt <= swap.Now) throw ApiException.Conflict("上传会话已过期，请重新发起");
            File.Move(temporary, path, overwrite: true);
            await swap.CommitAsync(ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("OEM chunk write failed ({ErrorType}).", error.GetType().Name);
            writeFailed = true;
        }
        finally
        {
            TryDeleteFile(temporary);
            open = await RemoveIfClosedAsync(sessionId);
        }
        // An abort can remove the session directory under an in-flight write (POSIX allows it
        // while the file is open), so the write then fails. Report the closed session, not a
        // storage fault.
        if (!open) throw ApiException.Conflict("会话不可上传（可能已合并或放弃）");
        if (writeFailed) throw new ApiException(503, 50303, "上传分片暂时无法写入，请稍后重试");
    }

    /// <summary>
    /// Chunk writes do not take the merge lock (chunks upload in parallel), so an abort, expiry or
    /// completed merge may have removed the session directory while a chunk was being written and
    /// the write recreated it. Re-reads the committed status and removes the directory of a session
    /// that is no longer open; false when it was removed.
    /// </summary>
    private async Task<bool> RemoveIfClosedAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string? status;
            await using (var uow = await OemUnitOfWork.ReadAsync(dbFactory, timeout.Token))
                status = await uow.Db.OemUploadSessions.AsNoTracking().Where(item => item.Id == sessionId)
                    .Select(item => item.Status).SingleOrDefaultAsync(timeout.Token);
            if (status is UploadStatuses.Uploading or UploadStatuses.Merging) return true;
            await TryDeleteDirectoryAsync(storage.SessionDirectory(sessionId, create: false, timeout.Token));
            return false;
        }
        catch (Exception error)
        {
            logger.LogWarning("OEM chunk session recheck failed ({ErrorType}).", error.GetType().Name);
            return true;
        }
    }

    public async Task AbortAsync(OemActor actor, string sessionId, CancellationToken ct)
    {
        await using var mergeLock = await AcquireMergeLockAsync(sessionId, ct);
        await using (var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct))
        {
            var current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
            var session = await LoadOwnSessionAsync(uow, current, sessionId, forUpdate: true, ct);
            if (session.Status == UploadStatuses.Completed) throw ApiException.Conflict("会话已完成，不可放弃");
            if (session.Status is UploadStatuses.Uploading or UploadStatuses.Merging)
            {
                session.Status = UploadStatuses.Aborted;
                session.ReservedBytes = 0;
                session.UpdatedAt = uow.Now;
                await uow.Db.SaveChangesAsync(ct);
            }
            await uow.CommitAsync(ct);
        }
        await TryDeleteDirectoryAsync(storage.SessionDirectory(sessionId, create: false, ct));
    }

    public async Task<OemUploadedFileResponse> MergeAsync(OemActor actor, string sessionId, CancellationToken ct)
    {
        await using var mergeLock = await AcquireMergeLockAsync(sessionId, ct);
        OemUploadSession session;
        OemActor current;
        await using (var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct))
        {
            current = await OemAuthorizer.RecheckAsync(uow, actor, ct);
            session = await LoadOwnSessionAsync(uow, current, sessionId, forUpdate: true, ct);
            if (current is InternalOemActor) await EnsureDraftWriteAsync(uow, current, ct);
            if (session.Status == UploadStatuses.Completed && session.ResultFileId is ulong done)
            {
                await uow.CommitAsync(ct);
                return await FileJsonAsync(done, ct);
            }
            if (session.Status is not (UploadStatuses.Uploading or UploadStatuses.Merging)) throw ApiException.Conflict("会话已失效");
            await OemSettings.EnsureStorageSettledAsync(uow.Db, "上传", ct);
            if (session.ExpiresAt <= uow.Now) throw ApiException.Conflict("上传会话已过期，请重新发起");
            var missing = Enumerable.Range(0, (int)session.TotalChunks).Select(i => (uint)i).Except(UploadedChunks(session)).Count();
            if (missing > 0) throw ApiException.BadRequest($"分片不完整：还缺 {missing} 个分片");
            session.Status = UploadStatuses.Merging;
            session.UpdatedAt = uow.Now;
            await uow.Db.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }

        var directory = storage.SessionDirectory(sessionId, create: false, ct);
        var mergeTemp = Path.Combine(directory, "merged.tmp");
        TryDeleteFile(mergeTemp);
        string? movedTo = null;
        var committed = false;
        try
        {
            var root = storage.RootOf(directory);
            var chunks = new List<string>((int)session.TotalChunks);
            for (uint i = 0; i < session.TotalChunks; i++)
                chunks.Add(FileStorage.ResolveExistingFile(root, storage.ChunkPath(sessionId, i), ct));
            var hash = await FileStorage.HashAndCopyAsync(chunks, mergeTemp, session.FileSize, ct);
            if (hash.Bytes != session.FileSize) throw ApiException.BadRequest($"合并文件大小不符：期望 {session.FileSize}，实际 {hash.Bytes}");
            if (session.FileMd5 is not null && !hash.Md5.Equals(session.FileMd5, StringComparison.OrdinalIgnoreCase))
                throw ApiException.BadRequest("文件 MD5 校验失败，请重新上传");

            var storedName = OemStorage.NewStoredName();
            var relative = OemStorage.QuarantineRelative(storedName);
            // Same root as the session so the final move is a rename (a session may predate a storage migration).
            var target = storage.AbsoluteBeside(relative, directory);
            storage.EnsureParent(target, ct);
            ulong fileId;
            await using (var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct))
            {
                current = await OemAuthorizer.RecheckAsync(uow, current, ct);
                var transfer = await OemTransferProgression.LockTransferAsync(uow, session.TransferId, ct);
                await OemTransferService.EnsureOwnDraftAsync(uow, current, transfer, ct);
                if (current is InternalOemActor) await EnsureDraftWriteAsync(uow, current, ct);
                var locked = await LoadOwnSessionAsync(uow, current, sessionId, forUpdate: true, ct);
                if (locked.Status != UploadStatuses.Merging) throw ApiException.Conflict("上传会话状态已变化，请重新查询");
                // The new file references the uploader; lock order transfer → session → account (see OemLocks).
                await OemAccountLock.ShareAsync(uow, current, ct);
                // Re-checked right before the file appears in quarantine: the reconcile
                // orphan sweep must never see a stored file whose row is not yet committed.
                await OemSettings.EnsureStorageSettledAsync(uow.Db, "上传", ct);
                File.Move(mergeTemp, target, overwrite: false);
                movedTo = target;
                var extension = ExtensionOf(session.FileName);
                var file = new OemTransferFile
                {
                    TransferId = session.TransferId,
                    UploadedByInternalUserId = current is InternalOemActor ? current.Id : null,
                    UploadedByOemAccountId = current is OemAccountActor ? current.Id : null,
                    OriginalName = session.FileName, StoredName = storedName, Ext = extension,
                    MimeType = FileStorage.MimeType(session.FileName), SizeBytes = session.FileSize, Md5 = hash.Md5, Sha256 = hash.Sha256,
                    StoragePath = relative, PayloadStatus = PayloadStatuses.Quarantined, ScanStatus = ValidationStatuses.Pending,
                    PurgeAttemptCount = 0, ConcurrencyVersion = 0, CreatedAt = uow.Now, UpdatedAt = uow.Now,
                };
                uow.Db.OemTransferFiles.Add(file);
                await uow.Db.SaveChangesAsync(ct);
                uow.Db.OemFileScanJobs.Add(new OemFileScanJob
                {
                    FileId = file.Id, FileSha256 = hash.Sha256, FileSizeBytes = session.FileSize, Status = ValidationJobStatuses.Pending,
                    AttemptCount = 0, NextAttemptAt = uow.Now, ConcurrencyVersion = 0, CreatedAt = uow.Now,
                });
                locked.Status = UploadStatuses.Completed;
                locked.ResultFileId = file.Id;
                locked.ReservedBytes = 0;
                locked.UpdatedAt = uow.Now;
                OemTransferProgression.Touch(uow, transfer);
                await uow.Db.SaveChangesAsync(ct);
                await OemTransferListing.RefreshFilesPurgedAsync(uow.Db, session.TransferId, ct);
                await audit.WriteAsync(uow, current, "OEM_FILE_UPLOAD", "oem_file", file.Id, new
                {
                    targetName = file.OriginalName, transferId = file.TransferId, file.SizeBytes, file.Sha256,
                    // From starting the upload to the stored file: includes pauses before a resume and the final hash.
                    durationMs = Files.TransferMetrics.DurationMs(uow.Now - locked.CreatedAt),
                    bytesPerSecond = Files.TransferMetrics.BytesPerSecond(file.SizeBytes, uow.Now - locked.CreatedAt),
                }, ct);
                await uow.CommitAsync(ct);
                committed = true;
                fileId = file.Id;
            }
            await TryDeleteDirectoryAsync(directory);
            return await FileJsonAsync(fileId, ct);
        }
        catch (Exception error)
        {
            // A commit can succeed even though CommitAsync reported a fault (e.g. the connection
            // dropped while the OK was in flight). Only delete the stored file when a fresh read
            // proves the row was not committed; when that is unknown, keep it (an orphan file is
            // recoverable by reconcile, a committed row pointing at a deleted file is not).
            if (movedTo is not null && !committed && await MergeCommittedAsync(sessionId) == false) TryDeleteFile(movedTo);
            TryDeleteFile(mergeTemp);
            await ResetMergeAsync(sessionId);
            if (error is UnauthorizedAccessException or FileNotFoundException)
            {
                logger.LogWarning("OEM merge found a removed or blocked chunk ({ErrorType}).", error.GetType().Name);
                throw ApiException.BadRequest("上传分片缺失或不可读取，请重新上传");
            }
            throw;
        }
    }

    /// <summary>
    /// Maintenance: expire stale sessions, release their reservations and remove chunk directories.
    /// Each session is expired under its merge lock, so a merge (or abort) that is still running —
    /// a large merge may outlive the session TTL — is skipped and never loses its chunks mid-merge.
    /// </summary>
    public async Task<int> ExpireStaleSessionsAsync(CancellationToken ct)
    {
        if (!storage.IsConfigured) return 0;
        string[] candidates;
        var suppressed = expiryBackoff.Suppressed();
        await using (var read = await OemUnitOfWork.ReadAsync(dbFactory, ct))
            candidates = await read.Db.OemUploadSessions.AsNoTracking()
                .Where(session => (session.Status == UploadStatuses.Uploading || session.Status == UploadStatuses.Merging) && session.ExpiresAt <= read.Now)
                .Where(session => !suppressed.Contains(session.Id))
                .OrderBy(session => session.ExpiresAt).Select(session => session.Id).Take(200).ToArrayAsync(ct);
        var expired = 0;
        foreach (var id in candidates)
        {
            try
            {
                if (await ExpireSessionAsync(id, ct)) expired++;
                expiryBackoff.Succeeded(id);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                // A session that keeps throwing must not keep the reservations of the sessions after it.
                expiryBackoff.Failed(id);
                logger.LogError(error, "OEM upload session {SessionId} could not be expired; it is retried later.", id);
            }
        }
        return expired;
    }

    private async Task<bool> ExpireSessionAsync(string id, CancellationToken ct)
    {
        await using var mergeLock = await TryAcquireMergeLockAsync(id, ct);
        if (mergeLock is null) return false;
        await using (var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct))
        {
            var session = await OemLocks.ForUpdate<OemUploadSession>(uow.Db, id).SingleOrDefaultAsync(ct);
            if (session is null || session.Status is not (UploadStatuses.Uploading or UploadStatuses.Merging) || session.ExpiresAt > uow.Now) return false;
            session.Status = UploadStatuses.Expired;
            session.ReservedBytes = 0;
            session.UpdatedAt = uow.Now;
            await uow.Db.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
        await TryDeleteDirectoryAsync(storage.SessionDirectory(id, create: false, ct));
        return true;
    }

    private async Task<OemUploadedFileResponse> FileJsonAsync(ulong fileId, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var file = await uow.Db.OemTransferFiles.AsNoTracking().SingleAsync(item => item.Id == fileId, ct);
        return new OemUploadedFileResponse(
            file.Id, file.TransferId, file.OriginalName, file.Ext, file.SizeBytes, file.Sha256,
            file.ScanStatus, file.PayloadStatus, file.CreatedAt);
    }

    private async Task ResetMergeAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, timeout.Token);
            await uow.Db.OemUploadSessions.Where(session => session.Id == sessionId && session.Status == UploadStatuses.Merging)
                .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.Status, UploadStatuses.Uploading)
                    .SetProperty(session => session.UpdatedAt, uow.Now), timeout.Token);
            await uow.CommitAsync(timeout.Token);
        }
        catch (Exception error)
        {
            logger.LogWarning("OEM merge reset for session failed ({ErrorType}); it expires with the session.", error.GetType().Name);
        }
    }

    /// <summary>Whether a fresh read shows the merge committed; null when the database cannot answer.</summary>
    private async Task<bool?> MergeCommittedAsync(string sessionId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var uow = await OemUnitOfWork.ReadAsync(dbFactory, timeout.Token);
            return await uow.Db.OemUploadSessions.AsNoTracking().AnyAsync(session => session.Id == sessionId
                && session.Status == UploadStatuses.Completed && session.ResultFileId != null, timeout.Token);
        }
        catch (Exception error)
        {
            logger.LogWarning("OEM merge commit check failed ({ErrorType}); the merged file is kept for reconcile.", error.GetType().Name);
            return null;
        }
    }

    private async Task<MySqlNamedLockLease> AcquireMergeLockAsync(string sessionId, CancellationToken ct)
    {
        if (!Guid.TryParseExact(sessionId, "D", out _)) throw ApiException.NotFound();
        return await TryAcquireMergeLockAsync(sessionId, ct) ?? throw ApiException.Conflict("该文件正在合并，请稍候");
    }

    private async Task<MySqlNamedLockLease?> TryAcquireMergeLockAsync(string sessionId, CancellationToken ct)
    {
        var connection = await appDb.OpenAsync(ct);
        try
        {
            var name = MySqlNamedLock.Name("oem-merge", connection.Database, sessionId);
            var lease = await MySqlNamedLock.TryAcquireAsync(connection, name, 0, ct);
            if (lease is null)
            {
                await connection.DisposeAsync();
                return null;
            }
            return new MySqlNamedLockLease(connection, lease);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Writing to a draft needs creation or update rights: the creator always writes its own draft, and a holder of
    /// the separate update grant may edit it too. Keeping both here matches what the detail view offers.
    /// </summary>
    private static async Task EnsureDraftWriteAsync(OemUnitOfWork uow, OemActor actor, CancellationToken ct)
    {
        if (actor is not InternalOemActor) return;
        if (await OemAuthorizer.HasAsync(uow, actor, OemPermissions.TransferCreate, ct)) return;
        await OemAuthorizer.RequireAsync(uow, actor, OemPermissions.TransferUpdate, ct);
    }

    private static async Task<OemUploadSession> LoadOwnSessionAsync(OemUnitOfWork uow, OemActor actor, string sessionId, bool forUpdate, CancellationToken ct)
    {
        if (!Guid.TryParseExact(sessionId, "D", out _)) throw ApiException.NotFound();
        var session = forUpdate
            ? await OemLocks.ForUpdate<OemUploadSession>(uow.Db, sessionId).SingleOrDefaultAsync(ct)
            : await uow.Db.OemUploadSessions.AsNoTracking().SingleOrDefaultAsync(item => item.Id == sessionId, ct);
        if (session is null || session.UploaderRealm != actor.Realm || session.UploaderId != actor.Id) throw ApiException.NotFound();
        return session;
    }

    private List<uint> UploadedChunks(OemUploadSession session)
    {
        var result = new List<uint>();
        for (uint index = 0; index < session.TotalChunks; index++)
        {
            var path = storage.ChunkPath(session.Id, index);
            if (File.Exists(path) && (ulong)new FileInfo(path).Length == ExpectedChunkLength(session, index)) result.Add(index);
        }
        return result;
    }

    private static ulong ExpectedChunkLength(OemUploadSession session, uint index) =>
        index == session.TotalChunks - 1 ? session.FileSize - (ulong)session.ChunkSize * (session.TotalChunks - 1) : session.ChunkSize;

    /// <summary>
    /// Optional <c>X-Chunk-SHA256</c> header, as in the collaboration upload: when present it must be
    /// 64 hex characters (case-insensitive) and the chunk body must hash to it; absent means no check.
    /// </summary>
    private static string? DeclaredChunkDigest(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(ChunkDigestHeader, out var values)) return null;
        var declared = values.ToString().Trim().ToLowerInvariant();
        if (!Sha256Pattern().IsMatch(declared)) throw ApiException.BadRequest("分片 SHA-256 摘要格式无效");
        return declared;
    }

    internal const string ChunkDigestHeader = "X-Chunk-SHA256";

    /// <summary>Writes exactly <paramref name="expected"/> bytes and returns their lowercase hex SHA-256.</summary>
    private static async Task<string> WriteExactAsync(Stream body, string path, ulong expected, CancellationToken ct)
    {
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        ulong total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            total += (ulong)read;
            if (total > expected) throw ApiException.BadRequest("分片大小超出预期");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            hash.AppendData(buffer, 0, read);
        }
        if (total != expected) throw ApiException.BadRequest($"分片大小不符：期望 {expected}，实际 {total}");
        await output.FlushAsync(ct);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    internal static string ValidateFileName(string? value)
    {
        var name = value?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.EnumerateRunes().Count() > 255 || name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))
            throw ApiException.BadRequest("文件名需为 1~255 个字符且不能包含路径或特殊字符");
        // Unicode "format" characters (bidirectional overrides such as U+202E, zero-width and joiner marks, the BOM)
        // are invisible and let a name display as another extension; they are refused like control characters.
        if (name.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format))
            throw ApiException.BadRequest("文件名不能包含不可见的格式控制字符（如方向控制符）");
        if (!name.Contains('.') || name.EndsWith('.')) throw ApiException.BadRequest("文件必须带有扩展名");
        return name;
    }

    internal static string ExtensionOf(string name) => name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant();

    private async Task TryDeleteDirectoryAsync(string directory)
    {
        try { await storage.DeleteDirectoryAsync(directory, CancellationToken.None); }
        catch (Exception error) { logger.LogWarning("OEM upload directory cleanup failed ({ErrorType}).", error.GetType().Name); }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* Best-effort temp file cleanup. */ }
    }

    [GeneratedRegex("^[0-9a-fA-F]{32}$")]
    private static partial Regex Md5Pattern();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}

/// <summary>Named MySQL lock plus the connection that owns it (the lock dies with the connection).</summary>
internal sealed class MySqlNamedLockLease(MySqlConnector.MySqlConnection connection, IAsyncDisposable namedLock) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        await namedLock.DisposeAsync();
        await connection.DisposeAsync();
    }
}
