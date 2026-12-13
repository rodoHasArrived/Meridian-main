# Strategy-run position accounting projection on December 13, 2026

`StrategyPositionAccountingProjector.Project` builds the accounting positions that every
strategy-run ledger summary carries (`LedgerReadService.BuildSummaryAsync`), and so every
strategy-run ledger, portfolio, Security Master downstream-impact and reconciliation read.
For each position account it scanned every journal and every receipt, so its cost grew with
position accounts × journals. With 2,000 positions and 40,000 trade journals it took 7.7 s
and allocated 2.6 GB per read. It now indexes journals and receipts by account once:
275 ms and 144 MB.

Baseline: `origin/main` at `492b68a9b35c24946c608a63824d9ec15e2eb26a`.

## Results

`StrategyPositionAccountingBenchmarks.Project`, one run before and one after on the same host,
same build settings and same command. Synthetic: one account, `SymbolCount` long positions, each
built by 20 trade journals interleaved by day, plus one versioned split receipt per tenth symbol.

| Positions | Journals | Before | After | Change | Allocated before | Allocated after |
|---:|---:|---:|---:|---:|---:|---:|
| 100 | 2,000 | 17.90 ms ± 1.32 | 6.93 ms ± 0.19 | −61% | 12.34 MB | 6.37 MB |
| 500 | 10,000 | 498.6 ms ± 68.1 | 42.0 ms ± 2.8 | −92% | 187.6 MB | 35.7 MB |
| 2,000 | 40,000 | 7,707 ms ± 814 | 275.0 ms ± 10.5 | −96% | 2,582 MB | 143.9 MB |

(± is the BenchmarkDotNet standard deviation over 10 iterations.) Before, 4× the positions cost
15× the time. After, it costs 6.5×, close to the 4× growth of the input. The remaining time is
presumably the ledger rebuild and per-journal evidence reads, which scale with the journals; it was
not profiled.

Raw reports: [before](before-report-github.md), [after](after-report-github.md).

## Environment and limits

- Intel Xeon 2.30 GHz, 4 cores, Ubuntu 24.04 container, .NET SDK 10.0.100, Release build.
- BenchmarkDotNet 0.15.8, `--inProcess --warmupCount 2 --iterationCount 10 --launchCount 1`.
  The out-of-process toolchain timed out while building its boilerplate on this host, so both
  runs use the in-process toolchain.
- Shared cloud VM: compare the two runs with each other, not as absolute production numbers.
- Only the projector is measured. The end-to-end read also loads the run and summarizes the
  ledger; those parts are unchanged and not measured here.

## Reproduce

```bash
dotnet run -c Release --project benchmarks/Meridian.Benchmarks -- \
  --filter '*StrategyPositionAccountingBenchmarks*' --inProcess \
  --warmupCount 2 --iterationCount 10 --launchCount 1
```

For the baseline, check out `492b68a9` and copy
`benchmarks/Meridian.Benchmarks/StrategyPositionAccountingBenchmarks.cs` into it first.
