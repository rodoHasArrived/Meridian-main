# Runtime performance review: repeated curve valuation

**Status:** measured implementation; local validation recorded

**Owner:** core-team

**Evidence date:** 2026-12-25 America/Phoenix

**Reviewed baseline:** `7760d0cbee597a4528cc563332a8017d71e6487e` (`origin/main`)

**Risk:** Level 2 financial/architectural

## Implementation contract

The existing `SecurityCurveRules.ValueAt` stably orders and allocates all curve pillars on every lookup. `DiscountFactorAt` invokes it at the payment and valuation dates for each future payment. Actual consumers include `FixedIncome.Discount`, arrangement valuation, bond performance and asset-liability calculations. The source establishes repeated work; its importance is not assumed until the baseline probe measures it.

The selected experiment removes sorting and array creation by finding the same adjacent pillars in one scan of the supplied points. It keeps the existing method signatures and reaches all existing consumers through that shared seam. A request-local prepared curve is a credible larger alternative, but it would add snapshot ownership, preparation and integration obligations. A global curve cache is unnecessary for this experiment.

### Baseline workload and measurement

Use the repository-pinned .NET 10 SDK, Release builds, deterministic synthetic curves and signed contractual payments. Measure the actual F# `FixedIncome.Discount` consumer, including all lookup and aggregation work, for a small curve, 1,000 instruments with 120 monthly payments and 60 pillars, and repeated shifted valuations. Create fixture data outside the timed operation. Record the exact fixture dimensions, runtime/CPU/container conditions, warmups, repetition count, raw wall/CPU times, allocated bytes and GC counts. Preserve a baseline build before editing the method and compare the same probe against both builds sequentially. Warm-process results do not measure application startup, UI responsiveness, database latency or production hardware.

### Financial and resource invariants

- Preserve every decimal arithmetic expression and operation order. No conversion to floating-point, rounding change, extrapolation change or new financial model.
- Preserve empty and single-point versions; unsorted inputs; the first and last equal-date values selected by stable ordering; signed rate values; positive discount factors above one; missing versus zero; valuation-date rebasing; and existing overflow behavior.
- A discount factor remains unavailable beyond the last pillar. Forward and inflation values remain flat beyond the final pillar. The leading discount segment still runs from `(as-of, 1)` to the first pillar.
- Do not normalize or mutate supplied points, reject previously accepted raw DTOs, change content hashes, change stored versions, or skip existing admission validation.
- Keep each lookup invocation independent. No cache, retained mutable snapshot, cross-account state, extra background work or storage is introduced. Between-call changes to the supplied collection remain visible. Concurrent mutation during an invocation remains outside the existing immutable-version contract.
- Existing authorization, persistence, recovery, cancellation boundaries and retained evidence remain unchanged. The synchronous pure lookup introduces no new cancellation contract.

### Acceptance and rollback

Keep the change only if controlled full-workload measurements show a material CPU/latency or allocation improvement without unacceptable small-input regression. Require exact financial hand examples, seeded parity against the captured original algorithm, duplicate-date and overflow characterization, isolation checks, and a stable allocation regression guard rather than a wall-clock CI assertion. Build and test the owning contracts project, exercise the actual pricing consumer, run applicable repository checks, and obtain a separate agent critique. Any financial output or exception divergence blocks publication until resolved; an immaterial performance result causes the source change to be narrowed or reverted.

## Investigation, measurements and validation

The selected change improves the actual `Meridian.FSharp.Pricing.FixedIncome.Discount` workload while preserving its outputs. Controlled median latency fell **44.44%** for 1,000 instruments with 120 monthly payments and 60 curve pillars, and **51.63%** for the same population with a 25-to-150 basis-point rate twist. Calling-thread allocation fell from **418,560,000 to zero bytes** in the unshifted timed operation and from **427,184,000 to 8,624,000 bytes** in the shifted operation. Fixture and output-array preparation are outside timing. This is allocation avoided, not an equivalent reduction in resident memory.

