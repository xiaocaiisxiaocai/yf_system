using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;
using Yf.Api.Modules.Oem.Data;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Oem.Validation;

namespace Yf.Api.Modules.Outsource;

public sealed record OutsourceItemFilesResponse(bool CanOpen, OutsourceItemFileResponse[] Files);

public sealed record OutsourceItemFileResponse(
    string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? FileId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? TransferId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? SizeBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Direction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VendorName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? SentAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? State = null);

internal static class OutsourceFiles
{
    private const string Processing = "PROCESSING";

    internal static async Task<Dictionary<ulong, (int FileCount, int PurgedFileCount)>> CountsAsync(
        YfDbContext db, IReadOnlyCollection<ulong> itemIds, ulong? companyId, CancellationToken ct, DateTime? asOf = null, ulong[]? allowed = null)
    {
        if (itemIds.Count == 0) return [];
        var now = asOf ?? await DbClock.UtcNowAsync(db, ct, 3);
        return await Query(db, itemIds, companyId, now, allowed).GroupBy(x => x.ItemId)
            .Select(g => new
            {
                ItemId = g.Key,
                FileCount = g.Sum(x => x.State == PayloadStatuses.Available ? 1 : 0),
                PurgedFileCount = g.Sum(x => x.State == PayloadStatuses.Purged ? 1 : 0),
            })
            .ToDictionaryAsync(x => x.ItemId, x => (x.FileCount, x.PurgedFileCount), ct);
    }

    internal static async Task<OutsourceItemFileResponse[]> ListAsync(
        YfDbContext db, ulong itemId, ulong? companyId, bool canOpen, CancellationToken ct, ulong[]? allowed = null)
    {
        var now = await DbClock.UtcNowAsync(db, ct, 3);
        var files = Query(db, [itemId], companyId, now, allowed);
        if (!canOpen)
        {
            var names = await files.OrderBy(row => row.File.OriginalName).Select(row => row.File.OriginalName).ToArrayAsync(ct);
            return names.Select(name => new OutsourceItemFileResponse(name)).ToArray();
        }
        return await (from row in files
         join company in db.OemCompanies.AsNoTracking() on row.Transfer.OemCompanyId equals company.Id
         let sentAt = row.Transfer.SentAt ?? row.Transfer.ReleasedAt ?? row.Transfer.CreatedAt
         orderby sentAt descending, row.File.Id descending
         select new OutsourceItemFileResponse(row.File.OriginalName, row.File.Id, row.Transfer.Id, row.File.SizeBytes,
             row.Transfer.Direction, company.Name, DateTime.SpecifyKind(sentAt, DateTimeKind.Utc), row.State)).ToArrayAsync(ct);
    }

    internal static IQueryable<OutsourceItem> FilterItems(YfDbContext db, IQueryable<OutsourceItem> items, string state, DateTime now, ulong[]? allowed = null)
    {
        // Correlated per work order (links by outsource_item_id, files by transfer_id), so the filter reads the
        // listed work orders' own archives instead of collecting every released transfer file in history first.
        var files = Query(db, null, null, now, allowed);
        return state switch
        {
            "available" => items.Where(x => files.Any(f => f.ItemId == x.Id && f.State == PayloadStatuses.Available)),
            "purged" => items.Where(x => !files.Any(f => f.ItemId == x.Id && f.State == PayloadStatuses.Available)
                && files.Any(f => f.ItemId == x.Id && f.State == PayloadStatuses.Purged)),
            "none" => items.Where(x => !files.Any(f => f.ItemId == x.Id
                && (f.State == PayloadStatuses.Available || f.State == PayloadStatuses.Purged))),
            _ => throw ApiException.BadRequest("请求参数错误: files"),
        };
    }

    /// <summary>
    /// A file past its retention deadline can no longer be read (the delivery slice answers 410) even before the purge
    /// worker has changed its status, so it counts as purged here too.
    /// </summary>
    private static IQueryable<ArchiveFile> Query(YfDbContext db, IReadOnlyCollection<ulong>? itemIds, ulong? companyId, DateTime now, ulong[]? allowed)
    {
        // A transfer may carry several work orders (oem_transfer_outsource_items); its files count for each of them.
        var transfers = db.OemTransfers.AsNoTracking().Where(x => x.LifecycleStatus == TransferLifecycle.Released);
        if (companyId.HasValue) transfers = transfers.Where(x => x.OemCompanyId == companyId.Value);
        if (allowed is not null) transfers = transfers.Where(x => allowed.Contains(x.OemCompanyId));
        var links = db.OemTransferOutsourceItems.AsNoTracking();
        if (itemIds is not null) links = links.Where(x => itemIds.Contains(x.OutsourceItemId));

        return from transfer in transfers
               join link in links on transfer.Id equals link.TransferId
               join file in OemTransferFiles.InManifests(db).AsNoTracking() on transfer.Id equals file.TransferId
               where file.ScanStatus != ValidationStatuses.Invalid && file.ScanStatus != ValidationStatuses.Error
                   && !PayloadStatuses.Missing.Contains(file.PayloadStatus)
               select new ArchiveFile
               {
                   ItemId = link.OutsourceItemId,
                   Transfer = transfer,
                   File = file,
                   State = file.PayloadStatus == PayloadStatuses.Purged || file.PayloadStatus == PayloadStatuses.PurgePending
                       || (file.PurgeDueAt != null && file.PurgeDueAt <= now)
                       ? PayloadStatuses.Purged
                       : file.PayloadStatus == PayloadStatuses.Available && file.ScanStatus == ValidationStatuses.Valid
                           ? PayloadStatuses.Available : Processing,
               };
    }

    private sealed class ArchiveFile
    {
        public required ulong ItemId { get; init; }
        public required OemTransfer Transfer { get; init; }
        public required OemTransferFile File { get; init; }
        public required string State { get; init; }
    }
}
