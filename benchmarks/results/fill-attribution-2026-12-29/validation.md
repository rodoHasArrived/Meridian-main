# Validation ledger: retained-fill attribution

Review date: **2026-12-29, America/Phoenix**. Baseline: `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`. Final candidate production-source SHA-256 recorded by the controller: `78e20ff3bfd9675124a31bebc6d5f77cdd9d96f878f672f84d90646250cd177a`.

**Verified conclusion:** the same 27 focused cases passed against baseline and candidate, with zero failures or skips; a final formatted candidate rerun also passed. The primary six-scenario performance experiment and the separate periodic-sampler control both completed successfully with exact complete-result equality. The measured production assembly compiled through the captured Roslyn invocation; a later isolated analyzer-enabled compilation also passed, followed by a successful incremental Strategies project build against retained dependencies. The full transitive Application/benchmark and normal Meridian.Tests validation remain unverified locally.

The original nine-command receipt is retained as [focused-commands.json](validation/focused-commands.json). Structured compiler/build, complete financial-case and baseline-comparison receipts are retained in [validation/](validation/); raw logs, original TRX files and the temporary harness are included in the accompanying evidence archive. Original log filenames below are relative to the execution evidence directory. The command appendix preserves the executed paths and options; it is an execution record, not a requirement to use those machine-specific paths. The temporary source-review ledger preceded the final checks summarized here.

## Successful focused validation

| Operation | Actual result | Evidence |
| --- | --- | --- |
| Focused harness restore | Exit 0; project restored | `baseline-focused-tests-restore.log`; command 1 |
| Baseline harness build after generated-runtimeconfig repair | Exit 0; 0 warnings, 0 errors; 2.39 s build elapsed | `baseline-focused-tests-build-repaired.log`; command 2 |
| Baseline focused tests | **27 executed, 27 passed, 0 failed, 0 skipped/not executed** | `baseline-focused-tests-repaired.log`, `TestResults/baseline-fill-attribution-repaired.trx`; command 3 |
| Final candidate production compilation | Exit 0; 5 warning diagnostics, no error diagnostics; analyzers skipped, source generators retained | `candidate-exact-groups-csc.log`, `candidate-csc.rsp`; command 5 |
| Normal MSBuild output-copy target | Exit 0; production output copied | `candidate-exact-groups-copy.log`; command 6 |
| Baseline standalone probe build reusing compiled references | Build succeeded; 0 warnings, 0 errors; 11.00 s build elapsed | `baseline-probe-build-reuse.log`; exact invocation not present in the 9-row command receipt |
| Final candidate standalone probe build | Exit 0; 0 warnings, 0 errors; 6.88 s build elapsed | `candidate-exact-groups-probe-build.log`; command 7 |
| Candidate focused harness build | Exit 0; 0 warnings, 0 errors; 6.12 s build elapsed | `candidate-focused-tests-build.log`; command 8 |
| Candidate focused tests | **27 executed, 27 passed, 0 failed, 0 skipped/not executed** | `candidate-focused-tests.log`, `TestResults/candidate-fill-attribution.trx`; command 9 |

Both successful TRX files have outcome `Completed`, 27 individual passed results and zero error, timeout, aborted, inconclusive, not-runnable, disconnected or pending counters. Test identities independently confirm **6 existing attribution cases + 19 new cases + 2 existing parity cases** in each run. Console test durations were 505 ms baseline and 370 ms candidate; these are test-run durations, **not workload-performance measurements**.

The earlier baseline harness retry also built successfully with 0 warnings/errors (`baseline-focused-tests-build-retry.log`, 2.27 s). The empty `baseline-focused-tests-build.log` establishes no outcome and is not counted as a pass.

## Failed, aborted and incomplete attempts

