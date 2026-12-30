using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>The functions, instrument fields, and variables every definition can use.</summary>
internal static partial class BuiltInStrategyVocabulary
{
    private static readonly StrategyFunctionParameter Value = new("value", "Value to measure, evaluated each trading day.");
    private static readonly StrategyFunctionParameter Window = new("window", "Number of trading days, including today.", Constant: true);
    private static readonly StrategyFunctionParameter MinObservations =
        new("min_observations", "Observations required before a value is reported.", Optional: true, Constant: true);

    public static void Register(StrategyExtensions extensions)
    {
        RegisterMath(extensions);
        RegisterRolling(extensions);
        RegisterIndicators(extensions);
        RegisterFields(extensions);
        RegisterReferenceFields(extensions);
        RegisterVariables(extensions);
        RegisterComposition(extensions);
    }

    // ------------------------------------------------------------------ //
    //  Math                                                                //
    // ------------------------------------------------------------------ //

    private static void RegisterMath(StrategyExtensions extensions)
    {
        StrategyFunctionParameter x = new("x", "A number.");

        void Unary(string name, string description, Func<double, double> f) =>
            extensions.Register(new ScalarStrategyFunction(name, "Math", description, [x], a => f(a[0])));

        Unary("abs", "Absolute value.", Math.Abs);
        Unary("sqrt", "Square root.", Math.Sqrt);
        Unary("log", "Natural logarithm.", Math.Log);
        Unary("exp", "e raised to x.", Math.Exp);
        Unary("floor", "Largest whole number not above x.", Math.Floor);
        Unary("ceil", "Smallest whole number not below x.", Math.Ceiling);
        Unary("sign", "-1, 0, or 1 according to the sign of x.", a => Math.Sign(a));

        extensions.Register(new ScalarStrategyFunction(
            "round", "Math", "Rounds x to a number of decimal places (default 0).",
            [x, new("digits", "Decimal places, 0 to 15.", Optional: true)],
            a => Math.Round(a[0], a.Length > 1 ? (int)Math.Clamp(a[1], 0, 15) : 0, MidpointRounding.AwayFromZero)));
        extensions.Register(new ScalarStrategyFunction(
            "pow", "Math", "x raised to a power.", [x, new("power", "Exponent.")], a => Math.Pow(a[0], a[1])));
        extensions.Register(new ScalarStrategyFunction(
            "clamp", "Math", "x limited to the range low..high.",
            [x, new("low", "Lower bound."), new("high", "Upper bound.")],
            a => a[1] > a[2] ? double.NaN : Math.Clamp(a[0], a[1], a[2])));
        extensions.Register(new ScalarStrategyFunction(
            "min", "Math", "Smallest of the arguments.", [new("a", "A number."), new("b", "A number.")],
            a => a.Min(), variadic: true));
        extensions.Register(new ScalarStrategyFunction(
            "max", "Math", "Largest of the arguments.", [new("a", "A number."), new("b", "A number.")],
            a => a.Max(), variadic: true));
    }

    // ------------------------------------------------------------------ //
    //  Rolling statistics                                                  //
    // ------------------------------------------------------------------ //

