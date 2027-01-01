# From a strategy exception to the evidence behind it

**Reviewed** 2026-12-27 at `30904479c4317c35eea3e1e985991112f5aa06ad`, main. Level 2.
See the [operator steps and financial example](strategy-lifecycle-assessment.md#investigating-an-earlier-monitoring-reading).
This is an investigation record. The roadmap registry and hosted checks retain their own authority.

The strongest near-term opportunity was to let an operator investigate a finding while retaining
the run context. A run can be active, below expectations, missing commission evidence and awaiting
review at the same time. Keeping those facts independent avoids inventing a single readiness state.
The earlier assessment already describes deployment, intervention previews, sleeve planning and
review queues. PRs #4511, #4729, #4808, #4919 and #4921 informed the scope. Work on research
semantics, evidence and risk in #4800, #4874, #4883 and #4892 makes a parallel policy implementation
particularly costly. Issue #2726 remains a reason to verify Designer activation separately.
The W13 direction in `docs/roadmap/data/program-state.yml` and the bounded Covered Call loop in
`roadmap-items.yml` support scoped evidence. Neither constitutes general live authorization.

## Evidence map

The following is code inspection unless the PR's validation record names an executed scenario.
P means implemented with a bounded or missing transition, B means backend evidence only in this
assessment, and U marks an outcome we could not establish. Test names identify specifications.
Paths are relative to `src`. S denotes `Meridian.Strategies/Services`, L denotes
`Meridian.Strategies/Live`, Bld denotes `Meridian.Backtesting/StrategyBuilder`, and UI denotes
`Meridian.Ui/dashboard/src/screens`. Most named service tests are under
`tests/Meridian.Tests/Strategies` or `tests/Meridian.Backtesting.Tests`.

| Stage and user goal | Input and evidence → output, owner and surface | Exit condition, failure and recovery | Test or inspection anchor |
|---|---|---|---|
| 1 Assess an opportunity · P | Dated universe → ranked candidates in Bld/StrategyBuilderDiscoveryService.ScreenAsync, Builder browser | Freeze population before testing. Explicitly record rationale, horizon and falsifier. Thesis linkage to the run library is separate | StrategyBuilderEvidenceEndpointsTests |
| 2 Define economics · P | Rules, selections and sizing → saved definition and economic fingerprint in Bld/StrategyDefinitionStore. Designer and code artifacts use Meridian.Strategies/Artifacts/StrategyArtifact.ComputeId | Validate the authoring route. Relabeling differs from changing trades. Revalidate edits before new research | StrategyDesignerWorkstationEndpointsTests |
| 3 Prepare data · P | Series, session, warm-up and coverage → Bld/StrategyBuilderPopulationReadiness. Source agreement retains provider scope | Correct gaps or rerun on a disclosed subset. Point-in-time availability across all providers U | StrategyBuilderSourceEvidenceTests |
| 4 Simulate · P | Saved revision, window, capital and costs → Bld/StrategyBuilderEvidenceService.RecordAsync and scoped HTTP research file | Refuse moved revision. Retain failed reproduction beside the last conclusive result | StrategyBuilderEvidenceEndpointsTests |
| 5 Test robustness · P | Windows, parameter trials, fills → Bld/StrategyBuilderResearchService, walk-forward and cost evidence | Check baseline coverage and variant count. Reassess changed assumptions. Sensitivity alone cannot identify causation | StrategyBuilderWalkForwardEvidenceTests, StrategyBuilderSelectionEvidenceTests |
| 6 Allocate · P | Targets and settled cash → proposed trades in Meridian.Contracts/FundStructure/SleeveTargetRebalancePlanner.Plan | Resolve competing cash claims before submission. Proposals do not reserve capital. Working-order risk remains separate | SleeveCapitalReservationPlannerTests, StrategyRunBudgetRuleTests |
| 7 Qualify · P | Applicable entries → advisory Bld/StrategyBuilderEvidenceService.Review | Missing, old or divergent records call for research. Latest applicable studies can use different windows and charges | StrategyBuilderEvidenceReviewTests |
| 8 Prepare deployment · P | Visible source run, account plan, version and capital → S/StrategyDeploymentDraftService.CreateAsync and browser draft | Resolve parameter conflicts. No silent application of planned capital, feed or schedule | StrategyDeploymentDraftTests |
| 9 Approve · P | Run, submitted evidence and cited draft → S/PromotionService.EvaluateAsync and ApproveAsync | Check exact scope and decision, renew after material changes. Order admission remains independent | StrategyDeploymentDraftTests, strategy-screen.promotion-review.test.tsx |
| 10 Deploy · P | Authorized strategy and recovery state → serialized S/StrategyLifecycleManager session | Separate host startup and broker/account readiness. Same-strategy concurrent accounts U | StrategyLifecycleManagerTests |
| 11 Explain signals · B | Decision inputs → order-producing evidence in L/LiveStrategyExecutionContext.Decisions.cs | Preserve the decision for each order. A complete history of suppressed signals U | Inspect decision context and #4686 |
| 12 Admit intent · P | Proposed size, working obligations and limits → Meridian.Risk/Rules/StrategyRunBudgetRule | Resolve blocked inputs and recheck. Budget and buying power do not establish free cash | StrategyRunBudgetRuleTests |
| 13 Trace execution · P | Broker reports → Meridian.Execution/OrderManagement/OrderFillProcessor and AccountingHandoffCoordinator | Preserve applied quantity and pending handoffs. Verify journal and exception status independently | OrderFillProcessorTests.AccountingEvidence.cs, AccountingHandoffCoordinatorTests |
| 14 Investigate · P | L/LiveStrategyRunSession.Observations.cs → JsonlStrategyRunObservationStore → S/StrategyRunMonitoringService.ReadAsync → browser run detail, HTTP and MCP | Select a dated finding or row. Missing, unreadable or conflicting evidence limits comparison. Refresh or retry | StrategyRunMonitoringTests, WorkstationEndpointsTests.RunMonitoring.cs, strategy-screen.run-monitoring.test.tsx |
| 15 Evaluate results · P | Parent backtest, interim figures, posted scope → S/StrategyRunResearchComparisonService and Meridian.Ui.Shared/Services/PostedStrategyRunLedgerSource | Compare like units. Distinguish whole-account equity and run results. Investigate gaps before final attribution | StrategyRunResearchComparisonTests, PostedStrategyRunLedgerSourceTests |
| 16 Reassess · P | Findings and comparison → S/StrategyRunReviewQueueService, StrategyRunReviewService and StrategyRevisionAssessmentService | Record a deliberate review. Later research alone cannot answer an adverse conclusion | StrategyRunReviewQueueTests, StrategyRevisionAssessmentTests |
| 17 Intervene or retire · P | Lifecycle state, working orders, positions and authority → S/StrategyRetirementChecks and L/StrategyLossTolerancePauseWorker | Check obligations before retirement. Reconcile before resume. A pause neither cancels nor liquidates | StrategyLossTolerancePauseTests, StrategyLifecycleManagerTests |

An idea can have multiple candidates. An artifact can support multiple runs. Keep the economic
fingerprint, revision, run ID, parent research ID, draft ID and revision, activation ID, and
observation ID distinct. An activation restarts cumulative counters. A retained history does
not prove that the manager, indexed by strategy, admits concurrent instances. Different planned
budgets and risk policies require separate validation. No account pooling was assumed.

The browser uses `strategy-screen.tsx` for run detail and review. The shared endpoint in
`Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.Strategy.cs` and the
`get_strategy_run_monitoring` tool in `Meridian.Mcp/Tools/StrategyRunTools.cs` already accept a cutoff.
The WPF run browser, detail, ledger and promotion review view models under `Meridian.Wpf/ViewModels`
are separate consumers. Historical parity there and a dedicated CLI path are unverified.
`Meridian/DemoWorkspaceCli.cs` reports demo provisioning. That does not demonstrate activation.
ADR-017 favors keeping authority in those modules. ADR-020 governs the host lifecycle separately.

## Scenario challenges

Each row pairs the existing boundary in the map with the next action. Rows labeled inspection
are validation questions for later batches. HTTP and browser denote targeted synthetic tests
added here, with execution status in the PR.

| Stages and scenario | Expected evidence and failure | Recovery or acceptance | Basis |
|---|---|---|---|
| 1–4 Two variants of a thesis | A changed trading rule has a different economic identity | Preserve both experiments and repeat the changed one | Inspection |
| 3–5 Providers disagree | Retain selected sources, disputed days and sign differences | Check unshared dates before attributing results | Inspection |
| 4–7 Costs consume the apparent edge | Compare cost grid and baseline under matching data and cash | Require an assumption comparison before drawing a conclusion | Inspection |
| 4–7 Corrected dataset, failed subsequent retry | An inconclusive attempt cannot supersede a demonstrated divergence | Retain both and reproduce against a named data cut | Inspection |
| 6–9 Two strategies claim settled cash | Each locally feasible proposal may exhaust the same funds | Use reservation owner and revalidate at admission | Inspection |
| 7–10 Parameters change after approval | Source and effective parameters diverge | New draft and applicable checks, no automatic activation | Inspection |
| 11–13 Partial fill followed by disconnect | Applied quantity persists and broker remainder may be unknown | Reconcile broker reports before retrying. Monitoring alone cannot settle this | Inspection |
| 13–15 A loss finding precedes an update by one tick | Earlier reading has two fills, two held orders and one working order. Latest has four fills | Exact inclusive cutoff, no write to the store | HTTP |
| 13–15 Only some fills report commission | One of two becomes two of four. A separate fully reported zero remains zero | Show coverage and suppress incomplete total | Browser |
| 14–17 Restart with working orders | Activation identity changes while previous orders may remain | Keep both readings, withhold interval and inspect OMS | Browser |
| 14–16 Two observations share a finding time | No single observation explains the finding | Select a row explicitly. Preserve the service's full cutoff | Browser |
| 14–16 Read failure or unreadable history | Latest evidence remains distinct. Never infer a healthy interval | Retry, refresh or inspect the store | Browser |
| 14–16 Switch runs while reading | The prior response can arrive late | Cancel it and display only the selected run | Browser |
| 16–17 Replace or retire a revision | Prior approvals cannot automatically follow a replacement | Requalify and preserve original decisions for later reopening | Inspection |

## Opportunities considered

These A–Z passes use the implementation map above. Effort and recurring maintenance are relative
(S, M, L). Each proposal starts with an observable test and a reason to withhold it. Read-only
items inherit the existing caller scope and carry no new financial authority. Passes I and J
share the approval dependency. Passes N, P, V and W form the implemented workflow.

| Pass and beneficiary | Gap and smallest useful change with owner or dependency | Accept when / reject if | Build / upkeep |
|---|---|---|---|
| A Analyst | Link frozen discovery populations to a thesis version in Builder | Reopen the original members / a rerun silently substitutes new members | M/S |
| B Author | Compare effective Designer and Builder examples through artifact fixtures | Equivalent decisions on aligned inputs / unsupported rule is approximated | L/M |
| C Data operator | Display the first ineligible session alongside warm-up in population readiness | Missing bars have dates / holiday is counted as a gap | S/S |
| D Researcher | Link readiness requirements to their exact evidence IDs and rerun history | Distinguish divergence from retry failure / same-kind substitute | S/S |
| E Quant | Compare cost-grid window, cash, commissions and seal to the cited backtest | Expose a mismatched basis / imply causal break-even across populations | M/S |
| F Reviewer | Separate aged research from missing baseline coverage in a cross-study review | Specific retest action / unexplained score | M/S |
| G Allocator | Explain competing reservations by account and settlement date using the sleeve planner | Two feasible sleeves expose shared shortfall / count buying power as cash | M/M |
| H Operator | Rehearse a draft against a synthetic feed and broker capability profile | Unsupported order types block rehearsal / save activates anything | M/M |
| I–J Approver | Compare draft terms, effective parameters and evidence at approval and admission | A changed scope requires a new decision / copy an old approval | L/M |
| K Operator | Preview warm-up and open orders at recovery through lifecycle manager | Unresolved external state is explicit / auto-resume on host availability | M/M |
| L Researcher | Sample suppressed signals with rule inputs and portfolio constraint | Explain why an intent was absent / synthetic trade appears | M/M |
| M Trader | Join uncertain OMS outcomes to the last activation reporting working orders | Exact order IDs and remaining quantities / infer fills from count changes | L/M |
| N Operator | Show retained activation, pending approvals and working orders in run detail | Both times remain visible / assert broker finality | S/S |
| O Accountant | Link a run's posted fills to statement exceptions by book and account | Partial matches remain open / allocate account P&L by guess | L/M |
| P Reviewer | Read historical measures beside the latest run and reveal fee coverage | Reported zero differs from unknown / subtract across restarts | S/S |
| Q Risk reviewer | Compare repeated breaches over eligible observed weekdays | Show exposure and missing days / call variation proven decay | M/M |
| R Operator | Add a read-only recovery checklist grounded in retirement and pause checks | Outstanding obligations survive suspension / cancel by implication | M/S |
| S Approver | Carry an adverse review into a candidate revision comparison | Original decision is inspectable / new backtest clears it automatically | M/S |
| T Accountant | Pair failed accounting handoffs with journal receipts in review packets | Idempotent retry remains one posting / trade date alone is used as key | M/M |
| U Operator | Reuse the scoped cutoff in WPF detail | Same IDs, scope and unknowns / second status engine | M/M |
| V Reviewer | Use dated findings as direct investigation choices | Older finding remains reachable / invent time for operational note | S/S |
| W Investigator | Bind historical requests to exact run, observation and timestamp | Mismatches remain unavailable / silently present current data | S/S |
| X Operations lead | Schedule scoped queue summaries through existing read tools | Deduplicate unchanged items / issue financial commands | M/M |
| Y Maintainer | Standardize monitoring completeness checks in shared transport | Reject fixture-marked or partial responses / invent a new registry | S/S |
| Z Researcher | Test whether provider corrections reverse only decisions close to a trading threshold | Pair fixed artifacts and data cuts / any other input changed | L/M |

## Strategic ranking and sequencing

Rank weighs the financial consequence and number of dependent transitions first. Delivery order
also weighs confidence, reuse, operating cost and review scope. A missing authority contract
outweighs convenience.

| Strategic rank | Order | Outcome and trade-off |
|---|---|---|
| 1 | Next | M/T/O. Trace a single uncertain order through fill, posting and statement exception. Greatest reconciliation value, conditional on exact IDs and book access. |
| 2 | Now | N/P/V/W with Y. Open a dated exception in place and compare observations. Strong reuse, reversible, no new persistence. Without it, analysts must reconstruct the cutoff through HTTP or MCP. |
| 3 | Next | D/E/F. Read cited research on comparable cost and data assumptions. High quantitative value. Refresh overlapping research work first. |
| 4 | Later | I–J/H/K. Rehearse deployment differences. High operational value, dependent on approved policy for material differences and a realistic capability profile. |
| 5 | Later | G. Shared cash conflict explanations. Valuable for multiple strategies, depends on settled balances and reservation timing. |
| 6 | Later | R/S. Preserve an adverse decision across replacement. Requires explicit supersession authority. |
| 7 | Experiment | Z/Q. Separate data-driven decision changes from market variation. Requires paired observations and adequate sample size. |

Leave execution admission, approval expiry, loss-policy enforcement and accounting ownership
unchanged. A dedicated workspace would duplicate context already available in run detail. A
Builder-only view lacks the operating run. A combined inbox and detail workflow reuses existing
navigation without creating another status store. No automatic alert, approval or intervention
was added. A policy decision on mandatory review age and independent approver identity remains
separate from the read path.

## Implementation contract

The existing review queue can open a listed run. In `strategy-screen.run-monitoring.tsx`, a
successful complete GET enables a choice. An operator selection requests a second scoped GET
via `workstation-endpoints.strategy-lifecycle.ts`, preserving the original offset and fractional
seconds. `strategy-screen.monitoring-history.ts` verifies identity, time, visibility of the selected
record and agreement of shared rows. `strategy-screen.monitoring-inspector.tsx` renders the
observations and service measures. A rejected request leaves the latest reading available. A
refresh or switch discards the comparison and cancels obsolete requests. No additional data
migration, external account access or permission is involved. Removing this UI leaves the
existing JSONL observations and endpoint intact.
