using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>How often the discovery monitor looks for due screens, and how long it waits after start-up.</summary>
public sealed record StrategyBuilderDiscoveryMonitorOptions(TimeSpan PollInterval, TimeSpan StartupDelay)
{
    /// <summary>Hourly, starting two minutes after the host starts.</summary>
    public static StrategyBuilderDiscoveryMonitorOptions Default { get; } = new(TimeSpan.FromHours(1), TimeSpan.FromMinutes(2));
}

/// <summary>
/// Server-owned clock for monitored discovery screens. Each pass reruns the screens that are due
/// (once per day, as of the last completed UTC day) and records how their shortlists changed; the
/// operator inbox then surfaces runs awaiting review. Research only: nothing is ordered or staged.
/// </summary>
public sealed class StrategyBuilderDiscoveryMonitorHostedService(
    StrategyBuilderDiscoveryMonitorService monitor,
    TimeProvider timeProvider,
    ILogger<StrategyBuilderDiscoveryMonitorHostedService> logger,
    StrategyBuilderDiscoveryMonitorOptions? options = null) : BackgroundService
{
    private readonly StrategyBuilderDiscoveryMonitorOptions _options = options ?? StrategyBuilderDiscoveryMonitorOptions.Default;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_options.StartupDelay, timeProvider, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(_options.PollInterval, timeProvider);
            do
            {
                await RunPassAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    private async Task RunPassAsync(CancellationToken ct)
    {
        try
        {
            var pass = await monitor.RunDueAsync(ct).ConfigureAwait(false);
            if (pass.Ran + pass.Failed > 0)
            {
                logger.LogInformation(
                    "Discovery monitor screened as of {AsOf}: {Ran} rerun, {Failed} failed, {NotDue} not due of {Monitored} monitored screens",
                    pass.AsOf, pass.Ran, pass.Failed, pass.NotDue, pass.Monitored);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One failed pass must not stop the clock; the next tick tries again.
            logger.LogError(ex, "Discovery monitor pass failed");
        }
    }
}
