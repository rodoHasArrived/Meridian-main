using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Ready-made definitions that show what the model can express.</summary>
public static class StrategyDefinitionExamples
{
    /// <summary>
    /// The preferred-share yield-spread rotation, expressed as a definition. It follows the same
    /// rules as <see cref="PreferredPairRotationStrategy"/> with the same parameters.
    /// </summary>
    public static StrategyDefinition PreferredPairRotation(PreferredPairRotationParameters? parameters = null)
    {
        var p = parameters ?? new PreferredPairRotationParameters();
        p.Validate();

        IReadOnlyList<EntryFilter> filters =
        [
            new() { Reason = "window_warming_up", Require = "observations >= window" },
            new() { Reason = "deviation_too_low", Require = "deviation >= min_deviation" },
            new() { Reason = "deviation_too_high", Require = "deviation <= max_deviation" },
            new() { Reason = "no_volume", Require = "A.traded && B.traded" },
            new() { Reason = "liquidity_warming_up", Require = "liquidity_observations >= liquidity_days" }
        ];
        IReadOnlyList<ExitCondition> exits =
        [
            new() { Reason = "z_reverted", When = "abs(z) < exit_z" },
            new() { Reason = "max_hold", When = "holding_days >= max_hold_days" },
            new() { Reason = "stop_loss", When = "trade_return <= -stop_loss" }
        ];

        TradeRule Rotation(string name, string entry, string from, string to) => new()
        {
            Name = name,
            Entry = entry,
            Filters = filters,
            Notional = "capacity",
            Legs =
            [
                new() { Instrument = from, Side = TradeLegSide.Sell },
                new() { Instrument = to, Side = TradeLegSide.Buy }
            ],
            Exits = exits,
            EntryOrderWorkingDays = p.EntryOrderWorkingDays
        };

        return new StrategyDefinition
        {
            Name = $"Preferred Pair Rotation {p.SymbolA.Trim().ToUpperInvariant()}/{p.SymbolB.Trim().ToUpperInvariant()}",
            Instruments =
            [
                new()
                {
                    Alias = "A",
                    Symbol = p.SymbolA,
                    Constants = new Dictionary<string, double> { ["coupon"] = (double)p.AnnualCouponA }
                },
                new()
                {
                    Alias = "B",
                    Symbol = p.SymbolB,
                    Constants = new Dictionary<string, double> { ["coupon"] = (double)p.AnnualCouponB }
                }
            ],
            Parameters = new Dictionary<string, double>
            {
                ["window"] = p.WindowDays,
                ["min_observations"] = p.MinimumObservations,
                ["entry_z"] = p.EntryZ,
                ["exit_z"] = p.ExitZ,
                ["min_deviation"] = p.MinSpreadDeviationBp,
                ["max_deviation"] = p.MaxSpreadDeviationBp,
                ["max_hold_days"] = p.MaxHoldTradingDays,
                ["stop_loss"] = (double)p.StopLossFraction,
                ["participation"] = (double)p.ParticipationRate,
                ["fill_days"] = p.TargetFillDays,
                ["liquidity_days"] = p.LiquidityLookbackDays
            },
            Series =
            [
                new() { Name = "spread", Expression = "(A.coupon / A.close - B.coupon / B.close) * 10000" },
                new() { Name = "z", Expression = "zscore(spread, window, min_observations)" },
                new() { Name = "deviation", Expression = "stdev(spread, window, min_observations)" },
                new() { Name = "observations", Expression = "count(spread, window)" },
                new() { Name = "liquidity_a", Expression = "median(A.dollar_volume, liquidity_days)" },
                new() { Name = "liquidity_b", Expression = "median(B.dollar_volume, liquidity_days)" },
                new() { Name = "liquidity_observations", Expression = "min(count(A.dollar_volume, liquidity_days), count(B.dollar_volume, liquidity_days))" },
                new() { Name = "capacity", Expression = "participation * min(liquidity_a, liquidity_b) * fill_days" }
            ],
            BaseAllocations =
            [
                .. new BaseAllocation[]
                {
                    new() { Instrument = "A", Weight = p.BaseInvestedFraction * p.BaseWeightA },
                    new() { Instrument = "B", Weight = p.BaseInvestedFraction * (1m - p.BaseWeightA) }
                }.Where(allocation => allocation.Weight > 0m)
            ],
            Rules =
            [
                Rotation("into_a", "z > entry_z", from: "B", to: "A"),
                Rotation("into_b", "z < -entry_z", from: "A", to: "B")
            ],
            Data = new DataPolicy { MaxStaleDays = p.MaxStalePriceDays, ResetWindowsOnGap = true },
            MaxOpenTrades = 1
        };
    }
}
