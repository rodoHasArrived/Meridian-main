using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// The declared contract terms a fixed, zero-coupon or floating bond was priced from, together with what
/// Meridian reported. Unlike <see cref="BondPricingIndependentCheckInput"/>, this carries the
/// declared schedule specification rather than Meridian's generated periods, so the independent
/// engine builds its own schedule, coupons, accrued interest and year fractions.
/// </summary>
/// <param name="IssueDate">Retained issue date (the declared schedule's effective date).</param>
/// <param name="MaturityDate">Retained maturity date.</param>
/// <param name="SettlementDate">Settlement date the analytics were priced for.</param>
/// <param name="AnnualCouponRate">Coupon as an annual fraction (0.05 is five percent); zero for zero-coupon and floating bonds.</param>
/// <param name="ZeroCoupon">Whether the bond is a canonical zero-coupon bond.</param>
/// <param name="DayCount">The declared coupon day-count convention.</param>
/// <param name="CouponCashBasis">The declared coupon cash basis: <c>Level</c> or <c>DayCount</c>.</param>
/// <param name="Spec">The declared schedule specification Meridian's schedule kernel consumed.</param>
/// <param name="Convention">The yield convention Meridian priced with.</param>
/// <param name="PaymentsPerYear">Compounding periods per year for nominal periodic yields.</param>
/// <param name="AnnualYield">The yield Meridian reported.</param>
/// <param name="AccruedInterest">Meridian's accrued interest per 100 face.</param>
/// <param name="CleanPrice">Meridian's clean price per 100 face.</param>
/// <param name="MeridianMeasures">Meridian's dirty price and risk measures at <paramref name="AnnualYield"/>.</param>
/// <param name="MeridianCashFlows">Meridian's remaining cash flows per 100 face.</param>
public sealed record BondScheduleIndependentCheckInput(
    DateOnly IssueDate,
    DateOnly MaturityDate,
    DateOnly SettlementDate,
    decimal AnnualCouponRate,
    bool ZeroCoupon,
    DayCountConvention DayCount,
    string? CouponCashBasis,
    ScheduleSpec Spec,
    BondYieldConvention Convention,
    int PaymentsPerYear,
    decimal AnnualYield,
    decimal AccruedInterest,
    decimal CleanPrice,
    BondPriceMeasures MeridianMeasures,
    IReadOnlyList<BondAnalyticsCashFlow> MeridianCashFlows)
{
    /// <summary>Retained pricing rules used to distinguish legacy delayed-payment discounting.</summary>
    public BondEconomicsCompatibility Compatibility { get; init; } = BondEconomicsCompatibility.Current;

    /// <summary>The floating coupon's declared terms and retained market evidence; null for fixed and zero-coupon bonds.</summary>
    public BondScheduleFloatingTerms? Floating { get; init; }
}

/// <summary>One retained index observation, in the unit its source declares.</summary>
public sealed record BondScheduleObservedFixing(DateOnly ResetDate, decimal Rate, SecurityCouponRateUnit Unit);

/// <summary>
/// The evidence a floating coupon was priced from, before Meridian resolved any reset, converted any
/// unit or applied any bound. The independent engine repeats those steps itself.
/// </summary>
/// <param name="IndexName">The declared floating index.</param>
/// <param name="EconomicDate">Resets on or before this date must be observed; later resets are projected.</param>
/// <param name="SpreadBps">Declared spread over the index, in basis points.</param>
/// <param name="RateUnit">The unit of <paramref name="CapRate"/> and <paramref name="FloorRate"/>.</param>
/// <param name="CapRate">Declared coupon cap, or null.</param>
/// <param name="FloorRate">Declared coupon floor, or null.</param>
/// <param name="ObservedFixings">Retained fixings; at most one per reset date.</param>
/// <param name="ForwardCurve">The retained curve of projected fixings (annual fractions), or null when every reset is observed.</param>
/// <param name="SpreadDv01">Meridian's price change for a one-basis-point higher spread, or null when it reported none.</param>
public sealed record BondScheduleFloatingTerms(
    string IndexName,
    DateOnly EconomicDate,
    decimal SpreadBps,
    SecurityCouponRateUnit RateUnit,
    decimal? CapRate,
    decimal? FloorRate,
    IReadOnlyList<BondScheduleObservedFixing> ObservedFixings,
    SecurityForwardCurve? ForwardCurve,
    decimal? SpreadDv01);

