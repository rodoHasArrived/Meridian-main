# Runtime performance review: reconciliation security preparation

Review date: **December 29, 2026, America/Phoenix**.

Reviewed `origin/main`: **`a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`**.

This report covers a measured optimization of the security preparation stage used by
`ReconciliationRunService`, its financial regression evidence, and the limits of the local
validation. The accompanying [opportunity portfolio](runtime-performance-opportunities-2026-12-29.md)
contains 21 opportunities, the A–U investigation matrix, seven ranked priorities, active-work
overlap, smaller alternatives, maintenance costs and acceptance/rollback criteria.

## Selected change and operational scope

The selected workload prepares security coverage issues and the authoritative classification
map for an existing strategy-to-accounting reconciliation. Large retained populations repeatedly
scanned the same accounting rows for each displayed position and trial-balance line. The
optimization removes those repeated scans while preserving validation multiplicity, retained
identity authority, output order and all existing financial calculations.

The existing consumer already calls the changed methods; there is no unused cache, alternate
service, optional performance setting or new public API. The implementation contains two
complementary changes:

1. **Portfolio membership.** A single displayed position keeps its original short-circuit search.
   When the display population is smaller than the accounting population, a temporary set of
   requested symbols is reduced as matches are found, stopping when all have been found. Wider
   display populations use a temporary retained-symbol set. Results still traverse the original
   display population in order.
2. **Ledger identity.** A single trial-balance line keeps its original scan. Multiple lines use
   one temporary lookup keyed by the original symbol and financial-account strings. Key presence
   preserves native authority; the value represents the unique retained ID or an unavailable/
   ambiguous ID. A later duplicate cannot repair an earlier conflict.

The test and benchmark additions provide preventive coverage for this workload. They do not
change financial behavior, transaction management, source authorization, persistent storage,
ledger arithmetic, decimal precision, rounding, valuation, recovery or historical cutoffs.
Document ingestion is outside the review and implementation.

Source evidence: [baseline service][service], [portfolio reader][portfolio],
[ledger reader][ledger], [retained accounting projection][projection].

<!-- final-outcome:begin -->
**Measured result:** 5,000-position preparation fell from **417.84285 ms to 3.36600 ms median (99.19% lower)**, with allocation falling from **4,792,528 to 2,635,712 bytes (45.00% lower)**. All validation calls remain. The focused regression suite passed **262/262**, including 36 new cases; baseline-negative structural checks demonstrated the original repeated scans. Small sparse costs and higher 10,000-position process-lifetime peak memory are disclosed below. The actual Strategies Release project subsequently compiled successfully with analyzers disabled; required hosted gates remain separate validation requirements.
<!-- final-outcome:end -->

## Baseline, continuity and existing work

The baseline was resolved through the authorized GitHub connection and materialized as an exact
local commit/tree. Ordinary Git network access was unavailable in this environment, so retained
Git objects and missing commit-pinned GitHub objects were used. Each restored object was verified
against its Git object identity; the signed commit was reconstructed and checked, and
`git fsck --connectivity-only --no-reflogs --no-dangling HEAD` passed. The checkout uses an honest
shallow boundary because earlier parents were unavailable. No unverified archive was substituted
for the reviewed source.

The exact root tree is `c4206f3e6e03f05883c9580092fe48ab24900126`. The unchanged service source
blob is `b848f0e646b167940989ea5a269c560da554afe3`. A subsequent live reference check still resolved
`main` to the reviewed commit. Applicable root guidance, the execution and accounting contracts,
testing and performance review skills, source ownership, benchmark documentation and numerical
contracts were read before implementation. Current product guidance makes the browser the lead
operator experience; WPF is a maintenance lane. [Repository guidance][agents]

