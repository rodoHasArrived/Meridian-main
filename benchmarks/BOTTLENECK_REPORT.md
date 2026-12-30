# Bottleneck Analysis Report

**Date:** 2026-03-04 | **Updated:** 2026-12-30
**Scope:** Event pipeline hot paths — publish → canonicalize → deduplicate → WAL → storage;
backtest replay and ledger account reads; report pack line provenance and trial-balance proof binding (2026-12-07);
three-way fill pairing and report-amount contributing journals (2026-12-08);
strategy-run position accounting projection (2026-12-13); private-capital report-output linking (2026-12-13);
strategy-run reconciliation position checks and continuity (2026-12-14);
historical replay spool as UTF-8 bytes (2026-12-14);
posted-ledger position reconciliation and month-over-month attribution (2026-12-15);
book receipt evidence journal and expectation lookups (2026-12-15);
ledger summary benchmark fixture ids (2026-12-20);
Security Master universe and validation reads (2026-12-22);
backtest retained input history (2026-12-23);
fund unit register views and statements, and symbol profit-and-loss in the ledger export (2026-12-23);
ledger posting audit check (2026-12-24);
stored-data reads, dedup ledger memory and compaction (2026-12-24)

---

## CI Performance Budget Gate

Allocation budgets for the hot-path stages below are enforced in CI by the
`pipeline-budget` job of `.github/workflows/pipeline-benchmark.yml`. The job runs
`build/scripts/ci/benchmark-pipeline.py`, which runs `PipelineBudgetBenchmarks` with the fixed
profile in `build/config/testing/pipeline-benchmark-profile.json` and then calls
`build/scripts/validate_budget.py`. The validator reads `perf-budgets.json` (written by
`PerformanceBudgetRegistry.ExportJson()` during the run) and fails the job if any non-SIMD budget
is exceeded or unmeasured.

### Excluded from CI gate

`NewlineScanBenchmarks` carries benchmarks tagged `[BenchmarkCategory("SIMD")]` for the
AVX2 256-bit vector newline scan path. These are **excluded from the CI regression gate**: the
gate runs only `PipelineBudgetBenchmarks`, and `validate_budget.py` skips every budget registered
with `RequiresSimd: true`, because hosted Linux runners do not guarantee AVX2 support.  Run them locally on an AVX2-capable machine to evaluate the SIMD
path before promoting it to the production `MemoryMappedJsonlReader`.

### Budget values (source of truth: `PerformanceBudgetRegistry.cs`)

| Stage | Max alloc (bytes/event) | Max mean (ns/event) |
|-------|------------------------|---------------------|
| `DedupKey_CacheHit` | 0 | 200 |
| `DedupKey_CacheMiss` | 256 | 800 |
| `WalChecksum_Small` | 0 | 400 |
| `WalChecksum_Medium_1KB` | 0 | 600 |
| `WalChecksum_Large_4KB` | 1024 | 1200 |
| `NewlineScan_Portable` | 0 | 50 |
| `NewlineScan_Avx2` _(SIMD — CI excluded)_ | 0 | 20 |

---

---

## Durable Live Pipeline (2026-12-24)

**Scope:** queue → WAL → data files → dedup commit, as the live host composes it. The benchmarks above stop
at memory; `EndToEndPipelineBenchmarks` implies about 557,000 events/s where the host sustained 5,300.

| Finding | Cause | Fix |
|---|---|---|
| Ingest slowed as the day went on: 231 events/s for a symbol with a 150 MB day file | The default profile forced gzip, and a compressed append replaces the whole file | Files are written plain while their period is open and gzipped after it closes. `"Compress": false` now wins over the profile |
| 15,719 data-file flushes for 50,000 events | Every batch flushed each file it touched, although its WAL records were already on disk | Batches share a checkpoint each second or 20,000 events: data, identities, then WAL commit. Recovery asks the sink which replayed events it already holds |
| Each paper fill replayed the whole session | The book was rebuilt from every fill to add one | A fill that sorts last is applied to a copy one fill behind. Others, and fills 256, 512, 1,024 and so on, still replay everything |
| Order admission read the whole execution journal | Linear scans under the journal gate | Indexed by scope, account and order |

| Measurement | Before | After |
|---|---:|---:|
| Default configuration, 50 symbols | 5,250–5,480/s | 34,400–36,000/s |
| One symbol, 150 MB day file | 231–234/s | 13,600/s |
| Publish to on-disk log at 3,000/s, p99 | 242.7 ms | 0.94 ms |
| 50,000/s burst of 150,000 events, dropped | 52% | 0% |
| Paper fill 501–600 of a session, p50 | 35.1 ms | 4.6 ms |

`DurablePipelineProbe` (`--durable-pipeline`) runs in the `Pipeline Budget Benchmark` workflow and fails on
more than 0.02 data-file flushes per event, on a 150 MB day file running at under half the speed of an
empty one, or below 2,000 events/s. Method, crash check and limits:
[results/durable-pipeline-2026-12-24](results/durable-pipeline-2026-12-24/README.md).

**Still open, not changed here.**
- A composite sink, for example with Parquet enabled, still flushes every batch: Parquet cannot yet say
  which events it holds after a crash.
- Paper fill, acknowledgement and settlement logs are still copied on every append, because they refuse a
  damaged line and an in-place append can leave one after a crash.
- An accepted order still makes about six journal and audit flushes, one inside the pre-trade gate.
- Stored-data queries still find files by listing directories and parse each file from its start.

---

## Stored-Data Reads and the Dedup Ledger (2026-12-24)

| Finding | Cause | Fix |
|---|---|---|
| A chart of one busy day took 4.6 s and allocated 1.7 GB | Every request parsed whole day files into strings and JSON documents, including quote and depth files | Trades are read as bytes into minutes. Files named as another event type are skipped. Minutes of closed days are kept in memory |
| The data-quality dashboard read the whole archive again every five minutes, or without pause once a scan took longer | Every file was scored on every refresh, and the result expired five minutes after the scan *started* | Scores are kept while a file is unchanged, and the refresh runs behind the previous report |
| Compressed files scored 0.77 where the same data scored 0.97 plain | They were read as text | They are decompressed first |
| A dedup commit paused 1.8 s at 2 million entries | Compaction rewrote every entry under the commit lock | It runs beside commits and holds the lock only for the last lines and the rename |
| 269 bytes of memory per event for 24 hours | The readable key was the dictionary key | 128 bits of its hash are; the file keeps the key |

| Measurement | Before | After |
|---|---:|---:|
| Day of 1.6M trades (676 MB), first read | 4,556 ms, 1,741 MB | 1,719 ms, under 1 MB |
| Day of 400,000 trades, first read | 1,299 ms, 432 MB | 524 ms, under 1 MB |
| 20 gzip days × 100,000 trades, first read | 4,954 ms, 2,107 MB | 2,249 ms, 8 MB |
| Any closed day again | as above | 1–2 ms |
| Quality report, 200 gzip files: first / unchanged | 5,301 / 5,301 ms | 1,796 / 1 ms |
| Dedup ledger, bytes per entry | 269 | 77 |
| Worst dedup commit at 2M entries | 1,816 ms | 210–357 ms, the same with compaction off |

The commit pause that remains is the in-memory table growing. Live ingest speed is unchanged within
noise. Method, kill test and limits:
[results/stored-data-reads-2026-12-24](results/stored-data-reads-2026-12-24/README.md).

**Still open, not changed here.** The first chart of a long range after a start still parses every day in
it, because minutes are not kept on disk. A composite sink with Parquet still flushes every batch.

---

## Backtest Replay and Ledger Account Reads (2026-12-07)

`RetainedEvidenceReplayBenchmarks.Replay` replays daily bars for 10 symbols with a strategy that trades
every bar and never goes flat. Before this pass, 4× the days cost about 10× the time and 9× the
allocation. A thread-time trace (`dotnet-trace`, `dotnet-sampled-thread-time`) put about half of
replay time in `SimulatedPortfolio.PostFillLedgerEntries`.

| Finding | Cause | Fix | Benchmark |
|---|---|---|---|
| Per-fill cost grew with fills held | Every fill re-merged (`Concat().Distinct()`) the open position's retained market inputs, and every close re-froze and re-serialized the whole history into its journal tag | `MarketDataInputEvidenceHistory` freezes and serializes each input once and appends in place. The tag text is unchanged, byte for byte | `RetainedMarketInputTagBenchmarks` |
| `Ledger.GetEntries(account, from, to)` scanned the whole journal | No per-account line index | The per-account balance snapshots now hold their line, already in journal order, and the range is read from them by binary search | `LedgerAccountEntriesBenchmarks` |

Before and after on one host (Intel Xeon 2.30 GHz, 4 cores, .NET 10.0.100, Release, BenchmarkDotNet
`launchCount: 1, warmupCount: 1, iterationCount: 5` for replay, default job otherwise). Local
evidence on a shared VM, so the error bars are wide; compare equivalent runs, not absolute values.

| Benchmark | Size | Before | After |
|---|---|---|---|
| `RetainedEvidenceReplayBenchmarks.Replay` | 250 days | 795 ms, 219 MB | 455 ms, 173 MB |
| `RetainedEvidenceReplayBenchmarks.Replay` | 1,000 days | 7,937 ms, 2,014 MB | 4,343 ms, 1,270 MB |
| `RetainedMarketInputTagBenchmarks` | 250 held fills | 7.7 ms, 8.05 MB | 0.68 ms, 3.36 MB |
| `RetainedMarketInputTagBenchmarks` | 1,000 held fills | 133 ms, 124 MB | 29 ms, 49 MB |
| `LedgerAccountEntriesBenchmarks` (50 accounts) | 5,000 journals | 10.17 ms, 5.81 MB | 16.9 µs, 32 KB |
| `LedgerAccountEntriesBenchmarks` (50 accounts) | 50,000 journals | 144.8 ms, 57.6 MB | 269 µs, 296 KB |

**Still open:** each closing journal of a long-held position carries the whole retained input
history as JSON, so stored tag text grows with the square of fills held. The 1,000-day replay
above retains about 250 million characters of it (over 3.5 GB working set). Reducing that needs a
change to the evidence contract, for example referencing a retained history instead of
repeating it, and is not a performance-only change. Per-day snapshots also copy every open and
closed lot, which is O(lots) per day.

---

## Report Pack Line Provenance and Trial-Balance Proof Binding (2026-12-07)

**Scope:** the "Still open" item above, the line provenance of `LedgerReportPackBuilder.Build`,
and `TrialBalanceAmountProvenanceService.BindAsync`, which runs on every
`GET` of the ledger period trial balance (`UiApiRoutes.LedgerPeriodTrialBalance`) when an
authorized scope is supplied.

A `dotnet-trace` thread-time sample of `Build` over 30,000 trades in a nested chart put 48% of
the time in line provenance: 28% building rows and 20% writing `line-provenance.csv`. General-ledger
line selection also ran twice.

| Finding | Cause | Fix |
|---|---|---|
| Ancestor rows and repeated tables redo the same work | Each row re-read, filtered and sorted every descendant account's lines. The trial balance and balance sheet repeat most rows, and each row compared every posted account through an interpolated `"{path}:"` string | Each account's scoped lines are read and sorted once. Each distinct (account type, path, income restriction) row is built once and shared. Path matching allocates nothing |
| One link string per line per row | Each row formatted a `ledger-entry:` link for every line, then de-duplicated the request links again with a case-insensitive set | The request links are de-duplicated once. Each line's link is formatted once. A line link is dropped only if the request already supplied it, as before |
| Joined strings for every CSV cell | `string.Join` built each identifier and link list as one string before `EscapeCsv` | Identifier lists are written straight into the builder: a `D`-form GUID list never needs escaping. Link lists are written straight in when escaping would leave them unchanged, and are escaped as before otherwise |
| General-ledger lines selected twice | Provenance and the detail artifact each called `SelectGeneralLedgerLines` | It is selected once and passed to both |
| Trial-balance binding was 2·R² serialize-and-hash calls | Each summary row compared its `RowIdentity` against every projected row, computing JSON plus SHA-256 on both sides of every pair | `BindRows` hashes each row once and looks rows up by identity. `GetPacketAsync` also checks a row's journals and lines against sets instead of lists |

**Financial equivalence.**
- Line identifiers are unique within a ledger, because `ValidateJournalEntry` rejects a repeat.
  So lines gathered from different accounts never duplicate, and ordering by timestamp then line
  id is total.
- A scratch harness built packs over a deterministic 6,000-trade book under eight scenarios: plain;
  a mid-period start; duplicate and case-variant request links, including one equal to a line's
  `ledger-entry:` link; a formula-leading link; a comma-bearing link; a financial-account scope; a
  line-dimension scope; and a mid-book as-of. It hashed every artifact, the signature and the
  serialized `LineProvenance`. All eight fingerprints were byte-identical before and after.
