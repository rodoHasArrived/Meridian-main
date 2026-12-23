using System.Text.Json.Serialization;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// The Meridian-native, versioned holdings-snapshot exchange contract
/// (<c>meridian.holdings-snapshot</c> v1). One row is either one instrument position or one
/// native-currency cash balance for one external account on one as-of date. The contract carries
/// an opening state only: it never claims transaction, lot or cost-history completeness.
/// </summary>
public static class HoldingsSnapshotSchema
{
    public const string SchemaId = "meridian.holdings-snapshot";
    public const int SchemaVersion = 1;
    public const string CanonicalProfileId = "meridian-holdings-snapshot-v1";
    public const string HistoryClaim = "OpeningStateOnly";

    public const string SchemaVersionField = "schema_version";
    public const string RecordType = "record_type";
    public const string AccountId = "account_id";
    public const string AsOfDate = "as_of_date";
    public const string InstrumentIdType = "instrument_id_type";
    public const string InstrumentId = "instrument_id";
    public const string AssetClass = "asset_class";
    public const string Quantity = "quantity";
    public const string Side = "side";
    public const string Currency = "currency";
    public const string CostBasisPerUnit = "cost_basis_per_unit";
    public const string MarketValue = "market_value";
    public const string Amount = "amount";
    public const string SourceRecordId = "source_record_id";

    /// <summary>Columns written by the canonical export, in order.</summary>
    public static readonly IReadOnlyList<string> CanonicalColumns =
    [
        SchemaVersionField, RecordType, AccountId, AsOfDate, InstrumentIdType, InstrumentId, AssetClass,
        Quantity, Currency, CostBasisPerUnit, MarketValue, Amount, SourceRecordId
    ];

    /// <summary>Typed cells and column meanings for the canonical <c>.xlsx</c> export.</summary>
    public static readonly ExchangeWorkbookLayout WorkbookLayout = new(
        "holdings",
        new HashSet<string>(StringComparer.Ordinal) { Quantity, CostBasisPerUnit, MarketValue, Amount },
        new HashSet<string>(StringComparer.Ordinal) { AsOfDate },
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SchemaVersionField] = "Contract version (1). Other versions are rejected, never reinterpreted.",
            [RecordType] = "position or cash.",
            [AccountId] = "External account identifier. One account per file.",
            [AsOfDate] = "Observation date. One date per file.",
            [InstrumentIdType] = "TICKER, ISIN, CUSIP, ... (positions only).",
            [InstrumentId] = "Instrument identifier (positions only).",
            [AssetClass] = "Asset class; openings accept unit-priced equities only.",
            [Quantity] = "Signed units; negative is short (positions only).",
            [Currency] = "ISO 4217 native currency of the row. Never converted.",
            [CostBasisPerUnit] = "Cost per unit in the row currency. Empty means unknown, never zero.",
            [MarketValue] = "Observed market value. Empty means unknown.",
            [Amount] = "Cash balance in the row currency (cash rows only). Explicit 0 is evidence.",
            [SourceRecordId] = "Source system row identity; unique in the file."
        });

    /// <summary>Every field a mapping profile may bind to a source column.</summary>
    public static readonly IReadOnlySet<string> MappableFields = new HashSet<string>(StringComparer.Ordinal)
    {
        SchemaVersionField, RecordType, AccountId, AsOfDate, InstrumentIdType, InstrumentId, AssetClass,
        Quantity, Side, Currency, CostBasisPerUnit, MarketValue, Amount, SourceRecordId
    };

    /// <summary>
    /// Context fields that a profile may declare as a file-wide constant. Monetary values and
    /// quantities are never defaultable.
    /// </summary>
    public static readonly IReadOnlySet<string> ConstantFields = new HashSet<string>(StringComparer.Ordinal)
    {
        RecordType, AccountId, AsOfDate, InstrumentIdType, AssetClass, Currency
    };

    /// <summary>Fields that must be bound (by column, or by constant where permitted).</summary>
    public static readonly IReadOnlyList<string> RequiredFields =
        [RecordType, AccountId, AsOfDate, InstrumentIdType, InstrumentId, AssetClass, Quantity, Currency];
}

public enum HoldingsDecimalConvention
{
    /// <summary><c>1234.56</c>; no grouping separators, no currency symbols, no parentheses.</summary>
    Point,
    /// <summary><c>1234,56</c>; no grouping separators, no currency symbols, no parentheses.</summary>
    Comma
}

public enum HoldingsQuantityConvention
{
    /// <summary>Quantity carries its own sign; negative is a short position.</summary>
    Signed,
    /// <summary>Quantity is non-negative and a mapped side column states long or short.</summary>
    UnsignedWithSide
}

/// <summary>
/// A reusable, revisioned mapping from one external system's holdings export to the v1 contract.
/// Value maps translate source vocabularies explicitly; nothing is inferred from field names and
/// no expression is evaluated.
/// </summary>
public sealed record HoldingsMigrationProfile(
    string ProfileId,
    string SourceSystem,
    IReadOnlyDictionary<string, string> Columns,
    string DateFormat = "yyyy-MM-dd",
    HoldingsDecimalConvention DecimalConvention = HoldingsDecimalConvention.Point,
    HoldingsQuantityConvention QuantityConvention = HoldingsQuantityConvention.Signed,
    IReadOnlyDictionary<string, string>? Constants = null,
    IReadOnlyDictionary<string, string>? RecordTypeValues = null,
    IReadOnlyDictionary<string, string>? SideValues = null,
    char Delimiter = ',');

