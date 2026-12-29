using System.Collections.Concurrent;
using System.Threading;
using Meridian.Core.Subscriptions.Models;
using Meridian.DataIntegration.Canonicalization;
using Meridian.DataIntegration.Monitoring;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Prometheus;
using Meridian.Core.Monitoring;
using Meridian.Contracts.Pipeline;
using Meridian.Platform.Diagnostics;

namespace Meridian.Application.Monitoring;

/// <summary>
/// Prometheus metrics exporter for Meridian.
/// Implements best practices from prometheus-net documentation and
/// production patterns from Grafana dashboard templates.
///
/// Naming conventions follow Prometheus best practices:
/// - snake_case for metric names
/// - _total suffix for counters
/// - Descriptive help text
/// - Appropriate metric types (Counter, Gauge, Histogram)
///
/// Cardinality guards: Symbol-labeled metrics are gated by a configurable
/// allowlist. Symbols not in the allowlist are aggregated under "__other__".
/// This prevents metric explosion with dynamic/large symbol universes.
/// </summary>
public static partial class PrometheusMetrics
{
    /// <summary>
    /// Maximum number of symbols allowed as metric labels before aggregation kicks in.
    /// </summary>
    private static int _maxSymbolLabels = 100;

    /// <summary>
    /// Tracks which symbols have been admitted to labeled metrics.
    /// Once the cap is reached, new symbols go to "__other__".
    /// </summary>
    private static readonly ConcurrentDictionary<string, byte> _admittedSymbols = new(StringComparer.OrdinalIgnoreCase);

    private const string OtherSymbolLabel = "__other__";

    /// <summary>
    /// Configures the maximum number of distinct symbol labels allowed in metrics.
    /// Symbols beyond this limit are aggregated under "__other__".
    /// </summary>
    public static void SetMaxSymbolLabels(int max)
    {
        _maxSymbolLabels = Math.Max(1, max);
    }

    /// <summary>
    /// Pre-admits specific symbols to the metrics label set.
    /// Call during startup for known monitored symbols.
    /// </summary>
    public static void AdmitSymbol(string symbol)
    {
        if (_admittedSymbols.Count < _maxSymbolLabels)
        {
            _admittedSymbols.TryAdd(symbol, 0);
        }
    }

    /// <summary>
    /// Returns the symbol label to use for metrics. If the symbol is admitted,
    /// returns it directly. Otherwise returns "__other__" to prevent cardinality explosion.
    /// </summary>
    private static string GetSymbolLabel(string symbol)
    {
        if (_admittedSymbols.ContainsKey(symbol))
            return symbol;

        // Try to admit if under cap
        if (_admittedSymbols.Count < _maxSymbolLabels)
        {
            _admittedSymbols.TryAdd(symbol, 0);
            return symbol;
        }

        return OtherSymbolLabel;
    }

    // Event counters
    private static readonly Counter PublishedEvents = Prometheus.Metrics.CreateCounter(
        "mdc_events_published_total",
        "Total number of market events published to the event pipeline");

    private static readonly Counter DroppedEvents = Prometheus.Metrics.CreateCounter(
        "mdc_events_dropped_total",
        "Total number of events dropped due to backpressure or pipeline capacity");

    private static readonly Counter IntegrityEvents = Prometheus.Metrics.CreateCounter(
        "mdc_integrity_events_total",
        "Total number of data integrity validation events (gaps, out-of-order, etc.)");

    private static readonly Counter TradeEvents = Prometheus.Metrics.CreateCounter(
        "mdc_trade_events_total",
        "Total number of trade events processed");

    private static readonly Counter DepthUpdateEvents = Prometheus.Metrics.CreateCounter(
        "mdc_depth_update_events_total",
        "Total number of market depth update events processed");

    private static readonly Counter QuoteEvents = Prometheus.Metrics.CreateCounter(
        "mdc_quote_events_total",
        "Total number of quote events processed");

    private static readonly Counter HistoricalBarEvents = Prometheus.Metrics.CreateCounter(
        "mdc_historical_bar_events_total",
        "Total number of historical bar events processed");

    // Gauges for current state
    private static readonly Gauge EventsPerSecond = Prometheus.Metrics.CreateGauge(
        "mdc_events_per_second",
        "Current rate of events published per second");

    private static readonly Gauge TradesPerSecond = Prometheus.Metrics.CreateGauge(
        "mdc_trades_per_second",
        "Current rate of trades processed per second");

    private static readonly Gauge DepthUpdatesPerSecond = Prometheus.Metrics.CreateGauge(
        "mdc_depth_updates_per_second",
        "Current rate of depth updates processed per second");

    private static readonly Gauge HistoricalBarsPerSecond = Prometheus.Metrics.CreateGauge(
        "mdc_historical_bars_per_second",
        "Current rate of historical bars processed per second");

    private static readonly Gauge DropRatePercent = Prometheus.Metrics.CreateGauge(
        "mdc_drop_rate_percent",
        "Percentage of events dropped (0-100)");

    // Latency metrics (using Histogram for percentile calculations)
    private static readonly Histogram ProcessingLatency = Prometheus.Metrics.CreateHistogram(
        "mdc_processing_latency_microseconds",
        "Time from an event's acceptance into the live pipeline channel until its batch is on disk in the WAL and handed to storage, in microseconds",
        new HistogramConfiguration
        {
            // 1µs to 60s: the measurement includes queue wait, so the SLO-ING-001 target (1ms) and
            // critical (5ms) sit mid-range and a backlog of several seconds still lands in a bucket.
            Buckets = ProcessingLatencyBuckets.Bounds
        });

    private static readonly Gauge AverageLatencyUs = Prometheus.Metrics.CreateGauge(
        "mdc_average_latency_microseconds",
        "Average event processing latency in microseconds");

    private static readonly Gauge MinLatencyUs = Prometheus.Metrics.CreateGauge(
        "mdc_min_latency_microseconds",
        "Minimum event processing latency in microseconds");

    private static readonly Gauge MaxLatencyUs = Prometheus.Metrics.CreateGauge(
        "mdc_max_latency_microseconds",
        "Maximum event processing latency in microseconds");

    // GC and memory metrics
    private static readonly Counter Gc0Collections = Prometheus.Metrics.CreateCounter(
        "mdc_gc_gen0_collections_total",
        "Total number of Generation 0 garbage collections");

    private static readonly Counter Gc1Collections = Prometheus.Metrics.CreateCounter(
        "mdc_gc_gen1_collections_total",
        "Total number of Generation 1 garbage collections");

