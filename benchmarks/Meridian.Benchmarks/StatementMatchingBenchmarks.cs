using BenchmarkDotNet.Attributes;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Benchmarks;

/// <summary>
/// Statement reconciliation over a whole statement population: positions, cash balances and
/// transactions through every staged rule of <see cref="StatementMatchingEngine"/>. Before the
/// identity partitions, each stage tested every statement row against every internal row, so
/// 4× the rows cost about 10× the time. The population comes from <see cref="StatementMatchingWorkload"/>.
/// </summary>
[MemoryDiagnoser]
public class StatementMatchingBenchmarks
{
    private readonly StatementMatchingEngine _engine = new();
    private StatementMatchingRequest _request = null!;

    [Params(1_000, 16_000)]
    public int RowsPerSide;

    [Params(false, true)]
    public bool ConfiguredRules;

    [GlobalSetup]
    public void Setup() => _request = StatementMatchingWorkload.Create(RowsPerSide, configuredRules: ConfiguredRules);

    [Benchmark]
    public int Run() => _engine.Run(_request).Results.Count;
}
