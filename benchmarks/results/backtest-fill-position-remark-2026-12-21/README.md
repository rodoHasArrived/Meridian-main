# Backtest positions view after fills on December 21, 2026

Baseline: `origin/main` at `5ed8744b`. Product change: `SimulatedPortfolio` (`ProcessFill` and the
aggregate positions view in `SimulatedPortfolio.Views.cs`).

## Finding

`BacktestReplayBenchmarks` at 40 symbols cost 5.9× the 10-symbol time and 5.4× the allocation for
4× the bars. A `dotnet-trace` sampled-thread-time profile of the position-reading strategy at
40 × 250 (six runs in one process, harness calling the benchmark class directly) put about 37% of
the engine thread (`BacktestEngine.RunAsync`) in `SimulatedPortfolio.BuildAggregatePositions`,
82% of that in the full rebuild `BuildAggregatePositionsCore`.

The 2026-12-07 pass made a price tick re-mark only its own symbol. A fill still bumped the state
version, so the next `ctx.Positions` read rebuilt every symbol's aggregate position and copied every
open-lot list twice: once in `BuildPosition` and again in `AggregatePositions`. With fills on most
days for most symbols, that is O(symbols × lots) per fill.

## Change

1. A fill whose symbol is open in its account before and after (non-zero quantity both times), and
   which is already in the cached view, re-marks only that symbol, the same way a price tick does.
   Its key keeps its place in every account's position map, so the view's enumeration order is
   unchanged. Opening or closing a symbol, a fill when the view is already stale, and every other
   mutation still force a full rebuild. If a re-marked symbol has no aggregate position, because
   accounts net to zero, the view is rebuilt rather than re-marked.
2. A single account's open-lot list, already a fresh copy built for that aggregate, is used as is
   instead of being copied again. The list type and contents are unchanged, and an empty list still
   becomes `null`.

Equity, account snapshots, the ledger and day-end snapshots are unchanged and are still keyed on
the full state version.

## Financial equivalence

- `SimulatedPortfolioCacheTests.PriceTicks_RemarkOnlyTickedSymbol_AndMatchFullRebuild` already
  compares the cached view with a full rebuild at random points over 2,000 steps. The steps cover
  two accounts, opens, partial closes, flips to short, closes, mixed-case ticks and interest
  accrual, and the test checks symbols, order, quantity, cost, unrealized and realized P&L and
  lots.
- New `FillThatKeepsASymbolOpen_RemarksOnlyThatSymbol_AndMatchesFullRebuild` pins the structural
  reuse (other symbols' `Position` instances are reused) and covers add, flip to short, close and
  reopen. It also checks that a view already handed out does not move.
- New `FillAcrossAccounts_ThatNetsASymbolInOrOut_MatchesFullRebuild` covers both netting edges:
  a symbol that nets to zero leaves the view, and one that nets away from zero enters it.
- An equivalence harness ran a strategy that hashes the whole `ctx.Positions` view on every bar,
  covering key order, symbol, quantity, average cost, unrealized and realized P&L, and each lot's
  quantity, price, open time, side and commission. The position-reading and equity-sizing
  strategies also add each equity read to the hash. For every run the harness hashed the JSON of
  all day-end snapshots, fills, cash flows and metrics, plus the final trial balance, with random
  GUIDs masked. It ran baseline and candidate builds at 10 × 250, 40 × 250 and 80 × 120 with both
  strategies. All six digests were identical in all 12 run pairs, with zero ledger integrity
  breaks. Repeated runs of one build also gave identical digests, so the masking leaves nothing
  nondeterministic.

## Measurements

Host: Intel Xeon 2.30 GHz, 4 cores (shared VM), Ubuntu 24.04, .NET SDK 10.0.100, Release,
BenchmarkDotNet 0.15.8, in-process toolchain, default job. The `ShortRun` rows in the reports are
`NA` because the class's `[ShortRunJob]` cannot launch out of process in this container; the
in-process rows are the measurement.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*BacktestReplayBenchmarks*" --inProcess --memory
```

Pair 1 ran the baseline, then the fill re-mark alone (change 1). Pair 2 ran the baseline and then
both changes back to back, from a separate `origin/main` worktree build.

| Benchmark | Symbols × days | Pair 1 before → after (change 1) | Pair 2 before → after (changes 1+2) |
|---|---|---|---|
| Reading positions each bar | 10 × 250 | 90.7 → 85.5 ms, 64.1 → 59.9 MB | 83.0 → 88.1 ms (noise), 64.1 → 59.2 MB (−8%) |
| Sizing to equity each bar | 10 × 250 | 126.1 → 109.8 ms, 83.1 → 74.9 MB | 132.6 → 106.0 ms, 83.1 → 74.2 MB (−11%) |
| Reading positions each bar | 40 × 250 | 530.9 → 355.5 ms (−33%), 346.3 → 261.9 MB (−24%) | 501.3 → 425.0 ms (−15%), 346.3 → 256.1 MB (−26%) |
| Sizing to equity each bar | 40 × 250 | 661.7 → 587.2 ms (−11%), 476.2 → 308.3 MB (−35%) | 646.2 → 582.6 ms (−10%), 476.2 → 305.0 MB (−36%) |

Allocation is reproducible across pairs. Wall time on this host varies by 10–20% between runs,
so the two pairs bracket the time effect. At 40 symbols it is a 10–33% reduction, and at
10 symbols it is within noise. The lot-list reuse (change 2) adds about 2–6 MB, or 1–2%, of the
allocation reduction at 40 symbols. Its time effect is not separable from noise.

Additional cost: none retained. The re-mark path uses the existing changed-symbol set, which is
cleared on every read.

Raw reports: `pair1-*-report-github.md` and `pair2-*-report-github.md` in this folder.

## Still open, not changed here

- `PostFillLedgerEntries` is now about half of the engine thread in the equity-sizing profile.
  `LedgerCashFlowAttribution.WithClassifiedActivity` and `WithCategoryTags` alone take about a
  quarter, copying and re-validating the journal tag dictionary per fill. Changing it touches
  ledger evidence construction, so it needs its own equivalence decision.
- Each re-mark still copies the whole positions dictionary, O(symbols) per bar, so that readers
  holding the earlier view keep it unchanged.
- The JSONL replay reader threads (`JsonlReplayer.ReadEventsAsync`) remain the largest non-engine
  cost. See the 2026-12-14 section of `BOTTLENECK_REPORT.md`.
