# Strategy, Order Management & Governed Execution Review (2026-12-21)

**Status:** review record and prioritization input; not a governance decision and not a roadmap-status document
**Owner:** core-team
**Reviewed:** 2026-12-21
**Baseline:** `origin/main` at `7572e5d5` (#4552)
**Related direction:** `W13-STRAT-001`, `W13-OMS-001`, `W9-SAFETY-007`

> This document records what a source review found, what was implemented alongside it, and what
> is left. It does not move a roadmap row. The roadmap registry (`docs/roadmap/README.md`,
> `docs/roadmap/data/*.yml`) stays authoritative. File anchors may drift.

It follows the [2026-12-06 review](strategy-oms-governance-review-2026-12-06.md). The 2026-12-20
review and its batch (approval readiness, random-timing comparison, orders awaiting broker
evidence) are in pull request #4466, which is open and not on `main`; nothing here depends on it.
Idea numbers are kept (F = formulation, O = orders, G = governed execution).

## What this review found

| Finding | Kind | Evidence at `7572e5d5` |
|---|---|---|
| The deflated Sharpe ratio allowed only for runs the researcher typed in. Nothing counted earlier studies. | Research-integrity gap | `StrategyBuilderSweepRequest.PriorTrials`; the method text said "nothing records other studies". |
| An order that passed pre-trade risk kept no record of which rules it was checked against. | Governance gap (G3) | `BuildRiskDecisionAuditMetadata` returned null without violations; `OrderSubmitted` metadata held nothing about risk. |
| Rules reported no figure when they passed, and an unconfigured rule was indistinguishable from a measured pass. | Governance gap | Every rule returned bare `RiskValidationResult.Approved()` on both paths. |
| The gross-exposure policy approves when the book's exposure is not measured. | Verified behaviour, now visible | `RiskRules.grossExposureLimit` falls through to `Approve`; the retained evidence now shows a pass with no figure. |
| Each promoted run that is not bound to a fund account starts its run book at the whole shared portfolio value. | Verified behaviour; needs an owner decision | `new LiveRunBook(_portfolioState.PortfolioValue, …)` in `LiveTradingEngine`. Summing run books would count the same capital once per run. |
| A run carries no allocated capital. Deployment drafts sum planned capital per account but are not compared with the account's cash. | Partial implementation | `StrategyDeploymentDraftService.ReadCapital`; "drafts reserve nothing and are not compared with the account's cash". |
| Paper approvals have no validity read; live approvals do. | Partial implementation | `GetPromotionHistoryAsync` attaches `LiveAuthorizationStatus` to live records only. |
| `Execution/Allocation` still has no production caller. | Unused code | #4457 (open) removes it. |
| Per-order journal and audit reads already exist; the browser's journey panel printed audit metadata as raw keys. | Verified strength with a usability gap | `/api/execution/journal/orders/{orderId}`, `/api/execution/audit/search`, `execution-journey.tsx`. |

## Investment lifecycle at this baseline

| Stage | Owner of authoritative state | State |
|---|---|---|
| Hypothesis | `StrategyBuilderEvidenceStore` (thesis revisions) | Recorded per saved definition; the falsification criterion is quoted, never tested. |
| Data discovery and quality | storage catalog, data-quality monitors | Coverage and source mix reach a run; a run can be compared across sources. |
| Formulation and versioning | `StrategyDefinitionStore`, `StrategyArtifact` | Works; builder and Designer identities still separate. |
| Backtest and validation | `BacktestEngine` | Works. Sweep, walk-forward, cost ladder, selection evidence, overfitting estimate, periods, combination. **Variants tried on a saved definition are now counted.** |
| Portfolio construction | none | Research-only combination and run-portfolio studies. No shared cash pool, no portfolio proposal. |
| Approval and promotion | `PromotionService`, `IPromotionRecordStore` | Works, single route Backtest → Paper → Live. |
| Signal to order intent | `LiveStrategyRunSession`, `OrderIntent` | Works; decision price retained on the order. |
| Sizing, validation, routing | `OrderAdmissionPolicy`, `CompositeRiskValidator` | Works, with preview. **Each rule's outcome and figures are now retained on the admitted order and shown in the preview.** |
| Execution, fills, reconciliation | `ExecutionJournal`, brokerage recovery journal | Works. |
| Accounting and results | ledger, canonical fill handoff | Works for supported assets; fill-to-ledger posting is off by default. |
| Attribution and review | `StrategyRunReadService`, execution quality | Per run; assumed against measured cost per run, on request. |
| Revision, suspension, retirement | lifecycle endpoints | Operator-driven; approvals are re-checked at launch and at order time. |

## Implemented with this review

Two items with one theme: Meridian keeps count of what was tried and what was checked, so two
figures a person relies on stop depending on memory.

### 1. Variants tried on a saved definition are counted (research)

A backtest or sweep of a saved Strategy Builder definition goes through counted routes that tally
the distinct variants run. A later sweep's selection evidence adds the variants on record that
are outside its own combinations to the runs the researcher declares, and reports the counted
part separately. Repeats count once, failed runs are not counted, another tenant's work is not
counted, and a count that cannot be read is reported as unknown: the sweep is marked, and a sweep
recorded in that state needs review. The
uncounted study routes are unchanged and still write nothing. Detail:
[Counted variants](../../engineering/strategy-builder-research-evidence.md#counted-variants).

### 2. Why an order was allowed (order management and governed execution)

Every rule the validator evaluates now yields an entry: its outcome, and the figure and limit it
reported. Order notional, gross exposure, symbol concentration, position limit and broker buying
power report figures when they pass, and report `NotApplicable` when they have nothing configured.
The order manager retains the entries on the `OrderSubmitted` audit entry of an order it admits.
The order preview lists the measured figures before the order is sent, and the browser's
execution journey shows a **Pre-trade risk checks** table for the order. An order admitted with
no validator, or by a validator that names no rules, is recorded as such. Detail:
[Execution Evidence Review, step 2](../../operators/execution-evidence-review.md#2-read-the-risk-decision).

What these deliberately do not do:

- The count is a tally. It is not evidence about any variant, does not feed promotion readiness
  on its own, and grants no authority.
- Walk-forward training runs are not counted. They are looks at sub-windows, and counting them as
  trials of a full-window sweep would overstate the search; the walk-forward study is the control
  for that search.
- The risk evidence changes no decision. `Evaluations` is read from what each rule returned after
  the verdict is formed; nothing routes on it.
- No new store. The draft
  [risk decision journal blueprint](../../engineering/blueprints/risk-engine-severity-and-decision-journal-blueprint.md)
  proposes a separate journal with clean approvals opt-in. This keeps clean approvals on the
  existing submission audit entry instead, which has that entry's retention: the audit trail's
  write-ahead log on disk, and a trimmed in-memory window for reads.
- Rules that have no natural figure (price collar, fat-finger, entitlement, rate throttle, bracket
  limbs) report an outcome only.

## Scenario findings

| Scenario | What happens now | Gap |
|---|---|---|
| A sweep finds a profitable but unstable configuration after many earlier attempts | The discount allows for every distinct variant run against the saved definition, plus declared runs. | Walk-forward training runs and work outside Meridian are still declared by hand. |
| The same sweep is run twice, then recorded | Its combinations are counted once. | — |
| The count file is damaged | The sweep runs, marks its selection evidence as missing the earlier count, and leaves the file. Recorded in that state it needs review. | No repair action; an operator must restore or remove the file. |
| A reducing order on a book over its limit | Admitted, as before. The evidence shows the figure above the limit and says why it passed. | — |
| An operator asks why an order was allowed | The submission entry lists each rule, its outcome and its figures. | Entries older than the audit trail's in-memory window are on disk but not returned by the search. |
| A limit is not configured | The rule is recorded as not applicable, not as passed with headroom. | — |
| The book's gross exposure is not measured | The gross-exposure rule passes; the evidence shows no figure. | The policy still admits. Whether it should refuse is an owner decision. |
| An order is refused | No submission entry, no open order; the refusal keeps its breaches, and the submitter also sees which rules the order cleared. | — |
| Two strategies compete for the same capital | Not arbitrated before the order boundary. | Run books start at the whole shared portfolio value; needs an owner decision. |
| A strategy is modified after approval | Launch and order time re-match artifact, version hash and inputs. | No eager notice that an approval went stale; paper approvals have no validity read. |
| A broker partially fills, then the connection drops | Fill stays booked; the order requires recovery. | Per-order listing is in #4466. |

## Opportunity portfolio

Effort: S under a day, M a few days, L a week or more. ⚑ marks ideas not in an earlier review.

**Strategy formulation and research**

- Count trials automatically (done here for backtests and sweeps).
- ⚑ Show the count's history: which sweeps added how many variants, and when. S. *Later.*
- ⚑ Count per window as well as per definition, so a fresh out-of-sample window can be judged on its own. M. *Experiment; needs a view on overlapping windows.*
- Benchmark-relative figures against a named instrument. M. *Next.*
- Test the thesis's falsification criterion against retained evidence. M. *Later.*
- F1 Disputed-bar list against the trades it changed. M. *Later.*
- Retain a random-timing result as evidence (after #4466). S–M. *Next.*

**Portfolio construction and allocation**

- ⚑ Give a promoted run an allocated capital figure and start its run book there. M. *Needs an owner decision; prerequisite for any capital-claim view.*
- ⚑ Compare a deployment draft's planned capital with the account's reported cash and buying power, shown apart. S–M. *Next.*
- Combine retained paper and live runs as the builder combines backtests. S–M. *Next.*
- Shared-capital combination: one cash pool, netted orders. L. *Later.*

**Order management and execution quality**

- Risk figures in the order preview (done here).
- ⚑ By-order read on the audit trail that reaches entries beyond the in-memory window. M. *Next.*
- Per-order broker lookup (after #4466). M. *Next.*
- O4 Reconciled reference price for collars. M. *Later.*
- ⚑ Counterfactual fill at the decision price and the arrival quote, per order. S. *Later.*

**Governed execution**

- G3 Retain which rules passed and at what values (done here).
- ⚑ Decide whether gross exposure should refuse when the book's exposure is not measured. S. *Owner decision.*
- ⚑ Report figures from the remaining rules where one exists (collar deviation, fat-finger ratio). S–M. *Next.*
- Stale-approval notice, including paper approvals. M. *Next.*
- G2 Rule headroom per strategy over time, now that passes carry figures. M. *Later.*
- G4 Slippage drift against the approved run's assumptions. M. *Later.*
- G1 Data-degraded pause of new entries. M. *Later.*
- Kill-switch drill. S–M. *Later.*

## Ranked priorities

1. **Allocated capital on a promoted run** — the run book starting at the whole portfolio is the root of every multi-strategy capital question. Owner decision first.
2. **Stale-approval notice with paper validity** — the remaining silent failure in promotion.
3. **By-order audit read beyond the in-memory window** — makes the risk evidence durable for review, not only for the recent window.
4. **Draft capital against account cash and buying power** — small, and it needs no new book.
5. **Figures from the remaining rules** — completes the "why was this allowed" answer.
6. **Benchmark-relative figures.**
7. **Gross exposure when exposure is not measured** — a fail-open path now visible in evidence.

Leave unchanged: the single promotion route, order-time authorization in `OrderAdmissionPolicy`,
the rule that an ambiguous client order id is never routed twice, the uncounted study routes that
write nothing, severity as the one lever that decides admission, and the refusal to net or
rebalance separately simulated sleeves.

## Rejected or narrowed

- **Making the study routes themselves write the count** — they are declared non-mutating and take
  a posted definition with no identity or tenant scope. Separate counted routes under the saved
  definition keep that declaration true.
- **Counting by definition revision or fingerprint** — an edited rule tried on the same idea is
  another look at the same data, so the count belongs to the definition identifier.
- **A separate risk-decision journal** — narrowed to the existing submission audit entry.
- **A headroom percentage in the risk table** — position and exposure figures can be signed or
  projected below current, so a single "share of limit used" would mislead. The table shows the
  figure, the limit and what was measured.
- **A capital-claim preview** — deferred. With run books starting at the whole portfolio value
  there is no per-run claim to sum; a preview would present a number the system does not hold.
- **Blocking a sweep when the count cannot be read** — the count serves the research; the sweep
  runs with a warning.

## Assumptions that would change this

1. Paper-only on Alpaca near term. If live authority is imminent, the stale-approval notice and the by-order audit read move first.
2. Researchers work from saved definitions. If most exploration happens unsaved, the count misses most of it and a session-level count is needed.
3. Daily bars. Intraday research would multiply variants and may need a count per window.
4. Strategies run on separate capital. If they share one account's cash, allocated capital per run becomes urgent.
