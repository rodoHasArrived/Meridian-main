using System.Text.Json.Serialization;
using Meridian.Contracts.Catalog;

namespace Meridian.Core.Config;

/// <summary>
/// Configuration for historical backfill operations.
/// </summary>
/// <param name="Enabled">When true, the collector will run a backfill instead of live collection.</param>
/// <param name="Provider">Primary historical data provider (e.g. "stooq", "yahoo", "nasdaq", "composite").</param>
/// <param name="Symbols">Symbols to backfill; defaults to configured live symbols.</param>
/// <param name="From">Optional inclusive start date (UTC).</param>
/// <param name="To">Optional inclusive end date (UTC).</param>
/// <param name="Granularity">Data granularity: "daily", "hourly", "minute1", "minute5", etc.</param>
/// <param name="EnableFallback">When true and using composite provider, automatically try alternative providers on failure.</param>
/// <param name="PreferAdjustedPrices">Prefer providers that return adjusted prices (for splits/dividends).</param>
/// <param name="EnableSymbolResolution">Use OpenFIGI to normalize symbols across providers.</param>
/// <param name="ProviderPriority">Deprecated. Accepted when reading existing files. Routing uses the priority on each provider.</param>
/// <param name="EnableRateLimitRotation">Automatically rotate to next provider when approaching rate limits.</param>
/// <param name="RateLimitRotationThreshold">Usage threshold (0.0-1.0) at which to start rotating providers.</param>
/// <param name="SkipExistingData">Check existing archives and skip dates that already have data.</param>
/// <param name="FillGapsOnly">Only fill detected gaps in existing data (vs. full backfill).</param>
/// <param name="Jobs">Job management configuration.</param>
/// <param name="Providers">Configuration for individual data providers.</param>
/// <param name="OperationalBudgets">Provider administrator policies keyed by historical provider ID.</param>
/// <param name="DeclarativeConnectors">
/// Configuration-only historical providers: each entry is a provider instance backed by a
/// declarative connector definition file. See docs/development/declarative-connectors.md.
/// </param>
/// <param name="PricingPlans">
/// Operator-declared commercial pricing plans keyed by historical provider ID. Used only to model
/// acquisition cost in previews and receipts; never to purchase, change, or enforce a subscription.
/// </param>
/// <param name="EnableCrossValidation">
/// Compares fresh daily composite results with another provider of the same evidence type under
/// <c>CrossProviderTolerancePolicy</c> and records the outcome on the run's provenance receipt.
/// Off by default. When eligible, it adds one comparison request per symbol.
/// </param>
public sealed record BackfillConfig(
    bool Enabled = false,
    string Provider = "composite",
    string[]? Symbols = null,
    DateOnly? From = null,
    DateOnly? To = null,
    string Granularity = "daily",
    bool EnableFallback = true,
    bool PreferAdjustedPrices = true,
    bool EnableSymbolResolution = true,
    string[]? ProviderPriority = null,
    bool EnableRateLimitRotation = true,
    double RateLimitRotationThreshold = 0.8,
    bool SkipExistingData = true,
    bool FillGapsOnly = true,
    BackfillJobsConfig? Jobs = null,
    BackfillProvidersConfig? Providers = null,
    SymbolResolutionMode SymbolResolutionMode = SymbolResolutionMode.Compare,
    AutoGapRemediationConfig? AutoRemediation = null,
    IReadOnlyDictionary<string, ProviderValidationProfile>? ValidationProfiles = null,
    ProviderValidationProfileAudit[]? ValidationProfileAudit = null,
    Dictionary<string, BackfillOperationalBudgetConfig>? OperationalBudgets = null,
    DeclarativeConnectorInstanceConfig[]? DeclarativeConnectors = null,
    HistoricalSourceDeclarationConfig[]? SourceDeclarations = null,
    Dictionary<string, ProviderPricingPlanConfig[]>? PricingPlans = null,
    bool EnableCrossValidation = false
);

