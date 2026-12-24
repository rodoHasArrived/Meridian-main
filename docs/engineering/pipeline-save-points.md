# Pipeline save points

How the live event pipeline stores events durably without syncing every file for every batch.

## Why

Each batch used to end with four durable steps: sync the write-ahead log (WAL), sync the storage sink,
confirm dedup identities, acknowledge the WAL. Syncing the JSONL sink costs one `fsync` for each file
touched, and with one file per symbol a batch of 100 events touches up to 100 files. On a wide symbol
list the pipeline needed close to one `fsync` per event. Measurements are in the
[bottleneck report](../../benchmarks/BOTTLENECK_REPORT.md#live-ingest-save-points-2026-12-24).

## How it works

1. **Every batch:** append to the WAL, `fsync` it, then hand the events to the sink. The events are
   durable from here.
2. **Every save point:** sync the sink, confirm the dedup identities, then acknowledge the WAL. In that
   order, and only if the previous step succeeded. This runs in the background, one save point at a
   time, so the events arriving meanwhile do not wait for hundreds of files to sync.

A save point is taken when the first of these happens:

- one second has passed since the window opened,
- the window holds 20,000 events,
- the queue is drained and `FlushAsync` is waiting,
- another pipeline waits for a dedup identity this window holds,
- the pipeline shuts down.

`ConsumedCount` and `FlushAsync` cover save points: events count as consumed only once they are synced
in the sink. A failed save point is retried every 250 ms. If the next one falls due before it succeeds,
the pipeline stops reading and applies backpressure, so at most two windows are ever unacknowledged.

## After a crash

The WAL holds every event since the last save point, and recovery replays them. Some may already be in
the day files, because the sink writes its buffers between save points. So during recovery the JSONL
sink compares the replayed events with the lines at the end of each file and appends only the missing
ones. It matches whole lines and counts repeats. It never truncates or rewrites a file.

The limits of that guarantee:

- It covers two windows of up to 20,000 events, plus three of the largest batches. A longer unacknowledged
  log, for example after a WAL commit marker failed to write many times, is replayed at least once and
  can store duplicates, as before.
- A day file that was compressed or sealed between the crash and the restart is not compared.

## Which sinks use it

Only a sink that implements `IReplaySuppressingSink` and reports `CanSuppressStoredReplay`: the JSONL
sink writing uncompressed files. Parquet, composite and compressed JSONL sinks still sync on every batch
of 100, because a larger window would let a crash store more events twice.

**The default configuration does not qualify.** With no storage profile set, `StorageProfilePresets` applies
`Research`, which gzips day files even when `"Compress": false`. Set `"Profile": "LowLatency"` to write
uncompressed files.

## What changes for operators

- Day files can trail the live feed. The sink writes them when a file has 1,000 buffered events and at
  each save point.
- `mdc_processing_latency_microseconds` now ends when the batch is durable in the WAL and accepted by
  the sink, not when the day files are synced.
- `mdc_pipeline_phase_duration_seconds{phase}` shows the time spent in `wal_sync`, `sink_sync`,
  `dedup_commit` and `wal_commit`.

## Rolling back

In `PipelineFeatureRegistration`, pass `savePointInterval: null` and `batchSize: DefaultBatchSize`. No
file format changed, so either version can recover the other's WAL. Only the newer version skips
events that are already stored.
