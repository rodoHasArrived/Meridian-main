# Recurring Opportunity Review (2026-12-03)

**Status:** prioritization input; not a governance decision and not a roadmap-status document
**Owner:** core-team
**Reviewed:** 2026-12-03
**Baseline:** `origin/main` at `9110e65f` (#3919)

> This document ranks opportunities. It does not move a roadmap row or certify a release. The
> roadmap registry (`docs/roadmap/README.md`, `docs/roadmap/data/*.yml`) stays authoritative.

## Prior reviews considered (2026-09-04 → 2026-12-03)

| Prior input | What it recommended | State now |
| --- | --- | --- |
| [Next-work determination 2026-11-01](../plans/next-work-determination-2026-11-01.md) | Delivery-system backlog closed; move to the product lane; `PRD-014` signing secrets are the sole human blocker | Product lane is moving fast (≈155 commits since 2026-11-01). `PRD-014` not re-checked here; unchanged argument, not repeated |
| [Value-proposition review 2026-11-01](value-proposition-review-2026-11-01.md) | Bond accrual has no production caller; browser-local lot record beside the ledger | Lot tracker now labelled "Browser only · not in ledger" (#3893); `W10-LOT-002` in progress. Not repeated |
| [Settings brainstorm 2026-11-16](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/settings-preferences-brainstorm-2026-11-16.md) | Server-side preferences, shared preference contract, profiles | Partly delivered via config review: cost/fill presets 1–4 (#3887, #3907, #3908, #3910), env overrides (#3871). Not repeated |
| 2026-11-29 agent-effectiveness review | Regen-at-push, PR size and overlap rules | Landed (#3834). Not repeated |
| 2026-12-01 full-product review, Phase 0 | Honest data-plane figures, WPF hygiene | Part 1/3 landed (#3893); WPF hygiene open (#3894) |
| Observability review (`performance-001`…`-008`) | Metric writers, P99, logging | Landed (#3855, #3882) |
| Review-step plan 2026-11 | Maker-checker and review dialog | Phase 0 slices landed (#3838, #3885, #3891, #3912) |
| Strategy/OMS brainstorm 2026-12-03 (open #3918) | Cross-provider data trust into Backtesting/Strategies/Execution/Risk; admission preview; risk-decision journal (G3); per-strategy data-degraded pause | Open, same day. **This review deliberately does not restate it**; overlaps are named below |
| [Reporting operating model 2026-09](reporting-operating-model-2026-09.md) | Promote browser-only reporting lifecycle axes into the shared seam | **Unchanged in code; new dependency pressure** (see R3) |

## Where this pass spent its attention

Commit volume over the last five weeks is concentrated in `Meridian.Ui*`, `Contracts`,
`Application`, `Wpf`, `Storage`, `Strategies`, `Backtesting`. This pass instead examined the
quiet projects: `Meridian.Risk` (no substantive change since before 2026-09), `Meridian.Audit`,
`Meridian.Workflow`, `Meridian.Mcp`, `Meridian.DataIntegration`, and the archive-integrity half of
`Meridian.Storage` — and the relationships between them and the newly active lanes.

## Recommendations

### R1 — One governed-action record before the next audit store is built (new, highest value)

**Evidence.**

- At least 15 separate audit, approval or attestation stores exist, among them the compliance
  `ImmutableAuditLogService` (`src/Meridian.Audit`), a second same-named in-memory class
  (`src/Meridian.Ui.Shared/Services/SensitiveActionGovernance.cs:76`), `AccountingAuditChain`,
  `IOperationsWorkflowAuditStore`, `JsonlReconciliationGovernanceAuditStore`,
  `PostgresReportingArtifactAuditStore`, `ReportingGovernanceAuditChain`,
  `ExecutionAuditTrailService`, `EtlAuditStore`, `SinglePrincipalAttestationStore`, and
  `IRiskControlAuditWriter`. On top of those come per-domain approval columns (banking,
  private capital, posting rules, corporate actions).
- The only cross-domain read, `AuditTrailExplorerService`
  (`src/Meridian.Ui.Shared/Services/AuditTrailExplorerService.cs:15-31`), merges three sources:
  execution audit, operations-continuity workflows and paper sessions. Compliance, accounting,
  reconciliation, reporting, payments, Security Master and strategy decisions are not in it.
- The November maker-checker and review-step work (#3885, #3891, #3912) records rationale per
  domain. `DecisionReviewDialog` persists nothing itself.
- DecisionTrace (#3915, merged 2026-12-02) holds records in an in-memory list capped at 10,000
  (`DesignerDecisionRecorder.cs:26,34`). `IStrategyDecisionTraceSource` has no consumer yet; the PR
  scopes it as a first slice.
- `src/Meridian.Audit`'s durable hash-chained log is written only by
  `POST /api/compliance/actions/evaluate`.
- `FundWorkflowCommandHandler` (`src/Meridian.Workflow`) is registered
  (`CommandServiceRegistration.cs:67`) but called only from tests. Close and approval flows each
  run their own status enum instead.

**Why now.** Three in-flight lanes are each about to add a store: DecisionTrace persistence (SF1
slice 2), the risk-decision journal (G3 in #3918), and Review-step Phase 1. An operator or auditor
asking "who approved this, why, and what did the system decide first" has to visit up to six
surfaces today. Every new store makes convergence more expensive.

**Proposal.**

- Define a minimal shared `GovernedActionRecord` contract in `Meridian.Contracts`: actor, role,
  subject URI, action, rationale, before/after digests, correlation id, and source store.
- Do not migrate the existing stores. Add one read-side adapter per store into
  `AuditTrailExplorerService`, starting with reconciliation governance, the reporting audit chain
  and payments.
- Land DecisionTrace slice 2 and G3 as writers of that contract rather than as new stores.
- Separately, decide whether `FundWorkflowCommandHandler` is adopted or retired. Today it is a
  built-but-unwired third approval model.

**Effort:** M for the contract and the first three adapters. **Roadmap fit:** supports
`W14-ATTEST-001`, `W13-STRAT-001` and `W5X-OEG-001` (operational evidence graph). Registering a
row is an owner decision.

### R2 — The WPF "Repair gaps" button calls an endpoint that does nothing (new; Phase-0 shaped)

**Evidence.**

- `POST /api/analytics/gaps/repair` (`src/Meridian.Ui.Shared/Endpoints/AnalyticsEndpoints.cs:37-46`)
  returns `queued = true` and "Gap repair has been queued for processing". It does no work and
  queues nothing.
- The WPF Advanced Analytics screen exposes it behind a request-and-confirm command pair
  (`AdvancedAnalyticsViewModel.cs:63-65`) through `AdvancedAnalyticsServiceBase.RepairGapsAsync`.
  That method reads `GapsAttempted` and `GapsRepaired` fields the endpoint never returns.
- Real remediation exists elsewhere: `AutoGapRemediationService`, `GapBackfillService`, and the
  browser's `remediateQualityGap` cell action.

**Why it outranks bigger items.** It is the exact defect class Phase 0 ("honest data-plane
basics", #3893) exists to remove: an operator confirms an action and gets a success message for
nothing. The change is small.

**Proposal.** Route the endpoint to the same remediation path the browser uses and return the real
counts. Otherwise answer 501 and hide the WPF command. Fold it into Phase 0 part 2 or 3.
**Effort:** S.

### R3 — Promote the reporting lifecycle axes into the shared seam (reconsidered; dependency changed)

**Previously recommended** in the 2026-09 reporting operating model (Section 2a; open decision
"whether the four axes are promoted, and on what schedule").

**What changed.**

- The WPF lane is now actively porting Reporting surfaces under `W8-WPF-PARITY-001`. The
  report-library, run-parameters and evidence-workbench rows in
  `docs/engineering/plans/wpf-web-ui-alignment-plan.md` are all "Partial".
- The four axes, change-since-review and gate policies still exist only in
  `src/Meridian.Ui/dashboard/src/lib/reporting-lifecycle.ts` and `report-change-since-review.ts`.
- The C# side still carries the single overloaded `ReportingRunStatus`.

Any further WPF Reporting parity work now has to re-implement the model client-side, which is the
client fork `CLAUDE.md` prohibits. Two and a half months ago this was hygiene; now it blocks a lane
that is in progress.

**Proposal.** Settle the `Revision` naming decision (Stage 0), then add a read-only shared
`ReportEditionStateDto` carrying the four axes. Have the browser consume it, retiring the TS
derivation behind a parity test, before WPF ports any lifecycle-bearing view. **Effort:** M.

### R4 — Archive deduplication: still yellow, now with a concrete write-path cause (existing item, new evidence)

`W1-DATA-DEDUP-001` is unchanged: `MaintenanceTaskType` has no deduplication member, and the
desktop task reports "no server-side implementation" (`ScheduledMaintenanceService.cs:532-536`).
New this pass:

- `JsonlBackfillBarWriter` (`src/Meridian.Storage/Backfill/JsonlBackfillBarWriter.cs:50-59`)
  appends without reading what the file already holds.
- A new backfill revision for the same date appends again.
- The only guard is `SkipExistingData`/`FillGapsOnly`, which defaults to true
  (`BackfillConfig.cs:39`). With it off, duplicates land permanently.
- The live-pipeline ledger keys on `Source`, so a backfilled bar and a live bar from different
  providers are never treated as duplicates of each other.
- `DataQualityService` counts duplicates into a quality score but removes nothing.

This matters more now than at registration: the strategy builder (#3867, #3889, #3905) and
walk-forward runs read these archives directly.

**Proposal.**

- Short term: refuse or warn on a backfill with `SkipExistingData=false` when the target partition
  is non-empty.
- Then implement the server dedup task keyed on (symbol, bar timestamp, granularity) with
  revision precedence, writing through the existing atomic-write path.

**Effort:** S + M. Kept below R1–R3 because the default configuration already avoids the common
case.

### R5 — Read-only MCP coverage for the new governed domains (new, lower priority)

`src/Meridian.Mcp` exposes 23 tools. Its only business-domain tools are for the ledger. There is
nothing for reconciliation breaks, close readiness, Number Passport, Security Master or strategy
runs, all of which now have stable shared read services. Thin read-only wrappers would let
assistant workflows answer "why is close blocked" or "where does this number come from" without
the browser. **Effort:** S per domain.

**Caution:** `apply_repo_edit` is the one mutating tool. New domain tools must stay read-only.

## Examined and deliberately not recommended

- **Pre-trade risk enforcement.** Despite no changes to `Meridian.Risk` since before September,
  every hosted submission path, including Robinhood (#3896–#3902), Alpaca, live strategy sessions,
  REST routes and escalation release, reaches the broker only through
  `OrderManagementSystem.cs:690`, after the validator at `:335-342`. Modifications re-run risk.
  The strategy builder is backtest-only, and the server preview never submits. The option
  multiplier is resolved, and stale marks are refused at the exposure provider.
  Residual gaps are real but low-ranked:
  - no per-strategy limits (in #3918's territory)
  - no FX for non-USD notional (rejected outright, so fail-closed)
  - the library (non-hosted) OMS composition treats the validator as optional unless
    `RequireProductionSafetyDependencies` is set
  - Robinhood relies on the generic kill-switch sweep and does not implement
    `IExplicitOrderCancellationGateway`

  None outranks R1–R4.
- **Unwired DataIntegration monitors** (`BadTickFilter`, `ClockSkewEstimator`, `SpreadMonitor`,
  `TimestampMonotonicityChecker`, `PriceContinuityChecker`, `MarketEventFilter`; and
  `BrokerStatementNormalizer` with no references at all). These are confirmed unwired, but #3918
  already proposes activating the data-quality family. They are listed for that lane rather than
  as a competing recommendation.
- **Corporate-action adjustment in backtests.** Adjustment exists (`CorporateActionAdjustmentService`)
  and #3919 closed the builder gap, so there is no action here.
- **`PRD-014` signing secrets.** Still the release blocker per the prior determination. Nothing new
  to add, so it is not repeated.

## What is genuinely new in this review

- **New:**
  - R1, the audit-store fragmentation measured at 15+ stores against a three-source explorer, and
    the timing argument that three in-flight lanes are about to add more
  - R2, the no-op gap-repair endpoint behind a confirmed WPF action
  - R5, MCP domain coverage
- **Existing item, new evidence:**
  - R4, the append-only backfill writer and source-keyed live dedup as the concrete duplicate path
  - the strategy builder as the new consumer that raises its stakes
- **Reconsidered because a dependency changed:** R3, where active WPF Reporting parity work turns
  a 2026-09 hygiene item into a blocker.
- **Status changes since prior reviews:**
  - Phase 0 part 1, maker-checker, regen-at-push, the observability fixes and cost/fill presets
    have all landed
  - the conflict and delivery-system backlog stays closed
- **Re-examined and found healthy:** pre-trade risk across the new Robinhood and strategy paths.

## Addendum — second pass, same day (`origin/main` at `4f1f35ec`)

A second scheduled run fired a few hours after this review merged (#3920). Four commits had landed
since the `9110e65f` baseline. Re-ranking five recommendations that are hours old would manufacture
novelty, so this addendum records only status changes, one correction, and one new finding from
projects neither pass had examined.

### Status changes since the first pass

| Item | Change |
| --- | --- |
| R2 (no-op WPF "Repair gaps") | **Being fixed in open PR #3922.** The endpoint runs a bounded backfill through `BackfillCoordinator`, reports per-symbol outcomes, and the view model sends the gap scope. Nothing to add. |
| R1, R3, R4 | **Picked up as a draft plan:** `docs/engineering/plans/platform-review-follow-ups-2026-12.md`, also in #3922. R1 and R4 match this review. For R3, see the scope note below. |
| "Pre-trade risk healthy" (examined section) | **Partly corrected by #3921.** The first pass checked that every route goes through the validator. It did not check what each rule computes. The enforced drawdown guardrail measured loss since inception, not drawdown from peak, so a book up 20% and then down 20% read about −4% and passed a 5% limit. #3921 now measures from a persisted high-water mark. The routing conclusion still stands; "healthy" overstated rule semantics. This pass read `PositionLimitRule`, `GrossExposureRule` and `SymbolConcentrationRule` and found no similar defect: working orders are reserved, notional uses the touch price, and unmeasurable orders are refused. The library `DrawdownCircuitBreaker` (`src/Meridian.Risk/Rules/DrawdownCircuitBreaker.cs`) still uses the inception formula, but its remarks say no host composes it. |
| Provider failover | #3923 now refuses failover for capability kinds with no explicit safety policy. This closes a latent risk the first pass did not raise. |

### R3 scope note: the plan narrows it

R3 asked for the four lifecycle axes, change-since-review and gate policies to move into the shared
seam. Plan §2 in #3922 instead targets `ReportingRunStatusProjection` and the run-list and delivery
shapes. Those are needed, but they are not the part WPF would have to re-implement. Materiality and
certification already have C# counterparts (`ReportingReviewMateriality.cs`,
`ReportingRunCertificationService.cs`). The two browser-only rule modules are:

- `src/Meridian.Ui/dashboard/src/lib/reporting-lifecycle.ts` (427 lines)
- `src/Meridian.Ui/dashboard/src/lib/report-change-since-review.ts` (278 lines)

Neither has a C# equivalent. Before slice 3 (WPF consumes the contracts), add them to the plan or
record that they are out of scope.

### N1 — The cash ladder never sees holdings in a hosted deployment (new)

**Evidence.**

- `PortfolioCashLadderReadService` takes an optional `IPortfolioHoldingsSource`
  (`src/Meridian.Ui.Shared/Services/PortfolioCashLadderReadService.cs:22,31`) and is registered
  with `TryAddSingleton` (`WorkstationServiceCollectionExtensions.cs:357`).
- No code registers an `IPortfolioHoldingsSource`. Without one, the ladder returns no positions and
  the notice "No authoritative holdings source is registered" (`:220-225`).
- The one implementation, `AccountBondHoldingsSource`
  (`src/Meridian.PortfolioRecords/Accounts/AccountBondHoldingsSource.cs`), is registered only as
  `IAccountBondHoldingsSource` (`BondWorkflowServiceRegistration.cs:41`). Its
  `IPortfolioHoldingsSource` overload throws `NotSupportedException` because it needs an account
  scope (`:20-22`).
- The query already has `FundAccountId`. The service rejects account scope as "not yet applied"
  because "the holdings source is not fund-account scoped" (`:86-94`).
- Account-scoped bond holdings are in production use by bond performance, risk and income planning
  (`src/Meridian.Instruments/FixedIncome/*`).

**Why it matters.** The cash ladder is the delivered first slice of the wave-8 cash-ladder blueprint.
The service, the account-scoped holdings and the account field on the query all exist, but they are
not connected, so the browser screen shows an honest but empty ladder. This fits the
activation-over-expansion doctrine: both halves are built and only the connection is missing.

**Proposal.** When `fundAccountId` is set, have the ladder read held quantities from
`IAccountBondHoldingsSource`. Keep the portfolio-wide path returning its notice until a portfolio
holdings source exists. Add a test that a custodian-snapshot bond position appears in the ladder
with its projection-run provenance. **Effort:** S–M. **Roadmap fit:** the wave-8 cash ladder; the
persisted-run phases stay separate.

### Smaller findings from the same sweep (not recommended on their own)

The pass covered Documents, LifecycleSupervisor, PortfolioRecords, Entities, ReferenceData,
Storage.Accounting and FSharp.Trading. All are wired into production code, and none contains a stub
reachable from an endpoint or screen. Minor items:

- `InMemoryFundStructureService` creates its own `FundStructurePolicyService` instead of using the
  one from DI (`InMemoryFundStructureService.cs:87`). The Postgres service injects it.
- `ISecurityReferenceTaxonomyCatalog` is never registered. Callers use the static `.Default`.
- `PromotionReadiness.isTerminal` (`src/Meridian.FSharp.Trading/PromotionReadiness.fs:6`) is called
  only from tests.

### What is genuinely new in this addendum

- **New:** N1, the cash ladder's unconnected holdings source.
- **Correction:** the first pass judged risk healthy from routing alone. A rule-semantics defect
  existed and was fixed the same day (#3921).
- **Status changes:**
  - R2 is being fixed in #3922.
  - R1, R3 and R4 now have a draft plan, but its R3 scope leaves out the lifecycle axes.
  - #3923 closed a latent failover risk.
- **Unchanged and not repeated:** R1's priority, R4 and R5.