- `LedgerReportPackLineProvenanceTests` pins every row to a support set computed independently
  from the public ledger API, and pins the CSV escaping cases.
- `TrialBalanceRowBindingTests` holds `BindRows` to the replaced pairwise rule on unique,
  ambiguous, total-mismatched, empty and absent rows.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*LedgerReportPackProvenance*" "*LedgerAccountReadBenchmarks.BuildReportPack*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

**Benchmark setup.** `LedgerReportPackProvenanceBenchmarks` (new) uses a seed-42 book with
deterministic ids: 30,000 trades in two financial accounts, half of them sells with realized
gains, each with a commission journal. The chart is nested (`Assets:Securities:SYMnnnn`,
`Revenue:Trading:Realized:SYMnnnn`), and the request carries evidence links.

**Host.** 4-vCPU Xeon 2.3 GHz Linux container, .NET 10.0.100, Release, BenchmarkDotNet in-process
toolchain, 2 warmup and 10 iterations. The before and after runs were made back to back on the
same host, swapping only `LedgerReportPackBuilder.cs`.

| Benchmark | Size | Before | After | Change |
|---|---|---|---|---|
| `LedgerReportPackProvenanceBenchmarks` | 30,000 trades, 100 symbols | 1,787 ms ± 207, 1.19 GB | 918 ms ± 76, 722 MB | −49% time, −39% alloc |
| `LedgerReportPackProvenanceBenchmarks` | 30,000 trades, 2,000 symbols | 3,238 ms ± 486, 2.50 GB | 1,265 ms ± 190, 765 MB | −61% time, −69% alloc |
| `LedgerAccountReadBenchmarks.BuildReportPack` (flat) | 10,000 | 202 ms ± 23, 210 MB | 126 ms ± 5, 153 MB | −38% time, −27% alloc |
| `LedgerAccountReadBenchmarks.BuildReportPack` (flat) | 50,000 | 1,208 ms ± 95, 1.03 GB | 1,101 ms ± 219, 756 MB | within noise, −27% alloc |

**Trial-balance binding.** `BindRows` is internal, so it was measured with a scratch harness
calling it by reflection against the pairwise code it replaced. The input was R synthetic rows,
each projected row matching one summary row. Results were checked equal before timing. Medians
are over 7 runs (one run for pairwise at R = 4,000).

| Rows (R) | Pairwise (before) | Grouped (after) |
|---|---|---|
| 250 | 187 ms, 116 MB | 1.1 ms, 0.7 MB |
| 1,000 | 2,329 ms, 1.85 GB | 2.6 ms, 2.7 MB |
| 4,000 | 41.4 s, 29.6 GB | 11.2 ms, 10.7 MB |

These are development-container numbers with 5–20% run-to-run spread. The binding figures
exclude the endpoint's journal query and population hash, which are unchanged. Cost: the
per-build caches hold one array of line references per account and one link string per line,
all released when `Build` returns.

**Still open, not changed here.**
- `line-provenance.csv` still lists every supporting line under every ancestor row, so its size
  grows with lines × chart depth × three tables. Its content is a retained, signed artifact, so
  shrinking it is an evidence-contract change.
- Statement building (`BuildForPeriod`, about 15%) and the general-ledger detail artifact (about
  10%) are now the next largest parts of `Build`.
- The report amount evidence packet (`ReportLedgerAmountProvenanceService`) still replays the
  reporting snapshot on every request. Its per-line journal scan was addressed 2026-12-08; see
  "Three-Way Fill Pairing and Report-Amount Contributing Journals" below.
- Backtest corporate actions rescan every instruction four times per simulated day.

---

## Three-Way Fill Pairing and Report-Amount Contributing Journals (2026-12-08)

**Scope:** two "Still open" items above. `ThreeWayFillMatcher.Match` runs inside every three-way
reconciliation (`ThreeWayReconciliationComparer.Compare`) once both sources carry fill coverage.
`ReportLedgerAmountProvenanceService.GetPacketAsync` runs on every evidence request for a
generated report amount.

| Finding | Cause | Fix |
|---|---|---|
| Fill pairing grew with the square of fills: 10× the fills cost 124× the time | Each of the three pairing stages tested every remaining broker fill for every ledger fill through LINQ `Where`/`OrderBy`, then removed paired fills with `List.Remove` | Broker fills are indexed once per stage by the identity that stage pairs on: activity id; client order id; symbol, side and quantity (ordered by execution time, so only fills inside the window are read). Paired fills are flagged by position |
| A report amount's evidence packet scanned every retained journal for every contributing line | `population.Journals.Where(record => record.Entry.Lines.Any(...))` per line id, plus `List.Contains` on the journal ids | One pass over the population records, for each requested line id, the first journal holding it and how many journals do. Journal ids are checked against a set |

**Financial equivalence.**
- Pairing rules are unchanged. Each stage still processes ledger fills in snapshot order, and
  within a candidate group the earliest broker fill in snapshot order wins every tie on quantity
  rank or time distance, as the stable `OrderBy` did. Symbol and side still compare
  ordinal-ignore-case. Quantities still compare by decimal value, so `10` and `10.0` share a
  group. Unpaired fills are reported in snapshot order, as before.
- `ThreeWayFillMatcherEquivalenceTests` keeps the pairwise matcher verbatim as an oracle and
  requires identical checks, in order, over 3,000 randomized populations. Their small
  vocabularies force repeated ids, case-variant symbols and sides, scale-variant quantities, equal
  distances on both sides of a fill, value-equal duplicate fills and negative windows. A
  2,000-fill session population is also checked. Flipping one tie-break makes the randomized test
  fail (seed 385).
- `ReportLedgerAmountContributingJournalIndexTests` holds the index to the per-line scan for
  missing, repeated and multiply-claimed line ids. "Missing or ambiguous" still means anything
  other than exactly one retained journal.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*ThreeWayFillMatching*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

**Benchmark setup.** `ThreeWayFillMatchingBenchmarks` (new) uses seed 42 to build one account's
session: 200 symbols over 6.5 hours, 40% of fills carrying the broker activity id, 30% pairing by
client order id, 30% streamed without ids, about 1% unmatched on each side, and broker activity
shuffled. Tolerances are 0.01 for price and fee, with a five-minute window.

**Host.** 4-vCPU Intel Xeon 2.10 GHz Linux container (Ubuntu 24.04), .NET 10.0.0, Release,
BenchmarkDotNet 0.15.8 in-process toolchain, 2 warmup and 10 iterations, warm. The before and
after runs used the same host and swapped only `ThreeWayFillMatcher.cs`.

| Benchmark | Fills per side | Before | After | Change |
|---|---|---|---|---|
| `ThreeWayFillMatchingBenchmarks.Match` | 1,000 | 4.51 ms ± 0.13, 917 KB | 0.42 ms ± 0.01, 892 KB | −91% time |
| `ThreeWayFillMatchingBenchmarks.Match` | 10,000 | 561 ms ± 10, 9.31 MB | 10.1 ms ± 0.2, 8.85 MB | −98% time (56×) |

**Contributing-journal lookup.** `IndexContributingJournals` is internal, so it was measured with
a scratch harness that called it by reflection, against the per-line scan it replaced. Each
retained population held two-line journals. Line ids were drawn with seed 42. Medians are over
3 runs before and 15 runs after. This covers only the lookup. Each contributing line still
builds its own posted-amount proof, which is unchanged and was not measured here.

| Journals | Contributing lines | Before | After |
|---|---|---|---|
| 5,000 | 904 | 128 ms, 138 MB | 0.59 ms, 0.2 MB |
| 50,000 | 992 | 1,609 ms, 1.48 GB | 3.5 ms, 1.6 MB |
| 50,000 | 9,074 | 15,050 ms, 13.5 GB | 5.6 ms, 2.2 MB |

These are development-container numbers. Compare the ratios, not the absolute times. Cost: one
flag per fill and one index per pairing stage, plus one dictionary over the requested line ids,
all released when the call returns.

**Still open, not changed here.**
- The report amount evidence packet still decodes and re-validates the retained population on
  every request.
- Backtest corporate actions still rescan every instruction four times per simulated day. The
  instruction count is usually small, so this has not been measured as a bottleneck.

---

## Private-Capital Report-Output Linking (2026-12-13)

**Scope:** `PrivateCapitalActivityProjectionBuilder.Build`, which runs on every manual-journal
workbench request and every private-capital activity request
(`ManualJournalEntryWorkbenchService.GetWorkbenchAsync` and `GetPrivateCapitalActivityAsync`),
over the fund's posted fund events and up to 200 report-pack workflow records.

| Finding | Cause | Fix |
|---|---|---|
| The build grew with the square of posted events: 4× the events cost 15× the time and allocation | To link each posted fund event to the report packs that cite it, every event was tested against every provenance line of every pack. Each test formatted the event's ledger and journal GUIDs in `D` and `N` form again and URI-escaped its id again, then ran substring searches. The published-output count repeated the whole test, and each linked pair filtered the pack's lines a third time | `PrivateCapitalReportPackEventIndex` scans each line and evidence pointer once per build. An Aho–Corasick automaton finds the event ids and escaped ids it contains, and GUID-shaped windows are looked up directly. Each candidate is then confirmed with the original containment rule, using strings formatted once per event. The report outputs and the published count share the result |

**Financial equivalence.**
- The citation rule is unchanged: a line or evidence pointer cites an event when it contains the
  event id, its escaped id, or a ledger or journal GUID in `D` or `N` form, ignoring case, either
  as written (trimmed) or URI-unescaped; a declaration id still counts only for fund-level packs
  or packs scoped to the event's capital account. Candidates are only a superset; the confirmation
  step is that rule, so no extra links appear.
- The automaton compares characters after a fold that is coarser than ordinal ignore-case
  equality, so it cannot miss a candidate. `Fold_GivesEveryOrdinalIgnoreCaseEqualPairTheSameValue`
  checks that for every ASCII character against every UTF-16 code unit on the running runtime.
- `PrivateCapitalReportPackEventIndexTests` keeps the pairwise rule verbatim as an oracle and
  requires the same cited events and the same citing lines, in pack order, over 1,500 randomized
  populations. They mix case-variant and substring-overlapping ids, URI-escaped and double-escaped
  pointers, malformed escapes, `D`, `N`, braced and upper-case GUIDs, empty and repeated
  declaration ids, and fund-level and account-scoped packs. Removing the unescaped scan, or the
  case fold, makes the tests fail.
- A scratch harness serialized the whole `Build` output, without the projection timestamp, over
  3,000 such scenarios (43,604 report outputs, 22,222 linked to a pack). The SHA-256 of all
  outputs was identical before and after.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*PrivateCapitalReportOutput*" --memory --inProcess --warmupCount 2 --iterationCount 10
