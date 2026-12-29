using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// The engine reads the benchmark from the same data source the run replays: the data root, and
/// only sealed partitions when the run is bound to a research working set. All data is synthetic
/// and lives in an isolated temporary root.
/// </summary>
public sealed class BenchmarkRelativeBacktestTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-benchmark-relative-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 3, 1), 40);

    public BenchmarkRelativeBacktestTests() => Directory.CreateDirectory(_dataRoot);

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot))
            Directory.Delete(_dataRoot, recursive: true);
    }

    [Fact]
    public async Task StrategyHoldingTheBenchmark_MovesWithIt()
    {
        await ImportAsync("SPY");

        // Same-bar timing fills the pre-replay order on the first session, so every aligned return is invested.
        var result = await Engine().RunAsync(
            Request() with { BenchmarkSymbol = " spy ", FillTiming = FillTiming.SameBar }, new BuyOnceStrategy("SPY", 950));

        var benchmark = result.Metrics.BenchmarkRelative;
        benchmark.Should().NotBeNull();
        benchmark!.BenchmarkSymbol.Should().Be("SPY");
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, benchmark.UnavailableReason);
        benchmark.AlignedObservations.Should().Be(_sessions.Count - 1);
        benchmark.PriceBasis.Should().Be(nameof(HistoricalPriceBasis.Raw));
        benchmark.Correlation.Should().BeGreaterThan(0.999);
        // About 95% of equity is invested from the first session on; the rest is idle cash.
        benchmark.Beta.Should().BeInRange(0.9, 1.0);
        result.Fills.Should().ContainSingle().Which.FilledAt.Should().Be(
            new DateTimeOffset(_sessions[0].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        benchmark.BenchmarkTotalReturn.Should().BeApproximately(
            (double)(Close(_sessions.Count - 1) / Close(0) - 1m), 1e-9);
        benchmark.BenchmarkMaxDrawdown.Should().BeGreaterThan(0.0);
        result.Universe.Should().BeEquivalentTo(["SPY"]);
    }

    [Fact]
    public async Task CashOnlyStrategy_HasZeroBeta_AndTheBenchmarkIsNotTraded()
    {
        await ImportAsync("SPY");
        await ImportAsync("XYZ", phase: 2.0);

        var result = await Engine().RunAsync(Request(["XYZ"]) with { BenchmarkSymbol = "SPY" }, new IdleStrategy());

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, benchmark.UnavailableReason);
        benchmark.Beta.Should().Be(0.0);
        benchmark.Correlation.Should().BeNull();
        result.Universe.Should().BeEquivalentTo(["XYZ"], "the benchmark is measured, not added to the replay universe");
        result.Fills.Should().BeEmpty();
    }

    [Fact]
    public async Task MissingBenchmarkData_IsUnavailable_AndTheRunStillCompletes()
    {
        await ImportAsync("SPY");

        var result = await Engine().RunAsync(Request() with { BenchmarkSymbol = "QQQ" }, new BuyOnceStrategy("SPY", 950));

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        benchmark.UnavailableReason.Should().Contain("No daily bars for QQQ");
        benchmark.Beta.Should().BeNull();
        benchmark.AnnualizedAlpha.Should().BeNull();
        result.Metrics.FinalEquity.Should().BeGreaterThan(0m);
    }

    [Fact]
    public async Task NoBenchmark_LeavesMetricsAndSerializedRequestIdentityUnchanged()
    {
        await ImportAsync("SPY");

        var result = await Engine().RunAsync(Request(), new BuyOnceStrategy("SPY", 950));

        result.Metrics.BenchmarkRelative.Should().BeNull();
        JsonSerializer.SerializeToElement(Request(), BacktestSweepFingerprintJsonContext.Default.BacktestRequest)
            .TryGetProperty(nameof(BacktestRequest.BenchmarkSymbol), out _).Should().BeFalse(
                "an unset benchmark must not change sweep fingerprints");
    }

    [Fact]
    public async Task DailyBars_SealedBenchmarkIgnoresAWholeSeriesRefreshThatAddsNoNewPartitionBytes()
    {
        var refresh = await StoreBenchmarkVersionsAsync();
        var last = refresh.Length - 1;
        var store = new FileResearchWorkingSetStore(new StorageOptions { RootPath = _dataRoot });
        var request = new ResearchWorkingSetRequest("Daily", ["SPY"], _sessions[0], _sessions[last]);
        var before = await store.SealAsync(request, "researcher");
        await new SeriesDownloads(_dataRoot).RecordAsync("refresh", _sessions[0], _sessions[last],
            SessionStart(last).AddHours(3), refresh);
        var after = await store.SealAsync(request, "researcher");
        before.Entries.Should().Equal(after.Entries);
        before.DatasetIdentity.Should().NotBe(after.DatasetIdentity);

        foreach (var (set, expected) in new[] { (before, .39), (after, .395), (before, .39) })
        {
            var result = await Engine().RunAsync(Request() with
            { ResearchWorkingSetId = set.WorkingSetId, BenchmarkSymbol = "SPY", AdjustForCorporateActions = false }, new IdleStrategy());
            var metrics = result.Metrics.BenchmarkRelative!;
            metrics.Status.Should().Be(BenchmarkMetricsStatuses.Available, metrics.UnavailableReason);
            metrics.BenchmarkTotalReturn.Should().BeApproximately(expected, 1e-10);
        }
    }

    [Fact]
    public async Task DailyBars_UnsealedBenchmarkUsesTheStrategyCutoffWhenCoverageChangesDuringReplay()
    {
        var refresh = await StoreBenchmarkVersionsAsync();
        var directory = Directory.CreateDirectory(Path.Combine(_dataRoot, "_status", "series-downloads", "sym-SPY"));
        void FinishDownload()
        {
            // No partition changes. Only the evidence for which versions form a complete series arrives.
            var receipt = DateTimeOffset.UtcNow;
            var rows = refresh.ToDictionary(item => item.Timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                item => BackfillBatchRevision.HashRow(item)[..16]);
            var download = new SeriesDownloadPart("refresh", "SPY", "ALPACA", HistoricalPriceBasis.SplitAdjusted,
                true, _sessions[0], DateOnly.FromDateTime(receipt.UtcDateTime), receipt, rows)
            { Feed = "iex" };
            File.WriteAllText(Path.Combine(directory.FullName, "refresh.json"), JsonSerializer.Serialize(download, JsonSerializerOptions.Web));
        }
        var request = Request() with { BenchmarkSymbol = "SPY", AdjustForCorporateActions = false };
        var first = await Engine().RunAsync(request, new IdleStrategy(FinishDownload));
        var cutoff = first.EngineMetadata!.InputCoverage!.DataReceivedThroughUtc;
        cutoff.Should().NotBeNull();
        var rerun = await Engine().RunAsync(request with { DataReceivedThroughUtc = cutoff }, new IdleStrategy());
        var latest = await Engine().RunAsync(request, new IdleStrategy());
        first.Metrics.BenchmarkRelative!.BenchmarkTotalReturn.Should().BeApproximately(.39, 1e-10);
        rerun.Metrics.BenchmarkRelative!.BenchmarkTotalReturn.Should().BeApproximately(.39, 1e-10);
        latest.Metrics.BenchmarkRelative!.BenchmarkTotalReturn.Should().BeApproximately(.395, 1e-10);
    }

    private async Task<MarketEvent[]> StoreBenchmarkVersionsAsync()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_dataRoot, "SPY", "HistoricalBar"));
        var last = _sessions.Count - 1;
        MarketEvent Version(int i, decimal price, int receiptHour)
        {
            var bar = new HistoricalBar("SPY", _sessions[i], price, price, price, price, 1000, "alpaca", i + 1,
                PriceBasis: HistoricalPriceBasis.SplitAdjusted)
            {
                AggregateWindow = new(SessionStart(i), "1Day", TimeSpan.FromDays(1), "daily", false)
                { Feed = "iex", Vwap = price, TradeCount = 200 }
            };
            return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), "SPY", bar, "alpaca", bar.SequenceNumber)
                with
            { ReceivedAtUtc = SessionStart(last).AddHours(receiptHour) };
        }
        var refresh = _sessions.Select((_, index) => Version(index, 100m + index, 1)).ToArray();
        var change = Version(last, 139.5m, 2);
        for (var i = 0; i <= last; i++)
        {
            var file = Path.Combine(directory.FullName, $"{_sessions[i]:yyyy-MM-dd}.jsonl");
            var rows = i == last ? new[] { refresh[i], change } : [refresh[i]];
            await File.WriteAllLinesAsync(file, rows.Select(e => JsonSerializer.Serialize(e, MarketDataJsonContext.HighPerformanceOptions)));
        }
        refresh[last] = change;
        return refresh;
    }

    [Fact]
    public async Task WorkingSetBoundRun_ReadsASealedBenchmark_AndRefusesAnUnsealedOne()
    {
        await ImportAsync("SPY");
        await ImportAsync("QQQ", phase: 1.0);
        var store = new FileResearchWorkingSetStore(new StorageOptions { RootPath = _dataRoot });
        var spyOnly = await store.SealAsync(new ResearchWorkingSetRequest("SPY only", ["SPY"], _sessions[0], _sessions[^1]), "researcher-1");

        var sealedBenchmark = await Engine().RunAsync(
            Request() with { ResearchWorkingSetId = spyOnly.WorkingSetId, BenchmarkSymbol = "SPY" },
            new BuyOnceStrategy("SPY", 950));
        var unsealedBenchmark = await Engine().RunAsync(
            Request() with { ResearchWorkingSetId = spyOnly.WorkingSetId, BenchmarkSymbol = "QQQ" },
            new BuyOnceStrategy("SPY", 950));

        sealedBenchmark.ResearchWorkingSet.Should().NotBeNull();
        sealedBenchmark.Metrics.BenchmarkRelative!.Status.Should().Be(BenchmarkMetricsStatuses.Available,
            sealedBenchmark.Metrics.BenchmarkRelative.UnavailableReason);
        unsealedBenchmark.Metrics.BenchmarkRelative!.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        unsealedBenchmark.Metrics.BenchmarkRelative.UnavailableReason.Should().Contain("research working set");
        unsealedBenchmark.Metrics.BenchmarkRelative.Beta.Should().BeNull();
    }

    [Fact]
    public async Task EmptyRun_ReportsANamedBenchmarkAsUnavailable()
    {
        var result = await Engine().RunAsync(Request(["NONE"]) with { BenchmarkSymbol = "SPY" }, new IdleStrategy());

        result.Metrics.BenchmarkRelative.Should().NotBeNull();
        result.Metrics.BenchmarkRelative!.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
    }

    [Fact]
    public async Task StudioBenchmarkSymbol_ReachesTheNativeEngine()
    {
        await ImportAsync("SPY");
        var studio = new MeridianNativeBacktestStudioEngine(Engine(), NullLogger<MeridianNativeBacktestStudioEngine>.Instance);
        var request = new BacktestStudioRunRequest(
            StrategyId: "benchmark-1",
            StrategyName: "BuyOnce",
            Engine: StrategyRunEngine.MeridianNative,
            NativeRequest: Request(),
            Strategy: new BuyOnceStrategy("SPY", 950),
            BenchmarkSymbol: "spy");

        var handle = await studio.StartAsync(request, CancellationToken.None);
        var result = await studio.GetCanonicalResultAsync(handle.EngineRunHandle, CancellationToken.None);

        result.Metrics.BenchmarkRelative.Should().NotBeNull();
        result.Metrics.BenchmarkRelative!.BenchmarkSymbol.Should().Be("SPY");
        result.Metrics.BenchmarkRelative.Status.Should().Be(BenchmarkMetricsStatuses.Available);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "  ", null)]
    [InlineData(null, " qqq ", "QQQ")]
    [InlineData("spy", "QQQ", "SPY")]
    public void StudioBenchmarkResolution_PrefersTheNativeRequest(string? native, string? studio, string? expected)
    {
        var request = new BacktestStudioRunRequest(
            "s", "S", StrategyRunEngine.MeridianNative,
            Request() with { BenchmarkSymbol = native },
            BenchmarkSymbol: studio);

        MeridianNativeBacktestStudioEngine.ResolveBenchmarkSymbol(request).Should().Be(expected);
    }

    [Fact]
    public async Task UnadjustedBenchmarkSplit_WithoutAnyAppliedAction_IsUnavailable()
    {
        // A web host has no adjustment service: the raw split would read as a 50% benchmark loss.
        await ImportAsync("SPY", priceAt: SplitAt(SplitSession));
        await ImportAsync("XYZ", phase: 2.0);

        var result = await Engine().RunAsync(Request(["XYZ"]) with { BenchmarkSymbol = "SPY" }, new IdleStrategy());

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        benchmark.PriceTreatment.Should().Be(BenchmarkPriceTreatments.RawPriceOnly);
        benchmark.UnavailableReason.Should().Contain("split-sized").And.Contain(_sessions[SplitSession].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        benchmark.Beta.Should().BeNull();
        benchmark.BenchmarkMaxDrawdown.Should().BeNull("an unexplained split must not be reported as a drawdown");
    }

    [Fact]
    public async Task BenchmarkSplit_TheRunAccountsForThroughPositions_IsRestatedWithTheRunsEvent()
    {
        await ImportAsync("SPY", priceAt: SplitAt(SplitSession));
        var split = new AssetEvent(SessionStart(SplitSession), "SPY", AssetEventType.Split, PositionFactor: 2m);

        var result = await Engine().RunAsync(
            Request() with { BenchmarkSymbol = "SPY", FillTiming = FillTiming.SameBar, AssetEvents = [split] },
            new BuyOnceStrategy("SPY", 950));

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, benchmark.UnavailableReason);
        benchmark.PriceTreatment.Should().Be(BenchmarkPriceTreatments.RawWithRunActions);
        benchmark.Correlation.Should().BeGreaterThan(0.999);
        benchmark.Beta.Should().BeInRange(0.9, 1.0, "the strategy holds the benchmark through the split");
        benchmark.BenchmarkMaxDrawdown.Should().BeLessThan(0.2, "the split is not a loss");
        benchmark.BenchmarkTotalReturn.Should().BeApproximately(
            (double)(Close(_sessions.Count - 1) / Close(0) - 1m), 1e-9);
    }

    [Fact]
    public async Task BenchmarkDividend_TheRunCreditsToTheStrategy_IsInTheBenchmarkTotalReturn()
    {
        await ImportAsync("SPY");
        const decimal dividend = 3m;
        var payment = new AssetEvent(SessionStart(SplitSession), "SPY", AssetEventType.Dividend, CashPerShare: dividend);

        var result = await Engine().RunAsync(
            Request() with { BenchmarkSymbol = "SPY", FillTiming = FillTiming.SameBar, AssetEvents = [payment] },
            new BuyOnceStrategy("SPY", 950));

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, benchmark.UnavailableReason);
        benchmark.PriceTreatment.Should().Be(BenchmarkPriceTreatments.RawWithRunActions);
        var priceReturn = Close(_sessions.Count - 1) / Close(0) - 1m;
        var totalReturn = Close(_sessions.Count - 1) * (Close(SplitSession) + dividend) / Close(SplitSession) / Close(0) - 1m;
        benchmark.BenchmarkTotalReturn.Should().BeApproximately((double)totalReturn, 1e-9,
            "the dividend is reinvested at the ex-date close, as the strategy's equity receives it");
        benchmark.BenchmarkTotalReturn.Should().BeGreaterThan((double)priceReturn);
    }

    [Theory]
    [InlineData("SPY", true, false)]
    [InlineData("SPY", false, false)]
    [InlineData("XYZ", true, false)]
    [InlineData("XYZ", false, false)]
    [InlineData("SPY", false, true)]
    [InlineData("XYZ", true, true)]
    public async Task BenchmarkRequiresResolvedIdentityEvenWithNoActions(string traded, bool populate, bool known)
    {
        await ImportAsync("SPY");
        await ImportAsync("XYZ");
        var queries = new SecurityMasterBacktestAssetEventSourceTests.Queries();
        queries.Add("XYZ");
        if (known)
            queries.Add("SPY");
        var engine = Engine(populate
            ? new SecurityMasterAssetEventSource(queries, queries, NullLogger<SecurityMasterAssetEventSource>.Instance)
            : new SecurityMasterBacktestAssetEventSource(queries, queries));
        var result = await engine.RunAsync(Request([traded]) with
        {
            BenchmarkSymbol = "SPY",
            AdjustForCorporateActions = false,
            ApplyStoredCorporateActions = !populate,
            PopulateAssetEventsFromSecurityMaster = populate
        }, new IdleStrategy());

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(known ? BenchmarkMetricsStatuses.Available : BenchmarkMetricsStatuses.Unavailable);
        if (!known)
        {
            benchmark.UnavailableReason.Should().Contain("identity");
            benchmark.BenchmarkTotalReturn.Should().BeNull();
        }
    }

    [Fact]
    public async Task OutsideDividendIsReinvestedEvenWhenTradedSymbolsHaveNoEvents()
    {
        await ImportAsync("SPY");
        await ImportAsync("XYZ");
        var queries = new SecurityMasterBacktestAssetEventSourceTests.Queries();
        queries.Add("XYZ");
        var spy = queries.Add("SPY");
        queries.Actions[spy] = [SecurityMasterBacktestAssetEventSourceTests.Action(spy, "Dividend", _sessions[SplitSession], cash: 3m)];
        var engine = Engine(new SecurityMasterBacktestAssetEventSource(queries, queries));
        var result = await engine.RunAsync(Request(["XYZ"]) with
        {
            BenchmarkSymbol = "SPY",
            AdjustForCorporateActions = false,
            PopulateAssetEventsFromSecurityMaster = true
        }, new IdleStrategy());

        var benchmark = result.Metrics.BenchmarkRelative!;
        benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, benchmark.UnavailableReason);
        var totalReturn = Close(_sessions.Count - 1) * (Close(SplitSession) + 3m) / Close(SplitSession) / Close(0) - 1m;
        benchmark.BenchmarkTotalReturn.Should().BeApproximately((double)totalReturn, 1e-9);
    }

    [Fact]
    public void RealismDescriptor_IncludesANamedBenchmark_AndIsUnchangedWithoutOne()
    {
        var without = Request().ToRealismDescriptor();
        var with = (Request() with { BenchmarkSymbol = " spy " }).ToRealismDescriptor();
        var other = (Request() with { BenchmarkSymbol = "QQQ" }).ToRealismDescriptor();

        without.BenchmarkSymbol.Should().BeNull();
        without.ToCanonicalString().Should().NotContain(nameof(BacktestRequest.BenchmarkSymbol));
        (Request() with { BenchmarkSymbol = "  " }).ToRealismDescriptor().ToCanonicalString()
            .Should().Be(without.ToCanonicalString());
        with.BenchmarkSymbol.Should().Be("SPY");
        with.ToCanonicalString().Should().Contain("BenchmarkSymbol=SPY|");
        with.ToCanonicalString().Should().NotBe(other.ToCanonicalString(),
            "two runs that differ only in benchmark are different experiments");
    }

    private BacktestRequest Request(IReadOnlyList<string>? symbols = null) =>
        new(_sessions[0], _sessions[^1], Symbols: symbols ?? ["SPY"], DataRoot: _dataRoot,
            CommissionKind: BacktestCommissionKind.Free, SlippageBasisPoints: 0m, RiskFreeRate: 0.0);

    private BacktestEngine Engine(IBacktestAssetEventSource? source = null) =>
        new(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_dataRoot, new StorageOptions())) { AssetEventSource = source };

    private const int SplitSession = 20;

    private static decimal Close(int i, double phase = 0.0) =>
        Math.Round(100m + 6m * (decimal)Math.Sin(i * 0.45 + phase) + 0.1m * i, 2);

    /// <summary>Raw closes with a 2-for-1 split taking effect at <paramref name="session"/>.</summary>
    private static Func<int, decimal> SplitAt(int session) => i => i < session ? Close(i) : Close(i) / 2m;

    private DateTimeOffset SessionStart(int session) =>
        new(_sessions[session].ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private async Task ImportAsync(string symbol, double phase = 0.0, Func<int, decimal>? priceAt = null)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = priceAt?.Invoke(i) ?? Close(i, phase);
            csv.Append(CultureInfo.InvariantCulture,
                $"{_sessions[i]:yyyy-MM-dd},{price},{price + 0.05m},{price - 0.05m},{price},1000000\n");
        }

        var path = Path.Combine(_dataRoot, $"{symbol}.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, _dataRoot, symbol, priceBasis: HistoricalPriceBasis.Raw);
        File.Delete(path);
    }

    private static List<DateOnly> Weekdays(DateOnly start, int count)
    {
        var days = new List<DateOnly>(count);
        for (var date = start; days.Count < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                days.Add(date);
        }

        return days;
    }
}

/// <summary>Places one market buy before replay.</summary>
file sealed class BuyOnceStrategy(string symbol, long quantity) : IBacktestStrategy
{
    public string Name => "BuyOnce";
    public void Initialize(IBacktestContext ctx) => ctx.PlaceMarketOrder(symbol, quantity);
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }

    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) { }
}

file sealed class IdleStrategy(Action? finished = null) : IBacktestStrategy
{
    public string Name => "Idle";
    public void Initialize(IBacktestContext ctx) { }
    public void OnTrade(Trade trade, IBacktestContext ctx) { }
    public void OnQuote(BboQuotePayload quote, IBacktestContext ctx) { }
    public void OnBar(HistoricalBar bar, IBacktestContext ctx) { }
    public void OnOrderBook(LOBSnapshot snapshot, IBacktestContext ctx) { }
    public void OnOrderFill(FillEvent fill, IBacktestContext ctx) { }
    public void OnDayEnd(DateOnly date, IBacktestContext ctx) { }
    public void OnFinished(IBacktestContext ctx) => finished?.Invoke();
}
