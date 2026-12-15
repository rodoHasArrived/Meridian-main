using System.Data;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerBookPolicyRevisionStore
{
    /// <summary>
    /// Applies a governed, forward-only policy revision: the book's current policy changes, and the
    /// revision is retained with its effective accounting date, actor and reason. Nothing already
    /// posted is restated or re-stamped.
    /// </summary>
    public async Task<LedgerBookRecord> ReviseLedgerBookPolicyAsync(
        LedgerBookPolicyRevisionRequest request,
        CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(request);
        if (request.LedgerBookId == Guid.Empty)
            throw new ArgumentException("Ledger book id is required.", nameof(request));

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
        await CashDividendEntitlementLock.AcquireAsync(connection, transaction, request.LedgerBookId, false, ct).ConfigureAwait(false);
        var book = await LoadLedgerBookForUpdateAsync(connection, transaction, request.LedgerBookId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Ledger book '{request.LedgerBookId:D}' was not found.");
        await EnsureFundWriteAuthorityAsync(connection, transaction, book.FundProfileId, ct).ConfigureAwait(false);
        await EnsureTenantRowAsync(connection, transaction, "ledger_books", "ledger_book_id", book.LedgerBookId, true, ct).ConfigureAwait(false);

        var governed = await LoadGovernedPolicyRevisionsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        var context = new LedgerBookPolicyRevisionContext(
            await LatestClosedPeriodEndAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false),
            await LatestPostingDateAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false),
            governed.Count == 0 ? null : governed.Max(static revision => revision.EffectiveFrom),
            DateOnly.FromDateTime(DateTime.UtcNow),
            await OpenPeriodStartsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false),
            await PeriodRangesAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false));
        LedgerBookPolicyRevisionRules.Validate(request, book, context);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            update {Qualified("ledger_books")}
            set accounting_policy_id = @accounting_policy_id,
                accounting_policy_version = @accounting_policy_version,
                updated_at = @updated_at
            where ledger_book_id = @ledger_book_id
              and (not @require_tenant or lower(trim(tenant_id)) = lower(@mutation_tenant))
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
        command.Parameters.AddWithValue("accounting_policy_id", request.PolicyId.Trim());
        command.Parameters.AddWithValue("accounting_policy_version", request.PolicyVersion.Trim());
        command.Parameters.AddWithValue("updated_at", DateTime.UtcNow);
        command.Parameters.AddWithValue("require_tenant", _tenantScope.IsFailClosed);
        command.Parameters.AddWithValue("mutation_tenant", ResolveCallerTenant()?.Trim() ?? string.Empty);

        LedgerBookRecord saved;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new UnauthorizedAccessException("The retained ledger book does not belong to this tenant.");
            saved = ReadLedgerBook(reader);
        }

        var journalCount = await CountLedgerBookJournalsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        await AppendLedgerBookIdentityRevisionAsync(connection, transaction, saved, book,
            LedgerBookIdentityChangeKind.PolicyRevised, journalCount, ct, request).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return saved;
    }

    /// <summary>The book's governed (effective-dated) policy revisions, oldest first.</summary>
    private async Task<IReadOnlyList<LedgerBookIdentityRevisionRecord>> LoadGovernedPolicyRevisionsAsync(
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
              and effective_from is not null
            order by revision_no;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var revisions = new List<LedgerBookIdentityRevisionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            revisions.Add(ReadIdentityRevision(reader));
        return revisions;
    }

    private async Task<DateOnly?> LatestClosedPeriodEndAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ledgerBookId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select max(end_date)
            from {Qualified("accounting_periods")}
            where ledger_book_id = @ledger_book_id
              and status <> 'Open';
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value switch
        {
            DateOnly date => date,
            DateTime dateTime => DateOnly.FromDateTime(dateTime),
            _ => null
        };
    }

    private async Task<IReadOnlyCollection<DateOnly>> OpenPeriodStartsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ledgerBookId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select start_date
            from {Qualified("accounting_periods")}
            where ledger_book_id = @ledger_book_id
              and status = 'Open';
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var starts = new HashSet<DateOnly>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            starts.Add(DateOnly.FromDateTime(reader.GetDateTime(0)));
        return starts;
    }

    private async Task<IReadOnlyCollection<(DateOnly Start, DateOnly End)>> PeriodRangesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ledgerBookId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select start_date, end_date
            from {Qualified("accounting_periods")}
            where ledger_book_id = @ledger_book_id;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var ranges = new List<(DateOnly, DateOnly)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            ranges.Add((DateOnly.FromDateTime(reader.GetDateTime(0)), DateOnly.FromDateTime(reader.GetDateTime(1))));
        return ranges;
    }

    /// <summary>
    /// Refuses a new period, or a change to a period's dates, that would span a governed policy revision
    /// of its book, so every period stays governed by one policy version.
    /// </summary>
    private async Task RejectPeriodSpanningPolicyRevisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerAccountingPeriod? current,
        LedgerAccountingPeriod period,
        CancellationToken ct)
    {
        if (period.LedgerBookId is not { } bookId
            || current is not null && current.LedgerBookId == bookId
                && current.StartDate == period.StartDate && current.EndDate == period.EndDate)
            return;

        var spanned = (await LoadGovernedPolicyRevisionsAsync(connection, transaction, bookId, ct).ConfigureAwait(false))
            .Select(static revision => revision.EffectiveFrom)
            .OfType<DateOnly>()
            .Where(effective => period.StartDate < effective && effective <= period.EndDate)
            .Order()
            .ToArray();
        if (spanned.Length > 0)
        {
            throw new LedgerValidationException(
                $"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}: accounting period {period.StartDate:yyyy-MM-dd} to " +
                $"{period.EndDate:yyyy-MM-dd} would span the book's policy revision effective {spanned[0]:yyyy-MM-dd}, so it would be " +
                "governed by two policy versions. End the period before that date or start it on that date.");
        }
    }

    /// <summary>The UTC accounting date of the book's latest retained journal, matching the period guard.</summary>
    private async Task<DateOnly?> LatestPostingDateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ledgerBookId, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select max(je.occurred_at)
            from {Qualified("journal_entries")} je
            join {Qualified("accounting_periods")} p on p.period_id = je.period_id
            where p.ledger_book_id = @ledger_book_id;
            """;
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is DateTime occurred
            ? DateOnly.FromDateTime(occurred.Kind == DateTimeKind.Utc ? occurred : occurred.ToUniversalTime())
            : null;
    }

    /// <summary>
    /// The policy id and version that govern a journal dated <paramref name="accountingDate"/> in the
    /// book, read inside the posting transaction.
    /// </summary>
    private async Task<(string PolicyId, string PolicyVersion)> ResolvePolicyInForceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerBookRecord book,
        DateOnly accountingDate,
        CancellationToken ct)
    {
        var governed = await LoadGovernedPolicyRevisionsAsync(connection, transaction, book.LedgerBookId, ct).ConfigureAwait(false);
        return LedgerBookPolicyRevisionRules.ResolveInForce(book, governed, accountingDate);
    }
}
