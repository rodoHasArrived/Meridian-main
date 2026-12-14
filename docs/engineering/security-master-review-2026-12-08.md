# Security Master Review — 2026-12-08

Baseline: `origin/main` @ `83fe2883`. Follow-up to
[the 2026-08-13 architecture audit](security-master-architecture-audit-2026-08-13.md). The method was
static source tracing of representative financial scenarios, run as four independent passes
(identity, revision binding, readiness, temporal/recovery). Each finding below was then re-checked
against source by hand. Unit tests were run, but Postgres-backed tests were not (no Docker in the
review container).

## Status of the 2026-08-13 findings

| Finding | Status at `83fe2883` | Evidence |
| --- | --- | --- |
| R3 factor schedule was free text | Resolved: typed `FactorScheduleEntry` | `SecurityMaster.fs:351,383-384` |
| R7 `InvestmentFund` had no validator | Resolved: a validation module exists | `Validation/Modules/InvestmentFundAssetValidationModule.cs` |
| R1 profile-backed special case | Still present, now documented and patch-aware | `SecurityMasterService.cs:1405-1460` |
| R5/R6 provenance, operator overrides | Field-level `SecurityFieldProvenance` contract exists | `SecurityMasterProvenance.cs` |

## Scenario findings

| Scenario | Demonstrated behavior | Gap |
| --- | --- | --- |
| Floating instrument with floor above cap | Bond analytics (`InvalidRateBounds`) and the contractual engine (`ContractualCashFlowEngine.cs:158`) refuse it. The cash-flow projection's two other paths did not: they clamp to the cap and then the floor, so every coupon paid the floor and the cap was silently discarded. No validator flagged it. | **Fixed in this change** |
| Approval of a field edit whose canonical field changed after drafting | The stale check ran only at publish (`ApprovedFieldEditCanonicalMergeHandler.EnsureProposalIsNotStale`). Approval succeeded and irreversibly approved the workflow gate, leaving the revision Approved but unpublishable. | **Fixed in this change** |
| Fixed or floating leg with a missing rate | Guarded by `IsLegRateMissing`. The `?? 0m` fallbacks in `ResolveLegAnnualRate` cannot be reached. | None |
| Identifier reused after retirement | As-of resolution filters on validity windows (`PostgresSecurityMasterStore.cs:300-331`). An overlapping reuse across two securities is accepted at write time and recorded only as an open `IdentifierAmbiguity` conflict. | Deferred |
| Same ticker on two venues | The canonical path reports `Ambiguous`. The provider-scoped path (`GetByIdentifierAsync`) takes the first match (`limit 1`, ordered by `security_id`). | Deferred |
| Merger successor redirect as of a past date | `FollowMergeRedirectAsync` takes no date and redirects based on today's status. | Deferred |
| Downstream revision binding | Only cash-flow receipts embed the security version. Ledger amortization metadata, backtests, QuantScript, risk and execution retain none. Impact preview matches ledger books by fund, not by the version used. | Deferred (largest strategic gap) |
| Per-security readiness by workflow | `SecurityMasterOperationalReadinessService` is per asset class and has no `SecurityId`. Accounting, backtesting and execution re-derive eligibility with ad hoc exceptions. | Deferred |
| Bulk CSV import rerun | A new `SecurityId` is minted per row, so on rerun already-imported rows surface as Failed (unique-index violation), not Skipped. No durable partial-run record. | Deferred |
| Revision diff | No field-by-field revision comparison; only cash-flow diffs. The terms timeline is not exposed over HTTP. | Deferred |

## Opportunity portfolio (ranked)

1. **Now — refuse inverted rate collars everywhere** (implemented).
2. **Now — bind approval to the canonical base the reviewer saw** (implemented).
3. **Next — retain the Security Master version in downstream results.** Add `securityVersion` to
   amortization ledger metadata and backtest input evidence. Then let impact preview narrow
   affected books and runs by version instead of by fund. This is the highest strategic value
   and spans Ledger, Backtesting and Application, so it needs its own PR.
4. **Next — per-security, per-workflow readiness.** One contract that returns missing facts by
   workflow (cash flow, accrual and amortization, valuation, research, execution) at a named
   revision. It would replace the ad hoc throws in `OpenLotAmortization`, `BondIncomeCalculator`
   and `CanonicalBacktestActions`. This is not trading permission.
5. **Next — refuse a cross-security overlapping identifier window at write time.** This
   would replace the current accept-then-flag behavior for identifier kinds that must be unique.
   It needs a decision on ticker scope (venue/MIC), so it is blocked on that domain decision.
6. **Later — make the provider-scoped lookup ambiguity-aware** and give merge redirects an as-of date.
7. **Later — make import reruns idempotent** with a natural key per row and a durable partial-run record.
8. **Later — add a revision field diff and expose the terms timeline over HTTP.**
9. **Experiment — DirectLoan floor, cap and commitment terms.** The schema carries none (see
   `DirectLoanAssetValidationModule` remarks), so SOFR-floor loans cannot be represented. This
   needs a terms-version bump through the F# DU, codec and upcaster chain.

**Leave unchanged:** the identifier normalization and check-digit layer, the event-sourced
revision lifecycle, the rate-unit governance (an undeclared unit blocks rather than infers), and
the table-driven classification and validator registry.

## Implemented in this change

| Item | Change | Tests |
| --- | --- | --- |
| Inverted collar: validation | `SM_BOND_FLOOR_ABOVE_CAP` (Bond `floorRate`/`capRate`) and `SM_SWAP_LEG_FLOOR_ABOVE_CAP` (per swap leg). Both are Warnings while existing records are measured, matching the other recent economic rules. `NumericOrderRule` gained an optional severity, and existing callers stay Error. | `DirectLoanAndSwapEconomicRuleTests` (inverted, equal, collar, floor-only) |
| Inverted collar: projection | `SecurityMasterCashFlowService.ResolveLegAnnualRate` and the declared floating bond leg now refuse with blocker code `InvertedCapFloor` / a blocked reason, after both bounds are normalized to fractions. Equal bounds remain valid. | `BondCanonicalProjectionTests.CanonicalFloatingCoupon_WithAnInvertedCollar_*`: the control projects 2.5 (4% fixing + 100bp, semi-annual on 100). The inverted case blocks, and it failed with the fix reverted. |
| Approval-time stale proposal | `ApproveRevisionCoreAsync` calls `EnsureRevisionBaseIsCurrentAsync` before the irreversible gate decision. It uses the same comparison as publish, so a version change that leaves the proposed field unchanged still approves. The route already maps `StaleFieldProposalException` to 409. | `SecurityMasterWorkbenchCommandServiceTests.Approve_*` (refused before gate, stays Submitted; unchanged field still approves) |

The swap-leg engine refusal cannot currently be reached through the service. Swap legs block
earlier because per-leg rate units cannot yet be declared (`ForwardCurveCashFlowTests`), so that
refusal is defensive until they can.
