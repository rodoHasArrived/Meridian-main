---
title: Environment Variable Reference
status: active
owner: core-team
reviewed: 2026-11-21
audience: developers-and-operators
---

# Environment Variable Reference

The variables below configure supported runtime settings and override the corresponding
`appsettings.json` values. Complex settings without a listed override still require configuration
files or their owning setup surface.

## Naming Convention

- Use the exact listed names: both `MDC_` and `MERIDIAN_` prefixes are active runtime contracts.
- Legacy variables (without prefix) are also supported for backwards compatibility
- **Canonical does not mean higher precedence.** Where both spellings exist, the bare one wins:
  `ConfigEnvironmentOverride` applies the legacy aliases after the `MDC_` entries. Set one
  spelling per setting rather than relying on which takes effect.
- Use double underscore (`__`) for .NET configuration binding: `ALPACA__KEYID` maps to `Alpaca:KeyId`

## High-Risk Runtime and Security Controls (`MDC_*`)

These variables control auth, mutation safety, runtime mode, and diagnostics behavior. Treat them as operator-only controls.

| Variable | Config Path | Description | Risk if misconfigured |
|----------|-------------|-------------|-----------------------|
| `MERIDIAN_TENANT_SCOPE_ENFORCEMENT` | `TenantScopeEnforcement` | Startup-only override: `fail-closed` is the default. `deployment-boundary` explicitly preserves single-company access for a controlled migration window. Invalid values refuse startup. See the [cutover runbook](../operators/fund-structure-tenant-backfill.md). | Compatibility mode does not provide tenant isolation. Strict startup blocks on unattributed retained data or quarantine instead of silently hiding records. |
| `MERIDIAN_INSTALLATION_ENVIRONMENT` | `Meridian:Installation:Environment` | Declares this installation's environment classification (`production`, `research`, `demonstration`, `development`, `rehearsal`, `disaster-recovery`) reported at `/api/workstation/host-identity`. The configuration value wins when both are set; unset or unrecognised values report `unclassified`. Never copied with a data root. See [ADR-037](../adr/037-local-first-personal-workspace-authority.md). | An unset value leaves clients unable to tell production from a rehearsal or research copy; a copied data root is still re-identified but carries no classification. |
| `MDC_API_KEY` | Runtime auth middleware | Enables API-key enforcement for `/api/*` routes. | Leaving unset in shared/non-local environments can expose mutation endpoints. |
| `MDC_API_KEY_ROLE` | Runtime auth middleware | Role a validated API key carries. `ReadOnly` (explicit or defaulted), `Analysis`, and `Executive` hold no `Manage`, `Modify`, `Execute`, or `Admin` permission, so all three are limited to `GET`, `HEAD`, and `OPTIONS`, plus routes declaring `ExportData` and the few `POST` routes carrying an explicit non-mutating declaration (each still enforces its own permission). See the method cap in `docs/reference/api-reference.md`. | Naming a broad role turns a single shared key into that role's full reach; an unknown value fails requests closed. |
| `MDC_AUTH_MODE` | Runtime auth middleware | `optional`, `required`, or `auto`; any other value stops startup. Unset or `auto`: `required` for packaged/customer builds and outside Development/Test, `optional` in Development/Test. The lifecycle supervisor starts the host with `required`; the seeded demo sets `optional` when unset. | Incorrect mode can disable expected permission checks. |
| `MERIDIAN_DEMO` | Demo serve mode | Set to `true` by `--seed-demo` and `--demo` so the host pins `Seeded` provenance and the seeded tenant. Not intended to be set by hand. | Setting it outside the demo makes a host present itself as the demo. |
| `MDC_ANONYMOUS_ROLE` | Runtime auth middleware | Role an unauthenticated caller carries when `MDC_AUTH_MODE=optional`; unset means no authorization, so governed routes refuse anonymous callers. `ReadOnly`, `Analysis`, and `Executive` are additionally limited to `GET`, `HEAD`, and `OPTIONS`, plus routes declaring `ExportData` and the few `POST` routes carrying an explicit non-mutating declaration, matching the API-key rule. It does not create a login session: session-owned mutations remain unavailable, while an explicitly scoped local/demo operator can use read-only workstation bootstrap routes. | Setting it grants every anonymous caller that role on permission-gated routes — appropriate for a single-operator local deployment, not for a shared host. |
| `MDC_ANONYMOUS_TENANT` | Runtime auth middleware | Tenant and company authority an anonymous caller carries in optional mode. Without it the `/api/workstation/*` group still refuses a non-demo caller; the seeded demo host supplies its own tenant. | Names which stored records the anonymous caller reads and writes; point it at the deployment's own tenant, not a shared one. |
| `MDC_USERS` | Runtime auth bootstrap | JSON array of operator accounts using `passwordHash` values. | Missing hashes leave required auth unconfigured; plaintext `password` values are ignored. |
| `MDC_DEMO_USERS` | Runtime auth bootstrap | Development/Test-only JSON array of demo accounts using `passwordHash` values. | Must not be used as a production credential source. |
| `MDC_USERNAME` | Runtime auth bootstrap | Legacy single-user bootstrap username used with `MDC_PASSWORD_HASH`. | Intended only for bootstrap/local use; prefer governed accounts. |
| `MDC_BOOTSTRAP_TOKEN` | Runtime auth bootstrap | One-time token that authorizes creating the first operator account when no credential exists yet. The lifecycle supervisor generates one and passes it to the host it starts; a from-source launch must set it explicitly, or the login surface has no route to a first credential. | Treat as a credential: anyone holding it can create the initial account. Do not reuse or persist it beyond first-run. |
| `MDC_PASSWORD_HASH` | Runtime auth bootstrap | Legacy single-user bootstrap password hash. | Unsupported or missing hashes fail closed when auth is required. |
| `MDC_PACKAGED_BUILD` | Runtime auth/credential policy | Marks packaged installs; auth is required by default and provider env fallback is disabled. | Leaving unset in customer packaging can permit development defaults. |
| `MERIDIAN_CUSTOMER_BUILD` | Runtime auth/credential policy | Marks customer builds; auth is required by default and provider env fallback is disabled. | Leaving unset in customer packaging can permit development defaults. |
| `MDC_PROVIDER_ALLOW_ENV_FALLBACK` | Provider credential migration | Explicitly allows provider secrets to be read from environment variables. | Should be temporary; can bypass the encrypted provider credential vault. |
| `MDC_DISABLE_RATE_LIMIT` | Development/test rate-limiter override | `true` bypasses mutation/global API throttles only with an explicit Development/Test host and no production, packaged, or customer posture. Missing host/policy evidence keeps throttling enabled. | Never use as a production capacity control; production and customer deployments ignore the bypass request. |
| `MDC_FIXTURE_MODE` | Host/runtime mode | Enables fixture/test behavior in workstation flows. | Running fixture mode in production-like environments can bypass normal gates. |
| `MDC_SYNTHETIC_MODE` | `Synthetic:Enabled` | Enables synthetic data; when enabled it also forces `DataSource=Synthetic` and the synthetic backfill provider. | Can hide live-provider failures if accidentally left enabled. |
| `MDC_DEBUG` | `Serilog:MinimumLevel` override path | Raises logging verbosity for troubleshooting. | Can increase sensitive log exposure and operational noise. |
| `MDC_LOG_LEVEL` | `Serilog:MinimumLevel:Default` | Explicit minimum log level override. | Overly verbose output can leak operational details and overwhelm alerting. |
| `MDC_LOG_JSON` | `Serilog:JsonFile` | `true` also writes newline-delimited JSON log events (all properties, `TraceId`, `SpanId`) to `<DataRoot>/_logs/meridian-.json`, with the same rolling bounds as the text log. | Doubles log disk usage; the JSON file carries the same operational detail as the text log. |
| `MDC_SHUTDOWN_TOKEN` | Internal host shutdown guard | Supervisor-to-host fallback capability. Installed releases generate it, store it only in a current-user DPAPI sidecar, and never expose it through runtime JSON. It is not user configuration. | Manually setting, logging, or sharing it breaks the intended current-user capability boundary. |
| `MDC_LIFECYCLE_PIPE` | Internal supervisor bridge | Per-install current-user named-pipe name injected into the host by the lifecycle supervisor. It is not user configuration. | Pointing a host at an unrelated pipe breaks status/restart coordination and session evidence. |

