using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Core.Serialization;
using Meridian.Domain.Collectors;
using Meridian.Domain.Events;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage;
using Meridian.Storage.Policies;
using Meridian.Tests.TestHelpers;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Ui;

public sealed class TimeSeriesAlignmentEndpointsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"alignment-{Guid.NewGuid():N}");

    [Fact]
    public async Task PreviewAndExecution_UseRealArchiveRowsAndRepeatDeterministically()
    {
        var wednesday = new DateOnly(2024, 7, 3);
        var friday = wednesday.AddDays(2);
        await WriteAsync(Bar("STOOQ", wednesday, 100, false));
        await WriteAsync(Bar("STOOQ", wednesday, 100, false));
        await WriteAsync(Bar("STOOQ", friday, 102, false));
        await WriteAsync(Bar("ALPACA", wednesday, 101, false));

        // Publish one equivalent gzip partition beside its surviving plain source.
        var plain = ArchivePath(Bar("STOOQ", wednesday, 100, false));
        await using (var input = File.OpenRead(plain))
        await using (var output = File.Create(plain + ".gz"))
        await using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            await input.CopyToAsync(gzip);

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], wednesday, friday,
            Providers: ["stooq", "alpaca"], GapStrategy: "Null", Timezone: "UTC", Fields: ["Close"]);
        var preview = await PostAsync<TimeSeriesAlignmentPreview>(client, UiApiRoutes.AlignmentPreview, request);
        var run = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate,
            request with { ExpectedContentHash = preview.Summary.ContentHash });
        var rerun = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate,
            request with { Providers = ["ALPACA", "STOOQ"] });

        run.Should().BeEquivalentTo(rerun, options => options.WithStrictOrdering());
        run.Summary.Should().BeEquivalentTo(preview.Summary);
        run.Summary.TotalSourceRecords.Should().Be(4);
        run.Summary.IntervalCount.Should().Be(2);
        run.Summary.GapsDetected.Should().Be(1);
        run.Summary.Differences.Should().ContainSingle(diff =>
            diff.ObservedOverlap == 1 && diff.MaxAbsoluteCloseDifference == 1m && diff.ComparisonNote == null);
        run.Summary.Series.Should().ContainSingle(series => series.Provider == "STOOQ" && series.DuplicateRecords == 1);
        run.Rows.Select(row => row.SessionDate).Should().Equal(wednesday, wednesday, friday, friday);
        run.Rows.Select(row => row.Close).Should().Equal(101m, 100m, null, 102m);
        run.Rows.Should().OnlyContain(row => row.Open == null);
        run.Rows[1].SourceIds.Should().HaveCount(2).And.OnlyContain(id => id.StartsWith("jsonl:AAPL%2FHistoricalBar%2F2024-07-03.jsonl:"));
        run.Rows[2].SourceIds.Should().BeEmpty();
        preview.SampleRows.Should().BeEquivalentTo(run.Rows, options => options.WithStrictOrdering());
        File.Exists(plain).Should().BeTrue();
        File.Exists(plain + ".gz").Should().BeTrue();
    }

    [Fact]
    public async Task IntradayTradeAlignment_UsesHalfDayWindowAndDoesNotCarryBetweenSessions()
    {
        var day = new DateOnly(2024, 7, 3);
        var start = DateTimeOffset.Parse("2024-07-03T13:30:00Z", System.Globalization.CultureInfo.InvariantCulture);
        await WriteAsync(Print("ALPACA", start, 100m, 1));
        await WriteAsync(Print("POLYGON", start, 101m, 2));
        await WriteAsync(Print("ALPACA", start.AddMinutes(10), 103m, 3));
        await WriteAsync(Print("POLYGON", start.AddHours(3.5), 104m, 4)); // At the half-day close, excluded.
        await WriteAsync(Print("ALPACA", start.AddDays(2).AddMinutes(5), 105m, 5));

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day.AddDays(2),
            Interval: "Minute5", GapStrategy: "ForwardFill", MaxGapIntervals: 1, Timezone: "America/New_York", InputKind: "Trades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        result.Summary.IntervalCount.Should().Be(42 + 78);
        result.Summary.RecordsOutsideCalendar.Should().Be(1);
        var carried = result.Rows.Single(row => row.Provider == "ALPACA" && row.SessionDate == day && row.Timestamp.Minute == 35 && row.Timestamp.Hour == 9);
        carried.Should().Match<TimeSeriesAlignmentRow>(row => row.Close == 100 && row.Volume == 0 && row.ValueStatus == "ForwardFilled");
        carried.SourceIds.Should().Equal(result.Rows[0].SourceIds);
        var nextOpening = result.Rows.Single(row => row.Provider == "ALPACA" && row.SessionDate == day.AddDays(2) &&
            row.Timestamp.Hour == 9 && row.Timestamp.Minute == 30);
        nextOpening.Close.Should().BeNull();
    }

    [Fact]
    public async Task ForexAlignment_RetainsPricesAndLeavesExecutionVolumeAbsentEvenForFilledIntervals()
    {
        var day = new DateOnly(2026, 12, 7);
        var publisher = new TestMarketEventPublisher();
        var quotes = new QuoteCollector(publisher);
        await using var provider = new PolygonMarketDataClient(publisher, new TradeDataCollector(publisher, quotes), quotes,
            new PolygonOptions(Feed: "forex", SubscribeQuotes: true, SubscribeAggregates: true));
        provider.SubscribeMarketDepth(new("USD/EUR", InstrumentType: InstrumentType.Forex));
        provider.ProcessTestMessage("""
            [{"ev":"CA","pair":"USD/EUR","o":0.99,"h":1.01,"l":0.98,"c":1,"v":24,"s":1796653800000},
             {"ev":"CA","pair":"USD/EUR","o":1.00,"h":1.02,"l":0.99,"c":1.01,"v":37,"s":1796654400000}]
            """);
        var bars = publisher.PublishedEvents.Where(e => e.Payload is AggregateBarPayload).ToArray();
        bars.Should().HaveCount(2);
        foreach (var bar in bars)
        {
            await WriteAsync(bar);
            var comparison = (AggregateBarPayload)bar.Payload;
            await WriteAsync(bar with { Source = "TEST", Payload = comparison with { Source = "TEST", Feed = "fixture" } });
        }
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["USD/EUR"], day, day, Interval: "Minute5", Timezone: "UTC",
            InputKind: "AggregateBars", MarketHoursOnly: false, GapStrategy: "ForwardFill", MaxGapIntervals: 1);
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var observed = result.Rows.Where(row => row.Provider == "POLYGON" && row.ValueStatus == "Observed");
        observed.Select(row => row.Close).Should().Equal(1m, 1.01m);
        result.Rows.Should().Contain(row => row.Provider == "POLYGON" && row.ValueStatus == "ForwardFilled" && row.Close == 1);
        result.Rows.Should().OnlyContain(row => row.Volume == null);
        using var invalid = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request with { Symbols = ["../EUR"] });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PairTrades_DuplicateFilesKeepOneCopyOfEachUnsequencedArrival()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        const string pair = "SYN/USD";
        var trade = new Trade(at, pair, 25, 0, AggressorSide.Unknown, 0, "POLYGON", "EX_1")
        { ArrivalId = "arrival-1", ExactSize = 0.125m, Origin = new("crypto:live", day, null, null) };
        foreach (var row in new[] { trade, trade, trade with { ArrivalId = "arrival-2" } })
            await WriteAsync(MarketEvent.Trade(at, pair, row, "POLYGON"));
        await WriteAsync(MarketEvent.Trade(at, pair,
            trade with { ArrivalId = null, Origin = new("us", day, "123", null) }, "ALPACA"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest([pair], day, day,
            Interval: "Minute5", Timezone: "UTC", MarketHoursOnly: false, InputKind: "LiveTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        result.Rows.Single(row => row.Provider == "POLYGON" && row.ValueStatus == "Observed").Volume.Should().Be(0.25m);
        result.Summary.Series.Single(row => row.Provider == "POLYGON").DuplicateRecords.Should().Be(1);
    }

    [Fact]
    public async Task MixedStreamingResolutions_SelectOneMinuteRevisionAndKeepExactQuantity()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var bar = new AggregateBarPayload("AAPL", at, at.AddMinutes(1), 25, 26, 24, 25, 2, 25, 2,
            AggregateTimeframe.Minute, "POLYGON", 0)
        { Feed = "stocks:live", ExactVolume = 2.5m };
        var second = bar with { EndTime = at.AddSeconds(1), Timeframe = AggregateTimeframe.Second, ExactVolume = 0.25m };
        var changed = bar with { Close = 25.10m, ExactVolume = 4.500001m, Volume = 4 };
        var receipt = at.AddMinutes(1);
        foreach (var payload in new[] { second, bar, changed, bar })
        {
            await WriteAsync(new MarketEvent(payload.EndTime, "AAPL", MarketEventType.AggregateBar, payload,
                Source: "POLYGON", ReceivedAtUtc: receipt));
            receipt = receipt.AddSeconds(1);
        }
        var comparison = bar with { Source = "ALPACA", Feed = "sip", ExactVolume = null };
        await WriteAsync(new MarketEvent(comparison.EndTime, "AAPL", MarketEventType.AggregateBar,
            comparison, Source: "ALPACA", ReceivedAtUtc: receipt));

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "AggregateBars");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var observed = result.Rows.Single(row => row.Provider == "POLYGON" && row.ValueStatus == "Observed");
        result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed").Volume.Should().Be(2m);
        observed.Volume.Should().Be(4.500001m);
        observed.Close.Should().Be(25.10m);
        observed.SourceIds.Should().ContainSingle();
    }

    [Fact]
    public async Task ReportingFacilities_WithSameNativeId_AreSeparatePrints()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        foreach (var facility in new[] { 12, 13 })
        {
            var trade = new HistoricalTrade("AAPL", at, "FINRA_TRF", 25, 1, "7", Source: "POLYGON", ExactSize: 0.75m)
            {
                Origin = new("stocks", day, "7", "A", new ExchangeReference(4, "stocks", "FINRA", null, null, "TRF", null), facility)
            };
            await WriteAsync(new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade, trade, Source: "POLYGON"));
        }
        var comparison = new HistoricalTrade("AAPL", at, "N", 25, 2, "7", Source: "ALPACA");
        await WriteAsync(new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade, comparison, Source: "ALPACA"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "HistoricalTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var observed = result.Rows.Single(row => row.Provider == "POLYGON" && row.ValueStatus == "Observed");
        result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed").Volume.Should().Be(2m);
        observed.Volume.Should().Be(1.5m);
        observed.SourceIds.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task HistoricalTicks_UseSourceTimeAndCollapseOnlyProvenOverlap(bool reverse, bool mixFeeds)
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        MarketEvent Tick(string id, byte remainder, decimal price, long row, string feed = "iex", string venue = "V")
        {
            var trade = new HistoricalTrade("AAPL", at, venue, price, 10, id, ["@"], "A", "ALPACA", row,
                HistoricalTradeIdSource.ProviderNative)
            {
                Origin = new(feed, day, id, "A"),
                NanosecondRemainder = remainder
            };
            return new(at, "AAPL", MarketEventType.HistoricalTrade, trade, row, "ALPACA");
        }
        var ticks = new[] { Tick("8", 99, 26, 1), Tick("7", 1, 25, 2), Tick("7", 1, 25, 3) };
        foreach (var item in reverse ? ticks.Reverse() : ticks)
            await WriteAsync(item);
        var comparison = new HistoricalTrade("AAPL", at, "N", 25, 2, "7", Source: "POLYGON");
        await WriteAsync(new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade, comparison, Source: "POLYGON"));

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "HistoricalTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var observed = result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed");
        observed.Open.Should().Be(25);
        observed.Close.Should().Be(26);
        observed.Volume.Should().Be(20);
        observed.SourceIds.Should().HaveCount(3);

        var canceled = ticks[0] with { Payload = ((HistoricalTrade)ticks[0].Payload) with { ProviderUpdate = "canceled" } };
        await WriteAsync(canceled);
        var restated = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var active = restated.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed");
        active.Close.Should().Be(25);
        active.Volume.Should().Be(10);
        observed.Volume.Should().Be(20);

        await WriteAsync(mixFeeds ? Tick("7", 1, 25, 1, "sip") : Tick("7", 1, 25, 1, venue: ""));
        using var ambiguous = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        ambiguous.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task HistoricalTicks_EqualTimePricesCannotBeOrderedByLocalRowNumbers()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        MarketEvent Tick(string id, decimal price, long row)
        {
            var trade = new HistoricalTrade("AAPL", at, "V", price, 10, id, ["@"], "A", "ALPACA", row,
                HistoricalTradeIdSource.ProviderNative)
            { Origin = new("iex", day, id, "A"), NanosecondRemainder = 42 };
            return new(at, "AAPL", MarketEventType.HistoricalTrade, trade, row, "ALPACA");
        }
        await WriteAsync(Tick("7", 25m, 100));
        await WriteAsync(Tick("8", 26m, 101));
        var comparison = new HistoricalTrade("AAPL", at, "N", 25, 2, "7", Source: "POLYGON");
        await WriteAsync(new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade, comparison, Source: "POLYGON"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "HistoricalTrades");
        using var first = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        first.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        await WriteAsync(Tick("8", 26m, 0));
        using var repeated = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        repeated.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task HistoricalTrades_LegacyAlpacaPriceReportsHaveNoAlignmentVolumeOrPrice()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        foreach (var tick in new[]
        {
            new HistoricalTrade("AAPL", at, "P", 25m, 120, "1", [" ", "6"], "B"),
            new HistoricalTrade("AAPL", at.AddSeconds(1), "P", 26m, 500000, "2", [" ", "M"], "B"),
            new HistoricalTrade("AAPL", at.AddSeconds(2), "P", 27m, 300, "3", [" ", "9"], "B")
        })
            await WriteAsync(new MarketEvent(tick.Timestamp, "AAPL", MarketEventType.HistoricalTrade,
                tick with { Origin = new("sip", day, tick.TradeId, "B") }, Source: "ALPACA"));
        var control = new HistoricalTrade("AAPL", at, "N", 25, 2, "7", Source: "POLYGON");
        await WriteAsync(new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade, control, Source: "POLYGON"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "HistoricalTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var observed = result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed");
        observed.Close.Should().Be(25);
        observed.Volume.Should().Be(120);
        observed.SourceIds.Should().ContainSingle();
    }

    [Fact]
    public async Task HistoricalTrades_FullyCanceledPopulationCannotSupplyAComparisonProvider()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var sale = new HistoricalTrade("AAPL", at, "V", 25, 1, "7", Source: "ALPACA")
        { Origin = new("iex", day, "7", "A") };
        var item = new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade, sale, Source: "ALPACA");
        await WriteAsync(item);
        await WriteAsync(new MarketEvent(at, "AAPL", MarketEventType.HistoricalTrade,
            new HistoricalTrade("AAPL", at, "N", 25, 2, "1", Source: "POLYGON"), Source: "POLYGON"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "HistoricalTrades");
        await PostAsync<TimeSeriesAlignmentPreview>(client, UiApiRoutes.AlignmentPreview, request);
        await WriteAsync(item with { Payload = sale with { ProviderUpdate = "canceled" } });
        using var canceled = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        canceled.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("UTC")]
    public async Task HistoricalTradeDate_AConflictAcrossMidnightCannotDependOnDisplayZone(string zone)
    {
        var day = new DateOnly(2026, 12, 7);
        var midnight = new DateTimeOffset(2026, 12, 7, 5, 0, 0, TimeSpan.Zero);
        MarketEvent Execution(DateTimeOffset at, string source)
        {
            var trade = new HistoricalTrade("AAPL", at, "V", 25, 10, "7", ["@"], "A", source, 1,
                HistoricalTradeIdSource.ProviderNative)
            { Origin = new(source == "ALPACA" ? "sip" : "stocks:rest", day, "7", "A") };
            return new(at, "AAPL", MarketEventType.HistoricalTrade, trade, 1, source);
        }

        await WriteAsync(Execution(midnight.AddSeconds(-1), "ALPACA"));
        await WriteAsync(Execution(midnight, "POLYGON"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day.AddDays(-1), day, Interval: "Hour1",
            Timezone: zone, MarketHoursOnly: false, InputKind: "HistoricalTrades");
        await PostAsync<TimeSeriesAlignmentPreview>(client, UiApiRoutes.AlignmentPreview, request);
        await WriteAsync(Execution(midnight.AddSeconds(1), "ALPACA"));
        using var conflict = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        conflict.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task CorporateActionBasis_LabelsUnverifiedDifferencesAndRejectsMixedSeries()
    {
        var day = new DateOnly(2024, 7, 1);
        await WriteAsync(Bar("ALPACA", day, 100, true));
        await WriteAsync(Bar("POLYGON", day, 103, true));
        await WriteAsync(Bar("ALPACA", day.AddDays(2), 101, true));
        await WriteAsync(Bar("POLYGON", day.AddDays(2), 102, true));

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day.AddDays(2),
            GapStrategy: "LinearInterpolate", Timezone: "UTC");
        var response = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        response.Summary.Differences.Single().ComparisonNote.Should().Contain("treatment is unverified");
        response.Summary.Differences.Single().MaxAbsoluteCloseDifference.Should().Be(3);
        response.Rows.Where(row => row.SessionDate == day.AddDays(1)).Should().OnlyContain(row => row.ValueStatus == "Missing");

        await WriteAsync(Bar("ALPACA", day.AddDays(1), 120, false));
        using var ambiguous = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        ambiguous.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var adjusted = await PostAsync<TimeSeriesAlignmentPreview>(client, UiApiRoutes.AlignmentPreview,
            request with { AdjustmentPolicy = "Adjusted" });
        adjusted.Summary.Series.Should().OnlyContain(series => series.AdjustmentBasis == "Adjusted");
    }

    [Fact]
    public async Task RejectsStalePreviewAndContradictoryDuplicate()
    {
        var day = new DateOnly(2024, 7, 1);
        await WriteAsync(Bar("ALPACA", day, 100, false));
        await WriteAsync(Bar("POLYGON", day, 101, false));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day);
        var preview = await PostAsync<TimeSeriesAlignmentPreview>(client, UiApiRoutes.AlignmentPreview, request);

        await WriteAsync(Bar("POLYGON", day, 101, false));
        using var stale = await client.PostAsJsonAsync(UiApiRoutes.AlignmentCreate,
            request with { ExpectedContentHash = preview.Summary.ContentHash });
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);

        await WriteAsync(Bar("POLYGON", day, 102, false));
        using var conflict = await client.PostAsJsonAsync(UiApiRoutes.AlignmentCreate, request);
        conflict.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task DailyBars_AlignmentKeepsOnlySourceLinesForTheCurrentRawRevision()
    {
        var day = new DateOnly(2024, 7, 1);
        var at = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var bar = new HistoricalBar("AAPL", day, 100, 100, 100, 100, 100, "ALPACA", PriceBasis: HistoricalPriceBasis.Raw);
        var window = new HistoricalAggregateWindow(at, "1Day", TimeSpan.FromDays(1), "daily", false) { Feed = "iex" };
        foreach (var count in new[] { 9, 10 })
        {
            var revised = bar with { AggregateWindow = window with { TradeCount = count } };
            await WriteAsync(MarketEvent.HistoricalBar(at, "AAPL", revised, "ALPACA") with { ReceivedAtUtc = at.AddDays(count) });
        }
        await WriteAsync(Bar("POLYGON", day, 101, false));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate,
            new TimeSeriesAlignmentRequest(["AAPL"], day, day));
        result.Summary.TotalSourceRecords.Should().Be(2);
        result.Rows.Single(x => x.Close == 100m).SourceIds.Should().ContainSingle().Which.Should().Contain(":2:");
    }

    [Fact]
    public async Task DailyBars_ContradictoryTradeCountsCannotBeCollapsedAsDuplicates()
    {
        var day = new DateOnly(2024, 7, 1);
        var original = Bar("ALPACA", day, 100, false);
        var bar = (HistoricalBar)original.Payload;
        foreach (var count in new[] { 1, 2 })
        {
            var window = new HistoricalAggregateWindow(original.Timestamp, "1Day", TimeSpan.FromDays(1), "daily", false)
            { TradeCount = count };
            await WriteAsync(original with { Payload = bar with { AggregateWindow = window } });
        }
        await WriteAsync(Bar("POLYGON", day, 101, false));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsJsonAsync(UiApiRoutes.AlignmentCreate,
            new TimeSeriesAlignmentRequest(["AAPL"], day, day));
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task ContinuousTimeZoneKeepsRepeatedWallClockHoursDistinct()
    {
        var day = new DateOnly(2024, 10, 27);
        var first = new DateTimeOffset(2024, 10, 27, 0, 20, 0, TimeSpan.Zero);
        await WriteAsync(Print("ALPACA", first, 100m, 1));
        await WriteAsync(Print("POLYGON", first, 101m, 1));
        await WriteAsync(Print("ALPACA", first.AddHours(1), 102m, 2));
        await WriteAsync(Print("POLYGON", first.AddHours(1), 103m, 2));

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day, Interval: "Hour1",
            Timezone: "Europe/London", MarketHoursOnly: false, InputKind: "Trades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);

        result.Summary.IntervalCount.Should().Be(25);
        var alpaca = result.Rows.Where(row => row.Provider == "ALPACA").ToArray();
        alpaca.Select(row => row.Timestamp.Hour).Should().Equal(1, 1);
        alpaca.Select(row => row.Timestamp.Offset).Should().Equal(TimeSpan.FromHours(1), TimeSpan.Zero);
        alpaca.Select(row => row.Close).Should().Equal(100m, 102m);
    }

    [Fact]
    public async Task UnreadableSelectedArchiveFailsWithoutPublishingHostOutput()
    {
        var day = new DateOnly(2024, 7, 1);
        var bar = Bar("ALPACA", day, 100, false);
        await WriteAsync(bar);
        await WriteAsync(Bar("POLYGON", day, 101, false));
        var hostPath = Path.Combine(_root, "host-output.csv");

        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var body = new { symbols = new[] { "AAPL" }, fromDate = day, toDate = day, outputPath = hostPath };
        using var valid = await client.PostAsJsonAsync(UiApiRoutes.AlignmentCreate, body);
        valid.StatusCode.Should().Be(HttpStatusCode.OK, await valid.Content.ReadAsStringAsync());
        File.Exists(hostPath).Should().BeFalse();

        await File.AppendAllTextAsync(ArchivePath(bar), "{bad archive line}");
        using var invalid = await client.PostAsJsonAsync(UiApiRoutes.AlignmentCreate, body);
        invalid.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        File.Exists(hostPath).Should().BeFalse();
    }

    [Fact]
    public async Task RejectsUnboundedGridAndRequiresHistoricalDataPermission()
    {
        var day = new DateOnly(2024, 7, 1);
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day.AddDays(1),
            Interval: "Second1", MarketHoursOnly: false);
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var tooLarge = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        tooLarge.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await using var deniedApp = await StartAsync((UserPermission)0);
        using var deniedClient = deniedApp.GetTestClient();
        using var denied = await deniedClient.PostAsJsonAsync(UiApiRoutes.AlignmentCreate, request);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static MarketEvent Bar(string source, DateOnly date, decimal close, bool? adjusted)
    {
        var bar = new HistoricalBar("AAPL", date, close, close, close, close, 1, source, IsAdjusted: adjusted);
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "AAPL", bar, source);
    }

    private static MarketEvent Print(string source, DateTimeOffset timestamp, decimal price, long sequence)
        => MarketEvent.Trade(timestamp, "AAPL",
            new Trade(timestamp, "AAPL", price, 10, (AggressorSide)0, sequence), source);

    private string ArchivePath(MarketEvent evt) => new JsonlStoragePolicy(new StorageOptions { RootPath = _root }).GetPath(evt);

    private async Task WriteAsync(MarketEvent evt)
    {
        var path = ArchivePath(evt);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.AppendAllTextAsync(path, JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions) + "\n");
    }

    private async Task<WebApplication> StartAsync(UserPermission permission = UserPermission.ViewHistoricalData)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new StorageOptions { RootPath = _root });
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            await next();
        });
        app.MapAlignmentEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        return app;
    }

    private static async Task<T> PostAsync<T>(HttpClient client, string route, TimeSeriesAlignmentRequest request)
    {
        using var response = await client.PostAsJsonAsync(route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LiveAlpacaTies_KeepOriginalReceiptOrderAcrossCorrectionAndRedelivery(bool sameWallClock)
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        MarketEvent Print(string venue, long id, decimal price, int order)
        {
            var trade = new Trade(at, "AAPL", price, 1000, AggressorSide.Unknown, id, "ALPACA", venue)
            { Origin = new("sip", day, id.ToString(System.Globalization.CultureInfo.InvariantCulture), "A") };
            return MarketEvent.Trade(at, "AAPL", trade, "ALPACA") with
            {
                ReceivedAtUtc = at.AddMilliseconds(sameWallClock ? 1 : order),
                ReceivedAtMonotonic = order
            };
        }
        // The archive may enumerate rotations in a different order from reception.
        await WriteAsync(Print("V", 2, 26, 2));
        await WriteAsync(Print("N", 123, 25, 3));
        await WriteAsync(Print("N", 123, 25, 1));
        await WriteAsync(MarketEvent.Trade(at, "AAPL",
            new Trade(at, "AAPL", 25, 1000, AggressorSide.Unknown, 3, "POLYGON", "XASE"), "POLYGON"));
        var correction = new TradeAmendment(at.AddSeconds(1), "AAPL", "sip", day, "N", "A",
            "123", 25, 1000, null, "correction", "127", 24.75m, 800);
        await WriteAsync(new MarketEvent(correction.Timestamp, "AAPL", MarketEventType.TradeAmendment,
            correction, Source: "ALPACA", ReceivedAtUtc: at.AddSeconds(2)));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "LiveTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var bar = result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed");
        bar.Open.Should().Be(24.75m);
        bar.Close.Should().Be(26m);
        bar.Volume.Should().Be(1800m);
        result.Summary.Series.Single(series => series.Provider == "ALPACA").DuplicateRecords.Should().Be(1);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LiveAlpacaTrades_ExecutionNanosecondsTakePrecedenceOverReceiptAndTradeId(bool overnight, bool utp)
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, overnight ? 2 : 14, 30, 0, TimeSpan.Zero);
        MarketEvent Print(long id, decimal price, byte? remainder, int delay)
        {
            // The older archive used the Sunday evening calendar date.
            var stored = overnight && remainder is null ? day.AddDays(-1) : day;
            var trade = new Trade(at, "AAPL", price, 100, AggressorSide.Unknown, id, "ALPACA", utp ? "D" : "N")
            {
                Origin = new("sip", stored, id.ToString(System.Globalization.CultureInfo.InvariantCulture), utp ? "C" : "A")
                { NanosecondRemainder = remainder }
            };
            return MarketEvent.Trade(at, "AAPL", trade, "ALPACA") with { ReceivedAtUtc = at.AddSeconds(delay) };
        }
        await WriteAsync(Print(1, 26, null, 1));
        await WriteAsync(Print(2, 25, 78, 2));
        await WriteAsync(Print(1, 26, 79, 3));
        await WriteAsync(Print(2, 25, null, 4));
        await WriteAsync(MarketEvent.Trade(at, "AAPL",
            new Trade(at, "AAPL", 25, 100, AggressorSide.Unknown, 3, "POLYGON", "XASE"), "POLYGON"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "UTC", MarketHoursOnly: false, InputKind: "LiveTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var bar = result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed");
        bar.Volume.Should().Be(200m);
        bar.Open.Should().Be(25m);
        bar.Close.Should().Be(26m);
        result.Summary.Series.Single(series => series.Provider == "ALPACA").DuplicateRecords.Should().Be(2);
        await WriteAsync(Print(1, 26, 0, 5));
        using var conflict = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        conflict.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task LiveUtpFinra_SeparateObservationsAtDifferentClocksContributeOnce()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);
        MarketEvent Print(decimal price, byte ns, string? facility = null)
        {
            var origin = new TradeOrigin("sip", day, "7", "C")
            {
                NanosecondRemainder = ns,
                ReportingFacilityCode = facility
            };
            var trade = new Trade(at, "AAPL", price, 100, AggressorSide.Unknown, 7, Venue: "D") { Origin = origin };
            return MarketEvent.Trade(at, "AAPL", trade, "ALPACA") with { ReceivedAtUtc = at.AddSeconds(1) };
        }
        await WriteAsync(Print(26, 81));
        await WriteAsync(Print(25, 78));
        await WriteAsync(Print(25, 78));
        await WriteAsync(Print(25.5m, 80, "Q"));
        await WriteAsync(MarketEvent.Trade(at, "AAPL",
            new Trade(at, "AAPL", 25, 100, AggressorSide.Unknown, 3, "POLYGON", "XASE"), "POLYGON"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "UTC", MarketHoursOnly: false, InputKind: "LiveTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        var bar = result.Rows.Single(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed");
        bar.Volume.Should().Be(300m);
        bar.Open.Should().Be(25m);
        bar.Close.Should().Be(26m);
        await WriteAsync(Print(25, 78, "Q"));
        using var conflict = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        conflict.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task LiveUtpFinra_NonchronologicalArchiveCannotEvictTheOriginalBeforeRedelivery(bool conflict, bool mixed)
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        MarketEvent Report(int offset, byte? ns, string? facility = null)
        {
            var time = at.AddDays(offset);
            var origin = new TradeOrigin("sip", day.AddDays(offset), "7", "C")
            { NanosecondRemainder = ns, ReportingFacilityCode = facility };
            var trade = new Trade(time, "AAPL", 25, 100, AggressorSide.Unknown, 7, Venue: "D") { Origin = origin };
            return MarketEvent.Trade(time, "AAPL", trade, "ALPACA") with { ReceivedAtUtc = time.AddSeconds(1) };
        }
        var first = Report(0, null);
        var rows = new List<MarketEvent> { first, Report(2, 50) };
        if (mixed)
            rows.Add(Report(0, 82, "Q"));
        rows.Add(Report(0, 81, conflict ? "Q" : null));
        var archive = ArchivePath(first);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        await File.WriteAllLinesAsync(archive, rows.Select(e => JsonSerializer.Serialize(e, MarketDataJsonContext.HighPerformanceOptions)));
        await WriteAsync(Print("POLYGON", at, 25, 1));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day.AddDays(2),
            Interval: "Minute5", Timezone: "UTC", MarketHoursOnly: false, InputKind: "LiveTrades");
        if (conflict)
        {
            using var rejected = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
            rejected.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            return;
        }
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        result.Rows.Where(row => row.Provider == "ALPACA" && row.ValueStatus == "Observed")
            .Select(row => row.Volume).Should().Equal(mixed ? 200m : 100m, 100m);
        result.Summary.Series.Single(series => series.Provider == "ALPACA").DuplicateRecords.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveUtpFinra_ConflictOutsideSelectedProviderOrSlotDoesNotBlockAnAlignment(bool padded)
    {
        var day = new DateOnly(2026, 12, 9);
        var at = new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
        var instant = padded ? at.AddDays(-1) : at;
        var date = DateOnly.FromDateTime(instant.UtcDateTime);
        var trade = new Trade(instant, "AAPL", 25, 100, AggressorSide.Unknown, 7, Venue: "D")
        { Origin = new("sip", date, "7", "C") };
        var change = new TradeAmendment(instant.AddSeconds(1), "AAPL", "sip", date, "D", "C",
            "7", 25, 100, null, "C");
        await WriteAsync(MarketEvent.Trade(instant, "AAPL", trade, "ALPACA"));
        await WriteAsync(new MarketEvent(change.Timestamp, "AAPL", MarketEventType.TradeAmendment, change,
            Source: "ALPACA", ReceivedAtUtc: instant.AddSeconds(2)));
        await WriteAsync(Print("ALPACA", at, 29, 1));
        await WriteAsync(Print("POLYGON", at, 27, 1));
        await WriteAsync(Print("IB", at, 28, 1));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Providers: ["POLYGON", padded ? "ALPACA" : "IB"], Interval: "Minute5", Timezone: "UTC",
            MarketHoursOnly: false, InputKind: "LiveTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        result.Rows.Where(row => row.ValueStatus == "Observed").Sum(row => row.Volume).Should().Be(20m);
        var selected = request with { Providers = ["ALPACA", "POLYGON"], FromDate = date };
        using var conflict = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, selected);
        conflict.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task LiveNativeIdentities_SeparateTapesAndFacilities_DeduplicateRedeliveryAndRejectMixedFeeds()
    {
        var day = new DateOnly(2026, 12, 7);
        var at = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var origin = new TradeOrigin("stocks:live", day, "7", "A",
            new ExchangeReference(4, "stocks", "FINRA", null, null, "TRF", null), 12);
        var trade = new Trade(at, "AAPL", 25m, 1, AggressorSide.Unknown, 0, "7", "FINRA_TRF")
        { Origin = origin, ExactSize = .75m };
        foreach (var evidence in new[] { origin, origin, origin with { Tape = "B" }, origin with { ReportingFacilityId = 13 } })
            await WriteAsync(MarketEvent.Trade(at, "AAPL", trade with { Origin = evidence }, "POLYGON"));
        await WriteAsync(MarketEvent.Trade(at, "AAPL",
            new Trade(at, "AAPL", 25m, 2, AggressorSide.Unknown, 7, "ALPACA", "N"), "ALPACA"));
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        var request = new TimeSeriesAlignmentRequest(["AAPL"], day, day,
            Interval: "Minute5", Timezone: "America/New_York", InputKind: "LiveTrades");
        var result = await PostAsync<TimeSeriesAlignmentExecution>(client, UiApiRoutes.AlignmentCreate, request);
        result.Rows.Single(row => row.Provider == "POLYGON" && row.ValueStatus == "Observed").Volume.Should().Be(2.25m);
        result.Summary.Series.Single(series => series.Provider == "POLYGON").DuplicateRecords.Should().Be(1);

        await WriteAsync(MarketEvent.Trade(at, "AAPL",
            trade with { Origin = origin with { Feed = "stocks:delayed" } }, "POLYGON"));
        using var ambiguous = await client.PostAsJsonAsync(UiApiRoutes.AlignmentPreview, request);
        ambiguous.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }
}
