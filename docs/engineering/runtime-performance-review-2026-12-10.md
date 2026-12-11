# Meridian runtime performance review, December 10, 2026

Baseline is `23a5c7cde3b3d4f1c4a7e3b79fd70e0a5e04f6c0`, fetched from `origin/main`.
The review covered the production entry points and contracts listed below. Quantitative results in this
report apply to synthetic native backtest finalization on this runner. Other opportunities are
source-based hypotheses and require their own baseline before implementation.

## Prior work and active changes

- PRD-112 already covers pipeline publication, normalization, deduplication, WAL and storage stages.
  The WAL checksum investigation and budget runner are documented in [the pipeline benchmark guide](pipeline-benchmark.md).
- #4039 and #4033 improved replay spooling and merge deserialization. #4023 shared closed-lot
  history and removed equity-only snapshots. #4008 scoped price marks and classified fill cash flow
  in one pass. The benchmark here starts after replay and compares complete native metric results.
- #4091 indexed three-way fill pairing and report amount journal lookup. #4024 partitioned
  reconciliation by matching identity. #4019 indexed ledger running-balance reads and benchmarked
  report packs. #4048 shares report-line provenance work.
- Current same-project overlaps are #4106, #4094, #4083 and #4058. #4110 changes WPF engine
  construction. The selected workload is native metric finalization. External-engine fill models,
  provider admission, research discovery, and desktop composition are separate owner paths.
- The accounting evidence contract requires retained book scope, lot basis, fees, and provenance.
  The native backtest result consumes booked evidence and the strategy run retains it downstream.
  [Backtesting module](../../src/Meridian.Backtesting/README.md) ·
  [Operational evidence context](../ai/context/operational-evidence-context.md) ·
  [Domain model](../architecture/meridian-domain-model.md)

## Opportunity portfolio

Effort and recurring maintenance are estimated as low, medium, or high. For each row, advance only
after a representative benchmark clears its proposed gate. Withdraw a candidate if the improvement
is within noise, shifts the cost elsewhere, or fails its stated invariant.

