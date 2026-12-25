namespace Meridian.Backtesting.Sdk;

/// <summary>Aggregate execution cost summary across all fills in a simulation run.</summary>
/// <param name="TotalCommissions">Sum of commissions paid across all fills.</param>
/// <param name="TotalBuyNotional">Sum of (|quantity| × fillPrice) for buy-side fills.</param>
/// <param name="TotalSellNotional">Sum of (|quantity| × fillPrice) for sell-side fills.</param>
/// <param name="TotalNotional">Total two-sided notional (buy + sell).</param>
/// <param name="CommissionRateBps">Average commission as a fraction of total notional, in basis points.</param>
/// <param name="TotalFills">Number of fill events.</param>
/// <param name="BuyFills">Number of buy-side fill events.</param>
/// <param name="SellFills">Number of sell-side fill events.</param>
public sealed record TcaCostSummary(
    decimal TotalCommissions,
    decimal TotalBuyNotional,
    decimal TotalSellNotional,
    decimal TotalNotional,
    double CommissionRateBps,
    int TotalFills,
    int BuyFills,
    int SellFills);

/// <summary>Per-symbol execution cost breakdown for a simulation run.</summary>
/// <param name="Symbol">The traded symbol.</param>
/// <param name="TotalBuyNotional">Notional value of all buy fills for this symbol.</param>
/// <param name="TotalSellNotional">Notional value of all sell fills for this symbol.</param>
/// <param name="AvgBuyPrice">Volume-weighted average buy fill price (0 if no buys).</param>
/// <param name="AvgSellPrice">Volume-weighted average sell fill price (0 if no sells).</param>
/// <param name="TotalCommission">Total commissions paid for this symbol.</param>
/// <param name="CommissionRateBps">Commission as a fraction of symbol notional, in basis points.</param>
/// <param name="TotalFills">Total fill events for this symbol.</param>
public sealed record SymbolTcaSummary(
    string Symbol,
    decimal TotalBuyNotional,
    decimal TotalSellNotional,
    decimal AvgBuyPrice,
    decimal AvgSellPrice,
    decimal TotalCommission,
    double CommissionRateBps,
    int TotalFills);

/// <summary>
/// A fill whose commission rate significantly exceeded the run's average —
/// a candidate for execution quality review.
/// </summary>
/// <param name="FillId">Unique fill identifier.</param>
/// <param name="Symbol">Traded symbol.</param>
/// <param name="Notional">Absolute notional value of this fill (|quantity| × fillPrice).</param>
/// <param name="Commission">Commission charged for this fill.</param>
/// <param name="CommissionRateBps">Commission as a fraction of notional, in basis points.</param>
/// <param name="FilledAt">UTC timestamp of the fill.</param>
public sealed record TcaFillOutlier(
    Guid FillId,
    string Symbol,
    decimal Notional,
    decimal Commission,
    double CommissionRateBps,
    DateTimeOffset FilledAt);

/// <summary>
/// Complete Transaction Cost Analysis (TCA) report generated after each simulation run.
/// Contains aggregate cost attribution, per-symbol breakdowns, and outlier fills sorted
/// by cost rate descending.
/// </summary>
/// <param name="GeneratedAtUtc">Wall-clock time when the report was produced.</param>
/// <param name="StrategyAssemblyPath">
/// Path to the strategy assembly, taken directly from <see cref="BacktestRequest.StrategyAssemblyPath"/>.
/// <c>null</c> when a strategy instance is injected directly.
/// </param>
/// <param name="CostSummary">Run-level aggregate cost metrics.</param>
/// <param name="SymbolSummaries">Per-symbol cost breakdowns, ordered by total commission descending.</param>
/// <param name="Outliers">Fills with commission rate &gt; 3× the run average, ordered by rate descending.</param>
public sealed record TcaReport(
    DateTimeOffset GeneratedAtUtc,
    string? StrategyAssemblyPath,
    TcaCostSummary CostSummary,
    IReadOnlyList<SymbolTcaSummary> SymbolSummaries,
    IReadOnlyList<TcaFillOutlier> Outliers)
{
    /// <summary>
    /// What the run's fills cost against the prices its strategy acted on, the same measure the
    /// execution journal reports for paper and live orders. Null when no fill carries a decision
    /// price (older results, or only contingent exits and liquidations filled).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TcaDecisionShortfall? DecisionShortfall { get; init; }

    /// <summary>
    /// The slippage the run charged beside the figure its request stated. Null on results retained
    /// before it was recorded.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TcaEffectiveSlippage? EffectiveSlippage { get; init; }
}

/// <summary>
/// Slippage the simulation charged to market executions. Bar fills scale the stated figure by
/// <c>1 + bar range / price x multiplier</c>, so a 5 bp request with the default multiplier of 50
/// pays 10 bp on a bar with a 2% range.
/// </summary>
/// <param name="StatedBasisPoints"><see cref="BacktestRequest.SlippageBasisPoints"/>.</param>
/// <param name="VolatilityMultiplier"><see cref="BacktestRequest.SlippageVolatilityMultiplier"/>.</param>
/// <param name="AverageBasisPoints">
/// Average charged, weighted by traded value, before tick rounding and market impact. Null when no fill was charged slippage.
/// </param>
/// <param name="MarketFills">Fills executed at the market against a bar, which the average covers.</param>
/// <param name="OtherFills">Fills charged no slippage by rule: limit and order-book fills and forced liquidations.</param>
public sealed record TcaEffectiveSlippage(
    decimal StatedBasisPoints,
    decimal VolatilityMultiplier,
    decimal? AverageBasisPoints,
    int MarketFills,
    int OtherFills);

/// <summary>
/// Price cost of simulated fills measured from the strategy's decision prices. Under next-bar
/// timing it includes the move from the decision bar's close to the fill bar's price, which a flat
/// slippage figure leaves out. Commissions are not included.
/// </summary>
/// <param name="MeasuredFills">Fills that carry a decision price.</param>
/// <param name="UnmeasuredFills">Fills without one (contingent exits, liquidations).</param>
/// <param name="DecisionValue">Sum of |quantity| x decision price over the measured fills.</param>
/// <param name="Shortfall">Sum of side x (fill price - decision price) x |quantity|; positive is a cost.</param>
/// <param name="ShortfallBasisPoints"><paramref name="Shortfall"/> over <paramref name="DecisionValue"/>, in basis points.</param>
public sealed record TcaDecisionShortfall(
    int MeasuredFills,
    int UnmeasuredFills,
    decimal DecisionValue,
    decimal Shortfall,
    decimal ShortfallBasisPoints)
{
    /// <summary>Measures <paramref name="fills"/> against their decision prices; null when none carries one.</summary>
    public static TcaDecisionShortfall? Measure(IReadOnlyCollection<FillEvent> fills)
    {
        ArgumentNullException.ThrowIfNull(fills);
        var measured = 0;
        var value = 0m;
        var shortfall = 0m;
        foreach (var fill in fills)
        {
            if (fill.DecisionPrice is not { } decision || decision <= 0m || fill.FilledQuantity == 0)
                continue;
            measured++;
            var quantity = Math.Abs(fill.FilledQuantity);
            value += quantity * decision;
            shortfall += Math.Sign(fill.FilledQuantity) * (fill.FillPrice - decision) * quantity;
        }

        return measured == 0 || value == 0m
            ? null
            : new TcaDecisionShortfall(measured, fills.Count - measured, value, shortfall,
                Math.Round(shortfall / value * 10_000m, 2));
    }
}
