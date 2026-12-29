using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.AssetOperations;

/// <summary>
/// Same-currency positive fixed-rate bullet bond explanation. Null is unavailable, not zero.
/// The comparison is unposted and includes compatible principal and accrued carrying components.
/// </summary>
public sealed record AssetPositionBondValuationDto
{
    public required DateOnly SettlementDate { get; init; }
    public required DateOnly CarryingAsOfDate { get; init; }
    public DateOnly? AccrualStart { get; init; }
    public DateOnly? AccrualEnd { get; init; }
    public DateOnly? NextPaymentDate { get; init; }
    public string? DayCountConvention { get; init; }
    public string? CouponCashBasis { get; init; }
    public string Rounding { get; init; } = "Currency minor units; midpoint away from zero; clean and accrued rounded separately, dirty is their sum.";
    public string Completeness { get; init; } = "Unavailable";

    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? OriginalFace { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? AnnualCouponRate { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? AccruedInterestPer100 { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? CleanMarketValue { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? SettlementAccruedInterest { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? DirtyMarketValue { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? PrincipalCarryingAmount { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? AccruedInterestCarryingAmount { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? ComparableCarryingValue { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] public decimal? MarketOverBookDifference { get; init; }

    public SecurityPriceQuotationEvidence? Quotation { get; init; }
    /// <summary>Provider revision when explicitly supplied by the source contract; absence is unavailable, never inferred from a receipt.</summary>
    public string? ObservationRevision { get; init; }
    public DateTimeOffset? HierarchyAsOf { get; init; }
    public string? PriceSelectionContentSha256 { get; init; }
    public long SecurityVersion { get; init; }
    public string? SecurityTermsContentSha256 { get; init; }
    public IReadOnlyList<AssetValuationAccountingContributionDto> AccountingContributions { get; init; } = [];
    /// <summary>Verified acquisition and posted coupon sources that establish a compatible accrued carrying basis.</summary>
    public JsonElement? AccountingEvidence { get; init; }

    /// <summary>Exact server-resolved input snapshots, with decimal scalars encoded as strings.</summary>
    public JsonElement? InputEvidence { get; init; }
}

/// <summary>One actual posted line, preserving its original identity, policy, currency and amount.</summary>
public sealed record AssetValuationAccountingContributionDto(
    string Component, Guid JournalEntryId, Guid EntryId, Guid PeriodId, long GlobalSequence,
    DateOnly EffectiveDate, DateTimeOffset RecordedAt, string LedgerAccountName, string Currency,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Debit,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Credit,
    string AccountingPolicyId, string AccountingPolicyVersion, string? SourceContentSha256);

/// <summary>Retains an exact server-recalculated result only while its preview identity still matches.</summary>
public sealed record RetainAssetPositionValuationRequest(
    AssetPositionMarketValuationRequest Valuation, string ExpectedCalculationId);

/// <summary>A scoped immutable Evidence Vault document; reopening does not reselect current inputs.</summary>
public sealed record RetainedAssetPositionValuationDto(
    string CalculationId, string VaultId, string DocumentId, string ContentHashSha256,
    DateTimeOffset RetainedAt, AssetPositionMarketValuationDto Result);
