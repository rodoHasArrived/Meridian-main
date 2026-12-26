using System.Globalization;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Ui.Shared.Services;

public sealed record StrategyRunParityReport(string RunId, string? BaselineRunId, string Status,
    string InputMode, decimal? BaselineNetPnl, decimal? ObservedNetPnl, int? BaselineFills, int? ObservedFills,
    IReadOnlyList<OrderCheck> Checks, string JournalRoute)
{
    public WorkstationFinancialValueDto BaselineNetPnlValue => WorkstationFinancialValueDto.FromDecimal(BaselineNetPnl, "NetPnl");
    public WorkstationFinancialValueDto ObservedNetPnlValue => WorkstationFinancialValueDto.FromDecimal(ObservedNetPnl, "NetPnl");

    /// <summary>Present when the execution journal was read and a slippage assumption is retained for the run.</summary>
    public StrategyRunCostComparison? Cost { get; init; }

    /// <summary>Which filled orders the parent backtest also produced, and how the pairs differ; null without a comparable parent.</summary>
    public StrategyRunFillComparison? Fills { get; init; }

    /// <summary>
    /// The cash gap to the parent backtest after every charge, split by cause, symbol and group of
    /// orders over each booking's own economics; null without a parent of the same strategy and parameters.
    /// </summary>
    public StrategyRunGapAttribution? Gap { get; init; }

    /// <summary>
    /// That gap set against the configured tolerance bands, beside the strict <see cref="Status"/>,
    /// which still requires the same fills and net P&amp;L within one cent.
    /// </summary>
    public StrategyRunParityBandedVerdict? Banded { get; init; }
}

/// <summary>How <see cref="StrategyRunCostComparison"/> reads.</summary>
public static class StrategyRunCostComparisonStatus
{
    /// <summary>No order of the run is measured from a decision price, so nothing is compared.</summary>
    public const string NoObservedCost = "no-observed-cost";
    public const string WithinAssumption = "within-assumption";
    public const string AboveAssumption = "above-assumption";
}

/// <summary>What the observed cost in <see cref="StrategyRunCostComparison"/> is set against.</summary>
public static class StrategyRunCostBenchmark
{
    /// <summary>The parent backtest's own fills measured from its decision prices: like for like.</summary>
    public const string BacktestDecisionCost = "backtest-decision-cost";

    /// <summary>
    /// The average slippage the backtest charged its market fills after scaling the stated figure by
    /// each bar's range (backtesting-012), used when no decision cost is retained. Under next-bar
    /// fills it leaves out the move from the decision bar to the fill bar.
    /// </summary>
    public const string EffectiveSlippage = "effective-slippage";

    /// <summary>
    /// The stated slippage, used when neither figure above is retained. It also leaves out any
    /// scaling by bar range.
    /// </summary>
    public const string FlatSlippage = "flat-slippage";
}

