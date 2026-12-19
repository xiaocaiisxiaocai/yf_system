using Yf.Api.Modules.Outsource.Ipms.Mes;

namespace Yf.Api.Tests;

/// <summary>The filtered mirror list streams the rows once and keeps only the requested page (no database).</summary>
public sealed class MesOrderFilterPagingTests
{
    private static readonly DateTime Fetched = new(2026, 12, 19, 3, 0, 0);

    private static async IAsyncEnumerable<MesMirrorSyncService.OrderRecord> Rows(params string[] documents)
    {
        for (var i = 0; i < documents.Length; i++)
        {
            await Task.Yield();
            yield return new MesMirrorSyncService.OrderRecord($"WO{i + 1}", Fetched, documents[i]);
        }
    }

    private static readonly string[] Mirror =
    [
        """{"customerName":"Alpha 精密","deviceNum":2}""",
        """{"customerName":"beta","deviceNum":100.0}""",
        """{"customerName":"ALPHA 自动化","deviceNum":3}""",
        """[1,2,3]""",
        """{"deviceNum":2}""",
        """{"customerName":"Alpha","deviceNum":100}""",
    ];

    [Fact]
    public async Task OnlyTheRequestedPageIsKeptWhileTheTotalCountsEveryMatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var conditions = MesMirrorSyncService.ParseOrderFilters(new Dictionary<string, string?> { ["customerName"] = "alpha" });

        var (page, total) = await MesMirrorSyncService.MatchPageAsync(Rows(Mirror), conditions, 1, 1, ct);

        // Case-insensitive contains; a non-object document and a row without the field never match.
        Assert.Equal(3UL, total);
        var row = Assert.Single(page);
        Assert.Equal("WO3", row.WorkOrderNo);
        Assert.Equal(DateTimeKind.Utc, row.FetchedAt.Kind);
        Assert.Equal("3", row.Values["deviceNum"]);
    }

    [Fact]
    public async Task TermsOfOneColumnMatchAnyWhileColumnsMustAllMatchOnTheShownText()
    {
        var ct = TestContext.Current.CancellationToken;
        var conditions = MesMirrorSyncService.ParseOrderFilters(new Dictionary<string, string?>
        {
            ["customerName"] = "beta, alpha",
            // 100.0 is shown (and so matched) as 100.
            ["deviceNum"] = "100",
        });

        var (page, total) = await MesMirrorSyncService.MatchPageAsync(Rows(Mirror), conditions, 0, 20, ct);

        Assert.Equal(2UL, total);
        Assert.Equal(["WO2", "WO6"], page.Select(row => row.WorkOrderNo));
        Assert.Equal("100", page[0].Values["deviceNum"]);
    }

    [Fact]
    public async Task APagePastTheEndIsEmptyButStillReportsTheTotal()
    {
        var ct = TestContext.Current.CancellationToken;
        var conditions = MesMirrorSyncService.ParseOrderFilters(new Dictionary<string, string?> { ["customerName"] = "a" });

        var (page, total) = await MesMirrorSyncService.MatchPageAsync(Rows(Mirror), conditions, 40, 20, ct);

        Assert.Empty(page);
        Assert.Equal(4UL, total);
    }
}
