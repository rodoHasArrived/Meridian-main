using System.Globalization;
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
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Tests.TestHelpers;
using Xunit;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

public sealed partial class PartialDailyRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("daily-recovery-");
    private readonly List<Uri> _sent = [];
    private readonly Clock _clock = new();
    private Meridian.Contracts.SecurityMaster.IHistoricalTickerWindowResolver? _resolver;
    private HistoricalSessionSchedule? _schedule;
    private bool _openEnded;
    private bool _research;
    private string _feed = "iex";
    private string _adjustment = "all";
    private decimal _scale = 1m;

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task WithoutCalendar_AWeekendDoesNotDisqualifyTheClosedFriday()
    {
        _clock.Now = new(2026, 12, 14, 16, 0, 0, TimeSpan.Zero);
        var result = await ReadAsync(11, 14, false, 11, 14);
        result.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(14));
        (await EffectiveAsync()).Should().Equal((11, 25m));
        var friday = await ReadAsync(11, 11, true, 11);
        friday.SkippedSymbols.Should().Equal("AAPL");
        _sent.Should().ContainSingle();
    }

    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    public async Task WithoutCalendar_AMissingWeekdayStillNeedsACompleteRefresh(int today)
    {
        _clock.Now = new(2026, 12, today, 16, 0, 0, TimeSpan.Zero);
        // Thursday and Monday. The provider omitted Friday.
        var initial = await ReadAsync(10, 14, false, 10, 14);
        initial.SymbolValidationSignals.Should().ContainSingle().Which.Status.Should().Be("Warn");
        _clock.Now = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero);
        var refreshed = await ReadAsync(10, 14, true, 10, 11, 14);
        refreshed.SkippedSymbols.Should().BeEmpty();
        _sent.Last().Query.Should().Contain("start=2026-12-10");
        (await EffectiveAsync()).Should().Equal((10, 25m), (11, 25m), (14, 25.1m));
    }

    [Fact]
    public async Task OpenEndedRange_UsesTheExchangeCalendarForTheClosedPrefix()
    {
        _clock.Now = new(2026, 12, 30, 16, 0, 0, TimeSpan.Zero);
        _schedule = new HistoricalSessionSchedule("XNYS", [Day(23), Day(24), Day(28), Day(29), Day(30)]);
        _openEnded = true;
        var result = await ReadAsync(23, 30, false, 23, 24, 28, 29, 30);
        result.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(30));
        (await EffectiveAsync()).Should().Equal((23, 25m), (24, 25m), (28, 25m), (29, 25m));
    }

    [Fact]
    public async Task OpenEndedSip_ResumeMustAcquireThePriorDayAgainAfterTheDelay()
    {
        _feed = "sip";
        _openEnded = true;
        _schedule = new HistoricalSessionSchedule("XNYS", [Day(28)]);
        _clock.Now = new(2026, 12, 29, 5, 14, 59, TimeSpan.Zero);
        var open = (await ReadAsync(28, 28, false, 28)).BatchReceipts!.Single();
        open.PartialSessions.Should().Equal(Day(28));
        (await EffectiveAsync()).Should().BeEmpty();

        _clock.Now = _clock.Now.AddSeconds(1);
        // Elapsed time alone cannot promote the price to a completed session.
        (await EffectiveAsync()).Should().BeEmpty();
        var closed = (await ReadAsync(28, 28, true, 28)).BatchReceipts!.Single();
        closed.PartialSessions.Should().BeNull();
        closed.RevisionId.Should().NotBe(open.RevisionId);
        (await EffectiveAsync()).Should().Equal((28, 25.1m));
        _sent.Should().HaveCount(2).And.OnlyContain(uri => !uri.Query.Contains("&end="));

        _openEnded = false;
        (await ReadAsync(28, 28, true, 28)).SkippedSymbols.Should().Equal("AAPL");
        _sent.Should().HaveCount(2);
        var batches = new BackfillStatusStore(_root.FullName).Batches;
        (await batches.ReadAsync(open.RevisionId))!.Receipt.PartialSessions.Should().Equal(Day(28));
    }

    [Fact]
    public async Task OpenEndedClosedRange_StartingOnAHolidayAcceptsTheNextSession()
    {
        _clock.Now = new(2026, 12, 29, 5, 1, 0, TimeSpan.Zero);
        _schedule = new HistoricalSessionSchedule("XNYS", [Day(28)]);
        _openEnded = true;
        await ReadAsync(25, 28, false, 28);
        (await EffectiveAsync()).Should().Equal((28, 25.1m));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task VerifiedCoverage_OverlappingAnOpenRepricingNeedsBothDaysAgain(
        bool attemptNarrowFirst, bool unbounded, bool research)
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        _scale = 2m;
        await ReadAsync(14, 14, false, 14);
        (await EffectiveAsync()).Should().Equal((14, 50.2m));
        _clock.Now = _clock.Now.AddHours(1);
        _scale = 1m;
        await ReadAsync(14, 15, false, 14, 15);
        (await EffectiveAsync()).Should().Equal((14, 50.2m));

        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        if (attemptNarrowFirst)
        {
            _openEnded = unbounded;
            _research = research;
            var narrow = await ReadAsync(15, 15, true, 15);
            _sent.Last().Query.Should().Contain("start=2026-12-15");
            (await EffectiveAsync()).Should().Equal((14, 50.2m));
            narrow.SymbolValidationSignals.Should().ContainSingle().Which.Status.Should().Be("Warn");
            _openEnded = false;
            _research = false;
            _clock.Now = _clock.Now.AddMinutes(1);
        }
        await VerifyPendingThenCompleteAsync(15, (14, 50.2m));
        (await ReadAsync(14, 15, true, 14, 15)).SkippedSymbols.Should().Equal("AAPL");
    }

    [Theory]
    [InlineData(18, true)]
    [InlineData(20, true)]
    [InlineData(21, false)]
    public async Task FridayRetry_ResolvesAnOpenAdjustmentThroughSundayButNeverThroughMonday(int end, bool complete)
    {
        _clock.Now = new(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        await SeedLegacyPricesAsync(17);
        _clock.Now = _clock.Now.AddHours(1);
        var original = await ReadAsync(17, end, false, 17, 18);
        original.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(18));
        (await EffectiveAsync()).Should().Equal((17, 50m));
        _clock.Now = new(2026, 12, 19, 6, 0, 0, TimeSpan.Zero);
        var retry = await ReadAsync(17, 18, true, 17, 18);
        retry.SkippedSymbols.Should().BeEmpty();
        if (complete)
        {
            (await EffectiveAsync()).Should().Equal((17, 25m), (18, 25.1m));
            (await ReadAsync(17, 18, true, 17, 18)).SkippedSymbols.Should().Equal("AAPL");
        }
        else
        {
            retry.SymbolValidationSignals.Single().Status.Should().Be("Warn");
            (await EffectiveAsync()).Should().Equal((17, 50m));
        }
    }

    [Fact]
    public async Task LegacySipPrefix_AndNewlyCoveredSuffix_CanFinishOnResume()
    {
        _feed = "sip";
        _clock.Now = new(2026, 12, 19, 6, 0, 0, TimeSpan.Zero);
        var store = new BackfillStatusStore(_root.FullName);
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, "alpaca", "closed-daily-v1:sip:all",
            [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], ["alpaca"])]);
        await ReadAsync(16, 18, false, 16, 17, 18);
        _clock.Now = _clock.Now.AddMinutes(1);

        await ReadAsync(14, 18, true, 14, 15, 16, 17, 18);
        _sent.Should().HaveCount(2);
        _sent[^1].Query.Should().Contain("start=2026-12-14").And.Contain("end=2026-12-19");
        (await ReadAsync(14, 18, true, 14, 15, 16, 17, 18)).SkippedSymbols.Should().Equal("AAPL");
        (await EffectiveAsync()).Should().Equal((14, 25m), (15, 25m), (16, 25m), (17, 25m), (18, 25.1m));
        _sent.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(false, "all", 1)]
    [InlineData(true, "all", 1)]
    [InlineData(false, "raw", 2)]
    [InlineData(true, "raw", 2)]
    public async Task SupersededSipCoverage_OnlyAdjustedPricesNeedTheWholeWindow(
        bool research, string adjustment, int calls)
    {
        _feed = "sip";
        _adjustment = adjustment;
        _research = research;
        _clock.Now = new(2026, 12, 19, 6, 0, 0, TimeSpan.Zero);
        var store = new BackfillStatusStore(_root.FullName);
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Planning is offline."));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", _feed, adjustment, 5, 200, http, null, _clock);
        using var service = new HistoricalBackfillService([provider], checkpointStore: store);
        var request = new AppBackfillRequest("alpaca", ["AAPL"], Day(14), Day(18), ResumeFromCheckpoint: true)
        {
            SourcePolicy = research ? new() { Use = "research" } : null
        };
        var route = service.ResolveRunProvider(request);
        var earlier = HistoricalAcquisitionEvidence.SupersededDailyCheckpointFeeds(route).Last();
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, "alpaca", earlier,
            [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], ["alpaca"])]);

        // A newer, verified day splits the remaining dates into two gaps.
        await ReadAsync(16, 16, false, 16);
        _clock.Now = _clock.Now.AddMinutes(1);
        long? Planned() => BackfillQuotaPlanner.Estimate(request, provider, null, store,
            _clock.Now, service.ResolveRunProvider(request)).ExpectedRequests;
        Planned().Should().Be(calls);
        await ReadAsync(14, 18, true, 14, 15, 16, 17, 18);
        _sent.Should().HaveCount(1 + calls);
        Planned().Should().Be(0);
        (await ReadAsync(14, 18, true, 14, 15, 16, 17, 18)).SkippedSymbols.Should().Equal("AAPL");
        _sent.Should().HaveCount(1 + calls);
        store.TryReadSymbolCoverage(DataGranularity.Daily, "alpaca", earlier)!["AAPL"]
            .Should().Equal(new BackfillCoverageRange(Day(14), Day(15), 2));
    }

    [Fact]
    public async Task PolicyRefresh_SharesPriceIdentityWithPreviousDirectDownload()
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        _scale = 2m;
        await ReadAsync(14, 14, false, 14);
        _clock.Now = _clock.Now.AddHours(1);
        _scale = 1m;
        _research = true;
        await ReadAsync(14, 15, false, 14, 15);
        (await EffectiveAsync()).Should().Equal((14, 50.2m));
        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        _research = false;
        var narrow = await ReadAsync(15, 15, true, 15);
        (await EffectiveAsync()).Should().Equal((14, 50.2m));
        narrow.SymbolValidationSignals.Single().Status.Should().Be("Warn");
        _clock.Now = _clock.Now.AddMinutes(1);
        await VerifyPendingThenCompleteAsync(15, (14, 50.2m));
    }

    [Fact]
    public async Task ResumingDuringAPendingRefresh_PlansTheSameCallsAsExecution()
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        _scale = 2m;
        await ReadAsync(14, 14, false, 14);
        var store = new BackfillStatusStore(_root.FullName);
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("A plan must use local evidence."));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", "iex", "all", 5, 200, http, null, _clock);
        using var service = new HistoricalBackfillService([provider], checkpointStore: store);
        var request = new AppBackfillRequest(provider.Name, ["AAPL"], Day(14), Day(14), ResumeFromCheckpoint: true);
        long? Planned() => BackfillQuotaPlanner.Estimate(request, provider, null, store,
            _clock.Now, service.ResolveRunProvider(request)).ExpectedRequests;
        Planned().Should().Be(0);
        _clock.Now = _clock.Now.AddHours(1);
        _scale = 1m;
        await ReadAsync(14, 15, false, 14, 15);
        Planned().Should().Be(1);
        var sent = _sent.Count;
        _clock.Now = _clock.Now.AddHours(1);
        await ReadAsync(14, 14, true, 14);
        _sent.Count.Should().Be(sent + 1);
        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        await ReadAsync(14, 15, true, 14, 15);
        Planned().Should().Be(1);
        (await EffectiveAsync()).Should().Equal((14, 50.2m));
        await CompleteWeekAsync();
        Planned().Should().Be(0);
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false, "iex", "iex:all")]
    [InlineData(true, "iex", "iex:all")]
    [InlineData(false, "sip", "closed-daily-v1:sip:all")]
    [InlineData(true, "sip", "closed-daily-v1:sip:all")]
    [InlineData(true, "sip", "sip:all")]
    public async Task LegacyAdjustedCoverage_NeedsFreshPricesTogetherAfterTheOpenDayCloses(
        bool includeCalendar, string feed, string legacyKey)
    {
        _feed = feed;
        var before = new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        _clock.Now = before;
        var store = new BackfillStatusStore(_root.FullName);
        var writer = new JsonlBackfillBarWriter(_root.FullName, _clock);
        var old = new List<HistoricalBar>();
        foreach (var day in new[] { 14, 15 })
        {
            var bar = new HistoricalBar("AAPL", Day(day), 50, 52, 48, 50, 1000, "alpaca",
                IsAdjusted: true, PriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(Day(day)), "1Day",
                    TimeSpan.FromDays(1), "daily", false)
                { Feed = feed, TradeCount = 10, Vwap = 50m }
            };
            old.Add(bar);
            await writer.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
        }
        await writer.RecordDownloadAsync("old", Day(14), Day(15), old, "alpaca");
        await store.WriteSymbolCoverageAsync(DataGranularity.Daily, "alpaca", legacyKey,
            [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(15), 2)], ["alpaca"])]);

        _clock.Now = before.AddHours(1);
        var open = await ReadAsync(14, 15, true, 14, 15);
        open.SkippedSymbols.Should().BeEmpty();
        open.BatchReceipts.Should().ContainSingle();
        open.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(15));
        (await EffectiveAsync()).Should().Equal((14, 50m), (15, 50m));
        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        await VerifyPendingThenCompleteAsync(15, (14, 50m), (15, 50m));
        (await ReadAsync(14, 15, true, 14, 15)).SkippedSymbols.Should().Equal("AAPL");
        _sent.Should().HaveCount(3);

        // After a complete replacement, the next session can advance independently.
        _clock.Now = new(2026, 12, 22, 5, 1, 0, TimeSpan.Zero);
        if (includeCalendar)
            _schedule = new HistoricalSessionSchedule("XNYS", [Day(14), Day(15), Day(16), Day(17), Day(18), Day(21)]);
        var next = await ReadAsync(14, 21, true, 14, 15, 16, 17, 18, 21);
        next.SkippedSymbols.Should().BeEmpty();
        _sent.Last().Query.Should().Contain("start=2026-12-19");
        (await EffectiveAsync()).Should().Equal((14, 25m), (15, 25m), (16, 25m), (17, 25m), (18, 25.1m), (21, 25.1m));
        (await ReadAsync(21, 21, true, 21)).SkippedSymbols.Should().Equal("AAPL");
        // Only the exchange calendar can certify the intervening empty weekend.
        var current = feed == "sip" ? "closed-daily-v2:sip:all" : "closed-daily-v1:iex:all";
        store.TryReadSymbolCoverage(DataGranularity.Daily, "alpaca", legacyKey)!["AAPL"]
            .Should().Equal(new BackfillCoverageRange(Day(14), Day(15), 2));
        var verified = store.TryReadSymbolCoverage(DataGranularity.Daily, "alpaca", current);
        verified.Should().ContainKey("AAPL");
        var missing = BackfillCoverageMath.Missing(Day(14), Day(21), verified!["AAPL"]);
        if (includeCalendar)
        {
            missing.Should().BeEmpty();
            (await ReadAsync(14, 21, true, 14, 15, 16, 17, 18, 21)).SkippedSymbols.Should().Equal("AAPL");
        }
        else
        {
            missing.Should().ContainSingle().Which.Should().Be(((DateOnly?)Day(19), (DateOnly?)Day(20)));
        }
        _sent.Should().HaveCount(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedClosedReplacement_CannotCheckpointWithoutALaterRetainedPrice(bool resume)
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        await SeedLegacyPricesAsync(14, 15);
        _clock.Now = _clock.Now.AddHours(1);
        for (var i = 0; i < 2; i++)
        {
            var shortPull = await ReadAsync(14, 14, resume || i != 0, 14);
            shortPull.SkippedSymbols.Should().BeEmpty();
            shortPull.SymbolValidationSignals.Single().Status.Should().Be("Warn");
            (await EffectiveAsync()).Should().Equal((14, 50m), (15, 50m));
            _sent.Should().HaveCount(i + 1);
            _clock.Now = _clock.Now.AddMinutes(1);
        }
        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        await VerifyPendingThenCompleteAsync(15, (14, 50m), (15, 50m));
        (await ReadAsync(14, 15, true, 14, 15)).SkippedSymbols.Should().Equal("AAPL");
        _sent.Should().HaveCount(4);
    }

    [Fact]
    public async Task LegacyOverlap_WithOnlyOneOlderPrice_BlocksANarrowRetryUntilBothDaysAreConfirmed()
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        await SeedLegacyPricesAsync(14);
        await new BackfillStatusStore(_root.FullName).WriteSymbolCoverageAsync(DataGranularity.Daily,
            "alpaca", "iex:all", [new BackfillCoverageUpdate("AAPL", [new(Day(14), Day(14), 1)], ["alpaca"])]);
        _clock.Now = _clock.Now.AddHours(1);
        var open = await ReadAsync(14, 15, true, 14, 15);
        open.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(15));
        (await EffectiveAsync()).Should().Equal((14, 50m));
        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        var narrow = await ReadAsync(15, 15, true, 15);
        (await EffectiveAsync()).Should().Equal((14, 50m));
        narrow.SymbolValidationSignals.Single().Status.Should().Be("Warn");
        _clock.Now = _clock.Now.AddMinutes(1);
        await VerifyPendingThenCompleteAsync(15, (14, 50m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OverlappingRefresh_MustIncludeEarlierPricesEvenWhenTheyHaveNoManifest(bool startWhileOpen)
    {
        _clock.Now = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);
        await SeedLegacyPricesAsync(14, 15);
        if (startWhileOpen)
        {
            _clock.Now = _clock.Now.AddHours(1);
            var open = await ReadAsync(15, 16, false, 15, 16);
            open.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(16));
        }
        _clock.Now = new(2026, 12, 17, 5, 1, 0, TimeSpan.Zero);
        var narrow = await ReadAsync(15, 16, true, 15, 16);
        _clock.Now = new(2026, 12, 18, 5, 1, 0, TimeSpan.Zero);
        await ReadAsync(17, 17, true, 17);
        (await EffectiveAsync()).Should().Equal((14, 50m), (15, 50m));
        narrow.SymbolValidationSignals.Single().Status.Should().Be("Warn");
        _clock.Now = _clock.Now.AddMinutes(1);
        await VerifyPendingThenCompleteAsync(17, (14, 50m), (15, 50m));
        (await ReadAsync(14, 17, true, 14, 15, 16, 17)).SkippedSymbols.Should().Equal("AAPL");
    }

    [Fact]
    public async Task OnlyAnUnmarkedPriceOnTheOpenDay_CannotAuthorizeANewAdjustedPrefix()
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        await SeedLegacyPricesAsync(15);
        _clock.Now = _clock.Now.AddHours(1);
        var initial = await ReadAsync(14, 15, false, 14, 15);
        initial.BatchReceipts!.Single().PartialSessions.Should().Equal(Day(15));
        (await EffectiveAsync()).Should().Equal((15, 50m));
        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        var narrow = await ReadAsync(15, 15, true, 15);
        narrow.SymbolValidationSignals.Single().Status.Should().Be("Warn");
        (await EffectiveAsync()).Should().Equal((15, 50m));
        _clock.Now = _clock.Now.AddMinutes(1);
        await VerifyPendingThenCompleteAsync(15, (15, 50m));
    }

    private async Task VerifyPendingThenCompleteAsync(int last, params (int Day, decimal Close)[] previous)
    {
        // The previous day is now closed, but the request omitted today's
        // weekday. Its changed prices cannot replace the older adjusted series.
        var partial = await ReadAsync(14, last, true, Enumerable.Range(14, last - 13).ToArray());
        partial.SkippedSymbols.Should().BeEmpty();
        partial.SymbolValidationSignals.Single().Status.Should().Be("Warn");
        _sent.Last().Query.Should().Contain("start=2026-12-14");
        (await EffectiveAsync()).Should().Equal(previous);
        await CompleteWeekAsync();
    }

    private async Task CompleteWeekAsync()
    {
        _clock.Now = new(2026, 12, 19, 6, 0, 0, TimeSpan.Zero);
        var closed = await ReadAsync(14, 18, true, 14, 15, 16, 17, 18);
        closed.SkippedSymbols.Should().BeEmpty();
        _sent.Last().Query.Should().Contain("start=2026-12-14");
        (await EffectiveAsync()).Should().Equal((14, 25m), (15, 25m), (16, 25m), (17, 25m), (18, 25.1m));
        (await ReadAsync(14, 18, true, 14, 15, 16, 17, 18)).SkippedSymbols.Should().Equal("AAPL");
    }

    private async Task SeedLegacyPricesAsync(params int[] days)
    {
        var writer = new JsonlBackfillBarWriter(_root.FullName, _clock);
        foreach (var day in days)
        {
            var bar = new HistoricalBar("AAPL", Day(day), 50, 52, 48, 50, 1000, "alpaca",
                IsAdjusted: true, PriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(Day(day)), "1Day",
                    TimeSpan.FromDays(1), "daily", false)
                { Feed = "iex", TradeCount = 10, Vwap = 50m }
            };
            await writer.WriteAsync(DataGranularity.Daily, [bar], "alpaca");
        }
    }

    [Fact]
    public async Task PartialReceipt_RetainsTickerOwnershipAcrossTheClosedRetry()
    {
        _clock.Now = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        var owner = new BackfillTickerWindow(Guid.Parse("41bfbc65-cccc-4444-aaaa-9f3de0aba1a8"), 9,
            "AAPL", DateTimeOffset.UnixEpoch, null);
        _resolver = new Owner(owner);
        var initial = await ReadAsync(14, 15, false, 14, 15);
        var partial = initial.BatchReceipts!.Single();
        partial.TickerWindow.Should().Be(owner);
        partial.PartialSessions.Should().Equal(Day(15));

        _clock.Now = new(2026, 12, 16, 5, 1, 0, TimeSpan.Zero);
        var closed = (await ReadAsync(14, 15, true, 14, 15)).BatchReceipts!.Single();
        closed.TickerWindow.Should().Be(owner);
        closed.PartialSessions.Should().BeNull();
        closed.RevisionId.Should().NotBe(partial.RevisionId);
        var batches = new BackfillStatusStore(_root.FullName).Batches;
        foreach (var receipt in new[] { partial, closed })
        {
            var retained = await batches.ReadAsync(receipt.RevisionId);
            retained!.Validate();
            retained.Receipt.TickerWindow.Should().Be(owner);
            retained.Receipt.PartialSessions.Should().BeEquivalentTo(receipt.PartialSessions);
        }
    }

    private sealed class Owner(BackfillTickerWindow ownership) : Meridian.Contracts.SecurityMaster.IHistoricalTickerWindowResolver
    {
        public Task<string> ResolveTickerForDateAsync(string symbol, DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(ownership.Ticker);

        public Task<BackfillTickerWindow?> ResolveWindowAsync(string symbol, DateOnly from, DateOnly through,
            CancellationToken ct = default) => Task.FromResult<BackfillTickerWindow?>(ownership);
    }

    private async Task<(int Day, decimal Close)[]> EffectiveAsync()
    {
        var rows = new List<MarketEvent>();
        await foreach (var row in new JsonlReplayer(_root.FullName).ReadEventsAsync())
            rows.Add(row);

        var chosen = await HistoricalBarVersions.SelectAsync(rows, new SeriesDownloads(_root.FullName));
        // Selection keeps identical copies carrying distinct batch evidence.
        // Verify the complete financial identity before projecting one daily price.
        var selected = chosen.Select(item => (HistoricalBar)item.Payload).ToArray();
        HistoricalBarVersions.ProjectionProblem(selected).Should().BeNull();
        foreach (var session in selected.GroupBy(bar => bar.SessionDate))
            session.Select(BackfillBatchRevision.HashHistoricalRow).Distinct().Should().ContainSingle();
        return selected.DistinctBy(BackfillBatchRevision.HashHistoricalRow).OrderBy(bar => bar.SessionDate)
            .Select(bar => (bar.SessionDate.Day, bar.Close)).ToArray();
    }

    private static DateOnly Day(int day) => new(2026, 12, day);

    private async Task<Meridian.Contracts.Backfill.BackfillResult> ReadAsync(int first, int last, bool resume, params int[] days)
    {
        using var handler = new StubHttpMessageHandler(req =>
        {
            req.Method.Should().Be(HttpMethod.Get);
            _sent.Add(req.RequestUri!);
            // A split retry makes two GETs on one rate limiter. Advance the test clock between sends.
            _clock.Now = _clock.Now.AddSeconds(1);
            var start = Uri.UnescapeDataString(req.RequestUri!.Query.Split("start=")[1].Split('&')[0]);
            var requested = DateTimeOffset.Parse(start, CultureInfo.InvariantCulture);
            var end = req.RequestUri.Query.Contains("&end=", StringComparison.Ordinal)
                ? DateTimeOffset.Parse(Uri.UnescapeDataString(req.RequestUri.Query.Split("&end=")[1].Split('&')[0]),
                    CultureInfo.InvariantCulture)
                : DateTimeOffset.MaxValue;
            var bars = days.Where(day => day >= requested.Day && UsEquityTradeDate.CalendarStartUtc(Day(day)) <= end).Select(day => new
            {
                t = UsEquityTradeDate.CalendarStartUtc(Day(day)),
                o = 25 * _scale,
                h = 26 * _scale,
                l = 24 * _scale,
                c = (day == last && _clock.Now.Day > last ? 25.1m : 25m) * _scale,
                v = 1000,
                n = 10,
                vw = 25 * _scale
            }).ToArray();
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { symbol = "AAPL", bars, next_page_token = (string?)null }))
            };
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("sample", "sample", _feed, _adjustment, 5, 200, http, null, _clock);
        using var service = new HistoricalBackfillService([provider], checkpointStore: new BackfillStatusStore(_root.FullName),
            symbolTimelineResolver: _resolver)
        {
            ObservationClock = _clock,
            ResolveSessionsAsync = _schedule is null ? null : (_, _, _, _) => Task.FromResult<HistoricalSessionSchedule?>(_schedule)
        };
        var options = new StorageOptions { RootPath = _root.FullName };
        await using var pipeline = new EventPipeline(new JsonlStorageSink(options, new JsonlStoragePolicy(options)),
            capacity: 1000, enablePeriodicFlush: false);
        return await service.RunAsync(new AppBackfillRequest(provider.Name, ["AAPL"], Day(first), _openEnded ? null : Day(last),
            ResumeFromCheckpoint: resume)
        { SourcePolicy = _research ? new() { Use = "research" } : null }, pipeline);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