```

**Benchmark setup.** `PrivateCapitalReportOutputBenchmarks` (new) uses seed 42: posted capital
calls and distributions for 64 investors spread over 40 quarterly report packs, one per period, a
quarter of them published. Each pack's provenance lists both ledger lines of every fund event in
its period under three statement rows, so 1,000 events give 6,000 provenance lines.

**Host.** 4-vCPU Intel Xeon 2.30 GHz Linux container, .NET 10.0.100, Release, BenchmarkDotNet
in-process toolchain, 2 warmup and 10 iterations, warm. Before and after ran on the same host
and swapped only the two `PrivateCapital` source files.

| Posted events | Before | After | Change |
|---|---|---|---|
| 250 | 516 ms ± 20, 1.44 GB | 21.3 ms (median 15.6 ms), 13.6 MB | −96% time, −99% allocation |
| 1,000 | 7,828 ms ± 310, 22.04 GB | 86.7 ms ± 1.8, 50.1 MB | −99% time (90×), −99.8% allocation |

Development-container numbers; compare the ratios. A first baseline run (1 warmup, 5 iterations)
gave 509 ms and 7,552 ms, within the spread above. Cost: per build, one automaton over the
events' ids (about four keys per event), one dictionary of their GUIDs, and the citing lines per
linked event, all released when `Build` returns.

**Still open, not changed here.**
- The remaining time is the rest of `Build` (subledgers, fund-event records and the output DTOs),
  which grows with the number of linked outputs. It has not been profiled.
- `GetWorkbenchAsync` and `GetPrivateCapitalActivityAsync` rebuild the projection on every request;
  nothing is cached across requests.

---

## Strategy-Run Position Accounting Projection (2026-12-13)

**Scope:** `StrategyPositionAccountingProjector.Project`, called by
`LedgerReadService.BuildSummaryAsync` on every strategy-run ledger summary. That summary feeds
strategy-run ledger and portfolio reads, Security Master downstream impact and reconciliation
runs.

| Finding | Cause | Fix |
|---|---|---|
| Cost grew with position accounts × journals: 4× the positions cost 15× the time | For each Securities or short-payable account, `journals.Where(j => j.Lines.Any(l => l.Account == account))` read every line of every journal, and `receipts.Where(...)` read every receipt | One pass groups journals by each account their lines touch, in journal order and once per journal. Receipts are grouped by account id, case-insensitively, with receipts that have no account id kept apart. The per-account side and symbol filters are unchanged |

| Positions × journals | Before | After |
|---|---|---|
| 100 × 2,000 | 17.90 ms, 12.3 MB | 6.93 ms, 6.4 MB |
| 500 × 10,000 | 498.6 ms, 187.6 MB | 42.0 ms, 35.7 MB |
| 2,000 × 40,000 | 7,707 ms, 2,582 MB | 275.0 ms, 143.9 MB |

Same host and settings as above (in-process toolchain, `warmupCount 2, iterationCount 10`).
Evidence and method: [results/strategy-position-accounting-2026-12-13](results/strategy-position-accounting-2026-12-13/README.md).

**Financial equivalence.** The index uses `LedgerAccount` equality, the same equality as the
`==` it replaces, and a journal with several lines on one account is still listed once. Account-id
matching for receipts stays ordinal-ignore-case, and a receipt with no account id still matches
only an account with none. `StrategyPositionAccountingProjectorEquivalenceTests` keeps the
previous projector verbatim as an oracle and requires identical positions, quantities, basis,
failures and evidence references, in order, over seeded populations with long and short
positions, multi-line journals, valuation marks, unsupported evidence, case-variant account ids
and symbols, and receipts on either side, with related symbols, without an account id or without
versioned evidence. A mutation that made receipt matching case-sensitive and removed the
once-per-journal rule failed all nine cases.

**Still open, not changed here.** The projector still rebuilds a ledger from the journals it is
given, and `ReconciliationProjectionService.BuildPositionChecks` still rescans both position sets
for each key during a reconciliation run. That rescan was addressed 2026-12-14; see
"Strategy-Run Reconciliation Position Checks and Continuity" below.

---

## Strategy-Run Reconciliation Position Checks and Continuity (2026-12-14)

**Scope:** the "Still open" item above. Every strategy-run reconciliation
(`ReconciliationRunService.RunCoreAsync`) builds exact quantity and basis checks per position scope
and then saves the run with first-observation continuity over its retained history.

| Finding | Cause | Fix |
|---|---|---|
| Position checks grew with the square of the positions: 8,000 positions a side cost 10.8 s and 19.6 GB per run | For each distinct scope key, `BuildPositionChecks` scanned both populations and rebuilt every row's key string | Rows are grouped by key once, with the same case-insensitive equality, input order, first spelling and key order |
| Continuity grew with checks × unresolved observations | A break or match with no exact identity match scanned every unresolved observation for one with the same check key | Unresolved observations are indexed by check key; the exact-identity-first and single-compatible rules are unchanged |

| Benchmark | Positions | Before | After |
|---|---:|---:|---:|
| `BuildPositionChecks` | 500 | 42.8 ms, 77.6 MB | 0.79 ms, 0.87 MB |
| `BuildPositionChecks` | 2,000 | 826.5 ms, 1,230 MB | 5.05 ms, 3.5 MB |
| `BuildPositionChecks` | 8,000 | 10,753 ms, 19,646 MB | 25.8 ms, 13.7 MB |
| `SaveWithFirstObservationContinuity` (4 retained runs) | 500 | 12.7 ms, 14.7 MB | 11.0 ms, 14.1 MB |
| `SaveWithFirstObservationContinuity` (4 retained runs) | 2,000 | 104.2 ms, 58.6 MB | 65.9 ms, 56.3 MB |
| `SaveWithFirstObservationContinuity` (4 retained runs) | 8,000 | 542.8 ms, 234 MB | 223.3 ms, 225 MB |

Same host and settings as above (in-process toolchain, `warmupCount 2, iterationCount 10`). The
500-position save change is within the run-to-run spread. Evidence and method:
[results/reconciliation-run-projection-2026-12-14](results/reconciliation-run-projection-2026-12-14/README.md).

**Financial equivalence.** `ReconciliationRunProjectionEquivalenceTests` keeps both replaced
implementations verbatim as oracles and requires identical checks and identical normalized run
histories over seeded populations with duplicate, case-variant, whitespace-variant and unscoped
position scopes, closed rows, missing evidence and unit, currency, security and cutoff
disagreements, and over sequential saves with case-variant check ids, legacy unscoped breaks,
several bank entities and cases, every break status, tied creation times and repeated run ids.

**Still open, not changed here.** Each save re-normalizes and re-hashes the identity of every
break and match in the strategy run's whole retained history, and the file repository rewrites
every retained reconciliation run on each save. Both grow with history size. Bounding them
changes the retained-history contract and is not a performance-only change.

---

## Posted-Ledger Position Reconciliation and Month-over-Month Attribution (2026-12-15)

**Scope:** two request-time reads that rescanned a whole population for every symbol.
`PostedLedgerAccountReconciliationSource.CompareAsync` backs provider-to-ledger reconciliation
(`ProviderLedgerReconciliationService`); `StrategyRunReadService.GetAttributionPeriodComparisonAsync`
backs the strategy-run month-over-month attribution.

| Finding | Cause | Fix |
|---|---|---|
| Reconciliation grew with symbols × journals × lines: 400 symbols over 10,000 journals took 3.1 s and 1.2 GB per request | For each symbol, every lot's origin was found by scanning every eligible journal, and coverage walked every line of every eligible journal looking for the symbol's accounts | One index per comparison: journals by id, keeping every record so a repeated id stays ambiguous, and journal positions by each account their lines touch. Each symbol visits only its own journals, in journal order. Account labels are computed once |
| Attribution grew with flat symbols × closed lots, three boundaries per request | Each flat symbol summed its realized result by scanning every closed lot of the run with a case-insensitive comparison | Closed lots are grouped by symbol once per request, case-insensitively, in the run's lot order |

| Benchmark | Size | Before | After |
|---|---|---:|---:|
| `PostedLedgerReconciliationBenchmarks.Compare` | 100 symbols, 2,500 journals | 105.2 ms, 79.8 MB | 10.3 ms, 6.3 MB |
| `PostedLedgerReconciliationBenchmarks.Compare` | 400 symbols, 10,000 journals | 3,053 ms, 1,215 MB | 46.7 ms, 25.4 MB |
| `AttributionPeriodComparisonBenchmarks.MonthOverMonth` | 250 symbols, ~5,000 closed lots | 16.1 ms, 529 KB | 5.4 ms, 559 KB |
| `AttributionPeriodComparisonBenchmarks.MonthOverMonth` | 1,000 symbols, ~20,000 closed lots | 305.4 ms, 2,072 KB | 21.8 ms, 2,175 KB |

Same host and settings as above (in-process toolchain, `warmupCount 2, iterationCount 10`). Each
benchmark's setup fails unless its workload exercises the full path (every position matched; a line
for every symbol). Evidence and method:
[results/posted-ledger-and-attribution-2026-12-15](results/posted-ledger-and-attribution-2026-12-15/README.md).

**Financial equivalence.** `LedgerAccount` has a custom `Equals` with a consistent `GetHashCode`, so
the account index finds exactly what `accounts.Contains` matched; journals without a line on the
symbol's accounts formed no component and could not fail, and the rest are visited in the same
order, so the first failure and its reason are unchanged. Closed lots keep the run's order within a
symbol, so each decimal sum is accumulated in the same order. `PostedLedgerAccountReconciliationSourceEquivalenceTests`
and `StrategyRunAttributionPeriodComparisonEquivalenceTests` keep both previous implementations
verbatim as oracles and require identical output over seeded populations covering shared origins,
shorts, SecurityId-keyed, re-keyed and valuation-marked positions, unsupported openings, repeated
journal ids, missing origins, foreign accounts and later activity; and case-variant lot symbols,
boundary-day closes, intraday-only symbols and lots across accounts.

**Still open, not changed here.**
- `BookReceiptEvidenceSource` checked over-allocation by scanning the whole ledger once per posting
  group, and `ProjectPostings` scanned it once per match group. Addressed later on 2026-12-15; see
  "Book Receipt Evidence Journal and Expectation Lookups" below.
- `MarginControlCenterReadService.BuildAccount` counts tax lots and activities per symbol by
  rescanning the account's populations, and `LedgerReadService.BuildLookupRequests` compares every
  trial-balance key with every accounting position, building a key string per pair.
- `SecurityMasterAccountingEventService.ReconcileActualActivity` scans the actual cash activity for
  each expected interest or paydown event during reconciliation runs.

---

## Book Receipt Evidence Journal and Expectation Lookups (2026-12-15)

**Scope:** the first "Still open" item above. `BookReceiptEvidenceSource.LoadAsync` backs the book
receipt queue: it reads every completed statement run of the book and the book's posted journals,
then links each retained match group to its journal cash.

| Finding | Cause | Fix |
|---|---|---|
| Linking grew with match groups × journals | Each match group found its journals with a whole-ledger scan | One journal index per load: record positions by journal id, every record kept, in ledger order |
| Over-allocation check grew with postings × journals and allocated a string per comparison | Each allocated (journal, currency) pair rescanned the ledger, formatting every journal id to compare | The same index, looked up by the exact `"D"` text of the id; any other text matches nothing, as before |
| Reversal set rebuilt per statement run | It depends only on the ledger and the daily cutoff | Computed once, on first use, so a repeated journal id still fails at the same point |
| Obligation choice scanned every expectation per receipt and per row | No grouping | Expectations grouped once by security and due date in expectation order; a row without a projected flow returns before scanning |

| Benchmark | Size | Before | After |
|---|---|---:|---:|
| `BookReceiptEvidenceBenchmarks.Load` | 20 daily runs, 500 receipts, 2,500 journals | 128.8 ms, 123.3 MB | 15.4 ms, 6.2 MB |
| `BookReceiptEvidenceBenchmarks.Load` | 60 daily runs, 1,500 receipts, 7,500 journals | 1,563 ms, 1,075 MB | 59.8 ms, 18.7 MB |

Same host type as above (Intel Xeon 2.80 GHz, 4 cores, in-process toolchain, `warmupCount 2,
iterationCount 10`). The benchmark setup fails unless every receipt and posting is established with
complete coverage. Evidence, the journal-index-only intermediate measurement and method:
[results/book-receipt-evidence-2026-12-15](results/book-receipt-evidence-2026-12-15/README.md).

**Financial equivalence.** `BookReceiptEvidenceSourceEquivalenceTests` keeps the previous
implementation verbatim (`LegacyBookReceiptEvidenceSource`) and requires the identical snapshot, in
strict order, over 60 seeded books. These cover split and multi-journal groups, cash mismatches,
missing and reused journals, ambiguous groups, malformed references, foreign-currency and
foreign-account cash lines, tag and governed reversals, explicit allocations and a repeated journal
id. Lookups return records in ledger order, so each decimal sum is accumulated in the same order.

**Still open, not changed here.** Each load still reads and re-validates every completed statement
run of the book with its completion evidence, and resolves each row's
security through one Security Master call. Both grow with retained history. Neither is cached across
requests.

---

## Strategy-Run Ledger Summary Identity Requests and Position Projection (2026-12-16)

**Scope:** the `LedgerReadService.BuildLookupRequests` item in the 2026-12-15 "Still open" list, and
the rest of `LedgerReadService.BuildSummaryAsync`, which backs the strategy-run ledger, portfolio,
reconciliation and Security Master workbench reads in both workstations.

| Finding | Cause | Fix |
|---|---|---|
| Identity requests grew with trial-balance lines × accounting positions and allocated a key string per pair | Each line composed a key for every position to find its own | Positions grouped once per summary by the same key and case-insensitive comparer, in position order |
| One Security Master read per trial-balance line with a security id | The ledger read did not use the batch contract the portfolio read already uses | Ids prepared through `IBatchSecurityReferenceLookup` in groups of 256; each request still validated on its own, misses take the same fallback |
| The position projector posted the whole journal to a fresh ledger on every summary | It needed account balances, and received only the journal | New `Project(IReadOnlyLedger, ...)` overload: a concrete `Ledger` (journals already validated by `Post`) is projected without re-posting; balances are summed in journal order as the replay did. Other ledgers and the journal overload still validate |

| Benchmark | Size | Before | After |
|---|---|---:|---:|
| `LedgerSummaryReadBenchmarks.Final` | 250 symbols × 2 accounts, 5,000 journals | 47.2 ms, 43.0 MB | 21.7 ms, 12.8 MB |
| `LedgerSummaryReadBenchmarks.Final` | 1,000 symbols × 2 accounts, 20,000 journals | 436.4 ms, 401.7 MB | 184.6 ms, 51.5 MB |
| `LedgerSummaryReadBenchmarks.AsOf` | 1,000 symbols × 2 accounts, cut at the midpoint | 384.9 ms, 390.3 MB | 163.6 ms, 61.1 MB |

Security Master reads per summary fell from 2,000 single-id reads to 8 batch reads at 2,000 lines
(counted by the benchmark lookup; database time not measured). Same host type as above (Intel Xeon
2.30 GHz, 4 cores, in-process toolchain, `warmupCount 2, iterationCount 10`). The benchmark setup
fails unless every trial-balance security resolves. Evidence, intermediate measurement and method:
[results/ledger-summary-read-2026-12-16](results/ledger-summary-read-2026-12-16/README.md).

**Financial equivalence.** `StrategyPositionAccountingProjectorEquivalenceTests` requires the
ledger overload to match the verbatim pre-index projector, including basis scale, also for ledgers
posted out of time order, and shows other `IReadOnlyLedger` implementations still fail on an
invalid journal. `LedgerReadServiceSecurityLookupEquivalenceTests` keeps the previous request build
verbatim and requires identical requests in order over ten seeded populations, plus identical
summaries from batch and single-read lookups.

**Still open, not changed here.**
- The `AsOf` summary still re-posts the cut journal into a historical ledger.
- `PortfolioReadService.BuildLookupRequests` filters every accounting position per symbol (string
  comparison without allocation; not measured).
- At 20,000 journals the summary still costs 8.5× the 5,000-journal time for 4× the work; the
  remainder was not attributed. Attributed on 2026-12-20 to the benchmark fixture; see "Ledger
  Summary Benchmark Fixture Ids" below.

---

## Backtest Positions View After Fills (2026-12-21)

**Scope:** `ctx.Positions` reads in `BacktestEngine.RunAsync` replay. At 40 symbols,
`BacktestReplayBenchmarks` cost 5.9× the 10-symbol time for 4× the bars. A thread-time trace put
about 37% of the engine thread in `SimulatedPortfolio.BuildAggregatePositions`, mostly full rebuilds
after fills.

| Finding | Cause | Fix |
|---|---|---|
| Every fill forced a full positions rebuild on the next read | `ProcessFill` bumped the state version, so the view rebuilt every symbol and copied every open-lot list | A fill that leaves its symbol open in its account re-marks only that symbol, as a price tick does. Key order is unchanged. Opening, closing, netting out across accounts and other mutations still rebuild |
| Lots copied twice per aggregate | `AggregatePositions` re-copied the single account's lot list that `BuildPosition` had just copied | The fresh single-account list is used as is |

Back-to-back BenchmarkDotNet pairs on one shared 4-core host, in-process, default job:

| Benchmark (40 × 250) | Before | After | Change |
|---|---|---|---|
| Reading positions each bar | 501–531 ms, 346.3 MB | 355–425 ms, 256.1 MB | −15% to −33% time, −26% alloc |
| Sizing to equity each bar | 646–662 ms, 476.2 MB | 583–587 ms, 305.0 MB | −10% to −11% time, −36% alloc |

At 10 symbols, allocation is 8–11% lower and the time change is within noise. Six
equivalence-harness digests were byte-identical between baseline and candidate at 10 × 250,
40 × 250 and 80 × 120 with both strategies: the position view seen on every bar, snapshots, fills,
cash flows, metrics and trial balance. `SimulatedPortfolioCacheTests` adds a structural-reuse
test and both multi-account netting edges. Evidence and method:
[results/backtest-fill-position-remark-2026-12-21](results/backtest-fill-position-remark-2026-12-21/README.md).

**Still open, not changed here.** `PostFillLedgerEntries` is now about half of the engine thread in
the equity-sizing profile. `LedgerCashFlowAttribution.WithClassifiedActivity` and `WithCategoryTags`
take about a quarter of it, copying and re-validating tags per fill. Each re-mark still copies the
positions dictionary, O(symbols) per bar.

---

## Ledger Summary Benchmark Fixture Ids (2026-12-20)

**Scope:** the unattributed growth item above. No product code changed.

| Finding | Cause | Fix |
|---|---|---|
| `LedgerSummaryReadBenchmarks` grew quadratically with symbols | The fixture's security ids were built from the symbol index. `Guid.GetHashCode` (XOR of four words) folded 1,000 of them into about 10 hash codes, so every dictionary keyed by a security `LedgerAccount` degraded to a scan | Ids are now a SHA-256 digest of the symbol, as production ids are random or digest-derived. `GlobalSetup` fails if fewer than 99% of the ids hash distinctly |

Isolated in one process, a dictionary pass over the fixture's 2,000 security accounts (1,000
symbols × 2) took 23.5 ms with the old ids against 1.6 ms with the new ones, and 89 ms against
3.4 ms at 4,000 accounts. On the same product code, `Final` at 1,000 symbols fell from 123.7 ms to
66–91 ms across three runs on a noisy shared host. Allocation was unchanged. The 2026-12-16
absolute times include this collision cost. Its before/after ratios compared like with like.

A follow-up change collapsed `IsValuation` to one pass per summary and per account, and halved the
hash lookups per line in the projector. It produced no reproducible time gain (allocation −3%), so
it was reverted. Evidence and method:
[results/ledger-summary-fixture-ids-2026-12-20](results/ledger-summary-fixture-ids-2026-12-20/README.md).

**Still open, not changed here.** `StrategyPositionAccountingProjector.Project` is still about half
of the summary, and `AsOf` still re-posts the cut journal.

---

## Security Master Universe and Validation Reads (2026-12-22)

**Scope:** `PostgresSecurityMasterStore.LoadAllAsync`, `LoadActiveAsync` and
`FindIdentifierCandidatesAsync`, and `SecurityValidationService.ValidateSecurityAsync`. The
validation gate runs that last method once per fill posted to the ledger, once per position and
trial-balance line of a reconciliation run, and once per report-pack symbol.

| Finding | Cause | Fix |
|---|---|---|
| Validating one security loaded every security | Only the duplicate-identifier rule reads other records, but the service loaded the universe to feed it | Read the record, then only the securities that hold one of its active duplicate-checked identifiers (`FindIdentifierCandidatesAsync`). The same rule then runs on that set |
| A universe load sent four queries per security | Each id was read on its own | Four queries per 500 ids, in one repeatable-read snapshot, sharing the reader `GetCurrentDetailsAsync` already used |
| Each alias read scanned every alias | No index on `security_aliases` leads with `security_id`; the schema policy report already flagged it | Migration 079 adds one |

| Benchmark | Securities | Before | After |
|---|---:|---:|---:|
| `SecurityMasterReadBenchmarks.ValidateOne` | 1,000 | 815 ms, 16.5 MB | 3.8 ms, 52 KB |
| `SecurityMasterReadBenchmarks.ValidateOne` | 5,000 | 5,951 ms, 82.5 MB | 2.7 ms, 47 KB |
| `SecurityMasterReadBenchmarks.LoadAll` | 1,000 | 1,011 ms, 15.8 MB | 58.7 ms, 5.6 MB |
| `SecurityMasterReadBenchmarks.LoadAll` | 5,000 | 7,844 ms, 79.1 MB | 135.6 ms, 25.8 MB |

Local PostgreSQL on the benchmark host, so there is no network latency in these figures. Method,
raw reports, the index measured on its own and limits:
[results/security-master-reads-2026-12-22](results/security-master-reads-2026-12-22/README.md).

**Equivalence.** `SecurityMasterUniverseReadPostgresTests` compares every batched record with its
single read, in order. It also compares single-security validation with validation against the whole
universe over separator and case variants, inactive holders, expired and future windows, provider
scopes, shared kinds and values that normalize to nothing (these fall back to the full load, because
the candidate lookup skips them). Expected duplicate counts are stated by hand as well.

**Behaviour notes.**
- The lookup compares the stored normalized columns, as identifier resolution and conflict detection
  do. The full load normalized them again in memory. They can differ only for a row backfilled by
  migration 016 and never rewritten, whose raw value has non-ASCII letters or non-space whitespace.
- Validating inside an open mutation of the same security now sees that mutation's own row.

**Still open, not changed here.** Opening the conflict queue still loads the universe and writes each
detected conflict separately while holding the ingest lock. `ValidateUniverseAsync` is still
quadratic, but nothing calls it.

---

## Executive Summary

Static analysis of all per-event code paths identified **12 high-priority bottlenecks** across 7 files.
The top 3 issues account for the majority of unnecessary allocations and contention:

1. **PersistentDedupLedger** — 5-6 heap allocations per event for SHA256 key computation
2. **WriteAheadLog** — 5-6 allocations per record (string interpolation + SHA256 + byte duplication)
3. **MarketDepthCollector** — `ToArray()` on bids/asks inside a write lock on every depth update

Combined, the pipeline allocates **~15-20 objects per event** in the dedup+WAL path alone,
plus JSON serialization strings in the storage sink. Under sustained load (10K events/sec),
this creates ~150-200K short-lived objects/sec of GC pressure.

**Fixes applied since initial report:**

| Fix | Status | Benchmark |
|-----|--------|-----------|
| WAL: `IncrementalHash` + `stackalloc` for checksum | ✅ Applied | `WalChecksumBenchmarks` |
| WAL: move payload serialization outside `_writeLock` | ✅ Applied | targeted WAL append runs |
| WAL: Cache `File.GetCreationTimeUtc` | ✅ Applied | — |
| `EventPipeline`: Cache `Enum.ToString()` via `GetEventTypeName` | ✅ Applied (partial — tracing path still uses direct `ToString()`) | — |
| `EventPipeline`: Sample `Reader.Count` every 64 events | ✅ Applied | — |
| `CompositeSink`: Replace sequential loop with `Task.WhenAll` | ✅ Applied | `CompositeSinkBenchmarks` |
| `JsonlStorageSink`: stream UTF-8 JSONL directly without transient per-event strings | ✅ Applied | `BatchSerializationBenchmarks.Sequential_DirectJsonlStream` |
| `PersistentDedupLedger`: single-allocation hashed key assembly + miss-line formatting outside lock | ✅ Applied | `DeduplicationKeyBenchmarks` |
| `TradeDataCollector`: collapse duplicate lock path | ✅ Applied | — |

Items marked **✅ Applied** have been addressed in the codebase. Where the detailed sections
below still describe those paths as open, treat this applied-fixes table as the current status.
The legacy `DedupKeyBenchmarks` simulation is historical only; use
`DeduplicationKeyBenchmarks` for the live `PersistentDedupLedger` path.

---

## Ledger Running Balance and Report Pack (2026-12-07)

**Scope:** `Ledger.GetRunningBalance`, behind the run-ledger running-balance endpoint, and the
end-to-end `LedgerReportPackBuilder.Build`, whose line provenance calls `GetEntries` once per
descendant account of every statement row. Builds on the `GetEntries` index above.

**Fix:** `GetRunningBalance` scanned every line of every journal. Each balance snapshot now also
holds its journal, so the running balance reads the account's own snapshots by binary search on
the range, netting one journal's lines into one point as before. `LedgerAccountLineIndexTests`
pins both reads to the old journal-scan output over randomized books.

```bash
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*LedgerAccountRead*" --memory
```

`LedgerAccountReadBenchmarks`: seed-42 book of N trade journals plus N commission journals over
100 securities (2·N two-line journals), every 50th back-dated a day. 4-vCPU Xeon 2.3 GHz Linux
container, .NET 10, Release, in-process toolchain, 2 warmup + 10 iterations, warm.

| Benchmark | N | `main` | With the `GetEntries` index | Plus the running-balance change |
|---|---|---|---|---|
| `GetRunningBalance`, one security | 10,000 | 1.17 ms, 639 KB | unchanged | 7.1 µs, 14 KB |
| `GetRunningBalance`, one security | 50,000 | 5.22 ms, 3.2 MB | unchanged | 31 µs, 60 KB |
| `LedgerReportPackBuilder.Build` | 10,000 | 472 ms, 343 MB | 192–198 ms, 216 MB | unchanged |
| `LedgerReportPackBuilder.Build` | 50,000 | 2,526 ms, 1.69 GB | 0.98–1.17 s, 1.06 GB | unchanged |

The report-pack gain comes entirely from the `GetEntries` index; it is listed here because this
is its first end-to-end measurement. Development-container numbers with 5–20% run-to-run spread;
compare ratios, not absolute times. Cost: one more reference (8 bytes) per balance snapshot.

**Still open:** the remaining report-pack time scales with its output. Per-row provenance builds an
evidence link for every supporting ledger entry, and the provenance artifact lists every entry id.
Statement building is the other part. Neither is changed here. The per-row work behind it was addressed later; see "Report Pack Line
Provenance and Trial-Balance Proof Binding" above.

---

## Bottleneck Rankings

### Severity: CRITICAL (per-event, high allocation or contention)

#### #1 — PersistentDedupLedger: SHA256 key computation (5-6 allocs/event)

**File:** `src/Meridian.Application/Pipeline/PersistentDedupLedger.cs`
**Lines:** 160-191

```csharp
// Line 162: string interpolation for prefix
var prefix = $"{evt.Source}:{evt.EffectiveSymbol}:{evt.Type}:";