/// <summary>
/// Operator declaration for a compiled (built-in) historical provider: what the organization's
/// licence covers and, when known, the currency its prices are in. Source resolution uses it for
/// requests that require a use or currency. It grants no technical capability.
/// </summary>
/// <param name="ProviderId">Provider name as used by backfill (for example <c>tiingo</c>).</param>
/// <param name="PermittedUses">
/// <c>research</c>, <c>backtest</c>, <c>display</c>, <c>redistribution</c>, <c>valuation</c>. When
/// omitted, internal use only (research, backtest, display) is assumed.
/// </param>
/// <param name="Currency">ISO 4217 currency of the provider's prices for the instruments requested from it, when known.</param>
public sealed record HistoricalSourceDeclarationConfig(
    string ProviderId,
    string[]? PermittedUses = null,
    string? Currency = null);

/// <summary>Shared historical backfill policy managed in the host configuration.</summary>
/// <param name="EnforceDailyAllowance">
/// When true, a workstation submission is refused if its estimate exceeds the provider's daily
/// backfill allowance left after outstanding jobs for the same day. When false (the default),
/// over-allowance jobs are queued and paced by the shared rate limiter.
/// </param>
public sealed record BackfillOperationalBudgetConfig(
    int ReserveHeadroomPercent = 0,
    int? MaxConcurrentRequests = null,
    string[]? ApprovedEquivalentProviders = null,
    bool EnforceDailyAllowance = false);

/// <summary>
/// One operator-declared revision of a provider account's commercial terms. Every monetary field is in
/// <paramref name="Currency"/>; no conversion is applied. A null allowance, usage, or overage price
/// means "not known", never zero, and the modeled cost reports the gap instead of hiding it.
/// </summary>
/// <param name="PlanName">Operator label for the plan, for example the vendor tier name.</param>
/// <param name="Currency">ISO 4217 currency code of every monetary amount in this plan.</param>
/// <param name="BillingPeriod"><c>monthly</c> (UTC calendar month), <c>daily</c> (UTC day), or <c>annual</c> (UTC calendar year).</param>
/// <param name="UsageUnit"><c>requests</c> or <c>credits</c>: the unit in which the allowance and overage are metered.</param>
/// <param name="FixedFeePerPeriod">Recurring subscription fee. Never counted as the marginal cost of an acquisition.</param>
/// <param name="IncludedUnitsPerPeriod">Units included in the fixed fee; null when unknown, 0 when none are included.</param>
/// <param name="OverageUnitPrice">Price of each unit beyond the allowance; null when unknown.</param>
/// <param name="OverageAllowed">False when the plan refuses usage beyond the allowance instead of billing it.</param>
/// <param name="UnitsPerHistoricalRequest">Units consumed by one historical request (credits per call). Default 1.</param>
/// <param name="UnitsUsedThisPeriod">Operator-entered usage already consumed in the current period, if known.</param>
/// <param name="UsageAsOf">When <paramref name="UnitsUsedThisPeriod"/> was read. Usage read in an earlier period is ignored.</param>
/// <param name="Verification"><c>verified</c>, <c>user-configured</c>, <c>vendor-documented</c>, <c>estimated</c>, or <c>unverified</c>.</param>
/// <param name="SourceUrl">Where the terms came from, for example a vendor pricing page or contract reference.</param>
/// <param name="EffectiveFrom">First UTC date on which these terms apply (inclusive).</param>
/// <param name="EffectiveTo">Last UTC date on which these terms apply (inclusive).</param>
public sealed record ProviderPricingPlanConfig(
    string PlanName,
    string Currency = "USD",
    string BillingPeriod = "monthly",
    string UsageUnit = "requests",
    decimal? FixedFeePerPeriod = null,
    long? IncludedUnitsPerPeriod = null,
    decimal? OverageUnitPrice = null,
    bool OverageAllowed = true,
    int UnitsPerHistoricalRequest = 1,
    long? UnitsUsedThisPeriod = null,
    DateTimeOffset? UsageAsOf = null,
    string Verification = "user-configured",
    string? SourceUrl = null,
    DateOnly? EffectiveFrom = null,
    DateOnly? EffectiveTo = null);

/// <summary>
/// Host configuration for automatic, quality-triggered backfill remediation. Primitive time
/// units keep JSON and environment configuration portable; Application composition maps this
/// value into the typed remediation policy exposed through the Options pattern.
/// </summary>
public sealed record AutoGapRemediationConfig(
    int MinimumGapDurationSeconds = 120,
    int MinimumGapSize = 1,
    int SymbolCooldownSeconds = 300,
    int ProviderCooldownSeconds = 60,
    int MaxConcurrentRemediations = 2,
    string DefaultProvider = "stooq",
    bool Enabled = false);

