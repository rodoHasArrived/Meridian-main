# Reopening the retained stress history, December 28, 2026

Baseline: `origin/main` at `9dd9e0405`. .NET 10.0.0, Release, 4-vCPU Linux VM (Xeon 2.60 GHz, 15 GB), warm file
cache, synthetic records. This follows the [workload matrix](../workflow-2026-12-28/README.md), where listing
retained margin stress runs was at least 99.2% of response time in every ordinary trial.

## Finding

Every time the Margin Control Center opened in the browser or on the desktop, and after every run kept from the browser, the
host read and parsed up to 5,000 whole run files to show at most 500 short rows. A retained run is never rewritten,
so all but the new files gave the same rows as before.

## Change

`MarginStressRunStore` keeps the row and the owners of each file it has listed, with the file's length and
modification time. A later listing still lists the directory, and reads only files that are new or differ.

- **Access** is decided on every request from the owners kept with the row. No visible result is kept.
- **Unreadable files** are tried again and counted every time. A changed, repaired or removed file is noticed.
- **Opening, comparing and verifying** a run still read its file.
- **Memory** is bounded by the 5,000 files a listing may read. A restart starts empty.

## Results

Reopening the history on one host. Medians of 30 listings per process. The first two sizes have two alternating
processes per build. The largest has one. Rows were identical.

| Runs kept | Before | After | Allocated per listing |
|---|---:|---:|---:|
| 100 | 81–85 ms | 0.2–0.4 ms | 4.8 → 0.07 MB |
| 1,000 | 307–327 ms | 5.2–5.3 ms | 48.4 → 0.7 MB |
| 5,000 | 1,414 ms | 13.6 ms | 241.8 → 3.2 MB |
| 5,000, after one more run is kept | 1,405 ms | 21.3 ms | not separated |

Listing 100 runs beside research sweeps and ingestion of 100,000 events, with the host's runtime settings. Three
fresh processes per build, alternating. Times are p95 by trial, then the slowest response of all three trials.

| Load | Before p95 | After p95 | Slowest, before → after | Missed a limit |
|---|---:|---:|---:|---:|
| 1 study | 154, 203, 213 ms | 1.7, 2.0, 3.8 ms | 352 → 204 ms | 0 → 0 of 3 |
| 2 studies | 568, 659, 764 ms | 5.3, 5.6, 9.0 ms | 1,160 → 217 ms | 0 → 0 of 3 |
| 4 studies | 255, 412, 3,012 ms | 13.0, 13.0, 13.1 ms | 13,234 → 285 ms | 2 → 0 of 3 |

The probe asks again as soon as it is answered, so a faster listing gives it about 100 times as many answers, nearly
all of them repeats. Read the slowest response, not only p95. Median study time (7.4 → 7.1, 11.2 → 10.7 and
15.9 → 16.2 s), ingestion speed and peak working set (within 1%) stayed within the spread between trials. Total
allocation did not fall for the same reason: many more answers were made. [Every trial](trials.json) without its
per-response receipts.

**Costs.** 0.09 MB held for 100 runs, 0.9 MB for 1,000 and 4.5 MB for 5,000, in a separate measurement of four hosts.

**Limits.**

- The first listing after a start is no faster: 1.4–1.6 s for 5,000 runs. With two studies and ingestion, a listing
  that reads 100 files every time had a p95 of 347, 332 and 1,002 ms, and one of the three trials missed its limit.
- An edit that keeps both the length and the modification time of a file is not seen by the list until a restart. The
  store never makes one. Opening or verifying the run shows its real content.
- One shared VM. No Windows run, and neither browser nor desktop rendering was timed.
- The baseline here met the limit with two studies. The earlier matrix, on another machine, missed it in all three trials.

## Reproduce

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -p:ShouldUnsetParentConfigurationAndPlatform=false
probe=benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll
dotnet $probe --workflow --listing-only --reopen --records 5000
python3 benchmarks/run-workflow-matrix.py /tmp/trials --cases combined representative scaling
python3 benchmarks/run-workflow-matrix.py /tmp/unread --cases representative --unread-listing
```

For the baseline, build the same probe with `MarginStressRunStore.cs` and `WriteOnceJsonStore.cs` from `9dd9e0405`.
`--unread-listing` reads every file for each response, as the probe did before this change. Use it to keep
measuring how background work slows file reads.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading current code, with the effect unverified.
"Earlier" means carried from an earlier dated list and not checked again. Accept each only with identical outputs
and a reproducible saving, and revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Stress history | Measured | Keep rows of unchanged files; or list fewer files, which hides runs | Low: owners checked per request / S | Done |
| B | Contention probe | Measured: a kept row removes its file reads | `--unread-listing` | Low, S | Done |
| 1 | First stress listing after a start | Measured: 1.4–1.6 s at 5,000 | Read whole files at once instead of in small asynchronous reads; or keep rows on disk | Low, S / Medium, M | Next |
| 2 | Kept replays and scenarios | Earlier: about 6 s for the 100 largest | Keep rows as here | Medium: the list checks each file's digest every time / S | Needs an owner decision |
| 3 | Asset-liability alternatives list | Source: reads every snapshot of the account, of any kind, and checks its digest | Name the kind in the path; or as 2 | Medium: digest check / M | With 2, after #5015 |
| 4 | Security Master conflict queue | Source: loads the universe on every read, under one lock | Detect only changed securities | Medium, M | Next |
| 5 | Security Master scoped rebuild | Source: reads each projection back alone | Existing batch reader | Low, S | Next |
| 6 | Backtest and paper comparison | Source: filters all orders for each symbol and side, then all pairs for each symbol | Group once | Low, S | Needs a wide universe |
| 7 | Strategy reconciliation | Source: scans accounting positions for each position | Set of symbols | Low, S | Needs a large portfolio |
| 8 | Fund liquidity ladder | Source: scans receipts for each call | Group once | Low, S | Needs a large fund |
| 9 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events | High: later detection / M | Needs an owner decision |
| 10 | Fill posting | Earlier: verifies the ledger for each of its posts | Verify once per fill | High: posting guard / M | Needs an owner decision |
| 11 | Direct-lending batch | Earlier: verifies the whole ledger per journal | Verify once per transaction | Medium, M | Next |
| 12 | Journals with many legs | Earlier: 3.2 s for 4,000 legs in a trigger | Check once per journal | High: posting guard / S | Needs an owner decision |
| 13 | Period-end lot history | Earlier: most of 0.5 s | Compare retained text first | Medium: evidence rule / S | Needs a better idea |
| 14 | Parquet beside JSONL | Earlier: flushes every batch | Let the sink say which events it holds | High: recovery / L | After #5013 |
| 15 | Sealed-set studies | Earlier: each run hashes every partition | Verify once per study | High: the check is the control / S | Needs an owner decision |
| 16 | Research admission | Measured: with 4 studies, responses that read files took up to 13.2 s | Limit studies running at once | Medium: slower studies / S | Needs an owner decision |
| 17 | Keep each viewer's visible list | Would save little more | – | High: stale access | Rejected |

**Ranked next:** 1, 4, 11, 5, 6. Startup, PostgreSQL plans, browser rendering and WPF interaction (needs Windows) were
not measured in this pass.