    private static readonly Counter Gc2Collections = Prometheus.Metrics.CreateCounter(
        "mdc_gc_gen2_collections_total",
        "Total number of Generation 2 garbage collections");

    private static readonly Gauge MemoryUsageMb = Prometheus.Metrics.CreateGauge(
        "mdc_memory_usage_megabytes",
        "Current memory usage in megabytes");

    private static readonly Gauge HeapSizeMb = Prometheus.Metrics.CreateGauge(
        "mdc_heap_size_megabytes",
        "Current GC heap size in megabytes");

    // Resubscription / Reconnection metrics
    private static readonly Counter ResubscribeAttempts = Prometheus.Metrics.CreateCounter(
        "mdc_resubscribe_attempts_total",
        "Total number of auto-resubscription attempts triggered by integrity events");

    private static readonly Counter ResubscribeSuccesses = Prometheus.Metrics.CreateCounter(
        "mdc_resubscribe_successes_total",
        "Total number of successful auto-resubscription attempts");

    private static readonly Counter ResubscribeFailures = Prometheus.Metrics.CreateCounter(
        "mdc_resubscribe_failures_total",
        "Total number of failed auto-resubscription attempts");

    private static readonly Counter RateLimitedSkips = Prometheus.Metrics.CreateCounter(
        "mdc_resubscribe_rate_limited_total",
        "Total number of resubscription attempts skipped due to rate limiting or circuit breaker");

    private static readonly Counter CircuitBreakerOpens = Prometheus.Metrics.CreateCounter(
        "mdc_circuit_breaker_opens_total",
        "Total number of times the circuit breaker has opened");

    private static readonly Counter CircuitBreakerCloses = Prometheus.Metrics.CreateCounter(
        "mdc_circuit_breaker_closes_total",
        "Total number of times the circuit breaker has closed");

    private static readonly Counter CircuitBreakerHalfOpens = Prometheus.Metrics.CreateCounter(
        "mdc_circuit_breaker_half_opens_total",
        "Total number of times the circuit breaker has transitioned to half-open");

    private static readonly Gauge CircuitBreakerState = Prometheus.Metrics.CreateGauge(
        "mdc_circuit_breaker_state",
        "Current circuit breaker state (0=Closed, 1=Open, 2=HalfOpen)");

    private static readonly Gauge SymbolsInCooldown = Prometheus.Metrics.CreateGauge(
        "mdc_symbols_in_cooldown",
        "Number of symbols currently in resubscription cooldown");

    private static readonly Gauge SymbolsCircuitOpen = Prometheus.Metrics.CreateGauge(
        "mdc_symbols_circuit_open",
        "Number of symbols with open per-symbol circuit breakers");

    private static readonly Gauge ResubscribeSuccessRate = Prometheus.Metrics.CreateGauge(
        "mdc_resubscribe_success_rate_percent",
        "Resubscription success rate as a percentage (0-100)");

    private static readonly Gauge AverageResubscribeTimeMs = Prometheus.Metrics.CreateGauge(
        "mdc_resubscribe_avg_time_milliseconds",
        "Average time taken for successful resubscriptions in milliseconds");

