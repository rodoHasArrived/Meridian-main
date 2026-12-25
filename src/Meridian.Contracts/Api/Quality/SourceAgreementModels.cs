namespace Meridian.Contracts.Api.Quality;

/// <summary>
/// Outcome of comparing what each streaming provider reported for one symbol on one UTC date,
/// returned by <c>GET /api/quality/source-agreement/{symbol}</c>.
/// </summary>
/// <remarks>
/// The statuses describe recorded comparisons only. <see cref="SourceAgreementStatuses.WithinTolerance"/>
/// means no simultaneous observations differed by more than the tolerance; it does not mean any
/// provider's value is correct. No provider is ranked or recommended.
/// </remarks>
public sealed record SourceAgreementResponse(
    string Symbol,
    DateOnly UtcDate,
    string EventType,
    string Status,
    string StatusExplanation,
    int ComparisonsPerformed,
    int AlertingDisagreementCount,
    int InformationalDifferenceCount,
    int DisagreementsReturned,
    IReadOnlyList<SourceAgreementProviderResponse> Providers,
    IReadOnlyList<SourceAgreementDisagreementResponse> Disagreements,
    SourceAgreementMethodResponse Method,
    DateTimeOffset ComparedAt)
{
    /// <summary>Optional UTC trigger hour restricting detail rows only. Status and totals cover the day.</summary>
    public int? UtcHour { get; init; }

    /// <summary>Non-empty UTC hours across all retained differences for this day, before the detail limit.</summary>
    public IReadOnlyList<SourceAgreementHour> Hours { get; init; } = [];

    /// <summary>
    /// Differences saved to disk for the whole UTC day, which survive a restart. Null when this host
    /// saves none. Status and counts above cover only what is still in memory.
    /// </summary>
    public SourceAgreementSavedHistory? Saved { get; init; }
}

/// <summary>Differences saved for one symbol, event type and UTC date.</summary>
/// <param name="RowCount">Matching saved rows, before the returned rows were limited.</param>
/// <param name="UnreadableRows">Rows in the day's file that could not be read, for any symbol.</param>
/// <param name="Rows">Newest first.</param>
public sealed record SourceAgreementSavedHistory(
    int RowCount, int UnreadableRows, IReadOnlyList<SourceAgreementSavedDifference> Rows);

/// <summary>
/// One provider pair's repeated difference in one field over about a minute. The values,
/// difference, tolerance and severity are those of its largest difference.
/// </summary>
/// <param name="Occurrences">How often the monitor found it between <paramref name="FirstAt"/> and <paramref name="LastAt"/>.</param>
/// <param name="LargestAt">Trigger event time of the largest difference.</param>
public sealed record SourceAgreementSavedDifference(
    string Symbol, string Field, string Provider1, string Provider2,
    DateTimeOffset FirstAt, DateTimeOffset LastAt, long Occurrences,
    DateTimeOffset LargestAt, string Value1, string Value2,
    decimal? RelativeDifferencePercent, double? TolerancePercent, string Severity, bool Informational);

/// <summary>Counts of recorded field differences, including repeats, by triggering event time.</summary>
public sealed record SourceAgreementHour(int UtcHour, int AlertCount, int InformationalCount);

/// <summary>Stable status codes for <see cref="SourceAgreementResponse.Status"/>.</summary>
public static class SourceAgreementStatuses
{
    /// <summary>No provider recorded an observation for the symbol, event type and date.</summary>
    public const string NoObservations = "no-observations";

    /// <summary>Exactly one provider recorded observations, so nothing could be compared.</summary>
    public const string SingleSource = "single-source";

    /// <summary>Two or more providers recorded observations, but no pair of observations was ever compared.</summary>
    public const string NoConcurrentObservations = "no-concurrent-observations";

    /// <summary>Observations were compared and no difference above tolerance was recorded.</summary>
    public const string WithinTolerance = "within-tolerance";

    /// <summary>At least one difference above tolerance that raises an alert was recorded.</summary>
    public const string DisagreementRecorded = "disagreement-recorded";
}

/// <summary>Observations one provider contributed on the requested UTC date.</summary>
/// <param name="IntervalsOverGapThreshold">
/// Consecutive observations further apart than <see cref="SourceAgreementMethodResponse.GapThresholdSeconds"/>.
/// Quiet markets also produce such intervals; this is not a count of missing data.
/// </param>
public sealed record SourceAgreementProviderResponse(
    string Provider,
    long ObservationCount,
    DateTimeOffset FirstObservedAt,
    DateTimeOffset LastObservedAt,
    double ObservedSpanSeconds,
    int IntervalsOverGapThreshold);

/// <summary>
/// One recorded difference between two providers' latest observations inside the comparison window.
/// </summary>
/// <param name="Value1">Value reported by <paramref name="Provider1"/>, as recorded (four decimal places).</param>
/// <param name="RelativeDifferencePercent">
/// Absolute difference divided by the larger of the two values, in percent; null when the difference
/// was recorded before relative differences were retained.
/// </param>
/// <param name="TolerancePercent">Tolerance in force when the difference was recorded; null when not retained.</param>
/// <param name="Informational">True when the policy records this difference for information only, not as an alert.</param>
public sealed record SourceAgreementDisagreementResponse(
    DateTimeOffset ObservedAt,
    string Field,
    string Provider1,
    string Value1,
    string Provider2,
    string Value2,
    double AbsoluteDifference,
    decimal? RelativeDifferencePercent,
    double? TolerancePercent,
    string? AssetClass,
    string Severity,
    bool Informational)
{
    /// <summary>Absent on older hosts or when the original pair was not retained.</summary>
    public SourceAgreementInputs? Inputs { get; init; }
}

/// <summary>
/// Monitor inputs in Provider1 and Provider2 order. Times are event instants, which can fall
/// outside the trigger day. Values and absolute time separation are invariant decimal strings.
/// Separation is neither network latency nor evidence that the sources describe the same trade.
/// </summary>
public sealed record SourceAgreementInputs(
    string TriggerProvider,
    DateTimeOffset FirstAt,
    DateTimeOffset SecondAt,
    string FirstValue,
    string SecondValue,
    string AbsoluteDifference,
    string SeparationMilliseconds);

/// <summary>How the comparison was made and how long its evidence is retained.</summary>
public sealed record SourceAgreementMethodResponse(
    int ComparisonWindowSeconds,
    int GapThresholdSeconds,
    int RetentionDays,
    double PriceTolerancePercent,
    double QuoteTolerancePercent,
    double VolumeTolerancePercent,
    string VolumeMode,
    string? AssetClass,
    string Retention);
