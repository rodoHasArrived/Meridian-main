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
    Governed,
    /// <summary>Data the host stores rather than a setting; an operator loads it through its own workflow.</summary>
    HostData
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

/// <summary>
/// Readiness of the capabilities one workstation page needs. An empty
/// <paramref name="Capabilities"/> list means the page has no declared setup requirement and was
/// not assessed; it is not evidence that the page is ready.
/// </summary>
public sealed record SetupPageReadinessDto(
    DateTimeOffset EvaluatedAtUtc,
    string EvaluatedBy,
    string Page,
    IReadOnlyList<SetupPageCapabilityDto> Capabilities);

/// <summary>One capability a page needs, with only the setup steps that capability still lacks.</summary>
/// <param name="Headline">The capability and its state in a few words, shown as is by every surface.</param>
/// <param name="NeedsAttention">
/// True when the capability is blocked or degraded. Unverified and governed states are false:
/// they are not evidence that the page cannot work.
/// </param>
public sealed record SetupPageCapabilityDto(
    string Id,
    string Label,
    SetupCapabilityStatus Status,
    string Headline,
    string StatusDetail,
    bool NeedsAttention,
    IReadOnlyList<SetupPlanStepDto> Steps);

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
    IReadOnlyList<string> ExistingInstallationSignals,
    // The directory the running host's storage was composed with. It differs from DataRoot
    // (the saved setting) after a DataRoot change that has not been applied by a restart.
    string? EffectiveDataRoot = null,
    bool DataRootChangePendingRestart = false,
    // The data directory exists but Meridian cannot list it, so it cannot tell an empty
    // directory from one that holds data.
    bool DataRootAccessDenied = false);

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

/// <summary>Outcome of one upgrade-readiness check.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupUpgradeCheckStatus>))]
public enum SetupUpgradeCheckStatus
{
    /// <summary>The host verified this condition.</summary>
    Passed,
    /// <summary>The condition does not stop an upgrade but needs the operator's attention first.</summary>
    Attention,
    /// <summary>The host will refuse to start, or data would be at risk, until this is resolved.</summary>
    Blocking,
    /// <summary>The condition could not be checked, or Meridian keeps no evidence for it. Never treated as passed.</summary>
    Unverified,
    /// <summary>The condition does not apply to this installation (for example, a store that runs in memory).</summary>
    NotApplicable
}

/// <summary>Overall upgrade posture. Distinguishes technical blockers from unestablished recovery evidence.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupUpgradeReadinessStatus>))]
public enum SetupUpgradeReadinessStatus
{
    /// <summary>
    /// All applicable technical checks passed. This assessment does not authenticate
    /// backup or restore receipts, so recovery remains unverified.
    /// </summary>
    TechnicallyPossibleRecoveryUnverified,
    /// <summary>At least one technical check is unverified or needs attention before upgrading.</summary>
    NeedsAttention,
    /// <summary>At least one condition would stop the host or put data at risk.</summary>
    Blocked
}

public sealed record SetupUpgradeCheckDto(
    string Id,
    string Category,
    string Label,
    SetupUpgradeCheckStatus Status,
    string Detail,
    IReadOnlyList<string> Items,
    SetupRemediationDto? Remediation);

/// <summary>
/// Read-only upgrade and recovery readiness for one installation. Produced on explicit request;
/// it inspects database migration ledgers inside read-only transactions and never runs an upgrade,
/// a migration, a backup, or a restore.
/// </summary>
public sealed record SetupUpgradeReadinessDto(
    DateTimeOffset EvaluatedAtUtc,
    string ApplicationVersion,
    SetupUpgradeReadinessStatus Status,
    string Summary,
    IReadOnlyList<SetupUpgradeCheckDto> Checks,
    IReadOnlyList<string> Notices);

/// <summary>How serious one data-directory preview finding is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupDataRootFindingSeverity>))]
public enum SetupDataRootFindingSeverity
{
    /// <summary>Context the operator should know; does not need acknowledgement.</summary>
    Info,
    /// <summary>A consequence the operator must acknowledge before the change can be saved.</summary>
    Attention,
    /// <summary>The change cannot be saved from setup.</summary>
    Blocking
}

