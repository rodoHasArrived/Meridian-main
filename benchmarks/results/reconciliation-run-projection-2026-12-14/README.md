# Strategy-run reconciliation position checks and continuity on December 14, 2026

Every strategy-run reconciliation (`ReconciliationRunService.RunCoreAsync`) builds one exact
quantity and one basis check per position scope (`ReconciliationProjectionService.BuildPositionChecks`),
then saves the run through `SaveWithFirstObservationContinuityAsync`, which re-normalizes the
run's retained history to carry each open break's first observation (`ReconciliationRunContinuity`).

- `BuildPositionChecks` scanned both position populations for every scope key and rebuilt each
  row's key string on every scan, so its cost grew with the square of the positions. With 8,000
  positions a side it took 10.8 s and allocated 19.6 GB per run. It now groups rows by key once:
  26 ms and 14 MB.
- Continuity looked for a compatible unresolved observation by scanning every unresolved
  observation whenever a break or match had no exact identity match, which is the case for every
  match and every new break. It now indexes the unresolved observations by check key. With 8,000
  positions and four retained runs the save went from 543 ms to 223 ms.

Baseline: `origin/main` at `47605037`.

## Results

`ReconciliationRunProjectionBenchmarks`, one run before and one after on the same host, same build
settings and same command. Synthetic: `PositionCount` long and short positions over four
financial accounts; 2% are missing from the portfolio side and 2.7% from the ledger side; every
tenth quantity and thirteenth basis differs; one closed ledger row per twentieth position has no
portfolio holding. The save benchmark retains four earlier runs whose quantity breaks are shifted,
so breaks open, carry and close across runs.

| Benchmark | Positions | Before | After | Change | Allocated before | Allocated after |
|---|---:|---:|---:|---:|---:|---:|
| `BuildPositionChecks` | 500 | 42.81 ms ± 6.58 | 0.788 ms ± 0.109 | −98% | 77.62 MB | 0.87 MB |
| `BuildPositionChecks` | 2,000 | 826.5 ms ± 92.0 | 5.05 ms ± 0.59 | −99.4% | 1,230 MB | 3.51 MB |
| `BuildPositionChecks` | 8,000 | 10,753 ms ± 983 | 25.8 ms ± 3.1 | −99.8% | 19,646 MB | 13.66 MB |
| `SaveWithFirstObservationContinuity` | 500 | 12.67 ms ± 1.59 | 11.02 ms ± 1.28 | within spread | 14.65 MB | 14.09 MB |
| `SaveWithFirstObservationContinuity` | 2,000 | 104.2 ms ± 15.7 | 65.9 ms ± 6.6 | −37% | 58.56 MB | 56.31 MB |
| `SaveWithFirstObservationContinuity` | 8,000 | 542.8 ms ± 39.6 | 223.3 ms ± 22.0 | −59% | 234.3 MB | 225.3 MB |

(± is the BenchmarkDotNet standard deviation over 10 iterations.) Before, 4× the positions cost
13–19× the time for the checks and 5–8× for the save. After, they cost 5–6× and 3–6×. The two
stages are measured separately; together they are most of the per-position work of one
reconciliation run at these sizes, but the end-to-end run also reads the run, the ledger summary,
bank inputs and Security Master accounting events, which are unchanged and not measured here.
The remaining save time is presumably the per-row identity hashing and record copies of the
whole retained history, which grow with history × checks; it was not profiled.

Raw reports: [before](before-report-github.md), [after](after-report-github.md).

## Financial equivalence

- Position rows are grouped with the same case-insensitive key equality the per-key scans used.
  Rows keep their input order within a key, the first spelling seen (portfolio rows first) still
  names the check id, and keys are still ordered case-insensitively, so checks, labels, scopes,
  measures, variances, tolerances and match flags are unchanged.
- A compatible observation always has the same check key as the descriptor, so the index only
  narrows the candidates. The exact identity still wins, and a non-exact match still requires
  exactly one scope-compatible observation.
- `ReconciliationRunProjectionEquivalenceTests` keeps both previous implementations verbatim as
  oracles and requires identical output on seeded populations with duplicate scopes on either
  side, case and whitespace variants, unscoped rows, closed rows, missing evidence, currency,
  unit, multiplier and security disagreements and cutoff drift; and, for continuity, sequential
  saves with case-variant check ids, legacy rows without scope or correlation keys, several bank
  entities and cases, every break status, tied creation times and repeated reconciliation ids.

## Environment and limits

- Intel Xeon 2.30 GHz, 4 cores, Ubuntu 24.04 container, .NET SDK 10.0.100, Release build.
- BenchmarkDotNet 0.15.8, `--inProcess --warmupCount 2 --iterationCount 10 --launchCount 1`,
  as in the earlier runs in this folder's siblings.
- Shared cloud VM: compare the two runs with each other, not as absolute production numbers.

## Reproduce

```bash
dotnet run -c Release --project benchmarks/Meridian.Benchmarks -- \
  --filter '*ReconciliationRunProjectionBenchmarks*' --inProcess \
  --warmupCount 2 --iterationCount 10 --launchCount 1
```

For the baseline, check out `47605037` and copy
`benchmarks/Meridian.Benchmarks/ReconciliationRunProjectionBenchmarks.cs` into it first.
