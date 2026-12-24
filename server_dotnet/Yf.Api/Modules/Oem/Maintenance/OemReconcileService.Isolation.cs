using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Storage;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Modules.Oem.Maintenance;

/// <summary>
/// 恢复隔离. A restore onto a reused OEM root leaves files the restored database does not know: they were stored
/// after the backup. They are moved, never deleted, to <c>restore-orphans/&lt;UTC time&gt;/&lt;same relative path&gt;</c>,
/// which no cleanup looks into, and move back once the database names them again (the original database after
/// switching back, or a newer backup). <c>deploy/maintenance-common.ps1</c> applies the same rules before it starts a
/// restored application, which may be older than this and would delete those files.
/// </summary>
public sealed partial class OemReconcileService : IOemStartupStep
{
    private static readonly string[] ContentAreas = [OemStorage.QuarantineArea, OemStorage.AvailableArea];

    // Before any job runs: a promotion or validation must not judge content lost while it is still set aside.
    Task IOemStartupStep.RunAsync(CancellationToken ct) => RecoverIsolatedAsync(specifications: true, ct);

    /// <summary>
    /// Every row whose content is or may be on disk protects its stored name; only PURGED rows are left out (their
    /// content was deleted before the row reached that state). Active uploads protect their session folder.
    /// </summary>
    private async Task<(HashSet<string> Names, HashSet<string> Sessions)> ReferencedContentAsync(CancellationToken ct)
    {
        await using var read = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        var names = (await read.Db.OemTransferFiles.AsNoTracking()
            .Where(file => file.PayloadStatus != PayloadStatuses.Purged)
            .Select(file => file.StoredName).ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sessions = (await read.Db.OemUploadSessions.AsNoTracking()
            .Where(session => session.Status == UploadStatuses.Uploading || session.Status == UploadStatuses.Merging)
            .Select(session => session.Id).ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (names, sessions);
    }

    /// <summary>
    /// Sets aside everything under the root that the restored database does not know, whatever its age. Any failure
    /// fails the reconcile, which keeps the restore marker: an item left behind would meet the routine cleanup.
    /// </summary>
    private async Task<(int Count, string? Directory)> IsolateOrphansAsync(DateTime startedAt, CancellationToken ct)
    {
        var root = storage.Root();
        ValidateStorageRoot(root, ct);
        var (names, sessions) = await ReferencedContentAsync(ct);
        var orphans = new List<FileSystemInfo>();
        foreach (var area in ContentAreas)
        {
            var directory = Path.Combine(root, area);
            if (Directory.Exists(directory))
                orphans.AddRange(EnumerateFilesWithoutReparsePoints(root, directory, ct).Where(file => !names.Contains(file.Name)));
        }
        var uploads = Path.Combine(root, OemStorage.UploadsArea);
        if (Directory.Exists(uploads))
        {
            var (directories, strays) = EnumerateDirectChildrenWithoutReparsePoints(root, uploads, ct);
            orphans.AddRange(strays);
            orphans.AddRange(directories.Where(directory => !sessions.Contains(directory.Name)));
        }
        orphans.AddRange(await UnreferencedSpecFilesAsync(root, startedAt, ct));
        if (orphans.Count == 0) return (0, null);

        var run = NewRunDirectory(root);
        var moved = 0;
        var failed = 0;
        foreach (var orphan in orphans)
        {
            var relative = Path.GetRelativePath(root, orphan.FullName);
            try
            {
                MoveContent(root, orphan.FullName, Path.Combine(root, run, relative), ct);
                moved++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failed++;
                logger.LogError(error, "OEM restore reconcile could not set aside {Path}.", relative);
            }
        }
        if (moved > 0)
        {
            logger.LogWarning("OEM restore reconcile moved {Count} item(s) unknown to the restored database to {Directory}.", moved, run);
            await AuditIsolationAsync("OEM_RECONCILE_ORPHAN_ISOLATED", new { items = moved, directory = run }, ct);
        }
        if (failed > 0) throw new InvalidOperationException($"OEM reconcile could not set aside {failed} item(s); it will be retried.");
        return (moved, run);
    }

    /// <summary>
    /// 功能规范书 cache files the restored database does not name; the daily sweep would delete them. Like the sweep,
    /// an unreadable cache or archive is left untouched. Partial and just-written files belong to current downloads.
    /// </summary>
    private async Task<FileInfo[]> UnreferencedSpecFilesAsync(string root, DateTime startedAt, CancellationToken ct)
    {
        var directory = Path.Combine(root, OutsourceFunctionSpecService.CacheArea);
        if (!Directory.Exists(directory)) return [];
        IReadOnlyList<FileInfo> files;
        try { files = EnumerateFilesWithoutReparsePoints(root, directory, ct); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning("Specification cache validation failed ({ErrorType}); it was left untouched.", error.GetType().Name);
            return [];
        }
        var cached = files.Where(file => file.LastWriteTimeUtc <= startedAt && Stem(file.Name) is not null
            && !file.Name.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (cached.Length == 0 || await TryReferencedSpecStemsAsync(ct) is not { } known) return [];
        return cached.Where(file => !known.Contains(Stem(file.Name)!)).ToArray();
    }

    /// <summary>
    /// Moves set-aside content back to where it was once the database names it again. An item that cannot be moved
    /// fails the whole step, so the checks that follow it never declare that content lost. Specification files need
    /// every archived snapshot read, so the hourly check includes them only when the daily cache sweep is due.
    /// </summary>
    internal async Task<int> RecoverIsolatedAsync(bool specifications, CancellationToken ct)
    {
        if (!storage.IsConfigured || storage.Migrating) return 0;
        string root;
        // An unreadable root is left to the checks that follow, which report it.
        try { root = storage.Root(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return 0; }
        var area = Path.Combine(root, OemStorage.RestoreOrphansArea);
        if (!Directory.Exists(area)) return 0;
        var (names, sessions) = await ReferencedContentAsync(ct);
        var specs = specifications ? await TryReferencedSpecStemsAsync(ct) : null;
        // Newest first: when two restores set the same path aside, the later copy is the current one.
        var runs = EnumerateDirectChildrenWithoutReparsePoints(root, area, ct).Directories
            .OrderByDescending(run => run.Name, StringComparer.Ordinal).ToArray();
        var returned = 0;
        var failed = 0;
        foreach (var run in runs)
            foreach (var (item, relative) in NamedContent(root, run.FullName, names, sessions, specs, ct))
            {
                try
                {
                    var target = Path.Combine(root, relative);
                    if (Path.Exists(target) || ContentAreas.Contains(relative.Split(Path.DirectorySeparatorChar)[0])
                        && (storage.Exists(OemStorage.QuarantineRelative(item.Name)) || storage.Exists(OemStorage.AvailableRelative(item.Name))))
                        continue;
                    MoveContent(root, item.FullName, target, ct);
                    returned++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    failed++;
                    logger.LogError(error, "OEM reconcile could not move {Path} back from restore-orphans.", relative);
                }
            }
        if (returned > 0)
        {
            logger.LogWarning("OEM reconcile moved {Count} item(s) back from restore-orphans; the database names them again.", returned);
            await AuditIsolationAsync("OEM_RECONCILE_ORPHAN_RETURNED", new { items = returned, directory = OemStorage.RestoreOrphansArea }, ct);
        }
        if (failed > 0) throw new InvalidOperationException($"OEM reconcile could not move {failed} item(s) back; it will be retried.");
        return returned;
    }

    /// <summary>What one run folder holds that the database names, with the path it had under the root.</summary>
    private static IEnumerable<(FileSystemInfo Item, string Relative)> NamedContent(string root, string run,
        HashSet<string> names, HashSet<string> sessions, HashSet<string>? specs, CancellationToken ct)
    {
        foreach (var area in ContentAreas.Append(OutsourceFunctionSpecService.CacheArea))
        {
            var directory = Path.Combine(run, area);
            if (!Directory.Exists(directory)) continue;
            foreach (var file in EnumerateFilesWithoutReparsePoints(root, directory, ct))
                if (area == OutsourceFunctionSpecService.CacheArea
                    ? specs is not null && Stem(file.Name) is { } stem && specs.Contains(stem)
                    : names.Contains(file.Name))
                    yield return (file, Path.GetRelativePath(run, file.FullName));
        }
        var uploads = Path.Combine(run, OemStorage.UploadsArea);
        if (!Directory.Exists(uploads)) yield break;
        foreach (var session in EnumerateDirectChildrenWithoutReparsePoints(root, uploads, ct).Directories)
            if (sessions.Contains(session.Name))
                yield return (session, Path.GetRelativePath(run, session.FullName));
    }

    /// <summary>A run folder that does not exist yet, relative to the root.</summary>
    private static string NewRunDirectory(string root)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var run = $"{OemStorage.RestoreOrphansArea}/{stamp}";
        for (var index = 2; Path.Exists(Path.Combine(root, run)); index++) run = $"{OemStorage.RestoreOrphansArea}/{stamp}-{index}";
        return run;
    }

    /// <summary>A rename inside the root (same volume) that never overwrites and never goes through a link.</summary>
    private static void MoveContent(string root, string source, string target, CancellationToken ct)
    {
        var resolved = FileStorage.ResolveExisting(root, source, requireFile: false, ct: ct);
        if (!string.Equals(Path.GetFullPath(source), resolved,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("OEM content path resolves through a reparse point");
        FileStorage.CreateDirectoryWithin(root, Path.GetDirectoryName(Path.GetFullPath(target))!, ct);
        if (Directory.Exists(source)) Directory.Move(source, target);
        else File.Move(source, target, overwrite: false);
    }

    private async Task AuditIsolationAsync(string action, object detail, CancellationToken ct)
    {
        await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
        await audit.WriteAsync(uow, null, action, "oem_storage", null, detail, ct);
        await uow.CommitAsync(ct);
    }
}
