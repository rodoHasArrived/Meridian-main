# Investment research, holdings and trading

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-14

**Discovery method** · Meridian brainstorming, open exploration and evidence review at `316eed0dc3ec9a5970f56f9d7bdcf171eb00cbdf`. This appendix reports source and test inspection. No broker, Windows session, running research job or user interview was involved. The proposals are hypotheses.

| Audience | First question | Most useful intervention |
|---|---|---|
| INV · researcher | Did the inputs change between these runs? | Compare replay evidence alongside the outcome. |
| INV · portfolio manager | Does this alert still apply? | Show which definition the check used. |
| EXEC · trader, GOV · reviewer | What can we prove after an interruption? | Separate the permission, release and subsequent broker observations. |

## Capability map

Paths below are relative to `src/`. Browser filenames refer to `Meridian.Ui/dashboard/src/screens/`. Tests are verification leads, not pass claims.

| Job and maturity | Authority and available surfaces | Boundary and regression evidence |
|---|---|---|
| Design and simulate a study · implemented with limits | `Meridian.Backtesting/BacktestPreflightService.RunAsync` checks dates, root, symbols, replay coverage when the directory exists and Security Master when composed. `BacktestStudioRunOrchestrator.StartAsync` requires the evidence loop and coordinates engines through the strategy repository. Browser Builder offers source sensitivity. WPF has `BacktestPage.xaml` and `BatchBacktestPage.xaml`. | Do not infer every launch calls the same preflight. Check `Meridian.Backtesting.Tests/BacktestPreflightServiceTests.cs` and `Meridian.Tests/Application/Backtesting/BacktestStudioRunOrchestratorTests.cs`. |
| Review runs and readiness · implemented with limits | `Meridian.Strategies/Services/StrategyRunReadService.cs` projects retained results. Browser Strategy and WPF `StrategyRunBrowserViewModel` compare runs. `StrategyRevisionAssessmentService.GetAsync` identifies evidence by artifact and scope. | A version label cannot transfer an approval. Promotion and live authorization retain their own authority. See `StrategyRevisionAssessmentTests.cs`, `StrategyRunBrowserViewModelTests.cs`. |
| Monitor positions · partially integrated | Portfolio browser and API use `Meridian.Ui.Shared/Endpoints/PortfolioWatchConditionEndpoints.BuildSnapshotAsync`, authorized aggregate positions and the exposure report. The watch store owns checks and definitions. | On-demand readings cannot establish intraday continuity. `PortfolioWatchConditionEndpointsTests.cs` covers preview, save, revision, reevaluation and refusals. |
| Review orders, restrictions and incidents · implemented with limits | Trading browser, scoped API, `Meridian.Risk/CompositeRiskValidator.cs`, `Meridian.Execution/Services/RiskEscalationQueueService.cs`, OMS and audit trail. | Warning, rejection, escalation and critical trip differ. `CompositeRiskValidatorTests.cs` covers timeout, reservation release and critical sweep. `ExecutionCancelIncidentEndpointsTests.cs` covers tenant isolation, unavailable storage and unknown exposure. Broker behavior remains unverified. |

## Three scenarios traced

**1. Results diverge.** Select two to four library entries in Strategy, compare, then inspect the shared window, carried observations and source hashes. `strategy-screen.view-model.ts` checks response identities and isolates failed curves. `Meridian.Ui.Shared/Services/StrategyRunComparisonService.cs` warns about engine and source differences. The separate two-run diff includes parameter changes. To identify an affected provider or revision, inspect each run's `strategy-screen.replay-provenance.tsx` and compare details manually. The scoped review packet includes the completed input fingerprint and assessments when available. Some records have warnings without coverage. `strategy-builder-source-study.tsx` instead reruns up to six stored sources without retaining the study. It cannot reconstruct yesterday's run from today's data alone. Test a provider switch, missing assessments, repeated revisions, stale responses and a denied run. Never attribute a return difference to provider choice from these records alone.

