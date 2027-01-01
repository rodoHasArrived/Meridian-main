---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-PROVIDER-SDK
path: src/Meridian.ProviderSdk
status: active
owner_lane: Data Confidence and Validation
last_reviewed: 2026-09-28
---

# src/Meridian.ProviderSdk

Use `DataGranularityExtensions.TryParseValue` to check saved backfill intervals before
resuming. Empty, separator-only and numeric values cannot establish a supported interval.
Keep the saved request available for inspection when parsing fails.

`OptionsDataUnavailableException` gives options adapters explicit `Unavailable` and `Incomplete`
outcomes with fixed reason codes and page counts. It distinguishes failed acquisition from a
successful empty listing while preserving existing `IOptionsChainProvider` signatures and fallback
routing. Caller cancellation remains cancellation; exception messages must not contain credentials,
request URLs or raw provider bodies.
`OptionsChainCapabilities.DistinguishesEmptyFromUnavailable` defaults to false. Adapters declare it
only when empty discovery lists and null chain snapshots prove exhausted successful acquisition.
Alpaca, Polygon and synthetic options declare this contract; legacy empty returns remain unavailable
to outcome-bearing consumers and cannot invalidate retained observations.

`ProviderRateLimitDiagnosticSnapshot.QuotaUnit` identifies weighted credits versus requests.
Optional daily usage, maximum, reset time and reset-policy fields preserve vendor account semantics
alongside compatibility counters. Numeric request-named counters must be labeled with `QuotaUnit`.

`Backfill/IBackfillBarWriter.cs` is the provider-facing persistence port for one historical-bar
session batch. Storage implements it; application composition supplies it to the backfill worker.

`AccountingSystem/IAccountingSystemExportValidator.cs` lets each external GL
provider validate retained import scope, generated lines, and provider-specific
human review evidence during controlled export certification. It exposes no
posting method and does not grant external posting capability.
Connection verification results can carry an opaque expected credential generation.
The shared lifecycle uses it to reject stale results after concurrent credential
replacement without exposing credential values to operator responses.

`AccountingSystem/IExternalGlPostingProvider.cs` defines the provider write and receipt lookup
boundary for certified journal exports. The provider receives an exact owned destination and
balanced document with a retained Meridian idempotency key. Lookup can authorize a replay only
after a conclusive absence check and with the same document identity.

`Declarative/` defines configuration-only provider definitions (schema version 1: daily historical
bars, corporate actions, reference exchange-rate fixings and interest-rate fixings over REST).
Each definition declares only its provider's capabilities. `DeclarativeConnectorDocument` parses with unknown properties rejected,
validates identity, network policy, templates, constrained JSON paths and required financial
semantics, and exports credential-free definitions with a `sha256:` revision.
`DeclarativeConnectorEvidence` defines the durable evidence contract (revision records, sealed
acquisition receipts, `IDeclarativeConnectorEvidenceStore`) and replay verification.
`DeclarativeInstanceHealth` derives instance status and attributed drift signals (`shape-drift`
versus `configuration-regression`) from retained receipts only, and
`DeclarativeAcquisitionFailureCodes` names the stable codes of `failed` receipts (credential refused,
throttled, timeout, transport failure).
`DeclarativeInstrumentMap` holds an instance's effective-dated canonical-to-provider identifier
windows. `HistoricalSourceResolution.cs` defines `HistoricalSourceRequirement` and
`HistoricalSourceResolver`, which evaluates price basis, currency, entitlement by use, market,
instrument identity and pinning before ranking sources by priority. The runtime that
executes definitions lives in `Meridian.Infrastructure/Adapters/Declarative/`; see
`docs/development/declarative-connectors.md`.

## Purpose

`ICredentialContext.IsAuthoritative` marks complete selected credential records: absent fields
must remain absent through factory construction. `CredentialEnvironment` carries the environment
bound to that record. Module contexts also distinguish an empty selected record from an omitted
credential source with `CredentialsAreAuthoritative`.

ProviderSdk defines provider-facing abstractions for streaming, historical, symbol-search, backfill
job descriptors, dynamic provider plugin discovery, accounting-system integrations, and provenance-complete provider trading-calendar data.

## Layer responsibility

This layer is the plugin contract for provider adapters. It should expose stable interfaces without owning concrete provider implementation details.

