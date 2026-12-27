using System.Text.Json.Serialization;

namespace Meridian.ProviderSdk;

/// <summary>
/// Canonical capability kinds routed by the relationship-aware provider layer.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderCapabilityKind>))]
public enum ProviderCapabilityKind : byte
{
    RealtimeMarketData = 0,
    HistoricalBars = 1,
    HistoricalTrades = 2,
    HistoricalQuotes = 3,
    SymbolSearch = 4,
    ReferenceData = 5,
    SecurityMasterSeed = 6,
    CorporateActions = 7,
    OptionsChain = 8,
    OrderExecution = 9,
    ExecutionHistory = 10,
    AccountBalances = 11,
    AccountPositions = 12,
    CashTransactions = 13,
    BankStatements = 14,
    ReconciliationFeed = 15,
    FactorSchedule = 16,

    /// <summary>Provider-supplied exchange sessions, closures, and early-close calendar data.</summary>
    TradingCalendar = 17,
    News = 18,
    Scanner = 19,
    PnLStream = 20,
    MarketRules = 21,
    InstrumentDiscovery = 22,

    /// <summary>Settled and unsettled cash as the institution reports it. Declared and reported only; nothing is routed by it.</summary>
    SettlementStatus = 23,

    /// <summary>
    /// The margin loan as the institution reports it: what the account owes. The requirement on it is
    /// <see cref="MarginRequirements"/>. Declared and reported only; nothing is routed by it.
    /// </summary>
    MarginAndFinancing = 24,

    /// <summary>
    /// The status, rate, cost or recall date of stock borrowed or lent, as the institution reports it.
    /// Declared and reported only; nothing is routed by it.
    /// </summary>
    SecuritiesBorrow = 25,

    TaxLots = 26,
    Documents = 27,

    /// <summary>Asks the institution to price or check an order without placing it.</summary>
    OrderPreview = 28,
    OrderCancellation = 29,
    OrderStatus = 30,

    /// <summary>
    /// The limit, rate basis, spread or maturity of a loan or credit facility. An amount owed is not a
    /// term. Declared and reported only; nothing is routed by it.
    /// </summary>
    FinancingTerms = 31,

    /// <summary>How much of a security the institution says can be borrowed. Not a locate and not a right to borrow. Declared and reported only; nothing is routed by it.</summary>
    BorrowAvailability = 32,

    /// <summary>Initial and maintenance margin and excess liquidity as the institution reports them. Declared and reported only; nothing is routed by it.</summary>
    MarginRequirements = 33,

    /// <summary>Collateral the institution reports holding against a loan or a stock borrow. Declared and reported only; nothing is routed by it.</summary>
    CollateralHoldings = 34
}

/// <summary>
/// Safety modes applied when routing a capability.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderSafetyMode>))]
public enum ProviderSafetyMode : byte
{
    HealthAwareFailover = 0,
    NoAutomaticFailover = 1,
    SameInstitutionOnly = 2,
    ManualApprovalRequired = 3,
    ResearchOnly = 4
}

/// <summary>
/// Orders safety modes by strictness and decides when a binding override may change a policy mode.
/// </summary>
public static class ProviderSafetyModes
{
    /// <summary>
    /// Relative strictness. <see cref="ProviderSafetyMode.SameInstitutionOnly"/> may activate a
    /// configured backup that reaches the same account at the same institution, so it is stricter
    /// than <see cref="ProviderSafetyMode.HealthAwareFailover"/> and less strict than
    /// <see cref="ProviderSafetyMode.NoAutomaticFailover"/>, which never activates a backup.
    /// </summary>
    public static int Strictness(ProviderSafetyMode mode) => mode switch
    {
        ProviderSafetyMode.HealthAwareFailover => 0,
        ProviderSafetyMode.SameInstitutionOnly => 1,
        ProviderSafetyMode.NoAutomaticFailover => 2,
        ProviderSafetyMode.ManualApprovalRequired => 3,
        ProviderSafetyMode.ResearchOnly => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown provider safety mode.")
    };

