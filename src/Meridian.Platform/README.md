---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-DESIGN-PLATFORM
path: src/Meridian.Platform
status: active
owner_lane: Runtime Host
last_reviewed: 2026-12-05
---

# src/Meridian.Platform

## Purpose

`Coordination/LeaseManager.Execution.cs` owns per-execution lease acquisition, renewal,
guarded actions, and disposal. Run owner IDs include the configured instance and a unique
execution suffix, so repeated starts in one instance cannot release each other's ownership.
Execution leases coordinate through the store in both single-instance and shared-storage modes.
Renewal waits for the execution's current action, and manager shutdown cancels active actions
before releasing their leases. See [ETL execution ownership](../../docs/engineering/etl-execution-ownership.md).

Physical bounded-context module project for Platform ownership, composition, configuration, runtime
policy, deployment context, runtime mode resolution, startup summary display, operational
performance controls, hosted graceful-shutdown flush behavior, shutdown sequence handling,
operational scheduling and trading-calendar utilities, cluster lease management, coordinator
election, split-brain detection, scheduled-work ownership, subscription ownership, shared operation
result semantics, diagnostic state, diagnostic bundle generation, runtime alert dispatch, health
aggregation, SLO and alert-runbook registries, runtime error ring-buffer retention, system-health
resource snapshots, default event-pipeline metrics counters, domain cutover, and shadow-projection
conformance.

## Layer responsibility

This module belongs to the Design Module layer. Keep changes within that ownership boundary and update the registry if the boundary changes.

## Key folders and files

- `FundOperationsPersistence/FundOperationsPersistenceContracts.cs` - domain cutover mode,
  read-mode, discrepancy, reconciliation-job, and shadow-projection writer contracts.
- `FundOperationsPersistence/NoOpDomainProjectionReconciliationJob.cs` - empty reconciliation job
  registered for domains without a configured reconciliation implementation.
- `FundOperationsPersistence/FileShadowProjectionWriter.cs` - sanitized file-backed shadow
  projection writer for platform cutover validation.
- `FundOperationsPersistence/DomainReadSwitch.cs` - read-mode selector for persisted-projection
  cutovers. No reader calls it yet; it is retained as the cutover seam (see
  `docs/engineering/dead-code-inventory.md`).
- `FundOperationsPersistence/ProjectionReconciliationHostedService.cs` - hosted reconciliation
  loop for domain projection discrepancies.
- `Coordination/` - platform-owned lease renewal, cluster coordinator election, split-brain
  detection, scheduled-work ownership, and subscription ownership runtime services published under
  `Meridian.Platform.Coordination` and implementing the `Meridian.Contracts.Coordination` ports.
- `Results/` - shared `Result`, `OperationError`, `ErrorCode`, and friendly error-formatting
  primitives used by commands, startup validation, diagnostics endpoints, and other cross-domain
  runtime flows.
- `Diagnostics/` - process-level error tracking, runtime error ring-buffer retention,
  system-health resource snapshots, diagnostic bundle generation, shutdown-sequence diagnostic
  snapshots, and shutdown lifecycle DTOs published under `Meridian.Platform.Diagnostics` and
  consumed by Application orchestration and shared endpoint projections.
- `Monitoring/CircuitBreakerStatusService.cs` - runtime circuit-breaker state dashboard,
  transition events, and health snapshot records consumed by Application composition and shared
  resilience endpoints.
- `Monitoring/BackpressureAlertService.cs` - runtime pipeline backpressure detection and alert
  publishing under `Meridian.Platform.Monitoring` over the Contracts-owned pipeline statistics DTO
  and monitoring webhook sink contract.
- `Monitoring/Core/` - runtime alert dispatcher, health-check aggregator, SLO registry, and
  alert-to-runbook registry implementations under `Meridian.Platform.Monitoring.Core` over the
  Core-owned monitoring contracts. `ServiceObjectiveMonitor` in `Meridian.Application.Monitoring`
  evaluates the registry and publishes through the dispatcher; the workstation host runs it.
- `Runtime/` - shared deployment context, CLI/runtime mode policy, startup summary display,
  hosted graceful-shutdown flush behavior, shutdown sequence handling, and console progress display
  helpers published under `Meridian.Platform.Runtime` and used by startup summaries and
  diagnostics/connectivity workflows.
- `Performance/CoLocationProfileActivator.cs` - platform-owned runtime performance profile
  activation for the desktop diagnostics surface and latency-sensitive host startup flows.
- `Scheduling/OperationalScheduler.cs` - trading-hours-aware runtime scheduling policy for
  maintenance, backfill, reporting, health, credential refresh, and other operational work.