    private static void RegisterRolling(StrategyExtensions extensions)
    {
        void Windowed(
            string name, string description, Func<RollingWindowStatistics, double, double?> compute,
            int minimumWindow = 1, int defaultMinimumObservations = 1) =>
            extensions.Register(new StatefulStrategyFunction(
                name, "Rolling", description, [Value, Window, MinObservations],
                constants =>
                {
                    var window = WholeNumber(constants[0], "window", minimumWindow);
                    var minimum = constants[1] is null
                        ? defaultMinimumObservations
                        : WholeNumber(constants[1], "min_observations", defaultMinimumObservations, window);
                    return new WindowedInstance(window, minimum, compute);
                }));

        Windowed("mean", "Average over the window.", (w, _) => w.Mean);
        Windowed("stdev", "Sample standard deviation over the window.", (w, _) => w.SampleStandardDeviation, 2, 2);
        Windowed("zscore", "Today's value in standard deviations from the window mean.", (w, latest) => w.ZScore(latest), 2, 2);
        Windowed("sum", "Total over the window.", (w, _) => w.Values.Sum());
        Windowed("highest", "Largest value in the window.", (w, _) => w.Values.Max());
        Windowed("lowest", "Smallest value in the window.", (w, _) => w.Values.Min());
        Windowed("count", "Number of observations currently in the window.", (w, _) => w.Count);
        Windowed("median", "Median over the window.", (w, _) => Median(w));
        Windowed(
            "percent_rank", "Fraction of the window's values at or below today's value.",
            (w, latest) => (double)w.Values.Count(value => value <= latest) / w.Count);
        Windowed("slope", "Least-squares slope of the value per trading day over the window.", (w, _) => Slope(w), 2, 2);
        Windowed(
            "half_life",
            "Mean-reversion half-life in trading days, from an AR(1) fit over the window; missing when the series is not mean-reverting.",
            (w, _) => HalfLife(w), 3, 3);

        StrategyFunctionParameter periods = new("periods", "Trading days back.", Constant: true);
        void Lagged(string name, string description, Func<double, double, double> combine) =>
            extensions.Register(new StatefulStrategyFunction(
                name, "Rolling", description, [Value, periods],
                constants => new LaggedInstance(WholeNumber(constants[0], "periods", 1), combine)));

        Lagged("lag", "The value a number of trading days ago.", (_, past) => past);
        Lagged("change", "Today's value minus the value a number of trading days ago.", (now, past) => now - past);
        Lagged("pct_change", "Fractional change from the value a number of trading days ago.", (now, past) => past == 0d ? double.NaN : now / past - 1d);

        StrategyFunctionParameter other = new("other", "Second value, evaluated each trading day.");
        void Paired(string name, string description, Func<double[], double[], double> compute) =>
            extensions.Register(new StatefulStrategyFunction(
                name, "Rolling", description, [Value, other, Window, MinObservations],
                constants =>
                {
                    var window = WholeNumber(constants[0], "window", 2);
                    var minimum = constants[1] is null ? 2 : WholeNumber(constants[1], "min_observations", 2, window);
                    return new PairedInstance(window, minimum, compute);
                }));

        Paired("corr", "Correlation of two values over the window.", Correlation);
        Paired("beta", "Slope of the first value regressed on the second over the window.", (y, x) =>
        {
            var varianceX = Covariance(x, x);
            return varianceX == 0d ? double.NaN : Covariance(x, y) / varianceX;
        });
    }

    // ------------------------------------------------------------------ //
    //  Indicators and event helpers                                        //
    // ------------------------------------------------------------------ //

    private static void RegisterIndicators(StrategyExtensions extensions)
    {
        extensions.Register(new StatefulStrategyFunction(
            "ema", "Indicator", "Exponential moving average with smoothing 2 / (window + 1), reported once a full window has been seen.",
            [Value, Window, MinObservations],
            constants =>
            {
                var window = WholeNumber(constants[0], "window", 1);
                var minimum = constants[1] is null ? window : WholeNumber(constants[1], "min_observations", 1);
                return new EmaInstance(window, minimum);
            }));

        extensions.Register(new StatefulStrategyFunction(
            "rsi", "Indicator", "Wilder's relative strength index (0 to 100) of day-to-day changes.",
            [Value, Window],
            constants => new RsiInstance(WholeNumber(constants[0], "window", 2))));

        extensions.Register(new StatefulStrategyFunction(
            "atr", "Indicator", "Wilder's average true range from a high, a low, and a close.",
            [new("high", "Daily high."), new("low", "Daily low."), new("close", "Daily close."), Window],
            constants => new AtrInstance(WholeNumber(constants[0], "window", 1))));

        StrategyFunctionParameter level = new("level", "Value to cross, evaluated each trading day.");
        extensions.Register(new StatefulStrategyFunction(
            "cross_above", "Event", "1 on the day the value moves from at or below the level to above it, otherwise 0.",
            [Value, level], _ => new CrossInstance(above: true)));
        extensions.Register(new StatefulStrategyFunction(
            "cross_below", "Event", "1 on the day the value moves from at or above the level to below it, otherwise 0.",
            [Value, level], _ => new CrossInstance(above: false)));
        extensions.Register(new StatefulStrategyFunction(
            "days_since", "Event", "Trading days since the condition last held (0 on a day it holds); missing until it first holds.",
            [new("condition", "Condition, evaluated each trading day.", Condition: true)], _ => new DaysSinceInstance()));
    }

