using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

/// <summary>Yield rates are annual fractions: 0.05 means five percent.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BondYieldConvention>))]
public enum BondYieldConvention
{
    /// <summary>Nominal annual yield compounded at the contractual coupon frequency.</summary>
    NominalPeriodic,
    /// <summary>Annual effective yield on Actual/365 Fixed time.</summary>
    AnnualEffective,
    /// <summary>Simple annual yield on Actual/365 Fixed time.</summary>
    Simple
}

/// <summary>Exactly one of clean price per 100 face or annual yield must be supplied.</summary>
public sealed record BondAnalyticsRequest(
    Guid SecurityId,
    BondCalculationContext Context,
    decimal? CleanPrice = null,
    decimal? Yield = null,
    BondYieldConvention? YieldConvention = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CalculationVersion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SelectionReceiptId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PriceAccountId { get; init; }

    /// <summary>
    /// The <c>SecurityTerms</c> content hash a retained receipt recorded, supplied when replaying it.
    /// It is reported only when it equals the pre-invariant raw-text hash of exactly the terms resolved
    /// now (<see cref="BondSecurityTermsDigest.Resolve"/>); otherwise the canonical hash is reported, so
    /// it can never make changed terms verify.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetainedSecurityTermsSha256 { get; init; }

    /// <summary>
    /// Opt-in: also re-derive the reported pricing measures with the registered independent engine
    /// (<see cref="IBondPricingIndependentCheck"/>). Never changes the Meridian figures.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeIndependentCheck { get; init; }
}

public sealed record BondAnalyticsBlocker(string Code, string Reason);

/// <summary>Cash per 100 face; identity depends on unadjusted contractual period dates.</summary>
public sealed record BondAnalyticsCashFlow(
    Guid FlowId,
    DateOnly PaymentDate,
    DateOnly AccrualStart,
    DateOnly AccrualEnd,
    decimal Interest,
    decimal Principal,
    decimal TimeInYears)
{
    /// <summary>Resolved floating-coupon inputs. Omitted for fixed and zero-coupon models.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BondAnalyticsFloatingCoupon? FloatingCoupon { get; init; }
}

/// <summary>
/// Inputs used for one floating coupon, not a separate pricing model. Index and coupon rates are
/// annual fractions; spread is in basis points. CouponRate includes the retained cap and floor.
/// IsObserved follows the economic cutoff, while settlement governs cash-flow entitlement.
/// Source names the retained reset schedule, sourced current fixing, or forward curve; the result's
/// Inputs identify the exact retained security and curve versions or content hashes.
/// </summary>
public sealed record BondAnalyticsFloatingCoupon(
    DateOnly ResetDate,
    bool IsObserved,
    string IndexName,
    decimal IndexRate,
    decimal SpreadBps,
    decimal CouponRate,
    string Source);

/// <summary>Contractual exercise scenario, not an exercise forecast or trading instruction.</summary>
public sealed record BondExerciseYield(
    string Kind,
    DateOnly ExerciseDate,
    decimal RedemptionPrice,
    decimal Yield,
    DateOnly? LatestNoticeDate,
    DateOnly? EarliestNoticeDate = null);

public sealed record BondOperationCapability(string Operation, bool Supported, string? Reason = null);

/// <summary>Every tied issuer-controlled or maturity scenario determining yield to worst.</summary>
public sealed record BondGoverningYieldScenario(string Kind, DateOnly Date, decimal Yield);

/// <summary>
/// All prices, accrued interest and DV01 are per 100 face; yields are annual fractions and
/// durations are years. Blocked results contain no calculated metrics.
/// </summary>
public sealed record BondAnalyticsResult(
    Guid SecurityId,
    string Currency,
    string ModelVersion,
    BondCalculationContext Context,
    BondYieldConvention? YieldConvention,
    decimal? CleanPrice,
    decimal? DirtyPrice,
    decimal? AccruedInterest,
    decimal? YieldToMaturity,
    decimal? CurrentYield,
    decimal? MacaulayDuration,
    decimal? ModifiedDuration,
    decimal? Convexity,
    decimal? Dv01,
    decimal? YieldToWorst,
    IReadOnlyList<BondAnalyticsCashFlow> CashFlows,
    IReadOnlyList<BondExerciseYield> ExerciseYields,
    IReadOnlyList<BondCalculationInput> Inputs,
    IReadOnlyList<BondAnalyticsBlocker> Blockers,
    IReadOnlyList<BondOperationCapability> Capabilities,
    IReadOnlyList<string> Diagnostics)
{
    /// <summary>Explicit maturity and exercise alternatives, including all ties for the issuer-controlled worst yield.</summary>
    public IReadOnlyList<BondExerciseYield> RedemptionScenarios { get; init; } = [];
    public IReadOnlyList<BondExerciseYield> YieldToWorstScenarios { get; init; } = [];
    public bool IsBlocked => Blockers.Count > 0;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? MaturityDate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BondGoverningYieldScenario>? GoverningYieldScenarios { get; init; }

    /// <summary>
    /// Floating-rate analytics only: the dirty-price change per 100 face for a one-basis-point increase in the
    /// coupon spread, repriced at the unchanged projected-flow yield. Omitted for fixed and zero-coupon models.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SpreadDv01 { get; init; }

    /// <summary>
    /// Present only when <see cref="BondAnalyticsRequest.IncludeIndependentCheck"/> was requested on an
    /// unblocked result. An analytical cross-check; the Meridian measures above remain authoritative.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BondPricingIndependentCheckResult? IndependentCheck { get; init; }

    /// <summary>
    /// Present only when <see cref="BondAnalyticsRequest.IncludeIndependentCheck"/> was requested on an
    /// unblocked result: the schedule-level check that rebuilds the bond from its declared terms and
    /// compares cash flows, accrued interest and pricing measures. The Meridian figures remain authoritative.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BondScheduleIndependentCheckResult? IndependentScheduleCheck { get; init; }
}
