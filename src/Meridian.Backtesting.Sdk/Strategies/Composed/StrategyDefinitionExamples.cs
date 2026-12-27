using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Ready-made definitions that show what the model can express.</summary>
public static partial class StrategyDefinitionExamples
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

    /// <summary>
    /// One instrument, bought when its close is far below its recent mean and sold when it
    /// reverts, after a time limit, or at a loss limit.
    /// </summary>
    public static StrategyDefinition MeanReversionDip(string symbol = "SPY") => new()
    {
        Name = $"Mean reversion {symbol.Trim().ToUpperInvariant()}",
        Description = "Buys a close more than two deviations below its 20-day mean.",
        Instruments = [new() { Alias = "X", Symbol = symbol }],
        Parameters = new Dictionary<string, double>
        {
            ["lookback"] = 20,
            ["entry_z"] = 2,
            ["max_hold_days"] = 10,
            ["stop_loss"] = 0.05
        },
        Series = [new() { Name = "z", Expression = "zscore(X.close, lookback, lookback)" }],
        Rules =
        [
            new()
            {
                Name = "buy_dip",
                Entry = "z < -entry_z",
                Filters = [new() { Reason = "no_volume", Require = "X.traded" }],
                Notional = "0.5 * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                Exits =
                [
                    new() { Reason = "reverted", When = "z > 0" },
                    new() { Reason = "time", When = "holding_days >= max_hold_days" },
                    new() { Reason = "stop", When = "trade_return <= -stop_loss" }
                ]
            }
        ]
    };

    /// <summary>
    /// Holds a risk asset while it trades above its long average and a defensive asset
    /// otherwise, rebalancing on an interval, and stops adding risk in a deep drawdown.
    /// </summary>
    public static StrategyDefinition TrendAllocation(string riskSymbol = "SPY", string defensiveSymbol = "TLT") => new()
    {
        Name = $"Trend allocation {riskSymbol.Trim().ToUpperInvariant()}/{defensiveSymbol.Trim().ToUpperInvariant()}",
        Description = "Risk asset above its 100-day average, defensive asset below it.",
        Instruments = [new() { Alias = "R", Symbol = riskSymbol }, new() { Alias = "D", Symbol = defensiveSymbol }],
        Parameters = new Dictionary<string, double> { ["trend_days"] = 100, ["invested"] = 0.95, ["max_drawdown"] = 0.2 },
        Series = [new() { Name = "uptrend", Expression = "R.close > mean(R.close, trend_days, trend_days)" }],
        Rebalances =
        [
            new()
            {
                Name = "weekly",
                EveryDays = 5,
                Targets =
                [
                    new() { Instrument = "R", Weight = "if(uptrend, invested, 0)" },
                    new() { Instrument = "D", Weight = "if(uptrend, 0, invested)" }
                ],
                Tolerance = 0.02m
            }
        ],
        Halts = [new() { Reason = "drawdown", When = "drawdown < -max_drawdown", ResumeAfterDays = 20 }]
    };

    /// <summary>
    /// The preferred pair rotation driven entirely by reference data: each leg's yield comes
    /// from its recorded dividend history (<c>dividend_yield</c>) rather than a coupon typed
    /// into the definition, and a leg close to its call date is not rotated into.
    /// </summary>
    /// <remarks>
    /// It needs dividend history for both legs, which the Security Master supplies. Without it
    /// the yields are missing and the strategy never trades, rather than trading on a guess.
    /// </remarks>
    public static StrategyDefinition PreferredPairRotationFromReferenceData(string symbolA = "PCG-PA", string symbolB = "PCG-PB")
    {
        var template = PreferredPairRotation(new PreferredPairRotationParameters { SymbolA = symbolA, SymbolB = symbolB });
        return template with
        {
            Name = $"{template.Name} (recorded dividends)",
            Description = "Rotates on the spread between each leg's trailing dividend yield, read from recorded dividends.",
            Instruments = [.. template.Instruments.Select(instrument => instrument with { Constants = new Dictionary<string, double>() })],
            Series =
            [
                new() { Name = "spread", Expression = "(A.dividend_yield - B.dividend_yield) * 10000" },
                .. template.Series.Skip(1)
            ],
            Rules =
            [
                .. template.Rules.Select(rule => rule with
                {
                    Filters =
                    [
                        .. rule.Filters,
                        new()
                        {
                            Reason = "near_call",
                            Require = rule.Name == "into_a"
                                ? "coalesce(A.days_to_call, 100000) > 90"
                                : "coalesce(B.days_to_call, 100000) > 90"
                        }
                    ]
                })
            ]
        };
    }
}
