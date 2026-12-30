using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Catalog;

namespace Meridian.Core.Config;

/// <summary>
/// Configuration for an individual data source (real-time or historical).
/// Allows users to configure multiple data sources with different providers and settings.
/// </summary>
public sealed record DataSourceConfig(
    // <summary>
    // Unique identifier for this data source configuration.
    // </summary>
    string Id,

    // <summary>
    // Display name for this data source.
    // </summary>
    string Name,

    // <summary>
    // The provider type for this data source.
    // </summary>
    DataSourceKind Provider = DataSourceKind.IB,

    // <summary>
    // Whether this data source is enabled for collection.
    // </summary>
    bool Enabled = true,

    // <summary>
    // Type of data: RealTime, Historical, or Both.
    // </summary>
    DataSourceType Type = DataSourceType.RealTime,

    // <summary>
    // Priority for data source selection (lower = higher priority).
    // Used when multiple sources provide the same data.
    // </summary>
    int Priority = 100,

    // <summary>
    // Alpaca-specific options (if Provider == Alpaca).
    // </summary>
    AlpacaOptions? Alpaca = null,

    // <summary>
    // Polygon-specific options (if Provider == Polygon).
    // </summary>
    PolygonOptions? Polygon = null,

    // <summary>
    // Interactive Brokers-specific options (if Provider == IB).
    // </summary>
    IBOptions? IB = null,

    // <summary>
    // Symbols to subscribe from this data source.
    // If null, uses the global symbol list.
    // </summary>
    string[]? Symbols = null,

    // <summary>
    // Description for this data source configuration.
    // </summary>
    string? Description = null,

    // <summary>
    // Tags for categorizing data sources.
    // </summary>
    string[]? Tags = null
);

/// <summary>
/// Type of data source.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DataSourceType>))]
public enum DataSourceType : byte
{
    /// <summary>
    /// Real-time streaming data (trades, quotes, market depth).
    /// </summary>
    RealTime = 0,

    /// <summary>
    /// Historical data (daily bars, minute bars, etc.).
    /// </summary>
    Historical = 1,

    /// <summary>
    /// Both real-time and historical data.
    /// </summary>
    Both = 2
}

/// <summary>
/// Polygon.io API configuration options.
/// </summary>
public sealed record PolygonOptions(
    // <summary>
    // Polygon API key.
    // </summary>
    string? ApiKey = null,

    // <summary>
    // Whether to use delayed data (15 minutes).
    // </summary>
    bool UseDelayed = false,

    // <summary>
    // Feed type: stocks, options, forex, crypto.
    // </summary>
    string Feed = "stocks",

    // <summary>
    // Subscribe to trades.
    // </summary>
    bool SubscribeTrades = true,

    // <summary>
    // Subscribe to quotes.
    // </summary>
    bool SubscribeQuotes = false,

    // <summary>
    // Subscribe to aggregates (per-minute bars).
    // </summary>
    bool SubscribeAggregates = false
);

/// <summary>
/// Interactive Brokers connection options.
/// </summary>
public sealed record IBOptions(
    // <summary>
    // TWS/Gateway host address.
    // </summary>
    string Host = "127.0.0.1",

    // <summary>
    // TWS/Gateway port (paper-safe default is 7497).
    // </summary>
    int Port = 7497,

    // <summary>
    // Base client ID. The brokerage connection uses it unchanged; the other
    // connections default to the next IDs (see IBClientIdOptions).
    // </summary>
    int ClientId = 1,

    // <summary>
    // Whether to use paper trading account.
    // </summary>
    bool UsePaperTrading = true,

    // <summary>
    // Subscribe to Level 2 market depth.
    // </summary>
    bool SubscribeDepth = true,

    // <summary>
    // Number of depth levels to request.
    // </summary>
    int DepthLevels = 10,

    // <summary>
    // Whether to request tick-by-tick data.
    // </summary>
    bool TickByTick = true,

    // <summary>
    // Optional client ID per connection role. Unset roles are derived from ClientId.
    // </summary>
    IBClientIdOptions? ClientIds = null
)
{
    /// <summary>
    /// Returns the client ID each IB connection uses. TWS/Gateway accepts one socket per client ID,
    /// so every role that can be connected at the same time needs its own.
    /// </summary>
    /// <remarks>
    /// Brokerage keeps <see cref="ClientId"/>: TWS returns open orders only to the client ID that
    /// placed them, so moving it would hide working orders from cancel and recovery.
    /// </remarks>
    public IBClientIdAssignments ResolveClientIds() => new(
        Brokerage: ClientIds?.Brokerage ?? ClientId,
        Data: ClientIds?.Data ?? unchecked(ClientId + 1),
        Backfill: ClientIds?.Backfill ?? unchecked(ClientId + 2),
        DataServices: ClientIds?.DataServices ?? unchecked(ClientId + 3));
}

