# Provider Management Architecture

**Version:** 3.9 (historical architecture description) | **Reviewed:** 2026-12-14

This document describes provider management concepts and earlier architecture patterns. **Source authority warning:** the dated implementation inventories, location shortcuts, pricing/quota examples, and provider capability tables below are historical illustrations, not a current readiness, runtime-registration, or entitlement certification. For current shared-contract coverage, consult the [provider capability matrix](../reference/provider-capability-matrix.md), the [source-owned adapter readiness registry](../source/data/adapter-readiness.yml), and the [generated readiness matrix](../source/generated/adapter-readiness-matrix.md). For actual activation verify [`ProviderCapabilityDescriptorCatalog`](../../src/Meridian.Infrastructure/Adapters/Core/ProviderCapabilityDescriptorCatalog.cs), registration/factories, configuration, credentials, and hosted evidence. Distinguish the ProviderSdk compatibility `IDataSource`/`DataSourceRegistry` lane from the shared adapter-contract catalog; neither one implies production acceptance.

See also:

- [ADR-001: Provider Abstraction](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr/001-provider-abstraction.md)
- [ADR-004: Async Streaming Patterns](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr/004-async-streaming-patterns.md)
- [ADR-005: Attribute-Based Discovery](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/adr/005-attribute-based-discovery.md)
- [Provider Implementation Guide](../development/provider-implementation.md)
- [Provider Capability Matrix](../reference/provider-capability-matrix.md)
- [Provider Backfill Operations](../operators/provider-backfill-operations.md)

---

## Overview

The provider stack is built on two complementary contract systems:

1. **`IProviderMetadata`** — Unified metadata interface shared by all provider types (streaming, historical, symbol search). Provides identity, priority, capability flags, and UI metadata.
2. **`IDataSource`** — Unified base interface for data sources with lifecycle management (`InitializeAsync`, `ValidateCredentialsAsync`, `TestConnectivityAsync`), health tracking, and rate-limit state.

At runtime, provider registration and routing are handled by `DataSourceRegistry`, while resilience is managed by `StreamingFailoverService` (streaming), `CompositeHistoricalDataProvider` (historical), and monitoring services (`ConnectionHealthMonitor`, `ProviderDegradationScorer`, `ProviderLatencyService`).

---

## Layered Architecture

```text
UI / API Layer
└── ProviderManagementService / Endpoint handlers
    └── Monitoring Layer
        ├── ConnectionHealthMonitor (heartbeat, reconnect, latency)
        ├── ProviderDegradationScorer (composite health scoring)
        └── ProviderLatencyService (percentile histograms)
            └── Runtime Layer
                ├── StreamingFailoverService + FailoverAwareMarketDataClient
                ├── CompositeHistoricalDataProvider (priority chain + rate-limit rotation)
                └── ProviderRateLimitTracker + RateLimiter
                    └── Discovery & Registration
                        ├── DataSourceRegistry (assembly scanning)
                        ├── [DataSource] attribute (ADR-005)
                        └── IProviderModule (DI registration)
                            └── Concrete Providers
                                ├── Streaming: Alpaca, Polygon, IB, NYSE, Synthetic
                                │   (base: WebSocketProviderBase)
                                ├── Historical: Alpaca, Polygon, Tiingo, Yahoo, Stooq,
                                │              Finnhub, AlphaVantage, NasdaqDataLink,
                                │              IB
                                │   (base: BaseHistoricalDataProvider)
                                └── Symbol Search: Alpaca, AlphaVantage,
                                                   Finnhub, Polygon, Tiingo,
                                                   TwelveData, EDGAR (OpenFIGI uses a separate identifier resolver)
                                    (base: BaseSymbolSearchProvider)
```

---

## Core Contracts

### IProviderMetadata

**Location:** `src/Meridian.ProviderSdk/IProviderMetadata.cs`

Unified metadata interface implemented by all three provider categories. Enables consistent discovery, routing, and UI presentation without provider-specific code paths.

| Property | Type | Purpose |
|----------|------|---------|
| `ProviderId` | `string` | Unique identifier (e.g., `"alpaca"`, `"polygon"`) |
| `ProviderDisplayName` | `string` | Human-readable name |
| `ProviderDescription` | `string` | Capability description |
| `ProviderPriority` | `int` | Routing priority (lower = preferred) |
| `ProviderCapabilities` | `ProviderCapabilities` | Unified capability record |
| `RequiresCredentials` | `bool` | Derived from credential fields |
| `ProviderCredentialFields` | `ProviderCredentialField[]` | Credential requirements for UI form generation |
| `ProviderNotes` | `string[]` | Informational notes |
| `ProviderWarnings` | `string[]` | Limitation warnings |
| `SupportedDataTypes` | `string[]` | Auto-derived from capabilities |

### ProviderCapabilities

**Location:** `src/Meridian.ProviderSdk/IProviderMetadata.cs`

Strongly-typed record that consolidates capabilities across all provider types. Replaces the previous bit-flag enum style with boolean properties and optional metadata.

**Capability groups:**

- **Provider type:** `SupportsStreaming`, `SupportsBackfill`, `SupportsSymbolSearch`
- **Streaming:** `SupportsRealtimeTrades`, `SupportsRealtimeQuotes`, `SupportsMarketDepth`, `MaxDepthLevels`, `MaxSymbolsPerSubscription`
- **Backfill:** `SupportsAdjustedPrices`, `SupportsIntraday`, `SupportsDividends`, `SupportsSplits`, `SupportsHistoricalQuotes`, `SupportsHistoricalTrades`, `SupportsHistoricalAuctions`, `MinBarResolution`, `SupportedBarIntervals`
- **Symbol search:** `SupportsAssetTypeFilter`, `SupportsExchangeFilter`, `SupportedAssetTypes`, `SupportedExchanges`
- **Market coverage:** `SupportedMarkets`
- **Rate limiting:** `MaxRequestsPerWindow`, `RateLimitWindow`, `MinRequestDelay`

**Factory methods:** `Streaming(...)`, `BackfillBarsOnly`, `BackfillFullFeatured`, `SymbolSearch`, `SymbolSearchFilterable(...)`, `Hybrid(...)`, `FromHistoricalCapabilities(...)`

### IDataSource

**Location:** `src/Meridian.ProviderSdk/IDataSource.cs`

Unified base interface for all data sources with lifecycle and health support.

```csharp
public interface IDataSource : IAsyncDisposable
{
    // Identity
    string Id { get; }
    string DisplayName { get; }
    string Description { get; }

    // Classification
    DataSourceType Type { get; }        // Realtime | Historical | Hybrid
    DataSourceCategory Category { get; } // Exchange | Broker | Aggregator | Free | Premium
    int Priority { get; }

    // Capabilities
    DataSourceCapabilities Capabilities { get; }  // Bitwise flags (35+ capabilities)
    DataSourceCapabilityInfo CapabilityInfo { get; }
    IReadOnlySet<string> SupportedMarkets { get; }
    IReadOnlySet<AssetClass> SupportedAssetClasses { get; }

    // Operational State
    DataSourceHealth Health { get; }
    DataSourceStatus Status { get; }
    RateLimitState RateLimitState { get; }
    IObservable<DataSourceHealthChanged> HealthChanges { get; }

    // Lifecycle
    Task InitializeAsync(CancellationToken ct = default);
    Task<bool> ValidateCredentialsAsync(CancellationToken ct = default);
    Task<bool> TestConnectivityAsync(CancellationToken ct = default);
}
```

**`DataSourceCapabilities`** provides fine-grained bitwise flags organized in groups:

| Group | Bits | Examples |
|-------|------|---------|
| Real-time (0-9) | Trades, Quotes, Depth L1/L2/L3, Aggregate bars | `RealtimeTrades`, `RealtimeDepthL2` |
| Historical (10-19) | Daily bars, Intraday, Ticks, Adjusted, Dividends, Splits, Earnings | `HistoricalIntradayBars`, `HistoricalDividends` |
| Operational (20-29) | Backfill, Streaming, Polling, WebSocket, Batch, Symbol search | `SupportsWebSocket`, `SupportsBatchRequests` |
| Quality (30-39) | Exchange timestamps, Sequence numbers, Trade conditions, Participant IDs | `ExchangeTimestamps`, `ConsolidatedTape` |

### Provider-Category Interfaces

