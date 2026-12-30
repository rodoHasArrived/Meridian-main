---
title: Appsettings Schema Reference
status: active
owner: core-team
reviewed: 2026-12-28
audience: developers-and-operators
---

# Appsettings Schema Reference

This page documents the canonical schema sources for runtime configuration:

- [`config/appsettings.sample.json`](../../config/appsettings.sample.json) (human-readable example)
- [`config/appsettings.schema.json`](../../config/appsettings.schema.json) (editor schema)

Use this page when you need to map configuration sections to high-impact operational behavior.

## Schema Sources and Validation

| Source | Purpose |
|---|---|
| `config/appsettings.sample.json` | Operator/developer template with safe defaults and comments. |
| `config/appsettings.schema.json` | JSON schema for editor completion and checks. The host does not load it. |

**An editor warning does not mean a section is unsupported.** The schema rejects unknown top-level
sections, but it does not yet declare every section the host reads. `Execution`, `Reconciliation`,
`Ledger`, `QuantScript`, `QuantLab`, `Plaid`, `DataQuery`, `EvidenceVault` and others below are flagged
even when they are correct. The reverse also holds: the host starts with a misspelled key and ignores
it. Confirm the effect of a change, not only that the file is accepted. Schema gaps are tracked in the
[dead-code inventory](../engineering/dead-code-inventory.md).

## High-Impact Sections