    // ------------------------------------------------------------------ //
    //  Fields and variables                                                //
    // ------------------------------------------------------------------ //

    private static void RegisterFields(StrategyExtensions extensions)
    {
        void Price(string name, string description, Func<HistoricalBar, decimal> select) =>
            extensions.Register(new StrategyInstrumentField(
                name, description, (instrument, _) => instrument.SignalBar is { } bar ? (double)select(bar) : null));

        Price("close", "Last close, carried forward while the instrument is not stale.", bar => bar.Close);
        Price("open", "Open of the last bar, carried forward while the instrument is not stale.", bar => bar.Open);
        Price("high", "High of the last bar, carried forward while the instrument is not stale.", bar => bar.High);
        Price("low", "Low of the last bar, carried forward while the instrument is not stale.", bar => bar.Low);

        // Volume is never carried forward: a day without a print traded nothing.
        extensions.Register(new StrategyInstrumentField(
            "volume", "Shares traded today; 0 on a day without a print.",
            (instrument, _) => instrument.LastBar is null ? null : instrument.PrintedToday ? (double?)instrument.LastBar.TradedQuantity : 0d));
        extensions.Register(new StrategyInstrumentField(
            "dollar_volume", "Close times shares traded today; 0 on a day without a print.",
            (instrument, _) => instrument.LastBar is null
                ? null
                : instrument.PrintedToday ? (double?)instrument.LastBar.Notional : 0d));
        extensions.Register(new StrategyInstrumentField(
            "traded", "1 when the instrument printed volume today, otherwise 0.",
            (instrument, _) => instrument is { PrintedToday: true, LastBar.TradedQuantity: null }
                ? null : instrument is { PrintedToday: true, LastBar.TradedQuantity: > 0 } ? 1d : 0d));
        extensions.Register(new StrategyInstrumentField(
            "stale_days", "Trading days since the instrument last printed.",
            (instrument, _) => instrument.LastBar is null ? null : instrument.StaleDays));
        extensions.Register(new StrategyInstrumentField(
            "position", "Shares held; negative when short.", (instrument, _) => instrument.Position));
        extensions.Register(new StrategyInstrumentField(
            "position_value", "Market value of the shares held; negative when short.",
            (instrument, _) => instrument.Close is { } close ? (double)(instrument.Position * close) : null));
        extensions.Register(new StrategyInstrumentField(
            "weight", "Position value as a fraction of portfolio value.",
            (instrument, context) => instrument.Close is { } close && context.PortfolioValue > 0m
                ? (double)(instrument.Position * close / context.PortfolioValue)
                : null));
    }

    /// <summary>
    /// Dividend fields read the instrument's reference data and use only distributions that had
    /// gone ex by the day being evaluated, so a backtest cannot see a payment before the market did.
    /// </summary>
    private static void RegisterReferenceFields(StrategyExtensions extensions)
    {
        extensions.Register(new StrategyInstrumentField(
            "last_dividend", "Most recent cash distribution per share that has gone ex; missing when none is on record.",
            (instrument, context) => instrument.Reference.LastDistribution(context.Date) is { } last ? (double)last.AmountPerShare : null));
        extensions.Register(new StrategyInstrumentField(
            "days_since_ex_dividend", "Calendar days since the most recent ex-date; missing when none is on record.",
            (instrument, context) => instrument.Reference.LastDistribution(context.Date) is { } last
                ? context.Date.DayNumber - last.ExDate.DayNumber
                : null));
        extensions.Register(new StrategyInstrumentField(
            "trailing_dividend", "Cash distributed per share over the year ending today; missing when none is on record yet.",
            (instrument, context) => instrument.Reference.TrailingDistributions(context.Date) is { } total ? (double)total : null));
        extensions.Register(new StrategyInstrumentField(
            "dividend_yield", "Trailing-year distributions divided by the close, as a fraction.",
            (instrument, context) => instrument.Reference.TrailingDistributions(context.Date) is { } total && instrument.SignalBar is { Close: > 0m } bar
                ? (double)(total / bar.Close)
                : null));
    }

