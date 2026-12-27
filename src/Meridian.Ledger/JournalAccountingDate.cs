namespace Meridian.Ledger;

/// <summary>
/// The date that decides which accounting period a retained journal belongs to: the one the ledger store
/// used to choose the period when the journal was posted.
/// </summary>
/// <remarks>
/// A journal belongs to the UTC day it occurred on, except an automatic fill posting (trade, commission
/// or fee), which belongs to the exchange trade date it carries as its effective date. A period-end read
/// must select journals by this date, not by <see cref="JournalEntry.Timestamp"/>: an evening fill in New
/// York is already the next day in UTC, and a weekend fill belongs to the next session. A read of what had
/// happened by an instant uses the timestamp instead.
/// </remarks>
public static class JournalAccountingDate
{
    // A trade date is at most one day behind the UTC day (New York is behind UTC), and ahead of it
    // only while the exchange is closed. A week covers every weekend, holiday and past emergency
    // closure, and keeps an automatic posting from naming an arbitrary period.
    private const int MaxDaysBehindUtc = 1;
    private const int MaxDaysAheadOfUtc = 7;

    /// <summary>Whether a source event type is one of the automatic fill postings dated by trade date.</summary>
    public static bool IsFillEventType(string? sourceEventType)
        => sourceEventType is "execution.trade-fill" or "execution.trade-commission" or "execution.trade-fee";

    /// <summary>Whether a fill on <paramref name="utcDate"/> could have <paramref name="tradeDate"/>.</summary>
    public static bool IsPossibleTradeDate(DateOnly tradeDate, DateOnly utcDate)
        => tradeDate.DayNumber - utcDate.DayNumber is >= -MaxDaysBehindUtc and <= MaxDaysAheadOfUtc;

    /// <summary>The accounting date of a retained journal.</summary>
    public static DateOnly For(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var utcDate = DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
        // The ledger store retains these tags from the posting command and drops a caller's own origin tag.
        // A reversal copies its original's tags and effective date but is posted on its own day.
        return entry.Metadata is { EffectiveDate: { } tradeDate, Tags: { } tags }
            && tags.GetValueOrDefault("automation.actionOrigin") == "AuthorizedSystem"
            && IsFillEventType(tags.GetValueOrDefault("sourceEventType"))
            && !tags.ContainsKey(LedgerJournalReversal.ReversalOfTag)
            && !tags.ContainsKey("reversalOfJournalEntryId")
            && IsPossibleTradeDate(tradeDate, utcDate)
                ? tradeDate
                : utcDate;
    }

    /// <summary>
    /// The latest time at which a journal with this accounting date can have occurred. A read that can only
    /// filter by time uses it as its bound, then keeps the journals dated on or before the day it wants.
    /// </summary>
    public static DateTimeOffset LatestOccurrence(DateOnly accountingDate)
        => new(accountingDate.AddDays(MaxDaysBehindUtc).ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

    /// <summary>Whether the journal belongs to another day than the UTC day it occurred on.</summary>
    public static bool DiffersFromUtcDay(JournalEntry entry)
        => For(entry) != DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);

    /// <summary>
    /// Returns the journal timed inside its accounting date, for calculations that place journals in a
    /// period by their timestamp. The copy is never retained; the original keeps the time it occurred.
    /// </summary>
    public static JournalEntry PlaceOnAccountingDate(JournalEntry entry)
    {
        var date = For(entry);
        var utcDate = DateOnly.FromDateTime(entry.Timestamp.UtcDateTime);
        if (date == utcDate)
            return entry;

        // The end of the day the session belonged to, or just after the start of the next session's day:
        // a statement's opening balance may include the exact instant its period starts.
        var at = new DateTimeOffset(date.ToDateTime(date < utcDate ? TimeOnly.MaxValue : TimeOnly.MinValue.Add(TimeSpan.FromTicks(1))), TimeSpan.Zero);
        return entry.WithTimestamp(at);
    }
}
