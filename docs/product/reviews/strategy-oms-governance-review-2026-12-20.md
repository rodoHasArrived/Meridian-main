# Strategy, Order Management & Governed Execution Review (2026-12-20)

**Status:** review record and prioritization input; not a governance decision and not a roadmap-status document
**Owner:** core-team
**Reviewed:** 2026-12-20
**Baseline:** `origin/main` at `4e42bf11` (#4460)
**Related direction:** `W13-STRAT-001`, `W13-OMS-001`, `W9-SAFETY-007`

> This document records what a source review found, what was implemented alongside it, and what
> is left. It does not move a roadmap row. The roadmap registry (`docs/roadmap/README.md`,
> `docs/roadmap/data/*.yml`) stays authoritative. File anchors may drift.

It follows the [2026-12-06 review](strategy-oms-governance-review-2026-12-06.md) and keeps its idea
numbers (F = formulation, O = orders, G = governed execution).

## What changed since the 2026-12-06 review

| Idea | State at `4e42bf11` | Evidence |
|---|---|---|
| F3 provider-pinned replay and comparison | Built (#3965). | `StrategyBuilderResearchService.Providers.cs`, `provider-sensitivity` route. |
| Decision price and implementation shortfall | Built (#4353). | `OrderRequest.DecisionReference`, `ExecutionJournal.ExecutionQuality.cs`, `StrategyRunParityService.CompareCostAsync`. |
| Arrival reference, authority and session TCA on Trading | Built. | `trading-screen.paper-session-tca.tsx`, `trading-screen.execution-quality.tsx`. |
| F4 run comparison against a baseline | Built (#4460). | `StrategyRunComparisonService`. |
| F5 hypothesis fields | Built as a separate versioned thesis record. Readiness checks only that one exists. | `StrategyBuilderThesis`, `StrategyBuilderEvidenceService.SaveThesisAsync`. |
| Retained builder runs with a fingerprint | Partly built: evidence is retained per saved definition on request, with definition revision and economic fingerprint. Ad-hoc runs are not retained and the sweep's trial count is still typed in. | `StrategyBuilderEvidenceStore`, `StrategyBuilderSweepRequest.PriorTrials`. |
| Placebo test | Was not built. **Built here.** | No placebo, permutation or Monte Carlo code existed in `src`. |
| Benchmark-relative figures | Not built. The only comparison is the rules-off baseline. | `StrategyBuilderThesis.Benchmark` is free text. |
| Per-item promotion readiness | Was not built for a draft approval. **Built here.** | `PromotionEvaluationResult.BlockingReasons` is a flat list; checklist and evidence were checked only inside `ApproveAsync`. |
| O3 list orders that need recovery | Was a count only. **Built here** as a per-order read. | `LiveBrokeragePortfolioSyncService` used `GetRecoveryOrders(...).Count > 0`. |
| G3 risk-decision journal | Partly built: refusals, escalations and warnings are audit entries. A clean approval retains no record of which rules passed. | `OrderAuditMetadata.BuildRiskDecisionAuditMetadata` returns null without violations. |
| G1 data-degraded pause, G2 strategy × rule headroom, G4 drift monitor, kill-switch drill | Not built. | `StrategyLifecycleManager.PauseAsync` has one production caller, the operator endpoint. |
| Unused `Execution/Allocation` | Still has no caller outside its tests; #4457 (open) removes unwired execution duplicates. | `tests/Meridian.Tests/Execution/Enhancements/AllocationEngineTests.cs`. |

One confirmed defect the earlier reviews did not have:

- **The browser could not approve a Paper -> Live promotion.** The server requires fifteen
  checklist items for a live target. The browser kept its own copy of the list with fourteen:
  `PAPER_EXECUTION_MODEL_REVIEWED` was missing from
  `trading-screen.promotion-evidence.ts`. The browser sends that list as the acknowledged
  checklist, so every live approval it sent was refused with "Promotion approval checklist is
  incomplete", and each refusal was retained as a blocked-promotion audit entry. The screen could
  not tell the reviewer which item was missing because it did not know the item existed.

## Investment lifecycle at this baseline

| Stage | Owner of authoritative state | State |
|---|---|---|
| Hypothesis | `StrategyBuilderEvidenceStore` (thesis revisions) | Recorded per saved definition; the falsification criterion is quoted, never tested. |
| Data discovery and quality | storage catalog, data-quality monitors | Coverage and source mix reach a run; a run can be compared across sources. |
| Formulation and versioning | `StrategyDefinitionStore`, `StrategyArtifact` | Works; builder and Designer identities still separate. |
| Backtest and validation | `BacktestEngine` | Works. Sweep, walk-forward, cost ladder, selection evidence, overfitting estimate, periods, combination, and now random-timing comparison. |
| Portfolio construction | none | Research-only combination study. No shared cash pool, no portfolio proposal. |
| Approval and promotion | `PromotionService`, `IPromotionRecordStore` | Works, single route Backtest → Paper → Live. A draft can now be checked item by item before it is decided. |
| Signal to order intent | `LiveStrategyRunSession`, `OrderIntent` | Works; decision price retained on the order. |
| Sizing, validation, routing | `OrderAdmissionPolicy`, `CompositeRiskValidator` | Works, with preview. Passed-rule values are not retained. |
| Execution, fills, reconciliation | `ExecutionJournal`, brokerage recovery journal | Works. Orders with an unknown broker outcome are now listed individually. |
| Accounting and results | ledger, canonical fill handoff | Works for supported assets. |
| Attribution and review | `StrategyRunReadService`, execution quality | Per run; assumed against measured cost per run, on request. |
| Revision, suspension, retirement | lifecycle endpoints | Operator-driven; approvals are re-checked at launch and at order time. |

## Implemented with this review

Three items, one in each area. They share a theme: each replaces a one-line verdict with the
evidence under it, at a point where a person decides something. None moves money, routes an
order, records a decision or grants authority.

1. **Random-timing comparison** (`POST /api/workstation/strategy/builder/placebo`, "Placebo"
   tab). Takes a backtest's closed trades and asks what the same instruments, sides, leg weights
   and holding lengths earned when entered on random dates in the same window. Both the actual
   trades and the random ones are priced close to close over the sessions the position was held,
   starting the session after each decision, gross of costs, so they are compared on one basis
   (this is not the run's own return per trade at its fills, which is shown beside it). It reports the actual mean trade return, the random-timing distribution, the
   difference (what timing added beyond drift), and a one-sided, add-one-corrected share of random
   draws that did at least as well. Fixed seed, so a result reproduces. It records nothing.
2. **Approval readiness** (`POST /api/promotion/readiness`, Trading promotion gate). Runs the
   approval's own checks over a draft and reports every gate and every checklist item, instead of
   the first refusal. Corrects the browser's live checklist and adds a test that fails when the
   browser and server lists differ.
3. **Orders awaiting broker evidence** (Brokerage recovery panel, on the existing readiness read).
   Lists each retained order whose broker outcome is not established: local and broker identity,
   the open question, the fill booked here and the unconfirmed quantity.

What these deliberately do not do:

- The random-timing comparison is evidence about past timing in one sample. It ignores capital
  limits, overlapping positions and costs, treats trades as independent, and does not correct for
  the number of rule variants tried; the sweep's selection evidence does that. It is not offered
  as a retained evidence kind and does not feed promotion readiness.
- For a live target the approval check answers only a caller who could make the approval; it
  would otherwise tell a reader about another account's overrides and broker connection.
- A ready approval check is not an approval and is not retained. The approval runs every check
  again. The approval path was not rewritten to call the readiness read; the two share the
  validators, and tests compare their answers for the same drafts.
- The random-timing comparison prices each trade from the close of the session after its entry
  decision, not from the decision-day close. A rule that buys after a sharp fall would otherwise
  be credited with a rebound it could not have traded.
- The awaiting-evidence list resolves nothing and offers no per-order action. Synchronize and
  reconcile remains the one route to broker truth.

## Scenario findings

| Scenario | What happens now | Gap |
|---|---|---|
| A sweep finds a profitable but unstable configuration | Deflated Sharpe and overfitting estimate over the sweep's runs plus typed-in prior trials. | Trials outside the sweep are not counted automatically. |
| A rule looks profitable because the instrument drifted up | The random-timing comparison separates drift from timing. | Not retained with the definition's evidence. |
| Two providers disagree on a signal | Provider-sensitivity study compares the run per source. | Disputed bars are not listed against the trades they changed. |
| A strategy is modified after approval | Launch and order time re-match artifact, version hash and inputs; live authorization is checked per order. | No eager notice to the operator that an approval went stale. |
| A paper strategy is promoted on incomplete evidence | Refused. Every missing or invalid item can now be seen before the attempt. | Evidence references remain operator-entered text for most items. |
| A broker partially fills, then the connection drops | The fill stays booked, the remainder stays reserved, the client id is never routed twice, and the order is now listed with the unconfirmed quantity. | No per-order broker query outside a full account synchronization. |
| Cancel requested while fills arrive | Cancel outcome stays unconfirmed until the broker answers; shown as "Cancel not confirmed". | — |
| Restart with orders outstanding | Every non-terminal dispatched order requires recovery and is listed as not verified since retained. | — |
| Two strategies compete for the same capital | Not arbitrated before the order boundary; pre-trade rules act per order. | No shared-capital proposal. Needs an owner decision. |
| Live fills differ from simulated assumptions | Per-run measured against assumed slippage, on request. | Nothing watches it over time. |

## Opportunity portfolio

Effort: S under a day, M a few days, L a week or more. ⚑ marks ideas not in an earlier review.

**Strategy formulation and research**

- Random-timing comparison (done here).
- ⚑ Retain a random-timing result as evidence on a saved definition and show it in readiness. S–M. *Next.*
- ⚑ Count trials automatically: a per-definition, per-window ledger of builder runs feeding `PriorTrials`. M. *Next.*
- Benchmark-relative figures against a named instrument (beta, tracking error, information ratio). M. *Next.*
- ⚑ Test the thesis's falsification criterion: let it name a measurable condition and report whether retained evidence meets it. M. *Later.*
- F1 Disputed-bar list against the trades it changed. M. *Later.*
- ⚑ Block-shuffled placebo that preserves trade overlap and capital use. L. *Experiment.*

**Portfolio construction and allocation**

- Combine retained paper and live runs as the builder combines backtests. S–M. *Next.*
- Shared-capital combination: one cash pool, netted orders. L. *Later; needs an owner decision on who owns a combined book.*
- ⚑ Capital-claim preview: before launch, show the cash and buying power the account's running strategies can claim together against what the broker reports. M. *Next.*
- Remove `Execution/Allocation` (in #4457).

**Order management and execution quality**

- Orders awaiting broker evidence (done here).
- ⚑ Per-order broker lookup from that list, for one order, without a full synchronization. M. Touches recovery. *Next.*
- ⚑ Order timeline that joins intent, risk outcome, dispatch, reports and recovery flags for one order. M. *Next.*
- O4 Reconciled reference price for collars. M. *Later.*
- ⚑ Counterfactual fill: what the order would have cost at the decision price and at the arrival quote, per order. S. *Later.*

**Governed execution**

- Approval readiness (done here).
- G3 Retain which rules passed and at what values on an approved order. M. *Next.*
- ⚑ Stale-approval notice: list approvals whose artifact, inputs or override no longer match, without waiting for a launch to refuse. M. *Next.*
- ⚑ Prefill evidence references from what the source run retains, so the reviewer confirms rather than types. S–M. *Next.*
- G4 Slippage drift against the approved run's assumptions over time. M. *Later.*
- G1 Data-degraded pause of new entries. M. *Later.*
- G2 Strategy × rule headroom. L: rules hold account and symbol state, not strategy state. *Later.*
- Kill-switch drill (dry run that records what would be cancelled). S–M. *Later.*

## Ranked priorities

1. **Count trials automatically** — the deflated Sharpe is only as honest as the typed-in count.
2. **G3 passed-rule values on approved orders** — "why was this order allowed" has no retained answer.
3. **Stale-approval notice and evidence prefill** — the two remaining manual, error-prone steps in promotion.
4. **Capital-claim preview** — the smallest useful step toward multi-strategy capital coordination that needs no new book.
5. **Order timeline** — the reads exist; nothing joins them for one order.
6. **Benchmark-relative figures.**
7. **Per-order broker lookup.**

Leave unchanged: the single promotion route, order-time authorization in `OrderAdmissionPolicy`,
lazy re-validation of approvals at launch and order time, the rule that an ambiguous client order
id is never routed twice, research endpoints that record nothing, and the refusal to net or
rebalance separately simulated sleeves.

## Rejected or narrowed

- **Rewriting `ApproveAsync` on top of the readiness read** — one code path is cleaner, but the
  approval is governance code with retained audit behaviour at each refusal. Sharing validators
  and comparing answers in tests gets the benefit without the risk.
- **Gating Confirm promote on a server readiness answer** — the answer can be stale by the time
  the button is pressed; the approval is the gate.
- **Per-order "resolve" or "release" actions in the recovery list** — an operator clearing
  uncertainty by hand is the failure the recovery journal exists to prevent.
- **A dedicated recovery endpoint** — the per-order rows belong on the readiness read the panel
  already loads, with the account authorization it already enforces.
- **A placebo p-value in promotion policy** — a research diagnostic with known blind spots should
  not become an automatic gate.
- **A new risk-decision store** — narrowed to retaining passed-rule values on the existing audit entry.

## Assumptions that would change this

1. Paper-only on Alpaca near term. If live authority is imminent, the stale-approval notice and G3 move first.
2. Daily bars. Intraday research would need a placebo that respects session boundaries.
3. Strategies run on separate capital. If they share one account's cash, the capital-claim preview becomes the priority.
4. One reviewer. With a second reviewer, evidence prefill matters less than who confirmed what.