/// <summary>
/// Optional Interactive Brokers client ID overrides, one per connection role.
/// </summary>
/// <param name="Brokerage">Order routing and account sync. Defaults to <see cref="IBOptions.ClientId"/>.</param>
/// <param name="Data">Streaming market data. Defaults to the base ID + 1.</param>
/// <param name="Backfill">Historical bars. Defaults to the base ID + 2.</param>
/// <param name="DataServices">On-demand reads such as contract details, scanners and news. Defaults to the base ID + 3.</param>
public sealed record IBClientIdOptions(
    int? Brokerage = null,
    int? Data = null,
    int? Backfill = null,
    int? DataServices = null);

/// <summary>
/// The client ID each Interactive Brokers connection role uses after defaults are applied.
/// </summary>
public sealed record IBClientIdAssignments(int Brokerage, int Data, int Backfill, int DataServices)
{
    /// <summary>Role names paired with their client IDs, in display order.</summary>
    public IReadOnlyList<KeyValuePair<string, int>> ByRole() =>
    [
        new(nameof(Brokerage), Brokerage),
        new(nameof(Data), Data),
        new(nameof(Backfill), Backfill),
        new(nameof(DataServices), DataServices)
    ];

    /// <summary>Describes each client ID shared by more than one role; empty when all are distinct.</summary>
    public IReadOnlyList<string> DescribeConflicts() => ByRole()
        .GroupBy(static role => role.Value)
        .Where(static group => group.Count() > 1)
        .Select(static group => $"{string.Join(" and ", group.Select(static role => role.Key))} share client ID {group.Key}")
        .ToArray();

    /// <inheritdoc/>
    public override string ToString()
        => string.Join(", ", ByRole().Select(static role => $"{role.Key}={role.Value}"));
}

/// <summary>
/// Interactive Brokers Client Portal HTTP configuration.
/// Kept separate from the socket/TWS connection used for market data, historical data, and order routing.
/// </summary>
public sealed record IBClientPortalOptions(
    // <summary>
    // Whether Client Portal integration is enabled for portfolio/account HTTP endpoints.
    // </summary>
    bool Enabled = false,

    // <summary>
    // Base URL for the IB Client Portal API.
    // </summary>
    string BaseUrl = ApiEndpointDefaults.IbClientPortalBaseUrl,

    // <summary>
    // Whether Meridian should allow the self-signed certificate typically used by local Client
    // Portal sessions. Self-signed certificates are only ever tolerated for loopback hosts
    // (localhost/127.0.0.1/::1); a non-loopback gateway must present a valid certificate.
    // </summary>
    bool AllowSelfSignedCertificates = true
)
{
    /// <summary>Explicit host assignment for read-only sync through the trusted local gateway.</summary>
    public ProviderRuntimeCredentialBinding? AccountSyncBinding { get; init; }
}

