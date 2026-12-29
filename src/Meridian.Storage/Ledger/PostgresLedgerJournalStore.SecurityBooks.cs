namespace Meridian.Storage.Ledger;

/// <summary>
/// Security Master review P4: the ledger books that have held a lot of a security, so an unscoped
/// Security Master revision routes its restatement check to every book it could have touched.
/// </summary>
public sealed partial class PostgresLedgerJournalStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListLedgerBookIdsHoldingSecurityAsync(Guid securityId, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select distinct ledger_book_id
            from {Qualified("tax_lots")}
            where security_id = @security_id
            order by ledger_book_id;
            """;
        command.Parameters.AddWithValue("security_id", securityId);
        var books = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            books.Add(reader.GetGuid(0));
        }

        return books;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerUnidentifiedLotGroup>> ListUnidentifiedTaxLotGroupsAsync(
        IReadOnlyList<Guid> ledgerBookIds, DateOnly openOnOrAfter, DateOnly acquiredOnOrBefore, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select distinct ledger_book_id, nullif(btrim(symbol), ''), account_security_id
            from {Qualified("tax_lots")}
            where ledger_book_id = any(@books)
              and security_id is null
              and acquired_date <= @acquired_by
              and (open_quantity > 0 or updated_at >= @open_from);
            """;
        command.Parameters.AddWithValue("books", ledgerBookIds.ToArray());
        command.Parameters.AddWithValue("acquired_by", acquiredOnOrBefore);
        command.Parameters.AddWithValue("open_from", openOnOrAfter.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        var groups = new List<LedgerUnidentifiedLotGroup>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            groups.Add(new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        }

        return groups;
    }
}
