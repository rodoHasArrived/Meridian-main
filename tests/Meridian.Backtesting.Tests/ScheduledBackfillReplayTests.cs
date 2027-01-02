using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// Bars stored by a deployment-scheduled backfill replay through a Strategy Builder backtest, in
/// the current form and in the bare form earlier versions stored.
/// </summary>
public sealed class ScheduledBackfillReplayTests : IDisposable
{
    private static readonly DateOnly First = new(2026, 1, 5);
    private const int Sessions = 40;

    private readonly string _base = Path.Combine(Path.GetTempPath(), $"meridian-scheduled-replay-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_base))
            Directory.Delete(_base, recursive: true);
    }

    [Fact]
    public async Task BarVersions_PreserveFractionOnlyCorrectionsThroughScheduledStorage()
    {
        var root = Root("fractional-versions");
        var original = Bars().First();
        await WriteScheduledAsync(root, [original with { ExactVolume = original.Volume + 0.25m }]);
        await WriteScheduledAsync(root, [original with { ExactVolume = original.Volume + 0.75m }]);
        var versions = await new StrategyBuilderBarVersionService(root).ListAsync(["SPY"], First, First.AddDays(60), null);
        var row = Assert.Single(versions.Bars);
        row.Versions.Select(v => v.ExactVolume).Should().Equal(original.Volume + 0.25m, original.Volume + 0.75m);
        var json = JsonSerializer.SerializeToElement(row.Versions[0]);
        Assert.Equal(JsonValueKind.String, json.GetProperty("ExactVolume").ValueKind);
    }

    [Fact]
    public async Task Backtest_OverScheduledBackfillBars_MatchesTheSameBarsStoredByTheWorkstation()
    {
        var scheduled = Root("scheduled");
        var workstation = Root("workstation");
        await WriteScheduledAsync(scheduled, Bars());
        await WriteWorkstationAsync(workstation, Bars());

        var actual = await RunAsync(scheduled);
        var expected = await RunAsync(workstation);

        actual.Error.Should().BeNull();
        actual.Summary!.TradingDays.Should().Be(Sessions);
        actual.Fills.Should().NotBeEmpty().And.Equal(expected.Fills);
        actual.Summary.Should().Be(expected.Summary);
        actual.DataSources.Should().Equal(new StrategyBuilderDataSource("SPY", "STOOQ", Sessions));
    }

