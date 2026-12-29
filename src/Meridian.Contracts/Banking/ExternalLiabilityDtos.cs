using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;

namespace Meridian.Contracts.Banking;

[JsonConverter(typeof(JsonStringEnumConverter<ExternalFacilityKind>))]
public enum ExternalFacilityKind
{
    CreditLine = 1,
    SecuritiesBackedLine = 2,
    TermLoan = 3,
    Repo = 4,
    Other = 5
}

[JsonConverter(typeof(JsonStringEnumConverter<ExternalRateBasis>))]
public enum ExternalRateBasis
{
    Fixed = 1,
    Floating = 2
}

[JsonConverter(typeof(JsonStringEnumConverter<ExternalLiabilitySource>))]
public enum ExternalLiabilitySource
{
    Manual = 1,
    Statement = 2
}

/// <summary>
/// Request to record what is owed to an outside lender on one date. Every economic field is
/// optional: leave out what is not known, because a missing value is kept as unknown, never as zero.
/// </summary>
/// <param name="FacilityId">Omit to start a facility; supply the retained id to add to one.</param>
/// <param name="ObservationId">Caller-stable id. Repeating it with the same content records nothing new.</param>
/// <param name="SupersedesObservationId">The observation this one corrects. A correction needs a note.</param>
/// <param name="FixedRatePercent">Annual rate in percent; only with a fixed basis.</param>
/// <param name="FloatingIndex">Reference rate name, such as SOFR; only with a floating basis.</param>
/// <param name="SpreadPercent">Annual spread over the index in percent; only with a floating basis.</param>
/// <param name="EvidenceReference">Where the figures come from; required for a statement.</param>
/// <param name="NextRateResetDate">Next rate reset reported for a floating facility. Omit when unknown.</param>
public sealed record RecordExternalLiabilityRequest(
    string LenderName,
    ExternalFacilityKind FacilityKind,
    string Currency,
    DateOnly AsOfDate,
    ExternalLiabilitySource Source,
    Guid? FacilityId = null,
    Guid? ObservationId = null,
    [property: JsonConverter(typeof(OptionalTreasuryDecimalConverter))] decimal? PrincipalOutstanding = null,
    [property: JsonConverter(typeof(OptionalTreasuryDecimalConverter))] decimal? CommittedLimit = null,
    ExternalRateBasis? RateBasis = null,
    [property: JsonConverter(typeof(OptionalTreasuryDecimalConverter))] decimal? FixedRatePercent = null,
    string? FloatingIndex = null,
    [property: JsonConverter(typeof(OptionalTreasuryDecimalConverter))] decimal? SpreadPercent = null,
    DateOnly? MaturityDate = null,
    [property: JsonConverter(typeof(OptionalTreasuryDecimalConverter))] decimal? AccruedInterest = null,
    string? CollateralDescription = null,
    [property: JsonConverter(typeof(OptionalTreasuryDecimalConverter))] decimal? CollateralValue = null,
    string? EvidenceReference = null,
    string? Note = null,
    Guid? SupersedesObservationId = null,
    DateOnly? NextRateResetDate = null);

/// <summary>One retained, dated statement of what is owed on one facility. It is never edited.</summary>
/// <param name="SupersededByObservationId">The correction that replaced this observation, if any.</param>
/// <param name="NextRateResetDate">Reported reset date for this observation, if known.</param>
public sealed record ExternalLiabilityObservationDto(
    Guid ObservationId,
    Guid FacilityId,
    string FundProfileId,
    string LenderName,
    ExternalFacilityKind FacilityKind,
    string Currency,
    DateOnly AsOfDate,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? PrincipalOutstanding,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? CommittedLimit,
    ExternalRateBasis? RateBasis,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? FixedRatePercent,
    string? FloatingIndex,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? SpreadPercent,
    DateOnly? MaturityDate,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? AccruedInterest,
    string? CollateralDescription,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? CollateralValue,
    ExternalLiabilitySource Source,
    string? EvidenceReference,
    string? Note,
    string RecordedBy,
    DateTimeOffset RecordedAt,
    Guid? SupersedesObservationId,
    Guid? SupersededByObservationId = null,
    DateOnly? NextRateResetDate = null);

/// <summary>A one-observation lender statement. Preview never records an observation.</summary>
public sealed record LenderStatementPreviewRequest(string Csv);

public sealed record LenderStatementPreviewDto(RecordExternalLiabilityRequest Observation, bool AlreadyRecorded);

/// <summary>One outside facility: its latest uncorrected observation, and everything recorded for it.</summary>
/// <param name="History">Newest as-of date first, including corrected observations.</param>
public sealed record ExternalLiabilityFacilityDto(
    Guid FacilityId,
    ExternalLiabilityObservationDto Current,
    IReadOnlyList<ExternalLiabilityObservationDto> History);

public sealed record ExternalLiabilityListDto(
    string FundProfileId,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<ExternalLiabilityFacilityDto> Facilities);

/// <summary>What is owed to outside lenders in one currency. Nothing is converted.</summary>
/// <param name="PrincipalOutstanding">Sum of the known principals; null when none is known.</param>
/// <param name="FacilitiesWithUnknownPrincipal">Facilities left out of the sum. When above zero, the sum is a minimum.</param>
/// <param name="AccruedInterest">Sum of the known accrued interest, not included in the principal; null when none is known.</param>
public sealed record ExternalLiabilityCurrencyTotalDto(
    string Currency,
    int FacilityCount,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? PrincipalOutstanding,
    int FacilitiesWithUnknownPrincipal,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? AccruedInterest,
    int FacilitiesWithUnknownAccruedInterest,
    DateOnly OldestAsOfDate,
    DateOnly LatestAsOfDate)
{
    public bool TotalUnavailable =>
        (PrincipalOutstanding is null && FacilitiesWithUnknownPrincipal < FacilityCount) ||
        (AccruedInterest is null && FacilitiesWithUnknownAccruedInterest < FacilityCount);
}

/// <summary>
/// Outside borrowing beside broker margin borrowing for one fund. The two are never added together.
/// </summary>
/// <param name="BrokerMargin">What the fund's brokers last reported, by environment and currency; null when it could not be read.</param>
/// <param name="BrokerMarginAccountsNotReported">Broker accounts with no usable report; they are in no broker figure.</param>
public sealed record ExternalLiabilityTotalsDto(
    string FundProfileId,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<ExternalLiabilityCurrencyTotalDto> ExternalLiabilities,
    IReadOnlyList<BrokerFinancingCurrencyDto>? BrokerMargin,
    int? BrokerMarginAccountsNotReported,
    IReadOnlyList<string> Notes);
