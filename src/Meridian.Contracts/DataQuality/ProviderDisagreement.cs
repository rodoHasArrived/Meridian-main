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
/// <param name="ObservedAt">When the comparison detected the difference.</param>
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
    DateTimeOffset ObservedAt);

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
/// <param name="ObservedAt">When the selected disagreement was detected.</param>
/// <param name="AsOf">The instant the question was asked for.</param>
/// <param name="WindowSeconds">How far before <paramref name="AsOf"/> retained disagreements were considered.</param>
/// <param name="DisagreementCount">How many retained disagreements qualified inside the window.</param>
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
    int DisagreementCount);

/// <summary>
/// Answers whether a symbol's live providers were in price disagreement beyond the cross-provider
/// tolerance shortly before an instant. Implementations must be in-memory, non-blocking and never throw
/// for ordinary misses, because the order path consults them at dispatch.
/// </summary>
public interface IProviderDisagreementSource
{
    /// <summary>
    /// The largest qualifying disagreement detected in the window ending at <paramref name="asOf"/>, or
    /// null when none is retained. Null means no retained evidence, not that providers agreed.
    /// Disagreements observed after <paramref name="asOf"/> are never considered.
    /// </summary>
    ProviderDisagreementEvidence? GetDisagreement(string symbol, DateTimeOffset asOf);
}

/// <summary>Retained discrepancies for one symbol and UTC day, read back from durable storage.</summary>
/// <param name="Symbol">Requested symbol.</param>
/// <param name="UtcDate">Requested UTC day (yyyy-MM-dd).</param>
/// <param name="Records">Retained records, oldest first, at most <paramref name="Limit"/>.</param>
/// <param name="Truncated">True when more records were retained than returned.</param>
/// <param name="Limit">Maximum records returned.</param>
/// <param name="RetentionDays">Days of discrepancies the host keeps.</param>
/// <param name="RetentionEnabled">False when the host is not persisting discrepancies.</param>
public sealed record RetainedProviderDiscrepanciesResponse(
    string Symbol,
    string UtcDate,
    IReadOnlyList<ProviderDiscrepancyRecord> Records,
    bool Truncated,
    int Limit,
    int RetentionDays,
    bool RetentionEnabled);
