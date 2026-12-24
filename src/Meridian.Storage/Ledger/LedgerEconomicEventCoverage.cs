using System.Globalization;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Shows, for one reporting entity, which of its ledger books have posted each economic event, and
/// whether every book the caller declared as required has done so. Read-only: it never posts,
/// restates, translates currency or compares amounts.
/// </summary>
/// <remarks>
/// <para>
/// Every book must belong to the same fund profile and fund-structure node. Books of another entity
/// are a consolidation question and are refused rather than silently mixed in. Books may keep
/// different functional currencies: coverage records which books posted an event, not how much, so
/// no translation is needed or applied.
/// </para>
/// <para>
/// Economic-event identity is resolved exactly as <see cref="LedgerBasisReconciliation"/> resolves it:
/// the execution fill the posting recorded, then its retained source event, then its
/// fund-administration event. Postings that retain none of these cannot be tied to an event; they
/// are counted per book as unattributed and never assigned to an event.
/// </para>
/// <para>
/// Which books must post an event is a policy decision the ledger does not hold. With no required
/// books declared, every event is <see cref="LedgerEconomicEventCoverageStatusDto.NotEvaluated"/>. With
/// a declared set, an event is <see cref="LedgerEconomicEventCoverageStatusDto.Incomplete"/> when any
/// required book has no posting of any kind for it by the cutoff, so a posting set that committed in
/// one book and failed in another stays visible.
/// </para>
/// <para>
/// Only an effective posting counts as coverage: one that is not a reversal and is not currently
/// reversed by the cutoff. <see cref="LedgerCorrectionLineage"/> decides which journals reverse or
/// correct which, from the evidence governed corrections retain, and groups each with the event of the
/// journal it corrects; both are listed with their link so the original -> reversal chain stays
/// visible. A book whose postings for an event were all reversed is reported in
/// <see cref="LedgerEconomicEventCoverageEventDto.ReversedBookIds"/> and is missing when required. A
/// later rebook or adjustment for the event, or a reversal of the reversal, counts as coverage again.
/// A reversal of a journal outside the population cannot be tied to an event and is unattributed.
/// </para>
/// <para>
/// The population is what had occurred by the cutoff instant. Each event is dated by
/// <see cref="JournalAccountingDate"/>, so an automatic fill carries its trade date, which can be the day
/// before or after the cutoff's day. A check of one period selects its postings by that date first, as
/// <see cref="LedgerPeriodRequiredEventGate"/> does.
/// </para>
/// </remarks>
public static class LedgerEconomicEventCoverage
{
    /// <summary>
    /// Whether the book is a dedicated consolidation book (the governed consolidation policies on a
    /// Primary book). Such books hold eliminations, not a basis representation of the entity.
    /// </summary>
    public static bool IsConsolidationBook(LedgerBookRecord book)
    {
        ArgumentNullException.ThrowIfNull(book);
        return book.AccountingBasis == AccountingBasisKindDto.Primary
            && (book.AccountingPolicyId?.Trim(), book.AccountingPolicyVersion?.Trim()) is
                ("consolidation-v1", "w10-v1") or ("consolidation-v2", "w10-v2") or
                ("consolidation-v3", "w10-v3") or ("consolidation-v4", "w10-v4");
    }

