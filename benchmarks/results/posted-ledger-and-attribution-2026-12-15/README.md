# Posted-ledger position reconciliation and month-over-month attribution on December 15, 2026

Two request-time reads rescanned a whole population once per symbol:

- **Provider-to-ledger position reconciliation** (`PostedLedgerAccountReconciliationSource.CompareAsync`,
  reached from `ProviderLedgerReconciliationService`). For every symbol, acquisition coverage
  looked up each lot's origin by scanning every eligible journal, then walked every line of every
  eligible journal to find the ones on the symbol's position accounts. Its cost grew with
  symbols × journals × lines. It now builds one index per comparison: journals by id (keeping every
  record, so a repeated id stays ambiguous) and journal positions by each account their lines touch.
  Each symbol visits only its own journals, in journal order. Account labels are also computed once.
- **Strategy-run month-over-month attribution** (`StrategyRunReadService.GetAttributionPeriodComparisonAsync`).
  Each symbol that was flat at a boundary summed its realized result by scanning every closed lot
  of the run, three boundaries per request. Closed lots are now grouped by symbol once per request,
  with the same case-insensitive equality, in the run's lot order.

Baseline: `origin/main` at `5d49f4b7`.

## Results

One run before and one after on the same host, same build settings and same command. The before
runs used the new benchmarks against the unchanged `origin/main` sources.

Host: Intel Xeon 2.30 GHz, 4 cores, Ubuntu 24.04 container, .NET 10.0.100, Release, BenchmarkDotNet
0.15.8 in-process toolchain, `warmupCount 2, iterationCount 10`. This is a shared development VM;
the before runs in particular have wide error bars. Compare the ratios, not the absolute times.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*AttributionPeriodComparisonBenchmarks*" "*PostedLedgerReconciliationBenchmarks*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

| Benchmark | Size | Before | After | Change | Allocated before | Allocated after |
|---|---|---:|---:|---:|---:|---:|
| `PostedLedgerReconciliationBenchmarks.Compare` | 100 symbols, 2,500 journals | 105.2 ms ± 27.9 | 10.30 ms ± 1.88 | −90% | 79.75 MB | 6.33 MB |
| `PostedLedgerReconciliationBenchmarks.Compare` | 400 symbols, 10,000 journals | 3,052.8 ms ± 533.4 | 46.67 ms ± 5.01 | −98.5% | 1,215.2 MB | 25.35 MB |
| `AttributionPeriodComparisonBenchmarks.MonthOverMonth` | 250 symbols, ~5,000 closed lots | 16.07 ms ± 2.68 | 5.36 ms ± 0.61 | −67% | 529 KB | 559 KB |
| `AttributionPeriodComparisonBenchmarks.MonthOverMonth` | 1,000 symbols, ~20,000 closed lots | 305.4 ms ± 68.8 | 21.82 ms ± 0.76 | −93% | 2,072 KB | 2,175 KB |

(± is the BenchmarkDotNet standard deviation over 10 iterations.) Before, 4× the symbols cost 29×
the time for reconciliation and 19× for attribution. After, they cost 4.5× and 4.1×, about linear.
The attribution index costs about 5% more allocation (one list per symbol), which is the price of
the 93% time reduction.

**Workloads.** `PostedLedgerReconciliationWorkload` (seed 42) builds a dedicated account book with
25 canonical lots per symbol, each acquired by its own three-line journal, interleaved by time, and a
broker snapshot that agrees with every position; the benchmark setup fails if any comparison is not
`Matched`, so the full coverage path is measured. `AttributionPeriodComparisonWorkload` builds a
400-trading-day rotating book: each symbol is held for ten days and flat for ten, so about half the
symbols are flat at every month end, and each round trip leaves one closed lot; the setup fails
unless every symbol gets a line.

**Not measured.** The reconciliation benchmark serves the store's two reads from memory, so it
excludes database time, which is unchanged. The end-to-end provider reconciliation also reads the
provider snapshot and other evidence that are not changed here.

Raw reports: [posted ledger before](before-posted-ledger-report-github.md),
[posted ledger after](after-posted-ledger-report-github.md),
[attribution before](before-attribution-report-github.md),
[attribution after](after-attribution-report-github.md).

## Financial equivalence

- `LedgerAccount` defines `Equals` and a consistent `GetHashCode`, so a dictionary keyed by account
  finds exactly the journals that `accounts.Contains(line.Account)` matched. A journal with no line on
  the symbol's accounts produced no component and could not throw, so skipping it changes nothing;
  the journals that are visited are visited in the same order, so the first failure, and therefore
  the reason text, is the same.
- Origins are looked up by id with every record kept, so zero, one and several matches behave as
  the `Where(...).ToArray()` they replace. A lot with no source journal still finds none.
- Closed lots keep the run's order within each symbol, so each symbol's decimal sum is accumulated
  in the same order. Symbols are listed once with their first spelling, as `Distinct` did.
- `PostedLedgerAccountReconciliationSourceEquivalenceTests` keeps the previous comparison verbatim
  (`LegacyPostedLedgerAccountReconciliationSource`) and requires identical lines, statuses, amounts
  and reasons on seeded books mixing covered, shared-origin, short, SecurityId-keyed, re-keyed,
  valuation-marked, unsupported-opening, repeated-journal-id, missing-origin and foreign-account
  positions, broker-only and ledger-only symbols, and later activity.
- `StrategyRunAttributionPeriodComparisonEquivalenceTests` keeps the previous attribution verbatim
  (`LegacyAttributionPeriodComparison`) and requires identical results at every sampled period end of
  seeded runs with symbols that go flat and reopen, case-variant lot symbols, lots closed at 23:59 on
  boundary days and before the first snapshot, intraday-only symbols, lots across two accounts,
  commissions from fills or cash flows, and margin interest.
