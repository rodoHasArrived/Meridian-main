# Reconciliation runtime optimization validation receipt

**Final focused result: 262 passed, 0 failed, 0 skipped.** The exact original source comparison executed 36 cases: 29 passed and seven intentionally failed structural budgets. All 36 new cases pass the candidate.

## Scope and provenance

Source-isolated .NET 10 xUnit harness, not the normal Meridian.Tests project or a successful full solution rebuild.

Reviewed commit: `a04e8af485b9bf5ba516ffc4788efbaed6b43eb0`. Baseline service blob: `b848f0e646b167940989ea5a269c560da554afe3`. Compiled candidate service blob: `10e8e049ca664eb0443e4d1349d3f12217feda4b`.

The SHA256 checksums of both the current formatted test file and the current target service are present in the executed portable PDB. Their exact file hashes and PDB paths are retained in `test-source-checksum.json` and `target-source-checksum.json`.

Exact candidate ReconciliationRunService.cs is compiled into the harness; baseline uses exact source blob b848f0e646b167940989ea5a269c560da554afe3. Neither is a rewritten algorithm.

The remaining tests use recorded cached domain assemblies. Some retained-population and continuity fixtures explicitly inject the compiled source service. This does not establish current-source coverage for every transitive consumer.

25 original selected assembly references from /workspace/scratch/54eff96653a6/Meridian-main. Assembly hashes are authoritative; checkout HEAD is informational and is not asserted to be the assembly build commit.

The 53 `ReconciliationRunServiceTests` cases and 36 `ReconciliationSecurityPopulationTests` cases directly construct the compiled target source. No selected test file was silently removed. The other 173 cases cover surrounding readers, retained populations, scoped comparisons, projections and continuity with the stated dependency limitation.

## Exact final execution environment and commands

Working directory: `/tmp/reconciliation-tests`.

```bash
export DOTNET_ROOT=/workspace/scratch/230a3e501dfc/dotnet
export DOTNET_PROCESSOR_COUNT=1
export DOTNET_GCHeapHardLimit=0x20000000
export DOTNET_gcServer=0
export DOTNET_GCConserveMemory=9
export NUGET_PACKAGES=/tmp/reconciliation-tests/packages
/workspace/scratch/230a3e501dfc/dotnet/dotnet restore Focused.csproj --configfile NuGet.Config --disable-parallel
/workspace/scratch/230a3e501dfc/dotnet/dotnet build Focused.csproj -c Release --no-restore -m:1 -p:UseSharedCompilation=false
/workspace/scratch/230a3e501dfc/dotnet/dotnet test Focused.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~GetRunDetailAsync_AfterDurableApprovedReload_ProjectsExactChecklistAuthorityAndRunBackedEvidence' --logger 'trx;LogFileName=durable-read-runtime-retry.trx' --results-directory results
/workspace/scratch/230a3e501dfc/dotnet/dotnet test Focused.csproj -c Release --no-build --no-restore --logger 'trx;LogFileName=focused.trx' --results-directory results
bash run-baseline.sh
bash run-coupon-postgres.sh
bash resume-coupon-postgres.sh
```

The three run scripts retain their expanded restore/build/test commands. The PostgreSQL script additionally records explicit isolated initialization, connection environment and shutdown. `NuGet.Config` uses an existing fallback package cache to avoid duplicating it; package versions are pinned in `HarnessCommon.props`.

## Final focused counts by class

| Test class | Passed | Failed | Skipped |
|---|---:|---:|---:|
| `ReconciliationRunServiceTests` | 53 | 0 | 0 |
| `LedgerReadServiceSecurityLookupEquivalenceTests` | 11 | 0 | 0 |
| `LedgerReadServiceTests` | 18 | 0 | 0 |
| `PortfolioReadServiceTests` | 34 | 0 | 0 |
| `ReconciliationRunProjectionEquivalenceTests` | 15 | 0 | 0 |
| `ReconciliationSecurityPopulationTests` | 36 | 0 | 0 |
| `RetainedAccountingPopulationTests` | 15 | 0 | 0 |
| `StrategyPositionComparisonScopeTests` | 13 | 0 | 0 |
| `StrategyRunContinuityServiceTests` | 13 | 0 | 0 |
| `StrategyRunReadServiceTests` | 54 | 0 | 0 |

## Original-source negative proof

The independent output assertions pass for retained identities, missing data, account isolation, exact raw-key matching, validation order, first evidence, revisions, cancellation and exception propagation. Failures are deliberately restricted to repeated-population enumeration counts:

