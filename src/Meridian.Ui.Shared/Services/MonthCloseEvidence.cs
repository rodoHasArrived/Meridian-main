using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Projects only the requested journals. Never substitute live entries for a missing lock.</summary>
internal static class MonthCloseEvidence
{
    internal const int PageSize = 20;

    internal static LedgerMonthCloseEvidenceDto Read(LedgerAccountingPeriod period, LedgerPeriodCloseSnapshot snapshot,
        bool history, Guid? referenceId, int offset, CancellationToken ct)
    {
        var payload = snapshot.VerifyIntegrity();
        if (period.LedgerBookId is not { } bookId || snapshot.LedgerBookId != bookId
            || snapshot.PeriodId != period.PeriodId || snapshot.PeriodVersion != period.Version
            || payload.Period.StartDate != period.StartDate || payload.Period.EndDate != period.EndDate)
            throw new InvalidDataException("The retained close differs from the selected period.");

        // Capture orders by global sequence and then journal ID. Page that immutable order,
        // including both sides of a journal even when only one line matches the reference.
        var page = new List<LockedJournalDto>(PageSize);
        var periodCount = 0;
        var matches = 0;
        foreach (var record in payload.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var inPeriod = record.PeriodId == period.PeriodId;
            if (inPeriod)
                periodCount++;
            if (inPeriod == history || referenceId is { } id && !Matches(record, id))
                continue;
            if (matches++ >= offset && page.Count < PageSize)
            {
                page.Add(new(record.Entry.JournalEntryId, record.PeriodId, JournalAccountingDate.For(record.Entry),
                    record.CreatedAt, record.Entry.Description, record.AccountingBasis.ToString(), record.AccountingPolicyId,
                    record.AccountingPolicyVersion, record.PostingKind.ToString(), record.Entry.Metadata.SecurityId, record.SourceEventId,
                    record.SourceJournalEntryId, [.. record.Entry.Lines.Select(Line)]));
            }
        }

        return new(bookId, period.PeriodId, period.Version.ToString(CultureInfo.InvariantCulture),
            period.StartDate, period.EndDate, snapshot.CloseEventId, snapshot.ClosedAt, payload.CloseEvent.ClosedBy,
            snapshot.ContentHashSha256, periodCount, payload.Entries.Count - periodCount, history, referenceId, matches, offset, PageSize, page);
    }

    private static bool Matches(LedgerJournalEntryRecord record, Guid id) =>
        record.Entry.JournalEntryId == id || record.SourceEventId == id || record.SourceJournalEntryId == id
        || record.Entry.Metadata.SecurityId == id
        || record.Entry.Lines.Any(line => line.EntryId == id || line.Account.SecurityId == id || line.Dimensions?.InstrumentId == id);

    private static LockedJournalLineDto Line(LedgerEntry line) => new(line.EntryId, line.Account.Name,
        line.Account.AccountType.ToString(), line.Account.FinancialAccountId, line.Account.SecurityId, line.Dimensions?.InstrumentId, line.Account.Symbol,
        Amount(line.Debit), Amount(line.Credit), line.Currency is { } fx
            ? new(fx.FunctionalCurrency, fx.TransactionCurrency, Amount(fx.TransactionDebit),
                Amount(fx.TransactionCredit), Amount(fx.FxRateToFunctional)) : null);

    private static string Amount(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
