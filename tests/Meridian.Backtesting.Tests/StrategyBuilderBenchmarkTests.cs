using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A Strategy Builder backtest may name a benchmark symbol. The engine measures the run against the
/// benchmark's stored daily bars and the response carries the result; the benchmark is never traded
/// and changes nothing else about the run.
/// </summary>
public sealed class StrategyBuilderBenchmarkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-builder-benchmark-{Guid.NewGuid():N}");
    private readonly List<DateOnly> _sessions = Weekdays(new DateOnly(2021, 3, 1), 40);

    public StrategyBuilderBenchmarkTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Backtest_WithABenchmark_ReportsBenchmarkRelativeMetricsAndLeavesTheRunUnchanged()
    {
        await StoreAsync("HOLD", session => 100m + session);
        await StoreAsync("BENCH", session => 200m + (session % 3) - session * 0.5m);
        var service = Service();

        var plain = await service.RunAsync(Request());
        var measured = await service.RunAsync(Request() with { BenchmarkSymbol = " bench " });

        plain.Benchmark.Should().BeNull("no benchmark was named");
        measured.Error.Should().BeNull();
        measured.Benchmark.Should().NotBeNull();
        measured.Benchmark!.BenchmarkSymbol.Should().Be("BENCH");
        measured.Benchmark.Status.Should().Be(BenchmarkMetricsStatuses.Available, measured.Benchmark.UnavailableReason);
        measured.Benchmark.AlignedObservations.Should().BeGreaterThanOrEqualTo(BenchmarkRelativeMetrics.DefaultMinimumObservations);
        measured.Benchmark.Beta.Should().NotBeNull();
        measured.Benchmark.BenchmarkTotalReturn.Should().BeNegative("the benchmark falls over the window");

        measured.Summary.Should().Be(plain.Summary, "the benchmark is measured, not traded");
        measured.Fills.Should().Equal(plain.Fills);
        measured.Fills!.Should().NotContain(fill => fill.Symbol == "BENCH");
        measured.Baseline.Should().Be(plain.Baseline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutsideDividendsAreMeasuredOnlyAndExplicitRowsWin(bool supplyOverride)
    {
        await StoreAsync("HOLD", day => 100m + day);
        await StoreAsync("BENCH", day => day < 20 ? 100m : 99m);
        var store = new StrategyBuilderDividendStore(_root);
        var saved = await store.SaveAsync("BENCH", new(Dividends: [new(_sessions[20], supplyOverride ? 5m : 1m)]), "research");
        saved.Errors.Should().BeEmpty();
        var seen = new ConcurrentQueue<BacktestRequest>();
        var service = Service(seen, store);
        var plain = await service.RunAsync(Request());
        var request = Request() with
        {
            BenchmarkSymbol = "BENCH",
            UseStoredDividends = true,
            CashEvents = supplyOverride ? [new("BENCH", _sessions[20], 1m)] : []
        };
        var measured = await service.RunAsync(request);
        measured.Error.Should().BeNull();
        measured.Benchmark!.BenchmarkTotalReturn.Should().BeApproximately(0d, 1e-9);
        measured.Fills.Should().Equal(plain.Fills);
        measured.Summary.Should().Be(plain.Summary);
        seen.SelectMany(run => run.AssetEvents ?? []).Should().NotContain(e => e.Symbol == "BENCH");
        var frozen = await service.FreezeStoredDividendsAsync(request);
        frozen.Request.CashEvents!.Single(e => e.Symbol == "BENCH").CashPerShare.Should().Be(1m);
    }

    [Fact]
    public async Task Backtest_WhenTheBenchmarkHasNoStoredBars_StillRunsAndSaysWhyNoFigureIsReported()
    {
        await StoreAsync("HOLD", session => 100m + session);

        var response = await Service().RunAsync(Request() with { BenchmarkSymbol = "MISSING" });

        response.Summary.Should().NotBeNull("an unmeasurable benchmark never fails the run");
        response.Benchmark.Should().NotBeNull();
        response.Benchmark!.Status.Should().Be(BenchmarkMetricsStatuses.Unavailable);
        response.Benchmark.UnavailableReason.Should().NotBeNullOrWhiteSpace();
        response.Benchmark.Beta.Should().BeNull();
        response.Benchmark.ActiveReturn.Should().BeNull();
    }

    [Theory]
    [InlineData("../ESCAPE")]
    [InlineData("1SPY")]
    [InlineData("SPY/QQQ")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZABCDEFG")]
    public async Task Backtest_RefusesABenchmarkThatIsNotASymbol(string benchmark)
    {
        await StoreAsync("HOLD", session => 100m + session);

        var response = await Service().RunAsync(Request() with { BenchmarkSymbol = benchmark });

        response.Summary.Should().BeNull();
        response.Error.Should().Contain("benchmark");
    }

    [Fact]
    public async Task Backtest_TreatsABlankBenchmarkAsNone()
    {
        await StoreAsync("HOLD", session => 100m + session);

        var response = await Service().RunAsync(Request() with { BenchmarkSymbol = "   " });

        response.Error.Should().BeNull();
        response.Benchmark.Should().BeNull();
    }

    [Fact]
    public void TrialKey_DoesNotCountABenchmarkAsAnotherVariant()
    {
        var request = Request();

        StrategyBuilderTrialLedger.TrialKey(request with { BenchmarkSymbol = "SPY" })
            .Should().Be(StrategyBuilderTrialLedger.TrialKey(request), "a benchmark measures the run without changing a fill or trade");
    }

    [Fact]
    public void Request_WithoutABenchmark_SerializesAsBeforeAndReadsABenchmarkWhenSent()
    {
        var request = Request();

        var json = JsonSerializer.Serialize(request, StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest);
        json.Should().NotContain("benchmarkSymbol", "requests that name no benchmark keep their serialized form");

        var withBenchmark = JsonSerializer.Deserialize(
            json.TrimEnd('}') + ",\"benchmarkSymbol\":\"SPY\"}",
            StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest);
        withBenchmark!.BenchmarkSymbol.Should().Be("SPY");
    }

    [Fact]
    public async Task Studies_NeverMeasureTheBenchmarkOnTheirRuns()
    {
        await StoreAsync("HOLD", session => 100m + session);
        await StoreAsync("BENCH", session => 200m - session * 0.5m);
        var engineRequests = new ConcurrentQueue<BacktestRequest>();
        var backtests = Service(engineRequests);
        var research = new StrategyBuilderResearchService(backtests);
        var scans = new StrategyBuilderScanService(backtests, _root);
        var request = Request() with { BenchmarkSymbol = "BENCH" };

        var sweep = await research.SweepAsync(new StrategyBuilderSweepRequest(request, null));
        var walkForward = await research.WalkForwardAsync(new StrategyBuilderWalkForwardRequest(request, null, TrainingDays: 10, TestDays: 5));
        var costs = await research.CostSensitivityAsync(new StrategyBuilderCostSensitivityRequest(request, [0m, 5m]));
        await research.ProviderSensitivityAsync(new StrategyBuilderProviderSensitivityRequest(request));
        await research.DecisiveDaysAsync(new StrategyBuilderDecisiveDaysRequest(request, "first", "second"));
        var periods = await research.PeriodsAsync(new StrategyBuilderPeriodRequest(request));
        var combination = await research.CombineAsync(new StrategyBuilderCombinationRequest([new("one", request), new("two", request)]));
        await research.PlaceboAsync(new StrategyBuilderPlaceboRequest(request));
        var scan = await scans.ScanUniverseAsync(new StrategyBuilderUniverseScanRequest(request, new StrategyBuilderScanUniverse(Symbols: ["HOLD"])));

        new[] { sweep.Error, walkForward.Error, costs.Error, periods.Error, combination.Error, scan.Error }.Should().AllBeEquivalentTo((string?)null);
        engineRequests.Should().NotBeEmpty();
        engineRequests.Should().OnlyContain(engine => engine.BenchmarkSymbol == null,
            "no study reports a benchmark, so none of its runs reads the benchmark's bars");
        (await backtests.RunAsync(request)).Benchmark.Should().NotBeNull("the single backtest still measures it");
        engineRequests.Should().Contain(engine => engine.BenchmarkSymbol == "BENCH");
    }

    [Fact]
    public async Task Studies_RefuseAMalformedBenchmarkAsTheSingleBacktestDoes_BeforeRunningAnything()
    {
        await StoreAsync("HOLD", session => 100m + session);
        var engineRequests = new ConcurrentQueue<BacktestRequest>();
        var backtests = Service(engineRequests);
        var research = new StrategyBuilderResearchService(backtests);
        var scans = new StrategyBuilderScanService(backtests, _root);
        var request = Request() with { BenchmarkSymbol = "SPY/QQQ" };
        var single = (await backtests.RunAsync(request)).Error;

        var errors = new[]
        {
            (await research.SweepAsync(new StrategyBuilderSweepRequest(request, null))).Error,
            (await research.WalkForwardAsync(new StrategyBuilderWalkForwardRequest(request, null, TrainingDays: 10, TestDays: 5))).Error,
            (await research.CostSensitivityAsync(new StrategyBuilderCostSensitivityRequest(request))).Error,
            (await research.ProviderSensitivityAsync(new StrategyBuilderProviderSensitivityRequest(request))).Error,
            (await research.DecisiveDaysAsync(new StrategyBuilderDecisiveDaysRequest(request, "first", "second"))).Error,
            (await research.PeriodsAsync(new StrategyBuilderPeriodRequest(request))).Error,
            (await research.CombineAsync(new StrategyBuilderCombinationRequest([new("one", Request()), new("two", request)]))).Error,
            (await research.PlaceboAsync(new StrategyBuilderPlaceboRequest(request))).Error,
            (await scans.ScanUniverseAsync(new StrategyBuilderUniverseScanRequest(request, new StrategyBuilderScanUniverse(Symbols: ["HOLD"])))).Error
        };

        single.Should().Contain("benchmark");
        errors.Should().AllBeEquivalentTo(single, "every route that takes a backtest request checks the benchmark alike");
        engineRequests.Should().BeEmpty("a refused benchmark costs no backtest");
    }

    private StrategyBuilderBacktestRequest Request() =>
        new(Definition(), _sessions[0], _sessions[^1], MaxParticipationRate: 0m, CommissionPerShare: 0m, CommissionMinimum: 0m,
            SlippageBasisPoints: 0m, CorporateActions: StrategyBuilderCorporateActionSource.CashEventsOnly);

    // Holds the instrument throughout and trades on one dip-free rule, so the run has a baseline.
    private static StrategyDefinition Definition() => new()
    {
        Name = "Hold",
        Instruments = [new() { Alias = "X", Symbol = "HOLD" }],
        BaseAllocations = [new() { Instrument = "X", Weight = 0.5m }],
        Rules =
        [
            new()
            {
                Name = "never",
                Entry = "X.close < 0",
                Notional = "0.1 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits = [new() { Reason = "time", When = "holding_days >= 3" }]
            }
        ]
    };

    private StrategyBuilderBacktestService Service(ConcurrentQueue<BacktestRequest>? engineRequests = null, StrategyBuilderDividendStore? dividends = null) =>
        new(request =>
        {
            engineRequests?.Enqueue(request);
            return new BacktestEngine(NullLogger<BacktestEngine>.Instance, new StorageCatalogService(_root, new StorageOptions()));
        }, _root, dividends: dividends);

    private async Task StoreAsync(string symbol, Func<int, decimal> close)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        for (var i = 0; i < _sessions.Count; i++)
        {
            var price = close(i);
            csv.Append(CultureInfo.InvariantCulture, $"{_sessions[i]:yyyy-MM-dd},{price},{price},{price},{price},1000000\n");
        }

        using var reader = new StringReader(csv.ToString());
        var bars = CsvHistoricalBarImporter.Parse(reader, symbol, "TEST", HistoricalPriceBasis.Raw);
        var directory = Path.Combine(_root, symbol, "HistoricalBar");
        Directory.CreateDirectory(directory);
        var lines = bars.Select(bar => JsonSerializer.Serialize(
            MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, "TEST", bar.SequenceNumber),
            MarketDataJsonContext.HighPerformanceOptions));
        await File.WriteAllLinesAsync(Path.Combine(directory, $"bars_test_{_sessions[0]:yyyy-MM-dd}.jsonl"), lines);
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
