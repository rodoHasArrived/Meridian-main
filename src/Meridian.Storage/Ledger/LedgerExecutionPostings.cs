namespace Meridian.Storage.Ledger;

/// <summary>One journal posted from an execution fill, and whether the book still carries it.</summary>
/// <param name="Record">The retained journal.</param>
/// <param name="ReversedBy">The reversal that currently cancels it; null while it is in effect.</param>
public sealed record LedgerExecutionPosting(LedgerJournalEntryRecord Record, Guid? ReversedBy);

/// <summary>
/// Reads the journals one ledger book posted from an order's fills, by the fill and order identifiers
/// each posting recorded. Nothing is matched by symbol, amount or time. A read; it posts nothing.
/// </summary>
public static class LedgerExecutionPostings
{
    /// <summary>
    /// Reads the postings for <paramref name="orderId"/> and each of <paramref name="fillIds"/>.
    /// Automated fill accounting records the fill but not the order, so both are needed. The caller
    /// must already have authorized the ledger book, and bounds the number of fills.
    /// </summary>
    public static async Task<IReadOnlyList<LedgerExecutionPosting>> ReadAsync(
        ILedgerJournalStore store,
        Guid ledgerBookId,
        string orderId,
        IReadOnlyCollection<Guid> fillIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);
        ArgumentNullException.ThrowIfNull(fillIds);
        if (ledgerBookId == Guid.Empty)
            throw new ArgumentException("A ledger book is required.", nameof(ledgerBookId));

        var family = new Dictionary<Guid, LedgerJournalEntryRecord>();
        void Add(IEnumerable<LedgerJournalEntryRecord> records)
        {
            foreach (var record in records)
                family.TryAdd(record.Entry.JournalEntryId, record);
        }

        Add(await store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, OrderId: orderId), ct).ConfigureAwait(false));
        foreach (var fillId in fillIds.Distinct())
        {
            if (family.Values.All(record => record.Entry.Metadata.FillId != fillId))
                Add(await store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, FillId: fillId), ct).ConfigureAwait(false));
        }

        // A reversal keeps the journal it reverses as its source and need not repeat the fill, so the
        // corrections of each posting are followed too, and theirs: a reversed reversal reinstates it.
        var postings = family.Keys.ToArray();
        var pending = new Queue<Guid>(postings);
        while (pending.TryDequeue(out var journalId))
        {
            foreach (var correction in await store.QueryAsync(
                new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, SourceJournalEntryId: journalId), ct).ConfigureAwait(false))
            {
                if (family.TryAdd(correction.Entry.JournalEntryId, correction))
                    pending.Enqueue(correction.Entry.JournalEntryId);
            }
        }

        var lineage = LedgerCorrectionLineage.Build(ledgerBookId, family);
        return postings
            .Where(id => lineage.ReversalOf(id) is null)
            .Select(id => new LedgerExecutionPosting(family[id], lineage.ReversedBy(id)))
            .ToArray();
    }
}