| Interface | Location | Extends | Purpose |
|-----------|----------|---------|---------|
| `IMarketDataClient` | `ProviderSdk/IMarketDataClient.cs` | `IProviderMetadata`, `IAsyncDisposable` | Streaming: `ConnectAsync`, `DisconnectAsync`, `SubscribeMarketDepth`, `SubscribeTrades` |
| `IHistoricalDataProvider` | `Infrastructure/Adapters/Core/IHistoricalDataProvider.cs` | `IProviderMetadata`, `IDisposable` | Backfill: `GetDailyBarsAsync`, `GetHistoricalQuotesAsync`, `GetHistoricalTradesAsync`, `GetHistoricalAuctionsAsync` |
| `IRealtimeDataSource` | `ProviderSdk/IRealtimeDataSource.cs` | `IDataSource` | Real-time with `IObservable<T>` streams for trades, quotes, depth |
| `IHistoricalDataSource` | `ProviderSdk/IHistoricalDataSource.cs` | `IDataSource` | Historical bars, intraday bars, dividends, splits |
| `ISymbolSearchProvider` | `Infrastructure/Adapters/Core/ISymbolSearchProvider.cs` | `IProviderMetadata` | Symbol lookup: `SearchAsync`, `GetDetailsAsync` |
| `IFilterableSymbolSearchProvider` | `Infrastructure/Adapters/Core/ISymbolSearchProvider.cs` | `ISymbolSearchProvider` | Adds asset type and exchange filtering |

---

## Discovery & Registration

### Attribute-based discovery (ADR-005)

The `[DataSource]` attribute marks classes for automatic discovery:

```csharp
[DataSource("alpaca", "Alpaca Markets", DataSourceType.Hybrid, DataSourceCategory.Broker, Priority = 10)]
public sealed class AlpacaDataSource : IRealtimeDataSource, IHistoricalDataSource
{
    // ...
}
```

The attribute captures: `Id`, `DisplayName`, `Type`, `Category`, `Priority`, `EnabledByDefault`, `Description`, and `ConfigSection`.

### DataSourceRegistry

**Location:** `src/Meridian.ProviderSdk/DataSourceRegistry.cs`

Central registry responsible for:

1. **Assembly scanning** — `DiscoverFromAssemblies(params Assembly[])` finds all types decorated with `[DataSource]` that implement `IDataSource`.
2. **DI registration** — `RegisterServices(IServiceCollection)` registers discovered types as singletons (both concrete type and `IDataSource`).
3. **Module registration** — `RegisterModules(IServiceCollection, params Assembly[])` discovers and executes `IProviderModule` implementations for custom registration logic.
4. **Metadata** — Exposes `Sources` as `IReadOnlyList<DataSourceMetadata>` for UI catalog generation.

### IProviderModule

**Location:** `src/Meridian.ProviderSdk/IProviderModule.cs`

Providers that require custom DI registration (e.g., `HttpClient` configuration, options binding) implement `IProviderModule`:

```csharp
public interface IProviderModule
{
    void Register(IServiceCollection services, DataSourceRegistry registry);
}
```

---

## Streaming Provider Implementations

| Provider | Class | Location | Trades | Quotes | Depth | Transport |
|----------|-------|----------|--------|--------|-------|-----------|
| Alpaca | `AlpacaMarketDataClient` | `Alpaca/` | Yes | Yes | No | WebSocket |
| Polygon | `PolygonMarketDataClient` | `Polygon/` | Yes | Yes | No (BBO quotes only) | WebSocket |
| Interactive Brokers | `IBMarketDataClient` | `InteractiveBrokers/` | Yes | Yes | Yes | TWS/Gateway |
| NYSE | `NyseMarketDataClient` (shared streaming client, `nyse-streaming`); `NYSEDataSource` is the separate ProviderSdk compatibility source | `NYSE/` | Yes | Yes | L1/L2 | Hybrid (streaming + historical) |
| StockSharp | _not implemented_ | _no such directory_ | — | — | — | Deferred/unwired; see `docs/reference/provider-integration-status.md` |
| IB Simulation | `IBSimulationClient` | `InteractiveBrokers/` | N/A | N/A | N/A | Testing only |
| Failover | `FailoverAwareMarketDataClient` | `Failover/` | Delegated | Delegated | Delegated | Composite wrapper |
| NoOp | `NoOpMarketDataClient` | `src/Meridian.Infrastructure/` (outside `Adapters/`) | N/A | N/A | N/A | Placeholder |

Unless stated otherwise, locations are relative to `src/Meridian.Infrastructure/Adapters/`; there is no
`Streaming/` subfolder. Corrected against source on 2026-12-08.

---

## Historical Provider Implementations

| Provider | Class | Free Tier | Rate Limits | Key Capabilities |
|----------|-------|-----------|-------------|------------------|
| Alpaca | `AlpacaHistoricalDataProvider` | With account | 200/min | Bars, trades, quotes, auctions, intraday |
| Polygon | `PolygonHistoricalDataProvider` | Limited | Varies | Bars, trades, quotes, aggregates |
| Tiingo | `TiingoHistoricalDataProvider`, `TiingoSymbolSearchProvider`, `TiingoCorporateActionProvider` | Yes | 50/hour | Daily bars, adjusted prices, utilities symbol search, adjusted-EOD dividend/split extraction |
| Yahoo Finance | `YahooFinanceHistoricalDataProvider` | Yes | Unofficial | Daily bars |
| Stooq | `StooqHistoricalDataProvider` | Yes | Low | Daily bars |
| Finnhub | `FinnhubHistoricalDataProvider` | Yes | 60/min | Daily and intraday bars |
| FRED | `FredHistoricalDataProvider`, `FredSymbolSearchProvider` | Yes | 120/min | Economic series observations mapped to synthetic daily bars, credential-gated series search |
| Alpha Vantage | `AlphaVantageHistoricalDataProvider`, `AlphaVantageSymbolSearchProvider`, `AlphaVantageCorporateActionProvider` | Yes | 5/min | Daily bars, intraday bars, keyword symbol search, adjusted-daily dividend/split extraction |
| Twelve Data | `TwelveDataHistoricalDataProvider`, `TwelveDataSymbolSearchProvider`, `TwelveDataCorporateActionProvider` | Yes | 8/min | Daily bars, credential-gated `/symbol_search` discovery, paid-plan `/dividends` and `/splits` corporate actions |
| Nasdaq Data Link | `NasdaqDataLinkHistoricalDataProvider`, `NasdaqDataLinkSymbolSearchProvider`, `NasdaqDataLinkCorporateActionProvider` | Limited | Varies | Time-series datasets, credential-gated dataset-code search, adjusted dataset dividend/split extraction |
| Interactive Brokers | `IBHistoricalDataProvider` | With account | IB pacing | All types |
| StockSharp | _not implemented_ | — | — | Deferred/unwired; see `docs/reference/provider-integration-status.md` |

All located under `src/Meridian.Infrastructure/Adapters/`.

---

## Symbol Search Provider Implementations

| Provider | Class | Filterable | Exchanges | Rate Limit |
|----------|-------|------------|-----------|------------|
| Alpaca | `AlpacaSymbolSearchProvider` | Yes | US, Crypto | 200/min |
| Alpha Vantage | `AlphaVantageSymbolSearchProvider` | Yes | Region-scoped global keyword results | 5/min |
| Tiingo | `TiingoSymbolSearchProvider` | Yes | Tiingo utilities search results with client-side asset/exchange filtering | 50/hour |
| Twelve Data | `TwelveDataSymbolSearchProvider` | Yes | `/symbol_search` results with client-side asset/exchange filtering | 8/min |
| Finnhub | `FinnhubSymbolSearchProvider` | Yes | US, International | 60/min |
| Polygon | `PolygonSymbolSearchProvider` | Yes | US | 5/min (free) |
| SEC EDGAR | `EdgarSymbolSearchProvider` | Yes | SEC company/ticker associations | SEC fair-access guidance (10/s; the client paces at 8/s) |
| Robinhood | `RobinhoodSymbolSearchProvider` | Yes | Enable-gated unofficial search | Unofficial |
| FRED | `FredSymbolSearchProvider` | N/A | Economic series discovery, credential-gated | 120/min |
| Nasdaq Data Link | `NasdaqDataLinkSymbolSearchProvider` | N/A | Exact `DATABASE/DATASET` code search | Varies |
| OpenFIGI | `OpenFigiSymbolResolver` | N/A | Identifier mapping, not shared symbol search | Verify provider terms |
| StockSharp | _not implemented_ | — | — | Deferred/unwired; see `docs/reference/provider-integration-status.md` |

Located under `src/Meridian.Infrastructure/Adapters/` provider folders.

`SymbolSearchService` remains the shared aggregation boundary for UI and workflow consumers. It
normalizes provider symbols, drops malformed blank-symbol rows, attributes sparse rows to the
provider that returned them, promotes exact ticker matches ahead of fuzzy rows, and uses
multi-provider agreement plus provider priority as deterministic tie-breakers. These rules reduce
secondary-provider ambiguity without promoting any inventory provider to full search-quality parity.

