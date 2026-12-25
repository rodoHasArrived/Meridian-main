using System.Text.Json.Serialization;

namespace Meridian.Contracts.Configuration;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderConnectionCapabilityDto
{
    Data,
    Brokerage,
    DataAndBrokerage,
    AccountingSystem
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderCredentialStateDto
{
    NotRequired,
    Missing,
    Partial,
    Configured,
    Verified,
    Invalid
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderCredentialSourceDto
{
    None,
    LocalEncryptedStore,
    Environment,
    ExternalVaultReference,
    NotRequired
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderVerificationStateDto
{
    NotRequired,
    NotVerified,
    Verified,
    Failed,
    Stale
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderContinuityHealthDto
{
    Unknown,
    Healthy,
    Warning,
    Degraded,
    Blocked
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProviderCredentialInputKindDto
{
    Text,
    Password,
    Url
}

public sealed record ProviderCredentialFieldMetadataDto(
    string Name,
    string Label,
    bool Required,
    ProviderCredentialInputKindDto InputKind,
    string? Placeholder = null,
    string? HelpText = null);

public sealed record ProviderEnvironmentOptionDto(
    string Value,
    string Label,
    bool IsDefault = false,
    string? HelpText = null);

public sealed record ProviderConnectionRowDto(
    string ProviderId,
    string DisplayName,
    ProviderConnectionCapabilityDto Capability,
    ProviderCredentialStateDto CredentialState,
    ProviderCredentialSourceDto CredentialSource,
    ProviderVerificationStateDto VerificationState,
    ProviderContinuityHealthDto Health,
    bool FallbackActive,
    DateTimeOffset? LastVerifiedAt,
    DateTimeOffset? LastSuccessfulAt,
    DateTimeOffset? LastFailureAt,
    string? LastError,
    string? MaskedKeyPreview,
    string? Environment,
    string? ExternalAccountId,
    IReadOnlyList<string> AffectedWorkflows,
    string RecommendedAction,
    string ActionHref,
    IReadOnlyList<ProviderCredentialFieldMetadataDto>? CredentialFields = null,
    IReadOnlyList<ProviderEnvironmentOptionDto>? EnvironmentOptions = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RotationDueAt { get; init; }
}

public sealed record ProviderCredentialUpsertRequestDto(
    IReadOnlyDictionary<string, string?>? Credentials,
    string? Environment = null,
    string? RequestedBy = null);

public sealed record ProviderCredentialMutationResultDto(
    string ProviderId,
    ProviderCredentialStateDto CredentialState,
    ProviderCredentialSourceDto CredentialSource,
    ProviderVerificationStateDto VerificationState,
    ProviderContinuityHealthDto Health,
    string? MaskedKeyPreview,
    string? Environment,
    IReadOnlyList<string> Warnings);

public sealed record ProviderCredentialVerificationResultDto(
    string ProviderId,
    bool Success,
    ProviderVerificationStateDto VerificationState,
    ProviderContinuityHealthDto Health,
    DateTimeOffset? LastVerifiedAt,
    string? LastError,
    string? ExternalAccountId,
    IReadOnlyList<string> Warnings);

[JsonConverter(typeof(JsonStringEnumConverter<ProviderCredentialDraftStatusDto>))]
public enum ProviderCredentialDraftStatusDto
{
    Verified,
    Rejected,
    Unavailable
}

public sealed record ProviderCredentialDraftRequestDto(
    IReadOnlyDictionary<string, string?>? Credentials,
    string? Environment = null);

public sealed record ProviderCredentialDraftVerificationResultDto(
    string ProviderId,
    ProviderCredentialDraftStatusDto Status,
    string Message);

/// <summary>Credentials used for one read-only request, to learn which account they belong to. Never saved.</summary>
public sealed record ProviderAccountLookupRequestDto(
    string? ProviderId,
    IReadOnlyDictionary<string, string?>? Credentials,
    string? Environment = null);

/// <param name="Environment">The environment that was asked, after the provider's own naming was applied.</param>
/// <param name="ExternalAccountId">The account the credentials belong to. Null unless <paramref name="Status"/> is Verified.</param>
public sealed record ProviderAccountLookupResultDto(
    string ProviderId,
    ProviderCredentialDraftStatusDto Status,
    string Message,
    string? Environment,
    string? ExternalAccountId);

public sealed record AlpacaFeedUpdateDto(string Feed, string? SourceId = null);
