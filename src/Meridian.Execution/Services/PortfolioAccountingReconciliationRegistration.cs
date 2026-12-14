using Meridian.Execution.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Meridian.Execution.Services;

/// <summary>Composes read-only broker accounting checks over the shared portfolio registry.</summary>
public static class PortfolioAccountingReconciliationRegistration
{
    public static IServiceCollection AddPortfolioAccountingReconciliation(this IServiceCollection services)
    {
        services.AddOptions<PositionSyncOptions>();
        services.TryAddSingleton(sp => new PositionReconciliationService(
            sp.GetServices<IBrokeragePortfolioSync>().Select(static provider => (provider.ProviderId, provider)),
            sp.GetRequiredService<PortfolioRegistry>(),
            sp.GetRequiredService<IOptions<PositionSyncOptions>>(),
            sp.GetRequiredService<ILogger<PositionReconciliationService>>(),
            sp.GetServices<IBrokerageActivitySync>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PortfolioAccountingReconciliationHostedService>());
        return services;
    }
}

internal sealed class PortfolioAccountingReconciliationHostedService(
    PositionReconciliationService reconciliation,
    IOptions<PositionSyncOptions> options,
    ILogger<PortfolioAccountingReconciliationHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.SyncInterval;
        if (interval <= TimeSpan.Zero || interval > TimeSpan.FromDays(1))
            throw new InvalidOperationException("Accounting reconciliation must run at least daily with a positive interval.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await reconciliation.ReconcileAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Scheduled broker accounting reconciliation failed");
            }
            try
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
