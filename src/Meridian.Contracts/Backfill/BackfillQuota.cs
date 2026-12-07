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
    IReadOnlyList<string>? ProvidersThatReturnedBars = null);

public sealed record BackfillSubmissionReceipt(
    string ExecutionId,
    string Status,
    string Provider,
    DateTimeOffset ScheduledAt,
    BackfillQuotaEstimate Quota);