// Line 165-169: string interpolation for identity + HashIdentity
prefix + HashIdentity($"{trade.Timestamp.Ticks}|{trade.Price}|{trade.Size}|...")
```

**Allocations per event:**
| # | Allocation | Source |
|---|-----------|--------|
| 1 | `prefix` string | `$"{evt.Source}:{evt.EffectiveSymbol}:{evt.Type}:"` |
| 2 | `identity` string | `$"{trade.Timestamp.Ticks}\|{trade.Price}\|..."` |
| 3 | `byte[]` | `Encoding.UTF8.GetBytes(input)` |
| 4 | `byte[]` (32 bytes) | `SHA256.HashData(bytes)` result |
| 5 | hex string | `Convert.ToHexString(bytes, 0, 16)` |
| 6 | final key string | `prefix + hashHex` concatenation |

**Fix:** Use `SHA256.TryHashData` with stack-allocated `Span<byte>`, `string.Create` for zero-copy key building, and cache keys per (source, symbol, type) prefix.

---

#### #2 — WriteAheadLog: record serialization + checksum (5-6 allocs/record)

**File:** `src/Meridian.Storage/Archival/WriteAheadLog.cs`
**Lines:** 400, 532-538

```csharp
// Line 400: WAL line construction
var line = $"{record.Sequence}|{record.Timestamp:O}|{record.RecordType}|{record.Checksum}|{record.Payload}";

