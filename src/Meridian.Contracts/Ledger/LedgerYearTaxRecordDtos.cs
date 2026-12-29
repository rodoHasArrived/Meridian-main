namespace Meridian.Contracts.Ledger;

/// <summary>
/// One ledger book's tax-relevant figures for a calendar year, read from posted journals and retained
/// lots. It supports preparation by a tax professional and is not tax advice. Amounts and quantities
/// are invariant plain decimal text so clients keep every digit.
/// </summary>
/// <param name="Through">Last effective date included.</param>
/// <param name="OpenLots">Null when the open lots could not be established; never an implied zero.</param>
/// <param name="Gaps">What stands between these figures and a complete record, found in this book's data.</param>
/// <param name="Limits">What this record never covers, whatever the data says.</param>
public sealed record LedgerYearTaxRecordDto(
    Guid LedgerBookId,
    string BookName,
    string FunctionalCurrency,
    int Year,
    DateOnly From,
    DateOnly Through,
    DateTimeOffset EvaluatedAt,
    string Purpose,
    IReadOnlyList<LedgerYearTaxGainDto> Gains,
    LedgerYearTaxTieOutDto TieOut,
    IReadOnlyList<LedgerYearTaxSaleDto> Sales,
    IReadOnlyList<LedgerYearTaxAmountDto> Income,
    IReadOnlyList<LedgerYearTaxAmountDto> Expenses,
    IReadOnlyList<LedgerYearTaxOpenLotDto>? OpenLots,
    IReadOnlyList<LedgerYearTaxGapDto> Gaps,
    IReadOnlyList<string> Limits);

/// <summary>Totals for one holding period, from sales whose amounts are all known.</summary>
public sealed record LedgerYearTaxGainDto(
    string Character,
    string Proceeds,
    string CostBasis,
    string EconomicGainOrLoss,
    string DeferredLoss,
    string RecognizedGainOrLoss);

/// <summary>The record's recognized result against the realized gain and loss accounts.</summary>
public sealed record LedgerYearTaxTieOutDto(
    string RecordRecognized,
    string LedgerRealized,
    string Difference,
    IReadOnlyList<LedgerYearTaxDifferenceDto> Differences);

public sealed record LedgerYearTaxDifferenceDto(
    LedgerYearTaxPostingDto Posting, string RecordRecognized, string LedgerRealized, string Reason);

/// <param name="InTotals">False when an amount is missing, so the sale is left out of the gain totals.</param>
public sealed record LedgerYearTaxSaleDto(
    LedgerYearTaxPostingDto Posting, bool InTotals, LedgerDisposalTaxResultDto Result);

/// <summary>Posted movement of one income or expense account, positive in its normal direction.</summary>
public sealed record LedgerYearTaxAmountDto(
    string Type, string AccountName, string Amount, IReadOnlyList<LedgerYearTaxPostingDto> Postings);

/// <summary>One posted journal behind a figure.</summary>
/// <param name="Amount">The journal's contribution to the figure, or null for a sale.</param>
/// <param name="SelfAttested">Prepared and attested by the same person; not independently reviewed.</param>
public sealed record LedgerYearTaxPostingDto(
    Guid JournalEntryId,
    Guid PeriodId,
    DateOnly EffectiveDate,
    string Description,
    string? Amount,
    bool SelfAttested,
    IReadOnlyList<LedgerYearTaxDocumentDto> Documents);

public sealed record LedgerYearTaxDocumentDto(string EvidenceId, string Kind, string Label);

/// <param name="CharacterIfSold">Holding period if sold on the record's last date; null for a short lot.</param>
public sealed record LedgerYearTaxOpenLotDto(
    string LotId,
    string AccountName,
    string? Symbol,
    DateOnly AcquiredDate,
    DateOnly HoldingPeriodStart,
    string Quantity,
    string CostBasis,
    string? CharacterIfSold);

public sealed record LedgerYearTaxGapDto(string Code, string Message, int Count);
