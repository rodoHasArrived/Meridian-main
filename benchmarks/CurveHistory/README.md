# Retained curve comparison benchmark

The Accounting curve workbench requests the authorized history with `headersOnly=true`, then reads the two selected immutable versions concurrently. Selecting the same version twice needs one detail read. Other consumers can still request the full history. There is no schema change or persistent client cache.

## Reproduce

Use the .NET 10 SDK, the dashboard's installed npm dependencies, Chromium and a disposable PostgreSQL 17+ database. The benchmark creates a unique schema and leaves it in that database for inspection. The build needs the original workbench at Git commit `a1a17734d104da380258f26be92e99615d680d60`. Run from the repository root with a free loopback port 5319.

```bash
export CURVE_BENCH_DB='Host=127.0.0.1;Database=curve_benchmark;Username=bench'
export CHROMIUM=/usr/bin/chromium
bash benchmarks/CurveHistory/run.sh
```

Omit `CHROMIUM` to use Playwright's installed browser. The script writes plans and browser samples under `benchmarks/CurveHistory/obj/`. Browser columns are pillar count, mode, round, elapsed milliseconds, encoded body bytes, Resource Timing transfer bytes and managed allocation bytes.

## Method

- Migrate the real Security Master store. Publish 200 versions per curve for 30, 365 and 3,650 daily discount factors, totaling 809,000 pillars. Every pair revises one economic date. Each publication checks stored points and canonical SHA-256. Retrying publication 200 must return the original version ID.
- Analyze the tables. Use `EXPLAIN (ANALYZE, BUFFERS, SERIALIZE TEXT)` on the corresponding SQL, including the definition check. Report the sum of median execution times for the statements in each path. This measures server work, including text serialization. Concurrent detail times overlap in the browser.
- Block each real store read with an exclusive lock on the fixture version table. Wait for PostgreSQL to show a blocked reader before cancelling. Measure from cancellation to the task throwing. A separate browser test delays revision 197, replaces it with 198 and checks the cancelled request and final selection.
- Bundle the baseline and current React workbenches with the same Vite build. Use a fresh Chromium page per sample, alternate order, discard round zero and report five measured rounds. Start when selecting the curve after definitions load. Select versions 199 and 200 as soon as the list is ready. Stop after the first frame with both evidence hashes and a usable table. Expand the table after timing and compare a digest of every cell and evidence paragraph across both paths. Check the exact decimal text independently.
- Use a loopback Kestrel harness with the real store and fixed-income decimal converter. A random session token protects all fixture routes. Another session must receive 403 with an empty body for both list shapes and details. Production permission checks are covered separately by endpoint tests. Curves are shared Security Master reference data. They carry no investment account identifier. The workbench is keyed by operator, role, environment and search context. No global result cache is introduced.
- HTTP bodies are uncompressed. Chromium estimates transfer overhead at 300 bytes per response. Allocation is the process-wide `GC.GetTotalAllocatedBytes(true)` delta around one comparison, including small instrumentation costs. It excludes browser heap. The second run adds 40 ms of Chromium network latency per request without limiting bandwidth.

## Scope

These measurements exclude application startup, sign-in, the rest of the Accounting screen, production middleware, human selection time and concurrent users. The harness mounts the actual workbench without the workstation stylesheet. A fresh selection now depends on the detail service. There is no automatic full-history retry on refusal or failure. Extra round trips matter most on small curves and repeated changes of selection.

## Results after integrating the shared header API

