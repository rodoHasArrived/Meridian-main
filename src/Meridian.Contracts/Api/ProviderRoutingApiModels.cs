using System.Text.Json.Serialization;
using Meridian.Contracts.RuleEvaluation;

namespace Meridian.Contracts.Api;

/// <summary>One external account a connection's login reaches.</summary>
/// <param name="ExternalAccountId">The institution's identifier, compared exactly.</param>
/// <param name="DisplayName">An optional label for operators.</param>
/// <param name="Enabled">False stops account sync for this account only. It does not change order routing.</param>
public sealed record ProviderConnectionAccountDto(string ExternalAccountId, string? DisplayName = null, bool Enabled = true);

/// <summary>
/// Request to create or update a provider connection. Leaving out <paramref name="ConnectionType"/> or
/// <paramref name="ConnectionMode"/> keeps the retained value on an update. A new connection is then
/// DataVendor and ReadOnly.
/// </summary>
public sealed record CreateProviderConnectionRequest(
    string? ConnectionId,
    string ProviderFamilyId,
    string DisplayName,
    string? ConnectionType = null,
    string? ConnectionMode = null,
    bool Enabled = true,
    string? CredentialReference = null,
    string? InstitutionId = null,
    string? ExternalAccountId = null,
    ProviderRouteScopeDto? Scope = null,
    string[]? Tags = null,
    string? Description = null,
    bool ProductionReady = false)
{
    /// <summary>
    /// Every account the login reaches, including <see cref="ExternalAccountId"/>. Leave it out for a
    /// one-account connection; on an update, leaving it out keeps the retained list.
    /// </summary>
    public ProviderConnectionAccountDto[]? Accounts { get; init; }
}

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
    string? Notes = null)
{
    /// <summary>
    /// The one external account of the connection to send the capability to. On an update, leaving it out
    /// keeps the retained account while the connection stays the same; a blank value clears it.
    /// </summary>
    public string? ExternalAccountId { get; init; }
}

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
    string? CredentialEnvironment = null)
{
    /// <summary>The accounts this login reaches when more than one was listed; null for a one-account connection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProviderConnectionAccountDto>? Accounts { get; init; }
}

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
    string? Notes)
{
    /// <summary>The one external account of the connection this binding is for. Null means the whole connection.</summary>
    public string? ExternalAccountId { get; init; }
}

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
    DecisionResult<double>? Decision = null)
{
    /// <summary>When the outcome behind the health status was observed. Null when health is unknown.</summary>
    public DateTimeOffset? HealthCheckedAt { get; init; }
}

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
    double PolicyGateScore = 0)
{
    /// <summary>The one external account the binding names. Null when the binding is for the whole connection.</summary>
    public string? ExternalAccountId { get; init; }
}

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
    bool IsProposed = false)
{
    /// <summary>The one external account the selected binding names. Null when it is for the whole connection.</summary>
    public string? SelectedExternalAccountId { get; init; }
}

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
/// <param name="Runtime">Which paths of the running host use the connection. Null when the host does not report it.</param>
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
    IReadOnlyList<string> Notes,
    IReadOnlyList<ProviderConnectionRuntimePathDto>? Runtime = null)
{
    /// <summary>
    /// <c>IntegrationManifest</c> for a connection set up through an integration manifest, which the
    /// router never selects; null for a routed connection. The two kinds are identified separately,
    /// so the same <c>ConnectionId</c> on each does not mean one connection.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>The accounts this login reaches when more than one was listed; null for a one-account connection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProviderConnectionAccountDto>? Accounts { get; init; }

    /// <summary>Whether anything is routed to the connection. Null for a manifest connection, which the router never selects.</summary>
    public ProviderConnectionRoutingDto? Routing { get; init; }

    /// <summary>The bindings retained for the connection, turned on or off. Empty for a manifest connection, which has none.</summary>
    public IReadOnlyList<ProviderConnectionBindingDto> Bindings { get; init; } = [];

    /// <summary>For a manifest connection, the routed connection an operator linked it to; null when there is none.</summary>
    public string? RoutingConnectionId { get; init; }

    /// <summary>True when a link is retained but its routed connection is no longer available, so the link can be removed.</summary>
    public bool LinkTargetUnavailable { get; init; }
}

