using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.DataIntegration.Canonicalization;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.DataIntegration.Canonicalization;

public sealed partial class CanonicalizationGoldenFixtureTests
{
    private sealed class AlpacaFrames(TradeDataCollector trades, QuoteCollector quotes)
        : AlpacaMarketDataClient(trades, quotes, new AlpacaOptions { KeyId = "fixture", SecretKey = "fixture", Feed = "sip" })
    {
        public Task Receive(string frame) => HandleMessageAsync(frame);
    }

    [Fact]
    public async Task Alpaca_TapeAndFeedReachThePublisherWithoutDuplicatingExecutions()
    {
        var sink = new TestMarketEventPublisher();
        var publisher = new CanonicalizingPublisher(sink, _canonicalizer, dualWrite: false);
        var quotes = new QuoteCollector(publisher);
        var sessions = new SessionStatsCollector();
        var trades = new TradeDataCollector(publisher, quotes, sessions);
        await using var client = new AlpacaFrames(trades, quotes);
        client.SubscribeTrades(new SymbolConfig("SPY")).Should().BePositive();

        const string executions = """
            [{"T":"t","S":"SPY","i":1,"x":"V","z":"B","p":25,"s":7,"c":[" ","I","F"],"t":"2026-12-30T15:00:00.000000041Z"},
             {"T":"t","S":"SPY","i":2,"x":"B","z":"B","p":24,"s":3,"c":[" ","B"],"t":"2026-12-30T15:00:01Z"}]
            """;
        await client.Receive(executions);
        await client.Receive(executions);
        await client.Receive("""
            [{"T":"t","S":"SPY","i":3,"x":"P","z":"B","p":24,"s":500000,"c":[" ","M"],"t":"2026-12-30T21:00:00Z"}]
            """);

        var events = sink.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        events.Select(e => e.CanonicalVenue).Should().Equal("IEXG", "XBOS");
        events.Should().OnlyContain(e => e.CanonicalizationVersion == 4 && e.CanonicalSymbol == "SPY");
        var first = (Trade)events[0].Payload;
        first.Origin!.NanosecondRemainder.Should().Be(41);
        first.RawConditions.Should().Equal(" ", "I", "F");
        first.CanonicalConditions.Should().Equal(CanonicalTradeCondition.Regular, CanonicalTradeCondition.OddLot,
            CanonicalTradeCondition.Intermarket_Sweep);
        ((Trade)events[1].Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.Regular,
            CanonicalTradeCondition.AveragePrice);
        sink.PublishedEvents.Should().ContainSingle(e => e.Payload is EquityPriceReport);
        sessions.TryGet("SPY")!.Volume.Should().Be(10m);
        sessions.TryGet("SPY")!.Vwap.Should().Be(24.70m);
    }

    [Fact]
    public async Task Alpaca_FinraParticipantKeepsMissingAndExplicitFacilitiesDistinct()
    {
        var sink = new TestMarketEventPublisher();
        var publisher = new CanonicalizingPublisher(sink, _canonicalizer, dualWrite: false);
        var quotes = new QuoteCollector(publisher);
        var trades = new TradeDataCollector(publisher, quotes);
        await using var client = new AlpacaFrames(trades, quotes);
        client.SubscribeTrades(new SymbolConfig("AAPL")).Should().BePositive();

        const string prints = """
            [{"T":"t","S":"AAPL","i":11,"x":"D","z":"C","p":25,"s":7,"c":["@","T","I"],"t":"2026-12-31T05:00:00.123456Z"},
             {"T":"t","S":"AAPL","i":12,"x":"D","f":" ","z":"C","p":25,"s":3,"c":["@","T","I"],"t":"2026-12-31T05:00:01Z"}]
            """;
        await client.Receive(prints);
        await client.Receive(prints);

        var events = sink.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        events.Should().HaveCount(2).And.OnlyContain(e => e.CanonicalVenue == null);
        var executions = events.Select(e => (Trade)e.Payload).ToArray();
        executions.Should().OnlyContain(t => t.Venue == "D" && t.IsOffExchange == true);
        executions.Select(t => t.Origin!.ReportingFacilityCode).Should().Equal(null, " ");
        executions.Sum(t => t.Price * t.Quantity).Should().Be(250m);
    }

    [Fact]
    public async Task Massive_OffExchangeContingentTradesKeepExactQuantityWithoutCreatingHalts()
    {
        var sink = new TestMarketEventPublisher();
        var publisher = new CanonicalizingPublisher(sink, _canonicalizer, dualWrite: false);
        var quotes = new QuoteCollector(publisher);
        var sessions = new SessionStatsCollector();
        var trades = new TradeDataCollector(publisher, quotes, sessions);
        await using var client = new PolygonMarketDataClient(publisher, trades, quotes);
        client.SubscribeTrades(new SymbolConfig("AAPL")).Should().BePositive();

        const string frame = """
            [{"ev":"T","sym":"AAPL","x":4,"i":"b","z":3,"q":10,"trfi":201,"p":25,"s":0,"ds":"0.50","c":[37,52],"t":1798642800000},
             {"ev":"T","sym":"AAPL","x":1,"i":"c","z":3,"q":15,"p":25,"s":1,"ds":"1.25","c":[14,53],"t":1798642800001}]
            """;
        client.ProcessTestMessage(frame);
        client.ProcessTestMessage(frame);

        var events = sink.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        events.Select(e => e.CanonicalVenue).Should().Equal(null, "XASE");
        events.Should().OnlyContain(e => e.CanonicalizationVersion == 4 && e.CanonicalSymbol == "AAPL");
        var first = (Trade)events[0].Payload;
        first.Origin!.IsOffExchange.Should().BeTrue();
        first.Origin.ReportingFacilityId.Should().Be(201);
        first.RawConditions.Should().Equal("37", "52");
        first.CanonicalConditions.Should().Equal(CanonicalTradeCondition.OddLot, CanonicalTradeCondition.Contingent);
        ((Trade)events[1].Payload).CanonicalConditions.Should().Equal(CanonicalTradeCondition.Intermarket_Sweep,
            CanonicalTradeCondition.QualifiedContingent);
        foreach (var trade in events.Select(e => (Trade)e.Payload))
        {
            ConditionCodeMapper.ContainsHaltCondition(trade.CanonicalConditions!).Should().BeFalse();
            trade.Aggressor.Should().Be(AggressorSide.Unknown);
        }
        sessions.TryGet("AAPL")!.Volume.Should().Be(1.75m);
        events.Sum(e => ((Trade)e.Payload).Quantity * ((Trade)e.Payload).Price).Should().Be(43.75m);
    }
}
