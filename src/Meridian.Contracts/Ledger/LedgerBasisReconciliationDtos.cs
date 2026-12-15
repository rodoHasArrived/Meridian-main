using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Outcome of reconciling two ledger books of one reporting entity. The status describes what the
/// retained postings establish; it never asserts that the two books ought to agree.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<LedgerBasisReconciliationStatusDto>))]
public enum LedgerBasisReconciliationStatusDto
{
    /// <summary>Every per-account difference is attributed to a shared or one-sided economic event.</summary>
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
    /// Only one book has posted this event by the cutoff. The retained postings cannot tell a
    /// timing difference from an event the other basis never recognizes, so neither is assumed.
    /// </summary>
    RecognitionOrTiming = 2,

    /// <summary>Postings that carry no economic-event identity; the residual is preserved, never forced to zero.</summary>
    Unattributed = 3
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
/// <c>PrimaryTotal + Measurement + Classification + RecognitionOrTiming + UnexplainedResidual = ComparisonTotal</c>,
/// exactly. Each step sums the per-account attributions of that kind, so the bridge explains the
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
    /// population. Set by economic-event coverage; omitted when null so existing payloads are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReversalOfJournalEntryId { get; init; }

    /// <summary>
    /// The reversal that fully undid this posting by the cutoff. Set by economic-event coverage;
    /// omitted when null so existing payloads are unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReversedByJournalEntryId { get; init; }
}

/// <summary>
/// The book-specific postings that consumed one economic event. The event itself is recorded once;
/// each book's posting keeps its own journal, source-event and policy identity.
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
    public const string MethodologyVersion = "ledger-basis-reconciliation-v1";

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
    public int AccountsWithUnexplainedResidual => Lines.Count(static line => line.UnexplainedResidual != 0m);
}
