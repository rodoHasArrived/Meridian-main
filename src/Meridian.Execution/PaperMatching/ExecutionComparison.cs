using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.FSharp.Trading;

namespace Meridian.Execution.PaperMatching;

/// <summary>One whole-share decision. Positive buys, negative sells. Reference is the caller's frictionless price.</summary>
public sealed record ExecutionDecision(DateTimeOffset Submitted, long Shares, decimal Reference,
    decimal? Limit = null, bool FillOrKill = false);

/// <summary>Explicit replay clock and cash availability for sales. Null withholds proceeds through the horizon.</summary>
public sealed record ExecutionFrame(LOBSnapshot Book, DateTimeOffset Observed, DateTimeOffset? ProceedsAvailable);

/// <summary>Single-currency, long-only account. Reserved cash remains part of equity.</summary>
public sealed record ExecutionScenario(string Symbol, decimal Cash, decimal Reserved, long Shares,
    DateTimeOffset Horizon, decimal Mark, decimal Tick, long MaxShares);

/// <summary>Assumptions are retained with every result. Each distinct snapshot refreshes displayed liquidity.</summary>
public sealed record ExecutionAssumptions(TimeSpan Latency, TimeSpan MaximumAge, decimal QueueAhead,
    decimal Participation, int Levels, decimal FeePerShare);

public enum ExecutionOutcome
{
    NoObservation, InadmissibleBook, OffTick, NoExecutableDepth, InsufficientCash,
    NoBorrow, PositionLimit, Partial, Filled
}

/// <summary>Only accepted fills have a VWAP. Positive costs detract from the ideal result.</summary>
public sealed record DecisionResult(ExecutionDecision Decision, ExecutionOutcome Outcome,
    DateTimeOffset? BookTime, BookAdmission? Admission, SweepStatus? Sweep, long SignedFill,
    decimal? Vwap, decimal Fees, decimal TradingCost, decimal MissedProfit)
{
    public DateTimeOffset? Observed { get; init; }
    public DateTimeOffset? ProceedsAvailable { get; init; }
    public MarketState? State { get; init; }
    public decimal? SpreadBps { get; init; }
    public decimal? SlippageFromMidBps { get; init; }
}

