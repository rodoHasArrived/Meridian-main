using System.Globalization;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// The expression language of a <see cref="StrategyDefinition"/>, compiled once and evaluated
/// each trading day.
/// </summary>
/// <remarks>
/// <para><b>Grammar.</b> Numbers; <c>+ - * /</c>; <c>&lt; &lt;= &gt; &gt;= == !=</c>;
/// <c>&amp;&amp; || !</c>; parentheses; identifiers; function calls. Names are case-insensitive.</para>
/// <para><b>Identifiers.</b> A parameter name; a series name; <c>Alias.name</c> for an
/// instrument constant or instrument field; a variable such as <c>portfolio_value</c>; and
/// <c>true</c> / <c>false</c>.</para>
/// <para><b>Functions.</b> <c>if(cond, a, b)</c>, <c>coalesce(a, b)</c>, and <c>is_null(x)</c>
/// are part of the grammar. Every other function, field, and variable comes from the
/// <see cref="StrategyExtensions"/> the definition is compiled against;
/// <see cref="StrategyBuilderCatalog"/> lists them. Functions that remember earlier days
/// (rolling statistics, indicators) are only allowed in series.</para>
/// <para><b>Missing values.</b> A value that cannot be computed (no price yet, a stale price, a
/// window still filling, division by zero) is missing, and anything computed from it is
/// missing. A missing condition never triggers an entry or an exit and never satisfies a
/// filter.</para>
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

    internal double? Evaluate(StrategyEvaluationContext context) => _root.Evaluate(context);

    internal bool IsTrue(StrategyEvaluationContext context) => _root.Evaluate(context) is { } value && value != 0d;

    /// <summary>
    /// Compiles <paramref name="text"/> in <paramref name="scope"/>. On failure it records one
    /// error at <paramref name="path"/> and returns <c>null</c>.
    /// </summary>
    internal static StrategyExpression? TryCompile(
        string? text, ExpressionScope scope, string path, List<StrategyDefinitionDiagnostic> diagnostics)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            diagnostics.Add(new(StrategyDiagnosticSeverity.Error, path, "The expression is empty."));
            return null;
        }

        try
        {
            var expression = new StrategyExpression(text, new Parser(text, scope).ParseAll());
            foreach (var note in scope.Notes.Distinct(StringComparer.Ordinal))
                diagnostics.Add(new(StrategyDiagnosticSeverity.Warning, path, note));
            return expression;
        }
        catch (FormatException ex)
        {
            diagnostics.Add(new(StrategyDiagnosticSeverity.Error, path, ex.Message));
            return null;
        }
    }

    // ------------------------------------------------------------------ //
    //  Nodes                                                               //
    // ------------------------------------------------------------------ //

    internal abstract class Node
    {
        public abstract double? Evaluate(StrategyEvaluationContext context);
    }

    private sealed class Constant(double value, Action? onFirstUse = null) : Node
    {
        public double Value { get; } = value;

        private Action? _onFirstUse = onFirstUse;

        public Constant Negated() => new(-Value, _onFirstUse);
        public Action? OnFirstUse => _onFirstUse;

        public override double? Evaluate(StrategyEvaluationContext context)
        {
            if (_onFirstUse is { } observe)
            {
                observe();
                _onFirstUse = null;
            }
            return Value;
        }
    }

    private sealed class Lookup(Func<StrategyEvaluationContext, double?> read) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context) =>
            read(context) is { } value && double.IsFinite(value) ? value : null;
    }

    private sealed class Unary(char op, Node operand) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context)
        {
            if (operand.Evaluate(context) is not { } value)
                return null;
            return op == '-' ? -value : value == 0d ? 1d : 0d;
        }
    }

    private sealed class Logical(bool isAnd, Node left, Node right) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context)
        {
            // Three-valued logic: a known false decides "and", a known true decides "or",
            // whatever the other side is.
            bool? a = left.Evaluate(context) is { } x ? x != 0d : null;
            if (a == !isAnd)
                return isAnd ? 0d : 1d;
            bool? b = right.Evaluate(context) is { } y ? y != 0d : null;
            if (b == !isAnd)
                return isAnd ? 0d : 1d;
            if (a is null || b is null)
                return null;
            return isAnd ? 1d : 0d;
        }
    }

    private sealed class Binary(string op, Node left, Node right) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context)
        {
            if (left.Evaluate(context) is not { } x || right.Evaluate(context) is not { } y)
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
                _ => x != y ? 1d : 0d
            };
            return double.IsFinite(result) ? result : null;
        }
    }

    private sealed class Intrinsic(string name, Node[] arguments) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context) => name switch
        {
            "is_null" => arguments[0].Evaluate(context) is null ? 1d : 0d,
            "coalesce" => arguments[0].Evaluate(context) ?? arguments[1].Evaluate(context),
            _ => arguments[0].Evaluate(context) is not { } condition
                ? null
                : (condition != 0d ? arguments[1] : arguments[2]).Evaluate(context)
        };
    }

    private sealed class ScalarCall(ScalarStrategyFunction function, Node[] arguments) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context)
        {
            var values = new double[arguments.Length];
            for (var i = 0; i < arguments.Length; i++)
            {
                if (arguments[i].Evaluate(context) is not { } value)
                    return null;
                values[i] = value;
            }

            return function.Invoke(values);
        }
    }

    private sealed class CrossSectionCall(CrossSectionalStrategyFunction function, Node[] arguments) : Node
    {
        public override double? Evaluate(StrategyEvaluationContext context)
        {
            var values = new double?[arguments.Length];
            for (var i = 0; i < arguments.Length; i++)
                values[i] = arguments[i].Evaluate(context);
            return function.Invoke(values);
        }
    }

    /// <summary>
    /// One use of a stateful function. The strategy advances it exactly once per trading day, in
    /// declaration order, and it reports that day's cached value whenever it is read, so how the
    /// surrounding expression evaluates cannot skip or double-count a day.
    /// </summary>
    internal sealed class StatefulCall(IStatefulStrategyFunctionInstance instance, Node[] inputs, Action? onFirstAdvance) : Node
    {
        private readonly double?[] _buffer = new double?[inputs.Length];
        private double? _current;
        private Action? _onFirstAdvance = onFirstAdvance;

        public void Advance(StrategyEvaluationContext context)
        {
            if (_onFirstAdvance is { } observe)
            {
                observe();
                _onFirstAdvance = null;
            }
            for (var i = 0; i < inputs.Length; i++)
                _buffer[i] = inputs[i].Evaluate(context);
            _current = instance.Advance(_buffer) is { } value && double.IsFinite(value) ? value : null;
        }

        public void Reset()
        {
            instance.Reset();
            _current = null;
        }

        public override double? Evaluate(StrategyEvaluationContext context) => _current;
    }

    // ------------------------------------------------------------------ //
    //  Parser                                                              //
    // ------------------------------------------------------------------ //

    private static readonly Dictionary<string, int> Intrinsics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["if"] = 3,
        ["coalesce"] = 2,
        ["is_null"] = 1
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
                left = new Logical(isAnd: false, left, ParseAnd());
            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseComparison();
            while (TryTake("&&"))
                left = new Logical(isAnd: true, left, ParseComparison());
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
            {
                var operand = ParseUnary();
                return operand is Constant constant ? constant.Negated() : new Unary('-', operand);
            }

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

            if (Intrinsics.TryGetValue(name, out var arity))
            {
                if (arguments.Count != arity)
                    throw Error($"'{name}' takes {arity} argument(s), not {arguments.Count}");
                return new Intrinsic(name.ToLowerInvariant(), [.. arguments]);
            }

            if (!scope.Extensions.TryGetFunction(name, out var function))
                throw Error($"unknown function '{name}'");

            // Over a group it was expanded to one argument per member, so any number is allowed here.
            if (function is CrossSectionalStrategyFunction crossSection)
            {
                return arguments.Count >= (crossSection.ComparesOne ? 2 : 1)
                    ? new CrossSectionCall(crossSection, [.. arguments])
                    : throw Error($"'{function.Signature}' was given {arguments.Count} argument(s)");
            }

            var required = function.Parameters.Count(parameter => !parameter.Optional);
            var maximum = function.Variadic ? int.MaxValue : function.Parameters.Count;
            if (arguments.Count < required || arguments.Count > maximum)
                throw Error($"'{function.Signature}' was given {arguments.Count} argument(s)");

            return function switch
            {
                ScalarStrategyFunction scalar => new ScalarCall(scalar, [.. arguments]),
                StatefulStrategyFunction stateful => BuildStateful(stateful, arguments),
                _ => throw Error($"function '{name}' is of a kind this engine cannot call")
            };
        }

        private StatefulCall BuildStateful(StatefulStrategyFunction function, List<Node> arguments)
        {
            if (!scope.AllowStateful)
            {
                throw Error(
                    $"'{function.Name}' remembers earlier days, so it can only be used in a series; define a series and refer to it by name");
            }

            var valueCount = function.ValueArgumentCount;
            var constants = new double?[function.Parameters.Count - valueCount];
            Action? parameterUse = null;
            for (var i = valueCount; i < function.Parameters.Count; i++)
            {
                if (i >= arguments.Count)
                    continue;
                if (arguments[i] is not Constant constant)
                {
                    throw Error(
                        $"the {function.Parameters[i].Name} of '{function.Name}' must be a number or a parameter, not a value that changes day to day");
                }

                constants[i - valueCount] = constant.Value;
                parameterUse += constant.OnFirstUse;
            }

            IStatefulStrategyFunctionInstance instance;
            try
            {
                instance = function.Create(constants);
            }
            catch (ArgumentException ex)
            {
                throw Error($"'{function.Name}': {ex.Message}");
            }

            var node = new StatefulCall(instance, [.. arguments.Take(valueCount)], parameterUse);
            scope.StatefulCalls.Add(node);
            return node;
        }

        private Node Resolve(string name)
        {
            var dot = name.IndexOf('.');
            if (dot > 0)
            {
                var alias = name[..dot];
                var fieldName = name[(dot + 1)..];
                if (!scope.Instruments.TryGetValue(alias, out var index))
                    throw Error($"unknown instrument '{alias}' in '{name}'");
                if (scope.InstrumentConstants[index].TryGetValue(fieldName, out var constant))
                    return new Constant(constant);

                var reference = scope.References[index];
                if (reference.Constants.TryGetValue(fieldName, out var recorded))
                {
                    var reads = scope.EvaluatedReferenceConstants;
                    return new Constant(recorded, () => reads.Add(name));
                }
                if (fieldName.StartsWith("days_to_", StringComparison.OrdinalIgnoreCase)
                    && reference.Dates.TryGetValue(fieldName["days_to_".Length..], out var date))
                {
                    var dayNumber = date.DayNumber;
                    return new Lookup(context => dayNumber - context.Date.DayNumber);
                }

                if (!scope.Extensions.TryGetField(fieldName, out var field))
                {
                    if (!StrategyReferenceData.WellKnownNames.Any(known => known.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase)))
                        throw Error($"unknown field '{fieldName}' in '{name}'");

                    // A recognised reference name with nothing on record is a gap in the data, not
                    // a mistake in the definition: it reads as missing, and the author is told.
                    scope.Notes.Add(
                        $"'{name}' comes from reference data and nothing is on record for instrument '{alias}', so it is missing; record it in the Security Master or add '{fieldName}' to the instrument's constants.");
                    return new Lookup(static _ => null);
                }

                var read = field.Read;
                return new Lookup(context => read(context.InstrumentArray[index], context));
            }

            if (scope.Parameters.TryGetValue(name, out var parameter))
            {
                scope.UsedParameters.Add(name);
                return new Constant(parameter);
            }

            if (scope.Series.TryGetValue(name, out var series))
                return new Lookup(context => context.SeriesValues[series]);

            if (scope.Extensions.TryGetVariable(name, out var variable))
            {
                if (variable.Scope == StrategyVariableScope.ExitConditions && !scope.AllowTradeVariables)
                    throw Error($"'{name}' is only available in exit conditions");
                return new Lookup(variable.Read);
            }

            if (name.Equals("true", StringComparison.OrdinalIgnoreCase))
                return new Constant(1d);
            if (name.Equals("false", StringComparison.OrdinalIgnoreCase))
                return new Constant(0d);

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

        private FormatException Error(string message) =>
            new($"{char.ToUpperInvariant(message[0])}{message[1..]} at position {_position + 1} in \"{text}\".");
    }
}

/// <summary>Names an expression may refer to, and where the stateful calls it makes are collected.</summary>
internal sealed class ExpressionScope
{
    public required StrategyExtensions Extensions { get; init; }
    public required IReadOnlyDictionary<string, double> Parameters { get; init; }
    public required IReadOnlyDictionary<string, int> Instruments { get; init; }
    public required IReadOnlyList<IReadOnlyDictionary<string, double>> InstrumentConstants { get; init; }
    public required IReadOnlyList<StrategyInstrumentReference> References { get; init; }
    public required IReadOnlyDictionary<string, int> Series { get; init; }
    public required IReadOnlySet<string> DeclaredLater { get; init; }
    public required HashSet<string> EvaluatedReferenceConstants { get; init; }
    public required HashSet<string> UsedParameters { get; init; }
    public bool AllowStateful { get; init; }
    public bool AllowTradeVariables { get; init; }
    public List<StrategyExpression.StatefulCall> StatefulCalls { get; } = [];

    /// <summary>Things worth telling the author about an expression that nevertheless compiled.</summary>
    public List<string> Notes { get; } = [];
}
