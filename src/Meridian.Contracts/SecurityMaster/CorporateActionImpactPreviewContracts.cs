namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// What a source proposal could affect, read before it is accepted. It is information, not approval
/// evidence: it is a point-in-time read, it calculates no money effect, and it changes nothing.
/// </summary>
/// <param name="IsCorrection">True when the proposal replaces an action already accepted.</param>
/// <param name="SupersededAction">The action being replaced; null for a first-time action or when it could not be established.</param>
/// <param name="HoldingDates">The day before each ex-date involved: the proposed one and the replaced one.</param>
/// <param name="JournalsFrom">
/// First accounting date searched for journals: the earliest ex-date in the amendment chain. Only a
/// journal recorded on a corporate-action case can be earlier. Null when journals were not searched.
/// </param>
/// <param name="SearchedBookCount">Books of the caller's company, readable by the caller, that were searched.</param>
/// <param name="Lots">The first rows. A lot has one row for each holding date on which it was open.</param>
/// <param name="LotCount">Different lots found, however many dates each was held on.</param>
/// <param name="LotRowCount">All lot rows found, including those left out of <paramref name="Lots"/>.</param>
/// <param name="JournalCount">All journals found; <paramref name="Journals"/> holds the first rows only.</param>
/// <param name="IsReadComplete">
/// Every read this preview attempted succeeded and found no lot that might be this security but does not
/// say so. It is not proof that the list covers every effect:
/// manual and imported entries record no corporate action.
/// </param>
public sealed record CorporateActionImpactPreviewDto(
    Guid ProposalId,
    long ProposalVersion,
    Guid SecurityId,
    bool IsCorrection,
    CorporateActionDto ProposedAction,
    CorporateActionDto? SupersededAction,
    IReadOnlyList<DateOnly> HoldingDates,
    DateOnly? JournalsFrom,
    int SearchedBookCount,
    IReadOnlyList<CorporateActionImpactLotDto> Lots,
    int LotCount,
    int LotRowCount,
    IReadOnlyList<CorporateActionImpactJournalDto> Journals,
    int JournalCount,
    bool IsReadComplete,
    IReadOnlyList<CorporateActionImpactIssueDto> Issues,
    DateTimeOffset GeneratedAtUtc);

/// <param name="Side">The book position's side: Long, Short, Asset or Liability.</param>
/// <param name="QuantityBasis">Units or Face; null when the lot retains neither.</param>
/// <param name="CostBasis">Open functional cost at the end of <paramref name="HoldingDate"/>, before any later change. Null when it cannot be established, never zero and never today's cost.</param>
public sealed record CorporateActionImpactLotDto(
    Guid LedgerBookId,
    string BookName,
    Guid TaxLotRecordId,
    string LotId,
    DateOnly HoldingDate,
    string Side,
    decimal OpenQuantity,
    string? QuantityBasis,
    decimal? CostBasis,
    string Currency);

/// <param name="PeriodStatus">Null when the accounting period could not be read.</param>
/// <param name="TotalDebits">Debit total in the book's base currency.</param>
public sealed record CorporateActionImpactJournalDto(
    Guid JournalEntryId,
    Guid LedgerBookId,
    string BookName,
    Guid PeriodId,
    string? PeriodLabel,
    string? PeriodStatus,
    DateOnly AccountingDate,
    string Description,
    decimal TotalDebits,
    string Currency,
    string Link,
    string LinkReason);

/// <param name="Code">One of <see cref="CorporateActionImpactIssueCodes"/>.</param>
public sealed record CorporateActionImpactIssueDto(string Code, string Message, Guid? LedgerBookId = null);

/// <summary>Whether a journal records the corporate action, or only touches the same security.</summary>
public static class CorporateActionImpactLinks
{
    public const string RecordedLink = "RecordedLink";
    public const string NoRecordedLink = "NoRecordedLink";
}

/// <summary>Why a journal is listed.</summary>
public static class CorporateActionImpactLinkReasons
{
    /// <summary>An automated dividend journal whose retained key names the action.</summary>
    public const string DividendPosting = "DividendPosting";
    /// <summary>The journal posted by a processing case for the action.</summary>
    public const string ProcessingCase = "ProcessingCase";
    /// <summary>A reversal or adjustment of a journal that has a recorded link.</summary>
    public const string FollowsLinkedJournal = "FollowsLinkedJournal";
    /// <summary>The journal identifies the security but not the action.</summary>
    public const string SecurityOnLine = "SecurityOnLine";
    /// <summary>The journal identifies no security; only its ticker matches.</summary>
    public const string SymbolOnly = "SymbolOnly";
}

public static class CorporateActionImpactIssueCodes
{
    public const string PredecessorConflict = "PredecessorConflict";
    public const string PredecessorMissing = "PredecessorMissing";
    public const string BooksUnavailable = "BooksUnavailable";
    public const string BooksWithheld = "BooksWithheld";
    public const string LotBooksUnavailable = "LotBooksUnavailable";
    public const string UnidentifiedLots = "UnidentifiedLots";
    public const string UnidentifiedLotsUnreadable = "UnidentifiedLotsUnreadable";
    public const string BookLotsUnreadable = "BookLotsUnreadable";
    public const string NoBookPosition = "NoBookPosition";
    public const string LotCostUnavailable = "LotCostUnavailable";
    public const string BookJournalsUnreadable = "BookJournalsUnreadable";
    public const string TickersUnavailable = "TickersUnavailable";
    public const string CasesUnavailable = "CasesUnavailable";
    public const string CaseListTruncated = "CaseListTruncated";
    public const string LinkedJournalNotFound = "LinkedJournalNotFound";
    public const string PeriodUnavailable = "PeriodUnavailable";
}