## Core Configuration

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_DATA_ROOT` | `DataRoot` | Root directory for data storage | No | `data` |
| `MDC_COMPRESS` | `Compress` | Enable gzip compression (`true`/`false`) | No | `false` |
| `MDC_DATASOURCE` | `DataSource` | Real-time streaming provider: `IB`, `Alpaca`, `NYSE`, `Synthetic`. `ConfigEnvironmentOverride.ParseDataSource` accepts **any** defined `DataSourceKind`, rejecting only undefined values, so a backfill-only kind such as `Yahoo` is *not* refused here — it is accepted and then fails later, when `CollectorModeRunner` asks `ProviderRegistry` for a streaming client that `ProviderFeatureRegistration.Registry.cs` never registered. `Polygon` parses and registers a streaming factory, but that factory constructs `PolygonMarketDataClient` without passing `PolygonOptions`, so it always runs with an empty API key; no environment variable reaches it. | No | `Synthetic` |
| `MDC_SYMBOLS` | `Symbols` | Comma-separated symbols to subscribe, replacing the configured list (`SPY,QQQ`). Values are uppercased because `SymbolConfigValidator` matches `^[A-Z0-9\-\.\/]+$`. The new entries inherit `SubscribeTrades`, `SubscribeDepth`, and `DepthLevels` from the first configured symbol, so this changes *which* symbols are collected, not *how* — a config that disabled depth is not silently re-enabled. With nothing configured, trades are on and **depth is off**, because the environment cannot know whether the selected provider advertises `Level2Book`. Contract identity is never inherited: symbols needing per-symbol fields (options, preferreds with a `LocalSymbol`) must be configured in JSON instead. Unset **or empty** leaves the configured list alone — `ApplyOverrides` treats an empty value as absent for every variable. A non-empty value that yields no symbols (`" , , "`) fails startup rather than silently subscribing to nothing. | No | config file |

Installed releases do not require users to set `MDC_DATA_ROOT`: the lifecycle supervisor injects the
resolved manifest data root, defaulting to `%LOCALAPPDATA%\Meridian\Data`.

## Lifecycle Supervisor and Release Packaging

These variables support development or release machinery. They are not end-user setup steps.

| Variable | Consumer | Description | Default |
|----------|----------|-------------|---------|
| `MDC_POSTGRES_PAYLOAD_ROOT` | Consumer setup build | Root containing runtime-specific `win-x64` and `win-arm64` PostgreSQL payloads used to build the signed installer. | Required packaging input unless `-PostgreSqlPayloadRoot` is supplied. |
| `MDC_POSTGRES_HOME` | Lifecycle supervisor development fallback | PostgreSQL installation root used only when neither the manifest nor bundled `database\bin` supplies binaries. | None; production installers bundle PostgreSQL. |
| `MDC_LIFECYCLE_PIPE` | Host bridge | Supervisor-injected current-user pipe name described above. | Derived from the canonical installation path. |
| `MDC_SHUTDOWN_TOKEN` | Host bridge | Supervisor-injected guarded HTTP fallback capability described above. | Generated per installation and DPAPI-protected. |

Dedicated database mode also injects local connection strings into the host process. Treat them as
runtime-owned values; do not persist the generated value into checked-in configuration. External
database mode instead reads the manifest-named connection-string environment variable and remains
strictly non-owning.

## Alpaca Provider

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_ALPACA_KEY_ID` | `Alpaca:KeyId` | Alpaca API key ID | When using Alpaca | — |
| `MDC_ALPACA_SECRET_KEY` | `Alpaca:SecretKey` | Alpaca API secret key | When using Alpaca | — |
| `MDC_ALPACA_FEED` | `Alpaca:Feed` | Data feed: `iex` (free), `sip` (paid) | No | `iex` |
| `MDC_ALPACA_OPTIONS_FEED` | `Alpaca:OptionsFeed` | Exact options observation feed: `indicative` or `opra`; never substitutes a feed after entitlement refusal. | No | Explicit `indicative` |
| `MDC_ALPACA_OPTIONS_UNDERLYING_FEED` | `Alpaca:OptionsUnderlyingFeed` | Independent underlying stock trade feed for options: `iex`, `sip`, or `delayed_sip`. | No | `iex` |
| `MDC_ALPACA_SANDBOX` | `Alpaca:UseSandbox` | Select the sandbox endpoint for the configured Alpaca market-data client. Trading credentials use the separate environment selector below. | No | `false` |
| `ALPACA_TRADING_ENVIRONMENT` | Alpaca trading credential resolver / credential-store environment fallback | Select `paper` or `live` for environment-backed Trading API credentials. It selects the Trading API host for orders and for asset search and option contract discovery. A stored credential record carries its own environment. When unset, orders default to `paper`; the reference lookups go to paper for a paper key ID (`PK…`) and otherwise stay on the live host. This does not set `Alpaca:UseSandbox` for market-data configuration. | No | `paper` |
| `MDC_ALPACA_QUOTES` | `Alpaca:SubscribeQuotes` | Subscribe to quote data | No | `false` |
| `ALPACA_KEY_ID` | `Alpaca:KeyId` | Bare alias that **takes precedence over** `MDC_ALPACA_KEY_ID`: `ApplyOverrides` applies it later, and the backfill path reads it directly via `ProviderCredentialResolver` ahead of any configured value. Set this one, or unset it, if both exist. | — | — |
| `ALPACA_SECRET_KEY` | `Alpaca:SecretKey` | Bare alias that **takes precedence over** `MDC_ALPACA_SECRET_KEY`, for the same reason. | — | — |
| `ALPACA__KEYID` | `Alpaca:KeyId` | .NET config binding format | — | — |
| `ALPACA__SECRETKEY` | `Alpaca:SecretKey` | .NET config binding format | — | — |

