# Investment strategy lifecycle assessment

Reviewed source baseline `51ad64246082f902b5ee4f5bfa3e0a730eba6280`; later sections name their own baseline. This assessment distinguishes code inspection, existing test specifications, and the selected change's executed validation. The pull request records execution results. No production account evidence was used.

## Lifecycle and authority

The canonical strategy artifact binds the authoring route, source revision, effective parameters, normalized universe, data dependency, execution realism and optional risk limits. `StrategyArtifact.ComputeId` includes Designer cells and transitions when supplied. An artifact can support repeated experiments. A run ID identifies a particular attempt, and source, parent, approval and recovery references have independent meanings. `StrategyLifecycleManager` indexes current sessions by strategy ID. Historical run multiplicity therefore supplies insufficient evidence for concurrent instances of the same strategy on multiple accounts. Portfolio ownership lies with the portfolio service, open orders with the OMS and external broker evidence, and accounting with the journal store.

| Stage and operator outcome | Inputs → retained or observable output and owner | Surface, maturity, exit condition and next gap |
|---|---|---|
| 1. Assess the opportunity | Economic thesis, universe, horizon and benchmark → retained thesis with measurable criteria and the strategy versions put forward to test it | A thesis can be retained over the run library and read on each candidate version's backtest and latest paper or live run (see [Stating a thesis and reading it on its candidates](#stating-a-thesis-and-reading-it-on-its-candidates)). A Strategy Builder definition keeps its own thesis; the two records are not joined. Benchmark-relative criteria and a preliminary cost or capacity estimate are not implemented. |
| 2. Define rules | Code, Designer or script inputs → source-revision-bound artifact | Strategy authoring and artifact registry implemented. Domain-specific route equivalence requires fixtures. |
| 3. Prepare research | Dataset references, source mix, symbols and realism → run inputs and evidence | Covered Call Studio has a bounded governed evidence loop. For a Strategy Builder definition, a comparison across stored data sources can be retained per revision and is read by the readiness review (see [Strategy builder research evidence](strategy-builder-research-evidence.md)). Universal point-in-time eligibility across providers remains unverified. |
| 4. Simulate history | Eligible data, artifact, capital and effective parameters → backtest run and retained metrics | Backtesting engine, Strategy run library and API implemented. Summary-only engines can lack fill or ledger detail. |
| 5. Assess robustness | Windows, parameters, retained runs → walk-forward evidence and comparison rows | Walk-forward service and promotion tests exist. Mixed engines and source hashes require disclosure. A different return does not identify its cause. |
| 6. Assess portfolio feasibility | Budget, holdings, account constraints and working orders → feasible proposal | OMS admission and readiness checks cover execution constraints. Retained runs can be read as one portfolio over the dates they share, with the cash they drew on the same dates set against a shared amount (see [Reading retained runs as one portfolio](#reading-retained-runs-as-one-portfolio)). Sleeve targets can be netted into proposed trades for the account they share and checked against settled cash (see [Planning a rebalance across sleeves](#planning-a-rebalance-across-sleeves)). Both are stateless: neither reserves anything, and order admission reads neither. |
| 7. Qualify revision | Exact source run, artifact and keyed research evidence → review checklist | Promotion service and checklist implemented. Covered Call exit criteria bind evidence to the source run. Incomplete evidence requires review. |
| 8. Prepare execution | Artifact, account, risk policy, feed and readiness evidence → scoped candidate | Trading readiness and Designer paper lane implemented for bounded combinations. A proposed deployment of one retained run can be saved as a draft, read against that run and cited by the promotion approval (see [Drafting a deployment](#drafting-a-deployment)). The draft's capital, feed and schedule are a record for the approver and are not enforced. Its loss tolerance is read against the deployed run while it runs, and the draft chooses whether a passed tolerance only warns or pauses the run. Full broker capability portability is unverified. |
| 9. Authorize | Scoped promotion request, operator, checks and audit → durable approval or rejection | Governed promotion endpoint and retained target run. Research review alone gives no execution permission. A live approval that cites a retained review of its paper run has that citation verified, and a latest review that concludes against the paper run holds the live promotion back. |
| 10. Deploy | Approved target and operational prerequisites → registered run and verified start outcome | Lifecycle manager records requested and observed outcomes. Recovery can require a new attempt. Live-support claims require separate evidence. |
| 11. Generate signal | Bound strategy and observed inputs → evaluation decision | Designer paper execution has a bounded support envelope. Universal replay of every indicator and schedule tick was unverified. |
| 12. Validate order intent | Proposed action, account, instrument and risk state → admission decision | OrderAdmissionPolicy and admission tests implemented. An admitted proposal still needs dispatch and broker confirmation. |
| 13. Execute and reconcile | Account-bound order, external acknowledgments and fills → OMS status, durable fill posting and reconciliation exceptions | BrokerageExecutionReconciliationService and LedgerPostingConsumer implement distinct steps. An unknown broker outcome remains unresolved. |
| 14. Monitor | Scoped run ID, continuity, fills, attribution and optional brokerage sync → packet and work items | StrategyRunReviewPacketService aggregates authoritative sources. Its baseline success fallback can report evidence available without checking every optional component. A reviewer's reading of a paper or live run beside its research can be retained and is checked for currency on every read (see [Reviewing a deployed run](#reviewing-a-deployed-run)). The runs that need a reviewer are listed across strategies, most pressing first, and reach the operator inbox and each run's packet (see [Finding the runs that need a reviewer](#finding-the-runs-that-need-a-reviewer)). A run is also read while it runs: what it has done at each day close beside its research and its approved loss tolerance, and whether the engine is running it (see [Monitoring a run while it runs](#monitoring-a-run-while-it-runs)). |
| 15. Evaluate performance | Run metrics, symbol attribution, position, ledger coverage and two chosen runs → financial comparison | StrategyRunReadService and StrategyRunComparisonService feed workstation APIs. Baseline diff substitutes zero for missing return and P&L. Run attribution uses retained metrics. Reconciled performance needs ledger evidence. A paper or live run can be read beside its parent backtest per weekday (see [Comparing a deployed run with its research](#comparing-a-deployed-run-with-its-research)); that comparison uses retained figures and is not reconciled performance. |
| 16. Adapt | Changed rules, parameters or universe → new artifact ID and candidate evaluation | Artifact diff and authorization tests exist. A reviewer can list which retained evidence and approvals name the earlier version and which the revision does not have (see [What a revised version must earn again](#what-a-revised-version-must-earn-again)). The same reading lists the latest run review per version, so a review of the earlier version is shown as something the revision does not have. Reassessment ownership, economic-thesis revision, controlled handover and schedule-sensitive replacement need further validation. |
| 17. Suspend or retire | Explicit operator request and current run → pause, stop, reconciliation or recovery outcome | Lifecycle endpoints and recovery tests cover retained terminal facts, retry and new attempts. A terminal run alone does not establish canceled orders, closed positions or retired strategy definitions. Before sending pause or stop, the operator can read what the command leaves in place (see [Previewing a pause or stop](#previewing-a-pause-or-stop)). The reading includes the run's orders held for risk approval, which never reach the order book. Cancelling the remaining orders, closing positions and revoking authorization remain separate commands. |

Primary evidence by repository path:

- Authoring and validation: `src/Meridian.Strategies/Artifacts/StrategyArtifact.cs`, `src/Meridian.Backtesting.Sdk/Strategies/Composed/StrategyDefinitionDiagnostics.cs`, `src/Meridian.Backtesting/WalkForward/WalkForwardService.cs`, `tests/Meridian.Backtesting.Tests/WalkForwardServiceTests.cs`, `tests/Meridian.Tests/Ui/StrategyDesignerWorkstationEndpointsTests.cs`.
- Qualification and deployment: `src/Meridian.Strategies/Services/PromotionService.cs`, `src/Meridian.Strategies/Promotions/PromotionApprovalChecklist.cs`, `src/Meridian.Ui.Shared/Endpoints/PromotionEndpoints.cs`, `tests/Meridian.Tests/Strategies/PromotionWalkForwardGateTests.cs`, `tests/Meridian.Tests/Strategies/StrategyArtifactAndLiveAuthorizationTests.cs`.
- Intervention and recovery: `src/Meridian.Ui.Shared/Endpoints/StrategyLifecycleEndpoints.cs`, `src/Meridian.Strategies/Services/StrategyLifecycleManager.cs`, `tests/Meridian.Tests/Strategies/StrategyLifecycleExecutionFactTests.cs`, `tests/Meridian.Tests/Strategies/StrategyLifecycleRecoveryTests.cs`.
- Order and accounting authority: `src/Meridian.Execution/OrderManagement/OrderAdmissionPolicy.cs`, `src/Meridian.Execution/Services/BrokerageExecutionReconciliationService.cs`, `src/Meridian.Execution/Events/LedgerPostingConsumer.cs`, `tests/Meridian.Tests/Execution/BrokerageExecutionReconciliationServiceTests.cs`.
- Run review: `src/Meridian.Strategies/Services/StrategyRunReadService.cs`, `src/Meridian.Strategies/Services/StrategyRunContinuityService.cs`, `src/Meridian.Ui.Shared/Services/StrategyRunReviewPacketService.cs`, `src/Meridian.Ui.Shared/Services/StrategyRunComparisonService.cs`, `tests/Meridian.Tests/Ui/WorkstationEndpointsTests.RunComparison.cs`.

The roadmap registry describes W6-BTSTUDIO-001 as complete for Covered Call. Its exit criteria specify scoped evidence, parentage and durable Paper promotion. W13-OMS-001 and W13-STRAT-001 reserve broader live claims for an accepted broker/account envelope, reviewed intent, duplicate-dispatch recovery and separately authorized evidence. See `docs/roadmap/data/roadmap-items.yml` and `docs/roadmap/data/risk-register.yml`.

The controlled moving-average workflow already compares a scoped paper run with its retained parent through the strategy-parity endpoint. It requires matching bar inputs, universe, initial capital, parameters and realism before comparing fill sequences and net P&L. The same engineering guide records the outstanding Day-order expiry callback gap. This existing path is the appropriate starting point for execution-parity investigations. [Execution workflows](execution-workflows.md#shared-strategy-and-controlled-comparison)

## Scenario challenges

These are inspection scenarios. Existing tests identified above establish where executable specifications live. The PR validation record identifies the subset actually exercised.

| Scenario | Financial expectation, authoritative evidence and correction |
|---|---|
| One thesis, two parameter variants | Compare separate run IDs and artifacts, retain both results. An operator must still establish a common economic question and test period. |
| Two providers disagree | Compare source-mix hashes and inspect component data. Treat divergence as source sensitivity until a controlled replay isolates the change. For a Strategy Builder definition the data-sources study is that replay: one run per stored source on its bars alone, with the disputed closes and the trades only one source made. Registered strategies and retained runs have no equivalent yet. |
| Aggregate return unavailable on one side | Suppress the delta, retain observed values including genuine zero, allow correction by selecting a measured run. The diff service owns presentation arithmetic. |
| Net profit changes when fees change | Inspect execution realism and commission assumptions. Compare net returns only under explicit currency and period assumptions. |
| Best in-sample parameter collapses out of sample | Inspect WalkForwardService evidence and promotion gate. Retain failure and revisit the experiment before seeking qualification. |
| Dataset corrected after qualification | Match the original data dependency and manifest. A new run can assess the correction. Universal invalidation on vendor revision is unverified. |
| Deployment parameters differ from research | Recompute artifact identity and review promotion lineage. A new revision requires applicable validation and authority. |
| Two strategies compete for capital | Include existing positions, pending orders and reservations. A projected allocation cannot mutate balances. Portfolio-wide atomic reservation needs its own evidence. For retained runs, the portfolio study counts the dates on which the runs together drew more cash than a stated shared amount; it describes what the runs did and holds no reservation. |
| Partially filled order disconnects and later cancels | Preserve received quantity, reconcile outstanding quantity by account; recovery tests include late fills and mismatched broker identities. Retry reconciliation without dispatch. |
| Running strategy appears healthy while evidence is missing | Report actual runtime status independently of continuity, sync and accounting coverage. Retrieve missing sources before asserting health. |
| Measured performance differs from ledger result | Run metrics and journals can reflect different periods or coverage. Inspect the bridge and leave an unresolved difference visible. |
| Operator stops then restarts after uncertain external state | Preserve terminal facts and outstanding obligations. Verify reconciliation and promotion requirements on recovery, retain original attempt and successor identity. |

## Candidate portfolio and priorities

Each row proposes the smallest useful deliverable and a falsifiable review condition. Research and operator views are advisory. Execution ideas require separate risk and authority review. Effort and recurring burden are qualitative estimates. Repository evidence above establishes starting seams; unverified gaps are discovery hypotheses.

| Discovery pass | Beneficiary and proposed increment | Reuse, dependency and owner | Acceptance or reason to reject | Effort / upkeep |
|---|---|---|---|---|
| A/B hypothesis and authoring | Analyst links a dated thesis and explicit falsification criterion to two variants | Artifact registry, Strategy | Both variants recover the same original rationale after revision | Medium / low |
| B authoring semantics | Author compares effective parameters across Designer and code | Artifact diff, Strategy | Reject equivalence claims for unsupported rules or units | Medium / medium |
| C data readiness | Analyst previews uncovered sessions and adjustments | Dataset manifest, Data | Missing eligibility evidence stays unknown | Medium / medium |
| D/E experiment comparison | Analyst compares scoped retained runs with observed metric coverage | Run diff, Strategy workspace | A missing side cannot create an apparent gain or loss | Low / low |
| E robustness | Researcher compares neighboring parameters out of sample | Walk-forward runs, Backtesting | Show sample count, methodology and explicit instability | Medium / medium |
| F qualification | Reviewer inspects evidence expiration per revision | Promotion checklist, Strategy | Expired input prompts reassessment without execution side effects | Medium / medium |
| G allocation | Portfolio manager previews two competing proposals | Portfolio, OMS working orders | Shared cash counted once, unsettled and reserved amounts visible | High / high |
| H preparation | Operator saves scoped immutable deployment draft | Artifacts, readiness, Trading | Reopen draft with identical configuration and zero dispatch | High / medium |
| I evidence binding | Reviewer sees which effective assumptions changed | Artifact diff, run lineage | Every material difference identifies affected evidence | Medium / low |
| J governance | Approver sees revision and scope at point of decision | Existing durable promotion | Reject stale approval when configuration changes | Medium / medium |
| K activation | Operator rehearses readiness on a synthetic account | Paper runtime and readiness receipts | Report missing warm-up or broker capability without sending orders | Medium / medium |
| L signal lineage | Analyst inspects why a target failed admission | Evaluator, portfolio and OMS | Trace one observed signal to a blocked target with no fill | High / medium |
| M order recovery | Operator drills from a run to an unresolved partial fill | Brokerage reconciliation | Show scope, confirmed quantity, unknown remainder and recovery action | Medium / medium |
| N/V exception handling | Operator sees unavailable evidence as an investigation item | Existing run review packet | An empty upstream observation cannot produce a healthy finding | Low / low |
| O financial attribution | Accountant inspects run attribution and coverage per journal | Review packet, posting store | Disclose unmatched postings and remaining residual | High / medium |
| D/M execution quality | Trader reads each order's fills against its dispatch quote, by strategy | Execution journal, Trading | Implemented: `GET /api/execution/journal/execution-quality`. Unmeasured orders stay out of totals with a stated reason | Low / low |
| P behavior comparison | Analyst compares observed fee burden to research assumptions | Scoped fills, cost assumptions | Reject incompatible currency, period and instrument units | Medium / medium |
| Q deterioration | Reviewer opens periodic review after persistent deviation | Retained run metrics | Minimum sample and data-coverage criteria visible, no automatic risk changes | Medium / medium |
| R intervention | Operator previews outstanding orders before pausing | Lifecycle manager and OMS | Pause leaves existing order obligations explicit | Medium / low |
| S revision | Reviewer prepares replacement with explicit changed evidence | Artifact registry, promotion | Old and new identities remain independently inspectable | High / medium |
| T/W accounting lineage | Investigator follows accepted fill to posted journal and statement reconciliation | Scoped posting handoff, ledger | Distinguish accepted, posted, unmatched and reconciled states | High / medium |
| U operator workspace | Analyst opens prior research directly from the run under review | Existing run library and review packet | Preserve selected run and scope across navigation | Low / low |
| X recurring analysis | Researcher schedules read-only evidence refresh | Existing scheduling and scoped run reads | Repeated jobs deduplicate results and cannot dispatch | Medium / medium |
| Y simplification | Maintainer shares financial comparison semantics across clients | Existing typed diff endpoint | Two clients display consistent missing/zero behavior | Low / low |
| Z original discovery | Data specialist measures which historical source corrections change the sign of a decision | Retained revision and versioned input snapshots | Paired replay differs only in corrected observations; label other variations unresolved | High / medium |

**Implementation order and strategic importance.** Financial comparability ranks first for this batch because the defect is observable in a normal review workflow and the existing read service and client can carry the correction. Historical attribution and portfolio coordination have larger financial reach but depend on reliable coverage, units, account scope and operational ownership. A new dashboard or universal lifecycle engine would duplicate existing state without correcting the evidence.

1. **Now — evidence-aware run comparison.** Use existing retained runs and diff consumers. Preserve genuine zero and unknown inputs for the research-to-review transition.
2. **Implemented — scoped evidence-gap investigation.** The review packet identifies unavailable sources and exposes a scoped read route for each requested source.
3. **Next — material revision assessment.** Compare artifact and deployment assumptions, then identify which prior evidence requires renewed review. Keep approval decisions in promotion.
4. **Next — fill-to-journal investigation.** Expose one scoped chain and unmatched handoffs before broadening performance attribution.
5. **Later — portfolio reservation preview.** Resolve currency, settlement, concurrency and reservation ownership before presenting a shared capital budget.
6. **Later — deployment rehearsal.** Use a synthetic account, exact candidate artifact and explicit warm-up requirements. Require separate policy for activation.
7. **Experiment — correction-sensitive decision replay.** Pilot with a single instrument and two retained dataset revisions. Reject attribution if other inputs changed.
8. **Leave unchanged — authority boundaries.** Preserve the existing split between artifact, approval, runtime, order, posting and reconciliation. Reuse contextual navigation in preference to duplicating these records in a lifecycle workspace.

The next candidate is material revision assessment using retained artifact and deployment assumptions. Scheduling, unattended intervention, capital commitments, financing policies and live authority require separate design and validation.

## Using the retained run comparison

In the browser Strategy workspace, select a base run and a target run, then request the position and parameter diff. Read the base and target artifact identifiers alongside the strategy names, version labels, engines and parameter changes. An older run may have no recorded artifact ID. Reusing a name or a version label cannot establish artifact identity.

The shared endpoint accepts the two run IDs at `POST /api/workstation/runs/diff`. It requires strategy read permission and resolves both runs within the caller's read scope. An inaccessible or absent ID gives the same not-found response. The comparison is a projection of existing records. It writes no new evidence or execution instructions.

| Question | Interpretation |
|---|---|
| How did the reported metric differ? | A delta subtracts the base observation from the target observation. A return of 0.025 above the base is a 2.5 percentage-point difference. One unavailable operand makes the delta unavailable. |
| Did positions change? | Compare the two retained portfolio snapshots. An observed empty snapshot permits additions or removals. A missing snapshot precludes that conclusion in either direction. |
| Why is an unchanged holding listed? | A change in combined realized and unrealized P&L can appear even at constant quantity and average cost. That establishes a reported financial difference. Determining its cause requires more evidence. |
| Can these amounts be compared economically? | Verify the reporting currency, instrument identity, capital, periods and coverage of each run. The projection uses the existing symbol and whole-quantity model. It performs no FX translation or fractional-lot reconciliation. |
| What can the reviewer do about missing evidence? | Inspect each source run and its retention or import path. If closer evidence is available, select that run and compare again. Earlier records remain available for historical review. |

A simulation snapshot can carry a functional currency. The run diff has no per-metric reporting-currency contract, so its monetary deltas are arithmetic differences, pending an operator check of the source units. A positive retained fill count also cannot establish that fill or cash-flow detail is available. Populated browser CSV rows carry the selected run and artifact context. A header-only CSV cannot reconstruct that context.

API clients must accept unavailable numeric deltas and interpret empty position-change arrays together with each side's portfolio completeness. There is no storage migration. Evidence qualification remains with the promotion workflow, order admission with execution policy, and financial posting with accounting.

## Monitoring an interrupted run

Read `GET /api/workstation/runs/{runId}/review-packet` with strategy read access in the run's tenant and company. The additive `evidenceSources` array reports the source, its observation state and the scoped GET route for investigation. The run record is embedded in the packet itself. An inaccessible or unknown run returns 404.

| Source | Evidence required |
|---|---|
| Run and continuity | A returned record is observed, even when its health calls for review. |
| Fills | Retained rows must agree with the observed fill count. A measured count of zero supports observed-empty. A retained aggregate with missing rows can still be inspected in the payload, but complete fill detail is unavailable. |
| Attribution | A retained symbol breakdown can be observed or observed-empty. Missing metrics and a summary-only import's default empty dictionary supply no attribution evidence. |
| Brokerage sync | Explicitly request an authorized fund account matching the run. An observed status requires a successful account sync timestamp. A missing service, missing account binding or link with no successful sync leaves the source unavailable. The status describes account-wide sync history and does not certify order or ledger reconciliation. |

An unavailable source produces a warning with an investigation path while other readable observations remain available. Omitting the account omits brokerage from the requested sources. Source links use the owning endpoint's authorization. Reading a packet performs no sync, dispatch, promotion or posting.

The fills and attribution routes return 404 when the corresponding evidence is absent. A known empty native population returns 200 with an empty collection. A summary-only import cannot prove a native zero. A retained fill count without complete rows remains inspectable on the fills route with `fillRowsRetained: false`. A direct request for brokerage evidence without the account's read permission returns 403. A run-only request still requires only the existing scoped strategy access.

## Previewing a pause or stop

Reviewed source baseline `b50e6d0f`. `GET /api/strategies/{strategyId}/intervention-preview?action=pause|stop` states what the command would act on at the moment it is read. It needs `ManageStrategies`, the permission that sends the command. It sends nothing, cancels nothing and retains nothing, and it is not a reservation: the order book can change before the command is sent. The browser Trading screen loads it into the pause and stop confirmation. The preview never holds the command back: while it loads, when it fails, and when it expects a refusal, the operator can still send the command, and the service's receipt is what counts.

| Part of the answer | Source | What an unread source looks like |
|---|---|---|
| Lifecycle state and whether the command is accepted | `StrategyLifecycleManager` registration and the same transition rule the command applies; the run is read from the run repository, as a command reads it | 404 when the strategy is not registered |
| Open orders of the current run | `IOrderManager.GetOpenOrders()`, matched on the run identifier. Orders naming the strategy under another run are counted separately. Orders held for risk approval have not reached the order book and are not counted or listed | `unavailable`, counts null |
| Orders of the current run held for risk approval | `RiskEscalationQueueService.GetUnresolved()`: entries waiting for a decision, or approved and not yet sent, that carry the run identifier. They are reported apart from the order book, with how many are in each state. An order escalated more than once is counted once, and one whose approved release is in progress is counted as being sent, which a stop can no longer withdraw. An entry recorded under the strategy identifier because its order named no run is counted as another run's, not this one's | `unavailable`, counts null, when the host has no approval queue or it cannot be read. Unknown is not empty |
| Open positions of the current run | The paper session a governed paper run opened for itself. Otherwise the book the engine registered for the run, which is the account book and can hold positions from other activity; the response says so. Quantities are exact, so a fractional holding is a position | `unavailable`, count null. Unknown is not flat |
| Live authorization | `StrategyLiveAuthorizationService` for a live run | `unavailable`; `not-applicable` for a run that is not live |

The response lists what the command will and will not do. What an engine session guarantees is stated only while one is bound to the strategy. With a session, pausing stops the engine passing market events to the strategy, and fills for orders already sent are still applied; stopping closes the run to new orders and attempts to withdraw the run's orders waiting for risk approval. Without a session the manager calls the strategy's own pause or stop, and the preview says it cannot vouch for more. Pausing never withdraws orders waiting for risk approval, so an approval given during a pause may still send one. A stop withdraws the held orders the engine session itself recorded; one held before the host last restarted, or submitted outside the session, is not in that set and stays in the queue, and the stop effect says so. Held-order rows follow the rule of the approval queue's own listing, `GET /api/risk/escalations`: `ManageOrders`, and `ManageOrders` on the order's fund account unless the caller is an administrator. A caller without it sees counts. The row carries no approval identifier, because that identifier releases the order. Neither command cancels an open order, closes a position, creates a liquidation order or withdraws a live authorization.

A stop is reported as accepted whenever an engine session is bound, because the manager accepts it before consulting the transition rule; that is how an activating run can be stopped. A pause, and a stop with no session, follow the transition rule.

One condition is reported as blocking a clean outcome. A paper run that owns its paper session is not recorded as completed while the order manager still holds an open order for it (`LiveStrategyRunSession.ReconcilePaperSessionAsync`); the stop then ends as a failed completion that needs reconciliation. Scoped paper intents currently admit only market Day orders, which fill or reject at once, so this state is rare today and has no real-engine test. The unit tests cover the rule the preview applies.

Counts are always returned to a caller who may send the command, including a caller without `ViewTrades` and including orders in accounts the caller cannot read. That is a deliberate choice for review: an operator about to stop a strategy needs to know that work is outstanding, and a count names no instrument, quantity or account. Order rows follow `GET /api/execution/orders`. They require `ViewTrades` and account access for every fund-owned order, even without an intent. Broker orders also require a verified account and visibility of its owning fund. Only legacy paper orders without an intent may appear without an account. Position rows need `ViewTrades`. When the run is bound to a fund account, both order and position rows also need the caller's access to that account, as the paper-session routes require. Rows the caller may not read are counted as withheld.

The same change corrected the browser's reading of the pause and stop result. Both commands return a `VerifiedOperationOutcome` receipt; the Trading screen read a `success` field the receipt does not have, so a completed pause was shown as rejected. It now reads the receipt's state and first issue, including on 409 and 423 responses, and shows the receipt's recovery instruction when a command failed with an uncertain outcome.

## Comparing a deployed run with its research

`GET /api/workstation/runs/{runId}/research-comparison[?researchRunId=]` reads a paper or live run beside the backtest it descends from. Without `researchRunId` it follows `ParentRunId` to the nearest backtest. Both runs must be visible in the caller's tenant and company; a parent in another scope is treated as absent. The browser Strategy screen shows the result for a selected paper or live run. Nothing is written, and the result is not an input to promotion or to any risk control.

The existing run diff subtracts totals and the parity check requires identical inputs. Neither can set a three-week paper run beside a three-year backtest. This comparison uses rates.

| Measure | Definition | Read as within range when |
|---|---|---|
| Fills per weekday | fills ÷ weekdays in the result's window | 0.5× to 2× research |
| Turnover per weekday | Σ\|quantity\| × fill price ÷ starting capital ÷ weekdays | 0.5× to 2× research |
| Average fill notional | traded notional ÷ fills | 0.5× to 2× research |
| Commission per unit traded | signed commission ÷ principal × 10,000, in basis points | descriptive when both rates are available |
| Largest drawdown | fraction of peak equity | at or below the research maximum |
| Net return per weekday | total return ÷ weekdays | shown, never judged |

Weekdays are Monday to Friday between the first and last date of each retained result, including holidays. Bounds are inclusive. The turnover and fill-size measures use quantity × quoted price. Frequency and turnover require five weekdays on each side, and fill size requires ten fills. A drawdown beyond the research maximum is read at any length.

For commission, the deployed run retains the economic principal and whether the gateway supplied a fee for each new fill. A full-run observed rate requires a reported amount on every fill and positive principal. Explicit zero and signed rebates count as evidence. Missing evidence, including legacy fills, leaves that rate unavailable. Research uses the retained research result and its own notional convention. The comparison displays the research request's commission settings alongside the measured results. Because the tapes lack comparable fee-currency and principal-basis evidence, the service withholds a range judgment. These rates describe fill reports. Use financial records for booked fees and cash movements.

A research run keeps its totals in the cost report after its fill rows are dropped; a paper or live run keeps its fill rows. A figure the result does not retain is `unavailable`, not zero. An empty fill list on a paper or live result is a measured zero, because the engine keeps every row it records. A summary-only backtest with no fill evidence is unknown, and its drawdown is unavailable: an imported summary carries a placeholder zero, not a measured maximum.

Limits a reader should keep in mind:

- A reading outside its range is an observation. It does not identify a cause and is not a statistical test. The bounds are fixed conventions, not estimates from the research distribution.
- A paper or live result covers the engine session that produced it. After a host restart the result starts at the resume, and the response says so.
- When the two runs retained different strategy versions, or one retained none, the response says so; a difference can then come from the change in the strategy.
- Starting capital is taken from each result. A paper run on a shared account has no run allocation, so turnover as a fraction of capital describes the account.
- The fills-per-day measure counts fills, not orders; a partially filled order counts once per fill on both sides.

## What a revised version must earn again

Reviewed source baseline `7d7b11ab`. `GET /api/workstation/runs/{runId}/revision-assessment[?againstRunId=]` takes the same two versions as the strategy version comparison: the version a run retained, and either the current saved design or another run's version. It needs `ViewStrategies` or `ManageStrategies` in the run's tenant and company. The browser shows it under the version comparison on the Strategy screen. It writes nothing.

The version comparison says which governed inputs changed and that an approval of one version does not cover the other. It did not say what the earlier version had accumulated. This reading lists it, per kind:

| Kind | A record belongs to a version when | Source |
|---|---|---|
| Backtest | a backtest run with a retained result carries the version's artifact identifier | run store |
| Out-of-sample evidence | a run carrying the identifier has walk-forward evidence recorded on it | run store |
| Paper approval, live approval | an approved promotion record carries the identifier; a record from before approvals carried one follows its source run | promotion history |
| Paper run | a paper run carries the identifier | run store |
| Live authorization | an approved promotion record with a grant carries the identifier; its present state is read from `StrategyLiveAuthorizationService` | promotion history and authorization service |

Each kind has one standing: `same-version` (both sides are one version), `same-inputs-resaved` (the governed inputs match but the design was saved again after the run, so the promotion review asks for a new backtest), `to-produce-again` (retained for the run's version and not for the other), `held-by-both`, `held-by-target-only`, `not-held`, or `unavailable` when an approval kind cannot be established. Counts are complete; at most ten records per side are listed, newest first.

What the reading does and does not establish:

- Identity is the artifact identifier and nothing else. A strategy name or version label is not used. Runs of the strategy that retained no version are counted for neither side and reported as a number, as are runs of a third version.
- Only runs visible to the caller's scope are read. An approval is read only through a source run that retained the caller's own tenant and company, as the promotion history is. An approval decided on a run that names no tenant, on a run that is no longer retained, or with no version on either is counted as unassigned and not listed; while any is unassigned, an approval kind with nothing assigned reads `unavailable`, not `not-held`. An approval whose source run belongs to another tenant or company is not counted at all.
- Holding a record is not passing a check. A version with a backtest on record can still fail the promotion thresholds. The promotion review decides.
- A rejection is not listed. It is a decision about a run, not something the version holds.
- When the governed inputs match but the saved design was saved again after the run, the standing is `same-inputs-resaved`, not `same-version`: promotion pins the saved revision, so the records name the earlier one.
- The current saved design is read under the run's own cost and fill assumptions. A backtest of it under other assumptions is a different version and is not counted for it; the reading says so.
- A live authorization's state is read at the time of the request. Without the authorization service the grant is listed with its state unread. When its revocation or version record cannot be read, the grant is listed with its state unverified; an unreadable record is never taken as no revocation.
- Nothing is invalidated, revoked or carried over by this reading. The existing checks do that: promotion refuses a changed design, and a live authorization blocks when the run's version differs from the one approved.

## Reading retained runs as one portfolio

Reviewed source baseline `ae832f2b`. `POST /api/workstation/runs/portfolio-study` takes two to eight retained runs and adds the daily values they already hold. It needs `ViewStrategies` or `ManageStrategies` in the caller's tenant and company, and returns 404 when any named run is outside that scope. The browser Strategy screen offers it for the runs ticked for the equity-path chart. It simulates nothing, retains nothing, reserves no cash and creates no order, and it is not an input to promotion or to any risk control.

The Strategy Builder combination study re-runs builder definitions over one window. Registered-strategy backtests, paper runs and live runs had no equivalent: the run comparison sets two runs side by side and the equity-path chart draws them on one scale, but neither adds them. A reader could not see how far two runs fell together, whether they needed cash on the same dates, or whether they held the same instrument.

| Part of the answer | Definition | Not available when |
|---|---|---|
| Shared window | Latest first date to earliest last date of the runs' retained daily values. A run with no value on a date in the window carries its previous one; carried dates are counted per run | Fewer than two shared dates: status `no-common-window` |
| Combined value, return and largest fall | Sum of the runs' values per date, measured from the first shared date | A run retained totals only: status `result-unavailable`, naming the run |
| Sum of each run's largest fall | Each run's own largest fall inside the window, added. The combined fall cannot exceed it | — |
| Without each run | The other runs added over the same dates: gain or loss, largest fall, most cash drawn together and dates over the shared cash. Amounts only, because a percentage would depend on whether the capital of the run left out is kept as cash | Nothing was combined; cash as for "Cash drawn together" |
| Correlation per pair | Pearson correlation of returns between successive dates on which both runs have their own value. Below 20 such returns it is shown as `small-sample` | Fewer than two shared returns, or a run that did not vary |
| Share of risk | Each run's share of the variance of the combined daily return; the shares add up to one | Fewer than three dates, or a combined value that is not positive or does not vary |
| Cash drawn together | Per date, each run's starting capital less its retained cash balance, added. With a shared cash amount: the dates on which the total exceeded it, the first such date and the largest shortfall | A run whose value comes from a separately modelled option layer (Covered Call): its cash covers the underlying account only |
| Symbols held by more than one run | Symbols two or more runs held at the same day-end, the dates, and the dates one run was long while another was short. At most 25 are listed; the count is complete | — |

A run can be given a capital amount in place of the capital it ran with. Its values and cash are then multiplied by allocation ÷ retained starting capital. No new simulation is run, so minimum lots, fixed fees and market capacity are ignored; the response says which runs were scaled.

Limits a reader should keep in mind:

- The runs are added as they were retained. In one account their orders in the same symbol would have interacted, and risk limits and available cash would have applied to the total.
- The result without a run is what the other runs retained. They are not given its capital, and orders or limits it affected in a shared account are not replayed. The broker-account [decision study](../reference/decision-studies.md) asks the forward question instead: what closing one run's current positions would change under a stated price move.
- Cash drawn rises with purchases, realised losses and borrowing, and falls with sales and realised gains. It is not buying power, margin requirement or a reservation. A date over the shared amount means the runs could not all have traded as retained on that date.
- Runs that report different currencies are not added and nothing is converted: status `mixed-currency`. When a run retained no currency the amounts are added as retained and the response says so.
- Mixing a backtest with a paper or live run is allowed and disclosed. A backtest's values are simulated fills.
- Symbol overlap compares symbol text. It does not resolve two symbols to one issuer, an option to its underlying, or a renamed ticker.
- A correlation over a short window describes that window. No figure is a forecast or a statistical test.
- A Covered Call backtest retained without its option layer values the underlying account only. It stops the study (`result-unavailable`) instead of being added as the whole strategy.
- A paper or live run bound to a financial account retains that account's whole cash and value, not an amount attributed to the run. It stops the study (`result-unavailable`): two such runs on one account would be counted twice.
- No absent figure is shown as zero. A shared cash amount that was not given leaves the count of dates unavailable, not zero.

## Stating a thesis and reading it on its candidates

Reviewed source baseline `47605037`. A thesis records why a strategy is being researched and what would count against it, before or beside the runs that test it. It is a research record. Promotion reads only whether the version was [retired](#retiring-a-strategy-version), live authorization and order admission do not read it, and recording or concluding one approves nothing.

Before this, the run library held results with no retained reason for them. A reviewer comparing two variants had to know from memory that they tested the same idea, and nothing recorded how many variants had been tried. The Strategy Builder keeps a thesis on one saved definition (see [Strategy builder research evidence](strategy-builder-research-evidence.md)); registered and Designer strategies had none, and no record spanned several versions.

| Route | Effect |
|---|---|
| `POST /api/workstation/theses` | State a thesis: title, rationale, optional return source, universe, horizon, benchmark, what would count against it, and up to 12 criteria. Optionally names the first candidate. |
| `GET /api/workstation/theses`, `GET /api/workstation/theses/{thesisId}` | List theses; read one with the evidence retained for its candidates now. |
| `POST …/{thesisId}/revisions` | Add a wording. Needs the current revision number and a reason. Earlier wordings are kept. |
| `POST …/{thesisId}/candidates`, `POST …/{thesisId}/candidate-withdrawals` | Link a strategy version by naming the backtest that is its research; withdraw a candidate with a reason. |
| `POST …/{thesisId}/conclusions` | Record a conclusion on the reading the caller saw. |
| `POST …/{thesisId}/retirements` | Retire a candidate's strategy version with what was learned. |
| `GET /api/workstation/runs/{runId}/theses` | The theses a run's strategy version was researched under. |

Reads need `ViewStrategies` or `ManageStrategies`; writes need `ManageStrategies` and name the signed-in caller. A thesis is visible only in the tenant and company that recorded it, and reads only runs visible there. The browser Strategy screen shows the panel on a selected run: the rationale, each criterion read per candidate, the trial counts and the conclusion. From a backtest it can state a thesis, link the backtest to a thesis of the same strategy, and record a conclusion. Revising and withdrawing are API-only.

### Criteria

| Measure | Read on | Meets when | Unavailable when |
|---|---|---|---|
| `total-return` | research, deployed | retained net return ≥ threshold | the run retained no result |
| `annualized-return` | research | ≥ threshold | the run retained no result |
| `max-drawdown` | research, deployed | fraction of peak ≤ threshold | an imported summary, which carries a placeholder zero |
| `sharpe-ratio` | research | ≥ threshold | not finite, or zero on an imported summary |
| `fill-count` | research, deployed | fills ≥ threshold | the result retains no fill evidence |
| `out-of-sample-sharpe`, `walk-forward-degradation` | research | ≥ threshold | no walk-forward evidence is recorded on the backtest |

Returns and drawdown are fractions. A figure equal to its threshold meets it. Research criteria are read on the backtest named for the candidate. Deployed criteria are read on the most recently started paper or live run of the same artifact identifier; a version with none shows no deployed reading, which is not an unmet criterion. Sharpe and annualized figures are not read on a paper or live result because that result does not carry a figure that can be relied on for them.

### What the reading discloses

- **Trials.** The number of candidate versions, the retained backtests of those versions, how many of each version's backtests meet every research criterion, and the retained backtests of the same strategies that belong to other versions. The counts are stated; no multiple-testing adjustment is applied.
- **Criteria written after the result.** When the criteria now in force were stated after a candidate's research backtest ended, the reading says so. Rewording the thesis without changing its criteria does not move that date.
- **One backtest per version.** A version already linked cannot be linked again through a different backtest. The candidate has to be withdrawn first, and the withdrawal stays in the history.
- **Unreadable records.** A stored line that cannot be read is counted and reported. It is never treated as absent.

### Conclusions

A conclusion is one of `supported-so-far`, `not-supported`, `inconclusive` or `withdrawn`, with a reason. It carries the fingerprint of the reading the caller saw; if the thesis, its candidates or their figures changed in between, it is refused. `supported-so-far` is also refused unless a candidate meets every research criterion and has no deployed criterion unmet, the thesis states at least one research criterion, and every stored record can be read. After a conclusion, a new revision, a changed candidate set, a new backtest of a candidate version or a new deployed result marks it `conclusion-superseded`; the conclusion itself stays as recorded.

Limits a reader should keep in mind:

- Meeting the criteria describes retained results. It does not establish that the thesis is true, and it is not a statistical test.
- A revised strategy has a new artifact identifier. From its run the thesis is found as `same-strategy-other-version`, and its criteria are not read on it until its own backtest is linked. The rationale carries forward; the evidence does not.
- A run with no artifact identifier is matched only as the named backtest or a run started directly from it.
- Thresholds are absolute. There is no benchmark-relative or cost-adjusted criterion, and the benchmark field is text.
- The conclusion identifier and the fingerprint are unkeyed hashes. They detect change and damage, not a deliberate rewrite of the file.
- Storage is the append-only file `strategies/theses/theses.jsonl` under the data root. There is no migration; an older binary ignores the file.

### Retiring a strategy version

A retirement keeps the thesis conclusion, the latest paper or live run read beside its backtest, and what was learned. It is refused unless:

- the thesis has a conclusion on its current figures;
- no paper or live run of the version is executing. A run whose restart was deferred cannot be stopped, so the caller must confirm (`endIdleRuns`) that it is ended as cancelled. It then does not start again. It stays ended if saving the retirement fails, and the caller can retry;
- no order of the version is open or held for risk approval;
- any live authorization is revoked or expired;
- each run is flat by its own fills. When a run's record shows a position, or is incomplete, the caller must state what became of it. The note is kept beside the reading. Without it, a position closed at the broker would block retirement for good, because the run never sees that trade. A fill made while the host was down counts as incomplete when the order history shows it and the run's record does not.

Orders, runs, authorizations and stored thesis records that cannot be read count against retiring, and no note overrides them. A version is retired once. The record closes no position and revokes nothing.

A retired version cannot be promoted, to paper or live, in the browser or on the desktop. Evaluating, previewing and approving all refuse it; a new version of the strategy is promoted instead. If the retirement records cannot be opened, every promotion is refused. A single damaged record refuses only the version it names, so one bad line does not stop all promotions; a record too damaged to name its version is not caught.

## Planning a rebalance across sleeves

Reviewed source baseline `cbd04c74`. `POST /api/fund-structure/sleeves/rebalance/preview` answers the step between a strategy's signal and an order: given what each sleeve wants to hold, what should the shared account trade? It needs `ViewStrategies`, `ManageFundStructure` or `ViewLedgerReports`, is declared non-mutating, reads no account, and creates, reserves and authorizes nothing. `SleeveTargetRebalancePlanner` (`src/Meridian.Contracts/FundStructure/SleeveTargetRebalancePlanner.cs`) does the arithmetic beside `SleeveCapitalReservationPlanner`. Portfolio → **Rebalance plan across strategy sleeves** is the browser consumer.

The plan keeps five things apart that are easy to run together:

| Concept | In the plan |
|---|---|
| Strategy signal | A sleeve's target weight of its own capital |
| Desired portfolio state | Net target quantity per symbol, after sleeves are added |
| Proposed adjustment | Net target less holdings and less working orders counted as if they fill |
| Executable order | Not produced. The funded quantity is what settled cash covers; submitting it is a separate, governed action |
| Actual position | The held quantity as supplied, never altered by the plan |

Method `net-targets-whole-units-settled-cash-v1`:

- **Sizing.** A sleeve's desired quantity is capital × weight ÷ price, truncated toward zero to a whole unit. Weights in one sleeve may not total more than 100% of its capital; leverage needs financing terms the plan does not model. A short needs `allowShort`.
- **Netting.** Desired quantities are added per symbol. A long in one sleeve and a short in another cancel before anything is traded; the cancelled quantity and its value are reported, and the line is marked as sleeves disagreeing.
- **Working orders.** Unfilled buys and sells count as if they fill, so the plan does not propose the same trade twice. A working order against the proposed trade is flagged, since cancelling it would shrink the trade.
- **Cash.** Purchases plus assumed costs are checked against settled cash less the cash working buys hold (at their limit, or the planning price). Sale proceeds count only with `countSaleProceeds`. Buying power is echoed and never spent; when it exceeds settled cash during a shortfall the plan says using it would borrow. Unknown settled cash leaves the check `NotEvaluated`; it is neither zero nor unlimited.
- **Shortfall.** Every purchase is scaled by the same factor and truncated to a whole unit (`fundedQuantity`). Sales are not scaled. The proposal itself is left as computed.
- **Unusable inputs.** A symbol with no price, or with a price older than `maximumPriceAgeSeconds`, undated, or dated after `asOf`, is not sized and is left out of every total; `isComplete` is false.
- **Limits.** Largest position, turnover budget and sleeve capital against settled cash plus holdings are reported. Nothing is trimmed: a limit breached by sleeves that each stay inside it is a decision for the allocator, and the finding says whether any sleeve breaches alone.
- **Holdings no sleeve targets** are reported and left alone unless the policy sells them.

Worked fixture (`SleeveTargetRebalancePlannerTests`): sleeve A has 100,000 in AAPL 50% and MSFT 30%; sleeve B has 50,000 in AAPL 40% and XOM 20%; prices are 200, 400 and 100; the account holds 300 AAPL and 100 MSFT. Net targets are 350, 75 and 100, so the plan buys 50 AAPL, sells 25 MSFT and buys 100 XOM, 10,000 each. At 10 bp cost and 10,030 of settled cash the plan needs 20,030, is short 10,000, and funds 25 AAPL and 50 XOM. AAPL is 46.67% of sleeve capital though sleeve A alone is 33.3%.

Limits of this reading:

- Inputs are as posted. The browser can copy equity holdings and reported cash from the execution account; reported cash is not known to be settled, working orders are not loaded, and option and bond rows are left out because quantity × price is not their value.
- One currency, whole units, no contract multipliers, lot sizes, borrow, margin or tax lots.
- The assumed cost is a flat rate on traded value, not a fill model.
- Nothing ties a funded quantity to a reservation. Two plans prepared at once can both count the same cash.
- A target weight is typed in. Nothing yet derives it from a Strategy Builder definition's rebalance rule or a registered strategy's live targets.

## Reviewing a deployed run

Reviewed source baseline `f593a2ec`. Evidence is synthetic: fixture runs, a temporary file store, in-memory operator controls, no brokerage connection and no order.

Before this change the comparison with research was a reading that left nothing behind. The live promotion checklist asked the approver to tick `PAPER_VALIDATION_REVIEWED` and accepted any text after the colon as its evidence. Nothing recorded who had looked at the paper run, what the figures were when they looked, or whether the run had changed since.

| Step | Before | Now |
|---|---|---|
| Conclude on a paper or live run | Outside the application | A retained review: conclusion, reason, reviewer, time, and the comparison figures as the server read them |
| Accept a reading that is out of range | Implicit | A supporting review must name each measure that is outside its range, unread for a small sample, or unavailable |
| Know the review still describes the run | Not possible | Each read recomputes the comparison and reports `current`, `superseded` with what changed, or `stale` against an age limit the caller sets |
| Cite paper validation in a live promotion | Free text | `PAPER_VALIDATION_REVIEWED:paper-review/{reviewId}` is verified against the retained record. Free text is still accepted |
| A reviewer concludes against the run | No effect on promotion | The live promotion of that paper run is not eligible until a later supporting review is recorded |
| Revise the strategy | Review not listed | The revision assessment lists the latest review per version under `run-review` |

### Routes

`GET /api/workstation/runs/{runId}/reviews[?maxAgeDays=N]` needs `ViewStrategies` or `ManageStrategies`. `POST` to the same route needs `ManageStrategies`. Both need the run to be visible in the caller's tenant and company; otherwise 404. The browser shows the panel under **Compared with research** on the Strategy screen for a paper or live run.

The POST body is `conclusion`, `rationale`, and optionally `researchRunId`, `acknowledgedMeasures` and `expectedFingerprint`. The reviewer is the signed-in user. The figures are computed by the server from the retained runs; the body cannot supply them. Responses: 201 recorded, 400 refused with the reason, 409 when `expectedFingerprint` no longer matches the figures.

### Conclusions

| Conclusion | Can be recorded when | Effect outside the record |
|---|---|---|
| `supports-next-stage` | The comparison status is `compared`, the run and the backtest both retained the same strategy version, and every flagged measure is acknowledged | Can be cited by a live promotion of a paper run while it is the latest review and current |
| `continue-observing` | Always, for a paper or live run | None. It does not lift a hold left by an earlier review |
| `reassess-research` | Always | Holds a live promotion of the paper run until a later review supports it |
| `do-not-proceed` | Always | Holds a live promotion of the paper run until a later review supports it |

A backtest is not reviewed. A run with no retained result can be recorded as `continue-observing`, `reassess-research` or `do-not-proceed`, with the comparison status retained and no measures invented.

### What makes a review current

The fingerprint is a SHA-256 over the run identifier and mode, the run's strategy version and input hash, the time its end was recorded, the comparison status, the backtest's identifier and version, and every measure's code, research figure, observed figure and reading. The standing is `superseded` when any of those differ on a later read, and the response lists the differences, for example "Fills per weekday read within range at the review and reads above range now." A later read uses the backtest the review read; when that backtest is no longer readable the review is superseded.

A review identifier is a hash of the review's content, the run it names, and the tenant and company it was recorded in. The content includes the comparison summary and each measure's label and unit, because those are shown as what the reviewer read. A stored record that no longer matches its identifier is not read as a review. Its run and tenant are part of what cannot be trusted, so it is not assigned to any run. While any record in the store is in that state, or any line cannot be read at all, every live promotion is held and no review can be cited: the damaged record might be the one that holds the run. A store that exists and cannot be opened is an error, not an empty history. The hash is unkeyed, so it detects damage and casual edits, not a deliberate rewrite of both content and identifier.

"Latest" means last recorded. Each tenant numbers its own reviews, so the number is for display and the order of the store decides.

### What the live promotion does with reviews

- `GET /api/promotion/evaluate/{runId}` for a paper run reports not eligible, with the review named in the blocking reasons, from a review that concludes `reassess-research` or `do-not-proceed` until a later review concludes `supports-next-stage`. Approval is refused through the same evaluation, so nothing about the cited evidence lifts it. Completing a retained approval later applies the same hold and checks its citation again.
- An approval whose `PAPER_VALIDATION_REVIEWED` value starts with `paper-review/` is refused unless the named review is retained for that paper run in the caller's tenant and company, is intact, is the latest review, concludes `supports-next-stage`, and its fingerprint matches the figures now. A host without the review service refuses a named review; it never accepts one it cannot check.
- A value that mentions `paper-review/` without starting with it is refused, so the promotion record cannot carry text that looks like a checked citation.
- Any other `PAPER_VALIDATION_REVIEWED` value is accepted as before. Requiring a retained review for every live promotion is a policy decision left to the owner; see the remaining priorities.

Every other check is unchanged: the promotion policy, trust evidence, walk-forward evidence, the manual override, the checklist, live authorization and order admission.

### Limits

- A review is a person's reading. It is not a statistical test, and a supporting review does not mean the strategy will keep performing.
- The comparison's ranges are the fixed conventions described under [Comparing a deployed run with its research](#comparing-a-deployed-run-with-its-research). A paper or live run retains its result when it ends, so a running run has nothing to compare and cannot be supported.
- The reviewer and the promotion approver may be the same person, and a hold can be lifted by anyone with `ManageStrategies` who records a supporting review. No separation is enforced.
- A paper-to-live evaluation now reads the review store. Where the store cannot be read, the evaluation fails; it does not proceed without it. The store is one file for all runs and is read whole.
- An unscoped caller (the desktop's local promotion path, on a legacy run that names no tenant) reads the reviews of every tenant for that run.
- No age limit applies at promotion. `maxAgeDays` affects only the standing reported to the caller.
- Reviews are read within the tenant and company that recorded them. A legacy run that names no tenant is readable by all tenants; a review of it is not.
- Storage is an append-only file, `strategies/run-reviews/run-reviews.jsonl` under the data root, with a lock file beside it. There is no migration. An older binary ignores the file; removing the file removes the hold and makes cited reviews unverifiable, so preserve it with the promotion history.
- There is no desktop or MCP consumer yet.

## Finding the runs that need a reviewer

Reviewed source baseline `81769f93`. Evidence is synthetic: fixture runs, a temporary review store, an in-memory run store, no brokerage connection and no order.

A retained review could be read only by opening the run it belonged to. Nothing listed the paper sessions that had ended unreviewed, the reviews a run had since outgrown, or the reviews that concluded against a run and were then left. A review that said "research again" held the live promotion and went no further.

`GET /api/workstation/run-reviews/queue[?maxAgeDays=N&limit=M]` reads every paper and live run in the caller's tenant and company and lists the ones that need a reviewer. It needs `ViewStrategies` or `ManageStrategies`. `StrategyRunReviewQueueService` (`src/Meridian.Strategies/Services/StrategyRunReviewQueueService.cs`) derives the list on each read from the run repository and the review store. It keeps no state, so an item cannot be dismissed: it leaves when a review is recorded or the run changes. Reading it records no review, lifts no hold, and starts, stops and promotes nothing.

| State | When | What it means outside the queue |
|---|---|---|
| `adverse-review` | The latest review that did more than ask for more observation concludes `reassess-research` or `do-not-proceed` | For a paper run, the live promotion is held, as the promotion gate already enforces. For a live run nothing is stopped; the item says so and points at the pause or stop preview |
| `review-superseded` | The run, its backtest or a measured figure differs from what the latest review read | The earlier review can no longer be cited in a live promotion |
| `awaiting-review` | The run has a recorded end and no review | None. An unreviewed run is not held |
| `review-stale` | The latest review is older than `maxAgeDays` | None. Without `maxAgeDays` no review is stale |
| `observing` | The latest review asked for more observation and still describes the run | None |
| `running-attention` | The run is open and its monitoring reading has a finding that asks for attention and that no later review has answered | None. A passed loss tolerance has urgency `act`; the finding says whether the run was paused, which happens only when its draft asks for it |
| `running-review-due` | With `maxAgeDays`, the run has been open longer than that and has no review | None |

A run with a supporting review that still describes it is counted as `reviewedCurrent` and not listed. A run with no recorded end is listed only for what its monitoring reading shows or, under an age limit, for having no review (the two `running-` states below); otherwise, unreviewed, it is counted as `notEnded`. A running run that already has a review is otherwise read like any other. The counts add up to the deployed runs read.

Three rules keep the list short enough to act on:

- **One item per deployment.** An unreviewed ended run is listed when it is the latest ended run of its strategy, mode and fund account. Earlier unreviewed runs of the same deployment are counted on that item (`earlierUnreviewedRunCount`) and in `counts.earlierUnreviewed`.
- **A promoted run is never folded.** An unreviewed paper run that a live run descends from is listed whatever came after it, ahead of other unreviewed runs, with the live run named.
- **What happened after an adverse review.** The item reports the latest backtest and the latest paper or live run of the strategy started after the review, and whether that backtest retained a different strategy version (`followUp`: `none`, `research-since`, `deployed-since`). With nothing started the urgency is `act`; otherwise `information`, unless a live run descends from the reviewed run, which keeps the item at `act` and names the live run. A later run does not answer the review: the reviewed run stays held until a later review of it supports it, and the later run is reviewed on its own figures.

Order: a running run past its loss tolerance, an adverse review with nothing started since, another running run that needs attention or a superseded review, an unreviewed run with a live descendant, an unreviewed run, a stale review, an adverse review with something started since, a request for more observation; then the most recently ended first. Urgency orders a reviewer's attention. It is not a measure of risk or loss, and a run that is not listed has not been found sound.

When the review store holds a record that no longer matches its identifier, or a line that cannot be read, `storeUnreadableReason` says so. The promotion gate holds every live promotion in that state, so every paper item reads `holdsLivePromotion: true`, and a run's review packet carries the same critical item even when the run has no item of its own. The queue still lists what the readable records show.

### Where the queue is read

| Consumer | What it shows |
|---|---|
| Browser, Strategy → run library: **Runs that need a reviewer** | The list, the counts in words, an age limit selector, and **Open run** for a run in the library. A queue that could not be loaded is reported as such, never as empty |
| Operator inbox (`GET /api/workstation/operator/inbox`), browser and desktop | Work items of the new kind `StrategyRunReview` for items whose urgency is `act` or `review`: at most five, then one item counting the rest. An unreadable store is a critical item. Contributed only to callers with `ViewStrategies` or `ManageStrategies` in a resolved tenant and company |
| Run review packet (`GET /api/workstation/runs/{runId}/review-packet`) | The same work item for that run, beside the evidence items. Whether the evidence was read and whether anyone reviewed the run are separate, so the reminder replaces neither "Review packet ready" nor an evidence gap |
| MCP | `get_strategy_run_review_queue` and `get_strategy_run_reviews`, GET-only through the operator's session. Neither can record a review |

The work item's identifier is the queue item's, so the inbox and the packet describe one condition once. Its age is counted from when the condition arose (the review, or the run's end), not from each read.

Worked fixture (`StrategyRunReviewQueueTests.FromAnAdverseReviewToARevisedRun_TheQueueFollowsEachStep`): a 60-fill paper session ends on 20 November 2026 and is listed as `awaiting-review`. A reviewer records `reassess-research` on 1 December; the item becomes `adverse-review`, urgency `act`, promotion held. A backtest of a revised version is started on 2 December; the same item becomes `information` with `research-since` and "on a different strategy version", still held. A paper session of the revision ends on 22 December and is listed first as `awaiting-review`; the earlier item reads `deployed-since`. A supporting review of the revision's session removes that session from the queue; the earlier run remains held.

### Limits

- The queue reads the whole run library and the whole review store on each request, and recomputes the comparison with research for every reviewed run. The inbox reads it on every refresh. Both stores are in-process files today; a large library will want a cached projection.
- A legacy run that names no tenant is listed for every tenant, and each tenant's queue reads only its own reviews of it, while the promotion gate reads such a run without a scope and so reads every tenant's reviews. For those runs the queue's `holdsLivePromotion` can differ from the gate. The per-run review history already had this property.
- The latest-review fields name the latest review; the reason names the deciding one, which can be earlier when a later review only asked for more observation.
- The inbox count of further runs is taken from the first 200 queue items.
- "Latest" among unreviewed runs is by recorded end, then start, then run identifier. A deployment is a strategy, a mode and a fund account; a run with no account is its own deployment.
- Follow-up is matched on strategy identifier and start time. It does not check that a later backtest descends from the reviewed version or addresses the reviewer's reason.
- The run packet reads only the runs of the run's own strategy, so a live descendant recorded under a different strategy identifier is not seen there. The queue route reads all runs.
- An adverse item stays while the run is held. A strategy that was retired after an adverse review keeps its item, as information once anything was started afterwards.
- The desktop shows the items through the shared operator inbox and opens the Strategy workspace; it has no queue page of its own, and no desktop form records a review.
- No schedule reads the queue and no notification is sent. An assistant can read it through MCP on request.

## Drafting a deployment

Reviewed source baseline `cc47f9dc`. Evidence is synthetic: fixture runs, a temporary draft store, a temporary promotion history, an in-memory run store, no brokerage connection and no order.

Approving a promotion created the target run from the source run and nothing else. How much capital the operator meant to put behind the strategy, the loss they would accept, the feed and the schedule were in nobody's record, so an approver had nothing to read beside the run's metrics, and a later reader of a paper or live run could not say what configuration it had been approved under. An operator who wanted a different parameter had no place where the system would tell them that the promotion copies the source run's value.

A deployment draft is a named, append-only record written for one retained run: a backtest (towards paper) or a paper run (towards live). `StrategyDeploymentDraftService` (`src/Meridian.Strategies/Services/StrategyDeploymentDraftService.cs`) retains it under `strategies/deployment-drafts` and reads it against the source run on every read. Nothing is copied from the reading into the record.

| Route | Effect |
|---|---|
| `POST /api/workstation/deployment-drafts` | Save a draft for a run: name, planned capital, optional currency, loss tolerance, what happens when it is passed (`lossToleranceAction`: `warn` or `pause`), fund account, feed, schedule, parameter changes and notes. |
| `GET /api/workstation/deployment-drafts`, `GET …/{draftId}` | List drafts; read one against its source run as retained now. |
| `POST …/{draftId}/revisions` | Add a wording. Needs the revision the caller read and a reason. Earlier wordings are kept. The new wording is bound to the source run as it is retained at that moment. |
| `POST …/{draftId}/withdrawals` | Withdraw the draft with a reason. Its wordings stay. |
| `GET /api/workstation/runs/{runId}/deployment-drafts` | The wording a run's own promotion cited, and the drafts written from the run. |

Reads need `ViewStrategies` or `ManageStrategies`; writes need `ManageStrategies` and a named caller. Drafts are read within the tenant and company that recorded them.

### What the reading reports

Each wording retains the source run's strategy version, input hash and a digest of its parameters as they were when the wording was written. The reading compares them with the run now and reports findings in three severities. Only `blocking` refuses a citation.

| Finding | Severity | When |
|---|---|---|
| `source-unavailable` | blocking | The source run can no longer be read |
| `source-changed` | blocking | The run's strategy version, input hash or parameters differ from what the wording was written against. A revision binds the draft again |
| `parameter-not-researched`, `parameter-unknown` | blocking | A requested parameter differs from the source run's value, or is not one of its parameters. A promotion copies the source run's parameters, so the value would not reach the deployed strategy |
| `account-differs` | blocking | The draft names a fund account other than the source run's. A promotion keeps the source run's account |
| `drawdown-exceeds-tolerance` | blocking | The source run's largest drawdown fraction applied to the planned capital is above the stated loss tolerance. Equal is not above |
| `store-damaged` | blocking | A stored draft record cannot be read. It might be a later wording or a withdrawal |
| `capital-above-source`, `capital-source-unavailable` | review | Planned capital is larger than the run's starting capital, or the run retained none |
| `drawdown-unavailable` | review | A tolerance is stated and the run retained no measured drawdown (an imported summary, or an account-bound paper session whose figures describe the whole account) |
| `pause-cannot-act` | review | The draft asks for a pause at the loss tolerance and the paper run would be bound to a fund account, so its own fall could not be measured |
| `competing-drafts` | review | Other open drafts for the same fund account and target; their planned capital is summed as written |
| `no-strategy-version` | review | The source run retained no strategy version |
| `gate-refuses` | review | The promotion gate does not accept the source run now. The gate, not the draft, decides |
| `account-carried`, `no-loss-tolerance`, `revised-after-approval`, `not-enforced` | information | Stated for the reader |

Method. The capital ratio is planned capital divided by the source run's starting capital, to four decimals. The drawdown at planned capital is the run's largest fall from a peak, as a fraction of the peak, multiplied by the planned capital, to two decimals. It is arithmetic on one retained result: it assumes losses scale with capital, ignores market impact at a larger size, and is not a forecast or a risk limit. A figure the run did not retain is null and is never read as zero; a tolerance that was not stated is not read as zero either. Drafts reserve no capital and are not compared with an account's cash or buying power.

Readiness is derived on each read and is separate from the record's status (`open`, `withdrawn`):

| Readiness | Meaning |
|---|---|
| `citable` | No blocking finding, and the gate, where it could be read, accepts the source run. An approval may cite this revision |
| `gate-blocked` | No blocking finding of the draft's own; the gate refuses the source run now |
| `blocked` | A blocking finding stands. A promotion that cites the draft is refused |
| `approved` | A retained promotion decision cites the draft |
| `withdrawn` | The draft was withdrawn |

None of these is execution authority. `citable` means only that a human approver may name the revision.

### What the promotion does with a draft

- Citing a draft is optional. An approval without one is accepted exactly as before.
- An approval cites a revision by adding `DEPLOYMENT_DRAFT:deployment-draft/{draftId}@{revision}` to its evidence references. `PromotionService` refuses the approval unless the draft is retained in the caller's tenant and company, is open, was written for this source run and target, is cited at its latest revision and carries no blocking finding. A refusal is audited as `PromotionEvidenceInvalid`, reserves no decision and creates no run.
- A reference that mentions `deployment-draft/` under any other key, or a `DEPLOYMENT_DRAFT` value in any other form, is refused, so text cannot read in the promotion record like a checked citation. A host without the draft service refuses a named draft; it never accepts one it cannot check.
- The decision retains the reference. The target run is created as before: it keeps the source run's parameters, fund account and data references. The draft's capital, feed and schedule do not change it.
- A draft can be revised after it was cited. The cited wording stays, the draft reads `revised-after-approval`, and `GET …/runs/{targetRunId}/deployment-drafts` still returns the wording the decision named.
- Completing a retained approval after an interruption does not check the citation again; the decision was already durable.

### Where drafts are read

| Consumer | What it shows |
|---|---|
| Browser, Strategy → run library → a run's detail: **Deployment drafts** | For a backtest or paper run, each draft written from it with its capital beside the source run, its findings and the reference to cite, and forms to save, revise and withdraw. For a paper or live run, the wording its promotion cited. A read that fails is reported as unavailable, never as "no drafts" |
| MCP | `get_strategy_run_deployment_drafts` and `get_strategy_deployment_draft`, GET-only through the operator's session. Neither can write a draft |

Worked fixture (`StrategyDeploymentDraftTests`): the source backtest started with 1,000,000 and its largest drawdown was 0.08. A draft planning 250,000 reads a ratio of 0.25 and a drawdown of 20,000 at that capital. With a tolerance of 25,000 it is `citable`; with 15,000 it is `blocked` and an approval citing it is refused with no run and no decision retained; with 20,000 it is not blocked. An approval citing the standing draft creates the paper run with the source run's parameters, the draft reads `approved`, and after a later revision to 500,000 the paper run still reads the 250,000 wording it was approved under.

### Limits

- A draft is not a deployment configuration the engine runs. Capital, feed and schedule are read by people. Binding a sleeve budget to order admission needs settlement, currency and concurrency rules first (see the remaining priorities).
- Before approval the loss tolerance is checked against one retained drawdown of one run. After deployment it is read against the run's own falls (see [Monitoring a run while it runs](#monitoring-a-run-while-it-runs)). It is not an order limit; see [Choosing what a passed loss tolerance does](#choosing-what-a-passed-loss-tolerance-does).
- Planned capital of competing drafts is summed without currency conversion and is not compared with any account balance.
- The gate reading is the gate's evaluation at read time, without the evidence an approval would supply. The approval evaluates everything again.
- A source run that retained no strategy version is bound by parameters and input hash only.
- The store is read whole on every request, under a lock file, like the review and thesis stores.
- The desktop registers the draft store so its promotion gate can verify a citation; it has no page to write or read a draft.
- The browser's promotion gate lists the open drafts of the evaluated run and cites or removes one in the approval's evidence references. The desktop gate has no such list; the reference is copied there.

## Monitoring a run while it runs

Reviewed source baseline `b714d650`. Evidence is synthetic: fixture runs, a temporary observation store, a scripted price feed, substituted order responses, no brokerage connection and no order.

A paper or live run kept its fills, equity and drawdown in memory and retained them when it ended. Until then the comparison with research answered "has not retained a result yet", the review queue counted the run and did not list it, and the loss tolerance its approver had read was never set beside what the run was losing. A run whose feed had stopped, whose orders were all refused, or that the engine had declined to start, looked like any other open run.

The live session now retains an **observation** when an activation begins, at each day close and when the activation ends, in `strategies/run-observations` (one file per run). `StrategyRunMonitoringService` (`src/Meridian.Strategies/Services/StrategyRunMonitoringService.cs`) derives a reading from them on each request.

`GET /api/workstation/runs/{runId}/monitoring[?asOf=]` needs `ViewStrategies` or `ManageStrategies` and a run visible in the caller's tenant and company. A backtest or an unknown run is 404. With `asOf` it reads the observations retained by then, so what a reviewer could have seen on a past date can be read again; what the engine was doing then is not retained and reads `unknown`. The run record keeps only its latest state, so a silence finding for a past moment says when a pause at that time cannot be ruled out.

| Finding | Severity | When |
|---|---|---|
| `loss-tolerance-exceeded` | act | The largest measured fall is above the loss tolerance of the draft revision the run's promotion cited. Equal is not above |
| `outside-research/{measure}` | review | A measure is outside its range from the parent backtest, by the same measures, ranges and minimum samples as the [comparison of an ended run](#comparing-a-deployed-run-with-its-research) |
| `pause-cannot-act` | review | The draft asks for a pause at the loss tolerance and the run's fall, or a fall beyond the one it was already paused for, cannot be measured, so the pause would not happen |
| `approval-unreadable` | review | A promotion created the run, and its decision or the draft wording it cited can no longer be read. No tolerance is applied |
| `orders-all-refused` | review | The current activation placed orders, none filled, and every one was refused |
| `not-loaded` | review | The run is open and this host's engine is not running it, with the reason when the engine declined to start it |
| `no-recent-activity` | review | Two whole weekdays have passed since the last sign of an unpaused run |
| `observations-unreadable` | review | A stored observation cannot be read |
| `no-observations`, `no-research`, `tolerance-not-stated`, `tolerance-unmeasured`, `capital-differs`, `restarted` | information | Stated for the reader |

### What is measured

- Counts and traded amounts are added across activations. A rate divides by the weekdays on which an activation was open, so days the host was down do not lower it.
- A fall is measured between day closes. A day is closed, and priced, when the first market event of a later date arrives.
- After a restart the engine continues the run's own book when it can prove what the run held (see [Valuing a restarted run](#valuing-a-restarted-run)), and the fall and return go on being measured. Otherwise it values the run without the positions it already held. The fall is then read only while every earlier activation ended in order with no open position or order, and none is missing: the run record names its last activation, each observation names the one before it, and a named activation with no observation is a gap; losses on both sides of such a restart add up. Otherwise it is unavailable, not zero; a fall already measured before the restart can still show that a limit was passed.
- A run measured from its whole financial account has no fall or return of its own, and its tolerance is unmeasured.
- The tolerance is compared as the amount stated. The draft's currency is shown; the run book's currency is not verified, and the tolerance is not scaled when the run started with other capital than planned.

### How a review answers a finding

A finding read from the observations carries the time it arose: the observation that first showed it without a break until now. The [review queue](#finding-the-runs-that-need-a-reviewer) lists a running run while such a finding arose after the latest review, so recording a review answers it, the same finding a day later is not raised again, and a new or returning one is. `not-loaded`, `no-recent-activity` and `observations-unreadable` carry no time and stay listed until they are put right. A run whose monitoring cannot be read at all is listed as `monitoring-unreadable`; the other runs are listed as usual. An adverse review followed by new research is information only, unless the run has shown something new since. Recording a review of an open run still cannot support a live promotion, because the run has no retained result.

Worked fixture (`LiveStrategyRunSessionObservationTests.FromAnApprovedDraft_ARunningRunPastItsTolerance_ReachesTheReviewer_WhileItStillRuns`): a draft planning 100,000 with a tolerance of 8,500 is cited by the approval of a backtest whose largest fall was 0.08. The paper run buys 1,000 at 100; the first day closes at 90, a fall of 10,000 or 0.10. The reading reports the tolerance passed and the fall above research, the queue lists the run as `running-attention`, urgency `act`, and the strategy keeps running. A `continue-observing` review turns the item to `observing`. The host stops with the position open and starts again; the tolerance still reads as passed from the first activation and the return is withheld.

### Choosing what a passed loss tolerance does

The draft states it, and the approval that cites the draft approves it with the rest of the wording. A draft that chose nothing, including every draft written before the choice existed, warns.

| `lossToleranceAction` | When the run passes the tolerance |
|---|---|
| `warn` (default) | The finding `loss-tolerance-exceeded` and the review queue item. The run goes on |
| `pause` | The same, and the trading host pauses the run |

- `StrategyLossTolerancePauseWorker` (`src/Meridian.Strategies/Live/StrategyLossTolerancePauseWorker.cs`) reads a run each time it retains an observation, by the monitoring reading above, and pauses it through the lifecycle command an operator's pause uses. The run record names the actor `loss-tolerance-pause` and the reason: the fall, the tolerance, the draft and its revision.
- A pause stops evaluation and new orders. It cancels no open order, closes no position and does not end the run; an order that was already working can still fill. Nothing resumes the run except a person.
- Whoever resumes the run accepts the fall it was paused for. Only a larger measured one pauses it again; the accepted fall survives a host restart. A pause an operator made counts for nothing here: a run past its tolerance that was only paused by hand is paused once more after it is resumed. Prices are not read during a pause, so a loss that grew meanwhile counts as larger at the first close after the resume.
- An observation that cannot be written is tried again while the session runs, and at once when it ends. A pause waits for it, and only the host's log says so. A reading or pause that fails, or a run whose controls are held for more than 10 seconds, is tried again after 15 seconds, then at doubling intervals up to 10 minutes; another run waits at most 15 seconds for it. A pause that took effect and could not be recorded is recorded on the next attempt. A pause the strategy itself refused is retained as failed and tried again on the same timing, until the run is paused or has ended. Until it succeeds the finding says that the run is not paused.
- The choice cannot be changed for a run that is already approved. An operator can pause or stop any run at any time.
- The pause needs a measured fall. A run measured from its whole financial account, which includes every paper run bound to a fund account, and a run restarted with holdings whose book could not be continued are not paused for a new fall, and `pause-cannot-act` says so with the reason.
- A host that crashes between requesting a pause and recording it leaves a run that cannot be activated again and ends as failed, as with an operator's pause.
- The tolerance is a fixed amount of money, not a share of capital. A run whose account is larger or smaller than the draft's planned capital passes it after a much smaller or larger percentage fall.
- A run recovered after it ended is a new run. Its fall is measured from its own start, so it has the full tolerance again whatever the earlier run lost.
- It is not an intraday stop. A day closes at the first market event of a later date, so a fall is acted on then, and the strategy can place orders in the moments between that event and the pause.

Worked fixture (`StrategyLossTolerancePauseTests`): capital 100,000, tolerance 8,500, 1,000 bought at 100. A close at 91.5 is a fall of exactly 8,500 and pauses nothing. A close at 90 is 10,000: with `pause` the run is paused with its position open and no order cancelled; with `warn` or no choice it keeps running. Resumed, it runs on at 90 and is paused again at 85 for 15,000. Resumed again and restarted, it is not paused for the same 15,000.

| Consumer | What it shows |
|---|---|
| Browser, Strategy → run library → a paper or live run's detail: **What the run has done so far** | Activity, findings, the tolerance, the measures of an open run, and the latest observations. A reading that fails says it does not mean the run is healthy |
| Browser, Trading → promotion gate: **Deployment draft** | The open drafts of the evaluated run, to cite one. Without a citation no tolerance applies to the promoted run |
| Review queue, operator inbox and run review packet | The two `running-` states |
| MCP | `get_strategy_run_monitoring`, GET-only |

### Valuing a restarted run

Reviewed source baseline `39e1327d`. Evidence is synthetic: the engine, lifecycle, stores and pause worker are the real ones; prices and order answers are scripted.

A host restart used to give a run a new book that held nothing. Its later equity left its open positions out, its fall could no longer be measured, a pause its draft asked for could no longer happen, and its final result began at the last restart with the shared portfolio's value as capital. A paused run was usually left in this state, because it still held what it was paused with.

`LiveRunContinuation` (`src/Meridian.Strategies/Live/LiveRunContinuation.cs`) now rebuilds the book from the run's journal. It is used only when all of these hold:

| Condition | Why |
|---|---|
| The journal starts with the run's opening capital, and every fill has its value figures, a whole quantity and an order the run was tracking | The book is a replay of these fills |
| Every earlier activation has observations, ended in order, left no order working or awaiting approval, and stopped tracking no order whose fills it did not know (a fill reported without a price, a send that failed) | Such an order could have filled without the run being told |
| The last observation retained a price for each holding | Until the feed prices a holding again, its last fill price could show a loss undone |
| Replaying the fills gives the opening capital, number of fills, cash and equity the observations retained | The journal and the monitoring record say the same. Both come from the reports the run received, so this finds a damaged or incomplete record, not a fill that no report brought |

| | Book continued | Not continued |
|---|---|---|
| Fall, loss tolerance and the pause | Measured over the whole run | As before: measured only while each earlier activation ended flat |
| Return per day | Shown | Withheld |
| Final result | Opening capital, all fills and commissions, and the day closes of every activation | Starts at the latest activation |
| What the operator reads | The `restarted` note says the figures cover the whole run | The observation's `runBookGap`, repeated in the finding, says why |

Only the figures change. The strategy still sees the shared portfolio after a restart, and order routing, pre-trade risk, run budgets and promotion rules read nothing from this book. A promotion of an ended paper run now evaluates the whole run's result instead of the part after its last restart.

Worked fixture (`StrategyLossTolerancePauseTests.HostRestartWithAnOpenPosition_…`): capital 100,000, tolerance 8,500, 1,000 bought at 100. The host stops at 93, a fall of 7,000, and starts again. The holding is valued at 93, not at its fill price. A close at 90 is a fall of 10,000 over the whole run and 3,000 since the restart, and the run is paused. After another restart the fall still reads 10,000, and the ended run retains a net result of -10,000 on 100,000.

Limits:

- An activation whose last observation has no holding prices, which is every one from before this change, is continued only when it ended flat.
- A host that crashed, or stopped with an order open, is not continued, then or at any later restart.
- A split or other corporate action is not applied to the run's book, during an activation or between two.
- The day closes from before the restart keep their equity only, so the result's snapshots start at the latest activation. Its drawdown and ratios use every close. The equity curve and its per-day falls start at that activation too, and the monthly attribution is unavailable for months that begin before it.
- The equity at a stop within a day counts towards the fall until that day closes after the restart. A run can be paused on it.
- A run measured from its whole financial account still has no book of its own.

### Limits

- Observations are monitoring evidence, not ledger records. They are not reconciled, and no order check, promotion or risk control reads them. The pause a draft can ask for acts on them, and the engine checks a restarted run's rebuilt book against them.
- Observations are written in the background, so storage never delays the strategy. A failed write is logged and tried again. When the session ends, waiting writes are tried at once and for up to five seconds; the log then names each one not confirmed as saved, and it is lost. The gap is not otherwise marked.
- A run is read at day closes. A fall during a day is seen only if it lasts to the close.
- A run that was already active when this change is installed has observations from its next activation only.
- Weekdays are not trading days: a rate over a week with a holiday reads low, and two holidays in a row would report silence. Paused days count as weekdays.
- Fills made after the last observation of an activation that did not end in order are missing from the counts.
- Each queue read loads the drafts and promotion decisions once per open run.
- The desktop shows the items through the shared operator inbox and has no monitoring page. It runs no engine, so its own reading cannot say whether a run is loaded.

### Why profit is not checked against an expected range

A range for profit drawn from the backtest, with a pause when the run leaves it, was tested on simulated returns before any of it was built. It was not built, because it stops healthy runs and misses most failing ones.

The test drew 250 pairs of a backtest and a later run per row, from daily returns with heavy tails and changing volatility (1% a day, annual Sharpe ratio 1.5). The range came from 1,000 block resamples of the backtest, at a 5% level. A run was flagged if its cumulative return fell below the range on any day from the fifth. The figures below are the lowest and highest over backtests of 252 and 756 days and runs of 60 and 120 days; with 250 pairs each can be off by several points.

| What the run really did | Range set for each day alone | Range set for the whole path | Whole path, backtest uncertainty included |
|---|---|---|---|
| Behaved like the backtest (false alarm) | 20–32% | 5–11% | 5–9% |
| Had no edge left | 38–51% | 15–23% | 12–18% |
| Lost at the rate the backtest gained | 63–82% | 30–44% | 26–38% |
| Lost a further 0.10% a day | 41–53% | 12–22% | 9–18% |
| Swung twice as much | 44–56% | 26–36% | 24–34% |

A fan chart shows the first kind of range, so a healthy run would often appear to have failed. The simulated backtests were also free of selection: a backtest chosen as the best of many overstates its result, which raises false alarms further. The limits that do act on losses are stated amounts: the run budget's loss limit, which refuses new risk, and the approved loss tolerance, which is reported here and pauses the run when its draft asks for that.

## Investigating an earlier monitoring reading

Reviewed on 2026-12-27 at `30904479c4317c35eea3e1e985991112f5aa06ad`. This section updates the
earlier assessment for monitoring. See [the lifecycle investigation](strategy-monitoring-investigation.md)
for transition evidence, alternatives and follow-up work.

Open a paper or live run in Strategy. Under **What the run has done so far**, select **Compare
with an earlier reading**. Choose when a dated finding began or a retained observation. The
browser asks the scoped monitoring endpoint for that precise instant. Compare orders awaiting
approval, working orders, positions, fill counts, commission coverage, loss tolerance and research
version. Expand **Compare with research at this time** for the service's measures when available.
An ended run's final result still belongs to its separate comparison. Use **Latest reading only**
to close the comparison. **Read again** discards the selection and refreshes the latest reading.

The two columns distinguish the observation capture time from the market date and the read cutoff.
The latest column uses the first observation in the service's newest-first list. An observation
can predate the read by days. Counts belong to its activation. The service's run-level measures
can span activations. The service lists up to 30 observations but uses the entire eligible set.
A dated finding can reach further back. Operational findings without a start time offer no date
to inspect. For a tied time the browser withholds the individual row unless the operator selected
its ID. The run-level reading includes all records at the cutoff, including ties.

This is a reconstruction over the observations readable today with `ObservedAt <= asOf`. A late
append can change a later reconstruction. The service resolves research and approved terms at
read time. Unreadable lines cannot be assigned a date. The run may have ended by the cutoff,
otherwise its earlier runtime activity is unknown. The absence of a finding establishes neither
resolution nor a return to normal. Monitoring does not establish broker finality or posted results.

Two additional fills, one with a reported commission, separate a reading with one reported fee
on two fills from a later reading with two reported fees on four fills. This subtraction requires
one activation, increasing sequence and capture time, consistent cumulative counts and no reported
unreadable records. No financial amounts are subtracted. An explicitly reported zero counts.
Incomplete coverage withholds the total. A restart can leave earlier obligations open. Check the
order book and financial records before acting.

The UI only issues GETs. The service requires the tenant and company, run visibility and either
ViewStrategies or ManageStrategies. Failed, partial, conflicting or mismatched history is kept
out of the comparison. Retry the historical read or refresh the run. Switching runs cancels
pending work. No history is written, no review is recorded and no loss policy changes.

## Remaining priorities

1. **Decision for the owner: require a retained review for live promotion.** Today a free-text `PAPER_VALIDATION_REVIEWED` value is still accepted. Making `paper-review/{id}` mandatory, separating reviewer from approver, and setting a maximum review age are policy choices that change who can promote.
2. **Next: act on the pause/stop preview's lists.** A run-scoped cancel with per-order outcomes, and a run-scoped withdrawal of held orders. Both change orders and need an authority for a run-scoped cancel.
3. **Next: decision price on order intents**, so implementation shortfall can include the delay between decision and dispatch without changing the journal and approval hashes.
4. **Done: review reminders.** See [Finding the runs that need a reviewer](#finding-the-runs-that-need-a-reviewer). Still open: a schedule that reads the queue, and a policy for how long an ended run may wait.
5. **Next: builder definitions in the shared artifact identity**, so the revision assessment and the promotion checklist can read builder research and its thesis.
6. **Later: bounds from research.** Derive the comparison's ranges from the backtest's own period-to-period variation. This needs a retained per-period series first.
7. **Done as a record: deployment draft.** See [Drafting a deployment](#drafting-a-deployment). The browser promotion gate cites a draft, and its loss tolerance is read against the running strategy. Still open: a draft the engine reads (capital, feed and schedule applied to the target run rather than recorded).
8. **Later: WPF.** The review, the preview, the research comparison, the revision assessment, the portfolio study and the deployment draft have no desktop page. The review queue reaches the desktop only as operator inbox items. The reviews and the queue have MCP read tools.
9. **Next: carry a plan line into the governed order ticket.** A funded line should open the existing order preview with its sleeve, target and plan inputs attached, and order admission should re-read cash and holdings rather than trust the plan. Sleeve targets should come from the strategy's own retained targets where it has them.
10. **Next: bind the shared-cash reading to a reservation.** The portfolio study describes retained runs. `SleeveCapitalReservationPlanner` already grants or refuses reservations against settled cash, and the sleeve rebalance plan proposes trades without one. A deployment draft that names a sleeve budget per strategy and is checked by order admission would turn the reading into a control; it needs settlement, currency and concurrency rules first.
11. **Later: one annualisation convention.** `BacktestMetricsEngine` annualises Sharpe and Sortino with √365 over the days it has snapshots for, `LiveRunMetricsTracker` with √252, and the Strategy Builder with 261 weekdays, so a backtest Sharpe and a paper Sharpe of the same strategy are not on one scale. Promotion thresholds read the backtest figure, so changing it is a policy decision, not a refactor.
12. **Next: close the loop from an adverse review.** The queue reports that a backtest or a run was started after the review; it cannot say the revision answers it. A review that names the run it supersedes, and a revision assessment opened from the queue item, would let a reviewer close an adverse item deliberately.
13. **Done: read a run while it runs.** See [Monitoring a run while it runs](#monitoring-a-run-while-it-runs). Still open: a schedule that reads the queue and sends a notification. Whether a passed loss tolerance pauses a run is chosen per deployment (see [Choosing what a passed loss tolerance does](#choosing-what-a-passed-loss-tolerance-does)). Still open there: changing the choice for a run already approved, and measuring a run bound to a fund account.
14. **Done: value a resumed run with what it already holds.** See [Valuing a restarted run](#valuing-a-restarted-run). Still open: continuing after a crash or with an order left open, which needs the broker's own fill record for the time the host was down.

## Remaining priorities before the run review (superseded)

The list below is kept as written for the revision-assessment change. The sleeve rebalance item added since is carried into the list above as item 9, and the portfolio study's items 7 and 8 as items 10 and 11.

1. **Next: act on the preview's lists.** A run-scoped cancel with per-order outcomes, and a run-scoped withdrawal of held orders for a pause or for entries from before a restart. Both change orders, so they need an authority for a run-scoped cancel (the order manager ignores the authority on a single cancel today) and a retained outcome per order.
2. **Next: decision price on order intents**, so implementation shortfall can include the delay between a strategy's decision and dispatch. The order request is hashed into the journal event identifier and the approval fingerprint, so the field has to be added without changing those hashes.
3. **Next: builder definitions in the shared artifact identity**, so the revision assessment and the promotion checklist can read builder research. Today the builder's readiness review and the governed lane's promotion evidence are separate.
4. **Later: bounds from research.** Derive the paper comparison's ranges from the backtest's own period-to-period variation. Research runs retain totals only, so this needs a retained per-period series first.
5. **Later: trial ledger.** Count every study run on a builder definition. The study routes take a posted definition with no identifier and are declared non-mutating, so this changes their contract.
6. **Later: WPF.** The preview, the research comparison, the revision assessment, the builder evidence panel, the portfolio study and the thesis panel have no desktop consumer.
7. **Next: bind the shared-cash reading to a reservation.** The portfolio study describes retained runs. `SleeveCapitalReservationPlanner` already grants or refuses reservations against settled cash, and the sleeve rebalance plan above proposes trades without one. A deployment draft that names a sleeve budget per strategy and is checked by order admission would turn the reading into a control; it needs settlement, currency and concurrency rules first.
8. **Later: one annualisation convention.** `BacktestMetricsEngine` annualises Sharpe and Sortino with √365 over the days it has snapshots for, `LiveRunMetricsTracker` with √252, and the Strategy Builder with 261 weekdays. A backtest Sharpe and a paper Sharpe of the same strategy are therefore not on one scale. Promotion thresholds read the backtest figure, so changing it is a policy decision, not a refactor.
9. **Next: one thesis record.** Join the Strategy Builder's per-definition thesis with the run-library thesis once builder definitions carry the shared artifact identity (item 3). Until then a builder definition's thesis is not a candidate link.
10. **Next: thesis in the revision assessment and review packet.** List the thesis a version is a candidate of beside its other evidence, and raise a review item when a concluded thesis is superseded by a deployed result. Browser revise and withdraw forms belong with this.
11. **Later: relative and cost-aware criteria.** Benchmark-relative return, net-of-cost break-even and capacity need a retained benchmark series and a per-period result series first.

## Remaining priorities after the pause/stop preview and research comparison (superseded)

The list below is kept as written for that change. Item 1 is addressed by [What a revised version must earn again](#what-a-revised-version-must-earn-again); the read half of item 2 by the held-order reading above.

1. **Next: revision assessment.** `StrategyVersionDiffService` lists what changed between two versions and whether an approval can be reused. It does not yet list which retained evidence and approvals belong to the earlier version (walk-forward evidence, paper review, live authorization) and therefore have to be produced again.
2. **Next: intervention follow-through.** The preview names the orders a stop leaves open, and cannot list the run's orders waiting for risk approval because the order manager exposes them only through the escalation queue. A run-scoped read of that queue would close the gap. A run-scoped cancel, with per-order outcomes, would let the operator act on that list from the same place; today cancellation is per order or the whole book.
3. **Next: decision price on order intents**, so implementation shortfall can be measured for a paper or live fill.
4. **Later: bounds from research.** Derive the comparison's ranges from the backtest's own period-to-period variation instead of fixed multiples.
5. **Later: WPF.** Neither the preview nor the comparison has a desktop consumer.

## Order evidence across activations

[Run accounting evidence](../operators/strategy-run-evidence.md#investigate-accounting-evidence)
retains the distinction between an observation cut and current journal references.
It never uses an activation counter as the population of obligations. The normal
posting queue reader can initialize storage. The investigation instead inspects an
already initialized v2 store and the publisher’s existing snapshot without acquiring
the file creation lock. It compares two observations of the handoff around a bounded
read of authorized journals, atomic batch fingerprints and retained accounting
intents. It never invokes the recovery or write-authorized receipt readers.

The attempt requires a unique client order and canonical fill across retained account
history, typed admission, local paper gateway, synthetic event, matching economics
and exact tenant, book, period, account and security. After compaction,
a positive origin receipt can support a statement link even if commission totals
lack a retained event. Historical booking and corrected families remain open.

The operator may supply one statement run ID. The read checks a completed checkpoint,
mapping, policy, original bytes, external account and institution, exact period,
attempt report hash, broker activity and native cash-line membership. It uses
keyed file reads with an 8 MiB import, 16 MiB match artifact, 256 KiB checkpoint,
10,000 normalized rows and 20,000 comparisons as upper bounds. Missing or oversized
evidence leaves coverage incomplete. This path neither discovers imports nor
aggregates across revisions. Per-fee allocation, multi-leg groups, live provider
lineage, case updates and end-to-end performance remain unverified.
Do not use this view to authorize retirement or resumption.