/// <summary>
/// Whether the adapter this host is running for one path acts for a connection. The host runs one
/// adapter per provider family, so a saved and tested connection may be used by nothing. This is
/// an observation of the running host; it grants nothing and does not say that an order would pass.
/// </summary>
/// <param name="Path">
/// <c>MarketData</c>, <c>AccountSync</c>, <c>OrderRouting</c>, <c>AccountingImport</c>,
/// <c>StatementDownload</c>, <c>BankSync</c> or <c>BankTransfer</c>.
/// </param>
/// <param name="State">
/// <c>Serving</c> (the running adapter is known to act for this connection),
/// <c>ConfiguredNotServed</c>, <c>NotConfirmed</c> (nothing rules it out, and nothing proves which
/// connection the adapter acts for) or <c>NotApplicable</c>.
/// </param>
/// <param name="Environment">The environment the running adapter uses, when it is known.</param>
public sealed record ProviderConnectionRuntimePathDto(
    string Path,
    string State,
    string Reason,
    string? Environment = null);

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
/// <c>NotRequestedByTemplate</c>, <c>RefusedByConnectionMode</c> or, for a connection set up through
/// an integration manifest, <c>DeclaredByManifest</c>.
/// </param>
/// <param name="State">
/// <c>Configured</c> (the router would consider it), <c>NotBound</c>, <c>BlockedByConnectionMode</c>, <c>NeedsAccountScopedBinding</c>,
/// <c>NotProductionReady</c>, <c>ConnectionDisabled</c>, <c>BoundButNotSupported</c>,
/// <c>BoundToUnavailableAccount</c> (every binding names an account the connection cannot serve) or <c>NotRouted</c>
/// (a manifest connection, which the router never selects). For settlement, margin and
/// stock borrow without a binding: <c>ReportedOnly</c> (read with the account; nothing is routed by it) or
/// <c>NotOffered</c> (the provider's adapters do not read it).
/// </param>
/// <param name="SendsInstructions">True when using the capability sends an instruction to the institution.</param>
/// <param name="DeclaredBy">
/// For a capability the provider family's account adapter declares, the adapter type and contract
/// behind it, for example "AlpacaBrokerageGateway implements IBrokeragePortfolioSync". Null otherwise.
/// </param>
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
    bool PolicyIsDefault,
    string? DeclaredBy = null)
{
    /// <summary>True when connection setup may add the missing binding for this capability.</summary>
    public bool CanBind { get; init; }

    /// <summary>For a capability with no binding, what adding one would do, or why setup does not offer it. Null otherwise.</summary>
    public string? BindNote { get; init; }
}

/// <summary>
/// Whether the router can select a saved connection. A connection is saved without a binding, so it can
/// be tested and complete while nothing is ever routed to it.
/// </summary>
/// <param name="State">Bound, BackupOnly, Blocked, NotRouted, NothingToRoute or Disabled.</param>
public sealed record ProviderConnectionRoutingDto(string State, string Summary);

/// <summary>One binding retained for a connection.</summary>
/// <param name="Limit">What requests it is limited to, in words. Null when it has no limit.</param>
/// <param name="Notes">The note retained with it, which names who added it when connection setup did.</param>
/// <param name="CanRemove">False for order bindings, which connection setup neither adds nor removes.</param>
/// <param name="RemoveNote">What removing it would do, or why it is not removed here.</param>
public sealed record ProviderConnectionBindingDto(
    string BindingId,
    string Capability,
    bool Enabled,
    int Priority,
    string? Limit,
    string? Notes,
    bool CanRemove,
    string RemoveNote);

/// <summary>Adds a binding for each named capability of one connection.</summary>
public sealed record BindProviderConnectionCapabilitiesRequest(IReadOnlyList<string> Capabilities);

/// <summary>
/// One connection's configuration set beside what the institution last reported about the accounts
/// reached through it. Three things stay separate: what this build's adapter declares, what
/// Meridian's configuration would route, and what the institution reported. The report reads
/// retained sync evidence only; it contacts no institution and authorizes nothing.
/// </summary>
/// <param name="GeneratedAt">When the report was built. Compare with each account's <c>ReportedAt</c> to judge age.</param>
/// <param name="Accounts">
/// Linked accounts whose retained sync evidence names this connection, each as the institution last
/// reported it. Empty when no linked account names the connection.
/// </param>
/// <param name="UnmatchedAccounts">
/// Linked accounts that name this connection but whose provider or account identifier disagrees
/// with the connection's own. Their evidence is not used for any capability.
/// </param>
public sealed record ProviderConnectionEntitlementReportDto(
    string ConnectionId,
    string DisplayName,
    string ProviderFamilyId,
    string ConnectionType,
    string ConnectionMode,
    bool Enabled,
    string? ExternalAccountId,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<ProviderConnectionAccountEntitlementDto> Accounts,
    IReadOnlyList<ProviderConnectionUnmatchedAccountDto> UnmatchedAccounts,
    IReadOnlyList<ProviderConnectionCapabilityEntitlementDto> Capabilities,
    IReadOnlyList<string> Notes)
{
    /// <summary>The age, in minutes, beyond which an account report is marked stale. Zero when the report predates the limit being stated.</summary>
    public int StaleAfterMinutes { get; init; }

    /// <summary>As <see cref="ProviderConnectionCapabilityReportDto.Source"/>.</summary>
    public string? Source { get; init; }
}

