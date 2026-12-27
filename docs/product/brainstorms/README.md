# Brainstorm Register and Consolidated Opportunity Backlog

**Status:** consolidated brainstorm register (decision input; not delivery or readiness evidence)
**Owner:** core-team
**Reviewed:** 2026-12-17
**Source baseline:** `main` at [`93fd0cd0b572`](https://github.com/rodoHasArrived/Meridian-main/commit/93fd0cd0b572e1f3963943387a1380ae001e4252)

> This page replaces seven separate dated brainstorms with one register. It records what each
> session proposed, what has shipped since, and the opportunities still open, grouped by theme.
> It does not move a roadmap row. The roadmap registry (`docs/roadmap/README.md`,
> `docs/roadmap/data/*.yml`) stays authoritative for status and sequencing. "State" below is a
> source inspection at the baseline commit, not test or release evidence. File anchors may drift.

## Current state snapshot

This review is refreshed at the 2026-12-17 inspected revision. The source and roadmap now show:

- The browser workstation and WPF desktop workstation are active co-equal lanes. Browser screen
  consolidation and WPF parity remain in progress under `W8-UX-CONSOL-001` and
  `W8-WPF-PARITY-001`; they consume shared UI services and contracts rather than forked business
  state.
- The shared operator inbox, triage, worklist and notification seams are implemented across
  browser-facing endpoints and WPF view models. Production triage persistence may use PostgreSQL;
  synthetic hosts use a file store and missing production configuration fails unavailable rather
  than borrowing demo state.
- Reconciliation, close readiness, amount provenance and period work are active foundation lanes.
  `W10-SEAM-001`, `W10-PROV-001`, `W10-RECON-001`, `W10-MARK-001` and related rows remain in
  progress or planned rather than complete.
- Fund accounting, capital and intercompany work continues in `W12-*` rows. Several intercompany
  rows are accepted or ready for acceptance, but that is not a release claim for the overall fund
  operations product.
- Strategy and OMS work remains in progress under `W13-STRAT-001` and `W13-OMS-001`. Shared data
  trust, preflight, pause policy and the complete order-management journey are not yet delivered
  by this source inspection.

## How to use this folder

- **Start here.** Read the [open backlog](#open-opportunity-backlog) for ideas not yet built. Each
  row keeps its origin ID (for example `SOG-F1`) so older reviews, PRs and ledger entries still
  resolve.
- **Read the full original reasoning** through the pinned [source session](#source-sessions) links.
  The originals were removed from the tree on 2026-12-15. Git history keeps them, and the links
  point to their last version.
- **Active domain assessment:** [Fund capital architecture and development opportunities](fund-capital-discovery.md)
  stays a separate living document. It holds the financial challenge cases for `W12-CAPITAL-001`.
- **Adding a new session:** add a row to [Source sessions](#source-sessions), put new open ideas
  in the matching theme table with a new origin prefix, and append the session to the brainstorm
  skill ledger (`.claude/skills/meridian-brainstorm/brainstorm-history.jsonl` and its `.agents/`
  mirror). Write a separate dated file only when a session needs long-form reasoning that would
  swamp this page. Index that file here and in [Review History](../review-history.md).
- **Claim rule:** a brainstorm row is an idea, never a status claim. Re-check source before
  building from any row.

## Source sessions

| Prefix | Session | Date | Ideas | Outcome at baseline | Original |
| --- | --- | --- | --- | --- | --- |
| `HV` | High-value code, market-researched prioritization | 2026-07-01 | 10 | 1 built, 6 partial, 3 not started | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/high-value-code-brainstorm-2026-07.md) |
| `UI` | Browser workstation UI improvements | 2026-07-02 | 9 | 8 built, 1 partial | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/web-ui-improvements-brainstorm-2026-07.md) |
| `DPA` | Data provider and accounting code lanes | 2026-07-05 | 10 | All 10 complete (2026-07-15) | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/data-provider-accounting-brainstorm-2026-07.md) |
| `XL` | Excel onboarding workbook and provider connection UX | 2026-07-14 | 5 | 2 built, 3 not started | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/excel-onboarding-workbook-brainstorm-2026-07.md) |
| `DEP` | Functionality deepening of existing subsystems | 2026-07-28 | 11 | 1 shipped, 6 partial, 4 not started | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/functionality-deepening-brainstorm-2026-07.md) |
| `SET` | Settings and preferences configurability | 2026-11-16 | 7 | 4 built, 3 not started | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/settings-preferences-brainstorm-2026-11-16.md) |
| `SOG` | Strategy, order management and governed execution | 2026-12-03 | 15 + 4 cross-cutting | 2 built, 10 partial, 7 not started | [pinned](https://github.com/rodoHasArrived/Meridian-main/blob/1773916f6700219f8c57999eed788c3582577031/docs/product/brainstorms/strategy-oms-governance-brainstorm-2026-12-03.md) |
| `CAP` | Fund capital architecture and development opportunities | 2026-12-11, updated 2026-12-14 | ranked list | Kept in place: [fund-capital-discovery.md](fund-capital-discovery.md) | — |
| `CUR` | Current-state operator, evidence and close opportunities | 2026-12-17 | 4 | Open: cross-lane action handoff, close replay, Number Passport and reciprocal intercompany review | — |
| `REV` | Report approval evidence and desktop parity | 2026-12-17 | 2 | One approval-evidence parity slice implemented in the task branch; one evidence drill-through opportunity remains open | — |
| `IDR` | Investment discovery and research origination | 2026-12-17 | 20 | Research hypotheses and existing workflow boundaries; [review](../reviews/investment-discovery-review-2026-12-17.md) | — |
| `HLS` | Holdings risk and cross-domain product review | 2026-12-21 | 28 | 4 built (holdings loss study); the rest open: [review](../reviews/holdings-loss-study-2026-12-21.md) | — |
| `HSC` | Forward-looking scenarios and financial resilience | 2026-12-22 | 24 | 5 built (holdings scenario); the rest open: [review](../reviews/holdings-scenario-2026-12-22.md) | — |
| `HPR` | Loss studies on current holdings and product review | 2026-12-23 | 26 | 6 built (period replay); the rest open: [review](../reviews/holdings-period-replay-2026-12-23.md) | — |
| `HSR` | Kept scenarios, comparisons over time and choices side by side | 2026-12-24 | 26 | 7 built (kept scenarios and choices); the rest open: [review](../reviews/holdings-scenario-records-2026-12-24.md) | — |
| `PAH` | Historical attribution and research continuity | 2026-12-18 | 3 | Browser date selection builds on the retained attribution comparison; evidence-linked financing and cross-surface continuity remain hypotheses | — |

Related follow-up reviews: [Strategy/OMS governance review (2026-12-06)](../reviews/strategy-oms-governance-review-2026-12-06.md)
re-checked the `SOG` ideas and added two missed gaps. [Recurring opportunity review (2026-12-03)](../reviews/recurring-opportunity-review-2026-12-03.md)
recorded the `SET` delivery through the configuration review.

## Delivered since the sessions

These ideas no longer need a backlog row. They are regression surfaces now.

| Origin | Delivered capability | Anchor |
| --- | --- | --- |
| `DPA-1`…`DPA-5` | Supervised streaming diagnostics, `SecurityId`-backed symbol spine, unified data-quality model and browser dashboard, typed backfill progress and SLA history, typed provider failure and rate-limit state | 2026-07-15 completion record in the pinned original |
| `DPA-6`…`DPA-10` | Mark-to-market postings (`DailyMarkToMarketService`), automated journal drafts, governed closing entries and reopen, one ledger spine over `ILedgerJournalStore`, durable fill-to-ledger admission | Same record. Residual limits: linear greatest-as-of JSONL scan, 0.95 governed-derived reconciliation confidence, partition restart on book/period/policy rollover |
| `HV-4` | Statement connector library: IB Flex, OFX, BAI2, CAMT, Alpaca, CSV | `src/Meridian.FinancialOperations/Reconciliation/Connectors/`, `StatementConnectorRegistry` |
| `HV-7`, `SOG-F4` | Retained run comparison in browser and WPF | `StrategyRunReadService.CompareRunsAsync`, `RunComparisonDto`, WPF `StrategyRunBrowserViewModel` |
| `UI-2`…`UI-9` | Freshness chips, palette actions, copy-link and saved views, notification center, URL operating scope with default scope, dense-grid virtualization, chart crosshair sync, pop-out companion panes | `components/ui/freshness-chip.tsx`, `command-palette.actions.ts`, `lib/view-state-envelope.ts`, `notification-center.tsx`, `chart-sync.tsx`, `companion-pane-window.tsx` |
| `XL-1`, `XL-2` | Onboarding workbook download and multi-sheet preview (values-only `XlsxWorkbookWriter`, no new package) | `GET /api/workstation/data/uploads/templates/workbook`, `POST /api/workstation/data/uploads/workbook/preview` |
| `DEP-1` | Portfolio-aware risk rules with severity semantics and `Escalate` parking | `CompositeRiskValidator`, `GrossExposureRule`, `SymbolConcentrationRule` |
| `DEP-4` | Reconciliation matching floor: best-first assignment, split groups, business-day calendars | PR #2541 (2026-07-28) |
| `SET-1`…`SET-4` | Server-side operator preferences, one browser/WPF preference vocabulary, notifications and quiet-hours panel, rebindable saved shortcuts in both clients | `GET/PUT /api/workstation/operator/preferences`, `OperatorPreferenceVocabulary`, `DesktopOperatorPreferenceSync` |
| `SOG-O1` | Order admission preview. It already existed when the session ran. | `OrderPreviewService`, `POST /api/execution/orders/preview` |
| `SOG-F2` (part) | Deflated Sharpe and overfitting probability on Strategy Builder sweeps | `SelectionBiasStatistics`, `StrategyBuilderSelectionEvidence` (#3940) |
| Review 2026-12-06 | Strategy Builder combination study and period study | `POST /api/workstation/strategy/builder/combination`, `.../periods` |
| `CAP` 2026-12-13/14 | Record-date distributions, investor period statements, capital liquidity ladder, class time-weighted return | `FundCapitalEndpoints` previews; see the fund capital document |

## Open opportunity backlog

States: **Partial** means some of the proposal exists and the remaining gap is named. **Not
started** means no matching code was found at the baseline. Effort: S = days, M = 1–2 weeks,
L = 1+ month.

| Origin | Opportunity | State at 2026-12-18 review | Effort | Smallest useful experiment |
| --- | --- | --- | --- | --- |
| `PAH-1` | Trace financing lines in a historical run comparison to retained contributing evidence | Proposed; comparison calculates lines, but a provenance drill-through was not established by this review. | M | Compare a synthetic month with a charge and an offset, and expose the existing selected evidence without a second selection algorithm. |
| `PAH-2` | Carry a historical attribution question between browser and desktop | Proposed; desktop consumes the same service but its date selection and scoped handoff require investigation. | M | Reopen one authorized run and date without repeating an action; reject ambiguous scope. |
| `PAH-3` | Distinguish an unavailable snapshot window from an observed flat result throughout research | Proposed cross-surface audit; the attribution service already rejects summary-only runs. | M | Test a summary-only run and a genuine zero in one neighboring consumer; retain distinct messages. |

### 1. Data trust into strategy and execution

The central finding of `SOG`: cross-provider reconciliation (`CrossProviderComparisonService`,
`CrossProviderToleranceResolver`, `GapAnalyzer`, `ProviderDegradationScorer`) still has no consumer
in Backtesting, Strategies, Execution or Risk. The platform's main differentiator does not yet
reach a strategy decision or an order.

| Origin | Opportunity | State at baseline | Effort | Roadmap owner | Smallest next increment |
| --- | --- | --- | --- | --- | --- |
| `SOG-F1` | Data-trust check in backtest preflight and a per-run data-quality fingerprint | Not started. `BacktestPreflightService` checks replay coverage and the Security Master gate only. | M | `W13-STRAT-001` | `IDataTrustQuery` beside `ValidateReplayCoverage`, with one two-provider divergence fixture |
| `SOG-X2` | Shared `DataTrustStamp` contract used by preflight, reference price and pause policy | Not started | S | `W13-STRAT-001` | Define with `SOG-F1` so the three consumers share one shape |
| `SOG-F3` | Provider-sensitivity run: rerun one backtest per provider and compare P&L | Not started. `BacktestRequest` has no source pin; only `BacktestInputCoverage.SourceMix` is recorded. | M | `W13-STRAT-001` | Backtest-only source pin on `CompositeHistoricalDataProvider` |
| `SOG-O4` | Reconciled reference price for `PriceCollarRule` and `FatFingerRule` | Partial. `FatFingerRule` reads `IPortfolioExposureProvider.TryGetTriggerReferencePrice`; collars read one feed. | S–M | `W13-OMS-001` | `IReferencePriceSource` with a single-provider implementation (no behaviour change) |
| `SOG-G1` | Per-strategy pause on degraded data (entries paused, exits allowed) | Not started. Only an operator pause exists (`StrategyLifecycleManager.PauseAsync`). | M | `W13-STRAT-001` | `DataTrustPolicy` on live strategy options; test that a degraded score emits no entry intent |

### 2. Research validity and promotion governance

| Origin | Opportunity | State at baseline | Effort | Roadmap owner | Smallest next increment |
| --- | --- | --- | --- | --- | --- |
| `SOG-F2` | Durable trial ledger per artifact so trial counts include earlier runs | Partial. Statistics exist for builder sweeps; earlier trials are typed in; no count on `StrategyArtifact`. | M | `W13-STRAT-001` | Persist a trial counter in the sweep fingerprint |
| `SOG-F5` | Hypothesis and falsification criterion checked at promotion | Partial. `FalsificationCriterion` is recorded on the investment thesis (`StrategyBuilderEvidenceModels`); promotion does not check it. | S | `W13-STRAT-001` | "Unset or unevaluated" warning in `PromotionApprovalChecklist` |
| `DEP-3` | Align `BacktestToLivePromoter.EvaluatePromotionThresholds` with the enforced walk-forward policy | Done 2026-12-15 by deletion. The helper had no production caller, so it was removed with its F# interop entry. `PromotionService` is the only evaluation path and enforces all four walk-forward criteria. | S | — | None |
| `SOG-G4`, `DEP-3` | Promoted-evidence drift monitor and auto-demotion record | Partial. `StrategyRunParityService` compares a run with its parent on P&L and fills, and sets the parent's assumed slippage beside the run's cost against decision prices (`StrategyRunCostComparison`). No band, monitor or demotion record. | S–M (slippage), L (all) | `W13-STRAT-001` | Store the promoted run's slippage distribution on the promotion record |
| `HV-7` | User-facing reproducibility manifest for a run | Partial. Retained-entry digest and `EngineRunManifest` exist; no operator-facing manifest. | M | — | Surface the existing digest and inputs on the run detail |
| `IDR-O05` | Guarded earnings yield | Not established for issuer facts and share-class prices. | L | — | Verify share-class and split compatibility before calculating a ratio. |
| `IDR-O06`–`O07` | Comparable reported growth and margins | EDGAR retains fact evidence; same-period, restatement and denominator rules require explicit admission. | M | — | Compare two admissible same-unit periods without substituting missing facts. |
| `IDR-O12` | Desktop discovery journey | Shared discovery routes exist; WPF has no equivalent discovery panel. | M | `W8-WPF-PARITY-001` | Consume the shared screen and retained-population contracts; validate on Windows. |
| `IDR-O13` | Financing-adjusted bond research | Bond and financing evidence have distinct scopes and dates. | L | — | Compare same-currency, dated funding and bond assumptions with both sources visible. |
| `IDR-O14` | Bond agency-rating conflict explanation | Bond screening exposes missing and conflicting rating gaps. | M | — | Show eligible observations for one agency and cutoff without inventing an ordinal. |
| `IDR-O16` | Frozen-population relative-value study | Pair-statistics and population seams exist; a joined journey needs validation. | M | `W13-STRAT-001` | Select a pair and verify common observations, basis and currency. |

### 3. Order management and execution safety

| Origin | Opportunity | State at baseline | Effort | Roadmap owner | Smallest next increment |
| --- | --- | --- | --- | --- | --- |
| `SOG-G3` | Risk-decision journal read model | Partial. Outcomes are stamped into order audit (`OrderManagementSystem.RiskOutcomes.cs`) and searchable; no dedicated read model. Listed as deferred in `W9-SAFETY-007`. | M | `W9-SAFETY-007` follow-up | Short ADR on recording all checks versus non-passes with sampling |
| `SOG-O3` | Recovery inbox for orders unresolved after reconnect or restart | Partial. `BrokerageOrderRecoveryJournal` holds them; no endpoint or UI. | M | `W13-OMS-001` | Map each unresolved state to its safe actions; read endpoint |
| `SOG-O2` | Order lifecycle timeline with raw broker observations | Partial. `GET /api/execution/journal/orders/{orderId}` exists; the browser journey view omits reference and authority; nothing in WPF. | M | `W13-OMS-001` | Carry `reference` and `authority` through the TS `JournalEvent` |
| `SOG-O5` | Scripted broker-fault harness over `PaperTradingGateway` | Not started | M | `W13-OMS-001` | Fault-injecting decorator with a duplicate-fill scenario |
| `SOG-G5` | One-click kill-switch drill on paper with a dated record | Not started. Kill switch and cancel-all exist; promotion only has a review flag. | S | `W9-SAFETY-007` follow-up | Write the drill as an integration-test scenario first |
| `SOG-G2` | Limit-headroom board (strategies × rules) | Partial. `GET /api/risk/headroom` and the Trading → Risk board show used, limit and room left per rule and symbol, nearest first ([guide](../../operators/risk-limit-board.md)). No per-strategy split and no desktop board. | M | `W13-OMS-001` | Per-strategy attribution of positions, then a strategy column |
| `SOG-X1` | One ID chain: decision → intent → order → fill → ledger | Partial. `IntentId` binds to the order; `DesignerDecisionRecorder` exists unlinked. A strategy run now retains its decision price on each order (`OrderRequest.DecisionReference`) and execution quality splits cost into decision→dispatch and dispatch→fill. No decision ID is carried, and unfilled quantity has no opportunity cost. | M–L | `W13-OMS-001` | Add `DecisionId` to the intent contract |
| `DEP-11` | Full order state machine with legal transitions | Partial. `OrderLifecycleManager` was replaced by `OrderStateTable`, which blocks terminal→non-terminal moves only. | S | `W13-OMS-001` | Explicit transition table with rejection tests |
| `DEP-1` | Risk residuals | Partial. The workstation no longer shows the empty VaR tile; the [holdings loss study](../../operators/holdings-loss-study.md) calculates it with its evidence (2026-12-21). The always-empty `Var95` contract field remains in `WorkstationEndpoints.PositionValuation.cs`. `RiskContext.RecentOrderRate` was removed; order rate lives in `OrderRateThrottle`. | S | — | Remove the `Var95` field once no client reads it |
| `HV-1` | Paper/live TCA and best-execution report pack | Partial. Session cost analysis is shown in the browser (`trading-screen.paper-session-tca.tsx`) and on the desktop (`PaperSessionTcaViewModel`); there is no report pack. Shortfall from the decision price is in the journal's execution-quality report, not in the session report. | M | — | Report pack over the existing session TCA endpoint |
| `HV-2` | Alpaca gateway inside promotion and governance | Partial. Gateway is wired through `ProviderFactory` and used by brokerage sync and reconciliation; promotion and governance do not reference it. Live authority stays out of scope under `W13-OMS-001`. | M | `W13-OMS-001` | None until live authority is in scope |

### 4. Reconciliation and close

| Origin | Opportunity | State at baseline | Effort | Roadmap owner | Smallest next increment |
| --- | --- | --- | --- | --- | --- |
| `DEP-5` | Break intelligence: clustering, taught match rules, tolerance what-if | Partial. Break lineage fingerprints and bulk casework dry run exist; no clustering, learned rules or what-if replay. | L | `W10-RECON-001` (in progress), `-002` (planned), `-003` (in progress), `-004` (planned) | Follow the roadmap rows |
| `DEP-7` | Period evidence-completeness certificate on close | Not started. `EvaluateCloseReadiness` returns typed blockers; no retained certificate. | M | — | Certificate record built from the existing readiness DTO |
| `DEP-8` | Statement coverage calendar and missing-statement chase | Not started. `StatementFetchSchedulerService` runs schedules but projects no coverage. | S | — | Expected-versus-received matrix from `StatementFetchSchedule` |
| `HV-3` | Reconciliation break-resolution agent with approval gates | Partial. MCP tools are read-only (`list_reconciliation_breaks`, `get_reconciliation_break`); no propose/resolve tool. | M | — | Propose-only MCP tool that drafts a resolution for operator approval |
| `CUR-2` | Close rerun and restatement comparison | Partial. Close readiness, report snapshots and diff primitives exist; an operator cannot yet rerun one retained close against changed evidence and compare the resulting blockers, journals and report lines. | L | `W10-SEAM-001`, `W10-PROV-001`, `W12-YEND-001`, `W12-FINRPT-001` | Snapshot inputs and close parameters by digest, run a no-post preview, and use `ReportSnapshotDiffEngine` plus the journal draft queue to show changed values, removed blockers and approval-required restatements |
| `CUR-4` | Reciprocal intercompany exception workbench | Partial. Reciprocal confirmation, amendment, profile, accrual and pairing seams exist across `W12-IC*` rows, but the operator journey is split across separate foundations. | M–L | `W12-ICPAIR-001`, `W12-ICCONFIRM-001`, `W12-ICAMEND-001`, `W12-ICCOMPOUND-001` | One shared exception queue for two legal entities: compare terms and balances, retain both-book evidence, propose matched entries or adjustments, and require governed approval before any posting |

### 5. Built but not wired: platform activation

| Origin | Opportunity | State at baseline | Effort | Roadmap owner | Smallest next increment |
| --- | --- | --- | --- | --- | --- |
| `DEP-2` | One alerting spine: SLO evaluation loop, dispatcher in DI, delivery | Mostly implemented. `ServiceObjectiveMonitor` evaluates the objectives in the workstation host and alerts reach the browser notification center and the desktop System Health page. Alerts are in memory only and leave the host only through Prometheus. | S | — | Persist alerts across a restart; route `BackpressureAlertService` and disk alerts through the dispatcher |
| `DEP-6` | Approval matrix that enforces: route binding, governed policy changes, delegation and escalation | Not started. Routes use per-route `RequireAnyPermission`. | M | — | Endpoint filter that binds one approval-matrix row to one route |
| `DEP-9` | Closed-loop backfill: market-calendar sweeps, post-remediation verification | Partial. `ScheduledBackfillService` is now hosted (`BackfillScheduleStartup`) with endpoints; it uses UTC calendar days and does not verify remediation. | M | — | Market-calendar session filter, then a re-check after each gap fill |
| `DEP-10` | Mark source and age on every position surface; fail-closed stale marks | Partial. `StalePricePolicy` exists but defaults to `Disabled`; `ExecutionPosition.MarkSource` exists; position DTOs carry no mark age. | S | `W10-MARK-001` (in progress) | Follow the roadmap row |

### 6. Fund capital

The ranked list, challenge cases and implementation contract live in
[fund-capital-discovery.md](fund-capital-discovery.md) (`W12-CAPITAL-001`, in progress). State of
its "next" items at the baseline:

| Origin | Opportunity | State at baseline |
| --- | --- | --- |
| `CAP-1` | Feed the liquidity ladder from the commitment register, funding intake and struck dealings instead of pasted CSV | Done for one ledger book (`FundCapitalLiquidityService`). Bank cash and redemption payment days are still entered. |
| `CAP-2` | Retain struck dealings, statements, ladders and class returns with the report-pack workflow by input digest | Partial. Dealings, distributions and statements are retained in the unit register (`FundUnitRegisterService`). Ladders, class returns and the report-pack link are not. |
| `CAP-3` | WPF parity for the fund-capital previews | Not started. This now includes the unit register, its journal and payment drafts, and the cash plan. |
| `CAP-4` | Post unit-distribution payables through the governed journal path | Done as drafts (`FundUnitJournalIntakeService`), with payments and an unpaid balance per investor. Payments are not yet matched to bank lines. |
| `CAP-5` | Feed the class register from posted dealing journals | Superseded. The register is the source and drafts the journals; the comparison covers orders and distributions. |

### 7. Onboarding, integrations and data access

| Origin | Opportunity | State at baseline | Effort | Smallest next increment |
| --- | --- | --- | --- | --- |
| `XL-3` | Commit rails per domain (securities, entities, accounts, chart of accounts, opening balances) and an annotated results workbook | Not started. Upload routes stop at preview; only bank statements commit. | M–L | Securities rail over `ISecurityMasterImportService` |
| `XL-4` | "Get connected" hub linking providers to the imported universe | Not started | M | Compose the existing provider setup panel with the imported symbol list |
| `XL-5` | Round-trip bulk maintenance: export, edit, diff, amend | Not started | L | After `XL-3` |
| `HV-5` | Query workbench over the local store | Partial. Governed retained-execution queries run on `DuckDbQueryService`. Free-form SQL is deliberately not accepted. | M | Keep the governed shape; widen query templates rather than add raw SQL |
| `HV-6` | Python `meridian` client package | Not started | M | Generate from the existing API contracts |
| `HV-8` | LEAN / NautilusTrader data-feed bridge | Partial. LEAN data export and cross-engine result checks exist; no feed bridge. | M | — |
| `HV-9` | Governed investor report delivery ("portal-lite") | Partial. Delivery receipts and a `SecurePortal` delivery mode exist; no investor-facing surface. Needs a security review of outward surfaces first. | L | — |
| `HV-10` | Data-cost savings meter | Not started. Only acquisition cost estimates (`AcquisitionCostModel`, `BackfillCostEstimator`). | S | Reuse the estimator against retained volume |

### 8. Operator UX and settings

| Origin | Opportunity | State at baseline | Effort | Smallest next increment |
| --- | --- | --- | --- | --- |
| `UI-1` | Replace remaining per-screen polling with push | Partial. SSE serves quotes, notifications and report runs; about 12 dashboard files still poll. | M | Move the next-busiest poller onto `StreamBroadcaster<TPayload>` |
| `UI-2` | Finish freshness-chip adoption | Partial. Some screens still render ad hoc `asOfLabel`. | S | Replace the remaining ad hoc labels |
| `SET-5` | Export/import "my workstation" bundle (allow-listed, diff before merge or replace) | Not started | M | Allow-list schema over `view-state-envelope.ts` |
| `SET-6` | Searchable settings registry with palette deep links and scope badges | Not started | S–M | Registry module feeding the command palette |
| `SET-7` | Persisted WPF config profiles with diff and rollback | Not started. `SettingsConfigurationService.CreateProfile` still adds to an in-memory list. | M–H | Persist through `ConfigStore` with an audit entry |
| `SET-1` residual | Default-layout id in operator preferences | Not started. `OperatorPreferenceValuesDto` has no layout field. | S | Add the field; browser and WPF read it |
| `SET-3` residual | Apply the WPF notification sound choice | Not started. `SoundType` is stored but never played. | S | Play or remove the option |
| `SOG-X4` | Shared min/max downsampling for WPF charts | Not started. `DataSamplingService` is unused by WPF. | M | Wire it into one ScottPlot surface with a 1M-point benchmark |
| `SOG-X3` | Recorded sessions as strategy/OMS regression fixtures | Partial. One provider-level replay test (`PolygonRecordedSessionReplayTests`). | M | After `SOG-O5` |
| `CUR-1` | Durable cross-lane action handoff | Partial. Browser endpoints already expose operator inbox, triage and worklist contracts; PostgreSQL/file triage stores and WPF inbox presentation exist, but browser and WPF do not yet present one durable claim, handoff and resolution journey. | M | `W8-WPF-PARITY-001`, `W10-SEAM-001`, `W10-PROV-001` | Give each work item one stable `WorkItemId`, owner state and auditable next action in the shared triage contract; consume it consistently in browser and WPF without granting extra authority |
| `CUR-3` | Number Passport cover strip | Partial. Amount provenance, evidence graphs, proof drawers and ledger report packs exist, but not every amount has the same one-line passport across screens. | M | `W10-PROV-001`, `W11-PASSPORT-001`, `W10-SEAM-001` | Render subject, as-of date, source, validation state, journal/report linkage and first-blocker reason beside ledger and report amounts; drill to the existing evidence drawer rather than duplicating detail |

### 9. Reporting evidence and approval

| Origin | Opportunity | State at baseline | Effort | Roadmap owner | Smallest next increment |
| --- | --- | --- | --- | --- | --- |
| `REV-2` | Report-line source evidence drill-through | Partial. The browser comparison links a changed line to run evidence, while WPF presents retained source IDs; neither opens the exact contributing source row or calculation evidence from that line. | M | `W10-PROV-001`, `W11-PASSPORT-001`, `W12-FINRPT-001` | Route one changed monetary line from the retained review into the existing amount/evidence surface using its exact run and snapshot references; absent references stay unavailable and are never recomputed |

## Cross-cutting patterns

Each session found the same few problems from a different angle.

1. **Built but not wired, declared but dead.** Tested components with no runtime caller: the
   cross-provider reconciliation outside the data layer (`SOG`), `DataSamplingService` (`SOG-X4`).
   The alerting registries (`DEP-2`) were in this group until 2026-12-22. Wiring or deleting these
   is usually cheaper than any new surface.
2. **Silent failure is the common enemy.** Swallowed errors, "enabled" shown as "connected",
   cost-basis marks shown as live, previews that look like postings. Each fix replaces a silent gap
   with correct behaviour or a visible, typed signal (`DPA`, `DEP-10`, `SOG-G1`).
3. **Evidence productization.** TCA, reproducibility manifests, close certificates, import-run
   records and capital previews all need one artifact shape: typed payload, lineage, approval
   state and a timeline entry. Reuse the report-pack retention path instead of inventing formats
   (`CAP-2`, `DEP-7`, `HV-7`).
4. **Land in existing governed seams.** Imports, distributions and close evidence should go through
   the security master import service, setup drafts, the journal draft queue and report-pack
   retention. They then inherit approval, balance and lineage checks (`XL-3`, `CAP-4`).
5. **One serializable view-state envelope.** Deep links, notifications, saved layouts and
   workstation bundles share `view-state-envelope.ts`. New features should extend it, not add a
   new encoding (`SET-5`).
6. **Attention must survive lane changes.** Browser and WPF now share work-item sources and triage
   contracts, but `CUR-1` should make claim, handoff and resolution state portable across both
   lanes without duplicating or broadening domain authority.

## Guardrails carried forward

- Credentials never go in preference stores or export bundles (ADR-023 host-wide ownership).
- Financial settings (paper costs, ledger mappings, approval policies, close calendar, risk
  limits) stay host-level, permission-gated and audited. They are never per-user overrides.
- Display settings never change stored data. Accounting dates stay UTC.
- High-consequence shortcuts (start/stop collector, delete, order submission) require a modifier
  and keep their confirmations.
- Refresh and reconnect intervals need lower bounds before they are exposed.
- Preview and planning endpoints cannot post cash, move units, close a period or release an order.
- Capital and multi-currency work adds no FX assumption without a governed rate authority.
  Ordinary portfolios stay valid with no investor register.
- No mobile lane. Keep the seven top-level workspaces.

## Recommended sequence

This is a planning suggestion for picking from the backlog. Roadmap rows override it.

1. **Small truth fixes (days each):** `DEP-3` helper alignment, the `DEP-1` `Var95` placeholder,
   `SET-3` sound residual, `DEP-11` transition table, `DEP-8` statement coverage.
2. **Data trust reaches strategies:** `SOG-F1` with `SOG-X2`, then `SOG-O4`, then `SOG-G1`. This
   is the biggest gap between the platform's claim and its behaviour.
3. **Activation spines:** `DEP-2` alerting, then `DEP-6` approval enforcement. Later alerts and
   escalations should deliver through these rather than ad hoc paths.
4. **OMS recovery and audit:** `SOG-G3`, `SOG-O3`, `SOG-O5`, `SOG-G5` under `W13-OMS-001` and the
   `W9-SAFETY-007` follow-ups.
5. **Capital and close evidence:** `CAP-1`/`CAP-2`, then `DEP-7` certificate reusing the same
   retention path.
6. **Onboarding commit rails:** `XL-3` (securities rail first), then `XL-4`.
7. **Later:** `HV-6` Python client, `HV-8` feed bridge, `HV-9` portal-lite after a security review,
   `SET-5`…`SET-7`.
8. **Cross-lane operator work:** after the active worklist foundations stabilize, implement
   `CUR-1` so browser and WPF share durable action ownership and resolution evidence.

## Market signals (July 2026, dated)

From the `HV` session's research. Re-check before using in a decision.

- Fund-ops platforms (Clearwater/Enfusion, Arcesium, SS&C) market AI-assisted reconciliation;
  Arcesium productizes a "Reconciliation Agent".
- TCA is sold as mandatory best-execution infrastructure, not optional reporting.
- Open-source engines (LEAN, NautilusTrader) have no ledger, reconciliation or governed reporting.
- Metered market data (Databento, Polygon) makes self-hosted, multi-provider collection cheaper,
  but only if the product shows the saving and makes the local store queryable.
- Enterprise onboarding still runs on consultant-driven Excel loading templates. A self-serve
  workbook is a differentiator for emerging managers.

Source links are in the pinned `HV` original.
