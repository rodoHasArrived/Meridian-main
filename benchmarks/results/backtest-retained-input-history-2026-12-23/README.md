# Backtest retained input history on December 23, 2026

Baseline: `origin/main` at `526789642`. Product change: how a closing fill's journal keeps its
position's market-input history, and how fill journals are tagged.

## Finding

`BacktestReplayBenchmarks` with the equity-sizing strategy at 40 symbols kept 84 MB of live managed
heap after a 250-day run, 237 MB after 500 days and 758 MB after 1,000. Doubling the days
multiplied it by about three.

Every closing fill records all the market inputs its position has used, in the journal tag
`marketData.input.v1`. Each close held its own copy of that text, so a position with *n* fills
retained text proportional to *n*². Those strings alone were:

| 40 symbols, days | Evidence text retained | Longest single tag (characters) |
|---|---|---|
| 250 | 37.4 MB | 18,823 |
| 500 | 146.8 MB | 37,698 |
| 1,000 | 581.6 MB | 75,449 |

The 2026-12-07 pass made building that text cheap per fill. It still kept one copy per close.

Separately, an allocation-tick trace put 56.5% of all bytes allocated by the run under
`SimulatedPortfolio.PostFillLedgerEntries`. Part of that was copying, normalizing and validating
the same tag dictionary several times per fill.

A thread-time trace also showed `Guid.NewGuid` at 16% of the engine thread. Measured directly it
costs about 265 ns, or roughly 3% of a run, so that sample was bias and nothing was changed.

## Change

1. `MarketDataInputEvidenceHistory` keeps its serialized items as a chain of immutable snapshots.
   A closing journal keeps one snapshot and builds the tag text when it is read. The history
   can keep growing while another thread (the durable ledger stream) reads an earlier snapshot.
2. A draft with no earlier cash-flow attribution is tagged in one step. The remaining checks are the
   ones not already guaranteed by the journal constructor: a non-blank activity and an exact balance.
   Drafts with earlier attribution keep the general path.
3. `JournalEntryMetadata.Normalize` makes one copy of the tags instead of three.

No amounts, identifiers, tag names, tag text, tag order or serialized formats change.

## Equivalence

A harness ran both builds and hashed the JSON of all day-end snapshots, fills, cash flows, metrics
and every journal entry including its tags, plus the trial balance, with random GUIDs replaced by
first-seen order. All five digests were identical: 40 × 250 and 80 × 120 with both strategies, and
10 × 250 with equity sizing. The harness itself ran out of memory at 40 × 500 on both builds, so
equality at 500 and 1,000 days was not checked this way.

Tests: `PositionInputHistoryTests` compares every close with the full-list serialization, before and
after a JSON round trip, and asserts that the bytes allocated by a close do not grow with the
position's history. That assertion fails on the baseline. `MarketDataInputEvidenceHistoryTests`
checks that 200 snapshots keep their point in time. `LedgerCashFlowCategoryEvidenceTests` compares
the one-step tagging with grouping then classifying, including tag order.

## Measurements

Host: 4-core shared Linux VM, 15 GB RAM, .NET SDK 10.0.100, Release, workstation GC, warm file cache.
Each process ran five warm-up runs, then the measured runs with a full collection before each.
Builds alternated for three rounds (nine measured runs each; five at 1,000 days). Each cell lists the
median of every round. The third round of the 500- and 1,000-day rows overlapped other work on the
host, so it is left out. Live heap is the managed heap after a
full collection while the result is still held. Peak working set covers the whole process.

| Workload | Metric | Before | After |
|---|---|---|---|
| 10 × 250 equity sizing | Time (ms) | 317 / 324 / 336 | 246 / 245 / 261 (-24%) |
| 10 × 250 equity sizing | Allocated (MB) | 75 / 76 / 76 | 53 / 54 / 53 (-30%) |
| 10 × 250 equity sizing | Live heap with result (MB) | 24 / 24 / 24 | 15 / 15 / 15 (-38%) |
| 10 × 250 equity sizing | Peak working set (MB) | 355 / 358 / 355 | 282 / 281 / 279 (-21%) |
| 40 × 250 equity sizing | Time (ms) | 471 / 486 / 493 | 305 / 306 / 315 (-37%) |
| 40 × 250 equity sizing | GC pause (ms) | 124 / 128 / 130 | 0 / 0 / 0 (-100%) |
| 40 × 250 equity sizing | Allocated (MB) | 308 / 308 / 308 | 220 / 217 / 220 (-28%) |
| 40 × 250 equity sizing | Live heap with result (MB) | 84 / 84 / 84 | 48 / 48 / 48 (-43%) |
| 40 × 250 equity sizing | Peak working set (MB) | 538 / 539 / 539 | 439 / 437 / 436 (-19%) |
| 40 × 250 position reading | Time (ms) | 296 / 305 / 314 | 274 / 269 / 291 (-10%) |
| 40 × 250 position reading | Allocated (MB) | 260 / 255 / 260 | 208 / 214 / 214 (-18%) |
| 40 × 250 position reading | Live heap with result (MB) | 40 / 40 / 40 | 38 / 38 / 38 (-5%) |
| 40 × 250 position reading | Peak working set (MB) | 438 / 426 / 437 | 427 / 425 / 423 (-3%) |
| 40 × 500 equity sizing | Time (ms) | 970 / 990 | 740 / 757 (-24%) |
| 40 × 500 equity sizing | GC pause (ms) | 273 / 281 | 140 / 149 (-48%) |
| 40 × 500 equity sizing | Allocated (MB) | 674 / 674 | 434 / 434 (-36%) |
| 40 × 500 equity sizing | Live heap with result (MB) | 237 / 237 | 93 / 93 (-61%) |
| 40 × 500 equity sizing | Peak working set (MB) | 1045 / 1045 | 572 / 571 (-45%) |
| 40 × 1000 equity sizing | Time (ms) | 2113 / 2208 | 1801 / 1807 (-17%) |
| 40 × 1000 equity sizing | GC pause (ms) | 572 / 612 | 579 / 592 (-1%) |
| 40 × 1000 equity sizing | Allocated (MB) | 1634 / 1643 | 850 / 850 (-48%) |
| 40 × 1000 equity sizing | Live heap with result (MB) | 758 / 758 | 184 / 184 (-76%) |
| 40 × 1000 equity sizing | Peak working set (MB) | 1978 / 1978 | 841 / 859 (-57%) |

