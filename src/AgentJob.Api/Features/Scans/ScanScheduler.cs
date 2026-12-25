namespace AgentJob.Api.Features.Scans;

/// <summary>
/// Scans start only when the user presses Run scan. This hosted service keeps the
/// startup recovery step that marks scans interrupted by a restart as failed.
/// </summary>
public sealed class ScanScheduler(
    ScanService scans,
    ILogger<ScanScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await scans.RecoverInterruptedAsync(stoppingToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning(error, "Could not recover interrupted scans");
        }
    }
}