/// <summary>
/// The slippage a run's research stated and charged, beside what its retained orders cost in price.
/// Both are basis points of traded value and exclude commissions and fees. The comparison is
/// evidence for review: it changes no assumption, limit, approval or order.
/// </summary>
/// <param name="AssumptionRunId">The run whose retained execution assumptions are quoted.</param>
/// <param name="AssumptionSource"><c>parent-run</c> or <c>run</c>.</param>
/// <param name="AssumedSlippageBasisPoints">Slippage the request stated. Bar fills scale it by each bar's range; see <see cref="SlippageVolatilityMultiplier"/>.</param>
/// <param name="AssumedMarketImpactCoefficient">Non-zero when the backtest also modelled size-dependent impact, which the flat figure leaves out.</param>
/// <param name="FilledOrders">The run's retained orders with a fill.</param>
/// <param name="MeasuredOrders">Of those, orders measured against their dispatch quote.</param>
/// <param name="DispatchToFillBasisPoints">Their price shortfall against dispatch quotes. It leaves out the move from decision to dispatch, so it is context and is not compared.</param>
/// <param name="DecisionMeasuredOrders">Orders also measured from the price the strategy was acting on.</param>
/// <param name="FromDecisionBasisPoints">
/// Their fills against their decision prices, plus slippage charged to them as separate cash
/// when <paramref name="ExplicitSlippageIncluded"/>: the figure compared with the assumption.
/// </param>
/// <param name="ExplicitSlippageIncluded">False when any of those orders does not report a separate slippage charge, so none is added.</param>
/// <param name="FromDecisionLessAssumedBasisPoints">
/// Observed cost less the benchmark: the parent backtest's own cost from its decision prices when
/// retained (<see cref="StrategyRunCostComparison.Benchmark"/>), otherwise the average slippage it
/// charged, otherwise the stated slippage. Positive when the observed cost is higher.
/// </param>
/// <param name="Status">One of <see cref="StrategyRunCostComparisonStatus"/>.</param>
public sealed record StrategyRunCostComparison(
    string AssumptionRunId, string AssumptionSource, decimal AssumedSlippageBasisPoints, decimal AssumedMarketImpactCoefficient,
    int FilledOrders, int MeasuredOrders, decimal? DispatchToFillBasisPoints,
    int DecisionMeasuredOrders, decimal? FromDecisionBasisPoints, decimal? FromDecisionLessAssumedBasisPoints, string Status,
    bool ExplicitSlippageIncluded = false)
{
    /// <summary>One of <see cref="StrategyRunCostBenchmark"/>: what <see cref="FromDecisionLessAssumedBasisPoints"/> subtracts.</summary>
    public string Benchmark { get; init; } = StrategyRunCostBenchmark.FlatSlippage;

    /// <summary>
    /// The parent backtest's own fills against its decision prices, in basis points (backtesting-005).
    /// It includes the move from the decision bar's close to the fill bar's price, which the flat
    /// figure leaves out. Null when its fills carry no decision prices.
    /// </summary>
    public decimal? BacktestFromDecisionBasisPoints { get; init; }

    /// <summary>Parent backtest fills measured from a decision price.</summary>
    public int BacktestMeasuredFills { get; init; }

    /// <summary>
    /// How strongly the assumptions scale the stated slippage with each bar's range; zero when bar
    /// fills were charged the stated figure, or the run's fill model does not scale it.
    /// </summary>
    public decimal SlippageVolatilityMultiplier { get; init; }

    /// <summary>
    /// Average slippage the assumption run charged its market fills, in basis points. Null when its
    /// result did not retain it.
    /// </summary>
    public decimal? EffectiveSlippageBasisPoints { get; init; }
}