| Attempt | Recorded outcome | Evidence |
| --- | --- | --- |
| Initial baseline full benchmark build | Application `csc` exit 137; controller recorded intentional interruption of the remaining build, exit 130; no successful completion | `baseline-benchmark-build.log`, `validation-attempts.md` |
| Bounded baseline full benchmark retry | Application and Strategies compiler exit 137; no successful completion summary | `baseline-benchmark-build-bounded.log` |
| Isolated unchanged Application build | Build failed; `csc` exit 137; 0 warnings, 1 error; 1m18.60s | `baseline-application-build-bounded.log` |
| Compile-only baseline full benchmark retry | Build failed; Application `csc` exit 137; 21 warnings, 1 error; 1m58.18s | `baseline-benchmark-build-compile-only.log` |
| First standalone probe build rebuilding references | Build failed; unchanged Contracts `csc` exit 137; 0 warnings, 1 error; 44.99s | `baseline-probe-build.log` |
| Candidate normal Strategies build | Build failed with `System.OutOfMemoryException` in Roslyn analyzer processing; MSBuild counted 159 error lines from the termination/stack trace; 25.38s | `candidate-strategies-build.log` |
| Candidate Strategies 768 MiB retry | Build failed; `csc` exit 137; 0 warnings, 1 error; 11.62s | `candidate-strategies-build-768.log` |
| Candidate Strategies compile-only retry | Build failed; `csc` exit 137; 0 warnings, 1 error; 16.54s | `candidate-strategies-build-compile-only.log` |
| Initial baseline focused test launch | **Aborted before discovery: 0 executed tests.** Runtimeconfig mapping failed with EINVAL/error 22. The controller removed the interrupted zero-byte generated runtimeconfig and rebuilt; the later 27-case pass is separate evidence | `baseline-focused-tests.log`, `TestResults/baseline-fill-attribution.trx`, command receipt |

The repeated exit-137 failures occurred under recorded host memory pressure; exit 137 alone does not identify its cause. The candidate analyzer attempt separately records an actual out-of-memory exception. No failed build or zero-test run is reclassified as successful. The normal `Meridian.Tests` project and full benchmark project have no successful local build/test result in this evidence set. A pre-reset build reported in `validation-attempts.md` lost its temporary outputs and logs and is not used as the final candidate verification.

## Direct compilation and harness limitations

Command 4 uses `SkipCompilerExecution=true` solely to obtain the SDK-generated compiler arguments. **It is not compilation.** The retained 486-argument response file preserves source/reference inputs, optimized Release output, C# 13, nullable checking, deterministic compilation, source-generator references and normal output/reference-output destinations. Actual compilation is command 5, run in `src/Meridian.Strategies`, followed by the normal `CopyFilesToOutputDirectory` target in command 6.

The response file contains `/skipanalyzers+`; this is not a passing analyzer run. The five final compiler warnings are CS2023 once, SYSLIB1034 three times and CS0105 once. CS2023 reports that `/noconfig` inside the response file is ignored; the invocation also passes `/noconfig` outside the response file, where it applies. No production source or repository governance setting was changed to obtain compilation. Subsequent focused builds use `BuildProjectReferences=false`, so they compile the probe/test sources against retained production artifacts; they do not rebuild or revalidate the complete transitive graph.

The uncommitted harness source-links the complete unchanged parity service and the three whole test files. Its real Strategies project graph supplies financial calculations, promotion, execution journal, read services, stores and contracts. Static preparation mapped 21 production projects with no Application reference (`local-test-harness/source-manifest.json`). The new promotion test calls real `PromotionService`; only its existing promotion-record-store dependency is substituted to assert no authority writes. The parity tests call real service source with the real in-memory `StrategyRunStore`.

This checks actual financial code and consumers, but not the normal Ui.Shared assembly packaging, full application/DI/HTTP composition, broad promotion suite, browser/WPF interaction, PostgreSQL, disk recovery or the full Meridian.Tests project. No hosted requirement or ordinary test source was excluded or modified by the harness.

`paired-binary-verification.json` records 128 baseline DLL identities and reports differences only in `Meridian.Strategies.dll` and `Meridian.FillAttribution.Probe.dll`. This supports artifact comparability; it does not replace source-level review or full builds. Measurements use separately retained baseline/candidate outputs and the shared runtime configuration, while compiler resource settings are separate.

## Financial invariants independently exercised

