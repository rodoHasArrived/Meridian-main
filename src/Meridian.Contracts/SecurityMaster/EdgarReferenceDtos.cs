using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Request for EDGAR reference-data ingest.
/// </summary>
public sealed record EdgarIngestRequest(
    string Scope = "all-filers",
    bool IncludeXbrl = false,
    string? Cik = null,
    int? MaxFilers = null,
    bool DryRun = false,
    bool IncludeFilingDocuments = false)
{
    /// <summary>
    /// The person or workload on whose authority the ingest runs, recorded as the author of every
    /// security, amendment and issuer link it writes. The host sets it from the authenticated session;
    /// it is never read from, or written to, a request body. A run that writes is refused without it.
    /// </summary>
    [JsonIgnore]
    public string? InitiatedBy { get; init; }
}

/// <summary>
/// Summary returned after an EDGAR ingest run.
/// </summary>
public sealed record EdgarIngestResult(
    int FilersProcessed,
    int TickerAssociationsStored,
    int FactsStored,
    int SecurityDataStored,
    int SecuritiesCreated,
    int SecuritiesAmended,
    int SecuritiesSkipped,
    int ConflictsDetected,
    bool DryRun,
    IReadOnlyList<string> Errors)
{
    /// <summary>ADR-033: securities newly linked to their issuer in the entity master (by CIK) during this run.</summary>
    public int IssuersLinked { get; init; }

    /// <summary>
    /// New securities staged as governed creation drafts because the Institutional governance profile is
    /// in force. In a dry run, the drafts the run would stage. None of them is created until an
    /// independent reviewer approves the draft and it is published.
    /// </summary>
    public int CreationDraftsStaged { get; init; }

    /// <summary>New securities skipped because an earlier run's creation draft is still open.</summary>
    public int CreationDraftsPending { get; init; }

    /// <summary>
    /// New securities skipped because a reviewer rejected, or an operator discarded, a draft with the same
    /// content. A row whose source changed is staged again.
    /// </summary>
    public int CreationDraftsRejected { get; init; }

    /// <summary>New securities refused because governed creation is required and this host cannot stage drafts.</summary>
    public int CreationsRefused { get; init; }
}

/// <summary>
/// Local EDGAR filer reference record derived from the SEC submissions API.
/// </summary>
public sealed record EdgarFilerRecord(
    string Cik,
    string Name,
    string? EntityType,
    string? Sic,
    string? SicDescription,
    string? Category,
    string? StateOfIncorporation,
    string? StateOfIncorporationDescription,
    string? FiscalYearEnd,
    string? Ein,
    string? Description,
    string? Website,
    string? InvestorWebsite,
    string? Phone,
    EdgarAddress? BusinessAddress,
    EdgarAddress? MailingAddress,
    bool? InsiderTransactionForOwnerExists,
    bool? InsiderTransactionForIssuerExists,
    IReadOnlyList<string> Flags,
    IReadOnlyList<string> Tickers,
    IReadOnlyList<string> Exchanges,
    IReadOnlyList<EdgarFormerName> FormerNames,
    IReadOnlyList<EdgarFilingSummary> RecentFilings,
    DateTimeOffset RetrievedAtUtc)
{
    /// <summary>True only when all explicitly referenced historical submission files were retrieved and checked.</summary>
    public bool HistoricalFilesComplete { get; init; }
    public string? SourceSha256 { get; init; }
}

public sealed record EdgarAddress(
    string? Street1,
    string? Street2,
    string? City,
    string? StateOrCountry,
    string? StateOrCountryDescription,
    string? ZipCode);

public sealed record EdgarFormerName(
    string Name,
    DateOnly? From,
    DateOnly? To);

/// <summary>
/// Association between an EDGAR filer and a listed ticker or mutual-fund series/class identifier.
/// </summary>
public sealed record EdgarTickerAssociation(
    string Cik,
    string Ticker,
    string? Name,
    string? Exchange,
    string? SeriesId,
    string? ClassId,
    string? SecurityType,
    string Source);

