using System.Globalization;
using Meridian.Backtesting.Sdk.Strategies.PreferredRotation;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// The expression language of a <see cref="StrategyDefinition"/>, compiled once and evaluated
/// each trading day.
/// </summary>
/// <remarks>
/// <para><b>Grammar.</b> Numbers; <c>+ - * /</c>; <c>&lt; &lt;= &gt; &gt;= == !=</c>;
/// <c>&amp;&amp; || !</c>; parentheses; identifiers; function calls. Names are case-insensitive.</para>
/// <para><b>Identifiers.</b> A parameter name; a series name; <c>Alias.field</c> for an
/// instrument, where field is <c>close</c>, <c>open</c>, <c>high</c>, <c>low</c>, <c>volume</c>,
/// <c>dollar_volume</c>, <c>traded</c> (1 when it printed volume today), <c>stale_days</c>,
/// <c>position</c> (shares held), <c>position_value</c>, or one of the instrument's constants;
/// <c>portfolio_value</c> and <c>cash</c>; and, in exit conditions only, <c>holding_days</c> and
/// <c>trade_return</c>.</para>
/// <para><b>Functions.</b> <c>abs(x)</c>, <c>sqrt(x)</c>, <c>log(x)</c>, <c>exp(x)</c>,
/// <c>min(a, b, ...)</c>, <c>max(a, b, ...)</c>, <c>if(cond, a, b)</c>, <c>coalesce(a, b)</c>,
/// <c>is_null(x)</c>. Rolling, in series only, over the last <c>n</c> trading days including
/// today: <c>mean(x, n)</c>, <c>stdev(x, n)</c>, <c>zscore(x, n)</c>, <c>median(x, n)</c>,
/// <c>sum(x, n)</c>, <c>highest(x, n)</c>, <c>lowest(x, n)</c>, <c>count(x, n)</c>, and
/// <c>lag(x, k)</c>. Each takes an optional third argument, the observations required before it
/// reports a value. Window lengths must be numbers or parameters.</para>
/// <para><b>Missing values.</b> A value that cannot be computed (no price yet, a stale price, a
/// window still filling, division by zero) is missing, and anything computed from it is
/// missing. A missing condition never triggers an entry or an exit and never satisfies a
/// filter. A day whose input is missing adds nothing to a rolling window.</para>
/// <para>Conditions are numbers: zero is false and anything else is true.</para>
/// </remarks>
public sealed class StrategyExpression
{
    private readonly Node _root;

    private StrategyExpression(string text, Node root)
    {
        Text = text;
        _root = root;
    }

    /// <summary>The source text.</summary>
    public string Text { get; }

    internal double? Evaluate(EvaluationState state) => _root.Evaluate(state);

    internal bool IsTrue(EvaluationState state) => _root.Evaluate(state) is { } value && value != 0d;

    /// <summary>Compiles <paramref name="text"/> against <paramref name="scope"/>.</summary>
    /// <exception cref="StrategyDefinitionException">The text is not a valid expression in that scope.</exception>
    internal static StrategyExpression Compile(string text, ExpressionScope scope, string owner)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new StrategyDefinitionException($"{owner}: the expression is empty.");

