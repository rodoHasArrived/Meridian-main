using Meridian.Contracts.Backtesting;

namespace Meridian.Contracts.Api;

/// <summary>
/// Answers "what can Meridian do for this instrument type right now?" by joining what the build
/// implements (the provider capability matrix) with what this installation has ready (provider
/// readiness). Implementation support and runtime availability stay separate fields so a
/// consumer never reads a declared adapter as a working one.
/// </summary>
public sealed record InstrumentCapabilityAvailabilityReportDto(
    DateTimeOffset AsOf,
    DateTimeOffset? ReadinessAsOf,
    IReadOnlyList<InstrumentCapabilityAvailabilityDto> InstrumentTypes,
    IReadOnlyList<string> KnownInstrumentTypes,
    IReadOnlyList<string> Limitations);

/// <summary>
/// One instrument type: one entry per data workflow, plus a one-line summary.
/// <see cref="Backtesting"/> says which kinds of backtest can price the type once data is stored,
/// from the rule the engine enforces; null when the type has no Security Master asset class.
/// </summary>
public sealed record InstrumentCapabilityAvailabilityDto(
    string InstrumentType,
    string Summary,
    IReadOnlyList<InstrumentWorkflowAvailabilityDto> Workflows,
    IReadOnlyList<BacktestPathSupportDto>? Backtesting = null);

/// <summary>
/// One data workflow (Streaming, Backfill, SymbolSearch, CorporateActions, OptionsChain) for an
/// instrument type. <see cref="State"/> is one of <see cref="InstrumentWorkflowAvailabilityStates"/>.
/// <see cref="SyntheticOnly"/> is true when the only usable provider produces synthetic data,
/// which is never market evidence.
/// </summary>
public sealed record InstrumentWorkflowAvailabilityDto(
    string Workflow,
    string State,
    bool SyntheticOnly,
    string Detail,
    string? RecommendedAction,
    string? ActionHref,
    IReadOnlyList<InstrumentWorkflowProviderDto> Providers);

/// <summary>
/// A provider family that implements the workflow for the instrument type, with how ready it is
/// here. <see cref="State"/> is one of <see cref="InstrumentWorkflowProviderStates"/>;
/// <see cref="ReadinessStatus"/> is the shared provider-readiness status it was derived from,
/// or null when readiness did not report the provider.
/// </summary>
public sealed record InstrumentWorkflowProviderDto(
    string ProviderId,
    string DisplayName,
    string State,
    string? ReadinessStatus,
    string Detail,
    string? RecommendedAction,
    string? ActionHref);

/// <summary>Workflow-level availability states, most usable first.</summary>
public static class InstrumentWorkflowAvailabilityStates
{
    /// <summary>At least one implementing provider is usable now.</summary>
    public const string Available = "Available";

    /// <summary>Providers are configured but degraded, or a streaming provider is not connected.</summary>
    public const string Impaired = "Impaired";

    /// <summary>Providers implement it, but none is enabled with usable credentials.</summary>
    public const string NotConfigured = "NotConfigured";

    /// <summary>No provider in this build implements the workflow for the instrument type.</summary>
    public const string Unsupported = "Unsupported";
}

/// <summary>Per-provider states, derived from provider readiness for one workflow.</summary>
public static class InstrumentWorkflowProviderStates
{
    public const string Ready = "Ready";
    public const string Degraded = "Degraded";
    public const string NotConnected = "NotConnected";
    public const string CredentialsMissing = "CredentialsMissing";
    public const string Blocked = "Blocked";
    public const string Disabled = "Disabled";
    public const string NotReported = "NotReported";
}

/// <summary>The workflow names the report uses, in display order.</summary>
public static class InstrumentWorkflowNames
{
    public const string Streaming = "Streaming";
    public const string Backfill = "Backfill";
    public const string SymbolSearch = "SymbolSearch";
    public const string CorporateActions = "CorporateActions";
    public const string OptionsChain = "OptionsChain";

    public static IReadOnlyList<string> All { get; } =
        [Streaming, Backfill, SymbolSearch, CorporateActions, OptionsChain];
}