| Scenario | Independently established result/invariant |
| --- | --- |
| Mixed ALPHA/BETA buys/sells plus unmatched GAMMA/DELTA | Shared value 2,280; price effect **22** = 10 + 16 - 4; **96.49 bp**; fee difference **3.20**; unmatched value **170**; 3 pairs and 1 quantity difference |
| Wide universes of 1, 64 and 257 symbols | Each symbol costs **30** on shared reference value 2,100, giving **142.86 bp** and fee difference **3**; exactly 2 pairs per symbol and deterministic ranked rows |
| Partials and absent order IDs | Weighted actual A price **101.20** from 4 at 100 and 6 at 102; effect **2**, **15.82 bp**; earliest timestamp retained; empty order IDs use independent fill IDs |
| Identity, ordering and pairing boundaries | Same order ID stays separated by symbol and side; normalized symbols match; timestamp/quantity/price order and exact-key stability are retained; inclusive ±1 day pairs, one tick beyond does not |
| Equal absolute positive/negative delays | Median 0 and largest signed delay **-300 seconds** |
| Missing versus measured zero | Unmatched/no-pair metrics remain null; summary-only retained evidence remains unassessed; paired equal prices and fees yield actual zero |
| Ranked summaries | More than 10 symbols retain unmatched-count, absolute rounded-effect and ordinal-symbol ranking with exactly the established top ten |
| Sub-penny effects | Three +0.005 and one -0.005 effects total **0.01** overall; A rounds to **0.02**, B to **0.00**; fee difference **0.02**. Overall totals are not reconstructed from rounded symbol rows |
| Concurrent calls | 24 independent invocations retain their own symbol and exact expected decimal effect; input arrays remain equal to retained snapshots |
| Actual parity/promotion consumers | Financial warning/disclosure remains; account-bound access and missing foreign parent remain enforced; attribution does not convert incomplete controlled-parity evidence into agreement or record promotion authority |

These monetary figures are price-times-quantity units under the existing attribution contract, before contract multipliers; the tests introduce no currency conversion or floating-point monetary approximation. Decimal expectations are exact. Existing tests additionally cover shared-date exclusion, missed fills not shifting later pairs, equivalent fills, partial quantity differences and unavailable evidence. Timeouts bound the async tests; they do not measure cancellation latency. `Compare` exposes no cancellation token, so no cancellation-performance claim is made.

## Remaining validation boundaries

- Full transitive Application/benchmark builds, the normal Meridian.Tests project, wider affected consumer suites, Ui.Shared assembly packaging and HTTP/DI composition have no successful local result. Earlier full-build failures remain recorded above.
- The later isolated analyzer-enabled compiler run passed with seven warnings and no errors: CS2023 once, SYSLIB1034 three times, CS0105 once and CA1870 twice, all outside the changed production method. It changed only the analyzer toggle and diagnostic output destinations from the captured compiler response file. The measured candidate DLL remained byte-identical after the final incremental Strategies project build.
- The static Strategies architecture scan exited 1 with four critical findings and 121 warnings. Every file carrying a finding was independently compared byte-for-byte to the baseline and was unchanged; the edited production file has no findings. This is a failed baseline-wide scan, not a passing architecture gate. Central package checks across the benchmark projects passed with no findings.
- PostgreSQL, persistence/recovery, host startup, browser and Windows/WPF runtime validation were not exercised. No persistence or database query changed. The gated-test finder returned no directly matched classes, which is a text heuristic and not integration coverage.
- Full local `bash scripts/ci.sh` and `--lane verify-fast` were not run. At this baseline, verify-fast is the combined full .NET/browser aggregate, not just the seconds-scale ratchets. The scoped builds/tests and the actual documentation, formatting, ratchet and publication outcomes are reported in the associated implementation report and PR.
- Hosted quality/integration gates and merge review remain separate. This work authorizes no merge, approval or ready-for-review action.

## Exact successful command receipt

Default working directory: `/var/tmp/meridian-runtime-91bae4189dca/Meridian-main` (the execution path resolves to `/tmp/meridian-runtime-91bae4189dca/Meridian-main`). Per-command working-directory exceptions are stated below. Hexadecimal GC limits in these compiler commands are compilation controls, not benchmark configuration.

