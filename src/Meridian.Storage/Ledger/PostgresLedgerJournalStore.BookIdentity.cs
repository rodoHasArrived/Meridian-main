using System.Data;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerBookIdentityHistory
{
    public async Task<LedgerBookRecord> SaveLedgerBookAsync(LedgerBookRecord book, CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(book);

        if (book.LedgerBookId == Guid.Empty)
        {
            throw new ArgumentException("Ledger book id is required.", nameof(book));
        }

        LedgerBookIdentityRules.EnsureComplete(book);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await CashDividendEntitlementLock.AcquireAsync(connection, transaction, book.LedgerBookId, false, ct).ConfigureAwait(false);
        await EnsureFundWriteAuthorityAsync(connection, transaction, book.FundProfileId, ct).ConfigureAwait(false);
        await EnsureTenantRowAsync(connection, transaction, "ledger_books", "ledger_book_id", book.LedgerBookId, true, ct).ConfigureAwait(false);

        // A book's basis, currency and reporting scope are frozen once it holds a journal; its policy
        // may be revised, and every identity change is retained (append-only) before it is applied.
        var retainedBook = await LoadLedgerBookForUpdateAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        var retainedJournalCount = retainedBook is null
            ? 0L
            : await CountLedgerBookJournalsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        var identityChange = LedgerBookIdentityRules.Classify(retainedBook, book, retainedJournalCount);
        // Checked on the policy fields themselves, not the classification: a save that also changes a
        // frozen field is classified IdentityRevised, and must not slip a policy change past the guard.
        if (retainedBook is not null
            && LedgerBookIdentityRules.PolicyDiffers(retainedBook, book)
            && (await LoadGovernedPolicyRevisionsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false)).Count > 0)
        {
            throw new LedgerBookValidationException(
                $"{LedgerBookPolicyRevisionRules.GovernedCode}: ledger book '{book.LedgerBookId:D}' has an effective-dated policy history, " +
                "so its policy changes only through a governed policy revision.");
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("ledger_books")} (
                ledger_book_id,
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
                updated_at,
                tenant_id)
            values (
                @ledger_book_id,
                @fund_profile_id,
                @fund_structure_node_id,
                @fund_structure_node_kind,
                @display_name,
                @base_currency,
                @accounting_basis,
                @accounting_policy_id,
                @accounting_policy_version,
                @description,
                @created_at,
                @updated_at,
                -- SEC-005 slice 4c-ii: stamp the owning tenant from the authoritative fund_profile_tenancy
                -- registry (joined on the normalized fund key) so new books carry their partition tenant.
                -- An unbound fund resolves null and stays fail-open until it is claimed. tenant_id is left
                -- out of the on-conflict update below, so an already-stamped book keeps its first owner.
                (select t.tenant_id
                 from {Qualified("fund_profile_tenancy")} t
                 where t.fund_profile_id = lower(trim(@fund_profile_id))))
            on conflict (ledger_book_id) do update
            set fund_profile_id = excluded.fund_profile_id,
                fund_structure_node_id = excluded.fund_structure_node_id,
                fund_structure_node_kind = excluded.fund_structure_node_kind,
                display_name = excluded.display_name,
                base_currency = excluded.base_currency,
                accounting_basis = excluded.accounting_basis,
                accounting_policy_id = excluded.accounting_policy_id,
                accounting_policy_version = excluded.accounting_policy_version,
                description = excluded.description,
                updated_at = excluded.updated_at,
                -- SEC-005 slice 4c-ii: preserve an already-stamped owner (first-owner-wins) but FILL a null
                -- tenant from the re-resolved registry value, so a book first saved while its fund was
                -- unbound is stamped on the next save after the fund is claimed (excluded.tenant_id is the
                -- VALUES subquery above), rather than staying fail-open until a backfill.
                tenant_id = coalesce(ledger_books.tenant_id, excluded.tenant_id)
            where not @require_tenant or lower(trim(ledger_books.tenant_id)) = lower(@mutation_tenant)
            returning ledger_book_id,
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
                      updated_at;
            """;
        command.Parameters.AddWithValue("ledger_book_id", book.LedgerBookId);
        command.Parameters.AddWithValue("fund_profile_id", book.FundProfileId);
        command.Parameters.AddWithValue("fund_structure_node_id", book.FundStructureNodeId);
        command.Parameters.AddWithValue("fund_structure_node_kind", book.FundStructureNodeKind.ToString());
        command.Parameters.AddWithValue("display_name", book.DisplayName);
        command.Parameters.AddWithValue("base_currency", book.BaseCurrency);
        command.Parameters.AddWithValue("accounting_basis", book.AccountingBasis.ToString());
        command.Parameters.AddWithValue("accounting_policy_id", book.AccountingPolicyId);
        command.Parameters.AddWithValue("accounting_policy_version", book.AccountingPolicyVersion);
        command.Parameters.AddWithValue("description", (object?)book.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("created_at", book.CreatedAt.UtcDateTime);
        command.Parameters.AddWithValue("updated_at", book.UpdatedAt.UtcDateTime);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", ResolveCallerTenant()?.Trim() ?? string.Empty);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (_tenantScope.IsFailClosed)
                throw new UnauthorizedAccessException("The retained ledger book does not belong to this tenant.");
            throw new InvalidOperationException($"Ledger book '{book.LedgerBookId}' was not saved.");
        }

        var saved = ReadLedgerBook(reader);
        await reader.DisposeAsync().ConfigureAwait(false);
        if (identityChange is { } change)
        {
            await AppendLedgerBookIdentityRevisionAsync(connection, transaction, saved, retainedBook, change,
                retainedJournalCount, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return saved;
    }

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
                   recorded_at_utc,
                   effective_from,
                   revised_by,
                   revision_reason
            from {Qualified("ledger_book_identity_revisions")}
            where ledger_book_id = @ledger_book_id
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        ApplyTenantReadFilter(command, "tenant_id", ResolveCallerTenant());
        command.CommandText += " order by revision_no";

        var revisions = new List<LedgerBookIdentityRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            revisions.Add(ReadIdentityRevision(reader));

        return revisions;
    }

    private static LedgerBookIdentityRevisionRecord ReadIdentityRevision(NpgsqlDataReader reader)
        => new LedgerBookIdentityRevisionRecord(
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
                ReadUtcDateTimeOffset(reader, 13))
        {
            EffectiveFrom = reader.IsDBNull(14) ? null : DateOnly.FromDateTime(reader.GetDateTime(14)),
            RevisedBy = reader.IsDBNull(15) ? null : reader.GetString(15),
            Reason = reader.IsDBNull(16) ? null : reader.GetString(16)
        };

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
        CancellationToken ct,
        LedgerBookPolicyRevisionRequest? governed = null)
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
                effective_from,
                revised_by,
                revision_reason,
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
                   @effective_from,
                   @revised_by,
                   @revision_reason,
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
        command.Parameters.Add(new NpgsqlParameter("effective_from", NpgsqlTypes.NpgsqlDbType.Date)
        { Value = governed is null ? DBNull.Value : governed.EffectiveFrom });
        command.Parameters.AddWithValue("revised_by", (object?)governed?.RevisedBy.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValue("revision_reason", (object?)governed?.Reason.Trim() ?? DBNull.Value);
        var inserted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (inserted != 1)
            throw new InvalidOperationException($"Ledger book '{saved.LedgerBookId:D}' identity revision was not retained.");
    }
}
