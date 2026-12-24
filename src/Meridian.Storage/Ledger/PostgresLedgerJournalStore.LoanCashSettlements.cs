using System.Data;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    // Runs after the ledger audit head is locked, like the accrual check, so two bank lines cannot take the
    // same loan cash.
    private async Task ValidateLoanCashSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerJournalEntryWrite write, LedgerAccountingPeriod period, CancellationToken ct)
    {
        var entry = write.Entry;
        if (entry.Metadata.Tags?.ContainsKey(LoanCashSettlements.LoanJournalTag) != true)
            return;
        // An older snapshot could hide a move that committed while this one waited for the lock.
        if (transaction.IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.Serializable))
            throw new LedgerValidationException("Moving loan cash requires ReadCommitted or Serializable transaction isolation.");
        const string invalid = "A move of loan cash must name a posted loan drawdown or receipt in this ledger book, and only move its cash to one other cash account.";
        if (period.LedgerBookId is not { } bookId || LoanCashSettlements.FindLoanJournalId(entry) is not { } loanJournalId ||
            (await ReadAsync(new(LedgerBookId: bookId, JournalEntryId: loanJournalId)).ConfigureAwait(false)).SingleOrDefault() is not { } source ||
            LoanCashSettlements.FindLoanAccount(source.Entry) is not { } account ||
            entry.Lines.Count != 2 || entry.Lines.SingleOrDefault(line => line.Account == account) is not { } moved ||
            entry.Lines.Single(line => line != moved) is not { Account.AccountType: LedgerAccountType.Asset } other ||
            !other.Account.Name.StartsWith("Cash", StringComparison.OrdinalIgnoreCase))
            throw new LedgerValidationException(invalid);

        var open = LoanCashSettlements.FindOpen(await ReadAsync(new(LedgerBookId: bookId, AccountName: account.Name)
            { FinancialAccountIds = [account.FinancialAccountId!] }).ConfigureAwait(false)).SingleOrDefault(cash => cash.JournalEntryId == loanJournalId);
        var amount = moved.Credit - moved.Debit;
        if (open is null || Math.Sign(open.OpenAmount) != Math.Sign(amount) || Math.Abs(open.OpenAmount) < Math.Abs(amount) ||
            open.RecordedOn > entry.Metadata.EffectiveDate)
            throw new LedgerValidationException(
                $"Loan journal {loanJournalId:D} has {Math.Abs(open?.OpenAmount ?? 0m):0.##########} of its cash left to place, which does not cover this bank movement of {Math.Abs(amount):0.##########}. Review the loan activity and its other bank movements.");

        Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadAsync(LedgerJournalEntryQuery query) =>
            QueryAsync(connection, transaction, query, ValidateJournalQuery(query), ct);
    }
}
