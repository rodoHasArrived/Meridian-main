# Universal Provider Connectivity: Assessment, Target Architecture and Roadmap

**Status:** active assessment; the implemented slice is described in
[declarative connectors](../development/declarative-connectors.md)
**Owner:** core-team
**Reviewed:** 2026-12-22
**Baseline:** `origin/main` at `052b5b5e` (first assessment); batch 7 at `d762cf7e`

This document records an evidence-based assessment of how Meridian integrates external financial
providers, the opportunities found, the alternatives considered, the target architecture, what the
first implementation batch delivered and what remains. Items under "Roadmap" are proposals, not
completed functionality.

## 1. Current architecture (verified in source)

| Area | Evidence | Assessment |
| --- | --- | --- |
| Provider contracts | `IHistoricalDataProvider` (`src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs`), `IMarketDataClient`, `ISymbolSearchProvider`, `ICorporateActionProvider`, `IOptionsChainProvider`, `IAccountingSystemProvider`, `ITradingCalendarProvider`, `IProviderDataReadService` in `src/Meridian.ProviderSdk/` | Capability-shaped, typed, cancellation-aware. Read and consequential operations are already separate contracts (brokerage gateways live in `Meridian.Execution.Sdk`). |
| Family identity | `ProviderIdentity.CanonicalFamilyIds` + explicit alias map (`src/Meridian.ProviderSdk/ProviderIdentity.cs`) | Unknown plugin IDs are accepted and normalized, so the identity model is open. The built-in list is closed. |
| Construction | `ProviderCapabilityDescriptorCatalog.Descriptors` (single static list of built-in families with factory lambdas) and `ProviderFactory.CreateProviders<T>` | **Main coupling point.** Every built-in provider needs a catalog entry, a factory method and usually a `*Config` record in `BackfillProvidersConfig`. A new provider is a code change to core composition. |
| Module/plugin discovery | `IProviderModule`, `ProviderModuleLoader`, `DataSourceRegistry`, `PluginLoaderService` | Trusted in-process assembly discovery exists, transactional, with family ownership. No manifest, version negotiation or isolation. |
| Connections (instances) | `ProviderConnectionService`, `ProviderBindingService`, `ProviderConnectionDto` (connection ID, family, credential reference, environment, tenant, scope, production-ready) | Multiple connections per family, tombstoned retirement (#3962), connection history. Used by routing and brokerage; **not** by historical backfill construction, which builds one adapter per family from `AppConfig`. |
| Routing | `ProviderRoutingEngine`, `BestOfBreedProviderSelector`, `BackfillRoutingSnapshot`, `CompositeHistoricalDataProvider` | Capability routing with explainable decisions; composite failover with health, rate-limit rotation, staleness and cross-validation. |
| Resource governance | `RateLimiterRegistry` (credential-fingerprinted shared vendor quotas), `RequestBudgetConfiguration`, `BackfillJobsConfig.MaxConcurrentRequests`, `BackfillOperationalBudgetConfig` | Shared quotas exist and are reusable. |
| Provenance | `HistoricalBar.Source`, `HistoricalBar.PriceBasis`, `IHistoricalDataProvider.CoverageFeed`, `ProviderRuntimeProvenance`, `ProviderDataProvenance` | Source and price basis are on every bar; connector version and configuration revision were not. |
| Reconciliation | `CrossProviderValidator`, source agreement (#3975), quality watch gap evidence (#3959) | Present for built-in providers. |
| No-code intake manifests | `ProviderIntegrationManifest` runtime: `src/Meridian.Application/Integrations/` (33 files: template catalog, OpenAPI import, REST dry run, activation readiness, quarantine, staging review, sync orchestration), `src/Meridian.Storage/Integrations/FileProviderIntegrationManifestStore*.cs`; design in [provider-integration-manifest-runtime.md](provider-integration-manifest-runtime.md) | Mature, governed (draft → tested → approved → active), **staging-first** intake of operational records (accounts, balances, positions, transactions, tax lots, reference data, price snapshots). It does not construct `IHistoricalDataProvider` instances and does not feed backfill, composite failover or `CoverageFeed` resume. |
| Process isolation | `src/Meridian.ProcessIsolation/ContainedProcess.cs`, `Meridian.QuantScript.Worker` | Process containment primitive exists; no provider-process protocol. |
| UI | Provider connection and routing screens backed by `ProviderRoutingApiModels` | Connection management is per known family; there is no generic connector builder. |

**Relationship to the manifest runtime.** The manifest runtime answers "bring an operational record
set into staging under review". The historical market-data lane answers "serve a synchronous,
cancellable, rate-limited request for daily bars to backfill and research now". They consume
different contracts, so this batch adds a small declarative *acquisition* connector on the
historical lane instead of routing backfill through staged sync runs. Convergence is roadmap item
#34: a manifest template for daily bars should compile to the same `DeclarativeConnectorSpec`, and
both runtimes should share one HTTP transport and one network policy.

**Conclusion.** Meridian already has strong capability contracts, open identity normalization,
multi-connection routing, shared quotas and composite failover. The gap that blocks arbitrary
providers is narrower than "provider abstraction": historical (and most read) providers can only be
*constructed* from a compile-time catalog. Adding a provider means editing `ProviderFactory`,
`ProviderCapabilityDescriptorCatalog` and `BackfillProvidersConfig`. There was no way to describe a
new provider as data, and no way to run two independently configured instances of the same
historical provider.

## 2. Findings by investigative pass

The table records the first investigation, before batches 1–4. See the December 11 baseline update below for the implemented historical lane.

| Pass | Key finding | Evidence |
| --- | --- | --- |
| A Coupling | Construction is centralized in a static catalog + per-family factory methods and per-family config records. Domain services consume interfaces and are not coupled. | `ProviderCapabilityDescriptorCatalog.cs`, `ProviderFactory.cs`, `BackfillConfig.cs` (`BackfillProvidersConfig`) |
| B Identity | Family identity is open; instance identity exists for connections but not for historical adapters, whose `Name` is the family. | `ProviderIdentity.cs`, `ProviderConnectionDto` |
| C Capabilities | Capabilities are typed and separated; `HistoricalDataCapabilities` and `ProviderCapabilities.MarketDataCapabilities` describe granular availability. No namespaced extension capabilities. | `HistoricalDataCapabilities.cs`, `ProviderSdk/README.md` |
| D Declarative | Absent before this batch. | — |
| E Plugins | Trusted assembly discovery only; no manifest, no compatibility negotiation, no out-of-process contract. | `PluginLoaderService.cs`, `ProviderModuleLoader.cs` |
| F Lifecycle | `ProviderConnectionSupervisor`, `WebSocketConnectionManager` own streaming lifecycle; historical adapters are stateless HTTP clients created per factory call. | `Infrastructure/Resilience/` |
| G Scale | Construction does no I/O; quotas are credential-scoped; no per-provider-type concurrency gate for historical requests. | `RateLimiterRegistry`, `BaseHistoricalDataProvider` |
| H Routing | Eligibility, priority and failover are explainable; price-basis compatibility is carried on bars and `CoverageFeed`. | `CompositeHistoricalDataProvider.cs`, `BackfillRoutingSnapshot.cs` |
| I Normalization | `HistoricalBar` rejects non-positive and inconsistent OHLC; `HistoricalPriceBasis.Unknown` is explicit. Security Master owns canonical identity. | `HistoricalBar.cs`, `HistoricalPriceBasis.cs` |
| J Reconciliation | Cross-provider validation and source agreement exist; no upstream-lineage model to discount redistributed data. | `CrossProviderValidator.cs` |
| K Provenance | Source and basis retained; connector version and configuration revision not retained. | `HistoricalBar.cs` |
| L Economics | Quotas and operational budgets exist; no per-request cost model or entitlement-by-use model. | `BackfillOperationalBudgetConfig` |
| M UX | Connection screens are family-specific; no schema-generated configuration or builder. | `ProviderRoutingApiModels.cs` |
| N AI | No connector drafting. Treated as optional. | — |
| O Security | Credential stores are scoped per tenant/connection/environment; HTTP base handles redaction of common key names; no SSRF policy because all hosts were compiled in. | `ProviderFactoryCredentialIsolationTests.cs`, `BaseHistoricalDataProvider.cs` |
| P Developer experience | `meridian-provider-builder` skill and `provider-implementation.md` guide C# adapters; conformance tests are per provider. | `docs/development/provider-implementation.md` |
| Q Simplicity | The existing composite, quota registry and base HTTP provider can host a declarative provider without new assemblies or a new runtime layer. | — |

## 3. Opportunity portfolio

Scores use the weights from the initiative brief (extensibility 20, integrity 20, operator value 15,
developer productivity 15, reliability 10, scalability 10, security 5, feasibility 5), each 1–5.

| # | Opportunity | Problem addressed | Score | Priority | Status |
| --- | --- | --- | ---: | --- | --- |
| 1 | Declarative REST/JSON daily-bar connector | New provider requires C# + core edits | 4.6 | P1 | **Implemented** |
| 2 | Multiple historical instances of one provider | One adapter per family | 4.4 | P1 | **Implemented** (declarative) |
| 3 | Financial semantics required in definitions (basis, interval, time meaning, currency) | Silent mixing of bases/currencies | 4.5 | P1 | **Implemented** |
| 4 | Row-level admission with explicit rejection codes | Missing values becoming zero; foreign rows | 4.4 | P1 | **Implemented** |
| 5 | Definition and instance revisions on every acquisition | Irreproducible source configuration | 4.1 | P1 | **Implemented** (in-memory evidence) |
| 6 | SSRF-safe transport (host confinement, no redirects, private-address refusal) | Arbitrary URLs from configuration | 4.0 | P1 | **Implemented** |
| 7 | Credential-free, revisioned export | Sharing connectors leaks secrets | 3.9 | P1 | **Implemented** |
| 8 | Shared per-provider concurrency gate and credential-scoped budgets | Many instances exhausting a vendor | 3.9 | P1 | **Implemented** |
| 9 | Capability conformance suite with synthetic transport | Per-vendor ad-hoc tests | 4.0 | P1 | **Implemented** for daily bars |
| 10 | Durable acquisition evidence store (receipts next to stored bars) | Evidence lost on restart | 4.2 | P2 | **Implemented** (batch 2: sealed receipts under the data root) |
| 11 | Durable definition revision history | Configuration drift not auditable | 3.8 | P2 | **Implemented** (batch 2: immutable, digest-verified revision records) |
| 12 | Bind declarative instances to `ProviderConnectionService` connections | Two instance models (config vs connections) | 4.1 | P2 | Roadmap |
| 13 | Connector management API (validate, preview, export, activate) | Configuration only via files | 4.0 | P2 | **Partly implemented** (batch 2: read-only catalog, validate/export, revisions, receipts; batch 4: offline preview against sample responses; no activation) |
| 14 | Provider Management Center over the shared seam (browser + WPF) | No single view of installed/configured/healthy | 3.9 | P2 | Roadmap |
| 15 | Schema-generated instance settings UI | Per-provider screens | 3.6 | P3 | Roadmap |
| 16 | Declarative capabilities: corporate actions, reference data, FX/curve fixings | Only daily bars | 4.0 | P2 | **Partly implemented** (batch 5: cash dividends and splits into Security Master ingest; batch 7: exchange-rate fixings into the reference-rate workflow; reference data, interest-rate fixings and curves remain) |
| 17 | CSV/Parquet file and SFTP transports | Vendor file drops | 3.6 | P3 | **Partly implemented** (batch 6: CSV response pages over REST; Parquet, SFTP and local files remain) |
| 18 | OAuth2 client-credentials authentication with refresh | Bearer/header only | 3.5 | P3 | Roadmap |
| 19 | Out-of-process provider protocol (gRPC/stdio) using `Meridian.ProcessIsolation` | Untrusted or non-.NET providers | 3.8 | P3 | Roadmap |
| 20 | Plugin manifest with SDK version negotiation and package integrity | Assembly plugins are unversioned | 3.5 | P3 | Roadmap |
| 21 | Instrument-identity mapping via Security Master per instance | Provider-native identifiers | 4.0 | P2 | **Implemented** (batch 3: effective-dated windows per instance, explicit unresolved outcomes, `InstrumentSource: securityMaster` loading at acquisition time) |
| 22 | Upstream-lineage declaration to discount redistributed confirmations | False independent confirmation | 3.7 | P3 | **Partly implemented** (batch 5: `upstreamLineage` in definitions and `ICorporateActionProvider.UpstreamLineage`, applied to corporate-action confirmation; daily-bar source agreement remains) |
| 23 | Cost model per request and pre-acquisition estimate | Unbounded spend | 3.6 | P3 | Roadmap |
| 24 | Entitlement-by-use (research, redistribution, accounting) | Accessible ≠ licensed | 3.7 | P3 | **Implemented** for daily bars (batch 3: `PermittedUses` per declarative instance and `Backfill.SourceDeclarations` for compiled providers, enforced by resolution and by backfill under a source policy) |
| 25 | Retained-data-first resolution (serve from stored coverage before calling out) | Duplicate acquisition | 3.8 | P2 | Partly existing (backfill skip-existing) |
| 35 | Financially gated, explainable source resolution (basis, currency, use, market, identity, pinning before priority) | Priority-only failover can substitute an incompatible source | 4.3 | P1 | **Implemented** (batch 3: resolver, reader, preview API and browser panel; manual, queued and scheduled backfills when they carry a source policy) |
| 26 | Adaptive routing from observed quality history | Static priorities | 3.3 | P4 | **Partly implemented** (batch 6: receipt-derived health orders eligible sources; no scores, latency or cost yet) |
| 27 | Pinned-source reproducibility for research runs (instance + revision) | Source drift in backtests | 4.0 | P2 | **Partly implemented** (batch 2: `Verify(receipt, bars)`; batch 3: `PinnedSources` in resolution; research runs do not pin receipts yet) |
| 28 | Contract test kit published for SDK authors | Repeated harness code | 3.6 | P2 | **Partly implemented** (batch 4: `HistoricalDailyBarConformanceSuite` in tests, run for declarative and Stooq; not yet a published package) |
| 29 | Synthetic mock provider server for local demos | Manual fixtures | 3.2 | P3 | Roadmap |
| 30 | AI-assisted draft connector from OpenAPI/sample payloads (draft-only) | Mapping effort | 3.0 | P4 | Roadmap |
| 31 | Schema-change detection (shape drift alerts from rejection codes) | Silent vendor changes | 3.7 | P2 | **Implemented** (batch 4: `shape-drift` vs `configuration-regression` attribution from receipts) |
| 32 | Provider-instance health in Quality Watch using `AcquisitionCompleted` | Rejections not visible to operators | 3.8 | P2 | **Partly implemented** (batch 4: receipt-derived health API, `failed` receipts for transport failures; batch 6: health orders source resolution and the resolve preview; not yet in Quality Watch) |
| 34 | Converge declarative acquisition specs with `ProviderIntegrationManifest` templates (shared transport, network policy, revision store, operator activation workflow) | Two configuration-driven REST runtimes | 4.2 | P2 | Roadmap |
| 33 | Generalize instance identity to built-in historical adapters | Built-ins cannot run two accounts | 3.7 | P3 | Roadmap |
| 36 | Capability-only definitions | A provider without daily bars could not be described at all | 4.3 | P1 | **Implemented** for exchange-rate fixings (batch 7); corporate actions still need bars |
| 37 | Explicit exchange-rate quotation direction and quoted units | Only foreign-per-base publishers could be represented | 4.2 | P1 | **Implemented** (batch 7) |
| 38 | Publisher choice in operator workflows instead of vendor literals | Accounting screen named one publisher in code | 3.9 | P1 | **Implemented** for FX rate sets (batch 7) |
| 39 | Interest-rate fixings and curves through configuration (`ISecurityRateObservationProvider`) | Loan indices limited to compiled publishers | 4.1 | P2 | Partly implemented: daily fixings through `rateFixings`; curves remain Roadmap |
| 40 | Capability-neutral acquisition receipts, so fixings and corporate actions feed instance health | Receipts are shaped for daily bars | 3.8 | P2 | Roadmap |
| 41 | Compare two publishers' fixings of one date before a rate set is approved | A single wrong fixing is not visible | 3.6 | P3 | Roadmap |

Challenge against simpler alternatives:

- *Just write more C# adapters.* Cheaper per vendor today, but every vendor stays a core change;
  it does not scale to hundreds of providers or to operators without a build chain.
- *Generic script hooks (C#/Python transforms).* More expressive, but executable configuration
  breaks the review and security model. Rejected in favor of a constrained mapping language.
- *Start with out-of-process plugins.* The right long-term isolation boundary for untrusted code,
  but premature until capability contracts beyond historical bars are stable.

### Engineering implications of the opportunity portfolio

The IDs and priorities below refer to section 3. Effort is a qualitative estimate of the
original implementation or the remaining extension. Each test is an acceptance condition
for the named opportunity. The evidence column names the implementation seam on this baseline.

| ID | Evidence or dependency | Effort | Integrity, permissions and compatibility work | Acceptance test |
| --- | --- | --- | --- | --- |
| 1 | DeclarativeConnectorDocument, IHistoricalDataProvider | Medium | Compile only reviewed read capabilities. Keep compiled adapters available. | Discover an unknown connector from JSON and request bars through backfill. |
| 2 | DeclarativeConnectorInstanceConfig | Medium | Scope identity and secrets per instance. Preserve native names. | Two instances of one definition return separately attributed bars. |
| 3 | HistoricalBar.PriceBasis, definition semantics | Small | Require reviewed currency, time and basis. Preserve unknown basis on legacy evidence. | Reject unsupported declarations and mismatched row currency. |
| 4 | DeclarativeHistoricalDataProvider.Admit | Medium | Preserve null, zero and conflicting observations as distinct cases. | Reject missing volume while accepting explicit zero volume. |
| 5 | DeclarativeConnectorProvenance | Small | Include config identity in acquisition evidence while excluding secret values. | Changing mapping changes revision while previous evidence remains inspectable. |
| 6 | DeclarativeConnectorRuntime | Medium | Restrict egress before credential presentation. Keep private-network access instance-scoped. | Reject unauthorized private endpoints without dispatch. |
| 7 | DeclarativeConnectorDocument | Small | Export secret references only. Preserve canonical revision across import. | Export, reimport, compare digest and inspect for fixture secret. |
| 8 | RateLimiterRegistry | Medium | Share vendor limits without exposing credential fingerprints to callers. | Concurrent instances with a shared quota cannot claim separate allowances. |
| 9 | HistoricalDailyBarConformanceSuite | Medium | Exercise the public interface with malformed data and cancellation. | Run identical financial assertions against two different wire formats. |
| 10 | FileDeclarativeConnectorEvidenceStore | Medium | Preserve append-only observations and applicable retention rules. | Reopen the store and detect altered receipt content. |
| 11 | DeclarativeConnectorRevisionRecord | Small | Retain source configuration through upgrades without storing credentials. | Query both revisions after changing an instance. |
| 12 | ProviderConnectionService, declarative instance config | Large | Explicitly migrate bindings and preserve retired identities. Avoid account credential reuse. | Retire a connection while replaying earlier receipts. |
| 13 | DeclarativeConnectorEndpoints | Medium | Keep preview offline. Require separate approval for persistent activation. | Preview cannot register or activate the connector. |
| 14 | DeclarativeConnectorCatalogService, WPF quota editor | Large | Distinguish health and entitlement. Apply existing connection access rules. | A user can distinguish disabled, throttled and unentitled states. |
| 15 | DeclarativeConnectorDefinition | Medium | Render schema versions explicitly and redact secrets in both clients. | Round-trip optional fields without exposing a credential. |
| 16 | Daily-bar semantics, capability contracts | Large | Introduce a distinct typed economic observation per capability. | A fixing cannot satisfy an executable-price request. |
| 17 | Manifest staging, acquisition admission | Large | Validate file size, path and schema before admission. Preserve source digest. | Reject oversized input before staging and replay a valid fixture. |
| 18 | Instance secret resolver | Large | Bind refreshed tokens to environment and account. Preserve existing bearer handling. | Two independent instances refresh without exchanging tokens. |
| 19 | ContainedProcess, typed contracts | Large | Enforce OS isolation and authorization outside the guest. | A crashing worker releases resources without interrupting a second instance. |
| 20 | ProviderModuleLoader | Large | Verify integrity before loading and negotiate SDK compatibility. Keep installed versions available for rollback. | Refuse incompatible or altered packages before assembly loading. |
| 21 | DeclarativeInstrumentMap | Medium | Resolve effective-dated identities before dispatch. Refuse ambiguity. | A symbol rename splits the range and preserves canonical identity on both sides. |
| 22 | SourceAgreementProjector | Medium | Record upstream source lineage without upgrading agreement to accounting authority. | Two redistributors count as one upstream confirmation. |
| 23 | Modeled acquisition cost (#4047), quota registry | Medium | Distinguish estimates from invoices. Preserve unknown prices and scopes. | Compare a two-instance shared plan with separate plans before acquisition. |
| 24 | HistoricalSourceResolution | Medium | Require approved use before ranking. Migrate existing policies explicitly. | A higher priority source lacking permission is excluded. |
| 25 | Backfill coverage and retained receipts | Medium | Match dataset, basis, entitlement and revision before reusing observations. | A stale or incompatible retention hit cannot suppress an eligible acquisition. |
| 26 | DeclarativeInstanceHealth, historical resolver | Large | Score only eligible providers and preserve pinned-source requests. | Changing latency cannot override basis or licensing rejection. |
| 27 | DeclarativeConnectorEvidence.Verify | Medium | Pin receipt and revision rather than mutable preference order. | Reproduce an older research input after provider correction. |
| 28 | HistoricalDailyBarConformanceSuite | Medium | Publish a versioned fixture contract independent of vendor credentials. | Run the kit against an independently compiled adapter. |
| 29 | ScriptedProviderTransport | Small | Use explicit simulated provenance and loopback-only transport. | Demonstrate deterministic failure and recovery across two instances. |
| 30 | ProviderIntegrationOpenApiImportService | Medium | Keep suggested mappings in draft; require human confirmation of economic meaning. | An ambiguous timestamp blocks activation. |
| 31 | DeclarativeInstanceHealth.StructuralCodes | Small | Associate structural failure with the responsible revision. Avoid mutating observations. | Distinguish schema drift from a mapping change. |
| 32 | DeclarativeInstanceHealth.Assess | Medium | Expose scoped advisory health without new vendor probes or leaked identifiers. | An operator can inspect a failed run without spending request quota. |
| 33 | ProviderFactory, ProviderConnectionDto | Large | Preserve legacy aliases while binding native instances to explicit accounts. | Two native instances coexist and an old configuration still selects its original source. |
| 34 | ProviderIntegrationManifest runtime, declarative catalog | Large | Share reviewed transport primitives while preserving staging and synchronous backfill semantics. | Equivalent definitions face equivalent egress checks in both paths. |
| 35 | ResolvedHistoricalSourceReader | Medium | Record all hard exclusions before ranking. Retain auditable opt-in for legacy consumers. | Pinned unavailable sources yield explicit unavailability without substitution. |
| 36 | DeclarativeConnectorSpec | Medium | Keep existing definition digests. A provider without bars must not enter backfill. | A fixings-only instance is absent from historical providers and explains why. |
| 37 | ReferenceFxPairResolver | Small | Never infer direction. Keep the published number in evidence. | A per-100 quote resolves correctly in both directions. |
| 38 | Reference-rate source list, FX rate-set editor | Small | Keep operator approval. Never choose a publisher for a caller. | A configured publisher fills a quote that still needs approval. |
| 39 | ISecurityRateObservationProvider, loan index fixings | Medium | Declare rate unit, day meaning and publication lag. Recording stays a separate permission. | A configured index is compared with recorded fixings before recording. |
| 40 | DeclarativeAcquisitionReceipt | Large | Version the receipt without invalidating sealed ones. | A fixing shape change raises drift for that capability only. |
| 41 | IReferenceFxFixingSource, upstream lineage | Medium | Show differences; never average or replace a publisher. | Two publishers differing beyond a tolerance are shown before approval. |

## 4. Alternatives compared

| Approach | Correctness | Extensibility | Security | Complexity | Verdict |
| --- | --- | --- | --- | --- | --- |
| Native DI registration per provider (status quo) | High | Low | High (reviewed code) | Low per vendor, linear growth | Keep for sophisticated providers |
| Runtime registry of compiled adapters | High | Medium | High | Medium | Existing `ProviderModuleLoader` covers it |
| Declarative connectors on existing composite | High (semantics required) | High for supported shapes | High (constrained) | Low: one provider class + validator | **Selected for batch 1** |
| In-process managed plugins | Depends on plugin | High | Low (no sandbox) | Medium | Trusted only |
| External provider processes | Depends on plugin | Highest | High (process boundary) | High | Phase 9 |
| Distributed provider workers | n/a | n/a | n/a | Highest | Not justified by measured load |

## 5. Target architecture

```text
External providers
   |  native adapters (C#) | declarative connectors (data) | external provider processes (later)
   v
Provider runtime
   registry (catalog + declarative instances)   capability discovery (HistoricalDataCapabilities, ...)
   identity: provider type -> instance -> revision   secrets by reference
   shared handlers, concurrency gates, RateLimiterRegistry budgets
   v
Financial data admission
   declared semantics (basis, interval, time meaning, currency)
   row-level validation and rejection evidence   instrument/currency confinement
   provenance: instance, connector, version, definition + instance revision
   v
Orchestration (existing)
   CompositeHistoricalDataProvider failover, routing snapshot, cross-provider validation,
   source agreement, backfill coverage by (provider, CoverageFeed)
   v
Meridian core (unchanged): Security Master, storage, research, backtesting, accounting, risk
```

Resolution, authorization, budget admission and network policy are evaluated before a request is
sent; semantic validation and rejection happen as rows arrive. Provider observations never become
accounting records by themselves; ledger and valuation authority are unchanged.

## 6. Implemented batch (this change)

- `Meridian.ProviderSdk.Declarative`: definition model (source-generated, unknown properties
  rejected), constrained JSON path, validator with stable diagnostic codes, reserved-ID protection,
  base-URL and network policy, credential-free export and `sha256:` revisions.
- `Meridian.Infrastructure.Adapters.Declarative`: `DeclarativeConnectorRuntime` (discovery without
  activation, secret resolution by reference, pooled handler per provider type, shared concurrency
  gate, credential/connector/instance budgets via `RateLimiterRegistry`, DNS-time private-address
  refusal) and `DeclarativeHistoricalDataProvider` (a `BaseHistoricalDataProvider` that builds
  host-confined URLs, follows no redirects, paginates by cursor, admits rows under declared
  semantics and publishes full acquisition evidence).
- `Backfill.DeclarativeConnectors` configuration and a `ProviderFactory` hook, so declarative
  instances join the existing backfill provider set and composite failover unchanged.
- `BaseHistoricalDataProvider.IsSensitiveQueryParameter` so a connector's query-parameter secret is
  redacted from request logs.
- Conformance and regression tests (`tests/Meridian.Tests/Infrastructure/Providers/Declarative/`).

### Reference scenario coverage

| Scenario | Covered by |
| --- | --- |
| Unknown provider registered through files and configuration, consumed by existing factory + composite | `ConfigurationOnlyProvider_IsServedByTheExistingFactoryAndCompositeFailover` |
| Second instance with other credentials/host | `TwoInstancesOfOneProvider_KeepIndependentCredentialsHostsAndIdentities` |
| Synthetic faulty provider (malformed, 500s, 401, 429, hangs) | Malformed/auth/throttle/cancellation/concurrent-failure tests |
| Capability discovery | `HistoricalDataCapabilities` from declared semantics; `LastDeclarativeConnectorReport` |
| Provenance and revisions | `PreviouslyUnknownProvider_...`, `Restart_RestoresTheSameInstanceIdentityAndRevision_...` |
| Shared limits | `SharedCredentialBudget_...`, `ConcurrencyGate_IsSharedAcrossInstancesOfOneProvider` |
| 100 registrations, no activation | `HundredInstances_RegisterWithoutOpeningConnectionsOrReadingSecrets` |
| Disable without touching evidence | `DisabledInstance_IsExcludedFromNewRequestsButStillAccountedFor` (no code path deletes stored bars) |
| Native adapter alongside declarative | Built-in adapters continue to be created by the same `CreateBackfillProviders` call |

Not covered in this batch: canonical identity resolution through Security Master for declarative
instances (the requested symbol is used and foreign rows are rejected), streaming sequence gaps,
durable resumption of interrupted acquisition beyond existing backfill job persistence, and replay
of a research run pinned to a definition revision.

## 6a. Batch 2: durable provenance and operator inspection

Batch 2 closes the largest reproducibility gap batch 1 left open: evidence lived in memory only.

- `Meridian.ProviderSdk.Declarative.DeclarativeConnectorEvidence`: revision record and acquisition
  receipt contracts, the `IDeclarativeConnectorEvidenceStore` seam, content digests (receipt ID,
  canonical bars digest, response digest, instance revision), integrity checks, replay verification
  and observation-revision detection that separates provider corrections from Meridian's own
  configuration changes.
- `Meridian.Storage.Integrations.FileDeclarativeConnectorEvidenceStore`: immutable revision files
  through `AtomicFileWriter` and monthly receipt logs through `JsonlAppendWriter` (flushed before
  return, torn tails repaired). Append-only; verified on write and on read.
- `DeclarativeEvidenceRecorder` and runtime wiring: each activated instance retains its revision
  before its first receipt and a receipt for every acquisition, including refused responses. A
  store failure is counted, not fatal.
- `DeclarativeConnectorCatalogService` and `/api/providers/declarative-connectors*`: read-only
  catalog (including removed instances with retained evidence), definition validation without
  network access, revisions and receipts.

Scenario coverage added: restart and removal keep evidence readable; provider correction retains
both observation sets and is attributed; outage is not mistaken for a correction; replayed bars are
verified (scale and order tolerant, basis strict); tampered evidence is excluded; path-escaping
identities are refused; concurrent acquisitions across instances all produce intact receipts;
credentials never reach evidence files; validation endpoint requires `ManageProviders` and rejects a
definition that declares an order capability.

Still open after batch 2: binding instances to `ProviderConnectionService` (#12), browser and WPF
screens over the new API (#14), Security Master mapping per instance (#21), pinning receipts into
research runs (#27), receipt rotation, and convergence with the manifest runtime (#34).

## 6b. Batch 3: canonical instrument identity and financially gated source resolution

Batch 3 addresses passes H (resolution), I (canonical identity) and L (entitlement), which batches
1 and 2 left as roadmap items #21, #24 and roadmap phase 6.

Evidence that motivated it: `CompositeHistoricalDataProvider` orders by priority, health and
rate-limit state and keeps bases apart for resume through `CoverageFeed`, but nothing evaluates a
consumer's *required* basis, currency or licensed use before a source is tried; and declarative
instances presented the requested symbol unchanged, so a ticker change (FB → META) could only be
served by presenting one symbol for the whole range.

- `Meridian.ProviderSdk.Declarative.DeclarativeInstrumentMap`: effective-dated canonical →
  provider identifier windows per instance, ambiguity checks at discovery, request splitting
  across identifier changes, explicit unresolved ranges, `passThrough`/`refuse` policy for unmapped
  symbols, and conversion from Security Master `ProviderSymbol` identifiers
  (`SecurityIdentifierDto`).
- `DeclarativeHistoricalDataProvider`: one request per identifier part, rows confined to their
  part, bars attributed to the canonical symbol, `unresolved-instrument` evidence, and a
  `DeclarativeInstrumentUnresolvedException` (nothing sent) when no session is mapped.
- Instance revisions fold in instrument mapping and permitted uses only when they differ from the
  defaults, so every revision cited by existing receipts stays valid; revision records carry the
  canonical `instanceSettings` and remain verifiable.
- `Meridian.ProviderSdk.HistoricalSourceResolver`: requirement → eligibility (state, pinning,
  entitlement by use, price basis, currency, market, instrument identity) → ranking, with a finding
  per constraint. `Meridian.Infrastructure.Adapters.Core.ResolvedHistoricalSourceReader` serves a
  requirement from native and declarative providers with failover inside the eligible set and a
  second check on returned bars.
- `GET /api/providers/declarative-connectors/resolve`: read-only explanation over configured
  instances.

Alternatives considered: adding basis/currency gating inside `CompositeHistoricalDataProvider`
(changes every backfill path at once and the composite has no requirement to compare against; the
resolver is introduced beside it first); inferring native adapters' basis from
`Capabilities.AdjustedPrices` (a boolean cannot distinguish split-only from fully adjusted, so they
are treated as undeclared); loading Security Master windows inside the provider (an asynchronous
database dependency on the acquisition hot path; conversion is provided, wiring is deferred).

Scenario coverage added: identifier change served as two requests with canonical attribution;
row for the other identifier rejected; unknown mapping under `refuse` is an explicit `unresolved`
receipt with no request sent; partially mapped request retains the uncovered range; ambiguous,
reversed and unsafe windows rejected; revisions unchanged for defaults and changed for any mapping
or entitlement change; adjusted-vs-raw and currency mismatches excluded before priority; external
uses require declared entitlement; no eligible source is an explicit `unavailable`; pinned sources
order resolution without overriding constraints; primary failure fails over only to an eligible
backup and never contacts an excluded source; mislabelled observations are refused and the next
eligible source is asked; cancellation propagates; preview endpoint explains exclusions without
returning secrets.

Follow-up within batch 3 (same pull request):

- Backfill source policy: `BackfillRequest.SourcePolicy`, `BackfillJobOptions.SourcePolicy` and
  `BackfillSchedule.SourcePolicy` route manual, queued and scheduled backfills through
  `SourcePolicyHistoricalDataProvider`, with an explained failure when no eligible source exists
  and policy-specific coverage feeds.
- Compiled providers declare an expected daily basis (`IHistoricalDataProvider.DeclaredDailyPriceBasis`;
  six adapters, three covered by existing contract tests) and operators declare their permitted
  uses and currency in `Backfill.SourceDeclarations`.
- `InstrumentSource: "securityMaster"` loads provider-symbol windows from Security Master at
  acquisition time (`SecurityMasterInstrumentWindowSource`), refusing conflicts with configured windows.
- A browser workstation panel over the catalog and resolve endpoints (Data area).

Still open: a host-wide default source policy, the resolve preview for compiled providers, WPF
parity for the panel, binding instances to `ProviderConnectionService` (#12), pinning receipts into
research runs (#27), and convergence with the manifest runtime (#34).

## 6c. Batch 4: authoring preview, failure evidence, receipt-derived health and a conformance kit

Batch 4 addresses passes F (lifecycle), M (operator experience) and P (developer experience):
roadmap items #13, #28, #31 and #32, and phase 3.

Evidence that motivated it:
- Receipts were written only when a response was read. A refused credential, throttling, a timeout
  or an HTTP error left no durable trace, so an instance failing every night looked the same as one
  that was never asked.
- Drift could be seen only by reading receipts by hand.
- The only way to try a definition was to register it and run a backfill against the live vendor.
- Daily-bar tests were written per vendor (`HistoricalDataProviderContractTests<T>` checks metadata
  only).

What changed:
- `DeclarativeHistoricalDataProvider` retains a `failed` receipt with a stable code
  (`DeclarativeAcquisitionFailureCodes`: `authentication-failed`, `throttled`, `timeout`,
  `transport-failed`). The detail is fixed text. Caller cancellation is not recorded.
- `Meridian.ProviderSdk.Declarative.DeclarativeInstanceHealth` produces status, consecutive
  failures, refusal rate, last admitted time, refusals by code, and attributed signals. Structural
  refusals under an unchanged instance revision are `shape-drift`; after a revision change they are
  `configuration-regression`.
- `DeclarativeConnectorCatalogService.GetHealthAsync`/`GetInstanceHealthAsync` and
  `GET /api/providers/declarative-connectors/health` and `/{instanceId}/health` expose this.
  Configured, disabled and removed-but-retained instances are all assessed.
- `Meridian.Infrastructure.Adapters.Declarative.DeclarativeConnectorPreview` and
  `POST /api/providers/declarative-connectors/preview` run a definition against pasted sample pages
  through the production provider, using an in-memory transport and a placeholder credential. It has
  no network access, retains no evidence and registers nothing. This is the backend of the Universal
  Provider Builder's test step.
- `HistoricalDailyBarConformanceSuite` + `ScriptedProviderTransport` (tests) form a
  capability-based conformance kit. It currently runs for a declarative instance and for the
  compiled Stooq adapter.

Alternatives considered:
- *Active health probes against the vendor.* Rejected: they spend quota, and a provider can answer a
  probe differently from real requests.
- *Folding health into `ProviderConnectionHealthSnapshot`.* Deferred until declarative instances are
  bound to connections (#12).
- *A preview that calls the live vendor with a real credential.* Rejected for this batch: it adds
  egress and secret handling to an authoring endpoint. A sandbox instance can serve that need once
  activation exists.
- *Publishing the conformance kit as a package.* Premature while only daily bars are declarative.

Scenario coverage added:
- Provider shape change: drift is reported, then failing, then recovery.
- A mapping edit is attributed to configuration, not to the provider.
- A credential refusal leaves a `failed` receipt that does not contain the secret.
- Throttling and gateway errors leave stable codes.
- Caller cancellation leaves no receipt.
- Catalog health orders failing instances first and includes removed instances.
- Staleness and refusal-rate thresholds.
- Preview: pagination with masked credentials, every refusal code, query-parameter authentication
  that never shows a value, too few sample pages giving an explicit failure, and insecure or private
  definitions refused.
- Endpoints: preview requires `ManageProviders` and registers and retains nothing; health is readable
  by viewers.
- 18 conformance checks across the two providers.

Still open:
- No browser or WPF screens for preview and health.
- Health does not yet feed Quality Watch or routing.
- The conformance kit does not cover OAuth, intraday or other capabilities.

## Bounded historical acquisitions at December 11 baseline

At `e6a5f794`, the configuration-only vertical slice in batches 1–4 already ran through
`DeclarativeConnectorRuntime.Discover`, activation, `IHistoricalDataProvider.GetDailyBarsAsync`
and retained receipt inspection. The construction limitation described in section 1 predates
those batches. Compiled provider families and declarative historical instances still have
different configuration paths. The broader operational-record manifest runtime stages
evidence for review through a separate workflow.

| Pass | December 11 evidence and design consequence |
| --- | --- |
| A | Native families still enter through `ProviderFactory`. Its declarative path constructs configured daily-bar instances while the composite consumes the existing typed interface. |
| B | `DeclarativeConnectorInstanceConfig` separates instance ID, definition, environment and secret reference. Registration tests cover duplicate IDs and native-name impersonation. |
| C | REST declarations express daily bars. Keep order submission, financing and account reads in their respective contracts and authorization flows. |
| D | `DeclarativeConnectorDocument` validates constrained mappings and semantics. The operational manifest importer serves staged records through a separate approval workflow. |
| E | Trusted modules and declarative documents have distinct trust models. Isolated external workers remain a proposal. |
| F | `DeclarativeConnectorRegistrationTests` separates discovery, activation and first dispatch. Streaming supervision resides in `ProviderConnectionSupervisor`. |
| G | Discovery tests register 100 instances with zero secret reads or network requests. The aggregate acquisition limits below complement shared transport and quota gates. |
| H | `ResolvedHistoricalSourceReader` applies policy to daily-bar selection. Legacy composite requests can still lack a source policy. |
| I | `DeclarativeInstrumentMap` splits a request at identifier changes. Cross-page duplicate and conflict checks must operate on canonical sessions across those segments. |
| J | `CrossProviderValidator` and `SourceAgreementProjector` supply comparison and disagreement evidence. Numerical agreement alone cannot establish independent lineage. |
| K | `DeclarativeEvidenceRecorder` records page and admitted-bar digests, configuration revision and outcomes. Refusing incomplete pagination must also produce evidence. |
| L | Merged #4047 adds modeled backfill cost. Daily-bar source policies carry permitted uses. Cost estimation, permission and a shared vendor quota answer different questions. |
| M | Browser `data-screen.declarative-resolution.tsx` exposes resolution; WPF `ProviderQuotaEditorControl` edits quotas. Neither screen grants connector approval. |
| N | `ProviderIntegrationOpenApiImportService.ImportAsync` is a concrete authoring seam. AI-proposed financial mappings and independent approval remain future work. |
| O | Daily-bar declarations are read-only. Definition validation and runtime egress checks are separate from use-based source selection. |
| P | Declarative and native Stooq adapters share `HistoricalDailyBarConformanceSuite`. Instance-specific registration, receipts and failover have additional integration tests. |
| Q | Extend the acquisition and evidence implementations in place. A second registry or generic transport interface would leave the incorrect completion decision in the same consumer path. |

This batch advances resource governance, admission and reproducibility (passes G, I and K).
In `DeclarativeHistoricalDataProvider.AcquireAsync`, exhausting a page budget previously
cleared the cursor, allowing a truncated series to appear complete. Effective-dated identifier
changes could also start extra requests after budget exhaustion. Per-page size limits did
not bound the aggregate source rows held for cross-page conflict detection.

The daily-bar consumer returns bars without a completeness flag. Returning a truncated
prefix with only an advisory receipt could therefore feed incomplete data to an existing
consumer. The connector now rejects the acquisition before returning bars, records the
reason and retains existing routing behavior on provider failure. Whole-acquisition limits
preserve cross-page duplicate and conflict checks. Streaming admission would reduce
peak memory but requires a design for retracting a previously seen session when a later
page conflicts. Independent review should assess the ceilings against licensed bulk datasets.

Related work includes merged capability reporting (#4043), shared quota reservations
(#3695), and source pricing (#4047). Drafts #4125 (provider reliability), #4108
(simulation certification) and #4113 (retained session evidence) cover adjacent work.
Open issues #2657 (ingress), #2649 (credentials) and #2729 (versioned lineage) remain
relevant to the roadmap. This change adds no credential or network privileges.

## 6d. Batch 5 (December 12): corporate actions through configuration, counted by lineage

Baseline `origin/main` at `3081b491`. Open PRs touching adjacent areas were checked: #4168
(provider differences in quality exceptions) and #4108 (simulation certification) do not touch the
declarative runtime or corporate-action ingest.

| Pass | Evidence at this baseline | Consequence for this batch |
| --- | --- | --- |
| A | `CorporateActionIngestOrchestrator` fans out over `IEnumerable<ICorporateActionProvider>`; built-ins reach it only through `ProviderCapabilityDescriptorCatalog` slots. | Publish declarative instances through the same contract; no orchestrator branch per provider. |
| B | Declarative instance IDs are stable and already used as `Source`; corporate-action spoof checks compare `SourceProvider` with `ProviderId`. | Use the instance ID as `ProviderId` and `SourceProvider`. |
| C | `ICorporateActionProvider.FetchWithOutcomeAsync` distinguishes complete, partial, incomplete, unavailable and failed; only complete histories are ingested. | Reuse those outcomes; no new corporate-action contract. |
| D | Schema v1 could express only bars; unknown properties were already refused. | Add an optional, constrained `corporateActions` capability with declared type codes. |
| F | An instance is one connection: credential, budget and gate live on the activated provider. | Implement the capability on the instance (partial class), resolved from the registry at fetch time. |
| I | Splits arrive as factors or ratios; currencies may be absent. | Require one declared ratio form and a currency source; keep the provider's numbers. |
| J | Consensus and `MinimumSourcesToApply` counted distinct `SourceProvider` values, so two instances of one vendor confirmed each other. | Count distinct upstream lineages instead; expose them on proposals. |
| K | Proposals keep `SourceEventId`, version, `EvidenceHash` and `EvidenceReference` durably. | Fill them from the canonical action row digest and instance revision; retain the revision first. |
| O | Corporate-action release status is adapter-owned, and the orchestrator overwrites command content with it. | Declarative observations are always review-only. |

Implemented:

- `DeclarativeCorporateActionsCapability` / `DeclarativeCorporateActionsSpec` with validation
  (`ValidateCorporateActions`), `upstreamLineage` on definitions and specs.
- `DeclarativeHistoricalDataProvider.FetchCorporateActionsAsync`: shared transport, pagination
  bounds, instrument map, fail-closed row admission, coverage per family with unmapped codes listed.
- `DeclarativeCorporateActionProvider` and `ProviderServiceExtensions.AddDeclarativeCorporateActionProviders`
  (definitions read at composition; no secret read, nothing contacted).
- `ICorporateActionProvider.UpstreamLineage` (default null) and lineage-counted confirmation in
  `CorporateActionIngestOrchestrator` (`CorporateActionProposal.IndependentLineages`).
- Catalog entries list declared capabilities and lineage.

Reference-scenario coverage (synthetic transport, no network): previously unknown provider staged
through existing ingest; two instances of one connector are one confirmation; unactivated instance
explicit; malformed, incomplete, conflicting, foreign-instrument and unknown-currency rows withheld;
amendments retained; page exhaustion incomplete; 401/429/502/redirect explicit; cancellation
rethrown; revision retained across restart; existing definitions keep their revisions.

Not done in this batch: corporate-action receipts in the evidence store; corporate-action-only
definitions; other families; lineage for daily-bar source agreement; browser or WPF display of
`IndependentLineages`.

## 6e. Batch 6 (December 14): CSV vendors through configuration and health-aware resolution

Baseline `origin/main` at `47605037`. Open PRs were checked for overlap with the declarative
runtime, source resolution and the connector endpoints: #4285 (account capabilities), #4269 and
#4261 (Finnhub and Alpha Vantage compiled adapters), #4255 (retained provider differences) and
#4230 (credential protection) touch adjacent providers or services but not
`Adapters/Declarative/`, `HistoricalSourceResolution.cs` or `ResolvedHistoricalSourceReader.cs`.

| Pass | Evidence at this baseline | Consequence for this batch |
| --- | --- | --- |
| A | `StooqHistoricalDataProvider` exists only because its vendor answers in CSV; the declarative limits listed "No CSV". | A CSV page format removes the need for compiled code for a whole class of file-publishing vendors. |
| D | Admission (`DeclarativeHistoricalDataProvider.Admit`) reads rows through `DeclarativeJsonPath`; definitions refuse unknown properties. | Convert CSV pages to JSON rows keyed by field name, so admission, receipts, preview and health are shared unchanged. |
| F/G | Health (`DeclarativeInstanceHealth.Assess`) existed only behind the health API; the resolver ordered eligible sources by pin and priority, so a failing instance was asked first on every symbol of every run. | Apply health as an ordering tier after eligibility, read once per reader from retained receipts. |
| H | Resolution excludes on financial constraints before ranking. | Health must be a non-blocking finding: a circuit breaker that excluded failing sources could never observe recovery and would refuse requests a compatible source could serve. |
| I | Empty values must never become zero. | Empty CSV cells become JSON null and are refused as `missing-field`. |
| K | Revisions are content hashes of the exported definition. | New properties are null-omitted, so existing definitions keep their revisions. |
| O | Definitions cannot add capabilities or transports; response bodies are untrusted. | Strict RFC 4180 reader, UTF-8 only, ragged tables and ambiguous headers refused, unmapped columns never retained. |
| P | The conformance kit runs per wire format. | Run it against a CSV definition. |

Implemented:

- `historicalBars.responseFormat` (`json` default, `csv`) and `historicalBars.csv.delimiter`, with
  validation (`not-applicable`, `invalid-column`, `unsupported-value`) and spec fields
  `ResponseFormat`, `CsvColumns`, `CsvDelimiter`.
- `DeclarativeCsv.TryConvert` (SDK) and its use in `DeclarativeHistoricalDataProvider.AcquireAsync`;
  page digests are still computed over the bytes the vendor sent.
- `HistoricalSourceCandidate.Health`/`HealthDetail`/`WithHealth`, resolver ordering tier and
  findings `source-degraded`, `source-failing`, `source-failing-pinned`.
- `DeclarativeEvidenceRecorder.AssessHealthAsync`, `DeclarativeHistoricalDataProvider.AssessHealthAsync`,
  `ResolvedHistoricalSourceReader.ResolveAsync` (one health snapshot per reader, `observeHealth`
  opt-out), used by `ReadAsync` and therefore by backfills under a source policy.
- `DeclarativeConnectorCatalogService.ResolveAsync`, used by the resolve preview endpoint.

Reference-scenario coverage (synthetic transport, no network): CSV vendor registered by
configuration and consumed through the standard provider contract; conformance suite for the CSV
definition; missing cells refused rather than zeroed; currency mismatch refused; missing,
duplicated or ragged columns, unterminated quotes, HTML error pages and empty bodies refused as a
whole; header-only page empty; tab delimiter; invalid definitions diagnosed; JSON definitions keep
their export; preview of CSV samples; failing instance asked after a healthy one on the next run
without being contacted, kept as a last resort, recovering after a success, pinned order unchanged;
health never makes an incompatible source eligible.

Not done in this batch: CSV corporate actions, CSV pagination, Parquet, SFTP and local-file
transports; health for compiled adapters; health in composite failover without a policy and in
Quality Watch; browser or WPF display of health findings.

## 6f. Batch 7 (December 22): exchange-rate publishers through configuration

Baseline `origin/main` at `d762cf7e`. Open PRs were checked: none changes the declarative runtime, the
reference-rate contracts or the FX rate-set editor. #4572 (broker entitlement verdicts), #4518
(provider differences) and #4382 (source coverage for close) are adjacent.

The first six batches let a new *price* vendor in without code. They did not let in any other kind of
provider: a definition without `historicalBars` was refused, and the exchange-rate workflow had one
compiled publisher whose name was written into the accounting screen.

| Pass | Evidence at this baseline | Consequence for this batch |
| --- | --- | --- |
| A | `accounting-screen.entity-fx-rates.tsx` sent `source: "ecb"`; `IReferenceFxFixingSource` had one implementation, registered by hand in `ReferenceRateServiceRegistration`. | The screen lists connected publishers; configured instances register through the same contract. |
| B | Instance identity, environment and secret reference already exist for declarative instances. | Reuse them. The instance ID is the publisher name; `ecb` and `nyfed` are reserved. |
| C | `DeclarativeConnectorSpec` held every bar field as required, so one capability defined the whole type. | Move bar settings to `DeclarativeHistoricalBarsSpec`; each capability is optional and typed. |
| D | Schema v1 required `historicalBars`. | At least one of `historicalBars` or `fxFixings`. |
| E | Assembly plugins and process isolation are unchanged. | Not needed for a read-only JSON publisher. |
| F | Instances are activated with the backfill set. | A fixings instance is activated by its first request; a missing secret is reported on each request. |
| G | Budgets with scope `instance` lived inside one adapter. | An instance with both capabilities shares one registry budget. |
| H | The FX endpoints used the only source when none was named. | With several, an unnamed source is refused with the list. Publishers are never ranked or substituted. |
| I | `ReferenceFxPairResolver` matched only fixings whose base side was the publisher's base currency, so "1 USD = 4.05 PLN" from a Polish publisher could not be expressed. | Direction is declared, both directions resolve, and per-100 quotes are stated for one unit without losing the published number. |
| J | Two publishers can legitimately differ. | No cross-publisher comparison yet (#41). |
| K | An approved rate stores its evidence text durably. | The text carries the instance revision, which is retained first; failure to retain returns nothing. |
| L | `PermittedUses` was enforced for bars and exports only. | Fixings need `valuation` before anything is sent. |
| M | The rate-set editor had one button for one vendor. | Publisher choice with the publisher's own description. No WPF rate-set editor exists to align. |
| N | No change. | AI drafting remains optional. |
| O | Host confinement, redirects, size limits and secret handling live in the shared fetch path. | Fixings use that path; no new egress or permission. |
| P | The preview ran bars only. | The preview runs fixings too. |
| Q | Alternatives below. | Extend existing seams; no new assembly or registry. |

Alternatives considered:

- *Write another compiled publisher per central bank.* Each is a core change, and each would hit the
  quotation-direction limit in the resolver.
- *Route fixings through the staging manifest runtime.* It stages records for later review; the
  rate-set editor needs a synchronous answer for one pair and date, and already has its own approval.
- *Infer the direction from the rate's size.* Rates near one make this unsafe, and a wrong guess
  silently inverts an accounting rate.
- *Invert at admission so every fixing has the ECB's shape.* It would round a published number and
  replace it in the evidence.

Implemented: `DeclarativeFxFixings.cs` (contract and validation), `DeclarativeHistoricalBarsSpec`,
`DeclarativeHistoricalDataProvider.FxFixings.cs`, `DeclarativeReferenceFxSource`,
`ProviderServiceExtensions.AddDeclarativeReferenceFxSources`, `ReferenceFxFixingDto.QuotedUnits`, both
directions in `ReferenceFxPairResolver`, offline preview of fixings, and the publisher choice.

Compatibility: existing definitions export the same text, so their revisions and receipts are
unchanged. ECB results are unchanged. `quotedUnits` is a new response field with value 1 for existing
sources. `GET /api/reference-rates/fx/*` without `source` still works with one publisher and is
refused with several. Definitions or instances named `ecb` or `nyfed` are now refused.

Not done: pagination, CSV and receipts for fixings; interest-rate fixings; comparison between
publishers; activation without restart.

## 7. Roadmap

| Phase | Initiative | Depends on | Outcome | Acceptance | Review focus |
| --- | --- | --- | --- | --- | --- |
| 1 | Contract and identity convergence: one instance identity for built-in and declarative historical providers, bound to `ProviderConnectionService` | Batch 1 | Two accounts of any vendor | Built-in adapters run as instances; routing names instances | Credential scoping, migration of existing names |
| 2 | Dynamic registration and discovery API, converged with the `ProviderIntegrationManifest` activation workflow (#34) | 1 | Validate/preview/activate without restart | Hot add/remove with config revision recorded | Config tampering, approvals |
| 3 | Runtime lifecycle: health per instance from acquisition evidence (receipt-derived health API delivered in batch 4; health-ordered source resolution delivered in batch 6; Quality Watch, composite failover and compiled-adapter health remain) | 1 | Instance health in Quality Watch | Rejection-rate and drift alerts | Alert noise |
| 4 | Declarative capabilities beyond bars (corporate actions delivered in batch 5 for dividends and splits; CSV pages for daily bars delivered in batch 6; exchange-rate fixings and definitions without bars delivered in batch 7; reference data, interest-rate fixings, curves and file transports remain) | 2 | Most read-only vendors as data | Conformance suite per capability | Semantic declarations per capability |
| 5 | Capability conformance kit for SDK authors | 4 | Same tests for C#, declarative and process providers | Kit published and used by built-ins | Test independence |
| 6 | Intelligent resolution: eligibility by basis/currency/entitlement before ranking (delivered in batch 3 for daily bars, including backfill source policies and compiled-provider declarations; a host-wide default policy remains) | 1, 8 | No incompatible substitution | Explainable rejections in routing preview | Financial compatibility rules |
| 7 | Reconciliation intelligence with upstream lineage (lineage-counted corporate-action confirmation delivered in batch 5; daily-bar agreement remains) | 6 | Real independent confirmation | Lineage-aware agreement scores | Statistical method |
| 8 | Acquisition economics and entitlement-by-use | 2 | Cost estimate before acquisition | Budget enforcement tests | Licensing interpretation |
| 9 | External provider processes and plugin manifests | 5 | Untrusted/non-.NET providers isolated | Process crash isolation, resource caps | Sandbox boundary |
| 10 | Universal Provider Builder (browser + WPF over shared seam) | 2, 5 | Operators build connectors with preview | Builder emits only valid definitions | UX parity, no secret display |
| 11 | AI-assisted connector drafts | 10 | Faster drafting | Drafts never auto-activate | Hallucinated semantics |
| 12 | Connector distribution (signed, versioned definitions) | 9, 10 | Share connectors safely | Integrity verification | Supply chain |
| 13 | Distributed provider execution | Measured need | Scale beyond one host | Load evidence | Operational cost |
| 14 | Continuous provider quality assessment | 3, 7 | Quality histories | Retained metrics | Score misuse |
| 15 | Coverage and acquisition recommendations | 8, 14 | Suggested cheaper/better sources | Advisory only | Never auto-switches authoritative sources |