/// <summary>
/// Configuration for backfill job management.
/// </summary>
/// <param name="PersistJobs">Persist job state to disk for resume after restart.</param>
/// <param name="JobsDirectory">Directory for job state files (relative to DataRoot).</param>
/// <param name="MaxConcurrentRequests">Maximum concurrent requests across all providers.</param>
/// <param name="MaxConcurrentPerProvider">Maximum concurrent requests per provider.</param>
/// <param name="MaxRetries">Maximum retries for failed requests.</param>
/// <param name="RetryDelaySeconds">Delay between retries in seconds.</param>
/// <param name="BatchSizeDays">Maximum days per request batch.</param>
/// <param name="AutoPauseOnRateLimit">Automatically pause job when all providers are rate-limited.</param>
/// <param name="AutoResumeAfterRateLimit">Automatically resume after rate limit window expires.</param>
/// <param name="MaxRateLimitWaitMinutes">Maximum minutes to wait for rate limit before pausing.</param>
/// <param name="Scheduling">Scheduled backfill configuration.</param>
/// <param name="WorkerErrorRetryDelayMs">Delay before the worker loop resumes polling after an unexpected error.</param>
public sealed record BackfillJobsConfig(
    bool PersistJobs = true,
    string JobsDirectory = "_backfill_jobs",
    int MaxConcurrentRequests = 3,
    int MaxConcurrentPerProvider = 2,
    int MaxRetries = 3,
    int RetryDelaySeconds = 5,
    int BatchSizeDays = 365,
    bool AutoPauseOnRateLimit = true,
    bool AutoResumeAfterRateLimit = true,
    int MaxRateLimitWaitMinutes = 5,
    ScheduledBackfillConfig? Scheduling = null,
    int WorkerErrorRetryDelayMs = 1000
);

/// <summary>
/// Configuration for scheduled backfill operations.
/// </summary>
/// <param name="Enabled">Enable scheduled backfill service.</param>
/// <param name="ScheduleCheckIntervalSeconds">How often to check for due schedules (seconds).</param>
/// <param name="MaxExecutionDurationHours">Maximum duration for a single execution (hours).</param>
/// <param name="CatchUpMissedSchedules">Catch up missed schedules on startup.</param>
/// <param name="CatchUpWindowHours">How far back to look for missed schedules (hours).</param>
/// <param name="MaxConcurrentExecutions">Maximum concurrent scheduled executions.</param>
/// <param name="PauseDuringMarketHours">Pause executions during market hours.</param>
/// <param name="DefaultSchedules">Default schedules to create on first startup.</param>
public sealed record ScheduledBackfillConfig(
    bool Enabled = false,
    int ScheduleCheckIntervalSeconds = 60,
    int MaxExecutionDurationHours = 6,
    bool CatchUpMissedSchedules = true,
    int CatchUpWindowHours = 24,
    int MaxConcurrentExecutions = 1,
    bool PauseDuringMarketHours = false,
    DefaultScheduleConfig[]? DefaultSchedules = null
);

/// <summary>
/// Configuration for a default schedule to create on startup.
/// </summary>
/// <param name="Name">Schedule name.</param>
/// <param name="Preset">Preset to use: "daily", "weekly", "eod", "monthly".</param>
/// <param name="CronExpression">Custom cron expression (overrides preset).</param>
/// <param name="Symbols">Symbols to backfill (empty = use default symbols).</param>
/// <param name="LookbackDays">Number of days to look back for gaps.</param>
/// <param name="Enabled">Whether the schedule is enabled.</param>
public sealed record DefaultScheduleConfig(
    string Name,
    string? Preset = null,
    string? CronExpression = null,
    string[]? Symbols = null,
    int LookbackDays = 30,
    bool Enabled = true
);