`ALPACA_PAPER`, `Paper`, and `DataFeed` are not the configuration names for these controls.
Use `ALPACA_TRADING_ENVIRONMENT`, `Alpaca:UseSandbox`, and `Alpaca:Feed` respectively.
For an executable setup and verification sequence, see [Alpaca onboarding](../operators/provider-onboarding-alpaca.md).
Credential-store environment fallback is enabled by default only for Development/Test outside
packaged/customer builds; a stored or scoped credential record is not overwritten by these variables.

## Polygon Provider

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `POLYGON_API_KEY` | `Backfill:Providers:Polygon:ApiKey` | Polygon.io API key | When using Polygon | — |
| `POLYGON__APIKEY` | `Polygon:ApiKey` | .NET config binding format | — | — |

## Robinhood Execution Gateway

Robinhood has no order stream, so the execution gateway re-reads each working order on an interval
and reports a change in status or filled quantity. The interval is the worst-case delay between an
execution and its report.

| Variable | Description | Required | Default |
|----------|-------------|----------|---------|
| `ROBINHOOD_ACCESS_TOKEN` | Personal access token for the unofficial trading API. The gateway cannot connect without it. | When routing to Robinhood | — |
| `ROBINHOOD_ORDER_POLL_ENABLED` | `false` turns the working-order poll off. Later fills of resting orders are then not observed. | No | `true` |
| `ROBINHOOD_ORDER_POLL_INTERVAL_SECONDS` | Seconds between poll cycles, above 0 and at most 3600. After throttling or a failed read the delay doubles up to one minute. | No | `2` |
| `ROBINHOOD_ORDER_POLL_MAX_ORDERS_PER_CYCLE` | Most working orders read in one cycle; the least recently read go first. | No | `50` |
| `ROBINHOOD_ORDER_POLL_STALE_AFTER_SECONDS` | How long the gateway may go without a completed poll cycle before it refuses new orders and replacements. It cannot be shorter than the interval. Cancellations are never refused. | No | `30` |

