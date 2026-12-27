---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-CORE
path: src/Meridian.Core
status: active
owner_lane: Runtime Host
last_reviewed: 2026-10-02
---

# src/Meridian.Core

`Diagnostics/ExtensionDiagnostics.cs` validates the identifiers and owners of explicit
registrations. Callers supply public prerequisite names for diagnostics. Workflow
membership and exact strategy version matching remain in their owning modules.

`AlpacaOptions.OptionsFeed` selects the exact option observation feed (`indicative` or `opra`).
An omitted/null value retains the explicitly requested `indicative` compatibility default;
invalid values are refused. `OptionsUnderlyingFeed` independently selects the underlying stock
trade feed (`iex`, `sip`, or `delayed_sip`, default `iex`). Neither setting infers an entitlement,
falls back to another feed, or changes `Feed`, which remains the equities streaming setting.
The environment aliases are `MDC_ALPACA_OPTIONS_FEED` and
`MDC_ALPACA_OPTIONS_UNDERLYING_FEED`. Provider construction pins these settings until restart.

Subscription import contracts include an explicit broker-account selection and durable import
run identity, ownership/book scope, immutable source hash, checkpoints and terminal status.
Missing broker quantities remain invalid source data rather than implicit zero holdings.

`Config/BackfillProviderCatalog.cs` owns secret-free historical-provider tier presets, conservative
request ceilings and pure option edits. Provider records retain the declared tier; editor updates
preserve stored credentials and archive adjustment semantics. Unknown providers (including IB and
synthetic provenance controls), unknown tiers and rate increases beyond the declared tier cap refuse.
Catalog options retain each configuration record's defaults. Alpha Vantage runtime construction
still requires an explicitly enabled provider configuration and a resolved credential; a catalog
preset alone does not activate it.

`ProviderSearchException` and `ProviderSearchFailure` identify unavailable credentials, transport failures, malformed or
incomplete responses and throttling for explicit provider lookups. A successful empty search is
represented by its result rather than a failure category.
`AppConfig.ProviderQuotas` contains restart-required account quota declarations, without secrets.
`AppConfig.DataQuality.CrossProvider` (`CrossProviderTolerancePolicy`) holds bounded cross-provider
tolerances (price/quote/close 0-5%, volume 0-50%, volume `Alert`/`Informational`/`Off`, backfill bars
to compare, per-asset-class overrides) plus before/after audit; defaults reproduce the historical
hard-coded thresholds. `FailoverRuleReferences` rejects failover rules naming unconfigured source IDs.
`ProviderValidationProfile` resolves a canonical provider override first, then a legacy alias, then
the deployment default. Profile audit entries retain before/after values and identify resets that
remove an override.
Twelve Data separates per-minute/daily credits, explicit fundamentals entitlement and explicit
`NoDailyLimit`; Alpha Vantage declares per-minute/daily request capacity and `NoDailyLimit`.
The explicit boolean survives configuration and desktop DTO round trips; an omitted nullable cap
would otherwise be indistinguishable from its default. Infrastructure owns vendor charging and resets.
The quota editor uses the shared Basic/Grow and Free/Premium 75 tier presets. Paid presets require
a finite Meridian daily cap up to the minute ceiling multiplied by 1,440. The editor saves physical
request pacing with the quota and preserves existing entitlements. The shared request budget adopts
both limits at host startup. Legacy config can still declare custom quotas and `NoDailyLimit`.
Use `ProviderQuotas.AlphaVantage` for the daily request cap. FRED's adapter owns its pacing.

`Meridian.Core.Currency.CurrencyMinorUnits.GetPrecision` delegates to `Meridian.Contracts.Ledger.CurrencyMinorUnits`, so the ISO 4217 minor-unit table is maintained in one place.

