using System.Text.Json.Serialization;
using Meridian.Contracts.RuleEvaluation;

namespace Meridian.Contracts.Api;

/// <summary>
/// Request to create or update a provider connection.
/// </summary>
public sealed record CreateProviderConnectionRequest(
    string? ConnectionId,
    string ProviderFamilyId,
    string DisplayName,
    string ConnectionType = "DataVendor",
    string ConnectionMode = "ReadOnly",
    bool Enabled = true,
    string? CredentialReference = null,
    string? InstitutionId = null,
    string? ExternalAccountId = null,
    ProviderRouteScopeDto? Scope = null,
    string[]? Tags = null,
    string? Description = null,
    bool ProductionReady = false);

/// <summary>
/// Request to create or update a provider binding.
/// </summary>
public sealed record UpdateProviderBindingRequest(
    string? BindingId,
    string Capability,
    string ConnectionId,
    ProviderRouteScopeDto? Target = null,
    int Priority = 100,
    bool Enabled = true,
    string[]? FailoverConnectionIds = null,
    string? SafetyModeOverride = null,
    string? Notes = null);

/// <summary>
/// Request for a route preview.
/// </summary>
public sealed record RoutePreviewRequest(
    string Capability,
    string? Workspace = null,
    string? FundProfileId = null,
    Guid? EntityId = null,
    Guid? SleeveId = null,
    Guid? VehicleId = null,
    Guid? AccountId = null,
    Guid? SecurityId = null,
    string? Symbol = null,
    string? Market = null,
    string? AssetClass = null,
    bool RequireProductionReady = false,
    ProviderRoutingProposedConfig? ProposedConfig = null,
    bool PreviewBackfill = false,
    string Granularity = "daily",
    DateOnly? From = null,
    DateOnly? To = null);