An invalid value stops the gateway from being created; it is not replaced with the default.

While the poll is on, the gateway refuses a new order or a replacement when it cannot observe
executions: no cycle has completed within the staleness window, or Robinhood rejected the access
token. A rejected token blocks at once and stays blocked until a later read succeeds. With the
poll off, orders are not refused for lack of observation.

After a restart, a retained order is looked up by the broker order identities the order manager
kept with it, because Robinhood does not link a replacement to the order it replaced. An order
whose acknowledgement was never retained is looked up by its client reference instead. A lookup
whose evidence does not match the retained instrument, side and quantity stays unresolved, and
synchronization remains blocked for a retained terminal order that cannot be verified.

The gateway reports the connected account as its order-recovery scope (`live:<account number>`).
A retained order-recovery file written before the gateway reported a scope, and still holding
orders, is refused at startup, not adopted: reconcile those orders with the broker and remove
the file before restarting.

## Interactive Brokers

IB *credentials* are managed via TWS/Gateway, not environment variables. The *connection* settings
are environment-configurable:

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_IB_HOST` | `IB:Host` | TWS/Gateway host | No | `127.0.0.1` |
| `MDC_IB_PORT` | `IB:Port` | TWS/Gateway socket port | No | `7497` (paper-safe) |
| `MDC_IB_CLIENT_ID` | `IB:ClientId` | API client id; must be unique per concurrent connection | No | `1` |
| `MDC_IB_PAPER` | `IB:UsePaperTrading` | Use the paper-trading account (`true`/`false`) | No | `true` |
| `MDC_IB_SUBSCRIBE_DEPTH` | `IB:SubscribeDepth` | Request Level 2 market depth (`true`/`false`) | No | `true` |
| `MDC_IB_DEPTH_LEVELS` | `IB:DepthLevels` | Depth levels to request | No | `10` |
| `MDC_IB_TICK_BY_TICK` | `IB:TickByTick` | Use tick-by-tick streams (`true`/`false`) | No | `true` |

### IB Client Portal

The Client Portal HTTP surface is separate from the TWS/Gateway socket used for market data,
historical data, and order routing.

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_IB_CLIENT_PORTAL_ENABLED` | `IBClientPortal:Enabled` | Enable the Client Portal gateway path (`true`/`false`) | No | `false` |
| `MDC_IB_CLIENT_PORTAL_BASE_URL` | `IBClientPortal:BaseUrl` | Client Portal gateway base URL | No | `https://localhost:5000` |
| `MDC_IB_CLIENT_PORTAL_ALLOW_SELF_SIGNED` | `IBClientPortal:AllowSelfSignedCertificates` | Accept the gateway's self-signed certificate (`true`/`false`). Only ever honoured for loopback hosts — a non-loopback gateway must present a valid certificate regardless of this setting. | No | `true` |

