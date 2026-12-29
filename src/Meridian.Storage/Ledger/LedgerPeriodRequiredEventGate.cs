using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Refuses to close a book's period while that book is missing an economic event its own
/// event-recognition declaration requires and that another book of the same entity has posted,
/// dated inside the period.
/// </summary>
/// <remarks>
/// Postings are selected and dated by <see cref="JournalAccountingDate"/>, the date that placed them in a
/// period, so an automatic fill is checked in the period of its trade date.
/// Only the closing book's gaps block its close, and only when another book of the entity still has an
/// effective posting for the event: another book's missing postings are that book's close question, so
/// period isolation between books holds, and a book's own posting that it fully reversed is a
/// cancellation, not a gap. The gate reads outside the close transaction; a close keeps its result
/// current by taking <see cref="HoldEntityPostingsAsync"/> before the check and releasing it only after
/// the period transition commits, so no posting or reversal of the entity commits in between. Books with no declaration have an
/// unknown requirement and never block. A store that cannot retain declarations, or an entity none
/// of whose books has declared anything, is not gated, so existing books close exactly as before.
/// </remarks>
public static class LedgerPeriodRequiredEventGate
{
    public const string MissingCode = "ledger-period.required-events-missing";
    private const int ListedEvents = 5;

    /// <summary>
    /// Holds off journal appends for the closing book's entity when the gate can refuse the close: the
    /// store retains declarations and can hold postings, and the closing book has declared what it
    /// recognizes. Returns <see langword="null"/> otherwise, leaving such closes exactly as before. The
    /// caller runs <see cref="EnsureRequiredEventsPostedAsync"/> and the period transition while holding it.
    /// </summary>
    public static async Task<IAsyncDisposable?> HoldEntityPostingsAsync(
        ILedgerJournalStore store,
        LedgerBookRecord book,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(book);
        if (store is not ILedgerEntityPostingHoldStore holds || store is not ILedgerBookEventRecognitionStore declarations)
            return null;

        // Only a book whose own declaration requires an event can be missing it.
        var declared = await declarations.ListEventRecognitionDeclarationsAsync(book.LedgerBookId, ct).ConfigureAwait(false);
        if (declared.Count == 0)
            return null;

        return await holds.HoldEntityPostingsAsync(book.FundProfileId, book.FundStructureNodeId, ct).ConfigureAwait(false);
    }

    public static async Task EnsureRequiredEventsPostedAsync(
        ILedgerJournalStore store,
        LedgerBookRecord book,
        LedgerAccountingPeriod period,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(period);
        if (store is not ILedgerBookEventRecognitionStore || period.LedgerBookId != book.LedgerBookId)
            return;

        var books = (await store.ListLedgerBooksAsync(book.FundProfileId, book.FundStructureNodeId, ct: ct).ConfigureAwait(false))
            .Where(candidate => string.Equals(candidate.FundProfileId?.Trim(), book.FundProfileId?.Trim(), StringComparison.Ordinal)
                && candidate.FundStructureNodeId == book.FundStructureNodeId
                && !LedgerEconomicEventCoverage.IsConsolidationBook(candidate))
            .OrderBy(static candidate => candidate.LedgerBookId)
            .ToArray();
        if (books.All(candidate => candidate.LedgerBookId != book.LedgerBookId))
            return;

        var requirements = await LedgerEconomicEventCoverageService.LoadRequirementsAsync(store, books, ct).ConfigureAwait(false);
        // The store filters by when a journal occurred, so read far enough to include an evening fill whose
        // trade date is the last day, then keep only what belongs to this period or an earlier one.
        var latest = JournalAccountingDate.LatestOccurrence(period.EndDate);
        var population = new List<(LedgerBookRecord, IReadOnlyList<LedgerJournalEntryRecord>)>(books.Length);
        foreach (var candidate in books)
        {
            var periods = await store.ListPeriodsAsync(ledgerBookId: candidate.LedgerBookId, ct: ct).ConfigureAwait(false);
            var owned = periods.Where(p => p.LedgerBookId == candidate.LedgerBookId).Select(static p => p.PeriodId).ToHashSet();
            var records = await store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: candidate.LedgerBookId, OccurredTo: latest), ct)
                .ConfigureAwait(false);
            if (records.Any(record => !owned.Contains(record.PeriodId)))
                throw new InvalidDataException("The retained journal population includes a posting outside the requested ledger book.");
            population.Add((candidate, records.Where(record => JournalAccountingDate.For(record.Entry) <= period.EndDate).ToArray()));
        }

        var coverage = LedgerEconomicEventCoverage.Evaluate(book.FundProfileId, book.FundStructureNodeId, population, [], latest,
            policyRequirements: requirements);
        var gaps = coverage.Events
            .Where(item => item.Status == LedgerEconomicEventCoverageStatusDto.Incomplete
                && item.MissingRequiredBookIds.Contains(book.LedgerBookId)
                // Only another book's effective posting makes this a cross-book gap. A book that posted
                // and then fully reversed its own event, with no other book posting it, cancelled it.
                && item.PostedBookIds.Any(id => id != book.LedgerBookId)
                && item.AccountingDate is { } date && date >= period.StartDate && date <= period.EndDate)
            .ToArray();
        if (gaps.Length == 0)
            return;

        var listed = string.Join("; ", gaps.Take(ListedEvents).Select(static item =>
            $"{item.EventType} {item.EventKeyKind}:{item.EventKey} on {item.AccountingDate:yyyy-MM-dd}"));
        throw new LedgerBookValidationException(
            $"{MissingCode}: ledger book '{book.DisplayName}' has not posted {gaps.Length} economic event(s) in period '{period.Label}' " +
            $"that its event-recognition declaration requires and another book of the entity has posted ({listed}" +
            (gaps.Length > ListedEvents ? "; …" : string.Empty) + "). Post them in this book before closing it.");
    }
}
