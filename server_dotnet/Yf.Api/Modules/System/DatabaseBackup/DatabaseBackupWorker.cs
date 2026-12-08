using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.SystemManagement;

/// <summary>Scans once a minute and starts the nightly backup when the configured business time (UTC+8) has passed.</summary>
public sealed class DatabaseBackupWorker(
    DatabaseBackupService service, AppOptions options, ILogger<DatabaseBackupWorker> logger) : BackgroundService
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        try { await service.RecoverAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception error) { logger.LogWarning(error, "Database backup recovery failed."); }
        using var timer = new PeriodicTimer(ScanInterval);
        do
        {
            try
            {
                var (settings, now) = await service.ScheduleSnapshotAsync(stoppingToken);
                if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.BackupDirectory)) continue;
                if (!DatabaseBackupService.IsDue(settings.BackupTime, settings.ScheduledFor, now, out var day)) continue;
                var run = await service.RunScheduledAsync(day, stoppingToken);
                if (run is not null) logger.LogInformation("Scheduled database backup {Status}: {File}.", run.Status, run.FileName);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Database backup scheduler failed; retrying next cycle."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