### Command 1: baseline focused restore

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=18000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet restore artifacts/fill-attribution-tests/Meridian.FillAttribution.LocalTests.csproj --disable-parallel --ignore-failed-sources
```

Recorded result: `exit0`. Evidence: `baseline-focused-tests-restore.log`.

### Command 2: baseline focused build after removing interrupted zero-byte generated runtimeconfig

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=18000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet build artifacts/fill-attribution-tests/Meridian.FillAttribution.LocalTests.csproj -c Release --no-restore -m:1 -p:BuildProjectReferences=false -p:ShouldUnsetParentConfigurationAndPlatform=false -p:UseSharedCompilation=false -p:CreateSymbolicLinksForCopyLocalIfPossible=true
```

Recorded result: `exit0;0warnings;0errors`. Evidence: `baseline-focused-tests-build-repaired.log`.

### Command 3: baseline focused tests

```sh
DOTNET_PROCESSOR_COUNT=2 /workspace/scratch/230a3e501dfc/dotnet/dotnet test artifacts/fill-attribution-tests/Meridian.FillAttribution.LocalTests.csproj -c Release --no-build --no-restore --logger 'trx;LogFileName=baseline-fill-attribution-repaired.trx' --results-directory /workspace/scratch/91bae4189dca/evidence/TestResults
```

Recorded result: `exit0;27passed;0failed;0skipped`. Evidence: `baseline-focused-tests-repaired.log`.

### Command 4: compiler argument preparation only; not compilation

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=10000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet msbuild src/Meridian.Strategies/Meridian.Strategies.csproj -t:Compile -p:Configuration=Release -p:BuildProjectReferences=false -p:SkipCompilerExecution=true -p:ProvideCommandLineArgs=true -p:UseSharedCompilation=false -p:ShouldUnsetParentConfigurationAndPlatform=false -p:RunAnalyzersDuringBuild=false -p:RunAnalyzers=false -getItem:CscCommandLineArgs -verbosity:quiet
```

Recorded result: `exit0;prepared486arguments`. Evidence: `candidate-csc-arguments.json`.

### Command 5: final exact-size grouping production compilation

Working directory relative to repository root: `src/Meridian.Strategies`.

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=30000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet exec /workspace/scratch/230a3e501dfc/dotnet/sdk/10.0.100/Roslyn/bincore/csc.dll /noconfig @/workspace/scratch/91bae4189dca/evidence/candidate-csc.rsp
```

Recorded result: `exit0;5warnings;noerror;analyzersskippedasrecordedinrsp;sourcegeneratorsretained`. Evidence: `candidate-exact-groups-csc.log`.

### Command 6: copy compiled production and reference output with normal MSBuild target

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=10000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet msbuild src/Meridian.Strategies/Meridian.Strategies.csproj -t:CopyFilesToOutputDirectory -p:Configuration=Release -p:BuildProjectReferences=false -p:CreateSymbolicLinksForCopyLocalIfPossible=true -verbosity:minimal
```

Recorded result: `exit0`. Evidence: `candidate-exact-groups-copy.log`.

### Command 7: candidate focused probe build

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=18000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet build benchmarks/Meridian.FillAttribution.Probe/Meridian.FillAttribution.Probe.csproj -c Release --no-restore -m:1 -p:BuildProjectReferences=false -p:ShouldUnsetParentConfigurationAndPlatform=false -p:UseSharedCompilation=false -p:CreateSymbolicLinksForCopyLocalIfPossible=true
```

Recorded result: `exit0;0warnings;0errors`. Evidence: `candidate-exact-groups-probe-build.log`.

### Command 8: candidate focused tests build

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=18000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet build artifacts/fill-attribution-tests/Meridian.FillAttribution.LocalTests.csproj -c Release --no-restore -m:1 -p:BuildProjectReferences=false -p:ShouldUnsetParentConfigurationAndPlatform=false -p:UseSharedCompilation=false -p:CreateSymbolicLinksForCopyLocalIfPossible=true
```

Recorded result: `exit0;0warnings;0errors`. Evidence: `candidate-focused-tests-build.log`.

### Command 9: candidate focused tests

```sh
DOTNET_PROCESSOR_COUNT=2 /workspace/scratch/230a3e501dfc/dotnet/dotnet test artifacts/fill-attribution-tests/Meridian.FillAttribution.LocalTests.csproj -c Release --no-build --no-restore --logger 'trx;LogFileName=candidate-fill-attribution.trx' --results-directory /workspace/scratch/91bae4189dca/evidence/TestResults
```

Recorded result: `exit0;27passed;0failed;0skipped`. Evidence: `candidate-focused-tests.log`.

## Later successful validation

The optional no-periodic-sampler switch and test whitespace fix were compiled before the control. The probe build and final focused test-harness build each reported zero warnings/errors. The final test run executed 27 cases with zero failures/skips, retained in [financial-tests.json](validation/financial-tests.json). The updated default probe separately confirmed that sampling remains enabled and the independent oracle passes.

The isolated analyzer-enabled compile executed:

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=30000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet exec /workspace/scratch/230a3e501dfc/dotnet/sdk/10.0.100/Roslyn/bincore/csc.dll /noconfig @/workspace/scratch/91bae4189dca/evidence/candidate-analyzers.rsp
```

