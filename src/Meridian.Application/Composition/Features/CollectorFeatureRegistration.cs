using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Instruments.Options;
using Meridian.ProviderSdk;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Application.Composition.Features;

/// <summary>
/// Registers market data collector services.
/// </summary>
internal sealed class CollectorFeatureRegistration : IServiceFeatureRegistration
{
    public IServiceCollection Register(IServiceCollection services, CompositionOptions options)
    {
        // QuoteCollector - BBO state tracking. An IQuoteUpdateNotifier is injected when a
        // fan-out consumer (e.g. the UI quote-stream broadcaster) is registered; otherwise
        // the collector falls back to the no-op notifier.
        services.AddSingleton<QuoteCollector>(sp =>
        {
            var publisher = sp.GetRequiredService<IMarketEventPublisher>();
            var updates = sp.GetService<IQuoteUpdateNotifier>();
            return new QuoteCollector(publisher, updates);
        });

        // SessionStatsCollector - per-symbol intraday open/high/low/last/volume/VWAP
        services.AddSingleton<SessionStatsCollector>();

        // TradeDataCollector - tick-by-tick trade processing
        services.AddSingleton<TradeDataCollector>(sp =>
        {
            var publisher = sp.GetRequiredService<IMarketEventPublisher>();
            var quoteCollector = sp.GetRequiredService<QuoteCollector>();
            var sessionStats = sp.GetRequiredService<SessionStatsCollector>();
            return new TradeDataCollector(publisher, quoteCollector, sessionStats, sp.GetService<IQuoteUpdateNotifier>());
        });

        // MarketDepthCollector - L2 order book maintenance
        services.AddSingleton<MarketDepthCollector>(sp =>
        {
            var publisher = sp.GetRequiredService<IMarketEventPublisher>();
            return new MarketDepthCollector(
                publisher,
                requireExplicitSubscription: true,
                updates: sp.GetService<IQuoteUpdateNotifier>());
        });

        // OptionDataCollector - option quotes, trades, greeks, chains
        services.AddSingleton<OptionDataCollector>(sp =>
        {
            var publisher = sp.GetRequiredService<IMarketEventPublisher>();
            return new OptionDataCollector(publisher);
        });

        // OptionsChainService - orchestrates option chain discovery and filtering
        services.AddSingleton<OptionsChainService>(sp =>
        {
            var collector = sp.GetRequiredService<OptionDataCollector>();
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<OptionsChainService>>();
            var healthSource = sp.GetService<IProviderConnectionHealthSource>();
            var providers = sp.GetServices<Infrastructure.Adapters.Core.IOptionsChainProvider>();
            return healthSource is null
                ? new OptionsChainService(collector, logger, providers)
                : new OptionsChainService(collector, logger, healthSource, providers);
        });

        return services;
    }
}
