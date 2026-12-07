using System.Text.Json.Serialization;

namespace Meridian.Contracts.Workstation;

/// <summary>
/// Readiness of one capability the Setup Assistant can explain. These states are deliberately
/// distinct: a capability that is not configured is not the same as one whose dependency is
/// unreachable, one whose check could not run, or one that is withheld by governance.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupCapabilityStatus>))]
public enum SetupCapabilityStatus
{
    /// <summary>Every required prerequisite is verified by the host.</summary>
    Ready,
    /// <summary>Required prerequisites are configured, but at least one cannot be verified from configuration alone (for example, a provider connection that has not been tested).</summary>
    AvailableUnverified,
    /// <summary>Required prerequisites are met, but the host reports a degraded dependency.</summary>
    Degraded,
    /// <summary>None of the required prerequisites are configured.</summary>
    NotConfigured,
    /// <summary>Some required prerequisites are configured and others are not.</summary>
    ConfigurationIncomplete,
    /// <summary>A required prerequisite is configured but the host rejected it (for example, a migration that did not complete).</summary>
    ConfigurationInvalid,
    /// <summary>A required prerequisite is configured but currently unreachable or missing.</summary>
    DependencyUnavailable,
    /// <summary>A required check could not run, timed out, or is still pending. Never treated as ready.</summary>
    Unverified,
    /// <summary>The capability needs separate authorization that setup cannot grant.</summary>
    RestrictedByAuthorization
}

/// <summary>State of one prerequisite as observed from host evidence.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupPrerequisiteStatus>))]
public enum SetupPrerequisiteStatus
{
    Satisfied,
    ConfiguredUnverified,
    Degraded,
    NotConfigured,
    Invalid,
    Unavailable,
    Pending,
    Unverified,
    Restricted
}

/// <summary>Who owns the setting behind a prerequisite.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupConfigurationAuthority>))]
public enum SetupConfigurationAuthority
{
    /// <summary>Host environment variables or deployment settings; changing them needs a host restart.</summary>
    HostEnvironment,
    /// <summary>The host configuration file (appsettings); editable through Settings where supported.</summary>
    HostConfiguration,
    /// <summary>Governed by a separate approval or promotion workflow, never by setup.</summary>
    Governed
}

public sealed record SetupRemediationDto(
    string Summary,
    string? ActionLabel,
    string? Route,
    IReadOnlyList<string> ConfigurationKeys,
    bool RequiresHostRestart,
    string? DocumentationPath);

public sealed record SetupPrerequisiteDto(
    string Id,
    string Label,
    SetupPrerequisiteStatus Status,
    string Detail,
    SetupConfigurationAuthority Authority,
    SetupRemediationDto? Remediation,
    bool IsDeferred);

public sealed record SetupCapabilityDto(
    string Id,
    string Label,
    string Outcome,
    SetupCapabilityStatus Status,
    string StatusDetail,
    IReadOnlyList<string> RequiredPrerequisiteIds,
    IReadOnlyList<string> OptionalPrerequisiteIds,
    IReadOnlyList<string> Limitations,
    string? FirstUseLabel,
    string? FirstUseRoute,
    bool UsesSyntheticData,
    bool IsSelected,
    bool WasPreviouslyVerified,
    DateTimeOffset? LastVerifiedAtUtc,
    bool HasRegressed);

public sealed record SetupPlanStepDto(
    int Order,
    string PrerequisiteId,
    string Label,
    SetupPrerequisiteStatus Status,
    string Detail,
    SetupRemediationDto? Remediation,
    IReadOnlyList<string> UnblocksCapabilityIds,
    bool IsDeferred);

public sealed record SetupProfileDto(
    string Id,
    string Label,
    string Description,
    IReadOnlyList<string> CapabilityIds);

public sealed record SetupEnvironmentDto(
    string ApplicationVersion,
    string OperatingSystem,
    string RuntimeVersion,
    string ConfigurationPath,
    bool ConfigurationFileExists,
    string DataRoot,
    bool DataRootExists,
    long? DataRootFreeBytes,
    string PersistenceMode,
    string MarketDataSource,
    bool ExistingInstallationDetected,
    IReadOnlyList<string> ExistingInstallationSignals);

/// <summary>
/// The Setup Assistant view of one installation: host-evaluated capability readiness for the
/// operator's selected profile, an ordered plan of the prerequisites still missing, and the
/// operator's personal setup progress. Readiness is recomputed on every read; only the profile,
/// added capabilities, deferrals, and last-verified timestamps are retained.
/// </summary>
public sealed record SetupAssistantPlanDto(
    DateTimeOffset EvaluatedAtUtc,
    string EvaluatedBy,
    string? SelectedProfileId,
    IReadOnlyList<string> AdditionalCapabilityIds,
    SetupEnvironmentDto Environment,
    IReadOnlyList<SetupProfileDto> Profiles,
    IReadOnlyList<SetupCapabilityDto> Capabilities,
    IReadOnlyList<SetupPrerequisiteDto> Prerequisites,
    IReadOnlyList<SetupPlanStepDto> Plan,
    IReadOnlyList<string> Notices);

/// <summary>Personal setup-progress update. Never carries credentials or financial authority.</summary>
public sealed record UpdateSetupAssistantProgressRequestDto(
    string? ProfileId,
    IReadOnlyList<string>? AdditionalCapabilityIds,
    IReadOnlyList<string>? DeferredPrerequisiteIds);