/// <summary>
/// What the institution last reported about one account reached through a connection. A null value
/// means the institution did not report it; it is never read as "allowed", "not blocked" or zero.
/// </summary>
/// <param name="SyncedAt">When Meridian last attempted the sync that produced this row.</param>
/// <param name="ReportedAt">When the institution's account evidence was read. Null when the sync retained none.</param>
/// <param name="ReadComplete">
/// Whether the institution's read was certified complete. A "not blocked" flag from an incomplete
/// read is not relied on, because an adapter may have filled a field the institution omitted.
/// </param>
public sealed record ProviderConnectionAccountEntitlementDto(
    Guid FundAccountId,
    string ExternalAccountId,
    DateTimeOffset SyncedAt,
    DateTimeOffset? ReportedAt,
    string? Status,
    string? MarginRegime,
    bool? TradingBlocked,
    bool? AccountBlocked,
    bool? TransfersBlocked,
    bool? ShortingEnabled,
    int? OptionsApprovedLevel,
    int? OptionsTradingLevel,
    IReadOnlyList<string> Restrictions,
    bool ReadComplete)
{
    /// <summary>
    /// How recent <see cref="ReportedAt"/> is against the account sync's own staleness limit. A
    /// stale report is the last the institution said, not what it says now.
    /// </summary>
    public Meridian.Contracts.Workstation.BrokerObservationFreshnessDto Freshness { get; init; }

    /// <summary>Evidence for this account only. Empty on reports produced before account-level detail.</summary>
    public IReadOnlyList<ProviderAccountCapabilityEvidenceDto> Capabilities { get; init; } = [];
}

/// <summary>
/// One account's retained evidence, independent of routing and transaction authority.
/// </summary>
/// <param name="Capability">The capability named by the connection report.</param>
/// <param name="DeclaredBy">The adapter and contract, when known.</param>
/// <param name="ConfigurationState">The connection's routing state, never an account grant.</param>
/// <param name="State">Unavailable, Declared, Reported, Stale or Unverified for legacy assumptions.</param>
/// <param name="ReportedFacts">Names of facts present in this account's dated read. The parent records freshness, restrictions and completeness.</param>
public sealed record ProviderAccountCapabilityEvidenceDto(
    string Capability,
    string? DeclaredBy,
    string ConfigurationState,
    string State,
    IReadOnlyList<string> ReportedFacts);

/// <summary>A linked account that names the connection but cannot be taken as evidence for it.</summary>
public sealed record ProviderConnectionUnmatchedAccountDto(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string Reason);

/// <summary>
/// One capability on one connection: what is declared, what is configured, and what the institution
/// reported.
/// </summary>
/// <param name="Support">As <see cref="ProviderConnectionCapabilityRowDto.Support"/>.</param>
/// <param name="ConfigurationState">As <see cref="ProviderConnectionCapabilityRowDto.State"/>.</param>
/// <param name="Entitlement">
/// <c>NotApplicable</c> (institutions report no permission for this capability),
/// <c>NoAccountObserved</c> (no linked account the caller may see names the connection),
/// <c>NotReported</c> (an account is linked but the institution did not say),
/// <c>ReportedAllowed</c>, <c>ReportedBlocked</c> or <c>ReportedMixed</c> (accounts disagree).
/// For settlement, margin and stock borrow: <c>Reported</c> or <c>ReportedForSome</c> (the last read of every or some
/// linked accounts carried figures) or <c>NotOffered</c> (the connection does not read it).
/// For historical bars, quotes and trades: <c>VendorAnswered</c>, <c>VendorRefused</c> or <c>VendorRefusedSome</c>
/// (the vendor's last word on each kind of request made with this connection's key since the host started).
/// </param>
/// <param name="EntitlementReason">The evidence behind <paramref name="Entitlement"/>, naming accounts and times.</param>
/// <param name="LastAnsweredAt">
/// For a read capability, the latest time an institution answered an account read through this
/// connection. For settlement, margin and stock borrow, the latest read that carried the figures. For historical data, the latest answered request. Null when none is retained. An answer in the past does not show the read works now.
/// </param>
/// <param name="Conflict">
/// True when configuration would route the capability to this connection while the institution
/// reports it blocked on at least one account, or the vendor last refused a historical request for it.
/// </param>
public sealed record ProviderConnectionCapabilityEntitlementDto(
    string Capability,
    string Support,
    string? DeclaredBy,
    string ConfigurationState,
    bool SendsInstructions,
    string Entitlement,
    string EntitlementReason,
    DateTimeOffset? LastAnsweredAt,
    bool Conflict)
{
    /// <summary>
    /// True when <see cref="Entitlement"/> rests on at least one account report older than the
    /// sync's staleness limit (24 hours for historical data), or dated in the future. The verdict is still what the institution
    /// last said; it may say otherwise now.
    /// </summary>
    public bool StaleEvidence { get; init; }
}