---

## Streaming Failover

### StreamingFailoverService

**Location:** `src/Meridian.Infrastructure/Adapters/Failover/StreamingFailoverService.cs`

Orchestrates automatic failover between streaming providers. Monitors provider health via `IConnectionHealthMonitor`, evaluates configured failover rules, and triggers switchover when failures exceed the threshold.

**Failover flow:**

1. Rules are loaded from `DataSourcesConfig.FailoverRules` at startup.
2. A periodic timer evaluates each rule against provider health state.
3. When a provider's consecutive failures exceed the rule's `FailoverThreshold`, the service finds the next healthy backup provider.
4. `OnFailoverTriggered` event signals `FailoverAwareMarketDataClient` to switch.
5. Auto-recovery occurs when the primary provider's consecutive successes reach
   `RecoveryThreshold` and its recent latency window is within `MaxLatencyMs`, when configured.

A provider that refused a hand-off is tried again after one minute; the wait doubles with each refusal, up
to five minutes. It is tried at once when the active provider's connection has been restored in between,
because both may have been down for the same reason. While the active provider is down and no backup
accepts, every evaluation looks for one again.

**Failover triggers:**

- Consecutive operation failures exceeding the threshold
- Recent-window average latency exceeding `MaxLatencyMs` configured on the rule
- Connection lost events from `ConnectionHealthMonitor`
- Missed heartbeats (2+ consecutive)

**Manual control:** `ForceFailover(ruleId, targetProviderId)` allows API-driven provider switches via the `/api/failover/force/{ruleId}` endpoint.

### FailoverAwareMarketDataClient

**Location:** `src/Meridian.Infrastructure/Adapters/Failover/FailoverAwareMarketDataClient.cs`

A composite `IMarketDataClient` that wraps multiple provider clients and delegates to the currently active one. Transparent to callers.

**Key behaviors:**

- Tracks all active subscriptions (depth and trades) in concurrent dictionaries
- Returns existing per-symbol subscription IDs for duplicate requests so the active provider is not subscribed twice for the same stream
- On failover: connects new provider, re-subscribes all active symbols, then disconnects the old provider
- On connect failure: iterates backup providers until one succeeds. If the failed provider's own connection
  comes back in the meantime, it stays active and no further backup is tried
- Keeps a primary that is down, and that can confirm subscriptions (Alpaca, Polygon), reconnecting without
  subscriptions after a failover, so that auto-recovery can return to it. This includes a primary whose
  first connection failed, unless a retry cannot fix the failure
- Reports reconnection gaps for the feed as a whole: the reconnects of the active provider, and the time
  from the loss of one provider until another took over. A primary that reconnects while a backup is active
  missed nothing, so its own gap is ignored
- Thread-safe switching via `SemaphoreSlim`
- Reports capabilities of the currently active underlying provider

Provider health snapshots keep a bounded recent latency window for streaming failover decisions.
This makes `MaxLatencyMs` routing responsive to current SLA breaches while allowing stale latency
spikes to decay after sustained healthy samples. When a latency breach triggers failover, backup
selection also applies the same `MaxLatencyMs` health rule so routing skips backups whose current
recent-latency window is already outside the rule threshold. Recovery uses that same threshold so
success pings alone do not route back to a primary provider that is still breaching the current
latency SLA.

### StreamingFailoverRegistry

**Location:** `src/Meridian.Infrastructure/Adapters/Failover/StreamingFailoverRegistry.cs`

Singleton that holds the runtime `StreamingFailoverService` instance, allowing API endpoint handlers to query failover state without direct project references.

---

## Streaming Lifecycle Diagnostics

`WebSocketConnectionManager` owns the shared raw-WebSocket lifecycle used by streaming providers that derive from `WebSocketProviderBase`.
It now exposes a secret-safe `WebSocketConnectionDiagnostics` snapshot for health surfaces, logs, and tests.

The snapshot includes:

- Provider name
- Lifecycle state: `Configured`, `Connecting`, `Connected`, `Degraded`, `Reconnecting`, `Disconnecting`, `Disconnected`, or `Failed`
- Current `ClientWebSocket` state
- Reconnect attempt count and latest reconnect attempt timestamp
- Last connected, disconnected, and message timestamps
- Current connection age and idle duration
- Last error message
- Counts of unparseable and oversized messages

Reconnection has no attempt limit by default. `DataSources.MaxReconnectAttempts` sets one for every
streaming provider (a positive value is a hard limit, 0 never reconnects, -1 is no limit). After `ReconnectAttemptsBeforeFailed` failed
attempts the state becomes `Failed`, which triggers streaming failover, while `IsReconnecting` stays true
and the retries continue at the capped delay. Only rejected credentials or a rejected configuration end
them; a response that cannot be parsed does not. An explicit connect during the retries starts a new attempt
at once, also in place of one that is running. NYSE sends its token in the WebSocket handshake: when that
is refused it gets one fresh token before it stops.

A WebSocket connection that receives nothing for one heartbeat interval plus the heartbeat timeout is
treated as lost, but only while something is subscribed.

The diagnostics record intentionally excludes endpoint URIs, headers, credentials, account IDs, and payload data. Provider-specific code should use this snapshot for operator status and diagnostic exports instead of logging connection internals directly.

---

## Subscription Recovery Diagnostics

`SubscriptionManager` is the shared subscription ledger used by streaming provider bases and provider test doubles.
It records enough metadata for reconnect, failover, and diagnostic flows to explain active subscription posture without logging payloads or secrets.

Tracked subscription fields include:

- Subscription ID
- Normalized symbol and subscription kind
- Created timestamp
- Status: `Active`, `Recovering`, or `Failed`
- Last accepted message timestamp
- Last subscription-specific error
- Recovery attempt count
- Optional source of request, such as a watchlist, strategy run, or workspace flow

Existing providers can keep using `Subscribe(...)` when they need independent subscription IDs for separate callers. Reconnect and failover code should prefer `SubscribeOrGetExisting(...)` when duplicate upstream subscriptions are unsafe. `ValidateSubscriptionRequest(...)` returns normalized fields, duplicate detection, the existing subscription ID when present, and a non-secret failure reason for missing symbol/kind inputs.

`GetSnapshot()` now includes total, failed, and recovering subscription counts for health surfaces. `GetStaleSubscriptions(...)` identifies active streams whose last accepted message is older than the caller's threshold so provider diagnostics can distinguish connected-but-stale streams from fully failed connections.

---

## Provider Boundary Data Validation

Streaming adapters should validate normalized provider messages before they enter collectors or the event pipeline. `ProviderDataQualityValidator` provides the shared boundary validator for common market-data invariants:

- Required symbol and timestamp
- Timestamp not beyond the configured future-skew window
- Non-negative trade prices and sizes
- Non-negative quote prices and sizes
- No crossed BBO quotes unless a provider-specific adapter has documented and explicitly handled that condition

Validation failures return `ProviderDataQualityIssue` records with severity, provider name, field path, entity context, message, and suggested recovery. Adapters must not silently discard invalid provider data; they should reject or flag it with structured log context and avoid high-frequency per-tick success logging.

Alpaca streaming now applies this validator to trade and quote messages after provider-specific JSON parsing and before forwarding to `TradeDataCollector` or `QuoteCollector`.

### Alpaca historical response admission

`AlpacaHistoricalDataProvider` admits historical daily bars, trades and quotes through one shared
layer (`AlpacaHistoricalDataProvider.Admission.cs`), also used by the raw accounting-close path.
A response that Alpaca's Market Data API declares impossible fails the whole retrieval with an
`AlpacaHistoricalAdmissionException` whose `Rejection` names the reason; pages that loaded before
the defect are not returned.

- **Envelope:** a complete `200` answer with the required fields (`symbol`, `bars` and
  `next_page_token` for daily bars; `trades` or `quotes` and `next_page_token` for ticks). A `206`
  or `Content-Range` answer is refused. A `404` on the first page means no data; on a continuation
  page it means the retrieval cannot be completed.
- **Instrument scope:** the bars `symbol` must be the requested instrument, and every key of a
  trades or quotes response must be a requested instrument.
- **Required fields:** a missing timestamp, price, size or volume is refused, never read as zero.
  Zero is kept where it is a real observation: a session with no volume, an empty quote side.
- **Daily sessions:** a bar outside the requested window, or two different bars for one session,
  is refused; identical repeats are kept once. Daily-bar pagination stops after 50 pages.
- **Pagination:** an empty trades or quotes page that still carries a continuation token does not
  end the retrieval.
