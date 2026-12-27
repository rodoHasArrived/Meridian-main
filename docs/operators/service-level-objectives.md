# Service Level Objectives

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-22

This page is the canonical operator definition of Meridian's service level indicators (SLIs),
service level objectives (SLOs), error budgets, and recovery objectives.

Every runtime objective below names the exact Prometheus series that measures it, the alert rule
that pages on it, and the runbook section that resolves it. Recovery objectives use the dated
recovery receipt and operator evidence described below. The runtime objective links are enforced
mechanically: `build/scripts/ci/validate-observability-contract.py` fails the build when an
objective measures a metric the exporter does not emit, names an alert that does not exist, or
links to a runbook section that does not resolve.

## How to Read an Objective

| Field | Meaning |
| --- | --- |
| Metric | The Prometheus series scraped from `/metrics`. The in-process checks read the same observations. |
| Target | The value the objective commits to. Crossing it consumes error budget. |
| Critical | The value at which the objective is violated and the linked alert pages. |
| Window | The measurement window the target applies over. |
| Error budget | The share of the budget window the objective may spend outside target. |

Direction is inferred from the two thresholds: when `Target` is below `Critical`, lower values
are better (latency, drop rate, error counts); otherwise higher values are better (uptime,
pass rate).

The runtime mirror of this table is `SloDefinitionRegistry` in
`src/Meridian.Platform/Monitoring/Core/SloDefinitionRegistry.cs`, which is the authority when the
two disagree.

The observability contract gate checks the *linkage* between them — that each objective's metric
is one the exporter emits, that its alert rule exists, and that its runbook and SLO-document
anchors resolve. It does **not** compare the numeric target, critical threshold, unit, measurement
window, or error budget in this table against the registry, so those values can drift without
failing a build. Treat them as reviewed documentation, not machine-verified facts, and change both
sides together.

## Checks Meridian runs on itself

The workstation host evaluates these objectives every 30 seconds, with or without Prometheus. When
one stays at or past its critical value for the hold time below, the host raises one alert. It raises
a second message when the objective recovers, or when it can no longer be measured. Losing the
reading is not reported as a recovery.

| Objective | Held for | Not measured when |
| --- | --- | --- |
| SLO-ING-001 | 5 minutes | Fewer than 30 latency samples in the last five minutes |
| SLO-ING-002 | 5 minutes | No event has been processed since start |
| SLO-DC-001 | 15 minutes | No event has been validated since start |
| SLO-DC-002 | 1 minute | No live feed, or the market is closed |
| SLO-AV-001 | Never | Always: a stopped service cannot report its own downtime. Use Prometheus. |
| SLO-DF-001 | 5 minutes | No live feed, or the market is closed |
| SLO-ST-001 | 1 minute | Always measured; it counts from start, so it stays violated until a restart |
| SLO-PC-001 | 2 minutes | No live feed has delivered data since start |
| SLO-RC-001 | 5 minutes | No three-way reconciliation has run or been restored since start |

Hold times match the `for:` values in `deploy/monitoring/alert-rules.yml`. Change both together.
SLO-DC-002 and SLO-DF-001 are judged here from the age of each monitored symbol's newest event. A symbol
inside the allowance its liquidity profile gives it counts as on target, and time before the market
opened is not counted. Their Prometheus rules use event counts and violating symbols instead, so the two
can differ: one stalled symbol can raise an alert here while the others keep events flowing.

Where to look:

- **Browser:** alerts arrive in the notification center within about a minute. Settings → Diagnostics →
  **Service objectives** lists every objective with its reading, or the reason there is none.
- **Desktop:** alerts are listed on the System Health page.
- **API:** `GET /api/health/objectives` and `GET /api/health/events?limit=50`. Both need `ViewDiagnostics`.

Alerts are kept in memory (the latest 1,000) and the list starts empty after a restart. They are not
sent by email, chat or pager; use Alertmanager for that. The provider registry's own warnings, such as
a provider being disabled, now arrive in the same list.

## Scheduled Work

