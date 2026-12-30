using BenchmarkDotNet.Attributes;

namespace Meridian.Benchmarks;

/// <summary>Security-coverage and classification preparation, excluding source reads and persistence.</summary>
[MemoryDiagnoser]
public class ReconciliationSecurityPopulationBenchmarks
{
    private ReconciliationSecurityPopulationWorkload _workload = null!;

    [Params(100, 1_000, 5_000, 10_000)]
    public int Positions { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _workload = new(Positions);
        await _workload.ValidateAsync();
    }

    [Benchmark]
    public async Task<int> PrepareSecurityCoverageAndClassifications()
    {
        _workload.ResetCounters();
        var result = await _workload.RunAsync();
        return result.Coverage.Count + result.Classifications.Count;
    }
}

/// <summary>Small displayed populations over a larger retained accounting population.</summary>
[MemoryDiagnoser]
public class ReconciliationSecuritySkewBenchmarks
{
    private ReconciliationSecurityPopulationWorkload _workload = null!;

    [Params(1, 5, 100)]
    public int Positions { get; set; }

    [Params("portfolio-early", "portfolio-late", "portfolio-missing")]
    public string Shape { get; set; } = "portfolio-early";

    [GlobalSetup]
    public async Task Setup()
    {
        _workload = new(Positions, Shape, accountingRows: 10_000);
        await _workload.ValidateAsync();
    }

    [Benchmark]
    public async Task<int> PrepareSmallDisplayPopulation()
    {
        _workload.ResetCounters();
        var result = await _workload.RunAsync();
        return result.Coverage.Count + result.Classifications.Count;
    }
}