public sealed record EdgarFilingSummary(
    string Cik,
    string AccessionNumber,
    string Form,
    DateOnly? FilingDate,
    DateOnly? ReportDate,
    string? PrimaryDocument,
    string? PrimaryDocDescription,
    string? FileNumber,
    string? FilmNumber,
    string? Items,
    long? Size,
    bool? IsXbrl,
    bool? IsInlineXbrl,
    IReadOnlyList<string> SecurityDataTags)
{
    // Acceptance is SEC filing-system time, not proof of public dissemination.
    public DateTimeOffset? AcceptedAtUtc { get; init; }
    public string? SourceSha256 { get; init; }
    public string? SourceLocation { get; init; }
    public bool IsAmendment => Form.EndsWith("/A", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Security-specific data parsed from EDGAR filing documents and retained outside Security Master.
/// </summary>
public sealed record EdgarSecurityDataRecord(
    string Cik,
    IReadOnlyList<EdgarDebtOfferingTerms> DebtOfferings,
    IReadOnlyList<EdgarFundHolding> FundHoldings,
    DateTimeOffset RetrievedAtUtc);

public sealed record EdgarDebtOfferingTerms(
    string Cik,
    string AccessionNumber,
    string Form,
    string SourceDocument,
    string? SourceDocumentDescription,
    string? IssuerName,
    string? SecurityTitle,
    string? Cusip,
    string? Isin,
    string? Currency,
    decimal? PrincipalAmount,
    decimal? IssueSize,
    decimal? CouponRate,
    string? CouponType,
    string? DayCount,
    string? InterestPaymentFrequency,
    DateOnly? IssueDate,
    DateOnly? MaturityDate,
    DateOnly? FirstInterestPaymentDate,
    string? Seniority,
    string? Ranking,
    bool? IsCallable,
    DateOnly? FirstCallDate,
    decimal? OfferingPrice,
    decimal? MinimumDenomination,
    decimal? AdditionalDenomination,
    string? Trustee,
    IReadOnlyList<string> Underwriters,
    IReadOnlyList<string> RedemptionTerms,
    decimal ExtractionConfidence,
    IReadOnlyList<string> ExtractionNotes);

public sealed record EdgarFundHolding(
    string Cik,
    string AccessionNumber,
    string Form,
    string SourceDocument,
    string? HoldingName,
    string? IssuerName,
    string? Title,
    string? Cusip,
    string? Isin,
    string? Ticker,
    string? Lei,
    string? AssetCategory,
    string? IssuerCategory,
    string? Country,
    string? Currency,
    decimal? Balance,
    string? Units,
    decimal? ValueUsd,
    decimal? PercentageOfNetAssets,
    decimal? CouponRate,
    DateOnly? MaturityDate,
    bool? Restricted,
    string? FairValueLevel);

/// <summary>
/// Normalized XBRL fact retained in the local EDGAR facts store.
/// </summary>
public sealed record EdgarXbrlFact(
    string Cik,
    string Taxonomy,
    string Concept,
    string Unit,
    decimal? NumericValue,
    string? RawValue,
    DateOnly? StartDate,
    DateOnly? EndDate,
    int? FiscalYear,
    string? FiscalPeriod,
    string? Form,
    string? AccessionNumber,
    DateOnly? FiledDate,
    string? Frame)
{
    public string? SourceSha256 { get; init; }
    public string? SourceLocation { get; init; }
}

/// <summary>
/// Common issuer-level facts selected from the full XBRL fact history for fast lookup.
/// </summary>
public sealed record IssuerFactSnapshot(
    string Cik,
    DateTimeOffset AsOfUtc,
    EdgarXbrlFact? TradingSymbol,
    EdgarXbrlFact? Security12bTitle,
    EdgarXbrlFact? SecurityExchangeName,
    EdgarXbrlFact? EntityFileNumber,
    EdgarXbrlFact? Assets,
    EdgarXbrlFact? Liabilities,
    EdgarXbrlFact? StockholdersEquity,
    EdgarXbrlFact? Revenue,
    EdgarXbrlFact? NetIncomeLoss,
    EdgarXbrlFact? EarningsPerShareDiluted,
    EdgarXbrlFact? OperatingCashFlow,
    EdgarXbrlFact? SharesOutstanding,
    EdgarXbrlFact? CommonStockSharesIssued,
    EdgarXbrlFact? WeightedAverageBasicSharesOutstanding,
    EdgarXbrlFact? WeightedAverageDilutedSharesOutstanding,
    EdgarXbrlFact? PublicFloat);

/// <summary>
/// Stored fact partition for a single EDGAR filer.
/// </summary>
public sealed record EdgarFactsRecord(
    string Cik,
    IReadOnlyList<EdgarXbrlFact> Facts,
    IssuerFactSnapshot? Snapshot,
    DateTimeOffset RetrievedAtUtc)
{
    /// <summary>Content-addressed historical research dataset, when coverage was checked and retained.</summary>
    public string? ResearchDatasetId { get; init; }
}

public sealed record EdgarReferenceDataManifest(
    DateTimeOffset UpdatedAtUtc,
    int TickerAssociationCount,
    int FilerPartitionCount,
    int FactPartitionCount,
    int SecurityDataPartitionCount);
