namespace Meridian.Contracts.DataQuality;

/// <summary>
/// One live cross-provider discrepancy as it was retained: the two providers' values for one field
/// of one symbol, the measured relative difference and the tolerance in force when it was detected.
/// </summary>
/// <remarks>
/// A record exists only because the streaming comparison found the difference above the tolerance
/// resolved for the symbol's asset class at detection time. Absence of records never establishes
/// that providers agreed: they may not have been compared at all.
/// </remarks>
/// <param name="Symbol">Market-data symbol, upper-cased.</param>
/// <param name="EventType"><c>Trade</c> or <c>Quote</c>.</param>
/// <param name="Field">Compared field, for example <c>Price</c>, <c>BidPrice</c>, <c>AskPrice</c> or <c>Volume</c>.</param>
/// <param name="DiscrepancyType">Comparison classification, for example <c>PriceDifference</c>.</param>
/// <param name="Provider1">First provider of the compared pair.</param>
/// <param name="Provider2">Second provider of the compared pair.</param>
/// <param name="Value1">First provider's value as an invariant decimal string.</param>
/// <param name="Value2">Second provider's value as an invariant decimal string.</param>
/// <param name="RelativeDifferencePercent">Absolute difference over the larger value, in percent; null when not measured.</param>
/// <param name="TolerancePercent">Tolerance the difference exceeded, in percent; null when not recorded.</param>
/// <param name="AssetClass">Asset class used to resolve the tolerance; null for the base thresholds.</param>
/// <param name="IsInformational">True when the policy reports this kind of difference for information only.</param>
/// <param name="Severity">Severity label assigned by the comparison.</param>
/// <param name="ObservedAt">
/// Event time of the compared observation, as stamped by the provider feed. Evidence only: it is on
/// the providers' clock, so retention, day files and the dispute window never read it.
/// </param>
/// <param name="RecordedAt">
/// When this host received the discrepancy, on the retaining store's clock. Retention, the UTC day file
/// a record lands in, pruning and the "in dispute as of T" window all use this one clock. Null on lines
/// written before receipt time was retained; readers then fall back to <paramref name="ObservedAt"/>
/// (see <see cref="ProviderDiscrepancyRecordTime.ReceivedAt"/>), which is the clock those lines were
/// filed and pruned by.
/// </param>
public sealed record ProviderDiscrepancyRecord(
    string Symbol,
    string EventType,
    string Field,
    string DiscrepancyType,
    string Provider1,
    string Provider2,
    string Value1,
    string Value2,
    decimal? RelativeDifferencePercent,
    double? TolerancePercent,
    string? AssetClass,
    bool IsInformational,
    string Severity,
    DateTimeOffset ObservedAt,
    DateTimeOffset? RecordedAt = null);

/// <summary>Receipt-clock helpers for <see cref="ProviderDiscrepancyRecord"/>.</summary>
public static class ProviderDiscrepancyRecordTime
{
    /// <summary>
    /// The record's receipt time: <see cref="ProviderDiscrepancyRecord.RecordedAt"/>, or
    /// <see cref="ProviderDiscrepancyRecord.ObservedAt"/> for lines retained before receipt time was stamped.
    /// </summary>
    public static DateTimeOffset ReceivedAt(this ProviderDiscrepancyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.RecordedAt ?? record.ObservedAt;
    }
}

/// <summary>
/// Evidence that two providers disagreed on a symbol's price beyond tolerance shortly before an instant.
/// Display-only: it annotates orders and grants or withholds no authority.
/// </summary>
/// <param name="Symbol">Market-data symbol the evidence is about.</param>
/// <param name="Field">Price field that disagreed (<c>Price</c>, <c>BidPrice</c> or <c>AskPrice</c>).</param>
/// <param name="Provider1">First provider of the disagreeing pair.</param>
/// <param name="Provider2">Second provider of the disagreeing pair.</param>
/// <param name="MagnitudeBasisPoints">Relative difference in basis points (percent times 100).</param>
/// <param name="TolerancePercent">Tolerance in force at the time of the query for this field and asset class.</param>
/// <param name="AssetClass">Asset class used to resolve the tolerance; null for the base thresholds.</param>
/// <param name="ObservedAt">Provider event time of the selected disagreement (evidence only).</param>
/// <param name="AsOf">The instant the question was asked for, on the host's receipt clock.</param>
/// <param name="WindowSeconds">How far before <paramref name="AsOf"/> retained disagreements were considered.</param>
/// <param name="DisagreementCount">How many retained disagreements qualified inside the window.</param>
/// <param name="RecordedAt">
/// When the host received the selected disagreement, on the same clock as <paramref name="AsOf"/>; null on
/// evidence recorded before receipt time was retained.
/// </param>
public sealed record ProviderDisagreementEvidence(
    string Symbol,
    string Field,
    string Provider1,
    string Provider2,
    decimal MagnitudeBasisPoints,
    double TolerancePercent,
    string? AssetClass,
    DateTimeOffset ObservedAt,
    DateTimeOffset AsOf,
    int WindowSeconds,
    int DisagreementCount,
    DateTimeOffset? RecordedAt = null);

