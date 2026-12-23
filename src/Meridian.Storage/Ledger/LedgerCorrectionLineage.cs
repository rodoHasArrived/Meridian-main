using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Links the corrections retained in one ledger book to the journals they correct, so an economic
/// event's postings, reversals and rebooks in that book are read as one history. Used by both
/// <see cref="LedgerEconomicEventCoverage"/> and <see cref="LedgerBasisReconciliation"/>, so the two
/// never disagree about which postings are still in effect.
/// </summary>
/// <remarks>
/// <para>
/// A journal is a <b>reversal</b> of another journal in the same book when either it carries the
/// ledger's explicit <c>reversal.of</c>/<c>reversalOfJournalEntryId</c> tag, or it is an adjustment
/// that retained the other as its <see cref="LedgerJournalEntryRecord.SourceJournalEntryId"/> and its
/// lines cancel that journal exactly on every account. Governed corrections retain the second form:
/// they carry no reversal tag, and a source-journal link alone also describes a rebook, so the
/// amounts decide.
/// </para>
/// <para>
/// A journal is <b>in effect</b> unless a reversal of it is itself in effect. Reversing a reversal
/// therefore reinstates the original. Posting refuses to take one journal back twice
/// (<see cref="AlreadyReversedCode"/>), but books may hold two from before; the journal is then still reversed and the surplus stays a
/// visible balance, rather than making the whole book, and other books' closes, unreadable.
/// </para>
/// <para>
/// A correction belongs to the economic event of the journal it corrects, because a correction
/// command stamps its own draft id as its source event. The exception is a non-reversing adjustment
/// that retained a source event type its predecessor did not: that is an event of its own.
/// </para>
/// </remarks>
internal sealed class LedgerCorrectionLineage
{
    /// <summary>Code of the refusal to take back a journal that a reversal or rebook has already taken back.</summary>
    public const string AlreadyReversedCode = "ledger-journal.already-reversed";

    private static readonly string[] ReversalTags = [LedgerJournalReversal.ReversalOfTag, "reversalOfJournalEntryId"];

    private readonly IReadOnlyDictionary<Guid, LedgerJournalEntryRecord> _journals;
    private readonly Dictionary<Guid, Guid> _reversalOf = [];
    private readonly Dictionary<Guid, Guid> _corrects = [];
    private readonly HashSet<Guid> _dangling = [];
    private readonly HashSet<Guid> _tagged = [];
    private readonly ILookup<Guid, Guid> _reversals;
    private readonly Dictionary<Guid, bool> _inEffect = [];

    private LedgerCorrectionLineage(Guid ledgerBookId, IReadOnlyDictionary<Guid, LedgerJournalEntryRecord> journals)
    {
        _journals = journals;
        foreach (var record in journals.Values)
        {
            var id = record.Entry.JournalEntryId;
            var tagged = TaggedReversalTarget(record);
            if (tagged is not null)
                _tagged.Add(id);
            if (CorrectionTarget(record) is not { } predecessorId)
                continue;
            if (!journals.TryGetValue(predecessorId, out var predecessor))
            {
                // What it corrects is not in this book's population, so its event cannot be known
                // unless it states an event type of its own.
                if (tagged is not null || SourceEventType(record) is null)
                    _dangling.Add(id);
                continue;
            }

            if (Reverses(record, predecessor))
                _reversalOf[id] = _corrects[id] = predecessorId;
            else if (SourceEventType(record) is not { } type
                || string.Equals(type, SourceEventType(predecessor), StringComparison.OrdinalIgnoreCase))
                _corrects[id] = predecessorId;
        }

        foreach (var start in _corrects.Keys)
        {
            var seen = new HashSet<Guid> { start };
            for (var at = start; _corrects.TryGetValue(at, out var next); at = next)
            {
                if (!seen.Add(next))
                    throw new InvalidDataException($"The retained corrections of journal '{start}' in ledger book '{ledgerBookId}' form a cycle.");
            }
        }

        _reversals = _reversalOf.ToLookup(static pair => pair.Value, static pair => pair.Key);
        foreach (var id in journals.Keys)
        {
            var effective = _reversals[id].Where(_tagged.Contains).Where(IsInEffect).Order().Take(2).ToArray();
            if (effective.Length > 1)
            {
                throw new InvalidDataException(
                    $"Journal '{id}' in ledger book '{ledgerBookId}' is reversed by both '{effective[0]}' and '{effective[1]}'.");
            }
        }
    }

    /// <summary>Links one book's journals. Each journal id must appear once.</summary>
    public static LedgerCorrectionLineage Build(Guid ledgerBookId, IReadOnlyDictionary<Guid, LedgerJournalEntryRecord> journals)
    {
        ArgumentNullException.ThrowIfNull(journals);
        return new LedgerCorrectionLineage(ledgerBookId, journals);
    }

    /// <summary>The journal the record says it corrects, or null when it is not a correction.</summary>
    public static Guid? CorrectionTarget(LedgerJournalEntryRecord record)
    {
        var target = TaggedReversalTarget(record)
            ?? (record.PostingKind == LedgerPostingKindDto.Adjustment ? record.SourceJournalEntryId : null);
        return target is { } id && id != Guid.Empty && id != record.Entry.JournalEntryId ? id : null;
    }

