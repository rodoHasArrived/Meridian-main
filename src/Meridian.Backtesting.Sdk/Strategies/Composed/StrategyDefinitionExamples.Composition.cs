namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Starting points that rank groups, stage trades, and weigh contractual income against its financing.</summary>
public static partial class StrategyDefinitionExamples
{
    /// <summary>
    /// Ranks sector funds by risk-adjusted momentum each month and holds the best of them, sized by
    /// inverse volatility. Slots no sector qualifies for stay in cash, and exposure is halved while
    /// the market is below its long average.
    /// </summary>
    public static StrategyDefinition SectorMomentumRotation(string marketSymbol = "SPY", params string[] sectorSymbols)
    {
        string[] sectors = sectorSymbols is { Length: > 0 } ? sectorSymbols : ["XLK", "XLF", "XLE", "XLV", "XLP", "XLU"];
        return new StrategyDefinition
        {
            Name = "Sector momentum rotation",
            Description = "Monthly: holds the strongest sectors by momentum per unit of volatility, sized by inverse volatility.",
            Instruments =
            [
                new() { Alias = "Market", Symbol = marketSymbol },
                .. sectors.Select((symbol, i) => new InstrumentDefinition { Alias = $"S{i + 1}", Symbol = symbol })
            ],
            Groups = [new() { Name = "sectors", Members = [.. sectors.Select((_, i) => new GroupMember { Instrument = $"S{i + 1}" })] }],
            Components =
            [
                new()
                {
                    Name = "annual_volatility",
                    Description = "Annualised standard deviation of an instrument's daily returns.",
                    Parameters = ["instrument", "days"],
                    Expression = "stdev(pct_change(instrument.close, 1), days, days) * sqrt(252)"
                }
            ],
            Parameters = new Dictionary<string, double>
            {
                ["momentum_days"] = 126,
                ["volatility_days"] = 60,
                ["trend_days"] = 200,
                ["held"] = 3,
                ["invested"] = 0.95
            },
            ParameterSpecifications = new Dictionary<string, ParameterSpecification>
            {
                ["momentum_days"] = new() { Description = "Look-back of the momentum score.", Min = 20, Max = 252, WholeNumber = true },
                ["volatility_days"] = new() { Description = "Window volatility is measured over.", Min = 10, Max = 252, WholeNumber = true },
                ["trend_days"] = new() { Description = "Length of the market's trend average.", Min = 20, Max = 300, WholeNumber = true },
                ["held"] = new() { Description = "Sectors held at once.", Unit = "ratio", Min = 1, Max = sectors.Length, WholeNumber = true },
                ["invested"] = new() { Description = "Share of the portfolio invested in an uptrend.", Unit = "ratio", Min = 0, Max = 1 }
            },
            ParameterConstraints = [new() { Reason = "volatility is measured inside the momentum look-back", Require = "volatility_days <= momentum_days" }],
            Series =
            [
                new() { Name = "market_up", Expression = "Market.close > mean(Market.close, trend_days, trend_days)" },
                new() { Name = "momentum", ForEach = "sectors", Expression = "pct_change(member.close, momentum_days)" },
                new() { Name = "volatility", ForEach = "sectors", Expression = "annual_volatility(member, volatility_days)" },
                new() { Name = "breadth", Expression = "cs_mean(sectors, member.momentum > 0)" }
            ],
            Selections =
            [
                new()
                {
                    Name = "monthly_rotation",
                    Group = "sectors",
                    When = "new_month",
                    Eligible = "member.momentum > 0",
                    Score = "member.momentum / member.volatility",
                    Count = "held",
                    KeepWithin = "held + 1",
                    WeightBy = "1 / member.volatility",
                    Exposure = "if(market_up, invested, invested / 2)",
                    MaxWeight = "0.5",
                    Unfilled = UnfilledSlots.Cash,
                    Tolerance = 0.02m
                }
            ],
            StrictUnits = true
        };
    }