- **Trade identity:** a trade without Alpaca's identifier keeps a `retrieval-local:<n>` placeholder
  marked `HistoricalTradeIdSource.RetrievalLocal`, so it is never taken for a transaction identity.
- **Coverage:** `HistoricalTradesResult.Coverage` and `HistoricalQuotesResult.Coverage` report each
  requested instrument as `Complete` or `Truncated`. Alpaca's page limit spans the whole request,
  so a bounded retrieval may never reach some instruments; only `ProvesNoActivity` (complete and
  empty) shows an instrument had no activity.

---

## Historical Provider Routing

### CompositeHistoricalDataProvider

**Location:** `src/Meridian.Infrastructure/Adapters/Core/CompositeHistoricalDataProvider.cs`

Multi-provider router for historical data with automatic failover. Chains providers ordered by priority and routes requests with:

- **Priority-based fallback:** Tries providers in priority order; skips providers in backoff.
- **Rate-limit aware rotation:** When a provider nears its rate limit (configurable threshold), the next provider in the chain is used.
- **Provider health tracking:** Tracks `ProviderHealthStatus` per provider; backs off failed providers for a configurable duration.
- **Symbol resolution:** Optional `ISymbolResolver` (e.g., `OpenFigiSymbolResolver`) maps symbols across providers.
- **Cross-provider validation:** Optionally validates results from multiple providers for data consistency.
- **Aggregated capabilities:** Reports the union of all child provider capabilities.

### BackfillRequestQueue

**Location:** `src/Meridian.Infrastructure/Adapters/Core/Backfill/BackfillRequestQueue.cs`

Priority-ordered queue of the date-range requests a backfill job is split into:

- **Ordering:** lower numeric priority first, from the job's priority, its failures and data recency
- **Overall concurrency limit** on requests in flight
- **Per-provider concurrency and rate limits**, for requests without a routing snapshot. Hosted
  backfills capture a snapshot, and the routed providers apply their own limits
- **Retry** at a lower priority, up to the request's retry limit

### BackfillWorkerService

**Location:** `src/Meridian.Infrastructure/Adapters/Core/Backfill/BackfillWorkerService.cs`

Background service that dequeues requests from `BackfillRequestQueue` and executes them through `CompositeHistoricalDataProvider`.

### Backfill Ordering and Gap-Remediation Contract

The operator-facing backfill contract is documented in
[Provider Backfill Operations](../operators/provider-backfill-operations.md). The current
architecture supports the following deterministic semantics:

- `HistoricalBackfillService` caps per-request symbol concurrency with `MaxConcurrentSymbols`; when
  unset, it uses the configured backfill job concurrency.
- `SymbolPriorities` sort symbols by lower numeric priority first, with case-insensitive keys.
  Without priorities, serial execution (`MaxConcurrentSymbols=1`) preserves input order.
- Cost preview and execution trim symbols, drop blanks, and de-duplicate symbols case-insensitively
  while preserving the first-seen order and spelling, preventing duplicate provider fetches from
  casing or whitespace variants in the same request.
- Concurrent multi-symbol runs do not guarantee completion order. Treat per-symbol validation
  signals, execution history, and checkpoints as the evidence boundary instead of task completion
  sequence.
- `ResumeFromCheckpoint=true` skips only dates recorded as durably written by the same provider and
  feed, and fetches every uncovered part of the requested range (before, inside and after the
  recorded coverage). Date-only checkpoints are not used to skip. Fresh non-resume runs clear only
  matching-granularity checkpoints and coverage, so intraday and daily lanes do not wipe each other.
- Scheduled backfills carry a `BackfillPriority` (`Critical`, `High`, `Normal`, `Low`, `Deferred`).

`AutoGapRemediationService` adds guardrails plus retained SLA classification and status projection,
not a complete cross-provider SLA engine. It requires minimum gap duration/size, applies symbol and
provider cooldowns, limits concurrent remediation attempts, suppresses duplicate completed attempts
by idempotency key, and allows transient failures to retry. Same-provider, same-window gap-analyzer
scan results are batched into a single deterministic remediation execution with uppercase, sorted
symbols and retained execution history. Each system-triggered execution now retains SLA tier,
due-time, owner-assignment, downstream-workflow, and reason-code warnings so critical paper,
reconciliation, accounting, or reporting blockers are distinguishable from standard repairs.
`EvaluateRemediationSla` projects those retained execution-history fields into overdue, due-soon,
failed, open, and completed status items with owner-assignment counts for operator read models.
Cross-provider fallback and promotion-grade closure remain operator-governed: the run is not
considered remediated until execution history, per-symbol validation signals, and a follow-up gap or
quality check prove the affected interval acceptable for the blocked downstream workflow.
For bounded daily backfill checks, `CrossSourceBackfillReconciliationService` can compare a
baseline provider against one or more comparison providers and retain structured price/volume drift,
missing-session, and provider-error evidence. Batch reconciliation normalizes symbols to uppercase,
de-duplicates them, preserves first-seen request order, and returns per-symbol evidence so operators
can audit a multi-symbol remediation without inferring order from provider completion timing. The
result also emits a closure decision and ordered review-symbol list so clean evidence is explicitly
separated from provider-error or discrepancy blockers. It is proof material for the
operator-governed closure flow, not autonomous SLA enforcement.

### Rate Limiting

**`ProviderRateLimitTracker`** and **`RateLimiter`** (`src/Meridian.Infrastructure/Adapters/Core/RateLimiting/`) enforce per-provider request pacing derived from provider metadata. The `IRateLimitAwareProvider` interface allows providers to report real-time rate limit status and emit `OnRateLimitHit` events.

---

## Gap Detection & Repair

### DataGapAnalyzer

**Location:** `src/Meridian.Infrastructure/Adapters/Core/GapAnalysis/DataGapAnalyzer.cs`

Analyzes expected vs. stored data periods and classifies gaps:

- **Missing** — No data for expected trading periods
- **Partial** — Incomplete data coverage
- **Holiday** — Expected market closures
- **Suspicious** — Unusually low data volume

### DataGapRepair

**Location:** `src/Meridian.Infrastructure/Adapters/Core/GapAnalysis/DataGapRepair.cs`

Attempts automated repair using the preferred provider chain. Writes repaired bars through `IHistoricalBarWriter` (defined in `ProviderSdk` to break the Infrastructure-Storage circular dependency).

### DataQualityMonitor

**Location:** `src/Meridian.Infrastructure/Adapters/Core/GapAnalysis/DataQualityMonitor.cs`

Computes weighted quality scores across dimensions: completeness, accuracy, timeliness, consistency, and validity. Scores drive follow-up repair flows and operational dashboards.

---

## Health Monitoring

### ConnectionHealthMonitor

**Location:** `src/Meridian.DataIntegration/Monitoring/ConnectionHealthMonitor.cs`

Monitors connection health for streaming providers:

- **Heartbeat tracking** — Periodic heartbeat checks with configurable interval and timeout
- **Reconnection tracking** — Counts reconnects and computes uptime duration
- **Latency measurement** — Tracks round-trip latency per connection
- **Auto-reconnect support** — Optional `PingSender` delegate for active health probing
- **Serialized scans** — Time-provider-backed `PeriodicTimer` loops prevent overlapping heartbeat
  scans while allowing each scan to probe eligible providers concurrently
- **Bounded probes** — At most one ping is in flight for a connection generation, and
  `MaxConcurrentPingSenderInvocations` limits how many provider callbacks can execute at once
- **Generation isolation** — Unregister, stale cleanup, and disposal retire the current connection
  generation; disconnect also cancels its active ping and advances state so a late result cannot
  recover or credit a replacement with the same ID

`PingTimeoutSeconds` bounds how long a heartbeat scan awaits a provider callback and requests
cancellation when that limit expires. A callback that ignores cancellation may outlive the scan;
the monitor continues observing its eventual fault without holding shutdown open indefinitely.
`ConnectionHealthMonitor` implements both `IDisposable` and `IAsyncDisposable`: disposal stops the
periodic loops, cancels active probes, drains cooperative work, and avoids self-deadlock when a ping
or heartbeat event callback initiates disposal. These are lifecycle safeguards, not evidence that a
specific provider has completed production certification.

**Events:** `OnConnectionLost`, `OnConnectionRecovered`, `OnHeartbeatMissed`, `OnHighLatency`

### ProviderLatencyService

**Location:** `src/Meridian.DataIntegration/Monitoring/ProviderLatencyService.cs`

Tracks per-provider latency with full percentile histograms:

- **Histogram buckets:** 1ms, 5ms, 10ms, 25ms, 50ms, 100ms, 250ms, 500ms, 1s, 2.5s, 5s
- **Percentiles:** P50, P75, P90, P95, P99
- **Per-symbol tracking** within each provider
- **Configurable retention:** Default 24 hours, max 50,000 samples per provider
- **Summary API:** `GetSummary()` returns fastest/slowest provider, global percentiles
- **High latency detection:** `GetHighLatencyProviders(thresholdMs)` for alerting