## Key folders and files

- `Backfill/` - provider-facing backfill job, status, priority, progress, and granularity
  descriptors consumed by Infrastructure workers, Application scheduling, and UI adapters.
- Provider-facing interfaces such as market data client and accounting-system contracts.
- Shared provider metadata, attribute types, module loading, and plugin assembly discovery.

## Important workflows

`ISubscriptionReadiness` binds an active-publication gate and proves transport, authentication,
requested IDs, acknowledged IDs and feed entitlement for a handoff. Historical recovery is
independent. The readiness decision never infers failure from an illiquid symbol's last trade.
Declarative acquisition fingerprints include supported daily measurement fields only when supplied.

Use this module when a provider abstraction must be consumed by multiple adapters or higher-level services.
`ProviderIdentity` owns canonical adapter-family IDs and an explicit immutable map of accepted
configuration/capability aliases. Discovery metadata and module context lookup normalize through
that map; unknown plugin names retain their identity after trimming and lower-casing. `ibkr` is the
Interactive Brokers family, while `ib-flex` and `ib-sim` remain distinct integration/transport IDs.
`DataSourceAttribute.IsProductionProvider` and `IProviderModule.IsProductionProvider` exclude
copy-only scaffolds even when configuration enables them. `DataSourceRegistry.RegisterModules`
can exclude families already owned by an application catalog. Module and attribute registrations
must run before the service provider is built. Each discovered module owns construction for its
canonical family: disabled, skipped, or failed module registrations cannot be recreated by the
attribute-registration fallback. Run module discovery before `RegisterServices` so this ownership
is established before attribute-only fallback. Modules register each exposed implementation under
its concrete type using singleton or transient lifetime; scoped capability factories are rejected
because the provider registry belongs to the host. Optional interface aliases resolve that same instance. Interface-only factories for
discovered capabilities fail with an explicit registration diagnostic because they cannot identify
the family unambiguously among providers sharing a contract. Both module-loading entry points
honor module validation, stage service-collection changes, and publish them only after successful
registration. A failed registration also rolls back metadata discovered by the module while
preserving its family ownership so attribute fallback cannot recreate a failed provider.
`DataSourceRegistry.ModuleCapabilityRegistrations` exposes the successfully registered concrete
factories and derives their contracts from discovered metadata; application composition consumes
this inventory instead of inferring factories from all services in the container. A module must add
or replace a concrete factory to claim it; unrelated services already in the collection do not
grant the module a capability. Attribute-only registration derives all recognized capability
interfaces from that same metadata.
Modules may implement `IProviderModuleCapabilityAvailability` to evaluate configuration after the
host container is built and before capability factories are resolved. Successful module inventory
retains this optional predicate in `ProviderModuleCapabilityRegistration.IsConfigured`; existing
modules without the hook retain their registration behavior. A false result leaves that contract
unavailable and must not trigger concrete construction or interface fallback. This hook describes
configuration, not connectivity, entitlement, or production readiness.
`IProviderConnectionHealthSource.GetConnectionHealthAsync` reports health for exactly one connection;
tenant-scoped routing, trust and selection use it so family-wide telemetry shared with other owners
cannot rank a tenant's connection. Its default delegates to `GetHealthAsync`, so sources that fall back
to provider-family telemetry must override it.
`GetAccountHealthAsync` narrows that to one external account, for a binding that names one; its default
reports the whole connection.
`ICapabilityRouter.RouteForTenantAsync` routes using only the authorized tenant's retained connections;
tenant-bound consumers call it instead of `RouteAsync`. Its default refuses with `NotSupportedException`
rather than falling back to unscoped routing.
`IMarketDataClient` inherits `IProviderConnectionDiagnosticsSource`, making a safe connection
snapshot a contract-level expectation for every streaming provider. The default implementation is
compatibility-preserving and conservative: enabled adapters report `Configured`, disabled adapters
report `Disabled`, `WebSocketState` is `None`, and no live connection is inferred. Adapters with a
connection supervisor should override the default event and snapshot with proven runtime state.
The retained `WebSocketConnectionDiagnostics` name is transport-compatible; polling and raw-socket
providers use `WebSocketState.None`.
Connection snapshots may include `ProviderStreamDiagnostics` entries for independently entitled
asset-class feeds. Consumers must present each stream's feed, entitlement, and degradation reason
instead of inferring that a connected provider has consolidated or real-time coverage everywhere.
`Backfill/BackfillJob.cs` owns the shared backfill job descriptors and `DataGranularity`
conversion helpers.
`PluginLoaderService` owns non-recursive provider plugin assembly scanning and registration against
`DataSourceRegistry` under the `Meridian.ProviderSdk` namespace; WPF and host composition consume that ProviderSdk-owned loader rather than
keeping reflection-based provider discovery in Application.
Provider trading-calendar output is requested through `ITradingCalendarProvider` and must include the shared `ProviderDataProvenance` envelope, including provider/connection identity, source and receipt timestamps, entitlement/feed posture, request identity, correlation, a stable deduplication key, and a recognized real/simulated/seeded/sample classification. Calendar responses reject placeholder `unknown` evidence. The former session-only contract was removed on 2026-11-25; adapters return provenance-complete `ProviderTradingCalendarResponse` values. Local `IOperationalTradingCalendar` policy remains deterministic and is not a provider adapter.
Provider routing capabilities are contract-level workflow gates; `FactorSchedule` is distinct from
generic `CorporateActions` so accounting workflows can degrade fixed-income, structured-credit,
amortization, and paydown evidence when a provider cannot route the required factor/coupon feed.
`ProviderCapabilities.MarketDataCapabilities` is the granular entitlement-aware product contract:
each declared product records asset class, geography/venue, feed, delivery status, entitlement
posture, pacing budget, source-timestamp semantics, and quality posture. Registry-derived catalog
entries project this contract rather than maintaining a separate UI capability inventory.
`AccountingSystem/IAccountingSystemProvider.cs` defines the provider-neutral GL import surface for
chart-of-accounts, journal-entry, trial-balance, and reconciliation-preview evidence. It is
read-oriented by default; write/posting support must be exposed explicitly by provider capabilities
before any service or client can offer export actions.
`IProviderDataReadService` owns vendor-neutral, request-correlated read models for option discovery,
scanner rows, real-time bars, historical ticks, account/model-account P&L, and market-rule increments;
operator surfaces consume this seam rather than vendor callback types. `IIBDataResultStore` is the
storage-facing companion seam: every materialized IB snapshot carries normalized payload, stable
request/subscription identity, lifecycle state, capture time, complete `IBDataLineage` evidence, and
required tenant/company ownership. Durable result queries require the same tenant/company scope.
`ITenantScopedProviderDataReadService` is the additive read capability for provider results whose
ownership is tenant and company specific. Tenant-aware consumers use its scoped snapshot and live
`WatchAsync` methods when implemented and do not downgrade that provider to its unscoped read
surface. `ProviderDataProvenance` also carries an
explicit real/simulated/seeded/sample classification; unattributed compatibility evidence is
classified as sample rather than being inferred as authoritative.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-PROVIDER-SDK -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-PROVIDER-SDK -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~PluginLoaderServiceTests|FullyQualifiedName~ProviderModuleLoaderTests|FullyQualifiedName~DataSourceRegistryTests|FullyQualifiedName~ProviderIdentityTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

## Change rules

Keep provider abstractions stable and implementation-neutral. Concrete adapters belong in Infrastructure.

Namespaces in this project are part of the plugin contract and do not all match the project name.
Thirty files here declare `Meridian.Infrastructure.*` namespaces (`Adapters.Core`, `DataSources`,
`Contracts`, `Utilities`, `Resilience`, `Http`, and `Meridian.Infrastructure` itself for
`IMarketDataClient`), which they share with types that live in `Meridian.Infrastructure`. Do not
rename them as a cleanup:

- `DataSourceCapabilityContracts` in `DataSourceAttribute.cs` identifies provider registrations by
  namespace-qualified type name, so a rename changes how plugins are discovered.
- Provider plugins compiled against this SDK bind to these full type names.
- About 400 C# and F# files import these namespaces.

New SDK types that have no existing callers should use `Meridian.ProviderSdk` or a child namespace.

## Related docs

- `docs/development/provider-implementation.md`
- `docs/development/declarative-connectors.md`
- `docs/reference/provider-capability-matrix.md`
- `docs/architecture/module-map.md`
- `docs/source/generated/source-module-index.md`
