# Meridian runtime performance review — December 29, 2026

Review date: **2026-12-29, America/Phoenix**. The fetched and checked-out baseline is
`a04e8af485b9bf5ba516ffc4788efbaed6b43eb0` (`origin/main`, verified against GitHub).
This report distinguishes newly measured results, source-confirmed mechanisms and unmeasured
opportunities. All workloads use deterministic synthetic inputs. Document ingestion is excluded.

The review follows the pinned [repository operating policy][baseline-agents] and
[solo-developer verification tiers][baseline-solo]. The selected storage work uses Level 2 evidence:
affected compilation, targeted invariants and a separate AI review, with residual risks stated.
An AI review is not independent human review. The browser workstation is the lead UI lane; WPF
remains paused under `DEC-UI-LANE-004` until `W8-WPF-PARITY-001` resumes. The requested publication
is one draft PR targeting `main`, without merge, approval or readiness promotion. Repository hooks,
generated-output freshness and same-project PR overlap disclosure still apply before publication.

## Publication integration after measurement

After the controlled measurements, `origin/main` advanced by 19 commits to
`9b13a1c6d7d45b96d8508b7ada872642e0d01472`. The publication branch incorporates that integration
base. Independent Git-blob comparison found the selected quality service, quality-history store,
storage configuration, atomic writer, digest/outcome contracts, Storage project and resource sampler
byte-for-byte unchanged upstream. Core, Domain, Contracts, ProviderSdk and package/build settings
also have no upstream changes. Parquet and migration-runner changes still alter the containing
Storage assembly, so the frozen before/after results are **not relabeled as measurements of the
integrated binaries**.

The integrated Storage test project and its dependencies rebuilt in Release with 0 errors and
1,109 existing documentation warnings. Both dedicated probes rebuilt with 0 warnings/errors.
The integrated focused run passed **56 tests, zero failed, zero skipped**: the 51 quality/history
cases plus five new upstream Parquet checkpoint/restart/concurrency cases. These results and exact
commands, input-source identities and new binary hashes are recorded separately in
[integration-validation.json](../../benchmarks/results/runtime-quality-2026-12-29/integration-validation.json).
The earlier full-suite memory failures and aborted attempts remain limitations; this focused run
does not replace full-suite or PostgreSQL validation.

The integrated [reconciliation preparation review](runtime-reconciliation-performance-2026-12-29.md)
optimizes a separate request-local membership/identity stage in `ReconciliationRunService`.
Its gains are not combined with full `ScoreAsync` gains. APP-02 and APP-05 below overlap the
[upstream portfolio](runtime-performance-opportunities-2026-12-29.md)'s O12 and O14 hypotheses;
APP-07 and APP-04 have related, distinct scopes to O13 and O15. These remain unselected follow-ups,
not an additional portfolio of wholly distinct opportunities. PostgreSQL open-break batching from
#5046 is now an existing merged capability. Both engineering-index and Storage README additions
were preserved, with only the affected SRC-STORAGE fingerprints refreshed on the integrated tree.

Publication uses the authenticated GitHub connector because the local Git HTTPS transport has no
credentials. The published content tree is checked against the locally validated tree. Original
local build-commit identities remain in the retained evidence; connector-created commit metadata
has different commit IDs and does not replace or relabel those measurement records.

## Implementation contract and pre-comparison acceptance criteria

The behavior-preservation contract was recorded before production edits. The mirrored-round and
small-control decision rules below were fixed before evaluating candidate comparison results.

The selected measurement candidate is [DataQualityService.ScoreAsync][baseline-quality], which retains an immutable
JSONL market-observation snapshot, computes six quality dimensions, appends verified quality history,
then publishes the score to its process cache. Current baseline completeness scans all physical lines;
consistency and continuity independently scan and parse the same retained JSONL snapshot. The
[storage ownership guidance][baseline-storage-readme] and
[quality-history persistence implementation][baseline-quality-history] define the adjacent evidence
and recovery boundaries retained by this change.

- **Baseline workload:** a 1,000-clean-row control and 50,000, 500,000 and 2,000,000 synthetic observations,
  using clean and mixed sequence populations. Repeated calls use the real file quality-history store.
  Snapshot copy, hashes, scoring, durable history append and cache publication are inside the timed
  public call. Fixture creation, independent result verification and synthetic cleanup are outside it.
- **Proposed change:** calculate consistency and continuity in one streaming JSON pass. Retain the
  separate completeness scan. Preserve the existing `HashSet<long>` for duplicate detection and
  invocation-local sequence state. Add no shared cache, buffer of input rows or new configuration.
- **Large-workload acceptance:** require at least a 15% reduction in the pooled full-operation
  median at each of 500,000 and 2,000,000 clean rows, with improvement in the median in both mirrored
  ordering rounds. Equivalent scores/issues and retained input evidence, and no additional
  population-sized memory structure, remain mandatory. Include resource sampling and added
  bookkeeping costs in comparable baseline and candidate runs. These are decision thresholds,
  not promised results.
- **Small-control decision:** use 1,000 clean rows. Reject a reproducible candidate median regression
  greater than `max(1 ms, 10% of the baseline median)` in both mirrored rounds, applying the threshold
  to each round's baseline median. Report variability and any single-round disagreement explicitly;
  a pooled median alone must not hide conflicting directions between rounds.
- **Financial/validation invariants:** all six dimensions, their weights/order, issue text/order,
  ruleset version, exact input bytes and digest, terminal receipts, append-before-cache ordering,
  result provenance and historical reopening remain intact. This changes no decimal financial
  arithmetic, provider basis, event identity, authorization, journals or accounting rules.
- **Sequence semantics:** consistency counts nonblank rows; completeness counts physical lines.
  Malformed JSON increments the consistency violation count and does not reset continuity state.
  Missing or differently cased `Sequence` remains absent. JSON property and Int64 behavior, including
  non-object roots, invalid types, duplicate properties, negative/decreasing values and extremes,
  stays the same. Per-dimension failures retain the distinct 0.5 fallback issues. A shared
  read/parse failure preserves continuity's independent retry after integrity. Logging retains
  nonblank versus physical line numbering; diagnostic events now interleave by row, and continuity
  debug observations may repeat during exceptional replay. Persisted score/evidence ordering is unchanged.
- **Concurrency/recovery:** each evaluation owns its counters and sequence set. The real retained
  snapshot and append-only trend-store recovery paths remain authoritative. Caller cancellation
  must return a valid Blocked receipt through `ScoreAsync` (the existing receipt defect is documented
  separately below); aggregate report cancellation continues
  to propagate. No incomplete success or cache entry may escape failed retention.
- **Numerics:** preserve the existing double score formulas and operation order exactly. Do not
  change illustrative accuracy/completeness/integrity rules as part of this optimization.
- **Regression evidence:** independent small examples, invalid/missing/zero distinctions, adversarial
  sequence values, retained snapshots and hashes, history reopening/recovery, concurrent invocations,
  cancellation during analysis and the existing quality-history tests. Stable structural/output
  checks belong in tests; timing budgets do not.
- **Rollback:** revert the scan fusion if equivalence fails, memory grows materially, large-population
  improvement is below the threshold or representative small workloads regress materially. Keep
  reusable measurement evidence without claiming an unobserved runtime benefit.

## Measurement and investigation status

Untouched production baseline compiled in Release with a 2 GiB compiler GC heap cap and analyzers
disabled after an initial compiler exit 137. Three exploratory samples after two warmups measured
median full-call durations of 311.11 ms / 901.84 ms / 4,275.70 ms at 50,000 / 500,000 / 2,000,000
clean rows. Median total process allocation was approximately 56.4 / 562.2 / 2,262.4 MB. These
exploratory runs establish workload cost before the edit; the later matched comparison is the
acceptance evidence below. These exploratory observations are not pooled with the controlled
comparison because affinity and tiered-compilation settings differ. They include retention and real history append, with exact result and reopened
evidence checks. Source is generated and hashed before timing on tmpfs, not physical SSD storage.

