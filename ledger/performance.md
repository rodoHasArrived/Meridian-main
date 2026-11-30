# Performance and observability review ledger

Task: review of Meridian runtime performance and operational observability (roadmap W10-PERF-001).
Focus rotates by week of month (America/Phoenix): wk1 hot paths, wk2 read models/APIs,
wk3 process health, wk4-5 observability.

## Open findings

| ID | Title | Files | First seen | Last seen | Status | Evidence |
|---|---|---|---|---|---|---|
| performance-003 | Pipeline queue depth/utilization not exported to Prometheus; backlog alertable only after drops | EventPipeline.CurrentQueueSize/QueueUtilization/PeakQueueSize; PrometheusMetrics.cs (no queue series); alert-rules.yml MeridianPipelineBackpressure uses rate(dropped) | 2026-11-28 | 2026-11-28 | open | Queue values reach /health and /api/backpressure JSON only; no mdc_*queue* series among 84 exported |
| performance-004 | /health `data_freshness` keyed off the periodic flush timestamp, not last event; never reports a stalled feed while the flusher runs | StatusEndpointHandlers.cs ~153 (TimeSinceLastFlush > 60s); EventPipeline.PeriodicFlushAsync:1607 | 2026-11-28 | 2026-11-28 | open | Flusher stamps _lastFlushTimestamp every interval regardless of events; message "No events for Ns" fires only on flush hang/failure |
| performance-005 | No disk-pressure signal: no metric, health check or alert; disk checker is dead code; /api/health/storage does a full recursive file scan per call, polled every 5s by WPF | SystemHealthChecker.cs (0 references); HealthEndpoints.cs:154-183 GetFiles(AllDirectories), catch-all; SystemHealthViewModel.cs:296,359 | 2026-11-28 | 2026-11-28 | open | Runbook's first P1 action is "check disk space" but nothing exports free bytes; storage endpoint reports size/count only |
| performance-006 | Registered-but-never-written series beyond the documented latency histogram | PrometheusMetrics.RecordSlaFreshness/RecordTrade/UpdateCanonicalizationMetrics/RecordWalRecovery (0 prod callers); SloDefinitionRegistry (2 SLOs on mdc_sla_freshness_milliseconds); grafana meridian-trades.json, meridian-overview.json | 2026-11-28 | 2026-11-28 | open | validate-observability-contract.py checks registration, not writes; SLO doc lists only mdc_processing_latency_microseconds; trades dashboard is entirely unfed |
| performance-007 | Log output drops structured context: text templates only, no JSON sink, no TraceId/CorrelationId rendered, ThreadId enricher frozen at startup, appsettings Serilog section never applied | LoggingSetup.cs:107-130; SharedStartupBootstrapper.cs:44 (Initialize without IConfiguration); EventPipeline.CreateLogScope | 2026-11-28 | 2026-11-30 | partly fixed | Fixed in 481585da (main): ThreadIdEnricher stamps ThreadId per event; LoggingSetup.FileOutputTemplate renders {Properties:j} {TraceId} {SpanId}, so scope properties such as CorrelationId reach the file log. Still open: no JSON/compact sink (text templates only); console template still omits context; SharedStartupBootstrapper.cs:44 calls LoggingSetup.Initialize without IConfiguration, so the appsettings Serilog section is never applied. |
| performance-008 | Dead static health endpoints in HostAdapters return healthy/ready unconditionally | Meridian.Application/Composition/HostAdapters.cs | 2026-11-28 | 2026-11-28 | open (low) | HostBuilder.As* have no callers; risk only if revived |

## Resolved findings

| ID | Title | Files | First seen | Last seen | Status | Evidence |
|---|---|---|---|---|---|---|
| performance-001 | Production EventPipeline is built without a logger, so its 26 log calls (WAL-replay drops, consumer failures, final-flush data-loss errors, dead-letter discards, queue high-water, flush timeouts) go to NullLogger | PipelineFeatureRegistration.cs:252 (no `logger:` arg); EventPipeline.cs:229 `logger ?? NullLogger`; UiServer.ConfigureLogging (Serilog provider set to None for all but 2 categories) | 2026-11-28 | 2026-11-30 | fixed | Live pipeline: 481585da (main) passes ILogger<EventPipeline>/ILogger<JsonlStorageSink> from DI and admits Meridian.* Warning+ to the Serilog provider in UiServer, with DI-wiring tests. Backfill residual (per-run EventPipeline and JsonlStorageSink built without a logger): PR #3855 (draft, pending merge). The other `?? NullLogger<T>.Instance` fallbacks remain unaudited. |
| performance-002 | Backfill runs share and Reset() the live pipeline's global counters; backfill bars count as published events | BackfillCoordinator.cs:313-320; DefaultEventMetrics (static Metrics); PrometheusMetrics.UpdateFromSnapshot | 2026-11-28 | 2026-11-30 | fixed | 8d306365 (main): backfill runs use RunScopedEventMetrics (or injected metrics) instead of the process-wide Metrics, the Reset() call is gone, and backfill outcomes are counted separately; covered by BackfillMetricsIsolationTests. |

Related, not re-reported: data-pipeline-009 (dedup suppression metric), data-pipeline-003 residual (no alert on mdc_storage_directory_fsync_failures_total). Repo-tracked gaps (PRD-111): circuit-breaker gauge permanently Closed; no market-session gauge.

## Benchmark history

- 2026-11-28 | main 2b457f26 | PipelineBudgetBenchmarks (ShortRun, InProcess, Linux Xeon 2.3GHz 4c, .NET 10.0.0): DedupKey_CacheHit 56 ns/0 B; DedupKey_CacheMiss 457 ns/128 B; WalChecksum_Small 270 ns/0 B; WalChecksum_Medium_1KB 307 ns/0 B; WalChecksum_Large_4KB 525 ns/0 B; NewlineScan_Portable 2.3 ns/0 B; AlpacaParse_Trade_SG 510 ns/384 B; AlpacaParse_Quote_SG 629 ns/472 B. All within PerformanceBudgetRegistry budgets. First baseline (committed May-2026 results are Windows/i5 and failed runs, not comparable). Note: default out-of-process toolchain hit BDN 2-min build timeout; use --inProcess.

## Run log

- 2026-11-28 (Sat, week 4) | main 2b457f26 | Observability | Examined: Prometheus exporter inventory (84 series) vs writers, alert-rules.yml (11 alerts), SLO registry, Grafana dashboards, /health /readyz /api/health/storage, Serilog setup and MEL routing in UiServer, EventPipeline logger wiring, backfill metrics sharing, disk checks, LifecycleSupervisor logging, OTel setup | First recorded run. Opened 001-008. validate-observability-contract.py passes. No GitHub MCP tools in session; repo read via public clone. Ledger committed in a follow-up session on 2026-11-29.
- 2026-11-30 | main 14ed5a77 | Status update (no full review) | Marked 001 and 002 fixed after confirming 481585da and 8d306365 on main; opened PR #3855 for the 001 backfill residual. 003-008 unchanged.
- 2026-11-30 | main 14ed5a77 | Status update (no full review) | Marked 007 partly fixed: per-event ThreadId and {Properties}/{TraceId}/{SpanId} in the file template landed in 481585da; JSON sink and appsettings Serilog section remain open.