Settings → Diagnostics → **Scheduled work** lists backfills, reports, statement collection, archive
maintenance, recurring journals, daily valuations, bond studies, discovery screens and the daily
broker-to-ledger comparison, with the last success, last result and next run. You see only the
schedules you could open on their own pages. A source that cannot be read is named, because an empty
list would look like nothing is scheduled. The rule for calling a run missed is listed under the table.
The list is read-only (`GET /api/diagnostics/automation`). **Backup and recovery** on the same page
shows the [last recorded backup and restore drill](failover-and-recovery.md) (`GET /api/diagnostics/recovery`).

## Recovery Objectives

These apply to the supported local-workstation topology defined in
[ADR-019](../adr/019-production-support-matrix-and-deployment-posture.md), recovered as one unit
by `build/scripts/recovery/invoke-production-recovery.ps1`.

| Objective | Commitment | Status |
| --- | --- | --- |
| RPO (Recovery Point Objective) | 1 hour — at most one hour of committed work may be lost. | **Evidence-gated:** no accepted release-commit recovery evidence recorded. |
| RTO (Recovery Time Objective) | 2 hours — from declared loss to a verified, reconciled, operator-accepted restore. | **Evidence-gated:** no accepted release-commit recovery evidence recorded. |

The one-hour RPO covers the whole recovery unit (database and data root). Going live adds a tighter
requirement for the database alone: its write-ahead log must be archived off-host continuously, with
`archive_timeout` at most 300 seconds, so losing the server loses at most about five minutes of
committed database work. This is a release blocker (`PRD-021`), not yet met. See
[Continuous archiving before go-live](failover-and-recovery.md#continuous-archiving-before-go-live).

### Recovery receipt measurements

Schema-version-2 receipts retain archive timings under `backupDurationSeconds` and
`restoreDurationSeconds`. These describe taking the backup and executing the restore; neither is
an RPO or RTO measurement. A fast archive operation cannot prove recoverability or completed recovery.

The objective measurements use recorded recovery milestones:

| Receipt field | Required meaning |
| --- | --- |
| `lastVerifiedRecoverablePointAtUtc` | The last committed-work boundary verified recoverable for the complete database/data-root unit before simulated loss. A fresh archive's completion time cannot substitute for this boundary. |
| `recoverablePointVerifiedAtUtc`, `recoverablePointEvidence` | When that point was verified and the retained evidence reference supporting it. Verification must precede simulated loss. |
| `simulatedLossAtUtc` | The loss boundary used to measure recoverable-point age. |
| `lossDeclaredAtUtc` | When the loss was declared and the recovery clock began. |
| `reconciliationCompletedAtUtc`, `reconciliationEvidence` | Actual completion of restored-state replay/reconciliation and its retained evidence reference. |
| `operatorAcceptedAtUtc`, `operatorAcceptedBy`, `operatorAcceptanceEvidence` | Actual acceptance after reconciliation, the named operator, and the retained acceptance evidence reference. |
| `measuredRpoSeconds` | `simulatedLossAtUtc - lastVerifiedRecoverablePointAtUtc`, in seconds. |
| `measuredRtoSeconds` | `operatorAcceptedAtUtc - lossDeclaredAtUtc`, in seconds. Restore completion does not stop this clock. |

`build/scripts/recovery/validate-recovery-receipt.ps1` evaluates the receipt independently with
policy defaults of 3600 seconds for RPO and 7200 seconds for RTO. Explicit overrides may tighten
these limits. A receipt's claimed budgets, measurements, or status cannot establish compliance.
The validator recomputes the measurements and rejects absent, invalid, or inconsistent UTC
milestones, missing evidence references, and missing operator attribution. Objective proof also
requires the producer's `manifestAuthenticated: true`, authenticated `manifestSha256`, and distinct
backup `sourceCommit` and execution `drillSourceCommit` provenance. Completion evidence binds
both commits and that digest; it cannot retrofit authentication onto an older receipt. Timestamp fields must
be UTC ISO-8601 strings ending in `Z` or `+00:00`.

The resulting `objectiveStatus` is `unproven` when required evidence is incomplete or invalid,
`breached` when complete valid evidence exceeds either budget, and `proven` only when complete
valid evidence meets both budgets. Incomplete evidence stays unproven even when archive operations
passed or a partial measurement appears within budget. Validation exits nonzero for `unproven`
and `breached`.

The producer records the simulated-loss and declared-loss milestones around the drill restore;
it does not generate reconciliation or operator acceptance. The scheduled `Production
Certification` archive round trip can therefore pass with `objectiveStatus: unproven`. After the
operator completes recovery, supply actual completion evidence to the validator and retain its
separate evaluated receipt alongside the original receipt and backing evidence. See
[Failover and Recovery](./failover-and-recovery.md#recovery-drill-and-objectives) for the commands.

Historical schema-version-1 receipts mislabeled backup duration as `measuredRpoSeconds` and restore
duration as `measuredRtoSeconds`. Their green runs prove the encrypted archive round trip and its
state probes only. They cannot be relabeled into objective evidence without the original recovery
milestones and operator evidence. `PRD-015` stays evidence-gated and `PRD-111` stays open until
accepted, complete recovery evidence exists on the frozen release commit; the
[production-certification evidence ledger](../engineering/production-certification-evidence-chain.md#prd-015-recovery-drill-operator-review)
records that gate.

## Ingestion Plane

### SLO-ING-001

**Event processing latency (P99)** — how long the pipeline takes to process one event end to end.

| Field | Value |
| --- | --- |
| Metric | `mdc_processing_latency_microseconds` (histogram) |
| Target | 1000 microseconds |
| Critical | 5000 microseconds |
| Window | 5 minutes |
| Error budget | 0.1% over 30 days |
| Alert | `MeridianHighProviderLatency` |
| Runbook | [High latency](./operator-runbook.md#high-latency) |

Sustained P99 above the critical threshold means the pipeline cannot keep pace with the inbound
stream; drops follow, so treat this as a leading indicator for SLO-ING-002.

### SLO-ING-002

**Event drop rate** — the share of events the pipeline discards under backpressure.

| Field | Value |
| --- | --- |
| Metric | `mdc_drop_rate_percent` (gauge, 0–100) |
| Target | 0.1 percent |
| Critical | 1.0 percent |
| Window | 24 hours |
| Error budget | 0.1% over 30 days |
| Alert | `MeridianHighDropRate` |
| Runbook | [High drop rate](./operator-runbook.md#high-drop-rate) |

A dropped event is unrecoverable from the live stream; it must be backfilled. Any sustained
non-zero drop rate is a data-completeness incident, not a performance nuisance.

## Data Completeness Plane

### SLO-DC-001

**Validation pass rate** — the share of ingested events that clear the validation stage.

| Field | Value |
| --- | --- |
| Metric | `mdc_validation_pass_rate_percent` (gauge, 0–100) |
| Target | 95 percent |
| Critical | 80 percent |
| Window | 24 hours |
| Error budget | 5% over 30 days |
| Alert | `MeridianLowDataQuality` |
| Runbook | [Low data quality](./operator-runbook.md#low-data-quality) |

Rejected events are counted by `mdc_validation_rejected_total`, labelled by error type. Always
read the label breakdown before acting: a single malformed provider field and a broad schema
drift present identically in the aggregate.

### SLO-DC-002

**Maximum data gap** — the longest interval a symbol may go without a new event.

| Field | Value |
| --- | --- |
| Metric | `mdc_sla_freshness_milliseconds` (histogram, per symbol) |
| Target | 300000 milliseconds (5 minutes) |
| Critical | 600000 milliseconds (10 minutes) |
| Window | 1 hour |
| Alert | `MeridianNoEventsPublished` |
| Runbook | [No events](./operator-runbook.md#no-events) |

Evaluate during market hours only. Outside session hours a growing gap is expected and is not a
violation.

## Availability Plane

### SLO-AV-001

**Service uptime** — the share of market hours the workstation host is reachable and scraping.

| Field | Value |
| --- | --- |
| Metric | `up` (Prometheus built-in, per scrape target) |
| Target | 0.999 |
| Critical | 0.995 |
| Window | 30 days |
| Error budget | 0.1% over 30 days |
| Alert | `MeridianDown` |
| Runbook | [Application down](./operator-runbook.md#application-down) |

This is the only objective measured by a Prometheus built-in rather than an exported Meridian
series: if the process is down, it cannot export its own unavailability.

## Data Freshness Plane

### SLO-DF-001

**Data freshness (P95)** — how stale the newest event per symbol is allowed to be.

| Field | Value |
| --- | --- |
| Metric | `mdc_sla_freshness_milliseconds` (histogram, per symbol) |
| Target | 60000 milliseconds (1 minute) |
| Critical | 300000 milliseconds (5 minutes) |
| Window | 5 minutes |
| Alert | `MeridianDataFreshnessViolation` |
| Runbook | [Freshness SLA violation](./operator-runbook.md#freshness-sla-violation) |

The count of symbols currently outside threshold is exported separately as
`mdc_sla_violation_symbols`; the composite score is `mdc_sla_freshness_score`.
The composed live publisher records receipt activity, and the monitor exports snapshots every
10 seconds by default, including while feeds are silent. Both alerts include fully stalled feeds
with score zero; the compliance alert requires at least one monitored symbol. Closed market
sessions export score 100 and zero active violations. The configured UTC session skips weekends
but does not model exchange holidays or daylight-saving shifts; see the
[runbook policy](./operator-runbook.md#freshness-sla-violation).

## Storage Plane

### SLO-ST-001

**Zero write-integrity failures** — the durability path must not lose or corrupt records.

| Field | Value |
| --- | --- |
| Metric | `mdc_wal_recovery_corrupted_records_total` (counter) |
| Target | 0 |
| Critical | 1 |
| Window | 5 minutes |
| Alert | `MeridianStorageWriteErrors` |
| Runbook | [Storage write errors](./operator-runbook.md#storage-write-errors) |

This objective has no error budget by design. A corrupted write-ahead log record means committed
data was not durably retained, which is an integrity incident regardless of volume.

The counter is advanced only by the startup recovery pass, so `MeridianStorageWriteErrors` alerts
on the running total rather than a rate: a rate window would fall back to zero minutes after
recovery and clear a P1 integrity alert while the damage was still unreconciled.

## Provider Connectivity Plane

### SLO-PC-001

**Provider circuit remains closed** — the streaming provider stays usable.

| Field | Value |
| --- | --- |
| Metric | `mdc_circuit_breaker_state` (gauge; 0 = closed, 1 = open, 2 = half-open) |
| Target | 0 |
| Critical | 1 |
| Window | 30 days |
| Alert | `MeridianProviderDisconnected` |
| Runbook | [Provider disconnected](./operator-runbook.md#provider-disconnected) |

An open breaker means resubscription has failed repeatedly and the client has stopped retrying at
full rate. Half-open (2) is also a violation: the provider is still unusable and resubscription is
only probing, so `MeridianProviderDisconnected` fires on any value at or above the critical
threshold rather than on equality with `Open`. Per-symbol breaker counts are exported as
`mdc_symbols_circuit_open`, and symbols held back by rate limiting as `mdc_symbols_in_cooldown`.

**Coverage limit.** The breaker behind this gauge is built only in collector and desktop modes (not
workstation or backfill modes, and not with `--simulate-feed`), and only failed depth-integrity
resubscriptions drive it. A transport disconnect or provider outage that never produces a depth
integrity event leaves the gauge at 0, so a quiet `MeridianProviderDisconnected` is not evidence
that every provider is connected.

**Transport outages.** `MeridianFeedDown` covers those. It fires when a started provider's connection
has been down for two minutes: `mdc_provider_connection_expected` 1 and `mdc_provider_connection_up` 0,
one series per provider. A provider that is configured but never started, a failover standby and a
disabled provider have `expected` 0. See [Feed down](./operator-runbook.md#feed-down). It is an alert, not
an objective of its own, so the in-app check of this objective does not read it.

## Reconciliation Plane

### SLO-RC-001

**Broker fills booked** — every fill the broker reports has a posted Meridian fill.

| Field | Value |
| --- | --- |
| Metric | `mdc_reconciliation_health` (gauge per account; 0 = healthy, 1 = blocked or overdue, 2 = broker fill missing from the ledger) |
| Target | 0 |
| Critical | 2 |
| Window | 1 day |
| Alert | `MeridianReconciliationUnbookedFills` |
| Runbook | [Reconciliation unbooked fills](./operator-runbook.md#reconciliation-unbooked-fills) |

The in-app check reads the worst account. A value of 1 shows as a warning there and raises
`MeridianReconciliationDegraded` in Prometheus. Other open breaks do not change this objective; they raise
`MeridianReconciliationBreaksOpen`. Only accounts with an enabled three-way schedule or a manual run are
measured.

## Objectives Awaiting Instrumentation

Recorded here rather than hidden because a metric that exists but is never updated looks identical,
to a validator, to one that works.

SLO-ING-001 is now measured and alerted as declared. The live pipeline reports one persisted event
in eight, from its publish until its batch is on disk in the WAL and handed to storage, into
`mdc_processing_latency_microseconds` (buckets from 1 µs to 60 s) and the mean/min/max gauges;
`mdc_pipeline_stage_duration_seconds` splits a slow result into its `admit`, `wal_flush`,
`sink_append`, `sink_flush`, `dedup_commit` and `wal_commit` steps, and the runtime's own
`system_runtime_dotnet_gc_pause_time`, `system_runtime_dotnet_thread_pool_queue_length` and
`system_runtime_dotnet_monitor_lock_contentions` on the same endpoint show whether the process was paused;
backfill runs use run-scoped metrics and are excluded. `MeridianHighProviderLatency` fires when
`histogram_quantile(0.99, …[5m])` stays above 5000 µs for 5 minutes, with a guard of at least 0.1
samples per second so a quiet feed does not page on a handful of samples. Below that rate the
objective is not alerted on.

SLO-ING-002 is alerted on over a five-minute window: `MeridianHighDropRate` and `MeridianUnhealthy`
divide the rate of `mdc_events_dropped_total` by the rate of all events. The `mdc_drop_rate_percent`
gauge still averages over the life of the process; use it for a session total, not for alerting.

One further objective is measured over the wrong window: `mdc_validation_pass_rate_percent` is computed
from process-lifetime totals, not the rolling window SLO-DC-001 declares, so a long clean history can
mask a current burst and an early burst can hold an alert on after recovery.

## Error Budget Policy

Error budget is consumed whenever an objective is outside target and is measured over the
objective's budget window.

| Budget consumed | Response |
| --- | --- |
| Below 50% | Normal operation. Feature work proceeds. |
| 50%–100% | The owning lane reviews the burn at the next close and records a mitigation. |
| Exhausted | Change freeze on the owning subsystem until the burn stops, tracked as an incident. |

Budget state is not currently computed automatically. Until it is, the owning lane reads the
objective's series over its budget window and records the result in the close evidence.

## Ownership

| Plane | Owning lane |
| --- | --- |
| Ingestion, Data Completeness, Data Freshness | Provider Platform |
| Availability | Runtime Host |
| Storage | Storage |
| Provider Connectivity | Provider Platform |
| Reconciliation | Accounting |
| Recovery objectives (RPO/RTO) | SRE/Operations |

Incident ownership, escalation, and severity definitions are in
[Incident response](./operator-runbook.md#incident-response).

## Related

- [Operator Runbook](./operator-runbook.md) — the response procedures every alert links to.
- [Failover and Recovery](./failover-and-recovery.md) — recovery procedure and drill evidence.
- [Operator Preflight Checklist](./preflight-checklist.md) — readiness gate before a release.
