using Meridian.Storage.Export;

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

        if (store is PostgresLedgerJournalStore postgres)
            return await ReadBatchAsync(postgres, ledgerBookId, [orderId], fillIds, ct).ConfigureAwait(false);

        var family = new Dictionary<Guid, LedgerJournalEntryRecord>();
        Add(family, await store.QueryAsync(new(LedgerBookId: ledgerBookId, OrderId: orderId), ct).ConfigureAwait(false));
        foreach (var fillId in fillIds.Distinct())
            Add(family, await store.QueryAsync(new(LedgerBookId: ledgerBookId, FillId: fillId), ct).ConfigureAwait(false));

        var postings = family.Keys.ToArray();
        var pending = new Queue<Guid>(postings);
        while (pending.TryDequeue(out var journalId))
        {
            var children = await store.QueryAsync(
                new(LedgerBookId: ledgerBookId, SourceJournalEntryId: journalId), ct).ConfigureAwait(false);
            foreach (var id in Add(family, children))
                pending.Enqueue(id);
        }
        return Project(ledgerBookId, family, postings);
    }

    /// <summary>One authorized book. Expand both tagged and source-linked corrections by generation.</summary>
    public static async Task<IReadOnlyList<LedgerExecutionPosting>> ReadBatchAsync(
        PostgresLedgerJournalStore store, Guid book, IReadOnlyCollection<string> orders,
        IReadOnlyCollection<Guid> fills, CancellationToken ct)
    {
        if (book == Guid.Empty || orders.Count > 100 || fills.Count > 500)
            throw new ArgumentException("Invalid execution evidence scope or page size.");
        var family = new Dictionary<Guid, LedgerJournalEntryRecord>();
        var roots = Add(family, await store.QueryAsync(new(LedgerBookId: book)
        {
            ExecutionOrders = orders.Distinct().ToArray(),
            ExecutionFills = fills.Distinct().ToArray()
        }, ct).ConfigureAwait(false));
        var pending = roots;
        for (var depth = 0; pending.Length > 0; depth++)
        {
            if (depth >= 18)
                throw new InvalidDataException("Correction depth exceeded.");
            pending = Add(family, await store.QueryAsync(new(LedgerBookId: book)
            {
                CorrectionParents = pending
            }, ct).ConfigureAwait(false));
        }
        return Project(book, family, roots);
    }

    private static Guid[] Add(Dictionary<Guid, LedgerJournalEntryRecord> family, IEnumerable<LedgerJournalEntryRecord> records)
    {
        var added = new List<Guid>();
        foreach (var record in records)
        {
            var id = record.Entry.JournalEntryId;
            if (family.TryAdd(id, record))
                added.Add(id);
            else if (family[id] != record && !System.Text.Json.JsonElement.DeepEquals(
                System.Text.Json.JsonSerializer.SerializeToElement(family[id], LedgerJournalExportJsonContext.Default.LedgerJournalEntryRecord),
                System.Text.Json.JsonSerializer.SerializeToElement(record, LedgerJournalExportJsonContext.Default.LedgerJournalEntryRecord)))
                throw new InvalidDataException("Conflicting retained journal.");
            if (family.Count > 1000)
                throw new InvalidDataException("Execution journal read limit exceeded.");
        }
        return added.ToArray();
    }

    private static LedgerExecutionPosting[] Project(Guid ledgerBookId,
        Dictionary<Guid, LedgerJournalEntryRecord> family, Guid[] postings)
    {
        if (family.Values.Any(record => LedgerCorrectionLineage.CorrectionTarget(record) is { } predecessor
            && !family.ContainsKey(predecessor)))
            throw new InvalidDataException("Missing correction predecessor.");
        var lineage = LedgerCorrectionLineage.Build(ledgerBookId, family);
        return postings
            .Where(id => lineage.ReversalOf(id) is null)
            .Select(id => new LedgerExecutionPosting(family[id], lineage.ReversedBy(id)))
            .ToArray();
    }
}
