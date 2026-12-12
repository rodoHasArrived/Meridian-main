# Acquisition batch validation and resource evidence

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-10

The selected Math.NET numerical-admission and finite-safe verification batch has **75 passing focused tests, zero failures and zero skips**. The production library, dedicated test project and synthetic resource probe compile. These results establish the recorded scope; they do not replace required hosted checks or independent human Level 2 review.

## Baseline and publication

- Investigation baseline: `b4c642ce4ae16a7c7e3a678830e0eb335618fa66`.
- Publication integration base: `56225036574dff2cc9522ec7ccd7361342f56f70` (refreshed after the earlier `64896a6b` integration).
- Branch: `codex/oss-acquisition-numerical-verification`.
- Commit and draft PR: the containing Git commit and its draft PR are the publication identities; this record does not self-embed an unstable future commit hash.
- Risk classification: Level 2; independent human review required; no merge authorization.
- At 2026-12-11 05:25 UTC (December 10 22:25 America/Phoenix), all 36 open PR file lists were checked. Only #4108 overlaps the selected files, through `Directory.Packages.props` at head `a709b05ce13c4b34a4f79e2aabaec6d37130632d`. Its dependency additions are independent of Math.NET. Its proposed lock profiles require regeneration if that branch lands first.

## Execution record

The runtime was .NET SDK 10.0.100 / runtime 10.0.0 on Debian Linux x64. Builds used Release, single-process MSBuild and the repository's normal analyzers. Resource controls restricted the runtime to one processor and a managed heap budget; they did not disable tests or validation.

| Lane | Recorded result | Scope and limitation |
| --- | --- | --- |
| `Meridian.Optimization` compilation | Passed | Production source, pinned package, normal analyzers. |
| `Meridian.Optimization.Tests` compilation and execution | Passed: 75/75, zero failed/skipped | New numerical scenarios plus unchanged linked solver and cash-flow conformance sources. |
| Actual missing Math.NET assembly | Passed within the 75 | Collectible isolated load context denies the real dependency; the actual Optimization assembly reports `EngineUnavailable`. |
| Synthetic resource-probe compilation/execution | Passed | Deterministic matrices, old/new admission comparison and an intentionally indefinite negative control. |
| CI roster / runner regression tests | 72 passed, 3 skipped, zero failures (75 discovered) | `python -m unittest tests.scripts.test_dotnet_ci_shards tests.scripts.test_run_dotnet_ci_tests`; includes the original 13 shard checks. The three PowerShell wrapper scenarios are skipped because PowerShell is unavailable. |
| Default CI project coverage | Passed dry-run wiring check | `run-dotnet-ci-tests.py --dry-run` discovers the new project; its project outcome labels are dry-run labels, not executed .NET results. |
| Math.NET package repository signature | Passed | `dotnet nuget verify .../mathnet.numerics.5.0.0.nupkg --all`; no reproduced-build claim. |
| Optimization dependency vulnerability query | No known vulnerable packages reported | `dotnet list src/Meridian.Optimization package --vulnerable --include-transitive --format json --no-restore`, NuGet.org source; selected resolved graph only. |
| License and transitive asset inspection | Completed | MIT at the reviewed source pin; selected net6.0 asset has no runtime package dependencies; full notice retained. |
| Assessment JSON and relative links | Passed | 77 unique candidates with 20 required fields; 53 opportunities with nine scores, valid candidate references and recomputed sorted ranks; A–T sections and local Markdown targets. |
| Engineering documentation lifecycle | Passed scoped validation | Existing warnings in other documents are retained; this is not a clean global-docs claim. |
| Maintained-generation regression tests | Passed: 28/28, zero failures/skips | Includes three added memory-sharing/complete-read/rollback regressions; no policy or catalog change. |
| File-size / inline-SHA / skipped-test ratchets | Passed | Existing file-size caps and all 28 registered skipped declarations remain enforced. |
| Maintained documentation generation | Passed and converged in 2 passes | `python build/python/cli/buildctl.py regen --fix --docs-only`; all required producers passed; zero protected-content violations. Optional UML rendering could not run because Docker is unavailable. |
| Global source-document fingerprint audit | Failed: 25 inherited findings, zero newly introduced findings | Exact publication-base archive has 28 findings; see [baseline comparison](baseline-doc-hashes.json). Only the two reviewed owning modules were refreshed. Unrelated fingerprints were not accepted wholesale. |
| Full `verify-docs` invocation before commit | Stopped at reviewed generated-output freshness | Pinned prerequisites, preceding rules/regressions, generation (one converged pass) and readiness delta passed. Intended reviewed generated changes still needed committing. The PR records the post-commit freshness and remaining checks. |
| Exact-tree publication checks | Recorded in the draft PR | The unchanged pre-push hook checks formatting, ratchets and the generation stamp against the actual pushed tree. |
| Wider QuantScript integration graph | Resource blocked; not executed successfully | Unchanged Contracts compiler exited 137; bounded retries also produced explicit out-of-memory failures. |
| PostgreSQL integration/schema | Not applicable to this batch; not run | No schema, database owner or persistence behavior changed. |
| Browser production build | Resource blocked | Pinned dashboard packages installed; design-system assets matched; the standalone TypeScript/build process exhausted its 768 MiB JavaScript heap. No successful browser build is claimed. |
| WPF/installed Windows acceptance | Not run locally | No UI production code changed. Transitive deployment and supported-platform acceptance remain hosted/operator responsibilities. |
| Full hosted CI / Golden Path | Not established by local runs | Required GitHub checks remain authoritative; draft status does not imply release acceptance. |
| Independent human/operator review | Required, not performed | Financial tolerance/semantics, packaging and installed acceptance still need review. |

