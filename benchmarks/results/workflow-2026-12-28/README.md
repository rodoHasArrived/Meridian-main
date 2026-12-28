# Competing workstation workloads, December 28, 2026

All three host trials with two studies and ingestion missed the one-second response
budget. Their median started-response p95 was 1,647 ms, compared with 468 ms for one
study with ingestion. Four studies pushed the median to 4,315 ms. These synthetic
results support investigating contention before raising research concurrency.

## Three passes

Times are milliseconds. Each pass started a fresh process for each case in table order.
Complete and started columns give the median of three nearest-rank p95s. The maximum
is the slowest single response across the three runs. Throughput and GC pause share
are medians. Failures count trials missing at least one investigation limit.

| Case | Started p95 by pass | Complete p95 | Started p95 | Max | Events/s | GC pause % | Failures |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| control | 226, 220, 241 | 226 | 226 | 276 | — | 1.9 | 0 |
| ingestion | 323, 255, 292 | 292 | 292 | 447 | 7490 | 2.9 | 0 |
| research | 439, 358, 576 | 439 | 439 | 786 | — | 9.4 | 0 |
| combined | 475, 468, 414 | 468 | 468 | 674 | 5622 | 7.9 | 0 |
| representative | 1350, 1647, 1704 | 1647 | 1647 | 2407 | 4385 | 10.0 | 3 |
| scaling | 9103, 3086, 4315 | 4315 | 4315 | 11407 | 2775 | 10.2 | 3 |
| default-gc | 3146, 1469, 1907 | 1907 | 1907 | 3599 | 3753 | 17.4 | 3 |
| default-pool | 2748, 3146, 2697 | 2748 | 2748 | 6957 | 4408 | 8.4 | 3 |

The [ordinary receipts](trials.json) include 1,116 verified interactions. Of those,
21 crossed the first completion boundary, one in each trial with background work.
Including those interactions changed the p95 in the third combined trial from 429 to
414 ms because the nearest-rank position can change relative to the sorted values.
No pass/fail decision changed in this sample. Both latency gates failed in 12 trials.
Restoring benchmark GC defaults also exceeded the 15% pause limit in all three trials.

Listing accounted for at least 99.2% of total response wall time in every ordinary
trial. That includes waits for file reads, scheduling and GC. Profile those waits and
deserialization separately before selecting an optimization. Restoring just the thread
pool defaults or just GC defaults increased the median relative to the host configuration.
Three fixed-order trials cannot establish causality or physical workstation capacity.

## Reproduction

The base was `e17085c75483a767043efb9171cc4c0a5af5c49f` plus the accompanying
instrumentation. The machine ran Debian 13 on a Xeon Platinum 8573C, with a four-CPU
quota and 16 GiB memory limit. The Release build used SDK 10.0.100, runtime 10.0.0 and
`-p:ShouldUnsetParentConfigurationAndPlatform=false -p:RunAnalyzers=false`.
The synthetic files were created on overlayfs. Browser and WPF rendering were excluded.
See the [methodology](../../../docs/engineering/workflow-performance.md) for case
definitions, limits and timing boundaries.

```bash
export TMPDIR="$(mktemp -d /var/tmp/workflow.XXXXXXXX)"
python benchmarks/run-workflow-matrix.py /var/tmp/workflow-trials --runs 3
python benchmarks/run-workflow-matrix.py /var/tmp/workflow-cancellation --runs 1 --cancel-listing
```

The runner returns 1 on a budget miss after saving every trial. The JSON files group
the original results by output filename without the final extension. The
[runtime configurations](runtimeconfigs.json) were shared by both runs. The
[cancellation pass](cancellation.json) adds one listing per case and is excluded
from the table.

All eight additional listings were still pending when cancellation was requested.
All eight observed cancellation, with request-to-return times from 4.46 to 19.93 ms.
This measures only listing cancellation, not termination of studies or ingestion.
