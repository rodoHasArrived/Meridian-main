using System.Text.Json.Serialization;

namespace Meridian.Application.Subscriptions.HoldingsMigration;

/// <summary>
/// The Meridian-native, versioned open-lot exchange contract (<c>meridian.open-lots</c> v1). One row is
/// one lot still open in one external account on one date: when it was acquired, how many units remain and
/// what they cost. It carries the source's own lot records; it selects no relief method, computes no gain
/// and never claims to list closed lots.
/// </summary>
public static class LotExchangeSchema
{
    public const string SchemaId = "meridian.open-lots";
    public const int SchemaVersion = 1;
    public const string CanonicalProfileId = "meridian-open-lots-v1";
    public const string HistoryClaim = "OpenLotsOnly";

    public const string SchemaVersionField = "schema_version";
    public const string AccountId = "account_id";
    public const string AsOfDate = "as_of_date";
    public const string InstrumentIdType = "instrument_id_type";
    public const string InstrumentId = "instrument_id";
    public const string LotId = "lot_id";
    public const string AcquisitionDate = "acquisition_date";
    public const string HoldingPeriodStart = "holding_period_start";
    public const string Quantity = "quantity";
    public const string CostPerUnit = "cost_per_unit";
    public const string CostTotal = "cost_total";
    public const string Currency = "currency";

    /// <summary>Columns written by the canonical export, in order. Every one may be mapped by a profile.</summary>
    public static readonly IReadOnlyList<string> CanonicalColumns =
    [
        SchemaVersionField, AccountId, AsOfDate, InstrumentIdType, InstrumentId, LotId, AcquisitionDate,
        HoldingPeriodStart, Quantity, CostPerUnit, CostTotal, Currency
    ];

    /// <summary>Context fields a profile may state once for the whole file. Dates of acquisition, units and costs never are.</summary>
    public static readonly IReadOnlySet<string> ConstantFields = new HashSet<string>(StringComparer.Ordinal)
    {
        AccountId, AsOfDate, InstrumentIdType, Currency
    };

    /// <summary>
    /// Fields every profile must bind. The acquisition date is one of them because a lot file without it is only
    /// a holdings file; a single row may still leave it empty, which is reported as unknown.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredFields =
        [AccountId, AsOfDate, InstrumentIdType, InstrumentId, AcquisitionDate, Quantity, Currency];

    /// <summary>Typed cells and column meanings for the canonical <c>.xlsx</c> export.</summary>
    public static readonly ExchangeWorkbookLayout WorkbookLayout = new(
        "lots",
        new HashSet<string>(StringComparer.Ordinal) { Quantity, CostPerUnit, CostTotal },
        new HashSet<string>(StringComparer.Ordinal) { AsOfDate, AcquisitionDate, HoldingPeriodStart },
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SchemaVersionField] = "Contract version (1). Other versions are rejected, never reinterpreted.",
            [AccountId] = "External account identifier. One account per file.",
            [AsOfDate] = "Date the lots were open. One date per file.",
            [InstrumentIdType] = "TICKER, ISIN, CUSIP, ...",
            [InstrumentId] = "Instrument identifier.",
            [LotId] = "The source system's lot identity, kept as text. Unique per instrument when stated.",
            [AcquisitionDate] = "Date the lot was acquired. Empty means unknown.",
            [HoldingPeriodStart] = "Earlier holding-period start, for example after a wash sale. Empty means it starts at acquisition.",
            [Quantity] = "Signed units still open; negative is a short lot.",
            [CostPerUnit] = "Cost of one unit in the row currency. Empty means not stated, never zero.",
            [CostTotal] = "Cost of the whole open lot, as a magnitude. Empty means not stated, never zero.",
            [Currency] = "ISO 4217 currency of the cost. Never converted."
        });
}

/// <summary>A reusable, revisioned mapping from one external system's lot export to the v1 contract. No expression is evaluated.</summary>
public sealed record LotExchangeProfile(
    string ProfileId,
    string SourceSystem,
    IReadOnlyDictionary<string, string> Columns,
    string DateFormat = "yyyy-MM-dd",
    HoldingsDecimalConvention DecimalConvention = HoldingsDecimalConvention.Point,
    IReadOnlyDictionary<string, string>? Constants = null,
    char Delimiter = ',');

public sealed record LotExchangeProfileRecord(
    LotExchangeProfile Profile, int Revision, string ProfileHash, string SavedBy, DateTimeOffset SavedAtUtc);

/// <summary>One interpreted lot. Costs are kept as the source stated them, so an export repeats them exactly.</summary>
public sealed record StagedLot(
    int RowNumber,
    HoldingsRowDisposition Disposition,
    string? AccountId,
    DateOnly? AsOfDate,
    string? InstrumentIdType,
    string? InstrumentId,
    string? LotId,
    DateOnly? AcquisitionDate,
    DateOnly? HoldingPeriodStart,
    decimal? Quantity,
    decimal? CostPerUnit,
    decimal? CostTotal,
    string? Currency,
    IReadOnlyList<string> SourceValues)
{
    [JsonIgnore]
    public string InstrumentKey => ExchangeIdentityMap.SourceKey(InstrumentIdType, InstrumentId, Currency);

    /// <summary>The date the holding period starts: the stated start, otherwise the acquisition date.</summary>
    [JsonIgnore]
    public DateOnly? EffectiveHoldingStart => HoldingPeriodStart ?? AcquisitionDate;
}

