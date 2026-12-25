namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>Which evaluation rules a <see cref="StrategyDefinition"/>'s expressions follow.</summary>
/// <remarks>
/// <para>
/// <see cref="BuilderV1"/> is the original Strategy Builder language: double arithmetic, any
/// number usable as a condition (zero is false), and three-valued <c>&amp;&amp;</c> / <c>||</c>
/// in which a known answer on either side decides. Every definition written before the version
/// existed is <see cref="BuilderV1"/> and keeps exactly those results.
/// </para>
/// <para>
/// <see cref="AlignedV2"/> evaluates every construct the Strategy Designer also has the way the
/// Designer does: decimal arithmetic and comparisons (an overflow makes the value missing),
/// conditions and numbers as separate types checked when the definition is compiled, and
/// <c>&amp;&amp;</c> / <c>||</c> read left to right so a missing left operand makes the result
/// missing. The builder-only grammar (exponent literals, <c>true</c> / <c>false</c>, function
/// calls including <c>if</c>, <c>coalesce</c> and <c>is_null</c>) stays available with
/// deterministic decimal semantics, and validation warns that it is not portable to the Designer.
/// The Designer's limits apply too: 4096 characters of source and 32 levels of nesting.
/// </para>
/// <para>
/// <b>Risk-reducing gates.</b> Reading <c>||</c> left to right means a halt or exit such as
/// <c>a || b</c> does not fire on a day <c>a</c> is missing, even when <c>b</c> is true, where
/// <see cref="BuilderV1"/> fires. The policy is the Designer's: an unavailable gate is a deferral,
/// not a silent false. Validation warns about every halt or exit whose <c>||</c> has a left side
/// that can be missing (and suggests <c>coalesce(a, false) || b</c>), and the strategy journals
/// <see cref="ComposedStrategyAction.Unavailable"/> on the first day of each stretch in which a
/// halt, exit or rebalance gate has no value.
/// </para>
/// </remarks>
public enum StrategyExpressionSemantics
{
    /// <summary>The original builder rules; what an absent version means.</summary>
    BuilderV1,

    /// <summary>The builder rules aligned with the Strategy Designer.</summary>
    AlignedV2
}

/// <summary>
/// The wire names of <see cref="StrategyExpressionSemantics"/>, as written in
/// <see cref="StrategyDefinition.ExpressionSemantics"/>.
/// </summary>
public static class StrategyExpressionSemanticsVersion
{
    /// <summary>Wire name of <see cref="StrategyExpressionSemantics.BuilderV1"/>.</summary>
    public const string BuilderV1 = "builder-v1";

    /// <summary>Wire name of <see cref="StrategyExpressionSemantics.AlignedV2"/>.</summary>
    public const string AlignedV2 = "aligned-v2";

    /// <summary>The version a builder client should give a definition it creates from nothing.</summary>
    public const string ForNewDefinitions = AlignedV2;

    /// <summary>
    /// Reads a wire name, case-insensitively. An absent (null or blank) version is
    /// <see cref="StrategyExpressionSemantics.BuilderV1"/>; an unknown one returns false.
    /// </summary>
    public static bool TryParse(string? value, out StrategyExpressionSemantics semantics)
    {
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), BuilderV1, StringComparison.OrdinalIgnoreCase))
        {
            semantics = StrategyExpressionSemantics.BuilderV1;
            return true;
        }

        if (string.Equals(value.Trim(), AlignedV2, StringComparison.OrdinalIgnoreCase))
        {
            semantics = StrategyExpressionSemantics.AlignedV2;
            return true;
        }

        semantics = StrategyExpressionSemantics.BuilderV1;
        return false;
    }

    /// <summary>The semantics <paramref name="definition"/> is evaluated with, or null when its version is unknown.</summary>
    public static StrategyExpressionSemantics? Of(StrategyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return TryParse(definition.ExpressionSemantics, out var semantics) ? semantics : null;
    }

    /// <summary>
    /// The form a version is stored and hashed in: absent for <see cref="BuilderV1"/>, so a
    /// definition saved before the version existed keeps its revision whether or not it says
    /// <c>builder-v1</c>; the lower-case name for <see cref="AlignedV2"/>; an unknown value as
    /// written, so validation can report it.
    /// </summary>
    internal static string? Canonical(string? value) =>
        TryParse(value, out var semantics)
            ? semantics == StrategyExpressionSemantics.AlignedV2 ? AlignedV2 : null
            : value;
}
