using System.Text.Json.Serialization;

namespace Meridian.Contracts.Banking;

/// <summary>Explicit evidence for a single account or facility. Display names alone never group exposures.</summary>
public sealed record ConfirmInstitutionRequest(Guid ObservationId, Guid InstitutionId, string LegalName,
    Guid? AccountId, Guid? FacilityId, string SubjectVersion, string Reference, Guid? Supersedes = null);

/// <summary>One quantity allocated to one facility. Zero releases an existing allocation.</summary>
public sealed record RecordHoldingPledgeRequest(Guid ObservationId, Guid AccountId, Guid LinkId,
    string HoldingId, string Symbol, Guid FacilityId, DateOnly AsOf,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(TreasuryDecimalConverter))]
    decimal Quantity, string Reference, Guid? Supersedes = null);

/// <summary>A dated expected cash flow. Positive is incoming and negative is outgoing.</summary>
public sealed record RecordFundingDateRequest(Guid ObservationId, Guid AccountId, DateOnly Due,
    string Currency, string Description,
    [property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never), JsonConverter(typeof(TreasuryDecimalConverter))]
    decimal Amount, string Reference, string AccountVersion, Guid? Supersedes = null, bool Closed = false);

public sealed record TreasuryEntry<T>(string FundProfileId, T Observation, string RecordedBy, DateTimeOffset RecordedAt);

public sealed record TreasuryRegister(
    IReadOnlyList<TreasuryEntry<ConfirmInstitutionRequest>> Institutions,
    IReadOnlyList<TreasuryEntry<RecordHoldingPledgeRequest>> Pledges,
    IReadOnlyList<TreasuryEntry<RecordFundingDateRequest>> Funding);
