using Meridian.Instruments.FixedIncome;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Looks every hour for saved bond studies whose weekday recheck is due. The operator inbox then
/// shows the changes. Research only: nothing is ordered or staged.
/// </summary>
internal sealed class BondOpportunityMonitorHostedService(IServiceProvider services, TimeProvider clock,
    ILogger<BondOpportunityMonitorHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, clock, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(PollInterval, clock);
            do
                await RunPassAsync(stoppingToken).ConfigureAwait(false);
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
            // Resolved per pass: a host without a Security Master cannot build the service, and must still start.
            if (services.GetService(typeof(BondOpportunityMonitorService)) is not BondOpportunityMonitorService monitor)
                return;
            var pass = await monitor.RunDueAsync(ct).ConfigureAwait(false);
            if (pass.Ran + pass.Failed > 0)
                logger.LogInformation("Bond studies rechecked as of {AsOf}: {Ran} rerun, {Failed} failed, {NotDue} not due of {Monitored}",
                    pass.AsOf, pass.Ran, pass.Failed, pass.NotDue, pass.Monitored);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One failed pass must not stop the clock; the next tick tries again.
            logger.LogError(ex, "Bond study recheck pass failed");
        }
    }
}
