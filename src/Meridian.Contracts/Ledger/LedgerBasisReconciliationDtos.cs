using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Outcome of reconciling two ledger books of one reporting entity. The status describes what the
/// retained postings establish; it never asserts that the two books ought to agree.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerBasisReconciliationStatusDto>))]
public enum LedgerBasisReconciliationStatusDto
{
    /// <summary>
    /// Every per-account difference is attributed to a shared or one-sided economic event, or to a
    /// period close. An attributed difference may still need action: see
    /// <see cref="LedgerBasisReconciliationDto.EventsAwaitingPosting"/>.
    /// </summary>
    Explained = 0,

    /// <summary>At least one account carries a difference no retained economic-event identity explains.</summary>
    UnexplainedResidual = 1,

    /// <summary>The books do not share a reporting entity or functional currency; no amounts are compared.</summary>
    Incompatible = 2,

    /// <summary>The retained population could not be read as one stable source; no amounts are compared.</summary>
    Unavailable = 3
}

/// <summary>
/// How one economic event contributes to the difference between two books on one account.
/// The categories describe where the difference comes from, not whether either treatment is correct.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerBasisDifferenceKindDto>))]
public enum LedgerBasisDifferenceKindDto
{
    /// <summary>Both books posted this event to this account, at different amounts.</summary>
    Measurement = 0,

    /// <summary>Both books posted this event, but only one of them posted it to this account.</summary>
    Classification = 1,

    /// <summary>
    /// Only one book has an effective posting of this event by the cutoff, and the other book's
    /// event-recognition declaration does not settle why. A timing difference and an event the other
    /// basis never recognizes cannot be told apart, so neither is assumed.
    /// </summary>
    RecognitionOrTiming = 2,

    /// <summary>Postings that carry no economic-event identity; the residual is preserved, never forced to zero.</summary>
    Unattributed = 3,

    /// <summary>
    /// Period-close closing entries, and reversals of them. They move a book's own temporary balances
    /// into equity when that book closes, so two books closed at different times differ by them without
    /// any difference in recognition or measurement. They never change net assets.
    /// </summary>
    PeriodClose = 4,

    /// <summary>
    /// Only one book has an effective posting of this event, and the declaration of the other book for
    /// the policy in force on the event's date does not name its type. That is read as outside the declared policy, but an omission may also be
    /// an oversight, so clients name the event type for confirmation instead of presenting it as settled.
    /// </summary>
    NotRecognized = 5,

    /// <summary>
    /// Only one book has an effective posting of this event, and the declaration of the other book for
    /// the policy in force on the event's date requires it: that book has yet to post it, or reversed it.
    /// </summary>
    AwaitingPosting = 6
}

/// <summary>Where a posting's economic-event identity came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerEconomicEventKeyKindDto>))]
public enum LedgerEconomicEventKeyKindDto
{
    /// <summary>The execution fill the posting recorded. Fill postings stamp book-scoped source events, so the fill is the shared identity.</summary>
    Fill = 0,

    /// <summary>The source event the posting retained.</summary>
    SourceEvent = 1,

    /// <summary>The fund-administration event the posting recorded.</summary>
    FundEvent = 2
}

/// <summary>An accounting policy version observed on retained postings, with how many journals carry it.</summary>
public sealed record LedgerBasisPolicyAttributionDto(
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    int JournalCount);

/// <summary>One side of a basis reconciliation, as the retained book and its postings describe it.</summary>
public sealed record LedgerBasisReconciliationBookDto(
    Guid LedgerBookId,
    string DisplayName,
    AccountingBasisKindDto AccountingBasis,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    string BaseCurrency,
    int JournalCount,
    IReadOnlyList<LedgerBasisPolicyAttributionDto> PostedPolicies)
{
    /// <summary>
    /// The policy versions the included postings were actually made under. A book whose current
    /// policy was revised keeps reporting its earlier postings under the version that produced them.
    /// </summary>
    public IReadOnlyList<LedgerBasisPolicyAttributionDto> PostedPolicies { get; init; } = PostedPolicies ?? [];
}

/// <summary>One economic event's contribution to the difference on one account.</summary>
public sealed record LedgerBasisDifferenceAttributionDto(
    LedgerBasisDifferenceKindDto Kind,
    LedgerEconomicEventKeyKindDto? EventKeyKind,
    string? EventKey,
    decimal PrimaryAmount,
    decimal ComparisonAmount,
    decimal Difference,
    IReadOnlyList<Guid> PrimaryJournalEntryIds,
    IReadOnlyList<Guid> ComparisonJournalEntryIds)
{
    public IReadOnlyList<Guid> PrimaryJournalEntryIds { get; init; } = PrimaryJournalEntryIds ?? [];
    public IReadOnlyList<Guid> ComparisonJournalEntryIds { get; init; } = ComparisonJournalEntryIds ?? [];

    /// <summary>For an event only one book carries, the source event type its postings retained, when unambiguous.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EventType { get; init; }

    /// <summary>For an event only one book carries, the UTC date of its earliest original posting in either book.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? AccountingDate { get; init; }

    /// <summary>Why a <see cref="LedgerBasisDifferenceKindDto.RecognitionOrTiming"/> difference could not be settled.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnsettledReason { get; init; }
}

/// <summary>
/// One account's balance in both books, in the account's normal-balance sign. Difference is
/// comparison minus primary and always equals Explained plus UnexplainedResidual exactly.
/// </summary>
public sealed record LedgerBasisReconciliationLineDto(
    string AccountName,
    string AccountType,
    string? Symbol,
    Guid? SecurityId,
    string? FinancialAccountId,
    bool PostedInPrimary,
    bool PostedInComparison,
    decimal PrimaryBalance,
    decimal ComparisonBalance,
    decimal Difference,
    decimal Explained,
    decimal UnexplainedResidual,
    IReadOnlyList<LedgerBasisDifferenceAttributionDto> Attributions)
{
    public IReadOnlyList<LedgerBasisDifferenceAttributionDto> Attributions { get; init; } = Attributions ?? [];
}