        try
        {
            var parser = new Parser(text, scope);
            return new StrategyExpression(text, parser.ParseAll());
        }
        catch (FormatException ex)
        {
            throw new StrategyDefinitionException($"{owner}: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ //
    //  Nodes                                                               //
    // ------------------------------------------------------------------ //

    internal abstract class Node
    {
        public abstract double? Evaluate(EvaluationState state);
    }

    private sealed class Constant(double value) : Node
    {
        public double Value { get; } = value;

        public override double? Evaluate(EvaluationState state) => Value;
    }

    private sealed class Lookup(Func<EvaluationState, double?> read) : Node
    {
        public override double? Evaluate(EvaluationState state) => read(state);
    }

    private sealed class Unary(char op, Node operand) : Node
    {
        public override double? Evaluate(EvaluationState state)
        {
            if (operand.Evaluate(state) is not { } value)
                return null;
            return op == '-' ? -value : value == 0d ? 1d : 0d;
        }
    }

    private sealed class Binary(string op, Node left, Node right) : Node
    {
        public override double? Evaluate(EvaluationState state)
        {
            var a = left.Evaluate(state);
            if (op is "&&" or "||")
            {
                // Three-valued logic: a known false decides "and", a known true decides "or".
                var b = right.Evaluate(state);
                var decisive = op == "&&" ? 0d : 1d;
                bool? aTruth = a is { } av ? av != 0d : null;
                bool? bTruth = b is { } bv ? bv != 0d : null;
                var decisiveTruth = op == "||";
                if (aTruth == decisiveTruth || bTruth == decisiveTruth)
                    return decisive;
                if (aTruth is null || bTruth is null)
                    return null;
                return 1d - decisive;
            }

            if (a is not { } x || right.Evaluate(state) is not { } y)
                return null;

            var result = op switch
            {
                "+" => x + y,
                "-" => x - y,
                "*" => x * y,
                "/" => y == 0d ? double.NaN : x / y,
                "<" => x < y ? 1d : 0d,
                "<=" => x <= y ? 1d : 0d,
                ">" => x > y ? 1d : 0d,
                ">=" => x >= y ? 1d : 0d,
                "==" => x == y ? 1d : 0d,
                "!=" => x != y ? 1d : 0d,
                _ => double.NaN
            };
            return double.IsFinite(result) ? result : null;
        }
    }

    private sealed class Call(string name, Node[] arguments) : Node
    {
        public override double? Evaluate(EvaluationState state)
        {
            switch (name)
            {
                case "is_null":
                    return arguments[0].Evaluate(state) is null ? 1d : 0d;
                case "coalesce":
                    return arguments[0].Evaluate(state) ?? arguments[1].Evaluate(state);
                case "if":
                    return arguments[0].Evaluate(state) is not { } condition
                        ? null
                        : (condition != 0d ? arguments[1] : arguments[2]).Evaluate(state);
            }

            var values = new double[arguments.Length];
            for (var i = 0; i < arguments.Length; i++)
            {
                if (arguments[i].Evaluate(state) is not { } value)
                    return null;
                values[i] = value;
            }

            var result = name switch
            {
                "abs" => Math.Abs(values[0]),
                "sqrt" => Math.Sqrt(values[0]),
                "log" => Math.Log(values[0]),
                "exp" => Math.Exp(values[0]),
                "min" => values.Min(),
                "max" => values.Max(),
                _ => double.NaN
            };
            return double.IsFinite(result) ? result : null;
        }
    }

    /// <summary>
    /// A rolling function. It is advanced exactly once per trading day by the strategy, in
    /// declaration order, and reports that day's cached value whenever it is read, so its
    /// window cannot be skipped or double-counted by how the surrounding expression evaluates.
    /// </summary>
    internal sealed class Rolling(string name, Node input, int window, int minimumObservations) : Node
    {
        private readonly RollingWindowStatistics _values = new(Math.Max(2, name == "lag" ? window + 1 : window));
        private double? _current;

        public void Advance(EvaluationState state)
        {
            if (input.Evaluate(state) is not { } value)
            {
                _current = null;
                return;
            }

            _values.Add(value);
            _current = _values.Count < minimumObservations ? null : Compute(value);
        }

        public void Reset()
        {
            _values.Clear();
            _current = null;
        }

        public override double? Evaluate(EvaluationState state) => _current;

        private double? Compute(double latest)
        {
            switch (name)
            {
                case "count":
                    return _values.Count;
                case "mean":
                    return _values.Mean;
                case "stdev":
                    return _values.SampleStandardDeviation;
                case "zscore":
                    return _values.ZScore(latest);
                case "sum":
                    return _values.Values.Sum();
                case "highest":
                    return _values.Values.Max();
                case "lowest":
                    return _values.Values.Min();
                case "lag":
                    return _values.Count > window ? _values.Values.ElementAt(_values.Count - 1 - window) : null;
                default:
                    var sorted = _values.Values.Order().ToArray();
                    var middle = sorted.Length / 2;
                    return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2d;
            }
        }
    }

    // ------------------------------------------------------------------ //
    //  Parser                                                              //
    // ------------------------------------------------------------------ //

    private static readonly Dictionary<string, (int Min, int Max)> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["abs"] = (1, 1),
        ["sqrt"] = (1, 1),
        ["log"] = (1, 1),
        ["exp"] = (1, 1),
        ["min"] = (2, int.MaxValue),
        ["max"] = (2, int.MaxValue),
        ["if"] = (3, 3),
        ["coalesce"] = (2, 2),
        ["is_null"] = (1, 1)
    };

    private static readonly HashSet<string> RollingFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mean", "stdev", "zscore", "median", "sum", "highest", "lowest", "count", "lag"
    };