/// <summary>Compares retained operands/results; agreement never grants promotion or live authority.</summary>
public sealed class StrategyRunParityService(IStrategyRepository repository, StrategyRunParityToleranceOptions? tolerance = null,
    ILogger<StrategyRunParityService>? logger = null)
{
    private readonly StrategyRunParityToleranceOptions _tolerance = (tolerance ?? new StrategyRunParityToleranceOptions()).EnsureValid();
    private readonly ILogger<StrategyRunParityService> _logger = logger ?? NullLogger<StrategyRunParityService>.Instance;

    /// <summary>
    /// When <paramref name="journal"/> is supplied, the report also sets the retained slippage
    /// assumption beside the run's observed price cost in <paramref name="journalScope"/>.
    /// </summary>
    public async Task<StrategyRunParityReport?> GetAsync(Guid account, string runId, CancellationToken ct = default,
        ExecutionJournal? journal = null, string? journalScope = null)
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
        // Pairing needs the same strategy and parameters, not the same data or costs: those are
        // among the reasons a pair can differ. Without them a pair would mean nothing.
        var sameStrategy = checks.Any(check => check is { Code: "STRATEGY_INPUTS", Status: "passed" });
        var fills = sameStrategy ? StrategyRunFillAttribution.Compare(baseline, run) : null;
        checks.Add(fills is null
            ? new("FILL_ATTRIBUTION", "unassessed", "Fill timing and prices are compared only with a parent run of the same strategy and parameters.")
            : new("FILL_ATTRIBUTION", fills.Status switch
            {
                StrategyRunFillComparisonStatus.Agrees => "passed",
                StrategyRunFillComparisonStatus.Differences => "warning",
                _ => "unassessed"
            }, fills.Detail));
        var cost = journal is null ? null : await CompareCostAsync(journal, journalScope, account, run, baseline, checks, ct).ConfigureAwait(false);
        StrategyRunGapAttribution? gap = null;
        if (sameStrategy)
        {
            var (runFills, unreadable) = journal is null ? (null, false)
                : await ReadRunFillsAsync(journal, journalScope, account, run.RunId, ct).ConfigureAwait(false);
            gap = StrategyRunGapAttribution.Compare(baseline, run, _tolerance, runFills);
            if (unreadable)
            {
                const string unreadableDetail = "The execution journal could not be read, so the gap is read from the run's own fills and their fees and slippage are unknown.";
                gap = gap with { Detail = $"{gap.Detail} {unreadableDetail}" };
                checks.Add(new("GAP_ATTRIBUTION", "unassessed", unreadableDetail));
            }
        }
        return new(runId, baseline?.RunId, !comparable ? "not-comparable" : matched ? "controlled-evidence-agrees" : "observed-differences",
            run.ParameterSet?.GetValueOrDefault("inputMode") ?? "legacy/unspecified",
            baselineNetPnl, observedNetPnl, RetainedFills(baseline), RetainedFills(run),
            checks, $"/trading/orders?fundAccountId={account:D}&runId={Uri.EscapeDataString(runId)}")
        { Cost = cost, Fills = fills, Gap = gap, Banded = StrategyRunParityBandedVerdict.Evaluate(gap, _tolerance) };
    }

    // The journal holds the fees and slippage the paper book charged as cash. An unreadable journal
    // leaves the attribution on the run's own fills, with those parts marked unknown, and says so.
    private async Task<(JournalRunFills? Fills, bool Unreadable)> ReadRunFillsAsync(ExecutionJournal journal, string? scope, Guid account,
        string runId, CancellationToken ct)
    {
        try
        {
            return (await journal.RunFillsAsync(account, runId, ct, scope).ConfigureAwait(false), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Execution journal fills for run {RunId} in scope {JournalScope} could not be read for gap attribution",
                runId, scope);
            return (null, true);
        }
    }

    // A backtest applies its slippage to market fills off the fill bar's price, so the observed
    // figure it can be set beside is fills against decision prices, never dispatch quotes.
    private static async Task<StrategyRunCostComparison?> CompareCostAsync(ExecutionJournal journal, string? scope, Guid account,
        StrategyRunEntry run, StrategyRunEntry? baseline, List<OrderCheck> checks, CancellationToken ct)
    {
        var (assumptionRun, source) = baseline?.ExecutionRealism is not null ? (baseline, "parent-run") : (run, "run");
        if (assumptionRun.ExecutionRealism is not { } realism)
        {
            checks.Add(new("COST_ASSUMPTION", "unassessed", "No execution assumptions are retained for this run or its parent, so there is no slippage assumption to compare."));
            return null;
        }

        JournalExecutionQualityGroup total;
        try
        {
            total = (await journal.ExecutionQualityAsync(account, ct, scope: scope, runId: run.RunId).ConfigureAwait(false)).Total;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The comparison is additional evidence. An unreadable journal must not take the parity report with it.
            checks.Add(new("COST_ASSUMPTION", "unassessed", "The execution journal could not be read, so no observed cost is set beside the slippage assumption."));
            return null;
        }

        // The paper engine charges slippage as separate cash and leaves fill prices untouched, so
        // a price-only figure would understate what the run paid for the same thing the research assumed.
        var decision = total.Decision;
        var explicitIncluded = decision?.ExplicitSlippageCost is not null;
        decimal? observed = decision is null ? null
            : Math.Round((decision.DecisionShortfall + (decision.ExplicitSlippageCost ?? 0m)) / decision.DecisionValue * 10_000m, 2);
        // Like for like (backtesting-005): the parent backtest's own fills measured from the prices
        // its strategy acted on. Under next-bar fills that includes the move from the decision bar's
        // close to the fill bar, which a slippage figure leaves out. A recorded research run drops its
        // fills but keeps the same measure in its cost report.
        var simulated = source == "parent-run" && assumptionRun.Metrics is { } parentResult
            ? TcaDecisionShortfall.Measure(parentResult.Fills) ?? parentResult.TcaReport?.DecisionShortfall
            : null;
        // Only bar-midpoint fills scale the stated figure (backtesting-012).
        var multiplier = realism.DefaultExecutionModel is ExecutionModel.Auto or ExecutionModel.BarMidpoint
            ? realism.SlippageVolatilityMultiplier ?? BacktestDefaults.SlippageVolatilityMultiplier
            : 0m;
        var scaled = multiplier != 0m && realism.SlippageBasisPoints != 0m;
        var effective = assumptionRun.Metrics?.TcaReport?.EffectiveSlippage?.AverageBasisPoints;
        var benchmark = simulated?.ShortfallBasisPoints ?? effective ?? realism.SlippageBasisPoints;
        var excess = observed - benchmark;
        var status = excess is not { } difference ? StrategyRunCostComparisonStatus.NoObservedCost
            : difference > 0m ? StrategyRunCostComparisonStatus.AboveAssumption
            : StrategyRunCostComparisonStatus.WithinAssumption;
        var decided = decision?.MeasuredOrders ?? 0;
        var assumed = realism.SlippageBasisPoints.ToString("0.##", CultureInfo.InvariantCulture);
        var opening = $"The retained execution assumptions of {(source == "parent-run" ? "the parent run" : "this run")} give {assumed} bp of slippage."
            + (scaled ? string.Create(CultureInfo.InvariantCulture, $" Bar fills scale it up with each bar's range (multiplier {multiplier:0.####}).") : "")
            + (effective is { } average ? string.Create(CultureInfo.InvariantCulture, $" Its market fills were charged {average:0.##} bp on average.") : "");
        var reference = simulated is { } backtestCost
            ? string.Create(CultureInfo.InvariantCulture,
                $" The parent backtest's {backtestCost.MeasuredFills} fills with a decision price cost {backtestCost.ShortfallBasisPoints:0.##} bp against it, including the move from the decision bar to the fill; that is the figure compared.")
            : source == "parent-run"
                ? $" The parent backtest retains no cost measured from decision prices, so {(effective is null ? "the stated figure" : "that average")} stands in for its cost. Under next-bar fills it leaves out the move from the decision bar to the fill bar."
                    + (effective is null && scaled ? " The average it charged after scaling was not retained, so the stated figure understates it." : "")
                : "";
        var against = simulated is not null ? "the backtest" : effective is not null ? "the average slippage charged" : "the assumption";
        var impact = realism.MarketImpactCoefficient != 0m ? " They also model size-dependent impact, which this figure leaves out." : "";
        var charges = explicitIncluded
            ? " The observed figure includes slippage charged as separate cash."
            : " Not every one of those orders reports a separate slippage charge, so none is added to the observed figure.";
        checks.Add(excess is not { } gap
            ? new("COST_ASSUMPTION", "unassessed",
                $"{opening}{reference} None of the run's {total.FilledOrders} filled orders is measured from a decision price, so no observed cost is set beside it.{impact}")
            : new("COST_ASSUMPTION", gap > 0m ? "warning" : "passed", string.Create(CultureInfo.InvariantCulture,
                $"{opening}{reference} {decided} of {total.FilledOrders} filled orders are measured from their decision prices and cost {observed:0.##} bp, {Math.Abs(gap):0.##} bp {(gap > 0m ? "above" : gap < 0m ? "below" : "from")} {against}.{charges} Commissions and fees are in neither figure.{(simulated is null ? impact : "")}")));
        return new(assumptionRun.RunId, source, realism.SlippageBasisPoints, realism.MarketImpactCoefficient,
            total.FilledOrders, total.MeasuredOrders, total.PriceShortfallBasisPoints, decided, observed, excess, status, explicitIncluded)
        {
            Benchmark = simulated is not null ? StrategyRunCostBenchmark.BacktestDecisionCost
                : effective is not null ? StrategyRunCostBenchmark.EffectiveSlippage
                : StrategyRunCostBenchmark.FlatSlippage,
            SlippageVolatilityMultiplier = multiplier,
            EffectiveSlippageBasisPoints = effective,
            BacktestFromDecisionBasisPoints = simulated?.ShortfallBasisPoints,
            BacktestMeasuredFills = simulated?.MeasuredFills ?? 0
        };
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
