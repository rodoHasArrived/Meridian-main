using System.Globalization;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerAccountActivityReader
{
    public async Task<LedgerAccountActivity> ReadAccountActivityAsync(Guid ledgerBookId, LedgerAccount account, string currency,
        DateOnly effectiveTo, DateTimeOffset occurredTo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // One row per retained account identity with this name. LedgerAccount equality, not SQL, then decides
        // which of them is the requested account.
        command.CommandText = $"""
            select jl.account_type, jl.symbol, jl.financial_account_id, jl.account_security_id,
                   count(*),
                   count(*) filter (where not coalesce(
                       jl.transaction_currency = @currency and jl.functional_currency = @currency
                       and jl.fx_rate_to_functional = 1
                       and jl.transaction_debit = jl.debit and jl.transaction_credit = jl.credit, false)),
                   sum(jl.debit - jl.credit)
            from {Qualified("journal_legs")} jl
            join {Qualified("journal_entries")} je on je.journal_entry_id = jl.journal_entry_id
            join {Qualified("accounting_periods")} p on p.period_id = je.period_id
            where p.ledger_book_id = @ledger_book_id
              and jl.account_name = @account_name
              and je.occurred_at <= @occurred_to
              and {EffectiveDateSql("je")} <= @effective_to
            """;
        command.Parameters.AddWithValue("currency", currency);
        command.Parameters.AddWithValue("ledger_book_id", ledgerBookId);
        command.Parameters.AddWithValue("account_name", account.Name);
        command.Parameters.AddWithValue("occurred_to", occurredTo.UtcDateTime);
        command.Parameters.AddWithValue("effective_to", effectiveTo.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        ApplyTenantReadFilter(command, "p.tenant_id", ResolveCallerTenant());
        command.CommandText += " group by jl.account_type, jl.symbol, jl.financial_account_id, jl.account_security_id;";

        var total = new LedgerAccountActivity(0, 0, 0m);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var retained = new LedgerAccount(account.Name,
                Enum.Parse<LedgerAccountType>(reader.GetString(0), ignoreCase: true),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3));
            if (retained == account)
                total = new(total.LineCount + reader.GetInt64(4), total.UnprovenCurrencyLineCount + reader.GetInt64(5),
                    total.Balance + reader.ReadLedgerDecimal(6));
        }
        return total;
    }
}
