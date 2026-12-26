namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// Vocabulary for composed strategies: cross-sections, state that lasts between days, calendar
/// events, financing and contractual cash flow, and the unit of every built-in name.
/// </summary>
internal static partial class BuiltInStrategyVocabulary
{
    private static void RegisterComposition(StrategyExtensions extensions)
    {
        RegisterCrossSections(extensions);
        RegisterState(extensions);
        RegisterFinancing(extensions);
        RegisterEvents(extensions);
        DeclareUnits(extensions);
    }

    // ------------------------------------------------------------------ //
    //  Cross-sections                                                      //
    // ------------------------------------------------------------------ //

    private static void RegisterCrossSections(StrategyExtensions extensions)
    {
        void Aggregate(string name, string description, Func<double[], double> compute) =>
            extensions.Register(new CrossSectionalStrategyFunction(name, description, comparesOne: false, (_, values) => compute(values)));
        void Place(string name, string description, Func<double, double[], double> compute) =>
            extensions.Register(new CrossSectionalStrategyFunction(name, description, comparesOne: true, (self, values) => compute(self, values)));

        Aggregate("cs_mean", "Average across a group; of a condition, the share of members that meet it.", values => values.Average());
        Aggregate("cs_median", "Median across a group.", MedianOf);
        Aggregate("cs_sum", "Total across a group; of a condition, the number of members that meet it.", values => values.Sum());
        Aggregate("cs_max", "Largest value in a group.", values => values.Max());
        Aggregate("cs_min", "Smallest value in a group.", values => values.Min());
        Aggregate("cs_stdev", "Sample standard deviation across a group.", Deviation);
        Aggregate("cs_count", "Number of members with a value.", values => values.Length);

        Place("cs_rank", "Rank of the member's value in its group, 1 for the highest; equal values share the better rank.",
            (self, values) => 1 + values.Count(value => value > self));
        Place("cs_percentile", "Share of the group's other values below the member's, from 0 to 1; equal values count half.",
            (self, values) => values.Length < 2
                ? double.NaN
                : (values.Count(value => value < self) + (values.Count(value => value == self) - 1) / 2d) / (values.Length - 1));
        Place("cs_zscore", "The member's value in standard deviations from its group's average.",
            (self, values) => Deviation(values) is var deviation && deviation > 0d ? (self - values.Average()) / deviation : double.NaN);
    }

    private static double MedianOf(double[] values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2d;
    }

    private static double Deviation(double[] values) => values.Length < 2 ? double.NaN : Math.Sqrt(Math.Max(0d, Covariance(values, values)));

    // ------------------------------------------------------------------ //
    //  State                                                               //
    // ------------------------------------------------------------------ //

    private static void RegisterState(StrategyExtensions extensions)
    {
        StrategyFunctionParameter condition = new("condition", "Condition, evaluated each trading day.");

        extensions.Register(new StatefulStrategyFunction(
            "latch", "State", "1 from the day the first condition holds until the day the second does, otherwise 0. When both hold it is 0; a missing condition changes nothing.",
            [new("set", "Condition that turns it on."), new("reset", "Condition that turns it off.")], _ => new LatchInstance()));
        extensions.Register(new StatefulStrategyFunction(
            "streak", "State", "Trading days in a row the condition has held, including today; missing on a day the condition is.",
            [condition], _ => new StreakInstance()));
        extensions.Register(new StatefulStrategyFunction(
            "value_when", "State", "The value on the most recent day the condition held; missing until it first does.",
            [Value, condition], _ => new SinceInstance(static (_, latest) => latest, onlyWhenTrue: true)));
        extensions.Register(new StatefulStrategyFunction(
            "highest_since", "State", "Largest value since the condition last held, including that day; missing until it first does.",
            [Value, condition], _ => new SinceInstance(Math.Max)));
        extensions.Register(new StatefulStrategyFunction(
            "lowest_since", "State", "Smallest value since the condition last held, including that day; missing until it first does.",
            [Value, condition], _ => new SinceInstance(Math.Min)));
    }

