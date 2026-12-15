# Slow-test ledger

Scheduled task: find the tests that cost Meridian CI the most time, speed up one group without weakening it, and open a draft `[slow-test]` PR.

## Slowest tests

Source: hosted Meridian CI run 49422381831 (main 7ff2d995, 2026-12-14), artifacts `meridian-ci-dotnet-10635-1` and `meridian-ci-integrations-10635-1` (TRX). Lane share = class test-seconds / lane test-seconds. verify-dotnet: 1,185 test-s; job 17m17s; longest shard core-ui-other at 196 s wall. integration-gate: 751 test-s; job 13m41s; meridian-integrations remainder process at 6m36s, tax-lot-journal process at 5m23s.

| # | Test or class | Lane / shard | Time | Lane share | Notes |
|---|---|---|---|---|---|
| 1 | AtomicTaxLotJournalStoreTests (197) | integration / meridian-integrations tax-lot-journal | 198 s | 26.3% | was 519 s on 12-01; reduced by slow-tests-002 (#3873) and #3916 (template DB) |
| 2 | QuantScript ScriptRunnerTests (42) | dotnet / quantscript | 66 s | 5.6% | worker processes; flaky-fix family ci-health-023 |
| 3 | DesignerPaperRehearsalTests (7) | dotnet / core-ui-other | 60.5 s | 5.1% | one test 60.3 s; rate-limiter queue; slow-tests-003 |
| 4 | ProjectReferenceGraphTests (35) | dotnet / core-platform-domain-root | 59 s | 5.0% | ExpandingPropertyCycle 20.0 s; #4069 merged |
| 5 | AcceptanceRehearsalScenarioTests (2) | integration / rehearsal-integrations | 53 s | 7.0% | 27.9 s + 24.9 s |
| 6 | SecurityMasterIdentifierRevisionMigrationTests (8) | integration / meridian-integrations | 41 s | 5.5% | Upgrade_LargeBaseline 37.0 s |
| 7 | FundStructureTenantBackfillPostgresTests (19) | integration / meridian-integrations | 38 s | 5.1% | max 3.5 s |
| 8 | WorkstationEndpointsTests (346, base) | dotnet / core-ui-workstation-endpoints | 36 s | 3.0% | |
| 9 | LayerBoundaryTests (19) | dotnet / core-platform-domain-root | 33 s | 2.8% | UiReconciliationApi 28.1 s |
| 10 | WorkstationEndpointsTests (247, A-C) | dotnet / core-ui-workstation-endpoints-a-c | 29 s | 2.5% | |
| 11 | WorkstationEndpointsTests (457, map) | dotnet / core-ui-workstation-endpoints-map | 27 s | 2.3% | |
| 12 | RemittanceIdentityPostgresTests (11) | integration / direct-lending-integrations | 22 s | 3.0% | |
| 13 | DedupWalOrderingTests (37) | dotnet / core-application | 20 s | 1.7% | one test 10.2 s |
| 14 | FileEvidenceArtifactStoreExportTests (15) | dotnet / core-ui-other | 19 s | 1.6% | max 6.2 s |
| 15 | OpenLotBackfillPostgresTests (10) | integration / meridian-integrations | 18 s | 2.4% | |

Other notable single tests: ToolProcessRunnerTests.RunAsync_DeadlineExpiry 12.0 s (core-remainder), ThreeWayFillMatcherEquivalenceTests.RandomizedPopulations 10.7 s (core-ui-other), DualPathEventPipelineTests.ConcurrentHotPathProducers 10.2 s, IBBrokerageGatewayTests.ModifyOrderAsync_StoppedWait 10.0 s. The browser lane was not re-measured in this run.

## Attempts

| ID | Tests | Cause | Before | After | PR | State |
|---|---|---|---|---|---|---|
| slow-tests-001 | CollateralExposureServiceTests capacity tests | O(n^2) per-row fill of a 20,000-row window | CI 102 s | local 5 s | https://github.com/rodoHasArrived/Meridian-main/pull/3787 | closed unmerged 2026-11-30 (class now 13 s in CI) |
| slow-tests-002 | AtomicTaxLotJournalStoreTests (9 scenario-loop tests) | independent per-scenario migrated schemas run serially | CI 167 s for the 9 | local 86 s | https://github.com/rodoHasArrived/Meridian-main/pull/3873 | merged 2026-12-01 |
| (other session) | ledger integration tests | per-test schema migration | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/3916 | merged 2026-12-02 (pre-migrated template DB); not recorded here at the time |
| (other session) | endpoint hosts | runtime minimal-API delegate generation | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/3917 | merged 2026-12-03 |
| (other session) | ProjectReferenceGraphTests / boundary graph walks | repeated project evaluation | - | - | https://github.com/rodoHasArrived/Meridian-main/pull/4069 | merged 2026-12-08 |
| slow-tests-003 | DesignerPaperRehearsalTests.ScopedDesigner_ReplaysRealEngineAndRetainsReviewedSimulatedPaperEvidence | The in-process host used the production mutation limiter (10 per minute per IP, queue 2). All TestServer requests share the "unknown" partition, and the test makes more than 10 mutations, so its final submits queued about 58 s for the window reset. Fix: Test environment plus host-scoped MDC_DISABLE_RATE_LIMIT=true, matching EndpointTestFixture and RehearsalHost. | CI 60.3 s; local 61 s; local core-ui-other filter 116 s wall | local 1-3 s; core-ui-other 104 s wall; expect up to about -58 s on the longest .NET shard | https://github.com/rodoHasArrived/Meridian-main/pull/4330 | draft, open |

## Not safely fixable

| Tests | Reason |
|---|---|
| (none confirmed) | Candidates not yet diagnosed: SecurityMasterIdentifierRevisionMigrationTests.Upgrade_LargeBaseline (37 s; large data set may be intentional), AcceptanceRehearsalScenarioTests (2 x 25-28 s), LayerBoundaryTests.UiReconciliationApi (28 s), ProjectReferenceGraphTests.ExpandingPropertyCycle (20 s), QuantScript ScriptRunnerTests (worker processes; coordinate with flaky-fix). |

Coverage notes for test-quality: (1) From slow-tests-002, the `> item.WindowDays` to `>=` mutation at PostgresLedgerJournalStore.TaxLotHoldingPeriodEvidence.cs:83 was not caught. (2) From slow-tests-001, CollateralExposure AtCapacity misses a row-trim mutation. (3) From slow-tests-003, disabling only the scoped-permission check in ExecutionEndpoints.cs (~line 995, HasScopedPermissionAsync) did not fail the Designer rehearsal, probably because the scoped paper-book gate refuses first. The 409 to 400 conflict mutation was caught.

## Run log

- 2026-11-25 | first recorded run | main be2baba0 | Picked CollateralExposureServiceTests; PR #3787 (later closed unmerged).
- 2026-12-01 | main 24073c9f | Picked AtomicTaxLotJournalStoreTests scenario loops; PR #3873 (merged 12-01).
- 2026-12-15 | main 8eae2545 | Hosted TRX from main run 49422381831. No open [slow-test] or [flaky-fix] PR. PRs #3916, #3917 and #4069 had merged since the last entry and were not in this ledger; they are now backfilled. Picked the 60 s Designer rehearsal test: rate-limiter window queueing, found with per-statement timing markers. A per-client IP split did not help, because the operator alone exceeds 10 mutations. Used the established Test-host limiter opt-out. PR #4330 (draft). Equivalence: 1-file diff touches host construction only, and all 7 cases are unchanged. Stability: 10/10 class runs and 2/2 core-ui-other shard runs (the only shard failure was the Docker-only OperatorTriagePostgresTests). Mutation: 409 to 400 caught at line 651. Owner recommendations: refresh SHARD_DURATION_HINTS for core-ui-other after merge (CI script, owner review).
