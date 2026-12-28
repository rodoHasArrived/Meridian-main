using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using MarketState = Meridian.Contracts.Domain.Enums.MarketState;

namespace Meridian.Execution.PaperMatching;

/// <summary>Analyze the accepted results of an offline depth comparison without replaying a decision.</summary>
public static class ExecutionComparisonStudy
{
    /// <summary>
    /// One observation per decision. Immediate-or-cancel residuals exit at the observed frame.
    /// The scenario mark values missed units. The reference is a decision benchmark only.
    /// </summary>
    public static ExecutionStudy Study(this ExecutionComparison comparison, ExecutionStudyWindow window,
        IEnumerable<ExecutionStudyQuote> quotes)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentNullException.ThrowIfNull(window);
        var scenario = comparison.Scenario;
        if (window.AsOf != scenario.Horizon)
            throw new ArgumentException("Use the comparison's horizon.", nameof(window));
        var ideal = ExecutionComparison.ValidateInputs(scenario, comparison.Assumptions,
            comparison.Decisions.Select(r => r.Decision).ToArray());
        if (ideal != comparison.IdealProfit)
            throw new ArgumentException("The decision tape does not reconcile to the ideal profit.", nameof(comparison));
        var study = new ExecutionStudyMeasurement(window, quotes);
        var close = new ExecutionStudyPrice(scenario.Mark, scenario.Horizon, scenario.Horizon, "scenario-mark");
        var shares = scenario.Shares;
        for (var i = 0; i < comparison.Decisions.Count; i++)
        {
            var row = comparison.Decisions[i];
            var decision = row.Decision;
            var observed = row.Observed ?? window.AsOf;
            var id = FormattableString.Invariant($"decision-{i + 1}");
            if (row.SignedFill == long.MinValue || observed < decision.Submitted || observed > window.AsOf
                || !Enum.IsDefined(row.Outcome) || !ConsistentFrame(row, scenario, comparison.Assumptions)
                || i > 0 && (comparison.Decisions[i - 1].Observed ?? window.AsOf) > observed)
                throw new ArgumentException("Inconsistent replay decision or observation time.", nameof(comparison));

            var sign = Math.Sign(decision.Shares);
            var requested = Math.Abs(decision.Shares);
            var filled = Math.Abs(row.SignedFill);
            if (filled > requested || (filled > 0 && sign != Math.Sign(row.SignedFill))
                || (filled == requested) != (row.Outcome == ExecutionOutcome.Filled)
                || (filled > 0 && filled < requested) != (row.Outcome == ExecutionOutcome.Partial)
                || (filled > 0 && row.Vwap is not > 0m) || (filled == 0 && (row.Vwap is not null || row.TradingCost != 0m))
                || row.Fees < 0m || row.Fees != comparison.Assumptions.FeePerShare * filled
                || row.MissedProfit != (decision.Shares - row.SignedFill) * (scenario.Mark - decision.Reference))
                throw new ArgumentException("Inconsistent replay quantity, price or cost evidence.", nameof(comparison));
            if (row.SignedFill > scenario.MaxShares - shares || row.SignedFill < -shares)
                throw new ArgumentException("The accepted fill violates the position limits.", nameof(comparison));
            shares += row.SignedFill;
            var exit = row.Outcome switch
            {
                ExecutionOutcome.NoObservation or ExecutionOutcome.InadmissibleBook => ExecutionExit.Censored,
                ExecutionOutcome.Filled => ExecutionExit.Filled,
                ExecutionOutcome.Partial or ExecutionOutcome.NoExecutableDepth => ExecutionExit.Cancelled,
                _ => ExecutionExit.Rejected
            };
            // The sweep's exact notional is recoverable even when VWAP is a repeating decimal.
            var notional = decision.Reference * filled + sign * row.TradingCost;
            if (filled > 0 && (notional <= 0m || notional / filled != row.Vwap
                || decision.Limit is { } limit && sign * (row.Vwap - limit) > 0m))
                throw new ArgumentException("Replay fill conflicts with the retained trading cost.", nameof(comparison));
            ExecutionStudyFill[] fills = filled == 0 ? [] :
                [new(id, observed, filled, row.Vwap!.Value, notional, 0m, row.Fees, 0m, [])];
            study.Add(id, null, scenario.Symbol, null, null, null,
                sign == 1 ? OrderSide.Buy : OrderSide.Sell, decision.Submitted, requested,
                new(decision.Reference, decision.Submitted, "decision-reference"), null, fills,
                new(observed - decision.Submitted, exit), close, row);
        }

        var result = study.Report("offline-single-symbol-ioc");
        if (shares != comparison.EndingShares || comparison.AvailableCash < 0m || comparison.Unsettled < 0m
            || comparison.SimulatedProfit != comparison.AvailableCash + scenario.Reserved + comparison.Unsettled
                - scenario.Cash + (shares - scenario.Shares) * scenario.Mark
            || (result.TotalShortfall ?? 0m) != comparison.Shortfall)
            throw new ArgumentException("Decomposed costs do not reconcile to the comparison.", nameof(comparison));
        return result;
    }

    // A missing or inadmissible observation ends follow-up. It is not evidence of a
    // broker rejection. Keep the original decision, frame and reason in the result.
    private static bool ConsistentFrame(DecisionResult row, ExecutionScenario scenario, ExecutionAssumptions policy)
    {
        if (row.Outcome == ExecutionOutcome.NoObservation)
            return row.Observed is null && row.BookTime is null && row.Admission is null && row.State is null
                && row.Sweep is null && row.ProceedsAvailable is null;
        if (row.Observed is not { } observed || row.BookTime is not { } book || row.Admission is not { } admission
            || !Enum.IsDefined(admission) || row.State is null || row.ProceedsAvailable < observed
            || book <= row.Decision.Submitted || book - row.Decision.Submitted < policy.Latency)
            return false;

        var future = book > observed;
        var stale = observed - book > policy.MaximumAge;
        if (row.Outcome == ExecutionOutcome.InadmissibleBook)
            return row.Sweep is null && admission != BookAdmission.Admitted
                && (admission == BookAdmission.Future) == future && (admission == BookAdmission.Stale) == stale
                && (future || stale || (admission == BookAdmission.OutsideSession) == (row.State != MarketState.Normal));
        if (admission != BookAdmission.Admitted || row.State != MarketState.Normal || future || stale)
            return false;

        var offTick = row.Decision.Limit is decimal price && price % scenario.Tick != 0;
        if (offTick)
            return row.Outcome == ExecutionOutcome.OffTick && row.Sweep is null;
        if (row.Sweep is not { } sweep || !Enum.IsDefined(sweep) || row.Decision.FillOrKill && sweep == SweepStatus.Partial)
            return false;
        return row.Outcome switch
        {
            ExecutionOutcome.Filled => sweep == SweepStatus.Complete,
            ExecutionOutcome.Partial => sweep == SweepStatus.Partial,
            ExecutionOutcome.NoExecutableDepth => sweep is SweepStatus.InsufficientDepth or SweepStatus.PriceRejected
                or SweepStatus.Unrepresentable,
            ExecutionOutcome.InsufficientCash or ExecutionOutcome.PositionLimit or ExecutionOutcome.NoBorrow =>
                sweep is SweepStatus.Complete or SweepStatus.Partial,
            _ => false
        };
    }
}