    [Fact]
    public async Task Backtest_OverFilesInTheRetiredBareForm_MatchesCurrentForm_AndLeavesTheFilesUnchanged()
    {
        var current = Root("current");
        var retired = Root("retired");
        await WriteScheduledAsync(current, Bars());
        await WriteRetiredAsync(retired, Bars());
        var before = Snapshot(retired);

        var actual = await RunAsync(retired);

        actual.Error.Should().BeNull();
        actual.Summary.Should().Be((await RunAsync(current)).Summary);
        Snapshot(retired).Should().Equal(before);
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw, true)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted, false)]
    [InlineData(HistoricalPriceBasis.Unknown, false)]
    public async Task Backtest_OverSessionsDownloadedAgain_UsesOneVersionOfEachBar(HistoricalPriceBasis basis, bool usesLatest)
    {
        // The second download restates the last ten sessions at half the price, as a vendor does to
        // adjusted history after a split. Mixing the two scales would show a 50% fall.
        var original = Bars().Select(bar => Restate(bar, basis, 1m)).ToArray();
        var again = original.Skip(Sessions - 10).Select(bar => Restate(bar, basis, 0.5m)).ToArray();
        var root = Root("versions");
        await WriteScheduledAsync(root, original);
        await WriteScheduledAsync(root, again);
        var expectedRoot = Root("expected");
        await WriteScheduledAsync(expectedRoot, usesLatest ? [.. original.Take(Sessions - 10), .. again] : original);

        var actual = await RunAsync(root);

        var expected = await RunAsync(expectedRoot);
        actual.Error.Should().Be(expected.Error);
        actual.Summary.Should().Be(expected.Summary);
        actual.Fills.Should().Equal(expected.Fills);
        actual.DataSources.Should().Equal(new StrategyBuilderDataSource("SPY", "STOOQ", Sessions));
        actual.RepeatedSessions.Should().BeFalse();
        actual.Warnings.Should().ContainSingle(warning => warning.Contains("were set aside", StringComparison.Ordinal))
            .Which.Should().StartWith(usesLatest ? "10 stored bars for SPY" : "10 later versions of stored bars for SPY");
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted)]
    public async Task Rerun_AtTheRecordedCutoff_RepeatsTheFirstRun_AfterBarsAreDownloadedAgain(HistoricalPriceBasis basis)
    {
        var original = Bars().Select(bar => Restate(bar, basis, 1m)).ToArray();
        var root = Root("cutoff");
        await WriteScheduledAsync(root, original);
        var first = await RunAsync(root);
        // Ten sessions restated, and one bar the first run never saw.
        await WriteScheduledAsync(root, original.Skip(Sessions - 10).Select(bar => Restate(bar, basis, 0.5m)));
        var last = original[^1];
        await WriteScheduledAsync(root, [new HistoricalBar(last.Symbol, last.SessionDate.AddDays(3), 100m, 101m, 99m, 100m,
            1_000_000, last.Source, PriceBasis: basis)]);

        var rerun = await RunAsync(root, first.DataReceivedThroughUtc);
        var latest = await RunAsync(root);

        first.Error.Should().BeNull();
        first.DataReceivedThroughUtc.Should().NotBeNull();
        rerun.Error.Should().BeNull();
        rerun.Summary.Should().Be(first.Summary);
        rerun.Fills.Should().Equal(first.Fills);
        rerun.Equity.Should().Equal(first.Equity);
        rerun.DataReceivedThroughUtc.Should().Be(first.DataReceivedThroughUtc);
        rerun.Warnings.Should().ContainSingle(warning => warning.StartsWith("11 stored records for SPY were left out", StringComparison.Ordinal));
        rerun.Warnings.Should().NotContain(warning => warning.Contains("were set aside", StringComparison.Ordinal));
        latest.Summary!.TradingDays.Should().Be(Sessions + 1);
        latest.DataReceivedThroughUtc.Should().BeAfter(first.DataReceivedThroughUtc!.Value);
    }

    [Fact]
    public async Task Rerun_AtTheRecordedCutoff_MeasuresTheBenchmarkOnTheBarsTheFirstRunRead()
    {
        var root = Root("benchmark-cutoff");
        var benchmark = Bars("QQQ");
        await WriteScheduledAsync(root, [.. Bars(), .. benchmark]);
        var first = await RunAsync(root, benchmark: "QQQ");
        // The benchmark's last ten sessions are downloaded again at half the price.
        await WriteScheduledAsync(root, benchmark.Skip(Sessions - 10).Select(bar => Restate(bar, HistoricalPriceBasis.Unknown, 0.5m)));

        var rerun = await RunAsync(root, first.DataReceivedThroughUtc, benchmark: "QQQ");
        var latest = await RunAsync(root, benchmark: "QQQ");

        first.Error.Should().BeNull();
        first.Benchmark.Should().NotBeNull();
        first.Benchmark!.BenchmarkTotalReturn.Should().NotBeNull();
        rerun.Benchmark.Should().BeEquivalentTo(first.Benchmark, "the cutoff applies to the benchmark's bars as it does to the run's");
        latest.Benchmark!.BenchmarkTotalReturn.Should().NotBe(first.Benchmark.BenchmarkTotalReturn);
        latest.Benchmark.BenchmarkTotalReturn.Should().BeNull("a partial restatement on an unknown scale is not a benchmark return");
        latest.Benchmark.UnavailableReason.Should().Contain("unknown price basis");
    }

    [Fact]
    public async Task Cutoff_BeforeAnyBarWasReceived_IsRefused()
    {
        var root = Root("too-early");
        await WriteScheduledAsync(root, Bars());

        (await RunAsync(root, DateTimeOffset.UtcNow.AddDays(-1))).Error.Should().Contain("had been received by the data cutoff");
    }

    [Fact]
    public async Task Cutoff_KeepsBarsWithoutAReceiptTime_AndSaysSo()
    {
        var root = Root("undated");
        await WriteRetiredAsync(root, Bars());

        var response = await RunAsync(root, DateTimeOffset.UtcNow.AddDays(-1));

        response.Error.Should().BeNull();
        response.Summary!.TradingDays.Should().Be(Sessions);
        response.Warnings.Should().ContainSingle(warning => warning.StartsWith($"{Sessions} stored records for SPY have no receipt time", StringComparison.Ordinal));
    }

    [Fact]
    public void Cutoff_IsPartOfTheFingerprint_OnlyWhenSet()
    {
        var request = new BacktestRequest(First, First.AddDays(60));
        var cutoff = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(2));

        request.ToRealismDescriptor().ToCanonicalString().Should().NotContain("DataReceivedThroughUtc");
        JsonSerializer.Serialize(request).Should().NotContain("DataReceivedThroughUtc");
        (request with { DataReceivedThroughUtc = cutoff }).ToRealismDescriptor().ToCanonicalString()
            .Should().Contain("DataReceivedThroughUtc").And
            .Be((request with { DataReceivedThroughUtc = cutoff.ToUniversalTime() }).ToRealismDescriptor().ToCanonicalString());
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.SplitAdjusted)]
    [InlineData(HistoricalPriceBasis.Unknown)]
    public async Task WholeAdjustedSeriesDownloadedAgain_ReplacesTheOriginal_AndARerunAtTheCutoffDoesNot(HistoricalPriceBasis basis)
    {
        // The source restates everything before the last five sessions, which it repeats unchanged.
        var original = Bars().Select(bar => Restate(bar, basis, 1m)).ToArray();
        HistoricalBar[] restated = [.. original.Take(Sessions - 5).Select(bar => Restate(bar, basis, 0.5m)), .. original.Skip(Sessions - 5)];
        var root = Root("whole-series");
        await WriteScheduledAsync(root, original);
        var before = await RunAsync(root);
        await WriteScheduledAsync(root, restated);
        await RecordAsync(root, restated, First);
        var expectedRoot = Root("whole-expected");
        await WriteScheduledAsync(expectedRoot, restated);

        var after = await RunAsync(root);

        var expected = await RunAsync(expectedRoot);
        after.Error.Should().Be(expected.Error);
        after.Summary.Should().Be(expected.Summary);
        after.Fills.Should().Equal(expected.Fills);
        after.Warnings.Should().ContainSingle(warning => warning.StartsWith($"{Sessions - 5} earlier versions of stored bars for SPY", StringComparison.Ordinal));
        var rerun = await RunAsync(root, before.DataReceivedThroughUtc);
        rerun.Summary.Should().Be(before.Summary);
        rerun.Fills.Should().Equal(before.Fills);
    }

    [Fact]
    public async Task DownloadThatStartsInsideTheRun_KeepsTheOriginal()
    {
        var original = Bars().Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 1m)).ToArray();
        var again = original.Skip(10).Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 0.5m)).ToArray();
        var root = Root("late-start");
        await WriteScheduledAsync(root, original);
        var before = await RunAsync(root);
        await WriteScheduledAsync(root, again);
        await RecordAsync(root, again, again[0].SessionDate);

        (await RunAsync(root)).Summary.Should().Be(before.Summary);
    }

    [Fact]
    public async Task DamagedSeriesDownloadRecord_RefusesTheRun()
    {
        var bars = Bars().Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 1m)).ToArray();
        var root = Root("damaged-record");
        await WriteScheduledAsync(root, bars);
        await RecordAsync(root, bars, First);
        var file = Directory.EnumerateFiles(Path.Combine(root, "_status", "series-downloads"), "*.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, "{");

        (await RunAsync(root)).Error.Should().Contain("series download record");
    }

    [Theory]
    [InlineData(HistoricalPriceBasis.Raw, 1)]
    [InlineData(HistoricalPriceBasis.SplitAdjusted, 0)]
    public async Task BarVersions_ListChangedSessions_AndMarkTheVersionARunReads(HistoricalPriceBasis basis, int used)
    {
        var root = Root("bar-versions");
        var original = Bars().Select(bar => Restate(bar, basis, 1m)).ToArray();
        await WriteScheduledAsync(root, original);
        var before = DateTimeOffset.UtcNow;
        await WriteScheduledAsync(root, original.Take(2).Select(bar => Restate(bar, basis, 0.5m)));
        var service = new StrategyBuilderBarVersionService(root);

        var listed = await service.ListAsync(["SPY"], First, First.AddDays(60), null);
        var atCutoff = await service.ListAsync(["SPY"], First, First.AddDays(60), before);

        listed.Error.Should().BeNull();
        listed.ChangedSessions.Should().Be(2);
        listed.Bars.Select(row => row.Session).Should().Equal(original[1].SessionDate, original[0].SessionDate);
        var row = listed.Bars[1];
        row.Should().BeEquivalentTo(new { Symbol = "SPY", Source = "STOOQ", PriceBasis = basis });
        row.Versions.Select(version => version.Close).Should().Equal(original[0].Close, original[0].Close / 2);
        row.Versions.Select(version => version.Used).Should().Equal(used == 0, used == 1);
        atCutoff.Bars[1].Versions.Select(version => (version.Used, version.AfterCutoff)).Should().Equal((true, false), (false, true));
    }

    [Fact]
    public async Task DailyBars_DiscoveryUsesFractionalLiquidityAndShowsTheQuantityThatChanged()
    {
        var root = Root("fractional-discovery");
        var bar = new HistoricalBar("SPY", First, 25m, 25m, 25m, 25m, 0, "test", PriceBasis: HistoricalPriceBasis.Raw);
        var writer = new JsonlBackfillBarWriter(root);
        foreach (var quantity in new[] { 0.5m, 0.75m })
            await writer.WriteAsync(DataGranularity.Daily, [bar with { ExactVolume = quantity }], "test");

        var history = await new StrategyBuilderDiscoveryService(root).LoadAsync(
            "SPY", First, StrategyBuilderDiscoveryPriceBasis.AsTraded, null, 365, CancellationToken.None);
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.MedianDollarVolume, history.Bars, 1)
            .Value.Should().Be(18.75d);
        StrategyBuilderDiscoveryMetrics.Calculate(StrategyBuilderDiscoveryMetric.TradedDayShare, history.Bars, 1)
            .Value.Should().Be(1d);
        var changes = await new StrategyBuilderBarVersionService(root).ListAsync(["SPY"], First, First, null);
        var versions = changes.Bars.Should().ContainSingle().Which.Versions;
        versions.Select(row => row.Used).Should().Equal(false, true);
        versions.Select(row => row.ExactVolume).Should().Equal(0.5m, 0.75m);
    }

    [Fact]
    public void DailyBarVersions_WireFormatRetainsExactMeasurementsAndOmitsUnreportedFields()
    {
        var legacy = new StrategyBuilderBarVersion(25m, 26m, 25m, 25m, 0, null, false, false);
        var revised = legacy with
        {
            Used = true,
            ExactVolume = 0.5000000000000000000000000001m,
            AggregateWindow = new HistoricalAggregateWindow(new DateTimeOffset(2026, 1, 5, 5, 0, 0, TimeSpan.Zero),
                "1Day", TimeSpan.FromDays(1), "daily", false)
            { Feed = "iex", Vwap = 25.000000000000000000000000001m, TradeCount = 3 }
        };
        var response = new StrategyBuilderBarVersionsResponse(1,
            [new StrategyBuilderChangedBar("SPY", First, "ALPACA", HistoricalPriceBasis.Raw, [legacy, revised])]);
        var context = StrategyBuilderJsonContext.Default.StrategyBuilderBarVersionsResponse;
        var json = JsonSerializer.SerializeToElement(response, context);
        var rows = json.GetProperty("bars")[0].GetProperty("versions");
        rows[0].TryGetProperty("exactVolume", out _).Should().BeFalse();
        rows[0].TryGetProperty("vwapText", out _).Should().BeFalse();
        rows[1].GetProperty("volume").GetInt64().Should().Be(0);
        rows[1].GetProperty("exactVolume").GetString().Should().Be("0.5000000000000000000000000001");
        rows[1].GetProperty("vwapText").GetString().Should().Be("25.000000000000000000000000001");
        rows[1].GetProperty("aggregateWindow").GetProperty("feed").GetString().Should().Be("iex");
        json.Deserialize(context)!.Bars[0].Versions[1].Should().Be(revised);
    }

    [Fact]
    public async Task DailyBars_VersionReviewShowsMeasurementChangesWithinTheRightFeed()
    {
        var root = Root("feed-versions");
        var bar = new HistoricalBar("SPY", First, 100m, 101m, 99m, 100m, 1000, "alpaca", PriceBasis: HistoricalPriceBasis.Raw);
        var window = new HistoricalAggregateWindow(bar.ToTimestampUtc(), "1Day", TimeSpan.FromDays(1), "daily", false)
        { Feed = "iex", TradeCount = 20, Vwap = 100m };
        var receipt = new DateTimeOffset(2026, 4, 8, 12, 0, 0, TimeSpan.Zero);
        var observations = new[] { window, window with { TradeCount = 21 }, window with { Feed = "sip" } };
        for (var i = 0; i < observations.Length; i++)
        {
            var writer = new JsonlBackfillBarWriter(root, new ReceiptClock(receipt.AddMinutes(i)));
            await writer.WriteAsync(DataGranularity.Daily, [bar with { AggregateWindow = observations[i] }], "alpaca");
        }

        var service = new StrategyBuilderBarVersionService(root);
        var result = await service.ListAsync(["SPY"], First, First, receipt.AddMinutes(1));
        result.Error.Should().BeNull();
        var versions = result.Bars.Should().ContainSingle().Which.Versions;
        versions.Select(row => row.AggregateWindow!.TradeCount).Should().Equal(20, 21);
        versions.Select(row => row.AggregateWindow!.Feed).Should().OnlyContain(feed => feed == "iex");
        versions.Select(row => row.Used).Should().Equal(false, true);
        result.Bars[0].ProjectionProblem.Should().BeNull();

        var mixed = (await service.ListAsync(["SPY"], First, First, null)).Bars.Should().ContainSingle().Which;
        mixed.ProjectionProblem.Should().Contain("Different or unknown feeds");
        mixed.Versions.Select(row => row.SelectedWithinSeries).Should().Equal(false, true);
        mixed.Versions.Should().NotContain(row => row.Used);
    }

    [Fact]
    public async Task EarlierGapFill_RepricingCheckUsesTheSameStudyCapture() =>
        await CheckEarlierGapFillAsync(StudyReplayInputs.DefaultMaxBars);

    [Fact]
    public async Task EarlierGapFill_RepricingCheckUsesTheSameSortedSpool() =>
        await CheckEarlierGapFillAsync(1);

    private async Task CheckEarlierGapFillAsync(int maxBars)
    {
        var root = Root("earlier-gap-fill");
        var original = Bars().Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 1m)).ToArray();
        var start = new DateTimeOffset(2026, 4, 8, 12, 0, 0, TimeSpan.Zero);
        JsonlBackfillBarWriter At(int minutes) => new(root, new ReceiptClock(start.AddMinutes(minutes)));
        var initial = At(-1);
        foreach (var bar in original.Skip(1))
            await initial.WriteAsync(DataGranularity.Daily, [bar], "stooq");
        var before = await RunAsync(root);
        before.Summary!.TradingDays.Should().Be(Sessions - 1);

        // The new Monday sorts before the Tuesday observation that proves
        // this partial download used a different scale.
        var partial = original.Take(2).Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 0.5m)).ToArray();
        await At(1).WriteAsync(DataGranularity.Daily, [partial[0]], "stooq");
        await At(2).WriteAsync(DataGranularity.Daily, [partial[1]], "stooq");
        await At(3).RecordDownloadAsync(
            "partial", First, First.AddDays(1), start, partial, "stooq");

        var inputs = new StudyReplayInputs(First.AddYears(-1), First.AddDays(60), maxBars);
        var service = new StrategyBuilderBacktestService(
            _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(root, new StorageOptions())), root);
        StrategyBuilderBacktestRequest Request(DateTimeOffset? cutoff) => new(
            StrategyDefinitionExamples.MeanReversionDip(), First, First.AddDays(60),
            CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly)
        { DataReceivedThroughUtc = cutoff };
        var rerun = await service.RunAsync(Request(start), inputs, CancellationToken.None);
        rerun.Summary.Should().Be(before.Summary);
        rerun.Warnings.Should().ContainSingle(warning => warning.StartsWith("2 stored records for SPY were left out", StringComparison.Ordinal));
        var after = await service.RunAsync(Request(null), inputs, CancellationToken.None);
        inputs.CaptureAttempts.Should().Be(1);

        after.Error.Should().BeNull();
        after.Summary!.TradingDays.Should().Be(Sessions - 1);
        after.Summary.Should().Be(before.Summary);
        after.Equity.Should().Equal(before.Equity);
        after.Warnings.Should().ContainSingle(warning => warning.StartsWith("2 later versions of stored bars for SPY", StringComparison.Ordinal));
    }

    private sealed class ReceiptClock(DateTimeOffset receipt) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => receipt;
    }

    [Fact]
    public async Task BarVersions_AfterAWholeSeriesIsReplaced_MarkTheNewValues()
    {
        var root = Root("bar-versions-series");
        var original = Bars().Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 1m)).ToArray();
        var restated = original.Select(bar => Restate(bar, HistoricalPriceBasis.SplitAdjusted, 0.5m)).ToArray();
        await WriteScheduledAsync(root, original);
        await WriteScheduledAsync(root, restated);
        await RecordAsync(root, restated, First);

        var listed = await new StrategyBuilderBarVersionService(root).ListAsync(["SPY"], First, First.AddDays(60), null);

        listed.ChangedSessions.Should().Be(Sessions);
        listed.Bars.Should().OnlyContain(row => !row.Versions[0].Used && row.Versions[1].Used);
    }

    private static Task RecordAsync(string root, IReadOnlyList<HistoricalBar> bars, DateOnly from) =>
        new JsonlBackfillBarWriter(root).RecordDownloadAsync(
            "job-1", from, DateOnly.FromDateTime(DateTime.UtcNow), bars, "stooq");

    private static HistoricalBar Restate(HistoricalBar bar, HistoricalPriceBasis basis, decimal scale) =>
        new(bar.Symbol, bar.SessionDate, bar.Open * scale, bar.High * scale, bar.Low * scale, bar.Close * scale,
            bar.Volume, bar.Source, bar.SequenceNumber, PriceBasis: basis);

    [Fact]
    public async Task ScheduledFiles_InEitherForm_DoNotBreakAnInstrumentReadFromTheSharedRoot()
    {
        // SPY has no directory of its own, so replay reads, and validates, every file in the root.
        var root = Root("shared");
        await WriteWorkstationAsync(root, Bars(), Path.Combine("2026-01-05", "SPY", "HistoricalBar.jsonl"));
        await WriteRetiredAsync(root, Bars("AAPL").Take(20));
        await WriteScheduledAsync(root, Bars("AAPL").Skip(20));

        var response = await RunAsync(root);

        response.Error.Should().BeNull();
        response.DataSources.Should().Equal(new StrategyBuilderDataSource("SPY", "STOOQ", Sessions));
    }

    [Fact]
    public async Task DamagedRecord_InAScheduledFile_IsStillRefused()
    {
        var root = Root("damaged");
        await WriteRetiredAsync(root, Bars());
        var file = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).Order().First();
        await File.WriteAllTextAsync(file, (await File.ReadAllTextAsync(file)).Replace("\"close\"", "\"cl\"", StringComparison.Ordinal));

        (await RunAsync(root)).Error.Should().Contain("Malformed JSONL record").And.Contain(Path.GetFileName(file));
    }

    [Theory]
    [InlineData(DataGranularity.Weekly, true, "Weekly")]
    [InlineData(DataGranularity.Weekly, false, "Weekly")]
    [InlineData(DataGranularity.Minute15, false, "15 Minutes")]
    public async Task NonDailyFiles_AreNotReplayedAsDailyBars_AndTheRunSaysSo(DataGranularity granularity, bool retired, string name)
    {
        var root = Root("granularity");
        var daily = Root("daily");
        await WriteScheduledAsync(root, Bars());
        await WriteScheduledAsync(daily, Bars());
        var other = Bars().Take(3).Select(bar => new HistoricalBar("SPY", bar.SessionDate, 500m, 510m, 490m, 505m, 9_000_000, "stooq"));
        if (retired)
            await WriteRetiredAsync(root, other, granularity);
        else
            await WriteScheduledAsync(root, other, granularity);

        var response = await RunAsync(root);

        response.Error.Should().BeNull();
        response.Summary.Should().Be((await RunAsync(daily)).Summary);
        response.Warnings.Should().Contain($"3 {name} bars stored for SPY were left out: the replay reads daily bars.");
    }

    [Fact]
    public async Task IdenticalSessionsStoredByTwoBackfills_AreReplayedOnce()
    {
        var root = Root("identical");
        await WriteScheduledAsync(root, Bars());
        await WriteScheduledAsync(root, Bars().Take(5));
        // Another load numbers its bars differently and may spell the source differently.
        await WriteWorkstationAsync(root, Bars().Select(bar => new HistoricalBar(
            bar.Symbol, bar.SessionDate, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume, "STOOQ", bar.SequenceNumber + 900)));
        var once = Root("once");
        await WriteScheduledAsync(once, Bars());

        var response = await RunAsync(root);

        response.Error.Should().BeNull();
        response.Summary.Should().Be((await RunAsync(once)).Summary);
        response.DataSources.Should().Equal(new StrategyBuilderDataSource("SPY", "STOOQ", Sessions));
        response.RepeatedSessions.Should().BeFalse();
    }

    [Fact]
    public async Task SessionsFromTwoSources_AreBothKept_AndDisclosed()
    {
        var root = Root("different");
        await WriteScheduledAsync(root, Bars());
        await WriteWorkstationAsync(root, Bars().Take(5).Select(bar => new HistoricalBar(bar.Symbol, bar.SessionDate,
            bar.Open, bar.High, bar.Low, bar.Close, bar.Volume, "alpaca")));

        var response = await RunAsync(root);

        response.RepeatedSessions.Should().BeTrue();
        response.Warnings.Should().Contain(warning => warning.Contains("5 sessions were replayed more than once", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Discovery_ReadsRetiredDailyBars_AndSaysWhichBarsItLeftOut()
    {
        var root = Root("discovery");
        await WriteRetiredAsync(root, Bars());
        await WriteRetiredAsync(root, Bars().Take(2), DataGranularity.Weekly);

        var history = await new StrategyBuilderDiscoveryService(root).LoadAsync(
            "SPY", First.AddDays(90), StrategyBuilderDiscoveryPriceBasis.AsTraded, null, 365, CancellationToken.None);

        history.Bars.Should().HaveCount(Sessions);
        history.Quality.Findings.Should().Contain("2 stored bars are not daily and were left out.");
    }

    private string Root(string name) => Directory.CreateDirectory(Path.Combine(_base, name)).FullName;

    /// <summary>A flat series with sharp dips, so the example strategy trades.</summary>
    private static IReadOnlyList<HistoricalBar> Bars(string symbol = "SPY") =>
        [.. Enumerable.Range(0, Sessions * 2)
            .Select(First.AddDays)
            .Where(date => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Take(Sessions)
            .Select((date, index) =>
            {
                var close = 100m + (index % 3) - (index % 13 == 12 ? 20m : 0m);
                return new HistoricalBar(symbol, date, close, close + 1m, close - 1m, close, 1_000_000, "stooq", index + 1);
            })];

    // The scheduled worker writes one batch per session date.
    private static async Task WriteScheduledAsync(string root, IEnumerable<HistoricalBar> bars, DataGranularity granularity = DataGranularity.Daily)
    {
        var writer = new JsonlBackfillBarWriter(root);
        foreach (var bar in bars)
            await writer.WriteAsync(granularity, [bar], "stooq");
    }

    /// <summary>What <see cref="JsonlBackfillBarWriter"/> stored before it wrote events.</summary>
    private static async Task WriteRetiredAsync(string root, IEnumerable<HistoricalBar> bars, DataGranularity granularity = DataGranularity.Daily)
    {
        foreach (var bar in bars)
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, bar.Symbol, "HistoricalBar"));
            await File.AppendAllTextAsync(
                Path.Combine(directory.FullName, $"{BackfillBarFiles.Prefix(granularity)}_{bar.SessionDate:yyyy-MM-dd}.jsonl"),
                JsonSerializer.Serialize(bar, MarketDataJsonContext.Default.HistoricalBar) + "\n");
        }
    }

    private static async Task WriteWorkstationAsync(string root, IEnumerable<HistoricalBar> bars, string? relativePath = null)
    {
        var path = Path.Combine(root, relativePath ?? Path.Combine("SPY", "HistoricalBar", "2026-01.jsonl"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllLinesAsync(path, bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions)));
    }

    private static string[] Snapshot(string root) =>
        [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => $"{file}\n{File.ReadAllText(file)}")];

    private static Task<StrategyBuilderBacktestResponse> RunAsync(
        string root, DateTimeOffset? receivedThrough = null, string? benchmark = null) =>
        new StrategyBuilderBacktestService(
                _ => new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(root, new StorageOptions())), root)
            .RunAsync(new StrategyBuilderBacktestRequest(
                StrategyDefinitionExamples.MeanReversionDip(), First, First.AddDays(60),
                CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly)
            { DataReceivedThroughUtc = receivedThrough, BenchmarkSymbol = benchmark });
}