/// <summary>
/// A statement section of the cross-basis bridge. The five account types each sum the accounts of
/// that type in their normal-balance sign; <see cref="NetAssets"/> is assets less liabilities.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerBasisBridgeSectionKindDto>))]
public enum LedgerBasisBridgeSectionKindDto
{
    Assets = 0,
    Liabilities = 1,
    Equity = 2,
    Revenue = 3,
    Expenses = 4,
    NetAssets = 5
}

/// <summary>
/// One statement section bridged from the primary book to the comparison book:
/// <c>PrimaryTotal + Measurement + Classification + RecognitionOrTiming + NotRecognized + AwaitingPosting
/// + PeriodClose + UnexplainedResidual = ComparisonTotal</c>, exactly. Each step sums the per-account attributions of that kind, so the bridge explains the
/// section with the same economic-event evidence as the account lines and never forces agreement.
/// </summary>
public sealed record LedgerBasisBridgeSectionDto(
    LedgerBasisBridgeSectionKindDto Section,
    int AccountCount,
    decimal PrimaryTotal,
    decimal Measurement,
    decimal Classification,
    decimal RecognitionOrTiming,
    decimal UnexplainedResidual,
    decimal ComparisonTotal)
{
    /// <summary>Events the other book's declared policy does not recognize.</summary>
    public decimal NotRecognized { get; init; }

    /// <summary>Events the other book's declared policy requires but that book does not carry.</summary>
    public decimal AwaitingPosting { get; init; }

    /// <summary>Closing entries one book has made and the other has not, or made at a different amount.</summary>
    public decimal PeriodClose { get; init; }

    public decimal Difference => ComparisonTotal - PrimaryTotal;
}

/// <summary>A book-specific posting made for one economic event.</summary>
public sealed record LedgerEconomicEventBookPostingDto(
    Guid LedgerBookId,
    AccountingBasisKindDto AccountingBasis,
    Guid JournalEntryId,
    Guid? SourceEventId,
    LedgerPostingKindDto PostingKind,
    string AccountingPolicyId,
    string AccountingPolicyVersion)
{
    /// <summary>
    /// The journal this posting reverses, when it is a reversal of a journal in the same book's
    /// population. Omitted when null so existing payloads are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReversalOfJournalEntryId { get; init; }

    /// <summary>
    /// The reversal that undoes this posting as of the cutoff.
    /// Omitted when null so existing payloads are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReversedByJournalEntryId { get; init; }
}

/// <summary>
/// The book-specific postings that consumed one economic event. The event itself is recorded once;
/// each book's posting keeps its own journal, source-event and policy identity. The posted flags state
/// whether the book still carries an effective posting; a reversed posting stays listed with its link.
/// </summary>
public sealed record LedgerEconomicEventLineageDto(
    LedgerEconomicEventKeyKindDto EventKeyKind,
    string EventKey,
    bool PostedInPrimary,
    bool PostedInComparison,
    IReadOnlyList<LedgerEconomicEventBookPostingDto> Postings)
{
    public IReadOnlyList<LedgerEconomicEventBookPostingDto> Postings { get; init; } = Postings ?? [];
}

/// <summary>
/// Read-only reconciliation of two ledger books of one reporting entity at one cutoff. It compares
/// retained postings only; it never posts, restates, translates currency or forces equality.
/// </summary>
public sealed record LedgerBasisReconciliationDto(
    LedgerBasisReconciliationStatusDto Status,
    string? Reason,
    DateTimeOffset AsOf,
    string? FunctionalCurrency,
    LedgerBasisReconciliationBookDto Primary,
    LedgerBasisReconciliationBookDto Comparison,
    IReadOnlyList<LedgerBasisReconciliationLineDto> Lines,
    IReadOnlyList<LedgerEconomicEventLineageDto> EconomicEvents,
    string? ContentHash)
{
    public const string MethodologyVersion = "ledger-basis-reconciliation-v2";

    public IReadOnlyList<LedgerBasisReconciliationLineDto> Lines { get; init; } = Lines ?? [];
    public IReadOnlyList<LedgerEconomicEventLineageDto> EconomicEvents { get; init; } = EconomicEvents ?? [];

    /// <summary>The methodology that produced this result, so a retained result stays interpretable.</summary>
    public string Methodology { get; init; } = MethodologyVersion;

    /// <summary>
    /// Statement-level bridge derived from <see cref="Lines"/>. Empty when the books were not
    /// compared. It is a presentation of the account lines, which the content hash already covers,
    /// so it adds no figure the hash does not bind.
    /// </summary>
    public IReadOnlyList<LedgerBasisBridgeSectionDto> Bridge { get; init; } = [];

    public int AccountsWithDifference => Lines.Count(static line => line.Difference != 0m);

    /// <summary>
    /// Economic events one book carries and the other book's own declaration requires but it does not
    /// carry. The amounts are attributed, but the difference is a missing posting, not methodology.
    /// </summary>
    public int EventsAwaitingPosting => Lines.SelectMany(static line => line.Attributions)
        .Where(static attribution => attribution.Kind == LedgerBasisDifferenceKindDto.AwaitingPosting)
        .Select(static attribution => (attribution.EventKeyKind, attribution.EventKey)).Distinct().Count();

    public int AccountsWithUnexplainedResidual => Lines.Count(static line => line.UnexplainedResidual != 0m);
}