/// <summary>
/// Configuration for individual backfill data providers.
/// </summary>
public sealed record BackfillProvidersConfig(
    AlpacaBackfillConfig? Alpaca = null,
    YahooFinanceConfig? Yahoo = null,
    NasdaqDataLinkConfig? Nasdaq = null,
    StooqConfig? Stooq = null,
    OpenFigiConfig? OpenFigi = null,
    TiingoConfig? Tiingo = null,
    PolygonConfig? Polygon = null,
    AlphaVantageConfig? AlphaVantage = null,
    FinnhubConfig? Finnhub = null,
    FredConfig? Fred = null,
    SyntheticMarketDataConfig? Synthetic = null,
    RobinhoodConfig? Robinhood = null,
    TwelveDataConfig? TwelveData = null
);

/// <summary>
/// Yahoo Finance provider configuration.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerHour">Maximum requests per hour.</param>
public sealed record YahooFinanceConfig(
    bool Enabled = true,
    int Priority = BackfillProviderCatalog.YahooPriority,
    int RateLimitPerHour = BackfillProviderCatalog.YahooPerHour,
    string TierId = "free"
);

/// <summary>
/// Nasdaq Data Link (Quandl) provider configuration.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="ApiKey">API key for higher rate limits (optional).</param>
/// <param name="Database">Database to query (e.g., "WIKI", "EOD").</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
public sealed record NasdaqDataLinkConfig(
    bool Enabled = true,
    string? ApiKey = null,
    string Database = "WIKI",
    int Priority = BackfillProviderCatalog.NasdaqPriority
);

/// <summary>
/// Stooq provider configuration.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="DefaultMarket">Default market suffix (e.g., "us" for US equities).</param>
public sealed record StooqConfig(
    bool Enabled = true,
    int Priority = BackfillProviderCatalog.StooqPriority,
    string DefaultMarket = "us"
);

/// <summary>
/// OpenFIGI symbol resolver configuration.
/// </summary>
/// <param name="Enabled">Enable symbol resolution via OpenFIGI.</param>
/// <param name="ApiKey">Optional API key for higher rate limits.</param>
/// <param name="CacheResults">Cache resolution results in memory.</param>
public sealed record OpenFigiConfig(
    bool Enabled = true,
    string? ApiKey = null,
    bool CacheResults = true,
    string TierId = "free",
    int? RateLimitPerMinute = null
);

/// <summary>
/// Alpaca Markets historical data provider configuration.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="KeyId">API Key ID (falls back to ALPACA_KEY_ID env var).</param>
/// <param name="SecretKey">API Secret Key (falls back to ALPACA_SECRET_KEY env var).</param>
/// <param name="Feed">Explicit v2 historical feed (iex, sip, boats or otc). An omitted feed inherits the stock selection.</param>
/// <param name="Adjustment">Price adjustment: "raw", "split", "dividend", or "all".</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerMinute">Maximum requests per minute.</param>
public sealed record AlpacaBackfillConfig(
    bool Enabled = true,
    string? KeyId = null,
    string? SecretKey = null,
    string? Feed = null,
    string Adjustment = "all",
    int Priority = BackfillProviderCatalog.AlpacaPriority,
    int RateLimitPerMinute = BackfillProviderCatalog.AlpacaPerMinute,
    string TierId = "free"
)
{
    /// <summary>Range reads accept a different set of sources from latest stock data and streaming.</summary>
    public static bool SupportsRange(string? feed) => feed?.ToLowerInvariant() is "iex" or "sip" or "boats" or "otc";

    /// <summary>
    /// Preserve the module override for feeds common to history and streaming.
    /// An explicit backfill configuration can supply a separate historical source for
    /// delayed SIP or derived overnight streams. Without one, retain the unsupported
    /// name so acquisition fails closed instead of substituting a different feed.
    /// </summary>
    public static string ResolveFeed(string? moduleFeed, string? backfillFeed, string? stockFeed)
    {
        if (!string.IsNullOrWhiteSpace(moduleFeed) &&
            (moduleFeed.ToLowerInvariant() is not ("delayed_sip" or "overnight") || string.IsNullOrWhiteSpace(backfillFeed)))
            return moduleFeed;
        if (!string.IsNullOrWhiteSpace(backfillFeed))
            return backfillFeed;
        return string.IsNullOrWhiteSpace(stockFeed) ? "iex" : stockFeed;
    }
}