public sealed record HoldingsMigrationProfileRecord(
    HoldingsMigrationProfile Profile, int Revision, string ProfileHash, string SavedBy, DateTimeOffset SavedAtUtc);

public enum HoldingsRecordType { Position, Cash }

public enum HoldingsRowDisposition { Accepted, Rejected, Duplicate }

public enum HoldingsDiagnosticSeverity { Blocking, Warning }

public enum HoldingsStageStatus { Ready, Blocked }

public sealed record HoldingsDiagnostic(
    int? RowNumber, string? Field, string Code, HoldingsDiagnosticSeverity Severity, string Message);

/// <summary>One interpreted source row; <see cref="SourceValues"/> retains the original observation.</summary>
public sealed record StagedHoldingRow(
    int RowNumber,
    HoldingsRowDisposition Disposition,
    HoldingsRecordType? RecordType,
    string? AccountId,
    DateOnly? AsOfDate,
    string? InstrumentIdType,
    string? InstrumentId,
    string? AssetClass,
    decimal? Quantity,
    string? Currency,
    decimal? CostBasisPerUnit,
    decimal? MarketValue,
    decimal? Amount,
    string? SourceRecordId,
    IReadOnlyList<string> SourceValues);

/// <summary>Native-currency totals. Unknown values are counted, never summed as zero.</summary>
public sealed record HoldingsCurrencyTotals(
    string Currency,
    int CashRecords,
    decimal? CashBalance,
    int PositionRecords,
    decimal KnownCostBasisTotal,
    int UnknownCostBasisCount,
    decimal KnownMarketValueTotal,
    int UnknownMarketValueCount);

public sealed record HoldingsInstrumentTotal(
    string InstrumentKey, string InstrumentIdType, string InstrumentId, string Currency,
    decimal Quantity, decimal? CostBasisTotal, decimal? MarketValue);

public sealed record HoldingsControlTotals(
    int PositionRecords,
    int CashRecords,
    IReadOnlyList<HoldingsCurrencyTotals> Currencies,
    IReadOnlyList<HoldingsInstrumentTotal> Instruments);

/// <summary>
/// A read-only, retained preview of one holdings file interpreted through one profile revision.
/// Staging never changes subscriptions, Security Master, accounts or the ledger.
/// </summary>
public sealed record HoldingsMigrationStage(
    string StageId,
    string StageHash,
    string TenantId,
    string CompanyId,
    string SchemaId,
    int SchemaVersion,
    string ProfileId,
    int ProfileRevision,
    string ProfileHash,
    string SourceSystem,
    string SourceFileName,
    string SourceContentHash,
    long SourceBytes,
    string? AccountId,
    DateOnly? AsOfDate,
    string StagedBy,
    DateTimeOffset StagedAtUtc,
    HoldingsStageStatus Status,
    string HistoryClaim,
    IReadOnlyList<string> SourceHeaders,
    IReadOnlyList<string> UnmappedColumns,
    IReadOnlyList<string> ProfileConstantFields,
    IReadOnlyList<StagedHoldingRow> Rows,
    IReadOnlyList<HoldingsDiagnostic> Diagnostics,
    HoldingsControlTotals ControlTotals,
    IReadOnlyList<string> OpeningBalanceBlockers)
{
    /// <summary>Content hash of this retained record (computed with this field null).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EvidenceHash { get; init; }
}

public sealed record HoldingsMigrationAcceptRequest(
    Guid RunId,
    string ExpectedStageHash,
    Guid FinancialAccountId,
    Guid LedgerBookId,
    Guid PeriodId,
    bool PrepareOpeningBalances = false,
    bool SubscribeTrades = false,
    bool SubscribeDepth = false,
    bool CreateWatchlist = false);

public enum HoldingsReconciliationStatus { Reconciled, Breaks, NotComparable }

public sealed record HoldingsQuantityBreak(
    string InstrumentKey, decimal? SourceQuantity, decimal? DestinationQuantity, decimal? Difference)
{
    /// <summary>The source identifiers behind this line; set when instruments are matched through the Security Master.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceKeys { get; init; }

    /// <summary>Why the quantities could not be compared; null when they were.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

public sealed record HoldingsMonetaryBreak(
    string Currency, string Measure, decimal? Source, decimal? Destination, decimal? Difference, string Note);

/// <summary>
/// A source-to-destination control-total comparison. Breaks are reported, never adjusted; matching
/// record counts never imply financial completeness.
/// </summary>
public sealed record HoldingsReconciliationReport(
    string SourceLabel,
    string DestinationLabel,
    DateOnly? SourceAsOfDate,
    DateOnly? DestinationAsOfDate,
    HoldingsReconciliationStatus Status,
    bool RecordCountsMatch,
    int MatchedInstruments,
    IReadOnlyList<HoldingsQuantityBreak> QuantityBreaks,
    IReadOnlyList<HoldingsMonetaryBreak> MonetaryBreaks,
    IReadOnlyList<string> Notes)
{
    public ExchangeIdentityBasis IdentityBasis { get; init; }

    /// <summary>How each source identifier was matched; empty when identifiers are compared as written.</summary>
    public IReadOnlyList<ExchangeIdentityLine> Identities { get; init; } = [];
}

public sealed record HoldingsExportResult(
    string SchemaId, int SchemaVersion, string Csv, string ContentHash, int Rows, IReadOnlyList<string> OmittedFields);
