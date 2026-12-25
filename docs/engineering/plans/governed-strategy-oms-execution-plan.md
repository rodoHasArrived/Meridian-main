# Governed Strategy, OMS, and Execution Implementation Plan

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-11-30
**Roadmap items:** `W13-STRAT-001`, `W13-OMS-001`, `W11-EXEC-001` (status remains in the [roadmap registry](../../roadmap/README.md))

This plan turns the strategy formulation, order management, and governed strategy execution
proposals (2026-11-17 brainstorm, extended 2026-11-30) into phased, independently mergeable slices.
It is a working input, not a status source, and it grants no live activation authority. Every slice
is validated with synthetic or paper fixtures under the
[solo-developer workflow](../../ai/solo-developer-workflow.md); any live-support claim still needs
separately authorized broker-backed evidence.

## Current-state anchors

Checked against source on 2026-11-30. These seams are extended; none are replaced wholesale.

| Concern | Existing seam | Remaining gap |
|---|---|---|
| Strategy identity | `StrategyArtifact` / `StrategyArtifactRegistry` (`sa1-` ids), `DesignerStrategyVersion`, run binding via `StrategyRunEntry.StrategyArtifactId` | Landed. Designer documents may author `CostAssumptions` and `RiskLimits` (PR #4800); without them runs use the engine defaults |
| Version comparison | `StrategyArtifactDiff`, `StrategyVersionDiffService`, `GET /api/workstation/runs/{runId}/strategy-version-diff`, browser panel beside the promotion checklist | Landed for the shared seam and browser. WPF surface outstanding |
| Approval reset | `PromotionService.CheckRevisionProvenanceAsync` refuses a changed or re-saved design; `DesignerDocumentLiveSource` re-verifies at activation | The refusal is now explained by the version comparison; behaviour is unchanged |
| Validation | `StrategyEngineValidationService` (ready / degraded / blocked via `IsValid` + `IsDegraded`), `StrategyDesignService.Validate` | No backtest or paper path calls the engine validator; nothing computes `StrategyEngineDataAvailability` server-side |
| Data coverage | `DataGapAnalyzer`, `IStorageCatalogService`, `BacktestPreflightService`, ad hoc checks in `DesignerBacktestService.CaptureReplayAsync` | No adapter from these to a strategy's declared data dependencies |
| Authoring routes | `StrategyAuthoringRoute { Code, Designer, QuantScript }`; fail-closed refusals in `DesignerStrategyPlan.TryCompile` and `DesignerLiveFields` | Support boundaries exist only as refusal strings; the acceptance checklist is limited to covered call |
| Live authority | `StrategyLiveAuthorization` with expiry, manual revocation, per-order `AcquireAsync` checks | Expiry is checked lazily; no readiness-snapshot reference; no automatic revocation; a live run is not paused when its grant lapses; no WPF surface |
| In-run limits | Portfolio-wide rules in `RiskRuleRuntimeService`; `LiveRunMetricsTracker`; `GovernanceExceptionService` (in-memory, not wired) | The grant records only symbols and a per-order notional ceiling; nothing compares a run with promotion-time limits |
| Backtest vs paper | `StrategyRunParityService` (exact fill sequence, net P&L within one cent) | No tolerance bands or attribution of the gap; no C# tests |
| Manual orders | `OrderSubmissionAuthority.ForOperatorTicket`; live refused with `MANUAL_LIVE_INTENT_CONTRACT_NOT_REVIEWED` | No reviewed manual-intent authority contract |
| Amend / cancel | `OrderAmendmentBook`, `OrderManagementSystem.PendingAmendments` / `Cancellation` / `KillSwitch`, `CancelAllOrderOutcome` | Amendment states are implicit; a pending amendment is invisible to read models; `OrderCancelCommand` / `OrderReplaceCommand` are not called |
| Uncertain state | Recovery flags, `OrderIntentStatus.ReconciliationRequired`, cancel-all dispositions, untracked-fill audit rows | No per-order worklist or resolve actions |
| Lifecycle robustness | Strong per-file tests in `tests/Meridian.Tests/Execution/*`, each with a private fake gateway | No shared scripted broker; `ConnectionGeneration` is constant in every fixture |
| Run continuity | `StrategyLifecycleManager`, `LiveStrategyRunSession`, `RestoredPausedLiveStrategy`, `StrategyRunStore` hash chain | No per-transition crash matrix; transitions carry no open-order or exposure posture |
| Rehearsal | `LiveTradingEngineTests.GovernedRehearsal`, `DesignerPaperRehearsalTests`, `FreshHostAccountingRehearsalTests` | Three separate tests; no single command or bundle manifest |
| OMS ownership | 18 `OrderManagementSystem*.cs` partials plus internal collaborators in `OrderManagement/` | No `W11-EXEC-001` dependency test; Strategies and Ui.Shared write execution-owned records directly |

## Proposal map

The fifteen proposals and the slice that carries each.

| # | Proposal | Slice | Roadmap exit criterion served |
|---|---|---|---|
| F1 | Show what changed between strategy versions | S4 (landed, WPF outstanding) | `W13-STRAT-001` 1, 4 |
| F2 | Check that a strategy's data is ready before it runs | S2 | `W13-STRAT-001` 2 |
| F3 | Capability card for each authoring route | S3 | `W13-STRAT-001` 1, 6 |
| F4 | Test pack with independently calculated results | S6 | `W13-STRAT-001` 3 |
| F5 | QuantScript-to-Designer converter (exploratory) | S7 | `W13-STRAT-001` 6 |
| O-1 | Define how manual orders get account authority | O6 | `W13-OMS-001` 2 |
| O-2 | Test harness that scripts misbehaving brokers | O3 | `W13-OMS-001` 5 |
| O-3 | Queue for orders in an uncertain state | O7 | `W13-OMS-001` 4 |
| O-4 | Cancel/replace as its own lifecycle | O2 | `W13-OMS-001` 4 |
| O-5 | Split `OrderManagementSystem` into clear modules | O5 | `W11-EXEC-001` 2 |
| E-1 | End-to-end rehearsal as one command | E5 | `W13-STRAT-001` 8 |
| E-2 | Restart safety on every state change | E3 | `W13-STRAT-001` 7 |
| E-3 | Live authority expires and is revoked automatically | E1 (remaining) | `W13-STRAT-001` 4 |
| E-4 | Monitor a running strategy against approved limits | E4 | `W13-STRAT-001` 4 |
| E-5 | Compare paper results with the backtest | E6 | `W13-STRAT-001` 3 |

Slices from the 2026-11-18 revision that are not in this list keep their place: E2 (pin the single
governed order path), O1 (broker/account capability matrix), S5 (one shared validator) and O4
(shared order-workbench read model).

---

## Strategy formulation

### S4: Strategy version comparison (landed 2026-11-30; WPF outstanding)

- **Contract:** `StrategyVersionDiffDto` in `Meridian.Contracts/Workstation/StrategyVersionDiffDtos.cs`:
  six sections (parameters, universe, decision rules, cost assumptions, risk limits, data
  dependency), each `changed`, `unchanged` or `not-recorded`.
- **Logic:** `StrategyArtifactDiff.Compare` reads only what `StrategyArtifact.ComputeId` hashes, so
  every authoring route is covered and a non-identical artifact always itemizes at least one change.
  Scripts and code revisions are compared by digest; source text is never returned.
- **Seam:** `StrategyVersionDiffService` reaches versions only through runs visible to the caller's
  tenant and company. The default target is the current saved Designer draft under the run's own
  execution assumptions; a second run can be named instead.
- **Browser:** `strategy-screen.version-diff.tsx`, after the promotion checklist in run detail.
- **Remaining:** WPF panel consuming the same endpoint from `StrategyWorkspaceShellPresentationService`
  (`W8-WPF-PARITY-001`); a revision-history list in the Designer screen.
- **Effort:** S remaining. **Risk:** low (read-only).

### S2: Data readiness before a run

- **Add** `StrategyDataReadinessService` (Ui.Shared): builds `StrategyEngineDataAvailability` for a
  run request's symbols, bar size and date range from `DataGapAnalyzer.AnalyzeAsync`,
  `IStorageCatalogService` and the trading-calendar checks now inline in `DesignerBacktestService`.
- **Wire** `StrategyEngineValidationService.Validate` into the Designer backtest and paper launch
  paths. Blocked refuses the run; degraded proceeds only under `AllowDegradedWithEvidence` and is
  retained on the run.
- **Registry:** saved drafts need a definition (`StrategyEngineRegistry` knows only templates today).
- **Tests:** missing symbol, range short at either end, stale against `FreshnessWindow`, interior
  gap, ambiguous source; a blocked request records no run.
- **Effort:** M. **Risk:** medium (changes when a backtest is refused).

### S3: Capability card per authoring route

- **Contract:** `StrategyRouteCapabilityCard { Route, Instruments, OrderTypes, ExecutionModes,
  SupportedFields, Containment, EvidenceLevel }`, one per `StrategyAuthoringRoute`, declared in code
  beside the route's compiler.
- **Enforcement:** `DesignerStrategyPlan.TryCompile` and `DesignerLiveFields` refusals become lookups
  against the card with a stable reason code; `StrategyEngineValidationService` refuses anything the
  card does not cover. QuantScript stays `Containment = None` and paper/live-deferred until PRD-012.
- **Acceptance checklist:** replace the hard-coded covered-call check in
  `StrategyRunReadService.BuildAcceptanceChecklist` with the card's evidence level.
- **Effort:** S contract, M wiring. **Risk:** low to medium.

### S6: Independently calculated expected results

- **Add** `tests/fixtures/strategy-golden/<family>/` following `tests/fixtures/corporate-actions/golden`:
  a small synthetic bar set, the strategy inputs, and hand-calculated fills, commissions, P&L and
  headline metrics with the arithmetic written out in a sibling `.md`.
- **Test:** `tests/Meridian.Backtesting.Tests/StrategyGoldenResultTests.cs` runs the real engine per
  family (buy-and-hold, moving-average crossover, Designer equity price filter, covered call) and
  compares field by field. A deliberate cost-model change must fail it.
- **Effort:** M. **Risk:** none (tests only).

### S7: QuantScript-to-Designer converter (exploratory)

- Walk the Roslyn syntax tree already parsed in `RoslynScriptCompiler.ExtractParameters`. Convert only
  an `OnBar` handler that compares supported fields and places one order into filter, risk and trade
  cells; refuse everything else with a named construct.
- Lives in `Meridian.Strategies` (the Designer expression types are internal). Proof of equivalence
  uses the S6 pack: script and converted design must produce the same fills.
- **Depends on** S3 and S6. **Effort:** M to L. **Risk:** low (opt-in tool, no runtime path).

---

## Order management

### O3: Scripted misbehaving broker

- **Add** `tests/Meridian.TestSupport/Execution/ScriptedBrokerageGateway.cs`: one `IBrokerageGateway`
  (with connection state, recovery, amendment-recovery and open-order enumeration) driven by a
  deterministic script: duplicate and reordered reports, dropped acknowledgments, client-order-ID
  echo collisions, disconnect with a stream gap and a `ConnectionGeneration` change, diverging broker
  book, and a crash point between journal commit and outcome.
- **Add** `tests/Meridian.Tests/Execution/OrderLifecycleFaultInjectionTests.cs` over
  `OrderManagementSystem` + `FileBrokerageOrderRecoveryStore` + `ExecutionJournal` (temp directory).
- **Invariants** (seeded generator): lifecycle state is monotonic; cumulative fill never exceeds
  order quantity and each fill ID applies once; no order is dispatched twice across a restart;
  accounting handoffs equal unique fills.
- **Effort:** M to L. **Risk:** none (tests only). Each invariant failure becomes its own fix slice.

### O2: Cancel/replace as an explicit lifecycle

- **Add** `OrderAmendmentState { Requested, Acknowledged, Confirmed, Rejected, Abandoned }` owned by
  `OrderAmendmentBook`, with a retained transition per change.
- **Surface** the pending amendment on `OrderState` read models and the execution DTOs so an order
  never appears final on proposed terms before broker confirmation.
- **Wire** `OrderCancelCommand` / `OrderReplaceCommand` through the OMS so their authority is kept.
- **Tests:** extend O3 with dropped cancel acknowledgment, replace-reject, fill during cancel.
- **Effort:** M. **Risk:** medium.

### O7: Uncertain-order worklist

- **Read model:** one per-order list of recovery-required orders, ambiguous submissions, pending
  amendments, cancel-all outcomes of `Unknown` or `StillWorking`, and untracked or unresolved fills.
- **Actions:** resolve by broker evidence (through `ReconcileRecoveryOrderAsync`), acknowledge, and
  escalate, each retained through `IOperationalCaseHistoryStore` and shown in operator triage.
- **Surfaces:** Trading workspace in the browser; WPF through the same endpoint.
- **Depends on** O2. **Effort:** M. **Risk:** medium.

### O6: Manual-order account authority

- **Design first:** a reviewed contract for operator-entered orders giving scoped account authority,
  a readiness snapshot not tied to a run, the same risk checks, and an audit record equivalent to a
  promoted strategy run. Written as a blueprint and critiqued separately before any code.
- **Then paper only:** the hard refusal `MANUAL_LIVE_INTENT_CONTRACT_NOT_REVIEWED` stays for live
  until the contract is accepted and separately authorized.
- **Effort:** M. **Risk:** high (L3 if it ever reaches live; design and paper are L2).

### O5: OMS decomposition with the ownership test

- **First** the `W11-EXEC-001` dependency test in `tests/Meridian.Tests/Architecture/`: no project
  outside Execution constructs `ExecutionJournal` / `FileBrokerageOrderRecoveryStore` or calls
  `ExecutionAuditTrailService.RecordAsync`. Current violations (Strategies, Ui.Shared) start on an
  explicit allow-list that only shrinks.
- **Then** one extraction per PR behind internal interfaces (recovery, kill switch, amendments,
  journal), with O3 as the regression net and the [god-file burn-down](god-file-burn-down-plan.md)
  as the tracker. No behaviour change; each PR stays under 40 files.
- **Effort:** L (rolling). **Risk:** low per PR.

---

## Governed strategy execution

### E1 (remaining): Authority that expires and is revoked on drift

- **Add** a readiness-snapshot reference to `StrategyLiveAuthorization` and check it in `AcquireAsync`.
- **Revoke automatically**, with a retained reason, when the strategy artifact, data version, limits
  or account scope drift from the grant.
- **Pause proactively:** a live run whose grant expires or is revoked is paused, not left running
  with every order refused.
- **Surfaces:** reason shown in the browser promotion history and a first WPF status view.
- **Tests:** revoke racing a submit never dispatches after the revoke commits; restart preserves
  revocation; each drift cause.
- **Effort:** S to M. **Risk:** high (execution path; separate critique required).

### E3: Restart safety on every transition

- **Test matrix** over `StrategyRunLifecycleEventType`: for start, pause, stop, resume, fault and
  revision change, inject a crash between intent and outcome and a concurrent second command, then
  restart and assert the committed outcome and no repeated broker action.
- **Record** open orders, exposure and cancellation outcomes on each transition.
- **Reconcile before resume:** a run with an unreconciled broker-side change stays paused.
- **Depends on** O3. **Effort:** M. **Risk:** high.

### E4: Monitoring against approved limits

- **Mandate** on the grant: exposure, turnover, drawdown and slippage limits recorded at promotion.
- **Monitor** fed by `LiveRunMetricsTracker` and `LiveRunBook`; a soft breach raises a governance
  exception, a hard breach pauses the run. `GovernanceExceptionService` gains durable storage first.
- Thresholds are validated Options, never hard-coded.
- **Depends on** E1, E3. **Effort:** M. **Risk:** medium.

### E6: Paper versus backtest

- **Extend** `StrategyRunParityService` with tolerance bands and a gap attributed to costs, timing and
  missed fills, per fill and per symbol; expose it through `StrategyRunReadService`.
- **Add** the missing C# tests, using S6 fixtures.
- **Effort:** M. **Risk:** low (read-only).

### E5: End-to-end rehearsal as one command

- **Join** the Designer and governed tests into one scripted path: formulate, backtest, reviewed
  paper run, authorized run against a paper gateway in live-mode simulation, observed fills,
  reconciliation, accounting handoff.
- **Bundle:** one manifest listing artifact, runs, authority, journal, reconciliation and handoff
  with hashes, labelled `synthetic-verified`, retained locally as well as in CI.
- **Entrypoint:** a `buildctl` command and Make target.
- **Depends on** most slices above. **Effort:** M. **Risk:** low.

---

## Sequencing and dependencies

| # | Slice | Depends on | Size | Risk |
|---|---|---|---|---|
| 1 | S4 version comparison | n/a | S–M | low |
| 2 | O3 scripted broker | n/a | M–L | none |
| 3 | S2 data readiness | n/a | M | med |
| 4 | S3 capability card | n/a | S–M | low–med |
| 5 | E1 authority expiry and drift | n/a | S–M | high |
| 6 | O2 cancel/replace lifecycle | O3 | M | med |
| 7 | O7 uncertain-order worklist | O2 | M | med |
| 8 | E3 restart safety | O3 | M | high |
| 9 | E4 limit monitoring | E1, E3 | M | med |
| 10 | S6 independent results | n/a | M | none |
| 11 | E6 paper versus backtest | S6 | M | low |
| 12 | O6 manual-order authority | design review | M | high |
| 13 | E5 one-command rehearsal | most of the above | M | low |
| 14 | O5 OMS decomposition | O3 | L (rolling) | low per PR |
| 15 | S7 QuantScript converter | S3, S6 | M–L | low |

Slices 2, 3, 4 and 10 can run as parallel lanes. If you do, initialize
`docs/ai/parallel-task-manifest-template.md`.

## Implementation checklist

- [x] S1: strategy-artifact identity, registry, and run binding
- [x] E1 (first part): expiring, manually revocable live authorization checked per order
- [x] S4: strategy version comparison (shared seam and browser)
- [ ] S4: WPF version comparison and Designer revision history
- [ ] O3: scripted misbehaving broker and lifecycle invariants
- [ ] S2: data readiness before backtest and paper runs
- [ ] S3: capability card per authoring route
- [ ] E1 (remaining): readiness reference, drift revocation, proactive pause, WPF status
  - Proactive pause slice (PR #4800): a live run whose grant expired or no longer matches its
    artifact is paused with a retained reason (`StrategyLiveAuthorizationService.AttachAuthorityDriftHandler`).
    Not yet: readiness-snapshot reference, automatic revocation on data or limit drift, WPF status.
- [ ] O2: explicit cancel/replace lifecycle
- [ ] O7: uncertain-order worklist
- [ ] E3: restart safety on every transition
- [ ] E4: monitoring against approved limits
- [ ] S6: independently calculated expected results
- [ ] E6: paper versus backtest attribution
  - First slice (PR #4800): `StrategyRunParityService` keeps its strict verdict and adds a banded
    verdict (`Strategies:Parity:Tolerance`) with gap attribution over a read-side `TradeEconomics`
    projection, so backtest-in-price slippage and paper explicit costs do not read as a gap; browser
    cost waterfall. Not yet: separating backtest slippage from price (fill models keep no pre-slippage
    price), ledger-posted fills in the parity path.
- [ ] O6: manual-order account authority (design, then paper only)
- [ ] E5: one-command end-to-end rehearsal
- [ ] O5: `W11-EXEC-001` dependency test and OMS decomposition (rolling)
- [ ] S7: QuantScript-to-Designer converter (exploratory)
- [ ] E2 / O1 / S5 / O4: path pinning, broker capability matrix, shared validator, order-workbench read model
  - O4 first slice (2026-12-24): per-order timeline read model `OrderTimelineProjection`
    (`src/Meridian.Execution/OrderManagement/`) over the execution journal and the recovery state, at
    `GET /api/execution/journal/orders/{orderId}/timeline`, shown in the browser Trading detail pane.
    A broker outcome the OMS holds as awaiting evidence, and an unconfirmed cancel or replace, read
    `OutcomeUnknown` and are never terminal (exit criterion "pending, disputed, or indeterminate broker
    state stays visible"). Not yet: WPF consumption, booking from the ledger, the risk verdict and the
    pre-trade preview (not retained per order).

## Validation per slice

- Targeted tests only:
  `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~<Area>` (or the
  `Targeted Test` workflow with `mode=dotnet-filtered` when local runs are unreliable).
- UI slices: `npm --prefix src/Meridian.Ui/dashboard run test` plus `Meridian.Wpf.Tests` filters.
- High-risk slices (E1, E3, O2, O6) get a separate AI critique pass for execution/risk, storage, and
  accounting before merge.
- `Meridian CI / quality-gate` stays the authoritative merge gate.

## Out of scope / guardrails

- No live broker activation, credential changes, or release certification.
- No mobile surfaces.
- Model-generated suggestions never create or extend a live authorization.
- Arbitrary-code (QuantScript) live execution stays deferred until PRD-012 isolation lands.
- A comparison, readiness result, or parity report is evidence only; none of them grants approval.

## Open decisions

1. Default live-authorization lifetime (proposal: 1 trading day, renewable) and who may renew
   in the single-operator envelope (see `W14-ATTEST-001`).
2. Whether a hard limit breach also cancels open orders or only pauses (proposal: pause only;
   cancel stays an explicit operator action).
3. ~~Whether cost assumptions and risk limits become authored fields on the Designer document.~~
   Decided in PR #4800: optional authored `CostAssumptions` and `RiskLimits` on the document; absent
   fields keep the engine defaults and the same artifact id. Paper applies them only where the
   host-wide paper cost model allows, and says so.
4. Whether the uncertain-order worklist reuses the reconciliation break queue or the lighter
   operator-triage items (proposal: operator triage over `IOperationalCaseHistoryStore`).
