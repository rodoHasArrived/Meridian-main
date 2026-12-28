using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Resilience;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>Known Alpaca stream endpoints and their entitlement semantics.</summary>
internal static class AlpacaStreamProfiles
{
    public static AlpacaOptions ApplySettings(AlpacaOptions options, ProviderModuleContext? context) =>
        context is null ? options : options with
        {
            Feed = context.GetSetting("feed") ?? options.Feed,
            OptionsFeed = context.GetSetting("optionsFeed") ?? options.OptionsFeed,
            OptionsUnderlyingFeed = context.GetSetting("optionsUnderlyingFeed") ?? options.OptionsUnderlyingFeed,
            CryptoFeed = context.GetSetting("cryptoFeed") ?? options.CryptoFeed,
            NewsFeed = context.GetSetting("newsFeed") ?? options.NewsFeed,
            UseSandbox = bool.TryParse(context.GetSetting("useSandbox"), out var sandbox) ? sandbox : options.UseSandbox,
            SubscribeQuotes = bool.TryParse(context.GetSetting("subscribeQuotes"), out var quotes) ? quotes : options.SubscribeQuotes,
            SubscribeBars = bool.TryParse(context.GetSetting("subscribeBars"), out var bars) ? bars : options.SubscribeBars
        };

    public static string FeedFor(AlpacaOptions options, MarketDataAssetClass assetClass) => assetClass switch
    {
        MarketDataAssetClass.Equities => AlpacaOptions.IsEquityMarketFeed(options.EquitiesFeed) ? options.EquitiesFeed : "unsupported",
        MarketDataAssetClass.Options => string.IsNullOrWhiteSpace(options.OptionsFeed)
            ? "indicative" : options.OptionsFeed.Trim().ToLowerInvariant(),
        MarketDataAssetClass.Crypto => options.CryptoFeed,
        MarketDataAssetClass.News => options.NewsFeed,
        _ => throw new ArgumentOutOfRangeException(nameof(assetClass))
    };

    public static IReadOnlyList<ProviderStreamDiagnostics> Create(
        AlpacaOptions options,
        WebSocketConnectionDiagnostics connection,
        MarketDataAssetClass connectedAssetClass = MarketDataAssetClass.Equities)
    {
        ArgumentNullException.ThrowIfNull(options);

        var equityFeed = FeedFor(options, MarketDataAssetClass.Equities);
        var limitation = equityFeed switch
        {
            "sip" => null,
            "iex" => "IEX venue only.",
            "delayed_sip" => "Consolidated SIP with a 15-minute delay.",
            "boats" => "Blue Ocean ATS only.",
            "overnight" => "Derived Alpaca overnight feed.",
            _ => "Unsupported US stock stream."
        };
        var optionsFeed = FeedFor(options, MarketDataAssetClass.Options);

        return
        [
            new(MarketDataAssetClass.Equities, equityFeed, EquityEntitlement(equityFeed),
                StateFor(MarketDataAssetClass.Equities), IsConnectedFor(MarketDataAssetClass.Equities), limitation != null,
                limitation),
            new(MarketDataAssetClass.Options, optionsFeed, OptionsEntitlement(optionsFeed),
                StateFor(MarketDataAssetClass.Options), IsConnectedFor(MarketDataAssetClass.Options), optionsFeed != "opra",
                optionsFeed == "opra" ? IsConnectedFor(MarketDataAssetClass.Options) ? null : "Options stream is configured but not connected." :
                    "Indicative options data only. OPRA entitlement is not configured."),
            new(MarketDataAssetClass.Crypto, options.CryptoFeed, $"crypto-{options.CryptoFeed}", StateFor(MarketDataAssetClass.Crypto),
                IsConnectedFor(MarketDataAssetClass.Crypto), false, IsConnectedFor(MarketDataAssetClass.Crypto) ? null : "Crypto stream is configured separately and not connected."),
            new(MarketDataAssetClass.News, options.NewsFeed, "news-basic", StateFor(MarketDataAssetClass.News),
                IsConnectedFor(MarketDataAssetClass.News), true, IsConnectedFor(MarketDataAssetClass.News) ? null : "News stream is configured separately and not connected.")
        ];

        ProviderConnectionLifecycleState StateFor(MarketDataAssetClass assetClass) => assetClass == connectedAssetClass
            ? connection.LifecycleState
            : ProviderConnectionLifecycleState.NotConfigured;

        bool IsConnectedFor(MarketDataAssetClass assetClass) => assetClass == connectedAssetClass && connection.IsConnected;
    }

    private static string EquityEntitlement(string feed) => feed switch
    {
        "sip" => "sip",
        "delayed_sip" => "sip-delayed",
        "iex" => "iex",
        _ => feed
    };

    private static string OptionsEntitlement(string feed) => feed == "opra" ? "opra" : "indicative";
}