**2. A concentration rule changes.** In Portfolio, preview a personal symbol-share limit, save with a reason and check explicitly. Shared edits require configuration authority. Consider 40% of gross and a maximum changed from 50% to 25%. Before checking again, `PortfolioWatchConditionStore.Project` attaches the actor's last reading regardless of revision. `portfolio-watch-conditions.tsx` counts flags and displays the status beside the current definition without comparing revision IDs. An old clear reading can accompany a tighter limit. Inspect history, then check again. The next status change alone cannot distinguish changed policy from changed holdings. Test edits and restores with unchanged positions, two readers with different account access, stale revisions and unavailable aggregation. Preserve earlier results and never translate flags into orders.

**3. A desk loses connectivity.** In Trading, review a parked escalation, rationale and server receipt. `trading-screen.governed-approvals.ts` distinguishes approved but unreleased, refused release and released. Even a release cannot establish a fill. If a later cancel-all occurs, select account and incident, inspect outstanding orders, observation time and replacement IDs in `trading-screen.cancel-incidents.tsx`. `OrderManagementSystem.CancelIncidents.cs` keeps uncertain amendments unresolved. Reload retained evidence and reconcile against later broker records before intervening. A blank quantity may represent notional routing. Test a partial fill during interruption, unknown successor, duplicate observations and access loss. These are separate paths, with no guaranteed automatic correlation.

## Candidate experiments

Effort pairs estimate initial work and ongoing upkeep. Each row identifies the owning dependency and a minimum observable outcome. Reject or narrow when the final condition holds.

| Candidate and benefit | Owner, smallest increment and pass condition | Tradeoff, cost and rejection |
|---|---|---|
| Compare retained replay inputs so researchers can isolate drift | Strategy read service → browser Compare. Show symbol/provider counts, revisions and assessments for selected runs. Distinguish absent evidence from zero and an unknown source from a match. | Payload size, medium/low. Narrow to requested pairs if full review packets are too costly. |
| Separate recorded assumptions from inferred settings for quants | `BuildExecutionAssumptions` → comparison. Flag different fill timing, corporate-action policy and slippage in basis points, including request-derived origin. | Dense tables, medium/low. Withhold equivalence if units or origin cannot be established. |
| Explain watch transitions to portfolio managers | Watch store → Portfolio. Label superseded readings and show the exact prior definition. A restore remains unchecked until evaluated. | History UI, low/low. Reject any approach that silently reevaluates. |
| Test competing mandates on one snapshot | Portfolio endpoints → preview. Measure two thresholds over one authorized snapshot. At 40%, maxima of 50% and 25% produce clear and flagged with no writes. | New contract, medium/medium. Reject two independently timed reads. |
| Qualify trading activity comparisons for researchers | `StrategyRunResearchComparisonService.Method` counts weekdays and omits contract multipliers for traded notional. Add a coverage breakdown before interpreting contract-heavy runs. Flag unsupported principal comparisons. | Instrument lineage, medium/medium. Defer normalization until currencies and historical terms are known. |
| Trace approved intent through release for reviewers | Escalation queue and audit trail → Trading. Reopen one decision after restart and show the matched release or an explicit evidence gap. | Authorization complexity, high/medium. Reject joins based on symbol and time alone. |
| Follow unresolved replacements for operators | OMS incident plus scoped reports → read-only incident detail. Append a separately dated successor observation while preserving the original uncertainty. | Broker identifier reuse, high/high. Reject ambiguous identities or any implicit retry. |

**Sequencing.** Start with evidence already retained, then revision-aware watch checks. Keep the order evidence experiments separate until correlation and scope are proven. The roadmap decision `DEC-TRADING-STRATEGY-DIRECTION-001` supports the lifecycle focus. At discovery, open PRs #4211, #4220, #4244 and #4245 concerned promotion, combined results, performance measures and walk-forward analysis. #4229 and #4249–4250 touched portfolio studies, fill costs and ticket recovery. Recheck those changes before extending adjacent paths. Retain the existing Strategy comparison tray and keyboard return path. A new workstation or another trade command would add little to this investigation.
