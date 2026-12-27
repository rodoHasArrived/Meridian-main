# Runtime performance review: tax-lot basis adjustment

**Review date:** 2026-12-10 (America/Phoenix)
**Risk tier:** Level 2 — financial and architectural
**Evidence scope:** deterministic synthetic fixtures; local shared Linux development environment
**Status:** selected runtime optimization implemented; ten before/after benchmark cases and 241 focused financial regression cases passed on each revision. Required documentation generation converged. Full dependency-graph compilation and the browser build remain locally capacity-blocked; final publication-lane and hosted-check verdicts belong to the draft PR.

## Decision and reviewed baseline

The review selected and measured tax-lot basis preparation: an actual per-lot amortization producer fed an adjustment routine that repeatedly scanned unrelated lot targets. The implemented invocation-local index materially improves the measured dense named-lot workload and its complete in-memory realized-gain projection while preserving the tested financial results. The selected batch is confined to invocation-local adjustment selection, financial regression scenarios and reproducible measurement; the remaining 22 opportunities are an evidence-based follow-up portfolio.

| Baseline | Exact commit | Meaning |
|---|---|---|
| Initial fetched/reviewed main | `34300c3f8ce16240b8b0e292aefdd1c20d4a522e` | Independent financial, storage/pipeline and application source passes |
| Refreshed baseline selected for measurement | `c9cad46c210f6d324387c26e2ce2b04bb81ffbb9` | Includes #4110, #4133, #4142, #4115, #4113 and #4124; selected tax-lot and benchmark-infrastructure sources unchanged |
| Publication integration baseline | `56225036574dff2cc9522ec7ccd7361342f56f70` | Merged the three subsequent main commits (#4122, #4126 and #4148); no changes to Ledger or the measured dependency source trees/package definitions relative to c9cad46 |
| Optimized measured source | SHA-256 `916a15dc510518690b572b067b8e5a10e525cd1c86a54469ae42311633d0b778` | Dirty tree on c9cad46; exact source, host and dependency hashes in [after-run.json](../testing/evidence/runtime-tax-lot-2026-12-10/after-run.json); publication head is identified by the draft PR |

The initial coordination pass inspected 41 open PRs and their changed paths; none touched [src/Meridian.Ledger](../../src/Meridian.Ledger). PR #4122 targeted native backtest finalization and was excluded; it merged during this review. The publication refresh inspected all 36 open PR changed-path lists: none touched the Ledger source project or selected benchmark/test paths; #4106 shares only the engineering index. The [overlap receipt](../testing/evidence/runtime-tax-lot-2026-12-10/pr-overlap.json) records the checked population. Current scope follows [the proportional workflow](../ai/solo-developer-workflow.md), [Ledger ownership](../../src/Meridian.Ledger/README.md), [source documentation governance](../documentation-ownership.md) and the existing [pipeline measurement guidance](pipeline-benchmark.md). Document ingestion, real financial accounts, live-provider activation and production benchmarks are excluded.

The A–U map below records source investigation coverage. It does not assert that all 21 areas have measured baselines. PostgreSQL plans, startup interaction, real Windows dispatcher/render timing, disk throughput and a durable streaming soak were not measured in these investigative passes.

## Selected implementation contract, established before production edits

**Measured selection checkpoint:** all ten baseline BDN cases completed with twenty retained samples each, and the focused host passed 241 financial tests (zero failed/skipped) before changing production. At 10,000 lots, baseline median Apply was 2,059.572 ms (IQR 728.709 ms), and full Project was 5,758.234 ms (IQR 1,462.414 ms). These shared-runner results establish a consequential workload despite substantial environmental variability.

**Baseline behavior.** [src/Meridian.Application/SecurityMaster/SecurityMasterCostBasisAdjustmentService.cs](../../src/Meridian.Application/SecurityMaster/SecurityMasterCostBasisAdjustmentService.cs) `AddAmortizationAdjustments` emits one explicit lot adjustment per eligible fixed-income lot. [src/Meridian.Ledger/LedgerTaxLotBasisAdjuster.cs](../../src/Meridian.Ledger/LedgerTaxLotBasisAdjuster.cs) `Apply`, at baseline c9cad46, validated and stably sorted the entire adjustment input, called `Any(AppliesTo)` for each lot, then scanned the full ordered population again for each matching lot. The [retained baseline source](../testing/evidence/runtime-tax-lot-2026-12-10/baseline-adjuster.cs.txt) preserves that version. The [src/Meridian.Ledger/LedgerTaxLotReliefProjector.cs](../../src/Meridian.Ledger/LedgerTaxLotReliefProjector.cs) `Project` consumer applies adjusted lots before FIFO/LIFO/HIFO/specific/average-cost relief. The measured baseline confirms consequential quadratic candidate-selection cost for this dense named-lot shape.

| Contract element | Required behavior |
|---|---|
| Workload | 100, 1,000 and 10,000 face-value lots, one security-wide factor and one named amortization per lot; complete FIFO disposal; separate global-equity and no-adjustment controls |
| Inputs/outputs | Existing read-only lot/adjustment inputs and adjusted-lot sequence; the consumer's existing selections, proceeds, exact basis, gain/loss, evidence and journal lines |
| Optimization | A case-insensitive dictionary maps each explicit target LotId to its first sorted ordinal. One `int[] nextOrdinal` stores linked ordinal chains, built in reverse. A separate head identifies all non-targeted adjustments. For each lot merge its target chain and the shared chain by ascending original ordinal, then apply the unchanged predicate and arithmetic |
| Smaller scope decision | Do not add a SecurityId index, per-bucket List allocations, a global cache, persistence, a dependency, parallel financial calculation or a new public API |
| Ordering | Validate all adjustments before use; preserve stable EffectiveDate → Kind → ordinal-ignore-case Reference order, including original input order for equal keys and duplicate adjustment occurrences |
| Identity/admission | Keep `LedgerTaxLotBasisAdjustment.AppliesTo` as the final authority for SecurityId, acquisition/effective dates and wash-sale exceptions. Null and Guid.Empty differ. Named targets are case-insensitive but are not additionally trimmed; whitespace-only targets retain their current unscoped behavior |
| Financial precision | Keep decimal operations, ApplyOne, ApplyExactBasis, all floors and rounding, exact nullable CostBasis, face-value precision, UnitKind, Multiplier, holding periods and original unchanged-lot identity |
| Concurrency/recovery | Each invocation owns its lookup and ordinal array. No shared mutable cache or cross-account retained state; callers remain synchronous. Persistence/restart protocols are unaffected; this pure API does not currently expose cancellation |
| Memory/storage | Additional ephemeral O(adjustments + distinct named targets) indexing; measure construction and traversal inside each operation. No new retained storage or storage-format change |
| Financial acceptance | Every lot/parcel/account amount and retained ordering agrees with independently stated scenarios; same rejection cases; no input mutation; independently concurrent calls remain isolated |
| Performance acceptance | Controlled full-workload improvement exceeds observed variability; retained code must justify its complexity. Assess low-volume/global/no-adjustment overhead, allocation and GC rather than reporting only the fastest large case |
| Rollback | Revert candidate indexing if arithmetic, precision, identity, validation, order, isolation or evidence differ, or if net measured benefit is immaterial. No migration or cache cleanup is needed to restore the prior selector |

The selected design removes comparisons that cannot match a named lot. It does not skip validation of an unrelated adjustment, regroup arithmetic by scope, deduplicate supplied adjustments or reorder mixed targeted/shared adjustments. The complete security/date predicate still runs on candidates. For an adjustment population containing no named targets, preserve a simple shared traversal and measure any setup overhead explicitly.

## Independent financial oracle and scenario coverage

The benchmark fixture [benchmarks/Meridian.Benchmarks/LedgerTaxLotBasisWorkload.cs](../../benchmarks/Meridian.Benchmarks/LedgerTaxLotBasisWorkload.cs) uses fixed dates and identifiers. Every fixed-income lot has ten recorded units with USD100 face per unit, acquisition date 2025-01-01 and sale date 2026-03-01. For k = index modulo ten, original unit cost is 105 + k and retained monetary basis is 1,050.0025 + 10k. A factor of 0.8 on 2026-02-01 leaves eight units and basis 840.002 + 8k. Amortization of minus two per remaining unit on 2026-02-15 leaves basis **824.002 + 8k** and unit cost **103 + k**. A full disposal at 120 monetary units per recorded quantity unit produces **960 proceeds per lot**. These expectations are specified independently of the production adjustment helpers.

| Lots | Quantity relieved, recorded units | Proceeds, USD | Exact basis, USD | Realized gain, USD |
|---:|---:|---:|---:|---:|
| 100 | 800 | 96,000 | 86,000.20 | 9,999.80 |
| 1,000 | 8,000 | 960,000 | 860,002.00 | 99,998.00 |
| 10,000 | 80,000 | 9,600,000 | 8,600,020.00 | 999,980.00 |

The authoritative whole-lot basis carries fractional cents before aggregation; relief must not reconstruct it from rounded unit cost. Setup checks every original/effective lot, every complete FIFO selection, the 424-day holding interval, quantities, exact amounts, scope and evidence order. It independently expects debit Cash for proceeds, credit the scoped security account for basis and credit Realized Gain for the difference. All ten cases completed their setup assertions and twenty retained measurement iterations on both revisions. These assertions test the stated financial expectations; they are not a separate reference implementation.

The separate equity control contains a 2:1 split and USD0.25 capital return per post-split share: ten shares become twenty, and original basis 1,000.0025 + 10k becomes 995.0025 + 10k. The no-adjustment control expects the original collection and lots. No synthetic split is applied to a bond merely to exercise a branch.

Authored financial regressions in [tests/Meridian.Tests/Ledger/LedgerTaxLotBasisAdjusterTests.Scoping.cs](../../tests/Meridian.Tests/Ledger/LedgerTaxLotBasisAdjusterTests.Scoping.cs) cover mixed-scope equal-sort-key ordering through basis floors; date/kind/reference ordering; case-insensitive targets without extra trimming; null/empty/security identity distinctions; reused lot IDs across securities and dates; rejected candidates preserving object identity and exact precision; invalid unmatched adjustments including empty-lot input; duplicate occurrences; forward-acquired wash-sale replacements/earliest carry; concurrent invocation isolation; and full-disposal accounting. Existing `LedgerTaxLotBasisAdjusterTests.cs`, its `.Precision.cs` partial and relief tests remain relevant. Sixteen new cases also preserve null-lot validation precedence and the applicable-undefined-kind exception. All 241 cases in the ten-file focused host passed before and after. The eight-worker/200-call scenario is concurrent-invocation isolation regression coverage; the one-advertised-CPU environment is not a proven parallel race stress test. Its 30-second limit bounds hangs, not runtime performance.

## Measurement methodology and limitations

The new classes in the existing benchmark project, [benchmarks/Meridian.Benchmarks/LedgerTaxLotBasisBenchmarks.cs](../../benchmarks/Meridian.Benchmarks/LedgerTaxLotBasisBenchmarks.cs) adds six primary cases (Apply and full Project at three sizes) and four controls (no/global adjustments at 100 and 10,000 lots). The timed methods contain the actual selection/relief call and consume a scalar result. Fixture construction and independent assertions happen outside timing. Production index construction remains inside timing. Full Project includes Apply, so their savings are overlapping and must not be added.

The inspected development host reported Debian 13/Linux x86_64, kernel 6.18.64, an Intel Xeon Platinum 8573C model, nine exposed processors, approximately 9.7 GiB reported total memory, no swap, .NET SDK 10.0.100 and runtime 10.0.0. Exposed CPU/memory facts do not imply exclusive physical resources; sandbox cgroup limits were not exposed. Capture a fresh receipt with every actual run because free memory and contention change.

The executed comparison profile used Release code, fixed workload bytes, sequential before/after execution, one process launch, five warmups and twenty retained measurement iterations with no outlier removal. Its constrained host settings included one advertised .NET processor, workstation/nonconcurrent GC and tiering/PGO disabled, plus explicit CPU affinity. The exact [before](../testing/evidence/runtime-tax-lot-2026-12-10/before-run.json) and [after](../testing/evidence/runtime-tax-lot-2026-12-10/after-run.json) receipts record CPU affinity 2, .NET heap limit 0xE0000000, runtime details, source/binary hashes and command lines. Both runs used the same focused BenchmarkDotNet 0.15.8 in-process host, linking the two unchanged fixture files and referencing the complete compiled Ledger project. Only the adjuster source and Ledger implementation DLL hashes changed. Inputs were resident and warmed; no disk-cache flushing or cold-start measurement occurred. Full Project excludes Security Master adjustment generation, account persistence/posting, authorization middleware and UI interaction.

All 400 final iteration means, all ten case statistics, allocation/GC diagnostics and source/binary hashes are retained in the compact [evidence packet](../testing/evidence/runtime-tax-lot-2026-12-10/README.md). Full BDN exports, original TRX files and build/test logs are preserved in a separately supplied raw-receipt archive, identified by [file hashes](../testing/evidence/runtime-tax-lot-2026-12-10/raw-archive-manifest.json); no public CI-artifact URL is claimed. Median and interquartile range summarize twenty iteration means, not twenty independent process launches. The BDN P95 is descriptive of those iteration means; it is not a production/request latency percentile. Whole-command CPU and peak RSS below include the harness, setup and measurement process. No database, network or durable storage is in these timed operations, so they cannot demonstrate query-count, disk-throughput, storage-size or UI improvements.

## Before-and-after results

Each value below is measured. Positive reduction means less elapsed time. No outliers were removed. The shared runner had substantial contention, including extreme long samples, so the exact percentage is specific to this captured comparison. The large targeted gains exceed the observed spread; modest control changes should not be generalized.

| Workload | Lots | Unit | Baseline median | Optimized median | Absolute reduction | Reduction | Baseline / optimized IQR |
|---|---:|---|---:|---:|---:|---:|---:|
| ApplyScopedAdjustments | 100 | ms | 0.621 | 0.085 | 0.536 | 86.25% | 0.408 / 0.008 |
| ApplyScopedAdjustments | 1,000 | ms | 23.146 | 1.122 | 22.024 | 95.15% | 1.474 / 0.085 |
| ApplyScopedAdjustments | 10,000 | ms | 2,059.572 | 25.668 | 2,033.904 | 98.75% | 728.709 / 5.463 |
| ProjectFullDisposal | 100 | ms | 0.387 | 0.186 | 0.201 | 51.97% | 0.063 / 0.008 |
| ProjectFullDisposal | 1,000 | ms | 20.174 | 2.140 | 18.035 | 89.39% | 2.965 / 0.177 |
| ProjectFullDisposal | 10,000 | ms | 5,758.234 | 44.911 | 5,713.323 | 99.22% | 1,462.414 / 7.174 |
| ApplyGlobalAdjustments | 100 | ms | 0.072 | 0.039 | 0.033 | 45.83% | 0.009 / 0.009 |
| ApplyGlobalAdjustments | 10,000 | ms | 5.224 | 4.834 | 0.390 | 7.47% | 2.979 / 1.412 |
| ApplyNoAdjustments | 100 | ns | 34.190 | 49.668 | -15.478 | -45.27% | 1.589 / 15.343 |
| ApplyNoAdjustments | 10,000 | ns | 51.892 | 35.183 | 16.709 | 32.20% | 3.650 / 2.616 |

### Allocation, collection pressure and added costs

| Workload | Lots | Baseline bytes/op | Optimized bytes/op | Change, bytes/op | Baseline / optimized Gen0 per 1,000 operations |
|---|---:|---:|---:|---:|---:|
| ApplyScopedAdjustments | 100 | 28,460 | 30,284 | +1,824 | 12.695 / 14.404 |
| ApplyScopedAdjustments | 1,000 | 276,897 | 295,141 | +18,244 | 125.000 / 107.422 |
| ApplyScopedAdjustments | 10,000 | 2,761,384 | 2,863,793 | +102,409 | 1000.000 / 281.250 |
| ProjectFullDisposal | 100 | 65,328 | 67,154 | +1,826 | 30.762 / 31.982 |
| ProjectFullDisposal | 1,000 | 608,769 | 627,029 | +18,260 | 93.750 / 167.969 |
| ProjectFullDisposal | 10,000 | 6,456,768 | 6,557,221 | +100,453 | 2000.000 / 714.286 |
| ApplyGlobalAdjustments | 100 | 24,883 | 16,194 | -8,689 | 11.841 / 7.690 |
| ApplyGlobalAdjustments | 10,000 | 2,400,934 | 1,521,059 | -879,875 | 187.500 / 78.125 |
| ApplyNoAdjustments | 100 | 0 | 0 | +0 | 0.000 / 0.000 |
| ApplyNoAdjustments | 10,000 | 0 | 0 | +0 | 0.000 / 0.000 |

The 10,000-lot named-target index adds 102,409 allocated bytes/op to Apply (3.71%) and 100,453 bytes/op to Project (1.56%). This measured cost is accepted for the consequential runtime reduction. Removing the per-lot `Any` predicate/closure reduces allocation in the two-global-adjustment control. All index state is discarded after each invocation. No persistent storage, schema, dependency or global cache is added.

The no-adjustment branch remains allocation-free. Its observed latency moved in opposite directions at the two sizes (approximately +16 ns and −17 ns), so no latency benefit is claimed for that path. At 10,000 global-control lots, the 7.47% median reduction is smaller than the broad observed variability; the allocation reduction is clearer evidence than its timing. The raw summaries retain mean, standard deviation, minima/maxima, empirical iteration-mean P95, Gen1/Gen2 counts and diagnostic operation counts. Adaptive counts differ; a zero collection count for a one-operation diagnostic does not prove absence of GC pressure.

Apply is included inside Project. Their savings must not be added, and their separately measured medians must not be subtracted to infer component costs. This is one optimization, measured at two boundaries.

| Whole benchmark command, all ten cases | Baseline | Optimized |
|---|---:|---:|
| Elapsed seconds | 406.419 | 261.023 |
| User CPU seconds | 236.393 | 97.747 |
| System CPU seconds | 9.468 | 15.937 |
| Peak RSS, MiB | 100.230 | 120.309 |

These command totals include setup/oracles, JIT and adaptive calibration with different invocation counts. They are environmental diagnostics, not equal-work CPU savings or per-call peak memory measurements. Per-operation working-set peaks and production CPU utilization were not measured. No database, network or storage operation occurs in the timed boundary; database query and storage-size effects are not claimed.

**Acceptance:** retain the selection index. Exact financial assertions and the same 241 focused scenarios passed on both revisions, and the large targeted runtime reduction materially exceeds the added allocation and maintenance cost. The implementation remains confined to the existing method and existing consumer.

**Unmeasured distributions:** sparse named targets, mostly rejected candidates, long shared/security-only adjustment histories, multiple-security performance mixes, partial disposals, losses, non-FIFO relief and wash-sale matching. Correctness tests cover several of these paths; their performance was not baselined. With A adjustments, L lots and G shared adjustments, cost is O(A log A + A + L·G + sum of examined targeted-chain lengths). The selector is not universally linear.

## Validation and reproduction

The complete `Meridian.Ledger.csproj` compiled before and after with normal repository analyzers: **zero warnings, zero errors** each. The broad benchmark host was blocked first by dependency-copy disk exhaustion, then by Contracts compiler exit 137 and a bounded retry's managed OutOfMemoryException. Removing only task-owned duplicate outputs recovered disk capacity. Serial restore passed; repeated Contracts retries did not. No failed build is counted as a pass.

The successful fallback used `BuildProjectReferences=false` and fixed cached dependency implementations. Contracts runtime source matched initial `34300c3`; refreshed `c9cad46` added four unused API/DTO members across three files. Ledger, Core, Domain, ProviderSdk, FSharp.Ledger and package definitions were unchanged across those baselines, and Ledger references none of the new members. [Dependency hashes/provenance](../testing/evidence/runtime-tax-lot-2026-12-10/dependencies.json) and the matching before/after receipt hashes make this boundary reviewable. This does not certify the newer Contracts functionality or a clean full-solution build.

| Executed check | Actual result |
|---|---|
| Full Ledger Release project, normal analyzers, cached dependency references | Passed before and after; 0 warnings/errors |
| Focused BDN host linking both committed fixture sources | Passed; 7 existing duplicate-QLNet NU1506 restore warnings, no errors |
| BDN runs | 10/10 cases before and 10/10 after; every case N=20 and successful setup assertions |
| Ten-file focused financial test host | **241 passed, 0 failed, 0 skipped before; 241 passed, 0 failed, 0 skipped after** |
| New scoping/ordering/exception/isolation cases | 16 cases included in each 241-case run; no wall-clock performance assertion |
| Separate AI financial/source review | Two independent source critiques found no material semantic blocker; limitations incorporated; not human approval |
| Changed-C# whitespace verification | Passed without modifying measured source bytes |
| Root and dashboard `npm ci` | Passed; dependency locks unchanged |
| Scoped source-hash refresh | Passed for SRC-LEDGER only; reviewed source/README hashes updated |
| Maintained documentation generation | Converged, all 18 required steps passed, no protection violations; optional UML renderer exited 127 because Docker is unavailable |
| Core documentation automation profile | All 31 selected scripts passed, both standalone and inside converged generation |
| Full/browser regeneration attempts | Capacity-blocked: normal regeneration was killed (247/137); standalone dashboard build was killed (137) during TypeScript compilation. Asset verification and workstation-governance prebuild checks passed, but the browser build did not |
| Final verify-docs lane, normal pre-push and hosted checks | Their publication-time outcomes are recorded separately in the draft PR; successful generation alone is not a full-lane or hosted-CI pass |
| Broad main test project, PostgreSQL/persistence, native WPF and interactive browser performance | Not run locally; focused host is not the whole `Meridian.Tests` project. No database/storage/UI runtime change is included |
| PowerShell resource scanner | Not run: PowerShell unavailable; its inspected scope does not include Ledger |

The focused test project links the three LedgerTaxLotBasisAdjuster partials, LedgerTaxLotExactBasisReliefTests, LedgerTaxLotReliefWashSaleTests, LedgerAverageCostWashSaleRoundingTests, LedgerTaxCharacterTests, LedgerWashSaleActivationTests, LotBasisReliefTests and LedgerIntegrationTests. The retained [host definition](../testing/evidence/runtime-tax-lot-2026-12-10/TaxLotTests.csproj.txt) names every file. Its assembly is named Meridian.Tests for compatibility, but only these ten files are compiled. The [test summary](../testing/evidence/runtime-tax-lot-2026-12-10/financial-tests.json) preserves all 241 matching case identities and before/after outcomes, original counters and raw TRX hashes. The original XML bytes remain in the separate raw archive. Both sets include existing in-memory history reconstruction and balanced-journal scenarios; no database restart or durable-store recovery certification is implied.

The protected generator initially exceeded this shared host's available memory while retaining full-tree snapshots and launching the documentation profile. Running the core profile by itself passed in 122.964 seconds with 415,808 KiB peak child RSS. A runtime-only allocator helper then called glibc `malloc_trim(0)` every 250 ms to return already-free pages while executing the unchanged generator with `--docs-only --max-passes 1`. It converged with every required step and protection check intact. No generator source, policy, baseline or approval check was edited. The [validation summary](../testing/evidence/runtime-tax-lot-2026-12-10/validation-summary.json) records exact successful and blocked command profiles. After main integration, further glibc runs were again killed. The installed jemalloc 5.3.0 runtime, with `LD_PRELOAD=/usr/lib/x86_64-linux-gnu/libjemalloc.so.2`, `PYTHONMALLOC=malloc` and `MALLOC_CONF=abort_conf:true,narenas:1,dirty_decay_ms:0,muzzy_decay_ms:0,background_thread:true`, completed all required steps without a kill. That first integrated pass changed four declared machine outputs and correctly required another pass for convergence. Final convergence and full-lane outcomes are recorded in the PR. These allocator settings apply only to validation; neither the financial benchmarks nor the shipped application use them. This environment workaround is not a Meridian runtime optimization or a performance result.

Actual successful build/test commands, from `/workspace/scratch/83927a10422e/Meridian-main` with `/tmp/meridian-dotnet` on PATH and DOTNET_ROOT, NuGet cache `/home/agent/.nuget/packages`, and DOTNET_PROCESSOR_COUNT=1:

```bash
runtime_out=/workspace/scratch/83927a10422e/Meridian-main/artifacts/runtime-bin/
# Build profile: heap 0x60000000; GCConserveMemory=9; gcServer=0; gcConcurrent=0.
# Run once before production edits and again after the selector change.
dotnet build src/Meridian.Ledger/Meridian.Ledger.csproj -c Release --no-restore --nologo -m:1 -p:BuildProjectReferences=false -p:UseSharedCompilation=false -p:OutDir="$runtime_out"
dotnet build artifacts/tax-lot-host/TaxLotBenchmarks.csproj -c Release --nologo -m:1 -p:BuildProjectReferences=false -p:UseSharedCompilation=false -p:OutDir="$runtime_out"
dotnet test artifacts/tax-lot-test-host/TaxLotTests.csproj -c Release --nologo -m:1 -p:BuildProjectReferences=false -p:UseSharedCompilation=false -p:OutDir="$runtime_out" --logger 'trx;LogFileName=before.trx' --results-directory artifacts/tax-lot-tests
# After test: no rebuild, same test DLL, heap 0xE0000000, one advertised CPU.
dotnet test artifacts/tax-lot-test-host/TaxLotTests.csproj -c Release --no-build --no-restore --nologo -p:BuildProjectReferences=false -p:OutDir="$runtime_out" --logger 'trx;LogFileName=after.trx' --results-directory artifacts/tax-lot-tests
```

The [exact capture runner](../testing/evidence/runtime-tax-lot-2026-12-10/measurement-runner.py) retains the original task-local paths, command arguments, runtime environment and process accounting. Its matching [host project](../testing/evidence/runtime-tax-lot-2026-12-10/TaxLotBenchmarks.csproj.txt) and [entry point](../testing/evidence/runtime-tax-lot-2026-12-10/BenchmarkProgram.cs.txt) are retained as text evidence. These small temporary hosts are a capacity fallback; the committed benchmark and regression sources live in the existing benchmark/test projects and are included normally there.

On a host able to build the normal benchmark graph, reproduce with the same fixture sources on baseline `c9cad46` and on this PR, Release .NET SDK 10.0.100, and the captured environment. The measured BDN arguments are:

```bash
taskset -c 2 dotnet artifacts/runtime-bin/Meridian.Benchmarks.dll --filter '*LedgerTaxLotBasis*' --inProcess --job short --warmupCount 5 --iterationCount 20 --launchCount 1 --outliers DontRemove --exporters json --artifacts artifacts/tax-lot-performance/PHASE/bdn
```

The full project build command is `dotnet build benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -c Release --nologo -m:1`; select its output DLL when using the full host. Restore the exact same fixture files into the baseline checkout because they are introduced by this PR. No fragile elapsed-time threshold or new CI-budget exception was added. Existing hosted checks remain required; keep the PR draft and require independent human review before merge.

## Opportunity portfolio and investigative findings

The following 23 candidates are retained for review. Their rankings describe potential impact and source confidence; **F01 is measured above; the remaining 22 are explicitly unverified performance hypotheses**. The selected implementation is the narrower named-lot selector described above; the portfolio is not an authorization to include unrelated optimizations in this PR.

## Existing mechanisms retained

- Replay already uses bounded external-sort runs, bounded fan-in/admission, source leases, buffered streaming and serialized spool copying. Every source event is validated before filtering. Native backtesting shares replay by resolved root and captures corporate-action preparation inputs consistently.
- Statement matching already partitions identities, scores deterministic assignments and bounds split searches. Ledger account reads are indexed. Report-pack support already reuses account reads, row support and formatted evidence links. Simulated portfolio views already use state-version caches; retained market-input history already appends incrementally.
- Storage group commit already bounds pending records and retains explicit written/retained/lost outcomes. EventPipeline preserves sink-flush, durable-dedup and WAL-ack ordering. Authoritative dedup state must not be confused with a reconstructible prefix cache.
- Browser routes already load lazily, pause hidden-tab polling, cancel stale requests and virtualize dense grids. WPF already has a batch-collection helper. Host startup already has phased diagnostics, dependency-ordered database prerequisites, required readiness/authorization gates and deferred optional work.
- Maintenance, backfill, reporting and other workers already have individual admission/lease controls. Existing pipeline-budget infrastructure records profiles, environments and raw measurements. Stage-only budgets and a simulated DropOldest pipeline do not establish durable no-loss throughput.

## Ranked priorities

This ordering balances plausible user impact, structural evidence, implementation cost and financial risk. **Only F01 has local measured impact; none is a claim of measured production impact.** Financial correctness remains an acceptance gate, not a scoring tradeoff.

| Rank | ID | Priority rationale | Impact potential / confidence | Effort / financial risk |
|---|---|---|---|---|
| 1 | F01 | Actual per-lot amortization producer feeds quadratic adjustment selection; isolated arithmetic-preserving change | Measured for the dense named-lot fixture / high structural confidence; environment-specific timing | Small–medium / medium, tightly testable |
| 2 | APP-01 | Inactive-workspace prefetch and five-second composite Portfolio refresh can repeatedly invoke substantial server projections | High if endpoint costs are material / high request-topology confidence | Medium / medium scope/freshness risk |
| 3 | F03 | Stable closing comparisons issue four full-book reads; two populations can be derived from one read per consistency observation | High for large histories / high store-call-count confidence; SQL counts unmeasured | Medium / medium consistency risk |
| 4 | S3 | Storage rebuild bounds active readers but schedules every file task; a large partition population adds avoidable waiting-state memory | High at large file counts / high structural confidence | Small–medium / low–medium |
| 5 | F02 | Trial-balance bindings repeatedly scan the entire provenance list after already-optimized pack construction | High for large charts / high structural confidence | Small / low–medium |
| 6 | S1 | Undisposed per-row JsonDocuments in quality scoring are a small, measurable resource-lifetime correction | Moderate–high on large files / high source confidence | Small / low |
| 7 | APP-03 | Busy WPF account histories publish one notification per row despite an existing batch helper | High for large histories / high notification-count confidence; Windows effect unmeasured | Small–medium / low–medium |

F07 and APP-05 could have broader benefits but need substantially stronger evidence and correctness/operating contracts. APP-02 is inexpensive but must demonstrate consequential interaction savings before outranking workload-level changes. S8 provides preventive evidence rather than a claimed runtime speedup.

## Financial workloads — eight candidates

### F01 — Scope tax-lot adjustment selection

- **Workflow and evidence:** large fixed-income disposals and lot relief. [src/Meridian.Ledger/LedgerTaxLotBasisAdjuster.cs](../../src/Meridian.Ledger/LedgerTaxLotBasisAdjuster.cs) at baseline `c9cad46`, `Apply` checked `Any(AppliesTo)` and then scanned all ordered adjustments for each matching lot. [src/Meridian.Application/SecurityMaster/SecurityMasterCostBasisAdjustmentService.cs](../../src/Meridian.Application/SecurityMaster/SecurityMasterCostBasisAdjustmentService.cs) `AddAmortizationAdjustments` emits one adjustment per eligible lot; `LedgerTaxLotReliefProjector.Project` consumes them. Quadratic selection is source-established and its dense named-target cost is measured above; other adjustment distributions remain unmeasured.
- **Proposal / smaller alternative:** request-local lot/security/global candidate partitions in stable global order; the selected smaller alternative indexes only explicit lot targets and retains one shared non-target stream.
- **Expected effect:** remove unrelated adjustment comparisons, approaching index construction plus matching work for per-lot amortization. The measured retained implementation and allocation tradeoff are reported above; no speedup is projected for unmeasured distributions.
- **Risks and invariants:** validate every adjustment, including unrelated ones; preserve effective-date/kind/reference/stable-input ordering, case-insensitive untrimmed target matching, same-day rules, forward wash-sale replacements, exact basis, ten-decimal rounding, face-value precision, holding periods, zero-quantity removal and unchanged-lot identity.
- **Effort / maintenance:** small–medium / low; invocation-local state requires no invalidation, persistence or authorization cache.
- **Measure:** deterministic 100/1,000/10,000 face-value lots with security factor and per-lot amortization; measure both Apply and full Project, plus no-adjustment and global-adjustment controls. Record duration, allocation, GC, process/environment and repeated variability.
- **Acceptance / rollback:** complete outputs agree with independently specified financial expectations and the same focused scenarios before and after, balanced journal legs, preserved exceptions and order; retain only with material large-workload benefit and acceptable control overhead. Revert candidate filtering on any equivalence failure or benefit within noise.

### F02 — Index trial-balance provenance binding

- **Workflow and evidence:** certified financial reports and amount drilldowns. [src/Meridian.Reporting.ReadModels/ReportAmountBindingBuilder.cs](../../src/Meridian.Reporting.ReadModels/ReportAmountBindingBuilder.cs) `Build` calls `pack.LineProvenance.Single(...)` for every trial-balance row; `MatchesRetained` invokes Build. Existing `LedgerReportPackProvenanceBenchmarks` measures the preceding pack construction, not this join. Runtime effect remains a hypothesis.
- **Proposal / smaller alternative:** request-local exact-row-key lookup for trial-balance support; smaller option extracts the trial-balance subset once but retains repeated matching.
- **Expected effect:** linear lookup construction and reads replace a rows-by-provenance scan; include the complete certification cost to establish user impact.
- **Risks and invariants:** identical amount IDs, amounts, scope, labels and ordered journal/line IDs; retain missing/duplicate support failure for each requested row. A blanket ToDictionary can improperly reject duplicates in unused rows; lookup plus per-requested-row Single preserves behavior.
- **Effort / maintenance:** small / low; no persistent cache or storage contract.
- **Measure:** reuse deterministic hierarchical-chart workload with 100/2,000 securities; measure binding alone and full retain/replay, allocations and output identity sequences.
- **Acceptance / rollback:** byte/sequence-equivalent bindings and refusal scenarios, useful full-workload improvement. Revert if serialization dominates enough to make the change immaterial or uniqueness semantics change.

### F03 — Share closing-balance source reads inside each consistency observation

- **Workflow and evidence:** compare current/prior posted closing balances. [src/Meridian.Ui.Shared/Services/PostedPeriodComparisonService.cs](../../src/Meridian.Ui.Shared/Services/PostedPeriodComparisonService.cs) `ReadPairAsync` calls `ReadCumulativeAsync` twice; each queries the full book. Two consistency observations normally mean four full-book reads, with six on retry. Query count is source-established; latency is not measured.
- **Proposal / smaller alternative:** read/validate one book population per observation and derive both windows; retain two observations and the bounded third retry. Smaller option shares only period dictionaries and filtering metadata.
- **Expected effect:** stable closing-comparison full-book reads 4→2, retry reads 6→3, if the contract is implemented; avoid claiming the same percentage reduction in total latency.
- **Risks and invariants:** posting-period membership, knowledge-time cutoff, foreign/duplicate rejection, basis/policy/currency compatibility, content fingerprints, period/book version rechecks, tenant ownership and changing-population refusal. No unversioned cache.
- **Effort / maintenance:** medium / low–medium; local query/projection separation.
- **Measure:** counting-store assertions, then synthetic 100k–1m journal file/database fixtures; allocations, reads, bytes and response time. Obtain actual PostgreSQL plan evidence before any database-specific change.
- **Acceptance / rollback:** identical lines/hashes/explanations/refusals under stable and concurrently changing records, structural query reduction and measured benefit. Revert if one result can mix unstable source populations.

### F04 — Bound queued parameter-sweep tasks

- **Workflow and evidence:** large research grids. [src/Meridian.Backtesting/BatchBacktestService.cs](../../src/Meridian.Backtesting/BatchBacktestService.cs) `RunBatchAsync` creates one task per parameter set before Task.WhenAll; SemaphoreSlim bounds active runs, not queued async states. No retained-memory measurement yet.
- **Proposal / smaller alternative:** fixed workers claim indices and preserve the existing ordered result array and per-run executor; smaller option uses task windows but introduces batch barriers.
- **Expected effect:** scheduler/waiter memory follows concurrency instead of grid size; retained result memory still follows the number and size of results.
- **Risks and invariants:** independent engine/strategy instances, parameter semantics, output order, per-run errors, queued and noncooperative cancellation, serialized monotonic progress and late-fault observation. Coordinate with backtest factory/metrics work.
- **Effort / maintenance:** medium / low–medium; reuse existing executor and cancellation coverage.
- **Measure:** deterministic blocked-executor 10k/100k grids and realistic small grids; allocation/retained tasks, peak memory, cancellation and total completion.
- **Acceptance / rollback:** bounded queued operations, existing isolation/order/error tests pass, useful memory reduction without practical small-grid regression. Revert for progress or cancellation regressions.

### F05 — Scope promotion-history reads for bounded run pages

- **Workflow and evidence:** opening a small strategy-history page after many promotions. [src/Meridian.Strategies/Services/StrategyRunReadService.cs](../../src/Meridian.Strategies/Services/StrategyRunReadService.cs) `LoadPromotionLookupAsync` loads all records although the history query caps runs at 500. [src/Meridian.Strategies/Storage/JsonlPromotionRecordStore.cs](../../src/Meridian.Strategies/Storage/JsonlPromotionRecordStore.cs) `LoadAllAsync` holds the authority lock while reading/deserializing/validating all history. Runtime/lock interference unmeasured.
- **Proposal / smaller alternative:** scoped run-ID reads; first stream and validate all bytes while retaining matching records only. A durable index is a later option if I/O dominates. Smaller option shares one lookup within a request.
- **Expected effect:** less retained allocation; lower I/O requires additional indexing evidence and recovery design.
- **Risks and invariants:** promotion decisions can authorize transitions; preserve first retained winner, append order, validation/corruption behavior, cross-process authority, source/target scope and visibility. No stale authority cache.
- **Effort / maintenance:** medium for selection, high for durable indexing / medium–high.
- **Measure:** 50 visible runs against 10k/100k synthetic records, bytes read, allocation, response time and concurrent reservation lock wait; adapt existing StrategyRunReadBenchmarks to a real durable history.
- **Acceptance / rollback:** exact promotion records and warnings, no scope leaks or winner changes, demonstrated resource improvement. Reject indexing/caching without append/recovery correctness.

### F06 — Restrict cash-transfer graph candidates by date

- **Workflow and evidence:** recurring equal-amount sweeps. [src/Meridian.FinancialOperations/Reconciliation/CashTransfers/CashTransferTracer.cs](../../src/Meridian.FinancialOperations/Reconciliation/CashTransfers/CashTransferTracer.cs) `Components` compares every outflow/inflow inside an economics bucket; `CanPair` rejects distant dates. Existing deduplication, economics partitions and lookback bounds remain. Effect unmeasured.
- **Proposal / smaller alternative:** booking-date window candidates with identical connected components; smaller option prunes nonoverlapping date ranges before nested loops.
- **Expected effect:** fewer distant-date comparisons; dense same-day ambiguity can still be quadratic.
- **Risks and invariants:** preserve every connecting edge, ambiguous outcomes, declared-transfer requirement, two-account chronological-repeat exception, exact currencies/amounts, overlapping-delivery handling and in-transit/received-ahead semantics.
- **Effort / maintenance:** medium / low–medium; independent graph equivalence coverage.
- **Measure:** deterministic 20–100-account repeated sweeps across supported lookback plus dense same-day ambiguity controls; full DTO equality, comparisons, duration and allocation.
- **Acceptance / rollback:** identical transfer populations/candidates/positions/evidence labels and useful normal-workload improvement. Revert if a pruned edge changes ambiguity or pairing.

### F07 — Reuse immutable input preparation within research sweeps

- **Workflow and evidence:** grids and walk-forward training over the same sealed dataset. `BatchBacktestService`, `WalkForward/WalkForwardService.cs` and `Engine/BacktestEngine.cs::RunAsync` repeat preflight, working-set verification, universe discovery and input preparation per run. Existing within-run replay sharing must not be duplicated. Stage dominance is unverified.
- **Proposal / smaller alternative:** a batch-scoped immutable preparation bound to exact dataset/security/calendar/action revisions, with independent strategy/portfolio/ledger state; smaller option reuses only a sealed manifest/universe descriptor and retains per-run checks.
- **Expected effect:** less repeated preparation if it dominates short runs; additional retained inputs and verification have costs.
- **Risks and invariants:** point-in-time information, correction identity, corporate-action mode, source precedence, file mutation, authorization, cancellation/cleanup and complete run isolation. Highest financial design risk in this slice.
- **Effort / maintenance:** large / high; immutable-identity and revision dependency contracts.
- **Measure:** existing replay/retained-evidence workloads across identical-input parameter variants, stage durations, repeated reads, allocation and revision/isolation tests.
- **Acceptance / rollback:** independent-run-equivalent financial outputs and evidence, explicit invalidation, material preparation savings. Defer/revert if preparation is minor or identity cannot be cheaply proven.

### F08 — Index report-provenance account ancestry

- **Workflow and evidence:** large hierarchical charts. [src/Meridian.Ledger/LedgerReportPackBuilder.cs](../../src/Meridian.Ledger/LedgerReportPackBuilder.cs) `LineProvenanceSupport.BuildRow` still scans `_postedAccounts` for each uncached row, despite existing account/row/link reuse. Existing LedgerReportPackProvenanceBenchmarks covers this shape; net effect unmeasured.
- **Proposal / smaller alternative:** request-local account-type/ancestor membership index; smaller option partitions only by account type.
- **Expected effect:** reduce distinct-rows-by-accounts membership work; adds memory proportional to ancestry depth and may be overshadowed by required output serialization.
- **Risks and invariants:** normalized case-insensitive chart paths, multiple posting identities at a path, dimensions/account scope, period-income filters, complete ancestor support, timestamp/ID ordering and identical signatures.
- **Effort / maintenance:** small–medium / low–medium.
- **Measure:** existing 100/2,000-security workload; profile membership versus serialization, duration/allocation; scale further only if evidence warrants.
- **Acceptance / rollback:** byte-identical artifacts/provenance/signatures and net improvement after index allocation. Revert if savings are insignificant or peak memory grows excessively.

## Storage and pipeline — eight candidates

### S1 — Dispose per-row quality parser documents

- **Workflow and evidence:** large-file quality scoring. [src/Meridian.Storage/Services/DataQualityService.cs](../../src/Meridian.Storage/Services/DataQualityService.cs) `CalculateConsistencyAsync` and `CalculateContinuityAsync` parse JsonDocuments per nonblank row without disposal; only scalar sequences are used and no JsonElement escapes. Allocation/GC impact unmeasured.
- **Proposal / smaller alternative:** `using var doc` in both loops; already the smallest useful change.
- **Expected effect:** return parser backing resources promptly; quantify full-workload allocation and GC rather than assume a gain.
- **Risks and invariants:** unchanged scores/messages/sequence/date rules, snapshot/hash and cancellation. Existing illustrative accuracy/expected-count/checksum logic is a separate correctness limitation and must not be silently changed.
- **Effort / maintenance:** small / negligible; low financial risk.
- **Measure:** real ScoreAsync over deterministic 50k/500k/1m-row files with blanks, malformed values, duplicates and gaps; allocations, GC, peak memory and first/warm operation. Separate any trend-store stub from real persistence evidence.
- **Acceptance / rollback:** independently specified scores unchanged and meaningful resource benefit. Revert if references escape or improvement is immaterial.

### S2 — Analyze one immutable quality snapshot once

- **Workflow and evidence:** `DataQualityService.ScoreCoreAsync` calls count, consistency and continuity passes over the same immutable input; two independently parse JSON. No timing attribution yet.
- **Proposal / smaller alternative:** one invocation-local streaming analysis; smaller option S1 only or merge just the two parsing passes.
- **Expected effect:** fewer reads, line strings and parses; no persistent-cache lifecycle.
- **Risks and invariants:** completeness counts blanks, consistency omits them, continuity diagnostics use physical line positions; malformed/noninteger exception behavior differs. Preserve distinctions, hashes and cancellation.
- **Effort / maintenance:** medium / low; medium semantic risk.
- **Measure:** same datasets as S1; isolate incremental and combined effects without adding overlapping percentage savings.
- **Acceptance / rollback:** exact adversarial outputs and reduced full-workload CPU/allocation without unbounded buffering. Keep separate passes if equivalence makes the merge too complex.

### S3 — Bound scheduled storage-index work

- **Workflow and evidence:** [src/Meridian.Storage/Services/StorageSearchService.cs](../../src/Meridian.Storage/Services/StorageSearchService.cs) `RebuildIndexAsync` materializes one async task per file before Task.WhenAll; its semaphore caps only active reads. Neighbor StorageCatalogService already uses Parallel.ForEachAsync. Memory impact unmeasured.
- **Proposal / smaller alternative:** bounded Parallel.ForEachAsync using ParallelIndexers; smaller option fixed batches, accepting batch barriers.
- **Expected effect:** task/waiter memory follows workers rather than partition count; latency remains to be measured.
- **Risks and invariants:** complete discovered population, canonical metadata totals, staged/readback proof, last-good preservation, cancellation and failures; unreadable files must not become zero-event observations.
- **Effort / maintenance:** small–medium / low; low–medium operational risk.
- **Measure:** real 1k/10k/50k synthetic-file rebuilds at fixed worker count; allocation, peak memory, duration, missing/unreadable cases and cancellation cleanup.
- **Acceptance / rollback:** identical canonical results/errors, bounded queued work and meaningful memory reduction without small-case regression. Revert publication/cancellation changes.

### S4 — Avoid full canonical-index hash copies

- **Workflow and evidence:** `StorageSearchService.CaptureIndexSnapshot` writes complete canonical JSON to MemoryStream, calls ToArray, then hashes; before/staged/readback captures are separate. Temporary-memory cost unmeasured.
- **Proposal / smaller alternative:** incremental SHA-256 receiving identical canonical UTF-8; smaller option hash the MemoryStream used-buffer segment, removing only ToArray.
- **Expected effect:** fewer temporary bytes and lower peak memory; CPU effect unknown.
- **Risks and invariants:** identical property/metadata/path ordering and hashes; retain independent readback verification, not reuse an earlier hash as proof.
- **Effort / maintenance:** small–medium / low; low–medium integrity risk.
- **Measure:** real rebuild plus isolated hash attribution, mixed-case paths and edge metadata; compare combined S3/S4 directly rather than summing effects.
- **Acceptance / rollback:** byte-equivalent hashes and meaningful allocation reduction. Revert on encoding/order differences or negligible benefit.

### S5 — Search coherent metadata snapshots selectively

- **Workflow and evidence:** `StorageSearchService.SearchFilesAsync` ensures an index, reenumerates GetAllDataFiles, materializes matches, sorts all and then paginates; existing symbol/date indexes do not select candidates. Warm-query effect unmeasured.
- **Proposal / smaller alternative:** coherent published index snapshot with selective candidates/bounded page selection; smaller option one metadata snapshot with exhaustive matching/sorting.
- **Expected effect:** less filesystem and full-population work for selective warm searches.
- **Risks and invariants:** created/appended/moved/deleted files must invalidate; separately assigned index dictionaries are not a coherent snapshot automatically. Preserve stable ordering, total matches, scope and cancellation.
- **Effort / maintenance:** medium / medium; medium invalidation risk.
- **Measure:** narrow queries over 10k/100k metadata entries; separate rebuild cost; candidate counts, latency/allocation and exhaustive-oracle comparisons during updates.
- **Acceptance / rollback:** equal results under updates and cancellation with fewer examined entries. Retain exhaustive path if coherence/invalidation cannot be reliable.

### S6 — Retrieve bank evidence by exact authorized identity

- **Workflow and evidence:** [src/Meridian.Storage/Banking/PostgresBankingStore.cs](../../src/Meridian.Storage/Banking/PostgresBankingStore.cs) `GetAllPendingPaymentsAsync` reads all pending payments; `GetBankTransactionsAsync` can return full entity history. Manual-journal/private-capital consumers sometimes then select one observation. **No EXPLAIN/ANALYZE evidence exists and no index is selected.**
- **Proposal / smaller alternative:** exact retained-ID and authorized-scope lookup for demonstrated consumers; independent keyset/date browsing later. Smaller option one exact-ID method only.
- **Expected effect:** fewer returned/materialized rows; database bottleneck remains unproven.
- **Risks and invariants:** tenant/entity/book isolation, immutable evidence, void status, currency and dates; complete-population calculations cannot silently become pages. Active banking work requires coordination.
- **Effort / maintenance:** medium / medium; medium–high authorization/financial risk.
- **Measure:** isolated PostgreSQL 10k/100k fixtures, actual EXPLAIN (ANALYZE, BUFFERS), rows/bytes/allocation; evaluate write/maintenance cost before any index proposal.
- **Acceptance / rollback:** identical authorized results and demonstrated query benefit. Remove speculative/unused indexes; revert any scope ambiguity or incomplete calculation population.

### S7 — Bound reconstructible dedup prefixes

- **Workflow and evidence:** [src/Meridian.Application/Pipeline/PersistentDedupLedger.cs](../../src/Meridian.Application/Pipeline/PersistentDedupLedger.cs) `ComputeEventKey` retains every source/symbol/type prefix in `_prefixCache`; background eviction applies to `_cache`, not prefixes. Real cardinality/retained memory unmeasured.
- **Proposal / smaller alternative:** cap only reconstructible prefixes and compute exact strings on overflow; smaller option characterize cardinality first and retain present behavior on ordinary small installations.
- **Expected effect:** bounded retained prefix memory under rotating symbols, with possible additional miss allocations.
- **Risks and invariants:** exact key/case/source/symbol/type identity; never evict authoritative dedup/reservation state as part of prefix policy.
- **Effort / maintenance:** small–medium / low; low risk if strictly cache-only.
- **Measure:** fixed hot set and rotating tuples; retained memory after GC, allocations/throughput and unchanged existing pipeline-stage budgets.
- **Acceptance / rollback:** bounded prefix memory, unchanged dedup results and negligible hot-set overhead. Reject if cardinality or savings do not justify policy complexity.

### S8 — Measure the actual durable pipeline under sustained load

- **Workflow and evidence:** stage-only budgets and simulated EndToEndPipelineBenchmarks do not exercise actual EventPipeline durability/backpressure/recovery; the simulation uses DropOldest channels. This is an evidence gap, not an observed throughput defect.
- **Proposal / smaller alternative:** bounded deterministic soak using actual pipeline and isolated durable storage, reconciling accepted/persisted/duplicate/rejected/retained populations; smaller option extend an existing real-pipeline fixture without a new metrics framework.
- **Expected effect:** preventive diagnosis of fsync/validation/serialization/queue bottlenecks and retained-memory growth; no runtime speedup claimed.
- **Risks and invariants:** independently verified durable records, event order, sink→dedup→WAL acknowledgement, restart, cancellation, visible failures and bounded metric labels.
- **Effort / maintenance:** medium / medium; low runtime-change risk.
- **Measure:** fixed event mix/rates/timestamps, warmup/sustained intervals, environment/GC receipt, latency distribution, CPU/allocation/RSS, queue depth, restart and cancellation trials.
- **Acceptance / rollback:** reproducible complete reconciliation with bounded resources. Reject a fixture that proves only queue admission, mocks persistence or can silently lose events.

## Application and interaction — seven candidates

### APP-01 — Load workstation data when its consumers need it

- **Workflow and evidence:** [src/Meridian.Ui/dashboard/src/hooks/use-workstation-data.ts](../../src/Meridian.Ui/dashboard/src/hooks/use-workstation-data.ts) `createRefreshEntries` has 27 entries; initial refresh loads primary route then all deferred entries. `refreshPortfolio` requests portfolio, multi-asset coverage, Alpaca household and reporting every five seconds on Portfolio. Endpoint cost and interference unmeasured.
- **Proposal / smaller alternative:** existing stale-only refreshWorkspace path loads inactive workspaces on demand; split repeated groups by visible dependencies while retaining shell needs. Smaller option narrows only repeated Reporting reads or bounds necessary prefetch concurrency.
- **Expected effect:** fewer requests/responses and server projections; measure first-demand delay and ongoing overhead together.
- **Risks and invariants:** unrequested is not empty/current; preserve tenant/fund/account request identity, shell totals, known-zero/missing, timestamps, cancellation, partial errors and stale-response exclusion.
- **Effort / maintenance:** medium / medium; route dependencies and assertions require upkeep.
- **Measure:** realistic synthetic retained host, cold/warm route transitions, HTTP requests/bytes, server CPU/allocation, primary-data timing, browser long tasks and route-switch delay.
- **Acceptance / rollback:** remove genuinely unused calls, retain active payloads/freshness and scope safety, fetch on route entry. Revert if first-use delay outweighs savings or partial data appears complete.

### APP-02 — Reuse exact locale-aware text comparators

- **Workflow and evidence:** [src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.tsx](../../src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.tsx) `sortRowsByValue` and [src/Meridian.Ui/dashboard/src/lib/portfolio-positions-table.ts](../../src/Meridian.Ui/dashboard/src/lib/portfolio-positions-table.ts) `selectPortfolioPositionRows` pass locale/options to localeCompare inside comparators; the two option sets differ. Engine overhead unmeasured.
- **Proposal / smaller alternative:** immutable Intl.Collator instances matching each existing locale/options; smaller option changes only shared table sorting after measurement. No row cache.
- **Expected effect:** less comparator setup across O(N log N) text comparisons; numeric paths have no assumed benefit.
- **Risks and invariants:** exact stable ordering for ties, case/accents/digits, mixed types, null/undefined/NaN and both directions; missing-last behavior, unchanged inputs and IDs; no float conversion of monetary strings.
- **Effort / maintenance:** small / low; design-system file overlap requires coordination.
- **Measure:** production browser 1k/10k/50k realistic text rows, varied input order, latency distribution/heap/long tasks and exact output identity sequence; Node results are not native browser evidence.
- **Acceptance / rollback:** identical outputs and meaningful realistic interaction improvement without numeric regression. Revert if savings are within variability.

### APP-03 — Batch WPF posted-history collection replacement

- **Workflow and evidence:** [src/Meridian.Wpf/ViewModels/PostedLedgerViewModel.cs](../../src/Meridian.Wpf/ViewModels/PostedLedgerViewModel.cs) `LoadAccountPostingsAsync` and `ProjectTrialBalance` clear/add per row. Existing `Workstation/ViewModels/Base/BatchedObservableCollection.cs::ReplaceAll` provides one-reset publication. History is not locally capped. Native effect unmeasured.
- **Proposal / smaller alternative:** materialize identical display rows and publish with the existing helper, retaining final stale-selection checks; smaller option batches only AccountPostings.
- **Expected effect:** one replacement notification instead of N; formatting/query/result memory still scale with population.
- **Risks and invariants:** complete ordered postings, exact formatted debit/credit/balance, currency/dimensions, ending balance, account/session/period scope, selection/focus/scroll behavior and stale rejection.
- **Effort / maintenance:** small–medium / low; use existing collection owner.
- **Measure:** real Windows 1k/10k/50k synthetic histories, dispatcher/first-visible-row/input timing and notification count; helper tests prove event behavior, not native speed.
- **Acceptance / rollback:** identical rows/totals, one reset, preserved selection and measured responsiveness benefit. Revert focus/scroll or financial-presentation regressions.

### APP-04 — Avoid duplicate historical indicator preparation

- **Workflow and evidence:** [src/Meridian.Ui/dashboard/src/components/meridian/historical-chart.view-model.ts](../../src/Meridian.Ui/dashboard/src/components/meridian/historical-chart.view-model.ts) rebuilds the collision-free series key per render; pending worker results cause buildCandlestickChartViewModel to compute indicators synchronously too. [src/Meridian.Ui/dashboard/src/lib/perf/off-thread-compute.ts](../../src/Meridian.Ui/dashboard/src/lib/perf/off-thread-compute.ts) `wrapComputeWorker` retains pending requests without coalescing. Supported bar populations are bounded; impact unmeasured.
- **Proposal / smaller alternative:** immutable-input key reuse and one current-dataset preparation with honest computing state/coalescing of superseded pure calculations; smaller option memoizes only the key.
- **Expected effect:** fewer repeated key scans and duplicate computations; include worker clone/transfer and lifecycle costs.
- **Risks and invariants:** identical SMA/Bollinger/RSI values and warmup nulls, chronological inputs, negative-zero identity, equal-length correction handling, predictable worker disposal/failure and no stale overlay.
- **Effort / maintenance:** medium / medium; worker/fallback/render-state adversarial coverage.
- **Measure:** supported sizes before stress sets, rapid series replacement, computation counts, queue depth, clone bytes/main-thread tasks; compare worker present/absent/failed final values.
- **Acceptance / rollback:** bounded superseded work and no normal-path duplicate compute with exact final values and honest pending state. Revert stale substitution, masked errors or negative net benefit.

### APP-05 — Measure cross-workload interference before new maintenance admission

- **Workflow and evidence:** [src/Meridian.Storage/Services/MaintenanceScheduler.cs](../../src/Meridian.Storage/Services/MaintenanceScheduler.cs) `CanRunNowAsync` accepts declared ResourceRequirements but checks window/operation/running-job count; backfill and reporting/valuation/journal workers have separate bounds and leases. This proves independent admission, not actual contention.
- **Proposal / smaller alternative:** reproducible combined-load profile and low-overhead pressure readings, then extend the existing maintenance owner only if evidence/policy support it; smaller option exposes pressure/defer reasons for operator scheduling.
- **Expected effect:** more predictable foreground/financial latency under observed overload, potentially slower maintenance; no measured savings yet.
- **Risks and invariants:** noisy readings, starvation/priority inversion, existing exclusivity/leases/cancellation/history/recovery; never implicitly prioritize analytics over consequential posting or skip financial work.
- **Effort / maintenance:** medium–large / high; cross-platform readings and policy costs.
- **Measure:** limited CPU/memory synthetic backfill+report+maintenance, individually and together; queue/completion percentiles, CPU/RSS/GC/I/O, foreground latency and cancellation.
- **Acceptance / rollback:** agreed resource policy, unchanged outputs/recovery, no starvation and observed interference reduction. Roll back if consequential operations or recovery wait longer.

### APP-06 — Establish process-to-readiness and first-interaction measurements

- **Workflow and evidence:** [src/Meridian.Application/Composition/Startup/StartupOrchestrator.cs](../../src/Meridian.Application/Composition/Startup/StartupOrchestrator.cs) `RunAsync` awaits mode execution through process lifetime; final duration is not readiness. WorkstationModeRunner and RuntimeReadinessService already report startup/probe timings. [src/Meridian.Application/Composition/DatabaseStartupPlan.cs](../../src/Meridian.Application/Composition/DatabaseStartupPlan.cs) `EnsureReadyAsync` lacks per-step timings. Evidence gap, not a proven slow start.
- **Proposal / smaller alternative:** process-launch harness records process start, HTTP ready and authenticated synthetic useful workspace; add bounded step timing only where missing. Smaller option uses current logs plus polling with no production metric.
- **Expected effect:** preventive evidence and attribution; no runtime gain claimed.
- **Risks and invariants:** never advance readiness before required authorization/migration/schema/tenancy checks; fixed stage names, no account IDs/secrets/query labels and measured diagnostic overhead.
- **Effort / maintenance:** small–medium / low–medium; fixtures track intentional readiness changes.
- **Measure:** exact runtime/build/host, distinct process-cold/filesystem-warm states, repeat launches, suitable percentiles, peak memory and first API result; browser and Windows interaction separate.
- **Acceptance / rollback:** distinguish readiness from shutdown and failures without changing decisions; structural CI assertions rather than flaky time limits. Remove material-overhead/unbounded instrumentation.

### APP-07 — Reuse a validated bootstrap configuration generation

- **Workflow and evidence:** [src/Meridian.Application/Composition/Startup/SharedStartupBootstrapper.cs](../../src/Meridian.Application/Composition/Startup/SharedStartupBootstrapper.cs) `RunAsync` separately reads minimal config, logging JSON and full prepared config; WPF startup primes ConfigService before host composition and initializes again afterward. Some repetition protects recovery. Cost and safe reuse are unverified.
- **Proposal / smaller alternative:** one immutable validated snapshot within a bootstrap phase where generation/recovery rules permit; retain ordinary fresh writes/refreshes. Smaller option measures and reuses only duplicate WPF post-preflight initialization.
- **Expected effect:** fewer reads/parses; likely limited for ordinary small local files, so low priority.
- **Risks and invariants:** missing/malformed/secret-bearing refusal, last-known-good recovery, leases, overrides, activation receipts, immutable DI roots and inter-phase generation changes.
- **Effort / maintenance:** medium / medium; correctness burden exceeds the apparent size of the deletion.
- **Measure:** read/parse counts, ordinary/larger supported configs, cold/warm startup, allocation and failure/recovery fixtures; equal logging/effective configuration.
- **Acceptance / rollback:** same generation, refusal/recovery/activation behavior and meaningful startup reduction. Revert if benefit is noise or generation binding is unreliable.

## A–U investigative coverage map

| Pass | Representative inspected owner/evidence | Result or remaining gap |
|---|---|---|
| A Startup | SharedStartupBootstrapper, StartupOrchestrator, WorkstationModeRunner, WPF App.StartupCoreAsync | APP-06/07; actual process/interaction timing pending |
| B Dependency/init | ServiceCompositionRoot, HostStartup, DatabaseStartupPlan, WPF ConfigService | Existing shared registrations/prerequisite order preserved; APP-07 remains unmeasured |
| C Database | PostgresBankingStore and banking evidence consumers | S6; no actual plan or index recommendation selected |
| D Storage | JsonlReplayer, StorageSearchService, GroupCommitJsonlLog | Existing bounded replay/group commit; S3–5 |
| E Historical | HistoricalBackfillService, JsonlReplayerWindowBenchmarks | Existing provider limits/replay windows; provider overlap-sensitive; no speculative concurrency increase |
| F Streaming | EventPipeline, PersistentDedupLedger, durable pipeline tests | S7/8; preserve ordering/durability/backpressure |
| G Memory | DataQualityService, batch/index task populations, prefix dictionary | S1–4/7 and F04; attribution pending |
| H Research/backtesting | BatchBacktestService, WalkForwardService, BacktestEngine | F04/07; existing replay/view reuse and active metrics work excluded |
| I Financial calculations | LedgerTaxLotBasisAdjuster, basis-adjustment producer, relief projector | F01 implemented and measured; no arithmetic change |
| J Portfolio/ledger | PostedPeriodComparisonService, Ledger indexed reads, PortfolioReadService | F03; scope/provenance preserved, full-history costs remain |
| K Reporting | ReportAmountBindingBuilder, LedgerReportPackBuilder | F02/08; support and retained-evidence work remains required |
| L Caches/invalidation | PersistentDedupLedger, SecurityMasterProjectionCache, SimulatedPortfolio.Views | Existing revision/state coherence respected; only reconstructible prefix policy proposed |
| M Async/cancellation | StorageSearchService, BatchBacktestService, existing cancellation tests | S3/F04; bounded active workers alone do not bound queued tasks |
| N WPF | PostedLedgerViewModel, TableViewModel, BatchedObservableCollection | APP-03; no native Windows responsiveness claim |
| O Web | use-workstation-data, dense tables, historical chart/worker | APP-01/02/04; existing virtualization/lazy routes preserved |
| P Background coordination | MaintenanceScheduler, WorkstationBackfillQueue, ReportingScheduleService | APP-05; contention and priority policy unverified |
| Q Scalability/resource bounds | Lot counts, file/task populations, dense-table limits, worker capacities | Scale-sensitive fixtures proposed; no distributed infrastructure |
| R Observability | RuntimeReadinessService, PrometheusMetrics, pipeline-budget guidance | APP-06/S8; bounded labels and diagnostic overhead required |
| S Remove repeated work | Duplicate comparison reads, provenance join, repeated JSON passes/config reads | F02/03, S2/4, APP-07; prefer request-local work removal to global caching |
| T Regression protection | Existing BDN suite, pipeline budgets, financial/cancellation/retention tests | Reuse existing infrastructure; structural assertions plus controlled measurements |
| U Original opportunities | Batch-scoped sealed replay preparation and exact retained population reuse | F07/F03; immutable evidence reuse requires exact identity and separate run state |

## Active-work and baseline coordination

- Initially open **#4122** optimized native backtest metrics and merged at `0287feb1e95186c862bcff6c7ab9c9ddb8df788c` during measurement. Its BacktestFinalizationBenchmarks.cs is separate from this tax-lot batch; no metrics-finalization work was duplicated.
- **#4110** backtest-factory consolidation and **#4133** capability/readiness work were initially open and are included in refreshed c9cad46. **#4142**, **#4115**, **#4113** and **#4124** also merged during refresh. Do not describe those as still-open blockers without a fresh status check.
- Initially open **#4116** design-system governance can overlap APP-02; **#4130/#4125** provider acquisition/reliability and **#4108** simulation/certification can overlap historical/pipeline follow-ups and benchmark dependencies.
- Initially open **#4129/#4127** bank evidence/deposit admission affect S6's consumer boundary. **#4134** retained lot identity/position marks is adjacent to financial work, but its changed-file list contains no LedgerTaxLotBasis/Relief files. **#4141/#4144** accounting policy work is adjacent to F03/reporting and requires fresh overlap inspection before those are selected.
- Exact changed-file lists for #4122, #4134, #4131, #4139, #4141, #4144 and #4142 showed no selected tax-lot production or new benchmark path overlap at review. The final refresh checked all 36 currently open PR changed-path lists; none touched the selected Ledger source project. #4106 shares the engineering index only.

## Follow-up constraints and measured-work accounting

The selected F01 measurement includes the extra lookup/ordinal arrays and setup cost inside the production call. Global/no-adjustment controls expose overhead where there is no targeted work to remove. Do not sum Apply and full Project gains: Project contains Apply. Do not add S1/S2 or S3/S4 gains as independent effects. Existing benchmark reports and source operation counts are not newly measured results. All deferred candidates require their own proportional baseline, financial-equivalence contract and rollback decision before implementation.

Two additional leads were deliberately excluded from the count: append-time scans in JsonlPositionSnapshotStore need a durable timestamp-index/recovery design; repeated WPF Security Master search notifications are bounded to 50 results and should not outrank consequential workloads. The quality scorer's illustrative values are a separate correctness topic, not permission to alter its numerical semantics during a performance change.
