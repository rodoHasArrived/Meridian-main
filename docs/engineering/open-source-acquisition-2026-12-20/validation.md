# Execution, review and publication evidence

**Assessment date:** 2026-12-20, America/Phoenix. **Risk:** Level 2.
**Initial inspected baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`.
**Publication main refresh:** `7570ddb87d4b286593cb4a8fc9286053e81e7339` (#4482), following `814e5b34700d98d46848c6b93c7eb8b67596b645` (#4480).
The [overlap report](overlap.md) records both main advances and current open-PR evidence.
Final branch integration and generated-output checks are recorded in the publication section below.

All financial inputs and measurements here are synthetic. No external account was accessed or
modified, no order/fund transfer occurred, and no production activation was performed. Upstream
source/test inspection does not imply execution of those upstream suites. Independent AI critique
does not constitute the required independent human approval.

## Executed .NET checks

Environment: .NET SDK 10.0.405, runtime 10.0.16, Debian 13 Linux x64. The repository SDK policy
accepts this .NET 10 SDK. Builds used serial MSBuild (`-m:1 -nr:false`) and
`-p:UseSharedCompilation=false` after the ordinary multi-node build hit unavailable Unix sockets.
No analyzer, assertion, financial check, containment rule or repository hook was disabled.

| Check | Executed result | Evidence/scope |
| --- | --- | --- |
| Baseline `Meridian.Optimization.Tests` | 119 passed, 0 failed, 0 skipped | Establishes the existing solver/financial suite before implementation |
| Final `Meridian.Optimization.Tests`, repeated after main refresh | 199 passed, 0 failed, 0 skipped | 80 additional xUnit cases; includes native allocation, precision, invalid-input, unavailable-runtime, cancellation, corruption and KKT regressions |
| QuantScript exact documented example and infeasible variant | 2 passed, 0 failed, 0 skipped | Real script compilation, isolated worker, native solver and financial result/output path |
| QuantScript selected cases after main refresh | 3 passed, 0 failed, 0 skipped | Both new end-to-end cases plus the existing PrintMetric case, rebuilt on refreshed dependencies |
| Full `Meridian.QuantScript.Tests` before main refresh | 335 passed, 4 failed, 0 skipped, 339 total | Full owner-project run was not green; failures below |
| Isolated rerun of existing PrintMetric timeout | 1 passed, 0 failed, 0 skipped | Resolves the observed transient startup timeout; does not turn the earlier full run into a pass |

[test-results.json](evidence/test-results.json) retains all test names, outcomes, durations, TRX
digests and source fingerprints. One xUnit generated-case test independently checks 128 seeded
portfolios; that is one test containing 128 financial scenarios, not 128 additional xUnit passes.

The full QuantScript failures were:

- `RunAsync_PrintMetricCall_AppearsInMetrics`: the existing 10-second worker timeout was reached
  during the full run; the unchanged case passed alone in approximately two seconds.
- `GetResourceSnapshot_Linux_AggregatesRootAndDescendantsWithoutClaimingHardLimits`: the expected
  descendant-process count was not observed within the existing timeout.
- `SharesAddressSpace_Linux_DistinguishesTheCallerFromAnExecdChild`: the host did not provide the
  expected `kcmp(KCMP_VM)` comparison even for a process against itself.
- `DescribeResourceUsage_Linux_ListsEveryProcessInTheContainedTree`: the expected process tree
  count was not observed within the existing timeout.

`Meridian.ProcessIsolation` and the containment tests are unchanged from the inspected baseline.
A separate read-only syscall probe returned `-1`, errno **38**, `Function not implemented`, for
`kcmp(KCMP_VM)` of the current process against itself. That directly establishes the missing syscall;
the descendant-discovery failures are retained as host/containment validation limitations, without
claiming their complete cause has been isolated. Hosted Linux containment verification remains
necessary. These tests were not skipped, changed or relabeled as successful.

Representative repeatable commands, from the repository root:

```bash
dotnet test tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj \
  -c Release -m:1 -nr:false -p:UseSharedCompilation=false --logger trx

