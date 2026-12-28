namespace Meridian.Storage.AssetOperations;

public sealed partial class PostgresAssetOperationsProjectionStore
{
    public async Task<IReadOnlyList<Guid>> ListBooksUsingSecurityVersionAsync(
        Guid securityId, long securityVersion, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select distinct ledger_book_id
            from {Qualified("asset_accounting_event_projections")}
            where security_id = @security_id and expected_security_version = @security_version
            order by ledger_book_id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        command.Parameters.AddWithValue("security_version", securityVersion);
        var books = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            books.Add(reader.GetGuid(0));
        return books;
    }

    public async Task<IReadOnlyList<AssetAccountingEventRevisionUse>> ListBySecurityVersionAsync(
        Guid securityId, long securityVersion, IReadOnlyCollection<Guid> ledgerBookIds, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ledgerBookIds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (ledgerBookIds.Count == 0)
            return [];
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The latest lifecycle version that used this security version stands for the event.
        command.CommandText =
            $"""
            select event_id, event_version, spine_version, event_kind, ledger_book_id, effective_date, posted_journal_entry_id, stage
            from (
                select distinct on (event_id, event_version)
                    event_id, event_version, spine_version, event_kind, ledger_book_id, effective_date, posted_journal_entry_id,
                    payload -> 'stages' -> -1 ->> 'stage' as stage
                from {Qualified("asset_accounting_event_projections")}
                where security_id = @security_id and expected_security_version = @security_version
                    and ledger_book_id = any(@books)
                order by event_id, event_version, spine_version desc) latest
            order by effective_date desc, event_id, event_version
            limit @limit;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        command.Parameters.AddWithValue("security_version", securityVersion);
        command.Parameters.AddWithValue("books", ledgerBookIds.ToArray());
        command.Parameters.AddWithValue("limit", limit);
        var events = new List<AssetAccountingEventRevisionUse>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            events.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3), reader.GetGuid(4),
                reader.GetFieldValue<DateOnly>(5), reader.IsDBNull(6) ? null : reader.GetGuid(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return events;
    }
}