| ID and workflow | Evidence and proposed change | Smaller alternative and expected effect | Risk · effort / maintenance | Measurement and acceptance / rollback |
| --- | --- | --- | --- | --- |
| A · Host cold start | `SharedStartupBootstrapper` reads config for the minimal probe, logging options, and prepared configuration. Parse once into a startup snapshot if timings confirm repeated parse cost. | Instrument existing reads separately first. Expect fewer file reads and parse allocations. | Preserve missing-file, defaults, logging precedence and reload semantics · medium / low. | New-process cold and warm launch to readiness and first scoped API response. Accept lower p50/p95 with identical precedence and failure states. |
| B · Dependency initialization | `WorkstationServiceCollectionExtensions` registers hosted startup services alongside factory and type singletons. Trace actual service resolution and defer expensive optional graph construction past readiness where safe. | Time initial resolution of the largest optional graph. Expect reduced startup memory or latency only for services actually resolved eagerly. | Lifetime ownership, disposal, preflight order · medium / medium. | DI activation trace and first/second feature use. Accept lower time to ready with correct refusal and disposal behavior and no material first-use penalty. |
| C · PostgreSQL journal verification | `PostgresLedgerJournalStore.Audit` locks the chain head while streaming the chain and verifying coverage. Measure writer wait and plan the coverage scan before considering query changes. | Start with lock-wait and phase timings. Potentially lower lock-hold time from a better coverage query, with index write costs measured. | Complete retained verification, tamper detection and lock order · high / medium. | Disposable database, representative chain sizes, `EXPLAIN (ANALYZE, BUFFERS)` and concurrent writers. Require identical mutation detection and lower p95 hold time without write regression. |
| D · File-backed report history | `FileReportingRunStore.ListRuns` loads active state before scope filter and limit. Consider a small immutable revision index for the local nonproduction store. | Measure smaller scoped metadata reads against the existing PostgreSQL path first. Expect reduced repeated parse allocation and bytes. | Index/source consistency, legacy history and tenant scope · medium / high. | 1k/10k runs, concurrent save/read, restart and stale-reader fixtures. Require scope parity and recovery with lower read allocation. |
| E · Multi-symbol historical acquisition | `HistoricalBackfillService` limits concurrent symbol processing with a semaphore, then creates one task per symbol. Feed a fixed worker set from the sorted symbol population. | Set a representative fixture and measure queue allocation first. Expect fewer pending task objects for large universes. | Preserve provider rate limits, cancellation, price basis and session evidence · medium / medium. | 100/1k/10k synthetic symbols, slow and failing providers. Require same retained rows, receipts and skip/failure results with lower peak memory. |
| F · Streaming batch overhead | `EventPipeline` already reuses batch buffers, links traces and counts dedup/backpressure. Check trace-link allocation with a mixed traced batch before changing it. | Use the existing PRD-112 stages with trace sampling off/on and a separate trace-link fixture only if warranted. Expect lower bytes/event if trace links dominate. | Per-event provenance, backpressure and order · medium / medium. | Sustained and burst input with replay and retained audit checks. Accept lower bytes/event with identical event IDs and trace links under the same load. |
| G · Native metric finalization | `BacktestMetricsEngine.ComputeTradeStats` materializes one LINQ group per distinct fill key just to take its first order ID. Build the same first-wins lookup directly. | Cap or avoid the initial dictionary reservation and compare if duplicate-heavy inputs matter. Expect lower allocation and CPU at high fill counts. | Account normalization, first-fill precedence, retained order fallback · low / low. | Full native metric benchmark and exact synthetic closing outcomes. Require meaningful 300k-fill allocation and latency reductions with stable small-run behavior. |
| H · Parameter sweep throughput | `BatchBacktestService` bounds active executions with a semaphore and holds batch results until completion. Explore sharing only immutable, revision-bound replay inputs between compatible runs. | Measure two isolated concurrent runs over one source before introducing sharing. Possible lower read and deserialize cost. | Strategy independence, correction invalidation and working-set amplification · high / high. | 1/2/4 runs, source correction and cancellation. Require per-run results equal to isolated runs and lower disk/CPU with bounded resident memory. |
| I · Risk-adjusted return metrics | `ComputeSharpe` and `ComputeSortino` each materialize excess returns and resolve the same date-specific risk-free rates. Share one invocation-local series. | Benchmark just the requested long daily range with and without a rate series first. Expect one fewer allocation and rate lookup per snapshot. | Preserve IEEE edge cases, date fallback, sample variance and annualization · low / low. | 2/252/10k snapshots, sparse risk-free series and nonfinite cases. Accept equivalent results and measurable allocation reduction. |
| J · Portfolio valuation | `AssetPositionMarketValuationService` reads an as-of book snapshot and scans positions, roles and economic states before pricing. Explore a scoped point read for position plus dated revision. | Measure actual query/row counts and only eliminate a repeated per-request read. Expect a reduction proportional to book population. | Independent account scope, duplicate-element refusal, price receipt and valid-time consistency · high / medium. | Large synthetic books with corrected terms and separate accounts. Require identical duplicate/missing outcomes and lower transferred rows and p95. |
| K · Reporting serialization | `ReportPackRunReadService` owns scoped retained snapshots and delivery surfaces. Reuse source projections only if a trace shows the same revision-scoped evidence is loaded twice in one request. | Add a query/read counter to the existing end-to-end report pack fixture first. Expect reduced read volume if duplicates remain after #4048. | Book and period scope, restatement, subtotal nullability, delivery provenance · medium / medium. | Run report-pack regression and compare totals, evidence IDs and scoped reads. Withdraw if current optimizations already cover the reads. |
| L · Security Master projection | `SecurityMasterProjectionService` rebuilds after loading all seeds and has version-guarded single-security refresh plus an atomic warm swap. Batch compatible rebuild reads while retaining both paths. | Count queries and warm-gate time before trying batch SQL. Expect fewer round trips for large catalogs. | Correction and alias ordering, missed notification recovery and authority boundaries · high / medium. | 1k/10k/100k securities and a correction during warm. Require identical versions, alias resolution and full recovery with lower warm p95. |
| M · Replay cancellation | `JsonlReplayer` has bounded reader admission, window-aware spooling and reader disposal. Instrument pause-to-cancel and file cleanup under I/O contention. | Use a controlled blocking read fixture and existing cancellation tests. Add a checkpoint only where measured latency is concentrated. | File cleanup, ordering, primary error and cancellation propagation · medium / low. | Cancel during admission, spool write and merge. Require prompt exit and zero leaked handles or spool files for every stage. |
| N · WPF results interaction | `BacktestViewModel` adds up to 1,000 fill and 1,000 cash-flow preview rows individually to observable collections. Batch notifications or defer row view-model construction behind existing virtualization. | Measure result presentation for a 20k-fill run with its existing preview limit on Windows. Expect fewer dispatcher notifications and faster first input. | Availability and completeness indicators, selection/keyboard state, retained result access · medium / medium. | Windows UI trace to first interactive frame, then scroll/filter/export. Require scope and values to match with lower UI-thread time. |
| O · Browser tables and APIs | `TableWorkbench` memoizes filtering/sort but still scans loaded rows. Shared dense virtualization bounds rendered rows. Consider an authorized paged portfolio read and server-side filters only where payload dominates. | Profile search and route-data fetch first, reusing the existing portfolio positions hook. Expect smaller responses and less main-thread filtering. | Complete exports, filter/sort parity, selection and stale authorization context · medium / medium. | Browser trace with 10k/100k positions, use scope switch and saved filters. Accept lower bytes and interaction time with full export semantics. |
| P · Background interference | `ProjectionReconciliationHostedService` runs jobs sequentially on its own interval. Batch simulation has a separate concurrency budget. Measure overlap with close and API traffic before adding coordination. | Tune a documented deployment fixture's concurrency knobs first. Expect reduced p95 during resource saturation. | Financial priority policy, scheduled progress and starvation · high / medium. | Mixed ingestion, reconciliation, and simulation load. Require improved scoped API p95 with no delayed or missed consequential jobs. |
| Q · Reconciliation worst case | `ReconciliationMatchingEngine` partitions positions by instrument, then enumerates candidate pairs in each unresolved bucket. Test skewed same-instrument buckets before adding a safe candidate index. | Cap diagnostic sample size only, with no matching changes. Expect fewer candidate comparisons in skew. | Ambiguity, ties, split match completeness and explanation provenance · high / medium. | Skewed and uniform synthetic populations, compare exact assignments, ambiguities and diagnostics. Require unchanged coverage and materially lower tail time. |
| R · Workload observability | `BacktestEngine` emits stage timing including `ComputingMetrics`. Convert that existing bounded stage signal into an opt-in aggregate histogram only if operators need cross-run diagnosis. | Use existing per-run stage timing in synthetic load evidence. Expect improved diagnosis with small runtime cost. | No account/instrument labels or sensitive figures · low / low. | Compare instrumentation on/off and confirm fixed label set. Withdraw if sampling cost changes large-run throughput or exposes scope identifiers. |
| S · Storage serialization | `ParquetStorageSink` writes order-book level JSON with the high-performance context and general events via the generated context. Compare encoding cost against compact typed columns for large-depth books. | Count bytes and profile serialization with existing storage benchmarks. Possible lower storage and CPU at the cost of migration/read complexity. | Legacy partition compatibility, level ordering and depth retention · high / high. | Dual-reader parity, old/new partition recovery, compression ratio and disk throughput. Require lossless round-trip and a favorable read/write tradeoff. |
| T · Prevent recurrence | Existing BenchmarkDotNet budget runner covers PRD-112; native finalization needs representative repeatable fixtures. Keep the added scenario available for comparison across revisions. | Record a benchmark without a hard hosted wall-clock threshold. Expect timely detection of stage and allocation regressions. | Fixture drift and noisy runners · low / low. | Three deterministic sizes and independent expected outputs. Reject fragile timing assertions and shorten the fixture only if its scale distinctions remain. |
| U · Shared financial input reuse | `SecurityValuationService` resolves recorded terms as of cutoff and attaches pricing provenance. Compatible valuations could share immutable terms and pricing-selection evidence within a request. | Reuse the same verified revision within a single invocation first if duplicate reads show up in traces. Expect fewer repeated reads across compatible calculations. | Effective vs recorded time, account-specific price selection, corrected terms and provenance · high / medium. | As-of valuation fixture with revisions and account-specific marks. Require exact decimal values and receipt identities with lower query count. |