| Section | Why it matters | Typical env override path |
|---|---|---|
| `DataSource` / `DataSources` | Chooses live/offline provider routing and failover posture. `DataSources.MaxReconnectAttempts` limits how often a lost streaming connection is retried (default: no limit). | `MDC_DATASOURCE` |
| `Backfill` | Controls historical import, retry policy, scheduling, and [shared provider budgets](../operators/provider-backfill-operations.md#provider-administrator-budgets). | Explicit aliases such as `MDC_BACKFILL_ENABLED`, `MDC_BACKFILL_PROVIDER`, `MDC_BACKFILL_FROM`, and `MDC_BACKFILL_TO`. |
| `Storage` | Controls retention, partitioning, and storage pressure behavior. | `MDC_STORAGE_NAMING`, `MDC_STORAGE_PARTITION`, `MDC_STORAGE_RETENTION_DAYS`, `MDC_STORAGE_MAX_MB`. |
| `Compress` | Top-level JSONL gzip setting; this is not `Storage.CompressOutput`. | `MDC_COMPRESS`. |
| `TenantScopeEnforcement` | Defaults to `fail-closed`; retained-data readiness must pass before serving scoped work. Explicit `deployment-boundary` is temporary single-company migration compatibility. Requires restart. | `MERIDIAN_TENANT_SCOPE_ENFORCEMENT` |
| `IB`, `IBClientPortal` | Controls broker connectivity and execution-adjacent account surfaces. | Explicit aliases such as `MDC_IB_HOST`, `MDC_IB_PORT`, `MDC_IB_CLIENT_PORTAL_ENABLED`, and `MDC_IB_CLIENT_PORTAL_BASE_URL`. |
| `Alpaca`, provider blocks under `Backfill:Providers` | Provider-specific data/credential posture. | `MDC_ALPACA_*`, provider-specific keys |
| `SecurityMasterWorkbench` | Controls governed-write conflict-authority source precedence for Security Master passport edits. | n/a |
| `InvestmentReview:Grants` | Optional read-only evidence mappings. Each entry binds Actor and exact Scope to an OwnerId, optional FamilyOfficeId and accepted evidence vault Documents. Leave empty to deny reads. See [scope and replay](../engineering/wave-1-evidence.md). | Server configuration only |
| `Serilog` | Logging levels (`MinimumLevel` as a level, or `Default` plus `Override` by source prefix) and `JsonFile`, which adds a newline-delimited JSON log. Sinks are configured in code; `WriteTo` is ignored with a startup warning. | `MDC_DEBUG`, `MDC_LOG_LEVEL`, `MDC_LOG_JSON` |
| `Tracing` | Explicit opt-in tracing, exporter destinations, sampling, and shutdown flush. Requires restart. | Runtime `Tracing` section; exporters are not enabled by `OTEL_*` variables. |

The supported aliases and their precedence are listed in [Environment Variables](environment-variables.md)
and implemented by [`ConfigEnvironmentOverride`](../../src/Meridian.Core/Config/ConfigEnvironmentOverride.cs).
Do not infer arbitrary environment names from section names: its generic `MDC_` path only applies
the branches implemented by the override service. Other settings may be read by host configuration
or dedicated runtime services instead.

## Host-bound sections

The host reads these sections directly from its configuration. Set them in the Meridian config file, or
override one key with a `Section__Key` environment variable or a `--Section:Key` argument. For
example, `PaperTrading__Costs__CommissionRate=0` overrides `PaperTrading:Costs:CommissionRate`. Changes
need a restart. [Where a setting is read from](environment-variables.md#where-a-setting-is-read-from)
explains the other paths.

### Host

| Section | What it controls | Defaults worth knowing |
| --- | --- | --- |
| `ApiHost` | Listen addresses, allowed browser origins and deployment mode | Loopback HTTP in `LocalWorkstation` mode. See [API host deployment](environment-variables.md#api-host-deployment) |

### Trading and paper simulation

| Section | What it controls | Defaults worth knowing |
| --- | --- | --- |
| `Execution:Brokerage` | Order gateway, live switch, broker flows, validation gates and simple limits | `Gateway` is `paper` and `LiveExecutionEnabled` is `false`. A new installation's file sets `BrokerFlows:paper:PaperOrderFlowEnabled` to `true`; a file without that key refuses every paper order. `MaxPositionSize`, `MaxOrderNotional` and `MaxOpenOrders` are `0`, which means **no limit** here; the separate risk rules still apply. `SecurityMasterGateMode` is `ObserveOnly`: an order for an unidentified instrument is logged, not refused, until you choose `Enforce` |
| `Execution:LiveTradingEngine` | Whether promoted strategies run | `Enabled` is `true` for paper. `AllowLiveRuns` is `false`; a live run also needs `Execution:Brokerage:LiveExecutionEnabled`. See [Live trading engine](../engineering/live-trading-engine.md) |
| `Execution:OrderManagement` | Retained orders, queue sizes, cancel-all concurrency and shutdown drain times | 5,000 orders, 8 concurrent cancels, 5 second drains. A zero or negative value uses the default |
| `Execution:Margin:RegT` | Regulation T rates, as fractions | Long 0.50 initial and 0.25 maintenance; short 1.50 and 1.30. The short rates include the sale proceeds |
| `Execution:TradeFillLedgerPosting` | Whether accepted fills are booked, and to which exact book and period | `Enabled` is `false`, so fills update the trading book only. Broker fills also need the opening lots of each account, from `BrokerLots` or from an [opening posted in the ledger](../operators/account-opening.md) (PostgreSQL only), or they stay pending. See [Does a fill reach the ledger?](../operators/execution-evidence-review.md) |
| `PaperTrading:Gateway` | How paper orders are priced | No freshness limit: `MaxObservationAgeSeconds` is unset, so an old quote can still fill an order. A paper run records the window it ran under and whether `AllowScaffoldMarketFills` was on. A live promotion review needs the reviewer to acknowledge a run with no window, or with that setting on. A market order with no price is rejected unless `AllowScaffoldMarketFills` is on, and those fills have meaningless profit and loss |
| `PaperTrading:Costs` | Commission, fees and slippage on paper fills | 0.005 per share with a 1.00 minimum per order; fees and slippage are 0. Slippage is a separate cost and does not move the fill price |
| `PaperTrading:Sessions` | `BaseDirectory` for retained paper sessions | `<DataRoot>/execution/sessions` |
| `PaperTrading:StockSplits` | Applies Security Master splits to open paper positions | Off. Mergers, spin-offs and dividends are not applied |
| `PaperTrading:FuturesSettlement` | Daily variation-margin settlement of paper futures | Off. It also needs a mark price source. A pass settles at most the last 5 closed days per position |
| `Strategies:CoveredCall` | Limits for covered-call backtests | 3 concurrent runs, 80 strikes per expiration, results cached for 30 minutes |
| `Risk:DailyLossLimit` | Pre-trade daily loss limit in the book's reporting currency. A positive `MaxDailyLoss` measures marked equity changes since the trading-day anchor on supported books. | Unset by default. A breach blocks new exposure with `DAILY_LOSS_LIMIT_REACHED`. Live brokerage projections lack account-specific external cash flows, so setting a limit blocks new exposure with `DAILY_LOSS_UNMEASURABLE` on those books. Confirmed reductions still pass this rule. |

### Accounting, reconciliation and reporting

| Section | What it controls | Defaults worth knowing |
| --- | --- | --- |
| `Reconciliation:ThreeWay` | Broker, trading-book and ledger comparison: schedules, tolerances and source age | No schedules. Sources may be 30 minutes old and 5 minutes apart. Fill tolerances are 0.0001 on price and 0.01 on fees. `BrokerCostBasisConvention` is `Unknown`, so broker cost is not treated as comparable. See [Reconciliation operations](../operators/reconciliation-operations.md) |
| `Ledger:DailyReconciliation` | Daily broker-to-ledger comparison: run hour, retry interval and accounts | No `Targets`, so no account is compared. `UtcHour` is `23` and also sets when the daily paper-session check starts; `RetryMinutes` is `15`. **Listing targets starts scheduled comparisons at the next restart**, and an invalid section stops startup. See what a match requires, and the remaining limits, in [Ledger journal store](ledger-journal-store.md#daily-broker-to-ledger-comparison) |
| `PrivateCapital:NoticeRecipients` | Approved recipients for capital call notices | None |
| `IntercompanyAgreementOverview` | Size and time limits of the read-only agreement overview | 25 rows, 8 books, 60 days ahead, 10 seconds |
| `SinglePrincipalAttestation` | Three separate gates for one-person operation | All off. See the [attestation policy](../product/history/single-principal-attestation-policy-proposal-2026-11-02.md) |
| `EvidenceVault:StorageQuota` | Size limits for retained evidence | 100 MiB per file (also the ceiling), 1 GiB and 256 files per package, 10 GiB per tenant, 256 MiB kept free on disk |

### Data, connections and research

| Section | What it controls | Defaults worth knowing |
| --- | --- | --- |
| `Connectivity:FixDropCopy` | One read-only FIX 4.4 session that receives execution reports | Off. When on, account, currency, counterparty ids, host, port and a durable `StateDirectory` are required. It accepts a `Password`, so supply that through the environment, not the file |
| `Connectivity:Probes` | Connection-test timeout in the desktop app | 5,000 ms |
| `Plaid:FinancialSync:Bindings` | Which tenant and account each linked bank item belongs to | None. An incomplete binding is refused. See [Plaid provider operations](../operators/plaid-provider-operations.md) |
| `DataSources:Sources:nyse:NYSE`, or `NYSE` | NYSE connection options | — |
| `ProviderQuotas:AlphaVantage`, `ProviderQuotas:TwelveData` | Request budgets for your vendor plan | Free-plan limits. See [Provider administrator budgets](../operators/provider-backfill-operations.md#provider-administrator-budgets) |
| `DataQuery` | Limits for the SQL query workbench | On; 10,000 rows, 30 seconds, 512 MB, 2 threads. Results are kept for 30 minutes |
| `DataReplacementCost` | Rate card for the estimated cost of rebuying stored data | List-price assumptions last checked on 2026-07-01, not a quote |
| `QuantLab`, `QuantScript` | Script execution in the browser, and its worker limits | `QuantLab:Enabled` is `false` and production postures refuse it. In `QuantScript`, `EnableUnsafeScripts` is `false`; that check is advisory and is **not** a sandbox |
| `Workstation:QuoteStream` | Live quote and report-run stream refresh rate and connection limits | At most one update every 250 ms (`CoalesceIntervalMs`), 4 streams per session (`MaxConcurrentStreamsPerSession`), latest update only for a slow client (`SubscriberChannelCapacity` is `1`) |
| `FeatureCapabilities` | Feature switches in the desktop app | No overrides |

### Settings the shipped host ignores

This setting has an option in source, but the shipped host (`src/Meridian/UiServer.cs`) does not load
it from the config file. It was checked on 2026-12-23. Setting it there has no effect and logs no warning.

| Setting | What happens instead |
| --- | --- |
| `SinglePrincipalAttestation:EnableCashDividends` | The gate stays off. It is an approval control, so changing how it is read needs owner review |

Earlier builds also ignored `Ledger:DailyReconciliation` and `Workstation:QuoteStream`. The host now
loads both. Before you upgrade, check whether your config file already contains either section, because
values that had no effect will start to apply.

## Alpaca option observation feeds

| Field under `Alpaca` | Default | Contract |
| --- | --- | --- |
| `OptionsFeed` | `null`, resolved to explicit `indicative` | `indicative` or `opra`; sent on every options request. Empty, misspelled and unsupported values refuse. An OPRA request never retries against indicative data. |
| `OptionsUnderlyingFeed` | `iex` | Independent source for the underlying stock's latest trade: `iex`, `sip` or `delayed_sip`. The underlying observation retains its own timestamp and feed. |

These choices are pinned when the provider is constructed and require restart to change.
The matching environment overrides are `MDC_ALPACA_OPTIONS_FEED` and
`MDC_ALPACA_OPTIONS_UNDERLYING_FEED`. The provider-module settings `optionsFeed` and
`optionsUnderlyingFeed` take precedence over app configuration when supplied.
`Alpaca:Feed` selects the US stock stream independently. Supported values are `iex` (default),
`sip`, `delayed_sip`, `boats` and `overnight`. Use the
[read-only stock probe](../development/provider-implementation.md#check-a-stock-stream-without-trading)
to verify access to each feed and channel group. The historical adapter separately supports `otc`.
Set `Alpaca:SubscribeBars` to `true` to request minute, updated minute and daily bars for
each subscribed trade symbol. The provider-module setting `subscribeBars` overrides this
value when supplied. The default is `false`.

Alpaca v2 [historical bars](https://docs.alpaca.markets/us/reference/stockbars),
[trades](https://docs.alpaca.markets/us/reference/stocktrades-1) and
[quotes](https://docs.alpaca.markets/us/reference/stockquotes-1) accept `iex`, `sip`, `boats`
and `otc`. A stream using `delayed_sip` or `overnight` needs a separate
`Backfill:Providers:Alpaca:Feed` for those requests. Omitting this field inherits
the selected stock feed, which defaults to `iex`. A priority or rate limit alone cannot
select a different historical source. If the inherited feed is unsupported, range
reads stay unavailable until an explicit feed is set. Meridian never infers SIP
access from delayed SIP, or BOATS access from the derived overnight feed. An existing
module `feed` valid for both APIs retains precedence.

Alpaca describes indicative quotes as modified quotes and indicative trades as delayed.
Meridian uses indicative data for REST research only. An options stream requires explicit
`Alpaca:OptionsFeed` set to `opra` and the corresponding account entitlement. The
configured feed records the requested source. Verify access and observation freshness
separately. HTTP authentication and entitlement failures remain explicit acquisition
failures. Source timestamps determine each observation's age independently of retrieval time.
See Alpaca's [option-chain reference](https://docs.alpaca.markets/us/reference/optionchain) and
[feed-default clarification](https://docs.alpaca.markets/us/changelog/2026-11-10-opra-feed-b3cd237).

`Alpaca:CryptoFeed` selects a [crypto location](https://docs.alpaca.markets/us/docs/real-time-crypto-pricing-data).
Choose `us` (default), `us-1` or `eu-1`. The provider-module setting is `cryptoFeed`.
Each location has its own observation population. Keep the slash in pairs such as
`BTC/USD` and verify the selected location before combining live and historical data.

## Tracing

The common host composition path owns one tracing provider when `Tracing.Enabled=true`. Omitting
the section or setting `Enabled=false` leaves normal startup and processing unchanged. For setup,
trace inspection, and shutdown verification, see
[Distributed Tracing Operations](../operators/distributed-tracing.md).

| Field under `Tracing` | Default | Contract |
| --- | --- | --- |
| `Enabled` | `false` | Explicit host opt-in. Exporter flags alone do not enable tracing. |
| `EnableConsoleExporter` | `false` | Write completed spans to standard output. |
| `EnableOtlpExporter` | `false` | Export traces using OTLP/gRPC; requires `OtlpEndpoint`. |
| `OtlpEndpoint` | `null` | Explicit absolute HTTP or HTTPS collector URI, without user information, query, or fragment. Validated when tracing is enabled; supplied destinations must be valid even if OTLP export is off. |
| `OtlpHeaders` | `null` | Optional comma-separated `key=value` exporter headers. Authentication values are secrets. |
| `SamplingRatio` | `1.0` | Finite value from `0.0` through `1.0`, inclusive. Samples new root traces; parent-based sampling respects the upstream sampling decision. |
| `ServiceName` | `Meridian` | Nonempty service name attached to exported spans. |
| `ServiceVersion` | `1.0.0` | Service version attached to exported spans. |
| `Environment` | `development` | Deployment environment attached to exported spans. |
| `FlushTimeoutMilliseconds` | `5000` | Positive timeout for the host's telemetry flush and OTLP exporter requests. |

These values are read at host composition time; changes require restart. Enabling tracing with
both exporters disabled permits local activities without a built-in output destination. Enabling
OTLP does not infer a destination from `OTEL_EXPORTER_OTLP_ENDPOINT`. Existing code integrations
can also explicitly opt in through `CompositionOptions.EnableOpenTelemetry`; that compatibility
option also owns a `Meridian.Pipeline` meter provider for its existing metrics decorator. Metrics use
the same explicit console/OTLP exporter flags and destination as traces; both providers flush during
shutdown and are disposed by the host. The compatibility option does not enable exporters by default,
and `Tracing.Enabled` alone does not add pipeline metrics instrumentation.

## Security and Mutation Guardrails

### Required paper bond settlement

Set `PaperTrading:Gateway:RequireBondAccruedInterest` to `true` in the host configuration for
supported bond demonstrations. The hosted execution gateway rejects face-value fills when
shared bond analytics cannot supply reconciled clean/dirty prices and accrued interest for
the exact security and settlement date. Zero accrued interest is valid. The default is `false`,
preserving legacy clean-only fallback; existing retained fills replay without recalculation.
This setting does not enable canonical bond paper accounting, short-side settlement treatment,
or live trading. See the [LOT evidence packet](../testing/evidence/next-work-20261029/bond-lot-golden-case.md).

Before upgrading existing installations, follow the [tenant cutover and backfill runbook](../operators/fund-structure-tenant-backfill.md).
Unattributed records cause an explicit startup refusal with remediation, rather than an apparently
empty ledger. A configured posture in the host configuration takes precedence over the fallback
ConfigStore file; the Meridian environment override takes precedence over both.

- Keep secrets out of `appsettings.json`; use environment-variable or secret-store injection.
- Treat auth/rate-limit runtime variables (`MDC_API_KEY`, `MDC_AUTH_MODE`, `MDC_DISABLE_RATE_LIMIT`) as production control-plane settings.
- Validate effective runtime config before enabling execution/direct-lending/security-master mutation workflows.

## Operator Verification Steps

```bash
# Validate effective AppConfig values without starting the host
dotnet run --project src/Meridian/Meridian.csproj -- --validate-config

# Show the configuration summary
dotnet run --project src/Meridian/Meridian.csproj -- --show-config
```

`--validate-config` runs the `AppConfig` validator after configuration normalization and
environment overrides. It does not start provider sessions, connect to PostgreSQL, validate every
host service, or prove startup viability. For a running desktop API, `GET /api/config/effective`
returns selected settings as the host resolves them (file, environment overlay file, and recognized
`MDC_*` overrides), with each value's source and any replaced value; use the actual host URL
and the authentication described in [API Reference](api-reference.md#authentication). It is not an
inventory of every host configuration value. Use the [operator preflight](../operators/preflight-checklist.md)
for runtime and persistence checks.

See also: [Environment Variables](environment-variables.md), [Provider Credential Operations](../operators/provider-credentials.md).