/// <summary>
/// One remaining floating coupon as each side resolved it. Rates are annual fractions. The index
/// rate is compared separately from the coupon rate because a cap or floor can hide a wrong index.
/// </summary>
public sealed record BondScheduleFloatingCouponComparison(
    DateOnly ResetDate,
    bool? MeridianObserved,
    bool? IndependentObserved,
    decimal? MeridianIndexRate,
    decimal? IndependentIndexRate,
    decimal? MeridianCouponRate,
    decimal? IndependentCouponRate,
    decimal Tolerance,
    bool Matches)
{
    /// <summary>The spread Meridian reported, in basis points.</summary>
    public decimal? MeridianSpreadBps { get; init; }

    /// <summary>The spread the engine applied, in basis points.</summary>
    public decimal? IndependentSpreadBps { get; init; }
}

/// <summary>
/// One remaining payment date as Meridian and the independent engine generated it. A date present
/// on one side only has null values on the other and never matches. Amounts are per 100 face.
/// </summary>
public sealed record BondScheduleFlowComparison(
    DateOnly? MeridianPaymentDate,
    DateOnly? IndependentPaymentDate,
    decimal? MeridianInterest,
    decimal? IndependentInterest,
    decimal? MeridianPrincipal,
    decimal? IndependentPrincipal,
    decimal Tolerance,
    bool Matches);

/// <summary>
/// An analytical cross-check of schedule generation, coupon amounts, accrued interest and the
/// pricing measures built on them. It never replaces the Meridian result and grants no valuation,
/// posting or trading authority.
/// </summary>
public sealed record BondScheduleIndependentCheckResult(
    BondPricingIndependentCheckStatus Status,
    string Engine,
    string? EngineVersion,
    string Method,
    IReadOnlyList<BondPricingMeasureComparison> Comparisons,
    IReadOnlyList<BondScheduleFlowComparison> CashFlows,
    string? Reason)
{
    public const string Disclaimer =
        "Independent re-derivation from the declared contract terms: the engine generates its own coupon schedule, coupon amounts, accrued interest and discount times, then reprices at Meridian's yield and re-solves the yield from Meridian's clean price. Exercise (call/put) scenarios and yield to worst are not re-derived. It grants no valuation, posting or trading authority.";

    public const string FloatingDisclaimer =
        "Independent re-derivation from the declared floating terms: the engine generates its own schedule, converts the retained fixings, interpolates the retained forward curve, applies the spread, cap and floor, and reprices. Both sides use the same retained fixings and curve points, so agreement says nothing about whether those inputs are right or whether future resets will match them. Caps and floors are compared at intrinsic value, without volatility. It grants no valuation, posting or trading authority.";

    public string Scope { get; init; } = Disclaimer;

    /// <summary>Remaining floating coupons, reset by reset. Omitted for fixed and zero-coupon bonds.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BondScheduleFloatingCouponComparison>? FloatingCoupons { get; init; }

    public static BondScheduleIndependentCheckResult Unavailable(string engine, string? engineVersion, string reason)
        => new(BondPricingIndependentCheckStatus.Unavailable, engine, engineVersion, string.Empty, [], [], reason);

    public static BondScheduleIndependentCheckResult NotComparable(string engine, string? engineVersion, string method, string reason)
        => new(BondPricingIndependentCheckStatus.NotComparable, engine, engineVersion, method, [], [], reason);
}

/// <summary>
/// Rebuilds a fixed, zero-coupon or floating bond from its declared terms with an engine that shares no
/// schedule, day-count, accrual or pricing code with Meridian. Implementations must not throw for
/// unsupported inputs; they return <see cref="BondPricingIndependentCheckStatus.NotComparable"/> or
/// <see cref="BondPricingIndependentCheckStatus.Unavailable"/> with a reason.
/// </summary>
public interface IBondScheduleIndependentCheck
{
    BondScheduleIndependentCheckResult Check(BondScheduleIndependentCheckInput input, CancellationToken ct = default);
}