## Historical Data Provider API Keys

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `TIINGO_API_TOKEN` | `Backfill:Providers:Tiingo:ApiToken` | Tiingo API token | When using Tiingo | — |
| `TIINGO__TOKEN` | — | .NET config binding alias | — | — |
| `FINNHUB_API_KEY` | `Backfill:Providers:Finnhub:ApiKey` | Finnhub API key | When using Finnhub | — |
| `FINNHUB__TOKEN` | — | .NET config binding alias | — | — |
| `ALPHA_VANTAGE_API_KEY` | `Backfill:Providers:AlphaVantage:ApiKey` | Alpha Vantage API key | When using Alpha Vantage | — |
| `ALPHAVANTAGE__APIKEY` | — | .NET config binding alias | — | — |
| `NYSE__APIKEY` | `NYSE:ApiKey` | NYSE market data API key | When using NYSE | — |
| `NASDAQ_DATA_LINK_API_KEY` | `Backfill:Providers:Nasdaq:ApiKey` | Nasdaq Data Link API key (optional; raises rate limits) | When using Nasdaq Data Link | — |
| `NASDAQ__APIKEY` | — | .NET config binding alias for the Nasdaq Data Link key | — | — |

`NASDAQ_API_KEY` is accepted only by the Nasdaq Data Link symbol-search and corporate-action
adapters. The historical backfill adapter reads `NASDAQ_DATA_LINK_API_KEY` or `NASDAQ__APIKEY`, so
set one of those for backfill.