Working directory: `src/Meridian.Strategies`. Exit 0; seven warnings and no errors. The copied response file replaces `/skipanalyzers+` with `/skipanalyzers-` and sends output/reference output to a separate diagnostic directory. It preserves the source, references, generators and compiler settings and does not overwrite measured binaries.

The final incremental project build executed:

```sh
DOTNET_PROCESSOR_COUNT=1 DOTNET_GCHeapHardLimit=30000000 DOTNET_GCConserveMemory=9 /workspace/scratch/230a3e501dfc/dotnet/dotnet build src/Meridian.Strategies/Meridian.Strategies.csproj -c Release --no-restore -m:1 -p:BuildProjectReferences=false -p:ShouldUnsetParentConfigurationAndPlatform=false -p:UseSharedCompilation=false -p:CreateSymbolicLinksForCopyLocalIfPossible=true
```

Exit 0, zero warnings/errors. This uses retained dependencies; it does not rebuild or validate the entire transitive graph. The measured candidate production DLL hash remains `89b1b7c149945287b3d4b04c89490369465a43085f632725ca55d23002a4f607`.

The final formatted harness uses command 8 above unchanged, followed by command 9 with logger filename `final-formatted-fill-attribution.trx`. Both returned exit 0. The static checks executed `python build/scripts/ai-architecture-check.py --src src/Meridian.Strategies --json check` (exit 1, pre-existing findings) and `python build/scripts/ai-architecture-check.py --src benchmarks --json check-cpm` (exit 0).

The initial whitespace verification found switch-statement formatting in the new benchmark and a wrapped expression in the new tests. `dotnet format whitespace . --folder --include benchmarks/Meridian.Benchmarks/StrategyFillAttributionWorkload.cs tests/Meridian.Tests/Strategies/StrategyRunFillAttributionScaleTests.cs` corrected those files. The production source was unchanged.

## Post-integration verification on 9b13a1c

The branch was rebased onto `9b13a1c6d7d45b96d8508b7ada872642e0d01472`, preserving the newly merged reconciliation optimization, dispatcher, source README and separate opportunity report. The edited fill-comparison source remains byte-identical to the measured candidate; the upstream comparison, models, parity/promotion consumers and Backtesting.Sdk paths are unchanged from the original measurement baseline.

The same normal Strategies build command above recompiled the integrated module successfully with analyzers enabled: **6 warnings, 0 errors**. The focused probe and harness builds each passed with **0 warnings, 0 errors**. Their project references use retained dependencies, so these are not complete transitive rebuilds. The harness then passed the same **27 cases, 0 failures, 0 skips**, using the earlier test command with logger filename `integrated-fill-attribution.trx`. Production, probe and test-harness copies of the integrated Strategies DLL have the same hash, recorded in [integration-provenance.json](integration-provenance.json).

A wide mixed correctness smoke used the same probe command with `--symbols 1000 --case mixed --warmups 1 --repetitions 3 --label integrated-correctness --no-resource-sampling`. The complete result and digest equal the original primary result. This smoke is correctness evidence, not a rerun of the paired performance experiment; the original timings stay labeled with a04e8af.

The architecture scan was repeated on the integrated tree and again exited 1 with **4 critical findings and 121 warnings**. Every flagged file is byte-identical to the integration base, and the edited production file has no findings. Both benchmark dispatcher branches are retained. Only the Strategies source-review hash was refreshed after reviewing the integrated module README; other modules' reviewed hashes were preserved.
