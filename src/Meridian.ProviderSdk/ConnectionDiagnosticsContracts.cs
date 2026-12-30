using System.Net.WebSockets;
using System.Text.Json.Serialization;

namespace Meridian.Infrastructure.Resilience;

/// <summary>
/// Shared lifecycle states for provider connection supervision.
/// </summary>
public enum ProviderConnectionLifecycleState
{
    NotConfigured = 0,
    Configured = 1,
    Connecting = 2,
    Connected = 3,
    Degraded = 4,
    Reconnecting = 5,
    Disconnecting = 6,
    Disconnected = 7,
    Failed = 8,
    Disabled = 9
}

/// <summary>
/// Normalized provider failure categories used by retry policy, diagnostics, and health surfaces.
/// </summary>
public enum ProviderFailureKind
{
    Unknown = 0,
    TransientNetworkFailure = 1,
    ProviderRateLimit = 2,
    AuthenticationOrAuthorizationFailure = 3,
    InvalidSubscription = 4,
    ProviderOutage = 5,
    MalformedProviderResponse = 6,
    LocalConfigurationError = 7,
    Cancelled = 8
}

/// <summary>Asset-class stream exposed by a market-data provider.</summary>
public enum MarketDataAssetClass
{
    Equities = 0,
    Options = 1,
    Crypto = 2,
    News = 3,
    Forex = 4
}

/// <summary>
/// Safe, operator-facing evidence for one provider stream. Entitlement describes the product.
/// A configured product name alone cannot establish a grant for this connection.
/// </summary>
public sealed record ProviderStreamDiagnostics(
    MarketDataAssetClass AssetClass,
    string Feed,
    string Entitlement,
    ProviderConnectionLifecycleState LifecycleState,
    bool IsConnected,
    bool IsDegraded,
    string? DegradationReason)
{
    /// <summary>Local requests on the observed adapter. Null when this stream was not inspected.</summary>
    public int? RequestedSubscriptions { get; init; }
    /// <summary>Requests with current provider proof for every required channel, including automatic channels.</summary>
    public int? AcknowledgedSubscriptions { get; init; }
    /// <summary>Classified protocol refusal, without server text. Null does not establish access.</summary>
    public string? LastControlRejection { get; init; }
}

/// <summary>
/// Safe provider connection diagnostics. It intentionally excludes URIs, credentials,
/// headers, account IDs, and payload data.
/// </summary>
/// <remarks>
/// The retained <see cref="WebSocketState"/> field is <see cref="WebSocketState.None"/> for
/// polling, raw-socket, simulated, and default contract diagnostics.
/// <para><see cref="ProviderConnectionLifecycleState.Failed"/> with <c>IsReconnecting</c> true means
/// the feed has been down for the configured number of attempts and is still being retried.</para>
/// </remarks>
public sealed record WebSocketConnectionDiagnostics(
    string ProviderName,
    ProviderConnectionLifecycleState LifecycleState,
    WebSocketState WebSocketState,
    bool IsConnected,
    bool IsReconnecting,
    int ReconnectAttempts,
    DateTimeOffset? LastConnectedAt,
    DateTimeOffset? LastDisconnectedAt,
    DateTimeOffset? LastHeartbeatReceivedAt,
    DateTimeOffset? LastMessageReceivedAt,
    DateTimeOffset? LastReconnectAttemptAt,
    string? LastError,
    ProviderFailureKind? LastFailureKind,
    TimeSpan? ConnectionAge,
    TimeSpan? IdleDuration,
    int ActiveSubscriptions = 0,
    int FailedSubscriptions = 0,
    int RecoveringSubscriptions = 0,
    DateTimeOffset? LastSubscriptionMessageAt = null,
    IReadOnlyList<ProviderStreamDiagnostics>? Streams = null,
    long ParseFailures = 0,
    long OversizedMessages = 0)
{
    /// <summary>Decoded observations rejected by the provider validation profile. Counts each row once.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long DataQualityRejections { get; init; }
}