`ProviderConnectionsConfig.RuntimeCredentials` holds optional explicit host defaults keyed by
canonical provider and retained tenant/connection/account/environment identity, with an opaque selection ID.
Application refuses historical unpinned selections until an explicit rebind. It is omitted when absent;
Application owns validation and resolution. It contains no secrets and confers no verification.
`OwnershipRequiredProviders` retains the boundary when an owned connection is removed, so even
deletion before host selection cannot implicitly reactivate provider-wide fallback.
Schema generation preserves these valid input fields even when conditional serialization omits
their absent values; compatibility aliases marked always ignored remain excluded.

`IProviderCredentialStore.ReadCredentialRecordAsync` distinguishes a selected empty credential record from proven absence. Compatibility stores conservatively retain an unknown/empty selection; module setup cannot combine its missing fields with ambient credentials.


`IO/IAtomicFileWriter.cs` exposes only the atomic operations needed by Infrastructure consumers.
It offers both directory syncs: best-effort `SyncDirectoryAsync` after a committed step, and
`SyncDirectoryOrThrowAsync` before an acknowledgement or the removal of the only other copy.
The concrete durable writer stays in Storage and is supplied through application/host composition.
`IO/ExclusiveFilePublisher.cs` publishes a finished file where the first writer must win. Use it instead
of `File.Move(..., overwrite: false)`, which on Linux and macOS can let two writers both succeed.
`IO/ExclusiveFileLock.cs` is the shared cross-process lock-file primitive: the open
`FileShare.None` handle is the lock, the file is never deleted, only sharing/lock contention is
retried, and other I/O faults propagate at once. `AcquireAsync` waits with `Task.Delay` and honors
cancellation; the synchronous `Acquire` is for callers that hold an in-process monitor. A wedged
holder surfaces as `TimeoutException` carrying the last refusal. `RetryBackoff` supplies the bounded
exponential backoff with jitter used between attempts.

## Purpose

Provider connection configuration retains optional `TenantId` and `CredentialEnvironment` ownership
fields. Missing fields identify legacy, unassigned connections; callers must not infer an owner from
the current session. Application services enforce ownership before scoped credential resolution.

Core contains cross-cutting primitives used throughout Meridian: configuration, validation,
exceptions, logging, monitoring, scheduling, serialization, redaction, masking, and pipeline
helpers.

## Layer responsibility

This layer provides low-level reusable infrastructure. It must stay independent of application orchestration, provider implementations, UI services, and domain-specific workflows.

## Key folders and files

