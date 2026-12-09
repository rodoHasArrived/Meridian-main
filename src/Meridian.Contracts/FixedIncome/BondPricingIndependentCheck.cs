using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>Outcome of re-deriving Meridian's bond pricing measures with a separate engine.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BondPricingIndependentCheckStatus>))]
public enum BondPricingIndependentCheckStatus
{
    /// <summary>Every compared measure is within its stated tolerance.</summary>
    Agreed,
    /// <summary>At least one compared measure differs by more than its stated tolerance.</summary>
    Diverged,
    /// <summary>The inputs fall outside what the independent engine can represent; nothing was compared.</summary>
    NotComparable,
    /// <summary>The independent engine is not registered, failed, or was cancelled; nothing was compared.</summary>
    Unavailable
}

/// <summary>
/// The exact pricing-kernel inputs Meridian used: cash per 100 face at Meridian's own year
/// fractions, the yield convention, compounding periods per year, the reported annual yield
/// and the measures Meridian reported at that yield.
/// </summary>
public sealed record BondPricingIndependentCheckInput(
    IReadOnlyList<BondPricingCashFlow> Flows,
    BondYieldConvention Convention,
    int PaymentsPerYear,
    decimal AnnualYield,
    BondPriceMeasures MeridianMeasures);

/// <summary>One measure as Meridian reported it beside the independent engine's value.</summary>
public sealed record BondPricingMeasureComparison(
    string Measure,
    decimal Meridian,
    decimal Independent,
    decimal AbsoluteDifference,
    decimal Tolerance,
    bool WithinTolerance);

/// <summary>
/// An analytical cross-check only. It never replaces the Meridian result, grants no valuation,
/// posting or trading authority, and identifies the exact engine build that produced it.
/// </summary>
public sealed record BondPricingIndependentCheckResult(
    BondPricingIndependentCheckStatus Status,
    string Engine,
    string? EngineVersion,
    string MeridianModelVersion,
    string Method,
    IReadOnlyList<BondPricingMeasureComparison> Comparisons,
    string? Reason)
{
    public const string Disclaimer =
        "Independent analytical cross-check of the pricing kernel on Meridian's own cash flows and year fractions. It does not re-derive schedules, day counts or accrued interest, and it grants no valuation, posting or trading authority.";

    public string Scope { get; init; } = Disclaimer;

    public static BondPricingIndependentCheckResult Unavailable(string engine, string? engineVersion, string reason)
        => new(BondPricingIndependentCheckStatus.Unavailable, engine, engineVersion, BondPricingMath.ModelVersion,
            string.Empty, [], reason);
}

/// <summary>
/// Re-prices Meridian's bond pricing-kernel inputs with an engine that shares no arithmetic with
/// <see cref="BondPricingMath"/>. Implementations must not throw for unsupported inputs; they return
/// <see cref="BondPricingIndependentCheckStatus.NotComparable"/> or
/// <see cref="BondPricingIndependentCheckStatus.Unavailable"/> with a reason.
/// </summary>
public interface IBondPricingIndependentCheck
{
    BondPricingIndependentCheckResult Check(BondPricingIndependentCheckInput input, CancellationToken ct = default);
}
