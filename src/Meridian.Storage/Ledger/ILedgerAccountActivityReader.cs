using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// The posted activity of one ledger account. <paramref name="UnprovenCurrencyLineCount"/> counts lines that do
/// not record the requested currency as both transaction and functional currency, at a rate of one and for exactly
/// the posted amount. A caller must refuse the balance when that count is not zero: the total is then not a proven
/// amount in that currency. No lines is reported as a zero count, never as a proven zero balance.
/// </summary>
public sealed record LedgerAccountActivity(long LineCount, long UnprovenCurrencyLineCount, decimal Balance);

/// <summary>Optional <see cref="ILedgerJournalStore"/> capability: total one account without loading its journals.</summary>
public interface ILedgerAccountActivityReader
{
    /// <summary>
    /// Totals debits less credits over every line posted to exactly <paramref name="account"/> in the book, with the
    /// same accounting-date, posting-time and tenant rules as <see cref="ILedgerJournalStore.QueryAsync"/>.
    /// </summary>
    Task<LedgerAccountActivity> ReadAccountActivityAsync(Guid ledgerBookId, LedgerAccount account, string currency,
        DateOnly effectiveTo, DateTimeOffset occurredTo, CancellationToken ct = default);
}

public static class LedgerAccountActivityExtensions
{
    /// <summary>Reads the total from the store when it can, and otherwise from the account's whole journal history.</summary>
    public static async Task<LedgerAccountActivity> ReadAccountActivityAsync(this ILedgerJournalStore journals, Guid ledgerBookId,
        LedgerAccount account, string currency, DateOnly effectiveTo, DateTimeOffset occurredTo, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(journals);
        ArgumentNullException.ThrowIfNull(account);
        if (journals is ILedgerAccountActivityReader reader)
            return await reader.ReadAccountActivityAsync(ledgerBookId, account, currency, effectiveTo, occurredTo, ct).ConfigureAwait(false);

        var history = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId,
            AccountName: account.Name, OccurredTo: occurredTo, EffectiveTo: effectiveTo), ct).ConfigureAwait(false);
        var lines = history.SelectMany(static record => record.Entry.Lines).Where(line => line.Account == account).ToArray();
        return new LedgerAccountActivity(lines.Length,
            lines.Count(line => line.Currency is not { FxRateToFunctional: 1m } detail
                || detail.TransactionCurrency != currency || detail.FunctionalCurrency != currency
                || detail.TransactionDebit != line.Debit || detail.TransactionCredit != line.Credit),
            lines.Sum(static line => line.Debit - line.Credit));
    }
}