/// <summary>Overall outcome of a data-directory preview.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SetupDataRootPreviewStatus>))]
public enum SetupDataRootPreviewStatus
{
    /// <summary>The proposed directory is the one already saved.</summary>
    NoChange,
    /// <summary>The change can be saved; it takes effect at the next host restart.</summary>
    CanApply,
    /// <summary>The change can be saved once the operator acknowledges the listed consequences.</summary>
    NeedsAcknowledgement,
    /// <summary>The proposed directory cannot be used.</summary>
    Rejected
}

public sealed record SetupDataRootFindingDto(
    string Id,
    SetupDataRootFindingSeverity Severity,
    string Detail,
    IReadOnlyList<string> Items);

/// <summary>Read-only preview request for a new <c>DataRoot</c> value.</summary>
public sealed record SetupDataRootPreviewRequestDto(string? ProposedDataRoot);

/// <summary>
/// Read-only preview of changing <c>DataRoot</c>: the saved, effective, and proposed directories,
/// what the change does and does not do, and which capabilities depend on it. Producing a preview
/// never creates a directory, moves data, or writes configuration.
/// </summary>
public sealed record SetupDataRootPreviewDto(
    DateTimeOffset EvaluatedAtUtc,
    string CurrentValue,
    string CurrentDirectory,
    string? EffectiveDirectory,
    string ProposedValue,
    string? ProposedDirectory,
    SetupDataRootPreviewStatus Status,
    string Summary,
    IReadOnlyList<SetupDataRootFindingDto> Findings,
    IReadOnlyList<string> AffectedCapabilityIds,
    bool RequiresHostRestart);

/// <summary>
/// Explicit request to save a new <c>DataRoot</c>. <paramref name="ExpectedCurrentValue"/> is the
/// saved value the preview was produced against; the save is refused when it has since changed.
/// </summary>
public sealed record ApplySetupDataRootRequestDto(
    string? ProposedDataRoot,
    string? ExpectedCurrentValue,
    bool AcknowledgeConsequences);

/// <summary>Outcome of a data-directory save attempt, with the preview it was checked against.</summary>
public sealed record SetupDataRootApplyResultDto(
    bool Applied,
    string Message,
    SetupDataRootPreviewDto Preview,
    Meridian.Contracts.Configuration.ConfigurationChangeStatus? ChangeStatus);

/// <summary>
/// Whether Meridian may generate demonstration prices for historical loads. The saved switch and
/// what the running host uses are separate facts.
/// </summary>
/// <param name="SavedEnabled">The saved switch, or <see langword="null"/> when the configuration could not be read.</param>
/// <param name="RunningEnabled">What the running host's next load can use, or <see langword="null"/> when the host does not report it.</param>
/// <param name="SetOutsideFile">True when an environment variable or overlay file turns them on, so the saved switch cannot change them.</param>
/// <param name="RealSources">Sources of real prices the running host can also use.</param>
/// <param name="EnableConsequences">What turning generated prices on does. Must be acknowledged.</param>
public sealed record SetupGeneratedPricesDto(
    bool? SavedEnabled,
    bool? RunningEnabled,
    bool SetOutsideFile,
    string Summary,
    IReadOnlyList<string> RealSources,
    IReadOnlyList<string> EnableConsequences);

/// <summary>
/// Explicit request to turn generated prices on or off. <paramref name="ExpectedCurrent"/> is the
/// saved value the operator saw; the change is refused when it has since changed.
/// </summary>
public sealed record UpdateSetupGeneratedPricesRequestDto(
    bool Enabled,
    bool ExpectedCurrent,
    bool AcknowledgeConsequences);

/// <summary>Outcome of a generated-prices change, with the state read back afterwards.</summary>
public sealed record SetupGeneratedPricesResultDto(
    bool Applied,
    string Message,
    SetupGeneratedPricesDto State);
