# Strategy, Order Management & Governed Execution Brainstorm (2026-12-03)

**Status:** brainstorm (decision input; not delivery or readiness evidence)
**Owner:** core-team
**Reviewed:** 2026-12-03
**Related direction:** `W13-STRAT-001`, `W13-OMS-001`, `W9-SAFETY-007`

> **Mode:** Domain-Focused — strategy formulation, order management, and governed strategy
> execution. Grounded in source at `main` `39c0c66c`; file anchors may drift. Stack is .NET 10
> with two co-equal operator UIs (browser workstation and WPF). Every screen described here is
> meant to be built once over a shared read model that both UIs consume.

**Evidence base:** `W13-STRAT-001` and `W13-OMS-001` (in progress), `W9-SAFETY-007` (accepted),
`src/Meridian.Backtesting`, `src/Meridian.Strategies`, `src/Meridian.Execution`,
`src/Meridian.Risk`, and `src/Meridian.DataIntegration/Monitoring/DataQuality`.

**Central finding:** cross-provider reconciliation (`CrossProviderComparisonService`,
`CrossProviderToleranceResolver`, `GapAnalyzer`, `ProviderDegradationScorer`) has no consumer in
Backtesting, Strategies, Execution or Risk; its consumers are in Application, Infrastructure and
the UI host. `BacktestPreflightService` only checks replay coverage (`ValidateReplayCoverage`).
The platform's main differentiator never reaches a strategy decision or an order.

Legend for workflow steps: ✓ works today, ◐ painful today, ✗ missing. ⚑ marks ideas that are
probably not on the existing plan. Lens numbers refer to the brainstorm lenses: 1 operator
ergonomics, 2 visibility, 3 research validity, 4 explainability, 5 safety, 6 data trust,
7 performance, 8 recoverability/evidence, 9 technical debt.

## 1. Strategy formulation

**Diagnosis.** Backtests are fairly realistic: `MarketImpactFillModel` and `OrderBookFillModel`,
`CostAndFillPresetStore`, walk-forward, batch sweeps and post-simulation TCA all exist. The
authoring routes (StrategyBuilder definitions, Designer documents, QuantScript) are partway to one
`StrategyArtifact` identity. Two gaps matter more: nothing guards against overfitting when many
sweeps are run, and a backtest can't tell whether its bars were ones the providers disagreed about.

**Ideal workflow**

1. ✗ Write the hypothesis down: thesis, expected edge, and what result would prove it wrong.
   Today this lives in notebooks.
2. ◐ Author it in Designer or QuantScript, bound to a versioned artifact. QuantScript hasn't
   joined the shared identity yet.
3. ◐ Preflight the data. Only coverage is checked; provider disagreement and gaps are not.
4. ✓ Backtest and sweep with cost/fill presets.
5. ✗ Compare variants and judge overfitting. Definitions can be diffed
   (`StrategyVersionDiffService`) but not run outcomes or trial counts.
6. ◐ Freeze the version and promote to paper. The checklist exists but carries no statistics
   about how many variants were tried.

Considered and cut: bringing QuantScript into the shared artifact identity (already in the
`W13-STRAT-001` exit criteria) and a standalone parameter heatmap (folded into F2).

### F1 — Data-trust check in `BacktestPreflightService` plus a per-run data-quality fingerprint

- **Problem:** Preflight passes a backtest whose window includes gaps or bars where providers
  disagreed beyond tolerance.
- **Value:** Every run records which bars were disputed or single-sourced, so the differentiator
  becomes part of the research evidence.
- **UX before → after:** "Replay Coverage ✓" becomes "Data Trust: 3 symbols, 41 disputed bars
  (0.8%), 2 gaps > 5 min", with severity-based fail/warn and a link to the data quality view
  filtered to that window.
- **Visualization:** Strip under the equity curve marking disputed and gap intervals
  (drill-down); brushing a range filters the trade list.
- **Lenses:** 3, 6, 4, 8 · **Effort:** M (query interface over `GapAnalyzer` and cross-provider
  results by symbol and window).
- **Dependencies:** None. Base for F2, O4, G1 and X2.
- **This week:** Add `IDataTrustQuery` and a `ValidateDataTrust` check next to
  `ValidateReplayCoverage`, with one synthetic fixture (two providers diverging on 5 bars).

### F2 — Trial counts per artifact; trials-adjusted (deflated) Sharpe and probability of overfitting on sweeps

- **Problem:** `BatchBacktestService` and walk-forward make many variants cheap, and nothing
  discounts the reported Sharpe for that. No deflated-Sharpe or overfitting-probability code
  exists under `src/`.
