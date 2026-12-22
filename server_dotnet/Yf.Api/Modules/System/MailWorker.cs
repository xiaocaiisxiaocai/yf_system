using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.SystemManagement;

public sealed class MailWorker(MailService mail, AppOptions options, ILogger<MailWorker> logger) : BackgroundService
{
    // Drain a backlog within one tick instead of 10 messages per 30 seconds, but bound the work
    // so one tick cannot run indefinitely.
    internal const int MaximumBatchesPerTick = 30;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        var nextPurge = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                for (var round = 0; round < MaximumBatchesPerTick; round++)
                    if (await mail.FlushAsync(stoppingToken) < MailService.BatchSize) break;
                if (DateTime.UtcNow >= nextPurge)
                {
                    nextPurge = DateTime.UtcNow.AddHours(1);
                    await mail.PurgeFinishedAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                MailService.LogWorkerFailure(logger, ex);
            }
            // Every 30 seconds, or at once when an administrator asks to retry now.
            try { await mail.WaitForWakeAsync(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
