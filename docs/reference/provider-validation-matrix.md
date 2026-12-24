# Provider Validation Matrix

**Status:** canonical  
**Owner:** core-team  
**Reviewed:** 2026-12-16

**Last Updated:** 2026-12-16
**Scope:** Active Wave 1 provider confidence, checkpoint resumability, and Parquet Level 2 flush proof

This matrix is Meridian's active Wave 1 evidence gate. Every row must point to executable repo evidence, with bounded runtime evidence regenerated and attached from the validation run when a provider scenario cannot be closed from checked-in tests. The current signed DK1 evidence is the 2026-04-27 packet set recorded as `artifacts/provider-validation/_automation/2026-04-27/`. That packet set is not checked in to this repository (no files are tracked under `artifacts/provider-validation/`), so it cannot be inspected from source; the reviewer who relies on it must attach the retained copy; future date-stamped packets are current only for the run that produced them and need matching packet-bound sign-off before they can replace that evidence. Deferred providers stay out of the active gate even when they remain in the broader provider strategy.


For current per-family implementation state, owner, risk and next action, use the [adapter readiness registry](../source/data/adapter-readiness.yml) and its [generated matrix](../source/generated/adapter-readiness-matrix.md). [`provider-integration-status.md`](provider-integration-status.md) is an archived per-broker board kept for history.

## Polygon stock aggregates