// Lines 532-538: checksum computation
var data = $"{sequence}|{timestamp:O}|{recordType}|{payload}";
var bytes = Encoding.UTF8.GetBytes(data);     // duplicates entire payload
var hash = SHA256.HashData(bytes);
return Convert.ToHexString(hash).ToLowerInvariant();  // two string allocs
```

**Impact:** For a 1KB JSON payload, `ComputeChecksum` allocates ~1KB for the interpolated `data` string, ~1KB for the `bytes` array, 32 bytes for the hash, and two 64-char strings. Payload data is effectively tripled in memory.

**Fix:** Use `IncrementalHash` with `Span<byte>` to hash fields individually without concatenation. Cache `File.GetCreationTimeUtc` (line 386) instead of calling per-append. Make `WalRecord` a `readonly record struct`.

---

#### #3 — MarketDepthCollector: ToArray() under write lock on every update

**File:** `src/Meridian.Domain/Collectors/MarketDepthCollector.cs`
**Lines:** 235-338 (Apply), 355-356 (BuildSnapshot)

```csharp
// Inside write lock — lines 355-356
var bidsCopy = _bids.ToArray();   // allocates OrderBookLevel[50]
var asksCopy = _asks.ToArray();   // allocates OrderBookLevel[50]
```

**Impact:** Two array allocations per depth update, inside the write lock. With a 50-level book at 500 updates/sec, this is 1000 array allocations/sec holding the lock. The write lock blocks all concurrent readers during this time.

**Fix:** Copy only the raw data (price/size arrays) under the lock, build the `LOBSnapshot` record outside the lock. Consider `ArrayPool<OrderBookLevel>.Shared.Rent()`.

---

#### #4 — TradeDataCollector: double lock + string interpolation per trade

**File:** `src/Meridian.Domain/Collectors/TradeDataCollector.cs`
**Lines:** 122-123, 187, 196, 247

```csharp
// Line 247: allocates a new string per trade
var continuityKey = $"{symbol}|{streamId ?? "-"}|{venue ?? "-"}";

// Lines 187 + 196: two separate lock acquisitions on same _sync object
state.RegisterTrade(trade);           // lock(_sync) { ... }
var stats = state.BuildOrderFlowStats(...); // lock(_sync) { ... } (trims again!)
```

**Impact:** 3 allocations per trade (key string + 2 closure allocations from `GetOrAdd` lambdas). Two lock acquisitions per trade on the same object, with `TrimRollingWindows` running inside both.

**Fix:** Combine `RegisterTrade` + `BuildOrderFlowStats` into a single lock acquisition. Cache continuity keys per (symbol, streamId, venue). Use `TryGetValue` before `GetOrAdd`.

---

#### #5 — EventPipeline: `evt.Type.ToString()` per WAL-enabled event

**File:** `src/Meridian.Application/Pipeline/EventPipeline.cs`
**Line:** 524

```csharp
var walRecord = await _wal.AppendAsync(evt, evt.Type.ToString(), _cts.Token);
```

**Impact:** `Enum.ToString()` allocates a new string per call. For `MarketEventType` with ~10 values, these should be cached.

**Fix:** Static `string[]` lookup: `private static readonly string[] TypeNames = Enum.GetValues<MarketEventType>().Select(v => v.ToString()).ToArray();`

---

### Severity: HIGH (per-event, moderate allocation or contention)

#### #6 — JsonlStorageSink: string allocation per serialized event

**File:** `src/Meridian.Storage/Sinks/JsonlStorageSink.cs`
**Lines:** 191, 205-217

Every event is serialized to a `string` via `JsonSerializer.Serialize()`, then written. The string is immediately discarded. Writing directly to a `Utf8JsonWriter` backed by a pooled buffer would eliminate this.

Also: `ConcurrentDictionary.GetOrAdd` lambda closures (lines 177, 201) allocate a delegate on every call, even on cache hits.

---

#### #7 — WriteAheadLog: SemaphoreSlim serializes JSON + checksum + I/O

**File:** `src/Meridian.Storage/Archival/WriteAheadLog.cs`
**Lines:** 116-159

The critical section includes: JSON serialization → checksum computation → file write → rotation check. JSON serialization and SHA256 hashing are CPU-bound work that should happen outside the lock.

---

#### #8 — CanonicalizingPublisher: 4 Interlocked operations per event

**File:** `src/Meridian.Application/Canonicalization/CanonicalizingPublisher.cs`
**Lines:** 79-112

In dual-write mode, each event triggers up to 4 `Interlocked` operations (increment counters + add duration ticks). Each causes a full memory barrier and cache-line flush. Under high throughput, this creates cross-core cache-line bouncing.

---

#### #9 — MarketDepthCollector: ReindexFrom creates N records per insert/delete

**File:** `src/Meridian.Domain/Collectors/MarketDepthCollector.cs`
**Lines:** 341-344

```csharp
for (int i = startIndex; i < levels.Count; i++)
    levels[i] = levels[i] with { Side = side, Level = i };
```

An Insert at position 0 in a 50-level book creates 49 new `OrderBookLevel` records via `with` expressions.

---

### Severity: MEDIUM (conditional or lower frequency)

#### #10 — PersistentDedupLedger: EvictExpired iterates 500K entries on hot path

**File:** `src/Meridian.Application/Pipeline/PersistentDedupLedger.cs`
**Lines:** 198-215

When cache exceeds 500K entries, eviction scans the entire dictionary on the calling thread. Should be moved to a background timer.

---

#### #11 — EventPipeline: Reader.Count called on every publish

**File:** `src/Meridian.Application/Pipeline/EventPipeline.cs`
**Lines:** 335-342

`_channel.Reader.Count` is not free on `BoundedChannel` — it inspects internal state. Called unconditionally on every successful publish for peak tracking and utilization calculation. Should be sampled (e.g., every 100th event).

---

#### #12 — WriteAheadLog: File.GetCreationTimeUtc syscall per append

**File:** `src/Meridian.Storage/Archival/WriteAheadLog.cs`
**Lines:** 386-391

Filesystem metadata syscall on every WAL append to check rotation. Should cache the creation time when the file is opened.

---

## Allocation Budget (estimated per event, full pipeline)

| Stage | Per-Event Allocations | Dominant Source |
|-------|----------------------|-----------------|
| Publish (TryPublish) | 0 | Lock-free channel write |
| Canonicalization | 1 | `with` expression record copy |
| Dedup check (cache hit) | 5-6 | SHA256 key computation (even on hit!) |
| Dedup check (cache miss) | +2 | JSONL string + SemaphoreSlim |
| WAL append | 5-6 | Checksum + string interpolation |
| Event serialization | 1-2 | JSON string + batch array |
| **Total (WAL+dedup enabled)** | **~13-17** | |
| **Total (WAL+dedup disabled)** | **~3-4** | |

---

## How to Run the Benchmarks

```bash
# Full benchmark suite (takes ~30-60 min; now includes Phase 6 + 7)
./benchmarks/run-bottleneck-benchmarks.sh

# Quick mode (~10 min, less precise)
./benchmarks/run-bottleneck-benchmarks.sh --quick

# Specific benchmark class
./benchmarks/run-bottleneck-benchmarks.sh --filter EndToEnd
./benchmarks/run-bottleneck-benchmarks.sh --filter TradeCollector
./benchmarks/run-bottleneck-benchmarks.sh --filter BatchSerialization
./benchmarks/run-bottleneck-benchmarks.sh --filter CanonicalizingPublisher
./benchmarks/run-bottleneck-benchmarks.sh --filter CompositeSink

# Via Makefile (runs all)
make benchmark

# Direct BenchmarkDotNet (most control)
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- \
    --filter "*EndToEnd*" --memory --join
