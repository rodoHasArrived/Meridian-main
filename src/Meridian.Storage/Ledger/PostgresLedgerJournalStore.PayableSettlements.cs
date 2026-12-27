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
        {
            await ValidatePayableCorrectionAsync(connection, transaction, write, period, ct).ConfigureAwait(false);
            return;
        }
        // An older snapshot could hide a payment that committed while this one waited for the lock.
        if (transaction.IsolationLevel is not (IsolationLevel.ReadCommitted or IsolationLevel.Serializable))
            throw new LedgerValidationException("Posting a payment of an accrual requires ReadCommitted or Serializable transaction isolation.");
        var entry = write.Entry;
        if (period.LedgerBookId is not { } bookId || PayableSettlements.FindAccrualId(entry) is not { } accrualId ||
            entry.Lines is not [var first, var second] || (first.Debit > 0m ? first : second) is not { } payment ||
            payment.Account.AccountType != LedgerAccountType.Liability || !PayableSettlements.AccountNames.Contains(payment.Account.Name))
            throw new LedgerValidationException("A payment of an accrual must debit one payable account and credit cash.");

        var posted = await ReadPayableJournalsAsync(connection, transaction, bookId, ct).ConfigureAwait(false);
        var open = PayableSettlements.FindOpen(posted).SingleOrDefault(payable =>
            payable.JournalEntryId == accrualId && payable.Account == payment.Account);
        if (open is null || open.OpenAmount < payment.Debit || open.AccruedOn > entry.Metadata.EffectiveDate)
            throw new LedgerValidationException(
                $"Accrual {accrualId:D} has {open?.OpenAmount ?? 0m:0.##########} left to pay, which does not cover this payment of {payment.Debit:0.##########}. Review the accrual and its other payments.");
        if (!string.IsNullOrWhiteSpace(open.Dimensions?.EntityId) && !string.IsNullOrWhiteSpace(payment.Dimensions?.EntityId) &&
            !string.Equals(open.Dimensions.EntityId, payment.Dimensions.EntityId, StringComparison.OrdinalIgnoreCase))
            throw new LedgerValidationException($"Accrual {accrualId:D} belongs to another legal entity than this payment.");
        if (PayableSettlements.FindPossiblePayment(posted, payment.Debit, entry.Metadata.EffectiveDate ??
                DateOnly.FromDateTime(entry.Timestamp.UtcDateTime), payment.Dimensions?.EntityId) is { } recorded)
            throw new LedgerValidationException(
                $"Posted journal {recorded.Entry.JournalEntryId:D} pays the same amount without naming an accrual, and may already record this payment. Review that journal first.");
    }

    // A correction names the journal it corrects, not the accrual. Reversing a payment frees its amount for
    // another one, so reversing that reversal, or rebooking the payment, needs the amount to be unpaid again.
    private async Task ValidatePayableCorrectionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerJournalEntryWrite write, LedgerAccountingPeriod period, CancellationToken ct)
    {
        if (write.SourceJournalEntryId is null || period.LedgerBookId is not { } bookId)
            return;
        var paid = write.Entry.Lines.Where(line => line.Account.AccountType == LedgerAccountType.Liability && PayableSettlements.AccountNames.Contains(line.Account.Name))
            .GroupBy(line => line.Account).Select(group => (Account: group.Key, Amount: group.Sum(line => line.Debit - line.Credit)))
            .Where(line => line.Amount > 0m).ToArray();
        if (paid.Length == 0 || await FindCorrectedSettlementAsync(connection, transaction, write, bookId, PayableSettlements.FindAccrualId, ct)
                .ConfigureAwait(false) is not { } payment || PayableSettlements.FindAccrualId(payment.Entry) is not { } accrualId)
            return;
        var posted = await ReadPayableJournalsAsync(connection, transaction, bookId, ct).ConfigureAwait(false);
        var accrued = posted.Where(record => record.Entry.JournalEntryId == accrualId)
            .SelectMany(record => record.Entry.Lines.Select(line => line.Account)).ToHashSet();
        var open = PayableSettlements.FindOpen(posted);
        // On another payable account the correction pays something else, and counts there as a payment that names no accrual.
        foreach (var (account, amount) in paid.Where(line => accrued.Contains(line.Account)))
        {
            // The freed amount may have been paid by hand since, while the accrual still has more to pay.
            if (PayableSettlements.FindPossiblePayment(posted, amount, payment.Entry.Metadata.EffectiveDate ??
                    DateOnly.FromDateTime(payment.Entry.Timestamp.UtcDateTime), payment.Entry.Lines.FirstOrDefault(line => line.Account == account)?.Dimensions?.EntityId) is { } recorded)
                throw new LedgerValidationException(
                    $"Posted journal {recorded.Entry.JournalEntryId:D} pays the same amount without naming an accrual, and may already record this payment. Review that journal first.");
            if (open.SingleOrDefault(payable => payable.JournalEntryId == accrualId && payable.Account == account)?.OpenAmount is not { } left || left < amount)
                throw new LedgerValidationException(
                    $"Accrual {accrualId:D} no longer has {amount:0.##########} left to pay, so this correction cannot pay it again. Review the accrual and its other payments.");
        }
    }

    private async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadPayableJournalsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid bookId, CancellationToken ct)
    {
        var posted = new List<LedgerJournalEntryRecord>();
        foreach (var name in PayableSettlements.AccountNames)
        {
            var query = new LedgerJournalEntryQuery(LedgerBookId: bookId, AccountName: name);
            posted.AddRange(await QueryAsync(connection, transaction, query, ValidateJournalQuery(query), ct).ConfigureAwait(false));
        }
        return posted;
    }

    // Follows the corrected journals back to the payment that named what it settled.
    private async Task<LedgerJournalEntryRecord?> FindCorrectedSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        LedgerJournalEntryWrite write, Guid bookId, Func<JournalEntry, Guid?> settles, CancellationToken ct)
    {
        var visited = new HashSet<Guid>();
        for (var next = write.SourceJournalEntryId; next is { } id && visited.Add(id);)
        {
            var query = new LedgerJournalEntryQuery(LedgerBookId: bookId, JournalEntryId: id);
            if ((await QueryAsync(connection, transaction, query, ValidateJournalQuery(query), ct).ConfigureAwait(false)).SingleOrDefault() is not { } source)
                return null;
            if (settles(source.Entry) is not null)
                return source;
            next = source.SourceJournalEntryId;
        }
        return null;
    }
}
