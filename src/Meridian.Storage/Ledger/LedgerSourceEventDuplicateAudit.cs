using System.Text.Json.Serialization;

namespace Meridian.Storage.Ledger;

/// <summary>How a group of journals sharing one source event inside one ledger book is shaped.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerSourceEventDuplicateKind>))]
public enum LedgerSourceEventDuplicateKind
{
    /// <summary>
    /// One originating posting plus adjustments or closing entries that carry the same source event
    /// (for example a correction). A book-scoped unique index would need to exempt non-originating kinds.
    /// </summary>
    OneOriginatingWithFollowUps = 0,

    /// <summary>
    /// More than one originating posting for the source event in the book, all under one posting
    /// aggregate. The aggregate-scoped guard should already prevent this; it needs investigation.
    /// </summary>
    MultipleOriginatingOneAggregate = 1,

    /// <summary>
    /// More than one originating posting for the source event in the book, under different posting
    /// aggregates (for example a loan aggregate and a book aggregate). This is the case today's
    /// aggregate-scoped guard does not catch, and a book-scoped index would refuse.
    /// </summary>
    MultipleOriginatingAcrossAggregates = 2,

    /// <summary>No originating posting: only adjustments or closing entries share the source event.</summary>
    NoOriginating = 3
}

/// <summary>One group of retained journals in one ledger book that share a source event.</summary>
public sealed record LedgerSourceEventDuplicateGroup(
    Guid LedgerBookId,
    Guid SourceEventId,
    LedgerSourceEventDuplicateKind Kind,
    IReadOnlyList<Guid> JournalEntryIds,
    IReadOnlyList<Guid> AggregateIds,
    IReadOnlyList<string> PostingKinds);

/// <summary>
/// Read-only audit of retained journals that share a source event inside one ledger book. It exists to
/// decide whether a <c>(ledger_book_id, source_event_id)</c> uniqueness rule can be enforced in storage:
/// today source-event idempotency is scoped to the posting aggregate, which is the book on governed
/// paths but the loan on direct lending. The audit changes nothing.
/// </summary>
public interface ILedgerSourceEventDuplicateAudit
{
    Task<IReadOnlyList<LedgerSourceEventDuplicateGroup>> ListBookSourceEventDuplicatesAsync(
        Guid ledgerBookId,
        CancellationToken ct = default);
}

/// <summary>Classifies a duplicate group from its retained posting kinds and aggregates.</summary>
public static class LedgerSourceEventDuplicateClassifier
{
    public static LedgerSourceEventDuplicateKind Classify(
        IReadOnlyList<(Guid AggregateId, string PostingKind)> journals)
    {
        ArgumentNullException.ThrowIfNull(journals);
        var originating = journals
            .Where(static journal => string.Equals(journal.PostingKind, "Originating", StringComparison.Ordinal))
            .ToArray();
        return originating.Length switch
        {
            0 => LedgerSourceEventDuplicateKind.NoOriginating,
            1 => LedgerSourceEventDuplicateKind.OneOriginatingWithFollowUps,
            _ when originating.Select(static journal => journal.AggregateId).Distinct().Count() > 1
                => LedgerSourceEventDuplicateKind.MultipleOriginatingAcrossAggregates,
            _ => LedgerSourceEventDuplicateKind.MultipleOriginatingOneAggregate
        };
    }
}
