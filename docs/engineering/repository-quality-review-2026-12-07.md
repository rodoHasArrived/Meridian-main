# Repository quality review — 2026-12-07

**Status:** dated review; selected changes verified within the stated scope
**Owner:** core-team
**Reviewed:** 2026-12-07

This record reviews `origin/main` at `ca3d065e` (PR #3966). It follows the
[2026-12-06 review](repository-quality-review-2026-12-06.md) and the
[2026-12-05 review](repository-quality-review-2026-12-05.md) and does not repeat them: earlier
findings are named only where their status changed. It is not a roadmap; the
[roadmap registry](../roadmap/README.md) stays authoritative.

## Assessment

Nothing found this time argues for reorganizing projects or moving ownership. No pull request was
open at the baseline, so nothing here overlaps active work.

The most useful finding is that the cancellation fix made on 2026-12-06 did not take effect in
practice. `BackfillCoordinator` and `ProviderRegistry` now rethrow caller cancellation, but the
historical-provider, OpenFIGI and EDGAR availability probes they call caught every exception and
returned `false`, so a cancelled probe still arrived as "provider unavailable". (The symbol-search
base class already rethrew.) The same shape, a catch-all that turns
cancellation into a result, also made a cancelled schema check report "passed".

Method: four separate read-only passes (cancellation and error handling, duplication, documentation
accuracy, dead code and dependencies), plus change-history and pull request inspection. The passes
were run by AI agents; none is an independent human review. Every finding acted on was re-checked
against the source before editing.

## Implemented

| Change | Evidence | Verification |
| --- | --- | --- |
| `SchemaValidationService.PerformStartupCheckAsync` rethrows caller cancellation | A cancelled check returned `Success = true, "Schema check passed for 0 files"` and marked the check completed, so later calls answered "Already completed". It gates `--strict-schemas` startup and the `--check-schemas` command | New test: a pre-cancelled token throws; the same instance then reports the incompatible file |
| Eleven provider `IsAvailableAsync` probes and `EdgarSymbolSearchProvider` rethrow caller cancellation | Each returned `false`, an empty list or reduced details. The callers in `BackfillCoordinator`, `ProviderRegistry`, `SymbolSearchService` and `BackfillProvenanceCapture` already expect a throw | New tests cancel the request while it is in flight (Yahoo, EDGAR search, probe and details); a control test shows a failed request still reports unavailable |
| `CompositeHistoricalDataProvider.CheckAllProvidersHealthAsync` rethrows caller cancellation | It recorded "The operation was canceled" as provider health | Covered by the build and the provider tests above; no dedicated test |
| Brokerage `CheckHealthAsync` (base, Alpaca, Robinhood, template) rethrows caller cancellation | It returned `Unhealthy`. The one caller, `BrokerageExecutionReconciliationService`, already rethrows cancellation | New tests on the base gateway: cancellation throws; a broker failure and a broker-side timeout still report unhealthy |
| `PortableDataPackager.ValidatePackageAsync` and `DataQualityScoringService` rethrow caller cancellation | A cancelled validation returned `IsValid = false`; a cancelled score returned 0.0 for completeness and format, and the public `ScoreFileAsync` persists its score | New tests: a valid package throws when cancelled and then validates; a cancelled score throws |
| Eight file-hash helpers use `Sha256Digest` | Each opened its own `SHA256.Create()` and hex-encoded the result. All produced lowercase hex or raw bytes, which the owner produces identically | Existing checksum, catalog, tier-migration and packaging tests |
| `check-inline-sha256.py` also counts `SHA256.Create()` | The ratchet matched only `SHA256.HashData`, so the helpers above were invisible to it and a new one would not have failed. Deferred on 2026-12-06. The baseline also listed two files that no longer hash anything | Two new script tests; the baseline now holds 16 files and 22 call sites, three of them `Create()` sites that remain |
| `src/README.md` names every project, with a guard | It listed 23 of 45 projects. Nothing checked it | `test_src_readme_lists_every_project.py` failed on the old file and passes now |

The cancellation changes are behavior changes: a caller that cancels now observes
`OperationCanceledException` instead of a negative result. A provider or broker failure, and a
timeout the caller did not ask for, are reported exactly as before. No public type, persisted
schema, migration, financial calculation or configuration default changes. The hashing change is
behavior-preserving: every replaced helper already produced lowercase hex or raw bytes.

Two things follow from the cancellation changes and were handled here. The `--validate-package`
command now catches cancellation and returns the `Cancelled` exit code; left to propagate, host
shutdown handling would have exited 0 where the command used to exit with `ValidationFailed`. The
shared provider contract test gave each real-network probe a five-second token and required no
exception; it now accepts that one cancellation and still fails on any other exception.

## Verified but not included

These were implemented and built during this review, then taken out to keep the pull request near
the repository's 40-file guideline. Each is ready for a follow-up.

- **Four more cancellation sites, in code with no production caller.** `DataValidator`
  (`ValidateDirectoryAsync` returns a partial list), `ExportVerifier.VerifyExportAsync` ("Failed to
  parse manifest"), `AnalysisQualityReportGenerator` (a cancelled read ends the file early and the
  report is still graded) and `IngestionJobService` load and persist. Pre-cancelled-token tests
  exist for the first three; the ingestion paths have no deterministic test without a new seam.
- **Seven identical Docker probes in test skip attributes** can move to one
  `Meridian.TestSupport.DockerAvailability`. Every consuming project already references it.
- **Two backoff calculations** equal `Backoff.ExponentialDelay` for every attempt:
  `AccountingHandoffCoordinator` (1 s doubling, capped at 30 s) and `SharedResiliencePolicies`
  (2 s doubling).
- **One more hash site.** `LedgerPostingConsumer.CreateDeterministicGuid` writes raw digest bytes
  with `SHA256.HashData`; `Sha256Digest.ComputeBytes` writes the same bytes. Left out because it
  derives posting identifiers and deserves its own review.
- **Confirmed documentation errors:**
  - `src/Meridian.FinancialOperations/README.md` names `IStatementReconciliationService`,
    `IStatementReconciliationOrchestrator` and `IStatementValidationService`; all three are concrete
    classes without the `I`.
  - `src/Meridian.Ui.Shared/README.md` says `SecureReportingDistributionApplicationService` (it is
    `ReportingSecureDistributionApplicationService`) and `AddWorkstationServices` (it is
    `AddWorkstationSharedServices`).
  - `Meridian Design System/CONTRIBUTING.md` runs `node scripts/compile_bundle_extensions.mjs`; the
    script is `compile_bundle_extensions.py`.
  - Three guides under `docs/development/` send superseded material to `archive/docs/`, which the
    [retired material policy](../README.md#retired-material-policy) says no longer exists.
  - `docs/architecture/project-structure.md` describes a SecurityMaster `Compatibility/` folder that
    is gone.
  - `.codex/skills/desktop-test-generation/SKILL.md` and `tools/codex/run-codex-quality-suite.ps1`
    call `tools/codex/test-gap-scan.ps1`, which does not exist, so the suite records a failure on
    every run.

## Removal candidates found, not acted on

The dead-code pass found these by reference search only. Nothing was compiled without them, and
a pull request that removes a package or type must also check open branches (repository rule 13).
The [dead-code inventory](dead-code-inventory.md) lists them.

- **Packages with no API use anywhere:** `Polly.Extensions`, `prometheus-net.AspNetCore`,
  `OpenTelemetry.Exporter.Prometheus.AspNetCore` and `Serilog.Settings.Configuration`, plus the
  `Microsoft.Extensions.ObjectPool` reference in `Meridian.Infrastructure`. The central
  `Microsoft.Extensions.ObjectPool` version must stay: it pins the copy `prometheus-net` brings in.
  That settles the question left open on 2026-12-06.
- **Types never referenced outside their own file:** `StartupRequest`, `WizardSummary`,
  `StatusSnapshot`, `FSharpInteropJsonContext`, `ScoreExplanationProjection`, `PositionExtensions`,
  `CompositeMarketDataStore`, `ContractVerificationExtensions`, `ServiceRegistry` and
  `ISymbolStateStore`. The last two carry ADR attributes.
- **Both cash orchestration services in `Meridian.Ui.Shared`.** `CashSyncOrchestrationService` is
  registered but never resolved; `CashOperationsOrchestratorService` is used only by its test.
  Removing the second also removes 16 public types in `Meridian.Contracts`.
- **`build/scripts/check-execution-log-sanitization.py`** is described in the Execution README as
  enforcing a rule, but nothing runs it.
- **About twenty script tests under `build/scripts/**/tests`** are not discovered by CI, which
  walks only `tests/scripts`.

## Not done, with reasons

**Database test attributes disagree on precedence (owner decision).** With
`MERIDIAN_DISABLE_DOCKER_TESTS=true` and an external connection string both set, the Ledger,
Reporting and Rehearsal suites run while Fund Accounts, Security Master, Banking, Asset Operations
and Direct Lending skip. `scripts/ci.sh` sets the flag to `true` by default, so exporting a
connection string locally runs only part of the database coverage. Three of the skipping suites
tell the reader to set the connection string, which has no effect while the flag is true. Making
the connection string win matches those messages and `PostgresTestServer`, but it starts five
suites running wherever both are set, and `DirectLendingPostgresTestDatabase.CreateOrSkipAsync`
must change with it.

**An interrupted `--check-schemas` or startup schema check** now logs "Startup sequence failed" at
error level and exits 0. The exit code is unchanged (the old cancelled result was a pass), but an
ordinary Ctrl+C should not log as a failure. Mapping cancellation in one-shot commands to an
"interrupted" exit code belongs in the command dispatcher, not in each command.

**Cancellation sites still open.** `ManifestService.VerifyManifestAsync` never passes its token to
the file hash, and its catch-all would record a cancellation as a failed file. `TradingParametersBackfillService.BackfillAllAsync` (its only
caller passes no token, and a test must set the process-wide `POLYGON_API_KEY`) and
`ConnectivityTestService` (Ctrl+C on `--test-connectivity` would surface an exception instead of
the `ConnectionFailed` exit code; the CLI dispatcher's handling was not checked).

**Inline SHA-256 that stays.** The remaining `SHA256.HashData` sites emit uppercase hex that is
persisted or compared against retained records, and most carry a comment saying so.
`EtlStores` hashes while copying and the incremental-hash sites append per row; the owner has no
API for either. `Meridian.Setup` has no project references by design.

**Temp-file-and-rename writes.** None of the hand-written sites is an exact `AtomicFileWriter`
drop-in. Most rely on `File.Move` failing when the file exists, which the owner cannot express;
two live in projects that cannot reference `Meridian.Storage`.

**About sixty private repository-root finders in tests.** They differ in what happens when the
root is not found (throw, return null, fall back), so one shared finder needs a `Find` and a
`TryFind`, and replacing them touches more files than one pull request should.

**Skill and README drift not corrected.** `.claude/skills/meridian-code-review` and
`meridian-brainstorm` carry file, project and test counts that are several times too low (for
example "779 source files"; there are 5,112). `src/Meridian.Contracts/README.md` and
`src/Meridian/README.md` each name a folder that does not exist; their reviewed README hashes
currently match, so editing them adds hash drift.

**Reviewed-source hashes.** `validate-doc-hashes.py --summary` reports 37 errors at this
baseline, up from 31 on 2026-12-06. No hash was refreshed: every module touched here was already
stale, and refreshing would accept source nobody reviewed.

**`docs/status/coverage-report.md`.** Still the most frequently changed file (22 of the last 50
commits). The owner decision recorded on 2026-12-06 is unchanged.

## Should stay as it is

- The distinctions recorded in the two earlier reviews, including order, fill, position, lot and
  ledger balance, ProviderSdk compatibility namespaces and historical migrations.
- Uppercase SHA-256 identifiers in posting, login-session, lifecycle and bank-evidence code: their
  casing is part of retained identity.
- Retry loops that double the previous delay rather than computing from an attempt number
  (`OrderManagementSystem`, `LedgerPostingConsumer`, `SecurityMasterService` and others). They are
  not the shared backoff calculation.
- `ReportingDeliveryDispatcher.ComputeRetryDelay`: tick-exact integer arithmetic that schedules a
  persisted next-attempt time.
- `PortableDataPackager` import returning `"Operation cancelled"` as a failure result, and
  `StorageCatalogService` raising cancellation itself to stop on the first error. Both are
  deliberate.

## Validation scope

Targeted checks only; the exact commands and results are in the pull request. The WPF project
does not build on the Linux host used, the full .NET and browser suites were not run locally, and
`pwsh` and `actionlint` were unavailable. Hosted required checks remain authoritative.