    private static void RegisterVariables(StrategyExtensions extensions)
    {
        extensions.Register(new StrategyVariable("portfolio_value", "Portfolio value at today's close.", c => (double)c.PortfolioValue));
        extensions.Register(new StrategyVariable("cash", "Cash at today's close.", c => (double)c.Cash));
        extensions.Register(new StrategyVariable(
            "daily_return", "Portfolio return since the previous trading day's close.",
            c => c.PreviousPortfolioValue is > 0m ? (double)(c.PortfolioValue / c.PreviousPortfolioValue.Value - 1m) : null));
        extensions.Register(new StrategyVariable(
            "drawdown", "Portfolio value against its highest close so far, as a fraction (0 or negative).",
            c => c.PeakPortfolioValue > 0m ? (double)(c.PortfolioValue / c.PeakPortfolioValue - 1m) : null));
        extensions.Register(new StrategyVariable("trading_day", "Count of trading days seen so far, starting at 1.", c => c.TradingDay));
        extensions.Register(new StrategyVariable(
            "day_of_week", "1 for Monday through 7 for Sunday.", c => c.Date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)c.Date.DayOfWeek));
        extensions.Register(new StrategyVariable("day_of_month", "Day of the month, 1 to 31.", c => c.Date.Day));
        extensions.Register(new StrategyVariable("month", "Month, 1 to 12.", c => c.Date.Month));
        extensions.Register(new StrategyVariable("year", "Calendar year.", c => c.Date.Year));
        extensions.Register(new StrategyVariable(
            "days_since_exit", "Trading days since this rule last closed a trade; missing if it never has.", c => c.DaysSinceExit));
        extensions.Register(new StrategyVariable(
            "holding_days", "Trading days the rule's trade has been open.", c => c.HoldingDays, StrategyVariableScope.ExitConditions));
        extensions.Register(new StrategyVariable(
            "trade_return", "Return of the rule's trade against not having traded, as a fraction of the money moved.",
            c => c.TradeReturn, StrategyVariableScope.ExitConditions));
    }

    // ------------------------------------------------------------------ //
    //  Helpers                                                             //
    // ------------------------------------------------------------------ //

    internal static int WholeNumber(double? value, string name, int minimum, int maximum = 100_000)
    {
        if (value is not { } number || number != Math.Floor(number))
            throw new ArgumentException($"{name} must be a whole number");
        if (number < minimum || number > maximum)
            throw new ArgumentException($"{name} must be between {minimum} and {maximum}");
        return (int)number;
    }

    private static double Median(RollingWindowStatistics window)
    {
        var sorted = window.Values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2d;
    }

    private static double? Slope(RollingWindowStatistics window)
    {
        var y = window.Values.ToArray();
        var x = Enumerable.Range(0, y.Length).Select(i => (double)i).ToArray();
        var varianceX = Covariance(x, x);
        return varianceX == 0d ? null : Covariance(x, y) / varianceX;
    }

    private static double? HalfLife(RollingWindowStatistics window)
    {
        // Regress the day-to-day change on the previous level: change = a + b * level.
        var values = window.Values.ToArray();
        var levels = values[..^1];
        var changes = new double[levels.Length];
        for (var i = 0; i < changes.Length; i++)
            changes[i] = values[i + 1] - values[i];

        var variance = Covariance(levels, levels);
        if (variance == 0d)
            return null;
        var b = Covariance(levels, changes) / variance;
        return b is > -1d and < 0d ? -Math.Log(2d) / Math.Log(1d + b) : null;
    }

    private static double Covariance(double[] x, double[] y)
    {
        var meanX = x.Average();
        var meanY = y.Average();
        var sum = 0d;
        for (var i = 0; i < x.Length; i++)
            sum += (x[i] - meanX) * (y[i] - meanY);
        return sum / (x.Length - 1);
    }

    private static double Correlation(double[] y, double[] x)
    {
        var denominator = Math.Sqrt(Covariance(x, x) * Covariance(y, y));
        return denominator == 0d ? double.NaN : Covariance(x, y) / denominator;
    }

    private sealed class WindowedInstance(int window, int minimumObservations, Func<RollingWindowStatistics, double, double?> compute)
        : IStatefulStrategyFunctionInstance
    {
        private readonly RollingWindowStatistics _values = new(Math.Max(2, window));

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } value)
                return null;

            if (window == 1)
            {
                // A one-day window holds only today, which the two-slot buffer cannot express.
                _values.Clear();
            }

            _values.Add(value);
            if (_values.Count < minimumObservations)
                return null;
            return compute(_values, value) is { } result && double.IsFinite(result) ? result : null;
        }

        public void Reset() => _values.Clear();
    }

    private sealed class LaggedInstance(int periods, Func<double, double, double> combine) : IStatefulStrategyFunctionInstance
    {
        private readonly Queue<double> _values = new();

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } value)
                return null;

            _values.Enqueue(value);
            if (_values.Count <= periods)
                return null;
            var result = combine(value, _values.Dequeue());
            return double.IsFinite(result) ? result : null;
        }

        public void Reset() => _values.Clear();
    }

    private sealed class PairedInstance(int window, int minimumObservations, Func<double[], double[], double> compute)
        : IStatefulStrategyFunctionInstance
    {
        private readonly Queue<(double First, double Second)> _pairs = new();

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } first || inputs[1] is not { } second)
                return null;

            _pairs.Enqueue((first, second));
            while (_pairs.Count > window)
                _pairs.Dequeue();
            if (_pairs.Count < minimumObservations)
                return null;

            var result = compute([.. _pairs.Select(pair => pair.First)], [.. _pairs.Select(pair => pair.Second)]);
            return double.IsFinite(result) ? result : null;
        }

        public void Reset() => _pairs.Clear();
    }

    private sealed class EmaInstance(int window, int minimumObservations) : IStatefulStrategyFunctionInstance
    {
        private readonly double _alpha = 2d / (window + 1d);
        private double _value;
        private int _count;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } value)
                return null;

            _value = _count == 0 ? value : _alpha * value + (1d - _alpha) * _value;
            _count++;
            return _count >= minimumObservations ? _value : null;
        }

        public void Reset() => _count = 0;
    }

    private sealed class RsiInstance(int window) : IStatefulStrategyFunctionInstance
    {
        private double? _previous;
        private double _averageGain;
        private double _averageLoss;
        private int _changes;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } value)
                return null;

            if (_previous is { } previous)
            {
                var gain = Math.Max(0d, value - previous);
                var loss = Math.Max(0d, previous - value);
                _changes++;
                if (_changes <= window)
                {
                    _averageGain += gain / window;
                    _averageLoss += loss / window;
                }
                else
                {
                    _averageGain = (_averageGain * (window - 1) + gain) / window;
                    _averageLoss = (_averageLoss * (window - 1) + loss) / window;
                }
            }

            _previous = value;
            if (_changes < window)
                return null;
            if (_averageLoss == 0d)
                return _averageGain == 0d ? 50d : 100d;
            return 100d - 100d / (1d + _averageGain / _averageLoss);
        }

        public void Reset()
        {
            _previous = null;
            _averageGain = 0d;
            _averageLoss = 0d;
            _changes = 0;
        }
    }

    private sealed class AtrInstance(int window) : IStatefulStrategyFunctionInstance
    {
        private double? _previousClose;
        private double _average;
        private int _count;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } high || inputs[1] is not { } low || inputs[2] is not { } close)
                return null;

            var range = high - low;
            if (_previousClose is { } previous)
                range = Math.Max(range, Math.Max(Math.Abs(high - previous), Math.Abs(low - previous)));
            _previousClose = close;

            _count++;
            _average = _count <= window ? _average + (range - _average) / _count : (_average * (window - 1) + range) / window;
            return _count >= window ? _average : null;
        }

        public void Reset()
        {
            _previousClose = null;
            _average = 0d;
            _count = 0;
        }
    }

    private sealed class CrossInstance(bool above) : IStatefulStrategyFunctionInstance
    {
        private double? _previousDifference;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is not { } value || inputs[1] is not { } level)
            {
                _previousDifference = null;
                return null;
            }

            var difference = value - level;
            var previous = _previousDifference;
            _previousDifference = difference;
            if (previous is not { } before)
                return null;
            return above ? (before <= 0d && difference > 0d ? 1d : 0d) : (before >= 0d && difference < 0d ? 1d : 0d);
        }

        public void Reset() => _previousDifference = null;
    }

    private sealed class DaysSinceInstance : IStatefulStrategyFunctionInstance
    {
        private int? _days;

        public double? Advance(ReadOnlySpan<double?> inputs)
        {
            if (inputs[0] is { } condition && condition != 0d)
                _days = 0;
            else if (_days is not null)
                _days++;
            return _days;
        }

        public void Reset() => _days = null;
    }
}
