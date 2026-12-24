# Stored bars shared by the runs of one backtest study on December 24, 2026

Baseline: `origin/main` at `ba8e244aa`. .NET 10.0.100, Release, workstation GC, 4-vCPU Xeon 2.10 GHz
shared Linux VM, 15 GB, warm file cache.

## Finding

Every run of a sweep, walk-forward or cost study read its stored bars again: it listed the whole data
root, parsed and validated every record in each symbol's folder, wrote them to a sort file and read
that back. Strategy Builder does this twice per combination, because each run also has a baseline with
its trade rules off. A walk-forward window reads the whole history, not only its own dates.

Scheduled backfills store one file per symbol and session, so ten years is about 2,600 files per
symbol, opened again for every run. One walk-forward study of one instrument with 12 combinations took
17 s and allocated 49 GB.

## Change

1. `JsonlReplayer.CaptureDailyBarsAsync` reads and validates a scope once into an immutable list. A
   window of it is what `ReadEventsAsync` replays for that window, in the same order.
2. `StudyReplayInputs` holds those lists, and the list of symbols with data, for one study. The batch
   and walk-forward services, and the Strategy Builder's sweep, walk-forward, cost and source studies,
   create one. So does a single Strategy Builder backtest, for itself and its baseline.

**What is held.** Daily bars only, at most 500,000 per study (456 bytes each measured, about 230 MB).
A folder that also holds trades, quotes or other events, or that passes the limit, is read from its
files by every run as before. Nothing outlives the study.

**What changes for a user.** All runs of a study now use the symbols and bars as the study first read
them. Before, a file replaced part-way through gave later runs different data. The next study reads
the files again. A run on a sealed working set still verifies the stored files itself, every time.

## Results

Synthetic daily bars, 2015 to 2024. Baseline and candidate processes alternated, three pairs. Each
process discards one warm-up. The figures are the lowest and highest of the three process medians;
`walk-forward, file per session` and `batch` have one timed run per process, so three samples a side.

| Workload | Before | After | Allocated |
|---|---:|---:|---:|
| Walk-forward, 12 combinations, file per session | 15.9–18.0 s | 2.5–2.6 s | 48.8 → 1.9 GB |
| Walk-forward, 12 combinations, one file per symbol | 5.7–5.8 s | 2.0 s | 4.0 → 1.7 GB |
| Sweep, 12 combinations, file per session | 3.0–3.1 s | 1.6–2.4 s | 5.7 → 1.0 GB |
| Sweep, 12 combinations, one file per symbol | 1.8 s | 1.2–1.6 s | 1.1 → 0.8 GB |
| Single backtest with its baseline, file per session | 1.2–1.3 s | 0.6–0.8 s | 474 → 265 MB |
| `BatchBacktestService`, 30 symbols × 3 years, 12 runs | 4.9–5.4 s | 3.1–3.4 s | 3.2 → 1.8 GB |

Peak working set was within 11% either way: lower for walk-forward, higher for the one-file sweep
(about 325 → 362 MB). Sweep times vary by up to a factor of two inside one process, so read their
allocation first. One earlier timing of the walk-forward batch service fell from 15.9 s to 5.4 s (one
run each, before the symbol list was shared). Sharing the symbol list was compared separately with 40
other symbols in the root: a sweep allocated 2.3 GB without it and 1.0 GB with it; the time difference
was within noise.

## Equivalence

- Each workload's results were hashed with random identifiers masked: complete responses for Strategy
  Builder; fills, daily equity, metrics and input coverage for the batch service. Every digest was
  identical in every baseline and candidate process.
- `StudyReplayInputsTests` compares shared runs with runs that read the files themselves (fills, daily
  equity, journals, coverage, disclosures), with and without warm-up, in parallel, in walk-forward
  windows, beside stored ticks and past the limit. It also covers revised files, failed and cancelled
  reads, and sealed data changed during a study.
- `JsonlReplayerDailyBarCaptureTests` compares windows with `ReadEventsAsync` over out-of-order rows,
  equal instants, two sources, gzip, retired bare bars and weekly files.

## Opportunities reviewed

"Measured" means measured in this pass. "Source" means confirmed by reading only. "Earlier" means
carried from an earlier dated list and not checked again. Accept each only with identical outputs and a
reproducible saving; revert it otherwise.

| # | Workflow | Evidence | Change, or a smaller alternative | Risk, effort | Decision |
|---|---|---|---|---|---|
| A | Any study | Measured: above | Read the bars once per study | Medium, M | Done |
| B | Any study | Measured: 1.2 GB per sweep with 40 other symbols | List the data root once per study | Low, S | Done |
| C | Single Builder backtest | Measured: above | Share between the run and its baseline | Low, S | Done |
| 1 | Hosted runs | Source: `BacktestPreflightService` lists the data root again for every run | Check once per study | Medium: readiness check / S | Next |
| 2 | Studies on adjusted prices | Source: each run writes its bars to a file and reads them back before adjusting | Adjust from the shared bars | Medium, M | Next |
| 3 | Studies on receipted backfills | Source: `BacktestInputEvidence` hashes every bar for every run | Keep each bar's hash with the shared bars | Medium: evidence / S | Needs a receipted fixture |
| 4 | Sealed-set studies | Source: every run hashes all partitions, and runs go one at a time | Verify once per study | High: the check is the control / S | Needs an owner decision |
| 5 | Universe scan | Source: each candidate reads its symbols again | Share within the scan | Low, S | Needs a pair universe |
| 6 | Preferred ladder study | Source: variants read the same bars | Use the same inputs | Low, S | Next |
| 7 | Studies beside stored ticks | Source: ticks are never shared | Share one sort file instead of a list | Medium, M | Needs a tick fixture |
| 8 | Weekly storage of old sessions | Measured: file per session costs about 3× one file in the baseline walk-forward | Merge closed sessions | High: rewrites retained files / M | Needs a decision |
| 9 | Any ledger post | Earlier: 1.2 s at 10,000 journals | Verify only new events on a post | High: later detection / M | Needs an owner decision |
| 10 | Direct-lending batch | Earlier: verifies everything per journal | Verify once per transaction | Medium, M | Next |
| 11 | Period-end open positions | Earlier: serializes both sides of each lot | Compare retained text first | Medium, S | Needs a baseline |
| 12 | Security Master conflict queue | Earlier: one write per conflict | Batch the writes | Medium, M | Next |
| 13 | Durable backtest journals | Earlier: each close stores the full input history | Reference one history | High: hash-chained format / M | Needs a format decision |
| 14 | Backtest and paper comparison | Earlier: scans all orders per symbol | Group once | Low, S | Needs a wide universe |
| 15 | Live ingest | Measured in open PRs #4730 and #4732 | Checkpointed flushes | High, L | Left to those PRs |
| 16 | Keeping bars between studies | Would remove the first read too | Validate by file identity | High: stale research data | Rejected |

**Ranked next:** 1, 2, 3, 10, 6. Cold startup, PostgreSQL plans, browser rendering, WPF interaction and
interference between workloads were not measured in this pass.

## Reproduce

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*BacktestStudyBenchmarks*" --inProcess --memory
```

The table came from a small console harness with the same Builder workloads, which also hashed the
results. `BacktestStudyBenchmarks` covers the Builder rows, not the batch service.