/// <summary>
/// Tiingo provider configuration.
/// Best for: High-quality dividend-adjusted OHLCV with corporate actions.
/// Free tier: 1,000 requests/day, 50 requests/hour.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="ApiToken">API token (falls back to TIINGO_API_TOKEN env var).</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerHour">Maximum requests per hour.</param>
public sealed record TiingoConfig(
    bool Enabled = true,
    string? ApiToken = null,
    int Priority = BackfillProviderCatalog.TiingoPriority,
    int RateLimitPerHour = BackfillProviderCatalog.TiingoPerHour,
    string TierId = "free"
);

/// <summary>
/// Polygon.io provider configuration.
/// High-quality OHLCV aggregates with reference data.
/// Free tier: 5 API calls/minute, 2 years history.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="ApiKey">API key (falls back to POLYGON_API_KEY env var).</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerMinute">Maximum requests per minute.</param>
public sealed record PolygonConfig(
    bool Enabled = true,
    string? ApiKey = null,
    int Priority = BackfillProviderCatalog.PolygonPriority,
    int RateLimitPerMinute = BackfillProviderCatalog.PolygonPerMinute,
    string TierId = "free"
);

/// <summary>
/// Alpha Vantage provider configuration.
/// Unique capability: Intraday historical data (1, 5, 15, 30, 60 min intervals).
/// Free tier: 25 requests/day (severely limited), 5 calls/minute.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="ApiKey">API key (falls back to ALPHA_VANTAGE_API_KEY env var).</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerMinute">Maximum requests per minute.</param>
/// <param name="RateLimitPerDay">Deprecated compatibility field. Daily limits are configured in ProviderQuotas.AlphaVantage.</param>
public sealed record AlphaVantageConfig(
    bool Enabled = true,
    string? ApiKey = null,
    int Priority = BackfillProviderCatalog.AlphaVantagePriority,
    int RateLimitPerMinute = BackfillProviderCatalog.AlphaVantagePerMinute,
    int RateLimitPerDay = BackfillProviderCatalog.AlphaVantageFreeDailyRequests
)
{
    /// <summary>Declared vendor tier used to validate physical request pacing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TierId { get; init; }
}

/// <summary>
/// Finnhub provider configuration.
/// Generous free tier with company fundamentals, earnings, and news.
/// Free tier: 60 API calls/minute.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="ApiKey">API key (falls back to FINNHUB_API_KEY env var).</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerMinute">Maximum requests per minute.</param>
public sealed record FinnhubConfig(
    bool Enabled = true,
    string? ApiKey = null,
    int Priority = BackfillProviderCatalog.FinnhubPriority,
    int RateLimitPerMinute = BackfillProviderCatalog.FinnhubPerMinute,
    string TierId = "free"
);

/// <summary>
/// FRED (Federal Reserve Economic Data) provider configuration.
/// Maps economic time-series observations into synthetic daily bars for Meridian backfill workflows.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="ApiKey">API key (falls back to FRED_API_KEY env var).</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first).</param>
/// <param name="RateLimitPerMinute">Deprecated compatibility field. The adapter owns its request pacing.</param>
public sealed record FredConfig(
    bool Enabled = true,
    string? ApiKey = null,
    int Priority = 28,
    int RateLimitPerMinute = 120
);

/// <summary>
/// Robinhood historical data provider configuration.
/// Uses the unofficial Robinhood API; requires a personal access token.
/// No official public API exists — set ROBINHOOD_ACCESS_TOKEN via environment variable.
/// </summary>
/// <param name="Enabled">Enable this provider.</param>
/// <param name="Priority">Priority in fallback chain (lower = tried first). Defaults to 35.</param>
/// <param name="RateLimitPerHour">Maximum requests per hour. Defaults to 100 (conservative, undocumented limit).</param>
public sealed record RobinhoodConfig(
    bool Enabled = false,
    int Priority = 35,
    int RateLimitPerHour = 100
);

/// <summary>Twelve Data options; credentials are resolved separately from the provider settings UI.</summary>
public sealed record TwelveDataConfig(
    bool Enabled = true,
    int Priority = BackfillProviderCatalog.TwelveDataPriority,
    int RateLimitPerMinute = BackfillProviderCatalog.TwelveDataPerMinute,
    string TierId = "free"
);
