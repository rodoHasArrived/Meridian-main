using BenchmarkDotNet.Attributes;
using Meridian.Strategies.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Retained backtest/paper fill comparison over a fixed number of decisions per symbol and side.
/// Fixture construction and the independent financial oracle are outside the measured operation.
/// </summary>
[MemoryDiagnoser]
public class StrategyFillAttributionBenchmarks
{
    private StrategyFillAttributionWorkload _workload = null!;

    [Params(1, 10, 100, 1_000)]
    public int Symbols { get; set; }

    [Params("mixed", "identical")]
    public string Case { get; set; } = "mixed";

    [GlobalSetup]
    public void Setup()
    {
        _workload = StrategyFillAttributionWorkload.Create(Symbols, Case);
        _workload.Validate(Compare());
    }

    [Benchmark]
    public StrategyRunFillComparison Compare() =>
        StrategyRunFillAttribution.Compare(_workload.Backtest, _workload.Observed);
}
