using Meridian.Contracts.Workstation;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// The date that decides which accounting period, and which accounting policy, a posting belongs to.
/// </summary>
/// <remarks>
/// A posting belongs to the UTC day it occurred on, except an automatic fill posting (trade,
/// commission or fee), which belongs to the exchange trade date it carries as its effective date.
/// An evening fill in New York is already the next day in UTC, and a weekend fill belongs to the
/// next session, so at a month end the two dates can fall in different periods.
/// </remarks>
internal static class LedgerPostingAccountingDate
{
    // A trade date is at most one day behind the UTC day (New York is behind UTC), and ahead of it
    // only while the exchange is closed. A week covers every weekend, holiday and past emergency
    // closure, and keeps an automatic posting from naming an arbitrary period.
    private const int MaxDaysBehindUtc = 1;
    private const int MaxDaysAheadOfUtc = 7;

    public static DateOnly For(LedgerJournalEntryWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var utcDate = DateOnly.FromDateTime(write.Entry.Timestamp.UtcDateTime);
        if (write.PostingCommand is not
            {
                ActionOrigin: OperationsActionOriginDto.AuthorizedSystem,
                SourceEventType: "execution.trade-fill" or "execution.trade-commission" or "execution.trade-fee"
            } command)
            return utcDate;

        var tradeDate = write.Entry.Metadata.EffectiveDate ?? command.EffectiveDate;
        if (tradeDate != command.EffectiveDate)
            throw new LedgerValidationException(
                $"Automatic fill journal '{write.Entry.JournalEntryId}' trade date '{tradeDate:yyyy-MM-dd}' differs from its posting command date '{command.EffectiveDate:yyyy-MM-dd}'.");

        var daysAhead = tradeDate.DayNumber - utcDate.DayNumber;
        if (daysAhead is < -MaxDaysBehindUtc or > MaxDaysAheadOfUtc)
            throw new LedgerValidationException(
                $"Automatic fill journal '{write.Entry.JournalEntryId}' trade date '{tradeDate:yyyy-MM-dd}' is not a possible exchange trade date for a fill on '{utcDate:yyyy-MM-dd}' UTC.");
        return tradeDate;
    }
}