The initial study below compared full history with a metadata projection including point count. While the study was under review, [#4389](https://github.com/rodoHasArrived/Meridian-main/pull/4389) introduced a shared version header. This branch now uses that API, retaining the full-history baseline from before #4389. The header includes the curve ID, immutable version ID, version number, dates and content hash. Filtered history remains on the original API.

The rerun used the same fixture and five alternating rounds while other CI processes were active. Absolute times varied. The results compare the two paths within each run. They do not measure an incremental speedup over #4389.

| Pillars | Local ms | With 40 ms latency | DB ms | Local transfer bytes | Managed bytes allocated |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 30 | 203.1 → 203.4 | 225.9 → 186.9 | 2.471 → 0.294 | 481,168 → 59,976 | 2,690,432 → 117,536 |
| 365 | 438.1 → 197.2 | 604.4 → 250.9 | 88.981 → 0.534 | 5,037,365 → 105,534 | 30,545,664 → 396,400 |
| 3,650 | 2,550.0 → 392.7 | 2,793.2 → 310.1 | 374.091 → 2.784 | 49,713,578 → 552,309 | 299,837,928 → 3,142,912 |

The smallest case has no reliable latency advantage. With 40 ms added, its selected-read samples ranged from 167.6 to 343.6 ms and its full-read samples from 142.3 to 262.4 ms. In the original run, coordination added 31.2 ms to the median. Both runs showed substantial savings on the two larger histories. All expanded comparisons matched again. Browser cancellation took 93.1 ms locally and 63.2 ms with added latency. See [local samples](results/headers-local.txt), [latency samples](results/headers-latency.txt) and [PostgreSQL plans and cancellation timings](results/headers-plans.txt).

## Initial study at f0097cedb7

### Query plans and cancellation

On PostgreSQL 19.0 the full query scanned the 600-version table, joined the curve definition and sorted 200 rows containing point text. At 30 pillars the sort used 482 KiB of memory. At 365 and 3,650 it spilled 5,184 and 51,504 KiB respectively. The summary query scanned the same table and sorted 200 narrow rows in 53 KiB for every size. Each detail used the existing unique index on curve ID and version. [Plans and execution times](results/plans.txt) include buffer usage.

| Pillars | Full DB ms | Summary + details DB ms | Full cancel ms | Summary cancel ms | Detail cancel ms |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 30 | 2.571 | 0.332 | 11.045 | 2.707 | 2.248 |
| 365 | 40.133 | 0.873 | 5.009 | 2.929 | 2.020 |
| 3,650 | 564.282 | 2.765 | 7.320 | 2.157 | 2.063 |

Cancellation numbers are single observations per blocked statement, useful for verifying that the operation terminates. They do not estimate tail latency or CPU savings after response serialization begins.

### Browser results and decision

Chromium 151.0.7922.173, .NET 10 Release, PostgreSQL 19.0 on the same Linux machine. Each pair gives full history → summary plus selected versions. Bytes and allocations are from the local run. See [local samples](results/local.txt) and [40 ms samples](results/latency.txt).

| Pillars | Local ms | With 40 ms latency | HTTP transfer bytes | Managed bytes allocated |
| ---: | ---: | ---: | ---: | ---: |
| 30 | 123.9 → 95.2 | 123.8 → 155.0 | 481,171 → 63,179 | 2,685,392 → 105,472 |
| 365 | 275.4 → 119.3 | 266.9 → 152.2 | 5,037,379 → 108,948 | 30,515,272 → 396,856 |
| 3,650 | 1,987.4 → 200.4 | 1,740.9 → 282.4 | 49,713,566 → 555,898 | 299,632,344 → 3,092,280 |

Adopt the split read for this workbench. It saves about 156 ms and 1.79 seconds locally for the two larger sizes, while avoiding roughly 30 MB and 297 MB of managed allocations respectively. At 30 pillars the local samples overlap and the extra round trip costs 31 ms at simulated latency. The small-curve result alone would not justify changing the workflow. The client cannot know the history size before requesting it. Keeping one comparison flow avoids a second size-dependent protocol. Actual history-size frequencies and production latency are unknown.

All comparisons matched after expanding the table. The browser reported cancellation of the superseded detail after 32 ms locally and 21 ms with added latency. The replacement displayed version 198. The benchmark checks response identity and decimal text alongside separate tests for stale completions, permission loss, historical eligibility and account changes.
