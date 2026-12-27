# PostgreSQL storage recovery workload

Run from the repository root with .NET 10 and Docker. The normal fixtures start PostgreSQL 16 and migrate isolated schemas. To reuse a disposable PostgreSQL 16 database, set both `MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` and `MERIDIAN_DIRECT_LENDING_CONNECTION_STRING`. Enable `track_counts` and use a role that can terminate its own listener backend. Leave `MERIDIAN_DISABLE_DOCKER_TESTS` unset. Require one passed test in each project. A skipped test provides no evidence.

```bash
set -eo pipefail
mkdir -p artifacts/storage
for project in Meridian.Tests Meridian.DirectLending.Tests; do
  dotnet test "tests/$project" --filter 'FullyQualifiedName~StorageRecovery_' \
    --logger 'console;verbosity=detailed' | tee "artifacts/storage/$project.log"
done
```

Four independent stores correct one alias in synchronized waves. Each request has a unique value and writer. Every successful write must have exactly one retained counterpart, with contiguous revision numbers and unchanged earlier history. Writer order is intentionally unconstrained. Each depth takes 20 samples apiece at the first, middle and latest recorded timestamps. These cutoffs test recorded eligibility, not transaction visibility.

Latency is wall time for the store call, including pooling and lock waits. Percentiles use nearest rank. The first batch includes cold paths. Database work is the change in PostgreSQL table statistics for `security_alias_revisions` over each batch, excluding verification queries. Each backend in the private four-connection pool flushes counters at the boundaries. Sequential tuples read and heap fetches via indexes are separate counters. Neither is a count of physical disk reads.

## Recovery and retry accounting

- Revision writes and historical reads have no retry loop. Unexpected failures fail the test.
- Terminating the dedicated LISTEN backend forces reconnect and cache resynchronization. Recovery includes the configured one-second backoff and the missed correction.
- A SHARE lock blocks the rebuild checkpoint write. After observing the blocking PID, the test cancels that attempt and requires an empty cache and absent checkpoint. One explicit restart must restore the checkpoint, projection and cache. Timing starts at restart.
- The Direct Lending worker abandons 16 committed claims before acknowledgement. A replacement must see none while leased. Only those leases are advanced to expiry. Each ID and payload must return exactly once with no recorded processing errors. Recovery measures reclaim through durable acknowledgement verification, excluding the simulated five-minute wait. This exercises storage delivery semantics without an external transport.

## Observed baseline

Three independent filtered runs per project on PostgreSQL 16.14 over a local Unix socket, .NET 10 Debug, Linux with a four-CPU quota. Each latency column is the median of the three per-run percentiles in milliseconds. Sample counts and work are per run and were identical across repeats.

| Operation | Depth | Samples | p50 | p95 | p99 | Sequential rows | Index fetches | Inserts |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Write | 16 | 16 | 6.733 | 76.185 | 76.185 | 0 | 120 | 16 |
| Write | 64 | 48 | 6.105 | 10.207 | 11.983 | 0 | 1,896 | 48 |
| Write | 256 | 192 | 5.854 | 9.894 | 13.118 | 0 | 30,624 | 192 |
| As of | 16 | 60 | 0.474 | 0.921 | 3.365 | 500 | 500 | 0 |
| As of | 64 | 60 | 0.561 | 0.847 | 47.503 | 1,940 | 1,940 | 0 |
| As of | 256 | 60 | 0.759 | 1.009 | 1.191 | 7,700 | 7,700 | 0 |

All three runs retained 257 of 257 acknowledged revisions, including the missed correction, with zero lost and zero write retries. Each run recovered 16 of 16 abandoned claims, reconnected after one injected backend loss and restarted one cancelled rebuild.

| Recovery time (ms) | Run 1 | Run 2 | Run 3 |
|---|---:|---:|---:|
| Outbox after expiry | 15.746 | 19.342 | 17.235 |
| Cache including backoff | 1017.585 | 1019.037 | 1024.613 |
| Rebuild restart | 15.052 | 13.978 | 16.220 |

At fixed read volume, index fetches grew 15.4 times for a 16-fold increase in depth. Write fetches totaled 32,640, matching the sum of prior history lengths from 0 through 255. The append query computes maximum revision and recorded time over earlier rows. Investigate that query with larger histories if write latency becomes a constraint. The 64-revision read p99 was the maximum of 60 observations in each run (1.062, 50.674 and 47.503 ms). The spikes did not persist at 256. No measured latency limit or plan evidence here justifies a new index or partition.
