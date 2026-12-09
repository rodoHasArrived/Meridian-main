# Test gap ledger

## Run metadata

- Most recent attempt: 2026-12-09 (test-gap-005). Baseline main 1c39e1b0501207977f89752625feefe23d18cca7.
- Review window: 2026-12-08 .. 2026-12-09 (28 first-parent merges after 4ec393f6 through 1c39e1b0, #4039..#4092). Review completed.
- Blockers: none. GitHub MCP server failed to connect; `gh api` used instead. Pre-push regen needs root `npm ci` (for `@viz-js/viz`) before `buildctl.py regen --fix`; the optional UML render step fails without Docker (harmless). Clone is shallow: `git fetch --shallow-since=<date> origin main` before diffing against the last boundary.
- Successful review boundary: 1c39e1b0.
- Env note (2026-12-09): full Meridian.Tests run without a category filter has 6 Docker-backed Postgres tests that fail here (no Docker); they are environmental.

Scheduled task: pick one recently merged change with weak test coverage, add scenario tests, open one draft `[test-gap]` PR.

## Attempts

| ID | Change / component covered | Related finding IDs | Date | Scenarios added | Outcome and PR | Current PR state |
|---|---|---|---|---|---|---|
| test-gap-001 | #3885 (0ec96ba0) payment maker-checker (`PaymentApproverSeparation`, `InMemoryBankingService.ApprovePaymentAsync`) and operator order reason (`ExecutionOrderMetadataPolicy.ReadOperatorRationale`, `JournalOrder.Rationale`, submit endpoint length limit) | none (first run; no other ledger flags this area) | 2026-12-02 | 31 cases: initiator case/padding cannot self-approve and payment stays Pending; initiator stored trimmed and `For()` matches; blank initiator is unknown and approvable; refused self-approval then independent approval keeps both operators; null/blank notes refused as input error; notes 1000 chars (padded) accepted, 1001 refused; cancelled approval no-op; 8 racing approvers produce 1 approval and 7 conflicts; rationale key casing, blank, trim, missing; journal replay projects trimmed reason or null; endpoint 400 over limit (both casings), at-limit passes to next gate, server-owned key reported before long reason | Draft PR https://github.com/rodoHasArrived/Meridian-main/pull/3911 (branch claude/friendly-dirac-5wcjtx). 26 + 88 targeted passed; affected areas 325 passed, 1 pre-existing skip | merged 2026-12-02 |
| test-gap-002 | #3884 (070fdd9c) reconciliation break adjusting journal: endpoint hold on resolve/sign-off until the linked journal posts (`ReconciliationBreakAdjustmentService.GetResolutionBlockerAsync`, `FindAdjustmentResolutionBlockerAsync`) | reconciliation-002 (break-to-journal link; partly addressed by #3884) | 2026-12-06 | Designed: resolve held while journal Draft/Submitted then allowed once Posted; sign-off held; bulk Resolve held with no partial effects; non-correction casework still allowed; prepare endpoint body/route mismatch and other-tenant break. Only a reproduction was run (not committed) | Production defect test-gap-D001 confirmed; no PR | n/a |
| test-gap-003 | #3970 (7dad0993) paper stock splits (`PaperTradingPortfolio.ApplyStockSplit`, `PaperPosition.RescaleLots`, `RecordSplitAsync` durable path, `PaperStockSplitService` sweep) | none | 2026-12-07 | 4 scenarios: 3-for-1 on two lots then FIFO sale realizes $6,000 against the oldest split-adjusted lot (also after restart); split of a short triples shares owed, cover realizes the true gain; 1-for-4 reverse split consolidates without moving cash or value; sweep applies a Security Master ReverseStockSplit once | Draft PR https://github.com/rodoHasArrived/Meridian-main/pull/3977 (branch ccr-c4b202f0-4vjz8m, head 8dd0c30e). 4/4 focused (3 repeats); Meridian.Execution.Tests 1700 passed; hosted CI green | merged 2026-12-07 |
| test-gap-004 | #3884 + #3971 (e2f1580b) adjusting-journal hold on casework SignOff and bulk execute (`ClaimsCorrection`, `FindAdjustmentResolutionBlockerAsync` in WorkstationEndpoints.ReconciliationCasework.cs) and the adjusting-journal POST route | test-gap-F001 (now covered), test-gap-D001 (fixed in #3971) | 2026-12-08 | 3 endpoint scenarios: bulk Resolve of 2 breaks refused 409 while one journal is Submitted, neither moves (version, resolver, no BulkAction audit, PeriodClose still blocked), both resolve as ops-user after posting; SignOff held (409) on a break resolved while its journal was Approved, then signed off by an independent signer after posting; adjusting-journal route prepares one balanced 25.00 USD draft as the session operator, retry returns same draft (1 save, 1 link), body/route mismatch 400, other-tenant break 404 with no journal | Draft PR https://github.com/rodoHasArrived/Meridian-main/pull/4071 (branch ccr-c4b202f0-gspoew, head 147aee1b). 3/3 focused (4 runs); Meridian.Tests 33312 passed, 6 skipped | merged 2026-12-08 (hosted CI green) |
| test-gap-005 | #4077 (cd838551) three-way recon broker capture: only a broker-reported zero margin debit confirms cash-only (`ThreeWayReconciliationSourceReader.CaptureAsync`, `MarginBalance is not 0m`) | none | 2026-12-09 | 3 scenarios, all three sources agreeing (999 USD cash, 10 TEST at 1,000 cost): broker margin debit null, then 250: run Blocked, broker coverage Blocked, all 6 broker comparisons withheld, FillCoverageComplete false, ledger-vs-OMS Matched, Critical case queued; explicit 0 debit Matched (control) | Draft PR https://github.com/rodoHasArrived/Meridian-main/pull/4096 (branch ccr-c4b202f0-rscxev, head 2820e0e2). Focused 6/6 x3; Meridian.Tests 34542 passed, 1063 skipped, 6 Docker-only failures | open (draft) |

## Defects found

| ID | Description | Files | Status |
|---|---|---|---|
| (none) | No production defect reproduced in test-gap-001. | | |
| test-gap-D001 | Resolve hold for unposted adjusting journals is not enforced on the live resolve route. #3884 added the `FindAdjustmentResolutionBlockerAsync` check only to the retired mapper `MapReconciliationEndpoints` (WorkstationEndpoints.Reconciliation.cs:559), which is never mapped because `LegacyReconciliationEndpointMapEnabled` is false. The live `POST /api/workstation/reconciliation/break-queue/{breakId}/resolve` (WorkstationEndpoints.ReconciliationRegistration.cs:530, used by the browser via workstation-endpoints.ts:1835) has no check. Expected: 400 with "post it or reject it", and the break stays InReview. Actual: 200 Succeeded, the break is Resolved and ready-for-signoff, and BlockedOutputs (FinalReport, PeriodClose) are cleared. Consequence: a break can be closed out and the period close unblocked while the correcting journal is unposted (it can still be rejected). The single-case casework SignOff and bulk Resolve/SignOff paths do run the check (WorkstationEndpoints.ReconciliationCasework.cs:79,151), but they are untested. Reproduction: WorkstationEndpointsTests app + StatementReconciliationCaseworkHandoffService + ReconciliationBreakAdjustmentService (fake draft store); seed a break with FundProfileId and LedgerBookId; POST adjusting-journal (draft = Draft); POST review; POST resolve Status=Resolved; the break is Resolved. Ran against aa2e5c7a: 1 failed, as expected. | WorkstationEndpoints.ReconciliationRegistration.cs (resolve route); WorkstationEndpoints.Reconciliation.cs (dead copy); WorkstationEndpoints.ReconciliationBreakAdjustment.cs | fixed in #3971 (merged 2026-12-07) with a resolve-route regression test |

Follow-up observation (not a defect): `PaymentApproverSeparation.IsInitiator` returns false when the approver is null or blank, so a direct service call with `ReviewedBy = null` passes separation on a payment with a recorded initiator. The HTTP endpoint always binds the authenticated user. Consider refusing a null approver in the service if non-HTTP callers appear. Files: src/Meridian.FinancialOperations/Banking/PaymentApproverSeparation.cs; InMemoryBankingService.cs; PostgresBankingService.cs.

## Open findings

| ID | Component | Missing scenario | Priority | Status |
|---|---|---|---|---|
| test-gap-F001 | Reconciliation break adjustment endpoints (#3884) | Resolve/waive covered by #3971; sign-off, bulk resolve and adjusting-journal route covered by test-gap-004 (PR #4071) | high | closed (PR #4071 merged 2026-12-08) |
| test-gap-F004 | Operations-continuity resolve route (`WorkstationEndpoints.OperationsRegistration.cs` ~line 775) | Also runs the adjusting-journal hold (blank/Resolved/Waived held, Superseded not) but has no endpoint test. Needs `IOperationsContinuityWorkflowService` composition in the test app | medium | open |
| test-gap-Q003 | Domain question | Bulk **dry run** of Resolve/SignOff/Waive is also refused 409 while a journal is pending (the hold ignores DryRun). Is refusing a preview intended, or should the preview report the held case per row? Not encoded in tests | low | open |
| test-gap-F003 | Paper stock splits (#3970) | Still untested: multi-account split isolation (split recorded for one account leaves another account's same-symbol position alone); fill stamped exactly at ex-date midnight (replay applies fills first on a tie); split on an option/futures position is refused | low | open |
| test-gap-Q002 | Domain question | A reverse split leaving a fractional share (105 sh 1-for-4 = 26.25) keeps the decimal fraction; `IPosition.Quantity` is long. Cash-in-lieu for paper sessions is undecided, so not encoded | low | open |
| test-gap-Q004 | Domain question (#4077) | `AccountingPositionSnapshotCaptureService` records an unreported margin debit as 0 "pending a decision"; the stored snapshot has no not-reported state. Not encoded in tests | medium | open |
| test-gap-F005 | Security Master cash flows (#4085) | Swap legs: `StructuredCashFlowTermsResolver.ReadLeg` reads no capRate/floorRate and the swap leg schema declares none, so the new SM_SWAP_LEG_FLOOR_ABOVE_CAP warning checks fields the cash-flow walk ignores, and the legacy-walk `InvertedCapFloor` blocker (SecurityMasterCashFlowService.cs ~809) appears reachable only for an undeclared floating Bond with resolvable cap/floor units (Bond has no record rateUnit). No test references `InvertedCapFloor`. Confirm whether swap-leg collars are meant to be supported | low | open (static analysis) |
| test-gap-Q001 | Domain question | Waiver hold: decided in #3971 (Waive is held; Superseded is not) and tested there | low | closed |

## Candidates deferred

| Change | Reason |
|---|---|
| #3885 Postgres path (`PostgresBankingStore` atomic separation re-check, migration 005) | Needs the integration PostgreSQL database; `PostgresBankingIntegrityTests` already adds some coverage |
| #3910 (36063f97) paper sessions record resolved cost rates | 84-line `PaperSessionCostRatesTests` came with it; lower consequence |
| #3841 (a3a0e618) Security Master refuses mixed-currency cash-flow legs | 97 lines of `SecurityMasterCashFlowServiceTests` came with it |
| #3896 (96003059) Robinhood fill polling/recovery | 800-line polling test suite came with it |
| #3889 / #3905 strategy builder ledger, sweeps, walk-forward | Tests came with them (`ComposedStrategyLedgerTests`, endpoint tests); re-check gaps on a later run |
| #3884 dividend pay-date settlement (`DividendSettlementEventProducer`) | 9 producer tests, including accrual-plus-settlement conservation. Remaining small gaps: a rejected or reversed withholding settles gross; pay date equal to the window bounds |
| #3921 drawdown high-water mark | 11 composition tests (peak, restart, reset, corrupt file, equity basis). Remaining: negative-peak file, reset below starting capital |
| #3936 / #3943 margin and collateral per currency, financing costs | Tests came with them (62, 76 and 652 lines) |
| #3912 maker-checker for rule promotions and commitments | Endpoint and Postgres tests came with it; close to test-gap-001's area |
| #3862 Number Passport slice 2 | Came with resolver, statement-control and WPF tests |
| #3970 other parts (cross-checked marks, store maker-checker, chart enforcement, Postgres break queue, lot plan proposer) | Tests came with them (130, 31, 60, 334, 184 lines). Postgres store needs the integration database |
| #3967 order-book fill-or-kill | 69-line test came with a 13-line fix |
| #3954 account permissions at order admission | 300 lines of tests across 15 files; re-check unauthorized-side-effect gaps later |
| #3966 cash in transit / servicer statements applied once | 1939 lines of tests came with it; large surface, consider a later run |
| #3953 historical security valuation (effective vs recorded terms) | 271 lines of tests came with a 91-line change |
| #3928 Plaid transfers fail closed | 1367 lines of tests came with it |
| #4029 currency minor-unit rounding, cross-currency recon refusal | Tests came with it (CurrencyMinorUnits, capital call plan, accounting event, journal producer) |
| #3985 unit dealing on complete valuation, largest-remainder allocation, sleeve reservations | 613 lines of tests came with it |
| #4022 percent-of-par marks, bounded yields, exact loan amounts | Tests across 7 files came with it |
| #3986 loan obligation fulfillment | 352+ lines of tests came with it |
| #4085 inverted collars / stale edit approval | Declared bond path and approval staleness tested in the PR (BondCanonicalProjectionTests, ApprovalStaleness); legacy-walk remainder recorded as test-gap-F005 |
| #4042 trial balance file exchange | 17 parser + 13 service/endpoint tests came with it (balance, currencies, revisions, round-trip, restart) |
| #4077 BorrowFeeChecker, margin loan in PositionReconciliationService | Tests came with it (FinancingCostReadServiceTests, BrokerAccountingReconciliationTests); three-way remainder covered by test-gap-005 |
| #4056 backfill quota commitments; #4092 Alpaca admission; #4062 LEAN fee schedules / cross-engine; #4060 QLNet checks; #4049 retention | Each came with substantial tests (183, 408, 189+152, 600+, 312 lines); re-check on a later run |
| #4001 governed statement tolerance profiles; #4005/#4016 multi-book compare; #4026 accounting rule versions | Large Level 2 merges with their own tests; re-check for impact-preview and book-isolation gaps on a later run |

## Run log

- 2026-12-02 | main 0ec96ba0 | First recorded run (no prior `ledger/test-gap.md`). Reviewed merges 2026-11-18..2026-12-01. Opened test-gap-001 / PR #3911.
- 2026-12-06 | main aa2e5c7a | Reviewed merges 2026-12-02..2026-12-06. Selected #3884 break-adjustment hold. A reproduction confirmed defect test-gap-D001 (the live resolve route skips the hold), so no PR. PR #3911 (test-gap-001) merged.
- 2026-12-07 | main 54e84ed1 | Reviewed merges 2026-12-06..2026-12-07. Selected #3970 paper stock splits (lot-level economics). Opened test-gap-003 / draft PR #3977. D001 still open (fix in PR #3971).
- 2026-12-08 | main 4ec393f6 | Reviewed merges 2026-12-07..2026-12-08. D001 fixed by #3971, unblocking F001. Selected F001 remainder (sign-off, bulk resolve, adjusting-journal route). Opened test-gap-004 / draft PR #4071. PR #3977 merged.
- 2026-12-09 | main 1c39e1b0 | Reviewed merges 2026-12-08..2026-12-09. #4085 legacy collar path judged practically unreachable (F005). Selected #4077 three-way margin-debit coverage. Opened test-gap-005 / draft PR #4096. PR #4071 merged earlier.
