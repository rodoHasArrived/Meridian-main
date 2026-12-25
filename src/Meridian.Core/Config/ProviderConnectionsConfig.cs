using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.ProviderSdk;

namespace Meridian.Core.Config;

/// <summary>
/// Relationship-aware provider operations configuration.
/// </summary>
public sealed record ProviderConnectionsConfig(
    ProviderConnectionConfig[]? Connections = null,
    ProviderBindingConfig[]? Bindings = null,
    ProviderPolicyConfig[]? Policies = null,
    ProviderPresetConfig[]? Presets = null,
    ProviderCertificationConfig[]? Certifications = null
)
{
    /// <summary>Explicit host defaults. Each identity is revalidated against retained connection ownership.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ProviderRuntimeCredentialBinding[]? RuntimeCredentials { get; init; }

    /// <summary>Retains the ownership boundary after deletion; removing a connection cannot restore legacy fallback.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? OwnershipRequiredProviders { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OwnedProviderTemplateConfig[]? Templates { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderTemplateSetupConfig[]? TemplateSetups { get; init; }

    /// <summary>
    /// Tombstones of retired connections. They keep the family, external account and credential
    /// environment so historical receipts still resolve; they never route, bind or hold credentials,
    /// and their identities are never reused.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderConnectionConfig[]? RetiredConnections { get; init; }
}

/// <summary>A host-selected provider connection; never a credential value or provider-wide fallback.</summary>
public sealed record ProviderRuntimeCredentialBinding(string ProviderId, string TenantId, string ConnectionId,
    string? ExternalAccountId = null, string? Environment = null, string? SelectionId = null);

public sealed record OwnedProviderTemplateConfig(string TenantId, ProviderConnectionTemplateDto Template);

/// <summary>The draft is outside the retained connection list until the operator saves it.</summary>
public sealed record ProviderTemplateSetupConfig(Guid SetupId, string ConnectionId, string TenantId, string Actor,
    string ExternalAccountId, string Revision, DateTimeOffset ExpiresAt, ProviderConnectionTemplateDto Template,
    string? TestedCredentialGeneration = null);

/// <summary>
/// One credentialed provider relationship.
/// </summary>
public sealed record ProviderConnectionConfig(
    string ConnectionId,
    string ProviderFamilyId,
    string DisplayName,
    ProviderConnectionType ConnectionType = ProviderConnectionType.DataVendor,
    ProviderConnectionMode ConnectionMode = ProviderConnectionMode.ReadOnly,
    bool Enabled = true,
    string? CredentialReference = null,
    string? InstitutionId = null,
    string? ExternalAccountId = null,
    ProviderConnectionScope? Scope = null,
    string[]? Tags = null,
    string? Description = null,
    bool ProductionReady = false,
    string? TenantId = null,
    string? CredentialEnvironment = null
)
{
    /// <summary>
    /// The accounts this one login reaches, when it reaches several. Null for a one-account connection.
    /// Read it through <see cref="ProviderConnectionAccounts"/>; it never selects credentials.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderConnectionAccountDto[]? Accounts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderConnectionTemplateDto? SetupTemplate { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TemplateSetupId { get; init; }

    /// <summary>When the connection was retired; set only on tombstones.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RetiredAt { get; init; }

    /// <summary>The actor that retired the connection, when known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetiredBy { get; init; }

    [JsonIgnore]
    public bool IsRetired => RetiredAt is not null;
}

/// <summary>
/// Capability binding targeting one connection and one scope.
/// </summary>
public sealed record ProviderBindingConfig(
    string BindingId,
    ProviderCapabilityKind Capability,
    string ConnectionId,
    ProviderBindingTarget? Target = null,
    int Priority = 100,
    bool Enabled = true,
    string[]? FailoverConnectionIds = null,
    ProviderSafetyMode? SafetyModeOverride = null,
    string? Notes = null
)
{
    /// <summary>
    /// The one external account of the connection this binding sends the capability to, as the connection
    /// lists it. Null sends it to the connection as a whole.
    /// </summary>
    public string? ExternalAccountId { get; init; }
}

/// <summary>
/// Policy override for a capability.
/// </summary>
public sealed record ProviderPolicyConfig(
    string PolicyId,
    ProviderCapabilityKind Capability,
    ProviderSafetyMode SafetyMode = ProviderSafetyMode.HealthAwareFailover,
    bool RequireExplicitBinding = false,
    bool RequireProductionReady = false,
    string[]? AllowedFailoverConnectionIds = null,
    string[]? AllowedProviderFamilies = null,
    string? Description = null
);

/// <summary>
/// Reusable provider operations preset.
/// </summary>
public sealed record ProviderPresetConfig(
    string PresetId,
    string Name,
    string Description,
    ProviderPolicyConfig[]? Policies = null,
    string[]? Highlights = null,
    bool IsBuiltIn = false,
    bool IsEnabled = false
);

/// <summary>
/// Stored certification state for a provider connection.
/// </summary>
public sealed record ProviderCertificationConfig(
    string ConnectionId,
    string Status = "Pending",
    DateTimeOffset? LastRunAt = null,
    DateTimeOffset? ExpiresAt = null,
    bool ProductionReady = false,
    string[]? Checks = null,
    string[]? Notes = null
);