    /// <summary>True when the mode may select a configured backup for an unhealthy primary.</summary>
    public static bool AllowsAutomaticFailover(ProviderSafetyMode mode)
        => mode is ProviderSafetyMode.HealthAwareFailover or ProviderSafetyMode.SameInstitutionOnly;

    /// <summary>Capabilities that act on, or report for, a specific account.</summary>
    public static bool IsAccountCapability(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.OrderExecution or
            ProviderCapabilityKind.ExecutionHistory or
            ProviderCapabilityKind.AccountBalances or
            ProviderCapabilityKind.AccountPositions or
            ProviderCapabilityKind.CashTransactions or
            ProviderCapabilityKind.BankStatements or
            ProviderCapabilityKind.PnLStream or
            ProviderCapabilityKind.TaxLots or
            ProviderCapabilityKind.Documents or
            ProviderCapabilityKind.OrderPreview or
            ProviderCapabilityKind.OrderCancellation or
            ProviderCapabilityKind.OrderStatus ||
            IsReportedOnly(capability);

    /// <summary>
    /// Account facts the ordinary account read carries along with balances and positions. An adapter
    /// declares them and the entitlement report says whether each sync delivered them. No caller asks
    /// the router for one, so a connection template does not request them and no binding is needed.
    /// </summary>
    public static bool IsReportedOnly(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.SettlementStatus or
            ProviderCapabilityKind.MarginAndFinancing or
            ProviderCapabilityKind.SecuritiesBorrow or
            ProviderCapabilityKind.FinancingTerms or
            ProviderCapabilityKind.BorrowAvailability or
            ProviderCapabilityKind.MarginRequirements or
            ProviderCapabilityKind.CollateralHoldings;

    /// <summary>
    /// True when <paramref name="overrideMode"/> may replace <paramref name="policyMode"/> for
    /// <paramref name="capability"/>. An override may always tighten; for account capabilities it may
    /// never relax the policy.
    /// </summary>
    public static bool IsOverrideAllowed(
        ProviderCapabilityKind capability,
        ProviderSafetyMode policyMode,
        ProviderSafetyMode overrideMode)
        => !IsAccountCapability(capability) || Strictness(overrideMode) >= Strictness(policyMode);
}

/// <summary>
/// High-level relationship type for a provider connection.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderConnectionType>))]
public enum ProviderConnectionType : byte
{
    Brokerage = 0,
    Custodian = 1,
    Bank = 2,
    DataVendor = 3,
    Exchange = 4,
    Other = 5
}

/// <summary>
/// Operational mode for a provider connection.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProviderConnectionMode>))]
public enum ProviderConnectionMode : byte
{
    ReadOnly = 0,
    Research = 1,
    Paper = 2,
    Live = 3
}

/// <summary>
/// Strongly typed provider connection identifier.
/// </summary>
public readonly record struct ProviderConnectionId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>
/// Scope attached to a provider connection.
/// </summary>
public sealed record ProviderConnectionScope(
    string? Workspace = null,
    string? FundProfileId = null,
    Guid? EntityId = null,
    Guid? SleeveId = null,
    Guid? VehicleId = null,
    Guid? AccountId = null)
{
    public bool IsGlobal =>
        string.IsNullOrWhiteSpace(Workspace) &&
        string.IsNullOrWhiteSpace(FundProfileId) &&
        EntityId is null &&
        SleeveId is null &&
        VehicleId is null &&
        AccountId is null;

    public int GetMatchScore(ProviderRouteContext context)
    {
        var score = 0;

        if (!string.IsNullOrWhiteSpace(Workspace))
        {
            if (!string.Equals(Workspace, context.Workspace, StringComparison.OrdinalIgnoreCase))
                return -1;

            score = Math.Max(score, 100);
        }

        if (!string.IsNullOrWhiteSpace(FundProfileId))
        {
            if (!string.Equals(FundProfileId, context.FundProfileId, StringComparison.OrdinalIgnoreCase))
                return -1;

            score = Math.Max(score, 300);
        }

        if (EntityId is Guid entityId)
        {
            if (context.EntityId != entityId)
                return -1;

            score = Math.Max(score, 350);
        }

        if (SleeveId is Guid sleeveId)
        {
            if (context.SleeveId != sleeveId)
                return -1;

            score = Math.Max(score, 400);
        }

        if (VehicleId is Guid vehicleId)
        {
            if (context.VehicleId != vehicleId)
                return -1;

            score = Math.Max(score, 450);
        }

        if (AccountId is Guid accountId)
        {
            if (context.AccountId != accountId)
                return -1;

            score = Math.Max(score, 500);
        }

        return score == 0 ? 1 : score;
    }
}

/// <summary>
/// Scope used when matching a capability binding to a route request.
/// </summary>
public sealed record ProviderBindingTarget(
    string? Workspace = null,
    string? FundProfileId = null,
    Guid? EntityId = null,
    Guid? SleeveId = null,
    Guid? VehicleId = null,
    Guid? AccountId = null)
{
    public bool IsGlobal =>
        string.IsNullOrWhiteSpace(Workspace) &&
        string.IsNullOrWhiteSpace(FundProfileId) &&
        EntityId is null &&
        SleeveId is null &&
        VehicleId is null &&
        AccountId is null;

    public int GetMatchScore(ProviderRouteContext context)
    {
        var scope = new ProviderConnectionScope(Workspace, FundProfileId, EntityId, SleeveId, VehicleId, AccountId);
        return scope.GetMatchScore(context);
    }
}

/// <summary>
/// Metadata describing one capability published by a provider family.
/// </summary>
public sealed record ProviderCapabilityDescriptor(
    ProviderCapabilityKind Kind,
    string Description,
    bool RequiresAccountBinding = false,
    bool SupportsFailover = true);

/// <summary>
/// Canonical routing request.
/// </summary>
public sealed record ProviderRouteContext(
    ProviderCapabilityKind Capability,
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
    bool RequireProductionReady = false);

/// <summary>
/// Effective safety policy for a routed capability.
/// </summary>
public sealed record ProviderSafetyPolicy(
    ProviderCapabilityKind Capability,
    ProviderSafetyMode Mode,
    bool RequireExplicitBinding = false,
    bool RequireProductionReady = false,
    IReadOnlyList<string>? AllowedFailoverConnectionIds = null,
    IReadOnlyList<string>? AllowedProviderFamilies = null)
{
    /// <summary>
    /// Returns the built-in policy for a capability. Only capabilities listed as read-only
    /// market or reference data fail over automatically; every other capability, including any
    /// kind added later without an explicit entry here, fails closed (no automatic failover and
    /// an explicit binding required) so a new account, financing, or transfer capability is never
    /// silently routed to a different connection.
    /// </summary>
    public static ProviderSafetyPolicy DefaultFor(ProviderCapabilityKind capability)
        => capability switch
        {
            ProviderCapabilityKind.RealtimeMarketData or
            ProviderCapabilityKind.HistoricalBars or
            ProviderCapabilityKind.HistoricalTrades or
            ProviderCapabilityKind.HistoricalQuotes or
            ProviderCapabilityKind.SymbolSearch or
            ProviderCapabilityKind.ReferenceData or
            ProviderCapabilityKind.SecurityMasterSeed or
            ProviderCapabilityKind.CorporateActions or
            ProviderCapabilityKind.OptionsChain or
            ProviderCapabilityKind.FactorSchedule or
            ProviderCapabilityKind.TradingCalendar or
            ProviderCapabilityKind.News or
            ProviderCapabilityKind.Scanner or
            ProviderCapabilityKind.MarketRules or
            ProviderCapabilityKind.InstrumentDiscovery
                => new ProviderSafetyPolicy(capability, ProviderSafetyMode.HealthAwareFailover),

            ProviderCapabilityKind.OrderExecution or
            ProviderCapabilityKind.ExecutionHistory or
            ProviderCapabilityKind.AccountBalances or
            ProviderCapabilityKind.AccountPositions or
            ProviderCapabilityKind.CashTransactions or
            ProviderCapabilityKind.BankStatements or
            ProviderCapabilityKind.PnLStream or
            ProviderCapabilityKind.SettlementStatus or
            ProviderCapabilityKind.MarginAndFinancing or
            ProviderCapabilityKind.SecuritiesBorrow or
            ProviderCapabilityKind.FinancingTerms or
            ProviderCapabilityKind.BorrowAvailability or
            ProviderCapabilityKind.MarginRequirements or
            ProviderCapabilityKind.CollateralHoldings or
            ProviderCapabilityKind.TaxLots or
            ProviderCapabilityKind.Documents or
            ProviderCapabilityKind.OrderPreview or
            ProviderCapabilityKind.OrderCancellation or
            ProviderCapabilityKind.OrderStatus
                => new ProviderSafetyPolicy(
                    capability,
                    ProviderSafetyMode.NoAutomaticFailover,
                    RequireExplicitBinding: true,
                    RequireProductionReady: capability is ProviderCapabilityKind.OrderExecution or
                        ProviderCapabilityKind.OrderCancellation or ProviderCapabilityKind.BankStatements),

            ProviderCapabilityKind.ReconciliationFeed
                => new ProviderSafetyPolicy(
                    capability,
                    ProviderSafetyMode.SameInstitutionOnly,
                    RequireExplicitBinding: true),

            _ => new ProviderSafetyPolicy(
                capability,
                ProviderSafetyMode.NoAutomaticFailover,
                RequireExplicitBinding: true)
        };
}

/// <summary>
/// Health snapshot for a provider connection.
/// </summary>
/// <remarks>
/// A null <see cref="Score"/> means the health is unknown: no telemetry establishes it. Unknown
/// health is never reported as a perfect score; consumers treat it as neutral and surface it.
/// </remarks>
public sealed record ProviderConnectionHealthSnapshot(
    string ConnectionId,
    string ProviderFamilyId,
    bool IsHealthy = true,
    string Status = "unknown",
    double? Score = 100.0,
    DateTimeOffset? CheckedAt = null)
{
    /// <summary>True when telemetry measured this connection's health.</summary>
    public bool IsKnown => Score is not null;
}

/// <summary>
/// One candidate routing decision.
/// </summary>
public sealed record ProviderRouteDecision(
    string ConnectionId,
    string ProviderFamilyId,
    ProviderCapabilityKind Capability,
    ProviderSafetyMode SafetyMode,
    int ScopeRank,
    int Priority,
    bool IsHealthy,
    IReadOnlyList<string> ReasonCodes,
    IReadOnlyList<string> FallbackConnectionIds,
    string? PolicyGate = null,
    double CompositeScore = 0,
    double HealthScore = 0,
    double LatencyScore = 0,
    double DataQualityScore = 0,
    double CoverageScore = 0,
    double PolicyGateScore = 0,
    string? FailoverForConnectionId = null)
{
    /// <summary>
    /// The one external account of the connection the binding names, or null when the binding is for the
    /// connection as a whole. A backup carries the account of the binding it backs up.
    /// </summary>
    public string? ExternalAccountId { get; init; }

    /// <summary>
    /// True when a better-matching binding names the route's account and this candidate is not for it. Such a
    /// candidate is listed with its <see cref="PolicyGate"/> and never selected.
    /// </summary>
    public bool IsForAnotherAccount { get; init; }

    /// <summary>
    /// True for a backup that exists only to stand in for <see cref="FailoverForConnectionId"/> at the
    /// same institution. It is never selected while that primary is healthy.
    /// </summary>
    public bool IsSameInstitutionStandby
        => FailoverForConnectionId is not null && SafetyMode == ProviderSafetyMode.SameInstitutionOnly;
}

/// <summary>
/// Full route evaluation result including skipped candidates.
/// </summary>
public sealed record ProviderRouteResult(
    ProviderRouteContext Context,
    ProviderRouteDecision? SelectedDecision,
    IReadOnlyList<ProviderRouteDecision> Candidates,
    IReadOnlyList<string> SkippedCandidates,
    bool RequiresManualApproval = false,
    string? PolicyGate = null)
{
    public bool IsSuccess => SelectedDecision is not null && string.IsNullOrWhiteSpace(PolicyGate) && !RequiresManualApproval;
}

/// <summary>
/// Provider trust score snapshot used by Data and Accounting surfaces.
/// </summary>
public sealed record ProviderTrustSnapshot(
    string ConnectionId,
    string ProviderFamilyId,
    double Score,
    bool IsHealthy,
    string HealthStatus,
    bool IsProductionReady,
    bool IsCertificationFresh,
    IReadOnlyList<string> Signals);

/// <summary>
/// Result of connection validation or certification probes.
/// </summary>
/// <remarks>
/// <see cref="Outcome"/> says whether the vendor was actually contacted with this connection's
/// credentials. A result that does not state an outcome is never treated as verified: a successful
/// one is <see cref="ProviderVerificationOutcome.Unverified"/>, an unsuccessful one Failed.
/// </remarks>
public sealed record ProviderConnectionTestResult(
    bool Success,
    IReadOnlyList<string> Checks,
    DateTimeOffset TestedAt,
    string Status = "unknown",
    ProviderVerificationOutcome? Outcome = null)
{
    public ProviderVerificationOutcome VerificationOutcome
        => Outcome ?? (Success ? ProviderVerificationOutcome.Unverified : ProviderVerificationOutcome.Failed);

    /// <summary>The vendor was contacted with this connection's credentials and the check passed.</summary>
    public static ProviderConnectionTestResult Verified(IReadOnlyList<string> checks, DateTimeOffset testedAt)
        => new(true, checks, testedAt, "verified", ProviderVerificationOutcome.Verified);

    /// <summary>Nothing contradicts the configuration, but no vendor contact proved it.</summary>
    public static ProviderConnectionTestResult Unverified(IReadOnlyList<string> checks, DateTimeOffset testedAt)
        => new(false, checks, testedAt, "unverified", ProviderVerificationOutcome.Unverified);

    /// <summary>The vendor check ran and failed, or the connection cannot be checked as configured.</summary>
    public static ProviderConnectionTestResult Failed(IReadOnlyList<string> checks, DateTimeOffset testedAt)
        => new(false, checks, testedAt, "failed", ProviderVerificationOutcome.Failed);
}

/// <summary>
/// Whether a connection test contacted the vendor with the connection's own credentials.
/// </summary>
public enum ProviderVerificationOutcome
{
    /// <summary>The vendor confirmed the connection's credentials.</summary>
    Verified,

    /// <summary>No vendor contact was made, so nothing is proven either way.</summary>
    Unverified,

    /// <summary>The vendor check failed or could not run with this connection's credentials.</summary>
    Failed
}

/// <summary>
/// Result returned by an explicit certification run.
/// </summary>
public sealed record ProviderCertificationRunResult(
    string ConnectionId,
    bool Success,
    string Status,
    IReadOnlyList<string> Checks,
    DateTimeOffset RanAt,
    ProviderVerificationOutcome? Outcome = null)
{
    /// <inheritdoc cref="ProviderConnectionTestResult.VerificationOutcome"/>
    public ProviderVerificationOutcome VerificationOutcome
        => Outcome ?? (Success ? ProviderVerificationOutcome.Unverified : ProviderVerificationOutcome.Failed);
}