    public static LedgerEconomicEventCoverageDto Evaluate(
        string fundProfileId,
        Guid fundStructureNodeId,
        IReadOnlyList<(LedgerBookRecord Book, IReadOnlyList<LedgerJournalEntryRecord> Records)> books,
        IReadOnlyCollection<Guid> requiredBookIds,
        DateTimeOffset asOf,
        IReadOnlyCollection<Guid>? excludedConsolidationBookIds = null,
        LedgerEventRecognitionRequirements? policyRequirements = null)
    {
        if (string.IsNullOrWhiteSpace(fundProfileId))
            throw new ArgumentException("A fund profile is required.", nameof(fundProfileId));
        if (fundStructureNodeId == Guid.Empty)
            throw new ArgumentException("A fund-structure node is required.", nameof(fundStructureNodeId));
        ArgumentNullException.ThrowIfNull(books);
        ArgumentNullException.ThrowIfNull(requiredBookIds);
        if (policyRequirements is not null && requiredBookIds.Count > 0)
        {
            throw new ArgumentException(
                "Required books come either from the caller or from the books' declarations, not both.", nameof(requiredBookIds));
        }

        var profile = fundProfileId.Trim();
        var seen = new HashSet<Guid>();
        foreach (var (book, records) in books)
        {
            ArgumentNullException.ThrowIfNull(book);
            ArgumentNullException.ThrowIfNull(records);
            if (book.LedgerBookId == Guid.Empty)
                throw new ArgumentException("Every ledger book requires an identity.", nameof(books));
            if (!seen.Add(book.LedgerBookId))
                throw new ArgumentException($"Ledger book '{book.LedgerBookId:D}' was supplied more than once.", nameof(books));
            if (IsConsolidationBook(book))
            {
                throw new ArgumentException(
                    $"Ledger book '{book.LedgerBookId:D}' is a consolidation book. Coverage reports basis representations of one entity, not consolidation.",
                    nameof(books));
            }
            if (!Enum.IsDefined(book.AccountingBasis))
                throw new ArgumentException($"Ledger book '{book.LedgerBookId:D}' has no supported accounting basis.", nameof(books));
            if (!string.Equals(book.FundProfileId?.Trim(), profile, StringComparison.Ordinal)
                || book.FundStructureNodeId != fundStructureNodeId)
            {
                throw new ArgumentException(
                    $"Ledger book '{book.LedgerBookId:D}' belongs to a different reporting entity. Coverage across entities is consolidation, which this view does not perform.",
                    nameof(books));
            }
        }

        var required = requiredBookIds.ToHashSet();
        if (required.Contains(Guid.Empty))
            throw new ArgumentException("A required ledger book identity cannot be empty.", nameof(requiredBookIds));
        var unknown = required.Where(id => !seen.Contains(id)).Order().ToArray();
        if (unknown.Length > 0)
        {
            throw new ArgumentException(
                $"Required ledger book(s) {string.Join(", ", unknown.Select(static id => $"'{id:D}'"))} are not books of this reporting entity.",
                nameof(requiredBookIds));
        }

        var bookDtos = new List<LedgerEconomicEventCoverageBookDto>(books.Count);
        var events = new Dictionary<string, List<LedgerEconomicEventBookPostingDto>>(StringComparer.Ordinal);
        var eventTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var eventDates = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        var effectiveBooks = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        foreach (var (book, records) in books.OrderBy(static pair => pair.Book.LedgerBookId))
        {
            var unattributed = 0;
            var closing = 0;
            var population = new Dictionary<Guid, LedgerJournalEntryRecord>();
            foreach (var record in records)
            {
                ArgumentNullException.ThrowIfNull(record);
                if (record.Entry.Timestamp > asOf)
                    continue;
                if (record.AccountingBasis != book.AccountingBasis)
                {
                    throw new InvalidDataException(
                        $"Journal '{record.Entry.JournalEntryId}' carries basis '{record.AccountingBasis}' but was read for ledger book '{book.LedgerBookId}' kept on basis '{book.AccountingBasis}'.");
                }
                if (string.IsNullOrWhiteSpace(record.AccountingPolicyId) || string.IsNullOrWhiteSpace(record.AccountingPolicyVersion))
                    throw new InvalidDataException($"Journal '{record.Entry.JournalEntryId}' has no retained accounting policy attribution.");
                if (!population.TryAdd(record.Entry.JournalEntryId, record))
                    throw new InvalidDataException($"Journal '{record.Entry.JournalEntryId}' was read twice for ledger book '{book.LedgerBookId}'.");
            }

            var lineage = LedgerCorrectionLineage.Build(book.LedgerBookId, population);
            foreach (var (id, record) in population)
            {
                // A closing entry finalizes this book's own period; it is never a consequence another
                // book must also post, so treating it as an event would report a false gap.
                if (lineage.IsPeriodClose(id))
                {
                    closing++;
                    continue;
                }

                // A correction belongs to the event it corrects, whatever source event it was stamped with.
                if (lineage.EconomicEvent(id) is not { } resolved)
                {
                    unattributed++;
                    continue;
                }

                var key = string.Concat(resolved.Kind.ToString(), ":", resolved.Value);
                if (!events.TryGetValue(key, out var postings))
                {
                    events[key] = postings = [];
                    eventTypes[key] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    effectiveBooks[key] = [];
                }

                var reversalOf = lineage.ReversalOf(id);
                if (reversalOf is null)
                {
                    // The event's type and accounting date come from what was posted for it, never from
                    // a reversal, whose own type would otherwise make the event's type ambiguous. The
                    // date is the earliest such posting in any book.
                    if (LedgerCorrectionLineage.SourceEventType(record) is { } type)
                        eventTypes[key].Add(type);
                    var date = JournalAccountingDate.For(record.Entry);
                    eventDates[key] = eventDates.TryGetValue(key, out var earlier) && earlier < date ? earlier : date;
                }
                if (lineage.IsEffectivePosting(id))
                    effectiveBooks[key].Add(book.LedgerBookId);
                postings.Add(new LedgerEconomicEventBookPostingDto(book.LedgerBookId, book.AccountingBasis,
                    id, record.SourceEventId, record.PostingKind,
                    record.AccountingPolicyId.Trim(), record.AccountingPolicyVersion.Trim())
                {
                    ReversalOfJournalEntryId = reversalOf,
                    ReversedByJournalEntryId = lineage.ReversedBy(id)
                });
            }

            bookDtos.Add(new LedgerEconomicEventCoverageBookDto(book.LedgerBookId, book.DisplayName, book.AccountingBasis,
                (book.BaseCurrency ?? string.Empty).Trim().ToUpperInvariant(), book.AccountingPolicyId, book.AccountingPolicyVersion,
                required.Contains(book.LedgerBookId), population.Count, unattributed)
            { ClosingEntryJournalCount = closing });
        }

        var requiredOrdered = required.Order().ToArray();
        var orderedBooks = books.Select(static pair => pair.Book).OrderBy(static book => book.LedgerBookId).ToArray();
        var eventDtos = events
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                var separator = pair.Key.IndexOf(':', StringComparison.Ordinal);
                var kind = Enum.Parse<LedgerEconomicEventKeyKindDto>(pair.Key[..separator]);
                var postings = pair.Value
                    .OrderBy(static posting => posting.LedgerBookId)
                    .ThenBy(static posting => posting.JournalEntryId)
                    .ToArray();
                // Only a posting that is neither a reversal nor reversed leaves an effect in its book.
                var posted = effectiveBooks[pair.Key].Order().ToArray();
                var reversed = postings.Select(static posting => posting.LedgerBookId).Distinct()
                    .Where(id => !posted.Contains(id)).Order().ToArray();
                var types = eventTypes[pair.Key].Order(StringComparer.OrdinalIgnoreCase).ToArray();
                var eventType = types.Length == 1 ? types[0] : null;

                Guid[] eventRequired = requiredOrdered;
                Guid[] undeclared = [];
                string? notEvaluated = null;
                if (policyRequirements is not null)
                {
                    eventRequired = [];
                    if (types.Length == 0)
                        notEvaluated = "No source event type was retained on the event's postings, so no declaration can apply to it.";
                    else if (types.Length > 1)
                        notEvaluated = $"The event's postings retained conflicting source event types ({string.Join(", ", types)}).";
                    else if (!eventDates.TryGetValue(pair.Key, out var eventDate))
                        notEvaluated = "The event has no original posting by the cutoff, only reversals.";
                    else
                    {
                        var decisions = orderedBooks
                            .Select(book => (book.LedgerBookId, Decision: policyRequirements.Decide(book, eventType!, eventDate)))
                            .ToArray();
                        eventRequired = decisions.Where(static d => d.Decision == LedgerEventRequirementDecision.Required)
                            .Select(static d => d.LedgerBookId).ToArray();
                        undeclared = decisions.Where(static d => d.Decision == LedgerEventRequirementDecision.Undeclared)
                            .Select(static d => d.LedgerBookId).ToArray();
                        if (eventRequired.Length == 0)
                            notEvaluated = $"No book's declaration for the policy in force on {eventDate:yyyy-MM-dd} names event type '{eventType}'.";
                    }
                }

                var missing = eventRequired.Where(id => !posted.Contains(id)).ToArray();
                var status = eventRequired.Length == 0
                    ? LedgerEconomicEventCoverageStatusDto.NotEvaluated
                    : missing.Length == 0
                        ? LedgerEconomicEventCoverageStatusDto.Complete
                        : LedgerEconomicEventCoverageStatusDto.Incomplete;
                return new LedgerEconomicEventCoverageEventDto(kind, pair.Key[(separator + 1)..], status, posted, missing, postings)
                {
                    ReversedBookIds = reversed,
                    AccountingDate = eventDates.TryGetValue(pair.Key, out var accountingDate) ? accountingDate : null,
                    EventType = eventType,
                    UndeclaredBookIds = undeclared,
                    NotEvaluatedReason = notEvaluated
                };
            })
            .ToArray();

        var overall = eventDtos.Any(static item => item.Status == LedgerEconomicEventCoverageStatusDto.Incomplete)
            ? LedgerEconomicEventCoverageStatusDto.Incomplete
            : eventDtos.Any(static item => item.Status == LedgerEconomicEventCoverageStatusDto.Complete)
                ? LedgerEconomicEventCoverageStatusDto.Complete
                : policyRequirements is null && requiredOrdered.Length > 0
                    ? LedgerEconomicEventCoverageStatusDto.Complete
                    : LedgerEconomicEventCoverageStatusDto.NotEvaluated;
        var reason = overall switch
        {
            LedgerEconomicEventCoverageStatusDto.NotEvaluated when policyRequirements is not null =>
                "No event was required of any book by the books' event-recognition declarations.",
            LedgerEconomicEventCoverageStatusDto.NotEvaluated =>
                "No required books were declared, so a book without a posting for an event is not treated as missing.",
            LedgerEconomicEventCoverageStatusDto.Incomplete =>
                "At least one required book has no effective posting for an economic event that another book posted, or its posting was reversed.",
            _ => null
        };

        var result = new LedgerEconomicEventCoverageDto(overall, reason, profile, fundStructureNodeId, asOf,
            bookDtos, eventDtos, null)
        {
            ExcludedConsolidationBookIds = (excludedConsolidationBookIds ?? []).Distinct().Order().ToArray(),
            RequirementSource = policyRequirements is null
                ? LedgerEconomicEventRequirementSourceDto.Caller
                : LedgerEconomicEventRequirementSourceDto.Policy
        };
        return result with { ContentHash = ComputeContentHash(result) };
    }

    /// <summary>The tag governed postings retain with the source event type they were posted for.</summary>
    public const string SourceEventTypeTag = "sourceEventType";

    /// <summary>
    /// Deterministic hash of the result's content, built field by field so it does not depend on
    /// serializer settings. Retained results can be re-derived and compared exactly.
    /// </summary>
    private static string ComputeContentHash(LedgerEconomicEventCoverageDto result)
    {
        var builder = new StringBuilder();
        void Field(object? value) => builder.Append(value switch
        {
            null => "~",
            DateTimeOffset at => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            Guid id => id.ToString("D"),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()!.Replace("|", "\\|", StringComparison.Ordinal)
        }).Append('|');

        Field(result.Methodology);
        Field(result.FundProfileId);
        Field(result.FundStructureNodeId);
        Field(result.AsOf);
        Field(result.RequirementSource);
        foreach (var excluded in result.ExcludedConsolidationBookIds)
            Field(excluded);
        builder.Append('\n');
        foreach (var book in result.Books)
        {
            Field(book.LedgerBookId);
            Field(book.AccountingBasis);
            Field(book.BaseCurrency);
            Field(book.AccountingPolicyId);
            Field(book.AccountingPolicyVersion);
            Field(book.Required);
            Field(book.JournalCount);
            Field(book.UnattributedJournalCount);
            Field(book.ClosingEntryJournalCount);
            builder.Append('\n');
        }

        foreach (var item in result.Events)
        {
            Field(item.EventKeyKind);
            Field(item.EventKey);
            Field(item.Status);
            Field(item.AccountingDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Field(item.EventType);
            Field(item.NotEvaluatedReason);
            foreach (var undeclared in item.UndeclaredBookIds)
                Field(undeclared);
            // Under the Policy source the required set comes from declarations, which are not hashed, so
            // each event's book outcome is hashed directly: results that differ in which book is missing
            // must not share a hash.
            builder.Append("posted:");
            foreach (var posted in item.PostedBookIds)
                Field(posted);
            builder.Append("missing:");
            foreach (var missing in item.MissingRequiredBookIds)
                Field(missing);
            builder.Append("reversed:");
            foreach (var reversed in item.ReversedBookIds)
                Field(reversed);
            foreach (var posting in item.Postings)
            {
                Field(posting.LedgerBookId);
                Field(posting.JournalEntryId);
                Field(posting.SourceEventId);
                Field(posting.PostingKind);
                Field(posting.AccountingPolicyId);
                Field(posting.AccountingPolicyVersion);
                Field(posting.ReversalOfJournalEntryId);
                Field(posting.ReversedByJournalEntryId);
            }
            builder.Append('\n');
        }

        return Sha256Digest.ComputeUtf8(builder.ToString());
    }
}
