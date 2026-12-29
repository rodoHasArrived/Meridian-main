# Fixed offered-arrival workstation trials — December 29, 2026

Source base: `9cdaf29fe0a25b480a112dbed6d2c05f1ee4121a` plus the scheduled-arrival benchmark
instrumentation in this change. Full Release benchmark project compiled successfully using
SDK 10.0.100, runtime 10.0.0, serial MSBuild, analyzers disabled, no shared compiler.
Debian 13 shared cloud workspace with AMD EPYC 9V74 processor, 9.7 GiB visible RAM, ext4
workspace and `DOTNET_PROCESSOR_COUNT=4`. No physical workstation or live financial data.
The actual repository executable and generated host runtime configuration were used.

The comparison is retained in-process summary rows (existing production behavior) versus
forced fresh stores on every request, with identical offered arrivals in each paired case.
It is not a production-code baseline/candidate optimization comparison. The sequence
receipts, intended timestamps, queue/service partition and nearest-rank p95 are validated
by the matrix runner. All 12 trials retained their full population.

## 40 arrivals, 250 ms spacing (one pass per shape)

| Case | Retained row p95 (ms) | Forced reread p95 (ms) | Started under load (retained/reread) | Failed trials |
|---|---:|---:|---:|---:|
| control | 27.5 | 70.4 | 40/40 | 0 |
| combined | 24.2 | 94.8 | 13/12 | 0 |
| representative | 182.4 | 160.4 | 18/11 | 0 |

All six passed. Many offered responses in the combined and representative cases arrived
after the first background worker finished. Whole-population results are therefore not
sustained-load-only measurements.

## 60 arrivals, 50 ms spacing (three representative passes)

| Mode | Offered p95 by pass (ms) | Median p95 (ms) | Budget failures |
|---|---|---:|---:|
| Retained rows | 570.5, 152.0, 85.6 | 152.0 | 0 / 3 |
| Forced rereads | 958.7, 1344.3, 2470.0 | 1344.3 | 2 / 3 |

All forced-reread service-only started-under-load p95s were below 212 ms, yet the offered
p95 reached 1.34 and 2.47 seconds in two trials. The slowest three forced-reread
population queue p95s were 909, 1,249 and 2,416 ms. This is queued work hidden by
completion-driven sampling. Retained rows materially reduce the observed queueing at
this stress shape, but these are non-alternating trials on shared infrastructure. Do not
infer a guaranteed speedup or sustained capacity. Dense reread matrix exit 1 is a real
budget failure; the three other matrix invocations exited 0. GC time includes any
scheduled idle time. No physical capacity claim.

[Raw trial receipts](trials.json) and [runtime configurations](runtimeconfigs.json).

```bash
export DOTNET_PROCESSOR_COUNT=4
python benchmarks/run-workflow-matrix.py /tmp/ordinary --runs 1 --cases control combined representative --arrivals 40 --arrival-interval-ms 250
python benchmarks/run-workflow-matrix.py /tmp/reread --runs 1 --cases control combined representative --arrivals 40 --arrival-interval-ms 250 --unread-listing
python benchmarks/run-workflow-matrix.py /tmp/dense --runs 3 --cases representative --arrivals 60 --arrival-interval-ms 50
python benchmarks/run-workflow-matrix.py /tmp/dense-reread --runs 3 --cases representative --arrivals 60 --arrival-interval-ms 50 --unread-listing
```
