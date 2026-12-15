# Strategy, Order Management & Governed Execution Review (2026-12-06)

**Status:** review record and prioritization input; not a governance decision and not a roadmap-status document
**Owner:** core-team
**Reviewed:** 2026-12-06
**Baseline:** `origin/main` at `85e7388e` (#3941)
**Related direction:** `W13-STRAT-001`, `W13-OMS-001`, `W9-SAFETY-007`

> This document records what a source review found, what was implemented alongside it, and what
> is left. It does not move a roadmap row. The roadmap registry (`docs/roadmap/README.md`,
> `docs/roadmap/data/*.yml`) stays authoritative. File anchors may drift.

It follows the [2026-12-03 brainstorm](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/strategy-oms-governance-brainstorm-2026-12-03.md) and
uses its idea numbers (F = formulation, O = orders, G = governed execution, X = cross-cutting).

## What changed since the 2026-12-03 brainstorm

| Idea | State at `85e7388e` | Evidence |
|---|---|---|
| F1 data trust in preflight | Not built. | No `IDataTrustQuery`; `BacktestPreflightService` checks Security Master and replay coverage only. |
| F2 trials-adjusted Sharpe | Built for Strategy Builder sweeps (#3940). No trial ledger: earlier runs are typed in. | `SelectionBiasStatistics`, `StrategyBuilderSelectionEvidence`. |
| F3 provider-sensitivity run | Not built. A replay cannot be pinned to one source. | `BacktestRequest` has no source field; the engine only records `BacktestInputCoverage.SourceMix`. |
| F4 run comparison | Exists for retained runs; #3938 (open) extends it. Builder runs are not retained, so they cannot be compared. | `StrategyRunComparisonService`. |
| F5 hypothesis fields | Not built. | `StrategyArtifact` has no such fields. |
| O1 admission preview | **Already existed** and the brainstorm missed it. | `OrderPreviewService`, `POST /api/execution/orders/preview`, `trading-screen.server-preview.tsx`. |
| O2 order timeline | The per-order journal read exists; the browser drops the arrival reference and authority. | `GET /api/execution/journal/orders/{orderId}`; TS `JournalEvent` omits `reference`, `authority`. |
| O3 recovery inbox | Not built: readiness is reported, orders needing recovery are not listed. | `OrderManagementSystem.Recovery.cs` readers have no endpoint. |
| O4 reconciled reference price | Not built. | Collars read one feed (`FeedOrderMarketReferenceSource`). |
| G1 data-degraded pause | Not built. Only an operator pauses a strategy. | `StrategyLifecycleManager.PauseAsync`. |
| G2 limit headroom | Partly exists per rule. No strategy × rule board. | `RiskRuleStatusDto.UtilizationPercent`. |
| G3 risk-decision journal | Not built; decisions live in order results and audit entries. | `OrderManagementSystem.RiskOutcomes.cs`. |
| G4 drift monitor, G5 kill-switch drill | Not built. | — |

Two further findings the brainstorm did not have:

- **Nothing combines strategies before the order boundary.** No code turns several strategies'
  results or targets into one portfolio view, checks capital across them, or nets their trades.
  `AggregatePortfolioService` nets positions after the fact, and
  `Execution/Allocation/ProportionalAllocationEngine` splits a filled block across sleeves and
  has no caller outside its tests.
- **Measured execution cost has no screen.** `SessionTcaReporter`
  (`GET /api/execution/sessions/{id}/tca`) and `PostSimulationTcaReporter` have no dashboard
  consumer, and nothing computes implementation shortfall: an order records its arrival
  reference at dispatch, not the price the strategy decided on.

## Investment lifecycle at this baseline

| Stage | Owner of authoritative state | State |
|---|---|---|
| Hypothesis | none | Missing; lives outside the app. |
| Data discovery and quality | storage catalog, data-quality monitors | Works for coverage; provider disagreement does not reach research. |
| Formulation and versioning | `StrategyDefinitionStore` (builder), `StrategyArtifact` (Designer/code) | Works; two identities not yet converged. |
| Backtest and validation | `BacktestEngine`; builder results are not retained | Works; sweeps, walk-forward, cost ladder, selection evidence. |
| Robustness | `StrategyBuilderResearchService` | Improved here: result by period. |
| Portfolio construction and allocation | none | Was missing; a research-only combination study is added here. |
| Approval and promotion | `PromotionService`, checklist, trust evidence | Works; lazy invalidation at launch and at order time. |
| Signal to order intent | `LiveStrategyRunSession`, `OrderIntent` | Works on the paper book; no decision price retained. |
| Sizing, validation, routing | `OrderAdmissionPolicy`, `CompositeRiskValidator` | Works, with preview. |
| Execution, fills, broker reconciliation | `ExecutionJournal`, recovery journal | Works; recovery listing and reconciliation acceptance open (`W13-OMS-001`). |
| Accounting and results | ledger, canonical fill handoff | Works for supported assets. |
| Attribution and review | `StrategyRunReadService` | Partial: per run, no cross-strategy view on retained runs. |
| Revision, suspension, retirement | lifecycle endpoints | Operator-driven only. |

## Implemented with this review

One batch, all in the Strategy Builder research surface (`src/Meridian.Backtesting/StrategyBuilder`,
the builder endpoints and the browser Studies panel). It was chosen because the builder is where a
researcher already works, every item reuses the single-run backtest unchanged, none touches order
flow or authority, and none overlaps open pull requests #3938 or #3942.

1. **Combination study** (`POST /api/workstation/strategy/builder/combination`, "Combine" tab).
   Two to eight definitions, each on its own capital over one window, added day by day. Reports
   each sleeve's share of capital, result and risk, pairwise correlation, how much volatility the
   combination removed, how far the sleeves' drawdowns coincided, instruments more than one
   sleeve names, and shares one sleeve bought while another sold. It answers scenarios "two
   strategies are individually acceptable but concentrated together" and "several strategies
   target the same instrument" at research time.
2. **Period study** (`POST /api/workstation/strategy/builder/periods`, "By period" tab). One run
   split by month, quarter or year: what the rules added in each, and the result without the best
   period. It answers "the profit came from one stretch".
3. **Data sources on a run.** A builder backtest lists which stored source supplied each
   instrument's bars and warns when one instrument was fed by more than one. This is the first
   point at which source identity reaches a research result; it is a step toward F1 and F3, not
   either of them.

What these deliberately do not do: move cash between sleeves, rebalance, net orders, propose
orders, retain a run, or feed promotion. A combination is a description of past, separately
simulated sleeves.

## Opportunity portfolio

Grouped by area. ⚑ marks ideas not in the 2026-12-03 brainstorm. Effort: S under a day, M a few
days, L a week or more.

**Strategy formulation and research**

- F3 Provider-pinned replay and comparison — the differentiator applied to research. Needs a
  source filter in the replay path. M. *Next.*
- F1 Disputed-bar check in builder runs — needs a query over stored cross-provider comparisons
  for bars; today those comparisons cover live trades and quotes only. M. *Next, after F3.*
- ⚑ Retain builder runs with a fingerprint (definition revision, window, costs, source mix) so
  earlier trials are counted automatically and runs can be compared. M. *Next.*
- ⚑ Placebo test: the same number of entries on random dates with the same holding lengths, to
  show whether rule timing beats chance. M. *Experiment.*
- ⚑ Benchmark-relative figures (a named benchmark instrument on the definition). S–M. *Later.*
- F5 Hypothesis and falsification fields on a saved definition. S. *Later; little value until
  runs are retained.*

**Portfolio construction and allocation**

- ⚑ Combination study (done here).
- ⚑ Combine retained paper and live runs the same way, from `StrategyRunReadService` equity
  curves. S–M. *Next.*
- ⚑ Shared-capital combination: one cash pool, netted orders, a joint participation cap. This is
  the step from description to a portfolio proposal and needs a decision on who owns a combined
  book. L. *Later; needs an owner decision.*
- ⚑ Remove or wire `Execution/Allocation`, which has no caller. S. *Now, as cleanup.*

**Order management and execution quality**

- ⚑ Show the arrival reference and authority already journaled on each order in the Trading
  order-evidence panel. S. *Now.*
- ⚑ Put `SessionTcaReporter` output on the Trading screen. S–M. *Now.*
- ⚑ Retain the strategy's decision price on the order intent and report implementation shortfall
  (decision to arrival, arrival to fill). M. Touches the intent contract. *Next.*
- O3 List orders that need recovery, with the safe actions for each. M. *Next (`W13-OMS-001`).*
- O4 Reconciled reference price for collars. M. *Later, after F1.*

**Governed execution**

- G3 Risk-decision journal read model. M. *Next.*
- ⚑ Per-item promotion readiness (which checklist items and evidence are missing) as one read
  model for browser and WPF. M. *Next.*
- G1 Data-degraded pause of new entries. M. *Later; needs F1's query and a pause path that is
  not operator-only.*
- G2 Strategy × rule headroom board over the existing rule status. M. *Later.*
- G4 Slippage drift against promotion evidence. M. *Later; needs decision-price retention.*

## Ranked priorities

1. **Provider-pinned replay (F3)** — the only item that turns the platform's differentiator into
   a research answer. Dependency for F1 and O4.
2. **Retained builder runs with a fingerprint** — makes trial counts honest and unlocks run
   comparison and hypothesis records.
3. **Decision price on the intent and implementation shortfall** — connects research cost
   assumptions to realized execution; prerequisite for G4.
4. **Arrival reference, authority and session TCA on the Trading screen** — the data exists;
   this is display work with immediate operator value.
5. **Per-item promotion readiness** — makes "what blocks this promotion" one read.
6. **Risk-decision journal (G3)** — foundation for headroom and audit review.

Leave unchanged: the single promotion route Backtest → Paper → Live, order-time authorization in
`OrderAdmissionPolicy`, the builder's refusal of windows that span a share-count change, and
research endpoints that record nothing and grant no authority.

## Rejected or narrowed

- **A portfolio-construction engine with optimisation** — disproportionate for a solo operator;
  the combination study answers the question that matters first (do these belong together?).
- **Rebalanced combination weights** — would invent trades no sleeve made, at costs nobody
  simulated. Deferred to the shared-capital item.
- **A single "data trust score"** — hides which bars are in dispute. Source counts and, later,
  disputed-bar lists are preferred.
- **Capital-use and gross-exposure series in the combination** — a builder run returns no daily
  positions; adding them is a contract change better made with retained runs.
- **Order lifecycle swimlane (O2) as new backend work** — the read already exists; narrowed to
  showing the missing fields.

## Assumptions that would change this

1. Paper-only on Alpaca near term. If live authority is imminent, O3 and G1 move ahead of
   research work.
2. Daily bars. Intraday research would make provider-pinned replay much heavier.
3. A combination of separately simulated sleeves is a useful first answer. If the operator runs
   strategies from one cash pool, the shared-capital item becomes the priority.