## Ranked investigation queue

1. **G, native finalization.** Isolated post-replay CPU/allocation, narrow implementation and established financial assertions.
2. **L, Security Master warm.** Potentially high startup and resource impact given per-security asynchronous rebuilding. Query-count evidence and correction tests are prerequisites.
3. **E, backfill workers.** Clear pending-task scaling mechanism with existing concurrency limits. Profile before changing retention and cancellation paths.
4. **Q, reconciliation skew.** Candidate count can grow quadratically within unresolved identity buckets. Risk is high because pruning must preserve ambiguity and split matching.
5. **N, WPF result population.** Clear potential operator impact on large runs, with validation contingent on interactive Windows measurements.
6. **C, audit lock contention.** Potentially consequential for write availability. Requires isolated PostgreSQL evidence and full verification coverage.
7. **I, risk-adjusted return preparation.** Narrow and lower effort, with lower expected user impact because the population is daily snapshots.

## Implementation contract

The workload is complete native `BacktestMetricsEngine.Compute` after deterministic replay, with input
fills, retained per-account closures, cash movements, snapshots and the run request. Output is its
existing metrics record. The lookup is selected because the baseline groups every fill key and
retains each member even though only the first encountered order ID is read. A direct dictionary
can remove that temporary population while keeping the same account/ID key and input order.