/// <summary>
/// Answers whether a symbol's live providers were in price disagreement beyond the cross-provider
/// tolerance shortly before an instant. Implementations must be in-memory, non-blocking and never throw
/// for ordinary misses, because the order path consults them at dispatch.
/// </summary>
public interface IProviderDisagreementSource
{
    /// <summary>
    /// The largest qualifying disagreement received in the window ending at <paramref name="asOf"/>, or
    /// null when none is retained. Null means no retained evidence, not that providers agreed.
    /// <paramref name="asOf"/> is on the host's receipt clock (when discrepancies were received, not the
    /// providers' event time); disagreements received after it are never considered.
    /// </summary>
    ProviderDisagreementEvidence? GetDisagreement(string symbol, DateTimeOffset asOf);

    /// <summary>
    /// <see cref="GetDisagreement"/> as of the source's own receipt clock now. Callers that have no clock
    /// of their own (the order path) use this so the instant and the retained receipt times share one clock.
    /// </summary>
    ProviderDisagreementEvidence? GetCurrentDisagreement(string symbol) => GetDisagreement(symbol, DateTimeOffset.UtcNow);

    /// <summary>
    /// <see cref="GetCurrentDisagreement"/>, but distinguishing a lookup that answered (with or without
    /// evidence) from one that failed. <see cref="GetDisagreement"/> implementations may swallow their own
    /// failures and return null; this is how a caller learns the null was not an answer.
    /// </summary>
    ProviderDisagreementLookup LookUpCurrentDisagreement(string symbol)
    {
        try
        {
            return ProviderDisagreementLookup.Answered(GetCurrentDisagreement(symbol));
        }
        catch (Exception)
        {
            return ProviderDisagreementLookup.Failed;
        }
    }
}

/// <summary>Result of asking a disagreement source about one symbol now.</summary>
/// <param name="Succeeded">False when the lookup failed, so <paramref name="Evidence"/> being null says nothing.</param>
/// <param name="Evidence">The qualifying disagreement; null when none was retained or the lookup failed.</param>
public sealed record ProviderDisagreementLookup(bool Succeeded, ProviderDisagreementEvidence? Evidence)
{
    /// <summary>The lookup failed; no answer is available.</summary>
    public static ProviderDisagreementLookup Failed { get; } = new(false, null);

    /// <summary>The lookup answered with <paramref name="evidence"/> (null: nothing retained).</summary>
    public static ProviderDisagreementLookup Answered(ProviderDisagreementEvidence? evidence) => new(true, evidence);
}

/// <summary>Retained discrepancies for one symbol and UTC day, read back from durable storage.</summary>
/// <param name="Symbol">Requested symbol.</param>
/// <param name="UtcDate">Requested UTC day (yyyy-MM-dd).</param>
/// <param name="Records">Retained records, oldest first, at most <paramref name="Limit"/>.</param>
/// <param name="Truncated">True when more records were retained than returned.</param>
/// <param name="Limit">Maximum records returned.</param>
/// <param name="RetentionDays">Days of discrepancies the host keeps.</param>
/// <param name="RetentionEnabled">False when the host is not persisting discrepancies.</param>
/// <param name="Coverage">
/// When the host was retaining for this day and what it lost; null when the host does not retain or
/// predates coverage reporting. Hours outside the covered intervals were never watched, so an empty
/// hour there means "not covered", not "no disagreement".
/// </param>
public sealed record RetainedProviderDiscrepanciesResponse(
    string Symbol,
    string UtcDate,
    IReadOnlyList<ProviderDiscrepancyRecord> Records,
    bool Truncated,
    int Limit,
    int RetentionDays,
    bool RetentionEnabled,
    RetainedDiscrepancyCoverage? Coverage = null);

/// <summary>
/// Which part of one UTC day the discrepancy store was attached to a running comparison and writing,
/// on its receipt clock, and what it could not keep.
/// </summary>
/// <param name="Known">
/// False when nothing is recorded about the day: the store was not running, or the day was retained
/// before coverage was recorded. Every hour without records is then "not covered".
/// </param>
/// <param name="FirstCoveredAt">Start of the earliest covered interval; null when none.</param>
/// <param name="LastCoveredAt">End of the latest covered interval; null when none.</param>
/// <param name="Intervals">Covered intervals, oldest first, non-overlapping, clipped to the day.</param>
/// <param name="DroppedCount">Discrepancies received this day that were not written (full queue, day cap or write failure).</param>
/// <param name="DroppedHoursUtc">UTC hours (0-23) in which at least one discrepancy was dropped.</param>
/// <param name="DayCapReached">True when the per-day record cap dropped at least one discrepancy.</param>
/// <param name="DayCapReachedAt">Receipt time of the first discrepancy the day cap dropped; nothing after it was kept.</param>
public sealed record RetainedDiscrepancyCoverage(
    bool Known,
    DateTimeOffset? FirstCoveredAt,
    DateTimeOffset? LastCoveredAt,
    IReadOnlyList<RetainedDiscrepancyCoverageInterval> Intervals,
    long DroppedCount,
    IReadOnlyList<int> DroppedHoursUtc,
    bool DayCapReached,
    DateTimeOffset? DayCapReachedAt)
{
    /// <summary>Nothing is recorded about the day.</summary>
    public static RetainedDiscrepancyCoverage Unknown { get; } = new(false, null, null, [], 0, [], false, null);
}

/// <summary>One covered interval <c>[From, To]</c> on the store's receipt clock.</summary>
public sealed record RetainedDiscrepancyCoverageInterval(DateTimeOffset From, DateTimeOffset To);
