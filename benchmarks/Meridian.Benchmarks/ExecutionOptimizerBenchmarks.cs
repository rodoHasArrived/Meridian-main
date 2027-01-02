using BenchmarkDotNet.Attributes;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.AdvancedCarry;

namespace Meridian.Benchmarks;

[MemoryDiagnoser]
public class ExecutionOptimizerBenchmarks
{
    [Params(10, 50, 100)]
    public int Intervals { get; set; }

    [Params(1, 8)]
    public int Instruments { get; set; }

    private readonly ExecutionControls _limits = new(10, 400, 0.1m, TimeSpan.FromSeconds(1), TrackingPenalty: 0.001m);
    private (ExecutionPlan Plan, ExecutionObservation State)[] _inputs = [];

    [GlobalSetup]
    public void Setup()
    {
        var now = DateTimeOffset.UnixEpoch;
        var slices = Enumerable.Range(0, Intervals).Select(i => new ExecutionSlice(now.AddMinutes(i), 250, 101, 250)).ToArray();
        _inputs = Enumerable.Range(0, Instruments).Select(index =>
        {
            var forecasts = slices.Select((slice, i) => new ExecutionForecast(slice.PlannedAt, 4000,
                i % 5 == 0 ? 100 : 400, 100, (i + index) % 7, 0.01m)).ToArray();
            return (new ExecutionPlan($"XYZ{index}", CarryExecutionAlgorithm.Twap, Intervals * 250, slices, ""),
                new ExecutionObservation(now, now, now.AddMinutes(Intervals), 0, 0, forecasts));
        }).ToArray();
        Replan();
    }

    [Benchmark]
    public int Replan()
    {
        var iterations = 0;
        foreach (var (plan, state) in _inputs)
        {
            var result = ExecutionOptimizer.Replan(plan, state, _limits);
            if (result.Status != ExecutionOptimizationStatus.Optimized)
                throw new InvalidOperationException(result.Status.ToString());
            iterations += result.Iterations;
        }
        return iterations;
    }
}