- **Value:** Stops promotion of the best of 400 noisy variants.
- **UX before → after:** Sweep rows show raw and trials-adjusted Sharpe; the trial count is
  visible on the artifact; the promotion checklist warns above an overfitting threshold.
- **Visualization:** Parameter-surface heatmap (overview): stable plateau or isolated spike?
  Brush a neighbourhood for the spread; click a cell to open the run.
- **Lenses:** 3, 4, 5, 7 · **Effort:** M (math plus a durable trial ledger).
- **Dependencies:** Artifact identity (landed).
- **This week:** Persist a per-artifact trial counter in the sweep fingerprint
  (`BacktestSweepFingerprintJsonContext`) and unit-test it.

### F3 — ⚑ Provider-sensitivity run: rerun a backtest on each provider's bars and show P&L variance

- **Problem:** There is no way to tell whether an edge depends on one vendor's prints. Only a
  provider-reconciling platform can answer this.
- **Value:** Catches single-source artefacts before paper.
- **UX before → after:** "Sensitivity → by provider" on a completed run queues N runs with the
  same artifact and fingerprint, varying only the source.
- **Visualization:** Per-provider equity overlay plus per-trade divergence table (drill-down):
  which trades exist only on provider X's data? Click through to the bar comparison.
- **Lenses:** 6, 3, 4 · **Effort:** M (pin `CompositeHistoricalDataProvider` to one source per run).
- **Dependencies:** F1 fingerprint.
- **This week:** `ForceProvider` option on the composite historical provider, behind a
  backtest-only flag.

### F4 — Run-comparison view

- **Problem:** A variant can differ in parameters, cost preset, fill model or data; comparison
  happens in Excel.
- **Value:** Answers in under a minute whether a P&L change came from the idea or an assumption.
- **UX before → after:** Select two runs → Compare → one page.
- **Visualization:** Equity overlay with difference series, assumptions diff table, matched and
  unmatched trades (drill-down); brushing the time axis filters both runs.
- **Lenses:** 1, 2, 3, 4 · **Effort:** M (trade matching is the hard part).
- **Dependencies:** F1 (data diff column).
- **This week:** Shared `RunComparisonDto` in Contracts wrapping `StrategyArtifactDiff` plus
  metric deltas.

### F5 — Required hypothesis and falsification fields on `StrategyArtifact`, checked at promotion

- **Problem:** Workflow step 1 lives outside the app; promotion never asks whether the thesis
  was tested.
- **Value:** Versioned intent; promotion blocks until the falsification criterion is evaluated
  against a real run.
- **UX before → after:** A three-field card (thesis, expected edge range, "kill if…") precedes
  authoring; `PromotionApprovalChecklist` shows it beside measured results.
- **Visualization:** None. · **Lenses:** 1, 3, 4, 5 · **Effort:** S · **Dependencies:** None.
- **This week:** Add the fields and an "unset" checklist warning.

## 2. Order management

**Diagnosis.** The OMS core is deep: lifecycle, cancel/replace, child orders, recovery, untracked
fills, a fail-closed kill switch, paper limit/stop matching with costs, and Alpaca fill streaming.
The gaps are around it: no contract yet lets a manual order carry live authority; broker
reconciliation and recovery acceptance are open; the OCO worse-limb follow-up and the risk journal
read surface were deferred at `W9-SAFETY-007` acceptance; risk outcomes appear only at the
command boundary.

**Ideal workflow**

1. ✓ Create the intent from a ticket or a strategy.
2. ✗ Preview admission (rules, notional, collar, reference price quality) before committing.
3. ✓ Submit and watch working orders.
4. ◐ Handle partial fills and cancel/replace; state is kept but its reasoning is hard to see.
5. ◐ Resolve disputed or indeterminate orders after reconnect or restart.
6. ✗ Reconcile broker fills, positions and cash against internal records (open in `W13-OMS-001`).

Considered and cut: ticket hotkeys (generic) and the manual-intent authority contract (already
specified in the `W13-OMS-001` exit criteria).

### O1 — Dry-run admission preview through `CompositeRiskValidator` and `SecurityMasterGate`