## Separate cancellation correction discovered by regression

The first focused run against untouched baseline code executed **47 tests: 46 passed, one failed,
zero skipped**. The new in-scan cancellation test exposed an existing receipt defect: `ScoreAsync`
chooses `Blocked`, but its error issue has `IsBlocking=false`. The current canonical validator
therefore throws `ArgumentException: Blocked requires at least one blocking error issue` before
it can retain/return that receipt. The expected Blocked assertion was retained, not weakened.

The minimal correction sets `IsBlocking = blocked` on the existing failure issue. Ordinary Failed
receipts keep false. This related reliability correction is isolated from scan fusion in commit
[`5c213755`](https://github.com/rodoHasArrived/Meridian-main/commit/5c213755b4eb674ca35984d2e05d874eac0a57cd).
The expanded focused run after that correction executed **51 tests: 51 passed, zero failed,
zero skipped**. The original 47-test failure remains part of the baseline record. This correction
is not a performance gain or a monetary calculation change. Full-call successful benchmark
comparisons retain the original `origin/main` baseline assembly.

## Completed implementation and controlled measurements

The production consumer now calls `CalculateSequenceQualityAsync` once for consistency and
continuity. Completeness still counts physical lines independently. Each observer owns its failure
state: a failed consistency logger/sequence set does not disable continuity, and the reverse also
holds. The original continuity-only scan remains an exceptional recovery path after integrity when
a shared read/parse failed; partially computed continuity is never published in that case. No new
cache, input buffer, persistent index, worker pool, financial formula, provider normalization or
production setting was introduced.

The dedicated `Meridian.DataQuality.Probe` follows the repository's existing narrow-probe pattern,
references real Storage and links the existing 10 ms `ResourceProbe`. It avoids the large main
benchmark graph and its active #5040 Program changes. Every operation copies/hashes a snapshot,
computes the original six dimensions, appends through the real `FileQualityTrendStore`, then
publishes the score. An independent closed-form fixture oracle checks exact dimensions, weights,
issues, overall score and terminal state; retained input hash/length and one reopened durable
history evaluation are checked after timing. Invalid/missing observations are retained in the
snapshot rather than discarded to improve speed.

### Method and environment

- Debian GNU/Linux 13 x64; virtualized AMD EPYC 9V74; approximately 9.7 GiB host memory, shared
  with other work. SDK 10.0.100, runtime 10.0.0, Release. The recorded available CPU affinity was
  nine CPUs; both variants were pinned to CPU 0 and 1 and used `DOTNET_PROCESSOR_COUNT=2`.
- Both variants used server GC, `DOTNET_TieredCompilation=0` and a 512 MiB GC heap cap. These are
  controlled experiment settings, not proposed application settings. Compiler limits were separate.
- Source generation/hash warmed the filesystem. Controlled fixtures lived on `/dev/shm`, a tmpfs;
  exploratory fixtures used `/tmp`, also tmpfs. This is not a cold-cache, SSD, Windows, application
  startup, power-loss durability or production-capacity result.
- Five cases, two fresh-process blocks per variant/case, two warmups followed by seven measured
  repetitions per block. Execution order was baseline/candidate, then candidate/baseline. Thus
  each displayed median summarizes fourteen observations from two processes, not fourteen
  independent process launches. Medians/ranges/standard deviations/CV are descriptive; no p95 or
  significance claim is made. No forced GC occurred between official performance observations.
- Service construction, fixture generation, verification/reopen and cleanup are outside the timed
  public call. Snapshot copy/hash, all scoring and durable history append are inside. Process CPU
  and allocation include sampler activity; sampled peaks are not exact maxima. Prior operations
  affect GC/residency. Every operation uses a fresh history store, so growing-history audit cost
  is explicitly unmeasured.
- Original compiled baseline Storage was preserved before any production edit. A single compiled
  probe, unchanged Contracts/dependencies and identical runtime/deps configuration were preserved
  in two output directories, with only baseline versus candidate Storage selected. Runtime SHA256
  and MVID identities are retained in every result. Candidate source-file hashes are recorded in
  `environment.json`; production source bytes predate the candidate assembly build.
- One candidate process in the first 500k round was killed with exit `-9` under host memory
  pressure. The incomplete pair remains under `interrupted/` and is excluded wholesale from the
  comparison. After removing this task's disposable package archives, foreign-platform native
  copies and abandoned fixture, the complete 500k mirrored comparison was restarted. No slow
  successful samples were trimmed. No source or runtime setting changed during that recovery.

### Full public-call results

Durations are milliseconds; allocations are decimal MB (`10^6` bytes). The measured operation
includes the retained evidence and durable history append.

| Rows / pattern | Baseline median ms | Candidate median ms | Time reduction | Baseline allocated MB | Candidate allocated MB |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1,000 clean | 7.018 | 2.984 | 57.48% | 1.781 | 1.401 |
| 50,000 clean | 189.109 | 106.916 | 43.46% | 56.413 | 37.607 |
| 500,000 clean | 1,823.536 | 1,033.302 | 43.34% | 563.609 | 372.226 |
| 500,000 mixed | 2,844.813 | 1,446.983 | 49.14% | 599.179 | 373.700 |
| 2,000,000 clean | 7,348.130 | 4,133.922 | 43.74% | 2,267.885 | 1,499.766 |

The large clean cases pass the predeclared 15% threshold in both ordering rounds: 500k improves
39.17% / 50.74%, and 2m improves 41.36% / 45.37%. The small control improves in both rounds, so its
regression rule is not triggered. Mixed 500k improves 50.35% / 45.63% with identical warning results.
The exact small-case percentage is less useful than direction because its duration is variable.

At two million rows the median reduction is **3,214.208 ms**. Dividing the fixed row count by the
same median durations gives approximately 272k versus 484k rows/second; this is a derived rate for
this scoring call, not streaming-ingestion capacity or an additional independent gain.

| Two-million-row resource | Baseline | Candidate | Interpretation |
| --- | ---: | ---: | --- |
| Process CPU, median | 10,769.824 ms | 6,263.004 ms | 41.85% less CPU time per call |
| Process allocation, median | 2,267.885 MB | 1,499.766 MB | 768.118 MB / 33.87% less cumulative allocation |
| GC pause, median | 238.273 ms | 147.000 ms | 38.31% less recorded pause time |
| Gen 0 collections, pooled median | 427.5 | 275.5 | Fewer collections; median can be fractional |
| Sampled managed peak, median | 174.792 MB | 173.537 MB | Essentially unchanged; allocation is not live memory |
| Sampled RSS peak, median | 233.144 MB | 261.933 MB | 28.789 MB / 12.35% higher; separate diagnostic below |
| Highest observed sampled RSS | 285.250 MB | 290.578 MB | 5.329 MB / 1.87% higher |
| Retained bytes, median | 206,891,319 | 206,891,319 | Same source snapshot size; receipt timestamp sizes vary slightly |

Measured two-million-row latency ranges are 6,532.164–8,468.383 ms baseline and
3,513.121–4,869.331 ms candidate. All five cases have raw observations and dispersion in
[comparison.json](../../benchmarks/results/runtime-quality-2026-12-29/comparison.json).
The source is 206,888,896 bytes at two million clean rows and its exact digest is verified in every
sample. No SQL workload is involved in this file-backed operation; no query/index improvement is
claimed.

### Memory diagnostic and acceptance disposition

The diagnostic source was subsequently whitespace-formatted and rebuilt; no executable logic or
production assembly changed. The recorded diagnostic binary identities identify the actual runs.

The original **+12.35% median sampled RSS** observation remains in the performance results.
Overlapping ranges alone were not treated as proof of neutrality. A separate
`Meridian.DataQuality.MemoryProbe` reused the exact baseline/candidate production assemblies,
fixture/oracle, affinity and runtime settings. Four mirrored process blocks used two warmups and
four operations each. It captured RSS, managed memory, last-GC heap/committed/fragmented bytes
before scoring, after scoring and after verification/cleanup. Only after all operations and fixture
cleanup did it force full collections; those collections are outside the workload and do not alter
or replace the official performance observations.

| Diagnostic measure, decimal MB | Baseline | Candidate |
| --- | ---: | ---: |
| Median RSS before scoring | 205.179 | 184.844 |
| Median RSS immediately after scoring | 214.630 | 185.022 |
| Median RSS after verification/operation cleanup | 214.639 | 185.031 |
| Median committed heap after cleanup | 110.105 | 110.434 |
| Median managed memory after cleanup | 60.987 | 62.842 |
| Sampled RSS peak, pooled median | 244.410 | 239.804 |
| Highest sampled RSS | 284.975 | 279.519 |
| Highest sampled managed memory | 175.976 | 203.139 |
| Live managed memory after final full GC, two processes | 0.526 / 0.480 | 0.505 / 0.477 |

Diagnostic RSS round directions oppose (+14.91% / -14.83%); the candidate's 203.139 MB managed
peak is transient and falls on the following operation. Final committed pages and resident memory
also vary by process; forced collection does not promise immediate OS page release. This supports
collector/residency timing as an explanation, but does not establish RSS or transient-peak neutrality.
The raw diagnostic and [summary](../../benchmarks/results/runtime-quality-2026-12-29/memory-comparison.json)
remain separate from the official matrix.

**Disposition:** retain the optimization as a draft. The declared time/small-control gates pass;
financial/evidence equivalence passes the selected scenarios; the existing single sequence set is
not supplemented by another population-sized structure, and the diagnostic finds no enduring
row-sized retention. Measured transient working sets remain bounded in these 512 MiB managed-heap
experiments. The resident/transient-memory criterion is qualified, not silently redefined as
allocation alone: original RSS increased, a diagnostic managed peak increased, and production
workstation capacity remains a review requirement. Do not label this an unconditional memory
improvement or production release approval. Revert the combined scanner if representative deployment
measurements establish material capacity loss, sustained growth or correctness drift; retain the
independent probes and separately corrected cancellation receipt.

### Verification, limitations and overlapping work

The focused final candidate run executed **51 tests: 51 passed, zero failed, zero skipped**. Its
31 new cases use independently calculated examples and real history storage, including:

- Physical versus nonblank counters, empty/blank/malformed input, missing versus zero, case
  sensitivity, invalid roots/types, duplicate JSON properties, negative/decreasing and Int64 extremes.
- Exact six-dimension weights/order/issues, duplicate/gap floors and separately failing observers.
- Concurrent provider inputs, source correction, old retained snapshot reopening and identity hashes.
- Corrupt history append refusing publication while retaining the prior successful cache value.
- Cancellation during an actual scan returning a valid blocked receipt, retaining the input and
  terminal outcome, releasing the file handle and withholding a partial successful score.

Existing trend-calculation and chain/recovery tests supplement the new cases. Independent source
review found and resolved the observer-isolation and exceptional-retry concerns. It is AI critique,
not independent human approval. The ruleset's illustrative 0.95 accuracy, 50k expected count and
checksum-presence scoring are unchanged; this work does not certify those rules as financial
validation of real market prices.

The complete Storage test attempt executed **1,428 cases: 1,426 passed and two failed with
OutOfMemoryException while constructing existing long/multibyte replay fixtures**. Larger-heap
retries and a targeted retry crashed the test host; an aborted run reporting some passed tests is
not a green suite. These environment limitations remain explicit. The selected 51-case run is green;
full hosted validation is still required. No full solution/analyzer-enabled gate, native Windows
interaction, browser interaction, PostgreSQL execution or physical-disk durability test is claimed.
Thirteen PostgreSQL-gated cases in two additional classes were identified by the conservative
reference heuristic after changing test compile ownership; they were not executed or counted as
passing. No live accounts, providers, trading environments or production databases were used.

The initial 31 open PRs were checked by filename at publication preparation. None edits the selected
DataQualityService implementation. Same-Storage-project overlap exists with #4800, #5013, #5017,
#5040, #5046, #5047, #5050, #5062, #5063, #5066, #5067, #5068, #5069 and #5070. The Storage README
also overlaps #5013, #5063 and #5067. The filename cache cannot prove cross-PR semantic compatibility;
no overlapping open PR branch was merged directly. #5040's scheduled arrivals/retained-history/Security Master/ledger experiments,
#5051's currency formatters, #5046's reconciliation work and active recovery/Parquet/WAL changes were
not reimplemented. The current baseline already includes prior report indexing, immutable replay
inputs, bounded backfill workers and parser disposal improvements.

After integrating current main, all **26 then-open PRs** were rechecked by filename. None edits
DataQualityService. Current same-Storage-project overlaps are #4800, #5013, #5017, #5040, #5047,
#5050, #5066, #5067, #5068, #5072 and #5073. The earlier cache remains historical evidence;
the final push-readiness check and PR body use the refreshed set. No pull request was merged,
approved or promoted out of draft by this work.

Remaining scale limits include the existing unique-sequence HashSet, retained-history full-chain
audit cost and the source-confirmed unmeasured opportunities below. No global financial cache,
reduced validation, journal arithmetic change or new distributed infrastructure is proposed.

## Current source coverage across the investigative passes

Three independent source-investigation passes were reconciled against the freshly fetched checkout.
These are source findings, not measured application-wide latency or capacity results.

| Pass | Current owner and existing mechanism | Outcome |
| --- | --- | --- |
| A Startup | `SharedStartupBootstrapper`, `StartupOrchestrator`, `RuntimeReadinessService` already record phases/probes. | APP-01/02; outer readiness and Windows first interaction unmeasured. |
| B Dependency/init | `DatabaseStartupPlan` checks dependency order; configuration preparation retains recovery and generation semantics. | APP-01/02; no speculative DI lifetime or readiness changes. |
| C Database | Current scoped ledger/account readers and merged PostgreSQL reconciliation batching. | ST8/F06; no new query-plan/index claim. |
| D Storage | Retained quality snapshots, complete quality-history chain validation, indexed archive search. | ST1/2/3/4/6; preserve every retained record. |
| E Historical data | `HistoricalBackfillService` now admits from a sorted array through bounded workers. | Earlier task-per-symbol lead is completed; provider fixes remain separate. |
| F Streaming | `EventPipeline` has batch/reservation/trace-link reuse and durable backpressure; durable probes already exist. | ST5; existing pipeline benchmarks retained. |
| G Memory | Duplicate JSON materialization, queued archive tasks and cache cardinality. | ST1/2/3/5/6; allocation is measured only for the selected scoring workload. |
| H Research/backtesting | `StudyReplayInputs` shares bounded immutable inputs; batch engines still queue tasks per grid entry. | F02; exact-file overlap with #4800 makes coordination necessary. |
| I Financial calculations | Existing indexed lot/curve/report calculations already remove prior measured costs. | F05/06; no decimal arithmetic changes selected. |
| J Portfolio/ledger | Cash-transfer graph and scoped valuation/retained-run readers. | F01/04/06; journal integrity and posting policy untouched. |
| K Reporting | Trial-support and journal-position joins are already indexed; reporting source pages already bounded individually. | F07 concerns complete discovery accumulation, not missing per-page limits. |
| L Cache invalidation | Explicit authority/scope generations in web reads and sealed study inputs. | ST5/F03/06/APP-07 require complete scope/revision identity; selected change adds no cache. |
| M Async/cancellation | Existing file streams and quality terminal-receipt contract. | ST1/2/F02/APP-06; in-scan cancellation covered by new synthetic scenarios. |
| N WPF | Dense-table support exists; posted-history collection population still notifies per row. | APP-04; no Windows runtime timing claimed. |
| O Web | Dense virtualization, scoped stale-response rejection and visibility-aware workstation refresh already exist. | APP-03/05/06/07; no browser timing claimed. |
| P Background coordination | Maintenance admission and analytical concurrency have separate limits. | ST7; reuse #5040 offered-arrival work before changing priority policy. |
| Q Scalability/resource bounds | File/task/sequence populations and retained-history growth remain relevant limits. | ST1/2/4/5/6/F02/F07; no distributed infrastructure proposed. |
| R Observability | Startup/readiness logs, durable pipeline probes and bounded resource sampler already exist. | APP-01 and selected full-operation probe; no new production metric cardinality. |
| S Architectural subtraction | Repeated parse/scan, copied JSON and per-request repeated filters. | ST1/3/6/F05; remove work before adding state. |
| T Regression protection | Existing benchmark runner and scenario-owned test projects. | Extend actual scoring probe plus deterministic behavior tests; no CI stopwatch thresholds. |
| U Integrated reuse | Immutable input evidence can support both sequence analyses within one invocation. | ST1 selected for measurement; authoritative financial reuse remains scoped and deferred. |

## Opportunity portfolio

The following 22 distinct opportunities were rechecked at the pinned baseline. ST1 has completed
matched full-operation measurements, equivalence checks and the separate memory diagnostic above.
Performance effects for the other opportunities remain unverified hypotheses. Effort and maintenance
are relative estimates; each candidate requires a fresh overlap check and its own acceptance proof.

### Storage, database and streaming (ST1–ST8)

| ID | Workflow and source evidence | Proposed change and smaller alternative | Expected effect; status | Risks; effort / maintenance | Measurement; acceptance / rollback |
|---|---|---|---|---|---|
| ST1 | Large market-data quality evaluation; [DataQualityService][baseline-quality] `ScoreCoreAsync`, `CalculateConsistencyAsync` and `CalculateContinuityAsync` repeat parsing of one retained snapshot | Shared invocation-local streaming sequence analysis; smaller alternative is a measurement-only public-call probe with no production change. Fusing completeness is rejected for this batch; its separate scan remains | Implemented and measured: one fewer scan/parse per row; 43.74% lower median duration and 33.87% lower allocation at 2m rows. RSS/peak-memory limits are disclosed above | Exact score/error/line-count semantics, immutable evidence and cancellation; medium / low | Full ScoreAsync at 1k/50k/500k/2m plus independent adversarial oracle. Both declared timing criteria passed, with unchanged results/evidence; retain the qualified memory disposition and revert for future semantic or material resource regression |
| ST2 | Archive index rebuild; [StorageSearchService.RebuildIndexAsync][baseline-storage-search] materializes one async task per file, then semaphore-bounds active readers | Fixed worker population or existing `Parallel.ForEachAsync` pattern using `ParallelIndexers`; smaller fixed-sized batches | Queued task/waiter memory scales with workers instead of files; output/file-name populations still materialize. Timing unmeasured | Preserve all discovered files, last-good index, staged/readback proof, faults/cancel; small-medium / low | Real 1k/10k/50k files at fixed workers, allocations/RSS/time, failure and cancellation fixtures. Accept bounded scheduling and equivalent canonical counts/hashes; revert any publication or small-case regression |
| ST3 | Large index proof capture; `StorageSearchService.CaptureIndexSnapshot` canonical-JSON MemoryStream then `ToArray`, repeated for before/staged/readback | Hash exact used-buffer span; smaller alternative is already this one-copy removal. Incremental hashing only if much larger savings justify complexity | Removes one full canonical byte copy per capture; retained sort/serialization work remains. Unmeasured | Preserve byte order, path comparison, fields and separate independent readback; small / low | Canonical-hash differential fixtures with case/order/metadata extremes plus real rebuild allocation. Accept identical hashes and meaningful memory savings; revert any hash change. Do not sum ST2 and ST3 independently |
| ST4 | Selective warm storage search; `StorageSearchService.SearchFilesAsync` ensures an index then reenumerates the entire root, builds/sorts all matches and paginates | Query coherent published metadata snapshot with selective candidate lookup; smaller alternative one snapshot with exhaustive matching | Less directory I/O and candidate work on narrow searches; unmeasured | Appended/created/moved/deleted files, multi-dictionary snapshot coherence, sort/ties/counts/cancellation; medium-high / medium | 10k/100k indexed files, narrow and broad queries, concurrent mutation versus exhaustive oracle. Accept exact results and currentness with lower examined population; defer if invalidation cannot be proved |
| ST5 | Long-lived streaming with rotating symbols; `PersistentDedupLedger.ComputeEventKey` retains every source/effective-symbol/type prefix in `_prefixCache` | Bound only reconstructible prefix cache, compute exact prefix on overflow; smaller cardinality/memory measurement before changing policy | Bounds retained prefix strings at cost of miss allocation; normal hot-set benefit unverified | Keep exact semantic identity and case; never change committed dedup cache or pending claims; small-medium / low | Hot-set and rotating-tuple inputs, retained memory after GC plus throughput and existing durable dedup/recovery tests. Accept bounded memory without meaningful hot-path regression; reject if real cardinality does not justify it |
| ST6 | Large retained quality-history reads/appends; [QualityTrendStore.Persistence.ParseRecordsAsync][baseline-quality-history] loads all strings via `ReadAllLinesAsync`, parses DOM to classify schema, then deserializes same JSON | Stream lines while retaining all records needed for complete chain validation; smaller retain existing array but deserialize from parsed root where compatible | Remove raw-line array and duplicate parsing; does not remove full-chain validation cost. Unmeasured | Preserve legacy schema refusal, line numbers, full chain/head/tamper validation, pending-append recovery and process lock; medium / low-medium | 1k/10k histories and append/reopen/corruption fixtures. Accept lower allocations with unchanged audit/recovery behavior; never replace full audit with newest-link trust to claim equivalence |
| ST7 | Maintenance competing with foreground financial work; `MaintenanceScheduler.CanRunNowAsync` accepts resource requirements but checks only window/allowed operation/running-job count | Extend existing mixed-workload measurement with real maintenance work, then consider existing-owner resource deferral under explicit policy; smaller expose pressure/defer evidence only | Potential lower foreground tail latency; no observed contention or gain yet | Priority inversion, starvation, leases, progress, persistence/recovery; medium-high / medium-high | Reuse fixed offered-arrival work from #5040 after integration, compare same arrivals and jobs under CPU/memory/I/O pressure. Accept policy-supported latency benefit without delayed consequential work; revert starvation or recovery regression |
| ST8 | Legacy pending-payment listing; `PostgresBankingService.GetPendingPaymentsAsync` loads `GetAllPendingPaymentsAsync` then `SelectPending`; the newer company-scoped method already uses SQL predicates | Route a demonstrated remaining authorized consumer through scoped query; smaller instrument caller/query/row counts first | Fewer materialized rows only if legacy route remains material in an actual workflow; unmeasured, lower priority | Tenant/company/entity semantics, missing/void status and complete totals; medium / medium | Trace consumers, synthetic PostgreSQL with 10k/100k rows and actual EXPLAIN/BUFFERS. No index selected without plans/write-cost analysis. Defer if scoped route already covers practical consumers; revert any scope ambiguity |

### Financial workflows and research (F01–F07)

| ID / workflow | Source evidence and proposed optimization | Smaller alternative / expected effect | Risk, effort and maintenance | Measurement, acceptance and rollback |
|---|---|---|---|---|
| F01 Cash-transfer investigation | [CashTransferTracer.Components][baseline-cash-transfers] performs all-pairs joins inside exact-economics buckets although legs are already date sorted. Use moving date bounds before the unchanged predicate. | First add one deterministic skew fixture; optimize only graph construction. Expected fewer impossible comparisons for repeated amounts spread over time; no improvement expected for dense same-day buckets. | Medium financial risk because graph connectivity determines ambiguity; small implementation, low maintenance. Preserve pair iteration order, union ordering, typed/untyped rules, account/fund boundaries, currency, decimal equality, deduplication and stable leg identities. | Warm/cold-process full `Trace` at 1k/5k/20k observations, 5/30-day windows, uniform/skew/dense controls; retained output equivalence and independent small financial examples. Accept material latency improvement without higher meaningful memory/control-case cost. Revert any output or ambiguity drift. |
| F02 Large parameter sweeps | `Backtesting/BatchBacktestService.cs::RunBatchAsync` still creates one async task per grid entry, with a semaphore bounding only active engines. Reuse a fixed number of workers claiming original indexed jobs. Existing `StudyReplayInputs` already removes compatible repeated input preparation. | First profile queued task allocation for deliberately blocked executors; avoid changing input sharing. Expected pending state proportional to workers rather than grid count. | Medium/high lifecycle risk; medium effort and maintenance. Keep per-run engine/strategy state, ordered result slots, child journal scope, progress monotonicity, per-run error handling, exception observation, dependency cancellation and resource cleanup. Exact-file overlap with reference PR #4800. | 100/1k/10k parameter sets at concurrency 1/2/4; pause executor to measure retained state then release/cancel. Require same results/errors/progress semantics, no unobserved orphan task, bounded pending workers and lower allocation. Revert scheduling/cancellation/child-scope changes. |
| F03 Promotion history on bounded strategy pages | `Strategies/Services/StrategyRunReadService.cs::LoadPromotionLookupAsync` loads all promotion records even for a history page capped at 500. `Strategies/Storage/JsonlPromotionRecordStore.cs::LoadAllAsync` holds an authority lock while parsing and validating the entire append-only history. Consider a scoped read contract with revision-aware derived lookup. | Add lock-hold and read-byte instrumentation first; a request-scoped projection can reduce result materialization but will not remove source validation costs. Expected lower read work and writer interference only if full validation is safely preserved or an established retained checkpoint is used. | High authority/invalidation risk; medium/high effort, recurring index/recovery maintenance. Latest-decision precedence, invalid-record warnings, append locking and first-decision reservation must remain. No cache that substitutes for authority checks. | 1k/10k/100k promotions with 50-run pages, concurrent append, restart, duplicate/corrupt records and changed history. Require same promotion states and validation, bounded requested results, measurable reduction in lock hold and bytes. Revert stale decisions or weaker validation. |
| F04 Individual run cash-flow read | `Strategies/Services/CashFlowProjectionService.cs::GetAsync` enumerates `GetAllRunsAsync` for one ID. `StrategyRunStore.GetAllRunsAsync` sorts/materializes every retained run. Actual consumers include WPF `StrategyRunWorkspaceService`, the portfolio cash-flow endpoint and `StrategyRunContinuityService`. Introduce/reuse a projection-only point read after contract review. | Measure current point, first/middle/last-ID scan and the existing direct read. **Do not naively switch to `GetRunByIdAsync`: it hydrates archived ledger evidence that cash-flow projection does not use, unlike the all-runs snapshot path.** Expected removal of whole-index sort/copy while retaining history refresh. | Medium financial/authority risk; medium effort, low/medium maintenance. Preserve missing result, cancellation, current retained history, lookup equality and archive/error semantics. Endpoint authorization is a separate review question, not an optimization. | 100/1k/10k stored runs, archived and inline metrics, concurrent refresh, missing IDs, custom repositories using default fallbacks. Require identical cash entries/ladder/null states and reduced index traversal without added archive IO. Revert regressions or weakened validation. |
| F05 Instrument obligations timeline | [AssetOperationsReadService.BuildTermsObligationsTimeline][baseline-asset-operations] calls `FindActivity` for every projected flow. That helper repeatedly filters outgoing activity into a new array, then scans by date and exact amount; reconciliation and ledger matching add further repeated searches. Pre-filter once per invocation; consider ordered date/amount lookups only after measuring. | Move only the invariant outgoing-activity filter out of the flow loop. Expected fewer arrays and repeated scans, no global cache. | Medium financial risk; small/medium effort, low maintenance. Preserve first-match precedence, exact versus rounded predicates, refund exclusion, missing actual values, currency and reconciliation precedence. | 100/1k/10k cash flows with matched, unmatched, duplicate-date, refunds and corrected evidence populations. Full timeline equivalence plus independent expected receipts. Accept allocation and duration reduction with unchanged ordering/status/provenance. Revert evidence substitution. |
| F06 Bulk position valuation reads | `Application/SecurityMaster/Valuation/AssetPositionMarketValuationService.cs::ValueAsync` requests a security/book/date snapshot, then independently validates position, role, embedded economic state, retained definition and price evidence. Repeated calls for many positions of the same security/book/date can reload identical source populations. Explore invocation-local snapshot sharing or bounded batch reads at the service boundary. | Count store calls for a real batch consumer first; no current evidence proves this cost dominates. Preserve per-position validation and avoid a general authoritative-state cache. | High financial/scope risk; medium/high effort and maintenance. Snapshot is already security/book/date scoped, not an unbounded whole-book query. Keep duplicated-identity refusal, effective-date/version checks, owner/account scope, model precision, missing states, pricing receipts and correction visibility. | Thousands of positions grouped over few/many securities; stable and corrected source revisions. Require identical blockers and decimals, fewer actual reads, bounded memory and no cross-account reuse. Revert if freshness/authorization consistency cannot be bound. |
| F07 Reporting candidate discovery | `Reporting.ReadModels/ReportingIncomeComparisonService.cs::ListCandidatesCoreAsync` uses bounded source pages and batched governance reads, but enumerates every page and retains all eligible descriptions before returning. Add a genuinely bounded candidate-page contract for UI discovery, leaving complete export/analysis enumeration explicit. | Profile response size and time for the existing paged source first; request narrower eligible/report context when already supported. Expected lower first-page latency and client/server memory with large retained reporting history. | Medium/high workflow risk; medium effort/maintenance. Maintain scope evaluation, governance state, duplicate detection, stable ordering, continuation completeness, and explicit unavailable/partial states. No claim existing page reads are individually unbounded. | 1k/10k/100k retained runs with sparse eligible candidates, governance changes and scope switching. Require bounded first response, stable continuation, parity of fully traversed results and complete exports. Revert hidden omitted candidates or inconsistent authority. |

### Application, desktop and browser (APP-01–APP-07)

### APP-01 — Attribute startup readiness to actual phases

- **Workflow/evidence:** Application launch and diagnosis. [DatabaseStartupPlan.EnsureReadyAsync][baseline-database-startup] awaits eight core module steps without per-step timing; [StartupOrchestrator.RunAsync][baseline-startup-orchestrator] includes process lifetime in mode execution. [RuntimeReadinessService.EvaluateAsync][baseline-readiness] already supplies current probe timing. This is a verified observability gap, not a demonstrated slow startup.
- **Proposal:** Extend the existing process launch/readiness measurement and record bounded module-step durations, keeping success/failure/cancellation distinct. Reuse existing logs/receipts and the workflow infrastructure from #5040. **Smaller alternative:** measure launch-to-ready and first authorized synthetic API response without production instrumentation first.
- **Expected effect:** Preventive attribution and reproducible baseline; no runtime gain claimed.
- **Risk/effort/maintenance:** Medium / medium / low-medium. Readiness must not advance until all required migration, authorization, tenancy, and schema gates pass. Step names must be a fixed module population, never account or query labels.
- **Measurement:** Repeated fresh processes; record filesystem cache state separately from process-cold state, actual runtime/GC settings, peak RSS and first useful response. Include first-run schema, already-provisioned schema, failure and cancellation fixtures. Native WPF first interaction remains Windows-only.
- **Acceptance/rollback:** Every completed or failed step is attributable, process lifetime is never presented as startup duration, existing refusal/cancellation outcomes are unchanged, and diagnostics overhead is measured. Withdraw instrumentation with material overhead or unbounded labels. Existing `DatabaseStartupPlanTests`, `HostStartupLifecycleTests`, `SupportedPostureStartupIntegrationTests`, and `RuntimeReadinessServiceTests` are the regression owners. Use structural assertions, not CI stopwatch thresholds.

### APP-02 — Reuse only a proven-compatible bootstrap configuration read

- **Workflow/evidence:** Cold application launch. `Composition/Startup/SharedStartupBootstrapper.cs::RunAsync` calls `LoadConfigMinimal`, `LoggingOptions.FromJsonFile`, and later `ConfigurationService.LoadAndPrepareConfig`. Multiple reads are visible; their share of total startup cost is unmeasured. This repeats an unresolved December 10 hypothesis, not a newly discovered defect.
- **Proposal:** If measurements justify it, reuse one immutable validated configuration generation across the minimal/logging/full preparation phases that have identical recovery and override rules. **Smaller alternative:** retain production behavior and instrument file-read/parse counts.
- **Expected effect:** Fewer reads and parses, likely modest for ordinary local configuration.
- **Risk/effort/maintenance:** Medium financial/operational risk, medium effort and maintenance. Last-known-good recovery, defaults, environment and CLI precedence, secret handling, log configuration and mid-bootstrap file replacement must remain correct. DI registrations are not themselves proof of eager service activation.
- **Measurement:** Normal and supported large configuration fixtures, warm/cold process launches, allocation/read counts, invalid/missing configuration and generation change during startup; compare effective config and logged state.
- **Acceptance/rollback:** Meaningful launch reduction beyond variability, identical effective configuration and refusal/recovery results. Revert on generation mismatch, loss of recovery, or negligible benefit. Do not cache authoritative mutable configuration globally.

### APP-03 — Eliminate duplicate historical indicator preparation

- **Workflow/evidence:** Switching symbol/timeframe or typing chart comparisons. `src/Meridian.Ui/dashboard/src/components/meridian/historical-chart.view-model.ts` creates an exact `candlestickIndicatorKey` every render, passes closes to `useOffThreadCompute`, and supplies `undefined` precomputed values while the worker key lags. `buildCandlestickChartViewModel` then invokes SMA/Bollinger/RSI fallback paths synchronously. `src/Meridian.Ui/dashboard/src/lib/perf/off-thread-compute.ts::wrapComputeWorker` retains one promise per submitted input without coalescing. Duplicate work and unbounded pending population under arbitrarily rapid input are source-confirmed; practical impact at supported bar counts is unmeasured. Previously identified as a deferred opportunity.
- **Proposal:** Memoize the key with the immutable close array and allow at most current plus latest pending pure computation, with honest computing state and a correct failure fallback. **Smaller alternative:** memoize only exact-key computation, measure normal workload, and stop if the savings are noise.
- **Expected effect:** Fewer array scans, fewer duplicate indicator calculations, smaller worker backlog. Include serialization/clone and worker lifecycle cost.
- **Risk/effort/maintenance:** Medium risk/effort/maintenance. Preserve every output value, null warm-up, equal-length correction identity, negative zero, chronological order, and no stale overlay. A pending old financial overlay cannot be displayed as current. Worker disposal's pending promises are a separate lifecycle issue to address explicitly if this component is selected.
- **Measurement:** Supported timeframe populations before large stress fixtures; rapid symbol/timeframe changes with a deliberately slow worker; compare computation counts, main-thread tasks, clone bytes, backlog and exact final outputs in worker/synchronous/failure modes.
- **Acceptance/rollback:** No normal-path duplicate compute, bounded outstanding work, same current financial visuals and corrected-input behavior, measurable interaction benefit. Revert stale results, hidden error states or negative net benefit. Existing `historical-chart.view-model.test.ts`, `historical-chart.test.tsx`, and `off-thread-compute.test.tsx` own coverage. Do not infer browser responsiveness from Node math timings alone.

### APP-04 — Batch posted-ledger presentation notifications

Current governance pauses WPF expansion under `DEC-UI-LANE-004`. This is a conditional deferred
investigation for a reproduced responsiveness defect or a resumed lane, not new parity work.

- **Workflow/evidence:** Opening a large account posting history or changing trial-balance basis. `src/Meridian.Wpf/ViewModels/PostedLedgerViewModel.cs::LoadAccountPostingsAsync` clears and adds one `ObservableCollection` item per posting; `ProjectTrialBalance` likewise adds each row. `Workstation/ViewModels/Base/BatchedObservableCollection.cs::ReplaceAll` already supports a single reset. This is a known unresolved hypothesis; actual Windows UI impact is unmeasured.
- **Proposal:** Construct identical display rows and publish them using the existing batched collection, after the final current-account/period guard. **Smaller alternative:** batch AccountPostings only.
- **Expected effect:** One collection reset in place of N add notifications. Query, formatting and retained-row memory costs remain.
- **Risk/effort/maintenance:** Medium risk, small-medium effort, low maintenance. Preserve exact amount strings, ending balance, currency and dimensions, complete ordered history, selection clearing, keyboard/focus and stale-selection checks. Do not present a truncated table as complete.
- **Measurement:** Native Windows 1k/10k/50k synthetic posting histories; dispatcher time, input latency, first complete render, notification count and peak working set. Test helper counts on Linux are not UI speed evidence.
- **Acceptance/rollback:** Identical rows/totals/order, bounded notifications, measured Windows improvement and intact selection/focus/scroll behavior. Revert interaction or financial presentation regressions. Use `PostedLedgerViewModelTests`, `PostedLedgerBasisArrivalTests` and actual desktop interaction.

### APP-05 — Bound large-table transformation work beyond DOM virtualization

- **Workflow/evidence:** Search/filter and column configuration in large financial tables. `src/Meridian.Ui/dashboard/src/components/meridian/table-workbench.tsx` scans loaded rows for `hideWhenEmpty` on each render; filtering/sorting is memoized but still scans the loaded population per changed search. `ui-kit-primitives.tsx` bounds mounted rows, not loaded rows. The work is visible; production dominance is unmeasured.
- **Proposal:** At a demonstrated large-table consumer, reuse immutable-data derived column emptiness and/or the existing server-paged positions contract with server filtering. **Smaller alternative:** memoize only column-emptiness derivation with correct data/schema dependencies, retaining current query API.
- **Expected effect:** Lower repeated JavaScript work; server paging can reduce payload and memory but changes a larger boundary.
- **Risk/effort/maintenance:** Medium risk, small-medium effort for local memoization versus high effort for API paging, low-medium maintenance. Preserve missing-versus-zero visibility, full export, query sorting, selected-row identity, filter counts, tenant scope and corrections. Do not double-count DOM or formatter gains already present.
- **Measurement:** Browser trace at 1k/10k/50k loaded rows, stable and changing row identities, empty-column schema changes and full export; separate network bytes, transformation and rendering.
- **Acceptance/rollback:** Exact displayed population/totals and export, lower measured interaction cost without stale derived data. Revert if ordinary sizes regress or a scope/schema/correction yields stale visibility. Existing table-workbench and virtualization tests provide structural regression coverage.

### APP-06 — Prevent slow execution-notification snapshots accumulating behind SSE

- **Workflow/evidence:** Shell notifications while connected to an execution account. `src/Meridian.Ui/dashboard/src/hooks/use-notification-center.ts` execution effect starts a snapshot request every 30 seconds and keeps an EventSource. A shared abort controller and request/stream versions reject stale output, but no in-flight admission, per-request timeout, or document-visibility gate bounds this branch. The adjacent inbox implementation already has single-flight admission and a 15-second timeout, and `usePolledRead`/`useVisibleInterval` provide patterns. This is a source-confirmed missing bound; actual load is unmeasured.
- **Proposal:** Reuse single-flight/timeout/visibility mechanics for the execution snapshot branch while retaining an explicit snapshot refresh that detects denied access even if the stream is quiet. **Smaller alternative:** single-flight only, with unchanged 30-second cadence and stream semantics.
- **Expected effect:** At most one snapshot request per branch during a slow server, fewer hidden-tab requests. Ordinary successful 30-second polls may show no meaningful latency gain.
- **Risk/effort/maintenance:** Medium risk, low-medium effort/maintenance. Preserve account-switch cancellation, 401/403 immediate clearing and stream close, snapshot-versus-stream version ordering, reconnect and current notification retention. Do not eliminate access rechecks merely because SSE is connected.
- **Measurement:** Deterministic deferred HTTP responses crossing multiple poll ticks, stream updates between request and response, hidden/visible transitions, refusal, disconnect and account change. Measure request counts/concurrency and then server resource cost under multiple browser sessions.
- **Acceptance/rollback:** Concurrency never exceeds one, stale snapshots never replace newer stream content, refusal still clears immediately, recovery remains timely; no fragile wall-clock assertion. Revert loss of access awareness, stale account data or worsened recovery. Existing `use-notification-center.test.ts`/`.test.tsx` and shared polling tests are the owners.

### APP-07 — Measure duplicate same-scope refresh work across browser lanes

- **Workflow/evidence:** A manual workspace refresh overlaps a portfolio/trading poll. `src/Meridian.Ui/dashboard/src/hooks/use-workstation-data.ts::readBatch` assigns ownership per dataset then launches `Promise.allSettled`; per-lane busy-drop prevents same-lane overlap and ownership discards superseded responses, but does not by itself coalesce already-issued same-dataset reads across lanes. Scope changes, authority changes and session quarantine are already explicit. Additional duplicate work remains a hypothesis requiring a trace.
- **Proposal:** If tracing demonstrates repeated identical active reads, share only a scoped in-flight read keyed by complete request/authority identity, preserving independently cancelable consumers. **Smaller alternative:** prevent a polling lane from starting a dataset currently owned by a compatible manual refresh; no response cache.
- **Expected effect:** Lower API/query load during refresh overlap, without long-lived financial-state caching.
- **Risk/effort/maintenance:** High authorization/cancellation correctness risk, medium effort/maintenance. Session/operator, authority revision, account/fund, current request generation and query identity must be represented. Denied/stale/missing information and partial failures remain distinct. Cancellation of one reader cannot falsely certify another.
- **Measurement:** API request counters for simultaneous manual/poll refresh, slow responses, scope/role/operator switch and 401/403. Verify current evidence and freshness timestamps exactly and profile API work avoided.
- **Acceptance/rollback:** Demonstrated duplicate requests reduced with identical security and partial-state outcomes, no retained sensitive result cache. Revert any access-boundary or cancellation ambiguity. The extensive `use-workstation-data.test.ts` suite should be extended rather than replaced. Rank below directly measured server workloads because current source already carries strong protections.

## Integrated priorities and selected implementation scope

The ranking combines the three investigative passes and the current measured baseline. It weighs
the repository's W15 outcomes, demonstrated workload cost, potential resource bounds, confidence,
implementation effort and financial risk. Only ST1 has newly measured full-operation baseline cost;
the other five priorities are evidence-backed investigations whose performance benefit is unmeasured.

| Rank | Opportunity | Basis for priority and next decision |
| --- | --- | --- |
| 1 | **ST1 — Combined retained-snapshot sequence analysis** | The selected full operation takes a median 4,275.70 ms and allocates about 2,262.4 MB at 2 million clean rows in the exploratory environment. The two independent JSON scans are confirmed in source. Sharing invocation-local analysis removes work without a new cache, changes no monetary arithmetic and has low recurring maintenance. Retain the optimization only if matched large and small comparisons satisfy the contract above. The controlled comparison measures 43.74% lower time and 33.87% lower allocation at 2m rows; memory is qualified as described above. |
| 2 | **F01 — Bound cash-transfer graph comparisons by date** | Directly supports reconciled holdings, a leading W15 outcome. The sorted exact-economics buckets still compare impossible date pairs, so sparse repeated-amount histories offer a credible consequential scaling target. Measure full Trace with dense controls before editing. Small implementation and low maintenance are balanced against medium financial risk: ambiguity and graph ordering must remain identical. |
| 3 | **ST2 — Bound archive-index scheduling** | Task creation currently scales with discovered files although active readers are bounded. Fixed workers could reduce queued state on ordinary hardware with relatively low maintenance. Measure realistic directory populations and retained task memory first; publication, complete discovery, cancellation and recovery equivalence determine acceptance. Runtime benefit is unmeasured. |
| 4 | **ST6 — Remove duplicate retained-history materialization** | Quality-history growth can become the remaining cost after ST1 because every append/reopen preserves complete chain validation. Streaming input and avoiding duplicate parsing can remove allocations without weakening that audit. Measure growing histories separately from the selected fresh-history fixture. Medium implementation effort and recovery risk require corruption/restart evidence before any change. |
| 5 | **F05 — Reuse invocation-local outgoing activity filtering** | A visible repeated filter and allocation sits inside instrument cash-flow matching, relevant to books and financial evidence. Moving only that invariant preparation is a smaller, lower-maintenance experiment than a new date/amount index. Measure whole timelines and retain first-match, exact-amount, missing-information and provenance semantics; financial risk remains medium and benefit unmeasured. |
| 6 | **APP-01 — Attribute process readiness and module initialization** | This is a verified measurement gap that can distinguish actual startup work from process lifetime before speculative deferral or DI changes. Reuse existing phase/probe diagnostics and benchmark infrastructure; require bounded labels and measured instrumentation overhead. It is preventive performance capability, with no runtime speed claim. |

F02 remains a credible resource-bound candidate, but exact-file overlap with #4800 requires
coordination before implementation. APP-03 needs browser traces at supported chart populations;
source-level duplicate work alone does not establish interaction impact. APP-04 remains deferred
under the paused WPF lane, and this Linux environment supplies no native Windows responsiveness
evidence. The higher-risk authoritative cache and scope proposals remain hypotheses, with their
explicit rejection criteria in the portfolio.

The coherent selected batch is the full-operation quality probe, deterministic equivalence and
retention tests, and the combined consistency/continuity scan. The existing cancellation-receipt
defect has its own correction commit. Completeness scanning, retained-history validation, financial
formulas and cache policy are outside the optimization. A measurement-only probe with unchanged
production scoring is the smaller fallback if the candidate fails its acceptance criteria. The
matched candidate comparison, memory diagnostic and selected regressions are complete.
Hosted full-suite validation and independent human review remain required before landing.

## Exact validation and reproduction

All commands ran from the repository root unless otherwise stated. Environment paths identify this
session's SDK/cache, not required installation locations. The retained [validation ledger](../../benchmarks/results/runtime-quality-2026-12-29/validation.json)
contains actual TRX outcomes/counters and hashes, including failed/aborted attempts.

```bash
export PATH=/workspace/scratch/230a3e501dfc/dotnet:$PATH
export DOTNET_ROOT=/workspace/scratch/230a3e501dfc/dotnet
export NUGET_PACKAGES=/tmp/meridian-e5f3e13592d7/nuget
export DOTNET_PROCESSOR_COUNT=1
export DOTNET_GCHeapHardLimit=0x20000000

GIT_SSL_CAINFO=/opt/codex/browser-runtime/acs-proxy-ca-bundle.pem git fetch --depth=1 origin main

dotnet build src/Meridian.Storage/Meridian.Storage.csproj -c Release --no-restore --no-dependencies -m:1 -p:MeridianBuildIsolationKey=runtime-perf-baseline -p:UseSharedCompilation=false -p:RunAnalyzers=false
dotnet build tests/Meridian.Storage.Tests/Meridian.Storage.Tests.csproj -c Release --no-restore --no-dependencies -m:1 -p:MeridianBuildIsolationKey=runtime-perf-baseline -p:UseSharedCompilation=false -p:RunAnalyzers=false -p:CreateHardLinksForCopyFilesToOutputDirectoryIfPossible=true
dotnet build benchmarks/Meridian.DataQuality.Probe/Meridian.DataQuality.Probe.csproj -c Release --no-dependencies -m:1 -p:MeridianBuildIsolationKey=runtime-perf-baseline -p:UseSharedCompilation=false -p:RunAnalyzers=false -p:CreateHardLinksForCopyFilesToOutputDirectoryIfPossible=true
dotnet build benchmarks/Meridian.DataQuality.MemoryProbe/Meridian.DataQuality.MemoryProbe.csproj -c Release --no-dependencies -r linux-x64 -m:1 -p:AppendRuntimeIdentifierToOutputPath=false -p:MeridianBuildIsolationKey=runtime-perf-baseline -p:UseSharedCompilation=false -p:RunAnalyzers=false -p:CreateHardLinksForCopyFilesToOutputDirectoryIfPossible=true

dotnet test tests/Meridian.Storage.Tests/Meridian.Storage.Tests.csproj -c Release --no-build --no-restore -p:MeridianBuildIsolationKey=runtime-perf-baseline --filter 'FullyQualifiedName~DataQualityScoringTests|FullyQualifiedName~QualityTrendCalculationTests|FullyQualifiedName~QualityTrendStoreTests' --logger 'trx;LogFileName=quality-candidate-focused.trx' --results-directory /tmp/meridian-e5f3e13592d7/test-results/candidate

dotnet test tests/Meridian.Storage.Tests/Meridian.Storage.Tests.csproj -c Release --no-build --no-restore -p:MeridianBuildIsolationKey=runtime-perf-baseline --logger 'trx;LogFileName=storage-candidate-full.trx' --results-directory /tmp/meridian-e5f3e13592d7/test-results/candidate
```

| Validation | Actual result |
| --- | --- |
| Original baseline production dependency build | First compiler exit 137; retry with 2 GiB cap and analyzers disabled passed, 0 errors / 1,074 existing documentation warnings |
| Candidate Storage Release build | Passed, 0 errors / 39 existing documentation warnings |
| Candidate Storage.Tests Release build | Passed, 0 warnings / errors |
| Both dedicated probe projects | Passed, 0 warnings / errors; memory probe rebuilt after whitespace-only formatting |
| Original baseline focused tests | 46 passed / 1 cancellation-receipt failure / 0 skipped |
| Receipt correction focused tests | 51 passed / 0 failed / 0 skipped |
| Final candidate focused tests | 51 passed / 0 failed / 0 skipped |
| Full Storage suite at 512 MiB heap | 1,426 passed / 2 fixture OutOfMemory failures / 0 skipped; 1,428 executed |
| Full retries at 1.5 and 2 GiB; targeted two-case retry at 1 GiB | Aborted test hosts; 902 / 354 / 0 completed passes respectively, not passing suites |
| Controlled comparison | Five complete mirrored cases, 140 timed observations plus 40 warmups; every completed operation's oracle/reopen checks passed |
| Separate memory diagnostic | Four mirrored blocks, 16 measurements plus 8 warmups; every operation verified |
| Comparator | Passed fixture, sample count, complete pairs, identical shared binaries/settings and stable distinct production identity checks |
| Twelve static source/scope/evidence ratchets | Passed; exact script names/exit codes in validation.json |

The preliminary test-build invocations also encountered compiler/host exit 137; splitting build
from execution and bounding compiler heaps allowed affected projects to compile. Full-suite runtime
fixture limits remain unresolved locally. Initial temporary harness dependency setup failed before
successful exploratory measurement; the final direct-project probes use complete runtime dependencies.
No analyzer, skip baseline, governance rule or branch protection was relaxed.

The official run settings override the build settings:

```bash
export DOTNET_PROCESSOR_COUNT=2
export DOTNET_gcServer=1
export DOTNET_TieredCompilation=0
export DOTNET_GCHeapHardLimit=0x20000000
# Execute on the same two available CPUs in both variants; this session used task affinity 0,1.
dotnet <preserved-variant-output>/Meridian.DataQuality.Probe.dll --rows 2000000 --pattern clean --samples 7 --warmups 2 --root <new-exclusive-synthetic-root> --output <new-result.json> --label <variant-round>
python benchmarks/Meridian.DataQuality.Probe/compare.py --input-dir benchmarks/results/runtime-quality-2026-12-29 --output <new-comparison.json>
dotnet <preserved-memory-variant-output>/Meridian.DataQuality.MemoryProbe.dll --rows 2000000 --samples 4 --warmups 2 --root <new-exclusive-synthetic-root> --output <new-memory-result.json> --label <variant-round>
```

Exact expanded process invocations and affinity are retained in `environment.json` and
`memory-commands.json`. Preserve complete output directories and verify runtime/assembly identities;
do not compare a new harness/default GC run with these records as if conditions were identical.

Repository publication checks use:

```bash
python build/python/cli/buildctl.py recommend-validation --base origin/main
python build/python/cli/buildctl.py gated-tests --base origin/main
python build/python/cli/buildctl.py pr-overlap --base origin/main --pulls-json <connector-filename-cache.json> --output artifacts/pr-overlap.json
python build/scripts/docs/validate-doc-hashes.py --write-module SRC-STORAGE --summary
PYTHONUNBUFFERED=1 MALLOC_ARENA_MAX=2 taskset -c 0 python3 build/python/cli/buildctl.py regen --fix --docs-only
# Integrated-tree retry: PATH selects the installed /usr/bin/python3.13 through a temporary
# python3 symlink. Python 3.13.5 honors PYTHON_CPU_COUNT=1 for both internal worker pools.
PYTHON_CPU_COUNT=1 PYTHONUNBUFFERED=1 MALLOC_ARENA_MAX=2 taskset -c 0 python3 build/python/cli/buildctl.py regen --fix --docs-only
python build/python/cli/buildctl.py push-readiness --base origin/main --run-pre-push --merge-preview --pulls-json <connector-filename-cache.json>
git diff --check
```

Regeneration first refused a report directory resolving outside the checkout through the original
artifacts symlink; small reports were placed in a real ignored artifacts directory while build output
links remained. It then required the locked root npm diagram dependencies, which were installed.
A generation run correctly stopped when validation evidence changed during execution. A later
attempt exited 247, consistent with a terminated child process; memory pressure was plausible but
not conclusively established. After removing only session-owned regenerable build caches, the
unbuffered CPU-affinity retry passed all 33 core documentation checks and converged in two passes.
CPU affinity does not change the scripts' internal worker counts. Final freshness is checked again
after source/report/evidence editing stops. The integrated-tree generation was also interrupted
under renewed shared-memory pressure. Its retry uses installed Python 3.13.5 with the standard
`PYTHON_CPU_COUNT=1` setting, confirmed to make `os.cpu_count()` return one, for both internal
worker pools. The full catalog and freshness guard remain unchanged. PlantUML is unavailable;
its diagram step is advisory. No freshness guard is bypassed. Before upstream integration, the global documentation hash validator reported 80 errors,
all reproduced on the pinned baseline (82 errors there). The scoped SRC-STORAGE refresh resolves
its two pre-existing source/README findings and adds zero findings; unrelated module fingerprints
were not refreshed or represented as reviewed. Full `scripts/ci.sh`, Windows/browser
interaction and additional PostgreSQL-gated scenarios are explicitly unexecuted locally. The final
PR records the integrated-tree hash check, publication checks and hosted check status; pending checks are not green checks.

## Pinned source references

The source and governance links above resolve to the reviewed baseline rather than moving `main`.
The cancellation correction links to its separate implementation commit.

[baseline-agents]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/AGENTS.md
[baseline-solo]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/docs/ai/solo-developer-workflow.md
[baseline-storage-readme]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/README.md
[baseline-quality]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/Services/DataQualityService.cs
[baseline-quality-history]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/Services/QualityTrendStore.Persistence.cs
[baseline-storage-search]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Storage/Services/StorageSearchService.cs
[baseline-cash-transfers]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.FinancialOperations/Reconciliation/CashTransfers/CashTransferTracer.cs
[baseline-asset-operations]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Instruments/AssetOperations/AssetOperationsReadService.cs
[baseline-database-startup]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Composition/DatabaseStartupPlan.cs
[baseline-startup-orchestrator]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Composition/Startup/StartupOrchestrator.cs
[baseline-readiness]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Application/Composition/Startup/RuntimeReadinessService.cs
