# Runtime performance implementation contract: retained-fill attribution

Review date: **2026-12-29, America/Phoenix**. Reviewed baseline:
`a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`.


## Integration update after the measurement baseline

Before publication, main advanced to **`9b13a1c6d7d45b96d8508b7ada872642e0d01472`** (2026-12-29 18:37:48 America/Phoenix), including [#5071](https://github.com/rodoHasArrived/Meridian-main/pull/5071) and [#5046](https://github.com/rodoHasArrived/Meridian-main/pull/5046). This branch was rebased onto that exact commit. The comparison source, strategy models, promotion consumer, parity consumer and Backtesting.Sdk paths are unchanged between the original measurement baseline and the refreshed integration base. The candidate comparison source remains exactly the measured source SHA-256.

#5071 delivered a separate reconciliation-security preparation optimization. Its source and results were preserved, along with both benchmark dispatchers and both README sections. Its [21-opportunity reconnaissance](runtime-performance-opportunities-2026-12-29.md) remains a separate existing report; this batch's [22-opportunity assessment](runtime-fill-attribution-opportunities-2026-12-29.md) has a distinct filename. The shared notice-selection, profile-filter, factor-drift and deferred-browser hypotheses remain unmeasured follow-ups. #5046's open-break batching is now delivered, superseding its earlier open-PR status in the dated snapshot below.

The primary and sampler-control measurements remain labeled with **a04e8af**; they are not relabeled as a new full benchmark at **9b13a1c**. Post-integration verification passed: the affected Strategies project rebuilt with analyzers enabled (6 existing warnings, 0 errors), the probe and harness built with 0 warnings/errors, the same 27 financial cases passed, and the wide correctness smoke matched the original complete result. These receipts are recorded separately in [integration provenance](../../benchmarks/results/fill-attribution-2026-12-29/integration-provenance.json). The reconciliation measurements are stage-specific prior evidence and are not additive to this fill-attribution gain.

## Selection and scope

The source, existing benchmarks, financial contracts, and active performance PRs were reviewed before selection. This batch targets the retained research/backtest versus observed fill comparison used by parity reporting and promotion disclosures. Document ingestion is excluded. All fixtures are synthetic; no production database, account, or execution environment is accessed.

This contract was recorded **before editing the production comparison**. The baseline source shows repeated full-population scans for each symbol/side key and each reported symbol. At contract registration this was a scaling hypothesis; the baseline selection evidence below established its cost for the synthetic workload.

## Baseline workload and measurement

Measure 1, 10, 100 and 1,000 symbols, with 20 orders per buy/sell side per symbol. Include mixed partial fills, quantity/price/commission differences, missing and additional orders; also measure identical economics at 1 and 1,000 symbols. Fixture construction, correctness assertions, serialization, and hashing remain outside the timed production `Compare` call.

Use the same Release build settings, benchmark code, .NET runtime, runtime configuration, environment, and inputs for both revisions. Run independent fresh processes in alternating baseline/candidate order, with five warmups and 31 measured comparisons per process, three process pairs per scenario. Save every sample and the complete financial output. Record environment, source and binary identities, medians, per-process p95, variability, allocations, CPU, GC and sampled memory. Do not aggregate improvements from overlapping changes as independent gains. No build runs concurrently with measurements.

These are warm in-process, CPU/memory comparison measurements on a shared Linux development host. They do not establish application startup, PostgreSQL, disk, Windows/WPF, browser, network or production latency. Ten-millisecond memory sampling can miss short peaks; process CPU and GC include the sampler.

Before the first measurement, the shared host showed substantial memory pressure and killed a baseline compiler process. The comparison therefore uses the host runtime settings with an explicit **512 MiB managed-heap ceiling** and a .NET processor count of four for both revisions. The complete runtime configuration and effective GC memory limit are retained with the receipts. The recorded OS affinity permits nine logical CPU IDs; this was not a physically isolated four-core machine. These settings establish a controlled constrained-host experiment, not a claim about production hosts with different runtime and memory settings. Compiler heap limits are separate from the measured-process settings.

## Existing financial behavior and invariants

- Use the existing shared inclusive UTC-date period and missing-evidence behavior.
- Preserve order identity fallback from empty order ID to fill ID, normalized symbol and buy/sell scope.
- Preserve partial-fill quantity, decimal weighted average price, total commissions and earliest fill timestamp.
- Preserve stable sorting by timestamp, signed quantity and price, key encounter order and inclusive one-day greedy pairing.
- Preserve raw decimal accumulation order and existing rounding boundaries. Do not calculate overall totals from rounded symbol subtotals.
- Preserve signed delay handling, including the negative delay chosen for equal absolute early/late ties.
- Preserve every DTO field, detail string, ranked top-ten row, null and zero distinction against the baseline.
- Preserve input immutability and invocation-local state under concurrent comparisons.
- Preserve the real parity consumer's account scope and comparability decision and the promotion consumer's disclosure/acknowledgment behavior. The calculation grants no authority.

## Intended optimization

Replace repeated per-key filtering with two invocation-local order lookups. Replace repeated symbol-summary scans with one local counter/effect accumulator per symbol. Keep the pairing algorithm and global financial sums unchanged. Do not introduce global caches, parallel decimal arithmetic, persistence mutations, settings, service lifetimes or new background work.

All additional memory is request-local and released with the comparison. There is no storage migration, persistent invalidation or recovery mechanism. The API has no cancellation token; this change makes no cancellation-latency claim.

## Preregistered acceptance criteria

1. At 1,000 symbols, reduce the median of comparable process medians by **at least 25%** across three baseline/candidate process pairs.
2. Keep median allocation per comparison **within 5% of baseline** at that population.
3. Report small-case overhead; investigate an absolute median increase above **0.5 ms** at one symbol.
4. Require identical complete serialized financial results and digests across both binaries and all repetitions, plus the independent hand-calculated fixture oracle.
5. Pass focused financial regression tests covering identity, partial fills, rounding, missing values, boundary/tie ordering, ranked summaries, concurrency/input immutability and actual parity/promotion consumers.
6. Compile affected production and benchmark code and record the exact passed, failed, skipped and unexecuted validation. Hosted gates and independent human review remain required for merging.

The timing thresholds are opt-in acceptance criteria for this experiment, not fragile ordinary CI tests. Normal CI uses deterministic financial assertions.

## Rollback

Narrow or revert the production optimization if it produces any financial or detail-text difference, changes ordering, mutates input, fails concurrency isolation, exceeds the preregistered allocation budget, or has no meaningful measured benefit. Reverting requires no data migration or cache reset. Report separately any unrelated financial defect discovered; do not fold it into this performance batch.

## Active overlap

PR #4800 changes the same private pairing helper into a generic timestamp-selector helper. This batch leaves that algorithm unchanged and concentrates on the caller and summary construction. Integration of both requires combined regression validation. The broader assessment records excluded overlapping performance work, including #5040, #5046, #5051 and #5047, and delivered baseline improvements such as #5022 and #5039.

## Baseline selection evidence

Before any production edit, the real baseline `Compare` method passed the independent oracle at 1,000 mixed symbols (40,000 expected and 48,000 observed fill rows). One warmup and three exploratory samples measured 4,874.3434, 8,894.9375 and 5,046.7150 ms (median 5,046.7150 ms). These small-sample results justified testing the selected repeated-scan reduction; they are not the final acceptance comparison and have no p95 claim. The receipt confirms .NET10.0.0, four processors, server GC and an effective 536,870,912-byte heap limit.

The standalone `Meridian.FillAttribution.Probe` references the actual Strategies project and links the same workload, resource probe and BenchmarkDotNet class used by the full suite. It follows the repository's existing standalone probe pattern. The full suite's unrelated Application dependency repeatedly hit compiler exit137 on this shared host; no Application behavior is changed. The focused probe compiled with zero warnings/errors using already compiled baseline project references. Baseline production and benchmark binaries were copied separately; shared unchanged dependency binaries were hashed for later identity verification.

## Implementation and rejected alternative

The retained implementation makes two complementary changes in the existing production method:

1. Count each normalized symbol/side group, allocate one exact-size array per group, and fill those arrays in the original sorted order. The original key-encounter loop passes those arrays to unchanged `Pair`.
2. Traverse the existing pair and unmatched lists once to accumulate each symbol's counts and raw decimal effect, then apply the existing rounding, ranking and top-ten limit.

`ReadOrders`, shared dates, missing-evidence checks, one-day matching, global price/fee/notional sums, signed delays and detail text are unchanged. The optimization is reached by existing parity and promotion callers; no separate fast path or unused service is introduced. It changes neither contract multipliers nor existing quoted-unit financial semantics.

The first prototype used `ToLookup` followed by array copies for `Pair`. It preserved the complete financial output and had a 110.8529 ms pilot median, but a warmed allocation check showed 32,243,200 versus 30,044,368 bytes per comparison, **7.3186% higher**, exceeding the preregistered 5% budget. That implementation was rejected. Exact-size group arrays reduced the candidate allocation pilot to 30,538,064 bytes, **1.6432% higher** than that warmed baseline check. These pilot observations selected the final implementation; final acceptance uses the separate full paired experiment below.

The arrays and counters are invocation-local, with no cache lifetime, invalidation, persistence, background task, authorization or recovery change. All group arrays coexist during a comparison; total allocation and peak live memory are distinct costs. Existing global order sorting and paired-delay sorting remain, so the complete operation is not claimed to be linear.

## Financial regression proof

The unchanged baseline and final candidate each passed **27 focused cases, with 0 failures and 0 skips**: six existing attribution cases, 19 new cases and two existing parity cases. The new tests independently establish mixed-side effects, partial-fill VWAP, quantity differences, identity fallback and symbol/side scope, inclusive pairing boundaries, stable sort ties, signed-delay ties, missing-versus-zero values, ranked rows, midpoint rounding, 24 concurrent isolated calls and input immutability.

Independent examples include a 22 price effect on 2,280 shared reference value (96.49 bp), 3.20 fee difference and 170 unmatched value; a 101.20 partial-fill VWAP producing a 2 effect (15.82 bp); and sub-penny effects totaling 0.01 overall while the individual symbol rows round to 0.02 and 0.00. Summing rounded symbol rows would therefore be wrong. The actual parity source preserves account boundaries and the comparability verdict; real promotion evaluation retains the disclosure without writing authority.

The local harness references the real Strategies project and source-links the complete unchanged parity service and three whole test files. It does not substitute financial logic. It is temporary validation scaffolding and does not replace the normal `Meridian.Tests` project, Ui.Shared assembly packaging, DI/HTTP composition or hosted gates. Both successful TRX files are retained; an earlier launch aborted before discovery because an interrupted build left a zero-byte runtimeconfig, and is not counted as a passing test run.

Independent AI critique found no blocking financial-equivalence defect in the final grouping and summary changes. This critique is not independent human approval. The direct #4800 helper overlap still requires combined regression validation when integrated.

## Reproduction

The focused probe and full BenchmarkDotNet suite compile the same workload and fixture. The probe's project reference is the actual production Strategies assembly, without the full benchmark project's unrelated application-host graph.

Create separate checkouts of the recorded baseline and candidate. Copy the candidate's `benchmarks/Meridian.FillAttribution.Probe` directory and the two `StrategyFillAttribution*` benchmark source files into the baseline checkout, preserving its original production code. Use the same SDK, Release configuration, fixture source and compiler options for both builds. For an ordinary development host:

```sh
dotnet build benchmarks/Meridian.FillAttribution.Probe/Meridian.FillAttribution.Probe.csproj -c Release
dotnet run --project benchmarks/Meridian.FillAttribution.Probe/Meridian.FillAttribution.Probe.csproj -c Release --no-build -- --fill-attribution --symbols 1000 --repetitions 31 --warmups 5 --label smoke
```

The second command is a single-process probe, not the complete paired experiment. `benchmarks/run-fill-attribution-pairs.py` accepts the two built probe DLLs, a shared complete runtime configuration, source-revision labels and a new output directory. It alternates process order, rejects mismatched scenario labels or financial outputs, and retains every sample. Its opt-in thresholds are not normal CI wall-clock assertions. The measured run uses the retained shared runtime configuration with four processors and the 512 MiB managed-heap ceiling; the ordinary smoke command above uses the project's defaults instead.

For the equivalent BenchmarkDotNet class, run the focused project with `--filter '*StrategyFillAttributionBenchmarks*'`. The fixed-iteration paired results below are the acceptance evidence; no BenchmarkDotNet measurement is claimed unless separately recorded.

## Controlled results and exact validation

The complete preregistered experiment finished with exit **0** and **no acceptance failures**: six scenarios, three alternating baseline/candidate process pairs per scenario, five warmups and 31 measured comparisons per process. All **1,116 measured complete outputs** matched within and across revisions and passed the independent financial oracle. There were 180 additional warmups. The selected production source remained unchanged throughout the experiment.

Raw evidence is retained under [the dated results directory](../../benchmarks/results/fill-attribution-2026-12-29/README.md), including all process commands, samples, complete outputs, runtime configuration and environment. The reviewed baseline is `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`; candidate production-source SHA-256 is `78e20ff3bfd9675124a31bebc6d5f77cdd9d96f878f672f84d90646250cd177a`.

### Latency and allocation

Each duration is the median of three process medians, in milliseconds. Every symbol contributes 40 expected and 48 observed fill rows. Allocation is the median measured-thread allocation per call, in decimal MB (1 MB = 1,000,000 bytes).

| Case | Symbols | Baseline ms | Candidate ms | Absolute reduction ms | Reduction | Allocation MB, baseline → candidate | Allocation change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| mixed | 1 | 0.2474 | 0.2375 | 0.0099 | 4.00% | 0.047576 → 0.046808 | -1.61% |
| mixed | 10 | 2.3152 | 1.7554 | 0.5598 | 24.18% | 0.402768 → 0.399888 | -0.72% |
| mixed | 100 | 56.3042 | 21.7550 | 34.5492 | 61.36% | 3.642592 → 3.110328 | -14.61% |
| mixed | 1,000 | 6,000.2926 | 113.6633 | 5,886.6293 | 98.11% | 30.560696 → 30.020168 | -1.77% |
| identical | 1 | 0.1475 | 0.1468 | 0.0007 | 0.47% | 0.046504 → 0.045736 | -1.65% |
| identical | 1,000 | 5,968.3467 | 107.2586 | 5,861.0881 | 98.20% | 29.950960 → 29.927224 | -0.08% |

The one-symbol timing differences are tiny relative to process variability; they establish no material small-case regression in these trials. They should not be marketed as meaningful percentage gains. The wider populations demonstrate the repeated-scan scaling cost for this fixture. These two complementary production changes were measured together; no separate or additive gains are asserted.

| Preregistered criterion | Mixed / 1,000 | Identical / 1,000 | Verdict |
| --- | ---: | ---: | --- |
| Median reduction ≥25% | 98.11% | 98.20% | Passed |
| Measured-thread allocation increase ≤5% | −1.77% | −0.08% | Passed |
| One-symbol absolute increase ≤0.5 ms | −0.0099 ms | −0.0007 ms | Passed |
| Complete output and independent oracle | Every measured output | Every measured output | Passed across all six scenarios |

### Variability, CPU, GC and memory

| Wide case / revision | Process median range ms | Per-process p95 range ms | Mean process CPU ms/call | Median lifetime peak RSS MiB | GC counts, gen 0 / 1 / 2 | Total measured GC pause ms |
| --- | ---: | ---: | ---: | ---: | --- | ---: |
| mixed / baseline | 5,345.43–6,776.85 | 8,562.13–8,871.72 | 6,511.52 | 244.04 | 88 / 86 / 64 | 1,342.415 |
| mixed / candidate | 105.36–137.74 | 144.35–206.28 | 191.26 | 225.75 | 83 / 81 / 68 | 520.790 |
| identical / baseline | 5,008.74–6,183.90 | 6,369.67–10,287.90 | 6,271.95 | 252.04 | 88 / 84 / 64 | 996.428 |
| identical / candidate | 99.45–116.80 | 125.41–269.16 | 175.40 | 232.28 | 80 / 80 / 65 | 402.076 |

GC counts and pause durations aggregate the 93 measured calls per wide-case revision. Process CPU includes GC and the periodic resource sampler. The raw receipts retain individual samples, medians, p95 values and median absolute deviations. With 31 samples per process, the reported p95 is a descriptive order statistic, not a production tail-latency guarantee or a confidence interval. The host is shared and observed process variability is substantial.

The Linux host reported an AMD EPYC 9V74 model, Debian 13, Linux 6.18.64, approximately 9.7 GiB total host memory, .NET SDK 10.0.100 and runtime 10.0.0. `DOTNET_PROCESSOR_COUNT=4` controls the .NET processor count; OS affinity allowed CPU IDs 0–8 and an effective CPU quota was not verified. The explicit 512 MiB ceiling applies to the managed heap, not total process memory. Source/output storage was on container filesystems; this CPU/memory experiment establishes no SSD or database throughput.

Use measured-thread allocation for the implementation allocation claim. The resource sampler itself performs duration-dependent work: in the mixed wide trials, process-wide allocation outside the measured thread was roughly 333–405 MB per baseline process versus 7–8 MB per candidate process. Process-wide allocation therefore overstates the code allocation saving. GC pause time fell in absolute terms, but gen-2 counts rose and pause fraction increased as total duration became much shorter. No uniform GC-count or pause-fraction improvement is claimed.

Lifetime RSS includes setup and warmup. Sampled managed bytes include uncollected objects, and the 10 ms sampler can miss short peaks. Those supplementary observations are not a hard peak-memory bound. Storage format, persisted data size and database query count are unchanged by this in-memory calculation.

### Periodic-sampler sensitivity control

The primary experiment exposed duration-dependent sampler overhead. A separate mixed/1,000-symbol control uses four fresh processes in baseline/candidate/candidate/baseline order, five warmups and 11 measured calls per process. Both variants use the identical updated probe binary with periodic sampling disabled; the retained production DLL hashes and shared runtime-configuration hash must match the primary manifest. Per-call timing, allocation, CPU and GC counters remain. Sampled resource metrics are explicitly null, and no p95 is reported from these 11-sample processes. This control checks persistence of the gain; it does not isolate the sampler's exact overhead on a shared host.

The control completed successfully, with the following process medians. Both production assembly hashes and the shared runtime-configuration hash matched the primary manifest; all four control processes used one identical updated probe binary. All 44 measured outputs matched the complete primary financial result and the independent oracle.

| Pair / order | Baseline ms | Candidate ms | Baseline / candidate ratio | Reduction |
| --- | ---: | ---: | ---: | ---: |
| 1: baseline → candidate | 6,440.2739 | 144.7222 | 44.50× | 97.75% |
| 2: candidate → baseline | 9,428.4282 | 102.1667 | 92.28× | 98.92% |

The large improvement persists without the periodic sampler. Allocation increased by 1.65% and 1.68% in the control pairs, compared with a 1.77% reduction in the primary mixed experiment. The supported allocation conclusion is preservation of the 5% budget; a reliably lower allocation count is not established. The control ran later on the same shared host and used fewer samples, so it neither estimates the sampler's exact overhead nor supplies a universal intrinsic-speedup ratio. The primary measurements remain the preregistered acceptance experiment. The optional sampler switch and whitespace formatting were added after that experiment; the timed production method, fixture economics and primary production binaries remained unchanged. Original primary receipts predate the explicit sampling-enabled marker and always used periodic sampling.

### Validation and remaining gates

The focused financial proof and exact compiler/test commands are recorded in [validation.md](../../benchmarks/results/fill-attribution-2026-12-29/validation.md). The baseline passed 27 cases; the candidate passed the same 27 cases and passed them again after test-file whitespace formatting. Each run had zero failures and zero skips. The updated probe and final focused harness compiled with zero warnings/errors using retained production references.

During the measurement phase, the production source compiled successfully with the SDK-generated Roslyn arguments, optimized Release output, nullable checking, deterministic compilation and source generators retained. That compilation skipped analyzers and reported five warnings with no errors. Normal full Application/benchmark builds repeatedly recorded compiler exit 137, and an analyzer-enabled Strategies attempt recorded an out-of-memory exception. A later isolated analyzer-enabled compilation passed with seven warnings and no errors, and the incremental Strategies project build against retained dependencies passed with zero warnings/errors. These successes do not reclassify the earlier failures or establish a successful full transitive build, Ui.Shared packaging or complete application composition. The retained measured DLL remained byte-identical during those measurement-phase checks; the later integrated assembly has its own hash in the integration receipt.

The static architecture scan returned four critical findings and 121 warnings in existing Strategies files. Byte-for-byte comparison confirmed that every flagged file is unchanged from integration base `9b13a1c6d7d45b96d8508b7ada872642e0d01472`; the edited production file has no findings. This remains a failed baseline-wide scan. Central package checks for the benchmark projects passed. Final documentation, formatting, regeneration and pre-push outcomes are recorded in the PR and the final evidence archive.

PostgreSQL/recovery, full affected-project test rosters, Windows/WPF interaction, browser interaction and application startup were not exercised by this batch. No persistence contract or database query changed. The gated-test finder returned no directly matched gated classes; that text heuristic is not integration coverage. The full local aggregate was not run. Applicable hosted checks and owner review remain separate publication/merge gates.

### Critical review and next work

The independent financial and application reviews found no blocking equivalence defect in the final grouping or summary accumulation. They identified the sampler attribution issue, which prompted the separate control, and confirmed that all group arrays coexist during a comparison. The first prototype was rejected for exceeding its allocation budget. These AI reviews do not constitute human approval.

PR #4800 remains the direct integration overlap: it generalizes the pairing helper and adds a timestamp selector. This branch preserves that helper algorithm, so combining both changes still requires caller reconciliation and the complete financial regression suite. No combined-branch result is claimed. Wider PostgreSQL, historical acquisition, research coordination and physical-workstation opportunities remain in the [22-opportunity assessment](runtime-fill-attribution-opportunities-2026-12-29.md).
