using Yf.Api.Infrastructure;

namespace Yf.Api.Modules.Outsource;

/// <summary>
/// Runs once after start-up: items still waiting for a notice only because of columns whose notice is off (switched off
/// before the release rule existed) go back to "已发送". Idempotent, so a later start finds nothing to do.
/// </summary>
public sealed class OutsourceNoticeReleaseService(
    OutsourceFieldService fields, AppOptions options, ILogger<OutsourceNoticeReleaseService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.WorkerEnabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            var released = await fields.ReleaseStalePendingAsync(stoppingToken);
            if (released > 0) logger.LogInformation("Released {Count} outsourcing items that no longer need a notice.", released);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Releasing outsourcing items without a pending notice failed; the next start retries.");
        }
    }
}
