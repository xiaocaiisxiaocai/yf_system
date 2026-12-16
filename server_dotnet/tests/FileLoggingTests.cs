using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Yf.Api.Infrastructure;

namespace Yf.Api.Tests;

public sealed class FileLoggingTests
{
    [Fact(Timeout = 60_000)]
    public async Task RequestLogIsAReadableLineWithTraceIdAndNeverIncludesTheQueryString()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "yf_logs_" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var logger = FileLogging.Configure(builder, new AppOptions { LogDirectory = directory });
            Assert.NotNull(logger);
            string? address;
            await using (var app = builder.Build())
            {
                FileLogging.UseRequestLogging(app, logger);
                app.MapGet("/probe", () => "ok");
                await app.StartAsync(ct);
                address = app.Urls.Single();
                using var client = new HttpClient();
                Assert.Equal("ok", await client.GetStringAsync(address + "/probe?access_token=SECRET-TOKEN-VALUE", ct));
                await app.StopAsync(ct);
            }

            var file = Assert.Single(Directory.GetFiles(directory, "yf-api-*.log"));
            var lines = await File.ReadAllLinesAsync(file, ct);
            var request = Assert.Single(lines, line => line.Contains("Yf.Api.RequestLog", StringComparison.Ordinal));
            Assert.Contains("HTTP GET /probe responded 200 in ", request);
            Assert.Contains("(trace ", request);
            Assert.StartsWith("20", request); // a readable timestamp, not JSON
            Assert.DoesNotContain("{", request);
            Assert.DoesNotContain(lines, line => line.Contains("SECRET-TOKEN-VALUE", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, line => line.Contains("access_token", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void OldLogFilesAreRemovedByAgeAndOnlyOurOwnFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "yf_log_sweep_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            string Make(string name, int ageDays)
            {
                var path = Path.Combine(directory, name);
                File.WriteAllText(path, "x");
                File.SetLastWriteTimeUtc(path, now.AddDays(-ageDays));
                return path;
            }
            var oldLog = Make("yf-api-20261001.log", 60);
            var oldRolled = Make("yf-api-20261001_001.log", 59);
            var oldClef = Make("yf-api-20261001.clef", 60);
            var recent = Make("yf-api-20261210.log", 6);
            var other = Make("notes.log", 400);
            var otherPrefix = Make("yf-api-readme.txt", 400);

            Assert.Equal(3, LogRetentionWorker.Sweep(directory, 30, now));
            Assert.All([oldLog, oldRolled, oldClef], path => Assert.False(File.Exists(path)));
            Assert.All([recent, other, otherPrefix], path => Assert.True(File.Exists(path)));
            Assert.Equal(0, LogRetentionWorker.Sweep(Path.Combine(directory, "missing"), 30, now));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void LogDirectoryMustBeAbsoluteAndOutsideTheApplication()
    {
        var app = Path.Combine(Path.GetTempPath(), "yf_log_location", "app");
        var storage = Path.Combine(Path.GetTempPath(), "yf_log_location", "storage");
        var options = new AppOptions { StorageRoot = storage, LogDirectory = "logs" };
        Assert.Throws<InvalidOperationException>(() => options.ValidateStorageLocation(app));
        options.LogDirectory = Path.Combine(app, "logs");
        Assert.Throws<InvalidOperationException>(() => options.ValidateStorageLocation(app));
        options.LogDirectory = Path.Combine(Path.GetTempPath(), "yf_log_location", "logs");
        options.ValidateStorageLocation(app);
        options.LogDirectory = "";
        options.ValidateStorageLocation(app);
    }
}
