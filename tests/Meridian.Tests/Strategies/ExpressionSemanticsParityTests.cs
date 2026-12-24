using System.Globalization;
using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Strategies.Live.Designer;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Evaluates one shared corpus with both strategy expression engines on identical inputs:
/// <see cref="DesignerExpression"/> (Strategy Designer documents, live/paper route; decimal,
/// statically typed number/boolean, faults fail closed) and <see cref="StrategyExpression"/>
/// (Strategy Builder definitions, backtest route; double, zero-is-false, missing propagates).
/// </summary>
/// <remarks>
/// <para>
/// Every case must either agree, or appear in <see cref="IntentionalDifferences"/> with both
/// engines' pinned results and the reason. An entry that starts agreeing fails too, so the table
/// shrinks as the engines converge instead of going stale.
/// </para>
/// <para>
/// Results are normalised to <c>Number</c>, <c>True</c>/<c>False</c>, <c>Unavailable</c> (an
/// evaluation that produced no value: a designer fault or a builder missing value) and
/// <c>Rejected</c> (the source does not compile). A builder number agrees with a designer boolean
/// when it is exactly 1 or 0; numbers agree within a relative 1e-12, since the engines use decimal
/// and double arithmetic respectively.
/// </para>
/// <para>
/// Fixture identifiers are valid in both grammars. Both name lookups are case-insensitive, as in
/// production (<c>DesignerLiveFields.Supported</c> and the builder's series index).
/// <c>MISSING</c> is known to both engines but has no value. <c>NAN</c> is NaN for the builder;
/// decimal cannot represent NaN, so the designer side has no value for it, the nearest state the
/// designer can be in. The <c>nan-*</c> cases are therefore not an independent two-engine
/// comparison: they pin that the builder normalises NaN to its missing-value path, which is the
/// only path the designer has. They are excluded from the 60-case cross-engine minimum, and
/// <see cref="NanCases_ReduceToTheMissingValuePathOnBothEngines"/> checks that reduction directly.
/// </para>
/// <para>
/// The designer grammar has no function calls, so indicator references are compared only as
/// catalog field values (<c>MOMENTUM_63D</c>, <c>VOLATILITY_20D</c>); the builder's indicator
/// calls appear only as the builder-only <c>syntax-function-call</c> difference.
/// </para>
/// </remarks>
public sealed class ExpressionSemanticsParityTests
{
    private static readonly IReadOnlyDictionary<string, decimal> DesignerInputs =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["PRICE"] = 20m,
            ["MOMENTUM_63D"] = -1m,
            ["VOLATILITY_20D"] = 0.25m,
            ["ZERO"] = 0m,
            ["TINY"] = 0.00000001m,
            ["NEAR"] = 20.00000001m,
            ["BIG"] = decimal.MaxValue,
        };

    private static readonly string[] FieldNames =
        ["PRICE", "MOMENTUM_63D", "VOLATILITY_20D", "ZERO", "TINY", "NEAR", "BIG", "MISSING", "NAN"];

    private static readonly IReadOnlySet<string> DesignerFields = new HashSet<string>(FieldNames, StringComparer.OrdinalIgnoreCase);

    public enum Role
    {
        /// <summary>The raw value an expression evaluates to (a score, a weight, a comparison).</summary>
        Value,

        /// <summary>The expression used as a gate: designer requires a boolean, builder applies truthiness.</summary>
        Condition,
    }

    public enum OutcomeKind
    {
        Number,
        True,
        False,
        Unavailable,
        Rejected,
    }

    public sealed record Outcome(OutcomeKind Kind, double Number = 0d)
    {
        public static readonly Outcome True = new(OutcomeKind.True);
        public static readonly Outcome False = new(OutcomeKind.False);
        public static readonly Outcome Unavailable = new(OutcomeKind.Unavailable);
        public static readonly Outcome Rejected = new(OutcomeKind.Rejected);

        public static Outcome Of(double value) => new(OutcomeKind.Number, value);

        public static Outcome Of(bool value) => value ? True : False;

        public override string ToString() => Kind == OutcomeKind.Number
            ? Number.ToString("R", CultureInfo.InvariantCulture)
            : Kind.ToString();
    }

    public sealed record ParityCase(string Id, string Source, Role Role, Outcome? Expected);

    public sealed record IntentionalDifference(string Id, Outcome Designer, Outcome Builder, string Why);

    private static ParityCase Agree(string id, string source, Outcome expected, Role role = Role.Value) =>
        new(id, source, role, expected);

    private static ParityCase Differ(string id, string source, Role role = Role.Value) =>
        new(id, source, role, null);

    /// <summary>The shared corpus. <c>Expected</c> is the agreed result; null marks an intentional difference.</summary>
    public static readonly IReadOnlyList<ParityCase> Corpus =
    [
        // Comparisons
        Agree("cmp-gt", "PRICE > 20", Outcome.False),
        Agree("cmp-ge", "PRICE >= 20", Outcome.True),
        Agree("cmp-lt", "MOMENTUM_63D < 0", Outcome.True),
        Agree("cmp-le", "PRICE <= 19.99", Outcome.False),
        Agree("cmp-eq", "PRICE == 20", Outcome.True),
        Agree("cmp-ne", "PRICE != 20", Outcome.False),
        Agree("cmp-eq-trailing-zeros", "PRICE == 20.000", Outcome.True),
        Agree("cmp-eq-negative-literal", "MOMENTUM_63D == -1", Outcome.True),
        Agree("cmp-negated-field", "-PRICE < 0", Outcome.True),
        Agree("cmp-boolean-eq", "(PRICE > 1) == (MOMENTUM_63D > 0)", Outcome.False),
        Agree("cmp-boolean-ne", "(PRICE > 1) != (MOMENTUM_63D > 0)", Outcome.True),
        Agree("cmp-chained", "PRICE > 1 > 0", Outcome.Rejected),

        // Arithmetic and precedence
        Agree("arith-mul-before-add", "PRICE + 2 * 3", Outcome.Of(26)),
        Agree("arith-parentheses", "(PRICE + 2) * 3", Outcome.Of(66)),
        Agree("arith-sub-left-assoc", "PRICE - 2 - 3", Outcome.Of(15)),
        Agree("arith-div-left-assoc", "PRICE / 4 / 5", Outcome.Of(1)),
        Agree("arith-two-products", "2 * 3 + 4 * 5", Outcome.Of(26)),
        Agree("arith-unary-minus", "-PRICE + 30", Outcome.Of(10)),
        Agree("arith-double-negation", "--PRICE", Outcome.Of(20)),
        Agree("arith-mul-negative-literal", "2 * -3", Outcome.Of(-6)),
        Agree("arith-sub-negative-literal", "1 - -1", Outcome.Of(2)),
        Agree("arith-leading-dot-literal", ".5 * PRICE", Outcome.Of(10)),
        Agree("arith-trailing-dot-literal", "5. + 1", Outcome.Of(6)),
        Agree("arith-exact-division", "7 / 2", Outcome.Of(3.5)),
        Agree("arith-repeating-division", "1 / 3", Outcome.Of(1d / 3d)),
        Agree("arith-fractional-field", "VOLATILITY_20D * 4", Outcome.Of(1)),
        Agree("arith-times-zero", "PRICE * 0", Outcome.Of(0)),
        Agree("arith-negated-group", "-(PRICE - 25)", Outcome.Of(5)),
        Agree("arith-nested-parentheses", "((((PRICE))))", Outcome.Of(20)),
        Agree("arith-before-comparison", "PRICE + 1 > PRICE * 1", Outcome.True),
        Agree("arith-difference-equals-field", "PRICE - 20 == ZERO", Outcome.True),

        // Boolean precedence
        Agree("bool-and-before-or", "PRICE > 10 && MOMENTUM_63D < 0 || ZERO > 1", Outcome.True),
        Agree("bool-and-binds-tighter", "ZERO > 1 || PRICE > 10 && MOMENTUM_63D > 0", Outcome.False),
        Agree("bool-not-group", "!(PRICE > 10)", Outcome.False),
        Agree("bool-not-then-or", "!(PRICE > 10) || PRICE == 20", Outcome.True),
        Agree("bool-double-not", "!!(PRICE > 10)", Outcome.True),
        Agree("bool-not-ne", "!(PRICE != 20)", Outcome.True),

        // Division by zero
        Agree("div0-literal", "PRICE / 0", Outcome.Unavailable),
        Agree("div0-field", "PRICE / ZERO", Outcome.Unavailable),
        Agree("div0-zero-over-zero", "0 / 0", Outcome.Unavailable),
        Agree("div0-in-comparison", "PRICE / (PRICE - 20) > 0", Outcome.Unavailable),
        Agree("div0-right-of-decided-or", "PRICE > 10 || PRICE / ZERO > 0", Outcome.True),
        Agree("div0-right-of-decided-and", "PRICE < 10 && PRICE / ZERO > 0", Outcome.False),
        Differ("div0-left-of-true-or", "PRICE / ZERO > 0 || PRICE > 10"),
        Differ("div0-left-of-false-and", "PRICE / ZERO > 0 && PRICE < 10"),

        // Missing inputs
        Agree("missing-compare", "MISSING > 0", Outcome.Unavailable),
        Agree("missing-arith", "MISSING + 1", Outcome.Unavailable),
        Agree("missing-negate", "-MISSING", Outcome.Unavailable),
        Agree("missing-not", "!(MISSING > 0)", Outcome.Unavailable),
        Agree("missing-self-equality", "MISSING == MISSING", Outcome.Unavailable),
        Agree("missing-right-of-decided-or", "PRICE > 10 || MISSING > 0", Outcome.True),
        Agree("missing-right-of-decided-and", "PRICE < 10 && MISSING > 0", Outcome.False),
        Agree("missing-right-of-undecided-and", "PRICE > 10 && MISSING > 0", Outcome.Unavailable),
        Agree("missing-right-of-undecided-or", "PRICE < 10 || MISSING > 0", Outcome.Unavailable),
        Differ("missing-left-of-true-or", "MISSING > 0 || PRICE > 10"),
        Differ("missing-left-of-false-and", "MISSING > 0 && PRICE < 10"),

        // NaN inputs
        Agree("nan-compare", "NAN > 0", Outcome.Unavailable),
        Agree("nan-times-zero", "NAN * 0", Outcome.Unavailable),
        Agree("nan-self-inequality", "NAN != NAN", Outcome.Unavailable),
        Agree("nan-right-of-decided-or", "PRICE > 10 || NAN > 0", Outcome.True),

        // Numeric-to-boolean coercion and gates
        Agree("gate-condition", "PRICE > 10", Outcome.True, Role.Condition),
        Agree("gate-false-condition", "PRICE < 10", Outcome.False, Role.Condition),
        Differ("gate-number-nonzero", "PRICE", Role.Condition),
        Differ("gate-number-zero", "ZERO", Role.Condition),
        Differ("gate-missing", "MISSING > 0", Role.Condition),
        Differ("gate-division-by-zero", "PRICE / ZERO > 0", Role.Condition),
        Differ("coerce-number-in-and", "PRICE && MOMENTUM_63D < 0"),
        Differ("coerce-not-number", "!PRICE"),
        Differ("coerce-not-number-then-compare", "!PRICE > 10"),
        Differ("coerce-boolean-plus-number", "(PRICE > 1) + 2"),
        Differ("coerce-boolean-equals-one", "(PRICE > 1) == 1"),
        Differ("coerce-negate-boolean", "-(PRICE > 1)"),
        Differ("coerce-number-times-boolean", "PRICE * (MOMENTUM_63D < 0)"),

        // Decimal edge values
        Agree("edge-tenth-plus-fifth", "0.1 + 0.2", Outcome.Of(0.3)),
        Differ("edge-tenth-plus-fifth-equality", "0.1 + 0.2 == 0.3"),
        Differ("edge-third-times-three-equality", "1 / 3 * 3 == 1"),
        Agree("edge-tiny-positive", "TINY > 0", Outcome.True),
        Agree("edge-tiny-literal-positive", "0.00000001 > 0", Outcome.True),
        Agree("edge-tiny-scaled", "TINY * 100000000 == 1", Outcome.True),
        Differ("edge-near-threshold", "NEAR - PRICE > 0.00000001"),
        Differ("edge-near-difference-equality", "NEAR - PRICE == TINY"),
        Agree("edge-below-near", "PRICE - 20.00000001 < 0", Outcome.True),
        Differ("edge-overflow-product", "BIG * 2"),
        Differ("edge-overflow-sum-compare", "BIG + BIG > 0"),
        Differ("edge-literal-beyond-decimal", "100000000000000000000000000000 > 1"),

        // Grammar surface
        Differ("syntax-exponent-literal", "1e-8 > 0"),
        Differ("syntax-exponent-threshold", "TINY == 1e-8"),
        Differ("syntax-true-literal", "true"),
        Differ("syntax-true-in-and", "PRICE > 10 && true"),
        Agree("syntax-lowercase-field", "price > 10", Outcome.True),
        Differ("syntax-function-call", "abs(MOMENTUM_63D)"),
        Differ("syntax-coalesce", "coalesce(MISSING, 0)"),
        Differ("syntax-is-null", "is_null(MISSING)"),
        Differ("syntax-if", "if(PRICE > 10, 1, 2)"),
        Agree("syntax-single-equals", "PRICE = 5", Outcome.Rejected),
        Agree("syntax-dangling-operator", "PRICE +", Outcome.Rejected),
        Agree("syntax-missing-close-paren", "(PRICE + 1", Outcome.Rejected),
        Agree("syntax-blank", "   ", Outcome.Rejected),
        Agree("syntax-juxtaposed-fields", "PRICE PRICE", Outcome.Rejected),
        Agree("syntax-suffixed-literal", "45d > PRICE", Outcome.Rejected),
        Agree("syntax-unknown-field", "UNKNOWN_FIELD > 1", Outcome.Rejected),
        Agree("syntax-ternary", "PRICE ? 1 : 2", Outcome.Rejected),
        Agree("syntax-string-literal", "\"PRICE\" > 1", Outcome.Rejected),
    ];

    /// <summary>
    /// Known, documented divergences between the designer (live) and builder (backtest) engines.
    /// Each drives convergence work; remove an entry when the engines agree on it.
    /// </summary>
    public static readonly IReadOnlyList<IntentionalDifference> IntentionalDifferences =
    [
        new("div0-left-of-true-or", Outcome.Unavailable, Outcome.True,
            "Designer short-circuits left-to-right, so a fault on the left fails closed; builder uses three-valued logic, so a known true on either side decides '||'."),
        new("div0-left-of-false-and", Outcome.Unavailable, Outcome.False,
            "Designer faults on the left operand before reaching the deciding right operand; builder lets a known false on either side decide '&&'."),
        new("missing-left-of-true-or", Outcome.Unavailable, Outcome.True,
            "Same operand-order asymmetry for a cold field: designer is order-sensitive, builder is commutative."),
        new("missing-left-of-false-and", Outcome.Unavailable, Outcome.False,
            "Same operand-order asymmetry for a cold field: designer is order-sensitive, builder is commutative."),
        new("gate-number-nonzero", Outcome.Rejected, Outcome.True,
            "Designer gates must be statically boolean, so a numeric filter is refused at compile time; builder treats any non-zero number as true."),
        new("gate-number-zero", Outcome.Rejected, Outcome.False,
            "Designer refuses a numeric gate; builder treats zero as false."),
        new("gate-missing", Outcome.Unavailable, Outcome.False,
            "A gate over a cold field: designer surfaces a fault the live source turns into a deferral; builder reads a missing condition as not satisfied. Neither fires, but only the designer reports why."),
        new("gate-division-by-zero", Outcome.Unavailable, Outcome.False,
            "As gate-missing: designer reports the fault, builder silently reads missing as false."),
        new("coerce-number-in-and", Outcome.Rejected, Outcome.True,
            "Designer requires boolean operands for '&&'; builder coerces 20 to true."),
        new("coerce-not-number", Outcome.Rejected, Outcome.False,
            "Designer requires a boolean operand for '!'; builder maps non-zero to 0."),
        new("coerce-not-number-then-compare", Outcome.Rejected, Outcome.False,
            "Builder evaluates (!20) > 10 as 0 > 10; designer refuses '!' on a number. A likely authoring mistake the builder accepts silently."),
        new("coerce-boolean-plus-number", Outcome.Rejected, Outcome.Of(3),
            "Designer refuses arithmetic on a condition; builder treats true as 1."),
        new("coerce-boolean-equals-one", Outcome.Rejected, Outcome.True,
            "Designer requires both '==' operands to share a shape; builder compares true (1) with 1."),
        new("coerce-negate-boolean", Outcome.Rejected, Outcome.Of(-1),
            "Designer refuses unary '-' on a condition; builder negates 1."),
        new("coerce-number-times-boolean", Outcome.Rejected, Outcome.Of(20),
            "Builder supports condition-as-indicator arithmetic (PRICE * (cond)); designer refuses mixed shapes."),
        new("edge-tenth-plus-fifth-equality", Outcome.True, Outcome.False,
            "Decimal arithmetic is exact for 0.1 + 0.2; binary double yields 0.30000000000000004."),
        new("edge-third-times-three-equality", Outcome.False, Outcome.True,
            "Decimal 1/3 truncates at 28 digits so 1/3*3 is 0.9999999999999999999999999999; double rounding happens to land on exactly 1."),
        new("edge-near-threshold", Outcome.False, Outcome.True,
            "A 1e-8 threshold: decimal 20.00000001 - 20 is exactly 0.00000001 (not greater); in double the difference is 1.000000082740371e-8."),
        new("edge-near-difference-equality", Outcome.True, Outcome.False,
            "Decimal subtraction recovers 0.00000001 exactly; the double difference is not the double nearest 1e-8."),
        new("edge-overflow-product", Outcome.Unavailable, Outcome.Of((double)decimal.MaxValue * 2d),
            "Decimal overflows above about 7.9e28 and the designer fails closed; double has the range."),
        new("edge-overflow-sum-compare", Outcome.Unavailable, Outcome.True,
            "As edge-overflow-product, inside a comparison."),
        new("edge-literal-beyond-decimal", Outcome.Rejected, Outcome.True,
            "A literal outside decimal range does not parse in the designer; the builder parses it as double."),
        new("syntax-exponent-literal", Outcome.Rejected, Outcome.True,
            "Designer literals are plain decimals ('1e' reads as an unsupported suffix); builder accepts exponent notation."),
        new("syntax-exponent-threshold", Outcome.Rejected, Outcome.True,
            "As syntax-exponent-literal; the builder value equals TINY."),
        new("syntax-true-literal", Outcome.Rejected, Outcome.Of(1),
            "Builder has true/false literals (1/0); designer identifiers are catalog fields only."),
        new("syntax-true-in-and", Outcome.Rejected, Outcome.True,
            "As syntax-true-literal."),
        new("syntax-function-call", Outcome.Rejected, Outcome.Of(1),
            "Designer grammar is closed with no calls (its containment property); builder resolves functions from its vocabulary."),
        new("syntax-coalesce", Outcome.Rejected, Outcome.Of(0),
            "Builder intrinsic coalesce() has no designer equivalent."),
        new("syntax-is-null", Outcome.Rejected, Outcome.True,
            "Builder intrinsic is_null() has no designer equivalent."),
        new("syntax-if", Outcome.Rejected, Outcome.Of(1),
            "Builder intrinsic if() has no designer equivalent."),
    ];

    public static TheoryData<string> CaseIds()
    {
        var data = new TheoryData<string>();
        foreach (var parityCase in Corpus)
            data.Add(parityCase.Id);
        return data;
    }

    [Fact]
    public void Corpus_IsLargeUniqueAndEveryDifferenceIsDocumented()
    {
        Corpus.Should().HaveCountGreaterThanOrEqualTo(60);
        Corpus.Count(static item => !IsNanCase(item)).Should().BeGreaterThanOrEqualTo(60,
            "NaN cases only exercise the designer's missing-value path, so they do not count as cross-engine cases");
        Corpus.Select(static item => item.Id).Should().OnlyHaveUniqueItems();
        IntentionalDifferences.Select(static item => item.Id).Should().OnlyHaveUniqueItems();
        IntentionalDifferences.Should().OnlyContain(static item => item.Why.Length > 20);

        var corpusDifferences = Corpus.Where(static item => item.Expected is null).Select(static item => item.Id);
        IntentionalDifferences.Select(static item => item.Id).Should().BeEquivalentTo(corpusDifferences,
            "every case marked as differing needs a documented entry, and every entry needs a corpus case");
    }

    [Theory]
    [MemberData(nameof(CaseIds))]
    public void BothEnginesAgree_OrTheDifferenceIsIntentional(string id)
    {
        var parityCase = Corpus.Single(item => item.Id == id);
        var designer = EvaluateDesigner(parityCase.Source, parityCase.Role);
        var builder = EvaluateBuilder(parityCase.Source, parityCase.Role);

        if (parityCase.Expected is { } expected)
        {
            Matches(expected, designer).Should().BeTrue(
                $"designer evaluated '{parityCase.Source}' to {designer}, expected {expected}");
            Matches(expected, builder).Should().BeTrue(
                $"builder evaluated '{parityCase.Source}' to {builder}, expected {expected}");
            return;
        }

        var difference = IntentionalDifferences.Single(item => item.Id == id);
        Matches(difference.Designer, designer).Should().BeTrue(
            $"designer evaluated '{parityCase.Source}' to {designer}; the documented designer result is {difference.Designer}");
        Matches(difference.Builder, builder).Should().BeTrue(
            $"builder evaluated '{parityCase.Source}' to {builder}; the documented builder result is {difference.Builder}");
        Matches(designer, builder).Should().BeFalse(
            $"'{parityCase.Source}' now agrees ({designer}); remove '{id}' from IntentionalDifferences");
    }

    public static TheoryData<string> NanCaseIds()
    {
        var data = new TheoryData<string>();
        foreach (var parityCase in Corpus.Where(IsNanCase))
            data.Add(parityCase.Id);
        return data;
    }

    [Theory]
    [MemberData(nameof(NanCaseIds))]
    public void NanCases_ReduceToTheMissingValuePathOnBothEngines(string id)
    {
        var parityCase = Corpus.Single(item => item.Id == id);
        var asMissing = parityCase.Source.Replace("NAN", "MISSING", StringComparison.Ordinal);

        EvaluateBuilder(parityCase.Source, parityCase.Role).Should().Be(EvaluateBuilder(asMissing, parityCase.Role),
            $"the builder should treat NaN in '{parityCase.Source}' exactly as a missing value");
        EvaluateDesigner(parityCase.Source, parityCase.Role).Should().Be(EvaluateDesigner(asMissing, parityCase.Role),
            "the designer cannot hold NaN, so its NAN field is the missing-value path");
    }

    private static bool IsNanCase(ParityCase parityCase) =>
        parityCase.Source.Contains("NAN", StringComparison.Ordinal);

    private static Outcome EvaluateDesigner(string source, Role role)
    {
        DesignerExpression expression;
        if (role == Role.Condition)
        {
            if (!DesignerExpression.TryParse(source, DesignerFields, DesignerResultKind.Boolean, out var parsed, out _))
                return Outcome.Rejected;
            expression = parsed!;
        }
        else
        {
            try
            {
                expression = DesignerExpression.Parse(source, DesignerFields);
            }
            catch (DesignerExpressionException)
            {
                return Outcome.Rejected;
            }
        }

        try
        {
            if (role == Role.Condition)
                return Outcome.Of(expression.EvaluateCondition(DesignerInputs));

            var value = expression.Evaluate(DesignerInputs);
            return value.IsBoolean ? Outcome.Of(value.Boolean) : Outcome.Of((double)value.Number);
        }
        catch (DesignerExpressionException)
        {
            return Outcome.Unavailable;
        }
    }

    private static Outcome EvaluateBuilder(string source, Role role)
    {
        var series = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < FieldNames.Length; i++)
            series[FieldNames[i]] = i;

        var scope = new ExpressionScope
        {
            Extensions = StrategyExtensions.CreateDefault(),
            Parameters = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            Instruments = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            InstrumentConstants = [],
            References = [],
            Series = series,
            DeclaredLater = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            EvaluatedReferenceConstants = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            UsedParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
        };
        var diagnostics = new List<StrategyDefinitionDiagnostic>();
        var expression = StrategyExpression.TryCompile(source, scope, "parity", diagnostics);
        if (expression is null)
            return Outcome.Rejected;

        var context = new StrategyEvaluationContext([], FieldNames.Length);
        for (var i = 0; i < FieldNames.Length; i++)
        {
            context.SeriesValues[i] = FieldNames[i] switch
            {
                "MISSING" => null,
                "NAN" => double.NaN,
                var name => (double)DesignerInputs[name]
            };
        }

        if (role == Role.Condition)
            return Outcome.Of(expression.IsTrue(context));

        return expression.Evaluate(context) is { } number ? Outcome.Of(number) : Outcome.Unavailable;
    }

    /// <summary>
    /// Whether <paramref name="actual"/> satisfies <paramref name="expected"/>. A number satisfies a
    /// boolean when it is exactly 1 or 0, because the builder represents conditions as numbers.
    /// </summary>
    private static bool Matches(Outcome expected, Outcome actual)
    {
        if (expected.Kind == actual.Kind)
            return expected.Kind != OutcomeKind.Number || Close(expected.Number, actual.Number);

        if (actual.Kind == OutcomeKind.Number && expected.Kind is OutcomeKind.True or OutcomeKind.False)
            return actual.Number == (expected.Kind == OutcomeKind.True ? 1d : 0d);

        if (expected.Kind == OutcomeKind.Number && actual.Kind is OutcomeKind.True or OutcomeKind.False)
            return expected.Number == (actual.Kind == OutcomeKind.True ? 1d : 0d);

        return false;
    }

    private static bool Close(double expected, double actual) =>
        Math.Abs(expected - actual) <= 1e-12 * Math.Max(1d, Math.Max(Math.Abs(expected), Math.Abs(actual)));
}
