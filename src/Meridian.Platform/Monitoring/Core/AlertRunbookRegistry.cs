using System.Collections.Concurrent;
using Meridian.Core.Monitoring.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Platform.Monitoring.Core;

/// <summary>
/// Provides explicit mapping between alert rules and operator runbook sections.
/// Each entry includes the alert name, severity, runbook URL, probable causes,
/// and immediate mitigation steps.
/// </summary>
/// <remarks>
/// Addresses P0: "Alert-to-runbook linkage is implicit — slower incident triage".
/// This registry makes the linkage programmatic so that alerts dispatched via
/// <see cref="AlertDispatcher"/> can automatically include remediation guidance.
/// </remarks>
public sealed class AlertRunbookRegistry
{
    private readonly ConcurrentDictionary<string, AlertRunbookEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<AlertRunbookRegistry> _log = NullLogger<AlertRunbookRegistry>.Instance;

    private static readonly Lazy<AlertRunbookRegistry> _instance = new(() =>
    {
        var registry = new AlertRunbookRegistry();
        registry.RegisterDefaults();
        return registry;
    });

    public static AlertRunbookRegistry Instance => _instance.Value;

    private AlertRunbookRegistry() { }

    /// <summary>
    /// Registers the default alert-to-runbook mappings matching deploy/monitoring/alert-rules.yml.
    /// </summary>
    private void RegisterDefaults()
    {
        // Health alerts
        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianDown",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Meridian is down",
            RunbookUrl = "docs/operators/operator-runbook.md#application-down",
            SloId = "SLO-AV-001",
            ProbableCauses = new[]
            {
                "Process crashed",
                "Host unreachable",
                "Port blocked by firewall",
                "OOM killed by OS"
            },
            ImmediateActions = new[]
            {
                "Check process status: systemctl status meridian",
                "Check system logs: journalctl -u meridian",
                "Restart service if crashed",
                "Check disk space and memory usage"
            },
            RollbackCriteria = "Health endpoint returns 200 within 30 seconds of restart"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianUnhealthy",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Meridian is shedding a material share of events",
            RunbookUrl = "docs/operators/operator-runbook.md#unhealthy-status",
            SloId = "SLO-ING-002",
            ProbableCauses = new[]
            {
                "Storage sink blocking",
                "Pipeline backpressure",
                "Provider burst exceeding processing capacity",
                "Dependency timeout"
            },
            ImmediateActions = new[]
            {
                "Check /health/detailed for specific failing checks",
                "Review recent error logs",
                "Verify provider connectivity"
            }
        });

        // Pipeline alerts
        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianHighDropRate",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "High pipeline event drop rate",
            RunbookUrl = "docs/operators/operator-runbook.md#high-drop-rate",
            SloId = "SLO-ING-002",
            ProbableCauses = new[]
            {
                "Storage sink blocking (slow disk I/O)",
                "Pipeline queue at capacity",
                "Too many subscriptions for processing capacity"
            },
            ImmediateActions = new[]
            {
                "Check /api/backpressure for queue utilization",
                "Monitor disk I/O latency",
                "Consider reducing symbol subscriptions",
                "Check EventPipeline channel capacity"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianPipelineBackpressure",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Pipeline queue near capacity",
            RunbookUrl = "docs/operators/operator-runbook.md#pipeline-backpressure",
            ProbableCauses = new[]
            {
                "Consumer slower than producer",
                "Storage write latency",
                "Burst of market data events"
            },
            ImmediateActions = new[]
            {
                "Check storage write latency metrics",
                "Verify disk health",
                "Consider pausing non-critical subscriptions"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianPipelineBacklogHigh",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Pipeline channel filling before drops",
            RunbookUrl = "docs/operators/operator-runbook.md#pipeline-backlog",
            ProbableCauses = new[]
            {
                "Storage sink slow or failing",
                "Consumer faulted",
                "Burst of market data events",
                "Channel capacity too small for the inbound rate"
            },
            ImmediateActions = new[]
            {
                "Check mdc_sink_write_failures_total and disk latency on the data root",
                "Check mdc_pipeline_consumers_faulted",
                "Read /api/backpressure",
                "Shed non-critical subscriptions if the sink is healthy but outpaced"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianPipelineConsumerFaulted",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Pipeline consumer task faulted",
            RunbookUrl = "docs/operators/operator-runbook.md#pipeline-consumer-faulted",
            SloId = "SLO-ING-002",
            ProbableCauses = new[]
            {
                "Unhandled exception in the consume loop",
                "Storage sink throwing on every write",
                "Validator or dedup ledger failure"
            },
            ImmediateActions = new[]
            {
                "Read the 'Pipeline consumer iteration failed' lines in <data-root>/_logs",
                "Check mdc_sink_write_failures_total and disk health",
                "Restart the host once the cause is addressed; WAL recovery replays uncommitted events"
            },
            RollbackCriteria = "After restart mdc_pipeline_consumers_faulted is 0 and mdc_pipeline_queue_depth drains"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianPipelineConsumerFailing",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Pipeline persistence failing and retrying",
            RunbookUrl = "docs/operators/operator-runbook.md#pipeline-consumer-failing",
            SloId = "SLO-ING-002",
            ProbableCauses = new[]
            {
                "Data root full or read-only",
                "Storage sink failing",
                "Write-ahead log or dedup ledger unavailable"
            },
            ImmediateActions = new[]
            {
                "Read the 'Pipeline consumer iteration failed' and 'Pipeline checkpoint failed' lines in <data-root>/_logs",
                "Check free space and permissions on the data root",
                "Check mdc_sink_write_failures_total"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianPipelineStalled",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Pipeline queue, batch or checkpoint has stalled",
            RunbookUrl = "docs/operators/operator-runbook.md#pipeline-stalled",
            SloId = "SLO-ING-002",
            ProbableCauses = new[]
            {
                "A disk operation that never returns",
                "A hung storage sink",
                "Persistence failing on every retry"
            },
            ImmediateActions = new[]
            {
                "Check disk latency and free space on the data root",
                "Check mdc_sink_write_failures_total and the last EventPipeline lines in <data-root>/_logs",
                "Restart the host if the disk is healthy; WAL recovery replays unacknowledged events"
            },
            RollbackCriteria = "Check that the queue drains and mdc_pipeline_oldest_inflight_seconds returns below 300"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianNoEventsPublished",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "No events published in 10 minutes",
            RunbookUrl = "docs/operators/operator-runbook.md#no-events",
            SloId = "SLO-DC-002",
            ProbableCauses = new[]
            {
                "All providers disconnected",
                "Market closed (check TradingCalendar)",
                "Subscription failure",
                "Network outage"
            },
            ImmediateActions = new[]
            {
                "Check /api/providers/status for connection state",
                "Verify market hours via TradingCalendar",
                "Test provider connectivity"
            }
        });

        // Provider alerts
        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianFeedDown",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Streaming feed down",
            RunbookUrl = "docs/operators/operator-runbook.md#feed-down",
            SloId = "SLO-PC-001",
            ProbableCauses = new[]
            {
                "Provider outage",
                "Network or proxy failure",
                "TWS or Gateway not running",
                "Credentials rejected",
                "Connection limit reached"
            },
            ImmediateActions = new[]
            {
                "Read lastFailureKind and isReconnecting on /api/providers/status",
                "If isReconnecting is false, fix the credentials or configuration and restart",
                "Otherwise check the provider status page and network path",
                "Fail over if a backup is configured and has not taken over"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianProviderDisconnected",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Data provider disconnected",
            RunbookUrl = "docs/operators/operator-runbook.md#provider-disconnected",
            SloId = "SLO-PC-001",
            ProbableCauses = new[]
            {
                "API key expired or invalid",
                "Provider service outage",
                "Network connectivity issue",
                "Rate limit exceeded"
            },
            ImmediateActions = new[]
            {
                "Check provider status page",
                "Verify API credentials",
                "Check rate limit counters",
                "Trigger manual reconnect or failover"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianHighProviderLatency",
            Severity = "warning",
            IncidentPriority = "P3",
            Summary = "High event processing latency (P99)",
            RunbookUrl = "docs/operators/operator-runbook.md#high-latency",
            SloId = "SLO-ING-001",
            ProbableCauses = new[]
            {
                "Slow storage flush or fsync on the data root",
                "Growing channel backlog",
                "WAL or validation work per batch",
                "Host CPU pressure"
            },
            ImmediateActions = new[]
            {
                "Check mdc_pipeline_queue_utilization_ratio for a filling queue",
                "Check mdc_sink_write_failures_total and Failed to flush lines in <data-root>/_logs",
                "Check disk latency and mdc_disk_free_bytes on the data root",
                "For provider-side delay, which this alert does not measure, check /api/providers/latency"
            }
        });

        // Storage alerts
        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianStorageWriteErrors",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Storage write errors detected",
            RunbookUrl = "docs/operators/operator-runbook.md#storage-write-errors",
            SloId = "SLO-ST-001",
            ProbableCauses = new[]
            {
                "Disk full",
                "Filesystem permissions issue",
                "I/O errors on disk",
                "WAL corruption",
                "Storage path misconfigured"
            },
            ImmediateActions = new[]
            {
                "Check disk space immediately",
                "Verify storage path permissions",
                "Check WAL integrity",
                "Review storage error logs for root cause"
            },
            RollbackCriteria = "The affected window is reconciled and a subsequent restart recovers with zero corrupted records"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianSlowRequests",
            Severity = "warning",
            IncidentPriority = "P3",
            Summary = "API route p95 response time above threshold",
            RunbookUrl = "docs/operators/operator-runbook.md#slow-requests",
            ProbableCauses = new[]
            {
                "Expensive report or read-model query",
                "Storage latency",
                "Lock contention",
                "Slow downstream dependency",
                "Host CPU or memory pressure"
            },
            ImmediateActions = new[]
            {
                "Find the route's Slow request lines in <data-root>/_logs for status and trace ids",
                "Check host CPU and memory and mdc_pipeline_queue_utilization_ratio",
                "Check storage latency and mdc_disk_free_bytes",
                "Correlate trace ids when tracing is enabled"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianDiskSpaceLow",
            Severity = "warning",
            IncidentPriority = "P3",
            Summary = "Low disk space on the data-root volume",
            RunbookUrl = "docs/operators/operator-runbook.md#disk-space-low",
            ProbableCauses = new[]
            {
                "Data growth without retention",
                "Large backfill",
                "Log or archive accumulation",
                "Another process filling the volume"
            },
            ImmediateActions = new[]
            {
                "Check retention settings (Storage RetentionDays / MaxTotalBytes)",
                "Archive or move cold data",
                "Check _logs and archive sizes under the data root"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianDiskSpaceCritical",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Data-root volume nearly full",
            RunbookUrl = "docs/operators/operator-runbook.md#disk-space-low",
            SloId = "SLO-ST-001",
            ProbableCauses = new[]
            {
                "Data growth without retention",
                "Large backfill",
                "Log or archive accumulation",
                "Another process filling the volume"
            },
            ImmediateActions = new[]
            {
                "Free space immediately (move cold data or archives off the volume)",
                "Pause backfills",
                "Watch mdc_sink_write_failures_total",
                "Tighten retention once stable"
            },
            RollbackCriteria = "mdc_disk_free_bytes is above 10 GiB and mdc_sink_write_failures_total is not increasing"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianCheckpointOverdue",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Pipeline checkpoint overdue",
            RunbookUrl = "docs/operators/operator-runbook.md#pipeline-consumer-failing",
            SloId = "SLO-ST-001",
            ProbableCauses = ["Slow disk", "Blocked flush", "Unavailable dedup ledger"],
            ImmediateActions = ["Check disk space and checkpoint logs", "Preserve the WAL"],
            RollbackCriteria = "Oldest pending age falls below 30 seconds and pending events drain"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianSinkUndelivered",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Storage sink has undelivered events",
            RunbookUrl = "docs/operators/operator-runbook.md#sink-write-failures",
            SloId = "SLO-ST-001",
            ProbableCauses = ["Open sink circuit", "Unavailable disk"],
            ImmediateActions = ["Restore sink access", "Monitor redelivery and preserve backlog files"],
            RollbackCriteria = "Undelivered events return to zero"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianSinkWriteFailing",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Storage sink writes failing",
            RunbookUrl = "docs/operators/operator-runbook.md#sink-write-failures",
            SloId = "SLO-ST-001",
            ProbableCauses = new[]
            {
                "Disk full",
                "Filesystem permissions issue",
                "I/O errors on disk",
                "Storage path unmounted or misconfigured"
            },
            ImmediateActions = new[]
            {
                "Check free space on the data root",
                "Read the 'Failed to flush' lines in <data-root>/_logs for the path and exception",
                "Verify path ownership and mount state",
                "Prefer fixing the cause before restarting; failed batches stay buffered and are retried in place"
            },
            RollbackCriteria = "mdc_sink_write_failures_total stops increasing and mdc_pipeline_seconds_since_last_flush returns to the flush interval"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianDirectoryFsyncFailures",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Directory fsync failures detected",
            RunbookUrl = "docs/operators/operator-runbook.md#directory-fsync-failures",
            ProbableCauses = new[]
            {
                "I/O errors on disk",
                "Disk full",
                "File-descriptor exhaustion (EMFILE/ENFILE) that persisted after one retry",
                "Failing volume"
            },
            ImmediateActions = new[]
            {
                "Check kernel and storage logs for I/O errors",
                "Search Error logs for 'Directory fsync failed' or 'Unable to open directory for fsync'",
                "Check disk space and open-file limits",
                "Restart once the volume is healthy"
            },
            RollbackCriteria = "The volume is healthy and the restarted process records no further open or fsync directory sync failures"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianLowDataQuality",
            Severity = "warning",
            IncidentPriority = "P3",
            Summary = "Low data quality score",
            RunbookUrl = "docs/operators/operator-runbook.md#low-data-quality",
            SloId = "SLO-DC-001",
            ProbableCauses = new[]
            {
                "Data gaps from provider outage",
                "Stale quotes",
                "Sequence errors",
                "Bad tick data from provider"
            },
            ImmediateActions = new[]
            {
                "Check /api/quality/gaps for gap analysis",
                "Compare across providers at /api/quality/comparison",
                "Consider triggering gap-fill backfill"
            }
        });

        // SLA alerts
        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianDataFreshnessViolation",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Data freshness SLA violation",
            RunbookUrl = "docs/operators/operator-runbook.md#freshness-sla-violation",
            SloId = "SLO-DF-001",
            ProbableCauses = new[]
            {
                "Provider stream stalled",
                "Subscription dropped",
                "Processing pipeline blocked"
            },
            ImmediateActions = new[]
            {
                "Check provider connection status",
                "Verify subscription is active",
                "Check pipeline queue utilization",
                "Re-subscribe if needed"
            },
            RollbackCriteria = "Freshness age drops below configured threshold for the symbol"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianSlaComplianceLow",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "SLA compliance below 95%",
            RunbookUrl = "docs/operators/operator-runbook.md#sla-compliance",
            ProbableCauses = new[]
            {
                "Multiple provider degradations",
                "Systematic processing delays",
                "Infrastructure issues"
            },
            ImmediateActions = new[]
            {
                "Review /api/sla/violations for affected symbols",
                "Check /api/sla/metrics for trends",
                "Evaluate provider health across all active providers"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianReconciliationUnbookedFills",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Broker fills are missing from the ledger",
            RunbookUrl = "docs/operators/operator-runbook.md#reconciliation-unbooked-fills",
            SloId = "SLO-RC-001",
            ProbableCauses = new[]
            {
                "Fill-to-ledger posting stopped or failed",
                "Fill missed while the broker stream was disconnected",
                "Trade placed directly at the broker"
            },
            ImmediateActions = new[]
            {
                "Load the latest three-way comparison and open the MissingFillInLedger cases",
                "Trace each case through its broker-activity, broker-order and order evidence ids",
                "Replay the retained fill handoff; do not hand-post the trade",
                "Rerun the comparison"
            },
            RollbackCriteria = "The latest comparison has no MissingFillInLedger break"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianReconciliationDegraded",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Three-way reconciliation is blocked or overdue",
            RunbookUrl = "docs/operators/operator-runbook.md#reconciliation-degraded",
            ProbableCauses = new[]
            {
                "Broker sync failing or stale",
                "Accounting period rolled over without a schedule update",
                "Incomplete ledger lot, OMS or currency evidence"
            },
            ImmediateActions = new[]
            {
                "Load the latest three-way comparison and read each source's coverage failures",
                "Check the brokerage sync status and rerun the sync",
                "Confirm the schedule names the current accounting period"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianReconciliationBreaksOpen",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Ledger, position and broker records disagree",
            RunbookUrl = "docs/operators/operator-runbook.md#reconciliation-breaks-open",
            ProbableCauses = new[]
            {
                "Unbooked corporate action or dividend",
                "Missing broker fee",
                "Fill price, quantity or commission difference"
            },
            ImmediateActions = new[]
            {
                "Load the latest three-way comparison and group the breaks by classification",
                "Follow each case's recommended action and evidence ids",
                "Submit any correction through journal approval, then rerun the comparison"
            }
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianHostCrashLoop",
            Severity = "critical",
            IncidentPriority = "P1",
            Summary = "Meridian host is crash looping",
            RunbookUrl = "docs/operators/operator-runbook.md#host-crash-loop",
            SloId = "SLO-AV-001",
            ProbableCauses = new[]
            {
                "Unhandled exception",
                "Out of memory",
                "Exhausted data root",
                "Incompatible configuration or database",
                "Native fault"
            },
            ImmediateActions = new[]
            {
                "Read the exit code in lifecycle-supervisor.log",
                "Read the last Fatal line in <data-root>/_logs",
                "Capture the diagnostics bundle before restarting again"
            },
            RollbackCriteria = "The host stays Ready for 15 minutes with no new unexpected exit"
        });

        Register(new AlertRunbookEntry
        {
            AlertName = "MeridianBackfillFailing",
            Severity = "warning",
            IncidentPriority = "P2",
            Summary = "Backfills are failing",
            RunbookUrl = "docs/operators/operator-runbook.md#backfill-failing",
            ProbableCauses = new[]
            {
                "Provider outage or rejected credentials",
                "Exhausted provider quota",
                "Data root not writable",
                "Invalid schedule symbols"
            },
            ImmediateActions = new[]
            {
                "Read the backfill execution history for the failed run and its per-symbol error",
                "Check provider connectivity and credentials",
                "Rerun the affected range once the cause is fixed"
            }
        });

        _log.LogInformation("Registered {Count} alert-runbook entries", _entries.Count);
    }

    /// <summary>
    /// Registers or updates an alert-runbook entry.
    /// </summary>
    public void Register(AlertRunbookEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _entries[entry.AlertName] = entry;
    }

    /// <summary>
    /// Gets the runbook entry for an alert by name.
    /// </summary>
    public AlertRunbookEntry? GetByAlertName(string alertName)
    {
        return _entries.TryGetValue(alertName, out var entry) ? entry : null;
    }

    /// <summary>
    /// Gets the runbook URL for an alert, or null if not mapped.
    /// </summary>
    public string? GetRunbookUrl(string alertName)
    {
        return _entries.TryGetValue(alertName, out var entry) ? entry.RunbookUrl : null;
    }

    /// <summary>
    /// Gets all registered entries.
    /// </summary>
    public IReadOnlyList<AlertRunbookEntry> GetAll()
    {
        return _entries.Values.OrderBy(e => e.IncidentPriority).ThenBy(e => e.AlertName).ToList();
    }

    /// <summary>
    /// Gets entries filtered by severity.
    /// </summary>
    public IReadOnlyList<AlertRunbookEntry> GetBySeverity(string severity)
    {
        return _entries.Values
            .Where(e => string.Equals(e.Severity, severity, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.AlertName)
            .ToList();
    }

    /// <summary>
    /// Enriches a <see cref="MonitoringAlert"/> with runbook information by returning
    /// a copy with augmented context.
    /// </summary>
    public MonitoringAlert EnrichWithRunbook(MonitoringAlert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var entry = GetByAlertName(alert.Title);
        if (entry == null)
            return alert;

        // Build augmented context with runbook info
        var augmented = new Dictionary<string, object>(
            alert.Context ?? new Dictionary<string, object>())
        {
            ["runbookUrl"] = entry.RunbookUrl,
            ["incidentPriority"] = entry.IncidentPriority
        };

        if (entry.SloId != null)
            augmented["sloId"] = entry.SloId;
        if (entry.RollbackCriteria != null)
            augmented["rollbackCriteria"] = entry.RollbackCriteria;

        return alert with { Context = augmented };
    }
}

/// <summary>
/// Maps a Prometheus alert rule to its operator runbook entry.
/// </summary>
public sealed class AlertRunbookEntry
{
    /// <summary>Alert rule name (matches Prometheus alert name).</summary>
    public string AlertName { get; set; } = string.Empty;

    /// <summary>Alert severity (critical, warning, info).</summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary>Incident priority (P1, P2, P3).</summary>
    public string IncidentPriority { get; set; } = string.Empty;

    /// <summary>Short summary of the alert condition.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Path to the runbook section for this alert.</summary>
    public string RunbookUrl { get; set; } = string.Empty;

    /// <summary>SLO ID this alert maps to, if any.</summary>
    public string? SloId { get; set; }

    /// <summary>Probable causes of this alert condition.</summary>
    public string[] ProbableCauses { get; set; } = Array.Empty<string>();

    /// <summary>Immediate mitigation actions.</summary>
    public string[] ImmediateActions { get; set; } = Array.Empty<string>();

    /// <summary>Criteria for determining when a rollback is needed.</summary>
    public string? RollbackCriteria { get; set; }
}