/// <summary>Request to state, correct or clear the institution label on one owned connection.</summary>
/// <param name="InstitutionId">The institution as the operator names it. Null or blank clears the label.</param>
public sealed record SetProviderConnectionInstitutionRequest(string? InstitutionId);

/// <summary>Request to save which of a login's accounts one owned connection lists.</summary>
/// <param name="Accounts">The whole list to keep, including the connection's own account.</param>
/// <param name="ExpectedAccounts">The list the operator was shown. The save is refused when it has changed since.</param>
public sealed record SetProviderConnectionAccountsRequest(
    ProviderConnectionAccountDto[]? Accounts, ProviderConnectionAccountDto[]? ExpectedAccounts);

/// <summary>What asking one connection's own login for its accounts established.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderConnectionAccountDiscoveryStatus>))]
public enum ProviderConnectionAccountDiscoveryStatus
{
    /// <summary>The institution was not asked, because this host may not or cannot read this connection.</summary>
    NotReadable = 0,
    Found,
    NoAccounts,

    /// <summary>The login does not reach the connection's own account, so none of its accounts are shown.</summary>
    DifferentLogin,
    InvalidResponse,
    Unavailable
}

/// <summary>The accounts one connection's login reaches, beside those the connection lists. Read-only.</summary>
/// <param name="Detail">One sentence for the operator: what was read, or why nothing was.</param>
/// <param name="Accounts">
/// Every listed account and, when the read succeeded, every other account the login reaches.
/// </param>
public sealed record ProviderConnectionAccountDiscoveryDto(
    string ConnectionId,
    ProviderConnectionAccountDiscoveryStatus Status,
    string Detail,
    DateTimeOffset CheckedAt,
    IReadOnlyList<ProviderConnectionDiscoveredAccountDto> Accounts);

/// <param name="DisplayName">The retained label, or the institution's own name for an account not listed yet.</param>
/// <param name="IsConnectionAccount">The account the connection was created for. It cannot leave the list.</param>
/// <param name="Listed">Whether the connection lists the account.</param>
/// <param name="Enabled">Whether account sync is on for it. False for an account that is not listed.</param>
/// <param name="Reported">Whether the login reported it just now. Null when nothing was read.</param>
/// <param name="ReportedStatus">The account status in the institution's own words. Null when not reported.</param>
public sealed record ProviderConnectionDiscoveredAccountDto(
    string ExternalAccountId,
    string? DisplayName,
    bool IsConnectionAccount,
    bool Listed,
    bool Enabled,
    bool? Reported,
    string? ReportedStatus,
    string? Currency);

/// <summary>Request to link a manifest connection to a routed connection, or to remove the link.</summary>
/// <param name="RoutingConnectionId">The routed connection. Null or blank removes the link.</param>
public sealed record SetManifestConnectionLinkRequest(string? RoutingConnectionId);

/// <summary>
/// The connections one tenant holds with one institution, and what they are configured to do between
/// them. An institution is only the label stated on each connection: nothing is inferred from the
/// provider family, the display name or the account. Like the capability report this is Meridian's
/// configuration; it is not evidence of what the institution has granted, holds or owes.
/// </summary>
/// <param name="InstitutionKey">The comparison key for the stated label; null when no institution is stated.</param>
/// <param name="InstitutionLabel">The label as first stated; a fixed phrase when none is stated.</param>
/// <param name="InstitutionStated">False for the group of connections that state no institution.</param>
/// <param name="LabelVariants">Every distinct spelling that compares as this institution.</param>
/// <param name="RetiredConnectionCount">Retired connections that stated this institution; their evidence is retained.</param>
public sealed record ProviderInstitutionRelationshipDto(
    string? InstitutionKey,
    string InstitutionLabel,
    bool InstitutionStated,
    IReadOnlyList<string> LabelVariants,
    IReadOnlyList<ProviderInstitutionConnectionDto> Connections,
    IReadOnlyList<ProviderInstitutionAccountDto> ExternalAccounts,
    IReadOnlyList<ProviderInstitutionCapabilityDto> Capabilities,
    IReadOnlyList<ProviderInstitutionBackupDto> Backups,
    int RetiredConnectionCount,
    IReadOnlyList<string> Observations,
    IReadOnlyList<string> Notes);

