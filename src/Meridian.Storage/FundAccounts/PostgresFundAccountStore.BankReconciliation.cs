using System.Data;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public interface IBankReconciliationStore
{
    Task<StatementBankActivity?> ReadBankActivityAsync(StatementAccountScope account, string sourceDigest,
        DateOnly from, DateOnly through, Guid? expectedReceiptId, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore : IBankReconciliationStore
{
    public async Task<StatementBankActivity?> ReadBankActivityAsync(StatementAccountScope account, string sourceDigest,
        DateOnly from, DateOnly through, Guid? expectedReceiptId, CancellationToken ct)
    {
        if (from == default || through < from || !Sha256Digest.IsWellFormed(sourceDigest.ToLowerInvariant()))
            throw new InvalidDataException("The statement period or retained source digest is invalid.");
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        var current = await RequireStatementAccountAsync(db, tx, account, false, ct).ConfigureAwait(false);
        await using var lookup = StatementCommand(db, tx, account, $"""
            SELECT {StatementColumns} FROM {Qualified("bank_statement_import")} i
            JOIN {Qualified("bank_statement_publication")} p USING(run_id)
            WHERE i.scope_key=@scope AND i.account_id=@account AND i.tenant_id=@tenant AND i.company_id=@company
              AND i.source_digest=@digest AND i.status='Published' AND i.currency=@currency
              AND (@receipt::uuid IS NULL OR p.receipt_id=@receipt)
              AND i.statement_date BETWEEN @from AND @through
            LIMIT 2
            """, ("digest", sourceDigest.ToLowerInvariant()), ("from", from), ("through", through),
            ("receipt", (object?)expectedReceiptId ?? DBNull.Value));
        StatementPublicationRun run;
        await using (var reader = await lookup.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return null;
            run = ReadStatementRun(reader);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("The file identifies multiple statements in this period.");
        }

        var (plan, _) = await ReadStatementPlanAsync(db, tx, account, run, ct).ConfigureAwait(false);
        RequireStatementBank(current, plan);
        if (run.BatchId != plan.BatchId || run.ReceiptId is null)
            throw new InvalidDataException("The retained statement no longer agrees with its publication receipt.");
        await VerifyPublishedMovementsAsync(db, tx, plan, ct).ConfigureAwait(false);
        var closes = await ReadStatementClosesAsync(db, tx, account, null, ct).ConfigureAwait(false);
        var selected = closes.SingleOrDefault(c => c.Date == run.StatementDate);
        var valid = selected?.BatchId == plan.BatchId && selected.Revision == plan.Revision &&
            selected.ReceiptId == run.ReceiptId && selected.Reason is FinancialBalanceReason.Compared or
                FinancialBalanceReason.MissingTerminalBalance;
        var movements = plan.Rows.Where(r => r.Line is not null).Select(r =>
            new BankStatementMovement(r.Ordinal, r.Line!.LineId, r.Line.TransactionDate, r.Line.ValueDate,
                r.Line.Amount, r.ExternalId, r.Line.Reference)
            { Description = r.Line.Description, TransactionType = r.Line.TransactionType }).ToArray();
        var (connected, complete, activity) = await ReadBookedBankActivityAsync(db, tx, account, from, through, ct).ConfigureAwait(false);
        return new(account.AccountId, account.Currency, plan.SourceDigest, run.ReceiptId.Value,
            plan.BatchId, plan.Revision, plan.StatementDate, valid && complete, connected, movements, activity);
    }

    private async Task VerifyPublishedMovementsAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        StatementPublicationPlan plan, CancellationToken ct)
    {
        var members = plan.Rows.Where(r => r.Line is not null).ToDictionary(r => r.Line!.LineId, r => r.Line!);
        await using var cmd = StatementCommand(db, tx, plan.Scope, $"""
            SELECT statement_line_id,account_id,statement_date,value_date,amount,currency,external_reference,
                   line_sequence,running_balance,transaction_type,description
            FROM {Qualified("bank_statement_line")} WHERE batch_id=@batch
            """, ("batch", plan.BatchId));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (!members.Remove(reader.GetGuid(0), out var line) || line.AccountId != reader.GetGuid(1) ||
                line.TransactionDate != reader.GetFieldValue<DateOnly>(2) || line.ValueDate != reader.GetFieldValue<DateOnly>(3) ||
                line.Amount != reader.GetDecimal(4) || line.Currency != reader.GetString(5) ||
                line.Reference != (reader.IsDBNull(6) ? null : reader.GetString(6)) || line.LineSequence != reader.GetInt32(7) ||
                line.ClosingBalance != (reader.IsDBNull(8) ? (decimal?)null : reader.GetDecimal(8)) ||
                line.TransactionType != reader.GetString(9) || line.Description != reader.GetString(10))
                throw new InvalidDataException("A published bank movement does not match its retained statement.");
        }
        if (members.Count > 0)
            throw new InvalidDataException("A published bank movement is missing.");
    }

    private async Task<(bool Connected, bool Complete, List<BookedBankActivity> Rows)> ReadBookedBankActivityAsync(
        NpgsqlConnection db, NpgsqlTransaction tx, StatementAccountScope account, DateOnly from, DateOnly through,
        CancellationToken ct)
    {
        // A provider ID is only meaningful within the authenticated stream. Look up the
        // registered account mapping, including the original entity and currency.
        await using var streams = StatementCommand(db, tx, account, $"""
            SELECT c.scope_key,c.scope::text,a.accounts::text
            FROM {Qualified("financial_sync_checkpoint")} c
            JOIN {Qualified("financial_sync_account_scope")} a USING(scope_key)
            WHERE c.tenant_id=@tenant AND c.company_id=@company
              AND a.accounts @> jsonb_build_array(jsonb_build_object('accountId',@account::uuid))
            """);
        FinancialSyncScope scope;
        FinancialAccountBinding mapped;
        await using (var reader = await streams.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                return (false, true, []);
            scope = Decode<FinancialSyncScope>(reader.GetString(1));
            mapped = Decode<FinancialAccountBinding[]>(reader.GetString(2)).Single(a => a.AccountId == account.AccountId);
            if (mapped.Currency != account.Currency || mapped.EntityId != account.EntityId ||
                scope.Key != reader.GetString(0) || scope.TenantId != account.TenantId ||
                scope.CompanyId != account.CompanyId || await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("The bank account must have one authoritative transaction stream.");
        }
        var source = await ReadBalanceSourceAsync(db, tx, scope, mapped, ct).ConfigureAwait(false);
        if (source is null)
            return (true, false, []);
        var rows = new List<BookedBankActivity>();
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT r.evidence::text,r.source_key,r.revision,s.line_id,p.receipt_id,l.batch_id,l.statement_date,
                   l.amount,l.currency,l.external_reference,b.transaction_feed,s.transaction_id,s.external_account_id
            FROM {Qualified("financial_transaction_revision")} r
            JOIN {Qualified("financial_transaction_current")} c USING(source_key,revision)
            JOIN {Qualified("financial_source_transaction")} s USING(scope_key,source_key)
            LEFT JOIN {Qualified("financial_sync_receipt")} p ON p.run_id=r.run_id AND p.scope_key=r.scope_key
            LEFT JOIN {Qualified("bank_statement_line")} l ON l.statement_line_id=s.line_id AND l.account_id=s.account_id
            LEFT JOIN {Qualified("bank_statement_batch")} b ON b.batch_id=l.batch_id AND b.account_id=s.account_id
            WHERE r.scope_key=@scope AND s.account_id=@account AND
              (((r.evidence->'observation'->>'bookingDate')::date BETWEEN @start AND @end)
               OR (l.statement_date BETWEEN @start AND @end))
            ORDER BY s.line_id
            """, ("account", account.AccountId), ("start", from), ("end", through));
        await using var row = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await row.ReadAsync(ct).ConfigureAwait(false))
        {
            var revision = Decode<FinancialTransactionRevision>(row.GetString(0));
            var movement = revision.Observation;
            if (revision.AccountId != account.AccountId || revision.SourceKey != row.GetString(1) ||
                revision.Revision != row.GetInt32(2) || revision.LineId != row.GetGuid(3) ||
                movement.TransactionId != row.GetString(11) || movement.ExternalAccountId != row.GetString(12) ||
                movement.ExternalAccountId != mapped.ExternalAccountId ||
                revision.SourceKey != scope.SourceKey(movement.ExternalAccountId, movement.TransactionId) ||
                movement.IsPosted != !row.IsDBNull(5))
                throw new InvalidDataException("The bank source revision disagrees with its current projection.");
            if (!movement.IsPosted)
                continue;
            if (row.IsDBNull(4) || !row.GetBoolean(10) || movement.Currency != account.Currency ||
                movement.Currency != row.GetString(8) || movement.BookingDate != row.GetFieldValue<DateOnly>(6) ||
                movement.BookingDate < from || movement.BookingDate > through ||
                -movement.ProviderAmount != row.GetDecimal(7) || row.GetString(9) != movement.TransactionId)
                throw new InvalidDataException("The bank movement does not match a posted delivery.");
            rows.Add(new(row.GetGuid(4), row.GetGuid(5), revision.LineId, revision.Revision,
                row.GetFieldValue<DateOnly>(6), row.GetDecimal(7), movement.TransactionId));
        }
        return (true, source.ExcludedThrough is null || source.ExcludedThrough < from, rows);
    }
}