Keep first occurrence on duplicate fill identity, existing account trim/default/case rules,
retained closure fallback, per-account/symbol/closing-order grouping, fee and breakeven treatment,
decimal amounts and summation order. Cash in lieu, provenance, return calculations, input snapshots,
and result serialization keep their existing contracts. All temporary state belongs to one
invocation. The synchronous calculation uses run-local, in-memory inputs. The surrounding engine owns replay,
cancellation and persistence.

Accept at least 15% lower allocation and a reproducible double-digit median improvement at 300,000
fills, exact financial regression results, and no repeatable small-workload regression beyond runner variability. Test
partial fills, account scope, duplicate-ID precedence, legacy lookup fallback and existing
booked-lot, fraction, and numerical-return scenarios. Roll back the lookup change if financial
outputs differ, memory merely moves to retained state, or the timings fail the acceptance gate.

## Benchmark method

The benchmark uses the production `Compute` entry point with 30, 30,000 and 300,000 fills.
Each three-fill sequence buys two shares and sells them as two executions of a single order.
The fixture uses eight accounts, a repeating universe of 128 symbols, GUIDs derived from
the row index and record kind, and two snapshots spanning 365 days. At the largest size it passes
200,000 retained lot slices and 300,000 booked commission records. Every case alternates profitable
and losing closing orders. Independently derived outcomes are +$3.25 and −$2.75 per closing order
after fees, $1 average gross P&L and $0.25 average net P&L, with $0.75 commissioned per order.
Fixture construction is outside the measured invocation.

The Cloud runner was Debian 13, Linux 6.18.64, x86-64, with an Intel Xeon Platinum 8573C,
five visible logical CPUs, a four-core cgroup CPU quota and a 16 GiB cgroup memory limit.
Release builds used SDK 10.0.100, .NET 10.0.0, RyuJIT and concurrent workstation GC.
BenchmarkDotNet 0.15.8 used one in-process launch per revision, five warmups and 15 measurement
iterations per size, pinned to CPU 2 at normal process priority. Each case operates on the same warm,
in-memory fixture per invocation. The same fixture source and benchmark-access declaration were
applied to the baseline. Its metrics implementation matched the fetched commit.

To reproduce on Linux, run the following on the candidate, then on a checkout detached at the
baseline with only the benchmark file and `Meridian.Benchmarks` friend declaration applied.
Use a distinct artifact directory for each run.

```sh
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release --nologo -m:4
taskset -c 2 dotnet run --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj \
  -c Release --no-build -- --filter '*BacktestFinalizationBenchmarks*' --inProcess \
  --job short --warmupCount 5 --iterationCount 15 --launchCount 1 --exporters json \
  --artifacts <artifact-directory>
```

The timing covers one native metrics finalization, including attribution and return metrics.
It excludes input construction, market-data loading, replay, database I/O, result serialization and
rendering. Treat the fill-heavy profile as stage-specific evidence on this runner. Because of the small sample and shared Cloud host,
report medians, retained iteration ranges and observed allocation. The 95th percentile from one run
would be too sensitive to a single measurement. BenchmarkDotNet's default upper outlier filtering
is retained, and each case reports the number of retained iterations.

## Measured effects

| Fills | Median before → after | Median change | Allocated before → after | Allocation change | Retained iteration range before → after |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 30 | 39.08 → 29.19 µs | -9.89 µs (-25.3%) | 19.73 → 14.49 KiB | -5.24 KiB (-26.6%) | 24.13–52.29 (12) → 17.21–48.44 (15) µs |
| 30,000 | 32.95 → 21.95 ms | -11.00 ms (-33.4%) | 12.51 → 7.06 MiB | -5.44 MiB (-43.5%) | 30.50–39.20 (13) → 20.89–24.26 (14) ms |
| 300,000 | 586.58 → 438.09 ms | -148.48 ms (-25.3%) | 124.91 → 72.19 MiB | -52.72 MiB (-42.2%) | 532.86–618.60 (13) → 418.77–468.29 (14) ms |