dotnet test tests/Meridian.QuantScript.Tests/Meridian.QuantScript.Tests.csproj \
  -c Release -m:1 -nr:false -p:UseSharedCompilation=false \
  --filter "FullyQualifiedName~ExpectedShortfall" --logger trx

dotnet test tests/Meridian.QuantScript.Tests/Meridian.QuantScript.Tests.csproj \
  -c Release --no-build -m:1 -nr:false --logger trx
```

`--no-build` was used for the full owner-project run only after that exact test project and worker
had compiled successfully. The build produced existing warnings in untouched dependency projects;
it did not suppress them. The first new test compile found two incorrect string assertions; they
were corrected and the tests then executed. Earlier development runs exposed zero-gradient dual
roundoff and decimal precision defects. Their independently calculated regressions remain; no
tolerance was relaxed to conceal a monetary disagreement.

## Independent financial and numerical review

Two separate investigation lanes reviewed the formulation and original-decimal boundaries.
The [implementation record](implementation.md) describes the hand-derived expectations and
corrections. The [verification review](verification-research-infrastructure.md#supplementary-review-of-the-selected-expected-shortfall-batch)
records seven separately executed public-API fixtures with independently constructed primal/dual
backend evidence: six incorrect candidates were withheld, while the valid USD 1 mean/floor case
remained usable. Those are independent review executions, not extra native-solver or xUnit passes.

Covered negative evidence includes a corrupt allocation, injected time-limit status with returned candidate values,
missing/incompatible runtime, cancelled work, caller mutation, malformed scenario identity/currency,
future availability, missing basis, over/under-specified probabilities, infeasible financial
constraints, material subprecision amounts and corrupt continuous optimality certificates.
The time-limit test substitutes the backend termination status after a native solve; it verifies
refusal of that outcome, not an actually interrupted or partially completed native solve.

The continuous certificate uses explicit numerical tolerances and the documented bounded
zero-gradient roundoff policy. Monetary consistency does not promise a global optimum within one
cent of the exact mathematical answer. Source/version/availability/basis metadata remain caller
declarations. No remaining defect was identified in the independently reviewed bounded scope;
human financial/model review is still outstanding.

## Measured performance and footprint

The repeatable [probe](../../../benchmarks/Meridian.Optimization.Probe/README.md) uses seed 20261220,
explicit uniform decimal probabilities, 95% confidence, an explicit common horizon/basis, asset
bounds and one group constraint. It measures the complete new library integration: snapshot,
model construction, admission, native solve, primal/KKT checks, original financial verification and
result construction. It excludes fixture generation, process startup, acquisition and UI work.

| Workload | Warm median | Warm minimum–maximum | Median current-thread managed allocation |
| --- | ---: | ---: | ---: |
| 8 assets × 64 scenarios | 1.7129 ms | 1.6755–1.7382 ms | 266,112 bytes |
| 32 assets × 256 scenarios | 14.9438 ms | 14.4026–27.3098 ms | 2,091,840 bytes |

The first 8×64 call took 54.09 ms and allocated 272,144 managed bytes. All **25 calls** were usable
`Optimal` results: one cold call, three warmups per size and nine measured repetitions per size.
The serial Release probe build passed with zero warnings/errors. The preserved default numerical
admission probe also exited zero and retained its negative-control rejection.

[Raw measurements](evidence/expected-shortfall-probe-final.json) and
[compact summary](evidence/expected-shortfall-probe-summary.json) preserve actual statuses, solver
identity, seed and measurement scope. Native/runtime version is 1.16.1; the runtime Git hash was
unavailable and remains null. Package metadata retains the reviewed upstream commit independently.
Allocation figures omit native/unmanaged memory and other threads. The host reports nine processors.
Shared-host results do not establish production capacity, an interactive SLA, Windows/macOS parity
or a comparative speedup. Development acceleration remains an engineering estimate.

The earlier rejected 32×256 certificate was analyzed independently using exact rational arithmetic
over the stored binary64 operands. The [residual analysis](evidence/expected-shortfall-residual-analysis.json)
distinguishes inherited native error from verifier summation error. Its failure was not counted as
a passing benchmark; the final probe was rebuilt after correction.

## Package, licensing and advisory checks

`dotnet nuget verify <highs.native.1.16.1.nupkg> --all` exited zero. The
[signature output](evidence/highs-signature.txt) identifies NuGet.org's repository signature.
The archive SHA-512 independently matches the NuGet cache hash; the nuspec points to
`ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da`, declares MIT and has an empty .NETStandard2.0 dependency
group. [Package provenance](evidence/highs-package-provenance.json) retains asset sizes and evidence.
This proves the performed package signature/integrity checks, not a reproducible source-to-binary
build or absence of vulnerabilities.

Measured archive size is 24,305,393 bytes; linux-x64 native size is 7,269,144 bytes; all eight native
RID assets total 67,314,428 bytes. These assets were already dependencies. The new workflow adds no
native runtime/package; it now also copies the exact MIT notice to build/package output.

NuGet advisory queries for both changed source projects, including transitive dependencies, exited
zero and returned no reported vulnerable packages:
[Optimization](evidence/optimization-vulnerabilities.json) and
[QuantScript](evidence/quant-script-vulnerabilities-final.json).
The QuantScript query initially attempted an automatic restore and failed; the successful query
used `--no-restore` against assets from its successful build. These are point-in-time feed results,
not a comprehensive vulnerability audit. The selected version's source/license/API/package files
were inspected; unadopted candidates' entire transitive dependency graphs were not all installed
or vulnerability-scanned.

## Applicable gates and exclusions

Production/test compilation, owning-project tests, actual isolated-worker conformance, deliberate
financial-negative tests, synthetic performance, exact-version license/package review and the
two scoped advisory queries were executed as above. No database migration, provider adapter,
execution adapter, browser workflow or WPF view is changed by this batch.

Full solution/Windows desktop execution, PostgreSQL service tests, live provider conformance,
production Golden Path and operator acceptance were not executed locally. They are not reported
as passes. Existing GitHub checks and branch rules remain authoritative. The repository validation
planner conservatively recommends broad coverage because project metadata and the central package
file changed; the central change corrects a provenance comment, not a package version. This note
does not waive any hosted required check.

## Publication completion

Main was first integrated into the implementation branch at `25de1679e08c3d0dd2e64da4a4471cfeb3cf31e5`,
then refreshed through #4482 at `d233966ed1f247909c7a21f07fd1fee9d1c372d9`. These are branch updates,
not pull-request merges into main. The full Optimization suite and three selected QuantScript cases
were rebuilt and rerun successfully after both refreshes: 199/199 and 3/3 on the final main baseline.
Each refresh's receipts are retained separately in `test-results.json`.

The maintained `pr-overlap` command initially inspected 15 connector-verified open PR file lists,
then was repeated with the refreshed 14-PR snapshot after #4482 merged. Both runs reported only #4396 in `docs/source/data/source-modules.yml`, on different inspected module entries.
It found no removed type declarations or central package versions. The PR explicitly names the
overlap; it is not silently ignored. All five fast repository ratchets passed: file size, inline
SHA-256 sites, skipped-test registration, dashboard type-barrel uniqueness and duplicate helpers.
Source README validation passed with zero errors/warnings, and only the two reviewed module hashes
were refreshed.

Initial generation was interrupted by an incomplete Git download exhausting local disk; that
abandoned partial pack was removed, preserving all commits and financial evidence. The bounded
main fetch completed. A subsequent complete generation attempt hit Node's default two-gigabyte
heap during browser type checking. Retrying with a four-gigabyte Node heap passed browser governance,
TypeScript checking and the production bundle build. The full maintained-generation command
converged in two passes, with no protected-content violations. Its only failed step was the
catalog's optional Docker-based UML rendering, unavailable because Docker is absent. Root and
dashboard dependency caches came from byte-identical package/lock files; both
`npm ls --depth=0 --omit=optional` checks succeeded.

The publication workflow regenerates after the final documentation corrections and requires a
stamp matching the exact committed tree. The draft pull request records that tree, pre-push execution and
observed hosted-check outcomes. Generated machine inventories remain CI artifacts; only reviewed
tracked outputs are committed. Optional UML rendering is not reported as a pass.
No pull-request merge or independent human approval is claimed.
