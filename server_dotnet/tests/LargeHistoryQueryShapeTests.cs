using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Oem.Transfers;
using Yf.Api.Modules.Outsource;
using Yf.Api.Modules.Projects;

namespace Yf.Api.Tests;

/// <summary>
/// List reads whose cost must not grow with the whole history, pinned by the SQL they translate to (no database).
/// </summary>
public sealed class LargeHistoryQueryShapeTests : IDisposable
{
    private readonly YfDbContext context = new(new DbContextOptionsBuilder<YfDbContext>()
        .UseMySql("Server=127.0.0.1;Database=offline", EfDb.ServerVersion).Options);

    public void Dispose() => context.Dispose();

    [Fact]
    public void ProjectRowsReadTheStoredRequirementStartInsteadOfScanningMessagesAndCopies()
    {
        var sql = ProjectQueries.Rows(context).OrderByDescending(row => row.Id).Take(100).ToQueryString();

        Assert.Contains("`requirement_started_at`", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`messages`", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`file_copy_refs`", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransferTabsSeekTheListingIndexInsteadOfTestingEveryTransfersFiles(bool purgedTab)
    {
        var sql = OemTransferReader.InTab(context.OemTransfers, purgedTab).Skip(100).Take(100).ToQueryString();

        Assert.Matches(@"WHERE `o`\.`files_purged` = @\w+", sql);
        Assert.Contains("ORDER BY `o`.`listed_at` DESC, `o`.`id` DESC", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("`oem_transfer_files`", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("COALESCE", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void OutsourceDefaultOrderJoinsTheVendorNameInsteadOfASubqueryPerRow()
    {
        var query = OutsourceItemQuery.From(new DefaultHttpContext().Request);
        var sql = OutsourceItemService.ListOrder(context, context.OutsourceItems.AsNoTracking(), query).Take(100).ToQueryString();

        Assert.Contains("INNER JOIN `oem_companies`", sql, StringComparison.Ordinal);
        var order = sql[sql.IndexOf("ORDER BY", StringComparison.Ordinal)..];
        Assert.DoesNotContain("SELECT", order, StringComparison.Ordinal);
        Assert.Matches(@"^ORDER BY `\w+`\.`name`, `o`\.`vendor_id`, `o`\.`outsource_date` DESC, `o`\.`work_order_no`, `o`\.`id`", order);
    }

    [Fact]
    public void MailContentRetentionReadsOnlyUnpurgedMailsDeliveredBeforeTheCutoff()
    {
        var sql = OutsourceMailRetention.NextBatch(context, new DateTime(2025, 12, 19)).ToQueryString();

        // content_purged_at IS NULL then a sent_at range, in index order: purged history is never revisited.
        Assert.Contains("`o`.`content_purged_at` IS NULL", sql, StringComparison.Ordinal);
        Assert.Matches(@"`o`\.`sent_at` < @\w+", sql);
        Assert.Contains("ORDER BY `o`.`sent_at`, `o`.`id`", sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT", sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("available")]
    [InlineData("purged")]
    [InlineData("none")]
    public void OutsourceFileFilterIsCorrelatedPerWorkOrder(string state)
    {
        var sql = OutsourceFiles.FilterItems(context, context.OutsourceItems.AsNoTracking(), state, DateTime.UtcNow, [1UL]).ToQueryString();

        // Each EXISTS is tied to the listed work order through the indexed link column, not an IN over all history.
        Assert.Contains("EXISTS (", sql, StringComparison.Ordinal);
        Assert.Matches(@"`\w+`\.`outsource_item_id` = `o`\.`id`", sql);
        Assert.DoesNotContain("`o`.`id` IN (", sql, StringComparison.Ordinal);
    }
}
