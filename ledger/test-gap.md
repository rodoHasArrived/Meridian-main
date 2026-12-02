# Test gap ledger

Scheduled task: pick one recently merged change with weak test coverage, add scenario tests, open one draft `[test-gap]` PR.

## Attempts

| ID | Change / component covered | Related finding IDs | Date | Scenarios added | Outcome and PR | Current PR state |
|---|---|---|---|---|---|---|
| test-gap-001 | #3885 (0ec96ba0) payment maker-checker (`PaymentApproverSeparation`, `InMemoryBankingService.ApprovePaymentAsync`) and operator order reason (`ExecutionOrderMetadataPolicy.ReadOperatorRationale`, `JournalOrder.Rationale`, submit endpoint length limit) | none (first run; no other ledger flags this area) | 2026-12-02 | 31 cases: initiator case/padding cannot self-approve and payment stays Pending; initiator stored trimmed and `For()` matches; blank initiator is unknown and approvable; refused self-approval then independent approval keeps both operators; null/blank notes refused as input error; notes 1000 chars (padded) accepted, 1001 refused; cancelled approval no-op; 8 racing approvers produce 1 approval and 7 conflicts; rationale key casing, blank, trim, missing; journal replay projects trimmed reason or null; endpoint 400 over limit (both casings), at-limit passes to next gate, server-owned key reported before long reason | Draft PR https://github.com/rodoHasArrived/Meridian-main/pull/3911 (branch claude/friendly-dirac-5wcjtx). 26 + 88 targeted passed; affected areas 325 passed, 1 pre-existing skip | open (draft) |

## Defects found

| ID | Description | Files | Status |
|---|---|---|---|
| (none) | No production defect reproduced in test-gap-001. | | |

Follow-up observation (not a defect): `PaymentApproverSeparation.IsInitiator` returns false when the approver is null or blank, so a direct service call with `ReviewedBy = null` passes separation on a payment with a recorded initiator. The HTTP endpoint always binds the authenticated user. Consider refusing a null approver in the service if non-HTTP callers appear. Files: src/Meridian.FinancialOperations/Banking/PaymentApproverSeparation.cs; InMemoryBankingService.cs; PostgresBankingService.cs.

## Candidates deferred

| Change | Reason |
|---|---|
| #3885 Postgres path (`PostgresBankingStore` atomic separation re-check, migration 005) | Needs the integration PostgreSQL database; `PostgresBankingIntegrityTests` already adds some coverage |
| #3910 (36063f97) paper sessions record resolved cost rates | 84-line `PaperSessionCostRatesTests` came with it; lower consequence |
| #3841 (a3a0e618) Security Master refuses mixed-currency cash-flow legs | 97 lines of `SecurityMasterCashFlowServiceTests` came with it |
| #3896 (96003059) Robinhood fill polling/recovery | 800-line polling test suite came with it |
| #3889 / #3905 strategy builder ledger, sweeps, walk-forward | Tests came with them (`ComposedStrategyLedgerTests`, endpoint tests); re-check gaps on a later run |
| #3862 Number Passport slice 2 | Came with resolver, statement-control and WPF tests |

## Run log

- 2026-12-02 | main 0ec96ba0 | First recorded run (no prior `ledger/test-gap.md`). Reviewed merges 2026-11-18..2026-12-01. Opened test-gap-001 / PR #3911.