- `SecurityPopulation_LargeRetainedPortfolioReadsAccountingPopulationAtMostOnce(classify: False)`: Expected native.Enumerations to be less than or equal to 1 because retained membership must not rescan the entire population for every display position, but found 128 (difference of 127).
- `SecurityPopulation_SparseEarlyMatchesStopWhenRequestedSymbolsAreFound(displayCount: 5, classify: False)`: Expected native.Enumerations to be 1, but found 5.
- `BuildSecurityCoverageIssuesAsync_LargeTrialBalanceReadsNativePopulationAtMostOnce`: Expected native.Enumerations to be less than or equal to 1 because each trial-balance row must use its scoped lookup without another population scan, but found 128 (difference of 127).
- `SecurityPopulation_SparseLateAndMissingMatchesPreserveOrderDuplicatesAndFirstReference(classify: True)`: Expected native.Enumerations to be 1 because missing requested symbols require one complete scan, not a scan per display row, but found 6.
- `SecurityPopulation_LargeRetainedPortfolioReadsAccountingPopulationAtMostOnce(classify: True)`: Expected native.Enumerations to be less than or equal to 1 because retained membership must not rescan the entire population for every display position, but found 128 (difference of 127).
- `SecurityPopulation_SparseEarlyMatchesStopWhenRequestedSymbolsAreFound(displayCount: 5, classify: True)`: Expected native.Enumerations to be 1, but found 5.
- `SecurityPopulation_SparseLateAndMissingMatchesPreserveOrderDuplicatesAndFirstReference(classify: False)`: Expected native.Enumerations to be 1 because missing requested symbols require one complete scan, not a scan per display row, but found 6.

## Failure and retry record

- **Initial harness invocation: exit 127.** dotnet was not on PATH. Scripts now use the installed SDK absolute path. No source or test assertion changed.
- **Initial focused build: MSB4086.** FluentAssertions 8.12.1 optional skill-copy target failed outside a git root. Its documented FluentAssertionsSkill=false opt-out was applied to the external harness only; assertion behavior is unchanged.
- **First executed focused suite: 261 passed, 1 failed, 0 skipped.** The unchanged durable approved-reload read test could not load Prometheus.NetStandard, Version=8.0.0.0, from cached AtomicFileWriter.SyncDirectoryCore. The 36 new population cases and 53 direct service cases passed.
- **Harness runtime dependency repair: packages supplied.** Added repository-pinned prometheus-net 8.2.1 and System.Diagnostics.DiagnosticSource 11.0.0 required by the cached Application assembly. No production or existing test source changed.
- **Rebuild after dependency repair: csc exit 137.** The compiler process was killed. A subsequent 512 MiB GC limit, one processor, workstation GC and conserve-memory setting completed the build. The exit alone does not establish an exact kernel cause.
- **Final focused build: passed, 1 warning, 0 errors.** Only the existing CS8604 warning at Application/ReconciliationRunServiceTests.cs:1681 remained.
- **Narrow missing-dependency retry: 1 passed, 0 failed, 0 skipped.**
- **Final focused suite: 262 passed, 0 failed, 0 skipped.**
- **Exact baseline negative comparison: 29 passed, 7 expected structural failures, 0 skipped.** All seven failures are retained-population enumeration budgets; independent semantic assertions passed. The P=1 early-match cases also pass the baseline.
- **Initial PostgreSQL harness restore: SSL EOF retries, then process exit 137.** No database was initialized or started in this failed attempt. Same-version official packages were subsequently acquired with curl using SSL_CERT_FILE and a local NuGet feed; TLS verification stayed enabled.
- **PostgreSQL online-feed retry: restore process exit 137.** Exact official packages had been acquired but the restore process was killed before compilation or server startup.
- **PostgreSQL offline-feed restore and build: passed; build 0 warnings, 0 errors.** Used the same pinned packages through NuGet.Offline.Config and a 256 MiB GC limit. No selected test or actual fixture was removed.
- **Initial isolated PostgreSQL startup: optional Unix-domain socket refused by sandbox.** The newly initialized server bound TCP 127.0.0.1:65438, then shut down because optional Unix sockets were unavailable. It did not access an existing database.
- **TCP-only PostgreSQL coupon run: 4 passed, 0 failed, 0 skipped.** PostgreSQL 17.12 ran the exact four gated coupon tests using the actual repository fixtures. Disabling the unused Unix socket left the planned explicit TCP connection unchanged.
- **Disposable PostgreSQL cleanup: server stopped and new data directory removed.** Verified the shutdown log and absence of postmaster.pid, then removed only the session-owned synthetic cluster. Its logs and TRX are retained.

## PostgreSQL coupon validation

The coupon tests exercise cached storage/domain assemblies with exact repository test/fixture/migration sources; they are complementary financial persistence checks, not a fresh storage rebuild.

Status: **executed**. Actual gated result: **4 passed, 0 failed, 0 skipped** on PostgreSQL 17.12. Details and actual counts are in `validation-receipt.json` and `results/coupon-postgres.trx`.

The successful PostgreSQL command was `bash resume-coupon-postgres.sh`; it used the already built exact harness, a 256 MiB GC limit, and a 180-second process guard. The four cases completed in the test runner’s reported six-second duration. `run-coupon-postgres.sh` now reproduces the complete setup with the same supported TCP-only configuration.

Server started: `True`. Server stopped: `True`. Disposable data directory still present: `False`.

The harness uses only a newly initialized local cluster at `127.0.0.1:65438`; it does not connect to the existing pg-local data directory. The actual fixture runs migrations and owns its disposable schemas/template clones. Existing production or user databases are not involved.

## Evidence and cleanup

Primary evidence: `results/focused.trx`, `results/baseline-population.trx`, `results/durable-read-runtime-retry.trx`, all build/test logs, exact csproj/run scripts, `source-provenance.json`, `assembly-provenance.json`, and `baseline-output-provenance.json`.

Completed baseline bin/obj were removed after recording every output hash in baseline-output-provenance.json. Exact sources, projects, commands, TRX, logs and dependency hashes remain.
