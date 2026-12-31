using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Services;
using Meridian.Application.Composition.Startup;
using Meridian.Application.Subscriptions;
using Meridian.Contracts.Configuration;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.DataIntegration.Monitoring;
using Meridian.Infrastructure;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Failover;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Resilience;
using Meridian.Tests.TestHelpers;
using Meridian.Tests.Ui;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Application.Services;

[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed partial class StreamPresetTests : IDisposable
{
    private readonly Dictionary<string, string?> _previous = new();

    public StreamPresetTests()
    {
        foreach (var key in new[] { "ALPACA_KEY_ID", "ALPACA_SECRET_KEY", "ALPACA_FEED", "MDC_ALPACA_FEED",
            "APCA_API_KEY_ID", "APCA_API_SECRET_KEY", "ALPACA__KEYID", "ALPACA__SECRETKEY",
            "MDC_ALPACA_KEY_ID", "MDC_ALPACA_SECRET_KEY", "ALPACA_SANDBOX", "MDC_ALPACA_SANDBOX",
            "MDC_ALPACA_QUOTES", "POLYGON_API_KEY", "MDC_POLYGON_API_KEY", "POLYGON__APIKEY",
            "TIINGO_API_TOKEN", "TIINGO_TOKEN", "TIINGO__TOKEN", "MDC_TIINGO_TOKEN",
            "FINNHUB_API_KEY", "FINNHUB__APIKEY", "MDC_FINNHUB_API_KEY",
            "ALPHA_VANTAGE_API_KEY", "ALPHAVANTAGE_API_KEY", "ALPHAVANTAGE__APIKEY", "MDC_ALPHA_VANTAGE_API_KEY",
            "FRED_API_KEY", "FRED__APIKEY", "MDC_FRED_API_KEY",
            "NASDAQ_DATA_LINK_API_KEY", "NASDAQ__APIKEY", "NASDAQ_API_KEY", "MDC_NASDAQ_API_KEY", "QUANDL_API_KEY",
            "MDC_DATASOURCE", "MDC_SYMBOLS", "MDC_SYNTHETIC_MODE",
            "NYSE_API_KEY", "MDC_NYSE_API_KEY", "NYSE_API_SECRET" })
        {
            _previous[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, null);
        }
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", "fixture-key");
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", "fixture-value");
    }

    [Theory]
    [InlineData("template")]
    [InlineData("production")]
    [InlineData("daytrader")]
    [InlineData("command")]
    public async Task StockPresets_RequestTradesAndBestQuotes(string mode)
    {
        var generator = new ConfigTemplateGenerator();
        var config = mode switch
        {
            "template" => JsonSerializer.Deserialize<AppConfig>(generator.GenerateAlpaca().Json, AppConfigJsonOptions.Read)!,
            "production" => JsonSerializer.Deserialize<AppConfig>(generator.GenerateProduction().Json, AppConfigJsonOptions.Read)!,
            "command" => new AutoConfigurationService().ApplyPreset(ConfigPreset.DayTrader),
            _ => ConfigurationPresets.ApplyPreset("daytrader", new AppConfig())
        };
        config.DataSource.Should().Be(DataSourceKind.Alpaca);
        await VerifyLocalRequests(config, MarketDataAssetClass.Equities);
        config.Alpaca!.SubscribeQuotes.Should().BeTrue();
        config.Symbols.Should().OnlyContain(s => s.SubscribeDepth && s.SubscribeTrades && s.DepthLevels == 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CryptoPresets_SelectTheCryptoClientWithoutOverwritingTheStockFeed(bool command)
    {
        var initial = new AppConfig(Alpaca: new AlpacaOptions("fixture-key", "fixture-value", Feed: "delayed_sip", CryptoFeed: "us"));
        var config = command
            ? new AutoConfigurationService().ApplyPreset(ConfigPreset.Crypto, initial)
            : ConfigurationPresets.ApplyPreset("crypto", initial);
        config.Alpaca!.Feed.Should().Be("delayed_sip");
        config.Alpaca.CryptoFeed.Should().Be("us");
        config.Symbols.Should().OnlyContain(s => s.SecurityType == "CRYPTO" && s.InstrumentType == InstrumentType.Crypto);
        config.Symbols!.Where(s => s.SubscribeDepth).Should().HaveCount(2).And.OnlyContain(s => s.DepthLevels == 1);
        await VerifyLocalRequests(config, MarketDataAssetClass.Crypto);
    }

    [Fact]
    public void CryptoSelection_RequiresEverySymbolToDeclareTheAsset()
    {
        SymbolConfig pair = new("BTC/USD", SecurityType: "CRYPTO", InstrumentType: InstrumentType.Crypto);
        foreach (var symbols in new SymbolConfig[][] { [], [new("BTC/USD")], [pair, new("SPY")],
            [pair with { SecurityType = "OPT" }] })
            AlpacaCryptoMarketDataClient.RequestedBy(new AppConfig(Symbols: symbols)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssetChange_RequiresRestartBeforeRemovingAnyExistingRequests(bool crypto)
    {
        var stock = new SymbolConfig("SPY");
        var pair = new SymbolConfig("BTC/USD", SecurityType: "CRYPTO", InstrumentType: InstrumentType.Crypto);
        var initial = crypto ? pair : stock;
        var incompatible = crypto ? stock : pair;
        var config = new AppConfig(DataSource: DataSourceKind.Alpaca, Symbols: [initial],
            Alpaca: new AlpacaOptions("fixture-key", "fixture-value", SubscribeQuotes: true));
        var publisher = new TestMarketEventPublisher();
        var trades = new TradeDataCollector(publisher);
        await using var services = new ServiceCollection().AddSingleton<IMarketEventPublisher>(publisher)
            .AddSingleton(trades).AddSingleton(new QuoteCollector(publisher)).BuildServiceProvider();
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: services);
        await using var client = factory.CreateAlpacaStreamingClient();
        var subscriptions = new SubscriptionOrchestrator(new MarketDepthCollector(publisher), trades, client, "alpaca");
        await subscriptions.ApplyAsync(config);
        var before = subscriptions.TradeSubscriptions[initial.Symbol];
        var after = config with { Symbols = [incompatible] };
        await FluentActions.Awaiting(() => subscriptions.ApplyAsync(after)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*restart*");
        subscriptions.ActiveSubscriptionCount.Should().Be(2);
        subscriptions.TradeSubscriptions[initial.Symbol].Should().Be(before);
        client.SubscribeTrades(incompatible).Should().BeNegative();
        client.SubscribeMarketDepth(incompatible).Should().BeNegative();
        if (crypto)
        {
            client.SubscribeTrades(new SymbolConfig("ETH/USD")).Should().BeNegative();
            client.SubscribeTrades(pair with { Symbol = "SPY" }).Should().BeNegative();
        }
        var requests = ((AlpacaMarketDataClient)client).GetDesiredSubscriptions();
        requests["trades"].Should().Equal(initial.Symbol);
        requests["quotes"].Should().Equal(initial.Symbol);
        await subscriptions.ApplyAsync(config with { Symbols = [] });
        await FluentActions.Awaiting(() => subscriptions.ApplyAsync(after)).Should().ThrowAsync<InvalidOperationException>();
        subscriptions.ActiveSubscriptionCount.Should().Be(0);
    }

    [Theory]
    [InlineData(DataSourceKind.Alpaca, false)]
    [InlineData(DataSourceKind.Alpaca, true)]
    [InlineData(DataSourceKind.Polygon, false)]
    [InlineData(DataSourceKind.Polygon, true)]
    public async Task ChannelChanges_CannotRemoveCoverageForALocallyDisabledRequest(DataSourceKind kind, bool wrapped)
    {
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", "fixture-polygon-credentials");
        var initial = new AppConfig(DataSource: kind,
            Alpaca: new AlpacaOptions("fixture-key", "fixture-value", SubscribeQuotes: false),
            Polygon: new PolygonOptions(SubscribeQuotes: false), Symbols: [new SymbolConfig("SPY", SubscribeDepth: false)]);
        var publisher = new TestMarketEventPublisher();
        var trades = new TradeDataCollector(publisher);
        await using var services = new ServiceCollection().AddSingleton<IMarketEventPublisher>(publisher)
            .AddSingleton(trades).AddSingleton(new QuoteCollector(publisher)).BuildServiceProvider();
        var factory = new ProviderFactory(initial, new EnvironmentCredentialResolver(), services: services);
        await using IMarketDataClient upstream = kind == DataSourceKind.Polygon
            ? factory.CreatePolygonStreamingClient() : factory.CreateAlpacaStreamingClient();
        using var health = new ConnectionHealthMonitor();
        using var failover = new StreamingFailoverService(health);
        failover.RegisterProvider("primary");
        var providers = new Dictionary<string, IMarketDataClient> { ["primary"] = upstream };
        await using var wrapper = wrapped
            ? new FailoverAwareMarketDataClient(providers, failover, "test-rule", "primary") : null;
        var orchestrator = new SubscriptionOrchestrator(new MarketDepthCollector(publisher), trades, wrapper ?? upstream, "primary");
        await orchestrator.ApplyAsync(initial);
        var id = orchestrator.TradeSubscriptions["SPY"];
        var changedFeed = initial with
        {
            Symbols = [new SymbolConfig("AAPL", SubscribeDepth: false)],
            Alpaca = initial.Alpaca! with { Feed = "sip" },
            Polygon = initial.Polygon! with { UseDelayed = true }
        };
        await FluentActions.Awaiting(() => orchestrator.ApplyAsync(changedFeed)).Should()
            .ThrowAsync<InvalidOperationException>().WithMessage("*restart*");
        orchestrator.TradeSubscriptions["SPY"].Should().Be(id);
        await FluentActions.Awaiting(() => orchestrator.ApplyAsync(initial with
        { Symbols = [new SymbolConfig("QQQ", SubscribeTrades: false)] })).Should()
            .ThrowAsync<InvalidOperationException>();
        var next = initial with
        {
            Symbols = [new SymbolConfig("QQQ", SubscribeTrades: false)],
            Alpaca = initial.Alpaca! with { SubscribeQuotes = true },
            Polygon = initial.Polygon! with { SubscribeQuotes = true }
        };
        await FluentActions.Awaiting(() => orchestrator.ApplyAsync(next)).Should().ThrowAsync<InvalidOperationException>();
        orchestrator.TradeSubscriptions["SPY"].Should().Be(id);
        await orchestrator.ApplyAsync(initial with { Symbols = [new SymbolConfig("QQQ")] });
        orchestrator.TradeSubscriptions.Keys.Should().Equal("QQQ");
    }

    [Fact]
    public async Task PolygonCollector_CannotAcceptQuotesAsEvidenceOfRequestedAggregates()
    {
        var symbol = new SymbolConfig("SPY", SubscribeTrades: false, SubscribeDepth: true);
        var options = new PolygonOptions("fixture-polygon-credentials",
            SubscribeTrades: false, SubscribeQuotes: true, SubscribeAggregates: true);
        var config = new AppConfig(DataSource: DataSourceKind.Polygon, Polygon: options, Symbols: [symbol]);
        FluentActions.Invoking(() => SharedStartupHelpers.EnsureDefaultSymbols(config)).Should()
            .Throw<Meridian.Core.Exceptions.ConfigurationException>().WithMessage("*aggregate*");

        var publisher = new TestMarketEventPublisher();
        var trades = new TradeDataCollector(publisher);
        await using var client = new PolygonMarketDataClient(publisher, trades, new QuoteCollector(publisher), options);
        var collector = new SubscriptionOrchestrator(new MarketDepthCollector(publisher), trades, client, "polygon");
        await FluentActions.Awaiting(() => collector.ApplyAsync(config)).Should().ThrowAsync<InvalidOperationException>();
        collector.ActiveSubscriptionCount.Should().Be(0);

        // A direct caller can request bars independently of the collector's trade subscription.
        client.SubscribeAggregates(symbol).Should().BePositive();
        client.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeFalse();
    }

    [Theory]
    [InlineData("forex", true, false)]
    [InlineData("crypto", true, true)]
    [InlineData("options", true, true)]
    [InlineData("stocks", false, false)]
    public void PolygonWithoutSuitableStockChannels_NeverAddsAnImplicitStock(string feed, bool trades, bool quotes)
    {
        var initial = new AppConfig(DataSource: DataSourceKind.Polygon,
            Polygon: new PolygonOptions(Feed: feed, SubscribeTrades: trades, SubscribeQuotes: quotes, SubscribeAggregates: true));
        var result = new AutoConfigurationService().AutoConfigure(initial);
        result.Config.Symbols.Should().BeNullOrEmpty();
        result.Success.Should().BeFalse();
        result.Warnings.Should().Contain(w => w.Contains("Polygon"));
        FluentActions.Invoking(() => SharedStartupHelpers.EnsureDefaultSymbols(initial)).Should()
            .Throw<Meridian.Core.Exceptions.ConfigurationException>().WithMessage("*Polygon*");
    }

    [Fact]
    public void CommandPreset_KeepsExplicitlyConfiguredAlpacaWhenEnvironmentIsEmpty()
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", null);
        var initial = new AppConfig(DataSource: DataSourceKind.Alpaca,
            Alpaca: new AlpacaOptions("fixture-key", "fixture-value", Feed: "delayed_sip"));
        var config = new AutoConfigurationService().ApplyPreset(ConfigPreset.DayTrader, initial);
        config.DataSource.Should().Be(DataSourceKind.Alpaca);
        config.Alpaca.Should().Be(initial.Alpaca! with { SubscribeQuotes = true });
        config.Symbols.Should().OnlyContain(s => s.SubscribeDepth && s.DepthLevels == 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PolygonDefaultSymbol_RequestsOnlyEnabledChannels(bool quotes)
    {
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", "fixture-polygon-credentials");
        var initial = new AppConfig(DataSource: DataSourceKind.Polygon,
            Polygon: new PolygonOptions(UseDelayed: true, SubscribeTrades: !quotes, SubscribeQuotes: quotes));
        var config = new AutoConfigurationService().AutoConfigure(initial).Config;
        var symbol = config.Symbols.Should().ContainSingle().Which;
        SharedStartupHelpers.EnsureDefaultSymbols(initial).Symbols.Should().BeEquivalentTo(config.Symbols);
        symbol.SubscribeDepth.Should().Be(quotes);
        symbol.SubscribeTrades.Should().Be(!quotes);
        var publisher = new TestMarketEventPublisher();
        var book = new MarketDepthCollector(publisher);
        var collector = new TradeDataCollector(publisher);
        await using var services = new ServiceCollection().AddSingleton<IMarketEventPublisher>(publisher)
            .AddSingleton(collector).AddSingleton(new QuoteCollector(publisher)).BuildServiceProvider();
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: services);
        await using var client = factory.CreatePolygonStreamingClient();
        client.IsEnabled.Should().BeTrue();
        var subscriptions = new SubscriptionOrchestrator(book, collector, client, "polygon");
        await subscriptions.ApplyAsync(config);
        subscriptions.ActiveSubscriptionCount.Should().Be(1);
        subscriptions.DepthSubscriptions.ContainsKey(symbol.Symbol).Should().Be(quotes);
        subscriptions.TradeSubscriptions.ContainsKey(symbol.Symbol).Should().Be(!quotes);
        client.ProviderCapabilities.SupportsMarketDepth.Should().BeFalse();
        book.IsSubscribed(symbol.Symbol).Should().BeFalse();
        client.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeFalse();
    }

    [Fact]
    public void DayTraderDescription_DoesNotOfferAnAlpacaOrderBook()
    {
        var day = AutoConfigurationService.GetPresetDescriptions().Single(p => p.Preset == ConfigPreset.DayTrader);
        foreach (var text in new[] { day.Description, string.Join(" ", day.KeySettings), ConfigurationPresets.PresetDescriptions["daytrader"] })
            text.Should().ContainEquivalentOf("quote").And.NotContainEquivalentOf("L2").And.NotContainEquivalentOf("10 depth");
    }

    [Theory]
    [InlineData(null, "iex")]
    [InlineData("delayed_sip", "delayed_sip")]
    [InlineData("sip", "sip")]
    public async Task FirstTimeConfiguration_CredentialsDoNotProveSipAccess(string? selected, string expected)
    {
        Environment.SetEnvironmentVariable("MDC_ALPACA_FEED", selected);
        var config = new AutoConfigurationService().GenerateFirstTimeConfig(
            new(UseCase.RealTimeTrading, EnableBackfill: false), ibGatewayAvailable: false);
        config.DataSource.Should().Be(DataSourceKind.Alpaca);
        config.Alpaca!.Feed.Should().Be(expected);
        await VerifyLocalRequests(config, MarketDataAssetClass.Equities);
    }

    [Theory]
    [InlineData(SymbolPreset.USMajorIndices, "stocks", "POLYGON_API_KEY")]
    [InlineData(SymbolPreset.Crypto, "crypto", "POLYGON_API_KEY")]
    [InlineData(SymbolPreset.USMajorIndices, "stocks", "MDC_POLYGON_API_KEY")]
    [InlineData(SymbolPreset.Crypto, "crypto", "POLYGON__APIKEY")]
    public async Task FirstTimePolygon_QuotesAndTradeRequestsFollowTheChosenAsset(SymbolPreset preset, string feed, string variable)
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable(variable, "fixture-polygon-credentials");
        var config = new AutoConfigurationService().GenerateFirstTimeConfig(
            new(UseCase.RealTimeTrading, preset, EnableBackfill: false), ibGatewayAvailable: false);
        config.DataSource.Should().Be(DataSourceKind.Polygon);
        config.Polygon!.Feed.Should().Be(feed);
        config.Polygon.ApiKey.Should().BeNull("runtime credential resolution already reads the provider key");
        config.Polygon.SubscribeQuotes.Should().BeTrue();
        var publisher = new TestMarketEventPublisher();
        var collector = new TradeDataCollector(publisher);
        await using var services = new ServiceCollection().AddSingleton<IMarketEventPublisher>(publisher)
            .AddSingleton(collector).AddSingleton(new QuoteCollector(publisher)).BuildServiceProvider();
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: services);
        await using var client = factory.CreatePolygonStreamingClient();
        client.IsEnabled.Should().BeTrue();
        var subscriptions = new SubscriptionOrchestrator(new MarketDepthCollector(publisher), collector, client, "polygon");
        await subscriptions.ApplyAsync(config);
        subscriptions.DepthSubscriptions.Keys.Should().BeEquivalentTo(config.Symbols!.Where(s => s.SubscribeDepth).Select(s => s.Symbol));
        subscriptions.TradeSubscriptions.Keys.Should().BeEquivalentTo(config.Symbols!.Select(s => s.Symbol));
    }

    [Fact]
    public async Task FirstTimeCrypto_UsesTypedPairsAndRetainsSeparateFeedChoices()
    {
        var config = new AutoConfigurationService().GenerateFirstTimeConfig(
            new(UseCase.RealTimeTrading, SymbolPreset.Crypto), ibGatewayAvailable: true);
        config.DataSource.Should().Be(DataSourceKind.Alpaca);
        config.Alpaca!.Feed.Should().Be("iex");
        config.Alpaca.CryptoFeed.Should().Be("us");
        await VerifyLocalRequests(config, MarketDataAssetClass.Crypto);
    }

    [Fact]
    public void AutoConfiguration_CannotReplaceAnUnavailableGatewayWithItself()
    {
        var service = new AutoConfigurationService();
        var initial = new AppConfig(DataSource: DataSourceKind.IB, IB: new IBOptions());
        var available = service.AutoConfigure(initial, ibGatewayAvailable: true);
        available.Config.DataSource.Should().Be(DataSourceKind.IB);
        var fallback = service.AutoConfigure(initial, ibGatewayAvailable: false);
        fallback.Config.DataSource.Should().Be(DataSourceKind.Alpaca);
        fallback.Config.Alpaca!.Feed.Should().Be("iex");
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        Environment.SetEnvironmentVariable("POLYGON_API_KEY", "fixture-polygon-credentials");
        var polygon = service.AutoConfigure(initial, ibGatewayAvailable: false);
        polygon.Config.DataSource.Should().Be(DataSourceKind.Polygon);
        polygon.Config.Symbols.Should().ContainSingle().Which.SubscribeDepth.Should().BeFalse();
    }

    [Fact]
    public void DayTraderWithNoAlpacaCredentials_ProvidesValidGatewayOptions()
    {
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", null);
        var config = new AutoConfigurationService().ApplyPreset(ConfigPreset.DayTrader);
        config.DataSource.Should().Be(DataSourceKind.IB);
        new AppConfigValidator().Validate(config).Errors.Should().BeEmpty();
    }

    private static async Task VerifyLocalRequests(AppConfig config, MarketDataAssetClass asset)
    {
        var publisher = new TestMarketEventPublisher();
        var quotes = new QuoteCollector(publisher);
        var trades = new TradeDataCollector(publisher, quotes);
        await using var services = new ServiceCollection()
            .AddSingleton<IMarketEventPublisher>(publisher).AddSingleton(trades).AddSingleton(quotes)
            .BuildServiceProvider();
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: services);
        await using var client = factory.CreateAlpacaStreamingClient();
        var alpaca = client.Should().BeAssignableTo<AlpacaMarketDataClient>().Subject;
        alpaca.AssetClass.Should().Be(asset);
        alpaca.IsEnabled.Should().BeTrue();
        var book = new MarketDepthCollector(publisher);
        var subscriptions = new SubscriptionOrchestrator(book, trades, client, "alpaca");
        await subscriptions.ApplyAsync(config);
        var expected = config.Symbols!.Where(s => s.SubscribeDepth).Select(s => s.Symbol).ToArray();
        expected.Should().NotBeEmpty();
        subscriptions.DepthSubscriptions.Keys.Should().BeEquivalentTo(expected);
        subscriptions.DepthSubscriptions.Values.Should().OnlyContain(id => id > 0);
        book.GetSubscribedSymbols().Should().BeEmpty("a best quote has no depth book");
        var requests = alpaca.GetDesiredSubscriptions();
        requests["quotes"].Should().BeEquivalentTo(expected);
        requests["trades"].Should().BeEquivalentTo(config.Symbols!.Select(s => s.Symbol));
        alpaca.ProviderCapabilities.SupportsMarketDepth.Should().BeFalse();
        alpaca.ProviderCapabilities.DeclaredMarketDataCapabilities.Should()
            .Contain(p => p.Capability == MarketDataCapabilityKind.Level1Snapshot);
        alpaca.GetConnectionDiagnosticsSnapshot().IsConnected.Should().BeFalse();
    }

    public void Dispose()
    {
        foreach (var (key, value) in _previous)
            Environment.SetEnvironmentVariable(key, value);
    }
}
