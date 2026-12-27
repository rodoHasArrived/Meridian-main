using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Benchmarks;

/// <summary>
/// Measures the two per-position stages of a strategy-run reconciliation run
/// (<c>ReconciliationRunService.RunCoreAsync</c>): building the exact position checks and
/// saving the run with first-observation continuity over its retained history.
/// </summary>
/// <remarks>
/// The synthetic run holds <see cref="PositionCount"/> long and short positions over four
/// financial accounts on each side. A few positions exist on one side only, every tenth quantity
/// and every thirteenth basis differs, and some actual rows are closed with no expected holding.
/// The save benchmark retains <see cref="HistoryRuns"/> earlier runs of the same strategy run,
/// each with a shifted set of quantity breaks so that breaks open, carry and close across runs,
/// and re-saves one run id so the retained population stays the same size between invocations.
/// Results are folded into a value only so the output is not discarded; equivalence is proven by
/// <c>ReconciliationRunProjectionEquivalenceTests</c>, not by this value.
/// </remarks>
[MemoryDiagnoser]
public class ReconciliationRunProjectionBenchmarks
{
    private static readonly DateTimeOffset AsOf = new(2026, 11, 30, 21, 0, 0, TimeSpan.Zero);
    private readonly ReconciliationProjectionService _projection = new();
    private readonly ReconciliationRunRequest _request = new("synthetic-reconciliation-run");
    private ReconciliationNormalizedInputs _inputs = null!;
    private InMemoryReconciliationRunRepository _repository = null!;
    private ReconciliationRunDetail _incoming = null!;

    [Params(500, 2_000, 8_000)]
    public int PositionCount { get; set; }

    [Params(4)]
    public int HistoryRuns { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _inputs = CreateInputs(PositionCount, shift: 0);
        _repository = new InMemoryReconciliationRunRepository();
        for (var run = HistoryRuns; run >= 1; run--)
        {
            var checks = _projection.BuildPositionChecks(CreateInputs(PositionCount, shift: run), _request);
            _repository.SaveWithFirstObservationContinuityAsync(
                ToDetail($"history-{run:D2}", AsOf.AddHours(-run), checks)).GetAwaiter().GetResult();
        }

        _incoming = ToDetail("current", AsOf, _projection.BuildPositionChecks(_inputs, _request));
        _repository.SaveWithFirstObservationContinuityAsync(_incoming).GetAwaiter().GetResult();
    }

    [Benchmark]
    public int BuildPositionChecks()
    {
        var checks = _projection.BuildPositionChecks(_inputs, _request);
        var hash = new HashCode();
        foreach (var check in checks)
        {
            hash.Add(check.CheckId);
            hash.Add(check.IsMatch);
            hash.Add(check.Measure.Variance);
        }

        return hash.ToHashCode();
    }

    [Benchmark]
    public async Task<int> SaveWithFirstObservationContinuity()
    {
        var saved = await _repository.SaveWithFirstObservationContinuityAsync(_incoming).ConfigureAwait(false);
        return saved.Breaks.Count + saved.Matches.Count;
    }

    internal static ReconciliationNormalizedInputs CreateInputs(int positionCount, int shift)
    {
        var expected = new List<StrategyPositionAccountingEvidence>(positionCount);
        var actual = new List<StrategyPositionAccountingEvidence>(positionCount + positionCount / 20);
        for (var index = 0; index < positionCount; index++)
        {
            var account = $"synthetic-account-{index % 4}";
            var symbol = $"SYM{index:D5}";
            var isShort = index % 7 == 0;
            var security = new Guid(index + 1, 0, 0, new byte[8]);
            var quantity = 100m + index;
            var basis = 10_000m + index * 3.25m;
            var row = new StrategyPositionAccountingEvidence(symbol, account, security, isShort, quantity, basis,
                "Shares", 1m, "USD", EvidenceReferences: [$"ledger-entry:{index:D8}"]);
            if (index % 50 != 49)
                expected.Add(row);
            if (index % 37 == 36)
                continue;
            actual.Add(row with
            {
                Quantity = (index + shift) % 10 == 0 ? quantity + 1m : quantity,
                MonetaryBasis = index % 13 == 0 ? basis + 0.5m : basis
            });
            if (index % 20 == 0)
                actual.Add(new StrategyPositionAccountingEvidence($"CLOSED{index:D5}", account, security, false, 0m, 0m,
                    "Shares", 1m, "USD"));
        }

        return new ReconciliationNormalizedInputs(
            new ReconciliationPortfolioInput(AsOf, 0m, 0m, []) { AccountingPositions = expected },
            new ReconciliationLedgerInput(AsOf, 0m, 0m, []) { AccountingPositions = actual },
            [], []);
    }

    internal static ReconciliationRunDetail ToDetail(
        string reconciliationRunId, DateTimeOffset createdAt, IReadOnlyList<StrategyPositionAccountingCheck> checks)
    {
        // Mirrors the position-check conversion in ReconciliationRunService.RunCoreAsync.
        const string runId = "synthetic-reconciliation-run";
        var correlationKeys = new OperationsContinuityCorrelationKeysDto(RunId: runId);
        var matches = new List<ReconciliationMatchDto>();
        var breaks = new List<ReconciliationBreakDto>();
        foreach (var check in checks)
        {
            var measure = check.Measure;
            var identity = ReconciliationLogicalBreakIdentity.Create(check.CheckId, null, check.SourceScope, correlationKeys);
            if (check.IsMatch)
                matches.Add(new ReconciliationMatchDto(check.CheckId, check.Label, "portfolio", "ledger",
                    measure.Expected, measure.Actual, measure.Variance ?? 0m, createdAt, createdAt)
                { Measures = [measure], SourceScope = check.SourceScope, LogicalBreakIdentity = identity, CorrelationKeys = correlationKeys });
            else
                breaks.Add(new ReconciliationBreakDto(check.CheckId, check.Label,
                    measure.UnavailableReason is not null ? ReconciliationBreakCategory.ClassificationGap : ReconciliationBreakCategory.AmountMismatch,
                    ReconciliationBreakStatus.Open, measure.UnavailableReason is not null ? "position-evidence" : string.Empty,
                    measure.Expected, measure.Actual, measure.Variance ?? 0m, ReconciliationBreakSeverity.High,
                    measure.UnavailableReason ?? "differs", createdAt, createdAt, Measures: [measure])
                { FirstObservedAt = createdAt, SourceScope = check.SourceScope, LogicalBreakIdentity = identity, CorrelationKeys = correlationKeys });
        }

        var summary = new ReconciliationRunSummary(reconciliationRunId, runId, createdAt, createdAt, createdAt,
            matches.Count, breaks.Count, breaks.Count, false, 0.01m, 5);
        return new ReconciliationRunDetail(summary, matches, breaks);
    }
}
