namespace Yf.Api.Infrastructure;

/// <summary>
/// Deletes application log files that have not been written to for <see cref="AppOptions.LogRetentionDays"/> days, once at
/// start and then every few hours. Only files this application names (<c>yf-api-*.log</c>, and the former
/// <c>yf-api-*.clef</c>) are touched; the directory follows the storage location page.
/// </summary>
public sealed class LogRetentionWorker(LogDirectorySink sink, AppOptions options, ILogger<LogRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        do
        {
            try { Sweep(sink.Directory, options.LogRetentionDays, DateTime.UtcNow, logger); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Removing old log files failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Deletes the matching files last written before <paramref name="now"/> minus the retention; returns how many.</summary>
    internal static int Sweep(string directory, int retentionDays, DateTime now, ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return 0;
        var cutoff = now.AddDays(-retentionDays);
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "yf-api-*"))
        {
            if (!FileLogging.FileExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
            try
            {
                if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                File.Delete(path);
                removed++;
            }
            catch (IOException) { /* still open (today's file) or in use: the next pass tries again */ }
            catch (UnauthorizedAccessException) { }
        }
        if (removed > 0) logger?.LogInformation("Removed {Count} application log files older than {Days} days.", removed, retentionDays);
        return removed;
    }
}
