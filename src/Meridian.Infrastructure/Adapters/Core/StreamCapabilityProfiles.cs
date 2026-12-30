using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Describe a configured data product without asserting an account grant.</summary>
internal static class StreamCapabilityProfiles
{
    public static bool MatchesAsset(SymbolConfig config, MarketDataAssetClass asset)
    {
        // The default Equity/STK also represents a legacy, untyped request.
        var type = config.InstrumentType;
        if (type != InstrumentType.Equity && !Matches(type))
            return false;
        var security = config.SecurityType?.Trim();
        if (string.IsNullOrEmpty(security) || IsCode(InstrumentType.Equity))
            return true;
        return asset switch
        {
            MarketDataAssetClass.Options => IsCode(InstrumentType.EquityOption) ||
                string.Equals(security, "IND_OPT", StringComparison.OrdinalIgnoreCase),
            MarketDataAssetClass.Crypto => IsCode(InstrumentType.Crypto),
            MarketDataAssetClass.Forex => IsCode(InstrumentType.Forex),
            _ => false
        };

        bool IsCode(InstrumentType candidate) =>
            InstrumentTypeDescriptorCatalog.TryGet(candidate, out var descriptor) &&
            string.Equals(security, descriptor.DefaultProviderSecurityType, StringComparison.OrdinalIgnoreCase);

        bool Matches(InstrumentType candidate) => asset switch
        {
            MarketDataAssetClass.Options => candidate is InstrumentType.EquityOption or InstrumentType.IndexOption,
            MarketDataAssetClass.Crypto => candidate == InstrumentType.Crypto,
            MarketDataAssetClass.Forex => candidate == InstrumentType.Forex,
            _ => false
        };
    }

    public static ProviderCapabilities Describe(ProviderCapabilities limits, MarketDataAssetClass asset,
        string feed, bool delayed, bool consolidated, bool trades, bool quotes, bool bars, string coverage)
    {
        var news = asset == MarketDataAssetClass.News;
        string[] assets = [asset == MarketDataAssetClass.Equities ? "Equity" : asset.ToString()];
        string[] regions = asset is MarketDataAssetClass.Crypto or MarketDataAssetClass.Forex ? ["Global"] : ["US"];
        var products = new List<MarketDataCapabilityProfile>();
        void Add(MarketDataCapabilityKind kind) => products.Add(new(kind, assets, regions, [], feed,
            delayed ? "15-minute delayed" : "Real-time", "Requires channel acknowledgment",
            limits.MaxRequestsPerWindow, limits.RateLimitWindow, limits.MinRequestDelay,
            "Provider event timestamp", coverage));

        if (news)
            Add(MarketDataCapabilityKind.News);
        else
        {
            if (trades)
            {
                Add(MarketDataCapabilityKind.Trades);
                Add(MarketDataCapabilityKind.TickByTick);
            }
            if (quotes)
            {
                Add(MarketDataCapabilityKind.Level1Snapshot);
                if (consolidated)
                    Add(MarketDataCapabilityKind.NbboQuotes);
            }
            if (bars)
                Add(MarketDataCapabilityKind.Bars);
        }
        return limits with
        {
            SupportsStreaming = true,
            SupportsRealtimeTrades = trades && !delayed,
            SupportsRealtimeQuotes = quotes && !delayed,
            SupportsNews = news,
            SupportsIntraday = bars,
            SupportedAssetTypes = assets,
            SupportedMarkets = regions,
            DeclaredMarketDataCapabilities = products
        };
    }
}