The [23-opportunity portfolio](runtime-performance-opportunities-2026-12-25.md) records the full A–U investigative coverage, source evidence, alternatives, risk, effort, maintenance, measurement and rollback criteria. All unimplemented candidates remain unmeasured hypotheses. The [raw measurement packet](../../benchmarks/results/curve-valuation-2026-12-25/README.md) retains exploratory and controlled runs separately.

### Baseline and overlap review

The checkout was clean at the fetched baseline above. The implementation branch is `codex/curve-valuation-performance`. Repository guidance, the solo-developer Level 2 workflow, source-module ownership, financial contracts, existing benchmarks and relevant tests were reviewed. Three parallel investigative lanes covered infrastructure, financial/UI workloads, and live PR overlap; production integration and all measurements had one coordinator. Document ingestion was excluded.

Live inspection of all 25 open PR changed-file lists found no changes to `SecurityCurves.cs`, `FixedIncome.fs`, `ArrangementValuationEngine.cs` or the ALM curve consumers. Other `Meridian.Contracts` work must be disclosed as directory overlap in the PR; no exact selected-source overlap was found. Relevant recent work was treated as already implemented:

| Existing work | Selection consequence |
| --- | --- |
| [#4777](https://github.com/rodoHasArrived/Meridian-main/pull/4777), startup readiness work | Reuse its probe; do not repeat the startup batch. |
| [#4749](https://github.com/rodoHasArrived/Meridian-main/pull/4749), shared study bars, and [#4866](https://github.com/rodoHasArrived/Meridian-main/pull/4866), receipt cutoff replay | Preserve study-scoped reuse and new timing evidence. |
| [#4870](https://github.com/rodoHasArrived/Meridian-main/pull/4870), bounded kept-study listing | Fresh source disproved the initial listing hypothesis; it was excluded before implementation. |
| [#4813](https://github.com/rodoHasArrived/Meridian-main/pull/4813), scheduled ledger audit policy | Older whole-chain-per-post measurements are not current baseline behavior. |
| [#4852](https://github.com/rodoHasArrived/Meridian-main/pull/4852) and [#4863](https://github.com/rodoHasArrived/Meridian-main/pull/4863), scoped evidence reads | Existing bounded bank/account/journal work is not reproposed. |
| [#4887](https://github.com/rodoHasArrived/Meridian-main/pull/4887), balance checks once per post; [#4888](https://github.com/rodoHasArrived/Meridian-main/pull/4888), pool admission; [#4893](https://github.com/rodoHasArrived/Meridian-main/pull/4893), batched lines | These recently landed database improvements supersede older opportunity lists. |
| [#4386](https://github.com/rodoHasArrived/Meridian-main/pull/4386), [#4389](https://github.com/rodoHasArrived/Meridian-main/pull/4389), [#4390](https://github.com/rodoHasArrived/Meridian-main/pull/4390) | They improve curve-history transfer and browser comparison, not repeated numerical interpolation. |

Active #4860 (execution/feed/replay/WPF), #4894 (repeated Security Master/account/provenance reads), #4873 (archive conversion) and #4889 (Parquet precision) were excluded from implementation.

A publication-time refresh fetched `origin/main` at `8b9bf842ef8775f280f8a55d1a746069582b5008`. Its only advancement beyond the measured baseline was [#4899](https://github.com/rodoHasArrived/Meridian-main/pull/4899), with two commits and 17 paper-execution/configuration/documentation/test paths; none overlaps this batch. The measured source baseline remains the exact commit stated above. Rechecking all 25 open PRs found no selected implementation, test, probe or dated-report overlap. The Contracts README also changes in #4733, #4861 and #4812. Other Contracts project work is present in #4897, #4883, #4874, #4800, #4858, #4862, #4846, #4854, #4855, #4860 and #4748; unrelated Contracts tests change in #4733 and #4800.

The final publication refresh found main unchanged and one new open PR, [#4900](https://github.com/rodoHasArrived/Meridian-main/pull/4900), which adds same-project overlap in `Api/UiApiRoutes.cs` without touching this batch. The previous 25 PRs had unchanged update timestamps; the new PR's full file list was inspected. Across these 26 PRs, exact selected-path overlaps remain confined to the Contracts README above; none changes the reviewed `SRC-CONTRACTS` fingerprint.

### What changed and why this alternative won

The production change is confined to `SecurityCurveRules.ValueAt`. It scans stable points for the nearest left and right dates, retaining the last equal-date left point and the first equal-date right point. This reproduces stable ordering without allocating a sorted array per payment. Existing `DiscountFactorAt`, F# pricing, arrangement, bond-performance and ALM callers use the same public API and receive the change automatically. The benchmark executes the real F# caller; it does not substitute a model of it.

The larger prepared-curve alternative could copy/sort once and use binary search or a retained valuation-date factor. It was not implemented: the smaller scan already produced consequential measured savings without a new API, preparation lifetime, cache identity, invalidation mechanism or consumer-specific state. Preparation/binary search remains a future experiment for very large pillar populations, not a measured additional gain. Parallel valuation would add scheduling and isolation concerns without removing the redundant work. Global caching would add revision/scope risks that this change does not need.

For the actual array/list populations, lookup changes from sorting plus scanning with O(P) temporary allocation to an O(P) scan with O(1) additional state. The method still scans every pillar on every call. It neither normalizes nor publishes data. Curve validation, retained identities, content hashes, serialization, rate-policy admission, account authorization and historical selection are untouched.

### Controlled measurement method

| Dimension | Recorded condition |
| --- | --- |
| Source | Baseline `7760d0cbee597a4528cc563332a8017d71e6487e`; candidate differs only in the interpolation method for the measured assemblies. Candidate `SecurityCurves.cs` Git blob: `e220e4f800c0e947bf65c419988da991e207c87f`. |
| SDK / runtime | Pinned SDK 10.0.100; .NET 10.0.0; Release; workstation GC; tiered compilation disabled in both builds. |
| Host | Debian GNU/Linux 13, Linux 6.18.64, x64; Intel Xeon Platinum 8573C; nine exposed logical CPUs; approximately 9.7 GiB RAM; no swap. |
| CPU control | Every controlled child pinned to Linux logical CPU 0. Each child reports its actual processor count. |
| Fixtures | Fixed synthetic USD curves and signed payments. Every fifth instrument is negative. Principal and coupons vary deterministically; no provider, account or database is accessed. |
| Timing | One complete traversal of 1,000 schedules through `FixedIncome.Discount`, including decimal accumulation and writes to a preallocated result array. |
| Excluded work | Building, process startup, fixture creation, digesting, JSON reporting and metrics reads. |
| Samples | Two fresh processes per build/case, seven samples per process: 14 measured samples per build/case. One reference evaluation plus two warmups precede each process's samples. |
| Ordering | Baseline then candidate in round one; candidate then baseline in round two. No competing task builds during measurements. |
| Cache / GC | In-memory fixtures, warm process. Full blocking compacting collection before each sample, outside timing. No disk/database cache experiment. |
| Memory | Calling-thread allocation during synchronous work. Current working set and OS lifetime process high-water mark recorded separately. |
| CPU | Process CPU time includes runtime threads. Roughly one logical core remains busy during computation; lower CPU duration is not a claim of lower instantaneous utilization. |
| Statistics | Median, range, sample standard deviation and coefficient of variation. Fourteen samples from two processes do not establish production p95/p99 latency. |

The initial exploratory all-case baseline had approximately 29% coefficient of variation in the unshifted case. Both exploratory builds are retained, but they are not pooled into the final comparison because they used different affinity/process isolation. All controlled observations, including slower ones, are included. No production capacity, cold-start, UI, database, cancellation-latency or background-interference result is inferred.

### Before-and-after results

Each large-case operation values 120,000 payments. The small-curve control values 12,000 payments. The shock is the existing continuously compounded F# short/long rate twist; its numerical method is unchanged.

| Workload | Baseline median | Candidate median | Absolute reduction | Reduction | Allocated bytes, before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1,000 instruments × 120 payments; 60 pillars | 365.946 ms | 203.335 ms | 162.611 ms | 44.44% | 418,560,000 → 0 |
| Same population, 25 → 150 bp twist | 548.353 ms | 265.234 ms | 283.119 ms | 51.63% | 427,184,000 → 8,624,000 |
| 1,000 instruments × 12 payments; two pillars | 13.073 ms | 6.850 ms | 6.223 ms | 47.60% | 8,448,000 → 0 |

| Workload | Baseline range | Candidate range | Baseline / candidate CV | Mean process CPU, before → after | Mean generation-0 collections, before → after |
| --- | ---: | ---: | ---: | ---: | ---: |
| 60 pillars | 350.411–460.158 ms | 194.744–262.973 ms | 7.24% / 9.77% | 373.149 → 209.611 ms | 200 → 0 |
| 60 pillars with twist | 426.780–623.478 ms | 255.054–289.097 ms | 14.26% / 3.12% | 514.157 → 265.949 ms | 204 → 4 |
| Two pillars | 11.630–15.157 ms | 6.125–9.219 ms | 8.00% / 11.82% | 13.116 → 7.187 ms | 4 → 0 |

Median instrument throughput was 2,733 → 4,918/s for the unshifted case, 1,824 → 3,770/s for the twist, and 76,516 → 145,986/s for the small case. These are rates within this calculation boundary, not complete application throughput. Generation-1/2 collections were zero during controlled timed samples; forced pre-sample collections are excluded.

Maximum OS process-lifetime working sets were 84,946,944 → 83,177,472 bytes for the unshifted case, 85,147,648 → 84,234,240 for the twist, and 65,335,296 → 60,469,248 for the small case. They include runtime startup and fixture setup. The modest differences do not support a broad live-heap or machine-capacity claim despite the large reduction in temporary allocation. Storage size and database query count are unchanged (no storage/query operation in this boundary). There is no cache or background maintenance cost. The three workload improvements must not be added together.

### Financial equivalence and preventive coverage

All controlled samples and both exploratory builds produced the same 1,000 ordered per-instrument canonical decimal values for each fixture. Their exact total checksums are:

| Fixture | Preserved decimal total |
| --- | --- |
| 60 pillars | `7318010.2307103290876312872996` |
| 60 pillars with twist | `6488818.0937729753332132093048` |
| Two pillars | `6799718.9869457868025526599641` |

The probe independently checks a two-pillar example: factors 0.8 at day 10 and 0.4 at day 20 imply 0.6 at day 15. At valuation day 10, `(100 + 20) × (0.6 / 0.8) − 10 = 80` exactly. Ordered output digests use invariant `G29` text; they verify canonical numeric equality, not internal decimal scale bits.

The new `SecurityCurveInterpolationTests` contains 33 discovered cases. It adds independently stated examples, 10,240 seeded comparisons with the frozen original implementation, decimal-bit equality, empty/single/unsorted/duplicate populations, all curve kinds and legacy undefined-kind behavior, negative rates, factors above one, missing versus zero, rebasing, DateOnly extremes, null input failures, exact-knot overflow, high-scale decimals and large-value cancellation. It verifies unchanged input order, between-call updates and eight parallel independent versions sharing identifiers.

The allocation guard warms the method, then measures 4,096 payment discount lookups without timing thresholds. Against the original implementation, 32 cases passed and this guard alone failed with 3,145,728 allocated bytes. After the change, the full owning project passed **1,081 tests, zero failed, zero skipped**, including the guard. The 33 new cases are part of that 1,081 total and are not counted twice.

One pre-existing numerical edge case was explicitly characterized: an exact later pillar can return zero rather than a tiny positive value when the preceding value is near `decimal.MaxValue`, because the original subtraction/addition loses that tiny value. Opposing extreme values can overflow. This performance change preserves those results and failures. Any decision to change exact-knot arithmetic is a separate numerical-correctness change requiring its own review; no practical production impact of those extreme inputs was measured.

### Independent critique and residual risks

A separate agent reviewed the production diff, test cases and probe for Level 2 financial equivalence and resource behavior and found no material blocking defect. This is AI review, not independent human approval. Its interpretation limits were incorporated: canonical-text digest versus decimal bits, lifetime peak versus live heap, controlled GC versus normal application cadence, and latency variability.

A final independent evidence check recomputed the statistics from all 84 raw samples and verified fixture/runtime/SDK/GC/build compatibility and the recorded TRX outcomes. It identified a preventive improvement to the reusable comparison script: reject mismatched fixtures, measurement methods, build/runtime conditions or unchanged-consumer assembly identity before summarizing. That guard was added and validated against all 12 stored reports plus eight deliberately mismatched inputs; the pricing/source binaries and recorded measurements did not change.

Published versions are treated as stable inputs during a lookup. Neither the old materialization nor this method promises an atomic snapshot while another thread mutates a backing list. No new shared mutable state is introduced. Linear complexity assumes constant-time indexing, as in the current arrays/lists; arbitrary custom `IReadOnlyList` implementations are not a measured workload.

Full ALM/arrangement request latency includes schedule construction, evidence selection, authorization and storage beyond this boundary. Those consumers receive the shared method change, but their complete request speedup is unmeasured. The shifted consumer still allocates 8,624,000 bytes per representative operation. More extensive prepared-curve reuse, margin-stress history, catalog copies, retained-run hydration, exact SQL export sorting and mixed-workload admission remain candidates in the portfolio.

### Validation and publication record

The initial implementation contract and source baseline were recorded before production edits. Exact commands and final gate outcomes are completed below before publication; no pending item is a passed check.

- Baseline pricing build: `dotnet build src/Meridian.FSharp.Pricing/Meridian.FSharp.Pricing.fsproj -c Release -m:2 /nodeReuse:false` — passed, with existing XML-documentation warnings.
- Initial probe build with `-m:2` — failed with exit 1 and zero reported compiler errors. `buildctl.py validation-status --summary` reported no active lock; `dotnet build-server shutdown` was run. Retrying with `-m:1 /p:UseSharedCompilation=false` passed. No source/test rule was weakened.
- Baseline focused regression: `dotnet test tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj -c Release -m:1 /nodeReuse:false /p:UseSharedCompilation=false --filter FullyQualifiedName~SecurityCurveInterpolationTests --logger 'trx;LogFileName=curve-baseline.trx' --results-directory ../logs/test-results` — 32 passed, one expected allocation failure, zero skipped.
- Optimized owning project: same test project/configuration without the filter, TRX `contracts-optimized.trx` — 1,081 passed, zero failed/skipped.
- First broader consumer attempt: `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release -m:1 /nodeReuse:false /p:UseSharedCompilation=false --filter 'FullyQualifiedName~SecurityCurveRulesTests|FullyQualifiedName~AssetLiabilityEngineTests|FullyQualifiedName~ArrangementValuationTests' --logger 'trx;LogFileName=curve-consumers.trx' --results-directory ../logs/test-results` — blocked before test execution: `csc` exited 137 compiling the unchanged `Meridian.Ui.Shared` dependency. Resource termination is likely; OS/cgroup evidence establishing its cause was unavailable. The filter does not reduce that project's unconditional compile dependencies. No selected consumer tests are counted as passed from this attempt.
- Serialized consumer retry: `python build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --configuration Release --filter 'FullyQualifiedName~SecurityCurveRulesTests|FullyQualifiedName~AssetLiabilityEngineTests|FullyQualifiedName~ArrangementFinancialsTests' --queue --shutdown-build-servers` — restored successfully and built 46 dependency projects, including `Meridian.Ui.Shared`. The final `Meridian.Tests` compilation was then terminated with `csc` exit 137 after 832.8 seconds of building; zero tests executed. The corrected arrangement filter names the actual `ArrangementFinancialsTests` class. This supported retry preserved generators/analyzers and used isolated outputs, one MSBuild node, `BuildInParallel=false` and `UseSharedCompilation=false`. A further local repeat was not justified; these existing consumer tests remain for a host with sufficient build capacity.
- Probe builds: `dotnet build benchmarks/Meridian.CurveValuation.Probe/Meridian.CurveValuation.Probe.csproj -c Release -m:1 /nodeReuse:false /p:UseSharedCompilation=false` — baseline and candidate passed. Complete output directories were preserved separately.
- Controlled comparison: `python3 benchmarks/Meridian.CurveValuation.Probe/compare.py --baseline-dir ../measurement-builds/baseline-verified --candidate-dir ../measurement-builds/optimized --output-dir ../measurements/controlled --repetitions 7 --warmups 2 --cpu 0` — 12 child runs, 84 measured samples total, all cross-build numeric checks passed.
- `python build/python/cli/buildctl.py recommend-validation --changed-file src/Meridian.Contracts/SecurityMaster/SecurityCurves.cs --changed-file tests/Meridian.Contracts.UnitTests/SecurityCurveInterpolationTests.cs --changed-file benchmarks/Meridian.CurveValuation.Probe/Program.cs --json` — inspected. Broad transitive UI/test recommendations were separated from the narrow numerical change.
- `python build/python/cli/buildctl.py gated-tests --base origin/main` — identified 12 PostgreSQL-gated tests in two classes. They were not executed here: no Docker/PostgreSQL instance was available, and persistence code/schema did not change. This is not a claim that they passed.
- `dotnet format whitespace . --folder --verify-no-changes --verbosity minimal --include src/Meridian.Contracts/SecurityMaster/SecurityCurves.cs tests/Meridian.Contracts.UnitTests/SecurityCurveInterpolationTests.cs benchmarks/Meridian.CurveValuation.Probe/Program.cs` — passed.
- `python3 build/scripts/ai-architecture-check.py --src src/Meridian.Contracts --json check` — passed its critical-finding gate: zero critical findings, 32 warnings. The warning in `SecurityCurves.cs` concerns the unchanged JSON serialization at line 279, outside this diff.
- `python3 build/scripts/ci/<check>.py` for `check-file-size`, `check-inline-sha256`, `check-test-skip-register`, `check-dashboard-type-barrel` and `check-duplicate-helpers` — all five passed. No ratchet baseline or skip registration was relaxed.
- `python3 build/scripts/docs/validate-doc-hashes.py --write-module SRC-CONTRACTS --summary` — refreshed only the intentionally reviewed Contracts module after its README update.
- First `python build/python/cli/buildctl.py regen --fix` — required browser step failed with Node exit 134 and an explicit JavaScript heap-out-of-memory error near the roughly 2 GiB default allowance. All documentation steps completed; the optional Docker/PlantUML step was unavailable (exit 127). This attempt did not establish generated-file freshness. The subsequent run uses a process-local Node heap allowance and sequential heavy build work, without changing application settings or disabling any gate.
- `NODE_OPTIONS="${NODE_OPTIONS:-} --max-old-space-size=4096" python build/python/cli/buildctl.py regen --fix` — passed and converged in two passes. The browser build completed TypeScript checking, design-system validation and bundle generation; it reported a large-chunk warning. All 33 core documentation-automation checks passed. Docker/PlantUML remained an unavailable optional step and is not counted as passed. The pinned docs Python dependencies were installed into a task-local directory and exposed through `PYTHONPATH`; no repository dependency or lockfile changed.
- `git diff --check` — passed. The initial staged whitespace check also covered newly added files and caught four Markdown hard-break spaces in this report; they were removed before publication. Final publication uses `python build/python/cli/buildctl.py push-readiness --run-pre-push --merge-preview` after committing, and the installed hook verifies formatting, ratchets and the exact regenerated tree. The draft PR records those push-time outcomes and the verified remote head; live hosted-check status remains in GitHub.

The complete `bash scripts/ci.sh` / verify-fast suite was not run. Full Windows UI interaction, complete browser/runtime profiling, live-provider workloads and production database tests were not performed. The owning financial tests and actual consumer probe passed; the larger consumer test assembly is an explicit build-capacity limitation, not a passed or skipped test run. Hosted GitHub checks remain the merge authority. Publication is draft only; this task does not merge, approve or mark the draft ready.
