# Slow-test ledger

Scheduled task: find the tests that cost Meridian CI the most time, speed up one group without weakening it, and open a draft `[slow-test]` PR.

## Slowest tests

Source: hosted Meridian CI run 52431089693 (main 557a00b2, 2026-12-29), artifacts `meridian-ci-dotnet-12920-1` and `meridian-ci-integrations-12920-1` (TRX; provider-certification repeats excluded). Lane share = class test-seconds / lane test-seconds. verify-dotnet: 2,362 test-s, job 25.7 min; longest shards are core-platform-domain-root (339 s TRX wall; hint in run-dotnet-ci-tests.py is 161) and core-ui-other (279 s). integration-gate: 977 test-s, job 18.5 min.

| # | Test or class | Lane / shard | Time | Lane share | Notes |
|---|---|---|---|---|---|
| 1 | AtomicTaxLotJournalStoreTests (210) | integration / tax-lot-journal | 194 s | 19.9% | max 9.3 s; slow-tests-002 merged |
| 2 | ModuleMapDependencyDirectionTests (26) | dotnet / core-platform-domain-root | 160 s | 6.8% | NEW 12-26 (d180d01f): EvaluatedProjects_AreAcyclic... Debug 81.0 s + Release 78.6 s. Last class to finish the shard's parallel phase in CI (170-330 s) |
| 3 | QuantScript ScriptRunnerTests (47) | dotnet / quantscript | 128 s | 5.4% | worker processes; flaky-fix family |
| 4 | LayerBoundaryTests (23) | dotnet / core-platform-domain-root | 93 s | 3.9% | UiReconciliationApi 65.9 s (shared ArchLoader build) |
| 5 | ProjectReferenceGraphTests (39) | dotnet / core-platform-domain-root | 90 s | 3.8% | ExpandingPropertyCycle 27.4 s |
| 6 | StatementLedgerReconciliationPostgresTests (18) | integration / remainder | 76 s | 7.8% | was 26 s / 11 tests on 12-22; max 9.8 s |
| 7 | WorkstationEndpointsTests (461, base) | dotnet / core-ui-workstation-endpoints | 62 s | 2.6% | |
| 8 | WorkstationEndpointsTests (287, A-C) | dotnet / core-ui-workstation-endpoints-a-c | 45 s | 1.9% | |
| 9 | PaperSessionIncrementalProjectionTests (26) | dotnet / execution-unit | 43 s | 1.8% | max 7.5 s |
| 10 | BusinessAdapterBoundaryTests (4) | dotnet / core-platform-domain-root | 43 s | 1.8% | 21.8 + 21.2 s (Debug/Release graph walks) |
| 11 | WorkstationEndpointsTests (466, map) | dotnet / core-ui-workstation-endpoints-map | 42 s | 1.8% | |
| 12 | AcceptanceRehearsalScenarioTests (2) | integration / rehearsal-integrations | 39 s | 4.0% | 22.5 + 16.1 s |
| 13 | SecurityImportBatchPostgresTests (6) | integration / remainder | 38 s | 3.9% | FiveHundredRows_MixedFile 37.2 s |
| 14 | DualPathEventPipelineTests (34) | dotnet / core-platform-domain-root | 34 s | 1.5% | ConcurrentHotPathProducers 17.5 + 15.1 s |
| 15 | LedgerEventAuditPostgresTests (28) | integration / remainder | 32 s | 3.3% | |

Other notable: SecurityMaster Upgrade_LargeBaseline now 23.8 s (was 52.9 s; slow-tests-004 confirmed), ThreeWayFillMatcher randomized 23.6 s, StrategyBuilderDecisiveDays ValueTest 14.8 s, ScopedAcknowledgementReadBenchmark 13.6 s, ToolProcessRunner DeadlineExpiry 12.0 s. Browser lane not measured (artifact carries no per-test timings).

## Attempts

