using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Modules.Oem.Maintenance;

public sealed partial class OemReconcileService
{
    /// <summary>Every archived snapshot is read to find out what is still referenced, so this runs once a day, not hourly.</summary>
    internal static readonly TimeSpan SpecCacheInterval = TimeSpan.FromDays(1);
    /// <summary>Protects a download or conversion in progress, whose file exists before its row names it.</summary>
    private static readonly TimeSpan SpecCacheMinimumAge = TimeSpan.FromHours(48);
    private const string PartialSuffix = ".part";
    private const int StemLength = 32;

    private DateTime nextSpecCacheSweep = DateTime.MinValue;

    private async Task<int> SweepSpecCacheIfDueAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow < nextSpecCacheSweep) return 0;
        var removed = await SweepSpecCacheAsync(ct);
        nextSpecCacheSweep = DateTime.UtcNow + SpecCacheInterval;
        return removed;
    }

    /// <summary>
    /// Removes 功能规范书 cache files that neither a current listing nor an archived revision names, and partial files a
    /// crash left behind. Archived versions keep their bytes (外协清单契约). Files with other names are left alone, and an
    /// unreadable archive stops the sweep: what it references is unknown.
    /// </summary>
    internal async Task<int> SweepSpecCacheAsync(CancellationToken ct)
    {
        var root = storage.Root();
        ValidateStorageRoot(root, ct);
        var directory = Path.Combine(root, OutsourceFunctionSpecService.CacheArea);
        if (!Directory.Exists(directory)) return 0;
        IReadOnlyList<FileInfo> candidates;
        try { candidates = EnumerateFilesWithoutReparsePoints(root, directory, ct); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning("Specification cache validation failed ({ErrorType}); it was left untouched.", error.GetType().Name);
            return 0;
        }
        var cutoff = DateTime.UtcNow - SpecCacheMinimumAge;
        var stale = candidates.Where(info => info.LastWriteTimeUtc <= cutoff && Stem(info.Name) is not null).ToArray();
        if (stale.Length == 0) return 0;

        if (await TryReferencedSpecStemsAsync(ct) is not { } known) return 0;
        var deleted = new List<(string Name, long Size)>();
        foreach (var info in stale)
        {
            var partial = info.Name.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase);
            if (!partial && known.Contains(Stem(info.Name)!)) continue;
            try
            {
                var resolved = FileStorage.ResolveExistingFile(root, info.FullName, ct);
                if (!string.Equals(Path.GetFullPath(info.FullName), resolved,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("Specification cache path changed during cleanup");
                var size = new FileInfo(resolved).Length;
                File.Delete(resolved);
                deleted.Add((info.Name, size));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logger.LogWarning("Specification cache cleanup failed ({ErrorType}).", error.GetType().Name);
            }
        }
        if (deleted.Count > 0)
        {
            await using var uow = await OemUnitOfWork.BeginAsync(dbFactory, ct);
            foreach (var (name, size) in deleted)
                await audit.WriteAsync(uow, null, "OEM_RECONCILE_ORPHAN_PURGED", "oem_storage", null,
                    new { storedName = name, size, area = OutsourceFunctionSpecService.CacheArea }, ct);
            await uow.CommitAsync(ct);
        }
        return deleted.Count;
    }

    /// <summary>Null when an archived snapshot cannot be read: what it references is unknown.</summary>
    private async Task<HashSet<string>?> TryReferencedSpecStemsAsync(CancellationToken ct)
    {
        try { return await ReferencedSpecStemsAsync(ct); }
        catch (JsonException)
        {
            logger.LogWarning("An archived specification snapshot is unreadable; the specification cache was left untouched.");
            return null;
        }
    }

    private async Task<HashSet<string>> ReferencedSpecStemsAsync(CancellationToken ct)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (path is not null && Stem(path[(path.LastIndexOf('/') + 1)..]) is { } stem) known.Add(stem);
        }
        // One consistent snapshot: a sync moves a path from the listing to the archive in a single transaction.
        await using var read = await OemUnitOfWork.ReadAsync(dbFactory, ct);
        await using var transaction = await read.Db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        foreach (var path in await read.Db.MesFunctionSpecs.AsNoTracking().Where(x => x.ExportPath != null).Select(x => x.ExportPath).ToArrayAsync(ct))
            Add(path);
        foreach (var path in await read.Db.MesFunctionSpecFiles.AsNoTracking().Where(x => x.CachePath != null).Select(x => x.CachePath).ToArrayAsync(ct))
            Add(path);
        await foreach (var snapshot in read.Db.MesFunctionSpecRevisions.AsNoTracking().Select(x => x.Snapshot).AsAsyncEnumerable().WithCancellation(ct))
        {
            var revision = JsonSerializer.Deserialize<ArchivedSpec>(snapshot, ArchivedSpecOptions);
            Add(revision?.Spec?.ExportPath);
            foreach (var file in revision?.Files ?? []) Add(file.CachePath);
        }
        return known;
    }

    private static readonly JsonSerializerOptions ArchivedSpecOptions = new() { PropertyNameCaseInsensitive = true };
    private sealed record ArchivedSpec(ArchivedExport? Spec, ArchivedFile[]? Files);
    private sealed record ArchivedExport(string? ExportPath);
    private sealed record ArchivedFile(string? CachePath);

    /// <summary>The random part of a cache name, shared by the original, its converted previews and partial files.</summary>
    private static string? Stem(string name) =>
        name.Length >= StemLength && name.AsSpan(0, StemLength).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0
        && (name.Length == StemLength || name[StemLength] == '.') ? name[..StemLength] : null;
}
