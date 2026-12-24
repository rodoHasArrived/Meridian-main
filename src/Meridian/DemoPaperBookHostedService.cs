using Meridian.Contracts.Domain;
using Meridian.Execution.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian;

/// <summary>
/// Opens the demo host's in-memory paper book with the holdings the seeder saved, before the host
/// answers its first request, so Portfolio and Trading show the portfolio that setup showed. Only the
/// demo host registers this. Without a saved snapshot the book stays empty.
/// </summary>
internal sealed class DemoPaperBookHostedService(
    PaperTradingPortfolio portfolio,
    IPositionSnapshotStore snapshots,
    ILogger<DemoPaperBookHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await snapshots.GetLatestSnapshotAsync(
                DemoTenantBlueprint.StrategyRunId,
                DemoTenantBlueprint.FundAccountId.ToString("D"),
                cancellationToken).ConfigureAwait(false);
            if (snapshot is null || !portfolio.TryOpenSampleHoldings(snapshot, DemoTenantBlueprint.BaseCurrency))
            {
                logger.LogWarning("The demo's sample holdings were not loaded; Portfolio starts empty. Run --seed-demo to restore them.");
                return;
            }

            logger.LogInformation(
                "Loaded {PositionCount} sample holdings dated {AsOf} into the demo paper book.",
                snapshot.Positions.Count, snapshot.AsOf);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Sample holdings must not stop the demo from opening.
            logger.LogWarning(exception, "The demo's sample holdings could not be read; Portfolio starts empty.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
