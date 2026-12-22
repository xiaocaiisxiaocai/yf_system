using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Yf.Api.Infrastructure;
using Yf.Api.Modules.Files;
using Yf.Api.Modules.Oem.Common;
using Yf.Api.Modules.Oem.Delivery;
using Yf.Api.Modules.Outsource;

namespace Yf.Api.Tests;

/// <summary>Limits of 功能规范书 previews and downloads; none of these cases reaches the database.</summary>
public sealed class SpecTransferGuardTests
{
    internal static readonly IServiceProvider Services = new ServiceCollection().AddLogging().BuildServiceProvider();
    private static readonly OemAccountActor Vendor = new(42, "V42", 7, "session");
    private static readonly InternalOemActor Staff = new(new CurrentUser(42, "E42", UserTypes.Internal, null), "internal");

    private sealed class NoDatabase : IDbContextFactory<YfDbContext>
    {
        public YfDbContext CreateDbContext() => throw new InvalidOperationException("no database expected");
    }

    [Fact]
    public void StartsAreCountedPerScopeAndRealm()
    {
        var guard = new SpecTransferGuard(new OemDownloadRateLimiter());
        for (var call = 0; call < OemDownloadRateLimiter.TransferStartPerMinute; call++) guard.RequireDownload(Vendor);
        var refused = Assert.Throws<ApiException>(() => guard.RequireDownload(Vendor));
        Assert.Equal((429, 42902), (refused.Status, refused.Code));
        // Previews, and the internal user with the same numeric id, have their own budgets.
        guard.RequirePreview(Vendor);
        guard.RequireDownload(Staff);
    }

    [Fact]
    public async Task ARefusedRequestNeitherLoadsAFileNorTouchesTheDatabase()
    {
        var guard = new SpecTransferGuard(new OemDownloadRateLimiter());
        var audit = new SpecAccessAudit(new NoDatabase(), new AuditService([]), guard);
        var loads = 0;
        Task<OutsourceFunctionSpecContent> Load() { loads++; throw new InvalidOperationException(); }

        for (var call = 0; call < OemDownloadRateLimiter.TransferStartPerMinute; call++) guard.RequireDownload(Vendor);
        Assert.Equal(429, Assert.Throws<ApiException>(() => audit.Download(Vendor, 1, 2, Load)).Status);
        Assert.Equal(429, Assert.Throws<ApiException>(() => audit.DownloadBatch(Vendor, 1, new([2]), _ => Load())).Status);

        // Every concurrent slot is taken: previews and an accepted download are refused before loading.
        var slots = Enumerable.Range(0, FileStreamLimiter.MaximumConcurrentPerUser).Select(_ => guard.AcquireStream(Staff)).ToArray();
        var http = new DefaultHttpContext { RequestServices = Services };
        Assert.Equal(429, (await Assert.ThrowsAsync<ApiException>(() =>
            audit.OpenAsync(http, Staff, 1, 2, Load, TestContext.Current.CancellationToken))).Status);
        Assert.Equal(429, (await Assert.ThrowsAsync<ApiException>(() => audit.Download(Staff, 1, 2, Load).ExecuteAsync(http))).Status);
        Assert.Equal(429, (await Assert.ThrowsAsync<ApiException>(() =>
            audit.DownloadBatch(Staff, 1, new([2]), _ => Load()).ExecuteAsync(http))).Status);
        Assert.Equal(0, loads);
        foreach (var slot in slots) slot.Dispose();
        guard.AcquireStream(Staff).Dispose();
    }
}
