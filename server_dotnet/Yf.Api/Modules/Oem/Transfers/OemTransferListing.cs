using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Oem.Transfers;

/// <summary>
/// Keeps <c>oem_transfers.files_purged</c>, which splits the transfer list into "latest" and the "purged" history tab:
/// the transfer has at least one counted file and every counted file is PURGED (files removed from a draft by their
/// sender never count). Stored so a list request does not test every historical transfer's files.
/// </summary>
/// <remarks>
/// Only three kinds of change can flip it, and each calls <see cref="RefreshFilesPurgedAsync"/> in its own transaction:
/// a counted file becomes PURGED (purge, reconcile), a file is added (draft upload), or a file stops counting (removed
/// from a draft). PURGED is terminal, and no other path inserts files, deletes them or sets FILE_REMOVED.
/// </remarks>
internal static class OemTransferListing
{
    internal static async Task RefreshFilesPurgedAsync(YfDbContext db, ulong transferId, CancellationToken ct)
    {
        var counted = db.OemTransferFiles.Where(file => file.TransferId == transferId
            && (file.PurgeReason == null || file.PurgeReason != PurgeReasons.FileRemoved));
        var purged = await counted.AnyAsync(file => file.PayloadStatus == PayloadStatuses.Purged, ct)
            && !await counted.AnyAsync(file => file.PayloadStatus != PayloadStatuses.Purged, ct);
        // Derived data: neither the concurrency version nor updated_at moves.
        await db.OemTransfers.Where(transfer => transfer.Id == transferId && transfer.FilesPurged != purged)
            .ExecuteUpdateAsync(setters => setters.SetProperty(transfer => transfer.FilesPurged, purged), ct);
    }
}
