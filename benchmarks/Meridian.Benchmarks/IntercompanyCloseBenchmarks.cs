using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Consolidation;

namespace Meridian.Benchmarks;

/// <summary>
/// Period-close intercompany reads: the posted balance schedule behind the close cockpit, and the
/// governed consolidation recalculated over a populated elimination book.
/// </summary>
[MemoryDiagnoser]
public class IntercompanyCloseBenchmarks
{
    private IntercompanyCloseWorkload _workload = null!;

    [Params(500, 5_000)]
    public int Journals;

    [GlobalSetup]
    public async Task Setup()
    {
        _workload = await IntercompanyCloseWorkload.CreateAsync(Journals, counterparties: 10, feeTransactions: Journals / 5);
        // Guard the workload: an unverified or unbalanced schedule would skip the authority work being measured.
        var schedule = await _workload.ReadScheduleAsync();
        if (!schedule.IsReady || schedule.Rows.Count != 20)
            throw new InvalidOperationException($"Expected 20 verified balances: {schedule.Rows.Count}, {schedule.Issues.FirstOrDefault()}");
        await _workload.PostEliminationAsync();
        var rerun = await _workload.Consolidation.CalculateAsync(_workload.ConsolidationRequest);
        if (rerun.Blockers.Count != 0 || rerun.ProposedLines.Count != 0 || rerun.Matches.Count != 10 + Journals / 5)
            throw new InvalidOperationException($"Expected a settled elimination: {rerun.Matches.Count}, {rerun.ProposedLines.Count}, {rerun.Blockers.FirstOrDefault()}");
    }

    [Benchmark]
    public Task<IntercompanyBalanceScheduleDto> BalanceSchedule() => _workload.ReadScheduleAsync();

    [Benchmark]
    public Task<ConsolidationCalculation> Consolidation() => _workload.Consolidation.CalculateAsync(_workload.ConsolidationRequest);
}