| ID | Tests | Cause | Before | After | PR | State |
|---|---|---|---|---|---|---|
| slow-tests-001 | CollateralExposureServiceTests capacity tests | O(n^2) per-row fill of a 20,000-row window | CI 102 s | local 5 s | https://github.com/rodoHasArrived/Meridian-main/pull/3787 | closed unmerged 2026-11-30 (class now 13 s in CI) |
| slow-tests-002 | AtomicTaxLotJournalStoreTests (9 scenario-loop tests) | independent per-scenario migrated schemas run serially | CI 167 s for the 9 | local 86 s | https://github.com/rodoHasArrived/Meridian-main/pull/3873 | merged 2026-12-01 |
| (other session) | ledger integration tests | per-test schema migration | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/3916 | merged 2026-12-02 (pre-migrated template DB); not recorded here at the time |
| (other session) | endpoint hosts | runtime minimal-API delegate generation | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/3917 | merged 2026-12-03 |
| (other session) | ProjectReferenceGraphTests / boundary graph walks | repeated project evaluation | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/4069 | merged 2026-12-08 |
| slow-tests-003 | DesignerPaperRehearsalTests.ScopedDesigner_ReplaysRealEngineAndRetainsReviewedSimulatedPaperEvidence | The in-process host used the production mutation limiter (10 per minute per IP, queue 2). All TestServer requests share the "unknown" partition, and the test makes more than 10 mutations, so its final submits queued about 58 s for the window reset. Fix: Test environment plus host-scoped MDC_DISABLE_RATE_LIMIT=true, matching EndpointTestFixture and RehearsalHost. | CI 60.3 s; local 61 s; local core-ui-other filter 116 s wall | local 1-3 s; core-ui-other 104 s wall; expect up to about -58 s on the longest .NET shard | https://github.com/rodoHasArrived/Meridian-main/pull/4330 | merged 2026-12-15 |
| slow-tests-004 | SecurityMasterIdentifierRevisionMigrationTests.Upgrade_LargeBaselineRefusesDefaultTimeout_BeforePublishingHistory | The 1,000,001-row seed maintained the PK, two secondary B-trees and a per-row FK trigger. Fix: drop the keys and indexes, bulk insert, and re-create them from catalog definitions in one transaction. New assertions: identical catalog definitions (with validity) before and after, and 1,000,007 rows. | CI 52.9 s; local 12.9-14.5 s alone, 18.2 s under parallel load | local 6.6-8.0 s alone, 7.4-8.1 s under load; projected CI about 23-28 s | https://github.com/rodoHasArrived/Meridian-main/pull/4574 | merged 2026-12-22 (CI 52.9 s to 23.8 s on 12-29) |
| slow-tests-005 | ModuleMapDependencyDirectionTests.EvaluatedProjects_AreAcyclicAndOnlyUiProjectsReachTheUi (Debug, Release) | Sequential DFS in ProjectReferenceGraph.AssertAcyclicAsync evaluates about 50 contexts per configuration one at a time (preprocess plus evaluation, 2 MSBuild starts each; logged: all 50 are repository projects). Tried: bounded Parallel.ForEachAsync prefetch of the repository closure into the existing RepositoryReferences cache, then the unchanged DFS over cached results (61 added lines, test helper only). | CI 81.0 + 78.6 s; local 41.5 + 40.3 s alone; local shard 3m39s wall, 9m08s user CPU | local 24-26 s each (10/10 class runs green; full shard 9,103 passed); local shard 3m40s wall, 9m03s user CPU | none | not opened: the work is CPU-bound MSBuild evaluation. Shard wall and CPU were unchanged, and verify-dotnet runs shards concurrently on 4 vCPUs, so no CI saving was shown. Do not retry this prefetch alone. |

## Not safely fixable