`RetainedMarketInputTagBenchmarks` isolates one position (BenchmarkDotNet, short job, in-process).
Keeping a snapshot per close allocated 260 KB for 250 fills and 1,050 KB for 1,000. Building the
text on every close, as before, allocated 3.4 MB and 50.4 MB.

How to read the times:

- **40 × 250 equity sizing overstates the general gain.** The run used to allocate more than the
  runtime's gen0 budget on this host and now allocates less, so it went from about 125 ms of
  collection pauses to none. With gen0 forced to 32 MB, an earlier build with only changes 2 and 3
  showed roughly 6–21% on this workload.
- The 500- and 1,000-day rows collect in both builds and are the better guide: about 17–24% less time.
- The strategy that keeps turning its positions over has short histories. It gains little memory.

**Cost moved to readers.** Text is now built on each read. Over all journals of the 40 × 500 run
(79 million characters): parsing the evidence took 363 ms against 349 ms, serializing every journal
318 ms against 276 ms, and enumerating every tag 62 ms against 12 ms, each with about 144 MB more
short-lived allocation. The run itself is about 230 ms faster. The size of a durable ledger journal
is unchanged and still grows with the square of the fills held.

## Other opportunities reviewed

"Measured" means measured here or in an earlier dated result. "Seen in source" means the pattern was
confirmed by reading, with no timing. Ranked by expected effect, confidence, effort and risk.

| # | Opportunity | Evidence | Smaller alternative | Risk and effort | Decision |
|---|---|---|---|---|---|
| 1 | Share a position's input history between closes | Measured: 582 of 758 MB live heap | Trim the history (loses evidence) | Low, medium | Done |
| 2 | Tag a trade journal in one step | Measured: part of the 56.5% allocation share | Pre-size dictionaries only | Low, small | Done |
| 3 | Copy tags once in `Normalize` | Measured with 2 | None | Low, small | Done |
| 4 | Stop storing the full history in every durable journal line | Measured: journal JSON is 166 MB at 40 × 500, mostly history text | Compress the log | High: changes a hash-chained format | Next; needs a format decision |
| 5 | Parse each distinct input once in `StrategyRunReadService.BuildMarketDataWarnings` | Measured: reading all journals parses 516,000 inputs in 349 ms at 40 × 500 | Skip journals sharing a fill | Low, medium | Next |
| 6 | Reuse the replay reader's parsed events | Measured earlier: largest non-engine cost | Larger read buffers | Medium, medium | Next |
| 7 | Batch per-row inserts in the direct-lending store | Seen in source: about 15 loops awaiting one insert each (`PostgresDirectLendingStateStore`) | `NpgsqlBatch` on the longest list only | Medium: retries and required row counts | Needs a database baseline |
| 8 | Group per-account reads in `FamilyOfficeReadService` | Seen in source: up to four awaited reads per account | Group balance snapshots only | Low, medium | Needs a baseline |
| 9 | Insert journal lines in one batch in `PostgresLedgerJournalStore` | Seen in source: one command per line | Batch large journals only | Medium: sequence and atomicity | Needs a database baseline |
| 10 | Avoid copying the positions map on each re-mark | Measured: about 4% of allocation | Mark lazily at day end | Medium, medium | Deferred |
| 11 | Reuse unchanged open-lot lists in day-end snapshots | Measured: 1.2 MB of references at 1,000 days | None | Low | Rejected: too small |
| 12 | Batch random ids | Measured: about 3% of a run | None | Low | Rejected: too small |
| 13 | Skip per-timestamp window buffers for unrevisioned ticks in `BacktestInputEvidence` | Seen in source: a dictionary, list and array per timestamp | Reuse the buffers | Low, small | Needs a tick workload |
| 14 | Serialize a fill's current inputs once | Measured: `Freeze` and `Append` are about 6% of allocation | Reuse the opening fill's tags | Low, small | Deferred |
| 15 | Avoid the F# list and input objects in ledger validation | Measured: 2.3% of allocation | None | Medium: shared posting rules | Deferred |
| 16 | Index cases and evidence in `CorporateActionCalendarService` | Seen in source: scans all cases per proposal and all evidence per case | Group cases only | Low, small | Needs a large calendar |
| 17 | Read report-pack snapshots together in `TradingOperatorReadinessService` | Seen in source: up to 10 history reads, then one per run | None | Low, small | Low value: bounded at 10 |

Not examined with measurements in this pass: cold startup, PostgreSQL plans, browser rendering, and
WPF interaction (needs Windows).

## Reproduce

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*BacktestReplayBenchmarks*" "*RetainedEvidenceReplayBenchmarks*" "*RetainedMarketInputTagBenchmarks*" --inProcess --memory
```

BenchmarkDotNet does not report live heap. The table came from a small console harness that calls
`BacktestReplayBenchmarks` directly and reads `GC.GetTotalMemory(true)` while holding the result.