- `Scheduling/TradingCalendar.cs` - US-market trading-day, holiday, half-day, session-status, and
  deterministic `IOperationalTradingCalendar` implementation used by runtime scheduling and calendar
  endpoints. Historical and future holiday/half-day years are populated lazily under synchronized
  access; provider-supplied calendar data uses the ProviderSdk contract. The explicit 2025-01-09
  NYSE national-mourning closure is included; exceptional historical closures are not exhaustive.
- `Tracing/EventTraceContext.cs` - cross-thread activity context capture used by the Application
  event pipeline to preserve trace parent/correlation IDs across queued market events.
- `Tracing/OpenTelemetrySetup.cs` - host OpenTelemetry setup, exporter configuration, and
  `MarketDataTracing` activity source/counter helpers for platform-level market-data telemetry.
  Common composition explicitly opts in one DI-owned provider for the existing `Meridian`
  pipeline/backfill sources and HTTP instrumentation. Console/OTLP exporters default off;
  configured destinations and sampling are validated before registration. Parent-based sampling
  retains upstream decisions. Hosted stop flushes completed spans and DI disposal exports any
  spans completed during final cleanup before releasing the provider and exporters. There is no
  separate process-global provider owner. See
  [Distributed Tracing Operations](../../docs/operators/distributed-tracing.md).
- `Tracing/Metrics.cs` and `Tracing/DefaultEventMetrics.cs` - hot-path event-pipeline counters
  and the default implementation of the contracts-owned `IEventMetrics` interface.
- `Tracing/TracedEventMetrics.cs` - OpenTelemetry-compatible event-pipeline metrics decorator
  that wraps the default metrics implementation while emitting platform telemetry.
- `Tracing/RunScopedEventMetrics.cs` - self-contained `IEventMetrics` for pipelines outside the
  live feed (each backfill run), so they neither reset nor add to the process-wide counters.
- `ApiDocumentation/ApiDocumentationService.cs` - lightweight OpenAPI, Swagger HTML, and
  markdown documentation model generation for host diagnostics and API explorer surfaces.

## Important workflows

The `EnableOpenTelemetry` composition compatibility option collects `Meridian.Pipeline` metrics
through a DI-owned meter provider, alongside the tracing provider. Console and OTLP metrics export
use the same explicit exporter flags, resource identity, validated destination, headers, and request
timeout as tracing. Both providers flush during shutdown and remain alive through final disposal.
`Tracing.Enabled` alone continues to register only the tracing provider.

Use this module when changing cross-domain runtime cutover controls, shadow-write behavior,
persisted-projection read switching, hosted projection-reconciliation plumbing, or shared
command/startup result semantics. Application composition may register these services and consume
Platform diagnostics, monitoring core services, trace context carriers, event metrics counters, and metrics decorators, but it should not own the platform cutover
contracts, shadow-projection schemas, cluster lease renewal, coordinator election, split-brain
detection, scheduled-work ownership, subscription ownership, the `Meridian.Platform.Coordination`
implementation namespace, runtime alert dispatch, health
aggregation, SLO/runbook registries, trace context carriers, OpenTelemetry setup, market-data
tracing helpers, default event metrics counters, OpenTelemetry-compatible event metrics decoration, trading-hours-aware operational
scheduling policy, trading-calendar implementation, deployment context and runtime mode resolution
under `Meridian.Platform.Runtime`, startup summary display, hosted graceful-shutdown flush behavior, shutdown sequence handling, colocation profile activation,
diagnostic state snapshots and diagnostic bundle generation under `Meridian.Platform.Diagnostics`, shutdown lifecycle DTOs, API documentation model generation, runtime circuit-breaker status dashboards,
runtime error ring buffers, shared system-health resource snapshots, runtime backpressure alerting
under `Meridian.Platform.Monitoring`, or shared error-code
taxonomy.

### Monitoring cancellation and shutdown

`HealthCheckAggregator` propagates caller cancellation for both single-component and aggregate
checks, including empty/missing-provider lookups. Its own cooperative probe deadline remains an
unhealthy timeout result; provider failures retain their exception diagnostics. Providers must
honor the supplied token for a deadline to interrupt their work.

`AlertDispatcher` records and filters each admitted alert once through the same path for
`Publish` and `PublishAsync`. Every asynchronous subscriber failure is observed and logged,
including delivery started by `Publish`. A pre-cancelled `PublishAsync` records nothing. After
admission, cancellation stops the caller's wait; tokenless subscriber delegates continue, and
late failures remain observed. Publishing adds no queue or automatic retry.