- **Problem:** FatFinger, PriceCollar or SymbolConcentration rejections appear only after submit.
- **Value:** Fewer rejected submits; the ticket explains each rule.
- **UX before → after:** Live per-rule list ("Notional $48k / $50k ✓; collar ±3% vs ref $101.20
  ✗"); Submit disabled with the reason shown.
- **Visualization:** None. · **Lenses:** 1, 4, 5
- **Effort:** S–M (no side effects; previews must not count against the order-rate throttle).
- **Dependencies:** None.
- **This week:** `EvaluateOnly` path plus a test that throttle state is unchanged.

### O2 — Order lifecycle timeline with raw broker observations

- **Problem:** Indeterminate, disputed and pending-amendment states exist (`PendingAmendments`,
  `Recovery`, `UntrackedFills`), but one order's sequence can't be seen.
- **Value:** Answers "why partially filled here while the broker says cancelled?"
- **Visualization:** Forensic swimlane (OMS, gateway, broker lanes), journal sequence numbers,
  shaded unknown-state periods, replace-chain links; hover for raw payload.
- **Lenses:** 2, 4, 8 · **Effort:** M (data from `OrderManagementSystem.Journal`).
- **Dependencies:** X1 IDs help but aren't required.
- **This week:** Read model projecting journal entries for one order ID, tested against
  `CancelAllIncidentTests` fixtures.

### O3 — Recovery inbox for orders unresolved after reconnect or restart

- **Problem:** Recovery keeps failures needing resolution, scattered.
- **Value:** Closes workflow step 5; makes "don't resume uncertain work" actionable.
- **UX before → after:** Trading badge "3 orders need resolution"; each row offers only safe
  actions (accept broker state, request cancel, annotate and close), all journaled.
- **Visualization:** Table linking to O2. · **Lenses:** 1, 5, 8 · **Effort:** M
- **Dependencies:** O2.
- **This week:** Map each unresolved-state enum value the OMS emits to its allowed actions.

### O4 — ⚑ Reconciled reference price for `PriceCollarRule` and `FatFingerRule`

- **Problem:** Collars use one reference price; a wrong or stale provider lets bad orders through
  or blocks good ones.
- **Value:** Reconciliation becomes order-time protection via `CrossProviderToleranceResolver`
  and `DataFreshnessSlaMonitor`.
- **UX before → after:** O1 shows "Reference: consensus $101.20 (2/2 providers, 300 ms old)" or
  "Reference disputed (IEX $101.20 vs Polygon $98.10) — marketable orders blocked".
- **Visualization:** None. · **Lenses:** 6, 5, 4 · **Effort:** S–M
- **Dependencies:** F1 query interface; pairs with O1.
- **This week:** `IReferencePriceSource` with a single-provider implementation (no behaviour change).

### O5 — Scripted broker-fault harness for the paper gateway

- **Problem:** `W13-OMS-001` lists duplicate/out-of-order reports, lost acks and disconnect during
  cancel/replace, but there is no reusable replay, so recovery acceptance stalls.
- **Value:** Reproducible recovery regressions without live credentials.
- **UX:** Developer-facing: scenario YAML → pass/fail plus O2 timeline.
- **Lenses:** 8, 5, 9 · **Effort:** M · **Dependencies:** None.
- **This week:** Fault-injecting decorator over `PaperTradingGateway` with a duplicate-fill scenario.

## 3. Governed strategy execution

**Diagnosis.** The building blocks exist: promotion checklist, revocable
`StrategyLiveAuthorization`, fail-closed kill switch, `DrawdownCircuitBreaker`, readiness
snapshots, single-principal attestation. Governance is checked only at promotion and at the order
boundary. Nothing continuously checks that a running strategy still matches its approval evidence,
degraded data pauses nothing, and no single view shows what runs under which authority and how
close it is to each limit.

**Ideal workflow**

1. ✓ Promote with evidence.
2. ◐ Authorize a scoped mandate; limits aren't shown beside live usage.
3. ✗ Run while watching headroom under each limit.
4. ✗ Auto-pause on data/provider problems or behaviour drift (only drawdown and kill exist).
5. ◐ Kill and resume with outcomes recorded; no routine drill.
6. ✗ Periodic review and audit (risk journal read surface deferred).

Considered and cut: time-boxed authorization expiry (covered by revocation and stale-approval
rejection) and a "why blocked" explainer (merged into O1 and X1).

### G1 — Per-strategy data-degraded pause policy

- **Problem:** Strategies keep trading while the data layer knows data is degraded.
- **Value:** Removes the main way a reconciliation-centric platform could fail its user.
- **UX before → after:** Card shows "Paused (entries) — Alpaca IEX degraded 0.31 > 0.25 since
  14:02"; resume needs recovery or an attested override. Exits stay allowed.
- **Visualization:** Degradation sparkline on the strategy card (overview).
- **Lenses:** 5, 6, 4, 8 · **Effort:** M
- **Dependencies:** F1 query interface, `LiveStrategyRunSession` pause path, G3.
- **This week:** `DataTrustPolicy` on live strategy options; test that a degraded score emits no
  entry intent.

### G2 — Limit-headroom board (strategies × rules)

- **Problem:** Limits become visible only when they block.
- **Value:** See a breach coming.
- **Visualization:** Heatmap grid turning amber at 80% (overview → drill-down into rule history
  and consuming orders; time scrubber replays the session).
- **Lenses:** 2, 5, 4, 7 · **Effort:** M · **Dependencies:** G3.
- **This week:** Shared headroom contract (rule ID, limit, used, as-of) for browser and WPF.

### G3 — Risk-decision journal read model (deferred at `W9-SAFETY-007`)

- **Problem:** Without it, G2, O2 and audit review have no data.
- **Value:** Answers "why blocked or allowed, as of then?"; tests prove inputs replay to the same
  result.
- **Lenses:** 9, 4, 8 · **Effort:** M (needs a retention/sampling policy).
- **Dependencies:** None.
- **This week:** Short ADR on recording all checks versus non-passes plus samples; append-only
  record type.

### G4 — ⚑ Promoted-evidence drift monitor

- **Problem:** Authorization is tied to a run, but nothing checks the live strategy still looks
  like it.
- **Value:** Catches cost/behaviour drift before P&L; raises a `GovernanceExceptionService`
  exception requiring re-attestation.
- **UX:** "Drift: slippage 2.4× backtest p95 over 30 fills → review required".
- **Visualization:** Band chart of backtest p5–p95 with live observations (drill-down).
- **Lenses:** 5, 3, 4, 2 · **Effort:** L — split into (a) slippage only, S–M; (b) other metrics.
- **Dependencies:** `LiveRunMetricsTracker`, promotion run lineage (landed).
- **This week:** Store the promoted run's slippage distribution on the promotion record.

### G5 — One-click kill-switch drill on paper

- **Problem:** Kill-switch correctness is proven by tests, not routinely against the running setup.
- **Value:** A dated drill record attachable to readiness.
- **UX:** Settings → Safety → Run drill → pass/fail report, viewable in O2.
- **Lenses:** 5, 8, 1 · **Effort:** S · **Dependencies:** O5 helps.
- **This week:** Write the drill as an integration-test scenario first.

## Cross-cutting ideas

- **X1 — One ID chain from signal to ledger:** `DecisionId` (`DesignerDecisionRecorder`) →
  `IntentId` → `OrderId` → `FillId` → ledger entry, with a linked "follow the signal" forensic
  view. Effort M–L; start by adding `DecisionId` to the intent contract.
- **X2 — Shared `DataTrustStamp` contract** used by F1, O4 and G1.
- **X3 — Recorded sessions as regression fixtures** replaying decisions, market slices and broker
  observations (from O5) deterministically under `tests/`.
- **X4 — Shared downsampling for WPF charts:** one min/max-per-pixel service for ScottPlot and
  LiveCharts, benchmarked at 1M points.

## Visualization map

| View | Area | Level | Question it answers |
|---|---|---|---|
| Data-trust strip (F1) | Strategy | Drill-down | Did this result depend on disputed or missing bars? |
| Parameter-surface heatmap (F2) | Strategy | Overview | Stable plateau or isolated spike? |
| Per-provider equity overlay (F3) | Strategy | Drill-down | Does the edge survive switching vendor? |
| Run comparison (F4) | Strategy | Drill-down | Idea or assumptions? |
| Order lifecycle swimlane (O2) | Orders | Forensic | What happened to this order, and when was its state unknown? |
| Degradation sparkline (G1) | Execution | Overview | Is this strategy trading on trustworthy data? |
| Limit-headroom grid (G2) | Execution | Overview → drill-down | Which strategy is nearest which limit? |
| Drift band chart (G4) | Execution | Drill-down | Is live behaviour within approval evidence? |
| Follow-the-signal view (X1) | All | Forensic | Why did this trade happen, and what did it cost? |

## Recommended sequence

1. **F1** — small, carries the differentiator into strategies, and G1, O4, F3, X2 build on it.
2. **O1** — reuses the existing validator; improves every order immediately.
3. **G3** — deferred foundation unblocking G2, O2 and audit review.
4. **F2** — keeps overfit strategies out of promotion.
5. **G1** — the safety half of F1; must exist before any live authority is used.

## Assumptions that would most change this

1. **Paper-only on Alpaca near term** (W13: no live authority). If live trading is imminent, move
   O3, G5 and the manual-intent contract ahead of F2.
2. **Single operator, ~8–12 hours/week.** With more time, X1 comes earlier as the umbrella.
3. **Bar-based equities (minute/daily).** If tick-level, X4 and `OrderBookFillModel` realism
   become top priority and F3 gets much more expensive.

## Lenses with weak coverage

- **Lens 7 (performance):** no measured UI latency or backtest timings found; X4 and the F2 cell
  budget are guesses.
- **Lens 1 (keyboard/power-user):** only ticket hotkeys surfaced; needs a list of repeated tasks.
- **Lens 9 (technical debt):** mostly already in W13 exit criteria; the new item is G3's
  record-volume retention policy.
