# Operator Runbook

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-22

This page is the canonical response procedure for every Meridian alert. Each section below is the
link target of a Prometheus `runbook_url` annotation and of an `AlertRunbookEntry` in
`src/Meridian.Platform/Monitoring/Core/AlertRunbookRegistry.cs`.

Those links are enforced: `build/scripts/ci/validate-observability-contract.py` fails the build
when an alert links to a section that does not exist here, so an operator paged at 03:00 cannot
land on a missing anchor.

Prometheus sends firing alerts to the Alertmanager in `docker-compose.monitoring.yml`. Its default
configuration notifies nobody. Set `ALERTMANAGER_CONFIG_FILE` to a copy of
`deploy/monitoring/alertmanager.yml` with your own receiver.

The workstation also raises some of these alerts itself, without Prometheus. See
[Checks Meridian runs on itself](./service-level-objectives.md#checks-meridian-runs-on-itself).

Objectives, thresholds, and error budgets are in
[Service Level Objectives](./service-level-objectives.md). Recovery procedure is in
[Failover and Recovery](./failover-and-recovery.md).

## Before You Start

For an installed Windows workstation, use PowerShell 7 as the installing user and run supervisor
commands from the installation root. Read the configured data root and current loopback URL from
the [lifecycle configuration/status](../reference/lifecycle-control-plane.md); the installer chooses
the port, so do not assume `8080`. For a source host, use the repository root and the URL selected
at launch. API checks below require the permissions for each diagnostic route; reuse the
[authenticated preflight session](preflight-checklist.md#authenticated-evidence-collection) in a
second terminal while a source host remains running.

Confirm these three things before acting on any alert:

1. **Is the market open?** Several alerts are expected outside session hours. Check the trading
   calendar before treating an event gap as an incident.
2. **What does the host say?** `GET /health/detailed` reports per-check state and is the fastest
   discriminator between "process is unhealthy" and "one dependency is degraded". It needs a
   signed-in principal with `ViewDiagnostics`, and `GET /health` needs an established principal;
   only the probe routes (`/healthz`, `/readyz`, `/livez`, `/startupz`) and `/metrics` answer
   anonymously.
3. **Is this one alert or a cascade?** A provider disconnect produces freshness, gap, and quality
   alerts within minutes. Resolve the upstream cause, not each symptom.

## Diagnostics Bundle

Collect this before escalating, and attach it to the incident record:

| Item | Source |
| --- | --- |
| Health detail | `GET /health/detailed` |
| Current metrics scrape | `GET /metrics` |
| Provider connection state | `GET /api/providers/status` |
| Backpressure and queue state | `GET /api/backpressure` |
| SLA violations by symbol | `GET /api/sla/violations` |
| Recent host logs | `<data-root>\_logs` on an installed workstation |
| Supervisor log | `%LOCALAPPDATA%\Meridian\service\logs\lifecycle-supervisor.log` |
| Dedicated PostgreSQL log | `<data-root>\postgresql\postgresql.log`; external database logs are operator-owned |
| Host and supervisor lifecycle receipts | `<data-root>\runtime\lifecycle\receipts` |
| Startup outcome receipts | `%LOCALAPPDATA%\Meridian\service\receipts` |

From the installation root, inspect the owner and recent supervisor log without starting another host:

```powershell
./Meridian.LifecycleSupervisor.exe status
Get-Content (Join-Path $env:LOCALAPPDATA 'Meridian\service\logs\lifecycle-supervisor.log') -Tail 200
Get-ChildItem (Join-Path $env:LOCALAPPDATA 'Meridian\service\receipts') -File |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 5
```

Retain the metrics scrape or, when the host is unreachable, Prometheus's last successful scrape
and the failed-scrape timestamps. Record unavailable evidence explicitly; a restart creates new
process counters and does not reconstruct what the alert observed. Keep credentials and session
cookies out of the sanitized bundle. `journalctl` applies only to the experimental systemd
deployment described below.

## Application Down

Alert: `MeridianDown` — severity critical, priority P1, objective
[SLO-AV-001](./service-level-objectives.md#slo-av-001).

The scrape target is unreachable. The process cannot report its own unavailability, so this alert
comes from Prometheus' own `up` series.

**Probable causes:** process crashed; host unreachable; port blocked by firewall; killed by the
OS out-of-memory reaper.

**Immediate actions** — supported local-workstation topology
([ADR-019](../adr/019-production-support-matrix-and-deployment-posture.md)):

1. Check the per-user lifecycle supervisor state and the most recent lifecycle receipts under
   `%LOCALAPPDATA%\Meridian\service\receipts` — a receipt records why the last transition ended.
2. Read `%LOCALAPPDATA%\Meridian\service\logs\lifecycle-supervisor.log`. After a crash one line
   starts `Meridian host exited unexpectedly` and gives the exit code, uptime and last readiness.
   The session receipt under `<data-root>\runtime\lifecycle\receipts` carries the same message
   and `hostExitCode`. An unhandled .NET exception is also the last `Fatal` entry in
   `<data-root>\_logs`.
3. Check disk space and memory — an exhausted data root and an OOM kill both present as a crash.
4. Restart through the supervisor, then watch the first two minutes of the log for a repeat.

See the [Lifecycle Control Plane reference](../reference/lifecycle-control-plane.md) for the
supervisor commands, receipt locations, and state model.

On an experimental container or systemd deployment — outside the supported envelope — the
equivalent first two steps are `systemctl status meridian` and `journalctl -u meridian -n 200`.

**Resolved when:** `GET /readyz` returns 200 within 30 seconds of restart and stays up for
one full scrape interval.

**Escalate if:** the process crashes again within 10 minutes of restart. Two crashes is a
recurring fault, not a transient one — capture the diagnostics bundle before the third restart.

## Host Crash Loop

Alert: `MeridianHostCrashLoop` — severity critical, priority P1, objective
[SLO-AV-001](./service-level-objectives.md#slo-av-001).

The host process ended without a requested shutdown at least three times in about ten minutes. The
count comes from the lifecycle supervisor, which keeps it across its own restarts in
`<data-root>\runtime\lifecycle\metrics\meridian_supervisor.prom`. The alert works only when
windows_exporter serves that directory and Prometheus scrapes it; see
[Supervisor metrics](../reference/lifecycle-control-plane.md#supervisor-metrics).

**Probable causes:** unhandled exception; out of memory; exhausted data root; incompatible
configuration or database; native fault.

**Immediate actions**

1. Read the `Meridian host exited unexpectedly` lines in
   `%LOCALAPPDATA%\Meridian\service\logs\lifecycle-supervisor.log`. The same exit code each time
   points to one cause. `0xE0434352` is an unhandled .NET exception and `0xC0000005` a native fault.
2. Read the last `Fatal` entry in `<data-root>\_logs` for the exception.
3. Compare uptimes. Crashes at the same age suggest startup work or a timer; varying ages suggest
   load or memory.
4. Capture the [diagnostics bundle](#diagnostics-bundle) before restarting again.

**Resolved when:** the host stays `Ready` for 15 minutes with no new unexpected exit.

## Unhealthy Status

Alert: `MeridianUnhealthy` — severity warning, priority P2, objective
[SLO-ING-002](./service-level-objectives.md#slo-ing-002).

The process is up and scraping, but it is discarding more than 5% of events — well past the 1%
critical threshold that [High drop rate](#high-drop-rate) pages on. This is a degradation, not an
outage, but it is losing data.

This alert reads the share of events dropped over the last five minutes, not the lifetime average in
`mdc_drop_rate_percent`; symbol freshness is monitored separately by the
[freshness SLA alert](#freshness-sla-violation).

**Probable causes:** storage sink blocking; pipeline backpressure; a provider burst exceeding
processing capacity; dependency timeout.

**Immediate actions**

1. `GET /api/backpressure` and read the queue utilization — the drop rate is a consequence.
2. `GET /health/detailed` and identify which specific checks are failing.
3. Review recent error logs for the failing check's subsystem.
4. Verify provider connectivity before assuming a local fault.

**Resolved when:** the drop rate returns below 1% **and** the window in which events were dropped
has been backfilled. Follow [High drop rate](#high-drop-rate) for the backfill step; a recovered
rate alone still leaves a hole in the record.

## High Drop Rate

Alert: `MeridianHighDropRate` — severity warning, priority P2, objective
[SLO-ING-002](./service-level-objectives.md#slo-ing-002).

The pipeline is discarding events under backpressure. Dropped events are not recoverable from the
live stream; they must be backfilled.

**Probable causes:** storage sink blocking on slow disk I/O; pipeline queue at capacity; more
subscriptions than the host can process.

**Immediate actions**

1. `GET /api/backpressure` and read the queue utilization.
2. Read `mdc_pipeline_stage_duration_seconds`: a slow `sink_flush` or `wal_flush` stage is the data
   disk, and a slow `admit` stage is validation or dedup. A slow disk is the most common cause.
3. Reduce symbol subscriptions if the host is genuinely oversubscribed.
4. Check the configured `EventPipeline` channel capacity against the observed inbound rate.

**After recovery:** record the drop window and schedule a gap-fill backfill over it. Closing the
alert without backfilling leaves a permanent hole in the record.

## Pipeline Backpressure

Alert: `MeridianPipelineBackpressure` — severity warning, priority P2.

Sustained absolute event drops. This is the same failure mode as
[High drop rate](#high-drop-rate) seen as a count rather than a proportion; a low percentage of a
very high inbound rate still loses a large number of events.

**Probable causes:** consumer slower than producer; storage write latency; burst of market data.

**Immediate actions**

1. Check storage write latency metrics.
2. Verify disk health on the data root.
3. Pause non-critical subscriptions to shed load.

## Pipeline Backlog

Alert: `MeridianPipelineBacklogHigh` — severity warning, priority P2.

The pipeline channel has been more than 70% full for two minutes
(`mdc_pipeline_queue_utilization_ratio`, one series per `pipeline` label). Nothing has been
dropped yet; [High drop rate](#high-drop-rate) and [Pipeline backpressure](#pipeline-backpressure)
fire only once events are lost. Use this window to act before they do.

**Probable causes:** storage sink slow or failing; a faulted consumer; a burst of market data; a
channel capacity too small for the sustained inbound rate.

**Immediate actions**

1. Check `mdc_sink_write_failures_total` and disk latency on the data root. A sink that is failing
   or slow is the most common cause; see [Sink write failures](#sink-write-failures).
2. Check `mdc_pipeline_consumers_faulted`; a dead consumer stops draining the channel. See
   [Pipeline consumer faulted](#pipeline-consumer-faulted).
3. `GET /api/backpressure` for the live queue size and peak (`mdc_pipeline_peak_queue_depth`).
4. If the sink is healthy and simply outpaced, shed non-critical subscriptions.

**Resolved when:** `mdc_pipeline_queue_utilization_ratio` stays below 0.7 and
`mdc_pipeline_queue_depth` trends down.

## Pipeline Consumer Faulted

Alert: `MeridianPipelineConsumerFaulted` — severity critical, priority P1, objective
[SLO-ING-002](./service-level-objectives.md#slo-ing-002).

A pipeline consumer task has terminated with a fault (`mdc_pipeline_consumers_faulted > 0`) and is
no longer draining the channel. With a single consumer, nothing further is persisted; backlog and
then drops follow.

**Probable causes:** an unhandled exception in the consume loop; a storage sink throwing on every
write; a validator or dedup-ledger failure.

**Immediate actions**

1. Read the `Pipeline consumer iteration failed` lines in `<data-root>/_logs` (category
   `Meridian.Application.Pipeline.EventPipeline`) leading up to the fault. The task's own
   terminating exception is logged when the pipeline shuts down (`Consumer task failed during
   disposal`).
2. Check `mdc_sink_write_failures_total` and disk health; a sink failure is the usual trigger.
3. Restart the host once the cause is addressed. WAL recovery replays events that were not
   committed to the sink.

**Resolved when:** after restart `mdc_pipeline_consumers_faulted` is 0 and
`mdc_pipeline_queue_depth` drains.

## Pipeline Consumer Failing

Alert: `MeridianPipelineConsumerFailing` — severity critical, priority P1, objective
[SLO-ING-002](./service-level-objectives.md#slo-ing-002).

A persistence step is failing and the pipeline keeps retrying the same events. The consumer has not
faulted, so [Pipeline consumer faulted](#pipeline-consumer-faulted) stays silent, but newer events wait
behind the failing ones. When only the flush to the data files fails, events are still written to the
write-ahead log until 80,000 wait for a flush; then the channel fills.

**Probable causes:** the data root is full or read-only; the storage sink fails; the write-ahead log
or dedup ledger is unavailable.

**Immediate actions**

1. Read the `Pipeline consumer iteration failed` and `Pipeline checkpoint failed` lines in
   `<data-root>/_logs`.
2. Check free space (`mdc_disk_free_bytes`) and permissions on the data root.
3. Check `mdc_sink_write_failures_total`.

**Resolved when:** `mdc_pipeline_consumer_failures_total` stops increasing. The pipeline resumes by
itself; no restart is needed.

## Pipeline Stalled

Alert: `MeridianPipelineStalled` — severity critical, priority P1, objective
[SLO-ING-002](./service-level-objectives.md#slo-ing-002).

Check the instance and pipeline named in the alert. Either the channel has stayed nonempty
without a completion over the five-minute window, or a consumer batch or checkpoint has been
outstanding for at least five minutes. The condition must persist for another minute.
A consumer removes events from the queue before storing them. A background checkpoint can
also block after the consumer finishes. Both cases can leave the queue empty.

Compare `mdc_pipeline_queue_depth`, `mdc_pipeline_events_consumed_total` and
`mdc_pipeline_oldest_inflight_seconds` on that target. If completions continue while the age
rises, check for a single blocked consumer or a pending checkpoint.

**Probable causes:** a disk operation that never returns; a hung storage sink; persistence failing on
every retry (see [Pipeline consumer failing](#pipeline-consumer-failing)).

**Immediate actions**

1. Check disk latency and free space on the data root.
2. Check `mdc_sink_write_failures_total` and the last `EventPipeline` lines in `<data-root>/_logs`.
3. If the disk is healthy, restart the host. WAL recovery replays unacknowledged events.

**Resolved when:** the queue drains and the oldest operation drops below 300 seconds.
On an idle pipeline both depth and age return to zero.

## No Events

Alert: `MeridianNoEventsPublished` — severity warning, priority P2, objective
[SLO-DC-002](./service-level-objectives.md#slo-dc-002).

Nothing has been published for the alert window.

**Probable causes:** all providers disconnected; market closed; subscription failure; network
outage.

**Immediate actions**

1. **Check market hours first.** Outside session hours this alert is expected and is not an
   incident.
2. `GET /api/providers/status` for connection state.
3. Test provider connectivity directly before restarting anything.
4. Re-subscribe if the connection is up but no subscriptions are active.

`GET /health` reports the same condition: the `data_freshness` check turns `degraded` when no
event has been accepted for 60 seconds while a US equity session (pre-market through after-hours)
is open, and states "no market session active" otherwise. A separate `flush` check turns
`degraded` when the periodic flusher has not completed for 60 seconds, which points at storage
rather than the feed.

## Feed Down

Alert: `MeridianFeedDown` — severity warning, priority P2, objective
[SLO-PC-001](./service-level-objectives.md#slo-pc-001).

A streaming connection that was started has not been up for two minutes
(`mdc_provider_connection_expected` is 1 and `mdc_provider_connection_up` is 0 for that `provider`).
Standby, disabled and never-started providers have `expected` 0 and do not alert.

A lost connection is retried without an end, with at most 30 seconds between attempts (60 for NYSE, two
minutes for Interactive Brokers), until it connects or someone stops it. Rejected credentials or configuration end
the retries; a maintenance page or an unreadable answer does not. After 10 failed attempts (NYSE and Robinhood 5) the provider reads `failed`, and failover
starts if it is configured. `failed` with `isReconnecting: true` means that it is down and still being
retried.

**Probable causes:** provider outage; network or proxy failure; TWS or Gateway not running;
credentials rejected; connection limit reached.

**Immediate actions**

1. Read `lastFailureKind` and `isReconnecting` for the provider on `GET /api/providers/status`.
2. If `isReconnecting` is false, fix the credentials or configuration — see
   [Provider Credentials and Access](./provider-credentials.md) — and restart the collector.
3. Otherwise check the provider's status page and the network path. No restart is needed: the feed
   comes back by itself. The log shows the first ten attempts and then one every hour or two.
4. If a backup is configured and has not taken over, fail over to it.

After failover, an Alpaca or Polygon primary keeps reconnecting without subscriptions, also when the
collector started on a backup because the primary's first connection failed. Once it has been back for the
rule's `RecoveryThreshold` consecutive health checks, streaming moves back to it. A primary that rejected
the credentials or configuration is disconnected at failover instead, and this alert does not fire for it:
correct the cause and restart the collector. NYSE, Interactive Brokers and Robinhood primaries are
disconnected at failover. They cannot confirm subscriptions, so a switch back is refused while symbols are
subscribed: restart the collector to return.

The collector allows 30 seconds for the first connection, backups included. A primary whose server refuses
the connection is retried for about that long before a backup is tried, so the collector can exit with a
connection timeout instead of starting on the backup. To start during such an outage, disable the primary's
source first.

If the backup was down as well, it is tried again after one to five minutes for as long as the primary is
down.

To give up after a number of attempts, set `DataSources.MaxReconnectAttempts` and restart the collector. It
applies to every streaming provider; -1 or no value is no limit, and 0 never reconnects. A limit in
`DataSources:Sources:nyse:NYSE:MaxReconnectAttempts` takes precedence for NYSE. The
`Settings.MaxReconnectAttempts` value belongs to the desktop client and does not affect the feeds.

Related series, all by `provider`: `mdc_provider_disconnected_seconds`,
`mdc_provider_seconds_since_last_message`, `mdc_provider_parse_failures_total` and
`mdc_provider_oversized_messages_total`. With failover, `provider` is the configured source ID (for example
`alpaca-primary`).

**Resolved when:** `mdc_provider_connection_up` is 1 for the provider and the reconnection gap has been
backfilled.

## Provider Disconnected

Alert: `MeridianProviderDisconnected` — severity warning, priority P2, objective
[SLO-PC-001](./service-level-objectives.md#slo-pc-001).

The global provider circuit breaker is open: depth resubscription after integrity failures has
failed repeatedly and the client has backed off. The breaker exists only in collector and desktop
modes, so this alert cannot fire for a workstation-mode host, and a plain disconnect that never
produces a depth integrity event does not trip it; [Feed Down](#feed-down) covers that.

**Probable causes:** API key expired or invalid; provider service outage; network connectivity;
rate limit exceeded.

**Immediate actions**

1. Check the provider's own status page before investigating locally.
2. Verify API credentials have not expired — see
   [Provider Credentials and Access](./provider-credentials.md).
3. Check rate limit counters; a breached limit looks identical to an outage from inside.
4. Trigger a manual reconnect, or fail over to the backup provider. To take a vendor out of
   rotation without a restart, disable its data source in the workstation: a running collector
   excludes it from failover and moves streaming to the next enabled backup (see
   [Live provider and tolerance changes](#live-provider-and-tolerance-changes)).

**Resolved when:** `mdc_circuit_breaker_state` returns to 0 and `mdc_symbols_circuit_open` reaches
zero.

## High Latency

Alert: `MeridianHighProviderLatency` — severity warning, priority P3, objective
[SLO-ING-001](./service-level-objectives.md#slo-ing-001).

The alert fires when the P99 of `mdc_processing_latency_microseconds` stays above 5000 µs for
5 minutes, while at least 0.1 samples per second arrive. The histogram measures the pipeline
itself: from an event's publish to the end of its batch's WAL append, sink append and flush,
sampled one event in eight. Provider-side delay before publish is not included; see
`mdc_provider_receive_lag_seconds`, which compares the exchange's clock with this host's, and
`mdc_provider_receive_lag_negative_total`, which rises when the two disagree. The P99 is
`histogram_quantile(0.99, sum by (le) (rate(mdc_processing_latency_microseconds_bucket[5m])))`;
`mdc_average_latency_microseconds` is the mean of the same samples. Treat sustained latency as a
leading indicator for drops.

**Probable causes:** slow storage flushes or fsync on the data root; a growing channel backlog;
WAL or validation work per batch; host CPU pressure.

**Immediate actions**

1. Check `mdc_pipeline_queue_utilization_ratio` and the Pipeline Queue panels: a filling queue
   means events wait before processing.
2. Check `mdc_sink_write_failures_total`, `Failed to flush` lines in `<data-root>/_logs`, and disk
   latency and free space on the data root.
3. For provider-side delay, which this alert does not measure, check `GET /api/providers/latency`.

## Slow Requests

Alert: `MeridianSlowRequests` — severity warning, priority P3.

The 95th-percentile response time of an API route (`mdc_http_request_duration_seconds`, labelled by
route template) has been above 2 seconds for 10 minutes, on a route averaging at least one request
every 10 seconds. The threshold matches the default `ApiHost:SlowRequestThresholdMs`, so each slow
request also has a `Slow request` Warning line in the log. It is a starting value: tune it per
deployment once the histogram shows typical p95s.

**Probable causes:** an expensive report or read-model query; storage latency; lock contention; a
slow downstream dependency; host CPU or memory pressure.

**Immediate actions**

1. Find the route's `Slow request` lines in `<data-root>/_logs` (category
   `Meridian.Ui.Shared.Endpoints.RequestTimingMiddleware`) for status codes and trace identifiers.
2. Check host CPU and memory, and `mdc_pipeline_queue_utilization_ratio` for ingest pressure.
3. Check storage latency and `mdc_disk_free_bytes`.
4. When tracing is enabled, follow the trace identifiers to the slow span.

**Resolved when:** the route's p95 stays below 2 seconds.

## Storage Write Errors

Alert: `MeridianStorageWriteErrors` — severity critical, priority P1, objective
[SLO-ST-001](./service-level-objectives.md#slo-st-001).

Corrupted write-ahead log records were encountered. Committed data was not durably retained. This
is an integrity incident at any volume.

**Probable causes:** disk full; filesystem permissions; I/O errors; WAL corruption; storage path
misconfigured.

**Immediate actions**

1. **Check disk space immediately.** A full data root is the most common cause and the fastest fix.
2. Verify storage path ownership and permissions.
3. Check WAL integrity and capture the corrupted records before any repair — they are the only
   evidence of what was lost.
   `--wal-repair` copies each segment it rewrites to that WAL directory's `quarantine/` folder
   first; keep that folder with the incident record. "Incomplete final writes" in its output are
   interrupted appends that were never acknowledged, not corruption.
4. Review storage error logs for the root cause.

**Do not** truncate or delete the WAL to clear the alert. That destroys the record of what failed
to persist. Follow [Failover and Recovery](./failover-and-recovery.md) instead.

**Resolved when:** the affected window has been reconciled **and** a subsequent restart completes
recovery with zero corrupted records. The alert reads the counter total, not a rate, so it stays
firing for the life of the process that found the damage — it will not go quiet on its own while
the corruption is still unreconciled.

## Sink Write Failures

Alert: `MeridianSinkWriteFailing` — severity critical, priority P1, objective
[SLO-ST-001](./service-level-objectives.md#slo-st-001).

The storage sink has failed three or more write attempts in five minutes, sustained for five
minutes (`mdc_sink_write_failures_total`, labelled by `sink`). Failed batches are restored and
retried, so a single failure that the next flush clears does not fire this alert. Sustained
failures mean the data root is not accepting writes: events are held in memory and the WAL only.
With more than one sink configured, the count also includes events a failing sink was not offered
while its circuit was open. `mdc_sink_undelivered_events` shows how many it still has to receive;
they are recorded on disk and delivered when it recovers.

This is distinct from [Storage write errors](#storage-write-errors), which reports WAL corruption
found at recovery.

**Probable causes:** disk full; filesystem permissions; I/O errors; storage path unmounted or
misconfigured.

**Immediate actions**

1. **Check free space on the data root.**
2. Read the `Failed to flush` lines in `<data-root>/_logs` (category
   `Meridian.Storage.Sinks.JsonlStorageSink`) for the failing path and exception.
3. Verify path ownership, permissions and mount state.
4. Prefer fixing the cause before restarting: failed batches stay buffered and are retried in
   place, and the next successful flush writes them.

**Resolved when:** `mdc_sink_write_failures_total` stops increasing and
`mdc_pipeline_seconds_since_last_flush` returns to the configured flush interval.

## Disk Space Low

Alerts: `MeridianDiskSpaceLow` — severity warning, priority P3; `MeridianDiskSpaceCritical` —
severity critical, priority P1, objective [SLO-ST-001](./service-level-objectives.md#slo-st-001).

Free space on the volume holding the data root (`mdc_disk_free_bytes`, labelled by `path`) is below
10 GiB for 15 minutes (low) or 2 GiB for 5 minutes (critical). The data root also holds the WAL, so
a full volume stops both sink and WAL writes. The thresholds match the `disk_*` component of
`GET /health/detailed`, which reports Degraded and Unhealthy at the same points.

**Probable causes:** data growth without retention; a large backfill; log or archive accumulation;
another process filling the volume.

**Immediate actions**

1. **Critical:** free space now: move cold data or archives off the volume, and pause backfills.
2. Check `mdc_sink_write_failures_total`; if it is rising, also follow
   [Sink write failures](#sink-write-failures).
3. Check retention settings (`Storage` `RetentionDays` / `MaxTotalBytes`) and the size of `_logs`
   and archive directories under the data root. `mdc_wal_archive_bytes` reports archived WAL
   segments. They grow without limit unless `Storage.WalArchiveRetentionDays` or
   `Storage.WalArchiveMaxMegabytes` is set.
4. To reclaim market data through retention, preview first. `GET
   /api/storage/lifecycle/disposition-preview?retentionDays=<n>` (or the browser **Data → Storage
   assurance → Market-data retention safety** panel) shows each file's decision and what keeps it:
   a preservation hold, a retained backtest that read it, incomplete dependency coverage or an
   unparseable partition. Then run `POST /api/admin/retention/apply` with `{ "dryRun": true }`, and
   only then without it (`ManageStorage`). The apply route refuses with `409` when the host's sweep
   is not guarded. Kept files are by design: do not release a hold or delete a run to free space
   without the owner's decision. Receipts are at `GET /api/storage/lifecycle/disposition-receipts`;
   they prove what was deleted but do not make it recoverable. Details:
   [dependency-aware market-data disposal](../architecture/storage-design.md#2a-dependency-aware-market-data-disposal-implemented).

**Resolved when:** `mdc_disk_free_bytes` is back above 10 GiB and `mdc_sink_write_failures_total`
is not increasing.

## Directory Fsync Failures

Alert: `MeridianDirectoryFsyncFailures` — severity warning, priority P2. No objective is attached.

Meridian could not open or fsync a storage directory (`operation="open"` or `"fsync"` on
`mdc_storage_directory_fsync_failures_total`). A rename, create, or delete in that directory is not
guaranteed to survive a power loss. The counter is recorded on Linux and macOS only; Windows
journals directory metadata itself and never records a failure.

What already happened depends on the path:

- **Strict paths have already failed their operation.** Each of these syncs the directory before
  it acknowledges a write or deletes the only other copy, and throws when the sync fails. Nothing
  was acknowledged or deleted, and the caller saw an error:
  - WAL segment creation, and the WAL archive step before truncation;
  - `JsonlStorageSink` flushes that create a new file;
  - dedup-ledger commits;
  - tier migration and JSONL archiving, before the source is deleted.
- **Best-effort paths are in place but not confirmed durable.** These include the sync after an
  atomic write's rename and after a delete that has already happened. The change is visible now,
  but a power loss before the volume recovers could undo it.

`operation="fsync_unsupported"` is excluded from this alert. It means the filesystem cannot fsync a
directory at all (`EINVAL`, `EBADF`, or `ENOTSUP`), for example procfs or some FUSE and 9p mounts.
Meridian keeps running there, but no directory change on that mount is ever durable. If that
series is non-zero, move the data root to a local filesystem.

**Probable causes:** I/O errors on the device; disk full; file-descriptor exhaustion
(`EMFILE`/`ENFILE`) that persisted after the one automatic retry; a failing volume.

**Immediate actions**

1. Check kernel and storage logs (`dmesg`, `journalctl -k`) for I/O errors on the data-root volume.
2. Search Meridian logs for the Error lines `Directory fsync failed (errno …)` and
   `Unable to open directory for fsync (errno …)`. The errno identifies the cause: 5 `EIO`,
   28 `ENOSPC`, 24 `EMFILE`, 23 `ENFILE`. The same `Directory fsync failed` template at Warning
   level is the unsupported-filesystem case, not this alert.
3. Check free disk space and the process's open-file limit (`ulimit -n`, `/proc/<pid>/limits`).
4. Once the volume is healthy, restart Meridian. Operations that failed on a strict path were never
   acknowledged, so WAL recovery or the operation's next scheduled run retries them.

**Resolved when:** the volume is healthy and the restarted process records no further `open` or
`fsync` failures. Like `MeridianStorageWriteErrors`, the rule reads the counter total, so it keeps
firing until the process restarts.

## Low Data Quality

Alert: `MeridianLowDataQuality` — severity warning, priority P3, objective
[SLO-DC-001](./service-level-objectives.md#slo-dc-001).

The validation pass rate has fallen below threshold.

**Probable causes:** data gaps from a provider outage; stale quotes; sequence errors; bad tick
data from the provider.

**Immediate actions**

1. Read the rejection breakdown by error type before acting — a single malformed field and a broad
   schema drift look identical in the aggregate.
2. In **Data → Storage assurance → Quality watch**, inspect a low-completeness symbol for its UTC
   date. The score compares observed activity with expected activity. The gap inspector reads
   `GET /api/quality/gap-analysis?symbol=...&date=yyyy-MM-dd` and shows intervals between events whose
   duration reached the detector threshold. The date selects intervals by their UTC start.
   Inspect the event type and provider before drawing a conclusion. Two streams may have overlapping
   intervals. Estimated missed events depend on the expected event rate. An empty response means
   the running host retained no matching interval. A restart or retention limit can remove older evidence. A failed read leaves coverage unresolved.
   Inspecting or retrying the evidence read never schedules a backfill.
3. In **Data → Review data diagnostics → Data quality**, expand a symbol and use the gap's
   actions menu → **Compare across providers**. For an unacknowledged anomaly use its menu and
   choose trades or quotes. The capability matrix describes provider support separately.
   Check the ticker and UTC day. The initial date comes from the gap start or anomaly timestamp.
   For a gap crossing midnight inspect each day separately. Results include observations outside
   the exception. Escape returns to the queue without changing it.

   Alternatively open **Source agreement** at `/records/instrument/{securityId}?tab=sources`.
   The link keeps `sourceDate`, `sourceEvent` and `sourceSymbol`. Historical choices require a
   ticker covering the full UTC day. Resolve unavailable or ambiguous identifiers before proceeding.
   Streams are keyed by ticker text. A ticker alone cannot prove instrument identity, venue,
   currency, adjustment basis or economic equivalence.

   Distinguish no observations, a single source, nonconcurrent observations and actual comparisons.
   Review **Differences by trigger hour** in the browser. The buttons count all retained
   differences for the UTC day before the row limit, grouped by the event that triggered
   each check. One check can report several fields and a pair can recur. **Exception start** marks the hour containing the
   start, even if the exception spans other hours.

   Select an hour to read its first 250 differences in priority order. The outcome,
   observations and comparison count still describe the day. **Return to full day**
   makes another read. Both reads can change as the host processes events. Hour selection
   is temporary. Pair, field and alert filters persist during drill-down. Clear them to
   see all returned rows. Export is unavailable for a truncated selection.

   To see exactly what was compared, choose **Inspect** in the **Event interval** column. It shows each
   provider's own value and event time, how far apart the two events were, and which provider's
   event triggered the check. This explains rows whose rounded values look identical. Filter by
   same time, different times or a third-source trigger. The interval compares event times: it is not
   network delay, and equal times do not prove that both rows describe the same trade. **Inputs
   unavailable** means the original pair was not retained.

   The host keeps at most 1,000 differences per ticker and event type across dates.
   Older differences can disappear before comparison counts. The absence of retained alerts cannot
   establish that all comparisons passed. Review alerts separately from informational
   differences. Pair, field and alert filters narrow
   the returned sample only. The host returns up to 250 differences, alerts first and newest first.
   Personal difference-table views can save those filters. Applying one reuses the selected day's
   data and never restores evidence. An unavailable saved pair yields no matches. Clear filters
   to recover. Compare the recorded percentage with its recorded threshold, which may differ from
   today's policy. Agreement cannot prove correctness or identify the cause of a gap.

   Desktop Data quality and scripts use the same read model via
   `GET /api/quality/source-agreement/{symbol}?date=yyyy-MM-dd&eventType=Trade|Quote`.
   Scripts may append `&utcHour=0` through `&utcHour=23`. Verify the echoed `utcHour`
   before using scoped rows. The sparse `hours` list always covers the retained day
   on supporting hosts. Older hosts may ignore the query and return only day detail.
   The running host retains evidence in memory for a limited period and clears it on restart.
   The older `GET /api/quality/comparison/{symbol}` remains for compatibility. Its recommended
   provider, completeness score and zero latency are heuristics.
4. Trigger a gap-fill backfill if the cause was an outage.
5. If the discrepancies are expected for the instrument (for example illiquid preferreds), widen
   that asset class's band under Data → data-quality watch → **Cross-provider tolerances** rather
   than the global tolerance. Loosening requires a recorded reason and is audited; use **Preview**
   first to see how many of the last 30 days the draft would have flagged.

## Freshness SLA Violation

Alert: `MeridianDataFreshnessViolation` — severity critical, priority P1, objective
[SLO-DF-001](./service-level-objectives.md#slo-df-001).

One or more symbols have exceeded their freshness threshold. Downstream valuation and reporting
read stale prices until this clears. Live market-data receipt refreshes each symbol even if storage
rejects the event; historical backfill and heartbeats do not. Snapshots continue every 10 seconds
by default when a feed stalls, and the alert fires after five minutes of sustained violation,
including when the freshness score reaches zero. Resumed events clear the gauge on the next check.
Enabled configured feeds are monitored before their first event: startup grace lasts one freshness
threshold, starting no earlier than the current session open. Missing first events then violate
like stalled streams. Subscription hot reload removes disabled or removed feeds from monitoring;
late callbacks cannot recreate those alerts. Subscriptions leased to another process are excluded
when the local orchestrator applies ownership.

The default market-hours policy skips weekends and uses the configured UTC window (13:30–20:00
by default); it does not calculate exchange holidays or daylight-saving changes. Closed sessions
export zero active violations and freshness score 100. Check the configured session before treating
that score as evidence of live delivery.

**Probable causes:** provider stream stalled; subscription dropped; processing pipeline blocked.

**Immediate actions**

1. `GET /api/sla/violations` to identify the affected symbols.
2. Check provider connection status — a stalled stream often reports as connected.
3. Verify the subscription is still active for the affected symbols.
4. Check pipeline queue utilization to rule out a local block.
5. Re-subscribe the affected symbols.

**Resolved when:** freshness age drops below the configured threshold for every affected symbol.

## SLA Compliance

Alert: `MeridianSlaComplianceLow` — severity warning, priority P2.

The composite freshness score is below 95. This is an aggregate signal: it usually means several
symbols are degraded rather than one being broken.

**Probable causes:** multiple provider degradations; systematic processing delays; infrastructure
issues.

**Immediate actions**

1. `GET /api/sla/violations` for the affected symbol list.
2. `GET /api/sla/metrics` for the trend — a slow decline and a step change have different causes.
3. Evaluate provider health across all active providers, not just the primary.

## Backfill Failing

Alert: `MeridianBackfillFailing` — severity warning, priority P2.

At least one backfill failed or threw in the last six hours (`mdc_backfill_runs_total` with outcome
`failed` or `error`). The `source` label is `scheduled` for runs a schedule started and `on_demand`
for the rest. A run also counts as failed when any of its symbols failed, or when a scheduled run
was cut off at its maximum duration.

**Probable causes:** provider outage or rejected credentials; exhausted provider quota; data root
not writable; invalid schedule symbols.

**Immediate actions**

1. Open the backfill execution history and read the failed run's error and per-symbol results.
2. For `error`, read the `Error executing scheduled backfill` or `Backfill error` entry in
   `<data-root>/_logs`.
3. Check provider connectivity, credentials and quota.
4. Fix the cause, then rerun the affected range.

**Resolved when:** a rerun of the same range succeeds. The alert clears by itself six hours after
the last failure, so a cleared alert does not show that the gap was filled.

## Reconciliation Unbooked Fills

Alert: `MeridianReconciliationUnbookedFills` — severity critical, priority P1.

The latest three-way comparison found a broker fill with no posted Meridian fill. Ledger cash and
positions for that account are wrong until the fill posts.

**Probable causes:** fill-to-ledger posting stopped or failed; a fill was missed while the broker
stream was disconnected; the trade was placed directly at the broker.

**Immediate actions**

1. Load the latest comparison (Accounting → three-way comparison, or `GET
   /api/fund-accounts/{accountId}/brokerage-sync/three-way-reconciliation/latest`) and open the
   `MissingFillInLedger` cases.
2. Trace each case through its evidence ids: `broker-activity:`, `broker-order:` and `order:`.
3. Replay the retained fill handoff. Do not hand-post the trade.
4. Rerun the comparison.

**Resolved when:** the latest comparison has no `MissingFillInLedger` break.

## Reconciliation Degraded

Alert: `MeridianReconciliationDegraded` — severity warning, priority P2.

The latest comparison was blocked, or none completed within 36 hours. Records were not compared, so
drift would not be detected.

**Probable causes:** broker sync failing or stale; the accounting period rolled over without a
schedule update; incomplete ledger lot, OMS or currency evidence.

**Immediate actions**

1. Load the latest comparison and read each source's coverage failures.
2. Check the brokerage sync status and rerun the sync.
3. Confirm `Reconciliation:ThreeWay:Schedules` names the current accounting period.

**Resolved when:** a new comparison completes without `Blocked` checks.

## Reconciliation Breaks Open

Alert: `MeridianReconciliationBreaksOpen` — severity warning, priority P2.

The ledger, position and broker records disagree beyond tolerance. Unbooked fills and blocked runs
have their own alerts above.

**Probable causes:** an unbooked corporate action or dividend; a missing broker fee; a fill price,
quantity or commission difference.

**Immediate actions**

1. Load the latest comparison and group its breaks by classification. One cause usually appears
   twice: once as a cash or quantity difference and once as the check that explains it.
2. Follow each case's recommended action and evidence ids. See
   [Reconciliation Operations](./reconciliation-operations.md#ledger-oms-and-broker-comparison).
3. Submit any correction through journal approval, then rerun the comparison.

**Resolved when:** the latest comparison has no breaks.

## Live provider and tolerance changes

Every workstation save reports, per setting, what the running host did with it. The browser
shows "Applied live", "Provider routing updated live" or "Pending host restart" with the reason
for each deferred setting; `GET /api/config/changes` returns the same evidence in `lastApply`.

| Change | Running collector | Notes |
| --- | --- | --- |
| Failover rule thresholds, latency limit, backup order among providers that already stream | Applied live | Takes effect on the next health evaluation; the active provider is kept. |
| Health-check interval | Applied live | |
| Disable or re-enable a source that already has a streaming client | Applied live | Disabling the active provider hands its subscriptions to the next enabled backup. If none can take over, the save says so and a restart is required. |
| Source priority, name, description, tags, failover timeout, auto-recover | Saved, no runtime effect | The streaming runtime does not read these. |
| Cross-provider tolerances (`DataQuality.CrossProvider`) | Applied live | Out-of-bounds values are refused at save time. |
| Provider kind or ID, credentials, endpoints, new rules, removing the rule that drives streaming, `EnableFailover`, symbol mappings | Restart required | |

Failover rules must name configured `DataSources.Sources` IDs; a rule that names an unknown ID is
refused at save time. A save is confirmed live when the streaming collector runs in the same
process as the UI server (desktop mode). A separate collector started with `--watch-config` also
applies these changes when the file changes, but the UI cannot see that process and still reports
"Pending host restart" for `DataSources` changes; check the collector log for
`Provider configuration reconciled` instead.

## Incident Response

**Severity and priority**

| Priority | Meaning | Response |
| --- | --- | --- |
| P1 | Data loss, integrity failure, or full unavailability. | Respond immediately. Page the owning lane. |
| P2 | Degradation with ongoing risk to completeness. | Respond within the session. Record in close evidence. |
| P3 | Degradation without immediate data risk. | Triage at the next working block. |

**Procedure**

1. **Acknowledge** the alert so a second responder does not duplicate the work.
2. **Collect** the [diagnostics bundle](#diagnostics-bundle) before making changes — restarting
   first destroys the evidence of why it failed.
3. **Stabilize** using the alert's section above.
4. **Record** the incident: what fired, what was observed, what was changed, and what remains.
5. **Reconcile** any window where events were dropped or storage failed. An alert that cleared is
   not the same as a record that is complete.
6. **Review** with the owning lane named in
   [Service Level Objectives](./service-level-objectives.md#ownership).

**Ownership routing**

| Alert | Owning lane |
| --- | --- |
| `MeridianDown`, `MeridianHostCrashLoop`, `MeridianUnhealthy` | Runtime Host |
| `MeridianHighDropRate`, `MeridianPipelineBackpressure`, `MeridianHighProviderLatency` | Provider Platform |
| `MeridianNoEventsPublished`, `MeridianLowDataQuality`, `MeridianDataFreshnessViolation`, `MeridianSlaComplianceLow` | Provider Platform |
| `MeridianProviderDisconnected`, `MeridianFeedDown`, `MeridianBackfillFailing` | Provider Platform |
| `MeridianReconciliationUnbookedFills`, `MeridianReconciliationDegraded`, `MeridianReconciliationBreaksOpen` | Accounting |
| `MeridianStorageWriteErrors`, `MeridianDirectoryFsyncFailures` | Storage |

## Troubleshooting

For problems that did not arrive as an alert:

| Symptom | Start here |
| --- | --- |
| Workstation will not start | [Browser Workstation Installer](./browser-workstation-installer.md) |
| A terminal receipt reports failed, blocked, or warning | [Verified Outcome Recovery](./verified-outcome-recovery.md) |
| Reconciliation breaks will not close | [Reconciliation Operations](./reconciliation-operations.md) |
| Report pack will not release | [Governed Reporting Operations](./governed-reporting-operations.md) |
| Provider credentials rejected | [Provider Credentials and Access](./provider-credentials.md) |
| Backfill gaps remain after recovery | [Provider Backfill Operations](./provider-backfill-operations.md) |
| Need to review what a cancel-all or kill-switch sweep did | [Cancel-all incident review](#cancel-all-incident-review) |

## Rolling back a host with retained broker orders

The broker recovery state is `broker-orders.json` plus the `broker-orders.json.journal-<number>` file it
names. Both are in `<data-root>/workstation/execution/<hash>/`, where `<hash>` is the SHA-256
of the gateway ID; the snapshot's `gatewayId` field shows which gateway it belongs to. The snapshot is
version 3. A build that reads only versions 1 and 2 refuses it and does not start with that gateway. The
refusal is deliberate: the older build cannot read the journal, which may hold orders the snapshot does
not.

**There is no supported way to convert the state back to version 2.** Do not work around the refusal:

- **Do not change the version number in the file.** The older build would start without every order that
  is only in the journal.
- **Do not move, rename or delete the file.** The older build would start with no retained orders.
- **Do not restore an older copy of the snapshot.** It is missing everything recorded since.

In each case an order the broker already accepted can be unknown to the host, and its client order ID
could be used again.

**Immediate actions**

1. Go back to the newer build. It reads its own state and versions 1 and 2.
2. If the newer build cannot run, keep broker order submission stopped and copy the snapshot and every
   journal file together, from a stopped host.
3. Escalate. Resume on an older build only after every open and recent order has been checked at the
   broker, and record who accepted the loss of the retained identities.

**Before upgrading,** stop the host and copy the recovery directory. That copy is safe to restore only if no
broker order was submitted, filled or changed after the upgrade.

## Cancel-all incident review

Every OMS cancel-all sweep (including kill-switch sweeps) is assigned an incident ID and its
evidence is retained in the execution audit WAL. Use this when you need to know what a sweep
actually observed, not what the book looks like now.

1. Open **Trading → Risk** and select the execution fund account. Recent incidents are listed for
   that account; use the exact-ID lookup for older records.
2. Review each order's cancellation outcome, observed fills, possible remaining quantity,
   unconfirmed replacements, and valuation coverage.
3. Read the result conservatively:
   - Quantities are historical observations at the recorded time, not current exposure. Confirm
     current positions separately before acting.
   - Unknown or missing broker quantities stay unknown; they are never shown as zero.
   - A completed evidence record does not mean the book was fully cancelled. Incomplete broker
     coverage remains unresolved.
   - If the sweep reports `EvidenceRetained=false`, cancellation still ran but retention failed;
     record the `EvidenceError` in the incident notes.
4. The view is account-scoped and requires trade-view access. Other accounts and unattributed
   broker-only orders are excluded from the projection. Reopening an incident never contacts or
   acts on the broker.

The same data is available from `GET /api/execution/cancel-incidents?fundAccountId=<id>` and
`GET /api/execution/cancel-incidents/{incidentId}?fundAccountId=<id>`. Implementation details are
in the [Execution README](../../src/Meridian.Execution/README.md#retained-cancel-all-incidents).

## Related

- [Service Level Objectives](./service-level-objectives.md) — objectives, thresholds, RTO/RPO.
- [Failover and Recovery](./failover-and-recovery.md) — recovery procedure and drill evidence.
- [Operator Preflight Checklist](./preflight-checklist.md) — readiness gate before a release.
- [Live execution manual override routes](../reference/provider-capability-matrix.md#live-execution-manual-override-routes) — execution override and kill-switch routes.