    private sealed class LatchInstance : IStatefulStrategyFunctionInstance
    {
        private bool _on;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[1] is { } reset && reset != 0d)
                _on = false;
            else if (inputs[0] is { } set && set != 0d)
                _on = true;
            return _on ? 1d : 0d;
        }

        public void Reset() => _on = false;
    }

    private sealed class StreakInstance : IStatefulStrategyFunctionInstance
    {
        private int _days;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } condition)
            {
                _days = 0;
                return null;
            }

            _days = condition != 0d ? _days + 1 : 0;
            return _days;
        }

        public void Reset() => _days = 0;
    }

    private sealed class SinceInstance(Func<double, double, double> combine, bool onlyWhenTrue = false) : IStatefulStrategyFunctionInstance
    {
        private double? _value;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[1] is { } condition && condition != 0d)
                _value = inputs[0];
            else if (!onlyWhenTrue && _value is { } kept && inputs[0] is { } latest)
                _value = combine(kept, latest);
            return _value;
        }

        public void Reset() => _value = null;
    }

    // ------------------------------------------------------------------ //
    //  Financing and contractual cash flow                                 //
    // ------------------------------------------------------------------ //

    private static void RegisterFinancing(StrategyExtensions extensions)
    {
        extensions.Register(new ScalarStrategyFunction(
            "levered_carry", "Financing",
            "Annual return on own money from holding a yielding asset partly on borrowed money: yield × leverage − financing rate × (leverage − 1).",
            [
                new("asset_yield", "Annual yield of the asset, as a fraction."),
                new("financing_rate", "Annual cost of borrowed money, as a fraction."),
                new("leverage", "Asset value per unit of own money, at least 1.")
            ],
            a => a[2] < 1d ? double.NaN : a[0] * a[2] - a[1] * (a[2] - 1d)));
        extensions.Register(new ScalarStrategyFunction(
            "yield_to_redemption", "Financing",
            "Annual yield, compounded quarterly, that discounts a fixed annual cash payment (paid in quarters) and a redemption value to the price. Missing without at least a day to redemption, because a passed or perpetual date has no such yield.",
            [
                new("price", "Price paid per share."),
                new("annual_cash", "Contractual cash per share per year."),
                new("redemption_value", "Cash per share at redemption."),
                new("days", "Calendar days to redemption.")
            ],
            a => YieldToRedemption(a[0], a[1], a[2], a[3])));
    }

    /// <summary>
    /// Solves for the quarterly-compounded yield by bisection. Payments fall every quarter counted
    /// back from redemption and the first is reduced to the part of its quarter still to run, so
    /// the price is treated as clean of accrued income.
    /// </summary>
    private static double YieldToRedemption(double price, double annualCash, double redemption, double days)
    {
        if (price <= 0d || annualCash < 0d || redemption < 0d || annualCash + redemption <= 0d || days < 1d || days > 36_525d)
            return double.NaN;

        var quarters = days / (365.25d / 4d);
        double Value(double annualYield)
        {
            var growth = 1d + annualYield / 4d;
            var total = redemption * Math.Pow(growth, -quarters);
            for (var time = quarters; time > 0d; time -= 1d)
                total += annualCash / 4d * Math.Min(1d, time) * Math.Pow(growth, -time);
            return total;
        }

        double low = -3.9d, high = 40d;
        if (!(Value(low) >= price && Value(high) <= price))
            return double.NaN;
        for (var i = 0; i < 100; i++)
        {
            var middle = (low + high) / 2d;
            if (Value(middle) > price)
                low = middle;
            else
                high = middle;
        }

        return (low + high) / 2d;
    }

    // ------------------------------------------------------------------ //
    //  Calendar events and trade state                                     //
    // ------------------------------------------------------------------ //

    private static void RegisterEvents(StrategyExtensions extensions)
    {
        // Definitions written before these names existed may use them for their own series or
        // parameters, so the author's meaning wins.
        void Variable(string name, string description, Func<StrategyEvaluationContext, double?> read, StrategyVariableScope scope = StrategyVariableScope.Anywhere) =>
            extensions.Register(new StrategyVariable(name, description, read, scope) { YieldsToDeclaredName = true });
        void Starts(string name, string period, Func<DateOnly, int> key) =>
            Variable(name, $"1 on the first trading day of a {period}, otherwise 0; missing on the first day of the data, when that is not known.",
                c => c.PreviousDate is { } previous ? (key(previous) != key(c.Date) ? 1d : 0d) : null);

        Starts("new_week", "week", date => (date.DayNumber - ((int)date.DayOfWeek + 6) % 7) / 7);
        Starts("new_month", "month", date => date.Year * 12 + date.Month);
        Starts("new_quarter", "calendar quarter", date => date.Year * 4 + (date.Month - 1) / 3);
        Starts("new_year", "year", date => date.Year);
        Variable("calendar_date", "Today as the number yyyymmdd, for example 20260131.", c => c.Date.Year * 10_000 + c.Date.Month * 100 + c.Date.Day);

        Variable("peak_trade_return", "Highest trade_return at any close since the trade was entered, and never below 0.",
            c => c.PeakTradeReturn, StrategyVariableScope.ExitConditions);
        Variable("trade_giveback", "trade_return less peak_trade_return (0 or negative), for a trailing stop.",
            c => c.TradeReturn - c.PeakTradeReturn, StrategyVariableScope.ExitConditions);
        Variable("scale_ins_done", "Additions this trade has made.", c => c.ScaleInsDone, StrategyVariableScope.ExitConditions);
        Variable("scale_outs_done", "Partial closes this trade has made.", c => c.ScaleOutsDone, StrategyVariableScope.ExitConditions);
    }

    // ------------------------------------------------------------------ //
    //  Units                                                               //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Says what unit each built-in is in. A name left out has an unknown unit, which is never
    /// reported as a mismatch.
    /// </summary>
    private static void DeclareUnits(StrategyExtensions extensions)
    {
        void Fields(StrategyUnit unit, params string[] names)
        {
            foreach (var name in names)
            {
                if (extensions.TryGetField(name, out var field))
                    field.Unit = unit;
            }
        }

        void Variables(StrategyUnit unit, params string[] names)
        {
            foreach (var name in names)
            {
                if (extensions.TryGetVariable(name, out var variable))
                    variable.Unit = unit;
            }
        }

        void Functions(StrategyFunctionUnits units, params string[] names)
        {
            foreach (var name in names)
            {
                if (extensions.TryGetFunction(name, out var function))
                    function.Units = units;
            }
        }

        Fields(StrategyUnit.Price, "open", "high", "low", "close", "last_dividend", "trailing_dividend");
        Fields(StrategyUnit.ShareCount, "volume", "position");
        Fields(StrategyUnit.Cash, "dollar_volume", "position_value");
        Fields(StrategyUnit.Ratio, "traded", "weight", "dividend_yield");
        Fields(StrategyUnit.DayCount, "stale_days", "days_since_ex_dividend");

        Variables(StrategyUnit.Cash, "portfolio_value", "cash");
        Variables(StrategyUnit.Ratio, "daily_return", "drawdown", "trade_return", "peak_trade_return", "trade_giveback", "new_week", "new_month", "new_quarter", "new_year");
        Variables(StrategyUnit.DayCount, "holding_days", "days_since_exit", "trading_day");

        StrategyFunctionUnits ratio = new(_ => StrategyUnit.Ratio);
        StrategyFunctionUnits same = new(a => a[0]);
        Functions(same, "abs", "floor", "ceil", "round", "mean", "stdev", "sum", "highest", "lowest", "median", "lag", "change", "ema", "value_when", "highest_since", "lowest_since");
        Functions(same with { AgreeingArguments = int.MaxValue }, "min", "max", "cs_mean", "cs_median", "cs_sum", "cs_max", "cs_min", "cs_stdev");
        Functions(same with { AgreeingArguments = 3 }, "clamp", "atr");
        Functions(ratio, "sign", "log", "exp", "zscore", "count", "percent_rank", "pct_change", "corr", "rsi", "latch", "levered_carry");
        Functions(ratio with { AgreeingArguments = 2 }, "cross_above", "cross_below");
        Functions(ratio with { AgreeingArguments = 3 }, "yield_to_redemption");
        Functions(ratio with { AgreeingArguments = int.MaxValue }, "cs_count", "cs_rank", "cs_percentile", "cs_zscore");
        Functions(new(_ => StrategyUnit.DayCount), "days_since", "half_life", "streak");
        Functions(new(a => a[0]?.Over(StrategyUnit.DayCount)), "slope");
        Functions(new(a => a[0] is { } y && a[1] is { } x ? y.Over(x) : null), "beta");
    }
}