    private sealed class Parser(string text, ExpressionScope scope)
    {
        private int _position;

        public Node ParseAll()
        {
            var node = ParseOr();
            SkipSpaces();
            if (_position < text.Length)
                throw Error($"unexpected '{text[_position]}'");
            return node;
        }

        private Node ParseOr()
        {
            var left = ParseAnd();
            while (TryTake("||"))
                left = new Binary("||", left, ParseAnd());
            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseComparison();
            while (TryTake("&&"))
                left = new Binary("&&", left, ParseComparison());
            return left;
        }

        private Node ParseComparison()
        {
            var left = ParseSum();
            foreach (var op in new[] { "<=", ">=", "==", "!=", "<", ">" })
            {
                if (TryTake(op))
                    return new Binary(op, left, ParseSum());
            }

            return left;
        }

        private Node ParseSum()
        {
            var left = ParseProduct();
            while (true)
            {
                if (TryTake("+"))
                    left = new Binary("+", left, ParseProduct());
                else if (TryTake("-"))
                    left = new Binary("-", left, ParseProduct());
                else
                    return left;
            }
        }

        private Node ParseProduct()
        {
            var left = ParseUnary();
            while (true)
            {
                if (TryTake("*"))
                    left = new Binary("*", left, ParseUnary());
                else if (TryTake("/"))
                    left = new Binary("/", left, ParseUnary());
                else
                    return left;
            }
        }

        private Node ParseUnary()
        {
            if (TryTake("-"))
                return new Unary('-', ParseUnary());
            SkipSpaces();
            if (_position < text.Length && text[_position] == '!' && !Peek("!="))
            {
                _position++;
                return new Unary('!', ParseUnary());
            }

            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            SkipSpaces();
            if (_position >= text.Length)
                throw Error("the expression ends unexpectedly");

            var c = text[_position];
            if (c == '(')
            {
                _position++;
                var inner = ParseOr();
                Expect(')');
                return inner;
            }

            if (char.IsAsciiDigit(c) || c == '.')
                return new Constant(ReadNumber());

            if (char.IsAsciiLetter(c) || c == '_')
            {
                var name = ReadIdentifier();
                SkipSpaces();
                if (_position < text.Length && text[_position] == '(')
                    return ParseCall(name);
                return Resolve(name);
            }

            throw Error($"unexpected '{c}'");
        }

        private Node ParseCall(string name)
        {
            _position++; // (
            var arguments = new List<Node>();
            SkipSpaces();
            if (_position < text.Length && text[_position] == ')')
            {
                _position++;
            }
            else
            {
                do
                {
                    arguments.Add(ParseOr());
                }
                while (TryTake(","));
                Expect(')');
            }

            if (RollingFunctions.Contains(name))
                return BuildRolling(name.ToLowerInvariant(), arguments);

            if (!Functions.TryGetValue(name, out var arity))
                throw Error($"unknown function '{name}'");
            if (arguments.Count < arity.Min || arguments.Count > arity.Max)
                throw Error($"'{name}' takes {DescribeArity(arity)} argument(s), not {arguments.Count}");
            return new Call(name.ToLowerInvariant(), [.. arguments]);
        }

        private Rolling BuildRolling(string name, List<Node> arguments)
        {
            if (!scope.AllowRolling)
            {
                throw Error(
                    $"rolling function '{name}' can only be used in a series; define a series and refer to it by name");
            }

            if (arguments.Count is < 2 or > 3)
                throw Error($"'{name}' takes a value, a window, and an optional minimum observation count");

            var window = ConstantInteger(arguments[1], name, "window");
            var floor = name == "lag" ? 1 : name is "stdev" or "zscore" ? 2 : 1;
            if (window < floor)
                throw Error($"the window of '{name}' must be at least {floor}");

            var defaultMinimum = name is "stdev" or "zscore" ? 2 : 1;
            var minimum = arguments.Count == 3 ? ConstantInteger(arguments[2], name, "minimum observation count") : defaultMinimum;
            if (minimum < defaultMinimum || (name != "lag" && minimum > window))
                throw Error($"the minimum observation count of '{name}' must be between {defaultMinimum} and its window");

            var node = new Rolling(name, arguments[0], window, minimum);
            scope.RollingNodes.Add(node);
            return node;
        }

