# Opening reconciliation cases together, December 30, 2026

Baseline: `origin/main` at `f860feda6edc17026de7cc01e454d53e43bd35e9`. .NET 10.0.0 (SDK 10.0.100), Release, 4-vCPU
Linux VM with 15 GB, warm file cache, PostgreSQL 16 on loopback, synthetic cases only.

## Finding

Publishing a statement, or retaining the breaks of a broker sync, opened one reconciliation case per call. Every call
loaded and verified the whole queue, with its audit history, and wrote all of it again. The cost therefore grew with
about the square of the breaks. The file queue is the default, in production as well.

## Change

- `CreateOrMigrateManyAsync` applies the same rules to each case in order, with one load and one write. Statement
  publication and broker-sync casework use it.
- Loading the file queue computes the older form of its content hash only when the current form does not match.
  Accepted files and written bytes are the same as before.

## Results

Times are the median of three alternating process pairs for 100 cases, with the range in brackets, and one process each
for the other sizes. "Retry" publishes the same cases a second time.

| File queue | Before | After | Allocated |
|---|---:|---:|---:|
| Publish 25 | 235 ms | 23 ms | 41 → 4 MB |
| Publish 100 | 2,889 ms [2,759–3,235] | 42 ms [40–43] | 788 → 12 MB |
| Publish 200 | 6,389 ms | 65 ms | 2,446 → 18 MB |
| Publish 400 | 17,488 ms | 112 ms | 9,747 → 34 MB |
| Retry 100 | 3,991 ms [3,891–4,029] | 95 ms [94–98] | 2,578 → 29 MB |
| Retry 400 | 49,544 ms | 401 ms | 31,067 → 101 MB |
| Publish 2,000 | not run | 627 ms | 173 MB |

| PostgreSQL queue | Before | After | Allocated |
|---|---:|---:|---:|
| Publish 100 | 1,321 ms [1,302–1,389] | 60 ms [58–71] | 177 → 6 MB |
| Retry 100 | 2,333 ms [2,298–2,411] | 69 ms [68–69] | 569 → 10 MB |
| Publish 5,000 | not run | 1,518 ms | 194 MB |

Peak working set of the whole process at 100 cases fell from 200–269 to 112–116 MB (file) and from about 365 to 103 MB
(PostgreSQL). Processor time fell in line with elapsed time. The queue file gains nothing: the same cases and audit
events are written. In every pair at the same size, a digest of the retained cases and audit events was identical.
It leaves out only random event ids and the times at which the queue recorded each case.

The hash change alone cut allocation by about 18% for each call (27.2 → 22.3 MB for one assignment at 100 cases) and
did not measurably change its time. It is not part of any total above that could be added to the batch saving.

**Limits.**

- The 400-case rows were timed before the hash change and the final build; the 2,000-case and 5,000-case rows have no
  baseline. The probe calls the queue directly. No whole statement publication or broker sync was timed.
- "Assign one" in the probe output is not comparable between modes. The batch process has run far less code by then, so
  it is not yet fully compiled. With equal warm-up it took 48 ms before and 43 ms after.
- One shared VM. No Windows, browser or physical-disk measurement.

**What differs.** A refused case still leaves the cases before it and the audit event of the conflict. A cancelled call,
a failed write or a crash now leaves none of the batch, where it used to leave the first part. Publishing again is safe
in both. A PostgreSQL batch holds the queue's commit lock for one longer transaction (1.5 s for the whole call at 5,000
cases) instead of many short ones.

Broker sync opens only cases whose id occurs once and is not retained yet. Its original loop still decides everything
else and reports any refusal after the items before it. If a later item is refused, new cases after it may already be
open, where the loop used to stop before them.

## Reproduce

```bash
dotnet build benchmarks/Meridian.BreakQueue.Probe -c Release
probe=benchmarks/Meridian.BreakQueue.Probe/bin/Release/net10.0/Meridian.BreakQueue.Probe
$probe single 100
$probe batch 100
```

`single` still makes one call per case. For the exact baseline, run it with `Meridian.Strategies.dll` built from
`f860feda6`. Set `MERIDIAN_BREAK_QUEUE_PROBE_CONNECTION_STRING` to a disposable database for PostgreSQL.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means seen in current code, with the effect unverified. Accept each
only with identical retained cases and output and a reproducible saving; otherwise revert it. Ranks 1–7 are the
strongest by effect, confidence, effort and financial risk.

| Rank | Workflow | Evidence | Proposal, and a smaller option | Main risk | Effort | State |
|---:|---|---|---|---|---|---|
| 1 | Publish statement breaks | Measured: 17.5 s at 400 | One load and write; or skip reloading under the lease | Partial failure | M | **Done** |
| 2 | Broker sync casework | Measured through the same call | Open all new cases first; or leave the loop | Case identity | S | **Done** |
| 3 | Every file queue command | Measured: 107 MB at 400 cases | Compute the older hash only when needed | Old files refused | S | **Done** |
| 4 | Every file queue command | Measured: about 1 s and 645 MB at 2,000 cases | Append audit events to their own file; or build the hash and file text once | Integrity format, recovery | L | Next |
| 5 | Three-way reconciliation | Source: one create and one lease per check | Take the leases in order, then create together | Lease deadlock | M | Open |
| 6 | Expected receipts queue | Source: creates a case inside the read loop | Collect, then create together | Rows need the created case | S | Open |
| 7 | PostgreSQL queue commands | Source: a commit makes the next command read every row | Reuse the committed state while the revision matches | Stale state | M | Open |
| 8 | Accepting statement rows as breaks | Source: one create per row | Create together, then read back | Low | S | Open |
| 9 | Bond collection cases | Source: one create per finding, with links between them | Create together, then link | Order of links | M | Open |
| 10 | Queue load | Source: each audit payload is parsed up to three times | Parse once and check that | Weaker validation | S | Open |
| 11 | Retried publication | Source: a replay event keeps two equal copies of its case | Reference one copy | Evidence format | M | Open |
| 12 | Audit append | Source: scans every event for the last sequence | Keep the last sequence | Gaps after rollback | S | Open |
| 13 | One case's history | Source: copies and scans all events | Index events by case | Memory | S | Open |
| 14 | Queue list | Source: computes the SLA of every case on each read | Page, or filter first | Totals | M | Open |
| 15 | Broker value bridge | Source: matches each fill against every cash row | Index by transaction, then by symbol and day | First-match order | S | Open |
| 16 | Posted position proof | Source: scans all lots for each journal component | Index lots by journal | Key equivalence | S | Open |
| 17 | Data quality report | Source: scans gaps, errors and anomalies per symbol | Group once | Order | S | Open |
| 18 | Activity roll-forward | Source: sums earlier movements for each split | Running total by date | Same-day order | S | Low value |
| 19 | Queue diagnosis | Source: load and commit time are not recorded | One duration and size metric, without case ids | Cardinality | S | Open |

Startup, streaming, replay, backtest, fill attribution, quality scoring, journal reading, retained bars and browser
formatting were not selected: recent or open work already covers them (#5097, #5076, #5075, #5080, #5051, #5040). WPF is
paused and needs Windows.