- `ReferenceData/CurrencyCodeCatalog.cs` - the shared recognized-currency catalog for statement
  intake and accounting. Historical statement currencies remain recognized; the separate current
  transaction list controls new payments. It is the only accounting currency catalog: the former
  `Meridian.Ledger.CurrencyCodeCatalog` forwarding wrapper was removed on 2026-12-14. Security Master
  validation keeps its own case-sensitive `Iso4217Currencies` list in `Meridian.Contracts`, and
  `CurrencyCodeCatalogAgreementTests` pins it to this catalog's current transaction codes.
  Current currency, fund, and bond-market units match [SIX ISO 4217 List One](https://www.six-group.com/dam/download/financial-information/data-center/iso-currrency/lists/list-one.xml)
  published 2026-09-17, including USN, CHE/CHW, BOV, COU, MXV, UYW, XAD, and XBA–XBD.
  The no-currency and testing sentinels XXX and XTS remain excluded from monetary evidence.
- `Config/` - shared configuration models, JSON serializer options, JSON Schema generation,
  FluentValidation rules, validation pipeline stages, credential placeholder detection, default
  config-path resolution, environment overrides, configuration templates, config file hot-reload
  watching, and sensitive-value masking primitives published under `Meridian.Core.Config`.
- `Diagnostics/` - low-level runtime redaction helpers used by diagnostic bundles, endpoints, and
  shutdown flows without depending on Application services.
- `Exceptions/` - base exception and error types published under `Meridian.Core.Exceptions`.
- `Net/PublicNetworkAddress.cs` - the shared classifier for outbound requests to operator- or
  provider-supplied destinations. It reports loopback, private, carrier-grade NAT, link-local,
  unique-local, multicast and reserved addresses as blocked; the provider integration transport and
  the execution-alert webhook both use it.
- `Serialization/` - source-generated JSON context support published under
  `Meridian.Core.Serialization`.
- `Pipeline/`, `Scheduling/`, `Services/`, and `Monitoring/` - reusable runtime primitives,
  including shared alert monitoring contracts and the `IFlushable` flush contract used by storage
  sinks and Application pipeline components.
  `Scheduling/CronExpressionParser` is the shared five-field cron evaluator (time-zone and
  daylight-saving aware) with two Meridian extensions: `d#n` in the day-of-week field for the nth
  weekday of the month, and a lone `L` in the day-of-month field for the last day of the month.

## Important workflows

`AlpacaOptions.SubscribeBars` defaults to false. Enabling it adds minute bars, updated minute bars
and partial daily bars to the symbols subscribed for equity trades. Trade corrections and
cancellations accompany the normal trade channel. The market-data JSON context includes the
immutable amendment payload so the WAL and replay read the same evidence.

`Config/TracingConfig.cs` defines the restart-required `AppConfig.Tracing` JSON section. Tracing and
both exporters default off; the host's Platform integration validates explicit destinations, root
sampling ratio, and flush timeout before creating the provider. Core owns configuration shape and
serialization without referencing OpenTelemetry. See the
[`Tracing` configuration contract](../../docs/reference/appsettings-schema.md#tracing).

`AppConfig.TenantScopeEnforcement` is a supported restart-required security setting. Omission
selects `fail-closed`; the host permits `deployment-boundary` only as explicit migration
compatibility. Configuration validation accepts only these exact application-setting values and
rejects aliases, including `open`, `boundary`, `strict`, and `closed`. The generated JSON schema
and sample document the default. Host startup verifies retained-data readiness before strict work.

Use this module when a cross-project primitive or runtime helper is required by multiple higher layers.
Runtime feature-capability options live in `Config/FeatureCapabilityOptions.cs` so desktop and host
configuration loading can bind the same `FeatureCapabilities` section without introducing UI
references into Core. `Config/FeatureCapabilityCatalog.cs` declares every capability key with its
workspace, and `Config/FeatureCapabilityResolver.cs` is the one rule for turning declarations and
overrides into enablement: permanent capabilities stay on, otherwise an override wins, otherwise the
declared default applies. The workstation API (`FeatureCapabilitySettingsService`) and the WPF
`FeatureCapabilityGateService` both resolve through it, and the API reports each capability's
state source, a permanent capability configured off (`isOverrideIgnored`), and configured overrides
that match no declared key (`unrecognizedOverrides`). A client that gates on a capability key must
use a key declared in the catalog; otherwise the toggle never reaches operators.
`Config/AppConfigJsonOptions.cs`, `Config/ConfigJsonSchemaGenerator.cs`,
`Config/ConfigValidationHelper.cs`, `Config/IConfigValidator.cs`,
`Config/CredentialPlaceholderDetector.cs`, `Config/DefaultConfigPathResolver.cs`,
`Config/ConfigEnvironmentOverride.cs`, `Config/ConfigTemplateGenerator.cs`, and
`Config/ConfigWatcher.cs` provide shared
configuration JSON options, JSON Schema generation, FluentValidation-based AppConfig validation,
validation pipeline stages, credential placeholder detection, default config-path resolution,
environment-variable override handling, configuration-template generation, and debounced config
file hot-reload watching for Application commands, configuration services, WPF setup flows, and
shared endpoints.
Schema generation excludes members with `JsonIgnoreCondition.Always`: those members may remain as
in-process compatibility aliases. Conditional write omission retains the member's input schema,
including nullable ownership bindings and account quota declarations.
`DataSourceKindConverter` resolves the ProviderSdk alias map before enum validation, so `ibkr` and
`interactive-brokers` load as `DataSourceKind.IB`. Unknown providers, unsupported transport modes,
and undefined numeric values remain configuration errors.
These Core configuration records and helpers use the `Meridian.Core.Config` namespace; Application
keeps only configuration orchestration, credential testing, and deployment/startup adapters.
Core exception, logging, pipeline-policy, subscription model, serialization, and monitoring helper
families live under `Meridian.Core.Exceptions`, `Meridian.Core.Logging`,
`Meridian.Core.Pipeline`, `Meridian.Core.Subscriptions.Models`, `Meridian.Core.Serialization`,
and `Meridian.Core.Monitoring` / `Meridian.Core.Monitoring.Core` respectively.
`Config/SensitiveValueMasker.cs` and `Diagnostics/RuntimeDiagnosticRedactor.cs` provide the shared
redaction baseline for support bundles, endpoint payloads, and runtime logs so UI/shared and
Application consumers do not carry local masking helpers.
`LoggingSetup` applies `SensitiveDataEnricher` to structured properties, including nested
objects and log context, before Serilog dispatches to sinks. Sanitize upstream error text
before logging or including it in exceptions. Keep secrets out of message templates.
`Services/IFlushable.cs` is the shared flush contract for buffered components. Storage sinks and
Application pipeline components consume this Core-owned contract so durable persistence layers do not depend on Application
service namespaces.
`IO/RootedPathGuard.cs` validates portable single-component identifiers, rejects rooted and dot
segments, reserved device names, mixed separators, and identity-colliding trailing characters,
then verifies that resolved descendants stay under the configured root without crossing an
existing symbolic link or reparse point. Storage and execution file stores use this shared
primitive instead of sanitizing untrusted identities into potentially colliding paths.
`Serialization/MarketDataJsonContext.cs` and `Serialization/SecurityMasterJsonContext.cs` include
source-generated metadata for market-data events, Security Master validation, reference-data,
custom asset profile, custom profile governance, and Passport Workbench governed-write DTOs so
shared services can serialize those payloads without reflection-based fallback.

`SecurityMasterJsonContext` registers the asset-class registry DTOs that the Security Master
asset-class endpoints serialize.

`SecurityMasterJsonContext` also registers the income schedule, factor history and term-block
request contracts.

## Security Master governance controls (2026-11)

- **Config schema.** `ConfigJsonSchemaGenerator` includes the boolean `SecurityMasterWorkbench:RequireIndependentProfileApprover` key and the `SecurityMasterWorkbench:GovernanceProfile` key (`Standard` or `Institutional`), matching `config/appsettings.schema.json`.

See the [Security Master extensibility review](../../docs/architecture/security-master-extensibility-review.md) (D5–D8) for status and open decisions.

`EventPipelinePolicy.CreateChannel` accepts an item-dropped callback so the owning pipeline can count
evictions. `ConfigJsonSchemaGenerator` declares the sample configuration's `Settings`, `Serilog` and
`$schema` keys. It emits string-keyed mutable and read-only dictionaries as JSON objects
with typed `additionalProperties`, before considering enumerable collection shapes. Nullable
interface-backed maps accept null, matching serialized provider validation profiles and rollout modes.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-CORE -->
| Roadmap item | Title |
| --- | --- |
| `W9-GOV-008` | Route-level authorization, fail-closed tenancy, and hash-chained accounting audit |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-CORE -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Core/Meridian.Core.csproj /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~TracingIntegrationTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ConfigEnvironmentOverrideTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~Core.Config|FullyQualifiedName~ConfigurationUnificationTests|FullyQualifiedName~ConfigValidatorCliTests|FullyQualifiedName~ConfigurationServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
```

## Change rules

Do not introduce references from Core to Application, Infrastructure, Domain orchestration, or UI projects. Keep helpers deterministic and dependency-light.

## Related docs

- `docs/architecture/module-map.md`
- `docs/start/README.md`
- `docs/source/generated/source-module-index.md`
