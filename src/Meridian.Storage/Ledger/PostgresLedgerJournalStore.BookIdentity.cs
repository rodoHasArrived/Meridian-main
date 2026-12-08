using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerBookIdentityHistory
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerBookIdentityRevisionRecord>> ListLedgerBookIdentityRevisionsAsync(
        Guid ledgerBookId,
        CancellationToken ct = default)
    {
        if (ledgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(ledgerBookId));

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select ledger_book_id,
                   revision_no,
                   change_kind,
                   fund_profile_id,
                   fund_structure_node_id,
                   fund_structure_node_kind,
                   base_currency,
                   accounting_basis,
                   accounting_policy_id,
                   accounting_policy_version,
                   prior_accounting_policy_id,
                   prior_accounting_policy_version,
                   retained_journal_count,
                   recorded_at_utc
            from {Qualified("ledger_book_identity_revisions")}
            where ledger_book_id = @ledger_book_id
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        ApplyTenantReadFilter(command, "tenant_id", ResolveCallerTenant());
        command.CommandText += " order by revision_no";

        var revisions = new List<LedgerBookIdentityRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            revisions.Add(new LedgerBookIdentityRevisionRecord(
                reader.GetGuid(0),
                reader.GetInt32(1),
                Enum.Parse<LedgerBookIdentityChangeKind>(reader.GetString(2), ignoreCase: false),
                reader.GetString(3),
                reader.GetGuid(4),
                Enum.Parse<FundStructureNodeKindDto>(reader.GetString(5), ignoreCase: true),
                reader.GetString(6),
                Enum.Parse<AccountingBasisKindDto>(reader.GetString(7), ignoreCase: true),
                reader.GetString(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetInt64(12),
                ReadUtcDateTimeOffset(reader, 13)));
        }

        return revisions;
    }

    /// <summary>Locks and reads the retained book row inside the save transaction.</summary>
    private async Task<LedgerBookRecord?> LoadLedgerBookForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ledgerBookId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select ledger_book_id,
                   fund_profile_id,
                   fund_structure_node_id,
                   fund_structure_node_kind,
                   display_name,
                   base_currency,
                   accounting_basis,
                   accounting_policy_id,
                   accounting_policy_version,
                   description,
                   created_at,
                   updated_at
            from {Qualified("ledger_books")}
            where ledger_book_id = @ledger_book_id for update;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? ReadLedgerBook(reader)
            : null;
    }

    /// <summary>Journals retained in the book: a journal belongs to a book through a period that book owns.</summary>
    private async Task<long> CountLedgerBookJournalsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ledgerBookId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select count(*)
            from {Qualified("journal_entries")} je
            join {Qualified("accounting_periods")} p on p.period_id = je.period_id
            where p.ledger_book_id = @ledger_book_id;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var count = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(count, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task AppendLedgerBookIdentityRevisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerBookRecord saved,
        LedgerBookRecord? prior,
        LedgerBookIdentityChangeKind changeKind,
        long retainedJournalCount,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("ledger_book_identity_revisions")} (
                ledger_book_id,
                revision_no,
                change_kind,
                fund_profile_id,
                fund_structure_node_id,
                fund_structure_node_kind,
                base_currency,
                accounting_basis,
                accounting_policy_id,
                accounting_policy_version,
                prior_accounting_policy_id,
                prior_accounting_policy_version,
                retained_journal_count,
                recorded_at_utc,
                tenant_id)
            select @ledger_book_id,
                   coalesce((select max(r.revision_no)
                             from {Qualified("ledger_book_identity_revisions")} r
                             where r.ledger_book_id = @ledger_book_id), 0) + 1,
                   @change_kind,
                   b.fund_profile_id,
                   b.fund_structure_node_id,
                   b.fund_structure_node_kind,
                   b.base_currency,
                   b.accounting_basis,
                   b.accounting_policy_id,
                   b.accounting_policy_version,
                   @prior_policy_id,
                   @prior_policy_version,
                   @retained_journal_count,
                   @recorded_at_utc,
                   b.tenant_id
            from {Qualified("ledger_books")} b
            where b.ledger_book_id = @ledger_book_id;
            """;
        command.Parameters.AddWithValue("ledger_book_id", saved.LedgerBookId);
        command.Parameters.AddWithValue("change_kind", changeKind.ToString());
        command.Parameters.AddWithValue("prior_policy_id", (object?)prior?.AccountingPolicyId ?? DBNull.Value);
        command.Parameters.AddWithValue("prior_policy_version", (object?)prior?.AccountingPolicyVersion ?? DBNull.Value);
        command.Parameters.AddWithValue("retained_journal_count", retainedJournalCount);
        command.Parameters.AddWithValue("recorded_at_utc", DateTime.UtcNow);
        var inserted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (inserted != 1)
            throw new InvalidOperationException($"Ledger book '{saved.LedgerBookId:D}' identity revision was not retained.");
    }
}