```

### Interpreting Results

1. **EndToEndPipelineBenchmarks** — Compare Stage1 vs Stage1_2 vs Stage1_2_3 vs Stage1_2_3_4.
   The delta between each stage shows the cost of that layer. If Stage1_2_3 is 5x slower than
   Stage1_2, serialization is the bottleneck.

2. **BatchSerializationBenchmarks** — If `Parallel_SourceGenerated` is faster than
   `Sequential_SourceGenerated` at `BatchSize=5000`, the current 5000-event threshold in
   `JsonlBatchOptions.ParallelSerializationThreshold` is validated. If parallel is slower
   at that size, raise the threshold.

3. **TradeCollectorBenchmarks** — If `SingleSymbol` is significantly slower than `MultiSymbol`,
   per-symbol lock contention is confirmed. The fix is to combine `RegisterTrade` +
   `BuildOrderFlowStats` into one lock acquisition.

4. **EventBufferBenchmarks** — `DrainAll` should be near-zero (pointer swap). `DrainBySymbol`
   shows O(n) linear scan cost. `Drain_Partial_Half` shows O(remaining) shift cost.

5. **DedupKeyBenchmarks** — Shows the SHA256 overhead. If `ComputeTradeKey` takes >500ns,
   the hashing is a significant fraction of per-event cost.

---

## Threading & I/O Bottlenecks

### CRITICAL: Synchronous fsync inside async WAL path

**File:** `src/Meridian.Storage/Archival/WriteAheadLog.cs:229`

```csharp
_currentWalFile.Flush(flushToDisk: true);  // synchronous fsync!
```

`FileStream.Flush(flushToDisk: true)` invokes the kernel's `fsync()` which blocks the thread
for milliseconds to hundreds of milliseconds. Called while holding `_writeLock`, so all
concurrent WAL writers are blocked. In `EveryWrite` sync mode, this fires on every event.

**Status (2026-12-24): withdrawn.** `FlushAsync` does not force data to disk, so it is not a
substitute in `EveryWrite` mode, whose callers acknowledge orders and postings on the strength of the
flush. The live pipeline uses `BatchedSync`, which opens the segment write-through and therefore needs no
fsync. Dropping write-through from `EveryWrite` segments, which also fsync, was tried and reverted: it
made no measurable difference (0.133 ms against 0.152 ms per append at p50).

---

### HIGH: WriterState.GetOrAdd can leak file handles

**File:** `src/Meridian.Storage/Sinks/JsonlStorageSink.cs:190`

```csharp
var writer = _writers.GetOrAdd(path, p => WriterState.Create(p, _options.Compress));
```

`ConcurrentDictionary.GetOrAdd` can invoke the factory multiple times concurrently for the
same key. `WriterState.Create` opens a `FileStream` — the losing instance is never disposed,
leaking the file handle.

**Fix:** Use `_writers.TryGetValue` first, then `GetOrAdd` with `Lazy<WriterState>` or lock.

---

### ~~HIGH: CompositeSink sequential fan-out doubles latency~~ ✅ Fixed

**File:** `src/Meridian.Storage/Sinks/CompositeSink.cs`

The sequential fan-out loop has been replaced with `Task.WhenAll` so that total latency equals
`max(sink latencies)` rather than the sum. The single-sink fast path bypasses `Task.WhenAll`
entirely to avoid its allocation overhead.

**Benchmark:** `CompositeSinkBenchmarks` — measures 1/2/4-sink overhead and validates that two
sinks with a 500 µs delay run in ~500 µs wall-clock rather than ~1000 µs.

---

### MEDIUM: Dual flush timers cause periodic latency spikes (resolved)

`JsonlStorageSink._flushTimer` (5s) and `EventPipeline.PeriodicFlushAsync` (5s) fire
concurrently and contend on the same semaphore hierarchy. When both trigger simultaneously,
the pipeline consumer stalls waiting for lock acquisition.

**Fix:** Coordinate flush timers or offset their intervals.
**Status:** Applied — `JsonlStorageSink` now offsets its first periodic flush fire to avoid
contending with `EventPipeline`'s default cadence.

---

### MEDIUM: Double flush in WriteBatchAsync (resolved)

**File:** `src/Meridian.Storage/Sinks/JsonlStorageSink.cs:414-415`

```csharp
await _writer.FlushAsync();        // pushes to FileStream buffer
await _stream.FlushAsync(ct);      // extra syscall, no durability benefit
```

The `StreamWriter.FlushAsync()` already pushes data to the underlying stream. The second
flush adds an unnecessary kernel syscall.
**Status:** Applied — the current sink write path no longer performs the redundant extra stream
flush shown in the historical snippet above.

---

## Recommended Fix Priority

| Priority | Fix | Est. Effort | Impact | Status |
|----------|-----|-------------|--------|--------|
| P0 | Cache dedup key prefix; use `Span<byte>` SHA256 | Medium | -5 allocs/event | ✅ Applied for events without a provider `Origin`; Alpaca and Polygon trades and quotes still build a string |
| P0 | WAL: `IncrementalHash` + cache file creation time | Medium | -5 allocs/event + remove syscall | ✅ Applied |
| P0 | WAL: Replace sync `fsync` with async flush | Low | – | Withdrawn 2026-12-24: `FlushAsync` does not reach the disk |
| P0 | Fix `GetOrAdd` file handle leak in JsonlStorageSink | Low | Prevents resource leak | ✅ Applied |
| P1 | Combine TradeDataCollector lock acquisitions | Low | -1 lock/trade | ✅ Applied |
| P1 | Move depth snapshot ToArray outside write lock | Low | Reduces lock hold time ~50% | ✅ Applied |
| P1 | Cache `Enum.ToString()` for MarketEventType | Trivial | -1 alloc/event | ✅ Applied (partial) |
| P1 | Parallelize CompositeSink fan-out | Low | -50% append latency | ✅ Applied |
| P2 | Use `TryGetValue` before `GetOrAdd` in hot paths | Low | -2-3 closure allocs/event | 🔴 Open |
| P2 | Serialize JSON to pooled buffer, not string | Medium | -1 alloc/event | ✅ Applied in `JsonlStorageSink`; the WAL still serializes to a string |
| P2 | Sample Reader.Count instead of per-publish | Trivial | Reduces per-publish overhead | ✅ Applied |
| P2 | Remove redundant stream flush in WriteBatchAsync | Trivial | -1 syscall/batch | ✅ Applied |
| P2 | Offset dual flush timer intervals | Trivial | Eliminates periodic stalls | ✅ Applied |
| P3 | Move dedup EvictExpired to background timer | Low | Prevents latency spikes | ✅ Applied |
| P3 | Batch CanonicalizingPublisher Interlocked counters | Low | Reduces cache-line bouncing | 🔴 Open |

---

## Backtest Replay Hot Path (2026-12-07)

**Scope:** `BacktestEngine.RunAsync` daily-bar replay with ledger posting and day-end ledger
integrity checks. Benchmark: `BacktestReplayBenchmarks` (synthetic seed-42 random walk, one bar
per symbol per calendar day; the strategy reads `ctx.Positions` on every bar and trades every few bars).

```bash
dotnet run --project benchmarks/Meridian.Benchmarks -c Release -- --filter "*BacktestReplay*" --memory
```

### Findings (sampled-thread-time profile, 40 symbols × 500 days, 20,000 bars, ~8,000 fills)

| Share of replay time | Path | Cause |
|---|---|---|
| ~44% | `SimulatedPortfolio.BuildAggregatePositions` via `ctx.Positions` | Every price tick bumped the portfolio state version, so the next `ctx.Positions` read rebuilt every position and copied every open-lot list. Per-bar cost grew with the size of the book. |
| ~15% | `LedgerCashFlowAttribution.WithClassifiedActivity` per fill | Built and validated an intermediate group-only journal, then built and validated the classified one. |
| ~7% | JSONL replay read | Not changed. |
| ~5% | `BacktestLedgerIntegrityValidator.Validate` per day | Not changed. |

### Fixes applied

| Fix | Status | Evidence |
|---|---|---|
| A price tick re-marks only that symbol in the cached aggregate positions view (copy-on-write, order preserved); fills, asset events, interest and canonical actions still force a full rebuild | ✅ Applied | `SimulatedPortfolioCacheTests` (2,000-step randomized equivalence against a full rebuild; handed-out views and snapshots unchanged; structural reuse) |
| `WithClassifiedActivity` builds the group tags once and validates only the finished journal (identical retained tags, in identical order) | ✅ Applied | `LedgerCashFlowCategoryEvidenceTests.ClassifiedActivity_RetainsExactlyTheEvidenceOfGroupingThenClassifying` |

### Measured effect (4-vCPU Xeon 2.1 GHz container, .NET 10, Release, workstation GC)

Interleaved before/after processes, 3 rounds × 3 warm repetitions per configuration (9 samples each).
Wall time on this shared host varies by ±15–25% between samples, so treat small deltas as noise.
Result digests (every day-end snapshot's equity, cash and positions, every fill, and the final
trial balance) were byte-identical before and after in every configuration.

| Symbols × days | Median wall time before → after | Allocated before → after |
|---|---|---|
| 10 × 500 | 1,145 → 1,109 ms (noise) | 200 → 174 MB (−13%) |
| 10 × 2,000 | 1,877 → 1,776 ms (noise) | 843 → 698 MB (−17%) |
| 40 × 500 | 2,485 → 1,823 ms (−27%) | 1,427 → 847 MB (−41%) |
| 100 × 250 | 4,269 → 2,858 ms (−33%) | 3,263 → 1,493 MB (−54%) |

Positions-view change only; the attribution change was measured separately: 8.6 → 6.3 µs and
14.7 → 10.4 KB per `WithClassifiedActivity` call (3-line sale journal, 100k calls × 7 runs), and a
further 5–7% fewer bytes allocated end to end. That path also runs for every paper and live fill
posted through `LedgerPostingConsumer` and `PaperTradingPortfolio`.

### Follow-up: equity reads and closed-lot history (2026-12-07, second pass)

Two of the remaining items above were addressed. A second benchmark,
`ReplayDailyBars_SizingToEquityEachBar`, reads `ctx.PortfolioValue` on every bar and sizes each
symbol to a weight of current equity (the shape of `ComposedStrategy`, `PreferredPairRotationStrategy`
and Designer `PercentAum` sizing).

| Finding | Evidence (in-process probe around each `ctx.PortfolioValue` read) |
|---|---|
| `ComputeCurrentEquity` built every account snapshot after any price tick, copying each position's open lots and the account's whole closed-lot history. Closed lots only grow, so the per-bar cost grew with run length (quadratic overall). | 40 × 500: 1,067 MB and ~800 ms spent inside 20,000 equity reads; 40 × 1,000: 3,655 MB and ~2.4 s inside 40,000 reads. |
| Every day-end snapshot copied the full closed-lot history (`ClosedLots.ToList()`), so a finished result retained one copy per day. | 20 × 2,000: 13.4 M lot references held across retained snapshots. |

| Fix | Status | Evidence |
|---|---|---|
| `ComputeCurrentEquity` values accounts directly from state through `ComputeAccountValuation`, the same per-account formula the snapshots now use, in the same summation order; cached on both state and price versions | ✅ Applied | `SimulatedPortfolioCacheTests.CurrentEquity_MatchesSnapshotEquity_AndAnIndependentValuation_AtEveryStep` (2,000 steps, two accounts, shorts, interest, a face-value bond, exact decimal equality); allocation guard `CurrentEquity_AfterAPriceTick_DoesNotCopyPositionsOrLotHistory` |
| Closed lots are kept in an append-only `AppendOnlyHistory<T>`; each snapshot gets an immutable view of the first *n* items that shares storage, and days without closures share the previous view | ✅ Applied | `AppendOnlyHistoryTests`; `DayEndSnapshots_KeepTheirOwnClosedLots_WhileSharingHistoryStorage` |

Measured with a scratch harness equivalent to `BacktestReplayBenchmarks`. Processes for the base
(`ec7d249e`) and the change were interleaved over 3 rounds of 4 repetitions; the first repetition of
each process is discarded, giving 9 samples per side. Same host and caveats as above. Result digests
were identical in every configuration. Each digest covers every equity value the strategy read,
every day-end snapshot (equity, cash, market values, per-symbol positions, per-account equity, cash
and lot counts), every fill, the trial balance, the ledger-break count and total return.

| Strategy, symbols × days | Median wall time | Allocated | Live heap holding the result | Inside equity reads |
|---|---|---|---|---|
| equity sizing, 10 × 500 | 1,335 → 1,486 ms (noise; ranges 897–1,729 vs 874–1,831) | 350 → 269 MB (−23%) | 65 → 60 MB | 114 → 18 ms, 74 → 0 MB |
| equity sizing, 40 × 500 | 3,817 → 2,815 ms (**−26%**) | 2,473 → 1,387 MB (**−44%**) | 251 → 232 MB | 804 → 45 ms, 1,067 → 0 MB |
| equity sizing, 40 × 1,000 | 11,310 → 7,525 ms (**−33%**) | 7,212 → 3,385 MB (**−53%**) | 826 → 750 MB | 2,418 → 101 ms, 3,655 → 0 MB |
| positions only, 40 × 500 | 1,869 → 1,763 ms (noise) | 807 → 794 MB (−2%) | 88 → 75 MB | — |
| positions only, 20 × 2,000 | 3,282 → 2,992 ms (noise) | 1,425 → 1,323 MB (−7%) | 248 → 147 MB (**−41%**) | — |

### Remaining replay bottlenecks (not changed)

- Per-fill journal construction still normalizes metadata and copies tags several times
  (`JournalEntry` constructor → `JournalEntryMetadata.Normalize`). End-to-end allocation is still
  roughly 80 KB per fill in the positions-only runs; this has not been attributed further.
- `BacktestLedgerIntegrityValidator` calls `ledger.GetEntries` for each currency cash account at
  every day end, which scans the whole journal; only multi-currency runs reach it.
- `ctx.Accounts` readers still rebuild every account snapshot after a price tick, including open-lot
  copies; the closed-lot history is no longer copied.
- A finished 40 × 1,000 equity-sizing result still holds ~750 MB of live heap (ledger journal,
  snapshots and fills); retention per journal line has not been measured.

## Statement Reconciliation Matching (2026-12-07)

`StatementMatchingEngine.Run` matches a whole statement population (positions, cash balances and
transactions) against the internal book. Every pair stage (exact, tolerance, configured rules,
candidate) tested each statement row against every internal row. The transaction split pass did
the same for every unmatched anchor and sorted the whole other side each time. With the synthetic
population in `StatementMatchingWorkload`, 4× the rows cost about 10× the time and allocation.

| Finding | Cause | Fix | Benchmark |
|---|---|---|---|
| Pair stages grew with statement rows × internal rows | Full cross-product scan before the identity predicate | Each stage indexes the unmatched internal rows by the identity its predicate requires (account, security or currency, as-of date). The key uses the same trimmed, ordinal-ignore-case text, and statement rows are tested only against their own bucket | `StatementMatchingBenchmarks` |
| Split search grew with anchors × population | `CollectSplitPool` filtered and sorted the whole other side for every anchor | Both sides are indexed once per split pass by account, instrument, currency, type and trade date. Settlement date is left out, because a rule may tolerate a difference | `StatementMatchingBenchmarks` |

Buckets keep input order, so the collected pairs and split pools are exactly those the full scan
produced, in the same sequence. Every predicate still runs. Result sequence, tiers, confidences,
variances, rule ids and evidence references are unchanged: the order-sensitive digest from
`StatementMatchingWorkload.Digest` was identical before and after for 24 seeded populations
(349–772 transactions, with and without configured rules) and at 1,000, 4,000 and 16,000 rows per
side.

Before and after on one host (Intel Xeon 2.10 GHz, 4 cores, .NET SDK 10.0.100, Release,
workstation GC). The stopwatch harness took the median of 3 (before) or 5 (after) warm runs.
BenchmarkDotNet used `--job short` and ran the after state only. This is a shared VM, so compare
ratios.

| Rows per side | Profile | Median before → after | Allocated before → after |
|---|---|---|---|
| 1,000 | default tolerances | 83.6 → 10.0 ms | 8.1 → 3.3 MB |
| 4,000 | default tolerances | 846 → 74 ms | 83.1 → 12.8 MB |
| 16,000 | default tolerances | 21,332 → 118 ms | 1,115 → 51 MB |
| 1,000 | configured rules | 47.6 → 4.7 ms | 8.5 → 3.6 MB |
| 4,000 | configured rules | 1,142 → 21 ms | 88.1 → 13.9 MB |
| 16,000 | configured rules | 33,411 → 122 ms | 1,172 → 56 MB |

`StatementMatchingBenchmarks` (after, `--job short`): 4.0 ms / 3.3 MB and 117 ms / 51.2 MB at
1,000 and 16,000 rows with default tolerances, and 4.8 ms / 3.6 MB and 162 ms / 56.1 MB with
configured rules.

### Remaining reconciliation bottlenecks (not changed)

- The candidate transaction stage still compares every statement row with every internal row that
  shares account, instrument, currency and type, across the whole period. A long period with many
  trades in one instrument keeps that bucket large.
- `MatchStage` sorts all admissible pairs and allocates two member-key strings per pair for the
  assignment kernel.

---

## Historical JSONL Replay (`JsonlReplayer`, 2026-12-07)

**Scope:** `JsonlReplayer.ReadEventsAsync`, the reader behind every backtest
(`BacktestEngine.BuildSymbolStreamsAsync`), collector replay mode and the replay endpoints. It
validates each source line, external-sorts into 4,096-record runs, merges runs 16 at a time, and
pages the final run back. The daily-bar profile above put it at ~7% of a backtest; with
intraday or tick data it is most of the run's input cost. Benchmark: `JsonlReplayerBenchmarks`
(20 symbols of seed-42 synthetic trades, one file per symbol, replayed with a rank map).

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*JsonlReplayer*" --job short
```

