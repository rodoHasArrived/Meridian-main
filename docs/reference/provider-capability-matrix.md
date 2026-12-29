# Provider Capability Matrix

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28

Use this reference to identify the shared provider contracts implemented in Meridian and the
boundaries of their runtime exposure. The matrix covers the 28 direct folders under
[`src/Meridian.Infrastructure/Adapters/`](../../src/Meridian.Infrastructure/Adapters/).
The source and test definitions were inspected at `fcd72ec33307770b3f432e48daaf22bff25c2f8f`.
The `Declarative`, `AlphaVantage` and `Finnhub` rows were re-checked at `384f8f29` (2026-12-14).
The `Declarative` row's acquisition-completeness evidence was re-checked at `a6b7b044` (2026-12-15).
This review does not establish a successful live-provider session or operator acceptance.
`python3 build/scripts/docs/check-provider-capability-matrix.py` fails when a folder has no row,
a row names no folder, the folder count above is stale, or a family the catalog excludes shows **Yes**.

Alpaca's corporate-action scope was expanded on 2026-11-23 to all 16 documented Market Data
REST families. The retained-evidence and coverage boundary is described in the
[corporate-action coverage guide](../testing/alpaca-corporate-action-coverage.md).

Evidence note: where a `complete` row rests on offline, mock, simulator, or fixture tests (no dated live run), read it as **synthetic-verified** in the [solo-developer evidence labels](../ai/solo-developer-workflow.md#provider-evidence-labels), not **live-verified**. `complete` here does not claim compatibility with the live provider; absent a recorded live run, the live status is `live-untested`.

## Readiness Interpretation

Capability coverage, runtime availability, and acceptance have different evidence owners:

| Question | Source of truth |
| --- | --- |
| Which shared contracts does an adapter declare? | [`ProviderCapabilityDescriptorCatalog`](../../src/Meridian.Infrastructure/Adapters/Core/ProviderCapabilityDescriptorCatalog.cs), summarized below. |
| What is the family's implementation state, owner, risk, and next action? | [Adapter readiness registry](../source/data/adapter-readiness.yml) and its [generated matrix](../source/generated/adapter-readiness-matrix.md). |
| Can the configured host construct and use the capability? | Descriptor/module factories, [provider credentials](../operators/provider-credentials.md), and [`ProviderReadinessService`](../../src/Meridian.Ui.Shared/Services/ProviderReadinessService.cs). |
| Is a workflow for an instrument type usable in this running installation now? | `GET /api/providers/instrument-availability`, the Data workspace "What works here now" panel and MCP `get_instrument_capability_availability` ([`InstrumentCapabilityAvailability`](../../src/Meridian.Application/ProviderRouting/InstrumentCapabilityAvailability.cs)); see below. |
| What validation and sign-off does a use require? | [Provider Validation Matrix](provider-validation-matrix.md) and [validation evidence schema](provider-validation-evidence-schema.md). |

### Checking what works in the running host

`GET /api/providers/instrument-availability[?instrumentType=Bond]` joins this matrix with provider
readiness. For each instrument type and workflow (Streaming, Backfill, SymbolSearch,
CorporateActions, OptionsChain) it reports:

| State | Meaning |
| --- | --- |
| `Available` | An implementing provider is enabled and meets the workflow's credential and connection requirements. Streaming and Interactive Brokers backfill require reported connection evidence. `syntheticOnly: true` identifies generated data, including streaming from an Interactive Brokers simulation build. |
| `Impaired` | No provider is ready, but one is degraded or lacks required connection evidence. |
| `NotConfigured` | Providers implement it, but none is enabled with usable credentials, or readiness does not report them. |
| `Unsupported` | No provider in this build implements it. No configuration change helps. |

Each workflow lists its implementing providers with their per-provider state and readiness status,
and carries the closest provider's recommended action and settings link. `Available` does not
prove a symbol is entitled or that a request returns data, and order routing and accounting support
are reported by the execution order terms and multi-asset coverage reads instead. An unknown
`instrumentType` returns 400 with the known types.

Each instrument type also carries `backtesting`: which kinds of backtest can price it. That does not
depend on a provider. See [Which instruments can be backtested](backtest-preflight-and-stage-telemetry.md#which-instruments-can-be-backtested).

Interactive Brokers backfill requires the vendor API build. Nasdaq Data Link supports limited
anonymous backfill, and Robinhood symbol search can use its public endpoint when enabled.

### Checking from the command line

`Meridian --provider-capabilities` prints the same per-instrument rules the browser Data
workspace matrix uses, joined with whether the credentials each family's adapters declare
(`[RequiresCredential]`) are set in the environment. Filter with `--instrument-type <type>` and
`--capability <streaming|historical|search|corporate-actions|options-chain|brokerage>`, or add
`--json` for automation. Unknown filters fail with the list of valid values; an empty result names
the other capabilities available for that instrument type.

The command reads environment variables only. It does not inspect configuration-file values, and
"credentials set" is never authentication, entitlement or connectivity. Use
`--validate-credentials` and `--test-connectivity` for those. `--help providers` is generated from
the same catalog.

The registry owns family readiness labels such as `complete`, `partial`, `experimental`, and
`template-only`; this page does not maintain a second overall readiness inventory. A completed
implementation or passing deterministic test does not establish account entitlement, live
connectivity, data completeness, permission to trade, or production certification. Historical
validation packets apply to their recorded scope and run, not automatically to the reviewed commit.

Alpaca options observations (Batch M) require complete native metadata/snapshot agreement, verified
underlying class and representable simple-share deliverables. Feed selection is explicit; indicative
quotes, delayed trades, OPRA and entitlement failures remain distinguishable. Optional observations
stay unknown, source clocks remain separate, and incomplete populations cannot appear as empty.
Adjusted/complex deliverables and index chains remain unsupported by this adapter. See
[Alpaca option observations](../development/provider-implementation.md#alpaca-option-observation-integrity).
Evidence: synthetic fixtures; live compatibility untested.

## Shared Contract Capability Matrix

**Yes** means a compatible implementation is declared in the catalog for that contract.
**—** means the family advertises no slot for that contract; it can still have separate interfaces,
hosted ingestion, financial-connectivity functions, or mapping utilities described below.
Neither value describes the provider's full commercial API or whether a configured instance is
currently enabled.

| Column | Shared contract and scope |
| --- | --- |
| Streaming | `IMarketDataClient`; transport and supported event types vary by adapter. |
| Historical | `IHistoricalDataProvider`; interval, dataset, adjustment, and asset coverage remain provider-specific. |
| Search | `ISymbolSearchProvider`; this is distinct from identifier resolution. |
| Options | `IOptionsChainProvider`; this is distinct from broker-specific option-definition requests. |
| Corporate actions | On-demand `ICorporateActionProvider`; separate ingestion and historical evidence do not imply this contract. |
| Brokerage | `IBrokerageGateway`; account/portfolio/activity synchronization and individual order operations require their own support. |

| Adapter folder (provider ID) | Streaming | Historical | Search | Options | Corporate actions | Brokerage | Capability boundary |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `Alpaca` (`alpaca`) | Yes | Yes | Yes | Yes | Yes | Yes | Feed, asset class, credentials, and paper/live environment are separately selected; all 16 Market Data corporate-action families are mapped to review-only observations with bounded coverage and retained raw evidence. |
| `AlphaVantage` (`alphavantage`) | — | Yes | Yes | — | Yes | — | Credential/enable-gated history and keyword search; adjusted-daily dividend/split projection is review-only. Intraday acquisition by New York calendar month returns bars and window evidence in memory only; no production caller routes it into backfill storage, strategies or fills. |
| `Core` | — | — | — | — | — | — | Shared factories, contracts, pacing, and orchestration; not an independent provider family. |
| `Declarative` | — | — | — | — | — | — | Excluded from the catalog. Each instance configured under `Backfill.DeclarativeConnectors` becomes its own historical provider (daily bars from JSON or CSV responses) and, when its definition declares `corporateActions`, an always review-only corporate-action provider. A definition that declares `fxFixings` becomes a reference exchange-rate publisher, with or without bars. Each daily-bar acquisition is attested `Complete`, `Partial` or `Empty` with its refusals, unrequested windows and retained receipt ID (`IHistoricalAcquisitionEvidenceProvider`); adapters without this capability are `Unattested`. See [Declarative Connectors](../development/declarative-connectors.md#acquisition-completeness). |
| `Ecb` (`ecb`) | — | — | — | — | — | — | Euro reference FX publisher for dated fixings, not a market-data provider family; see [Reference Rate Sources](../operators/reference-rate-sources.md). |
| `Edgar` (`edgar`) | — | — | Yes | — | — | — | SEC company/ticker discovery; filing and Security Master ingestion use separate contracts. |
| `Failover` | — | — | — | — | — | — | Composite streaming orchestration over catalogued providers; no independent family descriptor. |
| `Finnhub` (`finnhub`) | — | Yes | Yes | — | Yes | — | Split-adjusted daily candles and symbol search; dividend/split endpoint projection is review-only. Raw intraday candles (1–60 minutes) by UTC calendar month return bars and window evidence in memory only; no production caller routes them into backfill storage, strategies or fills. |
| `Fred` (`fred`) | — | Yes | Yes | — | — | — | Economic-series observations and discovery, with module-owned factories; legacy synthetic OHLC compatibility is not point-in-time evidence. Separate native-level date-vintage research acquisition and scoped receipts are Batch N candidates (validation pending). |
| `InteractiveBrokers` (`ibkr`) | Yes | Yes | — | — | — | Yes | Default build surfaces can simulate; real broker connectivity requires the official vendor runtime described below; install it with the [IB quick setup](../operators/provider-onboarding-interactive-brokers.md#quick-setup-connect-the-official-ib-runtime). |
| `NasdaqDataLink` (`nasdaq`) | — | Yes | Yes | — | Yes | — | Dataset history and exact `DATABASE/DATASET` search; review-only dividend/split projection depends on dataset fields. |
| `NasdaqTrader` | — | — | — | — | — | — | Public symbol-directory files for Security Master reference ingest; no market-data provider capability. |
| `NYSE` (`nyse`) | Yes | — | — | — | — | — | Shared streaming adapter plus a separate ProviderSdk compatibility data source. |
| `NewYorkFed` (`nyfed`) | — | — | — | — | — | — | Published reference rates (for example SOFR) used for loan index fixings, not a market-data provider family; see [Reference Rate Sources](../operators/reference-rate-sources.md). |
| `OpenFigi` (`openfigi`) | — | — | — | — | — | — | Catalogued identifier resolver; mapping/search uses `ISymbolResolver`, not `ISymbolSearchProvider`. |
| `Plaid` | — | — | — | — | — | — | Financial-connectivity client and connection persistence under Plaid-specific contracts. |
| `Polygon` (`polygon`) | Yes | Yes | Yes | Yes | — | — | Daily stock aggregates retain measurement scope. Direct intraday and REST trade retrieval preserve provider evidence. Corporate actions use hosted Security Master ingestion. |
| `Robinhood` (`robinhood`) | Yes | Yes | Yes | Yes | — | Yes | Unofficial session-based integration; streaming is REST-polled BBO quotes; search is enable-gated, and options additionally require an access token. |
| `Schwab` (`schwab`) | — | — | — | — | — | — | [USD account comparison](../operators/brokerage-account-sync.md#read-only-brokerage-comparisons) with an externally issued token. No order gateway. |
| `SnapTrade` (`snaptrade`) | — | — | — | — | — | — | [Investment account comparison](../operators/brokerage-account-sync.md#read-only-brokerage-comparisons) with read access. No order gateway. |
| `Stooq` (`stooq`) | — | Yes | — | — | — | — | [Daily CSV history](#stooq-daily-history) with unknown adjustment basis. |
| `Synthetic` (`synthetic`) | Yes | Yes | Yes | Yes | — | — | Deterministic simulation; streaming/search are equity-only, with separate synthetic option chains and historical corporate-action evidence. |
| `Templates` | — | — | — | — | — | — | Copy-only scaffolds excluded from runtime registration. |
| `Tiingo` (`tiingo`) | — | Yes | Yes | — | Yes | — | Adjusted end-of-day history and utility search; `divCash`/`splitFactor` projection is review-only. Split evidence is the declared `splitFactor` only, never the adjusted-to-raw price ratio. |
| `TradeStation` | — | — | — | — | — | — | Payload mappers and reconciliation evidence; no concrete shared runtime gateway. |
| `Tradier` | — | — | — | — | — | — | Canonical mappers and reconciliation evidence; no shared options or runtime gateway implementation. |
| `TwelveData` (`twelvedata`) | — | Yes | Yes | — | Yes | — | Daily `time_series` history and symbol search; dividend/split endpoints are review-only. |
| `YahooFinance` (`yahoo`) | — | Yes | — | — | — | — | Historical/fallback adapter with daily and supported intraday aggregate bars; no streaming/search/on-demand corporate-action slot. Daily bars carry split and dividend evidence only from declared `events.splits`/`events.dividends`, attached to the exchange-local session. |

### Runtime activation and streaming limits

The [equity observation contract](../development/provider-implementation.md#streaming-equity-observations)
covers streaming revisions, fractional quantities, withdrawal semantics, the overnight date
cutover and acknowledgment-gated failover. Alpaca corrections and cancellations arrive with
equity trades. Minute, updated-minute and partial daily bars are opt-in. Polygon has independent
BBO sides and optional second and minute aggregates. The new paths are `synthetic-verified` and
`live-untested` as of 2026-12-20.

- Descriptor factories may return no instance when configuration or credentials disable a
  capability. This does not authorize substitution with another provider family. FRED's hosted
  factories are published only after successful
  [`FredProviderModule`](../../src/Meridian.Infrastructure/Adapters/Fred/FredProviderModule.cs)
  registration, with final enable/credential checks. Catalog presence alone does not activate them.
- Alpaca declares equities, options, crypto, and news stream asset classes. A connected equities
  socket does not prove the other streams are active. Feed-specific routing and entitlements remain
  separate, and readiness requires authentication and subscription acknowledgments; see
  [asset-stream routing tests](../../tests/Meridian.Tests/Infrastructure/Providers/AlpacaAssetStreamRoutingTests.cs)
  and [connection-readiness tests](../../tests/Meridian.Tests/Infrastructure/Providers/AlpacaConnectionReadinessTests.cs).
- Polygon's declared streaming instruments are equities, equity options, and index options.
  Its broader family metadata must not be interpreted as equal streaming coverage for forex,
  crypto, or indexes. The shared client has no market-depth feed: it declares `depth: false`, and a
  depth subscription is accepted but subscribes to BBO quotes (`Q.`) instead of L2 depth.
- Robinhood implements the streaming contract through REST polling of best-bid/offer quotes.
  Trade and market-depth subscriptions are unsupported. Its options path requires both the
  Robinhood backfill enable flag and a resolved access token. See
  [`ProviderFactory.Runtime`](../../src/Meridian.Infrastructure/Adapters/Core/ProviderFactory.Runtime.cs)
  and [`RobinhoodMarketDataClient`](../../src/Meridian.Infrastructure/Adapters/Robinhood/RobinhoodMarketDataClient.cs).
- Historical adapters have distinct interval, timestamp, adjustment, and dataset semantics. FRED
  observations are economic series, not market trades; Nasdaq Data Link identifiers are dataset
  codes. Use [Provider Backfill Operations](../operators/provider-backfill-operations.md) for
  ordering, checkpoints, fallback, and coverage evidence. An empty result alone does not establish
  complete historical coverage or the absence of corporate actions.
- TwelveData daily history splits long ranges into bounded overlapping date windows and merges
  identical boundary observations. Conflicting observations or a later-window failure refuse the
  accumulated result. Vendor error bodies distinguish credential/entitlement and quota failures
  from supported no-data or unknown-symbol responses; an HTTP 200 alone does not establish success.

### Interfaces outside the six shared contracts

These implemented paths explain why a family can have useful behavior beside a **—** cell:

| Family | Separate surface and limit |
| --- | --- |
| IBKR Client Portal, Schwab, SnapTrade | [Read-only comparisons](../operators/brokerage-account-sync.md#read-only-brokerage-comparisons) use connection-scoped `IBrokerageAccountCatalog` and `IBrokeragePortfolioSync` readers. `ibkr-web` requires a trusted local gateway and is separate from the TWS adapter. All three are `synthetic-verified` and `live-untested`. No activity, orders, transfers or financial totals. |
| EDGAR | [`EdgarReferenceDataProvider`](../../src/Meridian.Infrastructure/Adapters/Edgar/EdgarReferenceDataProvider.cs) and [`EdgarSecurityMasterIngestProvider`](../../src/Meridian.Infrastructure/Adapters/Edgar/EdgarSecurityMasterIngestProvider.cs) serve reference/filing and Security Master ingestion. The catalog separately declares its shared symbol-search adapter; these ingestion paths do not implement `ICorporateActionProvider`. |
| Nasdaq Trader | [`NasdaqTraderSecurityMasterIngestProvider`](../../src/Meridian.Infrastructure/Adapters/NasdaqTrader/NasdaqTraderSecurityMasterIngestProvider.cs) reads `nasdaqlisted.txt` and `otherlisted.txt` for Security Master ingest. See [Nasdaq Trader Symbol Directory](nasdaq-trader-symbol-directory.md). These files are reference data, not quotes or trades. |
| NYSE | [`NYSEDataSource`](../../src/Meridian.Infrastructure/Adapters/NYSE/NYSEDataSource.cs) implements ProviderSdk realtime/historical contracts, including compatibility dividend/split access. It is catalogued as `CompatibilityDataSource`; its historical helper is not an `IHistoricalDataProvider`. |
| OpenFIGI | [`OpenFigiSymbolResolver`](../../src/Meridian.Infrastructure/Adapters/OpenFigi/OpenFigiSymbolResolver.cs) is catalogued as `SymbolResolver`. Its identifier mapping and search results do not implement the shared symbol-search contract. |
| Plaid | [`PlaidHttpClient`](../../src/Meridian.Infrastructure/Adapters/Plaid/PlaidHttpClient.cs) and [`FilePlaidConnectionRepository`](../../src/Meridian.Infrastructure/Adapters/Plaid/FilePlaidConnectionRepository.cs) implement financial-connectivity ports. Use [Plaid operations](../operators/plaid-provider-operations.md); these are not market-data or brokerage-gateway registrations. |
| Polygon | [`PolygonCorporateActionFetcher`](../../src/Meridian.Infrastructure/Adapters/Polygon/PolygonCorporateActionFetcher.cs) is hosted Security Master ingestion, not an on-demand `ICorporateActionProvider`. |
| Synthetic | [`SyntheticHistoricalDataProvider`](../../src/Meridian.Infrastructure/Adapters/Synthetic/SyntheticHistoricalDataProvider.cs) provides historical corporate-action evidence through `ICorporateActionSource`, not an on-demand corporate-action provider. |
| Interactive Brokers | [`IBDataServices`](../../src/Meridian.Infrastructure/Adapters/InteractiveBrokers/IBDataServices.cs) exposes broker-specific scanner discovery, contract details, option-chain definitions, and other entitlement-aware data services. These do not fill the generic search/options slots. |

### Corporate-action release and acceptance

Alpaca maps all 16 documented `v1/corporate-actions` families, including multi-security allocations
and separate capital-gain components. The other five on-demand adapters implement dividend/split
retrieval or projection. Each adapter's coverage remains specific to its endpoint and request;
retrieval does not authorize applying an observation.
Their declared release statuses are:

| Provider(s) | `CorporateActionProviderReleaseStatusDto` | Acceptance implication |
| --- | --- | --- |
| Alpaca, AlphaVantage, Finnhub, NasdaqDataLink, Tiingo, TwelveData | `ReviewOnly` | Observations remain staged for review; cross-provider agreement does not promote the provider or authorize automatic application. |
| Each declarative connector instance with `corporateActions` | `ReviewOnly`, always | A definition cannot certify itself. Independent confirmations are counted by `upstreamLineage`, so two instances reselling one feed count once. |

[`CorporateActionIngestOrchestratorTests`](../../tests/Meridian.Tests/SecurityMaster/CorporateActionIngestOrchestratorTests.cs)
checks review-only consensus staging, evidence requirements, and rejection of provider attempts to
raise their release status through command content.
[`CorporateActionOperationsServiceTests`](../../tests/Meridian.Tests/SecurityMaster/CorporateActionOperationsServiceTests.cs)
checks that acceptance fails closed for a review-only provider release. Missing credentials,
endpoint failures, or partial responses must not be interpreted as verified absence of actions.

Use `ICorporateActionProvider.FetchWithOutcomeAsync` when coverage matters. The six adapters return
`Complete`, `Partial` or `Failed` within their supported endpoint/dataset scope, with usable
observations and safe failure codes, actual HTTP status and retry metadata when available. Ingest
and inbox read models expose per-provider `FetchOutcomes` and warnings for incomplete coverage.
Legacy providers implementing only the collection API have `Unknown` coverage; an empty
`FetchAsync` result never establishes absence of actions. Caller cancellation propagates, while
internal timeouts remain explicit failures. These outcomes do not change release status or
establish live verification. Synthetic regression cases are in
[`CorporateActionFetchOutcomeTests`](../../tests/Meridian.Tests/Infrastructure/Providers/CorporateActionFetchOutcomeTests.cs)
and [`AlpacaCorporateActionProviderTests`](../../tests/Meridian.Tests/Infrastructure/Providers/AlpacaCorporateActionProviderTests.cs).

Alpaca additionally returns the per-family coverage, processing-date interval, region and data-quality
filter. Its incomplete/unavailable query results withhold all observations. Observed amendments retain
native identity, family, mapping version and lossless canonical source content; the original JSON
record and raw digest survive durable staging. REST does not provide cancellation tombstones or a
complete mutation history. Unresolved successor identities, economic dates and cash-rate bases remain
explicit source-review work. All families remain `ReviewOnly`, with live compatibility `live-untested`.

### Brokerage and Interactive Brokers runtime

[`HostedBrokerageGatewayServiceCollectionExtensions`](../../src/Meridian/HostedBrokerageGatewayServiceCollectionExtensions.cs)
registers Alpaca, Interactive Brokers (`ibkr`, with `ib` compatibility alias), and Robinhood gateways
and their account/portfolio/activity synchronization surfaces. It also contains an optional
`stocksharp` registration hook that resolves `StockSharpBrokerageGateway` by reflection. No such
type exists in this repository, so default builds register no `stocksharp` gateway; if one were
supplied, the hook adds no account, portfolio or activity synchronization. Robinhood uses a read-only adapter
for synchronization; its gateway is a separate execution surface. Supported order operations still
vary by gateway. Tradier and TradeStation remain mapper-only and unregistered, as checked by
[`HostedBrokerageGatewayRegistrationTests`](../../tests/Meridian.Tests/Execution/HostedBrokerageGatewayRegistrationTests.cs).
The read-only FIX drop-copy source in [`src/Meridian.Connectivity.Fix/`](../../src/Meridian.Connectivity.Fix/)
is an inbound broker integration outside `Adapters/`, so it has no row here; see
[brokerage account sync](../operators/brokerage-account-sync.md).

Interactive Brokers requires special build interpretation: default builds do not load an official
IB API assembly or establish real broker connectivity. Real runtime builds require
`EnableIbApiVendor=true` and exactly one official SDK input, `IBApiProjectPath` or `IBApiDllPath`.
`EnableIbApiSmoke=true` is compile/callback compatibility evidence, not live runtime evidence.
Use [IB API Compatibility](interactive-brokers-api-compatibility.md) for the supported build and
release-evidence contract, and the [IB onboarding runbook](../operators/provider-onboarding-interactive-brokers.md)
for session and entitlement validation.

### Stooq daily history

The [Stooq adapter](../../src/Meridian.Infrastructure/Adapters/Stooq/StooqHistoricalDataProvider.cs)
requests daily OHLCV by normalized symbol, appending `.us` if needed. The request supplies
no vendor key or brokerage account. This US equity and ETF path makes no entitlement, quota
or coverage guarantee. Runtime throttling and retry settings cannot establish vendor limits.

The adapter filters dates locally and includes both bounds. It rejects partial HTTP responses,
malformed headers, duplicate in-range dates and invalid in-range OHLCV. A null downloaded
payload returns no bars. Check expected sessions even when parsing succeeds. Keep source and
retrieval window with the result. The retained basis is `Unknown` even when prices resemble
another vendor's adjusted close. Do not relabel a fallback series to match a primary feed.

See the [request example](../start/common-workflows.md#3-retrieve-historical-prices),
[parser tests](../../tests/Meridian.Tests/Infrastructure/Providers/StooqHistoricalDataProviderTests.cs)
and [validation matrix](provider-validation-matrix.md) before making availability claims.

### Polygon historical stock aggregates

Daily acquisitions bind each page to the requested native ticker and return Batch Z evidence.
The hosted factory uses dated Security Master identifiers when available. The direct
intraday API supports 1, 5, 15 and 30 minutes and 1 and 4 hours. It returns split-adjusted
prices with window metadata. No raw accounting close, dividend adjustment, tick history
or shared intraday simulation capability follows from this endpoint.
See [acquisition and replay guidance](provider-validation-matrix.md#polygon-stock-aggregates).

### Polygon options observation admission

The provider verifies the native contract identity and terms before publishing an option.
An incomplete page walk or a quote missing a required side, size or timestamp prevents
publication. A measured zero is distinct from an absent observation. The quote retains
its own source times, feed labels, acquisition time and the provider request ID of its
snapshot page when supplied in a supported format. Daily close and previous close remain
separate from the last trade. No daily close supplies a missing trade price.

The Polygon options tests use synthetic responses. Live conformance remains unverified.

## Live execution manual override routes

This is the canonical route reference for live-execution manual overrides; it replaced the
retired operations-lane live-execution-controls page. The routes below are mapped by
[`ExecutionEndpoints`](../../src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.cs) as literal paths
under the execution route group. [`UiApiRoutes`](../../src/Meridian.Contracts/Api/UiApiRoutes.cs) also
declares matching constants, but the mapping does not use them.

| Method | Route | Result |
| --- | --- | --- |
| `POST` | `/api/execution/controls/manual-overrides` | Creates an `ExecutionManualOverride`; returns `201` on success or `400` when the request is invalid. |
| `POST` | `/api/execution/controls/manual-overrides/{overrideId}/clear` | Clears the identified override; returns `200` on success or `404` when it cannot be found. |

Creation requires `kind` and `reason`; optional scope fields are `symbol`, `strategyId`, `runId`,
`expiresAt`, and `correlationId`. Clearing accepts optional `reason` and `correlationId`.
Both operations require `ManageOrders` permission and a resolved authenticated actor (`401` when no
actor resolves), apply the mutation rate limit, and return `503` when operator controls are unavailable. Audit records retain
the actor and correlation metadata. These routes describe control operations; they do not confer
provider certification or establish live-trading readiness. Endpoint behavior and audit retention
are covered by
[`ExecutionGovernanceEndpointsTests`](../../tests/Meridian.Tests/Ui/ExecutionGovernanceEndpointsTests.cs).

## Evidence and Maintenance

The linked tests describe executable regression coverage; their presence is not a claim that a
particular run passed. Record the tested commit, results, and any required provider/session evidence
when making a readiness decision.

| Boundary | Inspectable regression evidence |
| --- | --- |
| Descriptor/interface parity, supported capabilities, and all direct adapter folders | [`ProviderCapabilityDescriptorCatalogTests`](../../tests/Meridian.Tests/Providers/ProviderCapabilityDescriptorCatalogTests.cs). |
| Hosted module registration and late credential/configuration gating | [`FredProviderModuleCompositionTests`](../../tests/Meridian.Tests/Application/Composition/FredProviderModuleCompositionTests.cs) and [`ProviderFactoryCredentialContextTests`](../../tests/Meridian.Tests/Infrastructure/Providers/ProviderFactoryCredentialContextTests.cs). |
| Historical request/response scope, secondary search, and corporate-action projection | [Provider-specific tests](../../tests/Meridian.Tests/Infrastructure/Providers/) and the per-family evidence links in the [generated adapter matrix](../source/generated/adapter-readiness-matrix.md). |
| Hosted brokerage exposure and exclusion of mapper-only experiments | [`HostedBrokerageGatewayRegistrationTests`](../../tests/Meridian.Tests/Execution/HostedBrokerageGatewayRegistrationTests.cs). |
| Manual override route consistency | [`test_live_execution_controls_route_consistency.py`](../../tests/scripts/test_live_execution_controls_route_consistency.py). |

When a capability changes, update the catalog/factory implementation, its contract tests, and the
[source-owned registry](../source/data/adapter-readiness.yml), then regenerate its matrix. Update
this reference for contract or interpretation changes. Retain implementation readiness, live-provider
validation, and operator acceptance as separate claims. Provider quotas, licensing, and commercial
entitlements must be checked against current provider terms and the configured account before use;
repository pacing defaults do not establish those allowances.

### Inspect a fixed-income input from the CLI

Run `Meridian --provider-capabilities --fixed-income-task Terms` to compare each
provider's adapter declaration and its supporting explanation. Use `--json` for
automation. Passing the option without a value lists the task names. This query
uses the same declarations as the Data workspace and includes unsupported rows,
including financial inputs for which every provider reports unsupported.
Account configuration, entitlement, connectivity and observation freshness are
unchecked by this offline command. The tenant-scoped matrix supplies connection
evidence when available.