    // SLA metrics (ADQ-4.5)
    private static readonly Counter SlaViolationsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_sla_violations_total",
        "Total number of data freshness SLA violations");

    private static readonly Gauge SlaCurrentViolations = Prometheus.Metrics.CreateGauge(
        "mdc_sla_current_violations",
        "Current number of active SLA violations");

    private static readonly Gauge SlaMonitoredSymbols = Prometheus.Metrics.CreateGauge(
        "mdc_sla_monitored_symbols",
        "Number of symbols registered for data freshness monitoring");

    private static readonly Gauge SlaFreshnessScore = Prometheus.Metrics.CreateGauge(
        "mdc_sla_freshness_score",
        "Overall data freshness score (0-100)");

    private static readonly Gauge SlaHealthySymbols = Prometheus.Metrics.CreateGauge(
        "mdc_sla_healthy_symbols",
        "Number of symbols within SLA thresholds");

    private static readonly Gauge SlaViolationSymbols = Prometheus.Metrics.CreateGauge(
        "mdc_sla_violation_symbols",
        "Number of symbols currently in SLA violation");

    private static readonly Histogram SlaFreshnessMs = Prometheus.Metrics.CreateHistogram(
        "mdc_sla_freshness_milliseconds",
        "Distribution of data freshness (time since last event) in milliseconds",
        new HistogramConfiguration
        {
            LabelNames = new[] { "symbol" },
            Buckets = new double[] { 100, 500, 1000, 5000, 10000, 30000, 60000, 120000, 300000 }
        });

    // WAL recovery: mdc_wal_recovery_events_total, mdc_wal_recovery_corrupted_records_total and
    // mdc_wal_recovery_duration_seconds are registered and written by WriteAheadLog itself, at the
    // end of each recovery pass. They used to be registered here as well, with different help
    // text and a RecordWalRecovery writer that nothing called.

    // Distinct from mdc_wal_recovery_events_total, which counts checksum-valid records the WAL
    // scan found. This counts records a replay consumer drove all the way to durable primary
    // storage, so records dropped as unreadable payloads never appear here. Alerting on
    // recovery success wants this series; the gap between the two is the corruption tail.
    private static readonly Counter WalReplayedEventsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_wal_replayed_events_total",
        "Total number of WAL records durably replayed to primary storage during recovery");

    // Dedup suppression by source and event type (data-pipeline-009)
    private static readonly Counter DeduplicatedEventsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_events_deduplicated_total",
        "Total number of events suppressed as duplicates, by event source and event type",
        new CounterConfiguration { LabelNames = new[] { "source", "event_type" } });

    // Provider reconnection metrics (labeled by provider and outcome)
    private static readonly Counter ProviderReconnectionAttemptsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_provider_reconnection_attempts_total",
        "Total reconnection attempts per provider and outcome",
        new CounterConfiguration { LabelNames = new[] { "provider", "outcome" } });

    // Migration diagnostics counters (Phase 0 — temporary observability for migration)
    private static readonly Counter MigrationStreamingFactoryHits = Prometheus.Metrics.CreateCounter(
        "mdc_migration_streaming_factory_hits_total",
        "Total streaming client factory invocations (migration diagnostics)");

    private static readonly Counter MigrationBackfillFactoryHits = Prometheus.Metrics.CreateCounter(
        "mdc_migration_backfill_factory_hits_total",
        "Total backfill provider creation calls (migration diagnostics)");

    private static readonly Counter MigrationReconnectAttempts = Prometheus.Metrics.CreateCounter(
        "mdc_migration_reconnect_attempts_total",
        "Total reconnect attempts across all providers (migration diagnostics)");

    private static readonly Counter MigrationReconnectSuccesses = Prometheus.Metrics.CreateCounter(
        "mdc_migration_reconnect_successes_total",
        "Total successful reconnections (migration diagnostics)");

    private static readonly Counter MigrationReconnectFailures = Prometheus.Metrics.CreateCounter(
        "mdc_migration_reconnect_failures_total",
        "Total failed reconnections (migration diagnostics)");

    private static readonly Gauge MigrationProvidersRegistered = Prometheus.Metrics.CreateGauge(
        "mdc_migration_providers_registered",
        "Total providers registered in the registry (migration diagnostics)");

    private static readonly Gauge MigrationStreamingFactoriesRegistered = Prometheus.Metrics.CreateGauge(
        "mdc_migration_streaming_factories_registered",
        "Total streaming factories registered (migration diagnostics)");

    // Canonicalization metrics (Phase 2)
    private static readonly Counter CanonicalizationEventsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_canonicalization_events_total",
        "Total number of events processed through canonicalization");

    private static readonly Counter CanonicalizationSkippedTotal = Prometheus.Metrics.CreateCounter(
        "mdc_canonicalization_skipped_total",
        "Total number of events skipped by canonicalization (non-pilot or heartbeat)");

    private static readonly Counter CanonicalizationUnresolvedTotal = Prometheus.Metrics.CreateCounter(
        "mdc_canonicalization_unresolved_total",
        "Total number of events with unresolved canonical symbols");

    private static readonly Counter CanonicalizationDualWritesTotal = Prometheus.Metrics.CreateCounter(
        "mdc_canonicalization_dual_writes_total",
        "Total number of events dual-written (raw + canonical) during Phase 2 validation");

    private static readonly Counter CanonicalizationQuarantinedTotal = Prometheus.Metrics.CreateCounter(
        "mdc_canonicalization_quarantined_total",
        "Total number of unresolved-symbol events written to the quarantine sink");

    private static readonly Gauge CanonicalizationVersionActive = Prometheus.Metrics.CreateGauge(
        "mdc_canonicalization_version_active",
        "Currently active canonicalization mapping version");

    // Validation pipeline metrics
    private static readonly Counter ValidationRejectedTotal = Prometheus.Metrics.CreateCounter(
        "mdc_validation_rejected_total",
        "Total number of events rejected by the F# validation stage, labelled by error type",
        new CounterConfiguration { LabelNames = new[] { "error_type" } });

    private static readonly Gauge ValidationPassRatePercent = Prometheus.Metrics.CreateGauge(
        "mdc_validation_pass_rate_percent",
        "Percentage of validated events that passed (0–100). 100 when validation is disabled or no events seen.");

    // Symbol-level metrics (with labels)
    private static readonly Counter TradesBySymbol = Prometheus.Metrics.CreateCounter(
        "mdc_trades_by_symbol_total",
        "Total number of trades per symbol",
        new CounterConfiguration
        {
            LabelNames = new[] { "symbol", "venue" }
        });

    private static readonly Gauge LastTradePrice = Prometheus.Metrics.CreateGauge(
        "mdc_last_trade_price",
        "Last trade price per symbol",
        new GaugeConfiguration
        {
            LabelNames = new[] { "symbol" }
        });

    private static readonly Histogram TradeSizeDistribution = Prometheus.Metrics.CreateHistogram(
        "mdc_trade_size",
        "Distribution of trade sizes",
        new HistogramConfiguration
        {
            LabelNames = new[] { "symbol" },
            Buckets = new double[] { 1, 10, 50, 100, 500, 1000, 5000, 10000, 50000 }
        });

    // Kernel quality and trustworthiness metrics
    private static readonly Histogram KernelExecutionLatencyMs = Prometheus.Metrics.CreateHistogram(
        "mdc_kernel_execution_latency_milliseconds",
        "Kernel execution latency in milliseconds by domain",
        new HistogramConfiguration
        {
            LabelNames = new[] { "domain" },
            Buckets = new double[] { 0.1, 0.5, 1, 2, 5, 10, 25, 50, 100, 250, 500, 1000 }
        });

    private static readonly Counter KernelExecutionsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_kernel_executions_total",
        "Total kernel executions by domain",
        new CounterConfiguration { LabelNames = new[] { "domain" } });

    private static readonly Gauge KernelThroughputPerMinute = Prometheus.Metrics.CreateGauge(
        "mdc_kernel_throughput_per_minute",
        "Kernel executions per minute by domain",
        new GaugeConfiguration { LabelNames = new[] { "domain" } });

    private static readonly Gauge KernelLatencyPercentileMs = Prometheus.Metrics.CreateGauge(
        "mdc_kernel_latency_percentile_milliseconds",
        "Kernel latency percentile in milliseconds by domain and percentile",
        new GaugeConfiguration { LabelNames = new[] { "domain", "percentile" } });

    private static readonly Counter KernelDeterminismChecksTotal = Prometheus.Metrics.CreateCounter(
        "mdc_kernel_determinism_checks_total",
        "Total kernel determinism checks by domain and outcome",
        new CounterConfiguration { LabelNames = new[] { "domain", "outcome" } });

    private static readonly Gauge KernelReasonCoveragePercent = Prometheus.Metrics.CreateGauge(
        "mdc_kernel_reason_code_coverage_percent",
        "Percentage of kernel outputs with structured reason codes by domain",
        new GaugeConfiguration { LabelNames = new[] { "domain" } });

    private static readonly Gauge KernelDriftScore = Prometheus.Metrics.CreateGauge(
        "mdc_kernel_drift_score",
        "Distribution-shift drift score by domain and metric",
        new GaugeConfiguration { LabelNames = new[] { "domain", "metric" } });

    private static readonly Gauge KernelCriticalSeverityRate = Prometheus.Metrics.CreateGauge(
        "mdc_kernel_critical_severity_rate",
        "Current critical-severity rate (0-1) by domain",
        new GaugeConfiguration { LabelNames = new[] { "domain" } });

    private static readonly Counter KernelCriticalSeverityJumpAlertsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_kernel_critical_severity_jump_alerts_total",
        "Total alerts raised for sudden jumps in kernel critical-severity rate by domain",
        new CounterConfiguration { LabelNames = new[] { "domain" } });

    private static readonly Counter RunContinuityMissingLineageTotal = Prometheus.Metrics.CreateCounter(
        "mdc_run_continuity_missing_lineage_total",
        "Total run continuity failures where required lineage or trace metadata is missing",
        new CounterConfiguration { LabelNames = new[] { "surface", "failure_kind" } });

    private static readonly Counter RunContinuityStaleProjectionTotal = Prometheus.Metrics.CreateCounter(
        "mdc_run_continuity_stale_projection_total",
        "Total run continuity failures where projected readiness evidence is stale or drifted",
        new CounterConfiguration { LabelNames = new[] { "surface", "failure_kind" } });

    private static readonly Counter RunContinuityUnresolvedBlockerLinkageTotal = Prometheus.Metrics.CreateCounter(
        "mdc_run_continuity_unresolved_blocker_linkage_total",
        "Total run continuity failures where blocking work items lack navigable linkage",
        new CounterConfiguration { LabelNames = new[] { "surface", "failure_kind" } });

    private static readonly Counter RunContinuityCrossSurfaceIdentityMismatchTotal = Prometheus.Metrics.CreateCounter(
        "mdc_run_continuity_cross_surface_identity_mismatch_total",
        "Total run continuity failures where canonical run identity disagrees across shared surfaces",
        new CounterConfiguration { LabelNames = new[] { "surface", "failure_kind" } });

    // Pipeline backlog and consumer health (refreshed on the scrape from EventPipeline.GetStatistics,
    // so nothing is added to the publish or consume hot path). The {pipeline} label separates the
    // live collector pipeline from any other pipeline instance a host exports.
    private static readonly string[] PipelineLabel = ["pipeline"];

    private static readonly Gauge PipelineQueueDepth = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_queue_depth", "Events currently queued in the pipeline channel",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelineQueueCapacity = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_queue_capacity", "Configured capacity of the pipeline channel",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelineQueueUtilizationRatio = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_queue_utilization_ratio", "Pipeline channel fill level (0-1)",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelinePeakQueueDepth = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_peak_queue_depth", "Highest sampled pipeline channel depth since the pipeline started",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Counter PipelineDropsByReason = Prometheus.Metrics.CreateCounter(
        "mdc_pipeline_dropped_events_total", "Queue drops by backpressure policy",
        new CounterConfiguration { LabelNames = ["reason"] });

    internal static void RecordPipelineDrop(string reason) => PipelineDropsByReason.WithLabels(reason).Inc();

    private static readonly Gauge CheckpointPending = Prometheus.Metrics.CreateGauge(
        "mdc_checkpoint_pending_events", "Stored events awaiting checkpoint",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge CheckpointAge = Prometheus.Metrics.CreateGauge(
        "mdc_checkpoint_oldest_pending_seconds", "Age of the oldest batch awaiting checkpoint",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelineSecondsSinceLastFlush = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_seconds_since_last_flush", "Seconds since the pipeline last flushed its storage sink",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelineOldestInFlightSeconds = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_oldest_inflight_seconds", "Age of the oldest active batch or checkpoint in seconds, zero when idle",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelineConsumersActive = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_consumers_active", "Pipeline consumer tasks currently running",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Gauge PipelineConsumersFaulted = Prometheus.Metrics.CreateGauge(
        "mdc_pipeline_consumers_faulted", "Pipeline consumer tasks that have terminated with a fault",
        new GaugeConfiguration { LabelNames = PipelineLabel });

    private static readonly Counter PipelineConsumerFailures = Prometheus.Metrics.CreateCounter(
        "mdc_pipeline_consumer_failures_total", "Pipeline consumer loop iterations that failed and were retried",
        new CounterConfiguration { LabelNames = PipelineLabel });

    private static readonly Counter PipelineEventsConsumed = Prometheus.Metrics.CreateCounter(
        "mdc_pipeline_events_consumed_total", "Events the pipeline finished processing: handed to storage, or rejected",
        new CounterConfiguration { LabelNames = PipelineLabel });

    /// <summary>The <c>pipeline</c> label value for the host's live market-data pipeline.</summary>
    public const string LivePipelineLabel = "live";

    // Free space on the volumes holding monitored storage paths (the data root, which also holds
    // the WAL). Read from SystemHealthChecker's cached snapshot on the scrape, so no disk probe
    // runs on the request path.
    private static readonly Gauge DiskFreeBytes = Prometheus.Metrics.CreateGauge(
        "mdc_disk_free_bytes", "Free bytes available to Meridian on the volume holding a monitored storage path",
        new GaugeConfiguration { LabelNames = ["path"] });

    private static readonly Gauge DiskTotalBytes = Prometheus.Metrics.CreateGauge(
        "mdc_disk_total_bytes", "Total size in bytes of the volume holding a monitored storage path",
        new GaugeConfiguration { LabelNames = ["path"] });

    private const double BytesPerGb = 1024d * 1024d * 1024d;

    /// <summary>
    /// Updates the disk-space series from a <see cref="SystemHealthChecker"/> snapshot.
    /// </summary>
    public static void UpdateDiskMetrics(IReadOnlyList<DiskSpaceInfo> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        foreach (var disk in disks)
        {
            DiskFreeBytes.WithLabels(disk.Path).Set(Math.Max(0d, disk.FreeSpaceGb * BytesPerGb));
            DiskTotalBytes.WithLabels(disk.Path).Set(Math.Max(0d, disk.TotalSpaceGb * BytesPerGb));
        }
    }

    // Backfill runs. A backfill runs its own pipeline with run-scoped counters, so these are the
    // only process-wide record of whether backfills succeed and how long they take.
    private static readonly Counter BackfillRunsTotal = CreateBackfillRunsCounter();

    private static Counter CreateBackfillRunsCounter()
    {
        var counter = Prometheus.Metrics.CreateCounter(
            "mdc_backfill_runs_total",
            "Backfill runs by source (on_demand, scheduled) and outcome (succeeded, failed, error, cancelled, rejected)",
            new CounterConfiguration { LabelNames = ["source", "outcome"] });

        // Export the failure series at zero from the start. A series whose first sample is already 1
        // has no increase, so MeridianBackfillFailing would miss the first failure after a restart.
        foreach (var source in new[] { BackfillSource.OnDemand, BackfillSource.Scheduled })
        {
            counter.WithLabels(source, BackfillOutcome.Failed);
            counter.WithLabels(source, BackfillOutcome.Error);
        }
        return counter;
    }

    private static readonly Histogram BackfillDurationSeconds = Prometheus.Metrics.CreateHistogram(
        "mdc_backfill_duration_seconds", "Wall-clock duration of backfill runs",
        new HistogramConfiguration
        {
            LabelNames = ["source", "outcome"],
            Buckets = [1, 5, 15, 60, 300, 900, 1800, 3600, 7200, 14400]
        });

    /// <summary>
    /// Records one backfill run's outcome and duration.
    /// </summary>
    /// <param name="source">One of the <see cref="BackfillSource"/> values.</param>
    /// <param name="outcome">One of the <see cref="BackfillOutcome"/> values.</param>
    /// <param name="duration">Time from admission to completion.</param>
    public static void RecordBackfillRun(string source, string outcome, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(outcome);
        BackfillRunsTotal.WithLabels(source, outcome).Inc();
        BackfillDurationSeconds.WithLabels(source, outcome).Observe(Math.Max(0d, duration.TotalSeconds));
    }

    private static readonly Counter ReferenceImportRowsTotal = Prometheus.Metrics.CreateCounter(
        "mdc_reference_import_rows_total", "Security Master reference-data import rows by source and outcome (imported, staged, skipped, failed)",
        new CounterConfiguration { LabelNames = ["source", "outcome"] });

    private static readonly Gauge ReferenceImportLastSuccess = Prometheus.Metrics.CreateGauge(
        "mdc_reference_import_last_success_timestamp_seconds", "Unix time of the last reference-data import with no failed rows, by source",
        new GaugeConfiguration { LabelNames = ["source"] });

    /// <summary>
    /// Records one Security Master reference-data import run. The last-success gauge only moves
    /// when no row failed, so alerting on its age catches both missed and failing runs.
    /// <paramref name="staged"/> counts creation drafts that wait for a second person's approval.
    /// </summary>
    public static void RecordReferenceImport(
        string source, int imported, int skipped, int failed, DateTimeOffset completedAtUtc, int staged = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ReferenceImportRowsTotal.WithLabels(source, "imported").Inc(Math.Max(0, imported));
        if (staged > 0)
            ReferenceImportRowsTotal.WithLabels(source, "staged").Inc(staged);
        ReferenceImportRowsTotal.WithLabels(source, "skipped").Inc(Math.Max(0, skipped));
        ReferenceImportRowsTotal.WithLabels(source, "failed").Inc(Math.Max(0, failed));
        if (failed == 0)
            ReferenceImportLastSuccess.WithLabels(source).Set(completedAtUtc.ToUnixTimeSeconds());
    }

    /// <summary>Current value of <c>mdc_reference_import_rows_total</c>.</summary>
    public static double ReferenceImportRowsValue(string source, string outcome) => ReferenceImportRowsTotal.WithLabels(source, outcome).Value;

    /// <summary>Current value of <c>mdc_reference_import_last_success_timestamp_seconds</c>.</summary>
    public static double ReferenceImportLastSuccessValue(string source) => ReferenceImportLastSuccess.WithLabels(source).Value;

    /// <summary>Current value of <c>mdc_backfill_runs_total</c>.</summary>
    public static double BackfillRunsValue(string source, string outcome) => BackfillRunsTotal.WithLabels(source, outcome).Value;

    /// <summary>The <c>source</c> label values of <c>mdc_backfill_runs_total</c>.</summary>
    public static class BackfillSource
    {
        /// <summary>A person, an API call or gap remediation asked for the run.</summary>
        public const string OnDemand = "on_demand";

        /// <summary>A schedule started the run, on time or as catch-up.</summary>
        public const string Scheduled = "scheduled";
    }

    /// <summary>The <c>outcome</c> label values of <c>mdc_backfill_runs_total</c>.</summary>
    public static class BackfillOutcome
    {
        /// <summary>The run completed and reported success.</summary>
        public const string Succeeded = "succeeded";

        /// <summary>The run completed but reported failure (for example every provider failed).</summary>
        public const string Failed = "failed";

        /// <summary>The run threw an unexpected exception.</summary>
        public const string Error = "error";

        /// <summary>The run was cancelled.</summary>
        public const string Cancelled = "cancelled";

        /// <summary>The request was refused before fetching (for example a clone conflict).</summary>
        public const string Rejected = "rejected";
    }

    /// <summary>
    /// Updates all Prometheus metrics from the current Metrics snapshot.
    /// Should be called periodically (e.g., every 1-5 seconds) to keep metrics current.
    /// </summary>
    // Cumulative bases and last-seen values for each resettable source total, keyed by series.
    // A reset is detected as "current is below what we last saw"; the pre-reset value is then
    // added to the base so the exported counter never goes backwards and never stalls.
    /// <summary>
    /// Current value of <c>mdc_events_published_total</c> as exported.
    /// </summary>
    /// <remarks>
    /// Exposed so the reset-crossing behaviour of <see cref="UpdateFromSnapshot"/> can be asserted
    /// directly rather than by parsing the exposition text.
    /// </remarks>
    public static double PublishedEventsValue => PublishedEvents.Value;

    private static readonly object ResettableTotalLock = new();
    private static readonly Dictionary<string, (long Base, long Last)> ResettableTotals = new();

    private const string PublishedKey = "published";
    private const string DroppedKey = "dropped";
    private const string IntegrityKey = "integrity";
    private const string TradesKey = "trades";
    private const string DepthUpdatesKey = "depth_updates";
    private const string QuotesKey = "quotes";
    private const string HistoricalBarsKey = "historical_bars";

    /// <summary>
    /// Translates a resettable source total into a monotonic counter value.
    /// </summary>
    /// <remarks>
    /// Callers must hold <see cref="ResettableTotalLock"/>. Returns the value the Prometheus
    /// counter should hold: the sum of every completed pre-reset run plus the current total.
    /// </remarks>
    private static long MirrorResettableTotal(string key, long current)
    {
        ResettableTotals.TryGetValue(key, out var state);

        // A source total that moved backwards can only mean the underlying counter was reset.
        if (current < state.Last)
            state.Base += state.Last;

        state.Last = current;
        ResettableTotals[key] = state;
        return state.Base + current;
    }

    public static void UpdateFromSnapshot()
    {
        var combined = Meridian.Platform.Tracing.Metrics.GetCombinedSnapshot();
        var snapshot = combined.Core;
        var resubSnapshot = combined.Resubscription;

        // Mirror the resettable source totals into monotonic counters. Metrics.Reset() zeroes every
        // total (BackfillCoordinator.RunAsync used to call it on every run; backfills now count into
        // run-scoped metrics, but Reset() remains public). IncTo cannot decrease a counter, so after
        // a reset the exported series would freeze at its pre-reset value until the fresh total
        // climbed back past it, and rate() would read zero across that stretch, which is what
        // MeridianNoEventsPublished treats as a stalled feed. MirrorResettableTotal carries the
        // pre-reset total forward instead, so the counter keeps increasing across a reset.
        lock (ResettableTotalLock)
        {
            PublishedEvents.IncTo(MirrorResettableTotal(PublishedKey, snapshot.Published));
            DroppedEvents.IncTo(MirrorResettableTotal(DroppedKey, snapshot.Dropped));
            IntegrityEvents.IncTo(MirrorResettableTotal(IntegrityKey, snapshot.Integrity));
            TradeEvents.IncTo(MirrorResettableTotal(TradesKey, snapshot.Trades));
            DepthUpdateEvents.IncTo(MirrorResettableTotal(DepthUpdatesKey, snapshot.DepthUpdates));
            QuoteEvents.IncTo(MirrorResettableTotal(QuotesKey, snapshot.Quotes));
            HistoricalBarEvents.IncTo(MirrorResettableTotal(HistoricalBarsKey, snapshot.HistoricalBars));
        }

        // Update rate gauges
        EventsPerSecond.Set(snapshot.EventsPerSecond);
        TradesPerSecond.Set(snapshot.TradesPerSecond);
        DepthUpdatesPerSecond.Set(snapshot.DepthUpdatesPerSecond);
        HistoricalBarsPerSecond.Set(snapshot.HistoricalBarsPerSecond);
        DropRatePercent.Set(snapshot.DropRate);

        // Update latency gauges
        AverageLatencyUs.Set(snapshot.AverageLatencyUs);
        MinLatencyUs.Set(snapshot.MinLatencyUs);
        MaxLatencyUs.Set(snapshot.MaxLatencyUs);

        // Update GC counters
        Gc0Collections.IncTo(snapshot.Gc0Collections);
        Gc1Collections.IncTo(snapshot.Gc1Collections);
        Gc2Collections.IncTo(snapshot.Gc2Collections);

        // Update memory gauges
        MemoryUsageMb.Set(snapshot.MemoryUsageMb);
        HeapSizeMb.Set(snapshot.HeapSizeMb);

        // Update resubscription / reconnection metrics
        ResubscribeAttempts.IncTo(resubSnapshot.ResubscribeAttempts);
        ResubscribeSuccesses.IncTo(resubSnapshot.ResubscribeSuccesses);
        ResubscribeFailures.IncTo(resubSnapshot.ResubscribeFailures);
        RateLimitedSkips.IncTo(resubSnapshot.RateLimitedSkips);
        CircuitBreakerOpens.IncTo(resubSnapshot.CircuitBreakerOpens);
        CircuitBreakerCloses.IncTo(resubSnapshot.CircuitBreakerCloses);
        CircuitBreakerHalfOpens.IncTo(resubSnapshot.CircuitBreakerHalfOpens);
        CircuitBreakerState.Set((int)resubSnapshot.CurrentCircuitState);
        SymbolsInCooldown.Set(resubSnapshot.SymbolsInCooldown);
        SymbolsCircuitOpen.Set(resubSnapshot.SymbolsCircuitOpen);
        ResubscribeSuccessRate.Set(resubSnapshot.SuccessRate);
        AverageResubscribeTimeMs.Set(resubSnapshot.AverageResubscribeTimeMs);

        // Update migration diagnostics counters (Phase 0 observability)
        var migrationSnapshot = MigrationDiagnostics.GetSnapshot();
        MigrationStreamingFactoryHits.IncTo(migrationSnapshot.StreamingFactoryHits);
        MigrationBackfillFactoryHits.IncTo(migrationSnapshot.BackfillFactoryHits);
        MigrationReconnectAttempts.IncTo(migrationSnapshot.ReconnectAttempts);
        foreach (var (provider, succeeded, count) in MigrationDiagnostics.GetReconnectOutcomes())
            ProviderReconnectionAttemptsTotal.WithLabels(provider, succeeded ? "success" : "failure").IncTo(count);
        MigrationReconnectSuccesses.IncTo(migrationSnapshot.ReconnectSuccesses);
        MigrationReconnectFailures.IncTo(migrationSnapshot.ReconnectFailures);
        MigrationProvidersRegistered.Set(migrationSnapshot.ProvidersRegistered);
        MigrationStreamingFactoriesRegistered.Set(migrationSnapshot.StreamingFactoriesRegistered);

        // Update canonicalization metrics
        var canonSnapshot = CanonicalizationMetrics.GetSnapshot();
        CanonicalizationVersionActive.Set(canonSnapshot.ActiveVersion);
        if (Volatile.Read(ref _canonicalizationSource) is { } canonicalizationSource)
            UpdateCanonicalizationMetrics(canonicalizationSource());

        // Update validation pipeline metrics
        UpdateValidationMetrics(ValidationMetrics.GetSnapshot());
    }

    /// <summary>
    /// Updates the pipeline backlog and consumer-health series from a pipeline statistics snapshot.
    /// </summary>
    /// <remarks>
    /// Called on the <c>/metrics</c> scrape with <c>EventPipeline.GetStatistics()</c>, so the values
    /// are read when Prometheus asks rather than maintained on the hot path. The consumer-failure
    /// total is mirrored through the same reset-tolerant path as the event totals, so a pipeline
    /// that is rebuilt (and starts its own count at zero) never makes the exported counter go
    /// backwards.
    /// </remarks>
    public static void UpdatePipelineMetrics(in PipelineStatistics statistics, string pipeline = LivePipelineLabel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeline);

        CheckpointPending.WithLabels(pipeline).Set(statistics.CheckpointPendingEvents);
        CheckpointAge.WithLabels(pipeline).Set(statistics.OldestPendingAge.TotalSeconds);
        PipelineQueueDepth.WithLabels(pipeline).Set(statistics.CurrentQueueSize);
        PipelineQueueCapacity.WithLabels(pipeline).Set(statistics.QueueCapacity);
        // PipelineStatistics.QueueUtilization is a percentage (0-100); the ratio form is the
        // Prometheus convention and keeps alert thresholds unit-free.
        PipelineQueueUtilizationRatio.WithLabels(pipeline).Set(
            statistics.QueueCapacity > 0 ? statistics.QueueUtilization / 100d : 0d);
        PipelinePeakQueueDepth.WithLabels(pipeline).Set(statistics.PeakQueueSize);
        PipelineSecondsSinceLastFlush.WithLabels(pipeline).Set(Math.Max(0d, statistics.TimeSinceLastFlush.TotalSeconds));
        PipelineOldestInFlightSeconds.WithLabels(pipeline).Set(statistics.OldestInFlightAge.TotalSeconds);
        PipelineConsumersActive.WithLabels(pipeline).Set(statistics.ActiveConsumers);
        PipelineConsumersFaulted.WithLabels(pipeline).Set(statistics.FaultedConsumers);

        lock (ResettableTotalLock)
        {
            PipelineConsumerFailures.WithLabels(pipeline).IncTo(
                MirrorResettableTotal("consumer_failures:" + pipeline, statistics.ConsumerIterationFailures));
            PipelineEventsConsumed.WithLabels(pipeline).IncTo(
                MirrorResettableTotal("events_consumed:" + pipeline, statistics.ConsumedCount));
        }
    }

    /// <summary>
    /// Updates Prometheus validation metrics from a <see cref="ValidationMetricsSnapshot"/>.
    /// </summary>
    public static void UpdateValidationMetrics(ValidationMetricsSnapshot snapshot)
    {
        ValidationPassRatePercent.Set(snapshot.PassRatePercent);

        foreach (var kvp in snapshot.RejectedByErrorType)
        {
            ValidationRejectedTotal.WithLabels(kvp.Key).IncTo(kvp.Value);
        }
    }

    /// <summary>
    /// Records a trade event with symbol and venue labels.
    /// Uses cardinality guard to prevent label explosion with many symbols.
    /// </summary>
    /// <remarks>
    /// Fed from <c>QualityMonitoringPublisher</c>'s sample consumer, off the publish path. That
    /// consumer reads a bounded sample buffer, so under sustained overload the trade series can
    /// undercount; the shortfall is visible as the publisher's dropped-sample count.
    /// </remarks>
    public static void RecordTrade(string symbol, string? venue, decimal price, decimal size)
    {
        var safeSymbol = GetSymbolLabel(symbol);
        var safeVenue = string.IsNullOrWhiteSpace(venue) ? "unknown" : venue;
        TradesBySymbol.WithLabels(safeSymbol, safeVenue).Inc();
        LastTradePrice.WithLabels(safeSymbol).Set((double)price);
        TradeSizeDistribution.WithLabels(safeSymbol).Observe((double)size);
    }

    /// <summary>
    /// Records event processing latency in microseconds.
    /// </summary>
    public static void RecordProcessingLatency(double latencyMicroseconds)
    {
        ProcessingLatency.Observe(latencyMicroseconds);
        ProcessingLatencyBuckets.Count(latencyMicroseconds);
    }

    /// <summary>
    /// Records kernel execution latency and throughput for a specific domain.
    /// </summary>
    public static void RecordKernelExecution(string domain, double latencyMilliseconds)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        KernelExecutionsTotal.WithLabels(safeDomain).Inc();
        KernelExecutionLatencyMs.WithLabels(safeDomain).Observe(Math.Max(0, latencyMilliseconds));
    }

    /// <summary>
    /// Sets kernel throughput per minute for a domain.
    /// </summary>
    public static void SetKernelThroughputPerMinute(string domain, double throughputPerMinute)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        KernelThroughputPerMinute.WithLabels(safeDomain).Set(Math.Max(0, throughputPerMinute));
    }

    /// <summary>
    /// Sets kernel latency percentile in milliseconds for a domain.
    /// </summary>
    public static void SetKernelLatencyPercentile(string domain, string percentile, double latencyMilliseconds)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        var safePercentile = string.IsNullOrWhiteSpace(percentile) ? "unknown" : percentile.Trim().ToLowerInvariant();
        KernelLatencyPercentileMs.WithLabels(safeDomain, safePercentile).Set(Math.Max(0, latencyMilliseconds));
    }

    /// <summary>
    /// Records one determinism check outcome for a kernel domain.
    /// </summary>
    public static void RecordKernelDeterminismCheck(string domain, bool isMatch)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        KernelDeterminismChecksTotal.WithLabels(safeDomain, isMatch ? "match" : "mismatch").Inc();
    }

    /// <summary>
    /// Sets kernel reason-code coverage percentage for a domain.
    /// </summary>
    public static void SetKernelReasonCoverage(string domain, double coveragePercent)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        KernelReasonCoveragePercent.WithLabels(safeDomain).Set(Math.Clamp(coveragePercent, 0, 100));
    }

    /// <summary>
    /// Sets kernel drift score for a given domain/metric pair.
    /// </summary>
    public static void SetKernelDriftScore(string domain, string metric, double driftScore)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        var safeMetric = string.IsNullOrWhiteSpace(metric) ? "unknown" : metric.Trim().ToLowerInvariant();
        KernelDriftScore.WithLabels(safeDomain, safeMetric).Set(Math.Max(0, driftScore));
    }

    /// <summary>
    /// Sets current critical severity rate for a domain and optionally records alert count.
    /// </summary>
    public static void SetKernelCriticalSeverityRate(string domain, double criticalRate, bool raiseJumpAlert)
    {
        var safeDomain = string.IsNullOrWhiteSpace(domain) ? "unknown" : domain.Trim().ToLowerInvariant();
        KernelCriticalSeverityRate.WithLabels(safeDomain).Set(Math.Clamp(criticalRate, 0, 1));
        if (raiseJumpAlert)
        {
            KernelCriticalSeverityJumpAlertsTotal.WithLabels(safeDomain).Inc();
        }
    }

    /// <summary>
    /// Updates SLA metrics from a DataFreshnessSlaMonitor snapshot (ADQ-4.5).
    /// </summary>
    public static void UpdateSlaMetrics(SlaStatusSnapshot snapshot)
    {
        Volatile.Write(ref _lastSlaSnapshot, snapshot);
        SlaViolationsTotal.IncTo(snapshot.TotalViolations);
        SlaCurrentViolations.Set(snapshot.ViolationSymbols);
        SlaMonitoredSymbols.Set(snapshot.TotalSymbols);
        SlaFreshnessScore.Set(snapshot.OverallFreshnessScore);
        SlaHealthySymbols.Set(snapshot.HealthySymbols);
        SlaViolationSymbols.Set(snapshot.ViolationSymbols);

        // Record per-symbol freshness (with cardinality guard)
        foreach (var status in snapshot.SymbolStatuses)
        {
            if (status.IsWithinMarketHours && status.State != SlaState.NoData && status.FreshnessMs < double.MaxValue)
            {
                var safeSymbol = GetSymbolLabel(status.Symbol);
                SlaFreshnessMs.WithLabels(safeSymbol).Observe(status.FreshnessMs);
            }
        }
    }

    /// <summary>
    /// Adds the WAL records a recovery batch just replayed durably to primary storage. Callers
    /// publish as each batch crosses its durability boundary rather than at the end of the
    /// pass, so a later failure cannot strand the telemetry of records that are already durable
    /// and will never be enumerated again.
    /// </summary>
    /// <param name="newlyReplayedEvents">
    /// Records replayed by this batch alone, not a running total: the series is a cumulative
    /// counter, so a process that recovers 100 records and later another 10 must report 110.
    /// Raising it to a per-pass maximum instead would leave the second pass invisible, because
    /// each pass counts from zero.
    /// </param>
    /// <summary>Counts one event suppressed as a duplicate.</summary>
    public static void RecordDeduplicated(string source, MarketEventType eventType)
        => DeduplicatedEventsTotal.WithLabels(source, eventType.ToString()).Inc();

    public static void RecordWalReplay(long newlyReplayedEvents)
    {
        if (newlyReplayedEvents <= 0)
            return;

        WalReplayedEventsTotal.Inc(newlyReplayedEvents);
    }

    private static Func<CanonicalizationMetricsSnapshot>? _canonicalizationSource;

    /// <summary>
    /// Registers the live <c>CanonicalizingPublisher</c> whose counts feed the
    /// <c>mdc_canonicalization_*</c> counters on each scrape. The composition root calls this with
    /// the publisher it actually wires into the live chain; when canonicalization is disabled
    /// nothing is registered and the counters stay at zero.
    /// </summary>
    public static void RegisterCanonicalizationSource(Func<CanonicalizationMetricsSnapshot> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Volatile.Write(ref _canonicalizationSource, source);
    }

    /// <summary>
    /// Updates the canonicalization counters from the live <c>CanonicalizingPublisher</c>'s
    /// <see cref="CanonicalizationMetricsSnapshot"/>. Called on the <c>/metrics</c> scrape; the
    /// active mapping version is set separately by <see cref="UpdateFromSnapshot"/>.
    /// </summary>
    /// <remarks>
    /// The publisher's counts only grow, so <c>IncTo</c> mirrors them without double counting
    /// across scrapes. Its running average duration is not recorded: observing an average into a
    /// histogram once per scrape produced a distribution of scrape-time averages, not of events.
    /// </remarks>
    public static void UpdateCanonicalizationMetrics(CanonicalizationMetricsSnapshot snapshot)
    {
        CanonicalizationEventsTotal.IncTo(snapshot.Canonicalized);
        CanonicalizationSkippedTotal.IncTo(snapshot.Skipped);
        CanonicalizationUnresolvedTotal.IncTo(snapshot.Unresolved);
        CanonicalizationDualWritesTotal.IncTo(snapshot.DualWrites);
        CanonicalizationQuarantinedTotal.IncTo(snapshot.Quarantined);
    }

    /// <summary>
    /// Records a run continuity lineage failure for the specified surface.
    /// </summary>
    public static void RecordRunContinuityMissingLineage(string surface, string failureKind)
    {
        RunContinuityMissingLineageTotal
            .WithLabels(NormalizeContinuityLabel(surface), NormalizeContinuityLabel(failureKind))
            .Inc();
    }

    /// <summary>
    /// Records a run continuity stale projection failure for the specified surface.
    /// </summary>
    public static void RecordRunContinuityStaleProjection(string surface, string failureKind)
    {
        RunContinuityStaleProjectionTotal
            .WithLabels(NormalizeContinuityLabel(surface), NormalizeContinuityLabel(failureKind))
            .Inc();
    }

    /// <summary>
    /// Records a run continuity blocker-linkage failure for the specified surface.
    /// </summary>
    public static void RecordRunContinuityUnresolvedBlockerLinkage(string surface, string failureKind)
    {
        RunContinuityUnresolvedBlockerLinkageTotal
            .WithLabels(NormalizeContinuityLabel(surface), NormalizeContinuityLabel(failureKind))
            .Inc();
    }

    /// <summary>
    /// Records a cross-surface run identity mismatch for the specified surface.
    /// </summary>
    public static void RecordRunContinuityCrossSurfaceIdentityMismatch(string surface, string failureKind)
    {
        RunContinuityCrossSurfaceIdentityMismatchTotal
            .WithLabels(NormalizeContinuityLabel(surface), NormalizeContinuityLabel(failureKind))
            .Inc();
    }

    private static string NormalizeContinuityLabel(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        Span<char> buffer = stackalloc char[value.Length];
        var length = 0;
        var previousWasSeparator = false;

        foreach (var character in value.Trim())
        {
            if (char.IsLetterOrDigit(character))
            {
                buffer[length++] = char.ToLowerInvariant(character);
                previousWasSeparator = false;
                continue;
            }

            if (!previousWasSeparator && length > 0)
            {
                buffer[length++] = '-';
                previousWasSeparator = true;
            }
        }

        if (length > 0 && buffer[length - 1] == '-')
        {
            length--;
        }

        return length == 0 ? "unknown" : new string(buffer[..length]);
    }

    /// <summary>
    /// Gets the Prometheus metrics registry for HTTP export.
    /// Use this with Prometheus.MetricServer or ASP.NET Core middleware.
    /// </summary>
    public static CollectorRegistry Registry => Prometheus.Metrics.DefaultRegistry;
}

/// <summary>
/// Background service that periodically updates Prometheus metrics.
/// </summary>
public sealed class PrometheusMetricsUpdater : IAsyncDisposable
{
    private readonly PeriodicTimer _timer;
    private readonly Task _updateTask;
    private readonly CancellationTokenSource _cts = new();

    public PrometheusMetricsUpdater(TimeSpan updateInterval)
    {
        _timer = new PeriodicTimer(updateInterval);
        _updateTask = UpdateLoopAsync();
    }

    private async Task UpdateLoopAsync(CancellationToken ct = default)
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(_cts.Token))
            {
                PrometheusMetrics.UpdateFromSnapshot();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _timer.Dispose();
        try
        {
            await _updateTask;
        }
        catch
        {
            // Ignore
        }
        _cts.Dispose();
    }
}