| Tests | Reason |
|---|---|
| ProjectReferenceGraphTests.ExpandingPropertyCycle (28.5 s) | Each context depends on the previous evaluation's output, because the Marker property grows. The walk is therefore inherently sequential up to the 32-per-path budget, about 64 MSBuild starts. The only lever is a test-only lower budget, which changes the scenario. Not attempted. |
| LayerBoundaryTests ArchLoader build (61 s on the first ArchUnit test) | This is a one-time shared model build over 6 assemblies. Narrowing the assemblies would weaken the rules. Possible next step: profile ArchUnitNET loading. |
| SecurityMaster Upgrade_LargeBaseline row count | The 1,000,000-row threshold is production (SecurityMasterMigrationRunner.CheckIdentifierHistoryTimeout), so the seed size cannot shrink. Only the seed mechanics were changed (slow-tests-004). |
| ModuleMapDependencyDirectionTests Evaluated walks (Debug and Release, about 80 s each in CI) | The cost is CPU (about 100 MSBuild starts per configuration). Parallelizing them inside the test lowers the test's own duration (local 41 s to 25 s) but not shard wall or CPU (slow-tests-005). A real saving needs fewer MSBuild starts, which means changing how each context is evaluated (risky for accuracy), or scheduling the MSBuild-heavy architecture classes first or in their own shard (CI script, owner review). |
| (undiagnosed) | AcceptanceRehearsalScenarioTests (2 x 29-33 s); QuantScript ScriptRunnerTests (123 s; coordinate with flaky-fix); ThreeWayFillMatcher randomized (20 s). |

Coverage notes for test-quality: (1) From slow-tests-002, the `> item.WindowDays` to `>=` mutation at PostgresLedgerJournalStore.TaxLotHoldingPeriodEvidence.cs:83 was not caught. (2) From slow-tests-001, CollateralExposure AtCapacity misses a row-trim mutation. (3) From slow-tests-003, disabling only the scoped-permission check in ExecutionEndpoints.cs (~line 995, HasScopedPermissionAsync) did not fail the Designer rehearsal, probably because the scoped paper-book gate refuses first. The 409 to 400 conflict mutation was caught.

## Run log

- 2026-11-25 | first recorded run | main be2baba0 | Picked CollateralExposureServiceTests; PR #3787 (later closed unmerged).
- 2026-12-01 | main 24073c9f | Picked AtomicTaxLotJournalStoreTests scenario loops; PR #3873 (merged 12-01).
- 2026-12-15 | main 8eae2545 | Hosted TRX from main run 49422381831. No open [slow-test] or [flaky-fix] PR. PRs #3916, #3917 and #4069 had merged since the last entry and were not in this ledger; they are now backfilled. Picked the 60 s Designer rehearsal test: rate-limiter window queueing, found with per-statement timing markers. A per-client IP split did not help, because the operator alone exceeds 10 mutations. Used the established Test-host limiter opt-out. PR #4330 (draft). Equivalence: 1-file diff touches host construction only, and all 7 cases are unchanged. Stability: 10/10 class runs and 2/2 core-ui-other shard runs (the only shard failure was the Docker-only OperatorTriagePostgresTests). Mutation: 409 to 400 caught at line 651. Owner recommendations: refresh SHARD_DURATION_HINTS for core-ui-other after merge (CI script, owner review).
- 2026-12-22 | main 7edaf39c | Hosted TRX from main run 50952731661. No open [slow-test] or [flaky-fix] PR; #4330 (slow-tests-003) had merged 12-15. Picked SecurityMaster Upgrade_LargeBaseline (52.9 s, longest integration process). Cause: per-row index and FK upkeep on the 1M-row seed, decomposed with a psql prototype. PR #4574 (draft). Stability: 10/10 class runs and 2/2 parallel SecurityMaster-namespace runs on local PG16. Mutations: production threshold raised (caught); helper skips the FK re-create (caught by the new catalog assertion). Owner recommendations: refresh shard hints if remainder/tax-lot-journal balance shifts; consider splitting integration remainder (568 s) further (CI script, owner review).
- 2026-12-29 | main 557a00b2 | Hosted TRX from main run 52431089693. #4574 (slow-tests-004) merged 12-22; no open [slow-test] or [flaky-fix] PR. New #2: ModuleMapDependencyDirectionTests (160 s, added 12-26 by d180d01f). Tried a concurrent cache prefetch (slow-tests-005). Test time fell 41 s to 25 s per configuration, stable 10/10 runs, and the full core-platform-domain-root shard passed. Shard wall (3m39s to 3m40s) and user CPU did not change, so no PR was opened. Owner recommendations: refresh SHARD_DURATION_HINTS (core-platform-domain-root 161 vs 339 s observed); consider a separate architecture-boundary shard, or starting those classes first (about 410 test-s of MSBuild/ArchUnit work). StatementLedgerReconciliationPostgresTests grew from 26 s to 76 s; check it next run.
