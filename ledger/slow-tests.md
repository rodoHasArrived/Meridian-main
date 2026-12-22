# Slow-test ledger

Scheduled task: find the tests that cost Meridian CI the most time, speed up one group without weakening it, and open a draft `[slow-test]` PR.

## Slowest tests

Source: hosted Meridian CI run 50952731661 (main 7edaf39c, 2026-12-22), artifacts `meridian-ci-dotnet-11447-1` and `meridian-ci-integrations-11447-1` (TRX). Lane share = class test-seconds / lane test-seconds. verify-dotnet: 1,511 test-s; `.NET non-integration test projects` step 734 s; longest shards core-platform-domain-root 187 s wall and core-ui-other 184 s. integration-gate: 1,018 test-s; job 18m; meridian-integrations remainder process 568 s wall (longest), tax-lot-journal process 431 s.

| # | Test or class | Lane / shard | Time | Lane share | Notes |
|---|---|---|---|---|---|
| 1 | AtomicTaxLotJournalStoreTests (198) | integration / tax-lot-journal | 249 s | 24.5% | was 198 s on 12-14; max 8.4 s |
| 2 | QuantScript ScriptRunnerTests (45) | dotnet / quantscript | 123 s | 8.1% | was 66 s; worker processes; flaky-fix family |
| 3 | ProjectReferenceGraphTests (35) | dotnet / core-platform-domain-root | 75 s | 5.0% | ExpandingPropertyCycle 28.5 s (about 64 sequential MSBuild starts up to the 32-context budget) |
| 4 | LayerBoundaryTests (19) | dotnet / core-platform-domain-root | 72 s | 4.8% | UiReconciliationApi 61.3 s = shared Lazy ArchLoader build; lands on the first ArchUnit test |
| 5 | AcceptanceRehearsalScenarioTests (2) | integration / rehearsal-integrations | 62 s | 6.1% | 32.9 s + 29.2 s |
| 6 | SecurityMasterIdentifierRevisionMigrationTests (8) | integration / remainder | 59 s | 5.8% | Upgrade_LargeBaseline 52.9 s; slow-tests-004 |
| 7 | WorkstationEndpointsTests (383, base) | dotnet / core-ui-workstation-endpoints | 48 s | 3.2% | |
| 8 | WorkstationEndpointsTests (460, map) | dotnet / core-ui-workstation-endpoints-map | 39 s | 2.6% | |
| 9 | WorkstationEndpointsTests (255, A-C) | dotnet / core-ui-workstation-endpoints-a-c | 36 s | 2.4% | |
| 10 | RemittanceIdentityPostgresTests (11) | integration / direct-lending-integrations | 32 s | 3.1% | |
| 11 | ReportingReadModelBoundaryTests (11) | dotnet / core-platform-domain-root | 30 s | 2.0% | 2 x ~15 s project-graph walks |
| 12 | FundStructureTenantBackfillPostgresTests (19) | integration / remainder | 30 s | 2.9% | |
| 13 | OpenLotBackfillPostgresTests (10) | integration / remainder | 27 s | 2.7% | |
| 14 | StatementLedgerReconciliationPostgresTests (11) | integration / remainder | 26 s | 2.5% | |
| 15 | MultiBookLedgerPostgresTests (23) | integration / remainder | 23 s | 2.2% | |

Other notable single tests: ThreeWayFillMatcherEquivalenceTests.RandomizedPopulations 20.0 s (core-ui-other), DualPathEventPipelineTests.ConcurrentHotPathProducers 13.4 s, ToolProcessRunnerTests.RunAsync_DeadlineExpiry 12.0 s, CollateralExposure AtCapacity 10.9 s, DedupWalOrderingTests forced cancellation 10.0 s, IBBrokerageGateway StoppedWait 10.0 s. DesignerPaperRehearsal (slow-tests-003) is no longer in the top list. The browser lane was not measured.

## Attempts

