using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;

namespace Meridian.Execution.Services;

/// <summary>A two-sided historical quote. Availability is the earliest instant it could have been used.</summary>
public sealed record ExecutionStudyQuote(string Symbol, decimal Bid, decimal Ask, DateTimeOffset ObservedAt,
    DateTimeOffset AvailableAt, string Source, Guid? SecurityId = null);

/// <summary>All horizons are elapsed times after each fill. Unfilled units are valued at AsOf.</summary>
public sealed record ExecutionStudyWindow(DateTimeOffset AsOf, TimeSpan MaximumQuoteAge, IReadOnlyList<TimeSpan> Horizons);

public sealed record ExecutionStudyPrice(decimal Price, DateTimeOffset ObservedAt, DateTimeOffset AvailableAt, string Source);

/// <summary>Positive values favor the trader. Edge plus market move equals markout when both are available.</summary>
public sealed record ExecutionMarkout(TimeSpan Horizon, ExecutionStudyPrice? Midpoint, string Coverage,
    decimal? FavorableValue, decimal? ExecutionEdge, decimal? MarketMove);

public sealed record ExecutionStudyFill(string EvidenceId, DateTimeOffset At, decimal Quantity, decimal Price,
    decimal Notional, decimal? Commission, decimal? Fees, decimal? SeparateSlippage, IReadOnlyList<ExecutionMarkout> Markouts);

/// <summary>Signed costs. Positive values detract from the frictionless decision. Markouts never enter the sum.</summary>
public sealed record ExecutionShortfall(decimal? DecisionToDispatch, decimal? DispatchToFill, decimal? FilledPriceCost,
    decimal? Commissions, decimal? Fees, decimal? SeparateSlippage, decimal? OpportunityCost)
{
    public decimal? Charges => Commissions + Fees + SeparateSlippage;
    public decimal? Total => FilledPriceCost + Charges + OpportunityCost;
}

public enum ExecutionExit { Filled, Cancelled, Rejected, Expired, Censored }

/// <summary>Elapsed time from dispatch (submission for replay) to the event or observation cutoff.</summary>
public sealed record ExecutionEndpoint(TimeSpan Elapsed, ExecutionExit Cause);

public sealed record ExecutionStudyOrder(string OrderId, string? AttemptId, string Symbol, Guid? SecurityId,
    string? StrategyId, string? RunId, OrderSide Side, DateTimeOffset Submitted, decimal Requested, decimal Filled,
    OrderMarketReference? Decision, OrderMarketReference? Dispatch, ExecutionStudyPrice? HorizonPrice,
    IReadOnlyList<ExecutionStudyFill> Fills, ExecutionShortfall Cost, ExecutionEndpoint FirstFill,
    ExecutionEndpoint Completion, IReadOnlyList<string> Gaps, DecisionResult? ReplayDecision = null)
{
    public decimal Unfilled => Requested - Filled;
}

public sealed record ExecutionStudyExclusion(string OrderId, string? AttemptId, string Reason);

/// <summary>Counts at one elapsed time and cumulative probabilities just after that time.</summary>
public sealed record ExecutionIncidence(TimeSpan Elapsed, int AtRisk, int Filled, int Cancelled, int Rejected,
    int Expired, int Censored, decimal FillProbability, decimal CancellationProbability, decimal RejectionProbability,
    decimal ExpiryProbability, decimal Survival);

public sealed record ExecutionMarkoutSummary(TimeSpan Horizon, int EligibleFills, int MeasuredFills,
    decimal MeasuredQuantity, decimal? FavorableValue);

/// <summary>One scoped cohort. Totals are restricted to explicitly covered observations.</summary>
public sealed record ExecutionStudy(string Basis, Guid? AccountId, string? Scope, string? RunId, DateTimeOffset? From,
    ExecutionStudyWindow Window, IReadOnlyList<ExecutionStudyOrder> Orders, IReadOnlyList<ExecutionStudyExclusion> Excluded,
    IReadOnlyList<ExecutionIncidence> FirstFill, IReadOnlyList<ExecutionIncidence> Completion,
    IReadOnlyList<ExecutionMarkoutSummary> Markouts)
{
    public ExecutionStudyHistory? History { get; init; }
    public int CompletedOrders => Orders.Count(o => o.Completion.Cause == ExecutionExit.Filled);
    public decimal? ObservedCompletionRate => Orders.Count == 0 ? null : (decimal)CompletedOrders / Orders.Count;
    public int CostedOrders => Orders.Count(o => o.Cost.Total.HasValue);
    public decimal? CoveredShortfall => CostedOrders == 0 ? null : Orders.Sum(o => o.Cost.Total);
    public decimal? TotalShortfall => CostedOrders == Orders.Count && Excluded.Count == 0 ? CoveredShortfall : null;
}
