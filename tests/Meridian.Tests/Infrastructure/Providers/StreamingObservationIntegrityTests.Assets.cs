using System.Reflection;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    // Exercise the real sealed asset adapters without opening a broker or a provider socket.
    private static Task ReplayAssetFrameAsync(AlpacaMarketDataClient adapter, string json) =>
        typeof(AlpacaMarketDataClient).GetMethod("HandleMessageAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<string, Task>>(adapter)(json);

    [Fact]
    public async Task TypedSubscriptions_CannotClaimAnotherAssetEndpointOrWildcardOptionQuotes()
    {
        var settings = new AlpacaOptions("fixture", "fixture", OptionsFeed: "opra", SubscribeQuotes: true);
        await using var stock = new AlpacaMarketDataClient(_trades, _quotes, settings);
        await using var option = new AlpacaOptionsMarketDataClient(_trades, _quotes, settings);
        await using var crypto = new AlpacaCryptoMarketDataClient(_trades, _quotes, settings);
        var pair = new SymbolConfig("SYN/USD", InstrumentType: InstrumentType.Crypto);
        var contract = new SymbolConfig("ABCDEF261218C00025000", SecurityType: "OPT", InstrumentType: InstrumentType.EquityOption);
        stock.SubscribeTrades(pair).Should().Be(-1);
        stock.SubscribeMarketDepth(contract).Should().Be(-1);
        stock.SubscribeTrades(new SymbolConfig("SYN/USD", SecurityType: "CRYPTO")).Should().Be(-1);
        stock.GetDesiredSubscriptions().Should().BeEmpty();
        option.SubscribeMarketDepth(new SymbolConfig("*")).Should().Be(-1);
        option.SubscribeTrades(pair).Should().Be(-1);
        option.SubscribeMarketDepth(contract).Should().BePositive();
        crypto.SubscribeTrades(pair).Should().BePositive();
        crypto.SubscribeMarketDepth(contract).Should().Be(-1);
    }

    [Fact]
    public async Task Alpaca_NanosecondTradeAndQuoteStayInTheirSourceMinuteAndSession()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string print = """{"T":"t","S":"SYN","i":42,"p":25,"s":80,"x":"V","t":"2026-12-07T19:59:59.999999999-05:00"}""";
        const string book = """{"T":"q","S":"SYN","bp":24.95,"bs":1,"ap":25.05,"as":2,"t":"2026-12-08T00:59:59.999999999Z"}""";
        await client.FrameAsync(print, book, print);
        var lastTick = new DateTimeOffset(2026, 12, 8, 1, 0, 0, TimeSpan.Zero).AddTicks(-1);
        var trade = _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Single();
        var quote = _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().Single();
        trade.Timestamp.Should().Be(lastTick);
        quote.Timestamp.Should().Be(lastTick);
        trade.Origin!.TradingDate.Should().Be(new DateOnly(2026, 12, 7));
    }

    [Fact]
    public async Task Alpaca_NeverInfersAnUnqualifiedWireTimeFromTheLocalMachine()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original.Replace("012345678Z", "012345678"), Original);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
        _publisher.PublishedEvents.Count(e => e.Payload is Trade).Should().Be(1);
    }

    [Fact]
    public async Task Crypto_FractionalBaseAssetSizesSurviveCollectionStorageAndDurableRedeliveryChecks()
    {
        await using var client = new AlpacaCryptoMarketDataClient(_trades, _quotes, new AlpacaOptions("fixture", "fixture"));
        const string print = """{"T":"t","S":"SYN/USD","i":7419953829256047311,"p":25.50,"s":0.012345678,"tks":"S","t":"2026-12-07T14:30:01.012345678Z"}""";
        const string quote = """{"T":"q","S":"SYN/USD","bp":25.45,"bs":0.0023456,"ap":25.55,"as":1.123456,"t":"2026-12-07T14:30:02.012345678Z"}""";
        await ReplayAssetFrameAsync(client, $"[{print},{print},{quote},{quote.Replace("1.123456", "1.123457")}]");
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or BboQuotePayload).ToArray();
        events.Should().HaveCount(3);
        _stats.TryGet("SYN/USD")!.Volume.Should().Be(0.012345678m);
        await WriteAsync(new StorageOptions { RootPath = _root }, events);
        var restored = await ReadAsync(new JsonlReplayer(_root));
        var trade = restored.Select(e => e.Payload).OfType<Trade>().Single();
        trade.Size.Should().Be(0);
        trade.Timestamp.Should().Be(new DateTimeOffset(2026, 12, 7, 14, 30, 1, TimeSpan.Zero).AddTicks(123456));
        trade.Quantity.Should().Be(0.012345678m);
        trade.Aggressor.Should().Be(AggressorSide.Sell);
        trade.SequenceNumber.Should().Be(0);
        trade.Origin!.TradeId.Should().Be("7419953829256047311");
        trade.Origin.Feed.Should().Be("us");
        var quotes = restored.Select(e => e.Payload).OfType<BboQuotePayload>().ToArray();
        quotes.Select(q => q.BidQuantity).Should().Equal(0.0023456m, 0.0023456m);
        quotes.Select(q => q.AskQuantity).Should().BeEquivalentTo([1.123456m, 1.123457m]);
        quotes.Should().OnlyContain(q => q.Origin!.SizeUnit == QuoteSizeUnit.BaseAsset && q.BidSize == 0 && q.AskSize == 1);
        await using (var ledger = new PersistentDedupLedger(_root))
        {
            await ledger.InitializeAsync();
            foreach (var item in events)
            {
                var reservation = await ledger.TryReserveAsync(item, DedupLookupScope.LiveIngress);
                reservation.Status.Should().Be(DedupReservationStatus.Reserved);
                await ledger.CommitDurableAsync([reservation.Reservation]);
            }
        }
        await using var recovered = new PersistentDedupLedger(_root);
        await recovered.InitializeAsync();
        foreach (var item in restored)
            (await recovered.TryReserveAsync(item, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
    }

    [Theory]
    [InlineData("us")]
    [InlineData("us-1")]
    [InlineData("eu-1")]
    public async Task Crypto_ARejectCannotConcealTheNextExactQuantityOrChangeTheVenue(string feed)
    {
        await using var client = new AlpacaCryptoMarketDataClient(_trades, _quotes, new AlpacaOptions("fixture", "fixture", CryptoFeed: feed));
        AlpacaEndpoints.CryptoWssUri(AlpacaEndpoints.LiveHost, feed).AbsolutePath.Should().Be($"/v1beta3/crypto/{feed}");
        const string valid = """{"T":"t","S":"SYN/USD","i":432,"p":25.50,"s":1e-9,"tks":"B","t":"2026-12-08T00:30:00Z"}""";
        await ReplayAssetFrameAsync(client, $"[{valid.Replace("1e-9", "1e-40")},{valid.Replace("1e-9", "-0.75")},{valid}]");
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(2);
        var trade = _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Single();
        trade.Quantity.Should().Be(0.000000001m);
        trade.Origin!.TradingDate.Should().Be(new DateOnly(2026, 12, 8));
        trade.Origin.Feed.Should().Be(feed);
        trade.Aggressor.Should().Be(AggressorSide.Buy);
    }

    [Fact]
    public async Task Opra_NoNativeIdRetainsEachArrivalWhileReplayOfEachRemainsIdempotent()
    {
        await using var client = new AlpacaOptionsMarketDataClient(_trades, _quotes,
            new AlpacaOptions("fixture", "fixture", OptionsFeed: "opra"));
        const string print = """{"T":"t","S":"ABCDEF261218C00025000","p":1.25,"s":4,"c":"S","x":"N","t":"2026-12-07T14:30:00Z"}""";
        var changed = print.Replace("\"c\":\"S\"", "\"c\":\"A\"");
        await ReplayAssetFrameAsync(client, $"[{print},{changed},{print}]");
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        var trades = events.Select(e => (Trade)e.Payload).ToArray();
        trades.Select(t => t.RawConditions!.Single()).Should().Equal("S", "A", "S");
        trades.Select(t => t.ArrivalId).Should().NotContainNulls().And.OnlyHaveUniqueItems();
        trades.Should().OnlyContain(t => t.Origin!.TradeId == null && t.SequenceNumber == 0);
        _trades.GetRecentTrades("ABCDEF261218C00025000").Select(t => t.ArrivalId)
            .Should().BeEquivalentTo(trades.Select(t => t.ArrivalId));
        var ledgerPath = PipelineDurabilityPaths.DedupDirectory(_root, PipelineWorkload.Collector);
        await WriteAsync(new StorageOptions { RootPath = _root }, events);
        await using (var ledger = new PersistentDedupLedger(ledgerPath))
        {
            await ledger.InitializeAsync();
            foreach (var item in events)
            {
                var reservation = await ledger.TryReserveAsync(item, DedupLookupScope.LiveIngress);
                reservation.Status.Should().Be(DedupReservationStatus.Reserved);
                await ledger.CommitDurableAsync([reservation.Reservation]);
            }
        }

        var restored = await ReadAsync(new JsonlReplayer(_root));
        restored.Select(e => ((Trade)e.Payload).ArrivalId).Should().BeEquivalentTo(trades.Select(t => t.ArrivalId));
        await using var recovered = new PersistentDedupLedger(ledgerPath);
        await recovered.InitializeAsync();
        foreach (var item in restored)
            (await recovered.TryReserveAsync(item, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
    }

    [Fact]
    public async Task Opra_UsesTheFeedEndpointAndRetainsExchangeConditionAndContractUnits()
    {
        await using var client = new AlpacaOptionsMarketDataClient(_trades, _quotes,
            new AlpacaOptions("fixture", "fixture", OptionsFeed: "opra"));
        AlpacaEndpoints.OptionsWssUri(AlpacaEndpoints.LiveHost, "opra").AbsolutePath.Should().Be("/v1beta1/opra");
        const string json = """
            [{"T":"t","S":"SYN261218C00025000","p":1.25,"s":4,"c":"S","x":"N","t":"2026-12-07T14:30:00Z"},
             {"T":"q","S":"SYN261218C00025000","bp":1.20,"bs":15,"bx":"A","ap":1.30,"as":26,"ax":"B","c":"C","t":"2026-12-07T14:30:01Z"}]
            """;
        var codec = AlpacaOptionsCodec.Instance;
        await ReplayAssetFrameAsync(client, codec.Decode(codec.Encode(json)));
        var trade = _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Single();
        trade.Origin!.Feed.Should().Be("opra");
        trade.Quantity.Should().Be(4m);
        trade.RawConditions.Should().Equal("S");
        var quote = _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().Single();
        quote.Origin!.Feed.Should().Be("opra");
        quote.Origin.SizeUnit.Should().Be(QuoteSizeUnit.Contracts);
        quote.Origin.BidExchangeCode.Should().Be("A");
        quote.Origin.AskExchangeCode.Should().Be("B");
        quote.Origin.ConditionCode.Should().Be("C");
        quote.BidQuantity.Should().Be(15);
        quote.AskQuantity.Should().Be(26);
    }
}
