# Slow-test ledger

Scheduled task: find the tests that cost Meridian CI the most time, speed up one group without weakening it, and open a draft `[slow-test]` PR.

## Slowest tests

Source: hosted Meridian CI run 46559888757 (main b29561ea, 2026-12-01), artifacts `meridian-ci-dotnet-8957-1` and `meridian-ci-integrations-8957-1` (TRX). Lane share = class test-seconds / lane test-seconds. verify-dotnet: 38,858 tests, 1,160 test-s, job 13m28s. integration-gate: 1,858 tests, 1,336 test-s, job 18m (critical path). It runs two concurrent processes: tax-lot-journal (9m55s) and remainder (8m52s).

| # | Test or class | Lane / project / shard | Time | Lane share | Notes |
|---|---|---|---|---|---|
| 1 | AtomicTaxLotJournalStoreTests (197) | integration / Meridian.Tests / tax-lot-journal process | 519 s | 38.8% | serial own process; fresh migrated schema per scenario; attempted slow-tests-002 |
| 2 | ProjectReferenceGraphTests (33) | dotnet / Meridian.Tests / core-platform-domain-root | 70 s | 6.0% | ExpandingPropertyCycle 31.6 s |
| 3 | DesignerPaperRehearsalTests (7) | dotnet / core-ui-other | 62 s | 5.3% | ScopedDesigner_ReplaysRealEngine... 61.4 s single test |
| 4 | WorkstationEndpointsTests (226, base) | dotnet / core-ui-workstation-endpoints | 62 s | 5.3% | host per test |
| 5 | RoleAuthorizationTests (41) | integration / remainder | 56 s | 4.2% | max 9.0 s |
| 6 | WorkstationEndpointsTests (413, map) | dotnet / core-ui-workstation-endpoints-map | 52 s | 4.5% | |
| 7 | QuantScript ScriptRunnerTests (41) | dotnet / quantscript | 49 s | 4.2% | worker processes; flaky-fix family ci-health-023 |
| 8 | WorkstationEndpointsTests (179, A-C) | dotnet / core-ui-workstation-endpoints-a-c | 47 s | 4.1% | |
| 9 | EndpointTestFixtureProviderCatalogLifetimeTests (5) | integration / remainder | 46 s | 3.5% | max 13.7 s |
| 10 | LayerBoundaryTests (15) | dotnet / core-platform-domain-root | 40 s | 3.4% | UiReconciliationApi 23.3 s |
| 11 | SecurityMasterIdentifierRevisionMigrationTests (8) | integration / remainder | 33 s | 2.4% | Upgrade_LargeBaseline... 29.6 s |
| 12 | WorkstationAbstractionsBoundaryTests (5) | dotnet / core-platform-domain-root | 22 s | 1.9% | Debug+Release 11 s each |
| 13 | DedupWalOrderingTests (37) | dotnet / core-application | 21 s | 1.8% | one test 10.0 s |
| 14 | CoveredCallEndpointAuthorizationTests (11) | integration / remainder | 21 s | 1.6% | max 11.9 s |
| 15 | SecurityMasterWriteRefusalEndpointsTests (61) | dotnet / core-ui-other | 20 s | 1.7% | |

CollateralExposureServiceTests (rank 4 on 11-25, 102 s) no longer appears in the top 15. Browser lane not re-measured this run; on 11-25 accounting-screen.test.tsx was the slowest file at 33 s.

## Attempts

