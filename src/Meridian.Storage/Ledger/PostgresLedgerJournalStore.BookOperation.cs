using System.Data;
using Meridian.Contracts.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerBookOperationStore
{
    /// <summary>
    /// Appends a change of who may approve the book's work. The caller must have read the change in
    /// force, so two people cannot switch the setting past each other.
    /// </summary>
    public async Task<LedgerBookOperationDeclarationDto> ChangeBookOperationAsync(
        LedgerBookOperationChange request, CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(request);
        if (request.LedgerBookId == Guid.Empty)
            throw InvalidOperationChange("a ledger book is required");
        if (!Enum.IsDefined(request.Mode))
            throw InvalidOperationChange("choose separate reviewers or single-person operation");
        if (string.IsNullOrWhiteSpace(request.DeclaredBy))
            throw InvalidOperationChange("the person making the change is required");
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > ILedgerBookOperationStore.MaxReasonLength)
            throw InvalidOperationChange($"write a reason of up to {ILedgerBookOperationStore.MaxReasonLength} characters");

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        var book = await LoadLedgerBookForUpdateAsync(connection, transaction, request.LedgerBookId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Ledger book '{request.LedgerBookId:D}' was not found.");
        await EnsureFundWriteAuthorityAsync(connection, transaction, book.FundProfileId, ct).ConfigureAwait(false);
        await EnsureTenantRowAsync(connection, transaction, "ledger_books", "ledger_book_id", book.LedgerBookId, true, ct).ConfigureAwait(false);

        var current = (await ReadOperationChangesAsync(connection, transaction, book.LedgerBookId, false, ct).ConfigureAwait(false))
            .LastOrDefault();
        if ((current?.Sequence ?? 0) != request.ExpectedSequence)
            throw new LedgerBookValidationException(
                $"{ILedgerBookOperationStore.ChangeConflictCode}: the approval setting of ledger book '{book.LedgerBookId:D}' changed. Refresh and review it.");
        if ((current?.Mode ?? LedgerBookOperationMode.SeparateReviewers) == request.Mode)
            throw InvalidOperationChange("the book already uses this approval setting");

        var recordedAt = DateTime.UtcNow;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            insert into {Qualified("ledger_book_operation_declarations")} (
                ledger_book_id, sequence_no, mode, declared_by, reason, recorded_at_utc, tenant_id)
            select b.ledger_book_id, @sequence_no, @mode, @declared_by, @reason, @recorded_at_utc, b.tenant_id
            from {Qualified("ledger_books")} b
            where b.ledger_book_id = @ledger_book_id
              and (not @require_tenant or lower(trim(b.tenant_id)) = lower(@mutation_tenant));
            """;
        command.Parameters.AddWithValue("ledger_book_id", book.LedgerBookId);
        command.Parameters.AddWithValue("sequence_no", request.ExpectedSequence + 1);
        command.Parameters.AddWithValue("mode", request.Mode.ToString());
        command.Parameters.AddWithValue("declared_by", request.DeclaredBy.Trim());
        command.Parameters.AddWithValue("reason", reason);
        command.Parameters.AddWithValue("recorded_at_utc", recordedAt);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", ResolveCallerTenant()?.Trim() ?? string.Empty);
        if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new UnauthorizedAccessException("The retained ledger book does not belong to this tenant.");
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return new(book.LedgerBookId, request.ExpectedSequence + 1, request.Mode, request.DeclaredBy.Trim(), reason,
            new DateTimeOffset(recordedAt, TimeSpan.Zero));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerBookOperationDeclarationDto>> ListBookOperationChangesAsync(
        Guid ledgerBookId, CancellationToken ct = default)
    {
        if (ledgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(ledgerBookId));
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        var changes = await ReadOperationChangesAsync(connection, transaction, ledgerBookId, true, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return changes;
    }

    /// <inheritdoc />
    public async Task<LedgerBookOperationMode> GetBookOperationModeAsync(
        Guid ledgerBookId, DateTimeOffset? asOfUtc = null, CancellationToken ct = default)
        => ModeAt(await ListBookOperationChangesAsync(ledgerBookId, ct).ConfigureAwait(false), asOfUtc);

    private static LedgerBookOperationMode ModeAt(
        IReadOnlyList<LedgerBookOperationDeclarationDto> changes, DateTimeOffset? asOfUtc)
        => changes.LastOrDefault(change => asOfUtc is null || change.RecordedAtUtc <= asOfUtc)?.Mode
            ?? LedgerBookOperationMode.SeparateReviewers;

    private async Task<IReadOnlyList<LedgerBookOperationDeclarationDto>> ReadOperationChangesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ledgerBookId, bool applyTenantFilter, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select ledger_book_id, sequence_no, mode, declared_by, reason, recorded_at_utc
            from {Qualified("ledger_book_operation_declarations")}
            where ledger_book_id = @ledger_book_id
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        if (applyTenantFilter)
            ApplyBookScopedReadFilter(command, null, ResolveCallerTenant());
        command.CommandText += " order by sequence_no";
        var changes = new List<LedgerBookOperationDeclarationDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            changes.Add(new(reader.GetGuid(0), reader.GetInt32(1), Enum.Parse<LedgerBookOperationMode>(reader.GetString(2)),
                reader.GetString(3), reader.GetString(4), ReadUtcDateTimeOffset(reader, 5)));
        return changes;
    }

    /// <summary>
    /// A journal that says its preparer approved it is accepted only when the book was set to
    /// single-person operation at the time of that approval.
    /// </summary>
    private async Task<bool> VerifySelfAttestedApprovalAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, LedgerJournalEntryWrite entry,
        LedgerAccountingPeriod period, CancellationToken ct)
    {
        if (entry.AdjustmentApproval is not { } approval || period.LedgerBookId is not { } book
            || entry.Entry.Metadata.Tags?.GetValueOrDefault(SelfAttestedStep.JournalTag) != SelfAttestedStep.JournalTagValue)
            return false;
        var changes = await ReadOperationChangesAsync(connection, transaction, book, false, ct).ConfigureAwait(false);
        return ModeAt(changes, approval.ApprovedAt) == LedgerBookOperationMode.SinglePerson;
    }

    private static LedgerBookValidationException InvalidOperationChange(string what)
        => new($"{ILedgerBookOperationStore.ChangeInvalidCode}: {what}.");
}