        private int ConstantInteger(Node node, string function, string what)
        {
            if (node is Constant { Value: var value } && value == Math.Floor(value) && value is >= 0 and <= 100_000)
                return (int)value;
            throw Error($"the {what} of '{function}' must be a whole number or a parameter holding one");
        }

        private Node Resolve(string name)
        {
            var dot = name.IndexOf('.');
            if (dot > 0)
            {
                var alias = name[..dot];
                var field = name[(dot + 1)..];
                if (!scope.Instruments.TryGetValue(alias, out var index))
                    throw Error($"unknown instrument '{alias}' in '{name}'");
                if (scope.InstrumentConstants[index].TryGetValue(field, out var constant))
                    return new Constant(constant);
                var read = InstrumentState.Reader(field)
                    ?? throw Error($"unknown field '{field}' in '{name}'");
                return new Lookup(state => read(state, index));
            }

            if (scope.Parameters.TryGetValue(name, out var parameter))
                return new Constant(parameter);
            if (scope.Series.TryGetValue(name, out var series))
                return new Lookup(state => state.Series[series]);

            switch (name.ToLowerInvariant())
            {
                case "portfolio_value":
                    return new Lookup(state => state.Context is null ? null : (double)state.Context.PortfolioValue);
                case "cash":
                    return new Lookup(state => state.Context is null ? null : (double)state.Context.Cash);
                case "holding_days" or "trade_return":
                    if (!scope.AllowTradeVariables)
                        throw Error($"'{name}' is only available in exit conditions");
                    return name.Equals("holding_days", StringComparison.OrdinalIgnoreCase)
                        ? new Lookup(state => state.HoldingDays)
                        : new Lookup(state => state.TradeReturn);
                case "true":
                    return new Constant(1d);
                case "false":
                    return new Constant(0d);
            }

            throw Error(
                scope.DeclaredLater.Contains(name)
                    ? $"series '{name}' is used before it is defined; series are evaluated in the order declared"
                    : $"unknown name '{name}'");
        }

        private double ReadNumber()
        {
            var start = _position;
            while (_position < text.Length && (char.IsAsciiDigit(text[_position]) || text[_position] == '.'))
                _position++;
            if (_position < text.Length && text[_position] is 'e' or 'E')
            {
                _position++;
                if (_position < text.Length && text[_position] is '+' or '-')
                    _position++;
                while (_position < text.Length && char.IsAsciiDigit(text[_position]))
                    _position++;
            }

            var token = text[start.._position];
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                throw Error($"'{token}' is not a number");
            return value;
        }

        private string ReadIdentifier()
        {
            var start = _position;
            while (_position < text.Length &&
                   (char.IsAsciiLetterOrDigit(text[_position]) || text[_position] is '_' or '.'))
            {
                _position++;
            }

            return text[start.._position];
        }

        private bool Peek(string token) =>
            string.CompareOrdinal(text, _position, token, 0, token.Length) == 0;

        private bool TryTake(string token)
        {
            SkipSpaces();
            if (!Peek(token))
                return false;
            _position += token.Length;
            return true;
        }

        private void Expect(char c)
        {
            SkipSpaces();
            if (_position >= text.Length || text[_position] != c)
                throw Error($"expected '{c}'");
            _position++;
        }

        private void SkipSpaces()
        {
            while (_position < text.Length && char.IsWhiteSpace(text[_position]))
                _position++;
        }

        private static string DescribeArity((int Min, int Max) arity) =>
            arity.Max == int.MaxValue ? $"at least {arity.Min}" : arity.Min == arity.Max ? $"{arity.Min}" : $"{arity.Min} to {arity.Max}";