[Massive Custom Bars](https://massive.com/docs/rest/stocks/aggregates/custom-bars)
defines inclusive Eastern dates, case-sensitive stock tickers, Unix millisecond window
starts and split adjustment. The historical sample starts at midnight Eastern. From
December 7, 2026, daily windows open at 21:00 Eastern on the preceding evening.
Intraday classification uses the window start and Eastern clock boundaries at 04:00,
09:30, 16:00, 20:00 and 21:00. Unclassified times remain unknown. Check early closes,
holidays and missing sessions against the relevant exchange calendar separately.

- Request the canonical symbol. Existing dated Polygon or Massive provider-symbol windows
  take precedence over a current alias. Gaps or ambiguous mappings prevent acquisition.
  With no mapping, the resolved alias or normalized ticker is the only available identity.
- Require a matching ticker, OK or DELAYED status and affirmative split adjustment on
  every page. Missing adjustment remains unknown and blocks admission. An explicit zero
  result count can accompany an omitted array. The result count checks the array before
  deduplication. The query count measures base minutes or days. An exhausted 50,000-input
  page without continuation requires a smaller request.
- A walk allows 64 pages, 16 MiB per page, 64 MiB total, 500,000 rows and 8,192 characters
  per continuation. Split larger requests by session. A failed walk returns no prefix.
  Invalid OHLC, absent or fractional volume and conflicting duplicates withhold the
  acquisition. Explicit zero volume is valid. A missing interval can reflect no qualifying trades.
- Use `AcquireDailyBarsAsync` and keep the receipt ID. The hosted store seals page metadata,
  response digests and the admitted daily digest. Use `RequireAttestedComplete` when retention
  is mandatory. Verify the receipt against stored bars before sealing a research working set.
  The working-set replay gate checks partition integrity separately. Neither gate proves
  point-in-time entitlement or execution-time availability.
- Use `AcquireIntradayBarsAsync` to keep page evidence in memory. The interval comes from the
  request path and checked start times. The response does not echo a duration. Preserve
  `DELAYED` status. Do not use these prices as raw fills or as evidence of real-time access.
  Composite intraday storage and execution simulation remain outside this adapter's contract.

[Pagination tests](../../tests/Meridian.Tests/Infrastructure/Providers/PolygonHistoricalPaginationTests.cs)
and [offline acquisition tests](../../tests/Meridian.Tests/Infrastructure/Providers/Simulation/PolygonAggregateIntegrityTests.cs)
exercise these rules with synthetic data. Live conformance remains unverified.

## Alpha Vantage intraday acquisition

`AlphaVantageHistoricalDataProviderTests` exercises the [intraday endpoint](https://www.alphavantage.co/documentation/#intraday) with synthetic HTTP responses. Historical access depends on subscription and instrument coverage. Each month consumes a separately paced request from the shared credential budget.

- Supply both inclusive instants to request the intersecting New York calendar months. The adapter accepts up to 12 months per call from January 2000. Split longer ranges at Eastern month boundaries. A single bound is rejected. Omit both for the provider's rolling full output.
- `GetIntradayBarsAsync` retains fully adjusted prices and extended hours by default. Use `AcquireIntradayAsync` with `AlphaVantageIntradayPolicy` for raw prices or regular hours and retain its result with the dataset. The price basis records the request, since the response does not certify adjustments. Regular hours enforce 09:30 inclusive to 16:00 exclusive Eastern, without holiday or early-close validation. Volume is the reported nonnegative whole count, including explicit zero. No adjusted volume is inferred.
- The adapter checks symbol, interval, full output and Eastern zone before interpreting wall times. It rejects ambiguous or nonexistent times, duplicate keys, wrong months, inconsistent OHLC, missing or unrepresentable volume and malformed collections. A present empty series is valid. Provider failures stop the acquisition without returning partial bars.
- Window evidence includes the retrieval instant, source zone, received and retained counts and first and last retained UTC observations. Failure data includes `FailedWindow` and `ValidatedWindows` for decoded provider, JSON and HTTP request failures. Evidence is returned in memory. It cannot establish that every scheduled bar was published or that an adjustment was known at simulation time.

### Downstream boundary

The adapter returns SDK `IntradayBar` values. No production caller currently routes this method into historical backfill. `JsonlBackfillBarWriter` stores `HistoricalBar`, and `CrossSourceBackfillReconciliationService` indexes by session date. Mapping multiple intraday rows to that key would lose distinct timestamps. The composed strategy and backtest engine consume historical bar events. `BarMidpointFillModel` and `ParticipationBudget` also use `HistoricalBar`. This acquisition path therefore changes no persisted history, strategy inputs, fills or accounting. Future replay integration must preserve UTC bar identity, interval, policy and window evidence and establish when each bar became available before simulating execution.

## Legend

- ✅ Closed with executable repo evidence
- ⚠️ Bounded: meaningful evidence exists, but at least one vendor or runtime condition remains manual

Evidence note: a ✅ row whose offline/CI evidence is mock-, fixture-, or simulator-based is **synthetic-verified** (see [provider evidence labels](../ai/solo-developer-workflow.md#provider-evidence-labels)). It is not **live-verified** and is not production certification; without a recorded live run the live status is `live-untested`. Where a row says live/manual evidence is "Not required", that scopes the claim to synthetic verification.

## Wave 1 Matrix

The Wave 1 runner derives provider and cross-cutting test filters from the same inventories it emits as evidence. Each test step writes a fresh TRX file and records executed/passed counts plus passed matches for every claimed suite or scenario. Missing or malformed results, zero matched tests, missing evidence anchors, failures, skipped tests and explicit run-level errors fail the step even if the process exits zero. Build and test steps rerun on every invocation; checkpoints retain run status but do not substitute old assemblies or counts for current proof. Resumed invocations regenerate summary and packet artifacts. The Parquet suites run from `tests/Meridian.Storage.Tests`, which compiles them; every other suite runs from `tests/Meridian.Tests`. The runner's inventories (`scripts/dev/run-wave1-provider-validation.ps1`) cover the Alpaca, Robinhood, Yahoo, checkpoint, TradeStation execution and Parquet rows only. The IBKR execution/readiness parity row below is not in those inventories, so the primary command does not run its evidence; run its suites separately with `dotnet test --filter`.

| Scope | Offline / CI evidence | Manual / runtime evidence | Status | Bounded by |
| --- | --- | --- | --- | --- |
| Alpaca core provider confidence | `AlpacaBrokerageGatewayTests`, `AlpacaCorporateActionProviderTests`, `AlpacaCredentialAndReconnectTests`, `AlpacaHistoricalDataProviderTests` (capability surface, deterministic throttling counter, degraded response posture), `AlpacaMessageParsingTests`, `AlpacaQuotePipelineGoldenTests`, `AlpacaQuoteRoutingTests`, `ProviderFactoryCredentialContextTests` (APCA alias + DI/factory credential path), `ExecutionGovernanceEndpointsTests.AlpacaExecutionPath_SubmitsOrderThroughStableExecutionSeam` | Not required for the active Wave 1 claim; DK1 packet-bound operator sign-off fields (`status`, `signedOwners`, `missingOwners`, `validForDk1Exit`) remain required when regenerating runtime evidence | ✅ | n/a |
| Robinhood supported surface | `RobinhoodBrokerageGatewayTests`, `RobinhoodMarketDataClientTests`, `RobinhoodHistoricalDataProviderTests`, `RobinhoodSymbolSearchProviderTests`, `HostedBrokerageGatewayRegistrationTests`, `ExecutionGovernanceEndpointsTests.RobinhoodExecutionPath_SubmitsOrderThroughStableExecutionSeam` | Bounded broker-session scenarios (`auth-session`, `quote-polling`, `order-submit-cancel`, `throttling-reconnect`) must be regenerated or attached for the review run; the old `artifacts/provider-validation/robinhood/2026-04-09/` packet is not retained in the current repo | ⚠️ | Unofficial API plus manual broker-session and runtime requirements |
| Yahoo historical and fallback confidence | `YahooFinanceHistoricalDataProviderTests`, `YahooFinanceIntradayContractTests`, `ProviderCapabilityDescriptorCatalogTests.Scenario_UnsupportedYahooStreaming_RuntimeCatalogKeepsHistoricalFallbackOnly` | Not required for the active Wave 1 claim; DK1 packet-bound operator sign-off fields (`status`, `signedOwners`, `missingOwners`, `validForDk1Exit`) remain required when regenerating runtime evidence; existing live Yahoo integration suites are optional developer reference only | ✅ | Streaming is unsupported by design; descriptor coverage pins Yahoo to historical/fallback only so it cannot be promoted accidentally. |
| Checkpoint reliability | `BackfillStatusStoreTests`, `ParallelBackfillServiceTests`, `GapBackfillServiceTests`, `CheckpointEndpointTests` | Not required; the Wave 1 claim is closed in repo tests | ✅ | n/a |
| TradeStation execution evidence reconciliation slice | `PaperSessionReplayTests.TradeStationExecutionSlice_CreateUpdateCancelAndFillReconciliation_ProducesDeterministicCanonicalEvidence`, `PaperSessionReplayTests.TradeStationExecutionSlice_DelayedOutOfOrderEvents_RemainsIdempotentAndDeterministic` | Not required; this row is repo-closed evidence for create/update/cancel plus delayed/out-of-order fill reconciliation determinism into canonical execution evidence | ✅ | n/a |
| Parquet L2 flush behavior | `ParquetStorageSinkTests`, `ParquetConversionServiceTests` | Not required; the Wave 1 claim is closed in repo tests | ✅ | n/a |
| Execution/readiness parity slice (IBKR-focused contract stability) | `IBBrokerageGatewayTests.ConnectAsync_AfterReconnect_RehydratesSessionAndAllowsOrderLifecycleToContinue`, `IBBrokerageGatewayTests.GetPositionsAsync_MapsPositionCallbacks`, `TradingOperatorReadinessServiceTests.GetAsync_AfterRestart_ShouldPreserveReplayParityAndExecutionAuditEvidence` | Use run-date replay/session artifacts only when validating with a live broker gateway; CI closes the canonical projection stability contract for auth/session refresh, position snapshots, and replay-readiness reconstruction | ✅ | n/a |


## Readiness/Inbox regression evidence index (provider-impacting changes)

Use this compact index when a provider change can affect trading-readiness posture, operator-inbox projection, or endpoint dependency assumptions.
Each run must link the provider packet set to readiness/inbox verification results and operator sign-off state before promotion review.

| Evidence lane | Required artifact(s) | Verification outcome to record | Operator sign-off status |
| --- | --- | --- | --- |
| Provider validation baseline | `artifacts/provider-validation/_automation/<yyyy-mm-dd>/wave1-validation-summary.json` | Record `status` plus provider-row pass/bounded deltas for the changed adapter(s). | Mark `pending` until packet + endpoint checks are attached. |
| DK1 parity packet | `artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-pilot-parity-packet.json` | Record packet `status` (`ready-for-operator-review` or blocked) and any trust-gate blockers tied to provider changes. | Mark `review-ready` only when packet status is ready and blockers are explained. |
| Trading readiness projection compatibility | `GET /api/workstation/trading/readiness` snapshot (or endpoint test evidence) + contract packet (`artifacts/contract-review/<yyyy-mm-dd>/contract-review-packet.json`) | Confirm projection compatibility for shared readiness fields (`OverallStatus`, `SnapshotVersion`, `AcceptanceGates`, `EvidenceCompleteness`) and note pass/fail. | Mark `pending` if compatibility is unresolved or endpoint assumptions drift. |
| Operator inbox dependency assumptions | `GET /api/workstation/operator/inbox` snapshot (or endpoint test evidence) + linked readiness work-item mapping evidence | Confirm inbox blockers/severity/routing remain aligned with readiness acceptance gates for affected provider/account scopes. | Mark `pending` if inbox/readiness alignment is incomplete. |
| DK1 operator approval | `artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-operator-signoff.json` | Record `validForDk1Exit`, `signedOwners`, and missing owners tied to the same run-date packet set. | Mark `signed` only when `validForDk1Exit=true` and required owners are present. |

Regression index rule (release and promotion decisions only): when a provider-impacting change is being considered for **promotion or release**, it is promotion-eligible only when all five rows are linked to the same run date and no row remains in `pending` status. This is not a gate on ordinary development PRs; those follow the verification tiers in [`docs/ai/solo-developer-workflow.md`](../ai/solo-developer-workflow.md) and need only the evidence for their tier, with a missing live credential recorded as `live-untested` rather than as a blocker.

Evidence labels apply to the promotion decision as follows: `synthetic-verified` (deterministic fixtures or simulators) supports development acceptance but is not live evidence; `live-verified` requires an authorized run against the real provider with a dated record held privately by the owner and is the label a promotion to live use depends on; `live-untested` and `unsupported` must be stated as such and never promoted without the evidence they name.

## 2026-05-20 focused Robinhood polling hardening

Focused validation on 2026-05-20 added offline coverage for the Robinhood quote-polling boundary:
crossed/invalid quotes are rejected before collector publication, unauthorized-token failures surface
through redacted diagnostics, and the polling adapter tracks lifecycle state, last successful API call,
last message time, consecutive poll failures, and data-quality rejection counts. This improves the
repo-closed part of the Robinhood row while preserving its bounded runtime status.

Evidence anchors for this run date:

- `src/Meridian.Infrastructure/Adapters/Robinhood/RobinhoodMarketDataClient.cs`
- `tests/Meridian.Tests/Infrastructure/Providers/RobinhoodMarketDataClientTests.cs`
- [`archive/docs/providers/provider-confidence-baseline.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/provider-confidence-baseline.md)


## 2026-05-19 focused execution-provider validation artifacts

Focused validation on 2026-05-19 added executable coverage for Tradier-style account/position sync, options order placement lifecycle under partial-fill progression, and negative-path failover posture verification for rate-limit (`429`) plus transient broker failures. Current coverage also ties Tradier canonical order-status mapping into the reconciliation path so partial-fill divergence remains visible until the final fill brings the broker and local portfolio back into agreement. Evidence is now closed in-repo via `TradierExecutionReconciliationTests` instead of requiring standalone runtime packet notes for those scenarios.

Artifacts and evidence anchors for this run date:

- `tests/Meridian.Tests/Execution/TradierExecutionReconciliationTests.cs`
- `docs/reference/provider-validation-matrix.md` (this update)

## Finnhub stock candles

`FinnhubHistoricalDataProviderTests` exercises [stock/candle](https://finnhub.io/docs/api/stock-candles) with synthetic responses. Live entitlements and venue coverage remain unverified. Candle authentication uses the existing `X-Finnhub-Token` header. The endpoint does not echo a native symbol, so the normalized request symbol is the only instrument identity available.

- Daily requests retain the provider's split-adjusted prices and reported volume. No separate raw prices or adjusted volume are inferred. The daily methods use inclusive UTC dates and default to one year ending on the selected end date.
- `GetIntradayBarsAsync` returns raw prices for 1, 5, 15, 30 or 60 minutes. Use the daily methods for daily observations. Weekly and monthly resolutions are unsupported by this intraday path. The default range is 30 days ending at the supplied end or now.
- Request up to 12 UTC calendar months per call. Each intersecting month uses a separately paced request with inclusive Unix-second bounds. A fractional start rounds up and a fractional end rounds down. Adjacent requests have no overlapping seconds. `AcquireIntradayAsync` also returns the price basis, bounds, retained counts and explicit `no_data` windows. This in-memory evidence cannot prove every expected trade or bar was published.
- An `ok` response requires nonempty, equal-length numeric timestamp, OHLC and volume arrays. Zero is a valid reported count. Missing, negative, fractional and overflowing volumes fail the acquisition. Whole counts written with trailing decimal zeros are accepted. Duplicate observations with matching values collapse, while conflicting timestamps or daily session values fail. A response containing only unrelated dates cannot establish no data.
- Any failed month prevents release of earlier bars. Provider exceptions identify the failed window and previously validated windows. Cancellation stops traversal. The intraday results remain SDK bars. The daily storage and reconciliation path uses session dates and must not collapse raw intraday observations into that identity or compare them directly with split-adjusted prices.

## Primary Validation Command

Run the Wave 1 command matrix with:

```powershell
./scripts/dev/run-wave1-provider-validation.ps1
```

The script writes:

- `artifacts/provider-validation/_automation/<yyyy-mm-dd>/wave1-validation-summary.json`
- `artifacts/provider-validation/_automation/<yyyy-mm-dd>/wave1-validation-summary.md`
- `artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-pilot-parity-packet.json`
- `artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-pilot-parity-packet.md`

When operator owners approve DK1 exit, pass the signed review packet through
`-OperatorSignoffPath artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-operator-signoff.json`.
The regenerated DK1 packet records `operatorSignoff.status`, `signedOwners`, `missingOwners`,
approval timestamps, and owner rationales so the cockpit readiness lane can distinguish pending,
partial, and signed operator review.

Each generated summary now restates the active provider rows, the DK1 pilot replay/sample set,
the cross-cutting checkpoint and Parquet closures, and the deferred-provider inventory so the
automation output matches the authoritative Wave 1 posture described in this matrix.

The DK1 sample-set contract is maintained in [`dk1-pilot-parity-runbook.md`](../status/evidence/dk1-pilot-parity-runbook.md)
and emitted as `pilotReplaySampleSet` in the generated JSON summary. The DK1 packet generator
validates those required samples, links the trust-rationale mapping and baseline-threshold review
documents, records OpenFIGI/EDGAR `searchDependencyReview` governance, checks those documents
for the required DK1 reason codes, payload fields, threshold metrics, FP/FN review markers, and provider-matrix anchors, then reports whether the packet is
`ready-for-operator-review` or blocked by missing or incomplete evidence. The current 2026-04-27
packet is signed and valid for DK1 exit. Future DK1 reviews must use a freshly generated
`artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-pilot-parity-packet.json` packet plus
its bound operator sign-off file before replacing that signed evidence.


## Promotion Checklist Requirement (Paper + Live Enablement)

Before enabling any broker for **paper** or **live** workflows, all four checks must be green in workstation/provider readiness:

1. **Contract compatibility validation** (`artifacts/contract-review/<yyyy-mm-dd>/contract-review-packet.json` with `readyForCadenceReview=true`).
2. **Focused adapter tests** (provider row evidence captured in the active Wave 1/DK packet).
3. **Replay evidence generation** (consistent replay verification for the active paper session).
4. **Degradation calibration output** (`provider-validation-evidence-bundle.json` posture `candidate-approved`).

If any check fails, promotion enablement is blocked and operator surfaces must show explicit blockers.

## Pass/Fail Criteria

- **Pass:** all four checklist checks are true and no provider-promotion blockers are emitted.
- **Fail:** one or more checks are false; paper/live enablement must remain disabled until evidence is regenerated under `artifacts/provider-validation/_automation/<yyyy-mm-dd>/` (and `artifacts/contract-review/<yyyy-mm-dd>/` for contract compatibility).

## Notes

- Robinhood remains polling-oriented and unofficial. Do not describe it as websocket-validated.
- Yahoo is active only as a historical and fallback provider row for Wave 1.
- Deferred providers are tracked as deferred families in the [adapter readiness registry](../source/data/adapter-readiness.yml); every deferred entry must retain an explicit owner, rationale, and revisit point. This page has no separate deferred-provider table.

## 2026-06-30 ingestion test posture clarification

Use this clarification when summarizing Meridian data-ingestion coverage. A provider with no
dedicated provider-specific test file may still have executable evidence through shared contract,
parser, credential, or reconciliation suites; that evidence is narrower than full runtime readiness.

| Coverage bucket | Current evidence | Remaining gap |
| --- | --- | --- |
| Core ingestion durability | `WriteAheadLogTests`, `WriteAheadLogCorruptionModeTests`, `WriteAheadLogFuzzTests`, `WalEventPipelineTests`, `DualPathEventPipelineTests`, `EventPipelineTests`, `EventPipelineMetricsTests`, `EventPipelineTracePropagationTests`, and `TierMigrationServiceTests` cover WAL durability, corruption handling, pipeline replay, tracing/metrics, verified hot-to-warm tier rollover, checksum-gated source deletion, cancellation-preserved evidence, fail-closed migration parallelism validation, retention planning, tier statistics, and target-tier classification. | Keep broad CI evidence current when WAL, pipeline, or storage-tier migration contracts change. |
| Backfill orchestration | `BackfillWorkerServiceTests`, `ParallelBackfillServiceTests`, `GapBackfillServiceTests`, `BackfillCostEstimatorTests`, `AutoGapRemediationServiceTests`, `BackfillStatusStoreTests`; the cost-estimator suite covers preview-time adaptive partition plans for intraday and multi-year daily ranges plus duplicate-symbol cost normalization, `ParallelBackfillServiceTests` covers runtime execution of bounded adaptive partitions and duplicate-symbol execution suppression, and the auto-remediation suite covers duplicate suppression, transient retry, deterministic same-window multi-symbol gap-scan batching, SLA tier classification, retained same-business-day owner-assignment metadata, and queryable overdue/completed SLA status snapshots for critical downstream workflow alerts. | Operator-facing cross-provider remediation SLA now has retained execution-history metadata and status projection, but complete provider-governance workflow enforcement, timer ownership, and escalation dashboards remain broader than the backfill unit suites. |
| Data quality and cross-provider comparison | `DataFreshnessSlaMonitorTests`, `DataFreshnessSlaMonitorMarketHoursTests`, `SlaStatusSnapshotTests`, `LiquidityProfileTests`, `PriceContinuityCheckerTests`, `GapAnalyzerTests`, `SequenceErrorTrackerTests`, `CompletenessScoreCalculatorTests`, `AnomalyDetectorTests`, `DataQualityMonitoringServiceTests`, `LatencyHistogramTests`, `CrossProviderComparisonServiceTests`, and `CrossSourceBackfillReconciliationServiceTests` cover freshness, SLA posture, liquidity thresholds, continuity, gaps, sequence errors, completeness, anomaly, latency, trade price/volume plus quote bid/ask discrepancy signals, and bounded daily backfill price/volume drift, missing-session, symbol-mismatch contamination, missing-evidence, provider-error, closure-decision, ordered review-symbol, and cancellation evidence across providers. | Deterministic discrepancy signals, bounded daily backfill reconciliation, symbol-scoped evidence filtering, missing-evidence closure blocking, and explicit closure posture are covered; adaptive storage partitioning and complete cross-provider remediation SLA enforcement remain broader than these data-quality unit suites. |
| Failover and health scoring | `ProviderDegradationScorerTests`, `ProviderDegradationCalibrationTests`, `StreamingFailoverServiceTests`, `FailoverAwareMarketDataClientTests`, `StreamingFailoverServiceResilienceTests`, and `FailoverEndpointTests` cover score composition, threshold-crossing degraded/recovered events, normalized provider-identity aggregation across health/latency/error signals, latency-only provider score discovery, request-only provider degradation from severe latency/error telemetry, calibration governance, recent-window latency SLA routing, stale latency spike decay, latency-aware backup candidate selection, latency-gated primary recovery, routing fallback, and endpoint posture. | Calibration promotion remains packet-bound, and cross-provider SLA enforcement is still broader than the scorer/failover unit suites. |
| Primary runtime providers | Alpaca, Polygon, IBKR, NYSE, and Robinhood have dedicated provider tests covering brokerage, parsing, subscriptions, historical data, or runtime guidance slices; `ProviderCapabilityDescriptorCatalogTests` pins the Robinhood runtime descriptor contracts for streaming, historical, symbol search, options, and brokerage capability claims, while `HostedBrokerageGatewayRegistrationTests` pins the hosted Robinhood gateway and account/portfolio/activity sync registration surface. | NYSE entitlement/session evidence and Robinhood manual broker-session evidence remain bounded runtime dependencies. |
| Free-tier backfill providers | The per-provider contract classes in [`FreeProviderContractTests.cs`](../../tests/Meridian.Tests/Infrastructure/Providers/FreeProviderContractTests.cs) (`StooqProviderContractTests`, `YahooFinanceProviderContractTests`, `AlphaVantageProviderContractTests`, `FinnhubProviderContractTests`, `TiingoProviderContractTests`, `FredProviderContractTests`, `TwelveDataProviderContractTests`, `NasdaqDataLinkProviderContractTests`), the per-provider parsing classes in [`FreeHistoricalProviderParsingTests.cs`](../../tests/Meridian.Tests/Infrastructure/Providers/FreeHistoricalProviderParsingTests.cs) (`TwelveDataParsingTests`, `StooqParsingTests`, `FinnhubParsingTests`, `NasdaqDataLinkParsingTests`, `FredParsingTests`, `AlphaVantageParsingTests`), `AdditionalProviderContractTests`, `TwelveDataNasdaqProviderContractTests`, `AlphaVantageHistoricalDataProviderTests`, `AlphaVantageCorporateActionProviderTests`, `FinnhubHistoricalDataProviderTests`, `FinnhubCorporateActionProviderTests`, `TiingoHistoricalDataProviderTests`, `TiingoCorporateActionProviderTests`, `TwelveDataHistoricalDataProviderTests`, `TwelveDataCorporateActionProviderTests`, `StooqHistoricalDataProviderTests`, `FredHistoricalDataProviderTests`, `NasdaqDataLinkHistoricalDataProviderTests`, `NasdaqDataLinkSymbolSearchProviderTests`, `NasdaqDataLinkCorporateActionProviderTests`, `ProviderFactoryCredentialContextTests`, and `ProviderCapabilityDescriptorCatalogTests` cover deterministic historical parsing, ordering, credential wiring, Finnhub `stock/candle` daily and intraday request shape, Finnhub dividend/split endpoint projection, Twelve Data `time_series` request shape, Stooq EOD CSV request shape, FRED economic-series request shape, Nasdaq Data Link dataset request/search shape, intraday request-shape behavior, adjusted EOD field handling, Alpha Vantage, Nasdaq Data Link, Tiingo adjusted-series dividend/split projection, Twelve Data fundamentals dividend/split projection, selected rate-limit/error shapes, Yahoo historical/fallback-only runtime descriptor posture, and fail-closed runtime capability claims for AlphaVantage, Finnhub, Fred, NasdaqDataLink, Stooq, Tiingo, TwelveData, and YahooFinance. | These are not provider-specific streaming or search-quality suites. Yahoo has explicit fail-closed descriptor coverage rather than a streaming provider; apart from Alpha Vantage, Finnhub, Nasdaq Data Link, Tiingo direct adjusted-series dividend/split adapter evidence, and Twelve Data paid-plan fundamentals dividend/split adapter evidence, do not present them as production-grade provider corporate-action parity. |
| Symbol search and reference mapping | `SymbolSearchServiceTests`, `BaseSymbolSearchProviderTests`, `OpenFigiClientTests`, `OpenFigiClientAmbiguityTests`, `EdgarSymbolSearchProviderTests`, `RobinhoodSymbolSearchProviderTests`, `FinnhubSymbolSearchProviderTests`, `AlphaVantageSymbolSearchProviderTests`, `FredSymbolSearchProviderTests`, `TiingoSymbolSearchProviderTests`, `TwelveDataSymbolSearchProviderTests`, `NasdaqDataLinkSymbolSearchProviderTests`, and `ProviderCapabilityDescriptorCatalogTests` provide deterministic parsing, projection, request-shape, malformed-row filtering, non-positive-limit no-call guarding at both service fanout and direct secondary-provider boundaries, exact-symbol rank promotion, provider-source attribution for sparse rows, provider-consensus tie-breaking, exchange-preferred OpenFIGI ambiguity ordering/enrichment, credential-gating, FRED economic-series search, Nasdaq Data Link dataset-code search, and runtime descriptor evidence for the active symbol-search adapters that implement the shared provider contract. | Search ambiguity is now bounded by shared exact-match and consensus tie-breaking, and DK1 `searchDependencyReview` now represents OpenFIGI/EDGAR search dependency governance; vendor uptime/rate telemetry and provider-specific secondary ranking quality remain thin, and Alpha Vantage, FRED, Nasdaq Data Link, Tiingo, and Twelve Data add credential-gated secondary coverage but do not close full secondary-provider parity. |
| Brokerage gateway experiments | `TradierExecutionReconciliationTests`, `TradierCanonicalMappersTests`, `TradeStationPayloadMappersTests`, `ProviderCapabilityDescriptorCatalogTests.Scenario_BrokerageExperimentGate_MapperOnlyBrokersDoNotAdvertiseRuntimeDescriptors`, `HostedBrokerageGatewayRegistrationTests.Scenario_BrokerageExperimentGate_TradierAndTradeStationRemainUnregisteredUntilConcreteGatewaysExist`, and the TradeStation paper-session reconciliation slice cover deterministic mapping, reconciliation evidence, fail-closed runtime capability descriptors, and hosted-runtime registration guardrails, including the Tradier mapped-status-to-reconciliation partial-fill scenario. | Tradier and TradeStation do not yet have full dedicated brokerage-gateway lifecycle suites and remain experimental or execution-slice evidence, not production-supported broker readiness. |
| Corporate actions | `AlpacaCorporateActionProviderTests`, `AlphaVantageCorporateActionProviderTests`, `FinnhubCorporateActionProviderTests`, `NasdaqDataLinkCorporateActionProviderTests`, `TiingoCorporateActionProviderTests`, `TwelveDataCorporateActionProviderTests`, and `PolygonCorporateActionFetcherTests` provide direct provider evidence for dividends/splits or retained corporate-action fetch paths; Edgar and Security Master command paths provide partial reference-data/corporate-action support; `ProviderCapabilityDescriptorCatalogTests` keeps catalog-registered inventory/backfill providers and the EDGAR symbol-search descriptor from advertising corporate-action readiness without dedicated `ICorporateActionProvider` implementations. | Corporate-action support beyond Alpaca, Polygon, Alpha Vantage adjusted-daily dividends/splits, Finnhub dividend/split endpoints, Nasdaq Data Link dataset dividends/splits, Tiingo adjusted-EOD dividends/splits, Twelve Data paid-plan fundamentals dividends/splits, and partial Edgar/Security Master paths remains template-only or inventory-level for most adapters. |

## 2026-05-20 capability-claim parity + deterministic data-shape audit

The following audit reconciles current capability claims versus deterministic data-shape compatibility for the requested provider set:
Finnhub, NYSE, Edgar, OpenFigi, YahooFinance, Tradier, TwelveData, AlphaVantage, Tiingo, Stooq, Fred, and NasdaqDataLink.

| Provider | Capability-claim parity posture | Deterministic data-shape compatibility posture | Evidence anchor |
| --- | --- | --- | --- |
| Finnhub | Backfill + symbol-search + partial corporate-action supported through credential-gated adapters | JSON parse and contract fixtures enforce stable bar parsing; dedicated provider tests pin `stock/candle` daily and intraday request shape, local date/window filtering, no-data handling, missing-key no-call behavior, Retry-After rate-limit state, symbol-search projection, client-side filter behavior, dividend/split corporate-action projection, and partial endpoint failure handling | `FinnhubProviderContractTests`, `FinnhubParsingTests`, `FinnhubHistoricalDataProviderTests`, `ProviderFactoryCredentialContextTests`, `FinnhubSymbolSearchProviderTests`, `FinnhubCorporateActionProviderTests` |
| NYSE | Deferred from active Wave 1 closure; retained as provider inventory/runtime lane | Message/csv parser and pipeline tests lock schema, exchange-code mapping, and publication flow | `NYSEMessageParsingTests`, `NyseNationalTradesCsvParserTests`, `NyseMessagePipelineTests` |
| Edgar | Security Master/symbol-search inventory support | Parser coverage validates ticker-entry extraction, malformed payload handling, and ingest projections | `EdgarSymbolSearchProviderTests` |
| OpenFigi | Symbol mapping/search support | Recorded-response contract tests validate mapping/search parse determinism; dedicated ambiguity tests pin exchange-scoped mapping request shape, query filter narrowing fields, API-key header routing, exchange-preferred mapping/enrichment, and cancellation no-call behavior | `OpenFigiClientTests`, `OpenFigiClientAmbiguityTests` |
| YahooFinance | Active Wave 1 historical + fallback row | Historical/intraday contract suites lock fallback bar-shape expectations; daily-bar tests pin split evidence to declared split events (never the adjclose/close ratio), exchange-local event-to-session association, and fail-closed rejection of invalid or conflicting events | `YahooFinanceHistoricalDataProviderTests`, `YahooFinanceIntradayContractTests` |
| Tradier | Execution reconciliation support path (not active Wave 1 provider row) | Deterministic execution evidence, mapped order-status transitions, out-of-order handling, and partial-fill reconciliation are covered in focused execution suites | `TradierExecutionReconciliationTests`, `TradierCanonicalMappersTests` |
| TwelveData | Backfill inventory support plus partial symbol-search and corporate-action support through credential-gated adapters | Stubbed-response parsing tests validate success/error/empty payload handling; dedicated provider tests pin `time_series` query shape, string OHLCV parsing, local date filtering, credential-gated no-call behavior, API-body error semantics, Retry-After rate-limit state, `/symbol_search` request shape, client-side filter behavior, status-error handling, details projection, and paid-plan fundamentals `/dividends` plus `/splits` corporate-action projection with partial-endpoint failure handling | `TwelveDataParsingTests`, `TwelveDataNasdaqProviderContractTests`, `TwelveDataHistoricalDataProviderTests`, `TwelveDataSymbolSearchProviderTests`, `TwelveDataCorporateActionProviderTests`, `ProviderFactoryCredentialContextTests`, `ProviderCapabilityDescriptorCatalogTests` |
| AlphaVantage | Backfill inventory support + partial symbol-search and corporate-action adapter support (explicitly credential/enable gated) | Contract + parser tests validate rate-limit and error-shape behavior; dedicated provider tests validate intraday request shape, interval normalization, health-check gating, body-level throttling response handling, keyword symbol-search request/projection/filter behavior, and direct `ICorporateActionProvider` projection of adjusted-daily dividend amount/split coefficient payloads | `AlphaVantageProviderContractTests`, `AlphaVantageParsingTests`, `AdditionalProviderContractTests`, `AlphaVantageHistoricalDataProviderTests`, `AlphaVantageSymbolSearchProviderTests`, `AlphaVantageCorporateActionProviderTests`, `ProviderCapabilityDescriptorCatalogTests` |
| Tiingo | Backfill inventory support + partial symbol-search and corporate-action adapter support | Contract tests + factory credential-path tests keep adapter eligibility deterministic; dedicated provider tests validate token routing, dotted-ticker normalization, adjusted EOD fields, health checks, Retry-After rate-limit state, Tiingo utilities symbol-search request/projection/filter behavior, and direct `ICorporateActionProvider` projection of Tiingo `divCash`/`splitFactor` payloads with distinct missing / neutral / invalid / conflicting outcomes; fail-closed historical admission (malformed dates, missing volume, conflicting duplicate sessions, partial HTTP responses); split evidence is the declared `splitFactor` only, never the adjusted-to-raw ratio | `TiingoProviderContractTests`, `AdditionalProviderContractTests`, `ProviderFactoryCredentialContextTests`, `TiingoHistoricalDataProviderTests`, `TiingoSymbolSearchProviderTests`, `TiingoCorporateActionProviderTests`, `ProviderCorporateActionObservationTests`, `ProviderCapabilityDescriptorCatalogTests` |
| Stooq | Backfill inventory support | CSV parser tests validate stable row-to-bar conversion and empty dataset handling; dedicated provider tests pin no-credential availability, EOD CSV query shape, dotted-symbol normalization, local date filtering, invalid-OHLC row skipping, disposal no-call behavior, and Retry-After rate-limit state | `StooqProviderContractTests`, `StooqParsingTests`, `StooqHistoricalDataProviderTests` |
| Fred | Backfill inventory support plus partial economic-series discovery | Parser/credential tests validate deterministic failure surface when key/shape is invalid; dedicated provider tests pin economic-series query shape, synthetic OHLC mapping, missing-value skipping, missing-key no-call behavior, GDP availability probe shape, Retry-After rate-limit state, FRED `series/search` request shape, series projection, client-side economic-series filters, error-body handling, credential-gated no-call behavior, and exact-series details projection | `FredParsingTests`, `ProviderFactoryCredentialContextTests`, `FredHistoricalDataProviderTests`, `FredSymbolSearchProviderTests`, `ProviderCapabilityDescriptorCatalogTests` |
| NasdaqDataLink | Backfill inventory support + partial symbol-search and corporate-action adapter support | Provider-factory credential/context tests verify deterministic inclusion and credential wiring; dedicated provider tests pin dataset URL shape, optional query-key behavior, dotted-symbol normalization, adjusted-column mapping, health metadata probe shape, Retry-After rate-limit state, credential-gated dataset search request/projection/filter behavior, and direct `ICorporateActionProvider` projection of dataset `Ex-Dividend`/`Split Ratio` payloads | `ProviderFactoryCredentialContextTests`, `NasdaqDataLinkParsingTests`, `TwelveDataNasdaqProviderContractTests`, `NasdaqDataLinkHistoricalDataProviderTests`, `NasdaqDataLinkSymbolSearchProviderTests`, `NasdaqDataLinkCorporateActionProviderTests`, `ProviderCapabilityDescriptorCatalogTests` |

### Unresolved items (owner + risk + defer rationale)

| Item | Owner | Risk | Defer rationale |
| --- | --- | --- | --- |
| NYSE runtime entitlement/session evidence remains outside active Wave 1 closure | `@provider-infra` + `@ops-readiness` | False-positive readiness claims if parser-only confidence is mistaken for runtime-feed confidence | Wave 1 closure is intentionally limited to Alpaca/Robinhood/Yahoo; NYSE remains explicit deferred inventory while entitlement and runtime evidence lanes mature |
| Tradier capability row is execution-focused and not yet normalized into an always-on provider matrix row | `@execution-reliability` | Claim drift between execution evidence and provider-row wording | Current closure requirement is execution reconciliation determinism; broader provider-row governance is deferred to next matrix expansion to avoid changing Wave 1 scope mid-gate |
| OpenFigi + Edgar runtime dependency characteristics are represented in DK1 `searchDependencyReview`, but live rate/uptime/vendor-policy telemetry is not packet input yet | `@security-master` + `@provider-infra` | Symbol-search quality can still degrade between packet runs if vendor availability or policy changes | Current DK1 packet now records static search-dependency governance and evidence anchors; live telemetry, SLA history, and vendor-policy capture remain deferred until packet inputs accept runtime search metrics |


## Unified automation and promotion posture

Use `./scripts/dev/run-provider-validation-evidence-bundle.ps1` to generate:
- `wave1-validation-summary.json`
- `dk1-pilot-parity-packet.json`
- `dk1-operator-signoff.json`
- `provider-degradation-governance.json` (when `-CalibrationInput` is provided)
- `provider-validation-evidence-bundle.json`

The evidence bundle standardizes schema and emits promotion posture (`candidate-approved`, `candidate-rejected`, or `not-run`) with baseline-versus-candidate kernel metadata.
Bundle outputs are written under the same date-scoped automation root (`artifacts/provider-validation/_automation/<yyyy-mm-dd>/`) so provider-validation summaries, DK1 packet/sign-off outputs, and degradation governance evidence remain in one canonical artifact structure.

Promotion checklist and rollback triggers are authoritative in [`archive/docs/operations/provider-degradation-calibration.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/operations/provider-degradation-calibration.md); this matrix requires those checks for any DK1 promotion decision. The 2026-09-11 archive cleanup (`982eea2d`) removed that file from the tree and no maintained replacement exists yet; the link is its last version.
