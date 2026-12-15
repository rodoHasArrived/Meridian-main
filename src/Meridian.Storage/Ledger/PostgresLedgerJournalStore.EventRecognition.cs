using System.Data;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerBookEventRecognitionStore
{
    /// <summary>
    /// Retains a book's event-recognition declaration for one of its policy versions. A declaration is
    /// immutable: an identical replay returns the retained one, and a different set for the same
    /// policy version is refused.
    /// </summary>
    public async Task<LedgerBookEventRecognitionDeclarationRecord> DeclareEventRecognitionAsync(
        LedgerBookEventRecognitionDeclarationRequest request,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(request);
        if (request.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(request));

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        var book = await LoadLedgerBookForUpdateAsync(connection, transaction, request.LedgerBookId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Ledger book '{request.LedgerBookId:D}' was not found.");
        await EnsureFundWriteAuthorityAsync(connection, transaction, book.FundProfileId, ct).ConfigureAwait(false);
        await EnsureTenantRowAsync(connection, transaction, "ledger_books", "ledger_book_id", book.LedgerBookId, true, ct).ConfigureAwait(false);

        var revisions = await LoadIdentityRevisionsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        var types = LedgerEventRecognitionRequirements.ValidateDeclaration(request, book, revisions);
        var policyId = request.AccountingPolicyId.Trim();
        var policyVersion = request.AccountingPolicyVersion.Trim();

        var retained = (await ReadDeclarationsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false))
            .SingleOrDefault(declaration =>
                string.Equals(declaration.AccountingPolicyId, policyId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(declaration.AccountingPolicyVersion, policyVersion, StringComparison.Ordinal));
        if (retained is not null)
        {
            if (retained.SourceEventTypes.SequenceEqual(types, StringComparer.OrdinalIgnoreCase))
            {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return retained;
            }

            throw new LedgerBookValidationException(
                $"{LedgerEventRecognitionRequirements.DeclarationConflictCode}: ledger book '{book.LedgerBookId:D}' already declared the event " +
                $"types it recognizes under policy '{policyId}/{policyVersion}'. Declarations are immutable; declare a different set under a revised policy version.");
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("ledger_book_event_recognition_declarations")} (
                ledger_book_id,
                accounting_policy_id,
                accounting_policy_version,
                source_event_types,
                declared_by,
                reason,
                recorded_at_utc,
                tenant_id)
            select b.ledger_book_id,
                   @accounting_policy_id,
                   @accounting_policy_version,
                   @source_event_types,
                   @declared_by,
                   @reason,
                   @recorded_at_utc,
                   b.tenant_id
            from {Qualified("ledger_books")} b
            where b.ledger_book_id = @ledger_book_id
              and (not @require_tenant or lower(trim(b.tenant_id)) = lower(@mutation_tenant));
            """;
        command.Parameters.AddWithValue("ledger_book_id", book.LedgerBookId);
        command.Parameters.AddWithValue("accounting_policy_id", policyId);
        command.Parameters.AddWithValue("accounting_policy_version", policyVersion);
        command.Parameters.Add(new NpgsqlParameter("source_event_types", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(types) });
        command.Parameters.AddWithValue("declared_by", request.DeclaredBy.Trim());
        command.Parameters.AddWithValue("reason", request.Reason.Trim());
        var recordedAt = DateTime.UtcNow;
        command.Parameters.AddWithValue("recorded_at_utc", recordedAt);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", ResolveCallerTenant()?.Trim() ?? string.Empty);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new UnauthorizedAccessException("The retained ledger book does not belong to this tenant.");

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new LedgerBookEventRecognitionDeclarationRecord(book.LedgerBookId, policyId, policyVersion, types,
            request.DeclaredBy.Trim(), request.Reason.Trim(), new DateTimeOffset(recordedAt, TimeSpan.Zero));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord>> ListEventRecognitionDeclarationsAsync(
        Guid ledgerBookId,
        CancellationToken ct = default)
    {
        if (ledgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(ledgerBookId));
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var declarations = await ReadDeclarationsAsync(connection, transaction, ledgerBookId, ct, applyTenantFilter: true).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return declarations;
    }

    private async Task<IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord>> ReadDeclarationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ledgerBookId,
        CancellationToken ct,
        bool applyTenantFilter = false)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select ledger_book_id,
                   accounting_policy_id,
                   accounting_policy_version,
                   source_event_types::text,
                   declared_by,
                   reason,
                   recorded_at_utc
            from {Qualified("ledger_book_event_recognition_declarations")}
            where ledger_book_id = @ledger_book_id
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        if (applyTenantFilter)
            ApplyTenantReadFilter(command, "tenant_id", ResolveCallerTenant());
        command.CommandText += " order by accounting_policy_id, accounting_policy_version";

        var declarations = new List<LedgerBookEventRecognitionDeclarationRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var types = JsonSerializer.Deserialize<string[]>(reader.GetString(3))
                ?? throw new InvalidDataException("A retained event-recognition declaration has no event types.");
            declarations.Add(new LedgerBookEventRecognitionDeclarationRecord(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2), types, reader.GetString(4), reader.GetString(5),
                ReadUtcDateTimeOffset(reader, 6)));
        }

        return declarations;
    }

    /// <summary>All identity revisions of a book inside the caller's transaction, oldest first.</summary>
    private async Task<IReadOnlyList<LedgerBookIdentityRevisionRecord>> LoadIdentityRevisionsAsync(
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
            order by revision_no;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var revisions = new List<LedgerBookIdentityRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            revisions.Add(ReadIdentityRevision(reader));
        return revisions;
    }
}
