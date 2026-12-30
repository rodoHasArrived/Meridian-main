using Meridian.Contracts.Integrations;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStore
{
    private sealed record StatementClose(DateOnly Date, int Revision, Guid? BatchId, decimal? Balance,
        FinancialBalanceReason Reason, Guid? ReceiptId);

    private async Task<StatementAccountScope> StatementBindingAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        FinancialSyncScope scope, FinancialAccountBinding account, CancellationToken ct)
    {
        await using var cmd = SyncCommand(db, tx, scope, $"""
            SELECT account_id, account_type, entity_id, fund_id, sleeve_id, vehicle_id,
                   account_code, display_name, base_currency, institution, is_active,
                   effective_from, effective_to, portfolio_id, ledger_reference,
                   strategy_id, run_id, operational_status, custodian_details, bank_details
            FROM {Qualified("account_definition")}
            WHERE account_id=@account AND tenant_id=@tenant AND entity_id=@entity AND base_currency=@currency
              AND account_type='Bank' AND is_active AND operational_status='Active'
            """, ("account", account.AccountId), ("tenant", scope.TenantId), ("entity", account.EntityId),
            ("currency", account.Currency));
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("This bank account is unavailable in the current financial scope.");
        return StatementAccountScope.From(ReadAccountSummary(reader), scope.TenantId, scope.CompanyId);
    }

    // Rank complete headers and outstanding imports together, before inspecting lines. A newer
    // incomplete or ambiguous date must never silently fall back to an older running balance.
    private async Task<List<StatementClose>> ReadStatementClosesAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        StatementAccountScope binding, int? limit, CancellationToken ct)
    {
        await using var cmd = StatementCommand(db, tx, binding, $"""
            WITH headers AS (
                SELECT b.batch_id,b.statement_date,b.statement_revision,b.line_count,
                       p.receipt_id,p.closing_balance,i.source_digest,
                       CASE WHEN p.receipt_id IS NULL THEN 'Legacy'
                            WHEN i.status='Published' AND p.currency=@currency AND p.account_id=@account
                             AND p.statement_date=b.statement_date AND p.statement_revision=b.statement_revision
                            THEN 'Published' ELSE 'Incomplete' END AS status
                FROM {Qualified("bank_statement_batch")} b
                LEFT JOIN {Qualified("bank_statement_publication")} p ON p.batch_id=b.batch_id
                LEFT JOIN {Qualified("bank_statement_import")} i ON i.run_id=p.run_id
                WHERE b.account_id=@account AND NOT b.transaction_feed
                  AND (p.receipt_id IS NULL OR i.scope_key=@binding)
            ), candidates AS (
                SELECT * FROM headers
                UNION ALL
                SELECT NULL,i.statement_date,i.statement_revision,0,NULL,NULL,i.source_digest,i.status
                FROM {Qualified("bank_statement_import")} i
                WHERE i.account_id=@account AND i.scope_key=@binding AND i.status<>'Published'
                  AND NOT (i.status='ReviewOnly' AND EXISTS (
                      SELECT FROM headers h WHERE h.statement_date=i.statement_date AND h.status='Published'
                      AND h.source_digest=i.source_digest AND h.statement_revision=i.statement_revision))
                  -- A bank reissues a refused pence statement under the same date and revision. Other
                  -- deliveries have no failure code, and a plain = would drop them as well.
                  AND NOT (i.failure_code IS NOT DISTINCT FROM '{StatementSourceCurrency.MinorUnitFailure}' AND EXISTS (
                      SELECT FROM headers h WHERE h.statement_date=i.statement_date AND h.status='Published'
                      AND h.statement_revision=i.statement_revision))
            ), ranked AS (
                SELECT *,rank() OVER (PARTITION BY statement_date ORDER BY statement_revision DESC) AS authority,
                    count(*) OVER (PARTITION BY statement_date,statement_revision) AS contenders
                FROM candidates
            ), selected AS (
                SELECT DISTINCT ON (statement_date) * FROM ranked WHERE authority=1
                ORDER BY statement_date DESC LIMIT @take
            )
            SELECT b.statement_date,b.statement_revision,b.batch_id,b.receipt_id,b.closing_balance,
                   b.status,b.contenders,b.line_count,l.terminal,
                   l.n=b.line_count AND l.sequences=b.line_count AND coalesce(l.valid,b.line_count=0) AS complete
            FROM selected b
            LEFT JOIN LATERAL (
                SELECT count(*) AS n, count(DISTINCT line_sequence) AS sequences,
                    bool_and(currency=@currency AND line_sequence>0 AND statement_date<=b.statement_date) AS valid,
                    (array_agg(running_balance ORDER BY line_sequence DESC))[1] AS terminal
                FROM {Qualified("bank_statement_line")} WHERE batch_id=b.batch_id AND account_id=@account
            ) l ON true
            ORDER BY b.statement_date DESC
            """, ("binding", binding.Key), ("take", limit));
        var result = new List<StatementClose>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var published = reader.GetString(5) == "Published";
            var empty = reader.GetInt32(7) == 0;
            decimal? receiptBalance = reader.IsDBNull(4) ? null : reader.GetDecimal(4);
            var terminal = empty ? receiptBalance : reader.IsDBNull(8) ? (decimal?)null : reader.GetDecimal(8);
            var conflict = reader.GetInt64(6) != 1 || reader.GetString(5) == "Conflict";
            var valid = reader.GetBoolean(9) && (empty ? published :
                published ? receiptBalance == terminal : reader.GetString(5) == "Legacy");
            var reason = conflict ? FinancialBalanceReason.ConflictingStatements :
                !valid ? FinancialBalanceReason.IncompleteStatement :
                terminal is null ? FinancialBalanceReason.MissingTerminalBalance : FinancialBalanceReason.Compared;
            result.Add(new(reader.GetFieldValue<DateOnly>(0), reader.GetInt32(1),
                conflict || reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reason == FinancialBalanceReason.Compared ? terminal : null, reason,
                conflict || reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        }
        return result;
    }
}
