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
/// <see cref="JournalAccountingDate"/> gives the same date for a journal already retained.
/// </remarks>
internal static class LedgerPostingAccountingDate
{
    public static DateOnly For(LedgerJournalEntryWrite write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var utcDate = DateOnly.FromDateTime(write.Entry.Timestamp.UtcDateTime);
        if (write.PostingCommand is not
            {
                ActionOrigin: OperationsActionOriginDto.AuthorizedSystem
            } command || !JournalAccountingDate.IsFillEventType(command.SourceEventType))
            return utcDate;

        var tradeDate = write.Entry.Metadata.EffectiveDate ?? command.EffectiveDate;
        if (tradeDate != command.EffectiveDate)
            throw new LedgerValidationException(
                $"Automatic fill journal '{write.Entry.JournalEntryId}' trade date '{tradeDate:yyyy-MM-dd}' differs from its posting command date '{command.EffectiveDate:yyyy-MM-dd}'.");

        if (!JournalAccountingDate.IsPossibleTradeDate(tradeDate, utcDate))
            throw new LedgerValidationException(
                $"Automatic fill journal '{write.Entry.JournalEntryId}' trade date '{tradeDate:yyyy-MM-dd}' is not a possible exchange trade date for a fill on '{utcDate:yyyy-MM-dd}' UTC.");
        return tradeDate;
    }
}
