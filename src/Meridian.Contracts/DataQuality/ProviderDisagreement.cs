namespace Meridian.Contracts.DataQuality;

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