`BackpressureAlertService` admits one periodic check at a time and skips ticks while a provider,
event callback, or webhook is still active. `Dispose` closes admission and initiates cancellation
without blocking; owners requiring a completed drain must await `DisposeAsync`. Async disposal
waits for timer callbacks, cancellation callbacks, and the admitted check, even when a webhook
ignores cancellation. The DI-owned workstation singleton participates in the host's asynchronous
disposal; direct owners should use `await using`. Thresholds, alert intervals, and recovery
notifications retain their existing meaning. These monitoring services do not authorize execution
or financial-state changes.

## Diagrams

`DIA-ASSURANCE-LOOP`

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-DESIGN-PLATFORM -->
| Roadmap item | Title |
| --- | --- |
| `W1-DATA-001` | Provider trust gate and data confidence baseline |
| `W5-ACCT-001` | Accounting records and operational evidence |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-DESIGN-PLATFORM -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Platform/Meridian.Platform.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~MonitoringReliabilityTests|FullyQualifiedName~HealthCheckAggregatorTests|FullyQualifiedName~AlertDispatcherTests|FullyQualifiedName~BackpressureAlertServiceTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~TracingIntegrationTests" /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~LeaseManagerTests|FullyQualifiedName~ClusterCoordinatorServiceTests|FullyQualifiedName~SplitBrainDetectorTests|FullyQualifiedName~SubscriptionOrchestratorCoordinationTests|FullyQualifiedName~IngestionJobServiceCoordinationTests|FullyQualifiedName~DiagnosticsEndpointsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~StartupSummaryTests|FullyQualifiedName~GracefulShutdownTests|FullyQualifiedName~GracefulShutdownIntegrationTests|FullyQualifiedName~ConfigurationUnificationTests|FullyQualifiedName~CommandModeRunnerTests|FullyQualifiedName~DiagnosticBundleServiceTests|FullyQualifiedName~DiagnosticsFeatureRegistrationTests|FullyQualifiedName~BackpressureAlertServiceTests|FullyQualifiedName~AlertDispatcherTests|FullyQualifiedName~HealthCheckAggregatorTests|FullyQualifiedName~SloDefinitionRegistryTests|FullyQualifiedName~AlertRunbookRegistryTests|FullyQualifiedName~DiagnosticsEndpointsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~StorageFeatureRegistrationTests --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ErrorCodeMappingTests|FullyQualifiedName~DiagnosticsCommandsTests|FullyQualifiedName~StatementImportCommandsTests|FullyQualifiedName~SimulationCommandsTests|FullyQualifiedName~SecurityMasterCommandsEdgarTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~EventTraceContextTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~EventPipelineTracePropagationTests|FullyQualifiedName~EventTraceContextTests|FullyQualifiedName~DefaultEventMetricsTests|FullyQualifiedName~TracedEventMetricsTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~DefaultEventMetricsTests|FullyQualifiedName~TracedEventMetricsTests|FullyQualifiedName~EventPipelineMetricsTests|FullyQualifiedName~DiagnosticsEndpointsTests|FullyQualifiedName~DiagnosticsFeatureRegistrationTests|FullyQualifiedName~DiagnosticBundleServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~TradingCalendarTests|FullyQualifiedName~OperationalSchedulerTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ApiDocumentationServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~CoLocationProfileActivatorTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~CircuitBreakerStatusServiceTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~ErrorRingBufferTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~SystemHealthCheckerTests" --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

## Optional conditional sections

Add only the sections that apply to this module:

- `### Plans and roadmap`
- `### End-user value`
- `### Benchmarks and performance`
- `### Operational evidence`
- `### Security and credentials`
- `### API and contract notes`
- `### Migration and archive notes`

## Change rules

Preserve the module boundary declared in `docs/source/data/source-modules.yml` and update the
nearest docs when platform cutover, configuration, runtime policy, operational scheduling,
trading-calendar behavior, runtime mode resolution, startup summary behavior, result/error semantics, runtime diagnostics, diagnostic bundle generation,
deployment context behavior, hosted graceful-shutdown flush behavior, shutdown sequence handling, shutdown lifecycle DTOs,
API documentation model generation, runtime performance profile behavior, runtime circuit-breaker status behavior, runtime error ring-buffer
behavior, default event metrics counter behavior, cluster coordination behavior, runtime monitoring
core behavior, shadow-projection, system-health resource snapshot behavior, trace context propagation, or hosted reconciliation
workflow semantics change.

## Related docs

- `docs/source/README.md`
- `docs/source/generated/source-module-index.md`
- `docs/architecture/module-map.md`
