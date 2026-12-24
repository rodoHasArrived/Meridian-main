using Meridian.Application.Accounting;
using Meridian.Contracts.Services;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Platform.Scheduling;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Runs <see cref="AccountingClosePriceFeed"/> hourly. Without a configured Security Master pricing
/// store or provider registry the host has nothing to record, and the service ends quietly.
/// </summary>
public sealed class AccountingClosePriceFeedHostedService(
    IServiceProvider services,
    TimeProvider timeProvider,
    ILogger<AccountingClosePriceFeedHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromHours(1);

    // Kept between passes so it remembers which source answered for each session.
    private AccountingClosePriceFeed? _feed;

    /// <summary>One pass, or null when this host cannot run the feed.</summary>
    public async Task<IReadOnlyList<AccountingClosePriceFeedItem>?> RunOnceAsync(CancellationToken ct = default)
    {
        if (services.GetService<ISecurityMasterPricingStore>() is not { } store
            || services.GetService<ProviderRegistry>() is not { } registry)
            return null;

        _feed ??= new AccountingClosePriceFeed(
            store,
            services.GetRequiredService<Meridian.Contracts.SecurityMaster.ISecurityMasterPricingService>(),
            services.GetRequiredService<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>(),
            CrossCheckedMarkPriceSource.ForRegistry(registry),
            services.GetService<IOperationalTradingCalendar>() ?? new TradingCalendar(),
            services.GetRequiredService<ILogger<AccountingClosePriceFeed>>());
        return await _feed.RunAsync(timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Keep host startup independent from the first pass.
        await Task.Yield();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await RunOnceAsync(stoppingToken).ConfigureAwait(false) is null)
                    {
                        logger.LogDebug("Close price feed is inactive: Security Master pricing storage or market data providers are not configured.");
                        return;
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Close price feed pass failed; retrying on the next interval.");
                }

                await Task.Delay(TickInterval, timeProvider, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }
}

/// <summary>Registers the scheduled close price feed.</summary>
public static class AccountingClosePriceFeedServiceCollectionExtensions
{
    public static IServiceCollection AddAccountingClosePriceFeed(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AccountingClosePriceFeedHostedService>());
        return services;
    }
}
