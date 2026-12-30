using Meridian.Application.SecurityMaster;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Services;

/// <summary>Runs only with a durable outbox and ledger. An unconfigured host cannot acknowledge changes.</summary>
internal sealed class SecurityMasterChangeWorker(
    IServiceScopeFactory scopes,
    ILogger<SecurityMasterChangeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var provider = scope.ServiceProvider;
                if (provider.GetService<ISecurityMasterChangeOutbox>() is not ISecurityMasterChangeDelivery delivery
                    || provider.GetService<ILedgerJournalStore>() is not { } ledger)
                    return;

                var dispatcher = new SecurityMasterChangeDispatcher(delivery,
                    provider.GetRequiredService<ISecurityMasterEventStore>(), ledger,
                    provider.GetRequiredService<IPeriodAwareRestatementResolver>(),
                    provider.GetRequiredService<ISecurityMasterExceptionCaseStore>(),
                    provider.GetRequiredService<ILogger<SecurityMasterChangeDispatcher>>());
                await dispatcher.DispatchAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Security change delivery stalled. Unacknowledged changes remain in the outbox.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
