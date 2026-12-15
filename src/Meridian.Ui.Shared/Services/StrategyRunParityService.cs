using System.Globalization;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

public sealed record StrategyRunParityReport(string RunId, string? BaselineRunId, string Status,
    string InputMode, decimal? BaselineNetPnl, decimal? ObservedNetPnl, int? BaselineFills, int? ObservedFills,
    IReadOnlyList<OrderCheck> Checks, string JournalRoute)
{
    public WorkstationFinancialValueDto BaselineNetPnlValue => WorkstationFinancialValueDto.FromDecimal(BaselineNetPnl, "NetPnl");
    public WorkstationFinancialValueDto ObservedNetPnlValue => WorkstationFinancialValueDto.FromDecimal(ObservedNetPnl, "NetPnl");
}

/// <summary>Compares retained operands/results; agreement never grants promotion or live authority.</summary>
public sealed class StrategyRunParityService(IStrategyRepository repository)
{
    public async Task<StrategyRunParityReport?> GetAsync(Guid account, string runId, CancellationToken ct = default)
    {
        var run = await repository.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
        if (run?.FundAccountId != account)
            return null;
        var baseline = run.ParentRunId is { } parent ? await repository.GetRunByIdAsync(parent, ct).ConfigureAwait(false) : null;
        if (baseline?.FundAccountId != account)
            baseline = null;
        var checks = new List<OrderCheck>();
        var comparable = baseline is not null;
        if (baseline is null)
            checks.Add(new("BASELINE_UNAVAILABLE", "unassessed", "No authorized account-bound parent run is retained for comparison."));
        else
        {
            comparable &= baseline.StrategyId == run.StrategyId && Parameters(baseline) == Parameters(run)
                && !string.IsNullOrWhiteSpace(run.ParameterSet?.GetValueOrDefault("strategyVersion"));
            checks.Add(new("STRATEGY_INPUTS", comparable ? "passed" : "unassessed", "Strategy identity and retained parameter sets must match exactly."));
            var sharedData = !string.IsNullOrWhiteSpace(run.DataProvenanceToken) && run.DataProvenanceToken == baseline.DataProvenanceToken;
            var realism = run.ExecutionRealism is not null && baseline.ExecutionRealism is not null
                && run.ExecutionRealism.ToCanonicalString() == baseline.ExecutionRealism.ToCanonicalString();
            comparable &= sharedData && realism && run.EndedAt.HasValue && baseline.EndedAt.HasValue
                && HasFullEvidence(run.Metrics) && HasFullEvidence(baseline.Metrics)
                && run.Metrics!.Metrics.InitialCapital == baseline.Metrics!.Metrics.InitialCapital
                && run.Metrics.Universe.SetEquals(baseline.Metrics.Universe)
                && run.ParameterSet?.GetValueOrDefault("inputMode") == "bars";
            checks.Add(new("DATA_AND_EXECUTION", sharedData && realism ? "passed" : "unassessed",
                "Controlled parity requires the same retained data provenance and execution assumptions; real broker fills can differ."));
        }
        var baselineNetPnl = baseline is null ? null : StrategyRunReadService.GetRetainedNetPnl(baseline);
        var observedNetPnl = StrategyRunReadService.GetRetainedNetPnl(run);
        comparable &= baselineNetPnl.HasValue && observedNetPnl.HasValue;
        var matched = comparable && baseline!.Metrics!.Fills.Select(FillKey).SequenceEqual(run.Metrics!.Fills.Select(FillKey))
            && Math.Abs(baselineNetPnl!.Value - observedNetPnl!.Value) <= 0.01m;
        checks.Add(new("EXECUTION_EVIDENCE", !comparable ? "unassessed" : matched ? "passed" : "warning",
            !comparable ? "Evidence is incomplete or represents different inputs; no parity claim is available."
                : matched ? "Retained normalized fills and net P&L agree within one cent."
                : "Observed fills or net P&L differ. Inspect the run assumptions and journal evidence."));
        return new(runId, baseline?.RunId, !comparable ? "not-comparable" : matched ? "controlled-evidence-agrees" : "observed-differences",
            run.ParameterSet?.GetValueOrDefault("inputMode") ?? "legacy/unspecified",
            baselineNetPnl, observedNetPnl, RetainedFills(baseline), RetainedFills(run),
            checks, $"/trading/orders?fundAccountId={account:D}&runId={Uri.EscapeDataString(runId)}");
    }
    // A research run is size-bounded before retention: its Metrics.Fills is empty and the true count
    // lives in OutputMetadata. Report that count; the fill-by-fill comparison above still requires
    // retained rows and stays unassessed without them.
    private static int? RetainedFills(StrategyRunEntry? run) => run?.Metrics is null ? null : run.RetainedFillCount;
    private static bool HasFullEvidence(BacktestResult? result) => result is not null
        && result.EngineMetadata?.ResultKind != BacktestResultKinds.SummaryOnly
        && !(result.EngineMetadata?.CoverageWarnings?.Count > 0)
        && result.TotalEventsProcessed > 0 && result.Snapshots.Count > 0
        && (result.Metrics.TotalTrades == 0 || result.Fills.Count > 0);
    private static string Parameters(StrategyRunEntry run) => string.Join("\n", (run.ParameterSet ?? new Dictionary<string, string>())
        .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key.Length}:{pair.Key}{pair.Value.Length}:{pair.Value}"));
    private static string FillKey(FillEvent fill) => string.Create(CultureInfo.InvariantCulture,
                $"{fill.Symbol}:{fill.FilledQuantity}:{fill.FillPrice:G29}:{fill.Commission:G29}:{fill.FilledAt:O}");
}