### Findings (100k and 400k events: 25 or 98 sorted runs, two merge passes)

| Cost | Cause |
|---|---|
| ~16.5 KB and ~26 µs per event | Every merge pass deserialized each spooled event (to get its sort key) and serialized it again, so an event was parsed 4× and written 3× across two passes. |
| ~1.6 KB per source line | The required-field check built a case-insensitive `HashSet` of every top-level property name, after a `JsonDocument` parse that was then deserialized element-wise. |
| Thread-pool hops | Spool streams used 4 KiB buffers (~10 events); on Linux every async `FileStream` refill is a pool work item. Source archives already used 64 KiB. |

### Fixes applied

| Fix | Status | Evidence |
|---|---|---|
| Spool lines carry `utcTicks, rank, file, line` ahead of the event JSON; merge passes compare that key and copy lines verbatim; only the final page read deserializes. The JSON is still produced once per run, so the replayed events are the same | ✅ Applied | `JsonlReplayerSpoolEquivalenceTests` (independent in-memory oracle, dense ties, mixed offsets, negative/filtered ranks, 2–16-way merges); existing `JsonlReplayerTests` |
| Field check scans top-level names with `Utf8JsonReader` (ASCII case-insensitive; escaped or non-ASCII names fall back to the same `OrdinalIgnoreCase` comparison) and deserializes the UTF-8 once | ✅ Applied | `JsonlReplayerSpoolEquivalenceTests.EnvelopeFieldNames_*`; existing missing-field and invalid-envelope tests |
| Spool streams use 64 KiB buffers (worst case 128 handles × 64 KiB = 8 MiB) | ✅ Applied | Page reads alone: 4 KiB → 64 KiB saved ~1 s of 5.3 s at 400k events |

### Measured effect (4-vCPU Xeon 2.30 GHz container, .NET 10.0.0, Release, workstation GC)

BenchmarkDotNet `--job short` (3 iterations), same host, baseline `origin/main` 7d7b11ab:

| Events | Before | After | Change |
|---|---|---|---|
| 100,000 | 2.603 s, 1.65 GB | 1.172 s, 0.92 GB | −55% time, −44% alloc |
| 400,000 | 10.401 s, 6.63 GB | 4.193 s, 3.70 GB | −60% time, −44% alloc |

A stopwatch harness (not committed) replayed the same data with one late arrival every 7 events,
ranked and unranked, and hashed every replayed event's JSON. Digests were identical before and
after (`FC7E9DBB9E641907` at 1k, `8963BB6244A4A77A` at 100k, `0C987B40C9AE0643` at 400k). Warm
medians for one ranked replay: 3.25 → 1.19 s at 100k (5 reps) and 12.99 → 4.84 s at 400k (3 reps).
Peak working set was unchanged (~345 MB, mostly fixture generation).

### Remaining replay bottlenecks (not changed)

- ~~Sorting spooled, merged and read back every event under the data root, including dates outside
  the backtest window~~ — the replayer now takes the window; see the next section. Every file is
  still read and validated.
- Each event is still serialized once into its run and deserialized at source and on read-back.
  Spooling the validated source line instead would remove one round trip but changes which JSON
  is replayed, so it needs its own equivalence decision.
- ~~Each 128-record page reopens the final run and allocates fresh stream buffers~~ — pages now
  read through an unbuffered stream into a pooled buffer; see "Historical Replay Spool as UTF-8
  Bytes" below. Each page still opens the run, by design, so no handle survives a yield.

---

## Backtest Date Window in Historical Replay (`JsonlReplayer`, 2026-12-07)

**Scope:** `BacktestEngine.BuildSymbolStreamsAsync` replayed every captured event under each
source root through the full external sort (spool, merge, page read-back) and only then dropped
events outside `BacktestRequest.From`–`To`. A short backtest over a long history paid for the whole
history twice over.

**Fix:** `JsonlReplayer(path, symbolOrder, fromUtcDate, toUtcDate)` keeps only records whose UTC
timestamp date is in the window, after the record has been parsed and validated and after the
symbol filter, and before it is spooled. The engine's default source passes the request window;
its own date filter (same `DateOnly.FromDateTime(evt.Timestamp.UtcDateTime)` rule) stays for
injected sources. Sort keys are source positions, so the order of the kept events is unchanged.

**Not changed:** every source file is still opened, parsed and validated, so a malformed record
outside the window still fails the backtest, and the input evidence still sees the same filtered
stream. Skipping whole files by the date in their name would remove the remaining cost, but it
narrows what is validated and relies on file naming, so it needs its own decision.

