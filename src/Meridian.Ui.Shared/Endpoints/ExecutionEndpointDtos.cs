using Meridian.Execution.Interfaces;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;

namespace Meridian.Ui.Shared.Endpoints;

// --- DTOs for execution endpoints ---

/// <summary>Account-level snapshot returned by the execution cockpit.</summary>
public sealed record ExecutionAccountSnapshot(
    decimal Cash,
    decimal PortfolioValue,
    decimal UnrealisedPnl,
    decimal RealisedPnl,
    int PositionCount,
    DateTimeOffset AsOf);

/// <summary>Full portfolio snapshot including all positions.</summary>
public sealed record ExecutionPortfolioSnapshot(
    decimal Cash,
    decimal PortfolioValue,
    decimal UnrealisedPnl,
    decimal RealisedPnl,
    IReadOnlyList<ExecutionPosition> Positions,
    DateTimeOffset AsOf);

/// <summary>Gateway health summary.</summary>
public sealed record ExecutionGatewayHealth(
    string BrokerName,
    string Mode,
    bool IsAvailable,
    DateTimeOffset AsOf,
    string? SelectedGatewayId = null);

/// <summary>
/// The order terms the active gateway declares it accepts. This is the adapter's own statement of
/// what it can send. It is not what the broker has enabled on an account, and it grants nothing.
/// </summary>
/// <param name="Basis">
/// <c>BrokerageAdapterDeclaration</c> when a brokerage gateway declared the terms;
/// <c>GatewayDeclaration</c> for any other gateway, where the session, fractional and short-sale
/// terms are not declared and are null.
/// </param>
public sealed record ExecutionOrderTermsDto(
    string GatewayId,
    string BrokerName,
    string Mode,
    string Basis,
    IReadOnlyList<string> TermsEnforcedAtAdmission,
    IReadOnlyList<string> OrderTypes,
    IReadOnlyList<string> TimeInForce,
    bool SupportsOrderModification,
    bool? SupportsExtendedHours,
    bool? SupportsFractionalShares,
    bool? SupportsShortSelling,
    IReadOnlyList<string> AssetClasses,
    IReadOnlyList<string> Markets)
{
    public const string BrokerageAdapterDeclaration = "BrokerageAdapterDeclaration";
    public const string GatewayDeclaration = "GatewayDeclaration";

    /// <summary>
    /// The terms order admission refuses on. Short sales, asset classes and markets are declared
    /// and shown but not enforced.
    /// </summary>
    public static IReadOnlyList<string> EnforcedTerms { get; } =
        ["OrderType", "TimeInForce", "ExtendedHours", "FractionalShares"];

    /// <summary>
    /// Reads the declaration from the gateway orders are actually routed through, so the panel
    /// and order admission cannot describe two different gateways.
    /// </summary>
    public static ExecutionOrderTermsDto From(IOrderGateway view, IExecutionGateway? routed)
    {
        ArgumentNullException.ThrowIfNull(view);
        if (routed is IBrokerageGateway brokerage)
        {
            var declared = brokerage.BrokerageCapabilities;
            return new ExecutionOrderTermsDto(
                brokerage.GatewayId,
                brokerage.BrokerDisplayName,
                // The gateway's own mode when it states one: the read-only view reports Live for
                // every brokerage gateway, including a paper session.
                routed is IExecutionGatewayModeProvider stated ? stated.ExecutionMode.ToString() : view.Mode.ToString(),
                BrokerageAdapterDeclaration,
                TermsEnforcedAtAdmission: EnforcedTerms,
                Names(declared.SupportedOrderTypes),
                Names(declared.SupportedTimeInForce),
                declared.SupportsOrderModification,
                declared.SupportsExtendedHours,
                declared.SupportsFractionalShares,
                declared.SupportsShortSelling,
                [.. declared.SupportedAssetClasses],
                [.. declared.SupportedMarkets]);
        }

        var capabilities = view.Capabilities;
        return new ExecutionOrderTermsDto(
            routed?.GatewayId ?? view.BrokerName,
            view.BrokerName,
            view.Mode.ToString(),
            GatewayDeclaration,
            TermsEnforcedAtAdmission: [],
            Names(capabilities.SupportedOrderTypes),
            Names(capabilities.SupportedTimeInForce),
            capabilities.SupportsOrderModification,
            SupportsExtendedHours: null,
            SupportsFractionalShares: null,
            SupportsShortSelling: null,
            AssetClasses: [],
            Markets: []);
    }

    private static IReadOnlyList<string> Names<T>(IReadOnlySet<T> values) where T : struct, Enum =>
        [.. values.OrderBy(static value => value).Select(static value => value.ToString())];
}

