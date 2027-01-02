using System.Net;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Historical;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    // Massive's stock glossary sets Update Volume to No for exactly these
    // three modifiers. The actual auction has separate IDs and condition codes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Polygon_AuctionExecutionsKeepTheirQuantityWhileOfficialPricesRetainOnlyEvidence(bool delayed)
    {
        await using var socket = AssetClient("stocks", delayed);
        socket.SubscribeTrades(new("PREF"));
        socket.ProcessTestMessage("""
            [{"ev":"T","sym":"PREF","x":12,"i":"o","q":1,"z":3,"p":25,"s":100,"ds":"100.125","c":[17,9],"t":1796653800000},
             {"ev":"T","sym":"PREF","x":12,"i":"a","q":2,"z":3,"p":25,"s":100,"ds":"100.125","c":[16],"t":1796653800000},
             {"ev":"T","sym":"PREF","x":12,"i":"c","q":5,"z":3,"p":24,"s":20,"ds":"20.875","c":[8,9],"t":1796653800100},
             {"ev":"T","sym":"PREF","x":12,"i":"b","q":6,"z":3,"p":24,"s":20,"ds":"20.875","c":[15],"pt":1796653800095,"t":1796653800100},
             {"ev":"T","sym":"PREF","x":12,"i":"d","q":9,"z":3,"p":23,"s":0,"ds":"0","c":[38],"t":1796653800200}]
            """);
        var events = _publisher.PublishedEvents;
        events.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        events.Count(e => e.Type == MarketEventType.OrderFlow).Should().Be(2);
        var executions = events.Select(e => e.Payload).OfType<Trade>().ToArray();
        executions.Select(t => t.Origin!.TradeId).Should().Equal("o", "c");
        var stats = _stats.TryGet("PREF")!;
        stats.Volume.Should().Be(121m);
        stats.Vwap.Should().Be(3004.125m / 121m);
        var rows = events.Where(e => e.Type == MarketEventType.EquityPriceReport).ToArray();
        rows.Select(r => r.Sequence).Should().Equal(2L, 6L, 9L);
        await WriteAsync(new StorageOptions { RootPath = _root, Compress = delayed }, rows);
        var restored = await ReadAsync(new JsonlReplayer(_root, 1, 2));
        var reports = restored.Select(e => (EquityPriceReport)e.Payload).ToArray();
        reports.Select(r => r.ReportKind).Should().Equal(EquityPriceReportKind.OfficialOpen,
            EquityPriceReportKind.OfficialClose, EquityPriceReportKind.CorrectedConsolidatedClose);
        var feed = delayed ? "stocks:delayed" : "stocks:live";
        reports.Should().OnlyContain(r => r.Feed == feed && r.Origin!.Exchange!.Id == 12 && !r.IsHistorical);
        reports.Select(r => r.ExactReportedSize).Should().Equal(100.125m, 20.875m, 0m);
        var close = reports[1];
        close.Timestamp.Should().Be(close.Origin!.ParticipantTime!.Value.AddMilliseconds(5));
        close.Identity().Should().Be((close with { Venue = "EX_12" }).Identity());
        close.Identity().Should().NotBe((close with { ExactReportedSize = 20.875001m }).Identity());
        await using var ledger = new PersistentDedupLedger(Path.Combine(_root, "ledger"));
        restored.Select(ledger.GetIdentity).Should().Equal(rows.Select(ledger.GetIdentity));
        restored.Select(ledger.GetIdentity).Distinct().Should().HaveCount(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StockFeeds_OvernightCopiesRemainDistinctOnRestartAndCannotDoubleChartVolume(bool delayedFirst)
    {
        // Sunday 21:30 ET and Monday 00:00 ET belong to Monday. The next
        // sequence reset is valid at Monday 21:00 ET, the start of Tuesday.
        foreach (var delayed in new[] { delayedFirst, !delayedFirst })
        {
            await using var socket = AssetClient("stocks", delayed);
            socket.SubscribeTrades(new("PREF"));
            socket.ProcessTestMessage("""
                [{"ev":"T","sym":"PREF","x":12,"i":"a","q":90,"z":3,"p":25,"s":20,"ds":"20.125","t":1796610600000},
                 {"ev":"T","sym":"PREF","x":12,"i":"b","q":91,"z":3,"p":25,"s":20,"ds":"20.125","c":[15],"t":1796610600000},
                 {"ev":"T","sym":"PREF","x":4,"i":"x","q":1,"z":3,"p":26,"s":99,"t":1796619600000},
                 {"ev":"T","sym":"PREF","x":1,"i":"c","q":1,"z":3,"p":27,"s":0,"ds":"0.875","t":1796695200000}]
                """);
        }

        var events = _publisher.PublishedEvents;
        events.Select(e => e.Payload).OfType<IntegrityEvent>().Select(i => i.StreamId).Should().Equal("x", "x");
        var rows = events.Where(e => e.Payload is Trade or EquityPriceReport).ToArray();
        rows.Should().HaveCount(6);
        _stats.TryGet("PREF")!.Volume.Should().Be(0.875m);

        var directory = PipelineDurabilityPaths.DedupDirectory(_root, PipelineWorkload.Collector);
        await using (var ledger = new PersistentDedupLedger(directory))
        {
            await ledger.InitializeAsync();
            var held = new List<DedupReservation>();
            foreach (var row in rows)
            {
                var entry = await ledger.TryReserveAsync(row, DedupLookupScope.LiveIngress);
                entry.Status.Should().Be(DedupReservationStatus.Reserved);
                held.Add(entry.Reservation);
            }
            await WriteAsync(new StorageOptions { RootPath = _root, Compress = delayedFirst }, rows);
            await ledger.CommitDurableAsync(held);
        }

        var replay = await ReadAsync(new JsonlReplayer(_root));
        replay.Should().HaveCount(6);
        await using var reopened = new PersistentDedupLedger(directory);
        await reopened.InitializeAsync();
        foreach (var row in replay)
            (await reopened.TryReserveAsync(row, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
        foreach (var feed in new[] { "stocks:live", "stocks:delayed" })
        {
            var prints = replay.Select(r => r.Payload).OfType<Trade>().Where(t => t.Origin!.Feed == feed).ToArray();
            prints.Select(t => t.Origin!.TradingDate).Should().Equal(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 8));
            prints.Sum(t => t.Quantity).Should().Be(21m);
            replay.Select(r => r.Payload).OfType<EquityPriceReport>().Should().ContainSingle(p => p.Feed == feed);
        }

        var chart = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("PREF", 1));
        chart.Success.Should().BeFalse();
        chart.Bars.Should().BeEmpty();
        chart.FileFailures.Should().ContainSingle().Which.Error.Should().Contain("incompatible feeds");
    }

    [Fact]
    public async Task Polygon_HistoricalPriceReportsShareThePageLimitAndRetainNanosecondProvenance()
    {
        const string body = """
            {"status":"OK","results":[
             {"exchange":12,"id":"first","tape":3,"price":25,"size":0,"decimal_size":"0","conditions":[38],
              "sequence_number":1,"sip_timestamp":1796653800000000001},
             {"exchange":12,"id":"close","tape":3,"price":25,"size":100,"decimal_size":"100.125","conditions":[8,9],
              "sequence_number":3,"sip_timestamp":1796653800000000010},
             {"exchange":12,"id":"price","tape":3,"price":25,"size":100,"decimal_size":"100.125","conditions":[15],
              "sequence_number":4,"sip_timestamp":1796653800000000081,"participant_timestamp":1796653800000000075}]}
            """;
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(body) });
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider("fixture", http);
        IHistoricalDataProvider source = provider;
        var bounded = await source.GetHistoricalTradesAsync("PREF", Time, Time.AddMinutes(1), limit: 1);
        bounded.Trades.Should().BeEmpty();
        bounded.TotalCount.Should().Be(0);
        bounded.Coverage.Should().ContainSingle().Which.Status.Should().Be(HistoricalInstrumentCoverageStatus.Truncated);
        bounded.PriceReports.Should().ContainSingle().Which.NativeId.Should().Be("first");
        var full = await source.GetHistoricalTradesAsync("PREF", Time, Time.AddMinutes(1));
        full.TotalCount.Should().Be(1);
        full.Trades.Should().ContainSingle().Which.NotionalValue.Should().Be(2503.125m);
        full.Coverage.Should().ContainSingle().Which.ObservationCount.Should().Be(3);
        full.PriceReports.Should().HaveCount(2);
        var report = full.PriceReports![1];
        report.IsHistorical.Should().BeTrue();
        report.Origin!.RetrievalDigest.Should().NotBeNullOrWhiteSpace();
        report.NanosecondRemainder.Should().Be(81);
        report.Origin.ParticipantNanoseconds.Should().Be(1796653800000000075);
        report.Origin.SipNanoseconds.Should().Be(1796653800000000081);
        report.ExactReportedSize.Should().Be(100.125m);
        report.Identity().Should().Be((report with { Origin = report.Origin with { RetrievalDigest = "another-page" } }).Identity());
        report.Identity().Should().NotBe((report with { Origin = report.Origin with { ParticipantNanoseconds = 1796653800000000076 } }).Identity());
    }

    [Fact]
    public async Task Polygon_PriceReportReservesItsSparseTickerSequenceOnlyAfterPublication()
    {
        await using var socket = Polygon();
        socket.SubscribeTrades(new("PREF"));
        const string report = """[{"ev":"T","sym":"PREF","x":12,"i":"a","q":15,"z":3,"p":25,"s":100,"c":[16],"t":1796653800100}]""";
        _publisher.SetReturnValue(false);
        socket.ProcessTestMessage(report);
        _publisher.SetReturnValue(true);
        _publisher.Clear();
        socket.ProcessTestMessage(report);
        socket.ProcessTestMessage("""
            [{"ev":"T","sym":"PREF","x":1,"i":"b","q":15,"z":3,"p":25,"s":100,"c":[19],"t":1796653800200},
             {"ev":"T","sym":"PREF","x":1,"i":"c","q":17,"z":3,"p":25,"s":80,"c":[19],"t":1796653800300},
             {"ev":"T","sym":"PREF","x":12,"i":"d","q":16,"z":3,"p":25,"s":100,"c":[15],"t":1796653800400}]
            """);
        var events = _publisher.PublishedEvents;
        events.Should().ContainSingle(e => e.Type == MarketEventType.EquityPriceReport);
        events.Select(e => e.Payload).OfType<IntegrityEvent>().Select(i => i.SequenceNumber).Should().Equal(15L, 16L);
        events.Select(e => e.Payload).OfType<Trade>().Should().ContainSingle().Which.SequenceNumber.Should().Be(17L);
        _stats.TryGet("PREF")!.Volume.Should().Be(80m);
    }

    [Fact]
    public async Task Polygon_AmbiguousPriceAnnouncementNeverSuppressesTheFollowingTrade()
    {
        await using var socket = Polygon();
        socket.SubscribeTrades(new("PREF"));
        socket.ProcessTestMessage("""
            [{"ev":"T","sym":"PREF","x":12,"i":"a","q":1,"z":3,"p":25,"s":100,"c":[15,16],"t":1796653800000},
             {"ev":"T","sym":"PREF","x":12,"i":"b","q":2,"z":3,"p":25,"s":100,"c":[19],"t":1796653800100}]
            """);
        var events = _publisher.PublishedEvents;
        events.Should().ContainSingle(e => e.Type == MarketEventType.Integrity);
        events.Should().NotContain(e => e.Type == MarketEventType.EquityPriceReport);
        events.Select(e => e.Payload).OfType<Trade>().Should().ContainSingle().Which.Origin!.TradeId.Should().Be("b");
    }

    [Theory]
    [InlineData("15")]
    [InlineData("16")]
    [InlineData("38")]
    public async Task Polygon_LegacyReportFilteringRequiresStockProvenance(string code)
    {
        var source = MarketDataSources.Polygon;
        var origin = new TradeOrigin("stocks:live", new DateOnly(2026, 12, 7), "a", "3");
        var legacy = new Trade(Time, "PREF", 25m, 100, AggressorSide.Unknown, 1, Venue: "XNAS", RawConditions: [code])
        { Origin = origin };
        var rest = new HistoricalTrade("PREF", Time, "XNAS", 25, 100, "b", [code], "3", "polygon")
        { Origin = origin with { Feed = "stocks:rest", TradeId = "b" } };
        var option = legacy with { Origin = origin with { Feed = "options:live" } };
        NativeTradeIndex.IsPriceReport(source, option).Should().BeFalse();
        NativeTradeIndex.IsPriceReport(source, legacy with { Origin = origin with { Feed = "stocks" } }).Should().BeTrue();
        NativeTradeIndex.IsPriceReport(source, legacy with { Origin = origin with { Feed = "unknown" } }).Should().BeFalse();
        NativeTradeIndex.IsPriceReport(source, legacy with { Origin = origin with { Feed = "crypto:live" } }).Should().BeFalse();
        var original = MarketEvent.Trade(Time, "PREF", legacy, source);
        var history = new MarketEvent(Time, "PREF", MarketEventType.HistoricalTrade, rest, 2, "polygon");
        await WriteAsync(new StorageOptions { RootPath = _root }, original, history);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(2);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().BeEmpty();
    }
}