| ID | Tests | Cause | Before | After | PR | State |
|---|---|---|---|---|---|---|
| slow-tests-001 | CollateralExposureServiceTests: PastCapacity, AtCapacity (pair), AtCapacityAcrossManyObservations, SnapshotCurrent_ReportsEveryRetainedExposure | Filled the 20,000-row window with one IngestBatch per row; each call copies and re-keys the whole window, so the fill is O(n^2). Fix: batched prefill of distinct observations to 200 rows short of the cap, then single-row deliveries across the cap. | CI 102 s; local class 80 s; local core-ui-other shard 305 s wall | local class 5 s; shard 267 s wall | https://github.com/rodoHasArrived/Meridian-main/pull/3787 | closed unmerged 2026-11-30 (Codex review failed to run; no human comment found) |
| slow-tests-002 | AtomicTaxLotJournalStoreTests: DisposalAllocation_ResultScopeAndSide... (24 scen.), DisposalHistory_CertifiesRetainedReplacementRecipient... (13), _CertifiesCarryDates... (8), _CertifiesEveryDeferralSecurity... (8), _CarriedHoldingPeriod... (8), ReferenceAuthority_...MixedCaseActivePositions (6), CorporateActionSuccessors_SeparateDeferral... (6), ShortOpeningAndPartialCover... (3), DisposalHistory_CertifiesAggregateMatchedQuantity... (4) | Each scenario builds its own freshly migrated schema (78 ledger + SM + asset-ops migrations, about 1.5 s of DDL) and shares nothing, but the loops ran the scenarios serially. Fix: test-only IndependentLedgerScenarios.RunAsync runs at most 3 at once, names failing scenarios, and leaves scenarios and assertions unchanged. | CI 167 s for the 9; local 229.6 s and 271.7 s (2 baselines); class local 12m35s and 14m51s | local 86.1 s (median of 10); class local 11m11s; expected CI about 62 s (about -105 s on the tax-lot process, about -60 s on integration-gate wall) | https://github.com/rodoHasArrived/Meridian-main/pull/3873 | draft, open |

## Not safely fixable

| Tests | Reason |
|---|---|
| (none recorded yet) | Candidates for later runs, not yet diagnosed: DesignerPaperRehearsalTests (61 s single test), ProjectReferenceGraphTests.ExpandingPropertyCycle (32 s), LayerBoundaryTests/WorkstationAbstractionsBoundaryTests (repeated project-graph walks), WorkstationEndpointsTests (host per test), SecurityMasterIdentifierRevisionMigrationTests.Upgrade_LargeBaseline (30 s), and the remaining AtomicTaxLotJournalStoreTests (about 1.5 s of per-test schema migration; a shared pre-migrated template would need a production or CI change). |

Possible coverage gap (not changed; the rest of the class was not run against it): none of the 9 converted tests, including DisposalHistory_CarriedHoldingPeriodRequiresImmediateSourceAndRecipientEvidence, caught the mutation of `> item.WindowDays` to `>=` at PostgresLedgerJournalStore.TaxLotHoldingPeriodEvidence.cs:83. Noted for test-quality. Also pre-existing from slow-tests-001: CollateralExposureServiceTests.AtCapacity_EvictsWholeObservationsRatherThanRows misses a row-trim mutation.

## Run log

- 2026-11-25 | first recorded run | main be2baba0 | Hosted TRX from run 45657856947 (every later main run was cancelled). Picked CollateralExposureServiceTests (O(n^2) fill). PR #3787 opened as a draft. Equivalence: snapshots identical element by element (temporary test). Stability: 20/20 class runs and 4/4 shard runs passed. Mutation checks: 2 of 3 mutations caught; the row-trim mutation is missed by the original test too. Product note for the owner: IngestBatch does O(n) work per delivery while holding the gate.
- 2026-12-01 | main 24073c9f | Hosted TRX from main run 46559888757 (verify-dotnet + integration-gate). slow-tests-001 PR #3787 closed unmerged on 11-30, so CollateralExposure was not reworked. No open flaky-fix PR. Picked AtomicTaxLotJournalStoreTests (39% of integration-gate test time; its process is the job's longer process by 64 s), specifically the 9 tests with serial scenario loops. PR #3873 opened as a draft. Equivalence: 197/197 pass with identical test names; the diff changes only the loop wrappers. Stability: 10/10 runs of the 9 tests, plus a full-class run concurrent with 385 other Storage integration tests. Mutation checks: 2 of 2 caught, with the failing scenarios named. Owner recommendations: none needed for this PR; consider a pre-migrated template database for ledger integration tests (CI/test-infra change).
