namespace Meridian.Contracts.Backfill;

/// <summary>Estimate based on the historical adapter's quota and local observations.</summary>
public sealed record BackfillQuotaEstimate(
    long? ExpectedRequests,
    int? RequestsPerWindow,
    double? WindowSeconds,
    int? ObservedRemainingRequests,
    DateTimeOffset? ObservedAt,
    DateTimeOffset? ResetAt,
    int? BackfillRequestsPerWindow,
    int? BackfillRemainingRequests,
    int ReservedHeadroomPercent,
    int? MaxConcurrentRequests,
    double? EstimatedDurationSeconds,
    bool ExceedsBudget,
    string Uncertainty)
{
    public string QuotaUnit { get; init; } = "requests";
    public int? DailyLimit { get; init; }
    public int? DailyBackfillAllowance { get; init; }
    public int? ObservedDailyRemaining { get; init; }
    public DateTimeOffset? DailyResetAt { get; init; }

    /// <summary>
    /// Allowance already promised to outstanding workstation jobs for the same provider and day.
    /// Null when the provider quota is unknown or the plan was not evaluated against the queue.
    /// </summary>
    public BackfillQuotaCommitment? QueuedCommitment { get; init; }

    /// <summary>
    /// Modeled monetary cost of this plan under the operator-declared pricing plan in effect when the
    /// estimate was made. Null when no usable plan is declared; see <see cref="ModeledCostUnavailableReason"/>.
    /// The terms are snapshotted here so later pricing changes never recalculate a retained estimate.
    /// </summary>
    public AcquisitionCostEstimate? ModeledCost { get; init; }

    /// <summary>Why <see cref="ModeledCost"/> is absent, when a reason is known.</summary>
    public string? ModeledCostUnavailableReason { get; init; }
}

/// <summary>
/// Provider allowance committed by outstanding workstation jobs in one UTC day. The committed
/// units are the estimates retained at submission. They are not provider-confirmed consumption.
/// </summary>
/// <param name="Period">UTC day in which this plan would run.</param>
/// <param name="OutstandingJobCount">Pending or running jobs for the same provider and workspace in that day.</param>
/// <param name="RunningJobCount">Outstanding jobs already running, counted at their full estimate.</param>
/// <param name="CommittedUnits">Sum of the outstanding jobs' estimated requests or credits.</param>
/// <param name="UnestimatedJobCount">Outstanding jobs without a comparable estimate; the commitment is then a lower bound.</param>
/// <param name="DailyRemainingAfterCommitments">Daily backfill allowance left for this plan, or null when no daily limit is known.</param>
/// <param name="Enforced">True when the provider administrator refuses submissions over the daily allowance.</param>
/// <param name="WouldBeRefused">True when an enforced allowance would refuse this plan at submission.</param>
/// <param name="Basis">Plain-language method and limitations.</param>
public sealed record BackfillQuotaCommitment(
    DateOnly Period,
    int OutstandingJobCount,
    int RunningJobCount,
    long CommittedUnits,
    int UnestimatedJobCount,
    int? DailyRemainingAfterCommitments,
    bool Enforced,
    bool WouldBeRefused,
    string Basis);


/// <summary>
/// A modeled (never invoiced) acquisition cost under one declared pricing-plan revision. Amounts are in
/// <see cref="Currency"/>. The fixed subscription fee is reported for the period total only and is
/// never part of the incremental charge. Unknown inputs widen the bounds instead of being treated as zero.
/// </summary>
public sealed record AcquisitionCostEstimate(
    string ProviderId,
    string PlanName,
    string Currency,
    string BillingPeriod,
    string UsageUnit,
    string Verification,
    string? SourceUrl,
    DateOnly? PlanEffectiveFrom,
    DateOnly? PlanEffectiveTo,
    long ProposedRequests,
    int UnitsPerRequest,
    long ProposedUnits,
    long? IncludedUnitsPerPeriod,
    long? UnitsUsedBeforeAcquisition,
    string UsageSource,
    DateTimeOffset? UsageAsOf,
    long? IncludedUnitsRemaining,
    long UnitsBeyondAllowanceMinimum,
    long UnitsBeyondAllowanceMaximum,
    bool OverageAllowed,
    decimal? FixedFeePerPeriod,
    decimal? OverageUnitPrice,
    decimal? IncrementalCharge,
    decimal IncrementalChargeLowerBound,
    decimal? IncrementalChargeUpperBound,
    long UnpricedUnits,
    decimal? ModeledPeriodTotal,
    decimal ModeledPeriodTotalKnownPortion,
    bool ExceedsPlanAllowance,
    bool MayExceedPlanAllowance,
    bool IsComplete,
    IReadOnlyList<string> Assumptions);

public sealed record BackfillThrottleEvent(string Provider, string Reason, DateTimeOffset ObservedAt, double? WaitSeconds);

/// <summary>Observed adapter activity and variance against the estimate retained at submission.</summary>
public sealed record BackfillQuotaReceipt(
    BackfillQuotaEstimate Estimate,
    IReadOnlyList<string> ObservedProviders,
    long? ActualRequests,
    double ActualDurationSeconds,
    long? RequestVariance,
    double? DurationVarianceSeconds,
    int ThrottlingEventCount,
    IReadOnlyList<BackfillThrottleEvent> ThrottlingEvents,
    IReadOnlyList<string>? ProvidersThatReturnedBars = null)
{
    /// <summary>
    /// The submission-time cost model re-applied to <see cref="ActualRequests"/> with the same snapshotted
    /// terms. Null when no cost was modeled at submission or the request count is incomplete.
    /// </summary>
    public AcquisitionCostEstimate? ObservedModeledCost { get; init; }
}

public sealed record BackfillSubmissionReceipt(
    string ExecutionId,
    string Status,
    string Provider,
    DateTimeOffset ScheduledAt,
    BackfillQuotaEstimate Quota);
