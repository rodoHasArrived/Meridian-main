---
title: Environment Variable Reference
status: active
owner: core-team
reviewed: 2026-12-30
audience: developers-and-operators
---

# Environment Variable Reference

The variables below configure supported runtime settings and override the corresponding
`appsettings.json` values. Complex settings without a listed override still require configuration
files or their owning setup surface.

This page names every `MERIDIAN_*` and `MDC_*` variable that `src/` reads by its literal name.
`build/scripts/docs/check-config-reference-coverage.py` fails when one is missing or when a listed
name no longer exists. Four kinds of name are not listed one by one:

- declarative connector secrets, whose names are built from the connector
  (`MERIDIAN_CONNECTOR_SECRET__*`; see [Declarative connectors](../development/declarative-connectors.md));
- REST integration secrets, with the origin each may be sent to (`..._ORIGIN`) and the one tenant that
  may use it (`..._TENANT`), both required (`MERIDIAN_INTEGRATION_SECRET__*`; see
  [Signing in to a custom REST source](../operators/provider-credentials.md#signing-in-to-a-custom-rest-source));
- alternative spellings of provider credentials, summarized under
  [Historical Data Provider API Keys](#historical-data-provider-api-keys);
- `Section__Key` overrides of host configuration sections, listed in
  [Host-bound sections](appsettings-schema.md#host-bound-sections).

## Where a Setting Is Read From

The host reads settings in four ways. A value in the wrong place is ignored without an error, so
check which path a setting uses before you set it.

```mermaid
flowchart LR
    FILE["Meridian config file<br/>appsettings.json"]
    MDC["MDC_* variables"]
    SEC["Section__Key variables<br/>--Section:Key arguments"]
    MER["MERIDIAN_* variables"]
    FILE --> APP["Application settings<br/>data root, provider, storage, backfill"]
    MDC --> APP
    FILE --> BIND["Host-bound sections<br/>Execution, PaperTrading, Reconciliation"]
    SEC --> BIND
    MER --> COMP["Service composition<br/>databases, schemas, ledger, lending"]
    MER --> HOST["API host deployment<br/>and installation identity"]
    FILE --> HOST
```

| Path | Set it with | Does the config file work? |
| --- | --- | --- |
| Application settings | The config file or its listed `MDC_*` variable | Yes. The variable wins |
| Host-bound sections | The config file, `Section__Key` or `--Section:Key` | Yes. The variable and argument win |
| API host deployment | `ApiHost:*` in the file, or the listed `MERIDIAN_*` variable | Yes. The file value wins |
| Service composition | The process environment only | **No.** `MERIDIAN_DATABASE_URL` and the other database, ledger, lending and reporting variables are ignored in the config file |

The last row describes the shipped host (`src/Meridian/UiServer.cs`), which composes its services
without passing its own configuration, so `CompositionConfiguration` reads the environment.
Boolean and integer values there are parsed strictly: `true` and `false` in any case, or a plain
whole number. Anything else, such as `1` or `yes` for a boolean, silently keeps the default.

Any other `MDC_` variable is passed through a generic fallback in `ConfigEnvironmentOverride`:
the name after `MDC_` is split on `_` and each segment is title-cased to form a config path
(`MDC_SYNTHETIC_ENABLED` → `Synthetic:Enabled`). The value is applied only when that path names a
setting the override code already handles; otherwise it is ignored, with at most a debug log
entry. Because each segment is title-cased, multi-word keys (`DataRoot`, `IB`, `RetentionDays`)
cannot be reached this way, so in practice the fallback adds no setting beyond the names listed
below. It does not reach any other `appsettings.json` section; use the listed names.

## Naming Convention

- Use the exact listed names: both `MDC_` and `MERIDIAN_` prefixes are active runtime contracts.
- Legacy variables (without prefix) are also supported for backwards compatibility
- **Canonical does not mean higher precedence.** Where both spellings exist, the bare one wins:
  `ConfigEnvironmentOverride` applies the legacy aliases after the `MDC_` entries. Set one
  spelling per setting rather than relying on which takes effect.
- Use double underscore (`__`) for .NET configuration binding: `ALPACA__KEYID` maps to `Alpaca:KeyId`

## High-Risk Runtime and Security Controls (`MDC_*` and `MERIDIAN_*`)

These variables control auth, mutation safety, runtime mode, and diagnostics behavior. Treat them as operator-only controls.

| Variable | Config Path | Description | Risk if misconfigured |
|----------|-------------|-------------|-----------------------|
| `MERIDIAN_TENANT_SCOPE_ENFORCEMENT` | `TenantScopeEnforcement` | Startup-only override: `fail-closed` is the default. `deployment-boundary` explicitly preserves single-company access for a controlled migration window. Invalid values refuse startup. See the [cutover runbook](../operators/fund-structure-tenant-backfill.md). | Compatibility mode does not provide tenant isolation. Strict startup blocks on unattributed retained data or quarantine instead of silently hiding records. |
| `MERIDIAN_INSTALLATION_ENVIRONMENT` | `Meridian:Installation:Environment` | Declares this installation's environment classification (`production`, `research`, `demonstration`, `development`, `rehearsal`, `disaster-recovery`) reported at `/api/workstation/host-identity`. The configuration value wins when both are set; unset or unrecognised values report `unclassified`. Never copied with a data root. See [ADR-037](../adr/037-local-first-personal-workspace-authority.md). | An unset value leaves clients unable to tell production from a rehearsal or research copy; a copied data root is still re-identified but carries no classification. |
| `MDC_API_KEY` | Runtime auth middleware | Enables API-key enforcement for `/api/*` routes. | Leaving unset in shared/non-local environments can expose mutation endpoints. |
| `MDC_API_KEY_ROLE` | Runtime auth middleware | Role a validated API key carries. `ReadOnly` (explicit or defaulted), `Analysis`, and `Executive` hold no `Manage`, `Modify`, `Execute`, or `Admin` permission, so all three are limited to `GET`, `HEAD`, and `OPTIONS`, plus routes declaring `ExportData` and the few `POST` routes carrying an explicit non-mutating declaration (each still enforces its own permission). See the method cap in `docs/reference/api-reference.md`. | Naming a broad role turns a single shared key into that role's full reach; an unknown value fails requests closed. |
| `MDC_AUTH_MODE` | Runtime auth middleware | `optional`, `required`, or `auto`; any other value stops startup. Unset or `auto`: `required` for packaged/customer builds and outside Development/Test, `optional` in Development/Test. The lifecycle supervisor starts the host with `required`; the seeded demo sets `optional` when unset. | Incorrect mode can disable expected permission checks. |
| `MERIDIAN_DEMO` | Demo serve mode | Set to `true` by `--seed-demo` and `--demo` so the host pins `Seeded` provenance and the seeded tenant. Not intended to be set by hand. Any truthy value (`DemoWorkspaceLayout.IsDemoModeRequested`) also routes **every** launch, whatever its arguments (including command flags such as `--show-config`), into the demo verb before command dispatch (`Program.Main` → `DemoWorkspaceCli`): the host serves the seeded demo root, or exits with code `3` when no demo has been seeded. | Setting it outside the demo makes a host present itself as the demo, and a left-over value silently replaces ordinary launches and CLI commands with the demo (or exit code `3`). |
| `MDC_ANONYMOUS_ROLE` | Runtime auth middleware | Role an unauthenticated caller carries when `MDC_AUTH_MODE=optional`; unset means no authorization, so governed routes refuse anonymous callers. `ReadOnly`, `Analysis`, and `Executive` are additionally limited to `GET`, `HEAD`, and `OPTIONS`, plus routes declaring `ExportData` and the few `POST` routes carrying an explicit non-mutating declaration, matching the API-key rule. It does not create a login session: session-owned mutations remain unavailable, while an explicitly scoped local/demo operator can use read-only workstation bootstrap routes. Only the seeded demo's operator can also read the inbox, worklists, preferences and the role catalog. | Setting it grants every anonymous caller that role on permission-gated routes — appropriate for a single-operator local deployment, not for a shared host. |
| `MDC_ANONYMOUS_TENANT` | Runtime auth middleware | Tenant and company authority an anonymous caller carries in optional mode. Without it the `/api/workstation/*` group still refuses a non-demo caller; the seeded demo host supplies its own tenant. | Names which stored records the anonymous caller reads and writes; point it at the deployment's own tenant, not a shared one. |
| `MDC_USERS` | Runtime auth bootstrap | JSON array of operator accounts using `passwordHash` values. | Missing hashes leave required auth unconfigured; plaintext `password` values are ignored. |
| `MDC_DEMO_USERS` | Runtime auth bootstrap | Development/Test-only JSON array of demo accounts using `passwordHash` values. | Must not be used as a production credential source. |
| `MDC_USERNAME` | Runtime auth bootstrap | Legacy single-user bootstrap username used with `MDC_PASSWORD_HASH`. | Intended only for bootstrap/local use; prefer governed accounts. |
| `MDC_BOOTSTRAP_TOKEN` | Runtime auth bootstrap | One-time token that authorizes creating the first operator account when no credential exists yet. The lifecycle supervisor generates one and passes it to the host it starts; a from-source launch must set it explicitly, or the login surface has no route to a first credential. | Treat as a credential: anyone holding it can create the initial account. Do not reuse or persist it beyond first-run. |
| `MDC_SESSION_STORE_PATH` | Login session store (`LoginSessionStoreOptions.PathEnvironmentVariable`) | File path for persisted login sessions, used only when the host registers no explicit store path. The desktop API host always registers `<DataRoot>/identity/sessions.json`, which takes precedence; the variable applies to hosts that register `LoginSessionService` without that option (for example the WPF desktop). With neither, sessions are held in process memory only. | A path shared between unrelated installations shares their session tokens; a path outside the protected data root exposes session state. |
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

## API Host Deployment

These variables are read by the desktop API host (`ApiHostOptions.FromConfiguration`) and the
production registration policy (`ProductionServiceRegistrationPolicy`). An `ApiHost:*` value in
configuration wins over the variable where both exist.

| Variable | Config Path | Description | Risk if misconfigured |
|----------|-------------|-------------|-----------------------|
| `MERIDIAN_API_DEPLOYMENT_MODE` | `ApiHost:DeploymentMode` | `LocalWorkstation` (default), `ProductionApi`, `Worker`, or `Migration` (case-insensitive). An unrecognised or numeric value stops startup. `ProductionApi` also makes the production registration policy treat the host as production, even beside `ASPNETCORE_ENVIRONMENT=Development`. | `ProductionApi` makes composition omit or refuse non-production-only services and requires HTTPS when auth is required; leaving the default on a remote host keeps the local-workstation posture. |
| `MERIDIAN_API_URLS` | `ApiHost:Urls` | `;`- or `,`-separated listen URLs, used when `ApiHost:Urls` is empty; falls back to `ASPNETCORE_URLS`, then `http://localhost:<port>`. Outside Development/Test, with auth required, startup is refused unless a URL is HTTPS, the host is a `LocalWorkstation` bound only to loopback HTTP, or the reverse-proxy override below is set. | A non-loopback HTTP binding exposes credentials in transit. |
| `MERIDIAN_WORKSTATION_ALLOWED_ORIGINS` | `ApiHost:AllowedOrigins` | `;`- or `,`-separated CORS origins for the browser workstation, used when `ApiHost:AllowedOrigins` is empty. | Listing an untrusted origin lets that site call the API from a signed-in browser. |
| `MERIDIAN_ALLOW_INSECURE_REVERSE_PROXY_TRANSPORT` | `ApiHost:AllowInsecureTransportForReverseProxy` | `true` skips the HTTPS-binding startup check, for a host that only listens behind a TLS-terminating reverse proxy. Either the config value or the variable turns it on. | Without a TLS proxy in front, credentials travel in plain HTTP. |
| `MERIDIAN_MODE` | — | `Production` or `Live` makes the production registration policy treat the host as production. | Same effect as a production environment name; see below. |
| `MERIDIAN_ENVIRONMENT`, `MERIDIAN_DEPLOYMENT_ENVIRONMENT` | — | Environment names the production registration policy reads after `ASPNETCORE_ENVIRONMENT` and `DOTNET_ENVIRONMENT`; the first one set decides, and `Production` selects production posture. They do not select an `appsettings.{Environment}.json` overlay (see `MDC_ENVIRONMENT`). | A production value makes composition omit or refuse services marked non-production-only and requires explicit provider credential ownership. |

## Core Configuration

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MDC_DATA_ROOT` | `DataRoot` | Root directory for data storage | No | `data` |
| `MDC_COMPRESS` | `Compress` | Enable gzip compression (`true`/`false`) | No | `false` |
| `MDC_DATASOURCE` | `DataSource` | Streaming choices include `IB`, `Alpaca`, `Polygon`, `NYSE` and `Synthetic`. `ConfigEnvironmentOverride.ParseDataSource` accepts any defined `DataSourceKind`. A backfill-only kind such as `Yahoo` fails later when the collector requests a streaming client. See [Polygon Provider](#polygon-provider) for the stock feed's credential settings. | No | `Synthetic` |
| `MDC_SYMBOLS` | `Symbols` | Comma-separated symbols to subscribe, replacing the configured list (`SPY,QQQ`). Values are uppercased because `SymbolConfigValidator` matches `^[A-Z0-9\-\.\/]+$`. The new entries inherit `SubscribeTrades`, `SubscribeDepth`, and `DepthLevels` from the first configured symbol, so this changes *which* symbols are collected, not *how* — a config that disabled depth is not silently re-enabled. With nothing configured, trades are on and **depth is off**, because the environment cannot know whether the selected provider advertises `Level2Book`. Contract identity is never inherited: symbols needing per-symbol fields (options, preferreds with a `LocalSymbol`) must be configured in JSON instead. Unset **or empty** leaves the configured list alone — `ApplyOverrides` treats an empty value as absent for every variable. A non-empty value that yields no symbols (`" , , "`) fails startup rather than silently subscribing to nothing. | No | config file |
| `MDC_CONFIG_PATH` | — | Configuration file path, used when `--config` is not given (`SharedStartupHelpers.ResolveConfigPath`: `--config` > `MDC_CONFIG_PATH` > default `appsettings.json` lookup). | No | default lookup |
| `MDC_ENVIRONMENT` | — | Environment name that selects the `appsettings.{Environment}.json` overlay next to the base file; falls back to `DOTNET_ENVIRONMENT`. See [Precedence Order](#precedence-order). | No | unset (no overlay) |
| `MDC_CONFIG_STRICTNESS` | — | Self-healing strictness for the configuration pipeline. `production`, `prod`, or `strict` applies only cosmetic auto-fixes and stops startup on fixes that would change behaviour; any other value, or unset, applies all fixes and logs the significant ones as warnings. | No | Development behaviour |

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
| `MDC_ALPACA_KEY_ID` | `Alpaca:KeyId` | Host fallback for the market-data key ID | No | — |
| `MDC_ALPACA_SECRET_KEY` | `Alpaca:SecretKey` | Host fallback for the market-data secret | No | — |
| `MDC_ALPACA_FEED` | `Alpaca:Feed` | US stock stream. Select `iex`, `sip`, `delayed_sip` (15 minutes), `boats` or `overnight`. [Check feed access](../development/provider-implementation.md#check-a-stock-stream-without-trading) separately. | No | `iex` |
| `MDC_ALPACA_OPTIONS_FEED` | `Alpaca:OptionsFeed` | Exact options observation feed: `indicative` or `opra`; never substitutes a feed after entitlement refusal. | No | Explicit `indicative` |
| `MDC_ALPACA_OPTIONS_UNDERLYING_FEED` | `Alpaca:OptionsUnderlyingFeed` | Independent underlying stock trade feed for options: `iex`, `sip`, or `delayed_sip`. | No | `iex` |
| `MDC_ALPACA_SANDBOX` | `Alpaca:UseSandbox` | Select the sandbox endpoint for the configured Alpaca market-data client. Trading credentials use the separate environment selector below. | No | `false` |
| `ALPACA_TRADING_ENVIRONMENT` | Alpaca trading credential resolver / credential-store environment fallback | Select `paper` or `live` for environment-backed Trading API credentials. It selects the Trading API host for orders and for asset search and option contract discovery. A stored credential record carries its own environment. When unset, orders default to `paper`; the reference lookups go to paper for a paper key ID (`PK…`) and otherwise stay on the live host. This does not set `Alpaca:UseSandbox` for market-data configuration. | No | `paper` |
| `MDC_ALPACA_QUOTES` | `Alpaca:SubscribeQuotes` | Subscribe to quote data | No | `false` |
| `ALPACA_KEY_ID` | `Alpaca:KeyId` | Preferred key ID | For the read-only stream check | — |
| `ALPACA_SECRET_KEY` | `Alpaca:SecretKey` | Preferred secret key | For the read-only stream check | — |
| `APCA_API_KEY_ID` | `Alpaca:KeyId` | Alternate key ID | No | — |
| `APCA_API_SECRET_KEY` | `Alpaca:SecretKey` | Alternate secret key | No | — |
| `ALPACA__KEYID` | `Alpaca:KeyId` | .NET config binding format | — | — |
| `ALPACA__SECRETKEY` | `Alpaca:SecretKey` | .NET config binding format | — | — |

For stock setup, supply one complete pair. Setup looks up each field in this order
and uses the first nonblank value.

1. `ALPACA_KEY_ID` and `ALPACA_SECRET_KEY`
2. `APCA_API_KEY_ID` and `APCA_API_SECRET_KEY`
3. `ALPACA__KEYID` and `ALPACA__SECRETKEY`
4. `MDC_ALPACA_KEY_ID` and `MDC_ALPACA_SECRET_KEY`

Clear unused aliases to avoid combining values from different pairs. The
[read-only streaming check](../development/provider-implementation.md#check-a-stock-stream-without-trading)
reads only the first pair.

For `MDC_ALPACA_SANDBOX` and `MDC_ALPACA_QUOTES`, use `true`, `yes` or `1` to enable the
setting and `false`, `no` or `0` to disable it. Letter case is ignored. An unrecognized
value stops setup or startup. Correct the setting and restart the collector before changing
the feed or channels. Startup and setup trim the stock feed name and use lowercase.
The wizard refuses selections that conflict with `MDC_ALPACA_FEED`, `MDC_ALPACA_SANDBOX`
or `MDC_ALPACA_QUOTES`. Clear the override or choose the same value. The legacy
`ALPACA_FEED` and `ALPACA_SANDBOX` variables supply setup defaults only when the
corresponding `MDC_` override is absent.

For Alpaca and Polygon, interactive review also stops if `MDC_DATASOURCE`,
`MDC_SYNTHETIC_MODE` or `MDC_SYMBOLS` would change the selected provider or symbols.
Resolve the conflicting setting before saving.

Set the complete Alpaca key pair or clear both keys before manual entry. A partial
environment pair would replace one part of the saved pair at startup. The interactive
wizard masks manual keys on a terminal and redacts the review copy.
An interrupted input stream cannot confirm a save or authorize an alternate file.
Development files can contain manually entered keys in plain text. The interactive
Alpaca and Polygon wizard restricts access when it saves manual keys. The same
restrictions apply to quickstart and preset backups. On Unix these files use
owner read and write permissions. On Windows they retain a protected access list
on replacement or grant access only to the current user. Protect the parent
directory and follow [provider credential operations](../operators/provider-credentials.md).

Interactive setup and generated files from `--auto-config`, `--quickstart` and
`--preset` omit environment-supplied Alpaca and Polygon keys. Generated files
also omit environment tokens for Tiingo, Finnhub, Alpha Vantage, FRED and
Nasdaq Data Link. Keep those variables available to the collector. Existing files and backups may
still contain saved keys. On a fresh setup, detecting keys leaves the default
data source set to `Synthetic`. Use `--wizard` to choose a stream explicitly.

Select the installation with `--config path` or `MDC_CONFIG_PATH`. The command-line
path takes precedence. `--auto-config` and `--quickstart` (including `--setup` and
`--first-run`) back up the selected file and replace it with generated defaults.
On a fresh setup with no explicit selection, they write `config/appsettings.json`
under the working directory. The starter dataset is disabled. Choose a source
before validation. The interactive wizard asks before replacing a file. Declining the overwrite
saves a separate `*.meridian-local-*` file beside the selected configuration.
Keep files containing manual keys out of source control, including custom paths.
Unattended setup requires an explicit path to update a configuration discovered
in a parent directory.

For an existing installation, `--preset daytrader` updates the selected configuration
and preserves unrelated settings. Use `--preset daytrader --output candidate.json`
to generate a separate file from defaults. Both commands back up an existing
destination before replacing it. Review backups for previously saved credentials.
New alternate files for an existing installation omit the first-run paper trading
default. Review execution settings separately before using any alternate file.

Interactive setup and quickstart check for the Alpaca key pair locally. In development,
Polygon's ticker reference request checks access to that endpoint. Neither check
confirms a streaming subscription. General credential validation, including a dry run
with both provider and connectivity checks enabled, can query an Alpaca brokerage
account. Use `--check-config` for offline validation. Add `--config` and the saved
path if you chose an alternate file. Use the stock streaming check for a
market-data-only access test.

`ALPACA_PAPER`, `Paper`, and `DataFeed` are not the configuration names for these controls.
Use `ALPACA_TRADING_ENVIRONMENT`, `Alpaca:UseSandbox`, and `Alpaca:Feed` respectively.
For an executable setup and verification sequence, see [Alpaca onboarding](../operators/provider-onboarding-alpaca.md).
Credential-store environment fallback is enabled by default only for Development/Test outside
packaged/customer builds; a stored or scoped credential record is not overwritten by these variables.

## Polygon Provider

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `POLYGON_API_KEY` | `Backfill:Providers:Polygon:ApiKey` | Polygon.io API key for backfill and the streaming client (`MDC_DATASOURCE=Polygon`) | When using Polygon | — |
| `POLYGON__APIKEY` | `Polygon:ApiKey` | .NET config binding format | — | — |
| `MDC_POLYGON_API_KEY` | `Polygon:ApiKey` | Host fallback for setup, streaming and backfill | No | — |

Stock setup checks `POLYGON_API_KEY`, then `POLYGON__APIKEY`, then `MDC_POLYGON_API_KEY`.
The streaming factory can also resolve a configured `Polygon:ApiKey` or
`Backfill:Providers:Polygon:ApiKey`. The client refuses to connect without a key.
A separately configured backfill credential can take precedence over the host fallback.
The [read-only streaming check](../development/provider-implementation.md#check-a-stock-stream-without-trading)
reads `POLYGON_API_KEY` directly. A grant for delayed data does not establish real-time access.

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
| `MDC_IB_CLIENT_ID` | `IB:ClientId` | Base API client id. Orders use it unchanged; market data, backfill and on-demand reads use the next three ids. Override each role with `IB:ClientIds` in the config file | No | `1` |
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

`NASDAQ_API_KEY` is read directly by the Nasdaq Data Link symbol-search and corporate-action
adapters, and the provider credential catalog also lists it for backfill status. The historical
backfill adapter itself reads `NASDAQ_DATA_LINK_API_KEY` or `NASDAQ__APIKEY` (auto-configuration
copies `NASDAQ_API_KEY` into `Backfill:Providers:Nasdaq:ApiKey` when it generates a config), so
set one of the first two for backfill.

Some adapters, the setup wizard, and auto-configuration also accept alternative credential names:
`APCA_API_KEY_ID` / `APCA_API_SECRET_KEY` (Alpaca), `MDC_POLYGON_API_KEY` and
`MERIDIAN_POLYGON_API_KEY` (Polygon), `MDC_FINNHUB_API_KEY`, `MDC_FRED_API_KEY`,
`MDC_NASDAQ_DATA_LINK_API_KEY` (symbol search only),
`TIINGO_API_KEY`, `TIINGO_TOKEN`, and `MDC_TIINGO_TOKEN` (Tiingo), `TWELVEDATA_API_KEY` and
`MDC_TWELVEDATA_API_KEY`, `MDC_NYSE_API_KEY`, `MDC_NASDAQ_API_KEY` and `QUANDL_API_KEY`
(Nasdaq Data Link), and `ALPHAVANTAGE_API_KEY` and `MDC_ALPHA_VANTAGE_API_KEY`. Each is honoured
only by the components that name it, not uniformly; prefer the names in the tables above.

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
| `MERIDIAN_DATABASE_URL` | Unified PostgreSQL connection. Accepts `postgres://user:pass@host:port/db` URLs or Npgsql keyword form. Propagated at startup (`MeridianDatabaseEnvironment.ApplyUnifiedDatabaseUrl`) into exactly these eight variables when they are unset: ledger, Security Master, fund accounts, fund structure, asset operations, banking, money market, and scoped access (`MERIDIAN_LEDGER_`, `_SECURITY_MASTER_`, `_FUND_ACCOUNTS_`, `_FUND_STRUCTURE_`, `_ASSET_OPERATIONS_`, `_BANKING_`, `_MONEY_MARKET_`, `_SCOPED_ACCESS_CONNECTION_STRING`). Reporting, Direct Lending, and operator triage inherit it indirectly through the ledger or Security Master connection; the reconciliation break queue does not inherit it. | Required unless using individual connections or the explicit local profile | Unset; no automatic database connection |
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
| `MERIDIAN_OPERATOR_TRIAGE_CONNECTION_STRING` | Operator triage store. Without it or a ledger connection, non-production hosts use a file store under the data root and production reports the store as unavailable. | No | inherits the ledger connection |
| `MERIDIAN_RECONCILIATION_CONNECTION_STRING` | Reconciliation break queue. Set, the queue uses PostgreSQL rows that several hosts can work on at once. Unset, it keeps the file store under the workstation data directory, in production too. Deliberately has no fallback: existing file casework is not imported, so switching stores is an explicit operator decision. | No | unset (file store; never inherits `MERIDIAN_DATABASE_URL` or the ledger connection) |

### Schema names

Each PostgreSQL domain keeps its tables in its own schema. Change a schema name only before the first
start against a database: Meridian migrates the named schema and does not move existing tables.

| Variable | Default |
|----------|---------|
| `MERIDIAN_LEDGER_SCHEMA` | `ledger` |
| `MERIDIAN_SECURITY_MASTER_SCHEMA` | `security_master` |
| `MERIDIAN_DIRECT_LENDING_SCHEMA` | the Security Master schema |
| `MERIDIAN_ASSET_OPERATIONS_SCHEMA` | `asset_operations` |
| `MERIDIAN_FUND_ACCOUNTS_SCHEMA` | `fund_accounts` |
| `MERIDIAN_FUND_STRUCTURE_SCHEMA` | `fund_structure` |
| `MERIDIAN_BANKING_SCHEMA` | `banking` |
| `MERIDIAN_MONEY_MARKET_SCHEMA` | `money_market` |
| `MERIDIAN_SCOPED_ACCESS_SCHEMA` | `identity_access` |
| `MERIDIAN_REPORTING_SCHEMA` | `reporting` |
| `MERIDIAN_OPERATOR_TRIAGE_SCHEMA` | `operator_triage` |
| `MERIDIAN_RECONCILIATION_SCHEMA` | `reconciliation_casework` |

The ledger also reads the banking schema name to confirm bank receipts for capital calls, so set
`MERIDIAN_BANKING_SCHEMA` to the same value for every process that shares the database.

## Ledger, Lending and Accounting Controls

These variables change how financial records are validated or posted. Restart the host after a
change. Treat each one as an accounting control: record who approved it and why.

| Variable | Description | Default |
|----------|-------------|---------|
| `MERIDIAN_LEDGER_CHART_ENFORCEMENT` | What happens when a journal line uses an account that neither the book's configured chart nor the standard posting chart knows. `Report` logs a warning and **accepts** the journal. `Enforce` refuses it. `Off` skips the check. An unknown value means `Report`. | `Report` |
| `MERIDIAN_LEDGER_POSTING_AUDIT_CHECK` | How much of the ledger audit chain each posting checks. `NewestLink` checks the newest audit event and relies on full checks, so an older row edited directly in the database is found by the next full check. `WholeLedger` checks everything on every posting, which gets slower as the ledger grows. An unknown value means `NewestLink`. | `NewestLink` |
| `MERIDIAN_LEDGER_AUDIT_CHECK_INTERVAL_HOURS` | The longest time between two full ledger checks, in whole hours. Full checks cannot be turned off: a value below `1` means the default. Period changes always run one as well. | `24` |
| `MERIDIAN_LEDGER_AUDIT_CHECK_NEW_JOURNALS` | How many new journals start a full ledger check before the interval ends. `0` turns this trigger off. | `1000` |
| `MERIDIAN_LEDGER_ENABLE_PERIOD_LOCKING` | Whether the store takes a database row lock on the accounting period while it saves. This is not the open, soft-closed or hard-closed state of a period, and `false` does not reopen anything. With `false`, a hard close is refused. Leave it on. | `true` |
| `MERIDIAN_FUND_SCOPED_WRITE_TENANT_REQUIRED` | `true` refuses a fund-scoped write from a session with no tenant (`403`). It matters only in the `deployment-boundary` compatibility mode, where such a write is otherwise logged and allowed. Under the default `fail-closed` tenant scope it is always enforced. | unset |
| `MERIDIAN_INTERCOMPANY_REFERENCE_AUTHORING_ENABLED` | `true` lets operators attach intercompany agreement references to journals in the browser, when the posting authority is also registered. References that are supplied are validated either way. See [Intercompany agreements](../domain/intercompany-agreements.md). | unset (off) |
| `MERIDIAN_DIRECT_LENDING_REQUIRE_SECURITY_MASTER_REFERENCE` | `true` refuses a new loan, or a terms change, that names no Security Master record. | `false` |
| `MERIDIAN_DIRECT_LENDING_SERVICER_SOURCES` | JSON array of approved collection sources, each bound to a tenant, accounts and loans. Without it no servicer source is authorized. See [Configure the collection source](../operators/reconciliation-operations.md#configure-the-collection-source). | unset (none authorized) |
| `MERIDIAN_DIRECT_LENDING_LEDGER_BOOK_ID`, `MERIDIAN_DIRECT_LENDING_LEDGER_CHART_MAPPING_REVISION`, `MERIDIAN_DIRECT_LENDING_LEDGER_ACCOUNT_PATHS` | The ledger book that loan events post to, the approved chart-mapping revision, and a JSON object from account role to chart path. Set all three or none: a partial set stops startup. | unset (no posting book) |
| `MERIDIAN_REPORTING_REVIEW_POLICIES` | JSON array of report review materiality policies. Write thresholds as decimal **strings**, because a JSON number may be rounded; a number is refused. Unset means no policy applies, never a built-in threshold. | unset |
| `MERIDIAN_ECONOMIC_STUDIES_ENABLED` | `true` turns on the read-only economic comparisons in [Decision studies](decision-studies.md#connected-economic-comparisons). | unset (off) |

### Security Master and lending tuning

Defaults suit a single-node installation. The two snapshot and replay settings for Security Master
must be at least 1.

| Variable | Description | Default |
|----------|-------------|---------|
| `MERIDIAN_SECURITY_MASTER_PRELOAD_CACHE` | Loads the security projection cache at startup. | `true` |
| `MERIDIAN_SECURITY_MASTER_CORPORATE_ACTION_REFRESH` | Queues best-effort corporate-action refreshes after creation or ticker changes. Disabling this leaves scheduled backfill unchanged. | `true` |
| `MERIDIAN_SECURITY_MASTER_PROJECTION_NOTIFICATIONS` | Refreshes this node's cache when another node commits a change. Turn it off only on a single node. | `true` |
| `MERIDIAN_SECURITY_MASTER_SNAPSHOT_INTERVAL` | Versions between snapshots of one security. | `50` |
| `MERIDIAN_SECURITY_MASTER_REPLAY_BATCH_SIZE` | Events read per batch when projections are rebuilt. | `500` |
| `MERIDIAN_SECURITY_MASTER_TERMS_FORMAT_BACKFILL_LEGACY_WRITERS_RETIRED` | One-time statement for upgrade migration 068 that no older writer can resume. Follow the [governed edit rollout](../operators/security-master-governed-edit-rollout.md). | `false` |
| `MERIDIAN_DIRECT_LENDING_SNAPSHOT_INTERVAL` | Versions between snapshots of one loan. | `50` |
| `MERIDIAN_DIRECT_LENDING_REPLAY_BATCH_SIZE` | Events read per batch when loan projections are rebuilt. | `250` |
| `MERIDIAN_DIRECT_LENDING_OUTBOX_BATCH_SIZE` | Servicing events handled per worker pass, held between 1 and 5000. | `50` |
| `MERIDIAN_DIRECT_LENDING_OUTBOX_POLL_SECONDS` | Seconds between worker passes, held between 1 and 3600. | `5` |
| `MERIDIAN_DIRECT_LENDING_EVENT_SCHEMA_VERSION`, `MERIDIAN_DIRECT_LENDING_PROJECTION_ENGINE_VERSION` | Version labels written on new loan events and cash projections. They identify the format; changing one does not convert anything. | `1`, `dl-engine-v1` |

### Report delivery

[Accounting report packs](accounting-report-packs.md) owns the delivery setup. The four relay settings
work as a set: startup stops when only some are present, and both HMAC secrets must be base64 of at
least 256 bits.

| Variable | Description |
|----------|-------------|
| `MERIDIAN_REPORTING_HTTP_RELAY_ENDPOINT`, `MERIDIAN_REPORTING_HTTP_RELAY_BEARER_TOKEN` | Relay address and credential. |
| `MERIDIAN_REPORTING_RELAY_RECEIPT_HMAC_SECRET`, `MERIDIAN_REPORTING_DELIVERY_GRANT_HMAC_SECRET` | Secrets that authenticate delivery receipts and derive access grants. |
| `MERIDIAN_REPORTING_RECIPIENT_DESTINATIONS_JSON` | Exact recipient bindings. Unset means every destination is refused. |
| `MERIDIAN_REPORTING_EXTERNAL_ACCESS_BASE_URI` | Public base address used in recipient links. |
| `MERIDIAN_REPORTING_DELIVERY_WORKER_ID`, `MERIDIAN_REPORTING_DELIVERY_POLL_SECONDS` | Worker identity, and seconds between passes (0.25 to 300; any other value stops startup). |

## Storage Configuration

| Variable | Config Path | Description | Required | Default |
|----------|------------|-------------|----------|---------|
| `MERIDIAN_CHART_PROJECTION_DIRECTORY` | Environment only | Private local directory outside the archive for verified closed-day [chart projections](../engineering/workflow-performance.md). Protect and clean it separately from the data root. | No | unset |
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

## Integrations, Diagnostics and Client Tools

| Variable | Read by | Description | Default |
|----------|---------|-------------|---------|
| `MDC_API_URL` | MCP server | Host the read-only tools call. HTTPS is required for any non-loopback address. | `http://localhost:8080/` |
| `MDC_LEDGER_SESSION_TOKEN`, or `MDC_LEDGER_USERNAME` with `MDC_LEDGER_PASSWORD` | MCP server | Operator session or account for those tools. Treat each as a credential. See the [MCP server guide](../../src/Meridian.Mcp/README.md#accounting-reads). | unset |
| `MDC_MCP_PROFILE` | MCP server | Tools the server offers: `developer` for everything, or `analyst` for the read-only product tools with no repository tools. The `--profile` argument takes precedence. An unknown value stops the server. See [Profiles](../../src/Meridian.Mcp/README.md#profiles). | `developer` |
| `MDC_REPO_ROOT` | MCP server | Repository the guidance and edit tools work on. It must contain `Meridian.sln`. | found from the executable's folder |
| `MERIDIAN_DATA_UPLOAD_ROOT` | Host | Folder that keeps workstation uploads. Uploads can hold account data, so protect it like the data root. | `<local application data>/Meridian/workstation/data-uploads` |
| `MERIDIAN_NAUTILUS_PYTHON` | Host command line | Python interpreter for `--cross-engine-check`; `--nautilus-python` wins. See [External engine interop](../integrations/external-engine-interop.md). | `python3` |
| `LEAN_PATH`, `LEAN_DATA_PATH`, `LEAN_EXPORT_INTERVAL_SECONDS` | Host | Lean installation and data folder. Setting `LEAN_DATA_PATH` turns on automatic export at startup. See [Lean integration](../integrations/lean-integration.md). | unset, unset, `300` |
| `MERIDIAN_KERNEL_DIAGNOSTICS`, `MERIDIAN_KERNEL_DETERMINISM_CHECKS` | Host | Either set to `true` turns on provider-routing repeatability checks in Production. Other environments always run them. | unset |
| `MDC_WPF_SOFTWARE_RENDERING` | Desktop | `1` or `true` draws without the graphics card, for display faults. | unset |
| `MDC_RUNMAT_PATH` | Desktop | Path to the RunMat executable. | searched for |
| `MDC_LIFECYCLE_SUPERVISOR_PATH` | Desktop | Path to the lifecycle supervisor, read from the **user** environment only. | searched for |
| `MERIDIAN_INSTALL_ROOT`, `MDC_LIFECYCLE_REQUEST_ID` | Installed releases | Set by the supervisor and launcher for the processes they start. Not user settings. | set at launch |
| `MERIDIAN_DEV_SESSION` | Browser development | Marks a seeded development host so tooling can recognize it. Ignored unless `MERIDIAN_DEMO` is `true`. | unset |

Plaid variables (`PLAID_*`) are in [Plaid provider operations](../operators/plaid-provider-operations.md).
The read-only Robinhood account connection reads `ROBINHOOD_BROKERAGE_CLIENT_ID`,
`ROBINHOOD_BROKERAGE_CLIENT_SECRET`, `ROBINHOOD_BROKERAGE_REDIRECT_URI`, `ROBINHOOD_BROKERAGE_SCOPE` and
the matching `ROBINHOOD_BROKERAGE_AUTHORIZATION_ENDPOINT`, `ROBINHOOD_BROKERAGE_TOKEN_ENDPOINT` and
`ROBINHOOD_BROKERAGE_REVOKE_ENDPOINT`. It is separate from the
[execution gateway](#robinhood-execution-gateway) above.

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
`ApiHost`, `Execution:Brokerage`, the paper-trading gateway and cost options,
`Execution:Margin:RegT`, and `QuantLab:Enabled` — follow the same order: ASP.NET defaults and `appsettings*.json`, then the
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