Open-PR filename lists were inspected for overlap. The selected service had no exact-file
collision. The PR must disclose source-project overlap with [#4800][pr4800] and benchmark
dispatcher overlap with [#5040][pr5040]. The latter already covers scheduled-arrival workload
comparison, retained-history experiments and related Security Master/ledger investigations.
This batch does not duplicate that work or change its financial validation policy. The
opportunity portfolio records the other active historical acquisition, startup, query and
storage recovery scopes and distinguishes earlier measured improvements from this review.

## Contract and independent financial controls

The [implementation contract][contract] was written before the production change. Initial
exact-source measurements established the bottleneck: 1,000 matched positions took 14.3163 ms
median and 5,000 took 420.2371 ms median across 31 samples per size. At 5,000, allocation was
4,792,528 bytes per operation, with a wide 344.9049–787.947 ms range on the shared host. These
were exploratory baseline observations, not the final paired comparison.

Acceptance requires exact output and ordered validation-call equivalence, structural bounded
enumeration, preservation of the financial rules below, and at least a 30% median preparation
reduction at 5,000 under the controlled comparison. Sparse populations must also be measured;
a dense-population improvement cannot conceal unnecessary work in ordinary small requests.

| Invariant | Required behavior |
| --- | --- |
| Symbol matching | Compare original strings with ordinal-ignore-case equality; do not trim membership keys. |
| Account identity | Compare symbol and account independently; null and empty account IDs remain different. |
| Native eligibility | A quantity unit **or** a multiplier establishes native evidence, including empty units or zero multipliers under the existing contract. |
| Missing and conflicting IDs | Native evidence retains authority even when its ID is null, empty or ambiguous; never substitute a current ticker identity. |
| Sequence and precedence | Preserve display order, duplicate rows, first-reference classification, issue deduplication and exact validation call sequence. |
| Complete validation | Execute all existing validation calls and propagate their cancellation tokens and exceptions. |
| Financial quantities | Preserve decimal values, units, rounding, scope, retained evidence and economic timestamps. |
| Revisions and concurrency | Build all lookups per call; no shared mutable lookup or result survives between requests, accounts, revisions or restarts. |

Default readers materialize request-owned populations. Retained portfolio accounting rows and
nested collections are copied; ledger trial rows and accounting projections are freshly
materialized. The validator receives identity arguments rather than these collections. That
ownership makes per-call lookup preparation valid across existing awaits. `IReadOnlyList` alone
does not enforce immutability: an external adapter that mutates previously returned backing
collections would violate this snapshot assumption and needs separate remediation.

The ordinary matched fixture independently expects **N classifications, zero coverage issues,
2N retained-ID validation calls and zero symbol validation calls**. Eight account IDs and mixed
symbol/account casing are used. A separate boundary fixture independently expects **nine
coverage issues, one classification, eight retained-ID calls and two symbol calls**. It covers
untrimmed symbols, null versus empty accounts, ambiguous/missing identity, native-field
eligibility, foreign-account evidence and legacy fallback. Complete output and ordered validation
identity/symbol digests must agree between baseline and candidate. This comparison supplements independently
specified assertions; a digest match alone is not the financial oracle.

## Measurement method and its limits

| Property | Method |
| --- | --- |
| Measured boundary | Actual `BuildSecurityCoverageIssuesAsync`, then actual `BuildSecurityClassifications`, in the same order as the production run. |
| Source | Exact complete production service class compiled into the isolated probe; no algorithm copy or substitute implementation. |
| Dependency control | Identical recorded dependency assemblies for baseline and candidate; hashes, module IDs and runtime metadata are retained. |
| Host | Debian 13, x64, AMD EPYC 9V74; approximately 9.7 GiB host memory, shared environment, tmpfs-constrained workspace. |
| Runtime | .NET SDK 10.0.100 / runtime 10.0.0, Release optimization, one runtime processor, CPU affinity 0, tiered compilation disabled. |
| Matched sizes | 10, 100, 1,000, 5,000 and 10,000 each of displayed positions, portfolio accounting rows, ledger trial rows and ledger accounting rows. |
| Sparse sizes | 1, 5 and 100 displayed symbols over 10,000 retained rows, with early, late and absent matches; one ledger line over 10,000 native rows. |
| Repetitions | Two fresh processes per version/case, 16 measured operations per process, three warmups per process; second round reverses baseline/candidate order. |
| Cache state | Warm managed/JIT execution; temporary lookup construction is included in every operation. Full GC runs outside each measured operation. |
| Included costs | Lookup creation, all validation invocations, coverage/issue construction, classification selection and all transient allocations within the stage. |
| Excluded costs | Fixture creation, proof serialization/hashing, source acquisition, database/network validation latency, other reconciliation arithmetic, persistence, API transport and UI rendering. |
| Correctness controls | Complete coverage/classification output and ordered identity/symbol proofs before and after each process batch; independent population/count assertions after every measured sample. |
| Timing summary | Median, absolute and percentage change, descriptive nearest-rank p95, observed range and standard deviation. Samples are nested within processes. |
| Resource summary | Total managed allocation, collection counts, process CPU deltas and process-lifetime working-set peaks. |

Private entry points are bound to delegates before measurement. The timed gate returns
deterministic completed validation tasks without external I/O and counts every call; complete
ordered identity/symbol capture occurs in the untimed proof runs. The benchmark sequence digest
does not encode workflow/actor/options or cancellation tokens; unchanged call sites and focused
tests protect those arguments. Real Security Master I/O remains in the
production path and may dominate an endpoint's elapsed time. No database query reduction,
startup gain, full `RunAsync` speedup or UI responsiveness claim follows from these samples.

The local source-isolated measurement followed normal-project compiler processes terminating
with exit 137 while memory was constrained. The exit code alone does not identify the exact
kernel or supervisor cause. Reused dependency binaries are disclosed rather than described as
a clean full-project rebuild. The integrated benchmark uses the real production project in a
normal build; local source-isolated results and full project validation are separate evidence. After temporary-output cleanup and a 768 MiB compiler heap cap, the actual Strategies Release project also built successfully. That later compile does not relabel the earlier measurements as fresh-dependency results.

The process CPU timer has coarse resolution for small operations; a zero sample does not mean
no CPU work. Process peak memory includes startup, fixtures, proof serialization and the runtime,
so it is not an isolated-stage peak or retained-cache size. Low sample count and shared-host
contention make p95 descriptive rather than a production service objective. No independent
effects from the two optimizations are added together; the reported gain is their combined,
measured preparation-stage effect.

## Rejected experiment and narrowed implementation

The first candidate built full retained-symbol and native-identity indexes unconditionally.
It passed output/call equivalence, but independent review identified sparse-population risk.
Controlled measurements confirmed that risk, so that candidate was rejected.

| Exploratory sparse case | Baseline median | First candidate median | Baseline / first-candidate allocation |
| --- | ---: | ---: | ---: |
| One early displayed symbol / 10,000 accounting rows | 0.64385 ms | 1.96265 ms | 201,424 / 1,547,448 B |
| Five early displayed symbols / 10,000 accounting rows | 0.60140 ms | 1.50840 ms | 202,760 / 1,548,080 B |
| One ledger trial row / 10,000 native rows | 0.09930 ms | 1.47010 ms | 1,472 / 1,749,776 B |

The final design retains direct searches for exactly one row and makes sparse portfolio work
proportional to requested symbols and the prefix needed to find them. This is based on input
cardinality and measured behavior, with no configurable threshold or persistent cache. The
rejected candidate's observations are retained separately from final measurements.

## Controlled before-and-after results

<!-- measurements:begin -->
All **960 timed preparations** completed: 15 cases × two versions × two fresh processes × 16 samples. Every case matched its independently specified counts, complete serialized coverage/classification output, and ordered validation identity/symbol sequence. The baseline and candidate pre/post proofs were unchanged. These are final paired results, not comparisons against the earlier exploratory baseline.

### Matched populations

| Positions / accounting rows / trial lines | Baseline median, ms | Candidate median, ms | Reduction, ms | Reduction | Allocation before → after, B | Allocation reduction |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 10 | 0.03005 | 0.02440 | 0.00565 | 18.80% | 10,776 → 6,808 | 36.82% |
| 100 | 0.19770 | 0.08880 | 0.10890 | 55.08% | 98,096 → 58,792 | 40.07% |
| 1,000 | 26.92785 | 0.83515 | 26.09270 | 96.90% | 971,320 → 579,136 | 40.38% |
| 5,000 | 417.84285 | 3.36600 | 414.47685 | 99.19% | 4,792,528 → 2,635,712 | 45.00% |
| 10,000 | 2443.46135 | 16.08320 | 2427.37815 | 99.34% | 9,623,112 → 5,438,200 | 43.49% |

The 5,000-position result clears the contract’s 30% median-improvement criterion. The combined preparation stage improved by **414.47685 ms (99.19%)**, with **2,156,816 fewer allocated bytes per operation (45.00%)**. All 10,000 validation calls still executed. At 10,000 positions the gain was **2,427.37815 ms (99.34%)**, with 20,000 validation calls retained. No independent gains from the two lookup changes are added together.

### Variability and process CPU

| Positions | Baseline / candidate descriptive p95, ms | Baseline observed range, ms | Candidate observed range, ms | Baseline / candidate median process CPU, ms |
| ---: | ---: | ---: | ---: | ---: |
| 10 | 0.0764 / 0.0650 | 0.0143–0.0991 | 0.0126–0.0834 | 0.0315 / 0.0255 |
| 100 | 1.4924 / 0.1693 | 0.1888–3.0782 | 0.0558–0.1897 | 0.1990 / 0.0900 |
| 1,000 | 29.5221 / 1.0894 | 14.2618–29.5899 | 0.7560–1.1291 | 26.9055 / 0.8380 |
| 5,000 | 615.9889 / 4.2779 | 362.3727–616.7672 | 2.9956–5.3024 | 417.6260 / 3.3550 |
| 10,000 | 3362.2535 / 26.1275 | 1919.3277–16406.8058 | 6.9963–74.0436 | 2432.3425 / 16.0975 |

The 10,000-position baseline included a **16.407-second outlier**, which is retained in the raw evidence. Candidate process medians also varied materially between rounds. Neither the median percentage nor the descriptive p95 is a universal production promise. The complete summary retains standard deviation and all samples; two processes per version do not support a strong tail-latency or confidence-interval claim.

At 10,000 positions, the 32 timed baseline operations caused **66 Gen0 collections**, versus **zero** in the candidate; neither caused a timed Gen1/Gen2 collection. Explicit full collections occurred outside the timer. Process-lifetime peaks were **104.12, 105.71 MiB** for baseline and **107.00, 108.86 MiB** for candidate. Candidate peaks were approximately **3 MiB higher**, including fixture/proof/runtime costs. Lower allocated bytes therefore do **not** establish lower peak working-set memory. No persistent cache or extra on-disk data is introduced.

### Sparse populations and accepted costs

| Case over 10,000 accounting rows | Baseline median, ms | Candidate median, ms | Candidate minus baseline, ms | Allocation change, B |
| --- | ---: | ---: | ---: | ---: |
| portfolio-early, 1 displayed/trial row(s) | 0.63175 | 0.70705 | +0.07530 | +24 |
| portfolio-early, 5 displayed/trial row(s) | 0.62640 | 0.68570 | +0.05930 | +88 |
| portfolio-early, 100 displayed/trial row(s) | 0.76770 | 0.86915 | +0.10145 | -2,616 |
| portfolio-late, 1 displayed/trial row(s) | 1.00240 | 1.10435 | +0.10195 | +24 |
| portfolio-late, 5 displayed/trial row(s) | 1.89925 | 1.02065 | -0.87860 | +88 |
| portfolio-late, 100 displayed/trial row(s) | 15.41160 | 1.12045 | -14.29115 | -2,616 |
| portfolio-missing, 1 displayed/trial row(s) | 1.14715 | 1.08005 | -0.06710 | +24 |
| portfolio-missing, 5 displayed/trial row(s) | 1.56310 | 1.10020 | -0.46290 | +88 |
| portfolio-missing, 100 displayed/trial row(s) | 12.99655 | 1.53150 | -11.46505 | -2,616 |
| ledger-one, 1 displayed/trial row(s) | 0.10585 | 0.09190 | -0.01395 | +8 |

The large sparse allocation regressions of the first candidate are removed. The final run still observed **0.059–0.102 ms increases** for early portfolio cases and the one-position late case, approximately **9–13%** relative increases in those cases. They are retained and disclosed as measured costs, not labeled neutral or dismissed as proven noise. Additional allocation was 24 B for one displayed symbol and 88 B for five; the 100-symbol case allocated 2,616 B less. The direct one-ledger-line branch added 8 B in this harness.

The batch is retained because these small absolute costs accompany consequential large-population reductions, bounded per-call memory, no persistent state and exact financial behavior. Early sparse cases have structural short-circuit protection. A deployment whose dominant workload is extremely small preparation calls should reproduce this tradeoff on its own hardware. This decision does not imply every population became faster.

Evidence: [paired summary](../../benchmarks/results/reconciliation-security-2026-12-29/comparison.json), [raw process/command records](../../benchmarks/results/reconciliation-security-2026-12-29/paired-raw.jsonl.gz), and [measurement receipt](../../benchmarks/results/reconciliation-security-2026-12-29/README.md).
<!-- measurements:end -->

## Financial regression and validation record

<!-- validation:begin -->
| Check | Actual result and evidence boundary |
| --- | --- |
| Serial normal-project dependency restore | Passed, zero warnings/errors. Initial ordinary restore returned exit 1 without a useful diagnostic; the serial diagnostic retry passed. |
| Standard Release `Meridian.Strategies` build | Failed: `csc` exited 137 while compiling `Meridian.Contracts`. No production semantic diagnostic was reported in that failure. |
| Bounded one-processor build, analyzers/documentation disabled | Failed: compiler processes exited 137 in `Meridian.Contracts.Workflows` and `Meridian.FSharp`; downstream MSBuild errors followed. This was not a successful full current-project build. |
| Final bounded actual Strategies Release build | **Passed: zero errors, seven warnings in unchanged files**, after cleanup and a 768 MiB heap cap. All project dependencies and the actual target compiled; analyzers and XML documentation generation were disabled. |
| Final baseline/candidate diagnostic Release builds | Both passed, zero emitted warnings/errors; exact production class linked with identical reused dependencies. Expected duplicate-source warning CS0436 is suppressed only in these external diagnostic projects. |
| Focused xUnit harness | **262 passed, zero failed, zero skipped.** The 53 public service tests and 36 new cases directly construct the exact compiled candidate class. Another 173 cases cover readers, retained populations, scoped comparisons, projections and continuity using recorded cached dependencies. |
| Negative baseline proof | **36 executed: 29 passed, seven expected structural failures, zero skipped.** Failures detect repeated enumeration in the unchanged baseline; this is deliberate negative evidence, not a passing baseline performance suite. |
| Durable retained evidence retry | One previously failing durable approved-reload test passed after the external harness received its missing Prometheus runtime dependency; the full 262-case run then passed. Original failure retained. |
| Actual PostgreSQL coupon checks | **Four passed, zero failed, zero skipped**, using an isolated PostgreSQL 17.12 cluster and exact repository tests/fixtures. Signed cash/fees, reversal/rebooking/restart, rollback/retry and ten-decimal journal precision passed. These exercise recorded cached storage/domain assemblies, not a fresh storage rebuild. |
| Benchmark fixture/probe controls | All 960 timed operations completed; all case proofs matched. Invalid custom populations and evidence-overwrite refusal passed. |
| Whitespace | Six changed C# files formatted successfully; `git diff --check` passed. |
| Separate AI critique | Completed, no unresolved substantive finding; review receipt retained. This is not human approval. |
| Full normal test/benchmark projects, full BDN run, actual browser/Windows interaction | Not executed successfully in this environment. Source-isolated tests/measurement do not substitute for those results. No UI source change is included. |

The four PostgreSQL cases ran only against a newly initialized disposable local cluster, with
actual fixture-owned schemas/migrations. A cloud restriction on Unix-domain socket creation
was resolved through PostgreSQL's supported TCP-only configuration. The cluster was stopped
and its own temporary data removed; existing databases were not accessed. These coupon checks
do not claim completion of unrelated cross-asset or strategy-accounting restart mandates.

The source-isolated test harness compiled the exact current service and new-test bytes; portable
PDB checksums confirm them. All selected test files remained in the harness. Its final build
retained one existing CS8604 warning in `ReconciliationRunServiceTests.cs`. Initial SDK-path,
optional FluentAssertions skill-copy, missing runtime dependency and resource-termination
failures were corrected or retained explicitly in the [validation receipt](../../benchmarks/results/reconciliation-security-2026-12-29/validation.md).
The later bounded actual-project compile passed, while the earlier failures remain part of the
record. Full normal test-project execution and analyzer-enabled hosted checks remain separate
requirements; they are not inferred from the focused results.

### Exact normal-project commands

The installed SDK was added to `PATH`; all commands ran from the reviewed checkout. The first
restore and first build used `DOTNET_PROCESSOR_COUNT=2`. The bounded build used one processor
and `DOTNET_GCHeapHardLimit=0x60000000`. The successful final retry used
`DOTNET_GCHeapHardLimit=0x30000000`, `DOTNET_gcServer=0`, one processor and the same bounded build
command after freeing owned temporary outputs. It completed in 2 minutes 11.29 seconds.
The following list preserves the actual invocations;
the result table above distinguishes them.

```bash
dotnet restore src/Meridian.Strategies/Meridian.Strategies.csproj --disable-parallel -v minimal
dotnet restore src/Meridian.Strategies/Meridian.Strategies.csproj -m:1 --disable-parallel -v diag
dotnet build src/Meridian.Strategies/Meridian.Strategies.csproj -c Release --no-restore -m:1 -p:BuildInParallel=false -p:UseSharedCompilation=false -nr:false -v minimal
dotnet build src/Meridian.Strategies/Meridian.Strategies.csproj -c Release --no-restore -m:1 -p:BuildInParallel=false -p:UseSharedCompilation=false -p:RunAnalyzers=false -p:GenerateDocumentationFile=false -nr:false -v minimal
python build/python/cli/buildctl.py validation-status --summary
dotnet build-server shutdown
python build/python/cli/buildctl.py recommend-validation --base origin/main
python build/python/cli/buildctl.py gated-tests --base origin/main
```

The validation-status and recommendation commands inspected execution state and suggested tests;
they are not themselves financial test passes. Exact diagnostic build/benchmark commands are in
the [measurement receipt](../../benchmarks/results/reconciliation-security-2026-12-29/README.md).
Exact xUnit/PostgreSQL commands, class counts, source/dependency hashes, failures and retries are
in the [validation receipt](../../benchmarks/results/reconciliation-security-2026-12-29/validation.md).
Regeneration, local hook/readiness outcomes and hosted check state are recorded with publication
so their timing is not confused with the earlier measurement window.
<!-- validation:end -->

The structural tests count actual population enumeration and row visits rather than imposing
wall-clock deadlines on CI. Their negative baseline run is expected to reject the original
repeated-scan behavior while the financial behavior cases still pass. Cancellation, validation
exceptions, changed retained evidence on a subsequent call, interleaved requests and both the
single-row and indexed branches are part of the focused regression population.

The separate AI source critique found no P0/P1 production correctness defect in the adapted
implementation. It caused three substantive improvements: measuring/narrowing sparse cases,
accurately describing proof frequency, and correcting custom matched-population labels. A final
test review also required revised-evidence and concurrency cases to exercise the indexed path
after the single-row fallback was introduced. AI critique is not independent human approval.

## Reproduction on a normal development machine

Use two isolated worktrees: the reviewed baseline and the PR head. Add only this PR's benchmark
scaffolding to the baseline worktree; leave its production service unchanged. The relevant
scaffolding is the three `ReconciliationSecurityPopulation*.cs` files, the comparison runner,
and the two-line `--reconciliation-security` dispatch in `Program.cs`. Both versions must use
identical benchmark code and build settings. Record both source identities and dependency
assemblies; do not compare unrelated binaries or substitute a rewritten algorithm.

Build the actual benchmark project in Release in each worktree:

```bash
dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release
```

From the candidate worktree, pass the two prebuilt executables and exact source files to the
runner. Replace the illustrative absolute paths with the actual worktree paths and use a fresh
evidence directory; the runner refuses to overwrite prior evidence.

```bash
python benchmarks/run-reconciliation-security-comparison.py \
  --dotnet /absolute/path/to/dotnet \
  --baseline /absolute/baseline/benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll \
  --candidate /absolute/candidate/benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll \
  --baseline-source /absolute/baseline/src/Meridian.Strategies/Services/ReconciliationRunService.cs \
  --candidate-source /absolute/candidate/src/Meridian.Strategies/Services/ReconciliationRunService.cs \
  --baseline-revision a04e8af485b9bf5ba516ffc4788efbaed6b43eb0 \
  --candidate-revision recorded-pr-head \
  --cases all --rounds 2 --samples 16 --warmups 3 \
  --output /absolute/path/to/fresh-evidence
```

The normal BenchmarkDotNet harness also discovers `ReconciliationSecurityPopulationBenchmarks`
and `ReconciliationSecuritySkewBenchmarks`. Its `MemoryDiagnoser` is available for a separate
reproduction. The raw diagnostic probe used here does not claim a BenchmarkDotNet statistical
run. Both fixture shapes and population arguments are bounded; mismatched custom matched-case
populations are rejected. Output paths use create-new semantics, and failed-run evidence is
retained for diagnosis.

## Remaining bottlenecks and release limits

The highest-ranked follow-ups are scoped contract-notice Security Master reads, coupon
close-history preparation, reuse of an already-verified replay manifest lookup, profile-filter
search prefiltering, browser table preparation, and loan-allocation grouping. These remain
source-supported hypotheses until measured with their own financial contracts. Full query
plans, startup/first-interaction timing, provider acquisition, actual browser and Windows
interaction, aggregate concurrent workload envelopes and representative physical-workstation
measurements remain outside this selected experiment.

This change still performs every validation call and still loads the same source populations.
It does not address duplicated ledger preparation at different cutoffs, remote validation
latency, result persistence or other financial projection costs. Those can cap the overall
benefit even when preparation improves substantially. Sparse early matches may have too little
work for shared-host timing to distinguish meaningfully; use structural controls and repeated
measurements rather than a fragile universal millisecond budget.

Rollback removes the two preparation lookup changes and their now-obsolete performance
expectations. It requires no schema migration, data rewrite, cache purge, financial rebooking
or retained-evidence deletion. Any changed output, authority, validation call, scope or precision
is a rollback condition regardless of measured speed.

## Publication

<!-- publication:begin -->
This change is submitted as one draft PR targeting `main`. No merge, approval or ready-for-review
transition is authorized. The PR metadata, its current head and its hosted check runs are the
authoritative publication receipt; the standalone delivered report records the verified URL and
check state after publication. Local evidence does not substitute for required hosted gates.
<!-- publication:end -->

[service]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/ReconciliationRunService.cs
[portfolio]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/PortfolioReadService.cs
[ledger]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/LedgerReadService.cs
[projection]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/src/Meridian.Strategies/Services/StrategyPositionAccountingProjector.cs
[agents]: https://github.com/rodoHasArrived/Meridian-main/blob/a04e8af485b9bf5ba516ffc4788efbaed6b43eb0/AGENTS.md
[contract]: ../../benchmarks/results/reconciliation-security-2026-12-29/contract.md
[pr4800]: https://github.com/rodoHasArrived/Meridian-main/pull/4800
[pr5040]: https://github.com/rodoHasArrived/Meridian-main/pull/5040
