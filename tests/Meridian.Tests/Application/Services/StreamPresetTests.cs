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
public sealed class StreamPresetTests : IDisposable
{
    private readonly Dictionary<string, string?> _previous = new();

    public StreamPresetTests()
    {
        foreach (var key in new[] { "ALPACA_KEY_ID", "ALPACA_SECRET_KEY", "ALPACA_FEED", "MDC_ALPACA_FEED",
            "MDC_ALPACA_KEY_ID", "MDC_ALPACA_SECRET_KEY", "ALPACA_SANDBOX", "MDC_ALPACA_SANDBOX",
            "MDC_ALPACA_QUOTES", "POLYGON_API_KEY", "MDC_POLYGON_API_KEY", "POLYGON__APIKEY",
            "NYSE_API_KEY", "MDC_NYSE_API_KEY", "NYSE_API_SECRET" })
        {
            _previous[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, null);
        }
        Environment.SetEnvironmentVariable("ALPACA_KEY_ID", "fixture-key");
        Environment.SetEnvironmentVariable("ALPACA_SECRET_KEY", "fixture-value");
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
