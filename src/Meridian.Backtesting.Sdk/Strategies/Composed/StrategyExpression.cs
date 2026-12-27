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
/// <para><b>Semantics versions.</b> The rules above are <c>builder-v1</c>. A definition that
/// declares <c>aligned-v2</c> (see <see cref="StrategyExpressionSemantics"/>) is compiled into a
/// separate set of nodes that evaluate in decimal, type conditions and numbers apart, and read
/// <c>&amp;&amp;</c> / <c>||</c> left to right as the Strategy Designer does; the
/// <c>builder-v1</c> nodes are untouched by it.</para>
/// </remarks>
public sealed class StrategyExpression
{
    private readonly Node _root;

    private StrategyExpression(string text, Node root, StrategyExpressionSemantics semantics, IReadOnlyList<string> missingLeftOfOr)
    {
        Text = text;
        _root = root;
        Semantics = semantics;
        MissingLeftOfOr = missingLeftOfOr;
    }

    /// <summary>The source text.</summary>
    public string Text { get; }

    /// <summary>The rules this expression was compiled under.</summary>
    internal StrategyExpressionSemantics Semantics { get; }

    /// <summary>
    /// What the expression produces. Only <c>aligned-v2</c> tells conditions from numbers; under
    /// <c>builder-v1</c> every expression is a number.
    /// </summary>
    internal StrategyExpressionKind ResultKind => _root is AlignedNode aligned ? aligned.Kind : StrategyExpressionKind.Number;

    /// <summary>
    /// Under <c>aligned-v2</c>, the source of every left operand of <c>||</c> that can be missing.
    /// When it is missing the whole <c>||</c> is unavailable even if its right side is true, where
    /// <c>builder-v1</c> would have answered true. Empty under <c>builder-v1</c>.
    /// </summary>
    internal IReadOnlyList<string> MissingLeftOfOr { get; }

    internal double? Evaluate(StrategyEvaluationContext context) => _root.Evaluate(context);

    internal bool IsTrue(StrategyEvaluationContext context) => _root.Evaluate(context) is { } value && value != 0d;

    /// <summary>
    /// The expression read as a condition: true, false, or null when it has no value. A strategy
    /// acts only on true (<see cref="IsTrue"/>); null is the unavailable state the Strategy
    /// Designer reports as a fault.
    /// </summary>
    internal bool? EvaluateCondition(StrategyEvaluationContext context) => _root.Evaluate(context) is { } value ? value != 0d : null;