### ProviderDegradationScorer

**Location:** `src/Meridian.DataIntegration/Monitoring/ProviderDegradationScorer.cs`

**Scoring rules:** `src/Meridian.FSharp/Operations/ProviderDegradationScoring.fs` (pure F#; the C# class supplies
telemetry and explanations)

Computes a composite health/degradation score (0.0 = fully healthy, 1.0 = fully degraded) per provider by combining four weighted components:

| Component | Weight | Score Inputs |
|-----------|--------|-------------|
| Connection health | 0.35 | Disconnected state, missed heartbeats |
| Latency | 0.25 | P95 latency vs. threshold (default: 200ms-2000ms range) |
| Error rate | 0.25 | Sliding-window error rate (default: 300s window, 5% threshold) |
| Reconnect frequency | 0.15 | Reconnects per hour (default: max 10/hour) |

**Configurable thresholds (`ProviderDegradationConfig`):**

**Config/calibration location:** `src/Meridian.DataIntegration/Monitoring/ProviderDegradationConfig.cs`,
`src/Meridian.DataIntegration/Monitoring/ProviderDegradationCalibration.cs`

- `DegradationThreshold` — Composite score at which a provider is considered degraded (default: 0.6)
- `EvaluationIntervalSeconds` — Scoring frequency (default: 30s)
- All component weights and thresholds are configurable

**Events:** `OnProviderDegraded`, `OnProviderRecovered`

**Key APIs:** `GetScore(providerName)`, `GetAllScores()`, `GetProvidersByHealth()`, `IsDegraded(providerName)`.
Score discovery includes providers seen through connection health, latency histograms, or error
tracking so latency-only secondary-provider evidence is visible in health rankings.
When a provider has no streaming connection signal, scoring switches to a request-only mode and
rebalances across available latency and error-rate evidence. This keeps severe historical-provider
latency or request-failure telemetry from being capped below the degradation threshold simply
because the provider is not a streaming adapter.

Provider degradation calibration datasets, incident windows, kernel profiles, calibration
snapshots, promotion gate policy, governance workflow, and calibration report generation also live
in `Meridian.DataIntegration.Monitoring`. The Application-owned calibration command and endpoints
are runtime adapters that consume that Data Integration-owned provider trust model.

### ProviderMetricsStatus

**Location:** `src/Meridian.DataIntegration/Monitoring/ProviderMetricsStatus.cs`

Aggregates provider metrics for the `/api/providers/metrics` endpoint.

---

## Credential Management

### Shared encrypted provider store

**Locations:** `src/Meridian.DataIntegration/Credentials/IProviderCredentialStore.cs`,
`src/Meridian.DataIntegration/Credentials/FileProviderCredentialStore.cs`

Provider credentials are managed through `IProviderCredentialStore`. The default implementation
stores encrypted per-user provider records below the resolved Meridian data root:

```text
<DataRoot>/.mdc/provider-credentials.vault
<DataRoot>/.mdc/provider-credentials.audit.jsonl
```

The vault uses the current Windows user profile on Windows and a local profile key on non-Windows
hosts. Audit records include provider id, action, actor, state, source, verification posture, field
names, environment, and external account id. Audit records do not include raw credential values.

Runtime provider construction uses
[`StoredProviderCredentialResolver`](../../src/Meridian.Application/Services/StoredProviderCredentialResolver.cs).
Catalog-managed providers resolve one complete credential-store record; missing fields and storage
failures do not fall through to configured values or the legacy resolver. Only unmanaged provider
types use that legacy resolver. A scoped runtime requires a catalog-managed provider and never
falls back to provider-wide, config, or environment credentials when its scoped record is missing.

Provider construction is synchronous, so the resolver reads ahead instead of blocking. An
asynchronous caller awaits `IProviderCredentialResolver.PrepareAsync`, which reads the selected
vault records under one ownership lease, and then constructs providers inside
`IPreparedProviderCredentials.Activate()`. `ProviderFactory.CreateAndRegisterAllAsync`,
`InitializeProvidersAsync`, `ProviderRegistry.CreateStreamingClientAsync`, and the collector and
backfill mode runners follow this order, as do `BackfillCoordinator`'s asynchronous operations and
the routing engine's streaming resolver. A record that fails to read fails only its own provider,
at construction.

The web host calls `WarmProvidersAsync` once `StartAsync` has completed. It builds the registry and
the lazily constructed capability objects behind it (brokerage gateways, options chains, corporate
actions) inside one prepared scope, so their first use reads nothing. A capability that cannot be
constructed then is logged and fails where it is used, as before.

A prepared read ends with its scope. Work started inside the scope that outlives it (a timer, a
background task) reads the vault itself. A synchronous resolution outside any prepared scope still
performs one blocking read on the thread pool: anything resolved while the host is starting, the
synchronous `ProviderRegistry.CreateStreamingClient`, and `BackfillCoordinator`'s synchronous
`DescribeProviders` and `ValidateRequest` when the registry holds no backfill providers.
The credential store owns any permitted provider-wide environment fallback policy. Browser and WPF
credential flows must not write process, user, or machine environment variables.

Maintenance check 2026-10-05: the source locations and credential ownership rules in this section
were verified against the current store and resolver. Provider readiness remains owned by the
capability and validation references above.

### ProviderSetupService

**Location:** `src/Meridian.Application/ProviderRouting/ProviderSetupService.cs`

`ProviderSetupService` is the application-layer boundary for the legacy
`POST /api/providers/configure` setup flow. It normalizes the provider family through the shared
credential catalog, saves submitted credentials only through `IProviderCredentialStore`, creates a
redacted legacy `DataSourceConfig` entry for backward compatibility, and seeds
`ProviderConnectionsConfig` connections and bindings for the requested setup capabilities.

The setup service never stores submitted API keys or API secrets in `DataSourceConfig`, endpoint
responses, or routing DTOs. Responses expose only safe setup metadata: provider id, connection id,
binding ids, credential state/source, credential reference, environment, and warnings. New setup
connections start with `ProductionReady = false` until certification or verification promotes the
connection.

Capability mapping for this compatibility flow is intentionally narrow:

| Setup capability | Provider routing capability |
|------------------|-----------------------------|
| `streaming` | `RealtimeMarketData` |
| `backfill` | `HistoricalBars` |
| `reference` | `ReferenceData` |

### CredentialValidator

**Location:** `src/Meridian.ProviderSdk/CredentialValidator.cs`

Centralized credential validation utilities:

- `ValidateApiKey(apiKey, providerName)` — Single API key validation
- `ValidateKeySecretPair(keyId, secretKey, providerName)` — Key/secret pair validation
- `ThrowIfApiKeyMissing(...)` / `ThrowIfCredentialsMissing(...)` — Throwing variants
- `GetCredential(paramValue, envVarName)` — Resolves credentials from parameters or environment variables with fallback

### ProviderCredentialField

Metadata for UI form generation:

```csharp
public sealed record ProviderCredentialField(
    string Name,              // e.g., "ApiKey"
    string? EnvironmentVariable,  // e.g., "ALPACA__KEYID"
    string DisplayName,       // e.g., "API Key ID"
    bool Required,
    string? DefaultValue = null);
```

Providers can either override `IProviderMetadata.ProviderCredentialFields` directly or declare `[RequiresCredential]` attributes. Runtime catalog generation falls back to the attribute metadata when explicit credential fields are not overridden, which keeps UI credential forms self-describing without a second provider-specific registry.

At runtime, `ProviderFactory`, the built-in Alpaca streaming registration, `ConfigurationService`, and `ConfigurationPipeline` now resolve credentials through a generic `ICredentialContext` created from provider attributes plus config overrides. `IProviderCredentialResolver` itself now exposes only that generic context factory, so new providers no longer require either a new interface method or a new application-layer helper method to participate in runtime credential resolution.

---

## UI Services

### ProviderManagementService

**Location:** `src/Meridian.Ui.Services/Services/ProviderManagementService.cs`

Desktop/UI service for managing multi-provider configurations:

- Provider status retrieval (`/api/providers/status`)
- Provider detail lookup
- Provider switching and configuration
- Failover rule management
- Rate limit monitoring

### Provider health on the desktop

The WPF provider health page reads the host's status through `StatusService` and `ConnectionService`.
`ProviderDegradationScorer` on the host owns health scoring. The `ProviderHealthService` that scored
providers a second time in the client was never used by a screen and was removed on 2026-12-25.

---

## API Endpoints

