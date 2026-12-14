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
            select je.source_event_id,
                   je.journal_entry_id,
                   je.aggregate_id,
                   je.posting_kind
            from {Qualified("journal_entries")} je
            join {Qualified("accounting_periods")} p on p.period_id = je.period_id
            where p.ledger_book_id = @ledger_book_id
              and je.source_event_id is not null
              and je.source_event_id in (
                  select je2.source_event_id
                  from {Qualified("journal_entries")} je2
                  join {Qualified("accounting_periods")} p2 on p2.period_id = je2.period_id
                  where p2.ledger_book_id = @ledger_book_id
                    and je2.source_event_id is not null
                  group by je2.source_event_id
                  having count(*) > 1)
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        ApplyTenantReadFilter(command, "p.tenant_id", ResolveCallerTenant());
        command.CommandText += " order by je.source_event_id, je.journal_entry_id";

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