/// <summary>
/// Collection of data source configurations.
/// </summary>
public sealed record DataSourcesConfig(
    // <summary>
    // List of configured data sources.
    // </summary>
    DataSourceConfig[]? Sources = null,

    // <summary>
    // Default data source ID for real-time data.
    // </summary>
    string? DefaultRealTimeSourceId = null,

    // <summary>
    // Default data source ID for historical data.
    // </summary>
    string? DefaultHistoricalSourceId = null,

    // <summary>
    // Whether to enable automatic failover between sources.
    // </summary>
    bool EnableFailover = true,

    // <summary>
    // Timeout in seconds before failover to next source.
    // </summary>
    int FailoverTimeoutSeconds = 30,

    // <summary>
    // Health check interval in seconds.
    // </summary>
    int HealthCheckIntervalSeconds = 10,

    // <summary>
    // Whether to automatically recover to primary when it becomes healthy.
    // </summary>
    bool AutoRecover = true,

    // <summary>
    // Configured failover rules.
    // </summary>
    FailoverRuleConfig[]? FailoverRules = null,

    // <summary>
    // Symbol mappings configuration.
    // </summary>
    SymbolMappingsConfig? SymbolMappings = null,

    // Server-owned history of relaxed rule thresholds, persisted atomically with the rule.
    FailoverRuleThresholdAudit[]? FailoverRuleAudit = null
)
{
    /// <summary>
    /// Attempts to restore a lost streaming connection before the provider stops for good. Absent or -1
    /// means no limit, 0 never reconnects. Applies to every streaming provider; restart required.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxReconnectAttempts { get; init; }
}

/// <summary>Immutable operator evidence for a failover validation-threshold relaxation.</summary>
public sealed record FailoverRuleThresholdAudit(
    string RuleId, string Actor, string Reason, DateTimeOffset ChangedAtUtc,
    double PreviousDataQualityThreshold, double DataQualityThreshold,
    double PreviousMaxLatencyMs, double MaxLatencyMs,
    int PreviousFailoverThreshold, int FailoverThreshold,
    int PreviousRecoveryThreshold, int RecoveryThreshold,
    string Operation = "ThresholdRelaxation",
    string? PrimaryProviderId = null,
    string[]? BackupProviderIds = null);

/// <summary>
/// Configuration for a failover rule.
/// </summary>
public sealed record FailoverRuleConfig(
    // <summary>
    // Unique identifier for this rule.
    // </summary>
    string Id,

    // <summary>
    // The primary provider ID.
    // </summary>
    string PrimaryProviderId,

    // <summary>
    // Ordered list of backup provider IDs.
    // </summary>
    string[] BackupProviderIds,

    // <summary>
    // Number of consecutive failures before triggering failover.
    // </summary>
    int FailoverThreshold = 3,

    // <summary>
    // Number of consecutive successes required for recovery.
    // </summary>
    int RecoveryThreshold = 5,

    // <summary>
    // Minimum data quality score (0-100). 0 = disabled.
    // </summary>
    double DataQualityThreshold = 0,

    // <summary>
    // Maximum acceptable latency in ms. 0 = disabled.
    // </summary>
    double MaxLatencyMs = 0
);

/// <summary>
/// Configuration for symbol mappings.
/// </summary>
public sealed record SymbolMappingsConfig(
    // <summary>
    // Path to persist symbol mappings.
    // </summary>
    string? PersistencePath = null,

    // <summary>
    // List of symbol mappings.
    // </summary>
    SymbolMappingConfig[]? Mappings = null,

    // <summary>
    // Migration mode for the shared canonical symbol registry. Compare returns the legacy
    // result while reporting disagreements; legacy inputs remain available for rollback.
    // </summary>
    SymbolResolutionMode ResolutionMode = SymbolResolutionMode.Compare,

    // <summary>
    // Emit structured disagreement diagnostics while running in comparison mode.
    // </summary>
    bool ReportMismatches = true,

    // Provider-scoped rollout overrides. Applied when the host reconstructs its resolver.
    IReadOnlyDictionary<string, SymbolResolutionMode>? ProviderResolutionModes = null
);

/// <summary>
/// Configuration for a single symbol mapping.
/// </summary>
public sealed record SymbolMappingConfig(
    // <summary>
    // The canonical (normalized) symbol used internally.
    // </summary>
    string CanonicalSymbol,

    // <summary>
    // Symbol used by Interactive Brokers.
    // </summary>
    string? IbSymbol = null,

    // <summary>
    // Symbol used by Alpaca.
    // </summary>
    string? AlpacaSymbol = null,

    // <summary>
    // Symbol used by Polygon.
    // </summary>
    string? PolygonSymbol = null,

    // <summary>
    // Symbol used by Yahoo Finance.
    // </summary>
    string? YahooSymbol = null,

    // <summary>
    // Security name.
    // </summary>
    string? Name = null,

    // <summary>
    // Optional FIGI identifier.
    // </summary>
    string? Figi = null
);