/// <summary>One connection within an institution relationship.</summary>
/// <param name="StatedInstitution">The label as stated on this connection; null when none is stated.</param>
/// <param name="Runtime">Which paths of the running host use the connection. Null when the host does not report it.</param>
public sealed record ProviderInstitutionConnectionDto(
    string ConnectionId,
    string DisplayName,
    string ProviderFamilyId,
    string ConnectionType,
    string ConnectionMode,
    bool Enabled,
    bool ProductionReady,
    string? ExternalAccountId,
    string? CredentialEnvironment,
    string? StatedInstitution = null,
    IReadOnlyList<ProviderConnectionRuntimePathDto>? Runtime = null)
{
    /// <summary>
    /// As <see cref="ProviderConnectionCapabilityReportDto.Source"/>.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>For a manifest connection, the routed connection an operator linked it to; null when there is none.</summary>
    public string? RoutingConnectionId { get; init; }
}

/// <summary>
/// One external account at the institution in one environment, and the connections that reach it.
/// Connections that name no external account are not listed here.
/// </summary>
/// <param name="CredentialEnvironment">
/// The stated credential environment; "paper" for a paper-mode connection that states none; null
/// when nothing states it.
/// </param>
public sealed record ProviderInstitutionAccountDto(
    string ExternalAccountId,
    string? CredentialEnvironment,
    IReadOnlyList<string> ConnectionIds);

/// <summary>One capability across the institution's connections.</summary>
/// <param name="Capability">The <c>ProviderCapabilityKind</c> name.</param>
/// <param name="SendsInstructions">True when using the capability sends an instruction to the institution.</param>
/// <param name="Sources">Each connection that offers or is bound to the capability, with its own state.</param>
public sealed record ProviderInstitutionCapabilityDto(
    string Capability,
    bool IsAccountCapability,
    bool SendsInstructions,
    IReadOnlyList<ProviderInstitutionCapabilitySourceDto> Sources);

/// <summary>One connection's standing for one capability; the values are those of the capability report.</summary>
public sealed record ProviderInstitutionCapabilitySourceDto(
    string ConnectionId,
    string? ExternalAccountId,
    string Support,
    string State)
{
    /// <summary>As <see cref="ProviderConnectionCapabilityReportDto.Source"/>.</summary>
    public string? Source { get; init; }
}

/// <summary>
/// What the routing policy decides about one backup listed on a binding whose primary is at this
/// institution. The decision is the router's own. A listed backup that is not one of the tenant's
/// connections is not reported.
/// </summary>
/// <param name="SafetyMode">The mode in force for the binding, after any allowed override.</param>
/// <param name="Outcome">
/// <c>Eligible</c>, <c>FailoverNotAllowedByMode</c>, <c>ExcludedByPolicyConnectionList</c>,
/// <c>ExcludedByPolicyFamilyList</c>, <c>PrimaryInstitutionNotStated</c>,
/// <c>BackupInstitutionNotStated</c>, <c>DifferentInstitution</c>, <c>DifferentExternalAccount</c>,
/// <c>DifferentEnvironment</c>, <c>DifferentOwner</c>, <c>PrimaryDisabled</c>,
/// <c>PrimaryDoesNotOfferCapability</c>, <c>BackupDisabled</c>, <c>BackupDoesNotOfferCapability</c> or
/// <c>BackupNotProductionReady</c>. For a binding that names one account: <c>PrimaryAccountUnavailable</c> or
/// <c>BackupAccountUnavailable</c>.
/// </param>
/// <param name="WouldBeUsed">True only when the backup could be selected for an unhealthy primary.</param>
public sealed record ProviderInstitutionBackupDto(
    string BindingId,
    string Capability,
    string PrimaryConnectionId,
    string BackupConnectionId,
    string SafetyMode,
    string Outcome,
    bool WouldBeUsed,
    string Reason);