### Reproduce focused evidence

Run from the repository root with the pinned SDK available:

```bash
dotnet restore tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj --disable-parallel
dotnet build src/Meridian.Optimization/Meridian.Optimization.csproj -c Release --no-restore -m:1 /p:BuildInParallel=false /p:UseSharedCompilation=false
dotnet build tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj -c Release --no-restore -m:1 /p:BuildInParallel=false /p:UseSharedCompilation=false
dotnet test tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj -c Release --no-build --no-restore --logger "trx;LogFileName=optimization.trx"
python -m unittest tests.scripts.test_dotnet_ci_shards tests.scripts.test_run_dotnet_ci_tests
python build/scripts/ci/run-dotnet-ci-tests.py --dry-run
dotnet run --project benchmarks/Meridian.Optimization.Probe -c Release
```

After integration onto `64896a6b`, all three changed project builds passed again and the 75 financial tests passed again (2.4938 seconds). The repository whitespace verifier subsequently identified formatting changes in two production files; the standard formatter was applied and a non-whitespace comparison confirmed unchanged code content. All three projects were then rebuilt on final base `56225036574dff2cc9522ec7ccd7361342f56f70`, and all 75 financial tests passed again after formatting (2.6760 seconds).

The expanded CI Python suite initially found the expected roster/count assertions still describing the old project list. Those two assertions now include the added Optimization project and the expected 17 unique default build roots; no test was removed or weakened.

The full documentation lane initially stopped because the ambient PyYAML was 6.0.3 instead of the repository's pinned 6.0.4. A separate local environment was created with the exact requirements; the rerun passed prerequisites and all steps through generation/readiness comparison, then stopped at the expected uncommitted generated-output check. Optional Docker/Prometheus/PowerShell tooling remains unavailable where identified.

The original QuantScript conformance sources remain registered in their original project. The new source-owning test project links those unchanged files and adds its own numerical tests; the default CI roster includes both project identities. This provides a repeatable engineering workflow without removing the broader integration lane. The existing duplicate QLNet central version warning was observed during restore/build and was not silently fixed as unrelated work.

The broader QuantScript build was attempted with ordinary and bounded resource configurations. The unchanged Contracts compiler exited 137; other attempts returned explicit out-of-memory errors. Recorded peak resident sets in bounded attempts included approximately 520,592, 659,024 and 897,460 KiB. This is environment evidence, not proof of a Contracts source defect. No successful full-graph compilation or QuantScript test run is claimed. Full maintained generation was also attempted: an initial missing TypeScript install was corrected with `npm ci`, then the full orchestration was terminated with exit 247 before it wrote its report. A standalone dashboard build returned an explicit JavaScript heap out-of-memory error at a 768 MiB heap budget. After the byte-sharing correction, the supported `regen --fix --docs-only` profile converged successfully in two passes with all required producers passing and zero protected-content violations. It is used for the unchanged-UI scope; browser acceptance remains a separate, honestly blocked lane. No generation protection, pre-push hook or hosted check is disabled.

## Financial acceptance coverage

The focused suites exercise the existing native HiGHS LP/QP/MIP engine and independently derived financial outcomes, rather than accepting upstream numerical tests as integration certification.

| Requirement | Executed evidence |
| --- | --- |
| Reject materially indefinite covariance at small scale | `[[2e-12,4e-12],[4e-12,2e-12]]` has exact eigenvalues `6e-12,-2e-12`; the probe reproduces old acceptance and new rejection. Tests rescale known spectra over very small/large finite magnitudes. |
| Admit supported PSD models | Singular, zero, one-dimensional, representable subnormal, large finite and 48 seeded Gram-matrix cases. |
| Verify financial allocation independently | Two-asset diagonal covariance has hand-derived weights 20%/80% and variance `0.8 × scale`; native results are checked at scales `1e-12`, `1`, `1e12`. |
| Reject unusable arithmetic | Missing/NaN/infinite solver objectives, nonfinite recomputed objectives, overflowing rows, malformed bounds and invalid tolerances fail explicitly. |
| Preserve financial meaning | Nonfinite expected return or any negative recomputed variance produces `VerificationFailed`, with no allocations or published metrics; a negative variance is not labelled zero risk. |
| Preserve original financial model | Input arrays are not repaired, shifted, clipped or overwritten; scale normalization is only for numerical admission. |
| Retain provenance and error budget | Package/source pin, actual loaded assembly version, scale, symmetry/eigenvalue tolerance, eigenpair residual and orthogonality evidence are asserted. |
| Contain dependency failure | Actual missing-assembly load boundary is exercised; the analyzer provides an actionable unavailable result. Engine cancellation tests remain explicit. |
| Preserve established workflows | Original solver and cash-flow matching tests cover infeasibility, bounds, exact small MIP results, cash-flow constraints, currency mismatch and supported financial scaling. |

