# Test gap ledger

## Run metadata

- Most recent attempt: 2026-12-06 (test-gap-002). Baseline main aa2e5c7a015f4d3a426eb4384935bdad73e83aa7.
- Review window: 2026-12-02 .. 2026-12-06 (merges after 0ec96ba0 through aa2e5c7a). Review completed.
- Blockers: none for access. Publication stopped by a confirmed production defect (test-gap-D001).
- Successful review boundary: aa2e5c7a.

Scheduled task: pick one recently merged change with weak test coverage, add scenario tests, open one draft `[test-gap]` PR.

## Attempts

| ID | Change / component covered | Related finding IDs | Date | Scenarios added | Outcome and PR | Current PR state |
|---|---|---|---|---|---|---|
| test-gap-001 | #3885 (0ec96ba0) payment maker-checker (`PaymentApproverSeparation`, `InMemoryBankingService.ApprovePaymentAsync`) and operator order reason (`ExecutionOrderMetadataPolicy.ReadOperatorRationale`, `JournalOrder.Rationale`, submit endpoint length limit) | none (first run; no other ledger flags this area) | 2026-12-02 | 31 cases: initiator case/padding cannot self-approve and payment stays Pending; initiator stored trimmed and `For()` matches; blank initiator is unknown and approvable; refused self-approval then independent approval keeps both operators; null/blank notes refused as input error; notes 1000 chars (padded) accepted, 1001 refused; cancelled approval no-op; 8 racing approvers produce 1 approval and 7 conflicts; rationale key casing, blank, trim, missing; journal replay projects trimmed reason or null; endpoint 400 over limit (both casings), at-limit passes to next gate, server-owned key reported before long reason | Draft PR https://github.com/rodoHasArrived/Meridian-main/pull/3911 (branch claude/friendly-dirac-5wcjtx). 26 + 88 targeted passed; affected areas 325 passed, 1 pre-existing skip | merged 2026-12-02 |
| test-gap-002 | #3884 (070fdd9c) reconciliation break adjusting journal: endpoint hold on resolve/sign-off until the linked journal posts (`ReconciliationBreakAdjustmentService.GetResolutionBlockerAsync`, `FindAdjustmentResolutionBlockerAsync`) | reconciliation-002 (break-to-journal link; partly addressed by #3884) | 2026-12-06 | Designed: resolve held while journal Draft/Submitted then allowed once Posted; sign-off held; bulk Resolve held with no partial effects; non-correction casework still allowed; prepare endpoint body/route mismatch and other-tenant break. Only a reproduction was run (not committed) | Production defect test-gap-D001 confirmed; no PR | n/a |

## Defects found

| ID | Description | Files | Status |
|---|---|---|---|
| (none) | No production defect reproduced in test-gap-001. | | |
| test-gap-D001 | Resolve hold for unposted adjusting journals is not enforced on the live resolve route. #3884 added the `FindAdjustmentResolutionBlockerAsync` check only to the retired mapper `MapReconciliationEndpoints` (WorkstationEndpoints.Reconciliation.cs:559), which is never mapped because `LegacyReconciliationEndpointMapEnabled` is false. The live `POST /api/workstation/reconciliation/break-queue/{breakId}/resolve` (WorkstationEndpoints.ReconciliationRegistration.cs:530, used by the browser via workstation-endpoints.ts:1835) has no check. Expected: 400 with "post it or reject it", and the break stays InReview. Actual: 200 Succeeded, the break is Resolved and ready-for-signoff, and BlockedOutputs (FinalReport, PeriodClose) are cleared. Consequence: a break can be closed out and the period close unblocked while the correcting journal is unposted (it can still be rejected). The single-case casework SignOff and bulk Resolve/SignOff paths do run the check (WorkstationEndpoints.ReconciliationCasework.cs:79,151), but they are untested. Reproduction: WorkstationEndpointsTests app + StatementReconciliationCaseworkHandoffService + ReconciliationBreakAdjustmentService (fake draft store); seed a break with FundProfileId and LedgerBookId; POST adjusting-journal (draft = Draft); POST review; POST resolve Status=Resolved; the break is Resolved. Ran against aa2e5c7a: 1 failed, as expected. | WorkstationEndpoints.ReconciliationRegistration.cs (resolve route); WorkstationEndpoints.Reconciliation.cs (dead copy); WorkstationEndpoints.ReconciliationBreakAdjustment.cs | open; fix not attempted |

Follow-up observation (not a defect): `PaymentApproverSeparation.IsInitiator` returns false when the approver is null or blank, so a direct service call with `ReviewedBy = null` passes separation on a payment with a recorded initiator. The HTTP endpoint always binds the authenticated user. Consider refusing a null approver in the service if non-HTTP callers appear. Files: src/Meridian.FinancialOperations/Banking/PaymentApproverSeparation.cs; InMemoryBankingService.cs; PostgresBankingService.cs.

## Open findings

| ID | Component | Missing scenario | Priority | Status |
|---|---|---|---|---|
| test-gap-F001 | Reconciliation break adjustment endpoints (#3884) | No endpoint tests: adjusting-journal POST (400/404/409, actor from session), sign-off held while the journal is pending, bulk Resolve held with no partial effects. Write them after test-gap-D001 is fixed, with the resolve-route reproduction as the regression test | high | open; blocked on D001 |
| test-gap-F002 | `GetResolutionBlockerAsync` statuses | Service theory covers only Draft/Submitted/Approved/Posted/Rejected. NeedsFix (blocks), Reversed/Rebooked/CloseLocked (do not block), unreadable link and missing draft are untested | medium | open |
| test-gap-Q001 | Domain question | Waive marks a break Resolved ("waived") but `ClaimsCorrection` does not hold Waive while an adjusting journal is pending. Should a pending adjustment block a waiver? Undecided, so not encoded in tests | low | open |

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

## Run log

- 2026-12-02 | main 0ec96ba0 | First recorded run (no prior `ledger/test-gap.md`). Reviewed merges 2026-11-18..2026-12-01. Opened test-gap-001 / PR #3911.
- 2026-12-06 | main aa2e5c7a | Reviewed merges 2026-12-02..2026-12-06. Selected #3884 break-adjustment hold. A reproduction confirmed defect test-gap-D001 (the live resolve route skips the hold), so no PR. PR #3911 (test-gap-001) merged.
