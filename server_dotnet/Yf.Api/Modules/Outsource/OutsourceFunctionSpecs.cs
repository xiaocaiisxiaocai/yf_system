using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Outsource.Ipms;
using Yf.Api.Modules.Outsource.Ipms.Mes;

namespace Yf.Api.Modules.Outsource;

/// <summary>The 功能规范书 of a work order: its name and its files (the export first, then the 附件 in IPMS order).</summary>
public sealed record OutsourceFunctionSpecResponse(string? Name, OutsourceFunctionSpecFileResponse[] Files, bool CanDownload = false, bool CanPreview = false);

/// <summary><paramref name="Kind"/> is EXPORT (the specification itself) or ATTACHMENT; <paramref name="SizeBytes"/> is known once cached.</summary>
public sealed record OutsourceFunctionSpecFileResponse(ulong Id, string Name, string Kind, long? SizeBytes);

/// <summary>A file ready to stream: where it is cached, the name to give it and its media type.</summary>
public sealed record OutsourceFunctionSpecContent(string Path, string FileName, string ContentType,
    string? Version = null, string? SpecificationName = null, string? WorkOrderNo = null, string? OriginalFileName = null,
    int? EntryId = null, string? ArchiveVersion = null, string? TemporaryDirectory = null, ModelMesh? Mesh = null);

