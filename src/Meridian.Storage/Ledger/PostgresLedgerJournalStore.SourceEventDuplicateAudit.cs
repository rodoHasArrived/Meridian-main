using System.Data;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerSourceEventDuplicateAudit
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerSourceEventDuplicateGroup>> ListBookSourceEventDuplicatesAsync(
        Guid ledgerBookId,
        CancellationToken ct = default)
    {
        if (ledgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(ledgerBookId));

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // A journal belongs to a book through a period that book owns.
        command.CommandText =
            $"""
            with visible as (
                select je.source_event_id, je.journal_entry_id, je.aggregate_id, je.posting_kind,
                       count(*) over (partition by je.source_event_id) as occurrences
                from {Qualified("journal_entries")} je
                join {Qualified("accounting_periods")} p on p.period_id = je.period_id
                where p.ledger_book_id = @ledger_book_id and je.source_event_id is not null
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        ApplyBookScopedReadFilter(command, "p", ResolveCallerTenant());
        // Count after scoping. A foreign period must not reveal the existence of a duplicate.
        command.CommandText += """
            )
            select source_event_id, journal_entry_id, aggregate_id, posting_kind
            from visible where occurrences > 1 order by source_event_id, journal_entry_id;
            """;

        var rows = new List<(Guid SourceEventId, Guid JournalEntryId, Guid AggregateId, string PostingKind)>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3)));
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return rows
            .GroupBy(static row => row.SourceEventId)
            .Select(group => new LedgerSourceEventDuplicateGroup(
                ledgerBookId,
                group.Key,
                LedgerSourceEventDuplicateClassifier.Classify(group.Select(static row => (row.AggregateId, row.PostingKind)).ToArray()),
                group.Select(static row => row.JournalEntryId).ToArray(),
                group.Select(static row => row.AggregateId).Distinct().Order().ToArray(),
                group.Select(static row => row.PostingKind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()))
            .ToArray();
    }
}
