using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;

namespace Meridian.Contracts.FixedIncome;

/// <summary>
/// The declared contract terms a fixed or zero-coupon bond was priced from, together with what
/// Meridian reported. Unlike <see cref="BondPricingIndependentCheckInput"/>, this carries the
/// declared schedule specification rather than Meridian's generated periods, so the independent
/// engine builds its own schedule, coupons, accrued interest and year fractions.
/// </summary>
/// <param name="IssueDate">Retained issue date (the declared schedule's effective date).</param>
/// <param name="MaturityDate">Retained maturity date.</param>
/// <param name="SettlementDate">Settlement date the analytics were priced for.</param>
/// <param name="AnnualCouponRate">Coupon as an annual fraction (0.05 is five percent); zero for zero-coupon bonds.</param>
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

    public string Scope { get; init; } = Disclaimer;

    public static BondScheduleIndependentCheckResult Unavailable(string engine, string? engineVersion, string reason)
        => new(BondPricingIndependentCheckStatus.Unavailable, engine, engineVersion, string.Empty, [], [], reason);

    public static BondScheduleIndependentCheckResult NotComparable(string engine, string? engineVersion, string method, string reason)
        => new(BondPricingIndependentCheckStatus.NotComparable, engine, engineVersion, method, [], [], reason);
}

/// <summary>
/// Rebuilds a fixed or zero-coupon bond from its declared terms with an engine that shares no
/// schedule, day-count, accrual or pricing code with Meridian. Implementations must not throw for
/// unsupported inputs; they return <see cref="BondPricingIndependentCheckStatus.NotComparable"/> or
/// <see cref="BondPricingIndependentCheckStatus.Unavailable"/> with a reason.
/// </summary>
public interface IBondScheduleIndependentCheck
{
    BondScheduleIndependentCheckResult Check(BondScheduleIndependentCheckInput input, CancellationToken ct = default);
}
