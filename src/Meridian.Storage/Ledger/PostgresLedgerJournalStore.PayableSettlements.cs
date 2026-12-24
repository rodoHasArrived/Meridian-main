using System.Data;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    // Runs after the ledger audit head is locked. Every journal append takes that lock, so no other
    // payment, linked or not, can post between this check and the insert.
    private async Task ValidatePayableSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerJournalEntryWrite write, LedgerAccountingPeriod period, CancellationToken ct)
    {
        if (write.Entry.Metadata.Tags?.ContainsKey(PayableSettlements.AccrualTag) != true)
            return;
        // An older snapshot could hide a payment that committed while this one waited for the lock.
        if (transaction.IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.Serializable))
            throw new LedgerValidationException("Posting a payment of an accrual requires ReadCommitted or Serializable transaction isolation.");
        var entry = write.Entry;
        if (period.LedgerBookId is not { } bookId || PayableSettlements.FindAccrualId(entry) is not { } accrualId ||
            entry.Lines is not [var first, var second] || (first.Debit > 0m ? first : second) is not { } payment ||
            payment.Account.AccountType != LedgerAccountType.Liability || !PayableSettlements.AccountNames.Contains(payment.Account.Name))
            throw new LedgerValidationException("A payment of an accrual must debit one payable account and credit cash.");

        var posted = new List<LedgerJournalEntryRecord>();
        foreach (var name in PayableSettlements.AccountNames)
        {
            var query = new LedgerJournalEntryQuery(LedgerBookId: bookId, AccountName: name);
            posted.AddRange(await QueryAsync(connection, transaction, query, ValidateJournalQuery(query), ct).ConfigureAwait(false));
        }
        var open = PayableSettlements.FindOpen(posted).SingleOrDefault(payable =>
            payable.JournalEntryId == accrualId && payable.Account == payment.Account);
        if (open is null || open.OpenAmount < payment.Debit || open.AccruedOn > entry.Metadata.EffectiveDate)
            throw new LedgerValidationException(
                $"Accrual {accrualId:D} has {open?.OpenAmount ?? 0m:0.##########} left to pay, which does not cover this payment of {payment.Debit:0.##########}. Review the accrual and its other payments.");
        if (!string.IsNullOrWhiteSpace(open.Dimensions?.EntityId) && !string.IsNullOrWhiteSpace(payment.Dimensions?.EntityId) &&
            !string.Equals(open.Dimensions.EntityId, payment.Dimensions.EntityId, StringComparison.OrdinalIgnoreCase))
            throw new LedgerValidationException($"Accrual {accrualId:D} belongs to another legal entity than this payment.");
        if (PayableSettlements.FindPossiblePayment(posted, payment.Debit, entry.Metadata.EffectiveDate ??
                DateOnly.FromDateTime(entry.Timestamp.UtcDateTime), entry.Metadata.SettlementReference) is { } recorded)
            throw new LedgerValidationException(
                $"Posted journal {recorded.Entry.JournalEntryId:D} pays the same amount without naming an accrual, and may already record this payment. Review that journal first.");
    }
}
