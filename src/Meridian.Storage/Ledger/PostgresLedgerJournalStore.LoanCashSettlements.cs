using System.Data;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    private const string InvalidLoanCash =
        "A move of loan cash must name a posted loan drawdown or receipt in this ledger book, and only move its cash to one bank account's cash.";

    // Runs after the ledger audit head is locked, like the accrual check, so two bank lines cannot take the
    // same loan cash.
    private async Task ValidateLoanCashSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerJournalEntryWrite write, LedgerAccountingPeriod period, CancellationToken ct)
    {
        var entry = write.Entry;
        var named = entry.Metadata.Tags?.ContainsKey(LoanCashSettlements.LoanJournalTag) == true;
        if (period.LedgerBookId is not { } bookId || !named && write.SourceJournalEntryId is null)
        {
            if (named)
                throw new LedgerValidationException(InvalidLoanCash);
            return;
        }
        // A correction names the journal it corrects, not the loan. Undoing a reversal, or rebooking a move,
        // takes the cash again, so it must not have reached another bank account since.
        var move = named ? entry : (await FindCorrectedSettlementAsync(connection, transaction, write, bookId, LoanCashSettlements.FindLoanJournalId, ct)
            .ConfigureAwait(false))?.Entry;
        var settled = move is null ? null : LoanCashSettlements.FindLoanJournalId(move);
        if (settled is null && !named)
            return;
        // An older snapshot could hide a move that committed while this one waited for the lock.
        if (transaction.IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.Serializable))
            throw new LedgerValidationException("Moving loan cash requires ReadCommitted or Serializable transaction isolation.");
        if (settled is not { } loanJournalId ||
            (await ReadAsync(new(LedgerBookId: bookId, JournalEntryId: loanJournalId)).ConfigureAwait(false)).SingleOrDefault() is not { } source ||
            LoanCashSettlements.FindLoanAccount(source.Entry) is not { } account)
            throw new LedgerValidationException(InvalidLoanCash);
        var amount = entry.Lines.Where(line => line.Account == account).Sum(line => line.Credit - line.Debit);
        var recorded = source.Entry.Lines.Where(line => line.Account == account).Sum(line => line.Debit - line.Credit);
        if (!named && Math.Sign(amount) != Math.Sign(recorded))
            return;

        var open = LoanCashSettlements.FindOpen(await ReadAsync(new(LedgerBookId: bookId, AccountName: account.Name)
        { FinancialAccountIds = [account.FinancialAccountId!] }).ConfigureAwait(false)).SingleOrDefault(cash => cash.JournalEntryId == loanJournalId);
        if (named)
            await ValidateLoanCashMoveAsync(open).ConfigureAwait(false);
        await RefuseHandEntriesAsync(open).ConfigureAwait(false);
        if (open is null || Math.Sign(open.OpenAmount) != Math.Sign(amount) || Math.Abs(open.OpenAmount) < Math.Abs(amount) ||
            open.RecordedOn > entry.Metadata.EffectiveDate)
            throw new LedgerValidationException(
                $"Loan journal {loanJournalId:D} has {Math.Abs(open?.OpenAmount ?? 0m):0.##########} of its cash left to place, which does not cover this bank movement of {Math.Abs(amount):0.##########}. Review the loan activity and its other bank movements.");

        async Task ValidateLoanCashMoveAsync(OpenLoanCash? cash)
        {
            if (entry.Lines.Count != 2 || entry.Lines.SingleOrDefault(line => line.Account == account) is not { } moved)
                throw new LedgerValidationException(InvalidLoanCash);
            var bank = entry.Lines.Single(line => line != moved);
            if (!LoanCashSettlements.IsCash(bank.Account) || string.IsNullOrWhiteSpace(bank.Account.FinancialAccountId) ||
                (await ReadAsync(new(LedgerBookId: bookId) { RuleIds = LoanCashSettlements.CashEvents, FinancialAccountIds = [bank.Account.FinancialAccountId] })
                    .ConfigureAwait(false)).Count > 0)
                throw new LedgerValidationException(InvalidLoanCash);
            if (cash?.Currency is { } currency && entry.Lines.Any(line => line.Currency is { } used && used.FunctionalCurrency != currency))
                throw new LedgerValidationException($"Loan journal {loanJournalId:D} holds {currency}, which is not the currency of this bank movement.");
        }

        async Task RefuseHandEntriesAsync(OpenLoanCash? cash)
        {
            // The bank's date is the first move's, however late its correction is posted.
            var bookedOn = move!.Metadata.EffectiveDate ?? DateOnly.FromDateTime(move.Timestamp.UtcDateTime);
            var posted = await LoanCashSettlements.ReadAsync(ReadAsync, bookId, bookedOn).ConfigureAwait(false);
            if (LoanCashSettlements.FindPossibleMove(posted, amount, bookedOn) is { } recordedByHand)
                throw new LedgerValidationException(
                    $"Posted journal {recordedByHand.Entry.JournalEntryId:D} moves the same amount for a loan without naming the activity, and may already record this cash. Review that journal first.");
            if (cash is not null && LoanCashSettlements.FindUnnamedMove(posted, cash) is { } unnamed)
                throw new LedgerValidationException(
                    $"Posted journal {unnamed.Entry.JournalEntryId:D} moved loan cash without naming the loan, so what is left of loan journal {loanJournalId:D} is not known. Review that journal first.");
        }

        Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadAsync(LedgerJournalEntryQuery query) =>
            QueryAsync(connection, transaction, query, ValidateJournalQuery(query), ct);
    }
}
