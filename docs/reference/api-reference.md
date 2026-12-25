---
title: API Reference
status: active
owner: core-team
reviewed: 2026-12-16
audience: developers-and-operators
---

# API Reference

This section describes how API documentation is generated, where to find the key namespaces, and how to keep the published API surface up to date.

## How API docs are generated

API pages are generated from XML documentation comments in the .NET projects and built with DocFX.

### Prerequisites

- .NET SDK (matching the repository's target framework)
- DocFX CLI installed and available on `PATH`

### Build API docs

```bash
docfx docfx.json
```

### Serve locally for preview

```bash
docfx docfx.json --serve
```

## API map

Use this map as a starting point before diving into generated type/member pages.

### Domain layer

- `TradeDataCollector` - Tick-by-tick trade processing with sequence validation.
- `MarketDepthCollector` - L2 order book maintenance with integrity checks.
- `QuoteCollector` - BBO cache and quote event emission.
- `SymbolSubscriptionTracker` - Thread-safe subscription management base class.

### Application layer

- `EventPipeline` - Bounded channel for event routing.
- `EventPipelinePolicy` - Shared bounded-channel policy configuration.
- `ConfigurationService` - Wizard, auto-config, validation, and reload lifecycle.
- `PrometheusMetrics` - Prometheus metrics export; the status, health and `/metrics` routes are mapped by
  `StatusEndpoints` in `Meridian.Ui.Shared`.
- `BackfillCoordinator` and `HistoricalBackfillService` - Historical backfill orchestration.

### Storage and archival layer

- `JsonlStorageSink` - JSONL persistence under the configured storage policy.
- `ParquetStorageSink` - Optional columnar sink; select it through `Storage.Sinks` (for example,
  `["jsonl", "parquet"]`) or the compatibility `Storage.EnableParquetSink` setting. The config list
  maps to runtime `StorageOptions.ActiveSinks`; see
  [`StorageConfigExtensions`](../../src/Meridian.Storage/Config/StorageConfigExtensions.cs).
- `TierMigrationService` - Hot/warm/cold storage tier migration.
- `WriteAheadLog` - Crash-safe persistence with transaction semantics.
- `ArchivalStorageService` - WAL-backed archival writes with checksums.
- `CompressionProfileManager` - Compression profile selection (LZ4/ZSTD/Gzip).
- `AnalysisExportService` - Analysis-oriented export profiles.
- `AnalysisQualityReport` - Pre-export quality checks and reporting.

### Infrastructure layer

#### Streaming providers

- `IBMarketDataClient` - Interactive Brokers streaming client (IBAPI build flag).
- `AlpacaMarketDataClient` - Alpaca WebSocket client.
- `PolygonMarketDataClient` - Polygon WebSocket streaming client (trades and quotes; no L2 depth).

#### Historical providers

- `AlpacaHistoricalDataProvider` - Alpaca REST OHLCV bars.
- `YahooFinanceHistoricalDataProvider` - Yahoo Finance EOD data.
- `StooqHistoricalDataProvider` - Stooq EOD data.
- `NasdaqDataLinkHistoricalDataProvider` - Nasdaq Data Link (Quandl).
- `AlphaVantageHistoricalDataProvider` - Alpha Vantage intraday data.
- `FinnhubHistoricalDataProvider` - Finnhub historical fundamentals/market data.
- `TiingoHistoricalDataProvider` - Tiingo premium market data.
- `PolygonHistoricalDataProvider` - Polygon aggregated historical data.
- `IBHistoricalDataProvider` - Interactive Brokers historical data.
- `CompositeHistoricalDataProvider` - Provider failover and fallback orchestration.
- `BaseHistoricalDataProvider` - Shared HTTP/retry/rate-limit base implementation.

#### Symbol discovery and normalization

- `AlpacaSymbolSearchProvider` - Symbol search via Alpaca.
- `FinnhubSymbolSearchProvider` - Global symbol search via Finnhub.
- `PolygonSymbolSearchProvider` - US equities symbol search via Polygon.
- `OpenFigiSymbolResolver` - Cross-provider symbol normalization via OpenFIGI.
- `SymbolNormalization` - Canonical symbol/venue normalization utilities.

#### Infrastructure utilities

- `HttpResponseHandler` - Centralized API error handling and response parsing.
- `CredentialValidator` - API credential and configuration validation.

### Lean integration

These optional types are excluded from the host's default build. See
[Lean Integration](../integrations/lean-integration.md) for `EnableLeanIntegration=true`, data-path
compatibility, and the separate Lean-host verification requirements.

- `MeridianTradeData` - Lean `BaseData` implementation for trades.
- `MeridianQuoteData` - Lean `BaseData` implementation for quotes.
- `MeridianDataProvider` - Lean `IDataProvider` integration.

### F# domain library

- `MarketEvents` - Type-safe discriminated unions for domain events.
- `ValidationPipeline` - Railway-oriented validation and error accumulation.
- `Spread`/`Imbalance`/`Aggregations` - Pure calculation modules.
- `Transforms` - Functional stream transformation pipeline.

## REST API Endpoints

The application exposes a REST API when running with `--mode desktop`. All `/api/*` endpoints require an API key when `MDC_API_KEY` is set, except requests already authenticated by a browser login session (the workstation UI authenticates with the session cookie + CSRF token instead of an API key). Swagger UI is available at `/swagger`; the host enables it in every environment, not only in development.

### Authentication

Set the `MDC_API_KEY` environment variable to enable API-key authentication for out-of-band clients (scripts, service-to-service calls). Pass the key via:
- `X-Api-Key` header (the only accepted transport — query-string keys are rejected to avoid leakage via URLs, logs, and browser history)

The lifecycle probes and scrape path `/healthz`, `/ready`, `/readyz`, `/live`, `/livez`, `/startup`,
`/startupz` and `/metrics` are always exempt (exact match, apart from a trailing slash). `/health`
and the `/api/health/*` routes are not.

#### What a key is allowed to do

Authenticating a key is not the same as authorizing it. Most `/api/*` routes declare a permission, and
a caller that carries no permissions is refused by those routes even with a valid key. A validated key
therefore carries a role, named by `MDC_API_KEY_ROLE`:

| Value | Effect |
| --- | --- |
| unset or `ReadOnly` | The key carries `ReadOnly`, which holds `ViewMarketData`, `ViewHistoricalData`, `ViewAnalytics` and `ViewStrategies`. An unscoped key can read live and historical market data and analytics, but cannot reach ledger, reporting, fund or security-master surfaces. It is also method-capped — see below. Note that `ViewHistoricalData` is accepted by the `/api/storage/*` reads, so a `ReadOnly` key can see storage statistics and on-disk layout, including absolute host paths from `GET /api/storage/symbol/{symbol}/path`; give a key `ReadOnly` only where that is acceptable. `ViewStrategies` reaches the `/api/lean/*` reads, which are not tenant-scoped and disclose the deployment's Lean installation path and data directory, its algorithm source listing, auto-export destination and last error, and backtest history, status and results. Strategy-run reads themselves sit under the tenant-scoped `/api/workstation` surface described below and stay out of a key's reach, but the Lean integration surface does not — weigh that before giving a key `ReadOnly`. |
| `Analysis` or `Executive` | Both hold `ReadOnly`'s four permissions plus `ExportData`, `ViewSecurityMaster`, `ViewDirectLending`, `ViewReporting`, `ViewPrivateCapitalRecords` and `ViewOptionAssessments`; `Executive` adds `ViewTrades`. Neither holds any `Manage`, `Modify`, `Execute` or `Admin` permission, so both are method-capped alongside `ReadOnly` — see below. |
| another role name (`Admin`, `TradeDesk`, `Accounting`, …) | The key carries that role's permissions, with no method cap. Match it to what the calling script actually needs. |
| anything else | Requests are refused with `503` rather than quietly falling back, so a typo surfaces instead of applying a permission set nobody chose. Only role **names** are accepted — a numeric value is rejected, because `Admin` is the zero value and `0` would otherwise resolve to full administrator. |

##### The method cap on read-only roles

`ReadOnly`, `Analysis` and `Executive` are the built-in roles whose permission sets carry no `Manage`,
`Modify`, `Execute` or `Admin` permission at all. A principal carrying any of them — an API key or an
optional-mode anonymous caller — is restricted to `GET`, `HEAD` and `OPTIONS`, with three exceptions.
Anything else outside the safe methods is refused with `403` before the route's own permission check
runs, and the message names the variable to change.

The first exception is a route that declares `ExportData`, because `Analysis` and `Executive` are
granted that permission outright and the export routes are `POST` only because they accept a request
body.

The second is a route that carries an explicit **non-mutating declaration**. Some reads cannot fit
their query in a URL, so they are `POST` while changing nothing. Each such route states why, per
route, after its handler was read — the declaration is a claim about that handler, never a
convention applied to a path prefix. The table below lists a selection of these routes; it is not
the full set. Other declarations cover the replay pause, resume, seek and speed commands, the
money-market-fund search, the option screen and option-assessment preview, the private-capital
unit-register and capital-call previews, the fund-capital previews, Strategy Builder validation,
backtest and discovery, the runs portfolio study, the table-view export and the classification
preview. Search `src/` for `.DeclareNonMutating(` for the authoritative list.

| Route | Why it is a read | Permission it still enforces |
| --- | --- | --- |
| `POST /api/workstation/data/query` | `SqlStatementGuard` admits one `SELECT`-family statement with no embedded semicolon and a blocked-keyword list. | `ViewHistoricalData` |
| `POST /api/workstation/evidence/vault/search` | Evidence-vault lookup by linkage criteria; the handler only reads, through `IEvidenceArtifactStore.FindByLinkageAsync`. | `ViewReporting`, plus workstation tenant scope |
| `POST /api/alignment/preview` | Computes an alignment summary and up to 20 sample rows from stored provider data. | `ViewHistoricalData` |
| `POST /api/alignment/create` | Returns the complete bounded result for client-side export. | `ViewHistoricalData` |
| `POST /api/workstation/runs/compare` | Compares retained strategy runs through `StrategyRunComparisonService`, which holds only the run read service. | `ViewStrategies` or `ManageStrategies` |
| `POST /api/workstation/runs/diff` | Diffs two retained runs by the same read path. | `ViewStrategies` or `ManageStrategies` |
| `POST /api/security-master/resolve` | Resolves one record through `ISecurityMasterQueryService.GetByIdentifierAsync`; the body carries the identifier kind, value, provider and as-of. | `ViewSecurityMaster` or `ModifySecurityMaster` |
| `POST /api/security-master/search` | Search through `ISecurityMasterQueryService.SearchAsync`; the body carries the query because it has several optional filters. A blank `query` browses every security by display name, with `take` limited to 1–500; `assetClass` narrows either form and returns `400` for an unknown class. | `ViewSecurityMaster` or `ModifySecurityMaster` |
| `POST /api/workstation/strategy/designer/validate` | Normalizes and validates the posted document in memory; `StrategyDesignService` holds only a field catalog and templates. | `ViewStrategies` or `ManageStrategies` |
| `POST /api/workstation/strategy/designer/preview` | Previews the posted document in memory. Saving a design is a separate route. | `ViewStrategies` or `ManageStrategies` |
| `POST /api/workstation/strategy/engine/validate-run` | Validates a posted run request against the engine registry; it does not start or record a run. | `ViewStrategies` or `ManageStrategies` |
| `POST /api/strategies/covered-call/chain-preview` | Fetches the option chain, filters in memory and returns a projection, never touching the run channel. | `ViewStrategies` or `ManageStrategies` |
| `POST /api/fund-structure/reporting/templates/render` | Resolves the template, evaluates the grids through `ReportWriterGridEngine` in memory and returns a DTO; `ReportTemplateRegistryService.Render` persists nothing. The body carries the template id, parameters, grid definitions and dataset rows. | `ViewReporting`, `ManageReporting`, `ApproveReporting`, `DeliverReporting` or `AdminMaintenance` |

The declaration only lifts the method cap; it grants nothing, as the last column shows. A capped
principal reaches one of these routes only when it also holds that route's permission, so `ReadOnly`
can run the data query but not the evidence-vault search. An undeclared non-safe route stays refused,
so the failure mode of a forgotten declaration is a lost capability rather than a reopened mutation.

The third is a route that carries an **independent-authentication declaration**: it authenticates
its own caller in the handler, so the cap would be judging the wrong principal. Inbound callbacks
and token exchanges use it — the Plaid webhook, the secure-reporting delivery receipt (HMAC
headers), the external report recipient's grant exchange (one-use token) and the loopback
lifecycle shutdown (supervisor token or `AdminMaintenance`). Search `src/` for
`.DeclareIndependentAuthentication(` for the authoritative list.

Query-style `POST` routes whose permission no capped role holds — the `Validate` and `Preview` routes
declaring `ManageStorage`, `ManageCredentials`, `ModifyConfig`, `AdminMaintenance` or a `Manage`
permission — deliberately carry no declaration. The cap never reaches them, so declaring one would add
the risk of a mis-read handler for no capability gained.

The cap exists because a handful of legacy routes mutate process-local state while declaring only a
view permission — `POST /api/replay/start` and `POST /api/sampling/create` both declare
`ViewHistoricalData`, which all three roles hold. Without the cap, naming one of these
roles would hand an unauthenticated or out-of-band caller those commands. It applies to the
**resolved role**, not to the posture that resolved it, so both non-session principals behave
identically.

The cap does not apply to a logged-in operator session: a signed-in `Analysis` user is governed by
route permissions alone.

Scripts that mutate configuration or read governed data need a role that holds the relevant
permission — for example `POST /api/symbols/add` requires `ModifyConfig` and `POST /api/backfill/run`
requires `TriggerBackfill`, so a `ReadOnly` key is refused by both. A method-capped role is refused
those regardless of permission.

Two families stay out of reach of a key, because a role is not an operator and a key carries no
tenant:

- **Routes declaring an operator session** — workflow presets, saved explorer views, first-run
  acknowledgements (`GET /api/workstation/first-run`, `POST /api/workstation/first-run/outcomes/complete`)
  and the desktop launcher. These identify their data by the calling operator, and a key is one
  shared credential with no operator behind it.
- **The tenant-scoped `/api/workstation` route group** — those routes require a tenant scope, which a
  validated key is never given. Strategy-run reads live here, so a key holding `ViewStrategies` still
  cannot reach them; read governed data through the API routes outside this surface instead.

Neither is a blanket rule about the `/api/workstation` path prefix, and one route in particular is an
exception worth knowing: **`POST /api/workstation/first-run/complete` is gated by `AdminMaintenance`
rather than by session or tenant**, so a key configured with a role holding that permission can
complete first-run setup and provision sample data, recorded against the `api-key` actor. Give a key
`Admin` only where that is intended. The first-run and desktop-launcher routes are mapped outside the
tenant-scoped group, so tenant scope does not stand in front of them.

**Example:**

```bash
curl -H "X-Api-Key: your-api-key" http://localhost:8080/api/status
```

When authentication fails, the API returns `401 Unauthorized` with an RFC 7807 problem body
(`application/problem+json`):

```json
{
  "type": "https://meridian.io/errors/unauthorized",
  "title": "Authentication Required",
  "status": 401,
  "detail": "Provide a valid API key using the X-Api-Key header.",
  "instance": "/api/status",
  "traceId": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
  "timestamp": "2026-12-16T14:30:00+00:00"
}
```

### Rate Limiting

- **Global**: applies to `/api/` paths only. A signed-in user gets 600 `GET`/`HEAD` requests and,
  counted separately, 120 other requests per minute across all of their sessions. An API key, or a
  client IP without a valid session, gets 120 requests per minute. A refusal carries `Retry-After`, `X-RateLimit-Limit` and
  `X-RateLimit-Remaining`.
- **`mutation` policy**: 10 requests per minute per client IP (not per key), with a queue of 2. It
  applies only to routes that opt in with `.RequireRateLimiting`, not to every `POST`, `PUT` or
  `DELETE`.
- **`direct-lending-mutation` policy**: direct-lending mutations use 20 requests per minute, counted
  per signed-in actor (per IP when there is no actor), with no queue.
- **`login` policy**: the sign-in route allows 10 attempts per minute per IP, with no queue.

When rate-limited, the API returns `429 Too Many Requests` with a `Retry-After` header. Explicit
development and test hosts outside production, packaged and customer postures can bypass every limit
with `MDC_DISABLE_RATE_LIMIT=true`.

### Common Usage Examples

**Check system status:**

```bash
curl http://localhost:8080/api/status
```

```json
{
  "isConnected": true,
  "timestampUtc": "2026-12-16T14:30:00+00:00",
  "uptime": "02:15:30",
  "metrics": {
    "published": 184220,
    "dropped": 0,
    "integrity": 2,
    "historicalBars": 0,
    "eventsPerSecond": 42.3,
    "dropRate": 0
  },
  "pipeline": {
    "publishedCount": 184220,
    "droppedCount": 0,
    "consumedCount": 184218,
    "currentQueueSize": 2
  }
}
```

The sample is trimmed. `metrics` and `pipeline` carry more counters, and `degradedMode` reports
whether market data is simulated and which stores do not persist; it is `null` when the host does not
evaluate degraded modes, which does not mean the host is healthy. The full shape is `StatusResponse`
in `src/Meridian.Contracts/Api/StatusModels.cs`.

**Add a symbol to monitoring:**

```bash
curl -X POST http://localhost:8080/api/symbols/add \
  -H "Content-Type: application/json" \
  -H "X-Api-Key: your-key" \
  -d '{"symbol": "AAPL"}'
```

`/api/symbols/add` takes one `symbol` (and an optional `provider`); an empty symbol returns `400`.
To add several at once, post `{"symbols": ["AAPL", "MSFT", "GOOGL"]}` to `/api/symbols/bulk-add`.

**Get live quote for a symbol:**

```bash
curl http://localhost:8080/api/data/quotes/SPY
```

**Run a historical backfill:**

```bash
cat <<'JSON' > /tmp/backfill-request.json
{
  "provider": "stooq",
  "symbols": ["SPY", "AAPL"],
  "from": "2024-01-01",
  "to": "2024-01-31"
}
JSON
curl -X POST http://localhost:8080/api/backfill/run \
  -H "Content-Type: application/json" \
  -H "X-Api-Key: your-key" \
  --data-binary @/tmp/backfill-request.json
```

### Fund Structure: `GET /api/fund-structure/cash-flow-view`

For `scopeKind=LedgerGroup`, `ledgerGroupId` now uses the shared `LedgerGroupId` normalization contract:

- leading/trailing whitespace is trimmed before lookup
- blank values are rejected with HTTP `400`
- only letters, digits, `-`, `_`, `.`, and `:` are valid characters
- invalid values are rejected with HTTP `400`

Grouping in application services uses the same normalization path so endpoint filtering and
accounting-view ledger grouping resolve IDs consistently.

**Check data quality for a symbol:**

```bash
curl http://localhost:8080/api/storage/quality/symbol/SPY
```

### Error Responses

The shared error helpers return RFC 7807 problem details (`application/problem+json`) with `type`,
`title`, `status`, `detail` and `instance`, plus the extensions `traceId`, `timestamp` and, where
the helper sets one, a numeric `errorCode`. Validation failures add an `errors` map. See the `401`
sample under [Authentication](#authentication) and `ApiProblemDetails` in
`src/Meridian.Ui.Shared/Endpoints/ProblemDetails/`.

Not every route uses the shared helpers. Many handlers return their own bodies, such as `{ "error":
"..." }` or `{ "code": "...", "error": "..." }`, and some report a refusal inside a `200` response.
Read the route's own section or its handler before you parse an error body in a script; the
[High-Consequence API Contracts](high-consequence-api-contracts.md) page documents the bodies of the
routes where this matters most.

| HTTP Status | Meaning |
|-------------|---------|
| `400` | Bad request — invalid parameters or payload |
| `401` | Unauthorized — missing or invalid API key or session |
| `403` | Forbidden — the caller lacks the permission, role or scope, or a method-capped role sent a non-safe method |
| `404` | Not found — symbol or resource does not exist |
| `409` | Conflict — stale version, invalid state transition or a competing operation |
| `422` | Unprocessable — the request is valid but the domain rejects it (for example a missing rate fixing) |
| `429` | Too many requests — rate limit exceeded |
| `500` | Internal server error — unexpected failure |
| `501` | Not implemented — the service behind the route is not registered in this host |
| `503` | Service unavailable — a dependency or authority the route needs is unavailable |

### Endpoint Groups

| Tag | Count | Description |
|-----|-------|-------------|
| Configuration | 14 | Config CRUD, data source management, derivatives |
| Backfill | 5 | Historical data backfill execution, preview, progress |
| Backfill Checkpoints | 3 | Job checkpoint retrieval and resume |
| Historical Data | 2 | Stored historical data query and date-range lookup |
| Ingestion Jobs | 2 | Resumable ingestion job listing and summary |
| Packaging | 6 | Portable data package creation, import, validation, listing |
| Maintenance | 19 | Archive maintenance schedules, executions, status, presets |
| Providers | 8 | Provider status, metrics, catalog, comparison, latency |
| Options | 7 | Options chains, expirations, strikes, quotes, refresh, provider status |
| Execution | 21 | Execution blotter, keyed position actions, session continuity, orders, health, audit, controls |
| Failover | 7 | Failover rules, health, force failover |
| Interactive Brokers | 3 | IB-specific status, error codes, API limits |
| Symbol Mapping | 5 | Cross-provider symbol mappings, CSV import |
| Live Data | 6 | Real-time trades, quotes, order book, order flow |
| Symbols | 15 | Symbol CRUD, bulk operations, search, statistics |
| Storage | 19 | Storage stats, health, tiers, search, catalog |
| Storage Quality | 9 | Data quality scores, alerts, trends, anomalies |
| Quality Drops | 2 | Pipeline dropped event audit statistics |
| Health | 12 | System health, Kubernetes probes, Prometheus metrics, SSE |

### High-Risk Operational and Security Surfaces

For reconciliation, posting, close and provider acquisition, the
[High-Consequence API Contracts](high-consequence-api-contracts.md) page gives the permission each
handler enforces, its request and response types, and its refusal outcomes. Some of these
refusals return `200` with a status body.

These routes are prioritized for operator hardening, permission checks, and mutation-rate-limit monitoring.

#### Path-First Validation Index (Area 5 Priority)

This table is intentionally **path-first** to support API documentation validation tooling.

| Path | Method | Surface | Operational/Security Notes |
|---|---|---|---|
| `/api/ledger/journal-automation/dividend-intake` | POST | Ledger Automation | Runs dividend intake into governed manual journal drafts; requires fund-scoped write tenant permission and mutation rate limiting. |
| `/api/ledger/journal-automation/fee-accrual-intake` | POST | Ledger Automation | Runs fee-accrual intake into governed manual journal drafts; requires fund-scoped write tenant permission and mutation rate limiting. |
| `/api/projections/{projectionRunId:guid}/flows` | GET | Direct Lending | Returns projection cash-flow detail for a projection run. |
| `/api/journals/{journalEntryId:guid}/post` | POST | Direct Lending | Posts pending journal entries to direct-lending ledger surfaces. |
| `/api/reconciliation/{runId:guid}/results` | GET | Direct Lending | Returns reconciliation run results for operator review. |
| `/api/reconciliation/exceptions` | GET | Direct Lending | Lists unresolved reconciliation exceptions requiring action. |
| `/api/reconciliation/exceptions/{exceptionId:guid}/resolve` | POST | Direct Lending | Resolves reconciliation exceptions (governed mutation route). |
| `/api/servicer-reports` | POST | Direct Lending | Creates servicer report batch import records. |
| `/api/servicer-reports/{batchId:guid}` | GET | Direct Lending | Returns servicer report batch summary/status. |
| `/api/servicer-reports/{batchId:guid}/position-lines` | GET | Direct Lending | Returns imported position-line records for a batch. |
| `/api/servicer-reports/{batchId:guid}/transaction-lines` | GET | Direct Lending | Returns imported transaction-line records for a batch. |
| `/api/loans/rebuild-all` | POST | Direct Lending | Triggers portfolio-wide loan snapshot rebuild. |
| `/api/loans/rebuild-checkpoints` | GET | Direct Lending | Reads rebuild checkpoint posture before triggering rebuild mutation. |
| `/api/loans/portfolio` | GET | Direct Lending | Reads aggregated direct-lending portfolio posture. |
| `/api/loans/index-fixings` | POST | Direct Lending | Records or revises a benchmark fixing in a declared unit (insert-only revisions); requires ManageDirectLending, fund-scoped write tenant and mutation rate limiting. |
| `/api/loans/index-fixings` | GET | Direct Lending | Lists effective fixings, filtered by `index`, `from`, `to`. |
| `/api/loans/{loanId:guid}/rate-resets/scheduled` | POST | Direct Lending | Applies a scheduled floating-rate reset from the fixing store; returns 422 when the fixing is missing (fail closed). |
| `/api/loans/{loanId:guid}/pik/capitalizations` | POST | Direct Lending | Capitalizes accrued PIK interest into principal on a policy date (Dr LoanPrincipal / Cr PikInterestReceivable). |
| `/api/loans/{loanId:guid}/schedules/servicing` | GET | Direct Lending | Previews reset dates (with fixing availability) and PIK capitalization dates in a window of up to 3,660 days. |
| `/api/security-master/corporate-actions/ingest` | POST | Security Master | Runs provider-backed corporate-action ingest across mastered tickers; requires Security Master mutation permission and returns retained ingest evidence. |

### Fixed assets and depreciation

`GET /api/ledger/fixed-assets/depreciation?fundProfileId=&ledgerBookId=` returns a book's assets with recorded,
posted and awaiting depreciation, its schedule and its runs. `POST /api/ledger/fixed-assets` registers an asset, or
records its retirement or earlier depreciation. `POST /api/ledger/fixed-assets/depreciation/preview` writes nothing
and returns each run with a `fingerprint`; `POST .../depreciation/schedules` retains the schedule for that
fingerprint and returns `409 DEPRECIATION_PREVIEW_STALE` when an amount changed.
`POST .../depreciation/schedules/{scheduleId}/run` creates drafts for due runs, which still need approval.
See [Fixed assets](../operators/fixed-assets.md).

### Journal file import

`POST /api/ledger/journal-file-import/preview` stages a journal-line file (delimited text or `.xlsx`) for an explicit fund,
ledger book, legal entity and accounting basis under a `journal-file-profile.v1` profile and returns `journal-file-preview.v1`: per-journal New / Duplicate /
Correction / Invalid results, issues, per-currency control totals, unmapped accounts, columns not
imported, a formula-neutralised rejected-rows CSV, `profileRetained`, `sourceNotes` and
`possibleDuplicates` (new journals identical to ones imported under another source namespace). It writes nothing.
`POST /api/ledger/journal-file-import/accept` takes the same request plus the reviewed
`expectedPreviewFingerprint` (and an optional journal selection). It returns `409` if anything changed,
and otherwise retains a receipt and creates ordinary workbench drafts that still need approval before posting.
`GET /api/ledger/journal-file-import/profiles` lists a fund's saved profiles, and
`GET` or `PUT /api/ledger/journal-file-import/profiles/{profileId}` reads one revision or saves the next.
`PUT` needs `expectedRevision` and returns `409` when another revision was saved in between.
`POST /api/ledger/journal-file-import/inspect` returns a file's columns and first rows and keeps nothing.
`GET /api/ledger/journal-file-import/receipts` lists past acceptances of one ledger book, newest first.
`GET /api/ledger/journal-file-import/profiles/general-ledger-v1` returns the built-in profile for
re-importing `general-ledger.v1.csv`. See [Journal file import](../operators/journal-file-import.md).

### General-ledger interchange export

`GET /api/ledger/books/{ledgerBookId:guid}/periods/{periodId:guid}/exports/general-ledger` downloads
`general-ledger.v1-{periodId}.zip` containing journal-line CSV/XLSX/Parquet, `symbol-pnl.v1.csv` and
JSON, and `manifest.json`. The manifest records the exact book/period/version/status, source hash,
decimal-text debit/credit totals and variance, currency-evidence gaps, evidence references, and each
artifact's SHA-256. XLSX cells are text to preserve every decimal digit; Parquet money columns are
exact decimal types. CSV formula-looking text is apostrophe-prefixed. This is a neutral versioned
schema, not a vendor-specific import promise or a close/tax certification.

An authenticated session with ledger-report read permission, `ExportData`, and retained tenant/company
ownership is required. Approved mark reads additionally require Security Master view/modify permission.
An optional `closePriceSnapshotId` pins an independently approved close revision; otherwise the
latest exact account/book/period-end revision must be approved. Canonical disposal history supplies
realized results. Historical full lot snapshots plus approved same-currency common-equity marks
can establish unrealized results; absent/inconsistent operands appear as unavailable with reasons,
never inferred zeroes. No posting or external delivery is performed. Downloads are bounded to
100,000 journal lines/history rows, return `Cache-Control: no-store` and
`X-Ledger-Snapshot-Sha256`, and require a consistent snapshot-capable store (`501` otherwise).
Inaccessible ownership returns `403`. A source returning no matching captured period yields `404`;
PostgreSQL validation of an absent or incompatible period, and other invalid or inconsistent
captured financial evidence, returns `409`.

### Investor capital posting workpaper

`GET /api/ledger/private-capital/posting-workpaper?ledgerBookId={guid}` returns a
`CapitalPostingWorkpaperDto` for one legal entity's ledger book. The service resolves the
fund and entity from the book and checks the caller's tenant and company against the fund's
registered owner. It requires `AdminMaintenance` or `ManageDirectLending`.

Inspect the draft and journal identifiers, status, evidenced currency and issue on each row.
Currency totals report signed pending activity, posted activity, posted equity movement and
the difference between posted equity movement and posted activity. Decimal amounts are JSON
strings. Review `isComplete` and the row exceptions before using a subtotal.
[Operator procedure](../operators/capital-posting-workpaper.md)

### Investor unit registers

Routes under `/api/ledger/private-capital/unit-registers?ledgerBookId={guid}` retain a share class's
dealings, distributions and investor statements. They use the same book, tenant and permission
checks as the posting workpaper. Reads accept `asOf` (ownership date) and `knownAt` (only events
recorded by then).

Commands carry a `commandId` and `expectedRevision`. Repeating a command returns the current
register. A stale revision, an incomplete valuation or a duplicate order returns `409`. Approval by
the proposer returns `403`. Decimal amounts are JSON strings. No route posts a journal or moves cash.

| Route | Effect |
| --- | --- |
| `GET …/{shareClassId}/ledger-tie-out` | Compares orders and distribution entitlements with posted journals. Each payable row carries `paid` and `outstanding`. |
| `POST …/{shareClassId}/activities/{activityId}/journal-drafts` | Prepares one journal draft per investor for an approved activity. |
| `POST …/{shareClassId}/payment-drafts` | Prepares the draft for a payment already made. Needs accepted bank evidence. |
| `POST /api/ledger/private-capital/unit-register-liquidity` | Builds the liquidity ladder from the book's registers and commitments. Retains nothing. |
| `GET …/{shareClassId}/ledger-valuation?valuationDate=` | Reads the class valuation lines for a dealing from posted journals, before that day's dealing. Basis `SingleClassBook`, `ClassAllocation` or `Unavailable` with a reason. |
| `GET /api/ledger/private-capital/unit-register-ledger-check` | Compares every dealing in effect with ledger net assets now. Optional `tolerance` (default one minor unit). A `Differs` row blocks statements that include it. |
| `GET /api/ledger/private-capital/nav-bridge?from=&to=` | Explains the change in book net assets between two closes by category and account. |
| `GET /api/ledger/private-capital/shadow-nav?shadowLedgerBookId=&asOf=` | Compares the book with a shadow book of the same tenant, company and currency. Optional `navTolerance` and `accountTolerance`. |

Draft routes return the existing draft when repeated. They return `409` for a closed period, a payment
above what is owed, or capital already posted or drafted elsewhere. The journal workbench checks each
draft against the register again and raises `manual-je.unit-register-source-required` when they differ.
[Operator procedure](../operators/investor-unit-register.md)

### Fiscal-year close plan

`GET /api/ledger/books/{ledgerBookId:guid}/fiscal-years/{fiscalYear:int}/close-plan` returns a
read-only `FiscalYearClosePlanDto` (`W12-YEND-001` slice 1) built from the book's retained
hard-close snapshots. Reading never posts, closes or reopens a period. When the year is not ready
the response is still `200` with `IsReady=false` and every named blocker, and carries no balances
or plan hash. Requires a ledger read permission (`ViewLedgerReports`, `ManageLedgerReports`,
`ManageDirectLending` or `AdminMaintenance`) and access to the book. `fiscalYear` outside
1900-9999 returns `400`; an inaccessible or unknown book returns `404`; a host without an
atomic period-close store returns `503`. Readiness rules, plan sections and remaining scope are in
[Fiscal-year close](../domain/fiscal-year-close.md).

### Ledger account oversight (`/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/*`)

These bounded shared routes require an authenticated workstation session with tenant and company
scope. The authoritative ledger book must identify the exact requested Account structure node,
and its retained profile owner must match the session tenant and company. Unowned profiles and
broader fund/entity books refuse access; requests do not establish ownership. Session identity
supplies assignment, preparation and review actors. API-key authentication alone does not grant
access to this route family.

| Path | Method | Description |
|---|---|---|
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/oversight/context` | GET | Returns the verified account/book/base currency, session actor and current cash, price-review and provisioning capabilities for the browser workbench. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/oversight/provision` | POST | Requires `AdminMaintenance`; explicitly provisions the durable cash-continuity and forecast stores without resetting missing or corrupt initialized history. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/runs` | POST | Accepts `AccountCashReconciliationRequest`; retains a complete two-source native-currency balance comparison, original rows and executed tolerance version, returning `AccountCashReconciliationRun`. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/cases` | GET | Returns exact-account `AccountCashReconciliationCase` history, owner, version, source resolution and aging as of the retained observation or resolution. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/cases/{caseId}/assignments` | POST | Accepts `AssignAccountCashCaseRequest` with `expectedVersion`, `owner` and `reason`; appends a session-actor assignment and returns the updated case. Stale versions conflict. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-reconciliation/runs/{runId}/replay` | GET | Reproduces the retained run's source and tolerance evidence without consulting current sources or changing case state. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}` | POST | Accepts `CreateSecurityClosePriceSetRequest`; returns an immutable `SecurityClosePriceSetDto` containing retained hierarchy selections, observations, units, supported overrides and visible blockers. Optional `requestId` binds an immutable normalized creation command to the snapshot identity; an identical retry recovers that retained set before reading later prices, while conflicting reuse fails. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}` | GET | Returns all retained exact-account/book/date versions in ascending order, including immutable approvals, after stored evidence validation. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}/{snapshotId:guid}` | GET | Returns the exact account/book/date snapshot and its retained approval, or `404` when no such snapshot exists. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/close-price-sets/{valuationDate}/{snapshotId:guid}/approval` | POST | Accepts `ApproveSecurityClosePriceSetRequest`; independently approves the immutable snapshot digest with reviewer rationale. Unresolved blockers, same-maker review and superseded drafts conflict. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts` | POST | Accepts `AccountCashForecastRequestDto`; verifies each selected balance, flow and dated FX input against independently reviewed typed Evidence Vault source bytes before retaining an `AccountCashForecastSnapshotDto`. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts` | GET | Returns exact-account forecast history after deterministic evidence replay, including linked prior predictions and certification blockers. |
| `/api/ledger/books/{ledgerBookId:guid}/accounts/{accountId:guid}/cash-forecasts/{snapshotId}` | GET | Returns the retained exact-account forecast snapshot after replay verification, or `404` when absent. |

Reads require one of `AdminMaintenance`, `ManageDirectLending`, `ViewLedgerReports` or
`ManageLedgerReports`; writes exclude `ViewLedgerReports`. Price reads additionally require
`ViewSecurityMaster` or `ModifySecurityMaster`, and price preparation/approval additionally require
`ModifySecurityMaster`. Provisioning requires `AdminMaintenance`. Mutations use the existing
fund-write scope and mutation-rate-limit gates.

Account/book IDs in request bodies must agree with the route; forecast base currency comes from
the authoritative book. `valuationDate` uses `YYYY-MM-DD` and a UTC valuation cutoff. Observation
and forecast-recording timestamps cannot exceed server capture time. Reconciliation HTTP
`sourceType` values are `0` Prime, `1` Custodian, `2` Administrator and `3` InternalLedger. Forecast
HTTP `status` values are `0` Expected and `1` Actual; `provenance.role` values are `0` Observation,
`1` Projection and `2` DeclaredFx. The separately retained typed source JSON uses enum names;
price units use `CurrencyPerUnit` or `PercentOfPar`.
Amounts, prices, tolerances, FX rates and derived financial values in oversight HTTP responses
use exact plain decimal strings. Integer versions remain JSON numbers. Decimal-text request
values are supported; this transport representation does not change retained domain digests.
Identical concurrent approval retries return the same retained decision and approval timestamp;
different reviewers or rationales cannot replace that immutable decision.

Incorrect account authority returns `403`; invalid inputs, including null forecast collection
entries or future recording times, return `422`. Conflicting retained inputs and stale versions
return `409`. Unsupported, unavailable or mismatched forecast source authority returns `409` with
`CASH_FORECAST_SOURCE_AUTHORITY_REQUIRED`. Missing service composition or corrupt forecast
history returns `503`. Corrected sources change the same cash case; corrected prices and forecast
inputs append linked versions. Source clearing and cash-equation certification confer no journal,
period-close, report-publication or payment-execution authority.

Source: [shared endpoint mapper](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.AccountOversight.cs),
[route constants](../../src/Meridian.Contracts/Api/UiApiRoutes.cs),
[cash-continuity contracts](../../src/Meridian.FinancialOperations/Reconciliation/AccountCashReconciliationModels.cs),
[close-price contracts](../../src/Meridian.Contracts/SecurityMaster/SecurityMasterClosePrices.cs) and
[forecast contracts](../../src/Meridian.Contracts/AssetOperations/AccountCashForecastDtos.cs).
For provisioning, source JSON and retained-review field requirements, see
[bounded account oversight](../operators/account-oversight.md).

### Symbols (`/api/symbols/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/symbols` | All configured symbols |
| GET | `/api/symbols/monitored` | Symbols with monitoring config |
| GET | `/api/symbols/archived` | Symbols with stored data |
| GET | `/api/symbols/{symbol}/status` | Detailed status for one symbol |
| POST | `/api/symbols/add` | Add one symbol to configuration (use `/api/symbols/bulk-add` for several) |
| POST | `/api/symbols/{symbol}/remove` | Remove symbol from monitoring |
| POST | `/api/symbols/{symbol}/archive` | Archive symbol (keep data) |
| POST | `/api/symbols/bulk-add` | Add multiple symbols at once |
| POST | `/api/symbols/bulk-remove` | Remove multiple symbols |
| GET | `/api/symbols/search?q=` | Search configured symbols |
| POST | `/api/symbols/validate` | Validate symbol identifiers |
| GET | `/api/symbols/statistics` | Aggregate symbol statistics |
| GET | `/api/symbols/{symbol}/trades` | Recent trade files |
| GET | `/api/symbols/{symbol}/depth` | Recent depth files |
| POST | `/api/symbols/batch` | Batch add/remove operations |

### Storage (`/api/storage/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/storage/profiles` | Available storage profile presets |
| GET | `/api/storage/stats` | Overall storage statistics |
| GET | `/api/storage/breakdown` | Breakdown by symbol/type |
| GET | `/api/storage/health` | Storage health summary |
| GET | `/api/storage/catalog` | Full storage catalog |
| GET | `/api/storage/search/files?symbol=&q=` | Search stored files |
| GET | `/api/storage/symbol/{symbol}/info` | Storage info for a symbol |
| GET | `/api/storage/symbol/{symbol}/stats` | Detailed symbol stats |
| GET | `/api/storage/symbol/{symbol}/files` | List symbol data files |
| GET | `/api/storage/symbol/{symbol}/path` | Storage path for symbol |
| GET | `/api/storage/cleanup/candidates` | Files eligible for cleanup |
| POST | `/api/storage/cleanup` | Run storage cleanup |
| GET | `/api/storage/archive/stats` | Archive tier statistics |
| GET | `/api/storage/health/check` | Detailed health check |
| GET | `/api/storage/health/orphans` | Find orphaned files |
| GET | `/api/storage/tiers/statistics` | Tier statistics |
| GET | `/api/storage/tiers/plan?days=` | Migration plan preview |
| POST | `/api/storage/tiers/migrate` | Execute tier migration |
| POST | `/api/storage/maintenance/defrag` | Run defragmentation |
| GET | `/api/storage/lifecycle/disposition-preview?retentionDays=&maxItems=` | Read-only retention preview: per-file decision and what keeps each file (ViewDiagnostics or ManageStorage) |
| GET | `/api/storage/lifecycle/orphan-preview?orphanAgeDays=&maxItems=` | Read-only orphan cleanup preview: for each `DELETED_`/`_temp` candidate, the age test and the hold, dependency, coverage and scope decision (ViewDiagnostics or ManageStorage) |
| GET | `/api/storage/lifecycle/holds` | Active and released preservation holds with the register revision |
| POST | `/api/storage/lifecycle/holds` | Place a preservation hold (`reason`, optional `symbols`, `from`, `to`, `eventTypes`; ManageStorage) |
| POST | `/api/storage/lifecycle/holds/{holdId}/release` | Release a hold with a required `reason`; the record is kept (ManageStorage) |
| GET | `/api/storage/lifecycle/disposition-receipts` | Latest disposition receipts and interrupted runs |

Retention runs through `POST /api/admin/retention/apply` (`{ "dryRun": true }` to preview); see
[storage design: dependency-aware disposal](../architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented).

### Storage Quality (`/api/storage/quality/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/storage/quality/summary` | Overall quality summary |
| GET | `/api/storage/quality/scores` | Quality scores for all files |
| GET | `/api/storage/quality/symbol/{symbol}` | Quality for a specific symbol |
| GET | `/api/storage/quality/alerts` | Active quality alerts |
| POST | `/api/storage/quality/alerts/{alertId}/acknowledge` | Acknowledge alert |
| GET | `/api/storage/quality/rankings/{symbol}` | Source rankings |
| GET | `/api/storage/quality/trends?days=` | Quality trends over time |
| GET | `/api/storage/quality/anomalies` | Detected quality anomalies |
| POST | `/api/storage/quality/check` | Run quality check on path |

### Configuration (`/api/config/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/config` | Full configuration |
| POST | `/api/config/datasource` | Update active data source |
| POST | `/api/config/alpaca` | Update Alpaca configuration |
| POST | `/api/config/storage` | Update storage settings |
| POST | `/api/config/symbols` | Add or update symbol |
| DELETE | `/api/config/symbols/{symbol}` | Remove symbol |
| GET | `/api/config/derivatives` | Get derivatives configuration |
| POST | `/api/config/derivatives` | Update derivatives configuration |
| GET | `/api/config/datasources` | List all data sources |
| POST | `/api/config/datasources` | Create or update data source |
| DELETE | `/api/config/datasources/{id}` | Delete data source |
| POST | `/api/config/datasources/{id}/toggle` | Toggle source enabled |
| POST | `/api/config/datasources/defaults` | Set default sources |
| POST | `/api/config/datasources/failover` | Update failover settings |

### Backfill (`/api/backfill/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/backfill/providers` | List available providers |
| GET | `/api/backfill/status` | Last backfill status |
| POST | `/api/backfill/cost-estimate` | Estimate provider API calls, quota impact, wall-clock time, and adaptive partition windows |
| POST | `/api/backfill/run` | Execute backfill |
| POST | `/api/backfill/run/preview` | Preview backfill (dry run) |
| GET | `/api/backfill/progress` | Current operation progress |

Cost-estimate responses include per-provider `PartitionStrategy` and `AdaptivePartitions` values
for estimator-planned intraday or large-range windows. Treat these fields as planning evidence;
execution history, checkpoints, and follow-up quality/gap checks remain the completion proof.

### Backfill Checkpoints (`/api/backfill/checkpoints/*`)

Checkpoint endpoints expose the persisted job state that enables backfill operations to be paused and resumed after a restart or failure.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/backfill/checkpoints` | List all available checkpoints |
| GET | `/api/backfill/checkpoints/resumable` | List checkpoints for jobs that can be resumed |
| GET | `/api/backfill/checkpoints/{jobId}` | Checkpoint details for a specific job |
| GET | `/api/backfill/checkpoints/{jobId}/pending` | Symbols still pending for a resumable checkpoint |
| POST | `/api/backfill/checkpoints/{jobId}/resume` | Resume a failed or incomplete backfill job |

### Providers (`/api/providers/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/providers/status` | All provider status |
| GET | `/api/providers/metrics` | Provider metrics |
| GET | `/api/providers/metrics/{providerId}` | Single provider metrics |
| GET | `/api/providers/comparison` | Feature comparison |
| GET | `/api/providers/capability-matrix` | Provider by instrument-type capability matrix, including discovery failures |
| GET | `/api/providers/instrument-availability` | Per instrument type and data workflow: implementing providers joined with provider readiness into Available, Impaired, NotConfigured or Unsupported, with the next step (`instrumentType` optional; unknown types return 400 with the known list) |
| GET | `/api/providers/catalog` | Provider catalog with metadata |
| GET | `/api/providers/catalog/{providerId}` | Single provider catalog entry |
| GET | `/api/providers/latency` | Latency statistics |
| GET | `/api/connections` | Connection health summary |

Provider catalog responses expose capability flags such as `supportsOptionsChain` and `supportsBrokerage`, which desktop setup flows can use to distinguish data feeds from broker-backed options providers like Robinhood.

### Options (`/api/options/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/options/expirations/{underlyingSymbol}` | Available expirations for an underlying |
| GET | `/api/options/strikes/{underlyingSymbol}/{expiration}` | Available strikes for a specific expiration |
| GET | `/api/options/chains/{underlyingSymbol}` | Cached or fetched option chain snapshots |
| GET | `/api/options/quotes/{underlyingSymbol}` | Cached option quotes for an underlying |
| GET | `/api/options/summary` | Options summary plus active provider identity, mode, and fallback state |
| GET | `/api/options/underlyings` | Tracked option underlyings |
| POST | `/api/options/screen` | Server-side screen of one chain against DTE, delta, right, liquidity, premium and spread criteria; see [Options screening](../domain/options-screening-and-assessments.md) |
| POST | `/api/options/refresh` | Fetch a new provider snapshot for `underlyingSymbol` and `expiration` (`yyyy-MM-dd`, optional `strikeRange`). Returns the same `OptionsChainResponse` shape as the chains route; `400` when either field is missing or invalid, `404` when the provider returns no chain, `503` when no options provider is configured |

`/api/options/summary` now includes:

- `providerId` and `providerDisplayName` for the active provider
- `providerMode` with `Configured`, `Fallback`, or `Unavailable`
- `isFallbackProvider` to distinguish synthetic fallback from live providers
- `providerStatusMessage` for UI-ready status text

### Execution (`/api/execution/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/execution/account` | Account-level execution snapshot |
| GET | `/api/execution/positions` | Legacy paper-trading positions list |
| GET | `/api/execution/positions/blotter` | Broker-aware blotter snapshot used by desktop position views |
| POST | `/api/execution/positions/actions/close` | Submit a keyed close action for a blotter position; rejects a `lotSelection` the close order cannot honour |
| POST | `/api/execution/positions/actions/upsize` | Submit a keyed upsize action for a blotter position |
| POST | `/api/execution/positions/{symbol}/close` | Legacy symbol-based close action; rejects ambiguous matches |
| GET | `/api/execution/orders` | Open orders |
| POST | `/api/execution/orders/submit` | Submit an order |
| POST | `/api/execution/orders/{orderId}/cancel` | Cancel a single order |
| POST | `/api/execution/orders/cancel-all` | Cancel all open orders |
| GET | `/api/execution/portfolio` | Portfolio snapshot |
| GET | `/api/execution/health` | Gateway health and live-connection summary |
| GET | `/api/execution/capabilities` | Order-gateway capabilities |
| GET | `/api/execution/audit` | Operator audit trail |
| GET | `/api/execution/controls` | Execution operator controls snapshot |
| POST | `/api/execution/controls/circuit-breaker` | Open or close the execution circuit breaker |
| GET | `/api/execution/sessions` | Paper-session summaries for the trading cockpit |
| GET | `/api/execution/sessions/{sessionId}` | Paper-session detail including tracked symbols, portfolio, and order history |
| POST | `/api/execution/sessions/create` | Create a paper session and persist the requested symbol universe |
| POST | `/api/execution/sessions/{sessionId}/close` | Close a paper session and return an audited operator action result |
| GET | `/api/execution/sessions/{sessionId}/replay` | Replay persisted fills and report whether the replay matches the current session state |

`/api/execution/positions/blotter` is the preferred position endpoint for desktop execution surfaces because it returns broker-backed/live state, a source label, a status message, and keyed position metadata needed for broker option actions.

`/api/execution/sessions/{sessionId}/replay` is the Wave 2 operator continuity check for paper trading: it replays the durable fill log, compares the replayed portfolio to the current session snapshot, and records the verification step in the execution audit trail.

`/api/execution/orders/submit` and the two position actions answer `202 Accepted` with a
`PendingApproval` outcome when a risk rule parks the order for governed approval. That is not a
failure: nothing routed, but a durable queue entry can still execute the order once an approver
releases it. Clients must not resubmit — each attempt mints a new client order id, and several
parked orders for one intent can all release.

### Backtest support

Whether a backtest can price an instrument, before one is started. States and meanings:
[Which instruments can be backtested](backtest-preflight-and-stage-telemetry.md#which-instruments-can-be-backtested).

| Method | Route | Description | Permission |
|--------|-------|-------------|------------|
| GET | `/api/workstation/strategy/backtest-support` | Whether each kind of backtest can price each asset class and, with `symbols` (comma-separated, at most 50), each symbol. Starts no run | `ViewStrategies` or `ManageStrategies` |

### Strategy cost and fill presets (`/api/strategies/cost-and-fill-presets*`)

Host-scoped, versioned commission, slippage and fill settings that Designer backtests apply. Source:
[`CostAndFillPresetEndpoints`](../../src/Meridian.Ui.Shared/Endpoints/CostAndFillPresetEndpoints.cs);
behavior is described in the
[Backtesting README](../../src/Meridian.Backtesting/README.md#cost-and-fill-presets).

| Method | Route | Description | Permission |
|--------|-------|-------------|------------|
| GET | `/api/strategies/cost-and-fill-presets` | Presets with their version history and the host default | `ViewStrategies`, `ManageStrategies` or `ModifyConfig` |
| POST | `/api/strategies/cost-and-fill-presets` | Create a preset at version 1 (`name`, `settings`, `reason`); `201` | `ModifyConfig` |
| PUT | `/api/strategies/cost-and-fill-presets/{presetId}` | Add a version (`expectedVersion`, `settings`, `reason`); earlier versions stay unchanged | `ModifyConfig` |
| PUT | `/api/strategies/cost-and-fill-presets/default` | Make a preset the default for future runs (`presetId`, `reason`) | `ModifyConfig` |

Every change requires a reason and an authenticated actor (`401` otherwise). Failures return
`{ code, error }`: `unknown_preset` is `404`, `stale_version` and `duplicate_name` are `409`, and
other validation codes are `400`. A host without the preset store answers `503`. These routes are
declared through `UiApiRoutes` constants, so the generated HTTP declaration reference below does not
list them.

### Portfolio watch conditions (`/api/portfolio/watch-conditions*`)

Saved, revisable checks over the cross-strategy exposure the caller can read. The browser surface is
**Your watch conditions** on Portfolio → Overview. Source:
[`PortfolioWatchConditionEndpoints`](../../src/Meridian.Ui.Shared/Endpoints/PortfolioWatchConditionEndpoints.cs)
and [`PortfolioWatchConditionStore`](../../src/Meridian.Strategies/Services/PortfolioWatchConditionStore.cs).

A condition measures one metric from a closed catalog. Each metric has a fixed unit, and the catalog
response publishes its accepted range:

| Metric | Unit | Accepted thresholds |
|--------|------|---------------------|
| `gross-exposure` | money | at least 0 |
| `net-exposure` | money | any value; net can be negative |
| `symbol-share-of-gross` | percent | 0 to 100; takes an optional symbol, and with none it watches the largest holding |
| `unrealised-loss` | money | at least 0 |
| `position-count` | count | a whole number of at least 0 |

The condition flags the portfolio when the measured value is `above` or `below` the threshold.
Its only action is `flag-for-investigation`. A request for any other action is refused with
`action_not_permitted` (`403`). A watch condition never blocks, sizes or submits orders and never
changes the governed pre-trade risk limits.

| Method | Route | Description | Permission |
|--------|-------|-------------|------------|
| GET | `/api/portfolio/watch-conditions` | Metric catalog, shared conditions and the caller's personal ones, with revision history and the caller's last evaluation; `?includeArchived=true` adds archived ones | `ViewTrades` |
| POST | `/api/portfolio/watch-conditions` | Save a condition at revision 1 (`visibility`, `definition`, `reason`); `201` | `ViewTrades`; `shared` also needs `ModifyConfig` |
| PUT | `/api/portfolio/watch-conditions/{conditionId}` | Add a revision (`expectedRevision`, `definition`, `reason`) | Owner, or `ModifyConfig` for shared |
| POST | `/api/portfolio/watch-conditions/{conditionId}/restore` | Copy an earlier revision forward (`expectedRevision`, `revision`, `reason`); evaluates nothing | Owner, or `ModifyConfig` for shared |
| POST | `/api/portfolio/watch-conditions/{conditionId}/archive` | Stop evaluating; revisions and evaluations are kept (`expectedRevision`, `reason`) | Owner, or `ModifyConfig` for shared |
| POST | `/api/portfolio/watch-conditions/preview` | Measure a draft `definition` against current exposure; saves nothing | `ViewTrades` |
| POST | `/api/portfolio/watch-conditions/evaluate` | Measure every active condition the caller can see and retain one evaluation each | `ViewTrades` |

Preview and evaluate build the measured exposure with the same fund-scope filter and cost-basis
valuation as `/api/portfolio/exposure`. A result therefore measures the figure the caller reads, and
it never includes accounts the caller cannot see.

Each retained evaluation records the revision and threshold it used. `changed` compares it with the
same caller's previous evaluation of that condition, because another reader of a shared condition
measures a different account scope. Nothing evaluates conditions in the background.

The store file carries a `schemaVersion`:

- A file written by a newer schema is refused with `unsupported_schema` (`409`) and left untouched.
- Stored fields this host does not recognize are kept on save and reported in `compatibilityNotes`.
- A condition whose current revision uses a retired metric is kept and reports `not-evaluable`. Such a
  revision cannot be restored (`incompatible_revision`).

Failures return `{ code, error, problems }`:

| Status | Codes |
|--------|-------|
| `404` | `unknown_condition` (another user's personal condition is not disclosed), `unknown_revision` |
| `403` | `not_permitted`, `action_not_permitted` |
| `409` | `stale_revision`, `duplicate_name`, `archived`, `unsupported_schema` |
| `400` | other validation codes |

A host without the store or the aggregate portfolio service answers `503`.

### Portfolio analytical classifications (`/api/portfolio/classifications*`)

User-defined sleeves, research themes or issuer groups that partition the caller's authorized
cross-strategy exposure. Source:
[`AnalyticalClassificationEndpoints`](../../src/Meridian.Ui.Shared/Endpoints/AnalyticalClassificationEndpoints.cs)
and [`AnalyticalClassificationStore`](../../src/Meridian.Strategies/Services/AnalyticalClassificationStore.cs).
A classification never changes instrument identity, asset class, accounting treatment, valuation,
risk limits, collateral eligibility or restrictions; grouped totals equal `/api/portfolio/exposure`
for the same caller. Every route requires `ViewTrades`.

| Method | Route | Description | Who may change |
|--------|-------|-------------|----------------|
| GET | `/api/portfolio/classifications` | Shared classifications plus the caller's personal ones, with revision history, limits and reserved names | — |
| POST | `/api/portfolio/classifications` | Create at revision 1 (`name`, `description`, `scope` `personal`\|`shared`, `buckets`, `assignments`); `201` | Owner; `shared` needs `ModifyConfig` |
| PUT | `/api/portfolio/classifications/{schemeId}` | Add a revision (`expectedRevision`, content) | Owner, or `ModifyConfig` for shared |
| POST | `/api/portfolio/classifications/{schemeId}/restore` | Copy `fromRevision` forward as a new revision (`expectedRevision`, `fromRevision`) | Same |
| POST | `/api/portfolio/classifications/{schemeId}/archive` | Hide from the catalog; revisions are retained (`expectedRevision`) | Same |
| POST | `/api/portfolio/classifications/{schemeId}/preview` | Before/after grouping, held symbols that change bucket, and what the preview cannot establish. Saves nothing | — |
| GET | `/api/portfolio/classifications/{schemeId}/exposure` | Authorized exposure grouped by the current revision, with the revision used, an `Unclassified` bucket and assigned symbols with no readable exposure | — |

Failures return `{ code, error, problems }`: `unknown_classification` and `unknown_revision` are
`404` (another user's personal classification is reported as unknown), `not_permitted` is `403`,
`stale_revision`, `duplicate_name` and `unsupported_schema` are `409`, and `invalid_classification`
(with every problem listed) and other validation codes are `400`. Names that read as an
authoritative classification (for example `Asset class`, `Issuer`, `Collateral eligibility`) are
refused. The store file carries `schemaVersion`; a file from a newer schema is refused and left
untouched, and stored fields this host does not recognize are kept on save and reported in
`compatibilityNotes`. The browser Portfolio overview renders this as **Exposure by your
classifications**.

### Statement tolerance profiles (`/api/reconciliation/tolerance-profiles*`)

Host-scoped, versioned thresholds that statement reconciliation applies to cash, position and
transaction rows. Source:
[`StatementToleranceProfileEndpoints`](../../src/Meridian.Ui.Shared/Endpoints/StatementToleranceProfileEndpoints.cs)
over [`StatementToleranceProfileStore`](../../src/Meridian.FinancialOperations/Reconciliation/StatementToleranceProfileStore.cs).
The browser editor is under **Settings → Operations**.

| Method | Route | Description | Permission |
|--------|-------|-------------|------------|
| GET | `/api/reconciliation/tolerance-profiles` | Profiles with version history, the default profile id and `compatibilityNotes` | Statement-run readers (`ViewDirectLending`, `ViewSecurityMaster`, `ManageDirectLending`, `ModifySecurityMaster`, `AdminMaintenance`) or `ModifyConfig` |
| GET | `/api/reconciliation/tolerance-profiles/{profileId}/versions/{version}` | The exact thresholds of one version, as a statement run recorded it | Same as above |
| POST | `/api/reconciliation/tolerance-profiles/{profileId}/preview` | What saving proposed `rules` would change (field by field, tighter or looser) and reach (fetch schedules, retained imports), plus what it cannot establish. Saves nothing | `ModifyConfig` |
| POST | `/api/reconciliation/tolerance-profiles` | Create a profile at version 1 (`profileId`, `rules`, `reason`); `201` | `ModifyConfig` |
| PUT | `/api/reconciliation/tolerance-profiles/{profileId}` | Add a version (`expectedVersion`, `rules`, `reason`, `acknowledgeLoosening`); a loosening is held as `pending` instead | `ModifyConfig` |
| POST | `/api/reconciliation/tolerance-profiles/{profileId}/pending/approve` | Approve the pending loosening (`proposedVersion`, `proposalId`, `reason`, optional `effectiveFrom`, `acknowledgeEarlierPeriods`). The approver must not be its maker | `ModifyConfig` |
| POST | `/api/reconciliation/tolerance-profiles/{profileId}/pending/withdraw` | Discard the pending loosening (`proposedVersion`, `proposalId`, `reason`) | `ModifyConfig` |

Behavior:

- Statement runs and the CLI resolve profiles through the store, so a saved version applies to the
  next run without a restart. A run that names no profile uses `statement-default`. Each run keeps the
  profile id and version it recorded; versions are never rewritten.
- A version that widens what matches (a larger threshold, a new rule, a wider candidate window, a
  higher or removed `absorbedVarianceCap`) is refused with `loosening_not_acknowledged` (`400`) unless
  `acknowledgeLoosening` is `true`. Even then it is not saved: the profile returns with `pending` set,
  and the current version is unchanged until another user approves it. Approval by its maker is
  `self_approval` (`403`); a second loosening while one waits is `pending_revision_exists` (`409`); an
  approval after the profile changed is `stale_pending_revision` (`409`), and so is a decision whose
  `proposalId` is missing or is not the waiting proposal's (`pending.proposalId`); acting with nothing pending is
  `no_pending_revision` (`404`). When a later approved version is not yet in force, `pending` also carries
  `inForceVersion` and `changesFromInForce`, the change from the version in force today. An approved version records `approvedBy`, `approvedAtUtc` and
  `effectiveFrom`, and applies only to statement periods ending on or after `effectiveFrom`. An
  `effectiveFrom` before the approval date (`effective_date_in_past`, `400`), or before the current version
  starts (`effective_date_before_current_version`, `400`), needs `acknowledgeEarlierPeriods`; the refusal
  lists every change against the versions it would replace. Without a date the approval uses
  `pending.defaultEffectiveFrom`, the later of the approval date and the current version's `effectiveFrom`.
  `pending.inForcePeriods` gives the version in force for each span of period ends and the change from it.
- Creating a profile needs no second person, whatever its limits.
- A version that only narrows what matches is saved at once and keeps the `effectiveFrom` of the version it
  narrows, so no statement period becomes looser than the version in force for it.
- `rules` may carry `candidateDateWindowDays` (0 to 31 business days, default 2) and
  `absorbedVarianceCap` (non-negative base-currency amount, default none). Rule amounts are in the run's
  comparison currency: US dollars, or the account's own currency for a bank-statement run. A bank run's
  total is converted to the ledger book's base currency before `absorbedVarianceCap` is checked, or raises
  `TOLERANCE_AGGREGATE_NOT_COMPARABLE` when no dated rate is available.
- A position rule may carry `basisPointMarketValueTolerance` (0 to 10,000, default none). The larger of it
  and `marketValueTolerance` applies, and a stated price may differ by the same basis points.
- A run's `matchSummary` states `toleranceAbsorbedByCurrency`. `toleranceAbsorbedTotal` and
  `toleranceAbsorbedLargest` are in `toleranceAbsorbedCurrency`, and are null when the differences are not
  known to share one currency.
- Thresholds must be non-negative, settlement windows at most 31 days, basis points at most 10,000,
  rule ids unique, and every category needs at least one rule (`invalid_rules`, `400`).
- `stale_version`, `duplicate_profile`, `unsupported_schema` (a store written by a newer Meridian) and
  `store_unreadable` are `409`; `unknown_profile` is `404`. A host without the store answers `503`.
- Saving a statement fetch schedule that names an unknown profile is refused with a validation
  problem on `toleranceProfileId`, instead of failing on every scheduled run.

**Compatibility with `reconciliation/tolerance-profiles.json`.** The store lives in
`reconciliation/tolerance-profile-store.json` (with `schemaVersion`). On first use it imports the
older hand-edited file: each profile at the version it declared (the version the old provider
applied), with a note for duplicate ids, settings this host does not recognize, and thresholds a new
version would refuse. Once the store is saved, later edits to the old file no longer apply and are
reported as a compatibility note rather than ignored silently. Fields in the store that this host
does not recognize are kept on save and reported.

### Risk (`/api/risk/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/risk/rules` | Live status for every registered risk rule; requires `ViewTrades` |
| GET | `/api/risk/rules/{ruleName}/status` | Live status for one rule; requires `ViewTrades` |
| GET | `/api/risk/rules/{ruleName}/config` | Operator-managed thresholds for one rule |
| PUT | `/api/risk/rules/{ruleName}/config` | Update thresholds; requires risk-configuration permission |
| GET | `/api/risk/escalations` | Governed-approval queue: orders parked by an `Escalate`-severity rule |
| POST | `/api/risk/escalations/{escalationId}/approve` | Approve a parked order, optionally releasing it |
| POST | `/api/risk/escalations/{escalationId}/deny` | Deny a parked order and withdraw its escalation |

Rule status is a trade read, not a configuration read: it carries aggregate gross exposure across
every registered portfolio and violation reasons that can name traded symbols, so both status
routes require `ViewTrades`.

The escalation queue is the governed-approval surface for orders a risk rule parked rather than
rejected. `GET /api/risk/escalations` returns only entries the caller is authorized to see —
fund-scoped entries require scoped `ManageOrders` authority over the owning account, and
administrators see all. Approve and deny each require a written rationale, which is retained with
the decision and surfaced in the audit trail; a request without one is rejected. Segregation of
duties is enforced against the retained submitter: the operator who submitted an order cannot
approve it. Approving with release re-checks the approver's scoped authority, because the release
bypasses `/api/execution/orders/submit` and its gates. Approvals are one-shot tokens matched
against a full fingerprint of the retained request including its client order id; a release the
gateway refuses re-arms the approval so a transient failure never retires an operator's decision,
and denying or withdrawing an entry also retires any approvals linked through its token chain.

### Failover (`/api/failover/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/failover/config` | Failover configuration |
| POST | `/api/failover/config` | Update failover settings |
| GET | `/api/failover/rules` | All failover rules |
| POST | `/api/failover/rules` | Create or update rule |
| DELETE | `/api/failover/rules/{id}` | Delete failover rule |
| POST | `/api/failover/force/{ruleId}` | Force failover to provider |
| GET | `/api/failover/health` | Provider health snapshots |

### Interactive Brokers (`/api/providers/ib/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/providers/ib/status` | IB connection status and capabilities |
| GET | `/api/providers/ib/error-codes` | IB error code reference |
| GET | `/api/providers/ib/limits` | IB API limits |

### Symbol Mapping (`/api/symbols/mappings/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/symbols/mappings` | All symbol mappings |
| POST | `/api/symbols/mappings` | Create or update mapping |
| GET | `/api/symbols/mappings/{symbol}` | Single symbol mapping |
| DELETE | `/api/symbols/mappings/{symbol}` | Delete symbol mapping |
| POST | `/api/symbols/mappings/import` | Import mappings from CSV |

### Live Data (`/api/data/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/data/trades/{symbol}` | Recent trades for symbol |
| GET | `/api/data/quotes/{symbol}` | Latest quote for symbol |
| GET | `/api/data/orderbook/{symbol}` | Order book snapshot |
| GET | `/api/data/bbo/{symbol}` | Best bid/offer |
| GET | `/api/data/orderflow/{symbol}` | Order flow statistics |
| GET | `/api/data/health` | Live data health overview |

### Historical Data (`/api/historical/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/historical` | One page of stored records for a symbol |
| GET | `/api/historical/symbols` | List symbols that have stored historical data |
| GET | `/api/historical/{symbol}/daterange` | Date range of available data for a symbol |
| GET | `/api/historical/{symbol}/bars` | Bars built from stored trades, for charts |

`GET /api/historical` returns at most `limit` records, from 1 to 5,000. The default is 1,000, and a value
outside the range is moved to its nearest end. When `hasMore` is true, more records may follow: ask again with
`skip` raised by `totalRecords`. The last page can be empty, because the host does not open further files
once a page is full. When `hasMore` is false, there are no more.

`skip` and `limit` count records that match the symbol and dates, over all files, so pages join up.
`totalRecords` is the size of the page, not of the whole range. The host reads from the first file again
for each page, so a narrow date range is faster than a large `skip`.

Records come in order of file path, not of time. In the default layout that is one event type after
another, each from its oldest day, so set `dataType` (for example `Trade`) for one event type by date.

If a file fails partway, the records before that point are returned and `skip` counts them like any
others, so pages still join up. That page and every later one have `success` false and name the file in
`fileFailures`. The records after that point are missing.

`GET /api/historical/{symbol}/bars` needs `from` and `to`, and takes `intervalMinutes` from 1 to 1,440
(default 5) and `maxBars` from 1 to 5,000 (default 5,000). It reads only files that can hold trades, and
`totalFiles` counts only those. The host keeps the bars of closed files in memory for the next request. A
file is closed when it is dated before today (UTC) and nothing has changed it for five minutes. Today's
file, a file without a date and a file that could not be read completely are read on every request. The
host notices a changed file by its length, times and file ID, not by its content, so these bars are for
display. The memory for this is 64 to 256 MiB, depending on the host. If a range does not fit, the part
that fits is reused and the rest is read again. Pass `fresh=true` to read every file again when the
result feeds a calculation.


### Time-Series Alignment (`/api/alignment/*`)

Send the same JSON request to `POST /api/alignment/preview` and `POST /api/alignment/create`.
Pass one to 12 `symbols`, an inclusive `fromDate` and `toDate`, and two to eight `providers` or
omit providers to discover them. Set `interval` to `Daily` or a supported intraday interval
such as `Minute5`. By default, daily requests read daily bars and intraday requests read
aggregate bars. `inputKind` can select `DailyBars`, `AggregateBars`, or `Trades` directly.
If a provider session includes both live and historical prints, select `LiveTrades` or
`HistoricalTrades` to determine which population to use. A stored bar must fit wholly in one
target interval. Alignment never splits a bar.

Set `marketHoursOnly` to use US equity regular sessions, including exchange holidays and
half-days. Clear it for a continuous calendar in the selected `timezone`. Daily bars use
retained session dates and keep their recorded OHLCV values. Intraday buckets use half-open
windows anchored to session open or local midnight. `gapStrategy` can leave nulls, skip missing
series rows, zero-fill, carry, or interpolate within a bounded gap. Carry and interpolation apply
within an intraday session, and synthetic rows carry zero volume and an explicit status.
`adjustmentPolicy` selects `AsStored`, `Raw`, or `Adjusted`. The service refuses a series that
mixes bases, makes no corporate-action adjustments, and labels differences from adjusted or
unclassified data as as-stored comparisons. Equal observations with the same provider identity
collapse in the derived rows, conflicting observations fail, and the source archive stays intact.

The response summary includes per-provider coverage, observed close differences, and a
deterministic content hash. Each observed row retains IDs containing the logical archive-relative
path, line, and SHA-256 digest of its UTF-8 record text. A carried or interpolated row retains the
IDs of its observed inputs. Set `expectedContentHash` on create to require the revision shown by
preview. A changed result returns HTTP 409. Invalid options or a grid over the request limits
return HTTP 400. Unusable source data returns HTTP 422. WPF saves CSV, JSON Lines or Parquet to
the operator's workstation after it receives the complete response.

### Ingestion Jobs (`/api/ingestion/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/ingestion/jobs` | List all ingestion jobs |
| POST | `/api/ingestion/jobs` | Create a new ingestion job (Draft state) |
| GET | `/api/ingestion/jobs/{jobId}` | Get a specific ingestion job |
| GET | `/api/ingestion/jobs/resumable` | List jobs eligible for resume (failed or paused with checkpoint) |
| GET | `/api/ingestion/summary` | Summary of all jobs by state and workload type |

Reads require `ViewHistoricalData` or `TriggerBackfill`; create requires `TriggerBackfill` and is rate limited. Raw state-transition and delete routes are not exposed: operator pause, resume, retry and cancel go through the governed workstation ingestion-operation action route, which requires a rationale and idempotency key, enforces tenant/company scope and retains action evidence.

### Banking (`/api/banking/*`)

All routes except the transaction list take a required `entityId` query parameter. Reads require
`ViewDirectLending`; payment initiation, approval, rejection, currency remediation and bank-evidence
recording require `ManageDirectLending`. Malformed request bodies return `400`.

| Method | Route | Description |
|--------|-------|-------------|
| POST | `/api/banking/payments` | Initiate a pending payment |
| GET | `/api/banking/payments/pending` | Pending payments for an entity (payment-approvals screen) |
| POST | `/api/banking/payments/{pendingPaymentId}/approve` | Approve a pending payment |
| POST | `/api/banking/payments/{pendingPaymentId}/reject` | Reject a pending payment |
| POST | `/api/banking/payments/{pendingPaymentId}/currency-remediation` | Remediate a payment's currency |
| POST | `/api/banking/payments/{pendingPaymentId}/bank-evidence` | Record bank evidence for a payment |
| GET | `/api/banking/transactions` | Bank transaction records, optionally filtered by `entityId` |
| POST | `/api/dev/seed/bank-transactions` | Seed synthetic bank transactions; mapped only in Development and Test hosts, requires `AdminMaintenance` |

### Bank transfers (`/api/plaid/transfers/*`)

Every route requires `ManageDirectLending`. The three payment routes take a required `entityId`
query parameter and return `404` for a payment of another entity. All four return `404` for a payment
that does not record the caller's tenant and company. The payment routes never submit a transfer.
See [Plaid Provider Operations](../operators/plaid-provider-operations.md#following-a-transfer).

| Method | Route | Description |
|--------|-------|-------------|
| POST | `/api/plaid/transfers/sandbox` | Create a transfer for an approved payment; off by default |
| GET | `/api/plaid/transfers/{pendingPaymentId}` | Retained transfer state and history |
| POST | `/api/plaid/transfers/{pendingPaymentId}/status` | Read the status from Plaid and retain it |
| POST | `/api/plaid/transfers/{pendingPaymentId}/resolution` | Record what an operator found about an uncertain transfer |

### External liabilities (`/api/fund-accounts/external-liabilities`)

Every route requires `ManageDirectLending` or `AdminMaintenance` and a required `fundProfileId` query
parameter naming a fund of the caller's tenant and company. Amounts and rates are JSON strings;
`null` means unknown. See
[External Liability Observation](../domain/external-liability-observation.md).

| Method | Route | Description |
|--------|-------|-------------|
| POST | `/api/fund-accounts/external-liabilities` | Record or correct an observation (`201`) |
| GET | `/api/fund-accounts/external-liabilities` | Current observation per facility, with history |
| GET | `/api/fund-accounts/external-liabilities/totals` | Principal per currency beside broker margin; never added or converted |

### Money market funds (`/api/security-master/money-market-funds/*`)

Reads (including `POST .../search`) require `ViewSecurityMaster` or `ModifySecurityMaster`;
`POST .../{securityId}/rebuild` requires `ModifySecurityMaster`.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/security-master/money-market-funds/{securityId}` | MMF reference record |
| POST | `/api/security-master/money-market-funds/search` | Search MMFs by filter criteria |
| GET | `/api/security-master/money-market-funds/{securityId}/liquidity` | Liquidity projection for one MMF |
| GET | `/api/security-master/money-market-funds/liquidity/liquid` | All active MMFs in the Liquid state |
| GET | `/api/security-master/money-market-funds/{securityId}/sweep-profile` | Sweep-eligibility and liquidity-fee profile |
| GET | `/api/security-master/money-market-funds/family/{familyName}` | Fund-family projection |
| POST | `/api/security-master/money-market-funds/{securityId}/rebuild` | Rebuild projections for one MMF |
| GET | `/api/security-master/money-market-funds/rebuild/checkpoints` | Projection rebuild checkpoints |

### Security Master reclassification reports

Both routes are report-only scans under ADR-022 canonical asset-class homes: they propose changes and
never write. Applying a proposal is a governed Security Master amendment. Both require
`AdminMaintenance` and return `403` otherwise.

| Method | Route | Description |
|--------|-------|-------------|
| POST | `/api/security-master/structured-credit-reclassification/report` | Propose `StructuredCredit` terms for legacy securitised `Bond` and `CustomAsset` rows |
| POST | `/api/security-master/profile-promotion/{profileId}/report` | Dry-run `CustomAsset` records pinned to a reclassifying profile under the profile's target class; returns `400` when `profileId` is not a reclassifying profile |

Operator procedure: [Security Master custom-asset promotion](../operators/security-master-custom-asset-promotion.md).

### Packaging (`/api/packaging/*`)

| Method | Route | Description |
|--------|-------|-------------|
| POST | `/api/packaging/create` | Create a portable data package |
| POST | `/api/packaging/import` | Import a package into storage |
| POST | `/api/packaging/validate` | Validate a package's integrity |
| GET | `/api/packaging/list` | List available packages |
| GET | `/api/packaging/contents` | List contents of a specific package (`?path=`) |
| GET | `/api/packaging/download/{fileName}` | Download a package file |
| DELETE | `/api/packaging/{fileName}` | Delete a package file |

### Maintenance (`/api/maintenance/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/maintenance/schedules` | List all maintenance schedules |
| POST | `/api/maintenance/schedules` | Create a maintenance schedule |
| GET | `/api/maintenance/schedules/{scheduleId}` | Get a specific schedule |
| PUT | `/api/maintenance/schedules/{scheduleId}` | Update a schedule; returns `409 Conflict` for a stale retained revision |
| DELETE | `/api/maintenance/schedules/{scheduleId}` | Delete a schedule |
| POST | `/api/maintenance/schedules/{scheduleId}/enable` | Enable a schedule |
| POST | `/api/maintenance/schedules/{scheduleId}/disable` | Disable a schedule |
| POST | `/api/maintenance/schedules/{scheduleId}/trigger` | Trigger a schedule immediately; returns `409 Conflict` while that schedule already has queued or running work |
| POST | `/api/maintenance/schedules/{scheduleId}/run` | Compatibility alias for immediate schedule execution with the same `409 Conflict` behavior |
| GET | `/api/maintenance/schedules/{scheduleId}/executions` | Execution history for a schedule |
| GET | `/api/maintenance/schedules/{scheduleId}/summary` | Summary for a specific schedule |
| GET | `/api/maintenance/schedules/summary` | Summary across all schedules |
| POST | `/api/maintenance/execute` | Run a maintenance task immediately |
| POST | `/api/maintenance/executions/{executionId}/cancel` | Cancel a running execution |
| GET | `/api/maintenance/executions` | List all executions |
| GET | `/api/maintenance/executions/{executionId}` | Get a specific execution |
| GET | `/api/maintenance/executions/failed` | List failed executions |
| POST | `/api/maintenance/executions/cleanup` | Clean up old execution records |
| GET | `/api/maintenance/statistics` | Overall maintenance statistics |
| GET | `/api/maintenance/status` | Current maintenance service status |
| POST | `/api/maintenance/validate-cron` | Validate a cron expression |
| GET | `/api/maintenance/presets` | List available maintenance task presets |
| GET | `/api/maintenance/task-types` | List available task type identifiers |

Maintenance cron validation accepts five-field expressions plus Meridian's ordinal-weekday
extension `d#n` in the day-of-week field (for example, `0#1` means the first Sunday). When both
day-of-month and day-of-week are restricted, standard day-field OR semantics apply.

### Quality Drops (`/api/quality/drops/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/quality/drops` | Dropped event statistics |
| GET | `/api/quality/drops/{symbol}` | Drops for specific symbol |

`GET /api/quality/errors/statistics` retains the existing `totalErrors` and `errorRate` meanings:
both describe the bounded records currently retained. The additive `retainedTotalErrors` and
`retainedErrorRate` fields make that scope explicit, while `lifetimeTotalErrors` and
`lifetimeErrorRate` report detections over the current tracker generation.

### Environment Designer (`/api/environment-designer/*`)

These endpoints expose the company-umbrella environment designer workflow used by the WPF
governance admin surface.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/environment-designer/drafts` | List environment drafts ordered by last update. |
| GET | `/api/environment-designer/drafts/{draftId}` | Load a single environment draft. |
| POST | `/api/environment-designer/drafts` | Create a new environment draft. |
| PUT | `/api/environment-designer/drafts/{draftId}` | Save an edited environment draft. |
| DELETE | `/api/environment-designer/drafts/{draftId}` | Delete an environment draft. |
| POST | `/api/environment-designer/validate` | Validate a draft, optionally against a publish plan. |
| POST | `/api/environment-designer/publish/preview` | Preview publish diff and destructive-change status. |
| POST | `/api/environment-designer/publish` | Publish a draft and create a new versioned runtime projection. |
| GET | `/api/environment-designer/versions` | List published versions, optionally filtered by organization. |
| GET | `/api/environment-designer/versions/current` | Get the current published version for an organization or the latest current version. |
| GET | `/api/environment-designer/versions/{versionId}` | Load a published version. |
| POST | `/api/environment-designer/versions/{versionId}/rollback` | Roll back the current published version pointer. |
| GET | `/api/environment-designer/runtime/current` | Fetch the current published runtime projection. |
| GET | `/api/environment-designer/runtime/versions/{versionId}` | Fetch the runtime projection for a specific published version. |


### Workstation financial values

These reads retain legacy display fields for existing clients. New consumers should use the
optional `WorkstationFinancialValueDto` object when available. The absence of that object means
no exact evidence was supplied. Never parse a formatted label to recover an amount.

| Read | Exact evidence |
| --- | --- |
| `GET /api/workstation/portfolio` and `GET /api/workstation/portfolio/summary` | Metric cards supply exact gross and net exposure, independent realized and unrealized P&L, cash, book value and open position count when supported. Only marked positions contribute to exposure. P&L can retain observations without a current mark. |
| `GET /api/workstation/trading` and Portfolio | `WorkstationTradingPositionRow` can include signed `quantityValue` and `contractMultiplierValue` for a verified book. Trading sets `positionsAvailable` to distinguish unavailable data from a verified empty list. |
| `GET /api/portfolio/household` | Each authorized `BrokerageHouseholdAccountDto` can carry `cashValue`, `equityValue` and `buyingPowerValue`. Each `BrokerageHouseholdPositionDto` can carry `quantityUnit` (shares or contracts when known), `quantityValue`, `averageEntryPriceValue`, `marketPriceValue`, `marketValueAmount` and `unrealizedPnlValue`. |

For a scoped book, send a single authorized `fundAccountId` GUID. The Portfolio workspace
echoes the verified identity. A mismatched or unsupported scope withholds the figures and
position rows. A verified flat book has an exact `PositionCount` of zero. Check this evidence
before treating an empty list as flat. Account-scoped reads exclude unallocated run history.

`exactValue` is signed invariant decimal text. Preserve all digits through JSON parsing and
formatting. `currency` can be absent for a quantity or unknown for money. `basis` identifies
the measure. `observedAtUtc` carries the source observation, when known.

`FinancialAvailabilityConverter` writes `WorkstationFinancialAvailability` as a string.
`Complete` describes coverage for this measure only. `Partial` carries a positive `coveredCount`
below `totalCount`. `Stale` retains the last value. `Unavailable` carries no decimal and may
include `unavailableReason`. Neither coverage nor a completed refresh establishes mark freshness.

Household exact values require retained evidence of snapshot completeness. Per-currency
`BrokerageHouseholdCurrencyTotalDto` totals can carry `cashValue` and `equityValue`.
Buying power remains account-specific. A legacy Alpaca unrealized P&L of zero is ambiguous because the provider
can omit that field. Use the availability state and keep currencies separate.

### Workstation Accounting Control Routes (v1 additive compatibility)

The workstation accounting-control workflows use additive-compatible v1 contracts.
Clients must tolerate additional JSON fields and additive state values without breaking existing
flows. Legacy governance/data-operations aliases remain compatibility routes for retained clients.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/workstation/accounting` | Accounting workspace payload for ledger, reconciliation, approvals, and accounting-control posture. |
| GET | `/api/workstation/data` | Data workspace payload for provider posture, backfill, storage, and quality handoffs. |
| GET | `/api/workstation/data/ingestion-operations` | Filterable durable ingestion-job summary with checkpoint, retry, failure, action, and evidence posture. |
| GET | `/api/workstation/data/ingestion-operations/{jobId}` | Ingestion job detail with checkpoint and per-symbol progress. |
| POST | `/api/workstation/data/ingestion-operations/{jobId}/actions/{action}` | Apply a permitted pause, resume, retry, or cancel transition with rationale, idempotency, and retained evidence. |
| GET | `/api/workstation/data/storage-assurance` | Consolidated storage health, quality, canonicalization, capacity, tier, alert, and permission posture. |
| POST | `/api/workstation/data/storage-assurance/actions/preview` | Preview a quality check, temporary-file cleanup, or copy-only tier migration. |
| POST | `/api/workstation/data/storage-assurance/actions/execute` | Execute an unexpired preview after permission, rationale, typed-confirmation, and candidate revalidation checks. |
| GET | `/api/workstation/trading/readiness` | Trading readiness projection with operator sign-off and accounting-control work-item posture. |
| GET | `/api/workstation/operator/inbox` | Account-scoped operator queue for readiness + reconciliation work. |
| GET | `/api/workstation/scope-options` | Entities, funds and fund accounts the caller may scope to (`WorkstationScopeOptionsDto`). Open to any authenticated session with tenant and company scope; filtered to the caller's scoped grants (`AdminMaintenance` sees all). |
| GET | `/api/workstation/trading` | Trading shell payload that embeds readiness state. |
| GET | `/api/execution/sessions/{sessionId}/replay` | Replay explainability payload used for readiness verification evidence. |

See [Reconciliation Operations](../operators/reconciliation-operations.md),
[Fund Operations Persistence Cutover](../operators/fund-ops-persistence-cutover.md), and
[Reconciliation Break Taxonomy](reconciliation-break-taxonomy.md) for transition rules, required
metadata, approval gates, and rejection/reopen guidance.

### Health (`/healthz`, `/api/*`)

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/healthz` | Kubernetes health probe |
| GET | `/readyz` | Kubernetes readiness probe |
| GET | `/livez` | Kubernetes liveness probe |
| GET | `/health` | Comprehensive health status |
| GET | `/ready` | Readiness check |
| GET | `/live` | Liveness check |
| GET | `/metrics` | Prometheus metrics |
| GET | `/api/status` | Full system status |
| GET | `/api/health/detailed` | Detailed health check |
| GET | `/api/errors` | Error log with filtering |
| GET | `/api/backpressure` | Backpressure status |
| GET | `/api/events/stream` | Server-Sent Events stream |

## Maintenance checklist

When adding or changing public APIs:

1. Update XML documentation comments in source.
2. Regenerate docs with DocFX.
3. Verify generated pages include new members and examples.
4. Cross-link relevant architecture or provider docs when behavior changes.

---

**See also:** [Architecture Overview](../architecture/overview.md) · [Domain Model](../architecture/domains.md) · [Provider Capability Matrix](provider-capability-matrix.md)

---

**Version:** 1.6.3
**Last Updated:** 2026-12-16
**Audience:** Contributors maintaining the HTTP API surface and AI assistants working on endpoint documentation.


### Coverage-Reported Gaps (Workstation + Config Alias)

The coverage audit also tracks workstation shell routes and compatibility aliases.

| Method | Route | Description |
|--------|-------|-------------|
| GET | `/api/config/data-sources` | Backward-compatible alias for data source listing (`/api/config/datasources`). |
| POST | `/api/config/data-sources` | Backward-compatible alias for create/update of data sources. |
| GET | `/session` | Legacy/session route marker reported by coverage scanner; workstation session data is served at `/api/workstation/session`. |
| GET | `/research` | Legacy/research route marker reported by coverage scanner; Strategy payload is served at `/api/workstation/strategy`, with `/api/workstation/research` retained as a compatibility alias. |
| GET | `/workstation` | Workstation shell entry point that serves the React index page. |
| GET | `/workstation/{*path}` | SPA fallback route for workstation client-side navigation. |

<!-- BEGIN GENERATED HTTP DECLARATION REFERENCE -->
## HTTP declaration reference

Generated by `python3 build/scripts/docs/render-endpoint-reference.py`; verify without writing with `--check`.

This source reference records literal `MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapHead`, and `MapOptions` declarations. It preserves separate HTTP methods on the same path. Group prefixes declared locally are composed and route constraints are normalized (`{id:guid}` becomes `{id}`); inspect the linked source for the original constraints.

**Relative declaration** means a mapping method receives its group from a caller. Its displayed path is a fragment, not a standalone URL. Where local mapping-method calls can be followed, caller-derived paths are shown as mounts; versioned aliases are preserved. The receiver and source identify the registration context; dynamic callers may add other mounts. Constant-based route declarations are outside this literal-declaration reference. This is a lexical source reference, not a runtime route inventory, authorization specification, or proof that a host registers an endpoint.

Handler parameters retain C# binding types, including injected services and infrastructure parameters; they are not all request-body fields. Body-read operations list explicitly decoded types. Response entries quote declared `.Produces*` metadata and observed `Results`/`TypedResults` factories, not an exhaustive response schema or status guarantee. A dash means the declaration supplies no extractable metadata; follow the source and detailed contracts above.


### AccountActivityExchangeEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/portfolio/activity-exchange/profiles/{profileId}` | PUT | `async (string profileId, HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | `WithName("SaveAccountActivityProfile")` | [L41](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L41) |
| `/api/portfolio/activity-exchange/profiles` | GET | `async (HttpContext context) => …` | `Results.Json` | `WithName("ListAccountActivityProfiles")` | [L53](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L53) |
| `/api/portfolio/activity-exchange/profiles/{profileId}` | GET | `async (string profileId, int? revision, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetAccountActivityProfile")` | [L60](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L60) |
| `/api/portfolio/activity-exchange/stages` | POST | `async (string profileId, string? fileName, HttpContext context) => …` | `Results.Json` | `WithName("StageAccountActivityFile")` | [L67](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L67) |
| `/api/portfolio/activity-exchange/stages` | GET | `async (int? limit, HttpContext context) => …` | `Results.Json` | `WithName("ListAccountActivityStages")` | [L77](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L77) |
| `/api/portfolio/activity-exchange/stages/{stageId}/retention` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetAccountActivityStageRetention")` | [L84](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L84) |
| `/api/portfolio/activity-exchange/stages/{stageId}` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetAccountActivityStage")` | [L92](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L92) |
| `/api/portfolio/activity-exchange/stages/{stageId}/rejections.csv` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.Text` | `WithName("ExportAccountActivityRejections")` | [L98](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L98) |
| `/api/portfolio/activity-exchange/stages/{stageId}/activity.csv` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportAccountActivityStage")` | [L104](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L104) |
| `/api/portfolio/activity-exchange/stages/{stageId}/activity.xlsx` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportAccountActivityStageWorkbook")` | [L110](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L110) |
| `/api/portfolio/activity-exchange/stages/{stageId}/retain` | POST | `async (string stageId, HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | `WithName("RetainAccountActivityStage")` | [L117](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L117) |
| `/api/portfolio/activity-exchange/registers/activity.csv` | GET | `async (string sourceSystem, string accountId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportAccountActivityRegister")` | [L130](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L130) |
| `/api/portfolio/activity-exchange/registers/activity.xlsx` | GET | `async (string sourceSystem, string accountId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportAccountActivityRegisterWorkbook")` | [L140](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L140) |
| `/api/portfolio/activity-exchange/roll-forwards` | GET | `async (string openingStageId, string closingStageId, ActivityCashDateBasis cashDateBasis, string? activityStageId, string? activitySourceSystem, ExchangeIdentityBasis? identityBasis, HttpContext context) => …` | `Results.Json` | `WithName("RollForwardAccountActivity")` | [L150](../../src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs#L150) |

### ArchiveMaintenanceEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/maintenance/schedules/{scheduleId}` | PUT | `async (ArchiveMaintenanceScheduleManager scheduleManager, string scheduleId, UpdateMaintenanceScheduleRequest req, CancellationToken ct) => …` | `Results.NotFound`; `Results.Json`; `Results.BadRequest`; `Results.Conflict` | — | [L37](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L37) |
| `/api/maintenance/schedules/{scheduleId}` | DELETE | `async (ArchiveMaintenanceScheduleManager scheduleManager, string scheduleId, CancellationToken ct) => …` | `Results.Ok`; `Results.NotFound` | — | [L99](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L99) |
| `/api/maintenance/schedules/{scheduleId}/trigger` | POST | `async (ScheduledArchiveMaintenanceService maintenanceService, string scheduleId, CancellationToken ct) => …` | `Results.Json`; `Results.BadRequest`; `Results.NotFound`; `Results.Conflict` | — | [L119](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L119) |
| `/api/maintenance/execute` | POST | `async (ScheduledArchiveMaintenanceService maintenanceService, ExecuteMaintenanceRequest req, CancellationToken ct) => …` | `Results.BadRequest`; `Results.Json` | — | [L143](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L143) |
| `/api/maintenance/executions/{executionId}/cancel` | POST | `async (ScheduledArchiveMaintenanceService maintenanceService, string executionId) => …` | `Results.Ok`; `Results.NotFound` | — | [L168](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L168) |
| `/api/maintenance/executions` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager, int? limit) => …` | `Results.Json` | — | [L185](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L185) |
| `/api/maintenance/executions/{executionId}` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager, string executionId) => …` | `Results.NotFound`; `Results.Json` | — | [L199](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L199) |
| `/api/maintenance/schedules/{scheduleId}/executions` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager, string scheduleId, int? limit) => …` | `Results.Json` | — | [L215](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L215) |
| `/api/maintenance/executions/failed` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager, int? limit) => …` | `Results.Json` | — | [L230](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L230) |
| `/api/maintenance/schedules/summary` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager) => …` | `Results.Json` | — | [L246](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L246) |
| `/api/maintenance/schedules/{scheduleId}/summary` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager, string scheduleId, int? recentCount) => …` | `Results.Json` | — | [L258](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L258) |
| `/api/maintenance/statistics` | GET | `async (ArchiveMaintenanceScheduleManager scheduleManager, int? hours) => …` | `Results.Json` | — | [L273](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L273) |
| `/api/maintenance/status` | GET | `async (ScheduledArchiveMaintenanceService maintenanceService) => …` | `Results.Json` | — | [L301](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L301) |
| `/api/maintenance/validate-cron` | POST | `async (ValidateMaintenanceCronRequest req) => …` | `Results.BadRequest`; `Results.Json` | — | [L315](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L315) |
| `/api/maintenance/presets` | GET | `async () => …` | `Results.Json` | — | [L355](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L355) |
| `/api/maintenance/task-types` | GET | `async () => …` | `Results.Json` | — | [L412](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L412) |
| `/api/maintenance/executions/cleanup` | POST | `async (ArchiveMaintenanceScheduleManager scheduleManager, CleanupHistoryRequest? req) => …` | `Results.Ok` | — | [L434](../../src/Meridian.Ui.Shared/Endpoints/ArchiveMaintenanceEndpoints.cs#L434) |

### BankingEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/banking/payments` | POST | `async (JsonElement body, HttpContext context) => …` | `Produces<PendingPaymentDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("InitiatePayment")` | [L27](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L27) |
| `/api/banking/payments/pending` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<PendingPaymentDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetPendingPayments")` | [L89](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L89) |
| `/api/banking/payments/{pendingPaymentId}/currency-remediation` | POST | `async (Guid pendingPaymentId, JsonElement body, HttpContext context) => …` | `Produces<PendingPaymentDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status409Conflict)`; `Produces(StatusCodes.Status422UnprocessableEntity)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RemediatePaymentCurrency")` | [L120](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L120) |
| `/api/banking/payments/{pendingPaymentId}/approve` | POST | `async (Guid pendingPaymentId, JsonElement body, HttpContext context) => …` | `Produces<PendingPaymentDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status409Conflict)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ApprovePayment")` | [L176](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L176) |
| `/api/banking/payments/{pendingPaymentId}/reject` | POST | `async (Guid pendingPaymentId, JsonElement body, HttpContext context) => …` | `Produces<PendingPaymentDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status409Conflict)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RejectPayment")` | [L229](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L229) |
| `/api/banking/payments/{pendingPaymentId}/bank-evidence` | POST | `async (Guid pendingPaymentId, JsonElement body, HttpContext context) => …` | `Produces<BankTransactionDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status409Conflict)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RecordPaymentBankEvidence")` | [L286](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L286) |
| `/api/banking/transactions` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<BankTransactionDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetBankTransactions")` | [L347](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L347) |
| `/api/dev/seed/bank-transactions` | POST | `async (JsonElement body, HttpContext context) => …` | `Produces<BankTransactionSeedResultDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("SeedBankTransactions")` | [L375](../../src/Meridian.Ui.Shared/Endpoints/BankingEndpoints.cs#L375) |

### BrokerageConnectionEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/brokerage-connections/robinhood/connect` | POST | `async (HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("StartRobinhoodBrokerageConnection")` | [L21](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L21) |
| `/api/brokerage-connections/robinhood/status` | GET | `async (HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("GetRobinhoodBrokerageConnectionStatus")` | [L37](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L37) |
| `/api/brokerage-connections/robinhood/callback` | GET | `async (string? code, string? state, string? error, HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("CompleteRobinhoodBrokerageConnection")` | [L53](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L53) |
| `/api/brokerage-connections/robinhood` | DELETE | `async (HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("RevokeRobinhoodBrokerageConnection")` | [L69](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L69) |
| `/api/brokerage-connections/alpaca/status` | GET | `async (HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status501NotImplemented)` | `WithName("GetAlpacaBrokerageConnectionStatus")` | [L88](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L88) |
| `/api/brokerage-connections/alpaca/connect` | POST | `async (AlpacaBrokerageConnectionRequestDto request, HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status501NotImplemented)` | `WithName("ConnectAlpacaBrokerageConnection")` | [L102](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L102) |
| `/api/brokerage-connections/alpaca` | DELETE | `async (HttpContext context) => …` | `Produces<BrokerageConnectionStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status501NotImplemented)` | `WithName("RevokeAlpacaBrokerageConnection")` | [L116](../../src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs#L116) |

### ComplianceEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/compliance/approval-requests` | POST | `(HttpContext http, ComplianceApprovalRequestCommand request, [FromServices]IComplianceApprovalStore approvals) => …` | `Results.Json` | — | [L20](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L20) |
| `/api/compliance/approval-requests/{approvalRequestId}/decisions` | POST | `(HttpContext http, string approvalRequestId, ComplianceApprovalDecisionCommand request, [FromServices]IComplianceApprovalStore approvals) => …` | `Results.Ok`; `Results.NotFound`; `Results.Conflict` | — | [L31](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L31) |
| `/api/compliance/actions/evaluate` | POST | `(HttpContext http, ComplianceActionRequest request, [FromServices]ICompliancePolicyEngine policy, [FromServices]ImmutableAuditLogService auditLog) => …` | `Results.Json` | — | [L53](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L53) |
| `/api/compliance/audit/extract` | GET | `(int? after, int? limit, [FromServices]ImmutableAuditLogService auditLog) => …` | `Results.BadRequest`; `Results.Ok` | — | [L73](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L73) |
| `/api/compliance/controls/attestation` | GET | `([FromServices]ImmutableAuditLogService auditLog) => …` | `Results.Ok` | — | [L97](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L97) |
| `/api/compliance/access-reviews/assess` | POST | `async (HttpContext http, AccessReviewRunRequest request, [FromServices]AccessReviewService reviews, CancellationToken ct) => …` | `Results.Ok` | — | [L112](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L112) |
| `/api/compliance/access-reviews/run` | POST | `async (HttpContext http, AccessReviewRunRequest request, [FromServices]AccessReviewService reviews, CancellationToken ct) => …` | `Results.Ok` | — | [L128](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L128) |
| `/api/compliance/access-reviews` | GET | `([FromServices]AccessReviewService reviews) => …` | `Results.Ok` | — | [L150](../../src/Meridian.Ui.Shared/Endpoints/Compliance/ComplianceEndpoints.cs#L150) |

### ConfigEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ConfigEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ConfigEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/config/changes` | GET | `(ConfigStore store) => …` | `Produces<ConfigurationChangeStatus>(200)`; `Results.Json` | `WithName("GetConfigurationChangeStatus")`; `WithDescription("Saved setting impacts, the current revision and collector application evidence; no setting values are returned.")` | [L47](../../src/Meridian.Ui.Shared/Endpoints/ConfigEndpoints.cs#L47) |

### DirectLendingEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/loans/{subjectId}/projections/contractual-runs` | GET | `(Guid subjectId, HttpContext context) => …` | — | — | [L43](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L43) |
| `/api/loans/{loanId}/facility/preview` | POST | `async (Guid loanId, FacilityPreviewRequest request, HttpContext context) => …` | `Produces<FacilityPreview>()`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json`; `Results.ValidationProblem`; `Results.BadRequest` | `WithName("PreviewLoanFacility")` | [L47](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L47) |
| `/api/loans/{loanId}/projections/preview` | POST | `async (Guid loanId, ContractualCashFlowRequest? request, HttpContext context) => …` | `Produces<ContractualCashFlowResult>()`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.BadRequest`; `Results.NotFound`; `Results.Json`; `Results.ValidationProblem` | `WithName("PreviewContractualLoanCashFlows")` | [L77](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L77) |
| `/api/loans` | POST | `async (JsonElement body, HttpContext context) => …` | `Produces<LoanContractDetailDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateLoan")` | [L99](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L99) |
| `/api/loans/{loanId}` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<LoanContractDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetLoan")` | [L129](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L129) |
| `/api/loans/{loanId}/projections/contract` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<LoanContractDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetLoanContractProjection")` | [L144](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L144) |
| `/api/loans/{loanId}/history` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<LoanEventLineageDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanHistory")` | [L159](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L159) |
| `/api/loans/{loanId}/rebuild-state` | POST | `async (Guid loanId, HttpContext context) => …` | `Produces<LoanAggregateSnapshotDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `Results.NotFound`; `Results.Json` | `WithName("RebuildLoanState")` | [L173](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L173) |
| `/api/loans/{loanId}/terms-versions` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<LoanTermsVersionDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanTermsVersions")` | [L199](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L199) |
| `/api/loans/{loanId}/projections/terms-versions` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<LoanTermsVersionDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanTermsVersionProjections")` | [L213](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L213) |
| `/api/loans/{loanId}/terms` | PUT | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanContractDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("AmendLoanTerms")` | [L227](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L227) |
| `/api/loans/{loanId}/activate` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanContractDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ActivateLoan")` | [L258](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L258) |
| `/api/loans/{loanId}/servicing-state` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetLoanServicingState")` | [L288](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L288) |
| `/api/loans/{loanId}/projections/servicing` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetLoanServicingProjection")` | [L303](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L303) |
| `/api/loans/{loanId}/projections/drawdown-lots` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<DrawdownLotDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanDrawdownLotProjections")` | [L318](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L318) |
| `/api/loans/{loanId}/projections/revisions` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<ServicingRevisionDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanServicingRevisionProjections")` | [L332](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L332) |
| `/api/loans/{loanId}/projections/accruals` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<DailyAccrualEntryDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanAccrualEntryProjections")` | [L346](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L346) |
| `/api/loans/{loanId}/drawdowns` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("BookLoanDrawdown")` | [L360](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L360) |
| `/api/loans/{loanId}/rate-resets` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ApplyLoanRateReset")` | [L391](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L391) |
| `/api/loans/{loanId}/payments/principal` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ApplyLoanPrincipalPayment")` | [L422](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L422) |
| `/api/loans/{loanId}/accruals/daily` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<DailyAccrualEntryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("PostDailyLoanAccrual")` | [L453](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L453) |
| `/api/loans/{loanId}/payments` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L484](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L484) |
| `/api/loans/{loanId}/cash-transactions` | GET | `async (Guid loanId, HttpContext context) => …` | `Results.Json` | — | [L540](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L540) |
| `/api/loans/{loanId}/payment-allocations` | GET | `async (Guid loanId, HttpContext context) => …` | `Results.Json` | — | [L548](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L548) |
| `/api/loans/{loanId}/fees` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L556](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L556) |
| `/api/loans/{loanId}/fee-balances` | GET | `async (Guid loanId, HttpContext context) => …` | `Results.Json` | — | [L583](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L583) |
| `/api/loans/operations` | GET | `async (Guid? ledgerBookId, HttpContext context) => …` | `Produces<DirectLendingOperationsReadModelDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetDirectLendingOperations")` | [L591](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L591) |
| `/api/loans/servicer-statements/preview` | POST | `(JsonElement body, HttpContext context) => …` | `Produces(StatusCodes.Status403Forbidden)`; `Produces<ServicerStatementPreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)` | `WithName("PreviewServicerStatement")` | [L604](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L604) |
| `/api/loans/servicer-statements/import` | POST | `(JsonElement body, HttpContext context) => …` | `Produces(StatusCodes.Status403Forbidden)`; `Produces<ServicerStatementImportResultDto>(StatusCodes.Status409Conflict)`; `Produces<ServicerStatementImportResultDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)` | `WithName("ImportServicerStatement")` | [L614](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L614) |
| `/api/loans/servicer-statements/loan-numbers` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<ServicerLoanNumberDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetServicerLoanNumbers")` | [L625](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L625) |
| `/api/loans/servicer-statements/loan-numbers` | DELETE | `async (string? servicer, string? number, HttpContext context) => …` | `Produces(StatusCodes.Status204NoContent)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NoContent`; `Results.NotFound` | `WithName("RemoveServicerLoanNumber")` | [L635](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L635) |
| `/api/loans/servicer-statements/{batchId}` | GET | `async (Guid batchId, HttpContext context) => …` | `Produces<ServicerStatementPreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetServicerStatementBatch")` | [L669](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L669) |
| `/api/loans/servicer-statements/{batchId}/rows` | GET | `async (Guid batchId, HttpContext context) => …` | `Produces<IReadOnlyList<ServicerStatementRowDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetServicerStatementRows")` | [L679](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L679) |
| `/api/loans/servicer-statements/{batchId}/apply` | POST | `(Guid batchId, JsonElement body, HttpContext context) => …` | `Produces(StatusCodes.Status503ServiceUnavailable)`; `Produces<ServicerStatementApplyResultDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status409Conflict)`; `Results.Problem`; `Results.BadRequest`; `Results.NotFound`; `Results.Json` | `WithName("ApplyServicerStatementRows")` | [L689](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L689) |
| `/api/loans/servicer-statements/{batchId}/rows/{rowId}/apply-outcome` | POST | `(Guid batchId, string rowId, JsonElement body, HttpContext context) => …` | `Produces<ServicerStatementPreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status409Conflict)`; `Results.BadRequest`; `Results.NotFound`; `Results.Json` | `WithName("ResolveServicerStatementApplyOutcome")` | [L723](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L723) |
| `/api/loans/servicer-statements/reviews` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<ServicerRemittanceReviewDto>>()`; `Results.Json` | `WithName("ListOpenServicerRemittanceReviews")` | [L750](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L750) |
| `/api/loans/servicer-statements/reviews/{reviewId}` | GET | `async (Guid reviewId, HttpContext context) => …` | `Produces<ServicerRemittanceReviewDto>()`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetServicerRemittanceReview")` | [L761](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L761) |
| `/api/loans/servicer-statements/reviews/{reviewId}` | POST | `(Guid reviewId, JsonElement body, HttpContext context) => …` | `Produces<ServicerStatementImportResultDto>()`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status409Conflict)`; `Results.BadRequest` | `WithName("ReviewServicerRemittance")` | [L774](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L774) |
| `/api/loans/{loanId}/collateral` | GET | `async (Guid loanId, HttpContext context) => …` | `Produces<IReadOnlyList<CollateralDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLoanCollateral")` | [L799](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L799) |
| `/api/loans/{loanId}/collateral` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("AddLoanCollateral")` | [L809](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L809) |
| `/api/loans/{loanId}/collateral/remove` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RemoveLoanCollateral")` | [L839](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L839) |
| `/api/loans/{loanId}/collateral/value` | PUT | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("UpdateLoanCollateralValue")` | [L869](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L869) |
| `/api/loans/{loanId}/status-transitions` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("TransitionLoanStatus")` | [L899](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L899) |
| `/api/loans/{loanId}/pik` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ToggleLoanPik")` | [L929](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L929) |
| `/api/loans/index-fixings` | POST | `async (JsonElement body, HttpContext context) => …` | `Produces<DirectLendingIndexFixingDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RecordDirectLendingIndexFixing")` | [L961](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L961) |
| `/api/loans/index-fixings` | GET | `async (string? index, DateOnly? from, DateOnly? to, HttpContext context) => …` | `Produces<IReadOnlyList<DirectLendingIndexFixingDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetDirectLendingIndexFixings")` | [L991](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L991) |
| `/api/loans/{loanId}/rate-resets/scheduled` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status422UnprocessableEntity)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ApplyScheduledLoanRateReset")` | [L1005](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1005) |
| `/api/loans/{loanId}/pik/capitalizations` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("CapitalizeLoanPik")` | [L1036](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1036) |
| `/api/loans/{loanId}/schedules/servicing` | GET | `async (Guid loanId, DateOnly? from, DateOnly? to, HttpContext context) => …` | `Produces<LoanServicingSchedulePreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json`; `Results.ValidationProblem` | `WithName("GetLoanServicingSchedulePreview")` | [L1066](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1066) |
| `/api/loans/{loanId}/restructures` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanContractDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RestructureLoan")` | [L1090](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1090) |
| `/api/loans/{loanId}/amortization/discount-premium` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("AmortizeLoanDiscountPremium")` | [L1120](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1120) |
| `/api/loans/{loanId}/writeoffs` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L1150](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1150) |
| `/api/loans/{loanId}/unapplied-cash/apply` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ApplyLoanUnappliedCash")` | [L1179](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1179) |
| `/api/loans/{loanId}/unapplied-cash/refund` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RefundLoanUnappliedCash")` | [L1211](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1211) |
| `/api/loans/{loanId}/prepayment-penalties` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ChargeLoanPrepaymentPenalty")` | [L1241](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1241) |
| `/api/loans/{loanId}/prepayment-penalty` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …` | `Produces<LoanServicingStateDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L1271](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1271) |
| `/api/loans/{loanId}/projections` | POST | `async (Guid loanId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Results.Problem`; `Results.Json` | — | [L1300](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1300) |
| `/api/loans/{loanId}/projections` | GET | `async (Guid loanId, HttpContext context) => …` | `Results.Json` | — | [L1328](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1328) |
| `/api/projections/{projectionRunId}/flows` | GET | `async (Guid projectionRunId, HttpContext context) => …` | `Results.Json` | — | [L1336](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1336) |
| `/api/loans/{loanId}/journals` | GET | `async (Guid loanId, HttpContext context) => …` | `Results.Json` | — | [L1345](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1345) |
| `/api/journals/{journalEntryId}/post` | POST | `async (Guid journalEntryId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L1353](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1353) |
| `/api/loans/{loanId}/reconcile` | POST | `async (Guid loanId, ReconcileLoanRequest? request, HttpContext context) => …` | `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L1376](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1376) |
| `/api/loans/{loanId}/reconciliation-runs` | GET | `async (Guid loanId, HttpContext context) => …` | `Results.Json` | — | [L1454](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1454) |
| `/api/reconciliation/{runId}/results` | GET | `async (Guid runId, HttpContext context) => …` | `Results.Json` | — | [L1462](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1462) |
| `/api/reconciliation/exceptions` | GET | `async (HttpContext context) => …` | `Results.Json` | — | [L1471](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1471) |
| `/api/reconciliation/exceptions/{exceptionId}/resolve` | POST | `async (Guid exceptionId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L1480](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1480) |
| `/api/servicer-reports` | POST | `(JsonElement body, HttpContext context) => …` | `Results.BadRequest`; `Results.Json` | — | [L1514](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1514) |
| `/api/servicer-reports/{batchId}` | GET | `async (Guid batchId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L1536](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1536) |
| `/api/servicer-reports/{batchId}/position-lines` | GET | `async (Guid batchId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L1546](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1546) |
| `/api/servicer-reports/{batchId}/transaction-lines` | GET | `async (Guid batchId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L1555](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1555) |
| `/api/loans/rebuild-checkpoints` | GET | `async (HttpContext context) => …` | `Results.Json` | — | [L1564](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1564) |
| `/api/loans/rebuild-all` | POST | `async (HttpContext context) => …` | `Results.Json` | — | [L1584](../../src/Meridian.Ui.Shared/Endpoints/DirectLendingEndpoints.cs#L1584) |

### EnvironmentDesignerEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/environment-designer/drafts` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<EnvironmentDraftDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("ListEnvironmentDrafts")` | [L20](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L20) |
| `/api/environment-designer/drafts/{draftId}` | GET | `async (Guid draftId, HttpContext context) => …` | `Produces<EnvironmentDraftDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetEnvironmentDraft")` | [L32](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L32) |
| `/api/environment-designer/drafts` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateEnvironmentDraftRequest>` | `Produces<EnvironmentDraftDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateEnvironmentDraft")` | [L45](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L45) |
| `/api/environment-designer/drafts/{draftId}` | PUT | `async (Guid draftId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<EnvironmentDraftDto>` | `Produces<EnvironmentDraftDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("SaveEnvironmentDraft")` | [L65](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L65) |
| `/api/environment-designer/drafts/{draftId}` | DELETE | `async (Guid draftId, HttpContext context) => …` | `Produces(StatusCodes.Status204NoContent)`; `Results.NoContent` | `WithName("DeleteEnvironmentDraft")` | [L87](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L87) |
| `/api/environment-designer/validate` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<ValidateDraftEnvelope>` | `Produces<EnvironmentValidationResultDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("ValidateEnvironmentDraft")` | [L100](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L100) |
| `/api/environment-designer/publish/preview` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<EnvironmentPublishPlanDto>` | `Produces<EnvironmentPublishPreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("PreviewEnvironmentPublish")` | [L122](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L122) |
| `/api/environment-designer/publish` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<EnvironmentPublishPlanDto>` | `Produces<PublishedEnvironmentVersionDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("PublishEnvironmentDraft")` | [L142](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L142) |
| `/api/environment-designer/versions` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<PublishedEnvironmentVersionDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("ListPublishedEnvironmentVersions")` | [L162](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L162) |
| `/api/environment-designer/versions/current` | GET | `async (HttpContext context) => …` | `Produces<PublishedEnvironmentVersionDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetCurrentPublishedEnvironmentVersion")` | [L175](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L175) |
| `/api/environment-designer/versions/{versionId}` | GET | `async (Guid versionId, HttpContext context) => …` | `Produces<PublishedEnvironmentVersionDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetPublishedEnvironmentVersion")` | [L189](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L189) |
| `/api/environment-designer/versions/{versionId}/rollback` | POST | `async (Guid versionId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<RollbackEnvironmentVersionRequest>` | `Produces<PublishedEnvironmentVersionDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("RollbackEnvironmentVersion")` | [L202](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L202) |
| `/api/environment-designer/runtime/current` | GET | `async (HttpContext context) => …` | `Produces<PublishedEnvironmentRuntimeDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetCurrentEnvironmentRuntime")` | [L224](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L224) |
| `/api/environment-designer/runtime/versions/{versionId}` | GET | `async (Guid versionId, HttpContext context) => …` | `Produces<PublishedEnvironmentRuntimeDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetEnvironmentRuntimeForVersion")` | [L238](../../src/Meridian.Ui.Shared/Endpoints/EnvironmentDesignerEndpoints.cs#L238) |

### EvidenceEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/workstation/evidence/{subjectKind}/{subjectId}/{fileName}` | GET | `async (string subjectKind, string subjectId, string fileName, HttpContext context) => …` | `Produces(200, contentType : "application/json")`; `Produces<EvidenceEndpointErrorDto>(404)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.NotFound`; `Results.StatusCode`; `Results.File` | `WithName("GetWorkstationEvidenceManifest")` | [L26](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.cs#L26) |
| `/workstation/evidence/vault/{vaultId}` | GET | `async (string vaultId, HttpContext context) => …` | `Produces(200, contentType : "application/json")`; `Produces<EvidenceEndpointErrorDto>(404)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.StatusCode`; `Results.Conflict`; `Results.NotFound`; `Results.File` | `WithName("GetWorkstationEvidenceVaultManifest")` | [L87](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.cs#L87) |

### EvidenceEndpoints.SinglePrincipalAttestation

Source: [src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/attestations/receipts/{receiptId}/export` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations/receipts/{receiptId}/export` | GET | `(Guid receiptId, HttpContext context) => …` | `Produces(StatusCodes.Status200OK, contentType : "application/json")`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.File` | `WithName("ExportPreparerAttestationProof")` | [L17](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L17) |
| `/attestations` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations` | GET | `async Task<IResult>(HttpContext context) => …` | `Produces<SinglePrincipalAttestationWorkspaceDto>()`; `Results.Json` | `WithName("GetSinglePrincipalAttestationWorkspace")` | [L38](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L38) |
| `/attestations/subjects` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations/subjects` | GET | `(string vaultId, string documentId, HttpContext context) => …` | `Produces<SinglePrincipalAttestationSubjectSnapshotDto>()`; `Results.NotFound`; `Results.Json` | `WithName("GetPreparerAttestationSubject")` | [L51](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L51) |
| `/attestations/drafts/{securityId}/{runId}` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations/drafts/{securityId}/{runId}` | GET | `(Guid securityId, Guid runId, HttpContext context) => …` | `Produces<SinglePrincipalAttestationSubjectSnapshotDto>()`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetPreparerDraftCheckSubject")` | [L66](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L66) |
| `/attestations/declaration` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations/declaration` | POST | `(ChangeSinglePrincipalDeclarationRequestDto request, HttpContext context) => …` | `Produces<SinglePrincipalDeclarationDto>()`; `Results.Json` | `WithName("ChangeSinglePrincipalDeclaration")` | [L84](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L84) |
| `/attestations/receipts` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations/receipts` | POST | `(RecordPreparerAttestationRequestDto request, HttpContext context) => …` | `Produces<PreparerAttestationReceiptDto>()`; `Results.NotFound`; `Results.Json` | `WithName("RecordPreparerAttestation")` | [L99](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L99) |
| `/attestations/revocations` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/evidence/attestations/revocations` | POST | `(RevokePreparerAttestationRequestDto request, HttpContext context) => …` | `Produces<PreparerAttestationRevocationDto>()`; `Results.NotFound`; `Results.Json` | `WithName("RevokePreparerAttestation")` | [L123](../../src/Meridian.Ui.Shared/Endpoints/EvidenceEndpoints.SinglePrincipalAttestation.cs#L123) |

### ExecutionEndpoints.Audit

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Audit.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Audit.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/audit` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/audit` | GET | `async (int? take, HttpContext context) => …` | `Produces<IReadOnlyList<ExecutionAuditEntry>>(200)`; `Results.Json` | `WithName("GetExecutionAudit")` | [L18](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Audit.cs#L18) |
| `/audit/search` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/audit/search` | GET | `async (string? searchText, string? runId, string? category, string? action, string? outcome, string? actor, string? symbol, string? correlationId, string? objectKind, string? objectId, string? relatedObjectId, string? orderId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int? limit, HttpContext context) => …` | `Produces<AuditTrailExplorerResultDto>(200)`; `Results.Json` | `WithName("SearchExecutionAuditTrail")` | [L34](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Audit.cs#L34) |

### ExecutionEndpoints.CancelIncidents

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.CancelIncidents.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.CancelIncidents.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/cancel-incidents` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/cancel-incidents` | GET | `async (Guid? fundAccountId, int? take, HttpContext context) => …` | `Produces<CancelAllIncidentHistoryDto>()`; `Produces(400)`; `Produces(403)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionCancelIncidents")` | [L23](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.CancelIncidents.cs#L23) |
| `/cancel-incidents/{incidentId}` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/cancel-incidents/{incidentId}` | GET | `async (string incidentId, Guid? fundAccountId, HttpContext context) => …` | `Produces<CancelAllIncidentDto>()`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetExecutionCancelIncident")` | [L41](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.CancelIncidents.cs#L41) |

### ExecutionEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/execution/account` | GET | `(HttpContext context) => …` | `Produces<ExecutionAccountSnapshot>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionAccount")` | [L66](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L66) |
| `/api/execution/positions` | GET | `(HttpContext context) => …` | `Produces<ExecutionPosition[]>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionPositions")` | [L86](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L86) |
| `/api/execution/positions/blotter` | GET | `(Guid? fundAccountId, HttpContext context) => …` | `Produces<ExecutionBlotterSnapshotResponse>(200)`; `Produces(403)`; `Produces(503)` | `WithName(PositionBlotterEndpointName)` | [L99](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L99) |
| `/api/execution/portfolio` | GET | `(HttpContext context) => …` | `Produces<ExecutionPortfolioSnapshot>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionPortfolio")` | [L106](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L106) |
| `/api/execution/orders` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<OrderState>>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetOpenOrders")` | [L128](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L128) |
| `/api/execution/orders/{orderId}` | GET | `async (string orderId, HttpContext context) => …` | `Produces<OrderState>(200)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetOrderById")` | [L141](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L141) |
| `/api/execution/orders/submit` | POST | `async (JsonElement ticket, string? paperSessionId, HttpContext context) => …` | `Produces<OrderResult>(201)`; `Produces<OrderResult>(202)`; `Produces<OrderResult>(400)`; `Produces<OrderResult>(403)`; `Produces<OrderResult>(409)`; `Produces(429)`; `Produces<OrderResult>(502)`; `Produces(503)`; `ProducesProblem(502)`; `Results.Unauthorized`; `Results.Json`; `Results.BadRequest`; `Results.Problem` | `WithName("SubmitOrder")` | [L157](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L157) |
| `/api/execution/orders/{orderId}/cancel` | POST | `async (string orderId, HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces<TradingActionResult>(400)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("CancelOrder")` | [L318](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L318) |
| `/api/execution/orders/cancel-all` | POST | `async (HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces(400)`; `Produces(403)`; `Produces(429)`; `Produces(503)`; `Results.Problem`; `Results.BadRequest`; `Results.Json` | `WithName("CancelAllOrders")` | [L385](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L385) |
| `/api/execution/health` | GET | `(HttpContext context) => …` | `Produces<ExecutionGatewayHealth>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionHealth")` | [L423](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L423) |
| `/api/execution/capabilities` | GET | `(HttpContext context) => …` | `Produces<OrderGatewayCapabilities>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionCapabilities")` | [L438](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L438) |
| `/api/execution/order-terms` | GET | `(HttpContext context) => …` | `Produces<ExecutionOrderTermsDto>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionOrderTerms")` | [L450](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L450) |
| `/api/execution/controls` | GET | `async (HttpContext context) => …` | `Produces<ExecutionControlsResponse>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionControls")` | [L464](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L464) |
| `/api/execution/controls/circuit-breaker` | POST | `async (UpdateExecutionCircuitBreakerRequest request, HttpContext context) => …` | `Produces<ExecutionControlSnapshot>(200)`; `Produces(403)`; `Produces(429)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("UpdateExecutionCircuitBreaker")` | [L480](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L480) |
| `/api/execution/controls/position-limits/default` | POST | `async (UpdateExecutionDefaultPositionLimitRequest request, HttpContext context) => …` | `Produces<ExecutionControlSnapshot>(200)`; `Produces(403)`; `Produces(429)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("UpdateExecutionDefaultPositionLimit")` | [L597](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L597) |
| `/api/execution/controls/position-limits/{symbol}` | POST | `async (string symbol, UpdateExecutionSymbolPositionLimitRequest request, HttpContext context) => …` | `Produces<ExecutionControlSnapshot>(200)`; `Produces(403)`; `Produces(429)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("UpdateExecutionSymbolPositionLimit")` | [L628](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L628) |
| `/api/execution/controls/manual-overrides` | POST | `async (CreateExecutionManualOverrideRequest request, HttpContext context) => …` | `Produces<ExecutionManualOverride>(201)`; `Produces(403)`; `Produces(429)`; `Produces(400)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json`; `Results.BadRequest` | `WithName("CreateExecutionManualOverride")` | [L659](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L659) |
| `/api/execution/controls/manual-overrides/{overrideId}/clear` | POST | `async (string overrideId, ClearExecutionManualOverrideRequest request, HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces(403)`; `Produces(429)`; `Produces(404)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ClearExecutionManualOverride")` | [L705](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L705) |
| `/api/execution/accounts` | GET | `(HttpContext context) => …` | `Produces<IReadOnlyList<ExecutionAccountDetailSnapshot>>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionAccounts")` | [L758](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L758) |
| `/api/execution/accounts/{accountId}` | GET | `(string accountId, HttpContext context) => …` | `Produces<ExecutionAccountDetailSnapshot>(200)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetExecutionAccountById")` | [L778](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L778) |
| `/api/execution/accounts/{accountId}/positions` | GET | `(string accountId, HttpContext context) => …` | `Produces<ExecutionPosition[]>(200)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetExecutionAccountPositions")` | [L800](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L800) |
| `/api/execution/portfolio/aggregate` | GET | `(HttpContext context) => …` | `Produces<MultiAccountPortfolioSnapshot>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionPortfolioAggregate")` | [L826](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L826) |
| `/api/execution/positions/actions/close` | POST | `(ExecutionPositionActionRequest request, HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces<TradingActionResult>(400)`; `Produces(403)`; `Produces(503)` | `WithName("ClosePositionByKey")` | [L846](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L846) |
| `/api/execution/positions/actions/upsize` | POST | `(ExecutionPositionActionRequest request, HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces<TradingActionResult>(400)`; `Produces(403)`; `Produces(503)` | `WithName("UpsizePositionByKey")` | [L854](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L854) |
| `/api/execution/positions/{symbol}/close` | POST | `(string symbol, Guid? fundAccountId, HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces<TradingActionResult>(400)`; `Produces(403)`; `Produces(429)`; `Produces(503)` | `WithName("ClosePosition")` | [L862](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs#L862) |

### ExecutionEndpoints.PaperSessionReconciliation

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.PaperSessionReconciliation.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.PaperSessionReconciliation.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/sessions/{sessionId}/reconciliation` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/{sessionId}/reconciliation` | GET | `async (string sessionId, DateTimeOffset? cutoff, HttpContext context) => …` | `Produces<PaperSessionCutoffEvidence>(200)`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces(404)`; `Produces(409)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetPaperSessionReconciliation")` | [L23](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.PaperSessionReconciliation.cs#L23) |

### ExecutionEndpoints.ReconciliationReports

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.ReconciliationReports.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.ReconciliationReports.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/accounts/{accountId}/reconciliation-reports` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/accounts/{accountId}/reconciliation-reports` | GET | `async (string accountId, int? limit, HttpContext context) => …` | `Produces<ReconciliationReportHistory>(200)`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionAccountReconciliationReports")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.ReconciliationReports.cs#L19) |

### ExecutionEndpoints.Sessions

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/sessions/{sessionId}/financing` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/{sessionId}/financing` | POST | `async (string sessionId, HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Produces(204)`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces(409)`; `Produces(503)`; `Results.Unauthorized`; `Results.StatusCode`; `Results.Problem`; `Results.BadRequest`; `Results.NoContent` | `WithName("PostPaperSessionFinancing")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L19) |
| `/sessions` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<PaperSessionSummaryDto>>(200)`; `Results.Json` | `WithName("GetExecutionSessions")` | [L61](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L61) |
| `/sessions/{sessionId}` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/{sessionId}` | GET | `async (string sessionId, HttpContext context) => …` | `Produces<PaperSessionDetailDto>(200)`; `Produces(404)`; `Results.NotFound`; `Results.Json` | `WithName("GetExecutionSessionById")` | [L80](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L80) |
| `/sessions/{sessionId}/tca` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/{sessionId}/tca` | GET | `async (string sessionId, HttpContext context) => …` | `Produces<SessionTcaReport>(200)`; `Produces(404)`; `Results.NotFound`; `Results.Json` | `WithName("GetExecutionSessionTcaReport")` | [L97](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L97) |
| `/sessions/create` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/create` | POST | `async (CreatePaperSessionRequest request, HttpContext context) => …` | `Produces<PaperSessionSummaryDto>(201)`; `Produces(400)`; `Produces(429)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.BadRequest`; `Results.Json` | `WithName("CreateExecutionSession")` | [L122](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L122) |
| `/sessions/{sessionId}/close` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/{sessionId}/close` | POST | `async (string sessionId, HttpContext context) => …` | `Produces<TradingActionResult>(200)`; `Produces(404)`; `Produces(409)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("CloseExecutionSession")` | [L198](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L198) |
| `/sessions/{sessionId}/replay` (relative declaration on `group`)<br>Caller-derived mounts: `/api/execution/sessions/{sessionId}/replay` | GET | `async (string sessionId, HttpContext context) => …` | `Produces<PaperSessionReplayVerificationDto>(200)`; `Produces(404)`; `Produces(503)`; `Results.Unauthorized`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("ReplayExecutionSession")` | [L260](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Sessions.cs#L260) |

### ExecutionEndpoints.Workflows

Source: [src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/execution/orders/preview` | POST | `async (JsonElement ticket, HttpContext context) => …` | `Results.BadRequest`; `Results.StatusCode`; `Results.Json` | — | [L23](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L23) |
| `/api/execution/strategy-parity` | GET | `async (Guid accountId, string runId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L50](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L50) |
| `/api/execution/journal/orders` | GET | `async (Guid accountId, string? symbol, string? strategy, string? tag, DateTimeOffset? from, DateTimeOffset? to, string? status, int? take, HttpContext context) => …` | `Results.Json` | — | [L60](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L60) |
| `/api/execution/journal/orders/{orderId}` | GET | `async (string orderId, Guid accountId, string? attemptId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L70](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L70) |
| `/api/execution/journal/orders/{orderId}/timeline` | GET | `async (string orderId, Guid accountId, string? attemptId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L82](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L82) |
| `/api/execution/journal/summary` | GET | `async (Guid accountId, DateTimeOffset? from, DateTimeOffset? to, HttpContext context) => …` | `Results.Json` | — | [L101](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L101) |
| `/api/execution/journal/execution-quality` | GET | `async (Guid accountId, DateTimeOffset? from, DateTimeOffset? to, string? budgetBasisPoints, string? runId, HttpContext context) => …` | `Results.BadRequest`; `Results.Json` | — | [L109](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L109) |
| `/api/execution/notifications` | GET | `async (Guid accountId, HttpContext context) => …` | `Results.Json` | — | [L137](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L137) |
| `/api/execution/notifications/stream` | GET | `async (Guid accountId, HttpContext context) => …` | — | — | [L147](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L147) |
| `/api/execution/alert-settings` | GET | `async (Guid accountId, HttpContext context) => …` | `Results.Json` | — | [L179](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L179) |
| `/api/execution/alert-settings` | POST | `async (ExecutionAlertSettings settings, HttpContext context) => …` | `Results.StatusCode`; `Results.BadRequest`; `Results.NoContent` | — | [L189](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs#L189) |

### ExternalGlPostingEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/policy` | GET | `(string fundProfileId, Guid ledgerBookId, HttpContext ctx) => …` | `Results.Json` | — | [L21](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L21) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/policy` | POST | `(string fundProfileId, Guid ledgerBookId, ExternalGlPolicyRequest request, HttpContext ctx) => …` | `Results.Json` | — | [L33](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L33) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/mapping-profiles` | GET | `(string fundProfileId, Guid ledgerBookId, HttpContext ctx) => …` | `Results.Json` | — | [L41](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L41) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/{periodId}/packages` | GET | `(string fundProfileId, Guid ledgerBookId, Guid periodId, HttpContext ctx) => …` | `Results.Json` | — | [L47](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L47) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/{periodId}/packages` | POST | `(string fundProfileId, Guid ledgerBookId, Guid periodId, ExternalGlPrepareRequest request, HttpContext ctx) => …` | `Results.Json` | — | [L53](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L53) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/{periodId}/packages/{packageId}` | GET | `(string fundProfileId, Guid ledgerBookId, Guid periodId, string packageId, HttpContext ctx) => …` | `Results.NotFound`; `Results.Json` | — | [L67](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L67) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/{periodId}/packages/{packageId}/decision` | POST | `(string fundProfileId, Guid ledgerBookId, Guid periodId, string packageId, ExternalGlDecisionRequest request, HttpContext ctx) => …` | `Results.NotFound`; `Results.Json` | — | [L75](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L75) |
| `/api/accounting-system/posting/{fundProfileId}/{ledgerBookId}/{periodId}/packages/{packageId}/audit` | GET | `(string fundProfileId, Guid ledgerBookId, Guid periodId, string packageId, HttpContext ctx) => …` | `Results.NotFound`; `Results.File` | — | [L86](../../src/Meridian.Ui.Shared/Endpoints/ExternalGlPostingEndpoints.cs#L86) |

### FirstRunEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/workstation/first-run` | GET | `async (HttpContext context, FirstRunExperienceService service, CancellationToken ct) => …` | `Results.Ok`; `Results.Conflict` | — | [L18](../../src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs#L18) |
| `/api/workstation/first-run/complete` | POST | `async (HttpContext context, CompleteFirstRunRequestDto request, FirstRunExperienceService service, CancellationToken ct) => …` | `Results.Ok`; `Results.Conflict`; `Results.BadRequest` | — | [L24](../../src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs#L24) |
| `/api/workstation/first-run/outcomes/complete` | POST | `async (HttpContext context, CompleteActivationOutcomeRequestDto request, FirstRunExperienceService service, CancellationToken ct) => …` | `Results.Ok`; `Results.Conflict`; `Results.BadRequest` | — | [L31](../../src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs#L31) |
| `/api/workstation/desktop/launch` | POST | `(HttpContext context, DesktopLaunchRequest request, [FromServices]DesktopWorkstationLaunchService service) => …` | `Results.NotFound`; `Results.Ok`; `Results.Json` | — | [L38](../../src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs#L38) |
| `/api/auth/desktop-launch/{ticket}` | GET | `(HttpContext context, string ticket, [FromServices]DesktopLaunchTicketService service) => …` | `Results.NotFound`; `Results.Ok` | — | [L61](../../src/Meridian.Ui.Shared/Endpoints/FirstRunEndpoints.cs#L61) |

### FundAccountEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-accounts` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<AccountSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateFundAccount")` | [L40](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L40) |
| `/api/fund-accounts/{accountId}` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<AccountSummaryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetFundAccount")` | [L63](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L63) |
| `/api/fund-accounts` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<AccountSummaryDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("QueryFundAccounts")` | [L82](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L82) |
| `/api/fund-accounts/fund/{fundId}` | GET | `async (Guid fundId, HttpContext context) => …` | `Produces<FundAccountsDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetFundAccounts")` | [L123](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L123) |
| `/api/funds/{fundId}/accounts` | GET | `async (Guid fundId, string? accountType, string? status, HttpContext context) => …` | `Produces<IReadOnlyList<AccountSummaryDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Json` | `WithName("GetFundAccountsByOwnershipTraversal")` | [L141](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L141) |
| `/api/fund-accounts/{accountId}/custodian-details` | PATCH | `async (Guid accountId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<AccountSummaryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("UpdateCustodianAccountDetails")` | [L171](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L171) |
| `/api/fund-accounts/{accountId}/bank-details` | PATCH | `async (Guid accountId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<AccountSummaryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("UpdateBankAccountDetails")` | [L201](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L201) |
| `/api/fund-accounts/{accountId}` | DELETE | `async (Guid accountId, HttpContext context) => …` | `Produces<AccountSummaryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Unauthorized`; `Results.NotFound`; `Results.Json` | `WithName("DeactivateFundAccount")` | [L231](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L231) |
| `/api/fund-accounts/brokerage-sync/accounts` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<WorkstationBrokerageAccountDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("DiscoverBrokerageSyncAccounts")` | [L257](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L257) |
| `/api/portfolio/household` | GET | `async (string? provider, Guid? fundAccountId, HttpContext context) => …` | `Produces<BrokerageHouseholdPortfolioDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("GetBrokerageHouseholdPortfolio")` | [L304](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L304) |
| `/api/fund-accounts/{accountId}/brokerage-sync/status` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<WorkstationBrokerageSyncStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("GetAccountBrokerageSyncStatus")` | [L425](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L425) |
| `/api/fund-accounts/{accountId}/brokerage-sync/link` | POST | `async (Guid accountId, HttpContext context) => …` | `Produces<WorkstationBrokerageAccountLinkDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Problem`; `Results.Json` | `WithName("LinkAccountBrokerageSync")` | [L441](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L441) |
| `/api/fund-accounts/{accountId}/brokerage-sync/link/history` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<BrokerageAccountLinkHistoryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.NotFound`; `Results.Json` | `WithName("GetAccountBrokerageLinkHistory")` | [L466](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L466) |
| `/api/fund-accounts/{accountId}/brokerage-sync/run` | POST | `async (Guid accountId, HttpContext context) => …` | `Produces<WorkstationBrokerageSyncStatusDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("RunAccountBrokerageSync")` | [L486](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L486) |
| `/api/fund-accounts/{accountId}/brokerage-sync/positions` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<IReadOnlyList<FundAccountBrokeragePositionDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Json` | `WithName("GetAccountBrokerageSyncPositions")` | [L506](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L506) |
| `/api/fund-accounts/{accountId}/brokerage-sync/activity` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<FundAccountBrokerageSyncActivityDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.NotFound`; `Results.Json` | `WithName("GetAccountBrokerageSyncActivity")` | [L522](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L522) |
| `/api/fund-accounts/{accountId}/brokerage-sync/reconcile-ledger` | POST | `async (Guid accountId, HttpContext context) => …` | `Produces<ProviderLedgerReconciliationDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("RunProviderLedgerReconciliation")` | [L541](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L541) |
| `/api/fund-accounts/{accountId}/brokerage-sync/reconciliation/latest` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<ProviderLedgerReconciliationDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.NotFound`; `Results.Json` | `WithName("GetLatestProviderLedgerReconciliation")` | [L586](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L586) |
| `/api/fund-accounts/{accountId}/close-readiness` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<FundAccountCloseReadinessDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.NotFound`; `Results.Json` | `WithName("GetFundAccountCloseReadiness")` | [L613](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L613) |
| `/api/fund-accounts/{accountId}/performance` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<BrokeragePortfolioPerformanceDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.BadRequest`; `Results.Json` | `WithName("GetAccountBrokeragePerformance")` | [L643](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L643) |
| `/api/fund-accounts/{accountId}/cash-flow` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<BrokerageCashFlowSummaryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.BadRequest`; `Results.Json` | `WithName("GetAccountBrokerageCashFlow")` | [L662](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L662) |
| `/api/fund-accounts/{accountId}/balance-snapshots` | POST | `async (Guid accountId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<AccountBalanceSnapshotDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("RecordAccountBalanceSnapshot")` | [L683](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L683) |
| `/api/fund-accounts/{accountId}/balance-snapshots` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<IReadOnlyList<AccountBalanceSnapshotDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAccountBalanceHistory")` | [L721](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L721) |
| `/api/fund-accounts/{accountId}/balance-snapshots/latest` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<AccountBalanceSnapshotDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetLatestAccountBalanceSnapshot")` | [L743](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L743) |
| `/api/fund-accounts/{accountId}/sync-history` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<IReadOnlyList<AccountSyncHistoryEntryDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAccountSyncHistory")` | [L764](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L764) |
| `/api/fund-accounts/{accountId}/readiness` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<AccountReadinessSnapshotDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetAccountReadiness")` | [L783](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L783) |
| `/api/fund-accounts/{accountId}/custodian-statements` | POST | `async (Guid accountId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<CustodianStatementBatchDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("IngestCustodianStatement")` | [L804](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L804) |
| `/api/fund-accounts/{accountId}/custodian-positions` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<IReadOnlyList<CustodianPositionLineDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("GetCustodianPositions")` | [L841](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L841) |
| `/api/fund-accounts/{accountId}/bank-statements` | POST | `async (Guid accountId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<BankStatementBatchDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("IngestBankStatement")` | [L863](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L863) |
| `/api/fund-accounts/{accountId}/bank-statement-lines` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<IReadOnlyList<BankStatementLineDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetBankStatementLines")` | [L900](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L900) |
| `/api/fund-accounts/{accountId}/bank-balance-review` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<BankBalanceReviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Text`; `Results.Json` | `WithName("GetFundAccountBankBalanceReview")` | [L922](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L922) |
| `/api/fund-accounts/{accountId}/reconcile` | POST | `async (Guid accountId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize` | `Produces<AccountReconciliationRunDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("ReconcileFundAccount")` | [L955](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L955) |
| `/api/fund-accounts/{accountId}/reconciliation-runs` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<IReadOnlyList<AccountReconciliationRunDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAccountReconciliationRuns")` | [L980](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L980) |
| `/api/fund-accounts/{accountId}/reconciliation-queue-status` | GET | `async (Guid accountId, HttpContext context) => …` | `Produces<ReconciliationQueueAccountStatusDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAccountReconciliationQueueStatus")` | [L999](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L999) |
| `/api/fund-accounts/reconciliation-runs/{runId}/results` | GET | `async (Guid runId, HttpContext context) => …` | `Produces<IReadOnlyList<AccountReconciliationResultDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAccountReconciliationResults")` | [L1040](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs#L1040) |

### FundAccountEndpoints.ThreeWayReconciliation

Source: [src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.ThreeWayReconciliation.cs](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.ThreeWayReconciliation.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-accounts/{accountId}/brokerage-sync/reconcile-three-way` | POST | `async (Guid accountId, ThreeWayReconciliationRequestDto request, HttpContext context) => …` | `Results.Problem`; `Results.Json` | `WithName("RunThreeWayAccountingReconciliation")` | [L16](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.ThreeWayReconciliation.cs#L16) |
| `/api/fund-accounts/{accountId}/brokerage-sync/three-way-reconciliation/adjustments/prepare` | POST | `async (Guid accountId, PrepareThreeWayAdjustmentRequestDto request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("PrepareThreeWayReconciliationAdjustment")` | [L48](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.ThreeWayReconciliation.cs#L48) |
| `/api/fund-accounts/{accountId}/brokerage-sync/three-way-reconciliation/latest` | GET | `async (Guid accountId, Guid ledgerBookId, Guid accountingPeriodId, HttpContext context) => …` | `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetLatestThreeWayAccountingReconciliation")` | [L82](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.ThreeWayReconciliation.cs#L82) |

### FundAccountEndpoints.TreasuryEvidence

Source: [src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.TreasuryEvidence.cs](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.TreasuryEvidence.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/treasury-evidence` (relative declaration on `group`)<br>Caller-derived mounts: `/api/fund-accounts/treasury-evidence` | GET | `async (HttpContext context, CancellationToken ct) => …` | `Produces<TreasuryEvidenceDto>()`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces(422)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetFundAccountTreasuryEvidence")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.TreasuryEvidence.cs#L19) |

### FundStructureEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-structure/setup-drafts/validate` | POST | `(JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<FundStructureSetupDraftDto>` | `Produces<FundStructureSetupPreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("ValidateFundStructureSetupDraft")` | [L29](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L29) |
| `/api/fund-structure/setup-drafts/create` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<FundStructureSetupDraftDto>` | `Produces<FundStructureSetupResultDto>(StatusCodes.Status201Created)`; `Produces<FundStructureSetupValidationSummaryDto>(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("CreateFundStructureSetupDraft")` | [L52](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L52) |
| `/api/fund-structure/organizations` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateOrganizationRequest>` | `Produces<OrganizationSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateOrganization")` | [L95](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L95) |
| `/api/fund-structure/businesses` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateBusinessRequest>` | `Produces<BusinessSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateBusiness")` | [L114](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L114) |
| `/api/fund-structure/clients` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateClientRequest>` | `Produces<ClientSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateClient")` | [L133](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L133) |
| `/api/fund-structure/funds` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateFundRequest>` | `Produces<FundSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateStructureFund")` | [L152](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L152) |
| `/api/fund-structure/sleeves` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateSleeveRequest>` | `Produces<SleeveSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateSleeve")` | [L171](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L171) |
| `/api/fund-structure/vehicles` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateVehicleRequest>` | `Produces<VehicleSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateVehicle")` | [L190](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L190) |
| `/api/fund-structure/entities` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateLegalEntityRequest>` | `Produces<LegalEntitySummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateLegalEntity")` | [L209](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L209) |
| `/api/fund-structure/entities/{entityId}` | PUT | `async (Guid entityId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<UpdateLegalEntityProfileRequest>` | `Produces<LegalEntitySummaryDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("UpdateLegalEntityProfile")` | [L228](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L228) |
| `/api/fund-structure/investment-portfolios` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<CreateInvestmentPortfolioRequest>` | `Produces<InvestmentPortfolioSummaryDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("CreateInvestmentPortfolio")` | [L267](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L267) |
| `/api/fund-structure/links` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<LinkFundStructureNodesRequest>` | `Produces<OwnershipLinkDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("LinkFundStructureNodes")` | [L286](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L286) |
| `/api/fund-structure/links/{ownershipLinkId}` | PUT | `async (Guid ownershipLinkId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<UpdateOwnershipLinkRequest>` | `Produces<OwnershipLinkDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("UpdateOwnershipLink")` | [L305](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L305) |
| `/api/fund-structure/links/{ownershipLinkId}/expire` | POST | `async (Guid ownershipLinkId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<ExpireOwnershipLinkRequest>` | `Produces<OwnershipLinkDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("ExpireOwnershipLink")` | [L335](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L335) |
| `/api/fund-structure/links/{ownershipLinkId}/replace` | POST | `async (Guid ownershipLinkId, JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<ReplaceOwnershipLinkRequest>` | `Produces<OwnershipLinkDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("ReplaceOwnershipLink")` | [L365](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L365) |
| `/api/fund-structure/links/validate` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<ValidateOwnershipGraphRequest>` | `Produces<OwnershipGraphValidationResultDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("ValidateOwnershipGraph")` | [L395](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L395) |
| `/api/fund-structure/assignments` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<AssignFundStructureNodeRequest>` | `Produces<FundStructureAssignmentDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("AssignFundStructureNode")` | [L409](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L409) |
| `/api/fund-structure/ledger-mapping-assignments` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<LedgerMappingAssignmentRequestDto>` | `Produces<LedgerMappingAssignmentResultDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.Unauthorized`; `Results.Json` | `WithName("AssignLedgerMapping")` | [L434](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L434) |
| `/api/fund-structure/graph` | GET | `async (HttpContext context) => …` | `Produces<OrganizationStructureGraphDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetOrganizationStructureGraph")` | [L537](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L537) |
| `/api/fund-structure/legacy-graph` | GET | `async (HttpContext context) => …` | `Produces<FundStructureGraphDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLegacyFundStructureGraph")` | [L569](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L569) |
| `/api/fund-structure/businesses/{businessId}/advisory-view` | GET | `async (Guid businessId, HttpContext context) => …` | `Produces<AdvisoryStructureViewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetAdvisoryStructureView")` | [L595](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L595) |
| `/api/fund-structure/businesses/{businessId}/fund-view` | GET | `async (Guid businessId, HttpContext context) => …` | `Produces<FundOperatingViewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetFundOperatingStructureView")` | [L628](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L628) |
| `/api/fund-structure/accounting-view` | GET | `async (HttpContext context) => …` | `Produces<AccountingStructureViewDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAccountingStructureView")` | [L665](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L665) |
| `/api/fund-structure/ledger-mapping-view` | GET | `async (HttpContext context) => …` | `Produces<LedgerMappingWorkbenchDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetLedgerMappingWorkbench")` | [L696](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L696) |
| `/api/fund-structure/cash-flow-view` | GET | `async (HttpContext context) => …` | `Produces<GovernanceCashFlowViewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `Results.Json`; `Results.NotFound`; `Results.Problem` | `WithName("GetGovernanceCashFlowView")` | [L729](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L729) |
| `/api/fund-structure/reporting/templates` | GET | `(HttpContext context) => …` | `Produces<IReadOnlyList<ReportTemplateGovernanceRecordDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Json` | `WithName("ListReportTemplates")` | [L809](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L809) |
| `/api/fund-structure/reporting/templates` | POST | `(ReportTemplateDefinitionDto request, HttpContext context) => …` | `Produces<ReportTemplateGovernanceRecordDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("RegisterReportTemplate")` | [L837](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L837) |
| `/api/fund-structure/reporting/templates/drafts` | POST | `(ReportTemplateDraftRequestDto request, HttpContext context) => …` | `Produces<ReportTemplateGovernanceRecordDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("CreateReportTemplateDraft")` | [L890](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L890) |
| `/api/fund-structure/reporting/templates/{templateName}/versions/{version}/submit` | POST | `(string templateName, int version, ReportTemplateDecisionRequestDto? request, HttpContext context) => …` | `Produces<ReportTemplateGovernanceRecordDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("SubmitReportTemplateDraft")` | [L942](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L942) |
| `/api/fund-structure/reporting/templates/{templateName}/versions/{version}/approve` | POST | `(string templateName, int version, ReportTemplateDecisionRequestDto request, HttpContext context) => …` | `Produces<ReportTemplateGovernanceRecordDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("ApproveReportTemplateDraft")` | [L991](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L991) |
| `/api/fund-structure/reporting/templates/{templateName}/versions/{version}/reject` | POST | `(string templateName, int version, ReportTemplateDecisionRequestDto request, HttpContext context) => …` | `Produces<ReportTemplateGovernanceRecordDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("RejectReportTemplateDraft")` | [L1040](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1040) |
| `/api/fund-structure/reporting/templates/render` | POST | `(RenderReportTemplateRequestDto request, HttpContext context) => …` | `Results.Problem`; `Results.Json` | — | [L1089](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1089) |
| `/api/fund-structure/reporting/runs` | GET | `async (int? limit, HttpContext context) => …` | `Produces<WorkstationReportingHistoryPayload>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `Results.Json`; `Results.Problem` | `WithName("ListCanonicalReportingRuns")` | [L1126](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1126) |
| `/api/fund-structure/reporting/runs/readiness` | POST | `async (ReportingRunRequestDto request, HttpContext context) => …` | `Produces<ReportingRunReadinessDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("AssessReportingRunReadiness")` | [L1174](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1174) |
| `/api/fund-structure/reporting/runs` | POST | `async (ReportingRunRequestDto request, HttpContext context) => …` | `Produces<ReportingRunResultDto>(StatusCodes.Status201Created)`; `Produces<ReportingRunReadinessDto>(StatusCodes.Status409Conflict)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("RunReportingNow")` | [L1224](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1224) |
| `/api/fund-structure/reporting/runs/{runId}/audit` | GET | `(string runId, HttpContext context) => …` | `Produces<ReportingRunAuditTrailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Json`; `Results.Problem` | `WithName("GetReportingRunAuditTrail")` | [L1323](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1323) |
| `/api/fund-structure/reporting/runs/{runId}/report-writer-grids/{gridId}` | GET | `(string runId, string gridId, string? format, HttpContext context) => …` | `Produces<ReportWriterGridRenderDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status200OK, contentType : "application/json")`; `Produces(StatusCodes.Status200OK, contentType : "text/csv")`; `Produces(StatusCodes.Status200OK, contentType : "application/pdf")`; `Produces(StatusCodes.Status200OK, contentType : StructuredXlsxContentType)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Json`; `Results.File`; `Results.Problem` | `WithName("GetReportingRunReportWriterGrid")` | [L1390](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1390) |
| `/api/fund-structure/reporting/starter-kits` | GET | `(HttpContext context) => …` | `Produces<IReadOnlyList<ReportingStarterKitDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Json` | `WithName("ListReportingStarterKits")` | [L1441](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1441) |
| `/api/fund-structure/reporting/starter-kits/{kitId}/provision` | POST | `(string kitId, HttpContext context) => …` | `Produces<ReportingStarterKitProvisionResultDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("ProvisionReportingStarterKit")` | [L1455](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1455) |
| `/api/fund-structure/reporting/schedules` | GET | `(HttpContext context) => …` | `Produces<IReadOnlyList<ReportingScheduleRecordDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Json` | `WithName("ListReportingSchedules")` | [L1506](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1506) |
| `/api/fund-structure/reporting/schedules` | POST | `async Task<IResult>(ReportingScheduleUpsertRequestDto request, HttpContext context) => …` | `Produces<ReportingScheduleRecordDto>(StatusCodes.Status201Created)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("UpsertReportingSchedule")` | [L1522](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1522) |
| `/api/fund-structure/reporting/schedules/{scheduleId}/pause` | POST | `(string scheduleId, HttpContext context) => …` | `Produces<ReportingScheduleRecordDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("PauseReportingSchedule")` | [L1576](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1576) |
| `/api/fund-structure/reporting/schedules/{scheduleId}/resume` | POST | `(string scheduleId, HttpContext context) => …` | `Produces<ReportingScheduleRecordDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("ResumeReportingSchedule")` | [L1581](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1581) |
| `/api/fund-structure/reporting/schedules/{scheduleId}/disable` | POST | `(string scheduleId, HttpContext context) => …` | `Produces<ReportingScheduleRecordDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("DisableReportingSchedule")` | [L1586](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1586) |
| `/api/fund-structure/reporting/schedules/{scheduleId}` | DELETE | `(string scheduleId, HttpContext context) => …` | `Produces<ReportingScheduleRecordDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("DeleteReportingSchedule")` | [L1591](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1591) |
| `/api/fund-structure/reporting/schedules/{scheduleId}/run` | POST | `async (string scheduleId, HttpContext context) => …` | `Produces<ReportingScheduleRunResultDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `Results.Unauthorized`; `Results.Json`; `Results.Problem` | `WithName("RunReportingScheduleNow")` | [L1598](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1598) |
| `/api/fund-structure/reporting/schedules/run-due` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("RunDueReportingSchedules")` | [L1643](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1643) |
| `/api/fund-structure/reporting/packs/history` | GET | `(string period, string fundAccountId, HttpContext context) => …` | `Produces<IReadOnlyList<ReportPackWorkflowRecordDto>>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status410Gone)`; `Results.Json` | — | [L1652](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1652) |
| `/api/fund-structure/report-packs/{reportId}` | GET | `async (Guid reportId, HttpContext context) => …` | `Produces<FundReportPackSnapshotDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status410Gone)`; `Results.NotFound`; `Results.Json` | `WithName("GetFundReportPack")` | [L1682](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1682) |
| `/api/fund-structure/report-packs/{reportId}/evidence-bundle` | GET | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("ExportFundReportPackEvidenceBundle")` | [L1721](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1721) |
| `/api/fund-structure/report-packs/{reportId}/ledger-provenance` | GET | `async (Guid reportId, string scopeKey, HttpContext context) => …` | `Produces<LedgerAmountProvenanceDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status410Gone)`; `Results.NotFound`; `Results.Json` | `WithName("GetFundReportPackLedgerProvenance")` | [L1729](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1729) |
| `/api/fund-structure/accounting/transaction-lab/preview` | POST | `(InvestmentAccountingTransactionLabRequestDto request, HttpContext context) => …` | `Produces<InvestmentAccountingTransactionLabPreviewDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("PreviewInvestmentAccountingTransactionLab")` | [L1778](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.cs#L1778) |

### FundStructureEndpoints.ReportingCompatibility

Source: [src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/workspace-view` (relative declaration on `group`)<br>Caller-derived mounts: `/api/fund-structure/workspace-view` | GET | `async (HttpContext context) => …` | `Produces<FundOperationsWorkspaceDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("GetFundOperationsWorkspaceView")` | [L23](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L23) |
| `/nav-comparison` (relative declaration on `group`)<br>Caller-derived mounts: `/api/fund-structure/nav-comparison` | GET | `async (HttpContext context) => …` | `Produces<PeriodComparisonDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("GetFundNavComparison")` | [L61](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L61) |
| `/nav-trend` (relative declaration on `group`)<br>Caller-derived mounts: `/api/fund-structure/nav-trend` | GET | `async (HttpContext context) => …` | `Produces<FundNavTrendDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.Problem`; `Results.Json` | `WithName("GetFundNavTrend")` | [L91](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L91) |
| `/report-pack-preview` (relative declaration on `legacyReportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/report-pack-preview` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("PreviewFundReportPack")` | [L123](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L123) |
| `/report-packs` (relative declaration on `legacyReportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/report-packs` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("GenerateFundReportPack")` | [L132](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L132) |
| `/report-packs` (relative declaration on `legacyReportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/report-packs` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<FundReportPackHistoryItemDto>>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status410Gone)`; `Results.Problem`; `Results.Json` | `WithName("GetFundReportPackHistory")` | [L141](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L141) |
| `/structured-exports/{exportId}` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/structured-exports/{exportId}` | GET | `async (string exportId, string fundProfileId, DateTimeOffset? asOf, string? currency, string? format, HttpContext context) => …` | `Produces<StructuredReportingExportPayloadDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status200OK, contentType : "application/json")`; `Produces(StatusCodes.Status200OK, contentType : "text/csv")`; `Produces(StatusCodes.Status200OK, contentType : StructuredXlsxContentType)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Results.Problem`; `Results.File`; `Results.Json` | `WithName("GetStructuredReportingExport")` | [L188](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingCompatibility.cs#L188) |

### FundStructureEndpoints.ReportingGovernance

Source: [src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-structure/reporting/runs/series/{seriesId}` | GET | `(string seriesId, HttpContext context) => …` | `Produces<ReportingGovernanceSeriesHistoryDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("GetGovernedReportingSeries")` | [L33](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L33) |
| `/api/fund-structure/reporting/runs/{runId}/restatement-requests` | GET | `(string runId, HttpContext context) => …` | `Produces<IReadOnlyList<ReportingGovernanceRestatementDto>>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("ListGovernedReportingRestatements")` | [L49](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L49) |
| `/api/fund-structure/reporting/runs/restatement-requests/{requestId}` | GET | `(string requestId, HttpContext context) => …` | `Produces<ReportingGovernanceRestatementDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("GetGovernedReportingRestatement")` | [L65](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L65) |
| `/api/fund-structure/reporting/runs/{runId}` | GET | `(string runId, HttpContext context) => …` | `Produces<GovernedReportingRunDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("GetGovernedReportingRun")` | [L81](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L81) |
| `/api/fund-structure/reporting/runs/{runId}/review` | GET | `(string runId, HttpContext context) => …` | — | `WithName("GetGovernedReportingRunReview")` | [L97](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L97) |
| `/api/fund-structure/reporting/runs/{runId}/review/{reviewId}` | GET | `(string runId, string reviewId, HttpContext context) => …` | — | `WithName("GetRetainedGovernedReportingRunReview")` | [L110](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L110) |
| `/api/fund-structure/reporting/runs/{runId}/amounts` | GET | `(string runId, HttpContext context) => …` | `Produces<IReadOnlyList<Meridian.Contracts.Workstation.ReportLedgerAmountBindingDto>>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("ListGovernedReportingAmounts")` | [L123](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L123) |
| `/api/fund-structure/reporting/runs/{runId}/artifacts` | GET | `(string runId, HttpContext context) => …` | `Produces<IReadOnlyList<ReportingGovernanceRetainedArtifactDto>>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("ListGovernedReportingArtifacts")` | [L134](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L134) |
| `/api/fund-structure/reporting/runs/{runId}/artifacts/{artifactId}` | GET | `(string runId, string artifactId, HttpContext context) => …` | `Produces(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("DownloadGovernedReportingArtifact")` | [L151](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L151) |
| `/api/fund-structure/reporting/runs/{runId}/verify-package` | POST | `(string runId, HttpContext context) => …` | `Produces<ReportingPackageVerification>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("VerifyReleasedReportingPackage")`; `WithDescription("Checks the released revision against its receipt, retained manifest and audited artifact bytes. Stops at the first failure. Returns no content and grants no usage rights.")` | [L170](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L170) |
| `/api/fund-structure/reporting/runs/{runId}/govern` | POST | `(string runId, HttpContext context) => …` | `Produces<GovernedReportingRunDto>(StatusCodes.Status201Created)`; `ProducesProblem(StatusCodes.Status400BadRequest)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)` | `WithName("GovernCompletedReportingRun")` | [L188](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L188) |
| `/api/fund-structure/reporting/runs/{runId}/validate` | POST | `(string runId, ReportingGovernanceVersionRequestDto request, HttpContext context) => …` | `Produces<GovernedReportingRunDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `ProducesValidationProblem()` | `WithName("ValidateGovernedReportingRun")` | [L201](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L201) |
| `/api/fund-structure/reporting/runs/{runId}/submit` | POST | `(string runId, ReportingGovernanceVersionRequestDto request, HttpContext context) => …` | `Produces<GovernedReportingRunDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `ProducesValidationProblem()` | `WithName("SubmitGovernedReportingRun")` | [L216](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L216) |
| `/api/fund-structure/reporting/runs/{runId}/approve` | POST | `(string runId, ReportingGovernanceApprovalRequestDto request, HttpContext context) => …` | `Produces<GovernedReportingRunDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `ProducesValidationProblem()` | `WithName("ApproveGovernedReportingRun")` | [L231](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L231) |
| `/api/fund-structure/reporting/runs/{runId}/release` | POST | `(string runId, ReportingGovernanceVersionRequestDto request, HttpContext context) => …` | `Produces<GovernedReportingRunDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `ProducesValidationProblem()` | `WithName("ReleaseGovernedReportingRun")` | [L246](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L246) |
| `/api/fund-structure/reporting/runs/{runId}/restatement-requests` | POST | `(string runId, ReportingGovernanceRestatementRequestDto request, HttpContext context) => …` | `Produces<ReportingGovernanceRestatementDto>(StatusCodes.Status201Created)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `ProducesValidationProblem()` | `WithName("RequestGovernedReportingRestatement")` | [L261](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L261) |
| `/api/fund-structure/reporting/runs/restatement-requests/{requestId}/approve` | POST | `(string requestId, ReportingGovernanceRestatementApprovalRequestDto request, HttpContext context) => …` | `Produces<ReportingGovernanceRestatementApprovalDto>(StatusCodes.Status200OK)`; `ProducesProblem(StatusCodes.Status401Unauthorized)`; `ProducesProblem(StatusCodes.Status403Forbidden)`; `ProducesProblem(StatusCodes.Status404NotFound)`; `ProducesProblem(StatusCodes.Status409Conflict)`; `ProducesProblem(StatusCodes.Status503ServiceUnavailable)`; `ProducesValidationProblem()` | `WithName("ApproveGovernedReportingRestatement")` | [L276](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingGovernance.cs#L276) |

### FundStructureEndpoints.ReportingIncomeComparison

Source: [src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingIncomeComparison.cs](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingIncomeComparison.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-structure/reporting/comparisons/candidates` | GET | `(Func<HttpContext, Task<IResult>>) (context => …` | — | `WithName("ListReportingIncomeComparisonCandidates")` | [L18](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingIncomeComparison.cs#L18) |
| `/api/fund-structure/reporting/comparisons` | POST | `(ReportingIncomeComparisonRequestDto request, HttpContext context) => …` | — | `WithName("CreateReportingIncomeComparison")` | [L22](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingIncomeComparison.cs#L22) |
| `/api/fund-structure/reporting/comparisons/{comparisonId}` | GET | `(string comparisonId, HttpContext context) => …` | — | `WithName("GetReportingIncomeComparison")` | [L26](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingIncomeComparison.cs#L26) |
| `/api/fund-structure/reporting/comparisons/{comparisonId}/contributions/{contributionId}` | GET | `(string comparisonId, string contributionId, HttpContext context) => …` | — | `WithName("GetReportingIncomeContributionSupport")` | [L30](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingIncomeComparison.cs#L30) |

### FundStructureEndpoints.ReportingRunStream

Source: [src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingRunStream.cs](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingRunStream.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-structure/reporting/runs/{runId}/stream` | GET | `async (string runId, HttpContext context, CancellationToken ct) => …` | `Produces(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status403Forbidden)`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status429TooManyRequests)`; `Produces(StatusCodes.Status503ServiceUnavailable)`; `Results.Problem`; `Results.Empty` | `WithName("GetReportingRunStream")` | [L32](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingRunStream.cs#L32) |

### FundStructureEndpoints.ReportingTombstones

Source: [src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/packs/create` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/create` | POST | `(HttpContext context) => …` | — | — | [L27](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L27) |
| `/packs` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("CreateReportingPackWorkflow")` | [L34](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L34) |
| `/packs/{reportId}/validate` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/validate` | POST | `(HttpContext context) => …` | — | — | [L43](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L43) |
| `/packs/{reportId}/submit` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/submit` | POST | `(HttpContext context) => …` | — | — | [L49](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L49) |
| `/packs/{reportId}/approve` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/approve` | POST | `(HttpContext context) => …` | — | — | [L55](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L55) |
| `/packs/{reportId}/reject` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/reject` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("RejectReportingPackWorkflow")` | [L61](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L61) |
| `/packs/{reportId}/publish` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/publish` | POST | `(HttpContext context) => …` | — | — | [L69](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L69) |
| `/packs/{reportId}/restatements` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/restatements` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("RestateReportingPackWorkflow")` | [L76](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L76) |
| `/packs/{reportId}/archive` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/archive` | POST | `(HttpContext context) => …` | — | — | [L85](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L85) |
| `/packs/{reportId}/deliveries` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/deliveries` | GET | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("GetReportingPackDeliveryHistory")` | [L92](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L92) |
| `/packs/{reportId}/deliveries/{attemptId}/package` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/deliveries/{attemptId}/package` | GET | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("GetReportingPackDeliveryPackage")` | [L100](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L100) |
| `/packs/{reportId}/deliveries/{attemptId}/artifacts/{artifactName}` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/deliveries/{attemptId}/artifacts/{artifactName}` | GET | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("GetReportingPackDeliveryArtifact")` | [L108](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L108) |
| `/packs/{reportId}/deliveries` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/deliveries` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("CreateReportingPackDeliveryAttempt")` | [L124](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L124) |
| `/packs/{reportId}/deliveries/failures` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/deliveries/failures` | POST | `(HttpContext context) => …` | `ProducesProblem(StatusCodes.Status410Gone)` | `WithName("CreateReportingPackDeliveryFailure")` | [L133](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L133) |
| `/packs/{reportId}/restate` (relative declaration on `reportingGroup`)<br>Caller-derived mounts: `/api/fund-structure/reporting/packs/{reportId}/restate` | POST | `(HttpContext context) => …` | — | — | [L142](../../src/Meridian.Ui.Shared/Endpoints/FundStructureEndpoints.ReportingTombstones.cs#L142) |

### HistoricalEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/HistoricalEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/HistoricalEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/historical` | GET | `async (HttpContext context, HistoricalDataQueryService queryService, string symbol, DateOnly? from = null, DateOnly? to = null, string? dataType = null, int? skip = null, int? limit = null) => …` | `Produces(200)`; `Produces(400)`; `Produces(499)`; `Results.BadRequest`; `Results.Json`; `Results.StatusCode` | `WithName("QueryHistoricalData")`; `WithDescription("Returns stored records for a symbol in order of file path: one event type after another, each from its oldest day. Set dataType for one event type. Accepts a limit from 1 to 5000; the default is 1000. When hasMore is true, ask again with skip raised by totalRecords; the last page can be empty.")` | [L30](../../src/Meridian.Ui.Shared/Endpoints/HistoricalEndpoints.cs#L30) |
| `/api/historical/symbols` | GET | `(HistoricalDataQueryService queryService) => …` | `Produces(200)`; `Produces(400)`; `Results.Json`; `Results.BadRequest` | `WithName("GetAvailableSymbols")` | [L74](../../src/Meridian.Ui.Shared/Endpoints/HistoricalEndpoints.cs#L74) |
| `/api/historical/{symbol}/daterange` | GET | `(HistoricalDataQueryService queryService, string symbol) => …` | `Produces(200)`; `Produces(400)`; `Results.BadRequest`; `Results.Json` | `WithName("GetSymbolDateRange")` | [L91](../../src/Meridian.Ui.Shared/Endpoints/HistoricalEndpoints.cs#L91) |
| `/api/historical/{symbol}/bars` | GET | `async (HttpContext context, HistoricalDataQueryService queryService, string symbol, int? intervalMinutes = null, DateOnly? from = null, DateOnly? to = null, int? maxBars = null, bool? fresh = null) => …` | `Produces(200)`; `Produces(400)`; `Produces(499)`; `Results.BadRequest`; `Results.Json`; `Results.StatusCode` | `WithName("GetSymbolBars")`; `WithDescription("Returns bars built from stored trades for display. Bars of closed files may come from memory; pass fresh=true to read every file again when the result feeds a calculation.")` | [L113](../../src/Meridian.Ui.Shared/Endpoints/HistoricalEndpoints.cs#L113) |

### HoldingsMigrationEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/portfolio/holdings-migrations/profiles/{profileId}` | PUT | `async (string profileId, HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | `WithName("SaveHoldingsMigrationProfile")` | [L42](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L42) |
| `/api/portfolio/holdings-migrations/profiles/{profileId}` | GET | `async (string profileId, int? revision, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetHoldingsMigrationProfile")` | [L54](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L54) |
| `/api/portfolio/holdings-migrations/stages` | POST | `async (string profileId, string? fileName, HttpContext context) => …` | `Results.Json` | `WithName("StageHoldingsMigrationFile")` | [L61](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L61) |
| `/api/portfolio/holdings-migrations/stages` | GET | `async (int? limit, HttpContext context) => …` | `Results.Json` | `WithName("ListHoldingsMigrationStages")` | [L71](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L71) |
| `/api/portfolio/holdings-migrations/stages/{stageId}` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetHoldingsMigrationStage")` | [L78](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L78) |
| `/api/portfolio/holdings-migrations/stages/{stageId}/rejections.csv` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.Text` | `WithName("ExportHoldingsMigrationRejections")` | [L84](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L84) |
| `/api/portfolio/holdings-migrations/stages/{stageId}/holdings.csv` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportHoldingsMigrationStage")` | [L90](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L90) |
| `/api/portfolio/holdings-migrations/stages/{stageId}/holdings.xlsx` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportHoldingsMigrationStageWorkbook")` | [L96](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L96) |
| `/api/portfolio/holdings-migrations/stages/{stageId}/accept` | POST | `async (string stageId, HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | `WithName("AcceptHoldingsMigrationStage")` | [L103](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L103) |
| `/api/portfolio/holdings-migrations/reconciliations` | GET | `async (string sourceStageId, string? destinationStageId, Guid? destinationRunId, ExchangeIdentityBasis? identityBasis, HttpContext context) => …` | `Results.Json` | `WithName("ReconcileHoldingsMigration")` | [L120](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L120) |
| `/api/portfolio/holdings-migrations/runs/{runId}/holdings.csv` | GET | `async (Guid runId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportPortfolioImportRunHoldings")` | [L131](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L131) |
| `/api/portfolio/holdings-migrations/runs/{runId}/holdings.xlsx` | GET | `async (Guid runId, HttpContext context) => …` | `Results.NotFound` | `WithName("ExportPortfolioImportRunHoldingsWorkbook")` | [L138](../../src/Meridian.Ui.Shared/Endpoints/HoldingsMigrationEndpoints.cs#L138) |

### IngestionJobEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IngestionJobEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IngestionJobEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ingestion/jobs/resumable` | GET | `(HttpContext ctx) => …` | `Produces(200)`; `Results.Json` | `WithName("GetResumableJobs")`; `WithDescription("Returns all jobs that can be resumed (failed or paused with a checkpoint).")` | [L131](../../src/Meridian.Ui.Shared/Endpoints/IngestionJobEndpoints.cs#L131) |
| `/api/ingestion/summary` | GET | `(HttpContext ctx) => …` | `Produces<IngestionJobSummary>(200)`; `Results.Json` | `WithName("GetIngestionSummary")`; `WithDescription("Returns a summary of all ingestion jobs by state and workload type.")` | [L146](../../src/Meridian.Ui.Shared/Endpoints/IngestionJobEndpoints.cs#L146) |

### InitialAccountBootstrapEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/InitialAccountBootstrapEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/InitialAccountBootstrapEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/setup/account` | GET | `(InitialAccountBootstrapService bootstrap) => …` | `Results.Content`; `Results.Redirect` | — | [L15](../../src/Meridian.Ui.Shared/Endpoints/InitialAccountBootstrapEndpoints.cs#L15) |
| `/api/auth/bootstrap` | POST | `async (HttpContext context, BootstrapAccountRequest request, InitialAccountBootstrapService bootstrap, CancellationToken ct) => …` | `Results.Json`; `Results.Ok` | — | [L22](../../src/Meridian.Ui.Shared/Endpoints/InitialAccountBootstrapEndpoints.cs#L22) |

### IntercompanyAccountingArrangementEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany-accounting-arrangements` | GET | `(Guid? organizationId, Guid? bookId, DateOnly? asOf, HttpContext context) => …` | `Results.Json` | — | [L23](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L23) |
| `/api/ledger/intercompany-accounting-arrangements/legal-agreements` | GET | `(Guid bookId, DateOnly? asOf, HttpContext context) => …` | `Results.Json` | — | [L44](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L44) |
| `/api/ledger/intercompany-accounting-arrangements/{id}` | GET | `(Guid id, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L55](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L55) |
| `/api/ledger/intercompany-accounting-arrangements/{id}/history` | GET | `(Guid id, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L64](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L64) |
| `/api/ledger/intercompany-accounting-arrangements` | POST | `(CreateIntercompanyAccountingArrangementRequest request, HttpContext context) => …` | `Results.Json` | — | [L74](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L74) |
| `/api/ledger/intercompany-accounting-arrangements/{id}/revisions` | POST | `(Guid id, ReviseIntercompanyAccountingArrangementRequest request, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L87](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L87) |
| `/api/ledger/intercompany-accounting-arrangements/{id}/{action}` | POST | `(Guid id, string action, IntercompanyAccountingArrangementActionRequest request, HttpContext context) => …` | `Results.BadRequest`; `Results.NotFound`; `Results.Json` | — | [L98](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAccountingArrangementEndpoints.cs#L98) |

### IntercompanyAgreementEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-structure/intercompany-agreements` | GET | `async (HttpContext http, Guid? entityId, IntercompanyAgreementTypeDto? agreementType, IntercompanyAgreementStatusDto? status, DateOnly? asOf, DateTimeOffset? knownAtUtc, string? cursor, int? pageSize) => …` | `Results.Json` | `WithName("ListIntercompanyAgreements")` | [L47](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L47) |
| `/api/fund-structure/intercompany-agreements/{id}` | GET | `async (Guid id, HttpContext http, DateOnly? asOf, DateTimeOffset? knownAtUtc) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetIntercompanyAgreement")` | [L72](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L72) |
| `/api/fund-structure/intercompany-agreements/{id}/versions/{version}` | GET | `async (Guid id, int version, HttpContext http) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetIntercompanyAgreementVersion")` | [L83](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L83) |
| `/api/fund-structure/intercompany-agreements/{id}/history` | GET | `async (Guid id, HttpContext http) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetIntercompanyAgreementHistory")` | [L92](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L92) |
| `/api/fund-structure/intercompany-agreements/{id}/journal-lines` | GET | `async (Guid id, Guid ledgerBookId, DateOnly? asOf, string? cursor, int? pageSize, HttpContext http) => …` | `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetIntercompanyAgreementJournalLines")` | [L100](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L100) |
| `/api/fund-structure/intercompany-agreements` | POST | `async (IntercompanyAgreementCommandDto command, HttpContext http) => …` | `Results.Json` | `WithName("CreateIntercompanyAgreement")` | [L129](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L129) |
| `/api/fund-structure/intercompany-agreements/{id}/proposals` | POST | `async (Guid id, IntercompanyAgreementCommandDto command, HttpContext http) => …` | `Results.Json` | `WithName("CreateIntercompanyAgreementProposal")` | [L133](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L133) |
| `/api/fund-structure/intercompany-agreements/{id}/proposals/{proposalId}` | PUT | `async (Guid id, Guid proposalId, IntercompanyAgreementCommandDto command, HttpContext http) => …` | `Results.Json` | `WithName("SaveIntercompanyAgreementDraft")` | [L137](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementEndpoints.cs#L137) |

### IntercompanyAgreementOverviewEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementOverviewEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementOverviewEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/{id}/overview` (relative declaration on `group`) | GET | `async (Guid id, HttpContext http, DateOnly? asOf, DateTimeOffset? knownAtUtc, Guid? ledgerBookId, int? itemLimit) => …` | `Results.BadRequest`; `Results.NotFound`; `Results.Json` | `WithName("GetIntercompanyAgreementOverview")` | [L51](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementOverviewEndpoints.cs#L51) |

### IntercompanyAgreementWorkQueueEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementWorkQueueEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementWorkQueueEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany/work-queue` | GET | `(string? fundProfileId, Guid? ledgerBookId, DateOnly asOf, int? expiryHorizonDays, Guid? entityId, HttpContext http) => …` | — | — | [L23](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementWorkQueueEndpoints.cs#L23) |
| `/api/ledger/intercompany/work-queue/observe` | POST | `(string? fundProfileId, Guid? ledgerBookId, DateOnly asOf, int? expiryHorizonDays, Guid? entityId, HttpContext http) => …` | — | — | [L29](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementWorkQueueEndpoints.cs#L29) |
| `/api/ledger/intercompany/work-queue/update` | POST | `(string? fundProfileId, Guid? ledgerBookId, DateOnly asOf, int? expiryHorizonDays, Guid? entityId, HttpContext http) => …` | — | — | [L35](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAgreementWorkQueueEndpoints.cs#L35) |

### IntercompanyAmendmentEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyAmendmentEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAmendmentEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany/profile-coverage` | GET | `async (Guid ledgerBookId, DateOnly from, DateOnly through, HttpContext http) => …` | `Results.Json` | — | [L28](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyAmendmentEndpoints.cs#L28) |

### IntercompanyObligationEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyObligationEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyObligationEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany/obligations` | GET | `async (string? fundProfileId, Guid? ledgerBookId, DateOnly asOf, int? expiryHorizonDays, Guid? entityId, HttpContext http) => …` | `Results.Problem`; `Results.BadRequest`; `Results.Json` | — | [L22](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyObligationEndpoints.cs#L22) |
| `/api/fund-structure/intercompany-agreements/{id}/schedule` | GET | `async (Guid id, DateOnly? asOf, int? version, Guid? proposalId, HttpContext http) => …` | `Results.BadRequest`; `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L56](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyObligationEndpoints.cs#L56) |

### IntercompanyOperationsEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany/capabilities` | GET | `(HttpContext context) => …` | `Results.Json` | — | [L19](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L19) |
| `/api/fund-structure/entities/{entityId}/timeline` | GET | `async (Guid entityId, Guid organizationId, DateTimeOffset? asOf, HttpContext context) => …` | `Results.Problem`; `Results.Json`; `Results.Conflict` | — | [L34](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L34) |
| `/api/ledger/intercompany/proposals` | GET | `async (Guid sourceBookId, HttpContext context) => …` | `Results.Json` | — | [L57](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L57) |
| `/api/ledger/intercompany/balance-schedule` | GET | `async (Guid ledgerBookId, DateOnly? asOf, HttpContext context) => …` | `Results.Json`; `Results.Conflict` | — | [L69](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L69) |
| `/api/ledger/intercompany/proposals/{proposalId}/refresh-preview` | GET | `async (Guid proposalId, HttpContext context) => …` | `Results.Json`; `Results.Conflict` | — | [L87](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L87) |
| `/api/ledger/intercompany/proposals/{proposalId}/refresh` | POST | `async (Guid proposalId, RefreshIntercompanyProposalRequest request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json`; `Results.Conflict` | — | [L105](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L105) |
| `/api/ledger/intercompany/accruals/preview` | POST | `async (IntercompanyAccrualRequestDto request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json` | — | [L128](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L128) |
| `/api/ledger/intercompany/accruals/drafts` | POST | `async (CreateIntercompanyAccrualDraftRequest request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json`; `Results.Conflict` | — | [L150](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L150) |
| `/api/ledger/intercompany/fees/preview` | POST | `async (IntercompanyFeeAccrualRequestDto request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json` | — | [L174](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L174) |
| `/api/ledger/intercompany/fees/drafts` | POST | `async (CreateIntercompanyFeeAccrualDraftRequest request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json`; `Results.Conflict` | — | [L195](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L195) |
| `/api/ledger/intercompany/breaks` | GET | `async (Guid sourceBookId, DateOnly? asOf, HttpContext context) => …` | `Results.Json` | — | [L218](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L218) |
| `/api/ledger/intercompany/proposals/{proposalId}/retry` | POST | `async (Guid proposalId, RetryIntercompanyProposalRequest request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json`; `Results.Conflict` | — | [L231](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L231) |
| `/api/ledger/intercompany/proposals/{proposalId}/counterpart-candidates` | GET | `async (Guid proposalId, Guid targetBookId, HttpContext context) => …` | `Results.Json`; `Results.Conflict` | — | [L256](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L256) |
| `/api/ledger/intercompany/proposals/{proposalId}/link` | POST | `async (Guid proposalId, LinkIntercompanyCounterpartRequest request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json`; `Results.Conflict` | — | [L279](../../src/Meridian.Ui.Shared/Endpoints/IntercompanyOperationsEndpoints.cs#L279) |

### LedgerEndpoints.AccountingConfiguration

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.AccountingConfiguration.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.AccountingConfiguration.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/portfolio/activity-exchange/stages/{stageId}/rows/{rowNumber}/journal-preview` | POST | `async (string stageId, int rowNumber, string fundProfileId, Guid? ledgerBookId, string? entityId, HttpContext context) => …` | `Results.NotFound`; `Results.Conflict`; `Results.Json`; `Results.BadRequest` | `WithName("PreviewAccountActivityJournal")` | [L245](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.AccountingConfiguration.cs#L245) |

### LedgerEndpoints.BasisReconciliation

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BasisReconciliation.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BasisReconciliation.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{ledgerBookId}/basis-reconciliation` | GET | `async (Guid ledgerBookId, Guid? comparisonBookId, DateTimeOffset? asOf, HttpContext context) => …` | `Produces<LedgerBasisReconciliationDto>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.Json`; `Results.NotFound` | `WithName("GetLedgerBasisReconciliation")` | [L23](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BasisReconciliation.cs#L23) |

### LedgerEndpoints.BookIdentity

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BookIdentity.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BookIdentity.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{ledgerBookId}/identity-revisions` | GET | `async (Guid ledgerBookId, HttpContext context) => …` | `Produces<LedgerBookIdentityHistoryDto>(200)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetLedgerBookIdentityRevisions")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BookIdentity.cs#L19) |
| `/api/ledger/books/{ledgerBookId}/policy-revisions` | POST | `async (Guid ledgerBookId, ReviseLedgerBookPolicyRequestDto request, HttpContext context) => …` | `Produces<LedgerBookIdentityHistoryDto>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(409)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.Json`; `Results.NotFound`; `Results.Conflict` | `WithName("ReviseLedgerBookPolicy")` | [L62](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BookIdentity.cs#L62) |

### LedgerEndpoints.CloseSnapshots

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.CloseSnapshots.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.CloseSnapshots.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/periods/{periodId}/close-snapshot` | GET | `async (Guid periodId, long? periodVersion, HttpContext context) => …` | `Produces<LedgerPeriodCloseSnapshot>()`; `Produces(StatusCodes.Status404NotFound)`; `Produces(StatusCodes.Status409Conflict)`; `Results.BadRequest`; `Results.NotFound`; `Results.Json`; `Results.Problem` | `WithName("GetLedgerPeriodCloseSnapshot")` | [L81](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.CloseSnapshots.cs#L81) |

### LedgerEndpoints.Completeness

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Completeness.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Completeness.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{ledgerBookId}/periods/{periodId}/completeness` | GET | `async (Guid ledgerBookId, Guid periodId, Guid aggregateId, string financialAccountId, string? sourceKinds, string? sessionId, HttpContext context) => …` | `Produces<LedgerAccountingCompletenessReadResult>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.NotFound`; `Results.BadRequest`; `Results.Json`; `Results.Problem` | `WithName("GetLedgerAccountingCompleteness")` | [L20](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Completeness.cs#L20) |

### LedgerEndpoints.Consolidation

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Consolidation.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Consolidation.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/consolidation/preview` | GET | `async (Guid organizationId, Guid ownershipRootId, Guid eliminationBookId, Guid periodId, DateOnly asOf, HttpContext context) => …` | `Produces<ConsolidationViewDto>()`; `Produces(StatusCodes.Status400BadRequest)` | `WithName("PreviewConsolidation")` | [L17](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Consolidation.cs#L17) |
| `/api/ledger/consolidation/drafts` | POST | `async (ConsolidationRequestDto request, HttpContext context) => …` | `Produces<ConsolidationViewDto>()` | `WithName("DraftConsolidation")` | [L26](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.Consolidation.cs#L26) |

### LedgerEndpoints.ConsolidationFx

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/consolidation/fx/rate-sets` | GET | `(Func<HttpContext, Task<IResult>>) (async (HttpContext context) => …` | `Results.Json` | — | [L17](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs#L17) |
| `/api/ledger/consolidation/fx/rate-sets/{rateSetId}/revisions/{revision}` | GET | `async (Guid rateSetId, int revision, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L26](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs#L26) |
| `/api/ledger/consolidation/fx/rate-sets/approve` | POST | `async (ConsolidationFxRateSetDto request, HttpContext context) => …` | `Results.Unauthorized`; `Results.Json` | — | [L36](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs#L36) |
| `/api/ledger/consolidation/fx/books/{bookId}/configuration` | GET | `async (Guid bookId, DateOnly asOf, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L59](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs#L59) |
| `/api/ledger/consolidation/fx/books/{bookId}/configuration/{revision}` | GET | `async (Guid bookId, int revision, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L70](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs#L70) |
| `/api/ledger/consolidation/fx/books/{bookId}/configuration/approve` | POST | `async (Guid bookId, ConsolidationFxBookConfigurationDto request, HttpContext context) => …` | `Results.Unauthorized`; `Results.BadRequest`; `Results.Json` | — | [L81](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationFx.cs#L81) |

### LedgerEndpoints.ConsolidationTransitions

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationTransitions.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationTransitions.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/consolidation/transitions` | GET | `async (Guid organizationId, Guid ownershipRootId, HttpContext context) => …` | `Results.Json` | — | [L20](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationTransitions.cs#L20) |
| `/api/ledger/consolidation/transitions/previews/{previewId}` | GET | `async (Guid previewId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | — | [L35](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationTransitions.cs#L35) |
| `/api/ledger/consolidation/transitions/preview` | POST | `async (ConsolidationTransitionRequestDto request, HttpContext context) => …` | `Results.Json`; `Results.Conflict`; `Results.BadRequest` | — | [L51](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationTransitions.cs#L51) |
| `/api/ledger/consolidation/transitions/activate` | POST | `async (ApproveConsolidationTransitionRequestDto request, HttpContext context) => …` | `Results.NotFound`; `Results.Json`; `Results.Conflict`; `Results.BadRequest` | — | [L68](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.ConsolidationTransitions.cs#L68) |

### LedgerEndpoints.EconomicEventCoverage

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EconomicEventCoverage.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EconomicEventCoverage.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/economic-event-coverage` | GET | `async (string? fundProfileId, Guid? fundStructureNodeId, DateTimeOffset? asOf, string? requirementSource, HttpContext context) => …` | `Produces<LedgerEconomicEventCoverageDto>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetLedgerEconomicEventCoverage")` | [L21](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EconomicEventCoverage.cs#L21) |

### LedgerEndpoints.EntityControls

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{bookId}/controls` | GET | `async (Guid bookId, HttpContext context) => …` | `Results.Json` | — | [L22](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L22) |
| `/api/ledger/books/{bookId}/controls/preflight` | POST | `async (Guid bookId, HttpContext context) => …` | `Results.Json`; `Results.Conflict` | — | [L29](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L29) |
| `/api/ledger/books/{bookId}/controls/activate` | POST | `async (Guid bookId, ActivateLedgerBookControlsRequestDto request, HttpContext context) => …` | `Results.Json`; `Results.Conflict` | — | [L40](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L40) |
| `/api/ledger/controlled-close/authorizations` | POST | `async (ControlledCloseAuthorizationRequestDto request, HttpContext context) => …` | `Results.Json`; `Results.Conflict` | — | [L55](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L55) |
| `/api/fund-structure/entities/{entityId}/lifecycle` | GET | `async (Guid entityId, long? revision, HttpContext context) => …` | `Results.Json` | — | [L80](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L80) |
| `/api/fund-structure/entities/{entityId}/lifecycle/history` | GET | `async (Guid entityId, HttpContext context) => …` | `Results.Json` | — | [L87](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L87) |
| `/api/fund-structure/entities/{entityId}/lifecycle/review-preview` | POST | `async (Guid entityId, AppendEntityLifecycleRevisionRequestDto request, HttpContext context) => …` | `Results.BadRequest`; `Results.Conflict`; `Results.Json` | — | [L94](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L94) |
| `/api/fund-structure/entities/{entityId}/lifecycle/revisions` | POST | `async (Guid entityId, AppendEntityLifecycleRevisionRequestDto request, HttpContext context) => …` | `Results.BadRequest`; `Results.Json`; `Results.Conflict` | — | [L120](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EntityControls.cs#L120) |

### LedgerEndpoints.EventRecognition

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EventRecognition.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EventRecognition.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{ledgerBookId}/event-recognition` | GET | `async (Guid ledgerBookId, HttpContext context) => …` | `Produces<LedgerBookEventRecognitionDeclarationDto[]>(200)`; `Produces(403)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetLedgerBookEventRecognitionDeclarations")` | [L18](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EventRecognition.cs#L18) |
| `/api/ledger/books/{ledgerBookId}/event-recognition` | POST | `async (Guid ledgerBookId, DeclareLedgerBookEventRecognitionRequestDto request, HttpContext context) => …` | `Produces<LedgerBookEventRecognitionDeclarationDto>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(409)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.Json`; `Results.NotFound`; `Results.Conflict` | `WithName("DeclareLedgerBookEventRecognition")` | [L47](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.EventRecognition.cs#L47) |

### LedgerEndpoints.IntercompanyAccountBindings

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.IntercompanyAccountBindings.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.IntercompanyAccountBindings.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany/account-bindings` | GET | `async (Guid ledgerBookId, DateOnly asOf, HttpContext context) => …` | `Produces<IReadOnlyList<IntercompanyAccountBindingDto>>()`; `Results.Json` | `WithName("ListIntercompanyAccountBindings")` | [L16](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.IntercompanyAccountBindings.cs#L16) |
| `/api/ledger/intercompany/account-bindings/history` | GET | `async (Guid ledgerBookId, HttpContext context) => …` | `Produces<IReadOnlyList<IntercompanyAccountBindingDto>>()`; `Results.Json` | `WithName("ListIntercompanyAccountBindingHistory")` | [L35](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.IntercompanyAccountBindings.cs#L35) |
| `/api/ledger/intercompany/account-bindings` | POST | `async (AppendIntercompanyAccountBindingRequest request, HttpContext context) => …` | `Produces<IntercompanyAccountBindingDto>()`; `Results.BadRequest`; `Results.Json`; `Results.Conflict` | `WithName("AppendIntercompanyAccountBinding")` | [L54](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.IntercompanyAccountBindings.cs#L54) |

### LedgerEndpoints.LegacyIntercompanyAttributions

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.LegacyIntercompanyAttributions.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.LegacyIntercompanyAttributions.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/intercompany/legacy-attributions` | GET | `async (Guid ledgerBookId, HttpContext context) => …` | `Results.Json` | — | [L16](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.LegacyIntercompanyAttributions.cs#L16) |
| `/api/ledger/intercompany/legacy-attributions/candidates` | GET | `async (Guid ledgerBookId, HttpContext context) => …` | `Results.Json` | — | [L29](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.LegacyIntercompanyAttributions.cs#L29) |
| `/api/ledger/intercompany/legacy-attributions` | POST | `async (AppendLegacyIntercompanyAttributionRequest request, HttpContext context) => …` | `Results.BadRequest`; `Results.Json`; `Results.Conflict` | — | [L63](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.LegacyIntercompanyAttributions.cs#L63) |

### LedgerEndpoints.PeriodComparison

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.PeriodComparison.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.PeriodComparison.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{ledgerBookId}/periods/{periodId}/comparison` | GET | `async (Guid ledgerBookId, Guid periodId, Guid? baselinePeriodId, DateTimeOffset? asOf, AccountingBasisKindDto? accountingBasis, PostedComparisonMeasureDto? measure, string? explainAccountKey, string? expectedPopulationHash, HttpContext context) => …` | `Produces<PostedPeriodComparisonDto>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.BadRequest`; `Results.Json`; `Results.NotFound` | `WithName("GetPostedLedgerPeriodComparison")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.PeriodComparison.cs#L19) |
| `/api/ledger/books/{ledgerBookId}/execution-journal-entries` | GET | `async (Guid ledgerBookId, Guid? fillId, string? orderId, HttpContext context) => …` | `Produces<IReadOnlyList<LedgerJournalEntryDto>>(200)`; `Produces(400)`; `Produces(403)`; `Produces(503)`; `Results.BadRequest`; `Results.Problem`; `Results.Json` | `WithName("GetExecutionJournalLineage")` | [L74](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.PeriodComparison.cs#L74) |

### LedgerEndpoints.SourceEventDuplicateAudit

Source: [src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.SourceEventDuplicateAudit.cs](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.SourceEventDuplicateAudit.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/ledger/books/{ledgerBookId}/source-event-duplicates` | GET | `async (Guid ledgerBookId, HttpContext context) => …` | `Produces<LedgerSourceEventDuplicateGroup[]>(200)`; `Produces(403)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetLedgerBookSourceEventDuplicates")` | [L17](../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.SourceEventDuplicateAudit.cs#L17) |

### LotExchangeEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/portfolio/lot-exchange/profiles/{profileId}` | PUT | `async (string profileId, HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | `WithName("SaveLotExchangeProfile")` | [L37](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L37) |
| `/api/portfolio/lot-exchange/profiles` | GET | `async (HttpContext context) => …` | `Results.Json` | `WithName("ListLotExchangeProfiles")` | [L48](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L48) |
| `/api/portfolio/lot-exchange/profiles/{profileId}` | GET | `async (string profileId, int? revision, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetLotExchangeProfile")` | [L55](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L55) |
| `/api/portfolio/lot-exchange/stages` | POST | `async (string profileId, string? fileName, HttpContext context) => …` | `Results.Json` | `WithName("StageLotFile")` | [L62](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L62) |
| `/api/portfolio/lot-exchange/stages` | GET | `async (int? limit, HttpContext context) => …` | `Results.Json` | `WithName("ListLotStages")` | [L72](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L72) |
| `/api/portfolio/lot-exchange/stages/{stageId}` | GET | `async (string stageId, HttpContext context) => …` | `Results.Json`; `Results.NotFound` | `WithName("GetLotStage")` | [L79](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L79) |
| `/api/portfolio/lot-exchange/stages/{stageId}/rejections.csv` | GET | `async (string stageId, HttpContext context) => …` | `Results.Text`; `Results.NotFound` | `WithName("ExportLotRejections")` | [L83](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L83) |
| `/api/portfolio/lot-exchange/stages/{stageId}/lots.csv` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.Text` | `WithName("ExportLotStage")` | [L87](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L87) |
| `/api/portfolio/lot-exchange/stages/{stageId}/lots.xlsx` | GET | `async (string stageId, HttpContext context) => …` | `Results.NotFound`; `Results.File` | `WithName("ExportLotStageWorkbook")` | [L96](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L96) |
| `/api/portfolio/lot-exchange/tie-outs` | GET | `async (string lotStageId, string holdingsStageId, ExchangeIdentityBasis? identityBasis, HttpContext context) => …` | `Results.Json` | `WithName("TieOutLots")` | [L106](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L106) |
| `/api/portfolio/lot-exchange/comparisons` | GET | `async (string sourceStageId, string destinationStageId, LotMatchBasis matchBasis, ExchangeIdentityBasis? identityBasis, HttpContext context) => …` | `Results.Json` | `WithName("CompareLots")` | [L113](../../src/Meridian.Ui.Shared/Endpoints/LotExchangeEndpoints.cs#L113) |

### MoneyMarketFundEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/security-master/money-market-funds/{securityId}` | GET | `async (Guid securityId, HttpContext context) => …` | `Produces<MmfDetailDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetMoneyMarketFundById")` | [L29](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L29) |
| `/api/security-master/money-market-funds/search` | POST | `async (JsonElement body, HttpContext context) => …`<br>Body reads: `Deserialize<MmfSearchQuery>` | `Produces<IReadOnlyList<MmfDetailDto>>(StatusCodes.Status200OK)`; `Results.Problem`; `Results.Json` | `WithName("SearchMoneyMarketFunds")` | [L50](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L50) |
| `/api/security-master/money-market-funds/{securityId}/liquidity` | GET | `async (Guid securityId, HttpContext context) => …` | `Produces<MmfLiquidityDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetMoneyMarketFundLiquidity")` | [L85](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L85) |
| `/api/security-master/money-market-funds/liquidity/liquid` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<MmfLiquidityDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetAllLiquidMoneyMarketFunds")` | [L106](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L106) |
| `/api/security-master/money-market-funds/{securityId}/sweep-profile` | GET | `async (Guid securityId, HttpContext context) => …` | `Produces<MmfSweepProfileDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetMoneyMarketFundSweepProfile")` | [L125](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L125) |
| `/api/security-master/money-market-funds/family/{familyName}` | GET | `async (string familyName, HttpContext context) => …` | `Produces<MmfFundFamilyDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status404NotFound)`; `Results.NotFound`; `Results.Json` | `WithName("GetMoneyMarketFundFamily")` | [L149](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L149) |
| `/api/security-master/money-market-funds/{securityId}/rebuild` | POST | `async (Guid securityId, HttpContext context) => …` | `Produces(StatusCodes.Status204NoContent)`; `Results.NoContent` | `WithName("RebuildMoneyMarketFundProjections")` | [L172](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L172) |
| `/api/security-master/money-market-funds/rebuild/checkpoints` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<MmfRebuildCheckpointDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetMoneyMarketFundRebuildCheckpoints")` | [L191](../../src/Meridian.Ui.Shared/Endpoints/MoneyMarketFundEndpoints.cs#L191) |

### OmsIntegrationEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/oms/ingest` | POST | `(HttpContext context, OmsInboundMessage request, IOmsIntegrationApiHandler handler) => …` | `Results.Json`; `Results.BadRequest` | — | [L22](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs#L22) |
| `/api/oms/messages` | GET | `(HttpContext context, IOmsIntegrationApiHandler handler) => …` | `Results.Json` | — | [L39](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs#L39) |
| `/api/oms/adapters/diagnostics` | GET | `(HttpContext context, IOmsIntegrationApiHandler handler) => …` | `Results.Json` | — | [L49](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs#L49) |
| `/api/oms/excel/sync` | POST | `(HttpContext context, OmsSyncRequest request, IOmsIntegrationApiHandler handler) => …` | `Results.Json`; `Results.BadRequest` | — | [L59](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs#L59) |
| `/api/oms/auth/signing-keys/rotate` | POST | `(HttpContext context, OmsKeyRotationRequest request, IOmsIntegrationApiHandler handler) => …` | `Results.Json` | — | [L76](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs#L76) |
| `/api/oms/audit` | GET | `(HttpContext context, int? take, IOmsIntegrationApiHandler handler) => …` | `Results.Json` | — | [L86](../../src/Meridian.Ui.Shared/Endpoints/OmsIntegrationEndpoints.cs#L86) |

### PackagingEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/packaging/create` | POST | `async (PackageRequest request, CancellationToken ct) => …` | `Results.BadRequest`; `Results.Json`; `Results.StatusCode` | — | [L34](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L34) |
| `/api/packaging/import` | POST | `async (ImportRequest request, CancellationToken ct) => …` | `Results.BadRequest`; `Results.Json`; `Results.StatusCode` | — | [L88](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L88) |
| `/api/packaging/validate` | POST | `async (ValidateRequest request, CancellationToken ct) => …` | `Results.BadRequest`; `Results.Json` | — | [L131](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L131) |
| `/api/packaging/contents` | GET | `async (string path, CancellationToken ct) => …` | `Results.BadRequest`; `Results.Json`; `Results.NotFound` | — | [L165](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L165) |
| `/api/packaging/list` | GET | `async (string? directory) => …` | `Results.BadRequest`; `Results.Json` | — | [L198](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L198) |
| `/api/packaging/{fileName}` | DELETE | `async (string fileName, string? directory) => …` | `Results.BadRequest`; `Results.NotFound`; `Results.Ok` | — | [L243](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L243) |
| `/api/packaging/download/{fileName}` | GET | `async (string fileName, string? directory) => …` | `Results.BadRequest`; `Results.NotFound`; `Results.File` | — | [L284](../../src/Meridian.Ui.Shared/Endpoints/PackagingEndpoints.cs#L284) |

### PortfolioCashLadderEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/PortfolioCashLadderEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/PortfolioCashLadderEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/portfolio/cash-ladder` | GET | `async (HttpContext context, CancellationToken ct) => …` | `Produces<PortfolioCashLadderDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Results.Problem`; `Results.Json` | `WithName("GetPortfolioCashLadder")` | [L34](../../src/Meridian.Ui.Shared/Endpoints/PortfolioCashLadderEndpoints.cs#L34) |
| `/api/portfolio/cash-ladder/comparison` | GET | `async (HttpContext context, CancellationToken ct) => …` | `Produces<PeriodComparisonDto>(StatusCodes.Status200OK)`; `Produces(StatusCodes.Status400BadRequest)`; `Produces(StatusCodes.Status501NotImplemented)`; `Results.Problem`; `Results.Json` | `WithName("GetPortfolioCashLadderComparison")` | [L61](../../src/Meridian.Ui.Shared/Endpoints/PortfolioCashLadderEndpoints.cs#L61) |
| `/api/portfolio/cash-ladder/scenarios` | GET | `(HttpContext _) => …` | `Produces<IReadOnlyList<PortfolioCashScenarioDto>>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("GetPortfolioCashLadderScenarios")` | [L105](../../src/Meridian.Ui.Shared/Endpoints/PortfolioCashLadderEndpoints.cs#L105) |

### PortfolioImportEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/PortfolioImportEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/PortfolioImportEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/portfolio/import-runs` | POST | `async (HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | `WithName("RunBrokerPortfolioImport")` | [L43](../../src/Meridian.Ui.Shared/Endpoints/PortfolioImportEndpoints.cs#L43) |
| `/api/portfolio/import-runs/{runId}` | GET | `async (Guid runId, HttpContext context) => …` | `Results.NotFound`; `Results.Json` | `WithName("GetBrokerPortfolioImportRun")` | [L59](../../src/Meridian.Ui.Shared/Endpoints/PortfolioImportEndpoints.cs#L59) |

### PrivateCapitalRecordEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/private-capital/records` | GET | `(HttpContext context, [FromServices]PrivateCapitalRecordService service, CancellationToken ct) => …` | `Results.Json` | `WithName("GetPrivateCapitalRecords")` | [L18](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs#L18) |
| `/api/private-capital/choices` | GET | `(HttpContext context, [FromServices]PrivateCapitalRecordService service, CancellationToken ct) => …` | `Results.Json` | `WithName("GetPrivateCapitalRecordChoices")` | [L37](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs#L37) |
| `/api/private-capital/imports/{batchId}` | GET | `(Guid batchId, HttpContext context, [FromServices]PrivateCapitalRecordService service, CancellationToken ct) => …` | `Results.NotFound`; `Results.Json` | `WithName("InspectPrivateCapitalImport")` | [L48](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs#L48) |
| `/api/private-capital/commitments` | POST | `(CreatePrivateCapitalCommitment request, HttpContext context, [FromServices]PrivateCapitalRecordService service, CancellationToken ct) => …` | `Results.Json` | `WithName("CreatePrivateCapitalRecordCommitment")` | [L60](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs#L60) |
| `/api/private-capital/preview` | POST | `(PreviewPrivateCapitalImport request, HttpContext context, [FromServices]PrivateCapitalRecordService service, CancellationToken ct) => …` | `Results.Json` | `WithName("PreviewPrivateCapitalImport")` | [L70](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs#L70) |
| `/api/private-capital/accept` | POST | `(AcceptPrivateCapitalImport request, HttpContext context, [FromServices]PrivateCapitalRecordService service, CancellationToken ct) => …` | `Results.NotFound`; `Results.Json` | `WithName("AcceptPrivateCapitalImport")` | [L82](../../src/Meridian.Ui.Shared/Endpoints/PrivateCapitalRecordEndpoints.cs#L82) |

### PromotionEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/promotion/evaluate/{runId}` | GET | `async (string runId, HttpContext context) => …` | `Produces<PromotionEvaluationResult>(200)`; `Produces(401)`; `Produces(403)`; `Produces(404)`; `Produces(501)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("EvaluatePromotion")` | [L24](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L24) |
| `/api/promotion/readiness` | POST | `async (PromotionApprovalRequest request, HttpContext context) => …` | `Produces<PromotionApprovalReadiness>(200)`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces<PromotionApprovalReadiness>(404)`; `Produces(501)`; `Results.Problem`; `Results.BadRequest`; `Results.Json` | `WithName("PreviewPromotionApprovalReadiness")` | [L52](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L52) |
| `/api/promotion/approve` | POST | `async (PromotionApprovalRequest request, HttpContext context) => …` | `Produces<PromotionDecisionResult>(201)`; `Produces<PromotionDecisionResult>(400)`; `Produces(401)`; `Produces<PromotionDecisionResult>(403)`; `Produces(501)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("ApprovePromotion")` | [L102](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L102) |
| `/api/promotion/live-authorizations/{id}/revoke` | POST | `async (string id, RevokeStrategyLiveAuthorizationRequest request, HttpContext context) => …` | `Produces<StrategyLiveAuthorizationRevocation>(200)`; `Produces(400)`; `Produces(403)`; `Produces(404)`; `Results.BadRequest`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("RevokeStrategyLiveAuthorization")` | [L142](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L142) |
| `/api/promotion/reject` | POST | `async (PromotionRejectionRequest request, HttpContext context) => …` | `Produces<PromotionDecisionResult>(200)`; `Produces(401)`; `Produces<PromotionDecisionResult>(403)`; `Produces(501)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json` | `WithName("RejectPromotion")` | [L174](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L174) |
| `/api/promotion/history` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<StrategyPromotionRecord>>(200)`; `Produces(401)`; `Produces(403)`; `Produces(501)`; `Results.Problem`; `Results.Json` | `WithName("GetPromotionHistory")` | [L203](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L203) |
| `/api/promotion/runs/{runId}/walk-forward-reports` | GET | `async (string runId, HttpContext context) => …` | `Produces<WalkForwardReportList>(200)`; `Produces(401)`; `Produces(403)`; `Produces(404)`; `Produces(501)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetWalkForwardReports")` | [L225](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L225) |
| `/api/promotion/runs/{runId}/walk-forward-reports` | POST | `async (string runId, CreateWalkForwardReportRequest request, HttpContext context) => …` | `Produces<RetainedWalkForwardReport>(201)`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces(404)`; `Produces(501)`; `Results.Unauthorized`; `Results.Problem`; `Results.Json`; `Results.BadRequest`; `Results.NotFound` | `WithName("CreateWalkForwardReport")` | [L244](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L244) |
| `/api/promotion/runs/{runId}/walk-forward-evidence` | POST | `async (string runId, RecordWalkForwardEvidenceRequest request, HttpContext context) => …` | `Produces<StrategyRunWalkForwardEvidence>(201)`; `Produces(400)`; `Produces(401)`; `Produces(403)`; `Produces(404)`; `Produces(501)`; `Results.Problem`; `Results.BadRequest`; `Results.Json`; `Results.NotFound` | `WithName("RecordWalkForwardEvidence")` | [L277](../../src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs#L277) |

### ProviderCredentialOwnershipEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/provider-routing/connections` | POST | `(CreateOwnedProviderConnectionRequest request, HttpContext context, [FromServices]ProviderConnectionService service) => …` | `Results.Json` | `WithName("CreateOwnedProviderConnection")` | [L24](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L24) |
| `/api/provider-routing/connections/{connectionId}/institution` | PUT | `(string connectionId, SetProviderConnectionInstitutionRequest request, HttpContext context, [FromServices]ProviderConnectionService service) => …` | `Produces<ProviderConnectionDto>(StatusCodes.Status200OK)`; `Results.BadRequest`; `Results.Json` | `WithName("SetProviderConnectionInstitution")`; `WithDescription("States, corrects or clears the institution label on one owned connection. Nothing else on the connection changes.")` | [L46](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L46) |
| `/api/provider-routing/connections/{connectionId}/accounts/discover` | POST | `(string connectionId, HttpContext context, [FromServices]BrokeragePortfolioSyncService service) => …` | `Produces<ProviderConnectionAccountDiscoveryDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("DiscoverProviderConnectionAccounts")`; `WithDescription("Reads which accounts one owned connection's login reaches, beside those the connection lists. It changes no account list, link or route.")` | [L74](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L74) |
| `/api/provider-routing/connections/{connectionId}/accounts` | PUT | `(string connectionId, SetProviderConnectionAccountsRequest request, HttpContext context, [FromServices]ProviderConnectionService service) => …` | `Produces<ProviderConnectionDto>(StatusCodes.Status200OK)`; `Results.Json` | `WithName("SetProviderConnectionAccounts")`; `WithDescription("Saves which of the login's accounts one owned connection lists, and whether each one syncs. Order routing does not read this list.")` | [L83](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L83) |
| `/api/provider-routing/connections/{connectionId}/runtime-credentials` | PUT | `(string connectionId, BindProviderRuntimeCredentialRequest request, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | `Results.Json` | `WithName("BindProviderRuntimeCredentials")` | [L131](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L131) |
| `/api/provider-routing/connections/{connectionId}/runtime-credentials/status` | GET | `(string connectionId, string providerId, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | `Results.Json` | `WithName("GetProviderRuntimeCredentialApplicationStatus")` | [L137](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L137) |
| `/api/provider-routing/connections/{connectionId}/runtime-credentials/apply` | POST | `(string connectionId, ApplyProviderRuntimeCredentialRequest request, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | `Results.Json` | `WithName("ApplyProviderRuntimeCredentials")` | [L143](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L143) |
| `/api/provider-routing/connections/{connectionId}/credentials/migration-preview` | GET | `(string connectionId, string providerId, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | `Results.Json` | `WithName("PreviewProviderCredentialOwnershipMigration")` | [L149](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L149) |
| `/api/provider-routing/connections/{connectionId}/credentials/migrate` | POST | `(string connectionId, ProviderCredentialMigrationRequest request, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | — | `WithName("MigrateProviderCredentialOwnership")` | [L155](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L155) |
| `/api/provider-routing/connections/{connectionId}/credentials/rollback` | POST | `(string connectionId, ProviderCredentialMigrationRequest request, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | — | `WithName("RollbackProviderCredentialOwnership")` | [L158](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L158) |
| `/api/provider-routing/connections/{connectionId}/credentials/finalize` | POST | `(string connectionId, ProviderCredentialMigrationRequest request, HttpContext context, [FromServices]ProviderRuntimeCredentialService service) => …` | `Results.Json` | `WithName("FinalizeProviderCredentialOwnership")` | [L161](../../src/Meridian.Ui.Shared/Endpoints/ProviderCredentialOwnershipEndpoints.cs#L161) |

### ProviderEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ProviderEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ProviderEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/config/data-sources` | GET | `(ConfigStore store) => …` | `Produces(200)`; `Results.Json` | `WithName("GetDataSourcesAlias")`; `WithDescription("Alias for /api/config/datasources for backward compatibility.")` | [L738](../../src/Meridian.Ui.Shared/Endpoints/ProviderEndpoints.cs#L738) |
| `/api/config/data-sources` | POST | `async (HttpContext context, ConfigStore store, DataSourceConfigRequest req) => …` | `Produces(200)`; `Produces(400)`; `Produces(StatusCodes.Status401Unauthorized)`; `Produces(StatusCodes.Status403Forbidden)`; `Results.BadRequest`; `Results.Ok` | `WithName("UpsertDataSourceAlias")`; `WithDescription("Alias for /api/config/datasources POST for backward compatibility.")` | [L756](../../src/Meridian.Ui.Shared/Endpoints/ProviderEndpoints.cs#L756) |

### ProviderModuleEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ProviderModuleEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ProviderModuleEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/providers/activation` | GET | `(HttpContext context, CoreConfigStore store, [FromServices]BackfillRoutingRuntime? backfill, [FromServices]ProviderRegistry? registry, [FromServices]IRuntimeLifecycleControlPlane? lifecycle, [FromServices]RuntimeSupervisorConnection? supervisor) => …` | `Produces<ProviderActivationResponse>(200)`; `Results.Json` | `WithName("GetProviderActivation")` | [L28](../../src/Meridian.Ui.Shared/Endpoints/ProviderModuleEndpoints.cs#L28) |

### ProviderValidationEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/ProviderValidationEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/ProviderValidationEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/providers/{providerName}/validation-profile` | GET | `(string providerName, HttpContext context, [FromServices]ConfigStore store) => …` | `Results.Json` | `WithName("GetProviderValidationProfile")` | [L23](../../src/Meridian.Ui.Shared/Endpoints/ProviderValidationEndpoints.cs#L23) |
| `/api/providers/{providerName}/validation-profile` | PUT | `async (string providerName, ProviderValidationProfileRequest request, HttpContext context, [FromServices]ConfigStore store, [FromServices]ILoggerFactory loggerFactory, CancellationToken ct) => …` | `Results.Unauthorized`; `Results.Json` | `WithName("UpdateProviderValidationProfile")` | [L44](../../src/Meridian.Ui.Shared/Endpoints/ProviderValidationEndpoints.cs#L44) |

### RiskEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/rules` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/rules`; `/api/v1/risk/rules` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<RiskRuleStatusDto>>(200)`; `Produces(403)`; `Produces(503)`; `Results.Problem`; `Results.Json` | — | [L123](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L123) |
| `/headroom` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/headroom`; `/api/v1/risk/headroom` | GET | `async (HttpContext context) => …` | `Produces<RiskHeadroomBoardDto>(200)`; `Produces(403)`; `Produces(503)`; `Results.Problem`; `Results.Json` | — | [L151](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L151) |
| `/rules/{ruleName}/status` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/rules/{ruleName}/status`; `/api/v1/risk/rules/{ruleName}/status` | GET | `async (string ruleName, HttpContext context) => …` | `Produces<RiskRuleStatusDto>(200)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L174](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L174) |
| `/rules/{ruleName}/config` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/rules/{ruleName}/config`; `/api/v1/risk/rules/{ruleName}/config` | GET | `(string ruleName, HttpContext context) => …` | `Produces<RiskRuleConfigDto>(200)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L206](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L206) |
| `/rules/{ruleName}/config` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/rules/{ruleName}/config`; `/api/v1/risk/rules/{ruleName}/config` | PUT | `async (string ruleName, RiskRuleConfigUpdateRequest request, HttpContext context) => …` | `Produces<RiskRuleConfigDto>(200)`; `Produces(400)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json`; `Results.BadRequest` | — | [L228](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L228) |
| `/escalations` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/escalations`; `/api/v1/risk/escalations` | GET | `async (HttpContext context) => …` | `Produces<IReadOnlyList<RiskEscalationDto>>(200)`; `Produces(403)`; `Produces(503)`; `Results.Problem`; `Results.Json` | — | [L265](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L265) |
| `/escalations/{escalationId}/approve` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/escalations/{escalationId}/approve`; `/api/v1/risk/escalations/{escalationId}/approve` | POST | `async (string escalationId, RiskEscalationResolutionRequest? request, HttpContext context) => …` | `Produces<RiskEscalationApprovalResponse>(200)`; `Produces(403)`; `Produces(404)`; `Produces(409)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json`; `Results.Conflict` | — | [L321](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L321) |
| `/escalations/{escalationId}/deny` (relative declaration on `group`)<br>Caller-derived mounts: `/api/risk/escalations/{escalationId}/deny`; `/api/v1/risk/escalations/{escalationId}/deny` | POST | `async (string escalationId, RiskEscalationResolutionRequest? request, HttpContext context) => …` | `Produces<RiskEscalationDto>(200)`; `Produces(403)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | — | [L500](../../src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs#L500) |

### SecureReportingDistributionEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/fund-structure/reporting/distribution/deliveries` | POST | `async (SecureReportingDeliveryQueueCommand command, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok` | — | [L109](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L109) |
| `/api/fund-structure/reporting/distribution/deliveries/delivery_{jobToken}` | GET | `async (string jobToken, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok` | — | [L123](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L123) |
| `/api/fund-structure/reporting/distribution/packages/{runId}/deliveries` | GET | `async (string runId, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok` | — | [L137](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L137) |
| `/api/fund-structure/reporting/distribution/transports` | GET | `([FromServices]ReportingSecureDistributionApplicationService service, HttpContext context) => …` | `Results.Ok` | — | [L151](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L151) |
| `/api/fund-structure/reporting/distribution/access-grants` | POST | `async (SecureReportingGrantIssueCommand command, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok` | — | [L157](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L157) |
| `/api/fund-structure/reporting/distribution/access-grants/{grantId}` | GET | `async (string grantId, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok` | — | [L180](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L180) |
| `/api/fund-structure/reporting/distribution/packages/{runId}/access-grants` | GET | `async (string runId, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok` | — | [L194](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L194) |
| `/api/fund-structure/reporting/distribution/access-grants/{grantId}/revoke` | POST | `async (string grantId, SecureReportingGrantRevocationRequest request, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Ok`; `Results.NotFound` | — | [L208](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L208) |
| `/api/fund-structure/reporting/distribution/packages/{runId}/artifacts/{artifactId}` | GET | `async (string runId, string artifactId, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.File` | — | [L225](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L225) |
| `/portal/reporting/secure/packages/{runId}` | GET | `async (string runId, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Redirect` | — | [L245](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L245) |
| `/hooks/reporting/distribution/{transportId}/deliveries/{jobId}/receipts` | POST | `async (string transportId, string jobId, SecureReportingDeliveryReceiptCommand command, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.Accepted` | — | [L264](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L264) |
| `/portal/reporting/access-grants/{grantId}/exchange` | GET | `(string grantId, HttpContext context) => …` | — | — | [L287](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L287) |
| `/portal/reporting/access-grants/{grantId}/exchange` | POST | `async (string grantId, SecureReportingGrantExchangeCommand command, [FromServices]ReportingSecureDistributionApplicationService service, HttpContext context, CancellationToken ct) => …` | `Results.File` | — | [L294](../../src/Meridian.Ui.Shared/Endpoints/SecureReportingDistributionEndpoints.cs#L294) |

### StatusEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/health` | GET | `() => …` | `Produces<HealthCheckResponse>(200)`; `Produces(503)`; `Results.Json` | `WithName("GetHealthApi")`; `WithDescription("Alias for /health endpoint for backward compatibility.")` | [L48](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L48) |
| `/healthz` | GET | `() => …` | `Produces(200)`; `Results.Ok` | `WithName("GetHealthz")`; `WithDescription("Kubernetes-style liveness probe returning 200 if the process is running.")` | [L61](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L61) |
| `/readyz` | GET | `(HttpContext context, CancellationToken ct) => …` | `Produces(200)`; `Produces(503)` | `WithName("GetReadyz")` | [L76](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L76) |
| `/startupz` | GET | `(CancellationToken ct) => …` | `Produces<RuntimeLifecycleSnapshotDto>(200)`; `Produces<RuntimeLifecycleSnapshotDto>(202)`; `Produces<RuntimeLifecycleSnapshotDto>(503)` | `WithName("GetStartupz")`; `WithDescription("Sanitized pre-login startup progress for the local workstation.")` | [L88](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L88) |
| `/startup` | GET | `() => …` | `Produces(StatusCodes.Status200OK, contentType : "text/html")`; `Results.Content` | `WithName("GetStartupCenter")`; `WithDescription("Pre-login lifecycle progress and readiness checks.")` | [L97](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L97) |
| `/livez` | GET | `() => …` | `Produces(200)`; `Results.Ok` | `WithName("GetLivez")` | [L110](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L110) |
| `/api/health/detailed` | GET | `async () => …` | `Produces(200)`; `Produces(503)`; `Results.Json` | `WithName("GetDetailedHealthApi")`; `WithDescription("Alias for /health/detailed endpoint for backward compatibility.")` | [L223](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L223) |
| `/api/events/stream` | GET | `async (HttpContext ctx, CancellationToken ct) => …` | — | — | [L251](../../src/Meridian.Ui.Shared/Endpoints/StatusEndpoints.cs#L251) |

### StrategyLifecycleEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/strategies/status` | GET | `(HttpContext context) => …` | `Produces<StrategyStatusDto[]>(200)`; `Produces(503)`; `Results.Problem`; `Results.Json` | `WithName("GetAllStrategyStatuses")` | [L32](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L32) |
| `/api/strategies/{strategyId}/status` | GET | `(string strategyId, HttpContext context) => …` | `Produces<StrategyStatusDto>(200)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.NotFound`; `Results.Json` | `WithName("GetStrategyStatus")` | [L46](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L46) |
| `/api/strategies/{strategyId}/intervention-preview` | GET | `async (string strategyId, string? action, HttpContext context) => …` | `Produces<StrategyInterventionPreviewDto>(200)`; `Produces(400)`; `Produces(404)`; `Produces(503)`; `Results.Problem`; `Results.BadRequest`; `Results.NotFound`; `Results.Json` | `WithName("PreviewStrategyIntervention")` | [L69](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L69) |
| `/api/strategies/{strategyId}/resume` | POST | `async (string strategyId, HttpContext context) => …` | `Produces<VerifiedOperationOutcome>(200)`; `Produces<VerifiedOperationOutcome>(409)`; `Produces<VerifiedOperationOutcome>(423)`; `Produces<VerifiedOperationOutcome>(404)`; `Produces<VerifiedOperationOutcome>(500)`; `Produces<VerifiedOperationOutcome>(503)` | `WithName("ResumeStrategy")` | [L138](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L138) |
| `/api/strategies/{strategyId}/pause` | POST | `async (string strategyId, HttpContext context) => …` | `Produces<VerifiedOperationOutcome>(200)`; `Produces<VerifiedOperationOutcome>(409)`; `Produces<VerifiedOperationOutcome>(423)`; `Produces<VerifiedOperationOutcome>(404)`; `Produces<VerifiedOperationOutcome>(500)`; `Produces<VerifiedOperationOutcome>(503)`; `Produces(404)`; `Produces(503)` | `WithName("PauseStrategy")` | [L236](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L236) |
| `/api/strategies/{strategyId}/stop` | POST | `async (string strategyId, HttpContext context) => …` | `Produces<VerifiedOperationOutcome>(200)`; `Produces<VerifiedOperationOutcome>(409)`; `Produces<VerifiedOperationOutcome>(423)`; `Produces<VerifiedOperationOutcome>(404)`; `Produces<VerifiedOperationOutcome>(500)`; `Produces<VerifiedOperationOutcome>(503)`; `Produces(404)`; `Produces(503)` | `WithName("StopStrategy")` | [L315](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L315) |
| `/api/strategies/{strategyId}/reconcile` | POST | `async (string strategyId, HttpContext context) => …` | `Produces<VerifiedOperationOutcome>(200)`; `Produces<VerifiedOperationOutcome>(409)`; `Produces<VerifiedOperationOutcome>(423)`; `Produces<VerifiedOperationOutcome>(404)`; `Produces<VerifiedOperationOutcome>(500)`; `Produces<VerifiedOperationOutcome>(503)`; `Produces(404)`; `Produces(503)` | `WithName("ReconcileStrategyLifecycle")` | [L394](../../src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs#L394) |

### SymbolMappingEndpoints.Rollout

Source: [src/Meridian.Ui.Shared/Endpoints/SymbolMappingEndpoints.Rollout.cs](../../src/Meridian.Ui.Shared/Endpoints/SymbolMappingEndpoints.Rollout.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/` (relative declaration on `group`) | GET | `(ConfigStore store, IServiceProvider services) => …` | `Results.Json` | `WithName("GetSymbolMappingRollout")` | [L25](../../src/Meridian.Ui.Shared/Endpoints/SymbolMappingEndpoints.Rollout.cs#L25) |
| `/{provider}` (relative declaration on `group`) | PUT | `async (string provider, SymbolMappingRolloutRequest request, ConfigStore store, IServiceProvider services, HttpContext context, ILoggerFactory loggerFactory, CancellationToken ct) => …` | `Results.Json` | `WithName("SaveSymbolMappingRollout")` | [L49](../../src/Meridian.Ui.Shared/Endpoints/SymbolMappingEndpoints.Rollout.cs#L49) |

### WorkstationEndpoints.CloseChecklistHistory

Source: [src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.CloseChecklistHistory.cs](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.CloseChecklistHistory.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/operations/continuity/{workflowId}/checklist/history` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/operations/continuity/{workflowId}/checklist/history` | GET | `async (Guid workflowId, HttpContext context) => …` | `Results.Json`; `Results.Problem` | `WithName("GetOperationsCloseChecklistHistory")` | [L14](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.CloseChecklistHistory.cs#L14) |

### WorkstationEndpoints

Source: [src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/workstation` | GET | `(IWebHostEnvironment environment) => …` | — | — | [L1336](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs#L1336) |
| `/workstation/{*path}` | GET | `(string? path, IWebHostEnvironment environment) => …` | `Results.NotFound`; `Results.File` | — | [L1339](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs#L1339) |

### WorkstationEndpoints.OperatorTriage

Source: [src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.OperatorTriage.cs](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.OperatorTriage.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/operator/triage` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/operator/triage` | GET | `async (Guid? fundAccountId, HttpContext context) => …` | `Results.Json` | `WithName("GetOperatorInboxTriage")` | [L21](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.OperatorTriage.cs#L21) |
| `/operator/triage/{workItemId}/actions` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/operator/triage/{workItemId}/actions` | POST | `async (string workItemId, OperatorTriageCommand request, HttpContext context) => …` | `Results.Json` | `WithName("ApplyOperatorInboxTriage")` | [L53](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.OperatorTriage.cs#L53) |
| `/operator/triage/bulk` (relative declaration on `group`)<br>Caller-derived mounts: `/api/workstation/operator/triage/bulk` | POST | `async (OperatorTriageBulkCommand request, HttpContext context) => …` | `Results.BadRequest`; `Results.Json` | `WithName("BulkAssignOperatorInboxTriage")` | [L69](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.OperatorTriage.cs#L69) |

### WorkstationEndpoints.PublishedSecurityImpacts

Source: [src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.PublishedSecurityImpacts.cs](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.PublishedSecurityImpacts.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/security-master/{securityId}/published-impacts` | GET | `async (Guid securityId, string? beforeReceiptId, HttpContext context) => …` | `Results.StatusCode`; `Results.NotFound`; `Results.Json` | `WithName("ListPublishedSecurityImpacts")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.PublishedSecurityImpacts.cs#L19) |

### WorkstationEndpoints.SecurityMasterImpact

Source: [src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/security-master/{securityId}/revisions/{revisionId}/impact-preview` | POST | `async (Guid securityId, Guid revisionId, CreateSecurityMasterImpactPreviewRequest request, HttpContext context) => …` | — | — | [L19](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs#L19) |
| `/api/security-master/impact-previews/{receiptId}` | GET | `async (string receiptId, HttpContext context) => …` | `Results.NotFound`; `Results.Json`; `Results.Problem` | — | [L28](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs#L28) |
| `/api/security-master/impact-previews/{receiptId}/report-references` | GET | `async (string receiptId, HttpContext context) => …` | `Results.NotFound`; `Results.Json`; `Results.Problem` | `WithName("GetSecurityMasterImpactReportReferences")` | [L44](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs#L44) |
| `/api/security-master/impact-previews/{receiptId}/research-lineage` | GET | `async (string receiptId, string? cursor, HttpContext context) => …` | `Results.StatusCode`; `Results.NotFound`; `Results.Json`; `Results.Problem`; `Results.BadRequest` | `WithName("GetSecurityMasterImpactResearchLineage")` | [L70](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs#L70) |
| `/api/security-master/impact-previews/{receiptId}/cash-flow-diff` | GET | `async (string receiptId, HttpContext context) => …` | `Results.NotFound`; `Results.Json`; `Results.Problem` | — | [L101](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs#L101) |

### WorkstationEndpoints.SecurityRateRepairs

Source: [src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/security-master/rate-repairs/candidates` | GET | `async (int? skip, int? pageSize, HttpContext context, [FromServices]SecurityRateRepairService? service) => …` | — | `WithName("SecurityRateRepairCandidates")` | [L19](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs#L19) |
| `/api/security-master/rate-repairs` | GET | `async (bool? summary, HttpContext context, [FromServices]SecurityRateRepairService? service) => …` | — | `WithName("SecurityRateRepairBatches")` | [L29](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs#L29) |
| `/api/security-master/rate-repairs/{batchId}` | GET | `async (Guid batchId, HttpContext context, [FromServices]SecurityRateRepairService? service) => …` | — | `WithName("SecurityRateRepairBatch")` | [L40](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs#L40) |
| `/api/security-master/rate-repairs` | POST | `async (CreateSecurityRateRepairBatchRequest? request, HttpContext context, [FromServices]SecurityRateRepairService? service, [FromServices]IFundProfileTenantGuard? guard, [FromServices]IFundProfileTenancyRegistry? registry) => …` | — | `WithName("SecurityRateRepairCreate")` | [L50](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs#L50) |
| `/api/security-master/rate-repairs/{{batchId}}/{command.ToLowerInvariant()}` | POST | `async (Guid batchId, SecurityRateRepairBatchCommandRequest? request, HttpContext context, [FromServices]SecurityRateRepairService? service, [FromServices]IFundProfileTenantGuard? guard, [FromServices]IFundProfileTenancyRegistry? registry) => …` | `Results.NotFound` | `WithName($"SecurityRateRepair{command}")` | [L68](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.SecurityRateRepairs.cs#L68) |

### UiServer

Source: [src/Meridian/UiServer.cs](../../src/Meridian/UiServer.cs)

| Path declaration | Method | Handler / decoded body types | Response declarations / factories | Endpoint metadata | Source |
| --- | --- | --- | --- | --- | --- |
| `/api/connectivity/fix-drop-copy/status` | GET | `(HttpContext context) => …` | `Results.Ok` | — | [L809](../../src/Meridian/UiServer.cs#L809) |
| `/api/system/lifecycle` | GET | `(HttpContext context) => …` | `Results.Ok` | — | [L822](../../src/Meridian/UiServer.cs#L822) |
| `/api/system/shutdown` | POST | `async (HttpContext context) => …`<br>Body reads: `DeserializeAsync` | `Results.Json` | — | [L856](../../src/Meridian/UiServer.cs#L856) |
| `/api/system/shutdown/{operationId}` | GET | `(string operationId, HttpContext context) => …` | `Results.Ok` | — | [L910](../../src/Meridian/UiServer.cs#L910) |
| `/api/system/shutdown/receipts/latest` | GET | `async (HttpContext context) => …` | `Results.Ok` | — | [L931](../../src/Meridian/UiServer.cs#L931) |

<!-- END GENERATED HTTP DECLARATION REFERENCE -->