/// <summary>Read-only what-if fields. Ownership, credentials, provenance and execution policies are never accepted.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProviderRoutingProposedConfig(
    ProviderRoutingBindingChange[]? Bindings = null,
    BackfillRoutingProviderChange[]? BackfillProviders = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProviderRoutingBindingChange(string BindingId, int? Priority = null, bool? Enabled = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BackfillRoutingProviderChange(string ProviderId, int? Priority = null, bool? Enabled = null);

/// <summary>
/// Request to run certification for a connection.
/// </summary>
public sealed record RunCertificationRequest(string ConnectionId);

/// <summary>
/// Request to activate a preset.
/// </summary>
public sealed record ApplyProviderPresetRequest(string PresetId);

/// <summary>
/// Provider connection DTO exposed to clients.
/// </summary>
public sealed record ProviderConnectionDto(
    string ConnectionId,
    string ProviderFamilyId,
    string DisplayName,
    string ConnectionType,
    string ConnectionMode,
    bool Enabled,
    string? CredentialReference,
    string? InstitutionId,
    string? ExternalAccountId,
    ProviderRouteScopeDto? Scope,
    string[] Tags,
    string? Description,
    bool ProductionReady,
    string? TenantId = null,
    string? CredentialEnvironment = null);

/// <summary>
/// Provider binding DTO exposed to clients.
/// </summary>
public sealed record ProviderBindingDto(
    string BindingId,
    string Capability,
    string ConnectionId,
    ProviderRouteScopeDto? Target,
    int Priority,
    bool Enabled,
    string[] FailoverConnectionIds,
    string? SafetyModeOverride,
    string? Notes);

/// <summary>
/// Policy DTO exposed to clients.
/// </summary>
public sealed record ProviderPolicyDto(
    string PolicyId,
    string Capability,
    string SafetyMode,
    bool RequireExplicitBinding,
    bool RequireProductionReady,
    string[] AllowedFailoverConnectionIds,
    string[] AllowedProviderFamilies,
    string? Description);

/// <summary>
/// Preset DTO exposed to clients.
/// </summary>
public sealed record ProviderPresetDto(
    string PresetId,
    string Name,
    string Description,
    string[] Highlights,
    bool IsBuiltIn,
    bool IsEnabled);

/// <summary>
/// Certification DTO exposed to clients.
/// </summary>
public sealed record ProviderCertificationDto(
    string ConnectionId,
    string Status,
    DateTimeOffset? LastRunAt,
    DateTimeOffset? ExpiresAt,
    bool ProductionReady,
    string[] Checks,
    string[] Notes);

/// <summary>
/// Trust score DTO exposed to clients.
/// </summary>
public sealed record ProviderTrustSnapshotDto(
    string ConnectionId,
    string ProviderFamilyId,
    double Score,
    bool IsHealthy,
    string HealthStatus,
    bool IsProductionReady,
    bool IsCertificationFresh,
    string[] Signals,
    DecisionResult<double>? Decision = null);

/// <summary>
/// Candidate item in a route preview.
/// </summary>
public sealed record RoutePreviewCandidateDto(
    string ConnectionId,
    string ProviderFamilyId,
    bool IsHealthy,
    int ScopeRank,
    int Priority,
    string[] ReasonCodes,
    string[] FallbackConnectionIds,
    string? PolicyGate = null,
    double CompositeScore = 0,
    double HealthScore = 0,
    double LatencyScore = 0,
    double DataQualityScore = 0,
    double CoverageScore = 0,
    double PolicyGateScore = 0);

/// <summary>
/// Route preview response.
/// </summary>
public sealed record RoutePreviewResponse(
    string Capability,
    bool IsRoutable,
    string? SelectedConnectionId,
    string? SelectedProviderFamilyId,
    string SafetyMode,
    bool RequiresManualApproval,
    string[] ReasonCodes,
    string[] SkippedCandidates,
    string[] FallbackConnectionIds,
    string? PolicyGate,
    RoutePreviewCandidateDto[] Candidates,
    RoutePreviewCandidateDto[]? RankedAlternatives = null,
    string[]? Warnings = null,
    bool IsProposed = false);

/// <summary>
/// Shared scope DTO used by provider routing APIs.
/// </summary>
public sealed class ProviderRouteScopeDto
{
    [JsonPropertyName("workspace")]
    public string? Workspace { get; set; }

    [JsonPropertyName("fundProfileId")]
    public string? FundProfileId { get; set; }

    [JsonPropertyName("entityId")]
    public Guid? EntityId { get; set; }

    [JsonPropertyName("sleeveId")]
    public Guid? SleeveId { get; set; }

    [JsonPropertyName("vehicleId")]
    public Guid? VehicleId { get; set; }

    [JsonPropertyName("accountId")]
    public Guid? AccountId { get; set; }
}

/// <summary>
/// What one configured connection is set up to do, capability by capability. It describes
/// Meridian's own configuration only: it is not evidence of what the institution has granted the
/// account, and it does not report whether the connection is healthy at the moment.
/// </summary>
public sealed record ProviderConnectionCapabilityReportDto(
    string ConnectionId,
    string DisplayName,
    string ProviderFamilyId,
    string ConnectionType,
    string ConnectionMode,
    bool Enabled,
    bool ProductionReady,
    string? ExternalAccountId,
    ProviderConnectionCertificationSummaryDto? Certification,
    IReadOnlyList<ProviderConnectionCapabilityRowDto> Capabilities,
    IReadOnlyList<string> Notes);

/// <summary>The certification last retained for a connection. Null on the report when none was retained.</summary>
public sealed record ProviderConnectionCertificationSummaryDto(
    string Status,
    DateTimeOffset? LastRunAt,
    DateTimeOffset? ExpiresAt,
    bool Expired);

/// <summary>One capability on one connection.</summary>
/// <param name="Capability">The <c>ProviderCapabilityKind</c> name.</param>
/// <param name="Support">
/// <c>DeclaredByAdapter</c>, <c>AssumedFromConnectionType</c>, <c>NotSupported</c>,
/// <c>NotRequestedByTemplate</c> or <c>RefusedByConnectionMode</c>.
/// </param>
/// <param name="State">
/// <c>Configured</c> (the router would consider it), <c>NotBound</c>, <c>BlockedByConnectionMode</c>, <c>NeedsAccountScopedBinding</c>,
/// <c>NotProductionReady</c>, <c>ConnectionDisabled</c> or <c>BoundButNotSupported</c>.
/// </param>
/// <param name="SendsInstructions">True when using the capability sends an instruction to the institution.</param>
public sealed record ProviderConnectionCapabilityRowDto(
    string Capability,
    string Support,
    string State,
    string Reason,
    bool IsAccountCapability,
    bool SendsInstructions,
    int EnabledBindingCount,
    int AccountScopedBindingCount,
    string SafetyMode,
    bool RequiresExplicitBinding,
    bool RequiresProductionReady,
    bool PolicyIsDefault);
