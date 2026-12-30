# Security Master cache warm probe

Measures `SecurityMasterProjectionService.WarmAsync` against PostgreSQL. Host startup waits for this warm when `PreloadProjectionCache` is on, which is the default, and `ProjectionCacheRefreshMinutes` repeats it. The program uses only API that exists on both sides of the 2026-12-22 change, so the same file runs on either revision.

Use a disposable local database. The probe drops and recreates the schema `sm_warm_probe_<count>`.

```sh
export MERIDIAN_SM_WARM_BENCH_DB="Host=127.0.0.1;Username=...;Password=...;Database=..."
dotnet build benchmarks/Meridian.SecurityMasterWarm.Probe -c Release
dotnet benchmarks/Meridian.SecurityMasterWarm.Probe/bin/Release/net10.0/Meridian.SecurityMasterWarm.Probe.dll 1000 5
```

Arguments are the number of securities, the number of timed runs and, optionally, the operations to run, separated by commas: `load-all`, `cache-warm`, `conflict-queue`, `scoped-rebuild`. The last two were added on [2026-12-29](../results/conflict-queue-2026-12-29/README.md) and run after one shared ISIN per 500 securities is added. A scoped rebuild takes about 12 s per 1,000 securities. Each security has four identifiers, a snapshot at version 1 and three events, and every fifth has an alias. One untimed run per operation warms up, counts commands and hashes the serialized output. `load-all` is the projection load every warm starts with, so the difference between the two rows is the replay. `allocated_mb` is process-wide allocation per run, not peak memory.

The `commands` column comes from Npgsql activities and misses one command per security in the single-security projection read. The PostgreSQL statement log shows four. Query counts below include it.

## What changed

The warm read each security's snapshot and event stream separately, on two connections, and included events the snapshot already covers. It now reads the snapshots of 256 securities in one query, then their events after those snapshots in a second. Replay itself is unchanged. Snapshots are still read before events, so an event committed in between is still replayed.

## Results, 2026-12-22

Baseline `f429c0af`. .NET 10.0.0, Release, PostgreSQL 16 on loopback, shared 4-vCPU Linux VM, warm database cache. At 1,000 securities each cell gives the medians of two processes of 5 runs, taken in mirrored order. At 5,000 it is the median of 3 runs in one process. The last column adds pull request #4586, which groups the projection load itself.

| Warm | Baseline | This change | With #4586 |
|---|---:|---:|---:|
| 1,000 securities | 3,589 / 3,872 ms | 2,295 / 2,340 ms | 445 / 480 ms |
| 5,000 securities | 19,114 ms | 13,043 ms | 1,296 ms |
| Queries at 5,000 | 30,001 | 20,041 | 81 |
| Allocated at 5,000 | 634.8 MB | 554.8 MB | 504.5 MB |

The projection load alone took 11.8–13.5 s at 5,000 securities until #4586, so it dominates the middle column. The replay part fell from about 5.6 s to about 1.3 s. Output hashes were identical in all three columns at both sizes. Runs spread by up to 25% on this VM, and a remote database would add its round trip to every query.

`SecurityMasterPostgresWarmTests` holds the grouped warm to the per-security replay across a group boundary, with and without snapshots and tails, and pins the replay query count.

## Not changed

The incremental replay in `SecurityMasterRebuildOrchestrator` still reads one security at a time. Its scoped rebuild was grouped on 2026-12-29. Decoding term documents dominates the allocation that remains.