        private FormatException Error(string message) =>
            new($"{message} at position {_position + 1} in \"{text}\".");
    }
}

/// <summary>Names an expression may refer to, and where rolling functions it declares are collected.</summary>
internal sealed class ExpressionScope
{
    public required IReadOnlyDictionary<string, double> Parameters { get; init; }
    public required IReadOnlyDictionary<string, int> Instruments { get; init; }
    public required IReadOnlyList<IReadOnlyDictionary<string, double>> InstrumentConstants { get; init; }
    public required IReadOnlyDictionary<string, int> Series { get; init; }
    public IReadOnlySet<string> DeclaredLater { get; init; } = new HashSet<string>();
    public bool AllowRolling { get; init; }
    public bool AllowTradeVariables { get; init; }
    public List<StrategyExpression.Rolling> RollingNodes { get; } = [];
}

/// <summary>Everything an expression can read on one trading day.</summary>
internal sealed class EvaluationState
{
    public required InstrumentState[] Instruments { get; init; }
    public required double?[] Series { get; init; }
    public IBacktestContext? Context { get; set; }
    public double? HoldingDays { get; set; }
    public double? TradeReturn { get; set; }
}

/// <summary>Per-instrument market state, rolled forward once per trading day.</summary>
internal sealed class InstrumentState(string symbol, int maxStaleDays)
{
    public string Symbol { get; } = symbol;
    public HistoricalBar? PendingBar { get; set; }
    public DateOnly PendingBarDate { get; set; }
    public HistoricalBar? LastBar { get; private set; }
    public bool PrintedToday { get; private set; }
    public int StaleDays { get; private set; }

    /// <summary>True when the last bar is too old to stand in for a current price.</summary>
    public bool IsStale => LastBar is not null && StaleDays > maxStaleDays;

    /// <summary>Last close while it is still usable as a current price.</summary>
    public decimal? Close => LastBar is null || IsStale ? null : LastBar.Close;

    public void CloseDay(bool printed)
    {
        PrintedToday = printed;
        if (printed)
        {
            LastBar = PendingBar;
            StaleDays = 0;
        }
        else if (LastBar is not null)
        {
            StaleDays++;
        }
    }

    public long HeldQuantity(IBacktestContext? context)
    {
        if (context is null)
            return 0L;
        foreach (var (key, position) in context.Positions)
        {
            if (key.Equals(Symbol, StringComparison.OrdinalIgnoreCase))
                return Math.Max(0L, position.Quantity);
        }

        return 0L;
    }

    /// <summary>Returns the reader for a built-in field, or <c>null</c> when the field is unknown.</summary>
    public static Func<EvaluationState, int, double?>? Reader(string field) => field.ToLowerInvariant() switch
    {
        "close" => (s, i) => Price(s.Instruments[i], bar => bar.Close),
        "open" => (s, i) => Price(s.Instruments[i], bar => bar.Open),
        "high" => (s, i) => Price(s.Instruments[i], bar => bar.High),
        "low" => (s, i) => Price(s.Instruments[i], bar => bar.Low),
        // Volume is never carried forward: a day without a print traded nothing.
        "volume" => (s, i) => s.Instruments[i] is { LastBar: not null } x ? (x.PrintedToday ? x.LastBar.Volume : 0d) : null,
        "dollar_volume" => (s, i) => s.Instruments[i] is { LastBar: not null } x
            ? (x.PrintedToday ? (double)(x.LastBar.Close * x.LastBar.Volume) : 0d)
            : null,
        "traded" => (s, i) => s.Instruments[i] is { PrintedToday: true, LastBar.Volume: > 0 } ? 1d : 0d,
        "stale_days" => (s, i) => s.Instruments[i].LastBar is null ? null : s.Instruments[i].StaleDays,
        "position" => (s, i) => s.Instruments[i].HeldQuantity(s.Context),
        "position_value" => (s, i) => s.Instruments[i].Close is { } close
            ? (double)(s.Instruments[i].HeldQuantity(s.Context) * close)
            : null,
        _ => null
    };

    private static double? Price(InstrumentState instrument, Func<HistoricalBar, decimal> select) =>
        instrument.LastBar is null || instrument.IsStale ? null : (double)select(instrument.LastBar);
}
