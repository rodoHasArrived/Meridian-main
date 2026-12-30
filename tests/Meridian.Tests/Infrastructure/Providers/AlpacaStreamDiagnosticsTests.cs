using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Resilience;
using Meridian.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed class AlpacaStreamDiagnosticsTests
{
    private sealed class StockStream(TestMarketEventPublisher publisher, AlpacaOptions options)
        : AlpacaMarketDataClient(new TradeDataCollector(publisher), new QuoteCollector(publisher), options)
    {
        public Uri Endpoint => BuildWebSocketUri();
    }

    [Theory]
    [InlineData("true", false, true)]
    [InlineData("false", true, false)]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    public async Task EquityBarRequests_UseTheSameSettingsInModuleAndFactory(
        string? moduleSetting, bool rootSetting, bool expected)
    {
        var overrides = new Dictionary<string, string?>();
        if (moduleSetting != null)
        {
            overrides["feed"] = "iex";
            overrides["useSandbox"] = "false";
            overrides["subscribeQuotes"] = "false";
            overrides["subscribeBars"] = moduleSetting;
        }
        var context = ProviderModuleContext.FromCredentials(new Dictionary<string, string?>
        {
            ["keyId"] = "fixture-id",
            ["secretKey"] = "fixture-secret"
        }) with
        {
            Settings = overrides
        };
        var config = new AppConfig(Alpaca: new AlpacaOptions(Feed: "delayed_sip", UseSandbox: true, SubscribeQuotes: true)
        {
            SubscribeBars = rootSetting
        });
        var publisher = new TestMarketEventPublisher();
        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddSingleton(new TradeDataCollector(publisher));
        services.AddSingleton(new QuoteCollector(publisher));
        var module = new AlpacaProviderModule();
        module.Configure(context);
        module.Register(services, new DataSourceRegistry());
        await using var provider = services.BuildServiceProvider();
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: provider,
            moduleContexts: new Dictionary<string, ProviderModuleContext> { ["alpaca"] = context });
        await using var fromFactory = (AlpacaMarketDataClient)factory.CreateAlpacaStreamingClient();
        foreach (var client in new[] { fromFactory, provider.GetRequiredService<AlpacaMarketDataClient>() })
        {
            client.EquityEndpoint.AbsoluteUri.Should().Be(moduleSetting == null
                ? "wss://stream.data.sandbox.alpaca.markets/v2/delayed_sip"
                : "wss://stream.data.alpaca.markets/v2/iex");
            (client.SubscribeMarketDepth(new("SPY")) > 0).Should().Be(moduleSetting == null);
            client.SubscribeTrades(new("SPY")).Should().BePositive();
            var channels = client.GetDesiredSubscriptions();
            channels["trades"].Should().BeEquivalentTo("SPY");
            foreach (var channel in new[] { "bars", "updatedBars", "dailyBars" })
            {
                channels.ContainsKey(channel).Should().Be(expected);
                if (expected)
                    channels[channel].Should().BeEquivalentTo("SPY");
            }
        }
    }

    [Fact]
    public async Task NewsStream_MustNotReportTheEquityFeedOrClaimAnUnacknowledgedSubscription()
    {
        var publisher = new TestMarketEventPublisher();
        var options = new AlpacaOptions("fixture-id", "fixture-secret", Feed: "sip", NewsFeed: "basic");
        await using var news = new AlpacaNewsMarketDataClient(new TradeDataCollector(publisher),
            new QuoteCollector(publisher), options, new AlpacaNewsEventBuffer());
        news.SubscribeNews(new("SPY")).Should().BePositive();
        news.GetConnectionDiagnosticsSnapshot().ActiveSubscriptions.Should().Be(0);
        AlpacaStreamProfiles.FeedFor(options, news.AssetClass).Should().Be("basic");
    }

    [Theory]
    [InlineData("iex", "v2/iex", false)]
    [InlineData("sip", "v2/sip", false)]
    [InlineData("delayed_sip", "v2/delayed_sip", false)]
    [InlineData("boats", "v1beta1/boats", false)]
    [InlineData("overnight", "v1beta1/overnight", false)]
    [InlineData("overnight", "v1beta1/overnight", true)]
    [InlineData("boats", "v1beta1/boats", true)]
    public async Task StockFeed_UsesItsDocumentedEndpointWithoutClaimingAccess(string feed, string path, bool sandbox)
    {
        var options = new AlpacaOptions("fixture-id-123", "fixture-secret-123", feed, sandbox);
        await using var client = new StockStream(new TestMarketEventPublisher(), options);
        var host = sandbox ? "stream.data.sandbox.alpaca.markets" : "stream.data.alpaca.markets";
        client.Endpoint.Should().Be(new Uri($"wss://{host}/{path}"));
        client.IsSubscriptionAvailable.Should().BeTrue();
        var stream = client.GetConnectionDiagnosticsSnapshot().Streams!
            .Single(s => s.AssetClass == MarketDataAssetClass.Equities);
        stream.Feed.Should().Be(feed);
        stream.IsConnected.Should().BeFalse();
        stream.IsDegraded.Should().Be(feed != "sip");
        var errors = new AlpacaOptionsValidator().Validate(options).Errors;
        errors.Should().NotContain(e => e.PropertyName == nameof(AlpacaOptions.Feed));
    }

    [Theory]
    [InlineData("otc")]
    [InlineData("test")]
    [InlineData("none")]
    [InlineData("")]
    [InlineData("iex?unexpected=1")]
    [InlineData("../sip")]
    public async Task UnsupportedStockFeed_CannotBeSubscribedOrInterpolatedIntoTheEndpoint(string feed)
    {
        var options = new AlpacaOptions("fixture-id-123", "fixture-secret-123", feed);
        await using var client = new StockStream(new TestMarketEventPublisher(), options);
        new AlpacaOptionsValidator().Validate(options).Errors.Should().Contain(e => e.PropertyName == "Feed");
        client.IsSubscriptionAvailable.Should().BeFalse();
        client.SubscribeTrades(new("SPY")).Should().Be(-1);
        var endpoint = () => client.Endpoint;
        endpoint.Should().Throw<ConfigurationException>();
    }

    [Fact]
    public void OtcHistoricalAccess_RemainsIndependentOfStockStreamRouting()
    {
        using var provider = new AlpacaHistoricalDataProvider("fixture-id-123", "fixture-secret-123", "otc");
        provider.HistoricalFeed.Should().Be("otc");
    }

    [Theory]
    [InlineData("delayed_sip", null, "delayed_sip", false)]
    [InlineData("delayed_sip", "priorityOnly", "delayed_sip", false)]
    [InlineData("overnight", "priorityOnly", "overnight", false)]
    [InlineData("delayed_sip", "iex", "iex", true)]
    [InlineData("overnight", null, "overnight", false)]
    [InlineData("delayed_sip", "sip", "sip", true)]
    [InlineData("overnight", "boats", "boats", true)]
    [InlineData("iex", "sip", "iex", true)]
    public async Task ModuleAndFactory_ResolveTheSameHistoricalFeedWithoutChangingTheSocket(
        string streamFeed, string? historicalFeed, string expected, bool supported)
    {
        var context = ProviderModuleContext.FromCredentials(new Dictionary<string, string?>
        {
            ["keyId"] = "fixture-key-id",
            ["secretKey"] = "fixture-secret"
        }) with
        { Settings = new Dictionary<string, string?> { ["feed"] = streamFeed } };
        var history = historicalFeed switch
        {
            null => null,
            "priorityOnly" => new AlpacaBackfillConfig(Priority: 2),
            _ => new AlpacaBackfillConfig(Feed: historicalFeed)
        };
        var config = new AppConfig(Backfill: new BackfillConfig(Providers: new BackfillProvidersConfig(Alpaca: history)));
        var module = new AlpacaProviderModule();
        module.Configure(context);
        var services = new ServiceCollection();
        var publisher = new TestMarketEventPublisher();
        services.AddSingleton(config);
        services.AddSingleton(new TradeDataCollector(publisher));
        services.AddSingleton(new QuoteCollector(publisher));
        module.Register(services, new DataSourceRegistry());
        await using var provider = services.BuildServiceProvider();
        var factory = new ProviderFactory(config, new EnvironmentCredentialResolver(), services: provider,
            moduleContexts: new Dictionary<string, ProviderModuleContext> { ["alpaca"] = context });
        using var fromFactory = (AlpacaHistoricalDataProvider)factory.CreateAlpacaBackfillProvider(history)!;
        foreach (var client in new[] { fromFactory, provider.GetRequiredService<AlpacaHistoricalDataProvider>() })
        {
            client.HistoricalFeed.Should().Be(expected);
            client.Capabilities.Trades.Should().Be(supported);
        }
        var socket = provider.GetRequiredService<AlpacaMarketDataClient>();
        socket.EquityEndpoint.AbsolutePath.Should().EndWith("/" + streamFeed);
    }

    [Fact]
    public void ConnectionDiagnostics_ReportsEachAssetClassAndItsEntitlement()
    {
        var publisher = new TestMarketEventPublisher();
        var client = new AlpacaMarketDataClient(
            new TradeDataCollector(publisher),
            new QuoteCollector(publisher),
            new AlpacaOptions("key", "secret", Feed: "iex", OptionsFeed: "indicative"));

        var streams = client.GetConnectionDiagnosticsSnapshot().Streams;

        streams.Should().NotBeNull();
        streams!.Should().ContainSingle(stream =>
            stream.AssetClass == MarketDataAssetClass.Equities &&
            stream.Feed == "iex" &&
            stream.Entitlement == "iex" &&
            stream.IsDegraded);
        streams.Should().ContainSingle(stream =>
            stream.AssetClass == MarketDataAssetClass.Options &&
            stream.Feed == "indicative" &&
            stream.Entitlement == "indicative" &&
            stream.IsDegraded);
        streams.Should().ContainSingle(stream => stream.AssetClass == MarketDataAssetClass.Crypto);
        streams.Should().ContainSingle(stream => stream.AssetClass == MarketDataAssetClass.News);
    }

    [Fact]
    public void ConnectionDiagnostics_SipAndOpraDoNotClaimIndicativeDegradation()
    {
        var publisher = new TestMarketEventPublisher();
        var client = new AlpacaMarketDataClient(
            new TradeDataCollector(publisher),
            new QuoteCollector(publisher),
            new AlpacaOptions("key", "secret", Feed: "sip", OptionsFeed: "opra"));

        var streams = client.GetConnectionDiagnosticsSnapshot().Streams!;

        var equities = streams.Single(stream => stream.AssetClass == MarketDataAssetClass.Equities);
        equities.IsDegraded.Should().BeFalse();
        equities.Entitlement.Should().Be("sip");

        var options = streams.Single(stream => stream.AssetClass == MarketDataAssetClass.Options);
        options.IsDegraded.Should().BeFalse();
        options.Entitlement.Should().Be("opra");
    }
}