**Equivalence:** `JsonlReplayerWindowTests` (windowed replay equals unwindowed replay filtered by
UTC date across offsets that move the local date, 2–16-way merges, one-day and inverted windows;
an out-of-window malformed record still fails) and
`BacktestEngineIntegrationTests.BuildSymbolStreamsAsync_DefaultWindowedSource_ReplaysSameEventsAsUnwindowedReplay`
(per-symbol and flat roots, history wider than the request on both sides, merged event JSON
compared exactly).

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*JsonlReplayerWindow*" --job short --memory --inProcess
```

`JsonlReplayerWindowBenchmarks`: seed-42 trades, 20 symbols × 20 UTC days × 500 per day (200,000
events, one file per symbol and day), window ending on the last day. `FullReplayThenFilter` is the
previous engine path, measured in the same run. 4-vCPU Xeon 2.30 GHz container, .NET 10.0.100,
Release, in-process toolchain, `--job short` (3 iterations), warm page cache.

| Window | Before (full replay, then filter) | After (windowed replay) | Change |
|---|---|---|---|
| 1 of 20 days | 2,125 ms, 1,881 MB | 660 ms, 540 MB | −69% time, −71% alloc |
| 5 of 20 days | 2,152 ms, 1,881 MB | 921 ms, 782 MB | −57% time, −58% alloc |
| 20 of 20 days | 2,070 ms, 1,881 MB | 2,004 ms, 1,881 MB | no change (within noise) |

Short-job numbers on a shared VM: the baseline rows have ±10% standard deviation; compare ratios.
What remains at a one-day window (~0.66 s, 540 MB here) is reading and validating the other 19
days, which scales with total history rather than with the window.

---

## Historical Replay Spool as UTF-8 Bytes (`JsonlReplayer`, 2026-12-14)

**Scope:** the spool stages of `JsonlReplayer.ReadEventsAsync` (sorted-run writes, merge passes and
page read-back), which every backtest, collector replay and replay endpoint goes through. A
thread-time trace of a 100,000-event replay put about 12% of thread time in GC polling; the replay
allocated about 9.2 KB per event, mostly UTF-16 line strings that were only written back out or
parsed again.

| Finding | Cause | Fix |
|---|---|---|
| ~2 KB of strings per event to write a run | Event JSON serialized to a `string`, key fields to strings, then joined and concatenated before `StreamWriter` re-encoded them | Key fields and the event JSON are written straight to UTF-8 in one pooled buffer, flushed in ~64 KiB batches |
| ~950 B per event per merge pass | `ReadLineAsync` decoded every line to a `string` just to copy it | Lines are byte ranges in a pooled buffer; the key is parsed from bytes and the line copied verbatim |
| A fresh 64 KiB stream buffer per 128-event page, plus a line string per event | Each page opened a buffered `FileStream` and decoded lines before deserializing | Unbuffered stream, pooled buffer, events deserialized from their UTF-8 bytes |

Same spool format, same `HighPerformanceOptions`, same admission gate, page size and
no-handle-across-yield rule. Lines split on LF only, which is the only terminator compact JSON and
the key fields can contain.

`JsonlReplayerBenchmarks`, in-process, `--job short`, 4-vCPU Xeon 2.10 GHz shared VM, .NET 10.0.100.
Two before/after pairs on the same host; the second ran on a noisier host.

| Events | Before | After | Allocated |
|---|---|---|---|
| 100,000 | 1.309 s / 1.503 s | 1.010 s / 1.319 s (−23% / −12%) | 924.6 → 393.6 MB (−57%) |
| 400,000 | 5.290 s / 6.089 s | 4.127 s / 5.146 s (−22% / −15%) | 3,704.5 → 1,571.4 MB (−58%) |

**Equivalence:** a stopwatch harness hashed the JSON of every replayed event (late arrivals, mixed
UTC offsets, ranked and unranked); digests were identical before and after at 100,000 and 400,000
events. `JsonlReplayerSpoolEquivalenceTests.LongAndMultiByteLines_ReplayUnchangedThroughEverySpoolStage`
adds lines of up to 150,000 characters and multi-byte text through many runs, 2- and 16-way merges
and several pages against an independent oracle. Evidence and method:
[results/jsonl-replay-spool-bytes-2026-12-14](results/jsonl-replay-spool-bytes-2026-12-14/README.md).

```bash
dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release -- --filter "*JsonlReplayerBenchmarks*" --job short --memory --inProcess
```

**Still open, not changed here.** Source lines are still decoded to strings and re-encoded for
validation; reading them as bytes needs its own decision on CRLF, whitespace-only and invalid-UTF-8
lines. Each event is still deserialized, re-serialized into its run and deserialized on read-back.

---

## Historical Replay Spool as Ordered Segments (`JsonlReplayer`, 2026-12-24)

Sorted runs are now ordered segments of one spool file, merged while pages are read. A source already in
order produces about one segment and needs no sort or merge pass. This replaces the separate run files
described above; larger segment counts still go through the 16-way merge first.

`JsonlReplayerBenchmarks`, four alternating pairs on a busy 4-vCPU host, mean and range:

| Events | Before | After |
|---|---|---|
| 100,000 | 1.04 s (0.88–1.18) | 0.83 s (0.76–0.91) |
| 400,000 | 4.10 s (3.62–4.38) | 3.30 s (3.12–3.46) |

Allocation is unchanged. `JsonlReplayerSpoolEquivalenceTests` holds the result to an independent oracle.

**Rejected:** replaying ordered sources without a spool. A replay must finish with the original data when a
source file is replaced midway, and the JSON round trip normalizes some events, such as `"source":null`.

---

## Backtest Retained Input History (2026-12-23)

**Scope:** memory held by a finished `BacktestEngine.RunAsync` result, and fill-journal tagging.

| Finding | Cause | Fix |
|---|---|---|
| Doubling the days tripled the live heap | Each closing journal held its own copy of every market input its position had used | Closes keep an immutable snapshot of one shared history and build the same text when it is read |
| Fill posting was 56.5% of allocation | Tags were copied, normalized and validated several times per fill | One-step tagging for drafts without earlier attribution, and one copy in `Normalize` |

At 40 symbols with the equity-sizing strategy, live heap with the result held fell from 237 to 93 MB
at 500 days and from 758 to 184 MB at 1,000 days, with run time down about 17–24%. Output digests
were identical on five workloads. Building the text on read makes serializing every journal about
15% slower. Evidence, limits and the ranked opportunity list:
[results/backtest-retained-input-history-2026-12-23](results/backtest-retained-input-history-2026-12-23/README.md).

**Still open, not changed here.** Durable ledger journals still store the full history on every close,
so their size grows with the square of the fills held.

---

## Fund Unit Register and Symbol Profit-and-Loss (2026-12-23)

**Scope:** `FundUnitRegisterState.View` and `BuildStatement`, behind every register read and command,
and `GeneralLedgerSymbolPnlBuilder.Build`, which runs in every general-ledger export.

| Finding | Cause | Fix |
|---|---|---|
| Register reads grew with activities × movements | Every reviewed activity and rebuilt statement re-validated the whole movement history | Normalized movements are kept for the life of one folded register |
| Statements grew with entitlements × movements | Class holdings were added up again for every investor in every distribution | Holdings are worked out once per record date |
| The symbol sheet grew with the square of the symbols | The price approval, which hashes every price, was checked once per symbol; populations were scanned per symbol | The approval is checked once per export; populations are looked up by key |

| Benchmark | Size | Before | After |
|---|---|---:|---:|
| `FundUnitRegisterBenchmarks.View` | 250 investors, 60 months | 1,471 ms, 290.6 MB | 151 ms, 122.4 MB |
| `FundUnitRegisterBenchmarks.Statement` | 250 investors, 60 months | 346 ms, 19.6 MB | 4.7 ms, 2.9 MB |
| `GeneralLedgerSymbolPnlBenchmarks.Build` | 400 symbols | 815 ms, 606.9 MB | 10.6 ms, 7.0 MB |

24,305 seeded outputs, including exceptions, were byte-identical before and after. Evidence, larger sizes,
limits and the ranked opportunity list:
[results/fund-register-and-symbol-pnl-2026-12-23](results/fund-register-and-symbol-pnl-2026-12-23/README.md).

**Still open, not changed here.** Each reviewed activity still builds an input digest over the whole
history that the review does not use.

---

## Ledger Posting Audit Check (2026-12-24)

**Scope:** `PostgresLedgerJournalStore.LockAndVerifyLedgerAuditAsync`, which every durable posting and
period save runs under the ledger-wide audit lock before it writes.

| Finding | Cause | Fix |
|---|---|---|
| One post took 10.8 s with 10,000 journals retained | Each retained snapshot was parsed again for every column of its journal and legs | Parse it once, and accept a journal that still renders to exactly its retained text before comparing by column |
| One post allocated 217 MB | Snapshots were decoded to strings and encoded again to hash them | Hash the bytes as received |

| Benchmark | Journals retained | Before | After |
|---|---:|---:|---:|
| `LedgerPostingAuditBenchmarks.PostJournal` | 1,000 | 973 ms, 22.1 MB | 151 ms, 3.2 MB |
| `LedgerPostingAuditBenchmarks.PostJournal` | 10,000 | 10,823 ms, 216.8 MB | 1,212 ms, 28.3 MB |

Every post still verifies every retained fact. Evidence, limits and the ranked opportunity list:
[results/ledger-posting-audit-2026-12-24](results/ledger-posting-audit-2026-12-24/README.md).

**Still open, not changed here.** The cost still grows with the journals retained, by about 0.12 s per
1,000. Removing that growth means a post no longer checks old journals, which is a control decision.

---

## Stored Bars Shared by a Backtest Study (2026-12-24)

**Scope:** sweeps, walk-forward, cost and source studies, and a Strategy Builder run with its baseline.

| Finding | Cause | Fix |
|---|---|---|
| A walk-forward study of one instrument took 17 s and allocated 49 GB | Every run read, validated and sorted the whole stored history again | Daily bars are read once per study and shared as an immutable list |
| Runs listed the whole data root | Symbol discovery ran per run | One listing per study |

| Workload, 12 combinations, ten years | Before | After |
|---|---:|---:|
| Walk-forward, one file per session | 15.9–18.0 s, 48.8 GB | 2.5–2.6 s, 1.9 GB |
| Sweep, one file per session | 3.0–3.1 s, 5.7 GB | 1.6–2.4 s, 1.0 GB |

Result digests were identical. Evidence, limits and the ranked opportunity list:
[results/backtest-study-shared-bars-2026-12-24](results/backtest-study-shared-bars-2026-12-24/README.md).

**Still open, not changed here.** Folders that also hold ticks are read by every run, and hosted
preflight still lists the data root for every run.

---

## Bank and Custodian Statement Storage (2026-12-24)

**Scope:** `PostgresFundAccountStore`: storing statement lines, and the closes read behind bank reconciliation
and balance reassessment.

| Finding | Cause | Fix |
|---|---|---|
| Reading bank activity took 3.5 s at 600 statements and grew with the square of the history | No usable index finds a statement's lines | Plain index on `batch_id` |
| Storing 5,000 lines took 3 s | One command per line | One command per 1,000 lines, same transaction and conflict rules |

| Workload | Before | After |
|---|---:|---:|
| Read bank activity, 600 statements of 100 lines | 3,465 ms | 62 ms |
| Store a 5,000-line bank statement | 3,302 ms, 65.9 MB | 227 ms, 1.4 MB |
| Store a 5,000-line custodian statement | 3,033 ms, 56.8 MB | 228 ms, 29.4 MB |

Stored rows were identical. Evidence, limits and the ranked opportunity list:
[results/bank-statement-storage-2026-12-24](results/bank-statement-storage-2026-12-24/README.md).

**Still open, not changed here.** An account reconciliation run still loads every bank line of the account.

---

## Reads That Loaded a Whole History for One Answer (2026-12-25)

**Scope:** the cash check before every automated fill, the account reconciliation run that follows every broker
sync, and the Security Master classification drift report.

| Finding | Cause | Fix |
|---|---|---|
| Each fill allocated 77 MB at 9,001 journals to check one balance | Every journal with a cash line was loaded and totalled in memory | PostgreSQL totals the account, and counts lines without proven currency |
| Each reconciliation loaded every bank line of the account | Lines were filtered by statement date after the read | The query filters by the same statement date |
| The drift report sent one query per security | The batch reader the rebuild uses was not used | One query per 256 securities |

| Workload | Before | After |
|---|---:|---:|
| Fill cash check, 9,001 journals | 260–267 ms, 77.0 MB | 33–41 ms, 0.01 MB |
| Account reconciliation, 600 statements of 100 lines | 145–165 ms, 22.7 MB | 5.6–5.8 ms, 0.1 MB |
| Drift report, 5,000 securities | 2.0–2.3 s | 0.5 s |
| Drift report, 1,000 securities, database 2 ms away | 3.7 s | 0.2 s |

Result digests were identical. Evidence, limits and the ranked opportunity list:
[results/bounded-reads-2026-12-25](results/bounded-reads-2026-12-25/README.md).

**Still open, not changed here.** The fund bank view, the bank balance review and the cash-transfer trace still loaded
every bank line, and period-end open positions every journal of the book. The next section changes those.

---

## Bank Views and Position Coverage (2026-12-25)

**Scope:** the fund bank view, bank balance review, cash-transfer trace and fund cash-flow view, and the open positions
retained with a general-ledger export.

| Finding | Cause | Fix |
|---|---|---|
| Four bank views allocated 23–27 MB each at 600 statements | Every bank line of the account was loaded to use a few | The store reads the statements and feed lines that can decide the answer; the same rules choose |
| Open positions loaded every journal of the book | Lot accounts were totalled in memory | PostgreSQL totals them; only journals whose evidence decides an account's role are read |

| Workload | Before | After |
|---|---:|---:|
| Fund bank view, 600 statements of 100 lines | 142–146 ms, 24 MB | 10–13 ms, 0.1 MB |
| Balance review | 140–160 ms, 23 MB | 12–21 ms, 0.1 MB |
| Transfer trace lines, 35 days | 140–145 ms, 27 MB | 15–21 ms, 1.8 MB |
| Cash-flow lines, 30 days | 131–136 ms, 27 MB | 17–21 ms, 1.5 MB |
| Open-position export, 9,001 journals | 685–789 ms, 238 MB | 475–563 ms, 157 MB |

Result digests were identical. The two window reads gain nothing when the window covers most of the history. Evidence,
limits and the ranked opportunity list:
[results/bank-evidence-reads-2026-12-25](results/bank-evidence-reads-2026-12-25/README.md).

**Still open, not changed here.** The export still reads and compares every retained version of every lot.

---

## Reopening the Retained Stress History (2026-12-28)

**Scope:** the list of retained margin stress runs, read each time the Margin Control Center opens and after a run is kept.

| Finding | Cause | Fix |
|---|---|---|
| Reopening the history took 1.4 s and allocated 242 MB at 5,000 runs | Every listing parsed every run file, though a retained run never changes | Rows of files with the same length and modification time are kept in memory. Access is still checked on every request |

| Workload | Before | After |
|---|---:|---:|
| Reopen, 100 runs | 81–85 ms, 4.8 MB | 0.2–0.4 ms, 0.07 MB |
| Reopen, 5,000 runs | 1,414 ms, 242 MB | 13.6 ms, 3.2 MB |
| Slowest listing beside 4 studies and ingestion, 100 runs | 13.2 s | 0.29 s |

Rows were identical. Cost: 4.5 MB held at 5,000 runs. Evidence, limits and the ranked opportunity list:
[results/stress-history-reopen-2026-12-28](results/stress-history-reopen-2026-12-28/README.md).

**Still open, not changed here.** The first listing after a start still parses every file.

---

## Security Master Conflict Queue and Scoped Rebuild (2026-12-29)

**Scope:** the open identifier conflicts read by the queue, ingest status, provider reconciliation and imports, and the
rebuild of one asset class.

| Finding | Cause | Fix |
|---|---|---|
| Each queue read loaded the whole universe | Sharing was detected only in memory | PostgreSQL finds the securities that may share a claim. The same detector runs over those |
| A scoped rebuild read one security at a time | Existing grouped readers were not used | Histories in groups of 256, readback in groups of 500 |
| Every projection write sent one insert per identifier | One command per row | One command per security |

| Workload | Before | After |
|---|---:|---:|
| Conflict queue, 1,000 securities | 56–58 ms, 9.8 MB | 25–27 ms, 0.1 MB |
| Conflict queue, 20,000 securities | 879–941 ms, 188 MB | 243–246 ms, 1 MB |
| Scoped rebuild, 1,000 securities | 14.8–15.9 s, 22,435 commands | 11.1–11.7 s, 14,451 commands |

Output hashes were identical. Evidence, limits and the ranked opportunity list:
[results/conflict-queue-2026-12-29](results/conflict-queue-2026-12-29/README.md).

**Still open, not changed here.** A projection write still sends about 14 commands per security.

---

## Opening Reconciliation Cases Together (2026-12-30)

**Scope:** the cases opened when a statement is published and when a broker sync finds breaks.

| Finding | Cause | Fix |
|---|---|---|
| Publishing 400 breaks took 17.5 s and allocated 9.7 GB | Each case loaded, verified and rewrote the whole queue | One load and one write for all of them, with the same rules and audit events |
| Every load hashed the file in two forms | The older form was computed even when the current one matched | It is computed only when needed |

| Workload | Before | After |
|---|---:|---:|
| Publish 100, file queue | 2,759–3,235 ms, 788 MB | 40–43 ms, 12 MB |
| Publish 400, file queue | 17,488 ms, 9,747 MB | 112 ms, 34 MB |
| Publish 100, PostgreSQL queue | 1,302–1,389 ms, 177 MB | 58–71 ms, 6 MB |

Retained cases and audit events were identical. Evidence, limits and the ranked opportunity list:
[results/break-queue-batch-2026-12-30](results/break-queue-batch-2026-12-30/README.md).

**Still open, not changed here.** One command still loads and rewrites the whole file queue. Three-way reconciliation
and the expected receipts queue still open cases one at a time.