/// <summary>
/// 生产任务单-研发 and 功能规范书 for outsourcing work orders (2026-12-15). The outsourcing IPMS sync first refreshes the
/// tasks of the open work orders here (one IPMS request per 200 work orders), then maps them like the MES data. The
/// specification's export and attachments are only listed at sync time; their bytes are fetched from IPMS the first time
/// someone opens them and cached under the ODM/OEMA storage root (<c>ipms-specs/</c>), so a storage migration carries them.
/// </summary>
public sealed partial class OutsourceFunctionSpecService(
    IDbContextFactory<YfDbContext> dbFactory,
    OemStorage storage,
    IIpmsTaskSource ipms,
    ILogger<OutsourceFunctionSpecService> logger,
    IHostApplicationLifetime? lifetime = null)
{
    internal const string ExportKind = "EXPORT";
    internal const string AttachmentKind = "ATTACHMENT";
    /// <summary>The export's file id in the API; attachments use their row id (never 0).</summary>
    internal const ulong ExportFileId = 0;
    internal const string CacheArea = "ipms-specs";
    private const int BatchSize = 200;
    private const long MaximumExportBytes = 50L * 1024 * 1024;
    private const long MaximumAttachmentBytes = 500L * 1024 * 1024;
    /// <summary>A specification read less than this long ago is not read again by the next sync (the daily run always refreshes it).</summary>
    private const int SpecParallelism = 4;
    private static readonly TimeSpan SpecFreshFor = TimeSpan.FromHours(20);
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> downloads = new(StringComparer.Ordinal);

    // ---- sync ----

    /// <summary>
    /// Refreshes the tasks and specification listings of <paramref name="workOrderNos"/>. Returns null on success or when
    /// IPMS is not set up (development data); otherwise a message for the sync status. Data already fetched stays in use.
    /// </summary>
    internal async Task<string?> SyncAsync(IReadOnlyCollection<string> workOrderNos, Func<Task> heartbeat, CancellationToken ct, bool force = false, OutsourceSyncProgress? progress = null)
    {
        if (workOrderNos.Count == 0 || !await ipms.IsConfiguredAsync(ct)) return null;
        var failedSpecs = 0;
        string? taskFailure = null;
        foreach (var chunk in workOrderNos.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(BatchSize))
        {
            IReadOnlyList<IpmsProductionTask> tasks;
            try { tasks = await ipms.FetchProductionTasksAsync(chunk, ct); }
            catch (IpmsUnavailableException unavailable)
            {
                // The contract: the work orders are still updated from what IPMS MES gave; the tasks and specifications of this
                // batch keep what they had and are read again by the next sync.
                taskFailure ??= $"生产任务单抓取失败：{unavailable.Message}";
                foreach (var no in chunk) progress?.Fail(no, "生产任务单", $"生产任务单抓取失败：{unavailable.Message}");
                logger.LogWarning("Reading the production tasks of {Count} work orders failed: {Reason} {Diagnostic}", chunk.Length, unavailable.Message, unavailable.Diagnostic);
                continue;
            }
            await ReplaceTasksAsync(chunk, tasks, ct);
            if (progress is not null)
            {
                progress.TaskCount += tasks.DistinctBy(x => x.TaskId).Count();
                progress.Stage = "功能规范书";
            }
            await heartbeat();
            // IPMS answers a specification in a few seconds; reading several at once makes a thousand work orders a matter of
            // minutes. The heartbeat and the sync progress share one connection, so only one order reports at a time.
            var beat = new SemaphoreSlim(1, 1);
            await Parallel.ForEachAsync(chunk, new ParallelOptions { MaxDegreeOfParallelism = SpecParallelism, CancellationToken = ct }, async (no, token) =>
            {
                if (progress != null) progress.CurrentOrder = no;
                await beat.WaitAsync(token);
                try { await heartbeat(); } finally { beat.Release(); }
                try
                {
                    var result = await SyncSpecAsync(no, tasks.Where(x => string.Equals(x.WorkOrderNo, no, StringComparison.OrdinalIgnoreCase)), force, token);
                    progress?.RecordSpec(result);
                }
                catch (IpmsUnavailableException unavailable)
                {
                    Interlocked.Increment(ref failedSpecs);
                    progress?.Fail(no, "功能规范书", unavailable.Message);
                    logger.LogWarning("Reading the function specification of work order {WorkOrderNo} failed: {Reason} {Diagnostic}", no, unavailable.Message, unavailable.Diagnostic);
                }
            });
        }
        await PrepareExportsAsync(workOrderNos, ct);
        if (failedSpecs == 0) return taskFailure;
        var specs = $"有 {failedSpecs} 笔工令的功能规范书抓取失败，下次同步再试";
        return taskFailure is null ? specs : taskFailure + "；" + specs;
    }

    private async Task ReplaceTasksAsync(string[] chunk, IReadOnlyList<IpmsProductionTask> tasks, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        await using var transaction = await context.Database.BeginTransactionAsync(ct);
        await context.MesProductionTasks.Where(x => chunk.Contains(x.WorkOrderNo)).ExecuteDeleteAsync(ct);
        // One task id can only appear once; IPMS never repeats one, but a malformed answer must not fail the insert.
        foreach (var task in tasks.DistinctBy(x => x.TaskId))
            context.MesProductionTasks.Add(new MesProductionTask
            {
                TaskId = Cut(task.TaskId, 32)!, WorkOrderNo = Cut(task.WorkOrderNo, 64)!, ProcessNode = Cut(task.ProcessNode, 64)!,
                ChargeUser = Cut(task.ChargeUser, 64), DetailPerson = Cut(task.DetailPerson, 64),
                SpecificationId = Cut(task.SpecificationId, 32), SpecificationName = Cut(task.SpecificationName, 256),
                WorkId = Cut(task.WorkId, 32), FetchedAt = now,
            });
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task<SpecRefresh> SyncSpecAsync(string workOrderNo, IEnumerable<IpmsProductionTask> tasks, bool force, CancellationToken ct)
    {
        // Every task of a work order carries the same specification; prefer the 研发-机构 one.
        var source = tasks.Where(x => x.SpecificationId is not null && x.WorkId is not null)
            .OrderBy(x => x.ProcessNode == MesHttpSource.MechanicalProcess ? 0 : 1).FirstOrDefault();
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        var existing = await context.MesFunctionSpecs.AsNoTracking().SingleOrDefaultAsync(x => x.WorkOrderNo == workOrderNo, ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        if (source is null)
        {
            if (existing is not null) await RemoveSpecAsync(context, existing, ct);
            return existing is null ? SpecRefresh.Absent : SpecRefresh.Removed;
        }
        var specId = source.SpecificationId!;
        var workId = source.WorkId!;
        if (!force && existing is not null && existing.SpecificationId == specId && existing.WorkId == workId
            && existing.FetchedAt > now - SpecFreshFor) return SpecRefresh.Cached;

        var detail = await ipms.FetchSpecAsync(specId, workId, ct);
        var sameExport = existing is not null && existing.SpecificationId == specId && existing.WorkId == workId
            && existing.Fingerprint == detail.Fingerprint;
        var oldFiles = await context.MesFunctionSpecFiles.AsNoTracking().Where(x => x.WorkOrderNo == workOrderNo).ToArrayAsync(ct);
        var wanted = detail.Attachments.Where(x => x.Url.Length <= 1024)
            .Select((x, index) => (Sort: index, Name: Cut(x.FileName, 256)!, x.Url)).ToArray();
        var stale = oldFiles.Where(old => wanted.All(x => x.Url != old.Url)).ToArray();

        await using (var transaction = await context.Database.BeginTransactionAsync(ct))
        {
            if (existing is not null && (!sameExport || stale.Length > 0))
                Archive(context, existing, oldFiles, now);
            if (existing is null)
                context.MesFunctionSpecs.Add(new MesFunctionSpec
                {
                    WorkOrderNo = workOrderNo, SpecificationId = specId, SpecificationName = Cut(source.SpecificationName, 256), WorkId = workId,
                    LabelJson = detail.LabelJson, Approved = detail.Approved, Fingerprint = detail.Fingerprint, FetchedAt = now,
                });
            else
                await context.MesFunctionSpecs.Where(x => x.WorkOrderNo == workOrderNo).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.SpecificationId, specId).SetProperty(x => x.SpecificationName, Cut(source.SpecificationName, 256))
                    .SetProperty(x => x.WorkId, workId).SetProperty(x => x.LabelJson, detail.LabelJson)
                    .SetProperty(x => x.Approved, detail.Approved).SetProperty(x => x.Fingerprint, detail.Fingerprint)
                    .SetProperty(x => x.FetchedAt, now)
                    // A changed specification exports differently: forget the cached export.
                    .SetProperty(x => x.ExportPath, x => sameExport ? x.ExportPath : null)
                    .SetProperty(x => x.ExportFileName, x => sameExport ? x.ExportFileName : null)
                    .SetProperty(x => x.ExportSize, x => sameExport ? x.ExportSize : null)
                    .SetProperty(x => x.ExportCachedAt, x => sameExport ? x.ExportCachedAt : null), ct);
            var staleIds = stale.Select(x => x.Id).ToArray();
            if (staleIds.Length > 0) await context.MesFunctionSpecFiles.Where(x => staleIds.Contains(x.Id)).ExecuteDeleteAsync(ct);
            foreach (var file in wanted)
            {
                if (oldFiles.FirstOrDefault(x => x.Url == file.Url) is { } kept)
                    await context.MesFunctionSpecFiles.Where(x => x.Id == kept.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Sort, file.Sort).SetProperty(x => x.FileName, file.Name), ct);
                else
                    context.MesFunctionSpecFiles.Add(new MesFunctionSpecFile { WorkOrderNo = workOrderNo, Sort = file.Sort, FileName = file.Name, Url = file.Url });
            }
            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return existing is null ? SpecRefresh.Added : sameExport ? SpecRefresh.Unchanged : SpecRefresh.Updated;
    }

    // Cache files have immutable random names. Retain the old references and bytes in the same
    // transaction as the current listing change, never exposing historical URLs in the vendor API.
    internal static void Archive(YfDbContext db, MesFunctionSpec spec, MesFunctionSpecFile[] files, DateTime now)
    {
        db.MesFunctionSpecRevisions.Add(new MesFunctionSpecRevision
        {
            WorkOrderNo = spec.WorkOrderNo, Fingerprint = spec.Fingerprint, ArchivedAt = now,
            Snapshot = System.Text.Json.JsonSerializer.Serialize(new { Spec = spec, Files = files }),
        });
    }

    private async Task RemoveSpecAsync(YfDbContext context, MesFunctionSpec spec, CancellationToken ct)
    {
        var files = await context.MesFunctionSpecFiles.AsNoTracking().Where(x => x.WorkOrderNo == spec.WorkOrderNo).ToArrayAsync(ct);
        await using (var transaction = await context.Database.BeginTransactionAsync(ct))
        {
            Archive(context, spec, files, await DbClock.UtcNowAsync(context, ct, 3));
            await context.SaveChangesAsync(ct);
            await context.MesFunctionSpecFiles.Where(x => x.WorkOrderNo == spec.WorkOrderNo).ExecuteDeleteAsync(ct);
            await context.MesFunctionSpecs.Where(x => x.WorkOrderNo == spec.WorkOrderNo).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
        }
    }

    // ---- API ----

    /// <summary>Return download availability from the same authorization check used to read the specification.</summary>
    public async Task<OutsourceFunctionSpecResponse> ForItemAsync(CurrentUser actor, ulong itemId, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        var (workOrderNo, canDownload, canPreview) = await InternalWorkOrderAsync(context, actor, itemId, ct);
        var response = (await ListAsync(context, workOrderNo, ct)) with { CanDownload = canDownload, CanPreview = canPreview };
        return canPreview ? WarmUp(workOrderNo, response) : response;
    }

    /// <summary>
    /// IPMS's preview service needs a while to turn a large legacy .doc into a PDF and the PDF has to come across the
    /// network, so opening the list starts that work in the background (one at a time); a preview opened meanwhile waits
    /// for the same job instead of starting another. Already cached files cost nothing.
    /// </summary>
    internal OutsourceFunctionSpecResponse WarmUp(string workOrderNo, OutsourceFunctionSpecResponse response)
    {
        // The specification itself is generated by IPMS on request (15–20 s), a legacy .doc is converted by its preview service.
        // A 3D model (STEP, STL, OBJ) is also converted to its display mesh now, which can take seconds for a large assembly.
        var files = response.Files.Where(x => x.Id == ExportFileId
            || (x.Kind == AttachmentKind && (x.Name.EndsWith(".doc", StringComparison.OrdinalIgnoreCase) || ModelMeshService.Supports(x.Name))))
            .Select(x => (workOrderNo, x.Id, Render: x.Id != ExportFileId && ModelMeshService.Supports(x.Name))).ToArray();
        Prepare(files);
        return response;
    }

    /// <summary>Opens (and so caches) the given files one after another in the background; failures only reach the log.</summary>
    private void Prepare(IReadOnlyList<(string WorkOrderNo, ulong FileId, bool Render)> files)
    {
        if (files.Count == 0) return;
        // Shutting down stops the preparation; whatever is missing is made on the next open.
        var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        var job = Task.Run(async () =>
        {
            foreach (var (workOrderNo, id, render) in files)
            {
                try
                {
                    await WarmGate.WaitAsync(stopping);
                    try { await OpenAsync(workOrderNo, id, stopping, preparing: !render); }
                    finally { WarmGate.Release(); }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception error) when (error is IpmsUnavailableException or IOException or ApiException { InnerException: null })
                {
                    logger.LogInformation("Preparing a function specification preview in the background failed: {Reason}", error.Message);
                }
                catch (Exception error)
                {
                    // One file must never stop the rest of the batch, whatever went wrong with it.
                    logger.LogWarning(error, "Preparing file {FileId} of work order {WorkOrderNo} in the background failed.", id, workOrderNo);
                }
            }
        }, CancellationToken.None);
        lock (WarmGate) background = Task.WhenAll(background, job);
    }

    private Task background = Task.CompletedTask;

    /// <summary>Completes when the background preparation started so far has finished (tests await it before asserting).</summary>
    internal Task BackgroundIdle { get { lock (WarmGate) return background; } }

    /// <summary>
    /// After a sync, generates the specification export of every work order that has none cached yet (a new or changed
    /// specification), one at a time in the background, so the first person to open it does not wait for IPMS.
    /// </summary>
    private async Task PrepareExportsAsync(IEnumerable<string> workOrderNos, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        var wanted = workOrderNos.ToArray();
        var pending = await context.MesFunctionSpecs.AsNoTracking().Where(x => wanted.Contains(x.WorkOrderNo) && x.ExportPath == null)
            .Select(x => x.WorkOrderNo).ToArrayAsync(ct);
        Prepare([.. pending.Select(no => (no, ExportFileId, false))]);
    }

    private static readonly SemaphoreSlim WarmGate = new(1, 1);

    public async Task<OutsourceFunctionSpecContent> OpenForItemAsync(CurrentUser actor, ulong itemId, ulong fileId, CancellationToken ct)
    {
        string workOrderNo;
        bool canPreview;
        await using (var context = await dbFactory.CreateDbContextAsync(ct))
            (workOrderNo, _, canPreview) = await InternalWorkOrderAsync(context, actor, itemId, ct);
        if (!canPreview) throw ApiException.Forbidden("没有预览功能规范书的权限");
        return await OpenAsync(workOrderNo, fileId, ct);
    }

    internal async Task<OutsourceFunctionSpecContent> DownloadForItemAsync(CurrentUser actor, ulong itemId, ulong fileId, CancellationToken ct)
    {
        string workOrderNo;
        bool canDownload;
        await using (var context = await dbFactory.CreateDbContextAsync(ct))
            (workOrderNo, canDownload, _) = await InternalWorkOrderAsync(context, actor, itemId, ct);
        if (!canDownload) throw ApiException.Forbidden("没有下载功能规范书的权限");
        return await DownloadAsync(workOrderNo, fileId, ct);
    }

    internal async Task<(OutsourceFunctionSpecContent Content, bool CanPreview)> ArchiveForItemAsync(
        CurrentUser actor, ulong itemId, ulong fileId, CancellationToken ct)
    {
        string workOrderNo;
        bool canPreview;
        await using (var context = await dbFactory.CreateDbContextAsync(ct))
            (workOrderNo, _, canPreview) = await InternalWorkOrderAsync(context, actor, itemId, ct);
        return (await ArchiveForOrderAsync(workOrderNo, fileId, ct), canPreview);
    }

    internal async Task<OutsourceFunctionSpecContent> ArchiveForOrderAsync(string workOrderNo, ulong fileId, CancellationToken ct)
    {
        // Validate the actual attachment before fetching or converting anything for a directory request.
        await using (var context = await dbFactory.CreateDbContextAsync(ct))
        {
            var name = await context.MesFunctionSpecFiles.AsNoTracking()
                .Where(x => x.Id == fileId && x.WorkOrderNo == workOrderNo)
                .Select(x => x.FileName).SingleOrDefaultAsync(ct);
            if (name == null || !SpecArchiveService.IsArchive(name))
                throw ApiException.BadRequest("请选择 ZIP、RAR 或 7Z 压缩包");
        }
        return await OpenAsync(workOrderNo, fileId, ct);
    }

    private static async Task<(string WorkOrderNo, bool CanDownload, bool CanPreview)> InternalWorkOrderAsync(YfDbContext context, CurrentUser actor, ulong itemId, CancellationToken ct)
    {
        var grants = await OutsourceItemService.AuthorizeReadAsync(context, actor, ct, OutsourcePermissions.View);
        var canDownload = grants.Contains(OutsourcePermissions.SpecDownload);
        var canPreview = grants.Contains(OutsourcePermissions.SpecView);
        if (!canDownload && !canPreview) throw ApiException.Forbidden();
        await (await OutsourceVendorScope.LoadAsync(context, actor.Id, ct)).RequireItemAsync(context, itemId, ct);
        var no = await context.OutsourceItems.AsNoTracking().Where(x => x.Id == itemId).Select(x => x.WorkOrderNo).SingleOrDefaultAsync(ct)
            ?? throw ApiException.NotFound("外协记录不存在或已被删除");
        return (no, canDownload, canPreview);
    }

    // ---- read ----

    /// <summary>功能规范书 names by work order (only those that have one).</summary>
    internal static async Task<Dictionary<string, string>> NamesAsync(YfDbContext db, IEnumerable<string> workOrderNos, CancellationToken ct)
    {
        var wanted = workOrderNos.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (wanted.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        var rows = await db.MesFunctionSpecs.AsNoTracking().Where(x => wanted.Contains(x.WorkOrderNo))
            .Select(x => new { x.WorkOrderNo, x.SpecificationName, x.SpecificationId }).ToArrayAsync(ct);
        return rows.ToDictionary(x => x.WorkOrderNo, x => x.SpecificationName ?? x.SpecificationId, StringComparer.OrdinalIgnoreCase);
    }

    internal static async Task<OutsourceFunctionSpecResponse> ListAsync(YfDbContext db, string workOrderNo, CancellationToken ct)
    {
        var spec = await db.MesFunctionSpecs.AsNoTracking().SingleOrDefaultAsync(x => x.WorkOrderNo == workOrderNo, ct);
        if (spec is null) return new(null, []);
        var attachments = await db.MesFunctionSpecFiles.AsNoTracking().Where(x => x.WorkOrderNo == workOrderNo)
            .OrderBy(x => x.Sort).ThenBy(x => x.Id).ToArrayAsync(ct);
        return new(spec.SpecificationName ?? spec.SpecificationId,
        [
            new(ExportFileId, spec.ExportFileName ?? ExportName(spec), ExportKind, spec.ExportSize),
            .. attachments.Select(x => new OutsourceFunctionSpecFileResponse(x.Id, x.FileName, AttachmentKind, x.CacheSize)),
        ]);
    }

    /// <summary>
    /// The cached file, fetching it from IPMS first when it is not cached yet. Only one request per file downloads it;
    /// others wait for that download.
    /// </summary>
    internal Task<OutsourceFunctionSpecContent> DownloadAsync(string workOrderNo, ulong fileId, CancellationToken ct) =>
        GetContentAsync(workOrderNo, fileId, ct, preparing: false, original: true);

    internal Task<OutsourceFunctionSpecContent> OpenAsync(string workOrderNo, ulong fileId, CancellationToken ct, bool preparing = false) =>
        GetContentAsync(workOrderNo, fileId, ct, preparing, original: false);

    private async Task<OutsourceFunctionSpecContent> GetContentAsync(string workOrderNo, ulong fileId, CancellationToken ct, bool preparing, bool original)
    {
        var key = fileId == ExportFileId ? $"export:{workOrderNo.ToUpperInvariant()}" : $"file:{fileId}";
        var gate = downloads.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var content = fileId == ExportFileId ? await OpenExportAsync(workOrderNo, ct) : await OpenAttachmentAsync(workOrderNo, fileId, original, ct);
            if (preparing) return content;
            try
            {
                await using var context = await dbFactory.CreateDbContextAsync(ct);
                var name = await context.MesFunctionSpecs.Where(x => x.WorkOrderNo == workOrderNo)
                    .Select(x => x.SpecificationName ?? x.SpecificationId).SingleOrDefaultAsync(ct);
                // Identify exactly the bytes delivered, including converted previews.
                var version = await ModelMeshService.VersionAsync(content.Path, ct);
                var result = content with { WorkOrderNo = workOrderNo, SpecificationName = name, Version = version };
                return !original && ModelMeshService.Supports(result.FileName)
                    ? await ModelMeshService.RenderAsync(result, version, ct) : result;
            }
            catch
            {
                if (content.TemporaryDirectory is { } directory) SpecArchiveService.DeleteTemporary(directory);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task<OutsourceFunctionSpecContent> OpenExportAsync(string workOrderNo, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        var spec = await context.MesFunctionSpecs.AsNoTracking().SingleOrDefaultAsync(x => x.WorkOrderNo == workOrderNo, ct)
            ?? throw ApiException.NotFound("该工令没有功能规范书");
        if (spec.ExportPath is { } cached && storage.Exists(cached))
            return Content(cached, spec.ExportFileName ?? ExportName(spec));
        var (relative, download) = await DownloadAsync(Extension(ExportName(spec)),
            (stream, token) => ipms.DownloadSpecExportAsync(spec.SpecificationId, spec.WorkId, spec.LabelJson, stream, MaximumExportBytes, token), ct);
        var name = ExportFileNameOf(spec, download);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        // The specification may have changed while downloading: keep the file only for the version it belongs to.
        var saved = await context.MesFunctionSpecs.Where(x => x.WorkOrderNo == workOrderNo && x.Fingerprint == spec.Fingerprint)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExportPath, relative).SetProperty(x => x.ExportFileName, name)
                .SetProperty(x => x.ExportSize, download.Length).SetProperty(x => x.ExportCachedAt, now), ct);
        if (saved == 0) { DeleteCached(relative); throw ApiException.Conflict("功能规范书刚刚更新，请重新打开"); }
        if (spec.ExportPath is { } replaced) DeleteCached(replaced);
        return Content(relative, name);
    }

    private async Task<OutsourceFunctionSpecContent> OpenAttachmentAsync(string workOrderNo, ulong fileId, bool original, CancellationToken ct)
    {
        await using var context = await dbFactory.CreateDbContextAsync(ct);
        var file = await context.MesFunctionSpecFiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == fileId && x.WorkOrderNo == workOrderNo, ct)
            ?? throw ApiException.NotFound("附件不存在或已更新，请重新打开功能规范书");
        // Legacy Word attachments cache a PDF, never hand those bytes out as an original .doc.
        if (original && IsWordDocument(file.FileName))
            return await WordOriginalAsync(file, ct);
        if (file.CachePath is { } cached && storage.Exists(cached))
            return original ? Content(cached, file.FileName) : (IsWordDocument(file.FileName) ? Content(cached, Path.GetFileNameWithoutExtension(file.FileName) + ".pdf", "application/pdf")
                : await PreviewAsync(cached, file.FileName, ct)) with { OriginalFileName = file.FileName };
        // A legacy .doc is cached as the PDF IPMS's preview service makes of it (with its logo and layout), not as the original.
        var asPdf = IsWordDocument(file.FileName);
        var (relative, download) = asPdf
            ? await DownloadAsync(".pdf", (stream, token) => ipms.DownloadAttachmentPdfAsync(file.Url, stream, MaximumAttachmentBytes, token), ct)
            : await DownloadAsync(Extension(file.FileName),
                (stream, token) => ipms.DownloadAttachmentAsync(file.Url, stream, MaximumAttachmentBytes, token), ct);
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var saved = await context.MesFunctionSpecFiles.Where(x => x.Id == fileId && x.Url == file.Url)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CachePath, relative).SetProperty(x => x.CacheSize, download.Length)
                .SetProperty(x => x.CachedAt, now), ct);
        if (saved == 0) { DeleteCached(relative); throw ApiException.NotFound("附件不存在或已更新，请重新打开功能规范书"); }
        if (file.CachePath is { } replaced) DeleteCached(replaced);
        return original ? Content(relative, file.FileName) : (asPdf ? Content(relative, Path.GetFileNameWithoutExtension(file.FileName) + ".pdf", "application/pdf")
            : await PreviewAsync(relative, file.FileName, ct)) with { OriginalFileName = file.FileName };
    }

    private async Task<OutsourceFunctionSpecContent> WordOriginalAsync(MesFunctionSpecFile file, CancellationToken ct)
    {
        var directory = SpecArchiveService.CreateTemporary();
        try
        {
            var path = Path.Combine(directory, "original.doc");
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await ipms.DownloadAttachmentAsync(file.Url, output, MaximumAttachmentBytes, ct);
            await using var context = await dbFactory.CreateDbContextAsync(ct);
            if (!await context.MesFunctionSpecFiles.AnyAsync(x => x.Id == file.Id && x.Url == file.Url && x.WorkOrderNo == file.WorkOrderNo, ct))
                throw ApiException.NotFound("附件不存在或已更新，请重新打开功能规范书");
            return new(path, file.FileName, "application/octet-stream", TemporaryDirectory: directory);
        }
        catch (Exception error)
        {
            SpecArchiveService.DeleteTemporary(directory);
            if (error is IpmsUnavailableException) throw ApiException.Unavailable(error.Message);
            throw;
        }
    }

    private static bool IsWordDocument(string fileName) => string.Equals(Path.GetExtension(fileName), ".doc", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The file as the page shows it: a .dwg drawing as .dxf, converted on the server the first time and kept next to the
    /// cached original (<see cref="SpecPreviewConverter"/>); other formats as they are.
    /// </summary>
    private async Task<OutsourceFunctionSpecContent> PreviewAsync(string relative, string fileName, CancellationToken ct)
    {
        if (SpecPreviewConverter.For(fileName) is not { } conversion) return Content(relative, fileName);
        var derived = relative + conversion.Suffix;
        var name = Path.GetFileNameWithoutExtension(fileName) + conversion.Extension;
        if (storage.Exists(derived)) return Content(derived, name, conversion.ContentType);
        var source = await storage.ResolveExistingFileAsync(relative, ct);
        var target = storage.AbsoluteBeside(derived, source);
        var partial = target + ".part";
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(() => conversion.Convert(source, partial), ct);
            File.Move(partial, target, overwrite: true);
            logger.LogInformation("Converted {Name} for preview in {Seconds:0.0} s ({Before} → {After} bytes).",
                fileName, watch.Elapsed.TotalSeconds, new FileInfo(source).Length, new FileInfo(target).Length);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            TryDelete(partial);
            logger.LogWarning(error, "Converting a function specification attachment for preview failed.");
            throw ApiException.BadRequest("该文件无法转换为在线预览格式");
        }
        return Content(derived, name, conversion.ContentType);
    }

    /// <summary>Downloads into a temporary file next to the cache and renames it into place once complete.</summary>
    private async Task<(string Relative, IpmsDownload Download)> DownloadAsync(string extension,
        Func<Stream, CancellationToken, Task<IpmsDownload>> fetch, CancellationToken ct)
    {
        var relative = $"{CacheArea}/{Guid.NewGuid():N}{extension}";
        var path = storage.Absolute(relative);
        storage.EnsureParent(path, ct);
        var partial = path + ".part";
        try
        {
            IpmsDownload download;
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                download = await fetch(stream, ct);
            File.Move(partial, path);
            return (relative, download);
        }
        catch (IpmsUnavailableException unavailable)
        {
            TryDelete(partial);
            throw ApiException.Unavailable(unavailable.Message);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    private OutsourceFunctionSpecContent Content(string relative, string fileName, string? contentType = null)
    {
        var path = storage.ResolveExistingFileAsync(relative, CancellationToken.None).GetAwaiter().GetResult();
        return new(path, fileName, contentType ?? (ContentTypes.TryGetContentType(fileName, out var type) ? type : "application/octet-stream"));
    }

    private void DeleteCached(string relative)
    {
        try
        {
            // The original and any preview converted from it.
            foreach (var name in SpecPreviewConverter.Suffixes.Select(suffix => relative + suffix).Prepend(relative))
                foreach (var path in storage.AbsoluteEverywhere(name)) TryDelete(path);
        }
        catch (Exception error) when (error is InvalidOperationException or ApiException)
        {
            logger.LogWarning(error, "Removing a cached function specification file failed.");
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* in use: an orphan is harmless and is never served again */ }
        catch (UnauthorizedAccessException) { /* same */ }
    }

    // ---- names ----

    private static string ExportName(MesFunctionSpec spec) =>
        $"{SafeName(spec.SpecificationName ?? spec.WorkOrderNo)}{(spec.Approved ? ".pdf" : ".xlsx")}";

    /// <summary>The specification name with the extension IPMS sent (or that of the media type).</summary>
    private static string ExportFileNameOf(MesFunctionSpec spec, IpmsDownload download)
    {
        // IPMS names every export 「迅得二期-功能规范书<time>」; the list keeps the specification's own name and only takes the real extension.
        var extension = download.FileName is { } sent && Extension(sent).Length > 0 ? Extension(sent) : download.ContentType switch
        {
            "application/pdf" => ".pdf",
            "application/vnd.ms-excel" => ".xls",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => ".xlsx",
            _ => Extension(ExportName(spec)),
        };
        return Cut($"{SafeName(spec.SpecificationName ?? spec.WorkOrderNo)}{extension}", 256)!;
    }

    [GeneratedRegex(@"^\.[A-Za-z0-9]{1,10}$")]
    private static partial Regex SafeExtension();

    /// <summary>The file's extension when it is a plain one (".pdf"), else empty: the cache file name never takes anything else from IPMS.</summary>
    private static string Extension(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        return SafeExtension().IsMatch(extension) ? extension.ToLowerInvariant() : "";
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "功能规范书" : cleaned;
    }

    private static string? Cut(string? value, int max)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
