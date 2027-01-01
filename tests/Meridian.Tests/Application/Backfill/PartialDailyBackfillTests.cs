using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Tests.TestHelpers;
using Xunit;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

public sealed class PartialDailyBackfillTests : IDisposable
{
    private static readonly DateOnly Session = new(2026, 12, 8);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("open-stock-day-");
    private readonly Clock _clock = new();
    private readonly List<Uri> _requests = [];
    private bool _includePrevious;
    private bool _omitFromCalendar;
    private bool _initial = true;

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task PreviousCheckpointAndDisagreeingCalendar_CannotPreventClosureRead()
    {
        var store = new BackfillStatusStore(_root.FullName);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, "alpaca", "iex:raw",
            [new BackfillCoverageUpdate("AAPL", [new(Session, Session, 1)], ["alpaca"])]);
        _omitFromCalendar = true;
        var current = await RunAsync("alpaca", true, true);
        current.SymbolValidationSignals.Should().ContainSingle().Which.Status.Should().Be("Warn");
        current.BatchReceipts!.Single().PartialSessions.Should().Equal(Session);
        (store.TryReadSymbolCheckpoints(DataGranularity.Daily)?.ContainsKey("AAPL") ?? false).Should().BeFalse();

        _omitFromCalendar = false;
        _initial = false;
        _clock.Now = new(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
        var completed = await RunAsync("alpaca", true, true);
        completed.SkippedSymbols.Should().BeEmpty();
        completed.BatchReceipts!.Single().Status.Should().Be("Complete");
        store.TryReadSymbolCoverage(DataGranularity.Daily, "alpaca", "iex:raw")!["AAPL"]
            .Should().Equal(new BackfillCoverageRange(Session, Session, 1));
        (await RunAsync("alpaca", true, true)).SkippedSymbols.Should().Equal("AAPL");
        _requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task PlanningAndResume_KeepPolicySelectionSeparateFromDirectCoverage()
    {
        var store = new BackfillStatusStore(_root.FullName);
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("No HTTP calls expected."));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", "iex", "raw", 5, 200, http, null, _clock);
        using var service = new HistoricalBackfillService([provider], checkpointStore: store);
        var request = new AppBackfillRequest(provider.Name, ["AAPL"], Session, Session, ResumeFromCheckpoint: true);
        var policy = request with { SourcePolicy = new() { Use = "research" } };
        var direct = HistoricalAcquisitionEvidence.DailyCheckpointFeed(service.ResolveRunProvider(request));
        var governed = HistoricalAcquisitionEvidence.DailyCheckpointFeed(service.ResolveRunProvider(policy));
        direct.Should().NotBe(governed);
        var day = new BackfillCoverageUpdate("AAPL", [new(Session, Session, 1)], [provider.Name]);
        long? Requests(AppBackfillRequest selection) => BackfillQuotaPlanner.Estimate(
            selection, provider, null, store, _clock.Now, service.ResolveRunProvider(selection)).ExpectedRequests;

        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, provider.Name, direct, [day]);
        Requests(request).Should().Be(0);
        Requests(policy).Should().Be(1);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, provider.Name, governed, [day]);
        Requests(policy).Should().Be(0);
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("alpaca", true)]
    [InlineData("alpaca", false)]
    [InlineData("adjusted", true)]
    [InlineData("adjusted", false)]
    [InlineData("polygon", true)]
    [InlineData("polygon", false)]
    public async Task Resume_RereadsAnOpenSession_EvenIfItsPricesStayUnchanged(string source, bool calendar)
    {
        // The next read revises a price. The final read has the same measurements as
        // the second one, so observation identity also has to preserve its finality.
        var first = await RunAsync(source, calendar, false);
        first.BarsWritten.Should().Be(1);
        first.SymbolValidationSignals.Should().ContainSingle().Which.Status.Should().Be("Warn");
        var early = first.BatchReceipts.Should().ContainSingle().Which;
        early.Status.Should().Be("Partial");
        early.ReceivedSessions.Should().Equal(Session);
        early.PartialSessions.Should().Equal(Session);
        (await ReadAsync(effective: true)).Should().BeEmpty();

        _initial = false;
        _clock.Now = _clock.Now.AddMinutes(4);
        var revised = await RunAsync(source, calendar, true);
        revised.SkippedSymbols.Should().BeEmpty();
        revised.BarsWritten.Should().Be(1);
        revised.BatchReceipts!.Single().Status.Should().Be("Partial");
        revised.BatchReceipts!.Single().RevisionId.Should().NotBe(early.RevisionId);
        var beforeClose = await ReadAsync();
        beforeClose.Select(Volume).Order().Should().Equal(1000, 1500);
        HistoricalBarVersions.Select(beforeClose).Should().BeEmpty();
        (await ReadAsync(effective: true)).Should().BeEmpty();
        var chronological = new JsonlReplayer(_root.FullName) { OrderByReceipt = true };
        var openCapture = await chronological.CaptureDailyBarsAsync(0);
        openCapture.LimitReached.Should().BeFalse();
        openCapture.Capture!.Count.Should().Be(0);
        var raw = await new JsonlReplayer(_root.FullName).CaptureDailyBarsAsync(2);
        raw.Capture!.Count.Should().Be(2);

        _clock.Now = new(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
        var closed = await RunAsync(source, calendar, true);
        closed.SkippedSymbols.Should().BeEmpty();
        closed.BarsWritten.Should().Be(1);
        closed.SymbolValidationSignals.Single().Status.Should().Be("Pass");
        var receipt = closed.BatchReceipts!.Single();
        receipt.RevisionId.Should().NotBe(revised.BatchReceipts!.Single().RevisionId);
        receipt.Status.Should().Be(calendar ? "Complete" : "Unknown");
        receipt.PartialSessions.Should().BeNull();
        var skipped = await RunAsync(source, calendar, true);
        skipped.SkippedSymbols.Should().Equal("AAPL");
        _requests.Should().HaveCount(3);

        var history = await ReadAsync();
        history.Select(Volume).Order().Should().Equal(1000, 1500, 1500);
        history.Select(BackfillBatchRevision.HashRow).Distinct().Should().HaveCount(3);
        var final = (await ReadAsync(effective: true)).Should().ContainSingle().Which;
        final.BackfillRevisionId.Should().Be(receipt.RevisionId);
        Volume(final).Should().Be(1500);
        var captured = await chronological.CaptureDailyBarsAsync(1);
        captured.Capture!.Count.Should().Be(1);
        var receipts = new List<MarketEvent>();
        await foreach (var row in chronological.ReadEventsAsync())
            receipts.Add(row);
        receipts.Should().ContainSingle().Which.BackfillRevisionId.Should().Be(receipt.RevisionId);
        ((HistoricalBar)final.Payload).Close.Should().Be(25.10m);
        (await HistoricalBarVersions.SelectAsync(history, new SeriesDownloads(_root.FullName)))
            .Should().ContainSingle().Which.BackfillRevisionId.Should().Be(receipt.RevisionId);
        var cutoff = beforeClose.Max(x => x.ReceivedAtUtc);
        (await ReadAsync(effective: true, cutoff)).Should().BeEmpty();
        (await ReadAsync(effective: false, cutoff)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("alpaca")]
    [InlineData("adjusted")]
    [InlineData("polygon")]
    public async Task MixedDays_KeepPriorSessionAndRetryOnlyUnfinishedDate(string source)
    {
        _includePrevious = true;
        var first = await RunAsync(source, true, false);
        first.BarsWritten.Should().Be(2);
        first.BatchReceipts!.Single().Status.Should().Be("Partial");
        var bars = await ReadAsync();
        var selected = await HistoricalBarVersions.SelectAsync(bars, new SeriesDownloads(_root.FullName));
        ((HistoricalBar)selected.Should().ContainSingle().Which.Payload).SessionDate.Should().Be(Session.AddDays(-1));

        _initial = false;
        _clock.Now = new(2026, 12, 9, 5, 0, 0, TimeSpan.Zero);
        var later = await RunAsync(source, true, true);
        later.BarsWritten.Should().Be(1);
        later.BatchReceipts!.Single().From.Should().Be(Session);
        later.BatchReceipts!.Single().To.Should().Be(Session);
        (await RunAsync(source, true, true)).SkippedSymbols.Should().Equal("AAPL");
        _requests.Should().HaveCount(2);
        if (source == "polygon")
            _requests.Last().AbsolutePath.Should().EndWith("/day/2026-12-08/2026-12-08");
        else
            Uri.UnescapeDataString(_requests.Last().Query).Should().Contain("start=2026-12-08T05:00:00Z");
        var history = await ReadAsync();
        history.Should().HaveCount(3);
        var all = await HistoricalBarVersions.SelectAsync(history, new SeriesDownloads(_root.FullName));
        all.Select(Volume).Order().Should().Equal(700, 1500);
    }

    [Theory]
    [InlineData("alpaca", 8, "2026-12-09T05:01:00Z", false)]
    [InlineData("polygon", 8, "2026-12-09T02:02:00Z", false)]
    [InlineData("alpaca", 11, "2026-12-12T05:01:00Z", true)]
    [InlineData("polygon", 11, "2026-12-12T02:02:00Z", true)]
    public async Task NewClosedDownload_CanSupersedeALegacyOpeningValue_WithoutChangingTheEarlierSeal(
        string source, int day, string received, bool replace)
    {
        var session = new DateOnly(2026, 12, day);
        var at = DateTimeOffset.Parse(received, System.Globalization.CultureInfo.InvariantCulture);
        var alpaca = source == "alpaca";
        var window = new HistoricalAggregateWindow(
            alpaca ? UsEquityTradeDate.CalendarStartUtc(session) : UsEquityTradeDate.StartUtc(session),
            alpaca ? "1Day" : "1/day", TimeSpan.FromHours(alpaca ? 24 : 23), "daily", false)
        { Feed = alpaca ? "iex" : null };
        MarketEvent Observation(decimal price, DateTimeOffset receipt) =>
            MarketEvent.HistoricalBar(window.StartUtc, "AAPL",
                new HistoricalBar("AAPL", session, price, price, price, price, 1000, source,
                    PriceBasis: HistoricalPriceBasis.SplitAdjusted)
                { AggregateWindow = window },
                source) with
            { ReceivedAtUtc = receipt };
        var earlier = Observation(25m, at.AddHours(-9));
        var later = Observation(25.10m, at);
        var store = new SeriesDownloads(_root.FullName);
        await store.RecordAsync("legacy", session, session, earlier.ReceivedAtUtc, [earlier]);
        var snapshot = await store.SnapshotAsync(["AAPL"], session, session, CancellationToken.None);
        var sealedReader = new SeriesDownloads(_root.FullName, at, snapshot);
        await store.RecordClosedDailyAsync("verified", session, session, at.AddMinutes(-1), at, [later]);

        (await HistoricalBarVersions.SelectAsync([earlier, later], new SeriesDownloads(_root.FullName)))
            .Should().Equal(replace ? later : earlier);
        (await HistoricalBarVersions.SelectAsync([earlier, later], sealedReader)).Should().Equal(earlier);
        var cutoff = new SeriesDownloads(_root.FullName, at.AddTicks(-1));
        (await HistoricalBarVersions.SelectAsync([earlier, later], cutoff)).Should().Equal(earlier);
    }

    private static long Volume(MarketEvent item) => ((HistoricalBar)item.Payload).Volume;

    private async Task<List<MarketEvent>> ReadAsync(bool effective = false, DateTimeOffset? knownBy = null)
    {
        var rows = new List<MarketEvent>();
        await foreach (var row in new JsonlReplayer(_root.FullName) { EffectiveObservations = effective, KnownBy = knownBy }.ReadEventsAsync())
            rows.Add(row);
        return rows;
    }

    private async Task<Meridian.Contracts.Backfill.BackfillResult> RunAsync(string source, bool calendar, bool resume)
    {
        using var handler = new StubHttpMessageHandler(req =>
        {
            req.Method.Should().Be(HttpMethod.Get);
            _requests.Add(req.RequestUri!);
            var days = _includePrevious && _initial ? new[] { 7, 8 } : [8];
            var bars = days.Select(day => new
            {
                t = source == "polygon"
                    ? (object)new DateTimeOffset(2026, 12, day, 2, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()
                    : new DateTimeOffset(2026, 12, day, 5, 0, 0, TimeSpan.Zero),
                o = 25,
                h = 26,
                l = 24,
                c = _initial ? 25m : 25.10m,
                v = day == 7 ? 700 : _initial ? 1000 : 1500,
                n = 12,
                vw = 25.01m
            }).ToArray();
            var body = source == "polygon"
                ? JsonSerializer.Serialize(new { ticker = "AAPL", status = "OK", queryCount = bars.Length, resultsCount = bars.Length, results = bars, adjusted = true })
                : JsonSerializer.Serialize(new { symbol = "AAPL", bars, next_page_token = (string?)null });
            return new(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        using var http = new HttpClient(handler);
        using BaseHistoricalDataProvider provider = source == "polygon"
            ? new PolygonHistoricalDataProvider("sample", http, timeProvider: _clock)
            : new AlpacaHistoricalDataProvider("sample", "sample", "iex", source == "alpaca" ? "raw" : "all",
                5, 200, http, null, _clock);
        using var service = new HistoricalBackfillService([provider], checkpointStore: new BackfillStatusStore(_root.FullName))
        {
            ResolveSessionsAsync = calendar ? (_, from, to, _) => Task.FromResult<HistoricalSessionSchedule?>(
                new("us-stocks", _omitFromCalendar ? [] :
                    Enumerable.Range(from.DayNumber, to.DayNumber - from.DayNumber + 1).Select(DateOnly.FromDayNumber).ToArray()))
                : null
        };
        var options = new StorageOptions { RootPath = _root.FullName };
        await using var pipeline = new EventPipeline(new JsonlStorageSink(options, new JsonlStoragePolicy(options)),
            capacity: 1000, enablePeriodicFlush: false);
        return await service.RunAsync(new AppBackfillRequest(provider.Name, ["AAPL"],
            _includePrevious ? Session.AddDays(-1) : Session, Session, ResumeFromCheckpoint: resume), pipeline);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 8, 15, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