### Provider API (`/api/providers/`)

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/providers/configure` | POST | Compatibility setup flow that stores credentials through the encrypted provider store, creates a redacted legacy data source, and seeds provider-routing connections/bindings |
| `/api/providers/connections` | GET | Data and brokerage provider rows with credential state, verification state, continuity health, fallback posture, masked key preview, affected workflows, and repair action |
| `/api/providers/{providerId}/credentials` | PUT/DELETE | Save or delete provider credentials in the encrypted provider store |
| `/api/providers/{providerId}/verify` | POST | Verify stored provider credentials without returning secrets |
| `/api/providers/status` | GET | All provider status including active provider |
| `/api/providers/metrics` | GET | Provider metrics (latency, error rates) |
| `/api/providers/latency` | GET | Latency histograms per provider |
| `/api/providers/catalog` | GET | Provider catalog with capabilities metadata |
| `/api/providers/comparison` | GET | Feature comparison across providers |
| `/api/connections` | GET | Connection health status |

### Provider Routing API (`/api/provider-routing/`)

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/provider-routing/connections` | GET | Configured provider-routing connections with safe credential references and production-ready state |
| `/api/provider-routing/connection-capabilities` | GET | For each owned connection, every capability it offers or is bound to, why it is taken to offer it, and whether configuration would let the router use it. `runtime` says whether this host's running market-data, sync and order adapters act for the connection. No institution is contacted |
| `/api/provider-routing/institutions` | GET | The tenant's connections grouped by the institution each one states: accounts reached, capability by connection, and the router's decision for every backup a binding lists. Each connection carries the same `runtime` answer. No institution is contacted |
| `/api/provider-routing/connection-entitlements` | GET | For each owned connection and capability: what the adapter declares, what configuration would route, and what the institution last reported for the linked accounts (trading and account blocks, with times and whether each report is past the sync's staleness limit). Needs credential administration and trade viewing. Retained sync evidence only; it authorizes nothing and order admission does not read it |
| `/api/provider-routing/connections/{connectionId}/institution` | PUT | States, corrects or clears the institution label on one owned connection; nothing else on the connection changes |
| `/api/provider-routing/connections/{connectionId}/bindings` | POST | Adds one binding per named capability of an owned connection, limited to its scope and ranked after existing bindings, and returns its capability report. The report's `routing` states whether anything is routed; `canBind` and `bindNote` say what this command accepts. Order capabilities, any that would replace the host default source, a reconciliation feed on a connection not limited to one fund account, and account data while the connection syncs more than one account are a 409 |
| `/api/provider-routing/connections/{connectionId}/bindings/{bindingId}` | DELETE | Removes one retained binding of an owned connection and returns its capability report. The report's `bindings` list each one with `canRemove` and `removeNote`, which says what removing it does. Order bindings, and a binding no longer retained, are a 409 |
| `/api/provider-routing/connections/{connectionId}/accounts/discover` | POST | Asks the institution, with this connection's own login, which accounts it reaches, and returns them beside the listed ones. Records connection health; saves no account. A login that does not reach the connection's own account returns none of its accounts |
| `/api/provider-routing/connections/{connectionId}/accounts` | PUT | Saves which accounts the connection lists and which sync; nothing else changes. `expectedAccounts` is the list the operator was shown, and a save over a changed list is a 409 |
| `/api/provider-routing/account-lookup` | POST | Uses submitted credentials for one read-only request and returns the account they belong to (Alpaca only). Reads no saved credential and saves nothing |
| `/api/provider-routing/bindings` | GET | Capability bindings used by the routing engine |
| `/api/provider-routing/trust-snapshots` | GET | Trust-score snapshots for configured routing connections |
| `/api/provider-routing/preview` | POST | Deterministic route preview for a requested provider capability |

`ProviderFailoverEligibility` is the one rule for which of a binding's listed backups may stand in
for its primary; the router and the institution view both read it. Under `SameInstitutionOnly` it
defers to `ProviderInstitutionIdentity`, which requires the same stated institution, the same
external account, the same environment and the same owner, and never infers an institution.
`SameInstitutionOnly` ranks between `HealthAwareFailover` and `NoAutomaticFailover` in strictness.

`ProviderConnectionRuntimeService` answers whether the running host uses a connection. Adapters are
created per provider family, so it reports each path on its own: market data from
`ProviderRuntimeProvenance`, account sync from the host's runtime credential selection, and orders
from `BrokerageConfiguration` and the account the gateway is connected to. The composing host
supplies the brokerage facts through `IProviderRuntimeBindingSource`. Imports and Plaid transfers read
through `LegacyProviderRuntimeCredentialStore`, so they are reported as refusing owned connections;
Plaid linking and sync are reported from `PlaidSyncScopeResolver`, which also enforces them. A path is `Serving` only on
evidence from the running adapter, never on configuration alone.

`OrderConnectionRules` decides whether a disabled or retired connection stops new broker orders. Both
the runtime report and `ConfiguredOrderConnectionAuthority` use it. The authority implements
`IOrderConnectionAuthority` (`Meridian.Execution.Sdk`), which the OMS consults at admission, in the
preview and again immediately before dispatch, and for amendments that are not a pure quantity
reduction. Cancellation, the kill switch and recovery never consult it. A gateway account that no
connection names is unaffected; unreadable settings refuse every session except a verified paper one.
Once a connection whose mode passes `ProviderConnectionCapabilitySupport.ModeAllowsInstructions` names
the account, current or retired, only such connections can allow its orders; when none does, the mode is
ignored, because `ReadOnly` is the default. A disabled connection whose `ExternalAccountId` is the
account is not overridden by a login that only lists it. A gateway that names no account, such as an
Interactive Brokers login with several, is judged for every account it could have reached: at least one
must have an enabled connection, and every one that has must allow orders. Accounts whose connections are
all off do not count there. The rule ignores `TenantId`, because the host has one order gateway.

`SharedResiliencePolicies` retries only read-only HTTP methods (GET, HEAD, OPTIONS, TRACE). A POST,
PUT, PATCH or DELETE is sent once, because a lost response does not prove the first attempt was
refused. A request whose repeat is harmless opts in with `RetryIsRepeatSafe` and states why; the
NYSE client-credentials token call and the Robinhood cancel do. OpenFIGI lookups and historical
downloads own their retries through `ProviderOwnsRetries`. The circuit breaker observes every request.

`IConnectionBrokerageSyncSource` lets one host read several logins at one broker. When a fund
account's link names a connection the host has not selected, `BrokeragePortfolioSyncService` opens a
sync-only adapter from that connection's scoped vault record, uses it for one sync and disposes it.
`ConnectionBrokerageSyncRules` decides which connections qualify; a missing record never falls back
to host-wide credentials. The host-selected connection keeps the shared adapter. The source returns
no order gateway, and it is registered with the hosted gateways, so a host that composes no
brokerage sync has none. Only Alpaca is supported: Interactive Brokers is session-backed and the
Robinhood adapter is configured for the whole host. Account
discovery uses the same source: it returns one outcome per connection and labels each account with
the connection that listed it.

This source is the only connection-scoped read path. There is no general factory by capability, because
nothing else may use one: [ADR-023](../adr/023-host-wide-provider-credential-ownership.md) fixes one
credential owner per market-data family when providers are built, never per request, so historical bars
cannot be read with a chosen connection's credentials until a decision changes that.

One login can reach several accounts, as an Interactive Brokers session does.
`ProviderConnectionConfig.Accounts` lists them, and each can be turned off; a connection without the
list has one account, its `ExternalAccountId`. That account stays the login's identity: vault records,
and the host's selection use it alone, and the list never selects credentials or an order route. Disabling
the whole connection stops new orders for every listed account; turning one account off stops only its sync.
`ConnectionBrokerageSyncRules.RequireAccounts` is what sync and discovery read. Each sync resolves its
scope for the one account its fund-account link names, so an unlisted or turned-off account is refused
before the broker is asked, and changing one account does not discard a read of another. A list that is
edited by hand into something invalid refuses every account. Failover under `SameInstitutionOnly`
requires both connections to list the same accounts.

A binding targets the whole connection, or one of its accounts when it sets `ExternalAccountId`. The
route decision and the preview then carry that account, and a backup must reach it too.
`ProviderBindingAccounts` holds the one rule the router, `ProviderBindingService` and the configuration
views share: a binding whose account the connection does not list, or has turned off, is skipped with a
reason and never widened to the connection. Order capabilities accept only the connection's own account.
Tenant routing ranks such a binding by `GetAccountHealthAsync`: the shared login's tests and discovery,
and that account's own syncs; a later sync of any account also ends a failed test or discovery.
`ProviderRouteAccount` fixes the route's account from the best-matching binding that names one. If that
binding is refused or blocked, a candidate for another account, or a no-better match for the whole
connection, is listed with a policy gate and never selected. Brokerage sync takes its account from the fund-account link, not a binding.

`IProviderConnectionHealthSource.GetConnectionHealthAsync`, which tenant routing and trust use, reports
a connection from its own last test, discovery and sync. The vault retains the test;
`ProviderConnectionOutcomeStore` retains the last discovery and sync in
`_status/connection-outcomes.json`, keyed by tenant, connection, external account and environment.
A failure stands until the same check or a deeper one (test, then discovery, then sync) succeeds.
A success counts only for the saved credentials it signed in with: replacing or deleting them returns the
connection to unknown. A read with the connection's own login retains the vault's random id for those
credentials, never a secret. The host-selected connection reads through the shared adapter, which cannot
name its credentials, so its success counts while it is no older than the saved ones; until the host
restarts, that adapter can still hold the earlier ones. A retained file that cannot be opened is left
alone, so one failed read never drops other connections' outcomes.
Each listed account keeps its own sync outcome, and the connection is impaired while any account that is
turned on has a failed one. Tests and discovery are about the login, so any account's later sync clears them.
The snapshot carries the failure kind in `Status` and the outcome's time in `CheckedAt`. A read refused
over scope, discarded because the link changed, cancelled by the caller, or stopped by a fault in the
host's own retained activity files records nothing, and a
connection with no outcome is unknown, never healthy. An impaired connection is unhealthy to the
router: it can fail over, or be refused where its policy forbids failover.

`ProviderCapabilityKind` is the one capability vocabulary. Integration manifests keep their own
names, because a manifest version is identified by a digest over its content;
`IntegrationCapabilityMap` converts them when a report is built. `Accounts`, `MarketPrices`, `Alerts`
and `Events` have no canonical kind, and the report says so. `ManifestConnectionReports` adds a
tenant's manifest connections to the capability, entitlement and institution reports with
`Source = IntegrationManifest` and state `NotRouted`. The router does not read them. Connection
identifiers are chosen separately in the two places, so match on `Source` as well as `ConnectionId`.

An operator can link a manifest connection to a routed one
(`PUT /api/provider-routing/manifest-connections/{connectionId}/link`). `ManifestConnectionLinkService`
retains the link, with who set it and when, apart from both connection records: saving a link cannot
restore an old activation state, and saving setup again cannot erase the link. A linked connection
takes the routed connection's institution in the reports. The link changes no route, credential or
account evidence.

`ProviderConnectionCapabilitySupport` is the one rule for whether a connection offers a
capability; the router and the capability report both call it. A capability is offered when the
family's adapter registered it, or, for account relationships no adapter describes, when the
connection type implies it (reported as *assumed*). `OrderExecution` is additionally refused on a
connection whose mode is `ReadOnly` or `Research`, whatever the adapter or type says.

### Failover API (`/api/failover/`)

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/api/failover/config` | GET/POST | Failover configuration |
| `/api/failover/rules` | GET/POST | Failover rule management |
| `/api/failover/health` | GET | Provider health for failover decisions |
| `/api/failover/force/{ruleId}` | POST | Force manual failover |

---

## Configuration

### Connection health

`ConnectionHealthConfig` is supplied when constructing `ConnectionHealthMonitor`. Its defaults are:

| Property | Default | Purpose |
|----------|---------|---------|
| `HeartbeatIntervalSeconds` | `30` | Interval between serialized heartbeat scans |
| `HeartbeatTimeoutSeconds` | `60` | Inactivity threshold before a heartbeat is missed |
| `MaxMissedHeartbeats` | `3` | Miss count that transitions a connection to lost |
| `PingTimeoutSeconds` | `10` | Maximum time a scan awaits an active ping before requesting cancellation |
| `MaxConcurrentPingSenderInvocations` | `32` | Per-monitor bound on concurrently executing `PingSender` callbacks |
| `HighLatencyThresholdMs` | `500` | Threshold for `OnHighLatency` warnings |

Heartbeat interval, heartbeat timeout, ping timeout, and ping-callback concurrency values must be
positive; invalid values fail during monitor construction.

### Failover rules

```json
{
  "DataSources": {
    "EnableFailover": true,
    "HealthCheckIntervalSeconds": 10,
    "FailoverRules": [
      {
        "Id": "primary-streaming",
        "PrimaryProviderId": "alpaca",
        "BackupProviderIds": ["polygon", "stocksharp"],
        "FailoverThreshold": 3,
        "RecoveryThreshold": 5,
        "MaxLatencyMs": 1000
      }
    ]
  }
}
```

### Degradation scoring

```json
{
  "ProviderDegradation": {
    "EvaluationIntervalSeconds": 30,
    "DegradationThreshold": 0.6,
    "LatencyThresholdMs": 200,
    "LatencyMaxMs": 2000,
    "ErrorRateThreshold": 0.05,
    "ErrorWindowSeconds": 300,
    "MaxReconnectsPerHour": 10,
    "ConnectionWeight": 0.35,
    "LatencyWeight": 0.25,
    "ErrorRateWeight": 0.25,
    "ReconnectWeight": 0.15
  }
}
```

### Credentials

Credentials are resolved from environment variables using double-underscore nesting:

```bash
export ALPACA__KEYID=your-key-id
export ALPACA__SECRETKEY=your-secret-key
export POLYGON__APIKEY=your-api-key
export TIINGO__TOKEN=your-token
```

---

## Best Practices

1. **Select providers by capability, then by priority and health**
   - Filter by required features using `ProviderCapabilities`.
   - Exclude providers that are degraded (`ProviderDegradationScorer.IsDegraded`).
   - Prefer lower priority value when multiple providers qualify.

2. **Use the composite pattern for failover**
   - `FailoverAwareMarketDataClient` for streaming: transparent, automatic provider switching.
   - `CompositeHistoricalDataProvider` for backfill: priority chain with rate-limit rotation.
   - Both re-subscribe/re-route automatically on provider failure.

3. **Monitor provider health at multiple levels**
   - `ConnectionHealthMonitor` for connection-level health (heartbeats, connectivity).
   - `ProviderLatencyService` for latency distribution tracking.
   - `ProviderDegradationScorer` for composite health scoring combining all signals.

4. **Implement new providers using the ProviderSdk contracts**
   - Implement `IMarketDataClient` (streaming), `IHistoricalDataProvider` (backfill), or `ISymbolSearchProvider` (search).
   - Add `[DataSource]` and `[ImplementsAdr]` attributes.
   - Override `IProviderMetadata` default implementations for accurate capability reporting.
   - Implement `IProviderModule` for custom DI registration.

5. **Close the loop on data quality**
   - Validate streaming adapter inputs with `ProviderDataQualityValidator` before collector ingress.
   - Use `DataGapAnalyzer` to detect missing data periods.
   - Trigger `DataGapRepair` for automated gap filling.
   - Score quality with `DataQualityMonitor` and emit metrics.
   - Re-score after repair and feed results into dashboards.

6. **Publish catalog metadata for UI/ops**
   - Use `DataSourceRegistry.Sources` and `IProviderMetadata` so UI components consume normalized provider metadata.
   - `ProviderCapabilities.ToDictionary()` converts capabilities to JSON for API responses.

---

## Migration Notes (v2.1 -> v3.0)

- Added documentation of concrete streaming, historical, and symbol search provider implementations.
- Documented the `StreamingFailoverService` and `FailoverAwareMarketDataClient` failover architecture with event-driven switching.
- Added `ProviderDegradationScorer` composite health scoring (weighted: connection 0.35, latency 0.25, errors 0.25, reconnects 0.15).
- Added `ProviderLatencyService` percentile histogram tracking.
- Documented the `IDataSource` / `DataSourceCapabilities` contract system alongside `IProviderMetadata` / `ProviderCapabilities`.
- Added `IProviderModule` and credential management (`CredentialValidator`, `ProviderCredentialField`).
- Added configuration examples for failover rules and degradation scoring.
- Added UI services (`ProviderManagementService`; `ProviderHealthService`, since removed) and API endpoint reference.
- Documented gap detection/repair pipeline (`DataGapAnalyzer`, `DataGapRepair`, `DataQualityMonitor`).
- Documented `PriorityBackfillQueue` and `BackfillWorkerService` for historical backfill job management.

## Migration Notes (v3.0 -> v3.1)

- Added provider base classes to the layered architecture diagram: `WebSocketProviderBase` (streaming), `BaseHistoricalDataProvider` (historical), `BaseSymbolSearchProvider` (symbol search).
- Added `BackfillProgressTracker` – real-time ETA and progress tracking for backfill jobs; available via `/api/backfill/status` endpoint.
- Added `ProviderSubscriptionRanges` utility for splitting large symbol lists into provider-compatible batches.
- Updated version and date.

## Migration Notes (v3.1 -> v3.2)

- Added the encrypted `IProviderCredentialStore` foundation and runtime `StoredProviderCredentialResolver`.
- Added the canonical provider connection API for listing, saving, verifying, and deleting provider credentials.
- Kept legacy `/api/credentials/*`, provider-credential validation/test, and Alpaca brokerage routes as compatibility wrappers over the shared store.
- Updated Alpaca paper verification to use the explicit Trading API endpoint `https://paper-api.alpaca.markets/v2/account`.

## Migration Notes (v3.2 -> v3.3)

- Moved legacy provider setup DTOs into shared contracts and routed `/api/providers/configure`
  through `ProviderSetupService`.
- Hardened provider setup so newly submitted secrets are written only to `IProviderCredentialStore`
  and never into legacy `DataSourceConfig` entries.
- Added `/api/provider-routing/connections`, `/api/provider-routing/bindings`,
  `/api/provider-routing/trust-snapshots`, and `/api/provider-routing/preview` endpoint mappings.
- Seeded provider-routing connections and bindings from setup so configured providers are visible
  to route previews and trust snapshots immediately.

## Migration Notes (v3.3 -> v3.4)

- Added secret-safe `WebSocketConnectionDiagnostics` and explicit streaming lifecycle states to `WebSocketConnectionManager`.
- Added `ProviderDataQualityValidator` for provider-boundary trade and quote checks.
- Routed Alpaca streaming trade and quote messages through the boundary validator before collector ingress.
- Hardened `FailoverAwareMarketDataClient` so duplicate per-symbol trade/depth subscription requests return the existing subscription ID instead of creating duplicate upstream provider subscriptions.

## Migration Notes (v3.4 -> v3.5)

- Extended `SubscriptionManager` with subscription status, last-message timestamps, last-error text, recovery-attempt counts, and optional request-source metadata.
- Added `ValidateSubscriptionRequest(...)`, `SubscribeOrGetExisting(...)`, `RecordMessageReceived(...)`, `RecordSubscriptionError(...)`, `RecordRecoveryAttempt(...)`, and `GetStaleSubscriptions(...)` for reconnect/failover-safe subscription supervision.
- Kept the existing `Subscribe(...)` behavior intact for providers that intentionally maintain separate per-caller subscription IDs.

## Migration Notes (v3.5 -> v3.6)

- Moved `ProviderLatencyService`, provider latency summary records, `ProviderMetricsStatus`, and
  `ProviderMetrics` from Application monitoring into `Meridian.DataIntegration.Monitoring`.
- Moved `ConnectionHealthMonitor`, connection-health config/snapshot/status records,
  `ProviderDegradationScorer`, provider degradation score/event/reason records, and degradation
  delta helpers into `Meridian.DataIntegration.Monitoring`.
- Moved `ProviderDegradationConfig`, provider degradation calibration datasets/snapshots, kernel
  calibration policies, governance workflow service, and calibration report writer into
  `Meridian.DataIntegration.Monitoring`.
- Moved `ClockSkewEstimator`, `SpreadMonitor`, `DataLossAccounting`, and their provider
  data-quality evidence records into `Meridian.DataIntegration.Monitoring`.
- Moved `SchemaValidationService` and stored market-event schema compatibility result records into
  `Meridian.DataIntegration.Monitoring`.
- Kept provider calibration command and status endpoint composition in Application as consumers of
  the Data Integration-owned provider telemetry, health, scoring, calibration, and data-quality
  evidence models.

## Migration Notes (v3.6 -> v3.7)

- Added the historical backfill ordering, checkpoint/resume, priority queue, and gap-remediation
  contract that links architecture guidance to the canonical provider backfill operator runbook.
- Clarified that current auto-remediation is guardrail automation with retained SLA classification
  metadata and status projection, while cross-provider SLA closure still requires retained execution,
  validation-signal, and follow-up quality evidence plus later governance timer enforcement.

## Migration Notes (v3.7 -> v3.8)

- Replaced callback-based connection-health timers with time-provider-backed `PeriodicTimer` loops
  and serialized heartbeat scans.
- Added generation-safe active probes, a per-connection in-flight guard, configurable bounded
  `PingSender` callback concurrency, and timeout/cancellation handling that observes late faults.
- Added coordinated synchronous/asynchronous disposal so cooperative probes are drained while
  non-cooperative provider callbacks cannot hold monitor shutdown open indefinitely.

## Migration Notes (v3.8 -> v3.9)

- Account capabilities (order execution, execution history, balances, positions, cash transactions,
  bank statements, reconciliation feed) are declared by the adapter types in
  `ProviderAccountCapabilityCatalog`. Brokerage families are read from the gateway and account-sync
  types the adapter catalog names. Optional reads require a `BrokerageAccountReads` declaration
  validated against the implementing contract. Plaid and Interactive Brokers Flex use explicit
  client and connector entries. For known families these declarations bound the generic registry
  and connection type. A legacy type assumption stays unverified in the account evidence.
  `ProviderConnectionEntitlementReportBuilder` attaches evidence to each scoped account, excluding
  conflicting paper and live environments. Its output has no role in order admission.
- `SettlementStatus`, `MarginAndFinancing`, `MarginRequirements`, `FinancingTerms`,
  `SecuritiesBorrow`, `BorrowAvailability` and `CollateralHoldings` are declared and reported only
  (`ProviderSafetyModes.IsReportedOnly`). They come from the ordinary account read, are never assumed
  from a connection type, cannot be requested by a template, and no caller routes by them. The
  entitlement report is their only consumer.
  Each reported figure belongs to one kind: `MarginAndFinancing` is the loan amount alone. No adapter
  declares `FinancingTerms` until one reads a limit, rate or maturity.
- `ProviderHistoricalAccessLog` keeps the vendor's last answer and last refusal (401, 402, 403, or a refusal
  in the response body) per connection and kind of historical request, in memory. `BaseHistoricalDataProvider` writes it; the
  entitlement report reads it. It changes no retry, failover or health status. A provider that can refuse
  inside a success response overrides `RefusesInResponseBody` and calls `RecordHistoricalAccess` itself.
  A successful response establishes access to the requested history only. It cannot verify a WebSocket
  subscription. A valid empty result can establish that the vendor answered. A rejected page cannot.
- Alpaca separates IEX, SIP, BOATS and OTC history. SIP requests with no explicit end use the provider
  cutoff. For explicit ends the report distinguishes ranges ending at least 15 minutes before the request
  from ranges ending later. Meridian uses the final HTTP attempt after quota waits and retries. A range
  crossing the boundary in flight has its own entry. This describes what was requested. It imposes no
  waiting period and infers no subscription tier. An older SIP response cannot clear a refusal for a
  recent range.
- Polygon separates daily and intraday bars and identifies delayed answers. Both adapters record the
  receipt time of the final response once the requested pages pass validation. A slow local write cannot
  turn an earlier answer into recovery from a later refusal. Check each feed's timestamp. If any finding
  is over 24 hours old or dated in the future, the report marks the capability's evidence as stale.
- Polygon setup and historical availability check the [ticker overview](https://massive.com/docs/rest/stocks/tickers/ticker-overview)
  response for AAPL. Alpaca historical availability checks its AAPL bar response. A successful reference
  lookup or availability check cannot clear a refusal for a historical request.
- Before saving SIP through the connection settings, Meridian checks the selected account and its
  [single-symbol latest trade](https://docs.alpaca.markets/us/reference/stocklatesttradesingle-1)
  response for AAPL. The trade can be old when the market is closed or quiet. A timestamp alone,
  a different symbol or an incomplete response leaves access unverified. This checks one REST read.
  Check WebSocket authentication, channel acknowledgments and delivery separately.
- For Polygon symbol details, `RetrievedAt` records when Meridian read the response. `LastUpdated`
  stays empty when the source supplies no update time. A current response can contain stale
  fundamentals. Verify the effective share count independently before using market capitalization
  across a split. See [Massive's ticker-data notice](https://massive-status.com/incidents/w65t0jlgttdr).
  `SharesOutstanding` holds the share-class count. `WeightedSharesOutstanding` is reported separately.
  The issuer's `Cik` cannot supply a CUSIP. Share-class and composite FIGIs have separate fields.
- `ProviderConnectionCapabilitySupport` applies the declarations, so the router, the capability
  report, the institution view and connection templates agree.
- `GET /api/provider-routing/connection-entitlements` sets each capability's configuration beside
  what the institution last reported for the linked accounts.