/// <summary>
/// Lots of one instrument, long cost and short proceeds apart. Unknown costs and dates are counted, never
/// treated as zero or as today.
/// </summary>
public sealed record LotInstrumentTotal(
    string InstrumentKey, int Lots, decimal Quantity, decimal KnownLongCost, decimal KnownShortCost, int UnknownCostLots, int UnknownDateLots,
    DateOnly? EarliestAcquisition, DateOnly? LatestAcquisition);

/// <summary>Native-currency lot cost, long and short apart: the proceeds of a short sale do not offset the cost of a purchase.</summary>
public sealed record LotCurrencyTotal(string Currency, int Lots, decimal KnownLongCost, decimal KnownShortCost, int UnknownCostLots);

public sealed record LotControlTotals(int Lots, IReadOnlyList<LotInstrumentTotal> Instruments, IReadOnlyList<LotCurrencyTotal> Currencies);

/// <summary>
/// A read-only, retained preview of one lot file interpreted through one profile revision. Staging changes no
/// account, holding, lot of record or ledger.
/// </summary>
public sealed record LotExchangeStage(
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
    IReadOnlyList<StagedLot> Rows,
    IReadOnlyList<HoldingsDiagnostic> Diagnostics,
    LotControlTotals ControlTotals)
{
    /// <summary>Content hash of this retained record (computed with this field null).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EvidenceHash { get; init; }

    [JsonIgnore]
    public IEnumerable<StagedLot> AcceptedLots => Rows.Where(r => r.Disposition == HoldingsRowDisposition.Accepted);
}

/// <summary>The identifying header of one retained lot stage. See <see cref="HoldingsStageSummary"/>.</summary>
public sealed record LotStageSummary(
    string StageId,
    string TenantId,
    string CompanyId,
    string ProfileId,
    int ProfileRevision,
    string SourceSystem,
    string SourceFileName,
    string? AccountId,
    DateOnly? AsOfDate,
    string StagedBy,
    DateTimeOffset StagedAtUtc,
    HoldingsStageStatus Status) : IExchangeStageHeader;

/// <inheritdoc cref="HoldingsStageList"/>
public sealed record LotStageList(IReadOnlyList<LotStageSummary> Stages, bool Truncated, int Unreadable);

public sealed record LotProfileList(IReadOnlyList<LotExchangeProfileRecord> Profiles, int Unreadable);

/// <summary>One instrument: the sum of its open lots against the position the holdings snapshot states.</summary>
public sealed record LotTieOutLine(
    string InstrumentKey,
    int Lots,
    decimal LotQuantity,
    decimal HoldingQuantity,
    decimal? QuantityDifference,
    RollForwardLineStatus QuantityStatus,
    decimal? LotCost,
    decimal? HoldingCost,
    decimal? CostDifference,
    RollForwardLineStatus CostStatus,
    int UnknownDateLots,
    string? Note)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceKeys { get; init; }
}

public sealed record LotTieOutReport(
    string LotsLabel,
    string HoldingsLabel,
    string AccountId,
    DateOnly AsOfDate,
    HoldingsReconciliationStatus Status,
    IReadOnlyList<LotTieOutLine> Lines,
    IReadOnlyList<string> Notes,
    ExchangeIdentityBasis IdentityBasis,
    IReadOnlyList<ExchangeIdentityLine> Identities)
{
    /// <summary>Identities of the retained inputs. Clients need not infer these from display labels.</summary>
    public string LotStageId { get; init; } = string.Empty;
    public string HoldingsStageId { get; init; } = string.Empty;
}

/// <summary>How a lot in one file is paired with a lot in another. The caller states it.</summary>
public enum LotMatchBasis
{
    /// <summary>Both files carry the same lot identities, for example before and after a move between systems that keep them.</summary>
    LotId,
    /// <summary>The systems number lots differently: lots with one acquisition date and one holding-period start are compared together, long and short apart.</summary>
    AcquisitionDate
}

public sealed record LotComparisonLine(
    string InstrumentKey,
    string Lot,
    int SourceLots,
    int DestinationLots,
    decimal? SourceQuantity,
    decimal? DestinationQuantity,
    decimal? QuantityDifference,
    decimal? SourceCost,
    decimal? DestinationCost,
    decimal? CostDifference,
    RollForwardLineStatus Status,
    string? Note)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SourceKeys { get; init; }
}

public sealed record LotComparisonReport(
    string SourceLabel,
    string DestinationLabel,
    DateOnly AsOfDate,
    LotMatchBasis MatchBasis,
    HoldingsReconciliationStatus Status,
    int MatchedLines,
    IReadOnlyList<LotComparisonLine> Lines,
    IReadOnlyList<string> Notes,
    ExchangeIdentityBasis IdentityBasis,
    IReadOnlyList<ExchangeIdentityLine> Identities)
{
    /// <summary>The order of the retained inputs determines the direction of the differences.</summary>
    public string SourceStageId { get; init; } = string.Empty;
    public string DestinationStageId { get; init; } = string.Empty;
}