public sealed record ExecutionComparison(ExecutionScenario Scenario, ExecutionAssumptions Assumptions,
    IReadOnlyList<DecisionResult> Decisions, long EndingShares, decimal AvailableCash,
    decimal Unsettled, decimal IdealProfit, decimal SimulatedProfit)
{
    public decimal Shortfall => IdealProfit - SimulatedProfit;

    /// <summary>
    /// Replay a fixed, single-symbol decision tape against historical or captured paper books.
    /// FIFO immediate-or-cancel unless fill-or-kill. No routing, borrowing or inferred settlement calendar.
    /// </summary>
    public static ExecutionComparison Run(ExecutionScenario scenario, ExecutionAssumptions assumptions,
        IReadOnlyList<ExecutionDecision> decisions, IEnumerable<ExecutionFrame> frames)
    {
        var ideal = ValidateInputs(scenario, assumptions, decisions);
        var cash = scenario.Cash - scenario.Reserved;
        var shares = scenario.Shares;
        decimal unsettled = 0;
        var settlements = new PriorityQueue<decimal, DateTimeOffset>();
        void Settle(DateTimeOffset at)
        {
            while (settlements.TryPeek(out _, out var due) && due <= at)
            {
                var amount = settlements.Dequeue();
                cash += amount;
                unsettled -= amount;
            }
        }

        var results = new List<DecisionResult>(decisions.Count);
        ExecutionFrame? previous = null;
        foreach (var frame in frames)
        {
            var book = frame.Book;
            if (!string.Equals(book.Symbol, scenario.Symbol, StringComparison.OrdinalIgnoreCase) ||
                frame.Observed > scenario.Horizon || frame.ProceedsAvailable < frame.Observed ||
                (previous is not null && (book.Timestamp <= previous.Book.Timestamp || frame.Observed < previous.Observed)))
                throw new ArgumentException("Expected distinct chronological books for the scenario through its horizon.", nameof(frames));
            previous = frame;
            Settle(frame.Observed);
            SnapshotDepth? depth = null;
            while (results.Count < decisions.Count)
            {
                var order = decisions[results.Count];
                if (book.Timestamp <= order.Submitted || book.Timestamp - order.Submitted < assumptions.Latency ||
                    frame.Observed < order.Submitted)
                    break;

                depth ??= SnapshotDepth.Prepare(book, frame.Observed, assumptions.MaximumAge,
                    assumptions.QueueAhead, assumptions.Participation, assumptions.Levels);
                var buy = order.Shares > 0;
                var quantity = Math.Abs(order.Shares);
                var rejected = Miss(order, scenario.Mark) with
                {
                    BookTime = book.Timestamp,
                    Admission = depth.Admission,
                    State = book.MarketState,
                    Observed = frame.Observed,
                    ProceedsAvailable = frame.ProceedsAvailable,
                    SpreadBps = depth.Statistics?.SpreadBps
                };
                if (depth.Admission != BookAdmission.Admitted)
                {
                    results.Add(rejected with { Outcome = ExecutionOutcome.InadmissibleBook });
                    continue;
                }
                if (order.Limit is decimal price && price % scenario.Tick != 0)
                {
                    results.Add(rejected with { Outcome = ExecutionOutcome.OffTick });
                    continue;
                }

                var bound = order.Limit is decimal limit ? PriceConstraint.NewLimit(limit) : PriceConstraint.Market;
                var plan = depth.Plan(buy, quantity, bound, scenario.Tick, !order.FillOrKill);
                decimal notional = 0;
                foreach (var slice in plan.Slices)
                    notional += slice.Price * slice.Quantity;
                var fee = assumptions.FeePerShare * plan.Filled;
                var failure = plan.Filled == 0 ? ExecutionOutcome.NoExecutableDepth :
                    buy && plan.Filled > scenario.MaxShares - shares ? ExecutionOutcome.PositionLimit :
                    !buy && plan.Filled > shares ? ExecutionOutcome.NoBorrow :
                    cash < (buy ? notional + fee : fee - notional) ? ExecutionOutcome.InsufficientCash :
                    (ExecutionOutcome?)null;
                if (failure.HasValue)
                {
                    results.Add(rejected with { Outcome = failure.Value, Sweep = plan.Status });
                    continue;
                }

                // Commit only after checking every slice. Rejected proposals leave the book intact.
                foreach (var slice in plan.Slices)
                    depth.Accept(slice);
                var signed = buy ? plan.Filled : -plan.Filled;
                shares += signed;
                if (buy)
                    cash -= notional + fee;
                else if (notional <= fee || frame.ProceedsAvailable == frame.Observed)
                    cash += notional - fee;
                else
                {
                    unsettled += notional - fee;
                    if (frame.ProceedsAvailable is { } due)
                        settlements.Enqueue(notional - fee, due);
                }

                results.Add(rejected with
                {
                    Outcome = plan.Unfilled == 0 ? ExecutionOutcome.Filled : ExecutionOutcome.Partial,
                    Sweep = plan.Status,
                    SignedFill = signed,
                    Vwap = plan.Vwap,
                    SlippageFromMidBps = plan.SlippageBps,
                    Fees = fee,
                    TradingCost = (buy ? notional : -notional) - signed * order.Reference,
                    MissedProfit = (order.Shares - signed) * (scenario.Mark - order.Reference)
                });
            }
        }

        Settle(scenario.Horizon);
        while (results.Count < decisions.Count)
            results.Add(Miss(decisions[results.Count], scenario.Mark));
        var profit = cash + scenario.Reserved + unsettled - scenario.Cash + (shares - scenario.Shares) * scenario.Mark;
        return new(scenario, assumptions, results.AsReadOnly(), shares, cash, unsettled, ideal, profit);
    }

    internal static decimal ValidateInputs(ExecutionScenario scenario, ExecutionAssumptions assumptions,
        IReadOnlyList<ExecutionDecision> decisions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scenario.Symbol);
        if (scenario.Cash < 0 || scenario.Reserved < 0 || scenario.Reserved > scenario.Cash ||
            scenario.Shares < 0 || scenario.Shares > scenario.MaxShares || scenario.Tick <= 0 || scenario.Mark <= 0)
            throw new ArgumentOutOfRangeException(nameof(scenario));
        if (assumptions.Latency < TimeSpan.Zero || assumptions.MaximumAge < TimeSpan.Zero ||
            assumptions.FeePerShare < 0 || assumptions.QueueAhead is < 0 or > 1 ||
            assumptions.Participation is <= 0 or > 1 || assumptions.Levels < 1)
            throw new ArgumentOutOfRangeException(nameof(assumptions));

        decimal ideal = 0;
        for (var i = 0; i < decisions.Count; i++)
        {
            var order = decisions[i];
            if (order.Shares is 0 or long.MinValue || order.Reference <= 0 || order.Limit <= 0 ||
                order.Submitted > scenario.Horizon || (i > 0 && order.Submitted < decisions[i - 1].Submitted))
                throw new ArgumentException("Expected chronological whole-share decisions with positive prices.", nameof(decisions));
            ideal += order.Shares * (scenario.Mark - order.Reference);
        }
        return ideal;
    }

    private static DecisionResult Miss(ExecutionDecision order, decimal mark) =>
        new(order, ExecutionOutcome.NoObservation, null, null, null, 0, null, 0, 0,
            order.Shares * (mark - order.Reference));
}
