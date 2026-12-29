using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Integrity;
using Meridian.Core.Config;
using Meridian.Core.Serialization;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage.Backfill;
using Meridian.Storage.Columnar;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Storage;
using Meridian.Tests.TestHelpers;
using Parquet.Schema;
using Parquet;
using Xunit;

namespace Meridian.Tests.Providers;

/// <summary>End-to-end, offline provider receipts, projection, durable identity and research boundaries.</summary>
public sealed partial class StreamingObservationIntegrityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("meridian-observations-").FullName;
    private readonly TestMarketEventPublisher _publisher = new();
    private readonly SessionStatsCollector _stats = new();
    private readonly QuoteCollector _quotes;
    private readonly TradeDataCollector _trades;
    private static readonly DateTimeOffset Time = new(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
    private const string Original = """{"T":"t","S":"PREF","i":123,"x":"N","z":"A","p":25,"s":1000,"c":["@"],"t":"2026-12-07T14:30:00.012345678Z"}""";
    private const string Correction = """{"T":"c","S":"PREF","x":"N","z":"A","oi":123,"op":25.00,"os":1000,"oc":["@"],"ci":127,"cp":24.75,"cs":800,"cc":["@"],"t":"2026-12-07T14:30:04Z"}""";
    private const string Cancel = """{"T":"x","S":"PREF","x":"N","z":"A","i":127,"p":24.75,"s":800,"a":"C","t":"2026-12-07T14:30:05Z"}""";

    public StreamingObservationIntegrityTests()
    {
        _quotes = new(_publisher);
        _trades = new(_publisher, _quotes, _stats);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class AlpacaFrameClient(TradeDataCollector trades, QuoteCollector quotes)
        : AlpacaMarketDataClient(trades, quotes, new AlpacaOptions { KeyId = "fixture", SecretKey = "fixture", Feed = "sip", SubscribeBars = true })
    {
        public Task FrameAsync(params string[] messages) => HandleMessageAsync($"[{string.Join(',', messages)}]");
    }

    private PolygonMarketDataClient Polygon() =>
        new(_publisher, _trades, _quotes, new PolygonOptions(SubscribeQuotes: true, SubscribeAggregates: true));

    private MarketEvent[] Bars()
    {
        var client = Polygon();
        client.SubscribeAggregates(new SymbolConfig("PREF"));
        const string first = """[{"ev":"AM","sym":"PREF","o":25,"h":25.10,"l":24.75,"c":25,"v":1000,"vw":25,"s":1796653800000,"e":1796653860000,"n":10}]""";
        const string changed = """[{"ev":"AM","sym":"PREF","o":25,"h":25.10,"l":24.75,"c":25.10,"v":1500,"vw":25,"s":1796653800000,"e":1796653860000,"n":11}]""";
        client.ProcessTestMessage(first);
        client.ProcessTestMessage(changed);
        client.ProcessTestMessage(first);
        return _publisher.PublishedEvents.Where(e => e.Type == MarketEventType.AggregateBar)
            .Select((item, i) => item with { ReceivedAtUtc = Time.AddMinutes(1 + i), ReceivedAtMonotonic = i + 1 }).ToArray();
    }

    [Fact]
    public async Task SameWindow_ChangedPublicationSurvivesDurableDedupAndRestartWithoutPromotingRedelivery()
    {
        var bars = Bars();
        bars.Should().HaveCount(3);
        var revisions = bars.Select(AggregateRevision.From).ToArray();
        revisions.Select(r => r.WindowId).Distinct().Should().ContainSingle();
        revisions.Select(r => r.RevisionId).Distinct().Should().HaveCount(2);
        revisions.Select(r => r.RetainedEventId).Should().OnlyHaveUniqueItems();
        revisions[0].RevisionId.Should().Be(revisions[2].RevisionId);
        var first = (AggregateBarPayload)bars[0].Payload;
        var next = (AggregateBarPayload)bars[1].Payload;
        (next.Close * next.Quantity - first.Close * first.Quantity).Should().Be(12650m);
        AggregateRevision.Current(bars.Reverse()).Should().Equal(bars[1]);
        AggregateRevision.Current(bars, Time.AddSeconds(100)).Should().Equal(bars[0]);
        AggregateRevision.Current(bars, Time).Should().BeEmpty();
        var reversion = bars[2] with { Payload = first with { ProviderRevision = "rev-3" } };
        AggregateRevision.Current([.. bars, reversion]).Should().Equal(reversion);

        await using (var ledger = new PersistentDedupLedger(_root))
        {
            await ledger.InitializeAsync();
            var a = await ledger.TryReserveAsync(bars[0], DedupLookupScope.LiveIngress);
            var b = await ledger.TryReserveAsync(bars[1], DedupLookupScope.LiveIngress);
            a.Status.Should().Be(DedupReservationStatus.Reserved);
            b.Status.Should().Be(DedupReservationStatus.Reserved);
            (await ledger.TryReserveAsync(bars[2], DedupLookupScope.LiveIngress)).Status.Should().Be(DedupReservationStatus.PendingElsewhere);
            await ledger.CommitDurableAsync([a.Reservation, b.Reservation]);
            await ledger.CompactAsync();
        }
        await using var recovered = new PersistentDedupLedger(_root);
        await recovered.InitializeAsync();
        foreach (var item in bars)
            (await recovered.TryReserveAsync(item, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
        (await recovered.TryReserveAsync(reversion, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Reserved);
        (await recovered.TryReserveAsync(bars[0] with { Payload = first with { Feed = "other" } }, DedupLookupScope.LiveIngress))
            .Status.Should().Be(DedupReservationStatus.Reserved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevisionAfterSeal_ChangesNeitherDatasetIdentityNorSealedBytes(bool compressed)
    {
        var bars = Bars();
        var options = new StorageOptions { RootPath = _root, Compress = compressed };
        var store = new FileResearchWorkingSetStore(options);
        var date = DateOnly.FromDateTime(bars[0].Timestamp.UtcDateTime);
        await WriteAsync(options, bars[0]);
        var manifest = await store.SealAsync(new("original", ["PREF"], date, date), "researcher");
        var path = Path.Combine(_root, manifest.Entries.Single().RelativePath);
        var original = await File.ReadAllBytesAsync(path);
        await WriteAsync(options, bars[1]);
        (await File.ReadAllBytesAsync(path)).Should().Equal(original);
        (await store.GetAsync(manifest.WorkingSetId))!.ContentHash.Should().Be(manifest.ContentHash);
        var check = await store.VerifyAsync(manifest.WorkingSetId);
        check!.Modified.Should().BeEmpty();
        check.Unsealed.Should().ContainSingle("an old seal must refuse a wider replay");
        (await ReadAsync(new JsonlReplayer(path))).Should().ContainSingle().Which.Payload.Should().BeOfType<AggregateBarPayload>().Which.Should().Be((AggregateBarPayload)bars[0].Payload);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
        var projected = await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true });
        projected.Should().ContainSingle().Which.Payload.Should().BeOfType<AggregateBarPayload>().Which.Should().Be((AggregateBarPayload)bars[1].Payload);
        var current = await store.SealAsync(new("revised", ["PREF"], date, date), "researcher");
        current.Entries.Should().HaveCount(2);
        current.ContentHash.Should().NotBe(manifest.ContentHash);
        await WriteAsync(options, bars[2]);
        (await store.VerifyAsync(current.WorkingSetId))!.Modified.Should().BeEmpty();
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(3);
        var catalog = new Meridian.Storage.Services.StorageCatalogService(_root, options);
        (await catalog.RebuildCatalogAsync()).Success.Should().BeTrue();
        var indexed = catalog.GetFilesForDateRange(Time.UtcDateTime.Date, Time.UtcDateTime.Date).ToList();
        indexed.Should().HaveCount(3);
        indexed.Should().OnlyContain(file => file.EventType == "AggregateBar");
    }

    private static async Task WriteAsync(StorageOptions options, params MarketEvent[] events)
    {
        await using var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options));
        foreach (var item in events)
            await sink.AppendAsync(item);
        await sink.FlushAsync();
    }

    private static async Task<List<MarketEvent>> ReadAsync(JsonlReplayer reader)
    {
        var result = new List<MarketEvent>();
        await foreach (var item in reader.ReadEventsAsync())
            result.Add(item);
        return result;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectionsApplyOnce_CancellationRemovesEffectivePrint_AndRawReplayRemainsAuditable(bool early)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        if (early)
        {
            await client.FrameAsync(Correction);
            _trades.GetRecentTrades("PREF").Should().BeEmpty();
            _stats.TryGet("PREF").Should().BeNull();
            var amendment = (TradeAmendment)_publisher.PublishedEvents.Single().Payload;
            var index = new TradeLifecycle();
            index.Add(MarketDataSources.Alpaca, amendment);
            index.Resolve(MarketDataSources.Alpaca, amendment, []).Status.Should().Be(TradeDisposition.Unresolved);
        }
        await client.FrameAsync(Original);
        if (!early)
            _stats.TryGet("PREF")!.Volume.Should().Be(1000m);
        await client.FrameAsync(Correction, Correction, Original);
        var trade = _trades.GetRecentTrades("PREF").Should().ContainSingle().Subject;
        trade.Origin!.TradeId.Should().Be("127");
        trade.Origin.AmendmentId.Should().NotBeNull();
        (trade.Price * trade.Quantity - 25000m).Should().Be(-5200m);
        (trade.Quantity - 1000m).Should().Be(-200m);
        var stats = _stats.TryGet("PREF")!;
        stats.Volume.Should().Be(800);
        stats.TradeCount.Should().Be(1);
        stats.Vwap.Should().Be(24.75m);

        await client.FrameAsync(Cancel, Cancel, Correction, Original);
        _trades.GetRecentTrades("PREF").Should().BeEmpty();
        _stats.TryGet("PREF").Should().BeNull();
        var history = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment)
            .Select(e => e with
            {
                ReceivedAtUtc = Time.AddSeconds(e.Payload is Trade ? 1 :
                ((TradeAmendment)e.Payload).Action == "correction" ? 4 : 5)
            }).ToArray();
        history.Should().HaveCount(3);
        history.Single(e => e.Payload is Trade).Payload.As<Trade>().Size.Should().Be(1000);
        await WriteAsync(new StorageOptions { RootPath = _root }, history);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(3);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().BeEmpty();
        var corrected = await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true, KnownBy = Time.AddSeconds(4) });
        corrected.Should().ContainSingle().Which.Payload.As<Trade>().Quantity.Should().Be(800m);
        var before = await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true, KnownBy = Time.AddSeconds(2) });
        before.Should().ContainSingle().Which.Payload.As<Trade>().Quantity.Should().Be(1000m);
    }

    [Fact]
    public async Task ChainedCorrection_PreservesNativeNamespaceAndDoesNotCountAReplacementTwice()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        const string next = """{"T":"c","S":"PREF","x":"N","z":"A","oi":127,"op":24.75,"os":800,"ci":135,"cp":24,"cs":500,"t":"2026-12-07T14:30:08Z"}""";
        var otherVenue = Original.Replace("\"N\"", "\"Q\"", StringComparison.Ordinal);
        await client.FrameAsync(next, Original, otherVenue, Correction, next, Correction);
        var prints = _trades.GetRecentTrades("PREF");
        prints.Should().HaveCount(2);
        prints.Single(p => p.Venue == "Q").Quantity.Should().Be(1000);
        prints.Single(p => p.Venue == "N").Origin!.TradeId.Should().Be("135");
        _stats.TryGet("PREF")!.Volume.Should().Be(1500);
        prints.Sum(t => t.Quantity * t.Price).Should().Be(37000m);
    }

    [Fact]
    public async Task BadElement_EmitsCoverageEvidenceWithoutPoisoningRedeliveryOrDiscardingFrameTail()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        var second = Original.Replace("123,", "124,", StringComparison.Ordinal);
        var bad = second.Replace("1000", "\"not-a-size\"", StringComparison.Ordinal);
        var third = Original.Replace("123,", "125,", StringComparison.Ordinal);
        const string quote = """{"T":"q","S":"PREF","bp":24.80,"bs":300,"ap":25.20,"as":100,"t":"2026-12-07T14:30:01Z"}""";
        await client.FrameAsync(Original, bad, second, quote, third);
        var events = _publisher.PublishedEvents;
        events.Where(e => e.Payload is Trade).Select(e => e.Sequence).Should().Equal(123L, 124L, 125L);
        events.Where(e => e.Payload is BboQuotePayload).Should().ContainSingle();
        var rejected = events.Single(e => e.Payload is IntegrityEvent).Payload.As<IntegrityEvent>();
        rejected.ErrorCode.Should().Be(1011);
        rejected.Description.Should().Contain("Coverage uncertain").And.NotContain("not-a-size");
        var fourth = Original.Replace("123,", "126,", StringComparison.Ordinal);
        await client.FrameAsync(fourth.Replace("[\"@\"]", "[42]", StringComparison.Ordinal), fourth);
        _trades.GetRecentTrades("PREF").Should().HaveCount(4);
    }

    [Fact]
    public async Task UpdatedBar_ReplacesMinuteAndRetainsPartialDailyUpdateAsEvidenceOnly()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        client.SubscribeTrades(new SymbolConfig("PREF"));
        const string first = """{"T":"b","S":"PREF","o":25,"h":26,"l":24,"c":25,"v":1000,"vw":25,"n":10,"t":"2026-12-07T14:30:00Z"}""";
        const string revised = """{"T":"u","S":"PREF","o":25,"h":26,"l":24,"c":25.10,"v":1500,"vw":25,"n":12,"t":"2026-12-07T14:30:00Z"}""";
        await client.FrameAsync(first, revised, first.Replace("\"b\"", "\"d\"", StringComparison.Ordinal));
        var bars = _publisher.PublishedEvents.Where(AggregateRevision.IsStreaming).ToArray();
        bars.Should().HaveCount(3);
        bars.Last().Payload.As<AggregateBarPayload>().IsPartial.Should().BeTrue();
        await WriteAsync(new StorageOptions { RootPath = _root }, bars);
        var financial = await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true });
        financial.Should().ContainSingle().Which.Payload.As<AggregateBarPayload>().Close.Should().Be(25.10m);
    }

    [Theory]
    [InlineData("2026-12-06T21:30:00-05:00", "2026-12-07")]
    [InlineData("2026-12-07T01:30:00-05:00", "2026-12-07")]
    [InlineData("2026-12-07T19:30:00-05:00", "2026-12-07")]
    [InlineData("2026-12-07T20:59:59-05:00", "2026-12-07")]
    [InlineData("2026-12-07T21:00:00-05:00", "2026-12-08")]
    [InlineData("2026-11-29T21:30:00-05:00", "2026-11-29")]
    [InlineData("2026-12-04T21:30:00-05:00", "2026-12-04")]
    [InlineData("2027-03-14T21:30:00-04:00", "2027-03-15")]
    public void TradingDate_UsesEasternCutoverAndPreservesHistoricalDates(string at, string expected) =>
        UsEquityTradeDate.Resolve(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture))
            .Should().Be(DateOnly.Parse(expected, CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("2026-11-29T21:30:00-05:00", "2026-11-29")]
    [InlineData("2026-12-06T19:59:59-05:00", "2026-12-06")]
    [InlineData("2026-12-06T20:00:00-05:00", "2026-12-07")]
    [InlineData("2026-12-07T02:30:00Z", "2026-12-07")]
    [InlineData("2026-12-07T20:00:00-05:00", "2026-12-08")]
    [InlineData("2026-12-11T21:30:00-05:00", "2026-12-11")]
    [InlineData("2026-12-12T21:30:00-05:00", "2026-12-12")]
    [InlineData("2027-03-14T20:00:00-04:00", "2027-03-15")]
    public void AlpacaTradeDate_RollsAtTheOvernightAtsOpen(string at, string date) =>
        UsEquityTradeDate.ResolveAlpaca(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture))
            .Should().Be(DateOnly.Parse(date, CultureInfo.InvariantCulture));

    [Fact]
    public async Task Alpaca_AmendmentsAcrossMidnightRetainTheOvernightSessionAndReplay()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var monday = new DateOnly(2026, 12, 7);
        await client.FrameAsync(Original.Replace("14:30:00", "02:30:00"));
        _stats.TryGet("PREF")!.SessionDate.Should().Be(monday);
        await client.FrameAsync(Correction.Replace("14:30:04", "05:00:04"));
        _trades.GetRecentTrades("PREF").Should().ContainSingle().Which.Quantity.Should().Be(800);
        _stats.TryGet("PREF")!.Vwap.Should().Be(24.75m);
        await client.FrameAsync(Cancel.Replace("14:30:05", "05:00:05"));
        _trades.GetRecentTrades("PREF").Should().BeEmpty();
        var history = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        history.Should().HaveCount(3);
        history.Select(e => e.Payload).OfType<TradeAmendment>().Should().OnlyContain(a => a.TradingDate == monday);
        await WriteAsync(new StorageOptions { RootPath = _root }, history);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().BeEmpty();
    }

    [Fact]
    public void OvernightSequences_DoNotResetAtMidnight_TheyResetAtNineEastern()
    {
        var client = Polygon();
        client.SubscribeTrades(new SymbolConfig("PREF"));
        void Send(string at, long seq)
        {
            var ms = DateTimeOffset.Parse(at, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
            client.ProcessTestMessage($$"""[{"ev":"T","sym":"PREF","p":25,"s":1,"x":1,"t":{{ms}},"q":{{seq}}}]""");
        }
        Send("2026-12-06T21:30:00-05:00", 90);
        Send("2026-12-07T01:30:00-05:00", 1);
        Send("2026-12-07T19:30:00-05:00", 91);
        Send("2026-12-07T21:30:00-05:00", 1);
        _publisher.PublishedEvents.Where(e => e.Payload is Trade).Select(e => e.Sequence).Should().Equal(90L, 91L, 1L);
        _publisher.PublishedEvents.Where(e => e.Payload is IntegrityEvent).Should().ContainSingle();
        _stats.TryGet("PREF")!.SessionDate.Should().Be(new DateOnly(2026, 12, 8));
        _stats.TryGet("PREF")!.Volume.Should().Be(1);
    }

    [Fact]
    public async Task FractionalPrints_PreserveExactNotionalAndSeparateExecutionReportingAndSipClocks()
    {
        var client = Polygon();
        client.SubscribeTrades(new SymbolConfig("PREF"));
        client.ProcessTestMessage("""
            [{"ev":"T","sym":"PREF","p":25,"s":1,"ds":"0.50","t":1796653800123,"pt":1796653800100,"trft":1796653800120,"i":"1","x":4,"trfi":12,"q":1,"z":3},
             {"ev":"T","sym":"PREF","p":25,"s":1,"ds":1.25,"t":1796653800124,"i":"2","x":1,"q":2},
             {"ev":"T","sym":"PREF","p":25,"s":2,"ds":"2.750000","t":1796653800125,"i":"3","x":12,"q":3}]
            """);
        var printed = _publisher.PublishedEvents.Where(e => e.Type == MarketEventType.Trade).ToArray();
        printed.Should().HaveCount(3);
        _stats.TryGet("PREF")!.Volume.Should().Be(4.50m);
        _stats.TryGet("PREF")!.Vwap.Should().Be(25m);

        var options = new StorageOptions { RootPath = _root };
        await WriteAsync(options, printed);
        var trades = (await ReadAsync(new JsonlReplayer(_root))).Select(e => (Trade)e.Payload).ToArray();
        trades.Sum(p => p.Price * p.Quantity).Should().Be(112.50m);
        trades[0].Venue.Should().Be("FINRA_TRF");
        var native = trades[0].Origin!;
        native.IsOffExchange.Should().BeTrue();
        native.Exchange!.Mic.Should().BeNull();
        native.Exchange.Id.Should().Be(4);
        native.Exchange.ReferenceRevision.Should().StartWith("offline:");
        native.ReportingFacilityId.Should().Be(12);
        native.TradeId.Should().Be("1");
        native.Tape.Should().Be("3");
        (trades[0].Timestamp - native.ParticipantTime!.Value).Should().Be(TimeSpan.FromMilliseconds(23));
        (trades[0].Timestamp - native.ReportingFacilityTime!.Value).Should().Be(TimeSpan.FromMilliseconds(3));
        trades[1].Origin!.Exchange!.Mic.Should().Be("XASE");
        trades[2].Origin!.Exchange!.Mic.Should().Be("XNAS");

        await using (var parquet = new ParquetStorageSink(options))
            foreach (var item in printed)
                await parquet.AppendAsync(item);
        var file = Directory.GetFiles(_root, "*_trade_v2_*.parquet", SearchOption.AllDirectories).Single();
        await using var stream = File.OpenRead(file);
        await using var reader = await ParquetReader.CreateAsync(stream);
        using var group = reader.OpenRowGroupReader(0);
        var field = reader.Schema.GetDataFields().Single(f => f.Name == "PayloadJson");
        var column = await group.ReadColumnAsync((DataField)field);
        var restored = ((string[])column.Data).Select(json => JsonSerializer.Deserialize(json, MarketDataJsonContext.Default.MarketEvent)!);
        restored.Select(e => ((Trade)e.Payload).Quantity).Should().Equal(0.5m, 1.25m, 2.75m);
    }

    [Fact]
    public async Task ExactVolumes_ChangeContentIdentityWithoutRecertifyingLegacyQuantity()
    {
        var client = Polygon();
        client.SubscribeAggregates(new SymbolConfig("PREF"));
        const string bar = """[{"ev":"AM","sym":"PREF","o":25,"h":26,"l":24,"c":25,"v":4,"dv":"4.500001","av":12345,"dav":"12345.123456","vw":25,"s":1796653800000,"e":1796653860000,"n":3}]""";
        client.ProcessTestMessage(bar);
        client.ProcessTestMessage(bar.Replace("4.500001", "4.5000001", StringComparison.Ordinal));
        client.ProcessTestMessage(bar.Replace("4.500001", "invalid", StringComparison.Ordinal));
        var item = _publisher.PublishedEvents.Single(AggregateRevision.IsStreaming);
        var payload = (AggregateBarPayload)item.Payload;
        payload.ExactAccumulatedVolume.Should().Be(12345.123456m);
        payload.Quantity.Should().Be(4.500001m);
        (payload with { ExactVolume = 4.50m }).ContentHash().Should().NotBe(payload.ContentHash());
        var legacy = payload with { ExactVolume = null, ExactAccumulatedVolume = null, AccumulatedVolume = null, Feed = null };
        var row = FormattableString.Invariant($"aggregate|{Time.UtcTicks}|{Time.AddMinutes(1).UtcTicks}|25|26|24|25|4|25|3|1");
        BackfillBatchRevision.HashRow(item with { Payload = legacy }).Should().Be(Sha256Digest.ComputeUtf8(row));
        legacy.Quantity.Should().Be(4);
        legacy.ExactVolume.Should().BeNull();
        await WriteAsync(new StorageOptions { RootPath = _root }, item, item with { Payload = legacy });
        var restored = await ReadAsync(new JsonlReplayer(_root));
        restored.Select(e => ((AggregateBarPayload)e.Payload).ExactVolume).Should().Equal(4.500001m, null);
    }

    [Fact]
    public async Task RestTrades_PreserveFractionalEvidenceAndNanoseconds_AcrossInterfaceDispatch()
    {
        const string body = """
            {"status":"OK","results":[{"price":25,"size":1,"decimal_size":"0.500001","exchange":4,"trf_id":12,
              "id":"a","participant_timestamp":1796653800000000001,"sip_timestamp":1796653800000000123,
              "sequence_number":111,"trf_timestamp":1796653800000000066,"tape":3,"conditions":[12]}]}
            """;
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/v3/trades/PREF");
            request.RequestUri.Query.Should().Contain("timestamp.gte=1796653800000000000");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        IHistoricalDataProvider source = provider;
        source.SupportsTrades.Should().BeTrue();
        var result = await source.GetHistoricalTradesAsync("PREF", Time, Time.AddMinutes(1));
        result.Coverage!.Single().Status.Should().Be(HistoricalInstrumentCoverageStatus.Complete);
        var trade = result.Trades.Should().ContainSingle().Subject;
        trade.Quantity.Should().Be(0.500001m);
        trade.NotionalValue.Should().Be(12.500025m);
        trade.Origin!.SipNanoseconds.Should().Be(1796653800000000123L);
        trade.Origin.ParticipantNanoseconds.Should().Be(1796653800000000001L);
        trade.Origin.RetrievalDigest.Should().StartWith("sha256:");
        trade.Origin.IsOffExchange.Should().BeTrue();
    }

    [Fact]
    public void QuoteWithdrawals_RemoveAvailabilityAndDoNotRestoreStaleSpreads()
    {
        var client = Polygon();
        client.SubscribeMarketDepth(new SymbolConfig("PREF"));
        const string both = """[{"ev":"Q","sym":"PREF","bx":1,"ax":12,"bp":24.80,"bs":300,"ap":25.20,"as":100,"pt":1796653800000,"t":1796653800001,"q":10,"z":3,"c":1,"i":[2,3]}]""";
        client.ProcessTestMessage(both);
        _quotes.TryGet("PREF", out var quote).Should().BeTrue();
        quote!.Origin!.BidExchange!.Mic.Should().Be("XASE");
        quote.Origin.AskExchange!.Mic.Should().Be("XNAS");
        quote.Venue.Should().BeNull();
        quote.Origin.Indicators.Should().Equal(2, 3);
        quote.Origin.SizeUnit.Should().Be(QuoteSizeUnit.Shares);
        quote.MidPrice.Should().Be(25m);
        quote.Spread.Should().Be(0.40m);
        (quote.Spread / quote.MidPrice * 10000).Should().Be(160m);
        quote.IsFresh(Time.AddSeconds(10), TimeSpan.FromSeconds(1)).Should().BeFalse();

        client.ProcessTestMessage("""[{"ev":"Q","sym":"PREF","bx":1,"bp":24.8,"bs":300,"t":1796653800002,"q":11}]""");
        _quotes.TryGet("PREF", out var bidOnly).Should().BeTrue();
        bidOnly!.HasAsk.Should().BeFalse();
        bidOnly.HasBid.Should().BeTrue();
        bidOnly.MidPrice.Should().BeNull();
        client.ProcessTestMessage("""[{"ev":"Q","sym":"PREF","t":1796653800003,"q":12}]""");
        client.ProcessTestMessage(both);
        _quotes.TryGet("PREF", out var withdrawn).Should().BeTrue();
        withdrawn!.HasBid.Should().BeFalse();
        withdrawn.HasAsk.Should().BeFalse();
        withdrawn.Spread.Should().BeNull();
        withdrawn.MidPrice.Should().BeNull();
        withdrawn.SequenceNumber.Should().Be(12);
        client.ProcessTestMessage("""[{"ev":"Q","sym":"PREF","bp":1,"bs":1,"ap":2,"as":2,"t":1704067200000}]""");
        _publisher.PublishedEvents.Last().Payload.As<BboQuotePayload>().Origin!.SizeUnit.Should().Be(QuoteSizeUnit.RoundLots);
    }

    [Fact]
    public async Task PolygonAcknowledgment_CoversOnlyRequestedChannelsInTheCurrentGeneration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var client = Polygon();
        var confirmations = client.SubscriptionAcknowledgments;
        confirmations.Begin();
        const string success = """[{"ev":"status","status":"success","message":"subscribed to: T.PREF"}]""";
        client.ProcessTestMessage(success);
        confirmations.Request("T.PREF,AM.PREF");
        var waiting = confirmations.WaitAsync(["T.PREF", "AM.PREF"], timeout.Token);
        client.ProcessTestMessage("""[{"ev":"status","status":"success","message":"subscribed to: AM.PREF, Q.OTHER"}]""");
        waiting.IsCompleted.Should().BeFalse("an unsolicited success cannot pre-authorize a later request");
        client.ProcessTestMessage(success);
        var generation = await waiting;
        confirmations.IsCurrent(generation, ["T.PREF", "AM.PREF"]).Should().BeTrue();
        confirmations.Remove("T.PREF");
        confirmations.IsCurrent(generation, ["T.PREF"]).Should().BeFalse();
        confirmations.Request("T.PREF");
        var previous = confirmations.WaitAsync(["T.PREF"], timeout.Token);
        confirmations.Begin();
        await Assert.ThrowsAsync<InvalidOperationException>(() => previous);
        confirmations.Request("T.PREF");
        var denied = confirmations.WaitAsync(["T.PREF"], timeout.Token);
        client.ProcessTestMessage("""
            [{"ev":"status","status":"success","message":"subscribed to: T.PREF"},
             {"ev":"status","status":"error","message":"entitlement required"}]
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => denied);
    }

    [Fact]
    public void AggregateSetting_SharedWithExplicitSubscriptionsWithoutLosingTheRemainingOwner()
    {
        var client = Polygon();
        var trades = client.SubscribeTrades(new SymbolConfig("PREF"));
        client.SubscribedAggregateSymbols.Should().Equal("PREF");
        var bars = client.SubscribeAggregates(new SymbolConfig("PREF"));
        client.SubscribedAggregateSymbols.Should().Equal("PREF");
        client.UnsubscribeTrades(trades);
        client.SubscribedAggregateSymbols.Should().Equal("PREF");
        client.UnsubscribeAggregates(bars);
        client.SubscribedAggregateSymbols.Should().BeEmpty();
        client.ProviderCapabilities.SupportsMarketDepth.Should().BeFalse();
        client.ProviderCapabilities.SupportsRealtimeQuotes.Should().BeTrue();
    }

    [Fact]
    public async Task PublisherDenial_LeavesNativeTradeAndAmendmentRetryable()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        _publisher.SetReturnValue(false);
        await client.FrameAsync(Original);
        _stats.TryGet("PREF").Should().BeNull();
        _publisher.SetReturnValue(true);
        _publisher.Clear();
        await client.FrameAsync(Original, Original);
        _publisher.PublishedEvents.Count(e => e.Payload is Trade).Should().Be(1);
        _stats.TryGet("PREF")!.Volume.Should().Be(1000);
        _publisher.SetReturnValue(false);
        await client.FrameAsync(Correction);
        _stats.TryGet("PREF")!.Volume.Should().Be(1000);
        _publisher.SetReturnValue(true);
        _publisher.Clear();
        await client.FrameAsync(Correction, Correction);
        _publisher.PublishedEvents.Count(e => e.Payload is TradeAmendment).Should().Be(1);
        _stats.TryGet("PREF")!.Volume.Should().Be(800);
    }

    [Fact]
    public async Task LateAmendment_CannotEraseAnotherFeedsLastPriceAndSessionVolume()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction);
        var polygon = Polygon();
        polygon.SubscribeTrades(new SymbolConfig("PREF"));
        polygon.ProcessTestMessage("""[{"ev":"T","sym":"PREF","p":28,"s":20,"t":1796653805000,"i":"123","x":1,"q":1}]""");
        await client.FrameAsync(Cancel);
        _trades.GetRecentTrades("PREF").Should().ContainSingle().Which.Price.Should().Be(28);
        _stats.TryGet("PREF")!.Volume.Should().Be(20);
        _trades.GetOrderFlowSnapshot("PREF")!.StreamId.Should().EndWith(":live");
    }

    [Fact]
    public async Task RestatedReplay_ResolvesNextUtcDayCorrectionAndDuplicatesExactlyOnce()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original.Replace("14:30:00", "23:59:59", StringComparison.Ordinal),
            Correction.Replace("2026-12-07T14:30:04", "2026-12-08T00:00:01", StringComparison.Ordinal));
        var events = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, events[0], events[0], events[1]);
        var day = new DateOnly(2026, 12, 7);
        var effective = await ReadAsync(new JsonlReplayer(_root, new Dictionary<string, int> { ["PREF"] = 0 }, day, day)
        { EffectiveObservations = true });
        var trade = effective.Should().ContainSingle().Which.Payload.As<Trade>();
        (trade.Quantity * trade.Price).Should().Be(19800m);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(3);
    }

    [Fact]
    public async Task DailyVwapAndSessionBasis_AreBoundToReceiptAndSurviveParquet()
    {
        var day = DateOnly.FromDateTime(Time.UtcDateTime);
        var legacy = new HistoricalBar("PREF", day, 25, 26, 24, 25, 1000, "polygon");
        var window = new HistoricalAggregateWindow(UsEquityTradeDate.StartUtc(day), "1/day", TimeSpan.FromHours(23), "daily", false);
        var before = legacy with { AggregateWindow = window };
        var measured = before with
        {
            AggregateWindow = window with
            {
                Vwap = 24.999991m,
                VolumeSession = "full",
                VwapSession = "regular",
                PriceSession = "regular"
            }
        };
        var revised = measured with { AggregateWindow = measured.AggregateWindow! with { Vwap = 24.999992m } };
        var differentBasis = measured with { AggregateWindow = measured.AggregateWindow! with { VwapSession = "full" } };
        MarketEvent Event(HistoricalBar bar) => MarketEvent.HistoricalBar(Time, "PREF", bar, "polygon");
        string Hash(HistoricalBar bar) => BackfillBatchRevision.HashRow(Event(bar));
        static string Digest(HistoricalBar bar) => Meridian.ProviderSdk.Declarative.DeclarativeConnectorEvidence.ComputeBarsDigest([bar]);
        Hash(before).Should().Be(Hash(legacy));
        Digest(before).Should().Be(Digest(legacy));
        var cases = new[] { before, measured, revised, differentBasis };
        cases.Select(Hash).Should().OnlyHaveUniqueItems();
        cases.Select(Digest).Should().OnlyHaveUniqueItems();

        var options = new StorageOptions { RootPath = _root };
        await using (var sink = new ParquetStorageSink(options))
        {
            await sink.AppendAsync(Event(before));
            await sink.AppendAsync(Event(measured));
        }
        Directory.GetFiles(_root, "*_historicalbar_v2_*.parquet", SearchOption.AllDirectories).Should().ContainSingle();
        var file = Directory.GetFiles(_root, "*_historicalbar_v3_*.parquet", SearchOption.AllDirectories).Single();
        await using var stream = File.OpenRead(file);
        await using var reader = await ParquetReader.CreateAsync(stream);
        using var group = reader.OpenRowGroupReader(0);
        var column = await group.ReadColumnAsync(reader.Schema.GetDataFields().Single(f => f.Name == "PayloadJson"));
        var item = JsonSerializer.Deserialize(((string[])column.Data).Single(), MarketDataJsonContext.Default.MarketEvent);
        item!.Payload.As<HistoricalBar>().AggregateWindow.Should().Be(measured.AggregateWindow);
    }

    [Fact]
    public async Task WalRecovery_AfterFirstSealedPublication_RetainsOneRevisionAndCommitsTheReplay()
    {
        var bars = Bars();
        var capture = Path.Combine(_root, "capture");
        var options = new StorageOptions { RootPath = capture };
        var walPath = Path.Combine(_root, "wal");
        var ledgerPath = Path.Combine(_root, "ledger");
        Directory.CreateDirectory(walPath);
        Directory.CreateDirectory(ledgerPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var sync = new Meridian.Storage.Archival.WalOptions { SyncMode = Meridian.Storage.Archival.WalSyncMode.EveryWrite };
        await using (var log = new Meridian.Storage.Archival.WriteAheadLog(walPath, sync))
        {
            await log.InitializeAsync();
            foreach (var item in bars)
                await log.AppendAsync(item, item.Type.ToString());
            await log.FlushAsync();
        }

        // The sink and ledger flushed the first window. No corresponding WAL
        // checkpoint made it to disk, so all three records will be scanned again.
        await WriteAsync(options, bars[0]);
        await using (var first = new PersistentDedupLedger(ledgerPath))
        {
            await first.InitializeAsync();
            var reserved = await first.TryReserveAsync(bars[0], DedupLookupScope.LiveIngress, ct);
            await first.CommitDurableAsync([reserved.Reservation], ct);
        }
        var date = DateOnly.FromDateTime(Time.UtcDateTime);
        var store = new FileResearchWorkingSetStore(options);
        var seal = await store.SealAsync(new("prior", ["PREF"], date, date), "researcher");

        for (var restart = 0; restart < 2; restart++)
        {
            await using var ledger = new PersistentDedupLedger(ledgerPath);
            await ledger.InitializeAsync();
            var log = new Meridian.Storage.Archival.WriteAheadLog(walPath, sync);
            var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options));
            await using var pipeline = new EventPipeline(sink, capacity: 100, enablePeriodicFlush: false, wal: log, dedupLedger: ledger);
            await pipeline.RecoverAsync(ct);
            pipeline.RecoveredCount.Should().Be(restart == 0 ? 1 : 0);
        }

        (await store.VerifyAsync(seal.WorkingSetId))!.Modified.Should().BeEmpty();
        var history = await ReadAsync(new JsonlReplayer(capture));
        history.Select(e => AggregateRevision.From(e).RevisionId).Should().BeEquivalentTo(
            bars.Take(2).Select(e => AggregateRevision.From(e).RevisionId));
        var result = (await ReadAsync(new JsonlReplayer(capture) { EffectiveObservations = true })).Single();
        AggregateRevision.From(result).RetainedEventId.Should().Be(AggregateRevision.From(bars[1]).RetainedEventId);
        result.Payload.As<AggregateBarPayload>().Quantity.Should().Be(1500);
    }

    [Fact]
    public async Task ExchangeReference_AuthenticatedPageRetainsProvenanceWithoutInventingAnExecutionMic()
    {
        const string body = """
            {"status":"OK","count":3,"results":[
              {"id":1,"asset_class":"stocks","locale":"us","name":"NYSE American","mic":"XASE","operating_mic":"XNYS","type":"exchange"},
              {"id":4,"asset_class":"stocks","locale":"us","name":"FINRA facility one","type":"TRF","mic":"FINN"},
              {"id":4,"asset_class":"stocks","locale":"us","name":"FINRA facility two","type":"TRF","mic":"FINY"}]}
            """;
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.RequestUri!.AbsolutePath.Should().Be("/v3/reference/exchanges");
            request.RequestUri.Query.Should().Contain("asset_class=stocks").And.Contain("locale=us").And.Contain("apiKey=fixture");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var directory = await provider.LoadExchangesAsync(CancellationToken.None);
        var american = directory.Resolve(1, PolygonFeeds.Stocks)!;
        american.Name.Should().Be("NYSE American");
        american.OperatingMic.Should().Be("XNYS");
        american.ReferenceRevision.Should().Be("sha256:" + Sha256Digest.ComputeUtf8(body));
        var reporting = directory.Resolve(4, PolygonFeeds.Stocks)!;
        reporting.IsReportingFacility.Should().BeTrue();
        reporting.Mic.Should().BeNull();
        reporting.ReferenceRevision.Should().Be(american.ReferenceRevision);
        directory.Resolve(986, PolygonFeeds.Stocks)!.Mic.Should().BeNull();
    }

    [Fact]
    public async Task ExchangeReference_RejectsAnAttemptToLabelFinraAsNasdaq()
    {
        const string body = """
            {"status":"OK","count":1,"results":[
              {"id":4,"asset_class":"stocks","locale":"us","name":"Nasdaq","mic":"XNAS","type":"exchange"}]}
            """;
        using var handler = new StubHttpMessageHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        var fetch = () => provider.LoadExchangesAsync(CancellationToken.None);
        await fetch.Should().ThrowAsync<JsonException>();
    }

    [Fact]
    public async Task UncommittedBackup_CannotAlterPrimaryStateOrConsumeRedeliveryIds()
    {
        var active = false;
        var backup = new AlpacaFrameClient(_trades, _quotes);
        ((Meridian.Infrastructure.ISubscriptionReadiness)backup).BindPublicationGate(() => active);
        var primary = Polygon();
        ((Meridian.Infrastructure.ISubscriptionReadiness)primary).BindPublicationGate(() => !active);
        primary.SubscribeTrades(new SymbolConfig("PREF"));
        primary.SubscribeMarketDepth(new SymbolConfig("PREF"));
        primary.ProcessTestMessage("""
            [{"ev":"T","sym":"PREF","p":28,"s":20,"t":1796653800000,"i":"123","x":1,"q":1},
             {"ev":"Q","sym":"PREF","bp":27,"bs":10,"ap":29,"as":11,"t":1796653800000,"q":1}]
            """);
        _publisher.Clear();
        const string quote = """{"T":"q","S":"PREF","bp":23,"bs":2,"ap":25,"as":3,"t":"2026-12-07T14:30:02Z"}""";
        await backup.FrameAsync(Original, Correction, quote);
        _stats.TryGet("PREF")!.Last.Should().Be(28);
        _quotes.TryGet("PREF", out var latest).Should().BeTrue();
        latest!.MidPrice.Should().Be(28);
        _publisher.PublishedEvents.Should().HaveCount(3).And.OnlyContain(e => e.Type == MarketEventType.Integrity);
        _publisher.PublishedEvents.Select(e => (IntegrityEvent)e.Payload)
            .Should().OnlyContain(e => e.ErrorCode == 1012 && e.Description.Contains("sha256="));
        active = true;
        await backup.FrameAsync(Original, Correction, quote);
        _stats.TryGet("PREF")!.Last.Should().Be(24.75m);
        _quotes.TryGet("PREF", out latest).Should().BeTrue();
        latest!.MidPrice.Should().Be(24);
        primary.ProcessTestMessage("""[{"ev":"T","sym":"PREF","p":29,"s":20,"t":1796653805000,"i":"124","x":1,"q":2}]""");
        _stats.TryGet("PREF")!.Last.Should().Be(24.75m);
        _publisher.PublishedEvents.Last().Payload.As<IntegrityEvent>().ErrorCode.Should().Be(1012);
    }

    [Fact]
    public async Task SameTimestamp_AmendmentMaintainsArrivalOrderRatherThanSortingByExchangeLocalId()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        var second = Original.Replace("\"i\":123", "\"i\":2", StringComparison.Ordinal)
            .Replace("\"x\":\"N\"", "\"x\":\"V\"", StringComparison.Ordinal)
            .Replace("\"p\":25", "\"p\":26", StringComparison.Ordinal);
        await client.FrameAsync(Original, second, Correction);
        var stats = _stats.TryGet("PREF")!;
        stats.Open.Should().Be(24.75m);
        stats.Last.Should().Be(26);
        stats.High.Should().Be(26);
        stats.Low.Should().Be(24.75m);
        stats.Volume.Should().Be(1800);
        stats.Vwap.Should().Be(45800m / 1800m);
        var before = _publisher.PublishedEvents.Count(e => e.Type == MarketEventType.OrderFlow);
        await client.FrameAsync(Cancel.Replace("\"i\":127", "\"i\":999", StringComparison.Ordinal));
        _publisher.PublishedEvents.Count(e => e.Type == MarketEventType.OrderFlow).Should().Be(before);
        _stats.TryGet("PREF").Should().Be(stats);
        await client.FrameAsync(Cancel);
        _stats.TryGet("PREF")!.Volume.Should().Be(1000);
        _stats.TryGet("PREF")!.Open.Should().Be(26);
    }

    [Fact]
    public async Task CausalReplay_SortsEqualReceiptsByMonotonicOrderAcrossPhysicalRuns()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Correction, Cancel);
        var evidence = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        var at = Time.AddSeconds(12);
        await WriteAsync(new StorageOptions { RootPath = _root },
            evidence[0] with { ReceivedAtUtc = at, ReceivedAtMonotonic = 30 },
            evidence[1] with { ReceivedAtUtc = at, ReceivedAtMonotonic = 20 },
            evidence[2] with { ReceivedAtUtc = at, ReceivedAtMonotonic = 10 });
        var causal = await ReadAsync(new JsonlReplayer(_root, 1, 2) { OrderByReceipt = true });
        causal.Select(e => e.ReceivedAtMonotonic).Should().Equal(10, 20, 30);
        var mark = new TradeMarkProjection();
        causal.Any(mark.Apply).Should().BeFalse();
        (await ReadAsync(new JsonlReplayer(_root))).Select(e => e.ReceivedAtMonotonic).Should().Equal(30, 20, 10);
    }

    [Fact]
    public async Task SealingTheNextUtcDay_CoversAllRotationsOfItsCarryInPartition()
    {
        var bars = Bars();
        var options = new StorageOptions { RootPath = _root, Compress = false };
        var store = new FileResearchWorkingSetStore(options);
        var date = DateOnly.FromDateTime(Time.UtcDateTime);
        await WriteAsync(options, bars[0]);
        await store.SealAsync(new("one", ["PREF"], date, date), "researcher");
        await WriteAsync(options, bars[1] with { ReceivedAtUtc = Time.AddDays(1) });
        var manifest = await store.SealAsync(new("carry", ["PREF"], date.AddDays(1), date.AddDays(1)), "researcher");
        manifest.Entries.Should().HaveCount(2);
        var decision = await FileResearchWorkingSetStore.CheckReplayAsync(_root, manifest.WorkingSetId, ["PREF"], date.AddDays(1), date.AddDays(1));
        decision.Permitted.Should().BeTrue(decision.Reason);
        decision.VerifiedPartitions.Should().HaveCount(2);
        await WriteAsync(options, bars[2] with { ReceivedAtUtc = Time.AddDays(1).AddSeconds(1) });
        var replay = new JsonlReplayer(_root, new Dictionary<string, int> { ["PREF"] = 0 }, date.AddDays(1), date.AddDays(1))
        {
            OrderByReceipt = true,
            VerifiedPartitions = decision.VerifiedPartitions
        };
        var projected = (await ReadAsync(replay)).Should().ContainSingle().Which;
        projected.Payload.As<AggregateBarPayload>().Close.Should().Be(25.10m);
        File.Delete(Path.Combine(_root, manifest.Entries[0].RelativePath));
        (await store.VerifyAsync(manifest.WorkingSetId))!.Missing.Should().Contain(manifest.Entries[0].RelativePath);
    }

    [Fact]
    public async Task SameWindowFlow_ExchangeLocalIdsAndTwoDelayedCancellationsRemainDistinctAfterRestart()
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        const string a = """{"T":"t","S":"PREF","i":1,"x":"N","z":"A","p":25,"s":100,"t":"2026-12-07T14:30:00Z"}""";
        const string b = """{"T":"t","S":"PREF","i":1,"x":"Q","z":"A","p":24,"s":100,"t":"2026-12-07T14:30:01Z"}""";
        const string c = """{"T":"t","S":"PREF","i":2,"x":"N","z":"A","p":23,"s":100,"t":"2026-12-07T14:30:05Z"}""";
        const string x = """{"T":"x","S":"PREF","i":1,"x":"N","z":"A","p":25,"s":100,"a":"C","t":"2026-12-07T14:30:02Z"}""";
        const string y = """{"T":"x","S":"PREF","i":1,"x":"Q","z":"A","p":24,"s":100,"a":"C","t":"2026-12-07T14:30:02Z"}""";
        await client.FrameAsync(a, b, c, x, y, a, y, x);
        var flows = _publisher.PublishedEvents.Where(e => e.Payload is OrderFlowStatistics).ToArray();
        flows.Should().HaveCount(5);
        flows.Should().OnlyContain(e => e.ReceivedAtUtc != default);
        flows[^1].Timestamp.Should().Be(flows[^2].Timestamp);
        var snapshots = flows.Select(e => (OrderFlowStatistics)e.Payload).ToArray();
        snapshots.Select(s => s.CauseId).Should().OnlyHaveUniqueItems().And.NotContainNulls();
        snapshots.Select(s => s.UnknownVolume).Should().Equal(100m, 200m, 300m, 200m, 100m);
        snapshots[^2].VWAP.Should().Be(23.50m);
        snapshots[^1].VWAP.Should().Be(23m);
        var ledgerDirectory = Path.Combine(_root, "_dedup", "collector");
        await using (var ledger = new PersistentDedupLedger(ledgerDirectory))
        {
            await ledger.InitializeAsync();
            foreach (var flow in flows)
            {
                var reservation = await ledger.TryReserveAsync(flow, DedupLookupScope.LiveIngress);
                reservation.Status.Should().Be(DedupReservationStatus.Reserved);
                await ledger.CommitDurableAsync([reservation.Reservation]);
            }
        }

        await WriteAsync(new StorageOptions { RootPath = _root }, flows);
        var replay = await ReadAsync(new JsonlReplayer(_root) { OrderByReceipt = true });
        replay.Select(e => ((OrderFlowStatistics)e.Payload).CauseId).Should().Equal(snapshots.Select(s => s.CauseId));
        await using var recovered = new PersistentDedupLedger(ledgerDirectory);
        await recovered.InitializeAsync();
        foreach (var item in replay)
            (await recovered.TryReserveAsync(item, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"i\":0,")]
    [InlineData("\"i\":-1,")]
    public async Task EquityTradeWithoutUsableNativeId_IsRejectedBeforeItCanEnterMutableTotals(string invalid)
    {
        var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, Original.Replace("\"i\":123,", invalid, StringComparison.Ordinal), Correction);
        _publisher.PublishedEvents.Where(e => e.Payload is Trade).Should().ContainSingle();
        _publisher.PublishedEvents.Where(e => e.Payload is IntegrityEvent { ErrorCode: 1011 }).Should().ContainSingle();
        _stats.TryGet("PREF")!.Volume.Should().Be(800m);
        await client.FrameAsync(Cancel);
        _stats.TryGet("PREF").Should().BeNull();
        _trades.GetRecentTrades("PREF").Should().BeEmpty();
    }
}
