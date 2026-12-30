using System.Reflection;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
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
    public async Task Alpaca_OneSidedQuoteRetainsEachConditionAndTapeChangeAcrossRestart()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string bare = """{"T":"q","S":"PREF","bx":"V","bp":25,"bs":100,"ax":" ","ap":0,"as":0,"t":"2026-12-07T14:30:00Z"}""";
        const string first = """{"T":"q","S":"PREF","bx":"V","bp":25,"bs":100,"ax":" ","ap":0,"as":0,"t":"2026-12-07T14:30:00Z","c":["R"],"z":"A"}""";
        var changed = first.Replace("""["R"]""", """["R","F"]""");
        await client.FrameAsync(bare, first, changed, first.Replace("\"A\"", "\"B\""),
            first.Replace("""["R"]""", """["R,F"]"""), first.Replace("""["R"]""", "[]"),
            first.Replace("\"c\":[\"R\"],", ""), first);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is BboQuotePayload).ToArray();
        events.Should().HaveCount(8);
        var directory = Path.Combine(_root, "ledger");
        var admitted = new List<MarketEvent>();
        await using (var ledger = new PersistentDedupLedger(directory))
        {
            await ledger.InitializeAsync();
            foreach (var item in events)
            {
                var result = await ledger.TryReserveAsync(item, DedupLookupScope.LiveIngress);
                if (result.Status == DedupReservationStatus.Duplicate)
                    continue;
                result.Status.Should().Be(DedupReservationStatus.Reserved);
                if (admitted.Count == 0)
                {
                    // Recorded before extending the v3 identity with stock quote evidence.
                    result.Reservation.Key.Should().Be("ALPACA:PREF:BboQuote:native:cc307dffc0f660c2bd1d6a9c77931ebb61ad35950ff1a3db0cf74e853d474ce5");
                }
                await ledger.CommitDurableAsync([result.Reservation]);
                admitted.Add(item);
            }
            admitted.Should().Equal(events[..^1]);
        }

        var storage = Path.Combine(_root, "quotes");
        await WriteAsync(new StorageOptions { RootPath = storage }, admitted.ToArray());
        var restored = await ReadAsync(new JsonlReplayer(storage));
        var quotes = restored.Select(e => (BboQuotePayload)e.Payload).ToArray();
        quotes.Should().HaveCount(7);
        quotes.Should().OnlyContain(q => q.HasBid && !q.HasAsk && q.MidPrice == null && q.Spread == null);
        quotes.Should().OnlyContain(q => q.Origin!.BidExchangeCode == "V" && q.Origin.AskExchangeCode == " ");
        var origins = quotes.Select(q => q.Origin!).ToArray();
        origins.Select(o => o.TapeCode).Should().Equal(null, "A", "A", "B", "A", "A", "A");
        origins[0].RawConditions.Should().BeNull();
        origins[1].RawConditions.Should().Equal("R");
        origins[2].RawConditions.Should().Equal("R", "F");
        origins[4].RawConditions.Should().Equal("R,F");
        origins[5].RawConditions.Should().BeEmpty();
        origins[6].RawConditions.Should().BeNull();
        _quotes.TryGet("PREF", out var latest).Should().BeTrue();
        latest.Should().BeEquivalentTo(quotes[^1], "the final redelivery must not replace the last distinct quote");

        await using var recovered = new PersistentDedupLedger(directory);
        await recovered.InitializeAsync();
        foreach (var item in restored)
            (await recovered.TryReserveAsync(item, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
    }

    [Theory]
    [InlineData("\"c\":\"R\"")]
    [InlineData("\"c\":[\"R\",3]")]
    [InlineData("\"c\":[null]")]
    [InlineData("\"z\":7")]
    public async Task Alpaca_InvalidStockQuoteEvidenceDoesNotSuppressTheNextQuote(string invalid)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string valid = """{"T":"q","S":"PREF","bp":24,"bs":1,"ap":25,"as":2,"t":"2026-12-07T14:30:00Z","c":["R"],"z":"C"}""";
        await client.FrameAsync(valid.Replace("\"c\":[\"R\"],\"z\":\"C\"", invalid), valid);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
        var quote = _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().Single();
        quote.Origin!.RawConditions.Should().Equal("R");
        quote.Origin.TapeCode.Should().Be("C");
        quote.MidPrice.Should().Be(24.5m);
        quote.Spread.Should().Be(1m);
    }

    [Fact]
    public async Task Alpaca_ClockTieRedeliveryCannotRewindTheBookOrReactivateADeniedWithdrawal()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string first = """{"T":"q","S":"PREF","bp":24,"bs":1,"ap":26,"as":2,"t":"2026-12-07T14:30:00Z","c":["R"],"z":"A"}""";
        var second = first.Replace("\"bp\":24", "\"bp\":25");
        await client.FrameAsync(first, second, first);
        _quotes.TryGet("PREF", out var latest).Should().BeTrue();
        latest!.BidPrice.Should().Be(25);
        latest.SequenceNumber.Should().Be(2);

        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var quotes = _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().ToArray();
        quotes.Should().HaveCount(3, "a repeat can retry a previously rejected write");
        bool Read(BboQuotePayload observation) => cache.TryRecordQuote("PREF", observation, null, "ALPACA");
        Read(quotes[0]).Should().BeTrue();
        Read(quotes[1]).Should().BeTrue();
        Read(quotes[2]).Should().BeFalse();
        cache.GetReferencePrice("PREF").Should().Be(25.5m);
        var withdrawal = quotes[1] with { AskPrice = 0, AskSize = 0, Spread = null, MidPrice = null };
        cache.InvalidateQuote("PREF", withdrawal, "ALPACA");
        cache.GetLastQuote("PREF").Should().BeNull();
        Read(quotes[2]).Should().BeFalse();
        Read(withdrawal).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().BeNull();
        Read(quotes[0] with { Timestamp = Time.AddTicks(1) }).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().Be(25);
    }

    [Fact]
    public void QuoteTies_RespectProvenSequenceAdvancesAndKeepIdentitiesScopedToTheSource()
    {
        var a = BboQuotePayload.FromUpdate(Time, "PREF", 24m, 1, 26m, 2, 1) with
        {
            Origin = new("sip", QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
        };
        var b = a with { BidSize = 2, SequenceNumber = 2 };
        var first = QuoteSelection.Select(null, a, "one");
        var second = QuoteSelection.Select(first, b, "one");
        QuoteSelection.Select(second, a, "one").Should().BeSameAs(second);
        QuoteSelection.Select(second, a, "two").Should().NotBeSameAs(second);
        QuoteSelection.Select(second, a with { Origin = a.Origin with { Feed = "iex" } }, "one").Should().NotBeSameAs(second);
        first = QuoteSelection.Select(null, a with { IsProviderSequence = true }, "one");
        second = QuoteSelection.Select(first, b with { IsProviderSequence = true }, "one");
        QuoteSelection.Select(second, first.Payload, "one").Should().BeSameAs(second);
        var third = QuoteSelection.Select(second, first.Payload with { SequenceNumber = 3 }, "one");
        third.Payload.BidSize.Should().Be(1);
        third.Payload.SequenceNumber.Should().Be(3);
    }

    [Fact]
    public async Task Alpaca_WithinOneTickUsesWireNanosecondsForOrderingAndIdentity()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string open = """{"T":"q","S":"PREF","bp":24,"bs":1,"ap":26,"as":1,"t":"2026-12-07T14:30:00.123456701Z"}""";
        const string withdrawal = """{"T":"q","S":"PREF","bp":24,"bs":1,"ap":0,"as":0,"t":"2026-12-07T09:30:00.12345673-05:00"}""";
        var reopened = open.Replace("701Z", "790Z");
        await client.FrameAsync(open, withdrawal, reopened, withdrawal);
        _quotes.TryGet("PREF", out var current).Should().BeTrue();
        current!.IsTwoSided.Should().BeTrue();
        current.Origin!.NanosecondRemainder.Should().Be(90);
        var events = _publisher.PublishedEvents.Where(e => e.Payload is BboQuotePayload).ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, events);
        var restored = (await ReadAsync(new JsonlReplayer(_root))).Select(e => (BboQuotePayload)e.Payload).ToArray();
        restored.Select(q => q.Timestamp.UtcTicks).Distinct().Should().ContainSingle();
        restored.Select(q => q.Origin!.NanosecondRemainder).Should().Equal((byte)1, (byte)30, (byte)90, (byte)30);
        restored.Select(q => q.NativeIdentity()).Distinct().Should().HaveCount(3);
        restored[2].Supersedes(restored[1]).Should().BeTrue();
        restored[3].Supersedes(restored[2]).Should().BeFalse();
    }

    [Fact]
    public async Task Alpaca_DeniedFirstCopyCanRetryAfterAnotherPriceAtTheSameInstant()
    {
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var tap = new LiveTradingMarketEventTap(cache, new Meridian.Execution.Live.LiveMarketEventHub());
        var queue = new AdmissionSwitch { Admitted = false };
        var publisher = new LiveTradingEngineHostServiceCollectionExtensions.AdmittedMarketEventPublisher(queue, tap, null);
        var collector = new QuoteCollector(publisher);
        await using var client = new AlpacaFrameClient(new TradeDataCollector(publisher, collector), collector);
        const string first = """{"T":"q","S":"PREF","bp":24,"bs":1,"ap":26,"as":2,"t":"2026-12-07T14:30:00Z","c":["R"],"z":"A"}""";
        await client.FrameAsync(first);
        collector.TryGet("PREF", out var observed).Should().BeTrue();
        observed!.BidPrice.Should().Be(24);
        cache.GetLastQuote("PREF").Should().BeNull();
        queue.Admitted = true;
        await client.FrameAsync(first.Replace("\"bp\":24", "\"bp\":25"), first);
        collector.TryGet("PREF", out var current).Should().BeTrue();
        current!.SequenceNumber.Should().Be(3);
        current.BidPrice.Should().Be(24);
        cache.GetLastQuote("PREF").Should().BeEquivalentTo(current);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClockTie_SwitchingFeedsCannotEraseTheHighestAdmittedSequence(bool legacy)
    {
        var first = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 26, 2, 100) with
        {
            Origin = new("stocks:live", QuoteSizeUnit.Shares, null, null, null, null, null, null),
            IsProviderSequence = true
        };
        var second = first with { SequenceNumber = 101 };
        var other = first with { Origin = legacy ? null : first.Origin with { Feed = "iex" }, IsProviderSequence = false };
        var book = QuoteSelection.Select(null, first, "POLYGON");
        book = QuoteSelection.Select(book, second, "POLYGON");
        book = QuoteSelection.Select(book, other, "ALPACA");
        book.Payload.Should().BeSameAs(other);
        QuoteSelection.Select(book, first, "POLYGON").Should().BeSameAs(book);
        QuoteSelection.Select(book, first with { SequenceNumber = 99 }, "POLYGON").Should().BeSameAs(book);
        QuoteSelection.Select(book, first with { SequenceNumber = 102 }, "POLYGON").Payload.SequenceNumber.Should().Be(102);
    }

    [Fact]
    public void ClockTie_SuppressedReopeningDoesNotBecomeNewEvidenceOnRedelivery()
    {
        var first = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 0, 0, 1) with
        {
            Origin = new("stocks:live", QuoteSizeUnit.Shares, null, null, null, null, null, null),
            IsProviderSequence = true
        };
        var stale = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 26, 2, 1) with
        {
            Origin = new("iex", QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
        };
        var fresh = BboQuotePayload.FromUpdate(Time, "PREF", 25, 1, 26, 2, 2) with
        { Origin = first.Origin, IsProviderSequence = true };
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        cache.TryRecordQuote("PREF", first, null, "POLYGON").Should().BeTrue();
        cache.TryRecordQuote("PREF", stale, null, "ALPACA").Should().BeFalse();
        cache.GetLastQuote("PREF").Should().BeSameAs(first);
        cache.TryRecordQuote("PREF", fresh, null, "POLYGON").Should().BeTrue();
        cache.TryRecordQuote("PREF", stale, null, "ALPACA").Should().BeFalse();
        cache.GetLastQuote("PREF").Should().BeSameAs(fresh);
    }

    [Fact]
    public void RejectedProviderSequence_OnlyAnIdenticalRetryMayRestoreThePrice()
    {
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var quote = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 26, 2, 10) with
        {
            Origin = new("stocks:live", QuoteSizeUnit.Shares, null, null, null, null, null, null),
            IsProviderSequence = true
        };
        cache.TryRecordQuote("PREF", quote, null, "POLYGON").Should().BeTrue();
        var denied = quote with { SequenceNumber = 11 };
        cache.InvalidateQuote("PREF", denied, "POLYGON");
        var changed = denied with { BidPrice = 100, AskPrice = 102, MidPrice = 101 };
        cache.TryRecordQuote("PREF", changed, null, "POLYGON").Should().BeFalse();
        cache.GetReferencePrice("PREF").Should().BeNull();
        cache.TryRecordQuote("PREF", denied, null, "POLYGON").Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().Be(25);
    }

    [Fact]
    public void RefusedFeedSwitch_CannotProveSequenceContinuityForReopening()
    {
        var withdrawal = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 0, 0, 1) with
        {
            Origin = new("iex", QuoteSizeUnit.RoundLots, null, null, null, null, null, null)
        };
        var lost = withdrawal with
        {
            IsProviderSequence = true,
            SequenceNumber = 10,
            Origin = withdrawal.Origin with { Feed = "stocks:live" }
        };
        var bidAsk = BboQuotePayload.FromUpdate(Time, "PREF", 24, 1, 26, 1, 11) with
        {
            IsProviderSequence = true,
            Origin = lost.Origin
        };
        var retained = QuoteSelection.Select(null, withdrawal, "ALPACA");
        var refused = QuoteSelection.Select(retained, lost, "POLYGON", admitted: false);
        var live = QuoteSelection.Select(refused, bidAsk, "POLYGON");
        var replay = QuoteSelection.Select(retained, bidAsk, "POLYGON");
        live.Payload.HasAsk.Should().BeFalse();
        replay.Payload.HasAsk.Should().BeFalse();
        var fresh = bidAsk with { Timestamp = Time.AddTicks(1) };
        QuoteSelection.Select(live, fresh, "POLYGON").Payload.Should().BeSameAs(fresh);
        QuoteSelection.Select(replay, fresh, "POLYGON").Payload.Should().BeSameAs(fresh);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RefusedSequence_PreventsConflictingReplayEvenAfterFeedChange(bool switchFeed, bool firstRefused)
    {
        var cache = new Meridian.Execution.Adapters.LiveMarketDataCache();
        var tap = new LiveTradingMarketEventTap(cache, new Meridian.Execution.Live.LiveMarketEventHub());
        var collector = new QuoteCollector(new LiveTradingEngineHostServiceCollectionExtensions.AdmittedMarketEventPublisher(_publisher, tap, null));
        var denied = new MarketQuoteUpdate(Time, "PREF", 24, 1, 26, 2, 12, Source: "POLYGON")
        {
            Origin = new("stocks:live", QuoteSizeUnit.Shares, null, null, null, null, null, null)
        };
        if (!firstRefused)
            collector.OnQuote(denied with { SequenceNumber = 10, BidPrice = 23 });
        var accepted = _publisher.PublishedEvents.ToList();
        _publisher.SetReturnValue(false);
        collector.OnQuote(denied);
        collector.TryGetFromSource("PREF", "POLYGON", out _).Should().BeFalse();
        cache.GetReferencePrice("PREF").Should().BeNull();
        _publisher.Clear();
        _publisher.SetReturnValue(true);
        if (switchFeed)
            collector.OnQuote(denied with
            {
                Source = "ALPACA",
                SequenceNumber = null,
                BidPrice = 25,
                Origin = denied.Origin with { Feed = "iex" }
            });
        collector.OnQuote(denied with { SequenceNumber = 11 });
        collector.OnQuote(denied with { BidPrice = 100, AskPrice = 102 });
        _publisher.PublishedEvents.Select(e => e.Payload).OfType<IntegrityEvent>().Where(e => e.ErrorCode == 1004)
            .Select(e => e.SequenceNumber).Should().Equal(11, 12);
        cache.GetReferencePrice("PREF").Should().Be(switchFeed ? 25.5m : null);
        collector.OnQuote(denied);
        collector.TryGetFromSource("PREF", "POLYGON", out var restored).Should().BeTrue();
        cache.GetReferencePrice("PREF").Should().Be(25);
        accepted.AddRange(_publisher.PublishedEvents);
        await WriteAsync(new StorageOptions { RootPath = _root }, accepted.ToArray());
        QuoteSelection? book = null;
        foreach (var item in await ReadAsync(new JsonlReplayer(_root)))
        {
            if (item.Payload is BboQuotePayload payload)
            {
                payload.BidPrice.Should().BeLessThan(100);
                book = QuoteSelection.Select(book, payload, item.Source);
            }
        }
        book!.Payload.Should().BeEquivalentTo(restored);
    }

    [Theory]
    [InlineData(false, "012345600", AggressorSide.Unknown)]
    [InlineData(true, "012345699", AggressorSide.Unknown)]
    [InlineData(true, "012345679", AggressorSide.Unknown)]
    [InlineData(true, "012345678", AggressorSide.Buy)]
    [InlineData(true, "012345677", AggressorSide.Buy)]
    [InlineData(true, "012345500", AggressorSide.Buy)]
    public async Task Alpaca_TradeDirectionRequiresAnAdmittedPrevailingQuote(bool admit, string fraction, AggressorSide side)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        _publisher.SetReturnValue(admit);
        await client.FrameAsync($$"""{"T":"q","S":"PREF","bp":24,"bs":1,"ap":25,"as":1,"t":"2026-12-07T14:30:00.{{fraction}}Z"}""");
        _quotes.TryGet("PREF", out _).Should().BeTrue();
        _publisher.SetReturnValue(true);
        await client.FrameAsync(Original);
        _trades.GetRecentTrades("PREF").Should().ContainSingle().Which.Aggressor.Should().Be(side);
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
        trade.Origin.NanosecondRemainder.Should().Be(99);
        quote.Origin!.NanosecondRemainder.Should().Be(99);
    }

    [Theory]
    [InlineData("012345677", AggressorSide.Unknown)]
    [InlineData("012345678", AggressorSide.Buy)]
    [InlineData("012345679", AggressorSide.Buy)]
    public async Task Alpaca_QuoteMustBeNoMoreThan250MillisecondsOldAtTheTrade(string fraction, AggressorSide side)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync($$"""{"T":"q","S":"PREF","bp":24,"bs":1,"ap":25,"as":1,"t":"2026-12-07T14:30:00.{{fraction}}Z"}""",
            Original.Replace("012345678", "262345678"));
        _trades.GetRecentTrades("PREF").Should().ContainSingle().Which.Aggressor.Should().Be(side);
    }

    [Fact]
    public async Task Alpaca_ExecutionOrderBreaksTickTiesForCorrectedBarsWithoutMovingReceipts()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string earlier = """{"T":"t","S":"PREF","i":124,"x":"N","z":"A","p":26,"s":200,"t":"2026-12-07T14:30:00.012345612Z"}""";
        await client.FrameAsync(Original, earlier, Correction, Original);
        var inputs = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment)
            .Select((e, i) => e with { ReceivedAtUtc = Time.AddSeconds(i + 5) }).ToArray();
        inputs.Should().HaveCount(3);
        await WriteAsync(new StorageOptions { RootPath = _root }, inputs);
        foreach (var receipts in new[] { false, true })
        {
            var raw = await ReadAsync(new JsonlReplayer(_root) { OrderByReceipt = receipts });
            raw.Select(e => e.Payload).OfType<Trade>().Select(t => t.Price).Should().Equal(25m, 26m);
        }

        var projected = await ReadAsync(new JsonlReplayer(_root, sortRunRecordLimit: 1, maxMergeReaders: 2)
        { EffectiveObservations = true });
        projected.Select(e => e.Payload).OfType<Trade>().Select(t => t.Price).Should().Equal(26m, 24.75m);
        var service = new Meridian.DataIntegration.Historical.HistoricalDataQueryService(_root);
        var chart = await service.GetBarsAsync(new("PREF", 1));
        var bar = chart.Bars.Should().ContainSingle().Subject;
        bar.Open.Should().Be(26m);
        bar.Close.Should().Be(24.75m);
        bar.Volume.Should().Be(1000m);
        bar.Vwap.Should().Be(25m);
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
    public async Task Alpaca_RedeliveryCanCompleteALegacyClockOnlyWithinTheCutoff()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        const string earlier = """{"T":"t","S":"PREF","i":124,"x":"N","z":"A","p":26,"s":200,"t":"2026-12-07T14:30:00.012345612Z"}""";
        await client.FrameAsync(Original, earlier);
        var prints = _publisher.PublishedEvents.Where(e => e.Payload is Trade).ToArray();
        var current = (Trade)prints[0].Payload;
        var old = current with { Origin = current.Origin! with { NanosecondRemainder = null } };
        current.NativeIdentity().Should().Be(old.NativeIdentity());
        var first = prints[0] with { Payload = old, ReceivedAtUtc = Time.AddSeconds(1) };
        var known = prints[1] with { ReceivedAtUtc = Time.AddSeconds(2) };
        var repeat = prints[0] with { ReceivedAtUtc = Time.AddSeconds(3) };
        var zero = current with { Origin = current.Origin! with { NanosecondRemainder = 0 } };
        var conflict = prints[0] with { Payload = zero, ReceivedAtUtc = Time.AddSeconds(4) };
        // Keep matching copies on opposite sides of both sort runs and replay pages.
        var options = new StorageOptions { RootPath = _root };
        await WriteAsync(options, [first, .. Enumerable.Repeat(known, 130), repeat]);
        Task<List<MarketEvent>> Replay(int second) => ReadAsync(new JsonlReplayer(_root, sortRunRecordLimit: 16, maxMergeReaders: 2)
        { EffectiveObservations = true, KnownBy = Time.AddSeconds(second) });
        var atTwo = (await Replay(2)).Select(e => (Trade)e.Payload).ToArray();
        atTwo.Single(t => t.Price == 25).Origin!.NanosecondRemainder.Should().BeNull();
        var atThree = await Replay(3);
        atThree.Select(e => ((Trade)e.Payload).Price).Should().Equal(26m, 25m);
        atThree[1].ReceivedAtUtc.Should().Be(first.ReceivedAtUtc);
        ((Trade)atThree[1].Payload).Origin!.NanosecondRemainder.Should().Be(78);
        var chart = await new Meridian.DataIntegration.Historical.HistoricalDataQueryService(_root).GetBarsAsync(new("PREF", 1));
        var bar = chart.Bars.Should().ContainSingle().Subject;
        bar.Open.Should().Be(26m);
        bar.Close.Should().Be(25m);
        bar.Volume.Should().Be(1200m);
        await WriteAsync(options, conflict);
        var invalid = () => Replay(4);
        await invalid.Should().ThrowAsync<InvalidDataException>().WithMessage("*native trade identity*");
        var raw = (await ReadAsync(new JsonlReplayer(_root))).Select(e => (Trade)e.Payload);
        raw.Where(t => t.Price == 25).Select(t => t.Origin!.NanosecondRemainder)
            .Should().BeEquivalentTo(new byte?[] { null, 78, 0 });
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
        trade.Origin.NanosecondRemainder.Should().Be(78);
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
    public async Task OptionStream_PreservesOneSpaceWithoutAdmittingWhitespaceIdentifiersOrDroppingTheNextQuote()
    {
        await using var client = new AlpacaOptionsMarketDataClient(_trades, _quotes,
            new AlpacaOptions("fixture", "fixture", OptionsFeed: "opra"));
        const string json = """
            [{"T":"q","S":"SYN261218C00025000","bp":1.20,"bs":15,"bx":"A","ap":1.30,"as":26,"ax":"B","c":" ","t":"2026-12-07T14:30:01Z"},
             {"T":"q","S":"SYN261218C00025000","bp":1.20,"bs":15,"bx":"A","ap":1.30,"as":26,"ax":"B","c":"  ","t":"2026-12-07T14:30:02Z"},
             {"T":"q","S":" ","bp":1.20,"bs":15,"bx":"A","ap":1.30,"as":26,"ax":"B","c":" ","t":"2026-12-07T14:30:03Z"},
             {"T":"q","S":"SYN261218C00025000","bp":1.20,"bs":15,"bx":" ","ap":1.30,"as":26,"ax":"B","c":" ","t":"2026-12-07T14:30:03Z"},
             {"T":"q","S":"SYN261218C00025000","bp":1.20,"bs":15,"bx":"A","ap":1.30,"as":26,"ax":"B|F","c":" ","t":"2026-12-07T14:30:03Z"},
             {"T":"t","S":"SYN261218C00025000","p":1.25,"s":4,"c":" ","x":"X|Y","t":"2026-12-07T14:30:02Z"},
             {"T":"q","S":"SYN261218C00025000","bp":1.20,"bs":15,"bx":"A","ap":1.30,"as":26,"ax":"B","c":"C","t":"2026-12-07T14:30:01Z"},
             {"T":"t","S":"SYN261218C00025000","p":1.25,"s":4,"c":" ","x":"N","t":"2026-12-07T14:30:04Z"}]
            """;
        var codec = AlpacaOptionsCodec.Instance;
        await ReplayAssetFrameAsync(client, codec.Decode(codec.Encode(json)));
        var observed = _publisher.PublishedEvents.Select(e => e.Payload).OfType<BboQuotePayload>().ToArray();
        observed.Select(q => q.Origin!.ConditionCode).Should().Equal(" ", "C");
        observed.Select(q => q.NativeIdentity()).Should().OnlyHaveUniqueItems();
        _publisher.PublishedEvents.Select(e => e.Payload).OfType<Trade>().Single().RawConditions.Should().Equal(" ");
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
