using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Replay;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Providers;

public sealed partial class StreamingObservationIntegrityTests
{
    // Same source instant. Only the closing transaction contributes shares.
    private const string CorrectedClose = """{"T":"t","S":"PREF","i":51,"x":"P","z":"B","p":25.10,"s":0,"c":[" ","9"],"t":"2026-12-08T01:00:00.000000081Z"}""";
    private const string OfficialClose = """{"T":"t","S":"PREF","i":52,"x":"P","z":"B","p":25.10,"s":500000,"c":[" ","M"],"t":"2026-12-08T01:00:00.000000081Z"}""";
    private const string ClosingTrade = """{"T":"t","S":"PREF","i":53,"x":"P","z":"B","p":25,"s":120,"c":[" ","6"],"t":"2026-12-08T01:00:00.000000081Z"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alpaca_PriceReportsSurviveRestartWithoutExecutionVolumeOrSessionRoll(bool compressed)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(Original, CorrectedClose, OfficialClose, OfficialClose);
        var raw = _publisher.PublishedEvents;
        raw.Count(e => e.Type == MarketEventType.Trade).Should().Be(1);
        raw.Count(e => e.Type == MarketEventType.OrderFlow).Should().Be(1);
        raw.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        _trades.GetRecentTrades("PREF").Should().ContainSingle();
        var stats = _stats.TryGet("PREF")!;
        stats.SessionDate.Should().Be(new DateOnly(2026, 12, 7));
        stats.Volume.Should().Be(1000m);
        stats.Vwap.Should().Be(25m);

        var reports = raw.Where(e => e.Type == MarketEventType.EquityPriceReport).ToArray();
        reports.Should().HaveCount(3);
        var admitted = new List<MarketEvent>();
        var ledgerPath = Path.Combine(_root, "ledger");
        await using (var ledger = new PersistentDedupLedger(ledgerPath))
        {
            await ledger.InitializeAsync();
            foreach (var item in reports)
            {
                var result = await ledger.TryReserveAsync(item, DedupLookupScope.LiveIngress);
                if (result.Status == DedupReservationStatus.Duplicate)
                    continue;
                result.Status.Should().Be(DedupReservationStatus.Reserved);
                await ledger.CommitDurableAsync([result.Reservation]);
                admitted.Add(item);
            }
            await ledger.CompactAsync();
        }
        admitted.Should().Equal(reports.Take(2));
        var data = Path.Combine(_root, "data");
        await WriteAsync(new StorageOptions { RootPath = data, Compress = compressed }, admitted.ToArray());
        var restored = await ReadAsync(new JsonlReplayer(data));
        restored.Should().HaveCount(2);
        await using var restarted = new PersistentDedupLedger(ledgerPath);
        await restarted.InitializeAsync();
        foreach (var row in restored)
        {
            row.Source.Should().Be(MarketDataSources.Alpaca);
            (await restarted.TryReserveAsync(row, DedupLookupScope.LiveIngress)).Status.Should().Be(DedupReservationStatus.Duplicate);
            var report = row.Payload.Should().BeOfType<EquityPriceReport>().Which;
            report.IsHistorical.Should().BeFalse();
            report.Price.Should().Be(25.10m);
            report.NanosecondRemainder.Should().Be(81);
            report.Feed.Should().Be("sip");
            report.Conditions[0].Should().Be(" ");
            report.Identity().Should().NotBe((report with { ReportedSize = report.ReportedSize + 1 }).Identity());
            report.Identity().Should().NotBe((report with { Feed = "delayed_sip" }).Identity());
        }
        var kinds = restored.Select(e => (EquityPriceReport)e.Payload).ToDictionary(r => r.ReportKind);
        kinds[EquityPriceReportKind.CorrectedConsolidatedClose].ReportedSize.Should().Be(0);
        kinds[EquityPriceReportKind.OfficialClose].ReportedSize.Should().Be(500000);
    }

    [Fact]
    public async Task Alpaca_OfficialOpenIsNotAnOpeningTradeAndInvalidZeroDoesNotSuppressClosingTrade()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var official = OfficialClose.Replace("\"M\"", "\"Q\"");
        var opening = Original.Replace("\"@\"", "\"O\"");
        await client.FrameAsync(opening, official, CorrectedClose.Replace("\"9\"", "\"T\""), ClosingTrade);
        var items = _publisher.PublishedEvents;
        items.Select(e => e.Payload).OfType<Trade>().Select(t => t.Size).Should().Equal(1000L, 120L);
        items.Should().ContainSingle(e => e.Type == MarketEventType.Integrity);
        items.Select(e => e.Payload).OfType<EquityPriceReport>().Should().ContainSingle()
            .Which.ReportKind.Should().Be(EquityPriceReportKind.OfficialOpen);
        client.GetConnectionDiagnosticsSnapshot().ParseFailures.Should().Be(1);
    }

    [Theory]
    [InlineData("O", "Q", EquityPriceReportKind.OfficialOpen)]
    [InlineData("6", "M", EquityPriceReportKind.OfficialClose)]
    public async Task Alpaca_AuctionAndItsOfficialPriceShareEconomicsButOnlyTheTradeExecutes(
        string execution, string condition, EquityPriceReportKind kind)
    {
        // The wire format distinguishes T from t and S from s.
        static string Row(long id, string[] codes, string time) => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["T"] = "t",
            ["S"] = "PREF",
            ["i"] = id,
            ["x"] = "Q",
            ["z"] = "C",
            ["p"] = 24.75m,
            ["s"] = 800,
            ["c"] = codes,
            ["t"] = time
        });
        var window = kind == EquityPriceReportKind.OfficialOpen ? Time : Time.AddHours(6.5);
        var minute = window.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var auction = Row(70, ["@", execution, "X"], minute + ":00.456789012Z");
        var official = Row(71, ["@", condition], minute + ":00.456805012Z");
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        await client.FrameAsync(auction, official, auction, official);
        var events = _publisher.PublishedEvents;
        events.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        events.Select(e => e.Payload).OfType<Trade>().Should().ContainSingle().Which.Origin!.TradeId.Should().Be("70");
        var stats = _stats.TryGet("PREF")!;
        stats.Volume.Should().Be(800m);
        stats.Vwap.Should().Be(24.75m);
        events.Select(e => e.Payload).OfType<OrderFlowStatistics>().Should().ContainSingle();

        using var handler = new StubHttpMessageHandler(_ => PricePage([auction, official], null));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", feed: "sip", httpClient: http, rateLimitPerMinute: 60000);
        var result = await provider.GetHistoricalTradesAsync("PREF", window, window.AddMinutes(1));
        result.Trades.Should().ContainSingle().Which.NotionalValue.Should().Be(19800m);
        var report = result.PriceReports.Should().ContainSingle().Which;
        report.NativeId.Should().Be("71");
        report.ReportKind.Should().Be(kind);
        report.ReportedSize.Should().Be(800);
        report.Timestamp.Should().Be(result.Trades[0].Timestamp.AddTicks(160));
        report.NanosecondRemainder.Should().Be(12);
    }

    [Fact]
    public async Task Alpaca_HistoricalPriceReportsConsumePageBudgetButNeverBecomeExecutions()
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            var next = request.RequestUri!.Query.Contains("page_token=", StringComparison.Ordinal);
            return PricePage(next ? [OfficialClose, ClosingTrade] : [CorrectedClose], next ? null : "remaining");
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", feed: "sip", httpClient: http, rateLimitPerMinute: 60000);
        var bounded = await provider.GetHistoricalTradesAsync("PREF", Time, Time.AddDays(1), limit: 1);
        bounded.HasMore.Should().BeTrue();
        bounded.Trades.Should().BeEmpty();
        bounded.TotalCount.Should().Be(0);
        bounded.Coverage.Should().ContainSingle().Which.Status.Should().Be(HistoricalInstrumentCoverageStatus.Truncated);
        bounded.PriceReports.Should().ContainSingle().Which.NativeId.Should().Be("51");

        var all = await provider.GetHistoricalTradesAsync("PREF", Time, Time.AddDays(1));
        handler.CallCount.Should().Be(3);
        all.TotalCount.Should().Be(1);
        all.Trades.Should().ContainSingle().Which.NotionalValue.Should().Be(3000m);
        all.Coverage.Should().ContainSingle().Which.ObservationCount.Should().Be(3);
        all.PriceReports!.Select(p => p.ReportedSize).Should().Equal(0L, 500000L);
        all.PriceReports.Should().OnlyContain(p => p.IsHistorical && p.Venue == "P" && p.Tape == "B" && p.NanosecondRemainder == 81);
        all.PriceReports![0].Identity().Should().Be(bounded.PriceReports![0].Identity());

        var rows = all.PriceReports.Select(r =>
        {
            var dto = Meridian.Contracts.Domain.Events.MarketEventDto.CreateEquityPriceReport(r, provider.Name);
            return new MarketEvent(dto.Timestamp, dto.Symbol, dto.Type, dto.Payload, dto.Sequence, dto.Source);
        }).ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, rows);
        var restored = await ReadAsync(new JsonlReplayer(_root));
        restored.Select(e => e.Payload).Should().BeEquivalentTo(all.PriceReports);
    }

    [Fact]
    public async Task Alpaca_PriceOnlyMinuteIsObservedAndOrdinaryTradesStillRequirePositiveSize()
    {
        var input = new[] { CorrectedClose, OfficialClose };
        using var handler = new StubHttpMessageHandler(_ => PricePage(input, null));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture", "fixture", feed: "sip", httpClient: http, rateLimitPerMinute: 60000);
        var result = await provider.GetHistoricalTradesAsync("PREF", Time, Time.AddDays(1));
        result.TotalCount.Should().Be(0);
        result.HasMore.Should().BeFalse();
        result.PriceReports.Should().HaveCount(2);
        result.Coverage.Should().ContainSingle().Which.ProvesNoActivity.Should().BeFalse();
        foreach (var invalid in new[]
        {
            CorrectedClose.Replace("\"9\"", "\"I\""),
            CorrectedClose.Replace("\"B\"", "\"O\""),
            CorrectedClose.Replace("\"9\"", "\"M\",\"9\""),
            CorrectedClose.Replace("\"s\":0", "\"s\":-1"),
            CorrectedClose.Replace("\"i\":51,", "")
        })
        {
            input = [invalid, ClosingTrade];
            var request = () => provider.GetHistoricalTradesAsync("PREF", Time, Time.AddDays(1));
            await request.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
        }
    }

    [Theory]
    [InlineData("M")]
    [InlineData("Q")]
    [InlineData("9")]
    public async Task Alpaca_LegacyReportsAreRawEvidenceWithoutChangingMarksOrEffectiveHistory(string condition)
    {
        var source = MarketDataSources.Alpaca;
        var date = DateOnly.FromDateTime(Time.UtcDateTime);
        var origin = new TradeOrigin("sip", date, "1", "B");
        var execution = new Trade(Time, "PREF", 25m, 100, AggressorSide.Unknown, 1, Venue: "P") { Origin = origin };
        var report = new Trade(Time.AddSeconds(1), "PREF", 24m, 500000, AggressorSide.Unknown, 2,
            Venue: "P", RawConditions: [" ", condition])
        { Origin = origin with { TradeId = "2" } };
        var historical = new HistoricalTrade("PREF", report.Timestamp, "P", report.Price, report.Size,
            "2", [" ", condition], "B")
        { Origin = report.Origin };
        var flow = new OrderFlowStatistics(report.Timestamp, "PREF", 0, 0, 500000m, 24m, 0, 1, 2)
        {
            CauseId = report.NativeIdentity()
        };
        var executionFlow = new OrderFlowStatistics(Time, "PREF", 0, 0, 100m, 25m, 0, 1, 1)
        {
            CauseId = execution.NativeIdentity()
        };
        var events = new[]
        {
            MarketEvent.Trade(Time, "PREF", execution, source),
            MarketEvent.OrderFlow(report.Timestamp, "PREF", flow, source),
            MarketEvent.Trade(report.Timestamp, "PREF", report, source),
            new MarketEvent(report.Timestamp, "PREF", MarketEventType.HistoricalTrade, historical, 2, "alpaca"),
            MarketEvent.OrderFlow(Time, "PREF", executionFlow, source)
        };
        var marks = new TradeMarkProjection();
        marks.Apply(events[0]).Should().BeTrue();
        marks.Apply(events[1]).Should().BeFalse();
        marks.Apply(events[2]).Should().BeFalse();
        marks.Current.Should().Be(execution);
        var lifecycle = new TradeLifecycle();
        lifecycle.Resolve(source, report).Status.Should().Be(TradeDisposition.PriceReport);
        lifecycle.Resolve(MarketDataSources.Polygon, report).Effective.Should().NotBeNull();
        lifecycle.Resolve(source, report with { Origin = origin with { Feed = "opra" } }).Effective.Should().NotBeNull();

        await WriteAsync(new StorageOptions { RootPath = _root }, events);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(5);
        var effective = await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true });
        effective.Should().HaveCount(2);
        effective.Select(row => row.Payload).OfType<Trade>().Should().ContainSingle().Which.Should().BeEquivalentTo(execution);
        effective.Select(row => row.Payload).OfType<OrderFlowStatistics>().Should().ContainSingle().Which.Should().Be(executionFlow);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LegacyPriceReport_WithholdsAffectedRollingFlowOnlyWithinItsWindow(bool polygon, bool causal)
    {
        var source = polygon ? MarketDataSources.Polygon : MarketDataSources.Alpaca;
        var origin = new TradeOrigin(polygon ? "stocks:live" : "sip", DateOnly.FromDateTime(Time.UtcDateTime),
            "1", polygon ? "3" : "B");
        var report = new Trade(Time, "PREF", 24m, 500000, AggressorSide.Unknown, 1, Venue: polygon ? "XNAS" : "P",
            RawConditions: [polygon ? "15" : "M"])
        { Origin = origin };
        var sale = new Trade(Time.AddSeconds(1), "PREF", 25m, 100, AggressorSide.Unknown, 2, Venue: report.Venue)
        { Origin = origin with { TradeId = "2" } };
        var old = MarketEvent.Trade(Time, "PREF", report, source) with { ReceivedAtUtc = Time.AddSeconds(2) };
        var execution = MarketEvent.Trade(sale.Timestamp, "PREF", sale, source) with { ReceivedAtUtc = Time.AddSeconds(3) };
        MarketEvent Summary(int sequence, DateTimeOffset at, DateTimeOffset received, decimal quantity, string provider)
        {
            var stats = new OrderFlowStatistics(at, "PREF", 0, 0, quantity, 25, 0,
                (ushort)(quantity > 100 ? 2 : 1), sequence)
            { CauseId = sale.NativeIdentity() };
            return MarketEvent.OrderFlow(at, "PREF", stats, provider) with { ReceivedAtUtc = received };
        }
        var end = Time.AddSeconds(10);
        var flows = new[]
        {
            Summary(1, Time, Time.AddSeconds(1), 100, source),
            Summary(2, sale.Timestamp, Time.AddSeconds(3), 500100, source),
            Summary(3, sale.Timestamp, Time.AddSeconds(3), 100, "OTHER"),
            Summary(4, end, end, 500100, source),
            Summary(5, end.AddTicks(1), end.AddTicks(1), 100, source)
        };
        await WriteAsync(new StorageOptions { RootPath = _root, Compress = polygon }, [.. flows, execution, old]);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(7);
        var replay = await ReadAsync(new JsonlReplayer(_root, 1, 2)
        { OrderByReceipt = causal, EffectiveObservations = !causal });
        replay.Select(e => e.Payload).OfType<Trade>().Should().ContainSingle().Which.Quantity.Should().Be(100m);
        replay.Select(e => e.Payload).OfType<OrderFlowStatistics>().Select(t => t.SequenceNumber).Should().Equal(1L, 3L, 5L);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, true, true)]
    public async Task LegacyCorrectionToOfficialPrice_WithholdsItsFlowAndLaterContaminatedSummaries(
        bool causal, bool early, bool chained, bool lateLink)
    {
        const string source = MarketDataSources.Alpaca;
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var priceOnly = Correction.Replace("\"cc\":[\"@\"]", "\"cc\":[\"M\"]");
        await client.FrameAsync(Original, priceOnly);
        var original = _publisher.PublishedEvents.Single(e => e.Payload is Trade);
        var sale = (Trade)original.Payload;
        var announcement = _publisher.PublishedEvents.Single(e => e.Payload is TradeAmendment);
        var current = (TradeAmendment)announcement.Payload;
        current.CorrectedPriceReport.Should().Be(EquityPriceReportKind.OfficialClose);
        // Reconstruct the envelopes that preceded price-report classification.
        var legacy = current with { CorrectedPriceReport = null };
        legacy.Identity().Should().Be(current.Identity());
        var start = sale.Timestamp;
        var at = start.AddSeconds(4);
        var until = start.AddSeconds(10);
        var second = new Trade(at.AddSeconds(1), "PREF", 25m, 100, AggressorSide.Unknown, 2, Venue: sale.Venue)
        { Origin = sale.Origin! with { TradeId = "200" } };
        var evidence = new List<MarketEvent>
        {
            original with { ReceivedAtUtc = early ? at : start, ReceivedAtMonotonic = 2 },
            MarketEvent.Trade(second.Timestamp, "PREF", second, source) with { ReceivedAtUtc = second.Timestamp }
        };
        if (chained)
        {
            var prior = legacy with
            {
                CorrectedId = "125",
                CorrectedConditions = ["@"],
                CorrectedPrice = 25m,
                CorrectedSize = 1000,
                Timestamp = start.AddSeconds(1)
            };
            evidence.Add(announcement with
            {
                Payload = prior,
                Timestamp = prior.Timestamp,
                ReceivedAtUtc = lateLink ? at : prior.Timestamp,
                ReceivedAtMonotonic = 2
            });
            legacy = legacy with { OriginalId = "125" };
        }
        evidence.Add(announcement with
        {
            Payload = legacy,
            ReceivedAtUtc = early || lateLink ? start.AddSeconds(3) : at,
            ReceivedAtMonotonic = 2
        });
        MarketEvent Summary(int n, DateTimeOffset time, string cause, decimal volume, long order = 3, string provider = source)
        {
            var flow = new OrderFlowStatistics(time, "PREF", 0, 0, volume, 25, 0, 1, n) { CauseId = cause };
            return MarketEvent.OrderFlow(time, "PREF", flow, provider) with { ReceivedAtUtc = time, ReceivedAtMonotonic = order };
        }
        var subsequent = second.NativeIdentity();
        if (lateLink)
            evidence.Add(Summary(0, at.AddMilliseconds(-500), sale.NativeIdentity(), 1000));
        evidence.AddRange([
            Summary(1, at, sale.NativeIdentity(), 1000, 1),
            Summary(2, at, early ? sale.NativeIdentity() : legacy.Identity(), 800),
            Summary(3, second.Timestamp, subsequent, 900),
            Summary(4, second.Timestamp, subsequent, 100, provider: "OTHER"),
            Summary(5, until, subsequent, 900),
            Summary(6, until.AddTicks(1), subsequent, 100)
        ]);
        await WriteAsync(new StorageOptions { RootPath = _root, Compress = early }, [.. evidence.AsEnumerable().Reverse()]);
        (await ReadAsync(new JsonlReplayer(_root))).Should().HaveCount(evidence.Count);
        var replay = await ReadAsync(new JsonlReplayer(_root, 1, 2)
        { OrderByReceipt = causal, EffectiveObservations = !causal });
        var expected = lateLink ? new long[] { 0, 1, 4, 6 } : [1L, 4L, 6L];
        replay.Select(e => e.Payload).OfType<OrderFlowStatistics>().Select(f => f.SequenceNumber)
            .Should().Equal(expected);
        replay.Count(e => e.Payload is Trade).Should().Be(causal ? 2 : 1);
        replay.Count(e => e.Payload is TradeAmendment).Should().Be(causal ? chained ? 2 : 1 : 0);
        var before = await ReadAsync(new JsonlReplayer(_root, 1, 2)
        { KnownBy = start.AddSeconds(2), EffectiveObservations = true });
        before.Count(e => e.Payload is Trade).Should().Be(early ? 0 : 1);
    }

    [Fact]
    public async Task ClassifiedOfficialPriceCorrection_KeepsLaterUncontaminatedFlow()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var priceOnly = Correction.Replace("\"cc\":[\"@\"]", "\"cc\":[\"M\"]");
        var later = Original.Replace("\"i\":123", "\"i\":200").Replace("\"s\":1000", "\"s\":100")
            .Replace("14:30:00", "14:30:05");
        await client.FrameAsync(Original, priceOnly, later);
        var events = _publisher.PublishedEvents.ToArray();
        await WriteAsync(new StorageOptions { RootPath = _root }, events);
        var replay = await ReadAsync(new JsonlReplayer(_root, 1, 2) { EffectiveObservations = true });
        replay.Select(e => e.Payload).OfType<Trade>().Should().ContainSingle().Which.Quantity.Should().Be(100m);
        var expected = events.Select(e => e.Payload).OfType<OrderFlowStatistics>().Last();
        (expected.UnknownVolume + expected.BuyVolume + expected.SellVolume).Should().Be(100m);
        replay.Select(e => e.Payload).OfType<OrderFlowStatistics>().Should().Contain(expected);
    }

    [Theory]
    [InlineData("M", 800, false)]
    [InlineData("9", 0, false)]
    [InlineData("9", 0, true)]
    public async Task Alpaca_CorrectionToAnOfficialPriceRetiresTheExecution(string condition, int size, bool early)
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var priceOnly = Correction.Replace("\"cc\":[\"@\"]", $"\"cc\":[\"{condition}\"]")
            .Replace("\"cs\":800", $"\"cs\":{size}");
        await client.FrameAsync(early ? priceOnly : Original, early ? Original : priceOnly, priceOnly);
        _publisher.PublishedEvents.Should().NotContain(e => e.Type == MarketEventType.Integrity);
        _trades.GetRecentTrades("PREF").Should().BeEmpty();
        _stats.TryGet("PREF").Should().BeNull();
        var history = _publisher.PublishedEvents.Where(e => e.Payload is Trade or TradeAmendment).ToArray();
        history.Should().HaveCount(2);
        await WriteAsync(new StorageOptions { RootPath = _root }, history);
        (await ReadAsync(new JsonlReplayer(_root) { EffectiveObservations = true })).Should().BeEmpty();
    }

    [Fact]
    public async Task Alpaca_ReportRulesCannotAdmitAnInvalidCorrection()
    {
        await using var client = new AlpacaFrameClient(_trades, _quotes);
        var noTape = Correction.Replace("\"z\":\"A\",", "").Replace("\"cc\":[\"@\"]", "\"cc\":[\"M\"]");
        await client.FrameAsync(Original, noTape, Correction.Replace("\"cs\":800", "\"cs\":0"));
        _publisher.PublishedEvents.Count(e => e.Type == MarketEventType.Integrity).Should().Be(2);
        _publisher.PublishedEvents.Should().NotContain(e => e.Type == MarketEventType.TradeAmendment);
        _stats.TryGet("PREF")!.Volume.Should().Be(1000m);
    }

    private static HttpResponseMessage PricePage(string[] input, string? next)
    {
        var rows = input.Select(row => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row)!).ToArray();
        foreach (var row in rows)
        {
            row.Remove("S");
            row.Remove("T");
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { trades = new { PREF = rows }, next_page_token = next }))
        };
    }
}
