using FluentAssertions;
using Meridian.Application.Subscriptions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.Domain.Collectors;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    private PolygonMarketDataClient AssetClient(string feed, bool delayed = false) =>
        new(_publisher, _trades, _quotes, new PolygonOptions(Feed: feed, UseDelayed: delayed,
            SubscribeQuotes: true, SubscribeAggregates: true));

    [Theory]
    [InlineData(13, "U")]
    [InlineData(29, "R")]
    [InlineData(30, "L")]
    [InlineData(33, "Z")]
    [InlineData(0, "@")]
    public async Task StockConditions_PreserveSettlementAndReportModifiersWithoutAssigningASeller(int condition, string modifier)
    {
        await using var polygon = Polygon();
        polygon.SubscribeTrades(new("SYN"));
        polygon.SubscribeMarketDepth(new("SYN"));
        polygon.ProcessTestMessage($$"""
            [{"ev":"Q","sym":"SYN","bp":24.90,"bs":100,"ap":25,"as":100,"t":1796653800000},
             {"ev":"T","sym":"SYN","p":25,"s":80,"t":1796653800100,"i":"42","c":[{{condition}}]}]
            """);
        await using var alpaca = new AlpacaFrameClient(_trades, _quotes);
        await alpaca.FrameAsync(
            """{"T":"q","S":"SYN","bp":24.90,"bs":1,"ap":25,"as":1,"t":"2026-12-07T14:30:00Z"}""",
            $$"""{"T":"t","S":"SYN","i":42,"p":25,"s":80,"x":"V","c":["{{modifier}}"],"t":"2026-12-07T14:30:00.100Z"}""");
        var trades = _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().ToArray();
        trades.Should().HaveCount(2);
        trades[0].RawConditions.Should().Equal(condition.ToString(System.Globalization.CultureInfo.InvariantCulture));
        trades[1].RawConditions.Should().Equal(modifier);
        var expected = condition == 0 ? AggressorSide.Buy : AggressorSide.Unknown;
        trades.Should().OnlyContain(t => t.Aggressor == expected);
    }

    [Theory]
    [InlineData(31, 80, 25)]
    [InlineData(32, 80, 25)]
    [InlineData(0, 10, 25)] // The quote arrived after the execution.
    [InlineData(0, 120, 25)] // Inconsistent participant and SIP clocks.
    [InlineData(0, 80, 24)] // Locked market.
    public async Task Polygon_DoesNotInferDirectionFromAnInapplicableBook(int code, int participantMs, int ask)
    {
        await using var client = Polygon();
        client.SubscribeTrades(new("SYN"));
        client.SubscribeMarketDepth(new("SYN"));
        client.ProcessTestMessage($$"""
            [{"ev":"Q","sym":"SYN","bp":24,"bs":100,"ap":{{ask}},"as":100,"t":1796653800050},
             {"ev":"T","sym":"SYN","p":24,"s":80,"t":1796653800100,"pt":{{1796653800000L + participantMs}},"i":"42","c":[{{code}}]}]
            """);
        var payloads = _publisher.PublishedEvents.Select(e => e.Payload).ToArray();
        payloads.OfType<BboQuotePayload>().Should().ContainSingle();
        payloads.OfType<Trade>().Should().ContainSingle().Which.Aggressor.Should().Be(AggressorSide.Unknown);
    }

    [Fact]
    public async Task Crypto_LatePrintsStayOnTheTapeWithoutRewindingTheActiveSession()
    {
        await using var client = AssetClient("crypto");
        client.SubscribeTrades(new("SYN/USD")).Should().BePositive();
        var midnight = new DateTimeOffset(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        void Print(int id, int seconds, int price, int size) =>
            client.ProcessTestMessage($$"""
                [{"ev":"XT","pair":"SYN-USD","p":{{price}},"s":{{size}},"i":{{id}},"x":{{id}},
                  "t":{{midnight.AddSeconds(seconds).ToUnixTimeMilliseconds()}}}]
                """);
        Print(1, 8, 25, 1);
        Print(2, -1, 10, 999);
        _trades.GetRecentTrades("SYN/USD").Should().ContainSingle().Which.Price.Should().Be(25);
        Print(3, 1, 15, 2);
        var stats = _stats.TryGet("SYN/USD")!;
        stats.SessionDate.Should().Be(new DateOnly(2026, 12, 8));
        stats.Open.Should().Be(15);
        stats.Last.Should().Be(25);
        stats.Volume.Should().Be(3);
        stats.FirstTradeAt.Should().Be(midnight.AddSeconds(1));
        stats.LastTradeAt.Should().Be(midnight.AddSeconds(8));
        _trades.GetRecentTrades("SYN/USD").Select(t => t.Price).Should().Equal(25m, 15m);
        Print(4, 12, 35, 3);
        var events = _publisher.PublishedEvents.Select(e => e.Payload).ToArray();
        events.OfType<Trade>().Select(t => t.Price).Should().Equal(25m, 10m, 15m, 35m);
        var flows = events.OfType<OrderFlowStatistics>().ToArray();
        flows.Select(f => f.Timestamp).Should().Equal(midnight.AddSeconds(8), midnight.AddSeconds(8), midnight.AddSeconds(12));
        flows.Select(f => f.UnknownVolume).Should().Equal(1m, 3m, 4m);
        flows[^1].VWAP.Should().Be(32.5m);
        _stats.TryGet("SYN/USD")!.Volume.Should().Be(6);
    }

    [Fact]
    public void RecentPrints_LateInsertionKeepsOnlyTheNewestTwoHundredAfterWraparound()
    {
        void Print(int ms, int price) => _trades.OnTrade(new(Time.AddMilliseconds(ms), "SYN", price,
            1, AggressorSide.Unknown, 0, Source: "POLYGON"));
        for (var i = 1; i <= 205; i++)
            Print(2 * i, i);
        Print(1, 999);
        Print(399, 299);
        Print(400, 300);
        var prints = _trades.GetRecentTrades("SYN", 205);
        prints.Should().HaveCount(200);
        prints.Take(9).Select(t => t.Price).Should().Equal(205m, 204m, 203m, 202m, 201m, 300m, 200m, 299m, 199m);
        prints.Select(t => t.Timestamp).Should().BeInDescendingOrder();
        prints[^1].Price.Should().Be(8);
    }

    [Fact]
    public async Task ChannelDescriptionsDoNotAdvertiseDisabledProducts()
    {
        await using var fx = new PolygonMarketDataClient(_publisher, _trades, _quotes,
            new PolygonOptions(Feed: "forex"));
        fx.ProviderCapabilities.SupportsStreaming.Should().BeFalse();
        fx.ProviderCapabilities.MarketDataCapabilities.Should().BeEmpty();
        await using var equities = Polygon();
        equities.ProviderCapabilities.SupportsRealtimeQuotes.Should().BeTrue();
        await using var trades = new AlpacaMarketDataClient(_trades, _quotes, new AlpacaOptions("fixture", "fixture"));
        trades.ProviderCapabilities.SupportsRealtimeTrades.Should().BeTrue();
        trades.ProviderCapabilities.SupportsRealtimeQuotes.Should().BeFalse();
        trades.ProviderCapabilities.MarketDataCapabilities.Should().NotContain(p =>
            p.Capability == MarketDataCapabilityKind.Level1Snapshot || p.Capability == MarketDataCapabilityKind.Bars);
    }

    [Fact]
    public async Task OptionQuoteRequestsReachBothAssetAdaptersAndCanBeRemovedWithoutLosingTrades()
    {
        await using var polygon = AssetClient("options");
        await using var alpaca = new AlpacaOptionsMarketDataClient(_trades, _quotes,
            new AlpacaOptions("fixture", "fixture", OptionsFeed: "opra", SubscribeQuotes: true));
        const string symbol = "SYN261218C00025000";
        var contract = new SymbolConfig(symbol, SecurityType: "OPT", InstrumentType: InstrumentType.EquityOption);
        foreach (var client in new Meridian.Infrastructure.IMarketDataClient[] { polygon, alpaca })
        {
            var host = new SubscriptionOrchestrator(new MarketDepthCollector(_publisher), _trades, client, client.ProviderId);
            await host.ApplyAsync(new AppConfig(Symbols: [contract]));
            host.OptionSubscriptions.Should().ContainKey(symbol);
            host.DepthSubscriptions.Should().ContainKey(symbol);
            host.TradeSubscriptions.Should().BeEmpty();
            if (client == polygon)
                polygon.SubscribedQuoteSymbols.Should().Equal(symbol);
            else
                alpaca.GetDesiredSubscriptions()["quotes"].Should().Contain(symbol);
            await host.ApplyAsync(new AppConfig(Symbols: [contract with { SubscribeDepth = false }]));
            host.OptionSubscriptions.Should().ContainKey(symbol);
            host.DepthSubscriptions.Should().BeEmpty();
            await host.ApplyAsync(new AppConfig(Symbols: [contract with { SubscribeTrades = false }]));
            host.OptionSubscriptions.Should().BeEmpty();
            host.DepthSubscriptions.Should().ContainKey(symbol);
            await host.ApplyAsync(new AppConfig(Symbols: []));
            host.ActiveSubscriptionCount.Should().Be(0);
        }
        polygon.SubscriptionCount.Should().Be(0);
        alpaca.GetDesiredSubscriptions().Should().BeEmpty();
    }

    [Fact]
    public async Task ForexHost_RequiresBothBarAcknowledgmentsForTheQuoteRequestAndHonorsExplicitReferences()
    {
        await using var fx = AssetClient("forex");
        var host = new SubscriptionOrchestrator(new MarketDepthCollector(_publisher), _trades, fx, fx.ProviderId);
        var pair = new SymbolConfig("EUR/USD", SubscribeTrades: false, InstrumentType: InstrumentType.Forex);
        await host.ApplyAsync(new AppConfig(Symbols: [pair]));
        fx.SubscribedAggregateSymbols.Should().Equal(pair.Symbol);
        var id = host.DepthSubscriptions[pair.Symbol];
        var ack = fx.SubscriptionAcknowledgments;
        ack.Begin();
        ack.Request("C.EUR-USD,CAS.EUR-USD,CA.EUR-USD");
        ack.Confirm("C.EUR-USD,CA.EUR-USD");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var pending = fx.WaitForSubscriptionsAsync([id], timeout.Token);
        pending.IsCompleted.Should().BeFalse();
        ack.Confirm("CAS.EUR-USD");
        (await pending).Feed.Should().Be("forex:live");
        var explicitBars = fx.SubscribeAggregates(pair);
        await host.ApplyAsync(new AppConfig(Symbols: []));
        fx.SubscribedAggregateSymbols.Should().Equal(pair.Symbol);
        fx.UnsubscribeAggregates(explicitBars);
        fx.SubscribedAggregateSymbols.Should().BeEmpty();
    }

    [Fact]
    public async Task DuplicateFinancialFieldsCannotReassignASymbolOrDiscardTheNextPublication()
    {
        await using var client = AssetClient("crypto");
        client.SubscribeTrades(new("SYN/USD"));
        client.SubscriptionAcknowledgments.Begin();
        client.SubscriptionAcknowledgments.Request("XT.SYN-USD");
        client.ProcessTestMessage("""
            [{"ev":"status","status":"success","message":"subscribed to: XT.SYN-USD"},
             {"ev":"XT","pair":"OTHER-USD","pair":"SYN-USD","p":25,"s":2,"t":1796653801000,"i":10},
             {"ev":"XT","pair":"SYN-USD","p":25,"s":9,"s":1,"t":1796653801000,"i":11},
             {"ev":"XT","pair":"SYN-USD","p":25,"s":0.25,"t":1796653801000,"i":12}]
            """);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(2);
        _stats.TryGet("SYN/USD")!.Volume.Should().Be(0.25m);
        await using var alpaca = new AlpacaFrameClient(_trades, _quotes);
        await alpaca.FrameAsync(Original.Replace("\"s\":1000", "\"s\":500,\"s\":1"), Original);
        alpaca.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
        _stats.TryGet("PREF")!.Volume.Should().Be(1000);
    }

    [Theory]
    [InlineData("crypto", true)]
    [InlineData("forex", true)]
    [InlineData("stocks?token=invalid", false)]
    [InlineData("../options", false)]
    [InlineData("unsupported", false)]
    public async Task Polygon_DoesNotRequestUnsupportedRoutes(string feed, bool delayed)
    {
        await using var client = AssetClient(feed, delayed);
        var uri = () => PolygonEndpoints.WssUri(feed, delayed);
        uri.Should().Throw<ConfigurationException>();
        client.ProviderCapabilities.SupportsStreaming.Should().BeFalse();
        client.SubscribeTrades(new("SYN/USD")).Should().Be(-1);
        client.SubscribeMarketDepth(new("SYN/USD")).Should().Be(-1);
        client.SubscribeAggregates(new("SYN/USD")).Should().Be(-1);
        client.SubscriptionCount.Should().Be(0);
    }

    [Theory]
    [InlineData("stocks", "SYN,Q.OTHER")]
    [InlineData("stocks", "O:SYN261218C00025000")]
    [InlineData("stocks", "SYN261218C00025000")]
    [InlineData("stocks", "*")]
    [InlineData("crypto", "SYN/US/D")]
    [InlineData("crypto", "SYN-USD,XT.BTC-USD")]
    [InlineData("forex", "EUR")]
    [InlineData("options", "O:SYN261332C00025000")]
    [InlineData("options", "SYN")]
    public async Task Polygon_RequiresOneCompatibleTickerPerRequest(string feed, string symbol)
    {
        await using var client = AssetClient(feed);
        client.SubscribeMarketDepth(new(symbol)).Should().Be(-1);
        client.SubscribeTrades(new(symbol)).Should().Be(-1);
        client.SubscribeAggregates(new(symbol)).Should().Be(-1);
        client.SubscriptionCount.Should().Be(0);
    }

    [Fact]
    public async Task Polygon_AssetRoutingCannotConfirmAStockChannelForAPair()
    {
        await using var client = AssetClient(" Crypto ");
        var pair = new SymbolConfig("syn/usd", SecurityType: "CRYPTO", InstrumentType: InstrumentType.Crypto);
        client.SubscribeTrades(pair with { SecurityType = "CASH" }).Should().Be(-1);
        client.SubscribeMarketDepth(pair with { InstrumentType = InstrumentType.EquityOption }).Should().Be(-1);
        var id = client.SubscribeTrades(pair);
        id.Should().BePositive();
        client.SubscribedAggregateSymbols.Should().Equal("SYN/USD");
        var channels = new PolygonStreamChannels(client.Feed);
        channels.Trades("SYN/USD", true).Should().Equal("XT.SYN-USD", "XAS.SYN-USD", "XA.SYN-USD");
        var ack = client.SubscriptionAcknowledgments;
        ack.Begin();
        ack.Request("XT.SYN-USD,XAS.SYN-USD,XA.SYN-USD");
        const string print = """{"ev":"XT","pair":"SYN-USD","p":25.55,"s":0.12,"t":1796653801000,"i":18,"x":4}""";
        client.ProcessTestMessage($$"""[{"ev":"status","status":"success","message":"subscribed to: T.SYN-USD"},{{print}}]""");
        _publisher.PublishedEvents.Should().NotContain(e => e.Payload is Trade);
        ack.HasPendingChannels.Should().BeTrue();
        client.ProcessTestMessage($$"""[{"ev":"status","status":"success","message":"subscribed to: XT.SYN-USD"},{{print}}]""");
        ack.HasPendingChannels.Should().BeTrue();
        client.ProcessTestMessage("""[{"ev":"status","status":"success","message":"subscribed to: XAS.SYN-USD, XA.SYN-USD"}]""");
        ack.HasPendingChannels.Should().BeFalse();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var ready = await client.WaitForSubscriptionsAsync([id], timeout.Token);
        ready.Feed.Should().Be("crypto:live");
        ready.Covers([id]).Should().BeFalse("a recording cannot prove transport connectivity");
        client.ProcessTestMessage($$"""[{"ev":"status","status":"not_authorized"},{{print}}]""");
        ack.Invalidated.Should().BeTrue();
        _publisher.PublishedEvents.Should().ContainSingle(e => e.Payload is Trade);
    }

    [Fact]
    public async Task PolygonCrypto_ExactAmountsSeparateVenueClocksAndRevisionContentSurviveStorage()
    {
        await using var client = AssetClient("crypto");
        client.SubscribeTrades(new("SYN-USD")).Should().BePositive();
        client.SubscribeMarketDepth(new("SYN/USD")).Should().BePositive();
        const string print = """{"ev":"XT","pair":"SYN-USD","p":25,"s":0.01234567,"x":4,"i":14272084,"c":[2],"t":1796653801000,"r":1796653801111}""";
        const string quote = """{"ev":"XQ","pair":"SYN-USD","bp":24.99,"bs":0.0025,"ap":25.01,"as":1.25,"x":1,"t":1796653801000,"r":1796653801141}""";
        const string bar = """{"ev":"XA","pair":"SYN-USD","v":1.125,"o":25,"h":26,"l":24,"c":25.10,"vw":25.01,"z":70,"s":1796653800000,"e":1796653860000}""";
        client.ProcessTestMessage($"[{print},{print},{quote},{bar},{bar.Replace("1.125", "1.126")}]");
        _stats.TryGet("SYN/USD")!.Volume.Should().Be(0.01234567m);
        var observations = _publisher.PublishedEvents.Where(e => e.Payload is Trade or BboQuotePayload or AggregateBarPayload).ToArray();
        observations.Should().HaveCount(4);
        await WriteAsync(new StorageOptions { RootPath = _root }, observations);
        var replay = await ReadAsync(new JsonlReplayer(_root));
        var trade = replay.Select(e => e.Payload).OfType<Trade>().Single();
        trade.Symbol.Should().Be("SYN/USD");
        trade.Origin!.Feed.Should().Be("crypto:live");
        trade.Origin.TradeId.Should().Be("14272084");
        trade.Origin.ProviderReceivedTime.Should().Be(Time.AddMilliseconds(1111));
        trade.Origin.ParticipantTime.Should().BeNull();
        trade.Origin.Exchange!.AssetClass.Should().Be("crypto");
        trade.Origin.IsOffExchange.Should().BeNull();
        trade.Quantity.Should().Be(0.01234567m);
        trade.Aggressor.Should().Be(AggressorSide.Buy);
        trade.Timestamp.Should().Be(Time.AddSeconds(1));
        var book = replay.Select(e => e.Payload).OfType<BboQuotePayload>().Single();
        book.Origin!.SizeUnit.Should().Be(QuoteSizeUnit.BaseAsset);
        book.Origin.ProviderReceivedTime.Should().Be(Time.AddMilliseconds(1141));
        book.Origin.BidExchange!.Id.Should().Be(1);
        book.Origin.AskExchange!.Id.Should().Be(1);
        book.BidQuantity.Should().Be(0.0025m);
        book.AskQuantity.Should().Be(1.25m);
        var bars = replay.Select(e => e.Payload).OfType<AggregateBarPayload>().ToArray();
        bars.Select(b => b.TradedQuantity).Should().BeEquivalentTo(new decimal?[] { 1.125m, 1.126m });
        bars.Should().OnlyContain(b => b.TradeCountUnavailable && b.Feed == "crypto:live");
        bars.Select(b => b.ContentHash()).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task PolygonCrypto_AnonymousPrintsAndDifferentVenuesRemainIndependentAfterAMalformedQuantity()
    {
        await using var client = AssetClient("crypto");
        client.SubscribeTrades(new("SYN/USD"));
        client.SubscribeMarketDepth(new("SYN/USD"));
        const string print = """{"ev":"XT","pair":"SYN-USD","p":25,"s":0.5,"x":4,"c":[],"t":1796653801000}""";
        const string quote = """{"ev":"XQ","pair":"SYN-USD","bp":24,"bs":0.2,"ap":25,"as":0.1,"x":1,"t":1796653801000}""";
        client.ProcessTestMessage($"[{quote},{print.Replace("0.5", "1e-40")},{print},{print}]");
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
        var prints = _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().ToArray();
        prints.Should().HaveCount(2);
        prints.Should().OnlyContain(t => t.Aggressor == AggressorSide.Unknown);
        prints.Select(t => t.ArrivalId).Should().NotContainNulls().And.OnlyHaveUniqueItems();
        _stats.TryGet("SYN/USD")!.Volume.Should().Be(1);
    }

    [Theory]
    [InlineData("options", "A", "sym", "O:SYN261218C00025000")]
    [InlineData("crypto", "XAS", "pair", "SYN-USD")]
    [InlineData("forex", "CAS", "pair", "USD/EUR")]
    public async Task Polygon_SecondChannelRejectsMinuteWindowsAndRetainsValidSiblings(
        string feed, string channel, string key, string symbol)
    {
        await using var client = AssetClient(feed);
        client.SubscribeAggregates(new(symbol)).Should().BePositive();
        var frame = $$"""{"ev":"{{channel}}","{{key}}":"{{symbol}}","o":25,"h":26,"l":24,"c":25,"v":3,"s":1796653800000,"e":1796653860000}""";
        var valid = frame.Replace("1796653860000", "1796653801000");
        client.ProcessTestMessage($"[{frame},{valid}]");
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
        var bar = _publisher.PublishedEvents.Select(e => e.Payload).OfType<AggregateBarPayload>().Single();
        bar.Timeframe.Should().Be(AggregateTimeframe.Second);
        bar.EndTime.Should().Be(Time.AddSeconds(1));
        bar.EndTimeDerived.Should().BeFalse();
    }

    [Theory]
    [InlineData("CA", 60)]
    [InlineData("CAS", 1)]
    public async Task PolygonForex_QuoteOnlyDataNeverClaimsTradeVolumeOrDisplayedSize(string topic, int seconds)
    {
        await using var client = AssetClient("forex");
        var pair = new SymbolConfig("USD/EUR", SecurityType: "CASH", InstrumentType: InstrumentType.Forex);
        client.ProviderCapabilities.SupportsRealtimeTrades.Should().BeFalse();
        client.ProviderCapabilities.SupportsRealtimeQuotes.Should().BeTrue();
        client.ProviderCapabilities.MarketDataCapabilities.Should().NotContain(p => p.Capability == MarketDataCapabilityKind.NbboQuotes);
        client.SubscribeTrades(pair).Should().Be(-1);
        var quoteId = client.SubscribeMarketDepth(pair);
        var barId = client.SubscribeAggregates(pair);
        quoteId.Should().BePositive();
        barId.Should().BePositive();
        var channels = new PolygonStreamChannels(client.Feed);
        channels.Channel(channels.Quote, pair.Symbol).Should().Be("C.USD-EUR");
        channels.Aggregates(pair.Symbol).Should().Equal("CAS.USD-EUR", "CA.USD-EUR");
        var ack = client.SubscriptionAcknowledgments;
        ack.Begin();
        ack.Request("C.USD-EUR,CA.USD-EUR,CAS.USD-EUR");
        const string control = """{"ev":"status","status":"success","message":"subscribed to: C.USD/EUR,CA.USD-EUR,CAS.USD-EUR"}""";
        const string quote = """{"ev":"C","p":"USD/EUR","b":0.998,"a":1.002,"t":1796653801000,"x":"44"}""";
        var bar = $$"""{"ev":"{{topic}}","pair":"USD/EUR","v":17,"o":1.00,"h":1.02,"l":0.98,"c":1.01,"s":1796653800000}""";
        client.ProcessTestMessage($"[{control},{quote},{bar}]");
        ack.HasPendingChannels.Should().BeFalse();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var ready = await client.WaitForSubscriptionsAsync([quoteId, barId], timeout.Token);
        ready.Feed.Should().Be("forex:live");
        var observed = _publisher.PublishedEvents.Where(e => e.Payload is BboQuotePayload or AggregateBarPayload).ToArray();
        observed.Should().HaveCount(2);
        await WriteAsync(new StorageOptions { RootPath = _root }, observed);
        var replay = await ReadAsync(new JsonlReplayer(_root));
        var book = replay.Select(e => e.Payload).OfType<BboQuotePayload>().Single();
        book.MidPrice.Should().Be(1);
        book.Origin!.SizesUnavailable.Should().BeTrue();
        book.Origin.BidExchange!.Id.Should().Be(44);
        book.Origin.AskExchange!.Id.Should().Be(44);
        var aggregate = replay.Select(e => e.Payload).OfType<AggregateBarPayload>().Single();
        aggregate.QuoteActivity.Should().Be(17);
        aggregate.VolumeStatus.Should().Be(VolumeAvailability.NotApplicable);
        aggregate.TradedQuantity.Should().BeNull();
        aggregate.ExactVolume.Should().BeNull();
        aggregate.Volume.Should().Be(0);
        aggregate.VwapUnavailable.Should().BeTrue();
        aggregate.TradeCountUnavailable.Should().BeTrue();
        aggregate.EndTimeDerived.Should().BeTrue();
        aggregate.EndTime.Should().Be(Time.AddSeconds(seconds));
        aggregate.ContentHash().Should().NotBe((aggregate with { QuoteActivity = 18 }).ContentHash());
        aggregate.ContentHash().Should().NotBe((aggregate with { EndTimeDerived = false }).ContentHash());
        _publisher.PublishedEvents.Should().NotContain(e => e.Payload is Trade);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PolygonOptions_UsesPrefixedRequestsAndPreservesContractUnitsAndSequence(bool delayed)
    {
        await using var client = AssetClient("options", delayed);
        const string occ = "ABCDEF261218C00025000";
        var contract = new SymbolConfig(occ, SecurityType: "OPT", InstrumentType: InstrumentType.EquityOption);
        client.SubscribeTrades(contract).Should().BePositive();
        client.SubscribeMarketDepth(contract with { Symbol = "O:" + occ }).Should().BePositive();
        client.SubscribedTradeSymbols.Should().Equal(occ);
        client.SubscribedQuoteSymbols.Should().Equal(occ);
        var channels = new PolygonStreamChannels(client.Feed);
        channels.Trades(occ, true).Should().Equal("T.O:" + occ, "A.O:" + occ, "AM.O:" + occ);
        channels.Channel(channels.Quote, occ).Should().Be("Q.O:" + occ);
        const string print = """{"ev":"T","sym":"O:ABCDEF261218C00025000","p":1.25,"s":2,"x":4,"q":456,"c":[31],"t":1796653801000}""";
        const string book = """{"ev":"Q","sym":"O:ABCDEF261218C00025000","bp":1.24,"bs":9,"ap":1.26,"as":8,"bx":302,"ax":303,"q":457,"t":1796653801001}""";
        const string bar = """{"ev":"A","sym":"O:ABCDEF261218C00025000","v":2,"o":1.25,"h":1.25,"l":1.25,"c":1.25,"s":1796653800000,"e":1796653801000}""";
        client.ProcessTestMessage($"[{print},{book},{bar}]");
        var trade = _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Single();
        trade.Symbol.Should().Be(occ);
        trade.Origin!.TradeId.Should().BeNull();
        trade.Origin.IsOffExchange.Should().BeNull();
        trade.Origin.Feed.Should().Be(delayed ? "options:delayed" : "options:live");
        trade.SequenceNumber.Should().Be(456);
        trade.Aggressor.Should().Be(AggressorSide.Unknown);
        var quote = _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().Single();
        quote.Origin!.SizeUnit.Should().Be(QuoteSizeUnit.Contracts);
        quote.Origin.BidExchange!.Id.Should().Be(302);
        quote.Origin.AskExchange!.Id.Should().Be(303);
        var barPayload = _publisher.PublishedEvents.Select(e => e.Payload).OfType<AggregateBarPayload>().Single();
        barPayload.TradedQuantity.Should().Be(2);
        barPayload.Feed.Should().Be(trade.Origin.Feed);
        var caps = client.ProviderCapabilities;
        caps.SupportsRealtimeQuotes.Should().Be(!delayed);
        caps.MarketDataCapabilities.Should().OnlyContain(p => p.Feed == trade.Origin.Feed &&
            p.Delivery == (delayed ? "15-minute delayed" : "Real-time"));
        client.GetConnectionDiagnosticsSnapshot().Streams!.Single().Entitlement.Should().Be("Unconfirmed");
    }

    [Fact]
    public async Task Alpaca_ProductDescriptionsDistinguishVenueDelayAndNewsWithoutInferringAccess()
    {
        var settings = new AlpacaOptions("fixture", "fixture", Feed: "iex", NewsFeed: "basic", OptionsFeed: "indicative", SubscribeQuotes: true);
        await using var iex = new AlpacaMarketDataClient(_trades, _quotes, settings);
        await using var delayed = new AlpacaMarketDataClient(_trades, _quotes, settings with { Feed = "delayed_sip" });
        await using var news = new AlpacaNewsMarketDataClient(_trades, _quotes, settings, new AlpacaNewsEventBuffer());
        await using var option = new AlpacaOptionsMarketDataClient(_trades, _quotes, settings);
        iex.ProviderCapabilities.MarketDataCapabilities.Should().NotContain(p => p.Capability == MarketDataCapabilityKind.NbboQuotes);
        iex.ProviderCapabilities.MarketDataCapabilities.Should().OnlyContain(p => p.Feed == "iex" && p.EntitlementState == "Requires channel acknowledgment");
        delayed.ProviderCapabilities.SupportsRealtimeTrades.Should().BeFalse();
        delayed.ProviderCapabilities.MarketDataCapabilities.Should().OnlyContain(p => p.Delivery == "15-minute delayed");
        news.ProviderCapabilities.MarketDataCapabilities.Should().ContainSingle().Which.Capability.Should().Be(MarketDataCapabilityKind.News);
        news.ProviderCapabilities.SupportsRealtimeTrades.Should().BeFalse();
        option.ProviderCapabilities.SupportsStreaming.Should().BeFalse();
    }
}