    /// <summary>Whether <paramref name="correction"/> reverses <paramref name="original"/>, rather than rebooking or adjusting it.</summary>
    public static bool Reverses(LedgerJournalEntryRecord correction, LedgerJournalEntryRecord original)
        => CorrectionTarget(correction) == original.Entry.JournalEntryId
            && (TaggedReversalTarget(correction) is not null || CancelsExactly(correction.Entry, original.Entry));

    /// <summary>
    /// Whether <paramref name="correction"/> takes the whole of <paramref name="original"/> back: a reversal, or a
    /// rebook, which posts the full inverse and its replacement as one journal.
    /// </summary>
    public static bool TakesBack(LedgerJournalEntryRecord correction, LedgerJournalEntryRecord original)
    {
        if (CorrectionTarget(correction) != original.Entry.JournalEntryId)
            return false;
        if (Reverses(correction, original))
            return true;
        var unmatched = correction.Entry.Lines.ToList();
        foreach (var line in original.Entry.Lines)
        {
            var index = unmatched.FindIndex(candidate => candidate.Account == line.Account
                && LedgerRetainedValueComparison.AmountsMatch(candidate.Debit, line.Credit)
                && LedgerRetainedValueComparison.AmountsMatch(candidate.Credit, line.Debit));
            if (index < 0)
                return false;
            unmatched.RemoveAt(index);
        }
        return true;
    }

    /// <summary>The journal in this population that <paramref name="journalId"/> reverses, or null.</summary>
    public Guid? ReversalOf(Guid journalId) => _reversalOf.TryGetValue(journalId, out var original) ? original : null;

    /// <summary>The reversal currently cancelling <paramref name="journalId"/>, or null when it is in effect.</summary>
    public Guid? ReversedBy(Guid journalId)
    {
        foreach (var reversal in _reversals[journalId].Order())
        {
            if (IsInEffect(reversal))
                return reversal;
        }

        return null;
    }

    /// <summary>Whether the journal states an effect of its event that the book still carries.</summary>
    public bool IsEffectivePosting(Guid journalId) => !_reversalOf.ContainsKey(journalId) && IsInEffect(journalId);

    /// <summary>
    /// Whether the journal is a period-close closing entry, or a reversal of one (a governed reopen
    /// posts that reversal as an adjustment). Neither is another book's consequence of an event.
    /// </summary>
    public bool IsPeriodClose(Guid journalId)
    {
        for (var at = journalId; ; at = _reversalOf[at])
        {
            if (_journals[at].PostingKind == LedgerPostingKindDto.ClosingEntry)
                return true;
            if (!_reversalOf.ContainsKey(at))
                return false;
        }
    }

    /// <summary>The economic event the journal belongs to, or null when its retained evidence names none.</summary>
    public (LedgerEconomicEventKeyKindDto Kind, string Value)? EconomicEvent(Guid journalId)
    {
        var at = journalId;
        while (_corrects.TryGetValue(at, out var predecessor))
            at = predecessor;
        return _dangling.Contains(at) ? null : LedgerBasisReconciliation.ResolveEconomicEvent(_journals[at]);
    }

    /// <summary>The source event type the posting retained, or null.</summary>
    public static string? SourceEventType(LedgerJournalEntryRecord record)
        => record.Entry.Metadata.Tags?.TryGetValue(LedgerEconomicEventCoverage.SourceEventTypeTag, out var type) == true
            && !string.IsNullOrWhiteSpace(type) ? type.Trim() : null;

    private bool IsInEffect(Guid journalId)
    {
        if (_inEffect.TryGetValue(journalId, out var known))
            return known;
        return _inEffect[journalId] = !_reversals[journalId].Any(IsInEffect);
    }

    private static Guid? TaggedReversalTarget(LedgerJournalEntryRecord record)
    {
        var tags = record.Entry.Metadata.Tags;
        if (tags is null)
            return null;
        foreach (var tag in ReversalTags)
        {
            if (tags.TryGetValue(tag, out var value) && Guid.TryParse(value, out var id) && id != Guid.Empty)
                return id;
        }

        return null;
    }

    /// <summary>
    /// Whether the correction leaves the original with no balance effect on any account. A journal that
    /// moves nothing between accounts (a reclass between dimensions of one account) nets to zero on its
    /// own, so there the individual lines must be exact inverses instead.
    /// </summary>
    private static bool CancelsExactly(JournalEntry correction, JournalEntry original)
    {
        var originalNet = Net(original);
        if (originalNet.Count == 0)
            return IntercompanyJournalCorrectionEvidence.IsExactInverse(correction, original);
        var correctionNet = Net(correction);
        return correctionNet.Count == originalNet.Count
            && originalNet.All(pair => correctionNet.TryGetValue(pair.Key, out var amount) && LedgerRetainedValueComparison.AmountsMatch(amount, -pair.Value));
    }

    private static Dictionary<LedgerAccount, decimal> Net(JournalEntry entry)
        => entry.Lines.GroupBy(static line => line.Account)
            .Select(static group => (Account: group.Key, Amount: group.Sum(static line => line.Debit - line.Credit)))
            .Where(static pair => pair.Amount != 0m)
            .ToDictionary(static pair => pair.Account, static pair => pair.Amount);
}
