using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Whether the retained postings of one reporting entity's books cover each economic event in every
/// book the caller declared as required. Coverage compares which books posted an event, never the
/// amounts, so it neither asserts that the books ought to agree nor that every basis recognizes every
/// event.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerEconomicEventCoverageStatusDto>))]
public enum LedgerEconomicEventCoverageStatusDto
{
    /// <summary>
    /// No required books were declared. Which books posted each event is shown, but a book that did
    /// not post an event is not treated as missing: a basis may legitimately never recognize it.
    /// </summary>
    NotEvaluated = 0,

    /// <summary>
    /// Every required book has at least one effective posting for the event by the cutoff: a posting
    /// that is not a reversal and has not been reversed.
    /// </summary>
    Complete = 1,

    /// <summary>
    /// At least one required book has no effective posting for the event by the cutoff (none, or only
    /// reversed ones). A posting set that committed in some books and failed in others stays visible
    /// here rather than passing.
    /// </summary>
    Incomplete = 2,

    /// <summary>The retained population could not be read as one stable source; no coverage is reported.</summary>
    Unavailable = 3
}

/// <summary>One book of the reporting entity, as retained, and how many of its journals were read.</summary>
public sealed record LedgerEconomicEventCoverageBookDto(
    Guid LedgerBookId,
    string DisplayName,
    AccountingBasisKindDto AccountingBasis,
    string BaseCurrency,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    bool Required,
    int JournalCount,
    int UnattributedJournalCount)
{
    /// <summary>
    /// Period-close closing entries, and reversals of them, read for this book. They finalize the book's own period and are
    /// never another book's consequence of an economic event, so they are counted here, not as events.
    /// </summary>
    public int ClosingEntryJournalCount { get; init; }
}

/// <summary>
/// One economic event and the book-specific postings that consumed it. The event is recorded once;
/// each posting keeps its own book, journal, source-event and accounting-policy identity.
/// </summary>
public sealed record LedgerEconomicEventCoverageEventDto(
    LedgerEconomicEventKeyKindDto EventKeyKind,
    string EventKey,
    LedgerEconomicEventCoverageStatusDto Status,
    IReadOnlyList<Guid> PostedBookIds,
    IReadOnlyList<Guid> MissingRequiredBookIds,
    IReadOnlyList<LedgerEconomicEventBookPostingDto> Postings)
{
    public IReadOnlyList<Guid> PostedBookIds { get; init; } = PostedBookIds ?? [];
    public IReadOnlyList<Guid> MissingRequiredBookIds { get; init; } = MissingRequiredBookIds ?? [];
    public IReadOnlyList<LedgerEconomicEventBookPostingDto> Postings { get; init; } = Postings ?? [];

    /// <summary>
    /// Books that posted the event but whose every posting for it was reversed, or is itself a
    /// reversal, by the cutoff. Such a book has no effect from the event and is not in
    /// <see cref="PostedBookIds"/>; a later rebook puts it back.
    /// </summary>
    public IReadOnlyList<Guid> ReversedBookIds { get; init; } = [];

    /// <summary>
    /// The event's accounting date: the earliest date an original posting in any book was placed in a period
    /// by. That is the posting's UTC date, or the exchange trade date of an automatic fill.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AccountingDate { get; init; }

    /// <summary>The source event type the event's postings retained, when one is unambiguous.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EventType { get; init; }

    /// <summary>
    /// Under <see cref="LedgerEconomicEventRequirementSourceDto.Policy"/>, books with no event-recognition
    /// declaration for the policy in force on the event's date. Their requirement is unknown, so they are
    /// not treated as missing, and they are named so the gap in configuration is visible.
    /// </summary>
    public IReadOnlyList<Guid> UndeclaredBookIds { get; init; } = [];

    /// <summary>Why an event could not be evaluated under the policy requirement, when it could not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NotEvaluatedReason { get; init; }
}

/// <summary>
/// Read-only coverage of the economic events posted across every ledger book of one reporting
/// entity (fund profile and fund-structure node) at a cutoff. It reads retained postings only; it
/// never posts, restates, translates currency or infers a missing posting.
/// </summary>
public sealed record LedgerEconomicEventCoverageDto(
    LedgerEconomicEventCoverageStatusDto Status,
    string? Reason,
    string FundProfileId,
    Guid FundStructureNodeId,
    DateTimeOffset AsOf,
    IReadOnlyList<LedgerEconomicEventCoverageBookDto> Books,
    IReadOnlyList<LedgerEconomicEventCoverageEventDto> Events,
    string? ContentHash)
{
    public const string MethodologyVersion = "ledger-economic-event-coverage-v6";

    public IReadOnlyList<LedgerEconomicEventCoverageBookDto> Books { get; init; } = Books ?? [];
    public IReadOnlyList<LedgerEconomicEventCoverageEventDto> Events { get; init; } = Events ?? [];

    /// <summary>The methodology that produced this result, so a retained result stays interpretable.</summary>
    public string Methodology { get; init; } = MethodologyVersion;

    /// <summary>
    /// Dedicated consolidation books on the same node. Their elimination postings belong to
    /// consolidation, not to a basis representation of the entity, so they are left out and named here.
    /// </summary>
    public IReadOnlyList<Guid> ExcludedConsolidationBookIds { get; init; } = [];

    /// <summary>Where the required books for each event came from.</summary>
    public LedgerEconomicEventRequirementSourceDto RequirementSource { get; init; } = LedgerEconomicEventRequirementSourceDto.Caller;

    public bool RequirementDeclared => RequirementSource == LedgerEconomicEventRequirementSourceDto.Policy || Books.Any(static book => book.Required);
    public int CompleteEventCount => Events.Count(static item => item.Status == LedgerEconomicEventCoverageStatusDto.Complete);
    public int IncompleteEventCount => Events.Count(static item => item.Status == LedgerEconomicEventCoverageStatusDto.Incomplete);
}

/// <summary>Where economic-event coverage takes the books that must post each event from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerEconomicEventRequirementSourceDto>))]
public enum LedgerEconomicEventRequirementSourceDto
{
    /// <summary>The caller names the required books for every event; none named means nothing is required.</summary>
    Caller = 0,

    /// <summary>
    /// Each book's retained event-recognition declaration for the policy in force on the event's
    /// accounting date decides whether that book must post the event's type.
    /// </summary>
    Policy = 1
}

/// <summary>
/// A book's declaration, for one accounting policy version, of the source event types it recognizes
/// and therefore must post. Retained once per book and policy version and never changed: a different
/// set of event types is declared under a revised policy version.
/// </summary>
public sealed record LedgerBookEventRecognitionDeclarationDto(
    Guid LedgerBookId,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    IReadOnlyList<string> SourceEventTypes,
    string DeclaredBy,
    string Reason,
    DateTimeOffset RecordedAtUtc)
{
    public IReadOnlyList<string> SourceEventTypes { get; init; } = SourceEventTypes ?? [];
}

/// <summary>Request to declare the event types a book recognizes under one of its policy versions.</summary>
public sealed record DeclareLedgerBookEventRecognitionRequestDto(
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    IReadOnlyList<string> SourceEventTypes,
    string Reason)
{
    public IReadOnlyList<string> SourceEventTypes { get; init; } = SourceEventTypes ?? [];
}
