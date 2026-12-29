using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>Version marker for the Number Passport contract served as <see cref="AmountPassportDto"/>.</summary>
public static class NumberPassportContract
{
    /// <summary>The current Number Passport schema version. Clients reject versions they do not understand.</summary>
    public const int CurrentVersion = 1;
}

/// <summary>An immutable amount address. Tenant and company are checked against the authenticated request.</summary>
public sealed record AmountPassportIdentityDto(
    string SubjectKind,
    string SubjectId,
    AmountPassportScopeDto Scope,
    string AsOf,
    string Revision);

public sealed record AmountPassportScopeDto(
    string TenantId,
    string CompanyId,
    string Basis,
    string? FundProfileId = null,
    Guid? LedgerBookId = null,
    Guid? PeriodId = null,
    string? EntityId = null,
    string? AccountId = null,
    string? OrganizationId = null);

/// <summary>Small server-issued handle projected beside an amount in its source view.</summary>
public sealed record AmountPassportReferenceDto(
    AmountPassportIdentityDto Identity,
    string? Currency,
    string Unit,
    string Origin,
    bool IsZero,
    string? Freshness = null,
    string? ExactValue = null);

public sealed record AmountPassportFreshnessDto(
    string Status,
    DateTimeOffset EvaluatedAt,
    string Policy,
    string Detail,
    DateTimeOffset? ObservedAt = null,
    long? AgeMinutes = null);

public sealed record AmountPassportPermissionsDto(string View, string Amend, string Detail, string? PeriodStatus = null);

public sealed record AmountPassportComponentDto(string Component, string Status, string Detail);

public sealed record AmountPassportRecordDto(
    string Kind,
    string Id,
    string Label,
    string? Href = null,
    AmountPassportIdentityDto? Passport = null,
    string? ContentHash = null);

/// <summary>
/// Number Passport v1: server-resolved facts for one amount. ExactValue is a decimal string and may be
/// absent for unavailable evidence. <see cref="Status"/> is the detailed passport lifecycle;
/// <see cref="EvidenceStatus"/> is the same verdict in the shared evidence vocabulary and is never
/// <see cref="EvidenceStatusDto.Ready"/> unless the server resolved every required component.
/// </summary>
public sealed record AmountPassportDto(
    AmountPassportReferenceDto Reference,
    string Label,
    string? ExactValue,
    string Status,
    string? EffectiveDate,
    string? Calculation,
    string? ExchangeRateRule,
    AmountPassportFreshnessDto Freshness,
    AmountPassportPermissionsDto Permissions,
    IReadOnlyList<AmountPassportComponentDto> Components,
    IReadOnlyList<AmountPassportRecordDto> Sources,
    IReadOnlyList<AmountPassportRecordDto> Evidence,
    IReadOnlyList<AmountPassportRecordDto> History,
    IReadOnlyList<string> Gaps)
{
    /// <summary>The Number Passport schema version this payload was produced under.</summary>
    public int SchemaVersion { get; init; } = NumberPassportContract.CurrentVersion;

    /// <summary>The passport verdict in the shared evidence vocabulary. Defaults to Unknown, never Ready.</summary>
    public EvidenceStatusDto EvidenceStatus { get; init; } = EvidenceStatusDto.Unknown;

    /// <summary>
    /// Retained accounting decisions linked to the amount. A record here discloses a decision and its
    /// classification; it does not by itself assert independent approval.
    /// </summary>
    public IReadOnlyList<AmountPassportRecordDto> Approvals { get; init; } = [];

    /// <summary>Retained reconciliation evidence linked by identifier. Empty means no link was resolved.</summary>
    public IReadOnlyList<AmountPassportRecordDto> Reconciliations { get; init; } = [];

    /// <summary>
    /// Period-over-period change read from retained data only. Null when no retained comparative
    /// figure exists; it is never recomputed from the live ledger. Optional within schema version 1.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AmountPassportChangeDto? Change { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AccountingPreparerAttestationDisclosureDto>? AccountingPreparerAttestations { get; init; }
}

/// <summary>
/// The Change group: the retained prior-period figure for the same statement row and measure, the exact
/// difference, and the hard-closed snapshot the prior figure was bound to. The prior figure opens its own
/// passport through <see cref="PriorPassport"/>.
/// </summary>
public sealed record AmountPassportChangeDto(
    string Basis,
    string PriorExactValue,
    string ChangeExactValue,
    string PriorPeriodId,
    string PriorStartDate,
    string PriorEndDate,
    long CloseSnapshotVersion,
    string CloseSnapshotHashSha256,
    AmountPassportIdentityDto PriorPassport);

/// <summary>Source-generated JSON metadata for the Number Passport contract.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AmountPassportDto))]
[JsonSerializable(typeof(AmountPassportReferenceDto))]
[JsonSerializable(typeof(AmountPassportIdentityDto))]
[JsonSerializable(typeof(AmountPassportChangeDto))]
public sealed partial class NumberPassportJsonContext : JsonSerializerContext;
