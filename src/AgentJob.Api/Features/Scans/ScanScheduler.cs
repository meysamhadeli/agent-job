namespace AgentJob.Api.Features.Scans;

/// <summary>
/// Marks scans interrupted by a restart as failed, then retries the queued searches
/// automatically until they succeed or use up their tries.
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

        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            try
            {
                await scans.ResumeDueSearchesAsync(stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not resume queued searches");
            }
        }
    }
}