## Database Persistence

**An ordinary host launch fails at startup when governance persistence is missing.** It requires
both fund-accounts and fund-structure connection strings, either individually or through
`MERIDIAN_DATABASE_URL`, unless the explicit local/development profile below is selected.
The environment resolves from `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, and defaults
to `Production`; the local opt-in is rejected in Production.

| Launch configuration | Startup and durability |
| --- | --- |
| No governance connections and no local opt-in | Startup stops with a diagnostic naming the missing connection variables. |
| Non-production environment and `MERIDIAN_USE_INMEMORY_GOVERNANCE=true` | Allows local governance services. Without their domain connections, fund accounts, fund structure, and scoped access assignments use files under the data root's `governance/` directory despite the variable name. This does not make all other stores durable. |
| `--seed-demo` or `--demo` | Selects the local profile automatically. Seeded casework and desk records use the dedicated demo root; see [demo storage](../start/README.md#see-it-working-one-command-demo). |
| `MERIDIAN_DATABASE_URL`, or individual domain connections | Configured domains use PostgreSQL. Setting only governance connections satisfies that startup gate but does not configure the remaining domains. |

Local file-backed records survive restart while their data root is retained. Money-path services
such as posted ledger storage still require PostgreSQL for durable operation; do not infer their
durability from a working demo or from the governance files. Hosts report the configured database
posture through `PERSISTENCE: NONE`/`PARTIAL` startup warnings, the `postgresql` readiness check,
and the workstation banner. Follow [Start](../start/README.md#persistence-and-simulation-defaults)
for launch procedures and [Failover and Recovery](../operators/failover-and-recovery.md) for backups.

| Variable | Description | Required | Default |
|----------|-------------|----------|---------|
| `MERIDIAN_DATABASE_URL` | Unified PostgreSQL connection for **all** store domains. Accepts `postgres://user:pass@host:port/db` URLs or Npgsql keyword form. Propagated at startup into every unset `MERIDIAN_*_CONNECTION_STRING`. | Required unless using individual connections or the explicit local profile | Unset; no automatic database connection |
| `MERIDIAN_USE_INMEMORY_GOVERNANCE` | Permits file-backed governance fallback when the corresponding PostgreSQL connections are absent. Without it, missing fund-accounts or fund-structure connections fail startup with a diagnostic naming the variables (`StorageFeatureRegistration.EnsureGovernancePersistenceProfile`). Rejected when the environment resolves to Production. Local and development scenarios only; `--seed-demo` and `--demo` set it for you. | No | unset (persistence required) |
| `MERIDIAN_LEDGER_CONNECTION_STRING` | Ledger journal store (per-domain override; wins over `MERIDIAN_DATABASE_URL`). | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` | Security Master store (also inherited by Direct Lending unless its dedicated variable is set). | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_SECURITY_MASTER_IDENTIFIER_HISTORY_WRITERS_STOPPED` | One-time migration-062 upgrade attestation that every Security Master writer has stopped; the runner also checks source-table write locks. | For a pending 062 upgrade | `false` |
| `MERIDIAN_SECURITY_MASTER_IDENTIFIER_HISTORY_LEGACY_WRITERS_RETIRED` | One-time migration-062 upgrade attestation that no pre-062 binary can resume writing. See the [apply procedure](../operators/security-master-governed-edit-rollout.md#identifier-history-migration-062). | For a pending 062 upgrade | `false` |
| `MERIDIAN_FUND_ACCOUNTS_CONNECTION_STRING` | Fund accounts governance store. | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_FUND_STRUCTURE_CONNECTION_STRING` | Fund structure governance store. | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_ASSET_OPERATIONS_CONNECTION_STRING` | Asset operations projection store. | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_BANKING_CONNECTION_STRING` | Banking store. | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_MONEY_MARKET_CONNECTION_STRING` | Money market fund store. | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_SCOPED_ACCESS_CONNECTION_STRING` | Scoped access assignment store. | No | inherits `MERIDIAN_DATABASE_URL` |
| `MERIDIAN_REPORTING_CONNECTION_STRING` | Reporting stores. | No | inherits the ledger connection |
| `MERIDIAN_DIRECT_LENDING_CONNECTION_STRING` | Direct lending store (dedicated/test databases only). | No | inherits the Security Master connection |

## Storage Configuration

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_STORAGE_NAMING` | `Storage:NamingConvention` | File naming: `BySymbol`, `ByDate`, `ByType`, `Flat` | No | `BySymbol` |
| `MDC_STORAGE_PARTITION` | `Storage:DatePartition` | Partitioning: `None`, `Daily`, `Hourly`, `Monthly` | No | `Daily` |
| `MDC_STORAGE_RETENTION_DAYS` | `Storage:RetentionDays` | Market-data JSONL age limit; files under a preservation hold or a retained dependent are kept. See [Market-Data Retention](../operators/market-data-retention.md) | No | — (the writer deletes nothing by age; a `RetentionEnforcement` maintenance run uses 365 days) |
| `MDC_STORAGE_MAX_MB` | `Storage:MaxTotalMegabytes` | Market-data JSONL capacity in MB; the writer deletes the oldest eligible files and can stay over budget | No | — (no limit) |

## Backfill Configuration

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_BACKFILL_ENABLED` | `Backfill:Enabled` | Enable historical backfill | No | `false` |
| `MDC_BACKFILL_PROVIDER` | `Backfill:Provider` | Backfill provider to use | No | `composite` |
| `MDC_BACKFILL_SYMBOLS` | `Backfill:Symbols` | Comma-separated symbol list | No | — |
| `MDC_BACKFILL_FROM` | `Backfill:From` | Backfill start date (YYYY-MM-DD) | No | — |
| `MDC_BACKFILL_TO` | `Backfill:To` | Backfill end date (YYYY-MM-DD) | No | — |

## Appsettings Schema Mapping (Quick Index)

Use this together with:

- [`config/appsettings.sample.json`](../../config/appsettings.sample.json)
- [`config/appsettings.schema.json`](../../config/appsettings.schema.json)

| Schema section (`appsettings`) | Common `MDC_*` environment overrides | Notes |
|---|---|---|
| `DataRoot`, `Compress`, `DataSource` | `MDC_DATA_ROOT`, `MDC_COMPRESS`, `MDC_DATASOURCE` | Core runtime mode and storage root. |
| `Backfill:*` | `MDC_BACKFILL_ENABLED`, `MDC_BACKFILL_PROVIDER`, `MDC_BACKFILL_SYMBOLS`, `MDC_BACKFILL_FROM`, `MDC_BACKFILL_TO` | Backfill execution posture and scope. |
| `Storage:*` | `MDC_STORAGE_NAMING`, `MDC_STORAGE_PARTITION`, `MDC_STORAGE_RETENTION_DAYS`, `MDC_STORAGE_MAX_MB` | Retention and file-layout controls. |
| `Alpaca:*` | `MDC_ALPACA_*` | Alpaca feed + credential override path. |

## Precedence Order

Configuration values are resolved in this order (last wins):

1. **Default values** — hardcoded in C# record definitions
2. **`appsettings.json`** — file-based configuration
3. **`appsettings.{MDC_ENVIRONMENT}.json`** — environment overlay file, when `MDC_ENVIRONMENT`
   (or `DOTNET_ENVIRONMENT`) names one that exists next to the base file
4. **Environment variables** — recognized `MDC_*` overrides
5. **CLI flags** — command-line arguments (highest priority)

This order applies to the `AppConfig` settings that `ConfigurationPipeline` resolves (the
settings listed above and reported by `/api/config/effective`).

Sections the desktop API host reads directly through ASP.NET configuration binding — for example
`ApiHost`, `Execution:Brokerage`, the paper-trading gateway and cost options, `RegTMargin`, and
`QuantLab:Enabled` — follow the same order: ASP.NET defaults and `appsettings*.json`, then the
Meridian config file, then `Section__Key` environment variables, then `--Section:Key` arguments.
These sections read the file once at startup, so restart the host after editing it. At startup the
host logs a warning naming (never valuing) each file key that an environment variable or argument
replaces.

> Before this ordering was fixed, the file came last for these sections and silently won over
> environment variables and arguments. If a deployment set such a variable and relied on the file
> value, the variable now applies; check the startup warning after upgrading.

## Security Best Practices

- **Never** commit API keys to `appsettings.json`; use Meridian's provider credential vault for saved provider secrets.
- Use environment provider credentials only for Development/Test or explicit migration with `MDC_PROVIDER_ALLOW_ENV_FALLBACK=true`.
- Store operator passwords only as supported password hashes in `MDC_USERS`, `MDC_PASSWORD_HASH`, or the governed account store.
- Use a `.env` file only for local development (add to `.gitignore`).
- In production, use your platform's secret management (Docker secrets, Kubernetes secrets, etc.) to supply bootstrap hashes and vault/root settings.
- The system warns at startup if credentials are detected in the config file

## Viewing Effective Configuration

The `/api/config/effective` endpoint returns settings in `entries`. Each entry has a `key`,
`value`, `source` annotation (`default`, `config`, `overlay:FILE_NAME`, or `env:VAR_NAME`), and
activation `impact` (`Live`, `ReconnectProvider`, or `RestartHost`). The `value` is the one the host
resolves: the saved file merged with its environment overlay file (named in `overlayFile`), with
recognized `MDC_*` overrides applied. When an overlay file or environment variable changed a
non-sensitive setting, `overriddenValue` holds the value it replaced; for example, with
`MDC_ALPACA_FEED=sip` and `iex` in the file, `alpaca.feed` reports `value: "sip"`,
`source: "env:MDC_ALPACA_FEED"`, and `overriddenValue: "iex"`. Credential resolution and
self-healing fixes are not reflected; startup diagnostics report those. The response also lists active
`environmentOverrides` by variable name, config path, and sensitivity; it never echoes their values.
In the browser workstation, **Settings → Diagnostics → Advanced → Effective configuration** shows the
same entries as a searchable table, and each pending setting in the saved-changes banner links to its
row. The WPF desktop shows the same table under **Settings → Effective Configuration**; both clients
read the shared `EffectiveConfigurationResponseDto` contract and apply the same source labels. The endpoint requires `ViewConfig` or `ModifyConfig`; use the
[authenticated preflight procedure](../operators/preflight-checklist.md#authenticated-evidence-collection)
for session or API-key examples.

The response is a projection of declared configuration fields, not the saved document:

- Credentials and other sensitive fields show `[set]` or `[empty]` instead of their values.
- Free-form text fields also show `[set]` or `[empty]`, because notes, URLs, or descriptions can
  contain secrets. A small set of core fields (data source, data root, Alpaca feed, storage naming
  and partitioning, backfill provider) shows known values and masks anything unrecognized.
- Dictionaries and the symbol list report only a `.count`; arrays longer than 25 items do the same.
- Undeclared (extension) sections in `appsettings.json` are left out of the response.
- A malformed saved configuration or overlay file, or a recognized environment variable carrying a
  value the host would refuse at startup, returns HTTP `503` instead of partial data.

For a source checkout, display the CLI configuration summary from the repository root:

```powershell
dotnet run --project src/Meridian/Meridian.csproj -- --show-config
```