At 300,000 fills each finalization allocates 55,281,320 fewer managed bytes. Serial throughput
estimated from the medians rose from 1.70 to 2.28 finalizations per second. A separate baseline
allocation probe attributed 116.63 MB of 130.95 MB per operation to closing-order statistics.
Outcome grouping and attribution still allocate. BenchmarkDotNet reported three collections of
each generation per nine measured operations in the baseline 30,000-fill GC diagnostic pass.
The diagnostic operation counts vary by case and are too small at the largest size to establish
reliable GC rates. Input objects were held by the fixture for the duration of each case.

The direct dictionary preserves the first normalized account/fill key encountered. It reserves
capacity for the native fill count. Native fill producers mint unique IDs, so this reflects normal
cardinality. Duplicate-heavy retained inputs can reserve extra space. A closed-fill-only lookup
would also reduce memory for open-heavy runs. It would need a scan of the retained closure keys
and potentially a second walk over the closure population. Keep it as a candidate for an
open-heavy fixture. The measured change met the large-workload gate with one short loop and no
shared state.

## Financial regression evidence

The added characterization cases book a two-share position with two closing fills. The slices
earn −$13 and +$17 net of allocated fees. If conflicting fill-link rows normalize to the same
account key, the first retained order link yields one +$4 outcome. If one link is absent, the
retained closure falls back to its own fill ID, yielding two outcomes with the same +$4 net P&L
and $6 commissions. The tests independently assert trade counts, win rate, profit factor, gross
and net P&L, and realized symbol attribution. The broader native suite exercises account isolation,
short cover, lot basis, breakeven outcomes, fractional disposals, historical replay and batch
execution.

The separate Level 2 read-only review traced native fill production and found no actionable
correctness defects in the lookup, tests or fixture. The reviewer confirmed first-match precedence,
default and normalized account identity, the absent-link fallback, unchanged decimal summation order
and ordinary producer ID uniqueness. Exact monetary arithmetic continues to use decimal. The
post-replay metrics stage accesses only run-local data and persists no additional state.

A separate paired process probe ran the same compiled metrics and fixture at all three sizes.
It verified the formula-derived totals and matched the SHA-256 digest of the complete metrics
record at each size. The probe times both complete metrics and the closing-order subset, so
its process totals describe the probe rather than a single benchmark operation.
CPU time was 25.39 s before and 19.46 s after, with 99.2% and 98.9% mean utilization of the pinned
CPU. Peak RSS was 663.25 MiB before and 657.66 MiB after. This single probe includes retained fixture
objects, JIT, repeated calls and the runtime heap. It establishes a much smaller peak working-set
difference than the reduction in per-operation managed allocations.

## Validation and remaining work

The Release benchmark project built at baseline and on the candidate. The build emitted
repository dependency and analyzer warnings. In-process BenchmarkDotNet then completed all three
cases on both revisions. The initial repository out-of-process run was stopped during boilerplate
generation. A temporary external launcher also failed to build the generated benchmark project
with its binary-only dependencies. The paired figures use the repository's existing benchmark
project and the same in-process toolchain for both revisions.

The native test project built and passed all 1,377 selected tests on each revision, including both
new characterization cases. There were zero failed or skipped tests within the selected filter.
The filter excluded integration and performance categories, including live-provider tests.

```sh
dotnet build tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj -c Release --no-dependencies --nologo -m:2
dotnet build tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj -c Release --no-restore --nologo -m:4
MERIDIAN_TEST_DISABLE_DOCKER=1 dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj \
  -c Release --no-build --filter 'Category!=Integration&Category!=Performance'
python build/python/cli/buildctl.py gated-tests --base origin/main
```

The gated-test inventory reported no environment-gated references to the changed runtime paths.
PostgreSQL plans and persistence performance, end-to-end acquisition and streaming throughput,
cold application startup, browser rendering and interactive Windows WPF validation remain
unmeasured. The PowerShell advisory scan could not start because this Linux runner lacks `pwsh`.
Its configured scan directories also omit the Backtesting project. The independent code review
covered the changed runtime path directly. CI and any additional consumer checks are recorded in
the draft pull request.

The largest remaining costs in this workload include per-order outcome grouping and per-symbol
attribution. Backtest-wide profiling should also time replay, retained result materialization and
post-simulation trade-cost reporting before tackling them. From the broader review, Security
Master warmup, high-universe backfill task fan-out and skewed reconciliation merit their own
controlled baselines.
