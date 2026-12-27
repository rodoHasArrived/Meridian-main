namespace Meridian.Execution.Sdk;

/// <summary>Explicit venue state supplied by a replay, never inferred from missing quotes.</summary>
public enum PaperVenueState { Open, Halted, BrokerOffline, Closed, Auction }

/// <summary>Single-instrument, top-of-book replay assumptions. Latency is measured in event time.</summary>
public sealed record PaperReplayRules(
    string Symbol,
    TimeSpan Latency,
    decimal DisplayedFraction = 1m,
    decimal Tick = 0.01m,
    int Lot = 1,
    decimal CommissionPerShare = 0m,
    decimal SlippageBps = 0m,
    bool Idealized = false);

/// <summary>One broker decision. Quantity and price on the execution are incremental for each fill
/// (LastFillQuantity, FillPrice). FilledQuantity and AveragePrice are cumulative.</summary>
public sealed record PaperDecision(ExecutionReport Execution, decimal? AveragePrice, string Reason);

/// <summary>Economic result marked at a common supplied price, including open inventory.</summary>
public sealed record PaperReplayResult(
    PaperReplayRules Rules, decimal NetPnl, decimal Position, decimal ExecutedShares,
    decimal SpreadCost, decimal ExplicitCosts, IReadOnlyList<PaperDecision> Decisions,
    IReadOnlyList<string> Evidence);

public sealed record PaperReplayComparison(
    string Scenario, decimal Mark, PaperReplayResult Idealized, PaperReplayResult Constrained)
{
    public decimal PnlDifference => Constrained.NetPnl - Idealized.NetPnl;
}