Independent global optimality certification is **not** implemented. Feasibility and objective arithmetic are independently re-evaluated against the original model; global optimum status remains solver-reported. Binary64 admission with an explicit tolerance is not an exact PSD proof.

## Measured resource results

The complete [probe output](admission-probe.json) is retained beside this report. The reproducible [probe source](../../../benchmarks/Meridian.Optimization.Probe/Program.cs) constructs synthetic factor covariance matrices, warms each method three times and records nine repetitions. It includes normalization, decomposition and residual/orthogonality checking in the new admission cost. It reproduces the old shifted-Cholesky arithmetic from the investigation baseline solely as a comparison; that implementation is not used by production.

| Matrix dimension | Old median ms | New median ms | Old allocated bytes | New allocated bytes |
| ---: | ---: | ---: | ---: | ---: |
| 10 | 0.0046 | 0.0706 | 840 | 3,616 |
| 50 | 0.0585 | 0.4877 | 20,040 | 62,496 |
| 100 | 0.2923 | 3.4157 | 80,040 | 244,096 |
| 200 | 2.1059 | 25.6264 | 320,040 | 967,296 |

First numerical admission took **32.0651 ms**, including its dependency load/JIT path but excluding process/application startup. At 200 assets the stronger check was approximately **12.2 times slower** and allocated approximately three times as much on the measured thread. OA01's performance score was reduced from 4 to 2 and the weighted portfolio re-sorted after measurement. This is an accepted correctness tradeoff, not a speedup claim.

Measured Math.NET package archive size is **4,174,205 bytes**; the selected managed DLL is **1,600,000 bytes** and its XML documentation is **3,437,638 bytes**. The archive contains multiple target assets, so archive size is not the installed application increment. No native provider or service is introduced. Full installer size, process peak memory, application startup and end-to-end optimizer throughput were not benchmarked.

These are local microprobe observations on one Linux x64 runtime with one configured processor, not statistical capacity guarantees or Windows performance certification. Current-thread allocation is not total process memory. Shared-host load and JIT variability are visible in the retained minimum/maximum times. Dense EVD plus residual checks require O(n³) time and O(n²) storage. Cancellation is checked before/after synchronous EVD, not within it; deployment sizing must account for that limit. No universal input-size limit was invented without product policy.

## Supporting generation-memory evidence

The generator retained several complete byte snapshots of approximately 299 MB of visible files. It now rereads every file and compares the full bytes, then reuses an immutable baseline byte object only when equal. It does not reuse filesystem timestamps, skip reads, weaken the write allowlist or alter rollback/stamp/hook rules. The separate [28-test implementation record](maintained-generation-memory-implementation.json) retains source hashes and regression counts.

The [original read-only probe](generation-snapshot-before.json) and [shared-byte probe](maintained-generation-memory-probe.json) both completed. Peak RSS for four retained snapshots was 1,193,052 KiB before and 347,432 KiB afterward (approximately 1,165.1 versus 339.3 MiB). This is a separate-process microprobe with a small input-size difference, not a controlled full-run memory guarantee. The earlier generator exits are consistent with memory pressure; their operating-system termination cause was not proven.

At 2026-12-11 05:43:12 UTC, none of 35 open PRs changed the generation runner, its tests, or the CI-runner expectation file. Main had advanced by one unrelated accounting-normalizer commit; that commit was then integrated. This supporting change requires owner review because it protects generation authority boundaries.

## Automated review and remaining review boundary

A separate agent performed a read-only code review and found no concrete consequential defect in the production/test/benchmark/CI scope. The retained [review manifest](automated-review.json) contains hashes of 27 reviewed files and the pre-publication working-tree diff. It separately parsed the 75/75 TRX result; it did not rerun the tests. A follow-up on integrated base `64896a6b` confirmed all previously reviewed production/test/benchmark hashes were unchanged and checked the two CI roster expectation updates; only the third-party notice changed within the earlier manifest. The later formatter-only changes in two source files are recorded with before/after hashes and an unchanged non-whitespace check. Publication metadata edits and generated documentation can differ from that snapshot. This is automated critique, **not independent human approval**, merge authorization or exhaustive correctness proof.

Independent human review must evaluate the financial meaning of tolerances, unchanged model coefficients, near-boundary negative variance behavior, objective/feasibility scope, package provenance and upgrade policy. The new CI roster entry requires owner review alongside those Level 2 changes. Required hosted checks and supported Windows installed-product acceptance remain in force. This batch never posts ledger entries, submits orders or mutates external financial accounts.
