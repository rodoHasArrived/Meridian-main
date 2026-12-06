# Repository quality review — 2026-12-06

**Status:** dated review; selected changes verified within the stated scope
**Owner:** core-team
**Reviewed:** 2026-12-06

This record reviews `origin/main` at `b50e6d0f` (PR #3894). It follows the
[2026-12-05 review](repository-quality-review-2026-12-05.md) and does not repeat it: findings that
review resolved or deferred are named only where their status changed. It is not a roadmap; the
[roadmap registry](../roadmap/README.md) stays authoritative.

## Assessment

The project boundaries, central package management and financial ownership rules described in the
[module map](../architecture/module-map.md) hold in the source: every dependency direction that
page states is true of the declared project graph today. The repository does not need
reorganizing. The useful work found this time is smaller and of four kinds: two places where a
cancelled operation is reported as a failure, dead build tooling, repeated private helpers inside
one assembly, and documentation that names things that no longer exist.

Method: four separate read-only passes (dead assets and dependencies, error handling and
lifetimes, documentation and command accuracy, duplication and boundaries), plus change-history
and open pull request inspection. The passes were run by AI agents; none is an independent human
review. Every finding acted on here was re-checked against the source before editing.

## Implemented

| Change | Evidence | Verification |
| --- | --- | --- |
| `AuditChainService.VerifyChainAsync` rethrows caller cancellation | A cancelled verification returned `IsValid = false`, the same result as a tampered chain | New test: a pre-cancelled token throws; the same chain then verifies as valid |
| `BackfillCoordinator.CheckProviderHealthAsync` rethrows caller cancellation | Cancellation was recorded as an unhealthy provider and the remaining providers were probed with the dead token | Three new tests: cancellation propagates and stops probing; a provider failure and a provider's own timeout are still reported as unhealthy |
| One evidence node-id sanitizer in `EvidenceContributionHelpers` | Five identical private copies in `Meridian.Ui.Shared/Evidence` | Existing evidence contributor tests |
| Ledger account factories use `LedgerSecurityKey.NormalizeSymbol` | Three private copies identical to the internal owner in `Meridian.Ledger` | New characterization tests for the three derivative account factories |
| `ModuleMapDependencyDirectionTests` | The module map's "must not depend on UI projects" and "no Application project reference" rules had no general guard | Reads declared project references; includes a positive control |
| `validate-docs-structure.py --summary` condenses warnings | The flag was a no-op: 107 KB of output for 624 warnings. Deferred as P11 on 2026-12-05 | Summary is 3 KB; errors, exit codes, `--strict` and `--github-actions` output unchanged; four new tests |
| Dead build tooling, orphan scripts and `Websocket.Client` removed | Zero references by name, stem or symbol; no use on open pull request branches | Listed in the [dead-code inventory](dead-code-inventory.md) |
| Documentation corrected | Four guides called the browser bundle "tracked" (it is ignored build output); ProviderSdk README described a removed calendar seam as available; stale paths and one wrong registration name | Each claim checked against the tree |

No public type, persisted schema, migration, financial calculation, configuration default or CI
workflow changes. The two cancellation fixes are the only behavior changes: callers that cancel
now observe `OperationCanceledException` instead of a failure result.

## Not done, with reasons

**`docs/status/coverage-report.md` conflicts between pull requests (owner decision).** The report
prints absolute counts of public types, so any pull request that adds or removes one rewrites the
same two lines. It changed in 30 of the 67 commits in the available history, and at this
baseline it is a conflicting file in all three open pull requests that GitHub reports as
conflicting (#3944, #3945, #3946). Moving it to CI delivery, as was done for
`docs/generated/repository-structure.md`, was implemented and then reverted: the file is the only
`protected_suffixes` entry, `test_generated_output_delivery.py` asserts it stays committed, and
seven merge-recovery tests exercise the protected-suffix mechanism through this file in the
production policy. Changing that is a generated-output governance decision, not cleanup. The
nightly suffix it protects is never committed; it exists only in the uploaded CI artifact.
`docs/status/doc-health-dashboard.{md,json}` conflicts in two of the same three pull requests and
is a deliberately retained reviewed baseline.

**Other cancellation sites.** `IngestionJobService.LoadJobsAsync` and `PersistJobAsync`,
`TradingParametersBackfillService.BackfillAllAsync`, `EdgarSymbolSearchProvider`,
`ConnectivityTestService` and `AnalysisQualityReport.ReadRecordsAsync` treat cancellation as a
failure or as a clean end of data. Each needs a deterministic test or a decision about callers
that rely on the current result, so they were left unchanged.

**Dead code that needs Windows or a contract decision.** About a dozen unreferenced WPF
workstation view models, controls and converters, `Meridian.Ui.Services/Services/ErrorMessages.cs`,
and the `Microsoft.Extensions.ObjectPool` reference. See the inventory.

**Duplication left in place.**

- SHA-256 file hashing outside `Sha256Digest` in seven services; `check-inline-sha256.py` matches
  only `SHA256.HashData`, so `SHA256.Create()` is not ratcheted.
- Hand-written temp-file-and-rename writes in six files that could use `AtomicFileWriter`.
- Two exponential backoff calculations identical to `Meridian.Core.Resilience.Backoff`.
- Four-decimal cash rounding repeated in `Meridian.Instruments`: this is precision policy and
  needs an accounting owner's decision.
- `CashSyncOrchestrationService` and `CashOperationsOrchestratorService` in `Meridian.Ui.Shared`
  model the same workflow with colliding record names; one has no consumer and the other is used
  only by tests.
- About fifty private repository-root finders and seven copies of a Docker probe in tests. The
  database fact attributes disagree on whether `MERIDIAN_DISABLE_DOCKER_TESTS` or an external
  connection string wins.

**Documentation left in place.** `src/Meridian.FinancialOperations/README.md` names three
statement reconciliation interfaces that do not exist; `src/Meridian.Ui.Shared/README.md` has two
wrong type names (an open pull request edits that file); `src/README.md` omits 22 projects;
two skills carry stale file and project counts; a Codex skill calls a script that does not exist.

**Reviewed-source hashes.** `validate-doc-hashes.py --summary` reports 31 errors at the baseline.
No hash was refreshed here: every module this change touches was already stale, and refreshing
would accept source that nobody reviewed.

## Should stay as it is

- Financial distinctions: order, fill, position, lot, ledger balance and their separate owners.
- ProviderSdk compatibility namespaces, Storage.Accounting linked sources, historical migrations
  and retained evidence, as recorded on 2026-12-05.
- The twelve central package versions with no direct reference: they are transitive security pins.
- `RetryBackoff` in `ExclusiveFileLock`: its jitter differs from the shared backoff on purpose.
- Execution and Execution.Sdk `ExecutionMode`: distinct enums mapped by name, never by cast.

## Validation scope

Targeted checks only; the exact commands and results are in the pull request. The WPF project
does not build on the Linux host used, the full .NET and browser suites were not run locally, and
`pwsh` and `actionlint` were unavailable. Hosted required checks remain authoritative.
