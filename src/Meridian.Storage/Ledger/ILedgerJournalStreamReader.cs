namespace Meridian.Storage.Ledger;

/// <summary>
/// Optional read capability for consumers that can process one complete journal at a time.
/// </summary>
public interface ILedgerJournalStreamReader
{
    /// <summary>
    /// Uses the filters, tenant scope, ordering and investigation limits of
    /// <see cref="ILedgerJournalStore.QueryAsync"/>. A line filter selects the whole journal.
    /// </summary>
    /// <remarks>
    /// Each enumeration uses one statement snapshot and holds a connection until disposed.
    /// Use await foreach, dispose promptly on early exit and pass a cancellation token.
    /// Keep the same caller scope for the entire enumeration. Reader memory scales with
    /// the largest journal. Retaining previously yielded records is the consumer's choice.
    /// </remarks>
    IAsyncEnumerable<LedgerJournalEntryRecord> StreamAsync(
        LedgerJournalEntryQuery query, CancellationToken ct = default);

    /// <summary>
    /// Streams the population of <see cref="ILedgerJournalStore.GetByAggregateAsync"/>,
    /// optionally restricted to a source event. In a tenantless, deployment-scoped
    /// store this includes retained journals whose legacy period is unavailable.
    /// Tenant-aware stores always check the retained period.
    /// </summary>
    IAsyncEnumerable<LedgerJournalEntryRecord> StreamByAggregateAsync(
        Guid aggregateId, Guid? sourceEventId = null, CancellationToken ct = default);
}
