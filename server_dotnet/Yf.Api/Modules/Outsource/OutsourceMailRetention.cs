using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Infrastructure.Entities;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Clears the frozen body and Excel attachment of delivered outsourcing mails once they are older than
/// <see cref="AppOptions.OutsourceMailContentRetentionDays"/> (counted from delivery); 0 keeps them forever. The record
/// itself — subject, recipients, work orders, status and times — stays, and <see cref="OutsourceMail.ContentPurgedAt"/>
/// tells the records page why the attachment is gone. Only SENT and PARTIAL mails qualify: they can never be sent again,
/// while a FAILED mail keeps its content for a resend and a queued one still has to go out.
/// </summary>
internal static class OutsourceMailRetention
{
    internal const int BatchSize = 200;

    /// <returns>The cutoff used and how many mails were cleared.</returns>
    internal static async Task<(DateTime Cutoff, int Purged)> PurgeContentAsync(YfDbContext context, int retentionDays, CancellationToken ct)
    {
        var now = await DbClock.UtcNowAsync(context, ct, 3);
        var cutoff = now.AddDays(-retentionDays);
        if (retentionDays <= 0) return (cutoff, 0);
        var purged = 0;
        while (true)
        {
            var ids = await NextBatch(context, cutoff).ToArrayAsync(ct);
            if (ids.Length == 0) break;
            // Re-checked in the update itself, and updated_at kept: clearing content is not a change of the mail's state.
            var cleared = await Due(context, cutoff).Where(mail => Enumerable.Contains(ids, mail.Id))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(mail => mail.BodyHtml, "")
                    .SetProperty(mail => mail.BodyText, "")
                    .SetProperty(mail => mail.Attachment, (byte[]?)null)
                    .SetProperty(mail => mail.ContentPurgedAt, (DateTime?)now)
                    .SetProperty(mail => mail.UpdatedAt, mail => mail.UpdatedAt), ct);
            purged += cleared;
            if (ids.Length < BatchSize || cleared == 0) break;
        }
        return (cutoff, purged);
    }

    /// <summary>The oldest due mails first, read along idx_outsource_mails_content_retention.</summary>
    internal static IQueryable<ulong> NextBatch(YfDbContext context, DateTime cutoff) =>
        Due(context, cutoff).OrderBy(mail => mail.SentAt).ThenBy(mail => mail.Id).Select(mail => mail.Id).Take(BatchSize);

    private static IQueryable<OutsourceMail> Due(YfDbContext context, DateTime cutoff) =>
        context.OutsourceMails.Where(mail => mail.ContentPurgedAt == null && mail.SentAt != null && mail.SentAt < cutoff
            && (mail.Status == OutsourceMailStatuses.Sent || mail.Status == OutsourceMailStatuses.Partial));
}