| ID | Tests | Cause | Before | After | PR | State |
|---|---|---|---|---|---|---|
| slow-tests-001 | CollateralExposureServiceTests capacity tests | O(n^2) per-row fill of a 20,000-row window | CI 102 s | local 5 s | https://github.com/rodoHasArrived/Meridian-main/pull/3787 | closed unmerged 2026-11-30 (class now 13 s in CI) |
| slow-tests-002 | AtomicTaxLotJournalStoreTests (9 scenario-loop tests) | independent per-scenario migrated schemas run serially | CI 167 s for the 9 | local 86 s | https://github.com/rodoHasArrived/Meridian-main/pull/3873 | merged 2026-12-01 |
| (other session) | ledger integration tests | per-test schema migration | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/3916 | merged 2026-12-02 (pre-migrated template DB); not recorded here at the time |
| (other session) | endpoint hosts | runtime minimal-API delegate generation | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/3917 | merged 2026-12-03 |
| (other session) | ProjectReferenceGraphTests / boundary graph walks | repeated project evaluation | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/4069 | merged 2026-12-08 |
| slow-tests-003 | DesignerPaperRehearsalTests.ScopedDesigner_ReplaysRealEngineAndRetainsReviewedSimulatedPaperEvidence | The in-process host used the production mutation limiter (10 per minute per IP, queue 2). All TestServer requests share the "unknown" partition, and the test makes more than 10 mutations, so its final submits queued about 58 s for the window reset. Fix: Test environment plus host-scoped MDC_DISABLE_RATE_LIMIT=true, matching EndpointTestFixture and RehearsalHost. | CI 60.3 s; local 61 s; local core-ui-other filter 116 s wall | local 1-3 s; core-ui-other 104 s wall; expect up to about -58 s on the longest .NET shard | https://github.com/rodoHasArrived/Meridian-main/pull/4330 | merged 2026-12-15 |
| slow-tests-004 | SecurityMasterIdentifierRevisionMigrationTests.Upgrade_LargeBaselineRefusesDefaultTimeout_BeforePublishingHistory | The 1,000,001-row seed maintained the PK, two secondary B-trees and a per-row FK trigger. Fix: drop the keys and indexes, bulk insert, and re-create them from catalog definitions in one transaction. New assertions: identical catalog definitions (with validity) before and after, and 1,000,007 rows. | CI 52.9 s; local 12.9-14.5 s alone, 18.2 s under parallel load | local 6.6-8.0 s alone, 7.4-8.1 s under load; projected CI about 23-28 s | https://github.com/rodoHasArrived/Meridian-main/pull/4574 | draft, open |

## Not safely fixable

| Tests | Reason |
|---|---|
| ProjectReferenceGraphTests.ExpandingPropertyCycle (28.5 s) | Each context depends on the previous evaluation's output, because the Marker property grows. The walk is therefore inherently sequential up to the 32-per-path budget, about 64 MSBuild starts. The only lever is a test-only lower budget, which changes the scenario. Not attempted. |
| LayerBoundaryTests ArchLoader build (61 s on the first ArchUnit test) | This is a one-time shared model build over 6 assemblies. Narrowing the assemblies would weaken the rules. Possible next step: profile ArchUnitNET loading. |
| SecurityMaster Upgrade_LargeBaseline row count | The 1,000,000-row threshold is production (SecurityMasterMigrationRunner.CheckIdentifierHistoryTimeout), so the seed size cannot shrink. Only the seed mechanics were changed (slow-tests-004). |
| (undiagnosed) | AcceptanceRehearsalScenarioTests (2 x 29-33 s); QuantScript ScriptRunnerTests (123 s; coordinate with flaky-fix); ThreeWayFillMatcher randomized (20 s). |

Coverage notes for test-quality: (1) From slow-tests-002, the `> item.WindowDays` to `>=` mutation at PostgresLedgerJournalStore.TaxLotHoldingPeriodEvidence.cs:83 was not caught. (2) From slow-tests-001, CollateralExposure AtCapacity misses a row-trim mutation. (3) From slow-tests-003, disabling only the scoped-permission check in ExecutionEndpoints.cs (~line 995, HasScopedPermissionAsync) did not fail the Designer rehearsal, probably because the scoped paper-book gate refuses first. The 409 to 400 conflict mutation was caught.

## Run log

- 2026-11-25 | first recorded run | main be2baba0 | Picked CollateralExposureServiceTests; PR #3787 (later closed unmerged).
- 2026-12-01 | main 24073c9f | Picked AtomicTaxLotJournalStoreTests scenario loops; PR #3873 (merged 12-01).
- 2026-12-15 | main 8eae2545 | Hosted TRX from main run 49422381831. No open [slow-test] or [flaky-fix] PR. PRs #3916, #3917 and #4069 had merged since the last entry and were not in this ledger; they are now backfilled. Picked the 60 s Designer rehearsal test: rate-limiter window queueing, found with per-statement timing markers. A per-client IP split did not help, because the operator alone exceeds 10 mutations. Used the established Test-host limiter opt-out. PR #4330 (draft). Equivalence: 1-file diff touches host construction only, and all 7 cases are unchanged. Stability: 10/10 class runs and 2/2 core-ui-other shard runs (the only shard failure was the Docker-only OperatorTriagePostgresTests). Mutation: 409 to 400 caught at line 651. Owner recommendations: refresh SHARD_DURATION_HINTS for core-ui-other after merge (CI script, owner review).
- 2026-12-22 | main 7edaf39c | Hosted TRX from main run 50952731661. No open [slow-test] or [flaky-fix] PR; #4330 (slow-tests-003) had merged 12-15. Picked SecurityMaster Upgrade_LargeBaseline (52.9 s, longest integration process). Cause: per-row index and FK upkeep on the 1M-row seed, decomposed with a psql prototype. PR #4574 (draft). Stability: 10/10 class runs and 2/2 parallel SecurityMaster-namespace runs on local PG16. Mutations: production threshold raised (caught); helper skips the FK re-create (caught by the new catalog assertion). Owner recommendations: refresh shard hints if remainder/tax-lot-journal balance shifts; consider splitting integration remainder (568 s) further (CI script, owner review).
