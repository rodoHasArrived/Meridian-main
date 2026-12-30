using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Config;

namespace Meridian.Application.Subscriptions;

/// <summary>Build default requests using only the channels enabled for the selected provider.</summary>
internal static class StreamingSymbolDefaults
{
    // The ordinary collector opens bars alongside trades (forex uses quotes).
    // A standalone aggregate subscription requires the provider's explicit bar API.
    public static string? ConfigurationError(AppConfig config)
    {
        if (config.DataSource != DataSourceKind.Polygon || config.Polygon is not { } options)
            return null;
        var feed = options.Feed?.Trim().ToLowerInvariant();
        if (config.Symbols is not { Length: > 0 } && feed != "stocks")
            return "Specify symbols for the selected Polygon feed. The SPY default is for stocks only.";
        if (!options.SubscribeQuotes && (!options.SubscribeTrades || feed == "forex"))
            return "Enable a supported Polygon trade or quote channel. Standalone bars require SubscribeAggregates.";
        if (options.SubscribeAggregates && feed != "forex" && !options.SubscribeTrades)
            return "Enable Polygon trades alongside aggregate bars or use the standalone SubscribeAggregates method.";
        return null;
    }

    public static SymbolConfig Stock(AppConfig config) => config.DataSource switch
    {
        DataSourceKind.Alpaca => new("SPY", SubscribeDepth: config.Alpaca?.SubscribeQuotes == true, DepthLevels: 1),
        DataSourceKind.Polygon => new("SPY", SubscribeTrades: config.Polygon?.SubscribeTrades ?? true,
            SubscribeDepth: config.Polygon?.SubscribeQuotes == true, DepthLevels: 1),
        _ => new("SPY")
    };

    public static SymbolConfig[] Crypto(params string[] symbols) => symbols
        .Select(symbol => new SymbolConfig(symbol, SubscribeDepth: symbol is "BTC/USD" or "ETH/USD",
            DepthLevels: 1, SecurityType: "CRYPTO", InstrumentType: InstrumentType.Crypto))
        .ToArray();
}