    /// <summary>
    /// Compiles <paramref name="text"/> in <paramref name="scope"/>. On failure it records one
    /// error at <paramref name="path"/> and returns <c>null</c>.
    /// </summary>
    /// <param name="required">
    /// What the expression is used as. Under <c>aligned-v2</c> a condition that is a number, or a
    /// number that is a condition, is an error; <c>builder-v1</c> accepts either.
    /// </param>
    /// <param name="reportPortability">
    /// Whether to warn about builder-only grammar; off for a value the builder filled in itself,
    /// such as the default rebalance gate.
    /// </param>
    internal static StrategyExpression? TryCompile(
        string? text, ExpressionScope scope, string path, List<StrategyDefinitionDiagnostic> diagnostics,
        StrategyExpressionKind? required = null, bool reportPortability = true)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            diagnostics.Add(new(StrategyDiagnosticSeverity.Error, path, "The expression is empty."));
            return null;
        }

        if (scope.Semantics == StrategyExpressionSemantics.AlignedV2 && text.Length > MaxAlignedSourceLength)
        {
            diagnostics.Add(new(StrategyDiagnosticSeverity.Error, path,
                $"The expression is {text.Length} characters; under aligned-v2 semantics the limit is {MaxAlignedSourceLength}, as in the Strategy Designer."));
            return null;
        }

        try
        {
            var parser = new Parser(text, scope);
            var root = parser.ParseAll();
            var expression = new StrategyExpression(text, root, scope.Semantics, [.. parser.MissingLeftOfOr]);
            if (scope.Semantics == StrategyExpressionSemantics.AlignedV2 && required is { } kind && expression.ResultKind != kind)
            {
                diagnostics.Add(new(StrategyDiagnosticSeverity.Error, path, kind == StrategyExpressionKind.Condition
                    ? $"This is used as a condition, so it must be true or false, but \"{text}\" is a number. Under aligned-v2 semantics a number is not a condition; compare it explicitly, for example \"({text}) != 0\"."
                    : $"This is used as a number, but \"{text}\" is a true/false condition. Under aligned-v2 semantics a condition is not 1 or 0; use if(condition, 1, 0) to turn it into a number."));
                return null;
            }

            foreach (var note in scope.Notes.Distinct(StringComparer.Ordinal))
                diagnostics.Add(new(StrategyDiagnosticSeverity.Warning, path, note));
            if (reportPortability && parser.NotPortable.Count > 0)
            {
                diagnostics.Add(new(StrategyDiagnosticSeverity.Warning, path,
                    $"Not portable to the Strategy Designer: uses {string.Join(", ", parser.NotPortable)}. These are Strategy Builder extensions; the Designer grammar has no exponent literals, true/false, or function calls. This note covers operators and literals only: instrument fields (Alias.field), series, parameters and trade variables are builder names the Designer does not resolve either."));
            }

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
    //  aligned-v2 nodes                                                    //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// An <c>aligned-v2</c> node: a statically typed value computed in decimal. A condition is 1
    /// or 0; null is missing. Its <see cref="Node.Evaluate"/> converts to double only at the
    /// boundary, for the strategy and for functions written over doubles.
    /// </summary>
    private abstract class AlignedNode : Node
    {
        public abstract StrategyExpressionKind Kind { get; }

        public abstract decimal? Value(StrategyEvaluationContext context);

        /// <summary>
        /// Whether the value can ever be missing. Conservative: only a constant, <c>is_null</c>,
        /// and what is built from them alone are known never to be missing.
        /// </summary>
        public abstract bool CanBeMissing { get; }

        public sealed override double? Evaluate(StrategyEvaluationContext context) =>
            Value(context) is { } value ? (double)value : null;

        protected static decimal Truth(bool value) => value ? 1m : 0m;
    }

    private sealed class AlignedConstant(decimal value, StrategyExpressionKind kind, Action? onFirstUse = null) : AlignedNode
    {
        private Action? _onFirstUse = onFirstUse;

        public decimal Constant { get; } = value;

        public override StrategyExpressionKind Kind { get; } = kind;

        public override bool CanBeMissing => false;

        public Action? OnFirstUse => _onFirstUse;

        public AlignedConstant Negated() => new(-Constant, Kind, _onFirstUse);

        public override decimal? Value(StrategyEvaluationContext context)
        {
            if (_onFirstUse is { } observe)
            {
                observe();
                _onFirstUse = null;
            }
            return Constant;
        }
    }

    /// <summary>A value that arrives as a double (a field, a series, a function result), read into decimal.</summary>
    private sealed class AlignedRead(Node inner, StrategyExpressionKind kind) : AlignedNode
    {
        public override StrategyExpressionKind Kind { get; } = kind;

        public override bool CanBeMissing => true;

        public override decimal? Value(StrategyEvaluationContext context) =>
            inner.Evaluate(context) is { } value ? ToDecimal(value) : null;
    }

    private sealed class AlignedUnary(char op, AlignedNode operand) : AlignedNode
    {
        public override StrategyExpressionKind Kind => op == '-' ? StrategyExpressionKind.Number : StrategyExpressionKind.Condition;

        public override bool CanBeMissing => operand.CanBeMissing;

        public override decimal? Value(StrategyEvaluationContext context)
        {
            if (operand.Value(context) is not { } value)
                return null;
            return op == '-' ? -value : Truth(value == 0m);
        }
    }

    /// <summary>
    /// Left to right, as the Strategy Designer short-circuits: a missing left operand makes the
    /// result missing even when the right one would have decided it.
    /// </summary>
    private sealed class AlignedLogical(bool isAnd, AlignedNode left, AlignedNode right) : AlignedNode
    {
        public override StrategyExpressionKind Kind => StrategyExpressionKind.Condition;

        public override bool CanBeMissing => left.CanBeMissing || right.CanBeMissing;

        public override decimal? Value(StrategyEvaluationContext context)
        {
            if (left.Value(context) is not { } a)
                return null;
            if (isAnd ? a == 0m : a != 0m)
                return Truth(!isAnd);
            return right.Value(context) is { } b ? Truth(b != 0m) : null;
        }
    }

    private sealed class AlignedBinary(string op, AlignedNode left, AlignedNode right) : AlignedNode
    {
        public override StrategyExpressionKind Kind => op is "+" or "-" or "*" or "/"
            ? StrategyExpressionKind.Number
            : StrategyExpressionKind.Condition;

        // Arithmetic can overflow or divide by zero; a comparison only fails when an operand does.
        public override bool CanBeMissing => Kind == StrategyExpressionKind.Number || left.CanBeMissing || right.CanBeMissing;

        public override decimal? Value(StrategyEvaluationContext context)
        {
            if (left.Value(context) is not { } x || right.Value(context) is not { } y)
                return null;

            try
            {
                return op switch
                {
                    "+" => x + y,
                    "-" => x - y,
                    "*" => x * y,
                    "/" => y == 0m ? null : x / y,
                    "<" => Truth(x < y),
                    "<=" => Truth(x <= y),
                    ">" => Truth(x > y),
                    ">=" => Truth(x >= y),
                    "==" => Truth(x == y),
                    _ => Truth(x != y)
                };
            }
            catch (OverflowException)
            {
                // Beyond decimal's range the value is missing, as the Designer fails closed.
                return null;
            }
        }
    }

    private sealed class AlignedIntrinsic(string name, AlignedNode[] arguments, StrategyExpressionKind kind) : AlignedNode
    {
        public override StrategyExpressionKind Kind { get; } = kind;

        public override bool CanBeMissing => name switch
        {
            "is_null" => false,
            "coalesce" => arguments[0].CanBeMissing && arguments[1].CanBeMissing,
            _ => arguments.Any(static argument => argument.CanBeMissing)
        };

        public override decimal? Value(StrategyEvaluationContext context) => name switch
        {
            "is_null" => Truth(arguments[0].Value(context) is null),
            "coalesce" => arguments[0].Value(context) ?? arguments[1].Value(context),
            _ => arguments[0].Value(context) is not { } condition
                ? null
                : (condition != 0m ? arguments[1] : arguments[2]).Value(context)
        };
    }

    /// <summary>A double as decimal; null when it is not finite or is outside decimal's range.</summary>
    private static decimal? ToDecimal(double value)
    {
        if (!double.IsFinite(value))
            return null;
        try
        {
            return (decimal)value;
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ //
    //  Parser                                                              //
    // ------------------------------------------------------------------ //

    /// <summary>The Strategy Designer's source limit, applied under <c>aligned-v2</c>.</summary>
    internal const int MaxAlignedSourceLength = 4096;

    /// <summary>
    /// The Strategy Designer's nesting limit, applied under <c>aligned-v2</c>: parentheses, unary
    /// <c>-</c> and <c>!</c>, and (builder-only) function calls each nest one level.
    /// </summary>
    internal const int MaxAlignedDepth = 32;

    private static readonly Dictionary<string, int> Intrinsics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["if"] = 3,
        ["coalesce"] = 2,
        ["is_null"] = 1
    };

    private sealed class Parser(string text, ExpressionScope scope)
    {
        private readonly bool _aligned = scope.Semantics == StrategyExpressionSemantics.AlignedV2;
        private int _position;
        private int _depth;

        /// <summary>Builder-only constructs an <c>aligned-v2</c> expression used, in first-use order.</summary>
        public List<string> NotPortable { get; } = [];

        /// <summary>Under <c>aligned-v2</c>, the source of each left operand of <c>||</c> that can be missing.</summary>
        public List<string> MissingLeftOfOr { get; } = [];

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
            SkipSpaces();
            var start = _position;
            var left = ParseAnd();
            while (true)
            {
                var end = _position;
                if (!TryTake("||"))
                    return left;
                var right = ParseAnd();
                if (!_aligned)
                {
                    left = new Logical(isAnd: false, left, right);
                    continue;
                }

                var a = Condition(left, "'||'");
                if (a.CanBeMissing)
                    MissingLeftOfOr.Add(text[start..end].Trim());
                left = new AlignedLogical(isAnd: false, a, Condition(right, "'||'"));
            }
        }

        private Node ParseAnd()
        {
            var left = ParseComparison();
            while (TryTake("&&"))
            {
                var right = ParseComparison();
                left = _aligned
                    ? new AlignedLogical(isAnd: true, Condition(left, "'&&'"), Condition(right, "'&&'"))
                    : new Logical(isAnd: true, left, right);
            }
            return left;
        }

        private Node ParseComparison()
        {
            var left = ParseSum();
            foreach (var op in new[] { "<=", ">=", "==", "!=", "<", ">" })
            {
                if (TryTake(op))
                    return Combine(op, left, ParseSum());
            }

            return left;
        }

        private Node ParseSum()
        {
            var left = ParseProduct();
            while (true)
            {
                if (TryTake("+"))
                    left = Combine("+", left, ParseProduct());
                else if (TryTake("-"))
                    left = Combine("-", left, ParseProduct());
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
                    left = Combine("*", left, ParseUnary());
                else if (TryTake("/"))
                    left = Combine("/", left, ParseUnary());
                else
                    return left;
            }
        }

        private Node Combine(string op, Node left, Node right)
        {
            if (!_aligned)
                return new Binary(op, left, right);

            if (op is "==" or "!=")
            {
                var a = (AlignedNode)left;
                var b = (AlignedNode)right;
                if (a.Kind != b.Kind)
                    throw Error($"'{op}' compares a number with a true/false condition; under aligned-v2 semantics both sides must be numbers or both conditions");
                return new AlignedBinary(op, a, b);
            }

            return new AlignedBinary(op, Number(left, $"'{op}'"), Number(right, $"'{op}'"));
        }

        private Node ParseUnary()
        {
            if (TryTake("-"))
            {
                Deepen();
                var operand = ParseUnary();
                _depth--;
                if (_aligned)
                {
                    var number = Number(operand, "unary '-'");
                    return number is AlignedConstant alignedConstant ? alignedConstant.Negated() : new AlignedUnary('-', number);
                }
                return operand is Constant constant ? constant.Negated() : new Unary('-', operand);
            }

            SkipSpaces();
            if (_position < text.Length && text[_position] == '!' && !Peek("!="))
            {
                _position++;
                Deepen();
                var operand = ParseUnary();
                _depth--;
                return _aligned ? new AlignedUnary('!', Condition(operand, "'!'")) : new Unary('!', operand);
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
                Deepen();
                var inner = ParseOr();
                _depth--;
                Expect(')');
                return inner;
            }

            if (char.IsAsciiDigit(c) || c == '.')
                return _aligned ? new AlignedConstant(ReadDecimal(), StrategyExpressionKind.Number) : new Constant(ReadNumber());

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
            Deepen();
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
            _depth--;

            if (Intrinsics.TryGetValue(name, out var arity))
            {
                if (arguments.Count != arity)
                    throw Error($"'{name}' takes {arity} argument(s), not {arguments.Count}");
                return _aligned
                    ? AlignedIntrinsicCall(name.ToLowerInvariant(), arguments)
                    : new Intrinsic(name.ToLowerInvariant(), [.. arguments]);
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

            if (_aligned)
            {
                NoteNotPortable($"function {function.Name}()");
                for (var i = 0; i < arguments.Count; i++)
                {
                    var parameter = function.Parameters[Math.Min(i, function.Parameters.Count - 1)];
                    var what = $"the {parameter.Name} of '{function.Name}'";
                    if (parameter.Condition)
                        Condition(arguments[i], what);
                    else
                        Number(arguments[i], what);
                }
            }

            Node call = function switch
            {
                ScalarStrategyFunction scalar => new ScalarCall(scalar, [.. arguments]),
                StatefulStrategyFunction stateful => BuildStateful(stateful, arguments),
                _ => throw Error($"function '{name}' is of a kind this engine cannot call")
            };
            return _aligned ? new AlignedRead(call, StrategyExpressionKind.Number) : call;
        }

        private AlignedIntrinsic AlignedIntrinsicCall(string name, List<Node> arguments)
        {
            NoteNotPortable($"{name}()");
            var aligned = arguments.Cast<AlignedNode>().ToArray();
            switch (name)
            {
                case "is_null":
                    return new AlignedIntrinsic(name, aligned, StrategyExpressionKind.Condition);
                case "coalesce":
                    if (aligned[0].Kind != aligned[1].Kind)
                        throw Error("'coalesce' needs a value and a fallback of the same kind, both numbers or both conditions");
                    return new AlignedIntrinsic(name, aligned, aligned[0].Kind);
                default:
                    Condition(aligned[0], "the condition of 'if'");
                    if (aligned[1].Kind != aligned[2].Kind)
                        throw Error("the two choices of 'if' must be of the same kind, both numbers or both conditions");
                    return new AlignedIntrinsic(name, aligned, aligned[1].Kind);
            }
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
                switch (arguments[i])
                {
                    case Constant constant:
                        constants[i - valueCount] = constant.Value;
                        parameterUse += constant.OnFirstUse;
                        break;
                    case AlignedConstant alignedConstant:
                        constants[i - valueCount] = (double)alignedConstant.Constant;
                        parameterUse += alignedConstant.OnFirstUse;
                        break;
                    default:
                        throw Error(
                            $"the {function.Parameters[i].Name} of '{function.Name}' must be a number or a parameter, not a value that changes day to day");
                }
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
                    return MakeConstant(constant, name);

                var reference = scope.References[index];
                if (reference.Constants.TryGetValue(fieldName, out var recorded))
                {
                    var reads = scope.EvaluatedReferenceConstants;
                    return MakeConstant(recorded, name, () => reads.Add(name));
                }
                if (fieldName.StartsWith("days_to_", StringComparison.OrdinalIgnoreCase)
                    && reference.Dates.TryGetValue(fieldName["days_to_".Length..], out var date))
                {
                    var dayNumber = date.DayNumber;
                    return MakeRead(new Lookup(context => dayNumber - context.Date.DayNumber));
                }

                if (!scope.Extensions.TryGetField(fieldName, out var field))
                {
                    if (!StrategyReferenceData.WellKnownNames.Any(known => known.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase)))
                        throw Error($"unknown field '{fieldName}' in '{name}'");

                    // A recognised reference name with nothing on record is a gap in the data, not
                    // a mistake in the definition: it reads as missing, and the author is told.
                    scope.Notes.Add(
                        $"'{name}' comes from reference data and nothing is on record for instrument '{alias}', so it is missing; record it in the Security Master or add '{fieldName}' to the instrument's constants.");
                    return MakeRead(new Lookup(static _ => null));
                }

                var read = field.Read;
                return MakeRead(new Lookup(context => read(context.InstrumentArray[index], context)));
            }

            if (scope.Parameters.TryGetValue(name, out var parameter))
            {
                scope.UsedParameters.Add(name);
                return MakeConstant(parameter, name);
            }

            if (scope.Series.TryGetValue(name, out var series))
            {
                var kind = scope.SeriesKinds is { } kinds && kinds.TryGetValue(name, out var declared) ? declared : StrategyExpressionKind.Number;
                return MakeRead(new Lookup(context => context.SeriesValues[series]), kind);
            }

            if (scope.Extensions.TryGetVariable(name, out var variable))
            {
                if (variable.Scope == StrategyVariableScope.ExitConditions && !scope.AllowTradeVariables)
                    throw Error($"'{name}' is only available in exit conditions");
                return MakeRead(new Lookup(variable.Read));
            }

            if (name.Equals("true", StringComparison.OrdinalIgnoreCase))
                return MakeTruth(true, name);
            if (name.Equals("false", StringComparison.OrdinalIgnoreCase))
                return MakeTruth(false, name);

            throw Error(
                scope.DeclaredLater.Contains(name)
                    ? $"series '{name}' is used before it is defined; series are evaluated in the order declared"
                    : $"unknown name '{name}'");
        }

        private Node MakeConstant(double value, string name, Action? onFirstUse = null)
        {
            if (!_aligned)
                return new Constant(value, onFirstUse);
            if (ToDecimal(value) is not { } exact)
                throw Error($"'{name}' is {value.ToString(CultureInfo.InvariantCulture)}, outside the range aligned-v2 decimal arithmetic can hold");
            if (exact == 0m && value != 0d)
                throw Error($"'{name}' is {value.ToString(CultureInfo.InvariantCulture)}, too small for aligned-v2 decimal arithmetic, which would read it as 0");
            return new AlignedConstant(exact, StrategyExpressionKind.Number, onFirstUse);
        }

        private Node MakeRead(Lookup lookup, StrategyExpressionKind kind = StrategyExpressionKind.Number) =>
            _aligned ? new AlignedRead(lookup, kind) : lookup;

        private Node MakeTruth(bool value, string name)
        {
            if (!_aligned)
                return new Constant(value ? 1d : 0d);
            NoteNotPortable($"'{name.ToLowerInvariant()}'");
            return new AlignedConstant(value ? 1m : 0m, StrategyExpressionKind.Condition);
        }

        private AlignedNode Number(Node node, string what)
        {
            var aligned = (AlignedNode)node;
            return aligned.Kind == StrategyExpressionKind.Number
                ? aligned
                : throw Error($"{what} needs a number, but was given a true/false condition; under aligned-v2 semantics a condition is not 1 or 0");
        }

        private AlignedNode Condition(Node node, string what)
        {
            var aligned = (AlignedNode)node;
            return aligned.Kind == StrategyExpressionKind.Condition
                ? aligned
                : throw Error($"{what} needs true/false conditions, but was given a number; under aligned-v2 semantics a number is not a condition, so compare it explicitly, for example 'x != 0'");
        }

        /// <summary>Under <c>aligned-v2</c>, one more level of nesting, refused past the Designer's limit.</summary>
        private void Deepen()
        {
            if (_aligned && _depth >= MaxAlignedDepth)
                throw Error($"the expression nests deeper than {MaxAlignedDepth} levels, the aligned-v2 limit shared with the Strategy Designer");
            _depth++;
        }

        private void NoteNotPortable(string construct)
        {
            if (!NotPortable.Contains(construct, StringComparer.Ordinal))
                NotPortable.Add(construct);
        }

        private double ReadNumber()
        {
            var token = ReadNumberToken();
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                throw Error($"'{token}' is not a number");
            return value;
        }

        /// <summary>
        /// An <c>aligned-v2</c> literal, parsed straight into decimal so <c>0.1</c> is exactly a
        /// tenth. A literal decimal cannot hold is refused, as the Designer refuses it, and so is a
        /// non-zero literal below decimal's resolution, which decimal would silently read as 0.
        /// </summary>
        private decimal ReadDecimal()
        {
            var token = ReadNumberToken();
            if (token.Contains('e', StringComparison.OrdinalIgnoreCase))
                NoteNotPortable($"exponent literal '{token}'");
            if (decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                if (value == 0m && double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var asDouble) && asDouble != 0d)
                    throw Error($"'{token}' is too small for aligned-v2 decimal arithmetic, which would read it as 0");
                return value;
            }
            throw Error(double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                ? $"'{token}' is outside the range aligned-v2 decimal arithmetic can hold"
                : $"'{token}' is not a number");
        }

        private string ReadNumberToken()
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

            return text[start.._position];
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

    /// <summary>The rules the expression is compiled under; <c>builder-v1</c> when not set.</summary>
    public StrategyExpressionSemantics Semantics { get; init; }

    /// <summary>
    /// Under <c>aligned-v2</c>, which declared series are conditions; a series not listed is a
    /// number.
    /// </summary>
    public IReadOnlyDictionary<string, StrategyExpressionKind>? SeriesKinds { get; init; }
    public bool AllowTradeVariables { get; init; }
    public List<StrategyExpression.StatefulCall> StatefulCalls { get; } = [];

    /// <summary>Things worth telling the author about an expression that nevertheless compiled.</summary>
    public List<string> Notes { get; } = [];
}

/// <summary>What an <c>aligned-v2</c> expression produces.</summary>
internal enum StrategyExpressionKind
{
    /// <summary>A decimal number.</summary>
    Number,

    /// <summary>True or false, held as 1 or 0.</summary>
    Condition
}