/// <summary>Request to create a new paper trading session.</summary>
public sealed record CreatePaperSessionRequest(
    string StrategyId,
    string? StrategyName,
    decimal InitialCash = 100_000m,
    IReadOnlyList<string>? Symbols = null)
{
    public Guid? FundAccountId { get; init; }
}

/// <summary>
/// Structured result returned by every Trading write action (cancel, close, pause, etc.).
/// Carries a correlation ID so UI and backend audit logs can be cross-referenced.
/// </summary>
/// <summary>
/// Circuit-breaker activation result: the control state, plus what the coupled kill-switch sweep
/// achieved. The two travel together so opening the breaker cannot report success over a book that
/// still has working orders.
/// <para>
/// The snapshot's members are repeated at the top level rather than nested under a wrapper
/// property, so every existing consumer of this route — the browser workstation and the WPF halt
/// client among them — keeps deserializing the shape it already expects and simply ignores the
/// added sweep. Nesting them would have reported "Stop did not take effect" on a breaker the server
/// had just opened.
/// </para>
/// </summary>
public sealed record ExecutionCircuitBreakerActivationResponse(
    ExecutionCircuitBreakerState CircuitBreaker,
    decimal? DefaultMaxPositionSize,
    IReadOnlyDictionary<string, decimal> SymbolPositionLimits,
    IReadOnlyList<ExecutionManualOverride> ManualOverrides,
    DateTimeOffset AsOf,
    long Version,
    KillSwitchSweepResult Sweep)
{
    public static ExecutionCircuitBreakerActivationResponse From(
        ExecutionControlSnapshot snapshot,
        KillSwitchSweepResult sweep) => new(
            snapshot.CircuitBreaker,
            snapshot.DefaultMaxPositionSize,
            snapshot.SymbolPositionLimits,
            snapshot.ManualOverrides,
            snapshot.AsOf,
            snapshot.Version,
            sweep);
}

public sealed record TradingActionResult(
    string ActionId,
    string Status,
    string Message,
    DateTimeOffset OccurredAt,
    string? AuditId = null,
    /// <summary>
    /// Orders a kill-switch sweep could not cancel, in full. The rendered <paramref name="Message"/>
    /// names only the first few, so this is what a caller uses to finish the job by hand.
    /// </summary>
    IReadOnlyList<KillSwitchSweepFailure>? StillWorking = null,
    /// <summary>
    /// True when the kill-switch sweep could not enumerate the broker's own open-order book and
    /// covered only the in-memory view — the broker may hold working orders the sweep never saw,
    /// so the broker book must be verified by hand even when <c>Status</c> reads Completed.
    /// Null on actions that carry no sweep, and omitted when the broker view was established.
    /// </summary>
    bool? BrokerViewUnavailable = null,
    string? IncidentId = null,
    bool? EvidenceRetained = null,
    string? EvidenceError = null)
{
    // Optional on other action types and legacy tickets. Completion alone says nothing
    // about whether the manager could establish the scope of its broker book.
    public bool? BrokerVerified { get; init; }
    public bool? LocalBookOnly { get; init; }
    public string? BrokerViewError { get; init; }
    public int? Requested { get; init; }
    public int? Cancelled { get; init; }
}

/// <summary>Request to update the global execution circuit breaker.</summary>
public sealed record UpdateExecutionCircuitBreakerRequest(
    bool IsOpen,
    string? Reason = null,
    string? CorrelationId = null);

/// <summary>Request to update the default execution position limit.</summary>
public sealed record UpdateExecutionDefaultPositionLimitRequest(
    decimal? MaxPositionSize,
    string? Reason = null);

/// <summary>Request to update or clear a symbol-specific execution position limit.</summary>
public sealed record UpdateExecutionSymbolPositionLimitRequest(
    decimal? MaxPositionSize,
    string? Reason = null);

/// <summary>Request to create an execution manual override.</summary>
public sealed record CreateExecutionManualOverrideRequest(
    string Kind,
    string Reason,
    string? Symbol = null,
    string? StrategyId = null,
    string? RunId = null,
    DateTimeOffset? ExpiresAt = null,
    string? CorrelationId = null);

/// <summary>Request to clear an existing execution manual override.</summary>
public sealed record ClearExecutionManualOverrideRequest(
    string? Reason = null,
    string? CorrelationId = null);

/// <summary>Legacy request alias preserved for older callers.</summary>
public sealed record CreateManualOverrideCommandRequest(
    string Kind,
    string Reason,
    string? Symbol = null,
    string? StrategyId = null,
    string? RunId = null,
    DateTimeOffset? ExpiresAt = null,
    string? CorrelationId = null);

/// <summary>Legacy request alias preserved for older callers.</summary>
public sealed record ClearManualOverrideCommandRequest(
    string? Reason = null,
    string? CorrelationId = null);