    /// <summary>
    /// Enters a breakout at a third of its intended size, adds twice as the trade proves itself,
    /// takes part of the profit, and trails a stop below the best close.
    /// </summary>
    public static StrategyDefinition StagedBreakout(string symbol = "SPY") => new()
    {
        Name = $"Staged breakout {symbol.Trim().ToUpperInvariant()}",
        Description = "Builds a breakout position in three stages, takes half off at a target, and trails a stop.",
        Instruments = [new() { Alias = "X", Symbol = symbol }],
        Parameters = new Dictionary<string, double>
        {
            ["breakout_days"] = 55,
            ["exit_days"] = 20,
            ["stage_size"] = 0.3,
            ["add_step"] = 0.03,
            ["target"] = 0.15,
            ["giveback"] = 0.08
        },
        ParameterSpecifications = new Dictionary<string, ParameterSpecification>
        {
            ["breakout_days"] = new() { Description = "Days whose highest close must be exceeded.", Min = 5, Max = 250, WholeNumber = true },
            ["exit_days"] = new() { Description = "Days whose lowest close ends the regime.", Min = 2, Max = 250, WholeNumber = true },
            ["stage_size"] = new() { Description = "Share of the portfolio bought at each stage.", Unit = "ratio", Min = 0.01, Max = 0.33 },
            ["add_step"] = new() { Description = "Gain that earns each addition.", Unit = "ratio", Min = 0.005, Max = 0.5 },
            ["target"] = new() { Description = "Gain at which half is sold.", Unit = "ratio", Min = 0.01, Max = 5 },
            ["giveback"] = new() { Description = "Return given back from the best close before exiting.", Unit = "ratio", Min = 0.005, Max = 1 }
        },
        ParameterConstraints =
        [
            new() { Reason = "the exit channel is shorter than the entry channel", Require = "exit_days < breakout_days" },
            new() { Reason = "both additions come before the profit target", Require = "2 * add_step < target" }
        ],
        Series =
        [
            new() { Name = "ceiling", Expression = "highest(lag(X.close, 1), breakout_days, breakout_days)" },
            new() { Name = "floor_price", Expression = "lowest(lag(X.close, 1), exit_days, exit_days)" },
            new() { Name = "breakout", Expression = "X.close > ceiling" },
            new() { Name = "in_regime", Expression = "latch(breakout, X.close < floor_price)" }
        ],
        Rules =
        [
            new()
            {
                Name = "breakout",
                Entry = "breakout",
                Notional = "stage_size * portfolio_value",
                Legs = [new() { Instrument = "X", Side = TradeLegSide.Buy }],
                ScaleIns =
                [
                    new() { Reason = "first_add", When = "trade_return >= add_step", Notional = "stage_size * portfolio_value" },
                    new() { Reason = "second_add", When = "scale_ins_done == 1 && trade_return >= 2 * add_step", Notional = "stage_size * portfolio_value" }
                ],
                ScaleOuts = [new() { Reason = "target", When = "trade_return >= target", Fraction = "0.5" }],
                Exits =
                [
                    new() { Reason = "regime_ended", When = "!in_regime" },
                    new() { Reason = "trailing_stop", When = "trade_giveback <= -giveback" }
                ],
                CooldownDays = 5
            }
        ],
        StrictUnits = true
    };

    /// <summary>
    /// Holds the preferred shares whose contractual income most exceeds the cost of financing
    /// them, leaving out any close to a call, and goes to cash when nothing clears the hurdle.
    /// </summary>
    /// <remarks>
    /// Dividends are typed in as constants so the example runs without a Security Master; one
    /// that records the same terms is read by the same names. The leverage is an assumption of
    /// the carry calculation only: positions never exceed the invested share of the portfolio.
    /// </remarks>
    public static StrategyDefinition FinancedIncomeSelection(params (string Symbol, double AnnualDividend)[] shares)
    {
        (string Symbol, double AnnualDividend)[] members = shares is { Length: > 0 } ? shares : [("PCG-PA", 1.5), ("PCG-PB", 1.375), ("PCG-PC", 1.25), ("PCG-PD", 1.25)];
        return new StrategyDefinition
        {
            Name = "Financed income selection",
            Description = "Monthly: holds the preferreds whose income, financed at the stated rate, earns the most on own money.",
            Instruments =
            [
                .. members.Select((share, i) => new InstrumentDefinition
                {
                    Alias = $"P{i + 1}",
                    Symbol = share.Symbol,
                    Constants = new Dictionary<string, double> { ["annual_dividend"] = share.AnnualDividend, ["par"] = 25 }
                })
            ],
            Groups = [new() { Name = "preferreds", Members = [.. members.Select((_, i) => new GroupMember { Instrument = $"P{i + 1}" })] }],
            Components =
            [
                new()
                {
                    Name = "worst_yield",
                    Description = "The lower of the current yield and the yield to a recorded call at par.",
                    Parameters = ["share"],
                    Expression = "coalesce(min(share.annual_dividend / share.close, yield_to_redemption(share.close, share.annual_dividend, share.par, share.days_to_call)), share.annual_dividend / share.close)"
                }
            ],
            Parameters = new Dictionary<string, double>
            {
                ["financing_rate"] = 0.05,
                ["leverage"] = 1.5,
                ["hurdle"] = 0.055,
                ["held"] = 2,
                ["call_buffer"] = 90,
                ["invested"] = 0.95
            },
            ParameterSpecifications = new Dictionary<string, ParameterSpecification>
            {
                ["financing_rate"] = new() { Description = "Annual cost of borrowed money.", Unit = "ratio", Min = 0, Max = 0.5 },
                ["leverage"] = new() { Description = "Asset value per unit of own money assumed by the carry.", Unit = "ratio", Min = 1, Max = 5 },
                ["hurdle"] = new() { Description = "Least carry worth holding.", Unit = "ratio", Min = -0.5, Max = 0.5 },
                ["held"] = new() { Description = "Issues held at once.", Unit = "ratio", Min = 1, Max = members.Length, WholeNumber = true },
                ["call_buffer"] = new() { Description = "Fewest days to a recorded call.", Unit = "days", Min = 0, Max = 3650, WholeNumber = true },
                ["invested"] = new() { Description = "Share of the portfolio invested.", Unit = "ratio", Min = 0, Max = 1 }
            },
            Series =
            [
                new() { Name = "carry", ForEach = "preferreds", Expression = "levered_carry(worst_yield(member), financing_rate, leverage)" },
                new() { Name = "best_carry", Expression = "cs_max(preferreds, member.carry)" }
            ],
            Selections =
            [
                new()
                {
                    Name = "best_income",
                    Group = "preferreds",
                    When = "trading_day == 1 || new_month",
                    Eligible = "member.carry >= hurdle && coalesce(member.days_to_call, 100000) >= call_buffer",
                    Score = "member.carry",
                    Count = "held",
                    KeepWithin = "held + 1",
                    Exposure = "invested",
                    Unfilled = UnfilledSlots.Cash,
                    Tolerance = 0.02m
                }
            ],
            StrictUnits = true
        };
    }
}
