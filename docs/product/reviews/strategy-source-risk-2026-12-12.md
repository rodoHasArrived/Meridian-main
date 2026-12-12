# Where provider choice changes an investment decision

**Review date** 2026-12-12 • **Scope** Strategy, trading and financial operations • **Baseline** `8bd80e521734f56b0c79232e10f1cebbbe7aae2b`

| Decision | Primary user | What changes |
| --- | --- | --- |
| Investigate before accepting a backtest | Researcher, portfolio manager | A matching exit value can hide a severe loss on the way there. Show dates, values, drawdowns and simulated fill differences together. |
| Fix misleading observations at their owner | Trader, risk operator | Preview expiry and missing drawdown state deserve a focused follow-up. Current dispatch still has its own checks. |
| Require an explicit methodology | Analyst, accountant | Pair training and test cohorts, preserve gross account positions, and settle the carry loss convention before relying on those measures. |

This is decision support for the [roadmap](../../roadmap/README.md). The W13-STRAT-001 and W13-OMS-001 rows are in progress. W9-SAFETY-007 covers order safeguards. Issues #2732, #2653, #2726, #2745, #2659, #2728 and #2645 concern orchestration, order truth, Designer activation, legacy promotion, script isolation, reconciliation and returns. An issue alone does not establish today's behavior.

## Current state and evidence boundaries

The December 3 brainstorm and [December 6 review](strategy-oms-governance-review-2026-12-06.md) predate the current source study, saved theses, revision reviews and portfolio tools. Recommending those from scratch would duplicate work. Merges #4083, #4094, #4132 and #4149 cover discovery source stability, bar participation, crypto fees and child-fill pricing. Drafts #4155 and #4106 also edit Builder evidence for instrument terms and economic data. #4135 focuses on journal execution quality, #4136 on retained position changes, #4162 on reconstruction cost. Coordinate shared files. A simulated fill comparison has no authority over those workflows.

The deployable platform uses .NET 10, C# and F#, a React/TypeScript workstation and a Windows WPF client. ADR-017 keeps local module ownership. ADR-021 separates verified outcomes from intent. Historical ADR-015 records the paper-first rationale. PostgreSQL, file journals and local research files serve different purposes. The evidence here comes from code, relevant tests and scoped synthetic validation. Named tests outside the batch are source evidence unless explicitly reported as run.

### Decision handoffs

Relative code anchors below live under `src/Meridian.*`. Each row identifies where to resume an investigation. No shared identifier proves the entire chain across all authoring routes.

| User goal | Input → owner → retained or observed output | Break, manual step and consequence |
| --- | --- | --- |
| 1. State a hypothesis | Rationale, expected edge and falsifier → Backtesting/StrategyBuilder/StrategyBuilderEvidenceService → thesis revisions | A human binds the economic rationale to the test. No universal trial registry across scripts. |
| 2. Pick history | Storage catalog, working set → Backtesting/Engine/BacktestEngine → verified dataset identity when sealed, coverage and source mix | Corrected loose bars may change a rerun. Inspect provider basis, sessions, actions and gaps. |
| 3. Save rules | Builder expressions → StrategyDefinitionStore revision. Designer and code → Strategies/Artifacts/StrategyArtifact | Script output alone cannot substitute for an artifact or approved Designer subset. |
| 4. Test | Window, cash, costs and rules → StrategyBuilderBacktestService → simulated equity, trades, warnings and baseline | Review fill timing, participation, trading days and unsupported share changes. The instrument universe can still introduce selection bias. |
| 5. Challenge | Ranges and folds → StrategyBuilderResearchService, SelectionBiasStatistics → sweep, split-period evidence and trial assumptions | Manually declared prior trials, incomplete objectives and changing windows limit inference. |
| 6. Allocate | Sleeve cash and requested capital → SleeveCapitalReservationPlanner → what fits. Separate combination study aggregates simulated sleeves | Competing orders still depend on account-specific admission. A preview cannot settle a sale or reserve broker cash. |
| 7. Promote | Retained run and decision → PromotionService and StrategyLiveAuthorizationService → scoped grant with expiry | Revision, pause, account and revocation checks remain independent. A Builder review cannot substitute. |
| 8. Explain the signal | Evaluated transition → DesignerDecisionRecorder → rule, gate, size and order links | An indeterminate evaluation or trimmed history can leave gaps. Inspect coverage before inferring inaction. |
| 9. Admit | Intent → OrderPreviewService for guidance, OrderManagementSystem and OrderAdmissionPolicy for dispatch → risk and reservation outcome | Reprice or reject stale input. Never route solely from a preview. |
| 10. Reconcile execution | Broker reports → execution and recovery journals, BrokerageExecutionReconciliationService → fills and outstanding exposure | Re-query unknown outcomes. A cancellation request cannot reverse prior fills. |
| 11. Account | Fill handoff → AutomatedTradeFillAccountingService → lots, posted costs and ledger effects where supported | Missing receipts require controlled recovery against the same intent. Inspect books before recognizing results. |
| 12. Explain results | Account snapshots and cash flows → StrategyRunReadService, BacktestMetricsEngine → attribution and residual | Aggregate netting can hide gross books. Unknown shared costs require policy. Inspect account details and separate settlements from income. |
| 13. Intervene | Revision, pause or stop → StrategyLifecycleManager and StrategyInterventionPreviewService → lifecycle and observed exposure | Resolve orders and positions separately. Revalidate changed definitions before another authorization. |

### Scenario challenges

| Scenario | Expected boundary, implementation evidence and unresolved question |
| --- | --- |
| Providers disagree on a dip | StrategyBuilderProviderSensitivityTests exercises restricted CSV replays and opposite trades. Inspect one-sided dates and fills before concluding any close caused the trade. |
| Providers end level but risk differs | Compare previously inspected entry rule and day, exit day and reason, then terminal P&L within 0.01. A temporary 625-share mark difference of 19 changes equity by 11,875. This batch makes the hidden loss visible. |
| Corrections after research | BacktestEngine verifies sealed sets. StrategyBuilderEvidenceService.OutcomeFingerprint tests outcomes including only listed fills. A fresh run cannot recover overwritten unsealed data. |
| Attractive but unstable variant | StrategyBuilderSelectionEvidenceTests exercises prior trials and neighboring values. In WalkForwardAsync, 100 and 10 training scores with only the latter test available at 10 can imply 55 versus 10. Compare the same cohort first. |
| Costs eliminate the edge | CostSensitivityAsync computes levels. A failed middle run can disappear before interpolation. Seek measured surrounding levels and flag later reversals. |
| Revision after approval | DesignerDocumentLiveSourceTests and StrategyArtifactAndLiveAuthorizationTests exercise changed documents and expired or revoked grants. Inspect the actual artifact and account, never promote from research. |
| Two sleeves seek 60,000 each from 100,000 | SleeveCapitalReservationPlannerTests admits just one in the study. Real buying power, financing and other working orders require fresh account evidence. |
| A quote ages while checks run | PreviewAsync captures time before awaits. Compare result age with OrderAdmissionPolicy dispatch and ExecutionWorkflowTests.QuoteExpiringDuringAdmission_PreventsDispatchAndRollsBackCapacity. Preview drift alone does not show unauthorized routing. |
| Broker drops after four of ten shares | BrokerageOrderRecoveryTests retains six outstanding, blocks duplicate submission and applies a late cumulative ten once. At 150 each, 100,000 falls to 98,500. Broker fixtures cannot certify a live adapter. |
| Fills arrive around cancellation or restart | BrokerageExecutionReconciliationServiceTests covers missed fills and ambiguous terminal evidence. Preserve exposure pending scoped reconciliation. A pause leaves orders and positions for review. |
| Fill succeeds but posting fails | OrderManagementSystemDurableHandoffOrderingTests separates delivery from acceptance. AutomatedTradeFillAccountingServiceTests uses basis 400 for four sold at 110, yielding 40 despite OMS profit 999. Inspect receipt before retry. |
| Financing or dividend changes performance | PaperTradingPortfolio.Financing preserves principal and charges expense once. CanonicalBacktestActionsTests preserves entitlement through sale. Cash collection may settle a receivable. Never assign a shared charge twice. |

## Discovery and critical selection

S means a local change with low upkeep. M means coordinated consumers and regression fixtures with ongoing contract upkeep. L means a policy or migration with recurring operational testing. These are engineering estimates. Each row gives the smallest useful test and a reason to stop. Stars mark experiments.

| Ticket and type | Beneficiary, owner and evidence | Change to the decision and acceptance test | Effort and limit |
| --- | --- | --- | --- |
| R1 Reveal interim losses • capability | Researcher, Builder Compare | Replace a terminal comparison alone with shared-date equity gaps, drawdown and fill evidence. Find the 11,875 case above after reload. | M. Reject imputed marks. |
| R2 Pair walk-forward objectives • correction | Quant, WalkForwardAsync | Replace independent means with paired counts and means. Show 10 vs 10 for one of two. | S. Do not pool different objectives. |
| R3 Remove the best test window • experiment ★ | PM, retained walk-forward results | Show +30 becoming −90 after removing +120. Flag a single window as insufficient. | S. No profitability claim or stitched return. |
| R4 Bracket cost reversals • correction | Quant, CostSensitivityAsync | Show observed signs and missing levels instead of a precise crossing across a failure. | S. No extrapolation. |
| R5 Expose authoring incompatibility • workflow | Researcher, DesignerDocumentLiveSource | Preview the rejected expression or fractional order before running a simulation. Reuse actual grammar tests. | M. Reject duplicate authorization logic. |
| O1 Recheck preview freshness • correction | Trader, OrderPreviewService | Age the quote at completion. At 30 seconds the preview expires. Test a quote arriving mid-check too. | S. No reservations or implicit refresh. |
| O2 Explain rounded commitments • workflow | PM, AdvancedCarryDecisionEngine | Compare two 50 targets with two indivisible shares at 60. Show 20 funding gap before fees. | M. No automatic sales or borrowing. |
| O3 Surface residual exposure after pause • workflow | Operator, StrategyInterventionPreviewService | Distinguish zero open orders from pending recovery or accounting. Verify redacted versus measured counts. | M. Needs scoped joins. |
| O4 Compare decision and dispatch benchmarks • foundation | Trader, ExecutionJournal | Show a missing decision price separately from an available dispatch price. Verify partial quantities. | M. Coordinate #4135. Never reconstruct historical intent from a later quote. |
| O5 Rehearse lost acknowledgments • experiment ★ | Operator, BrokerageOrderRecoveryTests | Use controlled permutations of fill, cancel and disconnect. Replay must end at the same cumulative quantity or explicitly unresolved. | M. No production connection. |
| G1 Expose unavailable drawdown • correction | Risk, RiskRuleRuntimeService | Align BuildDrawdownStatus with guardrail when portfolio state is absent. Test measured flat versus unknown. | S. Reject bypasses of enforcement. |
| G2 Mark incomplete traces • foundation | Reviewer, DesignerDecisionRecorder | Disclose the 1,000 records trimmed at capacity and indeterminate evaluations. Verify 10,001 events and legacy unknowns. | M. Avoid another event store. |
| G3 Align carry return intervals • correction | PM, CarryTradeBacktestStrategy | Retain both endpoints before pairing returns. Reject mismatched multi-day spans. | M. Old queues lack dates. |
| G4 Resolve tail-loss convention • correction | Risk, BuildHistoricalTailRisk | Use declared lower-tail loss and fractional mass. One −10% day in 20 at 95% fills the tail. Test all gains under chosen convention. | M. Needs signed versus floored loss decision. |
| G5 Measure grant lookup cost • experiment ★ | Developer, FindPromotionAsync | Compare scoped reads with LoadAllAsync under revocation and concurrent appends. | M. Reject if no measurable benefit or stale grant. |

Other candidates screened out or combined bring the discovery set to 23. Combine source-specific fill matching, interim drawdown inspection and revision-bound review with R1. Defer account-level month attribution until opposing lots and dividend recognition are proven. Defer allocating shared financing until policy exists. Test risk-free series parity in generic stitched Sharpe separately. Reject a new portfolio engine while existing reservation and combination seams suffice. Reject an automatic data-dispute trading halt without a governed materiality policy.

### Comparisons and implementation order

1. **R1 now**. Highest differentiation and bounded delivery across data, research, execution diagnostics and review. A terminal warning alone would miss size, timing and simulated trading differences. Two existing consumers can share the same measurements. No new broker integration.
2. **O1 and G1 next, urgent operator clarity**. Prefer the authoritative freshness rule and explicit unavailable state over separate client clocks. Test delayed checks and absent state with zero new side effects. Requires risk and execution review.
3. **R2 and R3 next**. Incomplete samples can reverse conclusions. Preserve the raw study, compare only measured pairs and display dependency on the best window. Have quant review judge comparability of spans.
4. **G3 then G4**. Potentially material portfolio risk. Date the observations before changing tail mathematics. Existing shallow tests alone cannot choose a sign convention. Require model-owner review.
5. **O2 then O3**. Separate proposed commitments from outstanding exposure and from actual holdings. Prefer bounded previews to a capital allocator. Account, currency and reservation evidence are prerequisites.
6. **G2 and O5 experiment**. Measure reconstruction success after trace loss or restart before adding more retained state. A durable new event bus would introduce competing truth.

For an individual analyst, the first useful answer is when a choice of source changed the investment experience. For an accountant it is whether fees and cash flows have already been recognized. A trader needs actual fill scope, a reviewer needs the revision and an operator needs unresolved counts. The market-data engineer needs session and basis evidence. A designer can put exceptions first with a bounded drill-down. A maintainer can keep the existing API and file store. This favors scoped projections over another engine or a new top-level workspace.

[QuantConnect documents equity and drawdown charts](https://www.quantconnect.com/docs/v2/cloud-platform/backtesting/results) and [NautilusTrader describes execution and reconciliation responsibilities](https://nautilustrader.io/docs/latest/concepts/execution/). Meridian can combine stored-source sensitivity with saved-revision diagnostics at low operational cost. These are workflow comparisons, with no external code or service dependency.

### Scope for this draft

Reuse each completed provider replay. Compare actual snapshots on common dates, describe printed simulated fill differences only with adequate coverage, and persist bounded findings under the saved revision. Keep the existing trade and terminal-result classification for compatible readers. Surface uncertainty in the advisory review and the browser. Require synthetic engine, serialization, history, negative and rendered interaction checks. Exclude new execution authority, price adjudication, accounting movements and any claim of complete reconstruction from loose data.

## Product and architecture decisions

| Question | Evidence to reuse | Consumer and acceptance boundary |
| --- | --- | --- |
| Would I have held through the drawdown? | Equity snapshots on complete journal dates and engine drawdowns | Compare the first, widest and last shared observations. Keep one-sided dates visible. Decline a price-only explanation. |
| Did implementation change even if the rules fired together? | Simulated fill date, symbol, quantity, price and commission | Inspect first different date and count. Keep unknown comparisons for partial listings. Never infer broker order identity. |
| Which historical result am I looking at? | Revision, economic fingerprint, assumptions, observation window, verified working set if present | Reopen the retained result without reading current prices. Label records made before measurement. |
| How should this scale? | Existing limits of six sources, 40 years and 5,000 listed fills | At most fifteen pairs. Retain three observations per pair. Measure time and allocations on a six-source 40-year dataset before introducing caches. No measured speedup claimed. |

A greenfield one-language system would reduce translation but discard useful Designer and research-only expressiveness. Keep the reviewed executable grammar separate from statistical evidence. A universal order event history would mix intent, broker observation and accounting acceptance. Preserve independent owners and link them with existing IDs. The useful common unit here is a result for two runs with the same requested assumptions. The API and retained report consume it directly. No new persistence service, execution hook or portfolio state is needed.

### Review boundaries

These findings come from separate automated investigations of research and parity, execution and recovery, and portfolio accounting, followed by a cross-cutting review. The main risks outside the chosen slice are unmeasured operator usefulness, survivorship in selected universes, historical availability of effective terms, live broker behavior, mixed-currency attribution, WPF parity and high-volume throughput. Test the product hypothesis by asking a researcher to identify the worst date and distinguish price disagreement from missing coverage using only a retained comparison. Reconsider the presentation if that still requires a spreadsheet.

The Level 2 review should check date matching, the distinction between journal sessions and calendar snapshots, full-run drawdown units, commission signs, data ownership, file compatibility and advisory status. Reviewer attention is particularly important for exact but immaterial differences, which remain visible without a policy threshold. Real activation and merge are outside this change.

### Decisions that change the ranking

| Priority | What would go wrong if left alone | Smaller alternative considered | Adoption test and review cost |
| --- | --- | --- | --- |
| Source choice | An apparently stable trade can breach the researcher's drawdown budget on one history. | A single review flag still sends the user to a spreadsheet for dates and magnitudes. | Compare both histories under the same assumptions. Require a researcher to spot the 12.5% drawdown even though terminal P&L matches. Additive payload, coordinated reader upgrade, no routing dependency. |
| Quote age and loss visibility | A trader may act on a preview that has aged or interpret a missing account view as a healthy limit. | A client countdown cannot observe server waits. Keep the admission policy and change the observation time and reported availability at their owners. | Fake the clock and delay an account lookup. Compare fresh, expired, unavailable and measured zero cases. Require execution and risk review of client compatibility and verify no dispatch or reservation from preview. |
| Matched research windows | Analysts may attribute cohort changes to overfitting. | Suppressing every incomplete result hides real paired evidence. Preserve all rows, report pair counts and annotate unmatched rows. | For the 100 and 10 example, show one matched pair at 10 and one omission. Version the summary method for retained runs. A quant must decide which objectives are comparable. |
| Carry risk | Nonconcurrent return spans can make a hedge look effective. A tail convention can reverse reported loss. | Recomputing from the last N values loses dates. Date the series first and refuse unverifiable comparisons. | Require aligned valuation intervals and currency before the single-loss test. Keep older undated records inspectable. Risk-owner approval and historical comparability are the largest costs. |
| Commitments and residuals | Rounding and a paused strategy can both leave gross exposure that target weights conceal. | Netting proposals together can hide the affected account. Keep separate projections and reconcile by account, instrument, order and status. | Have the operator identify the 20 shortfall and six outstanding shares in separate fixtures. Handle inaccessible accounts as unknown. Portfolio, accounting and access-control review precede wider integration. |
| Trace coverage and recovery | A reviewer may mistake a missing decision for inactivity, or repeat a submission after a restart. | Try a diagnostic coverage marker and a deterministic recovery harness before changing retained history. | Replay duplicate and late reports with interruption points. Require the same fill total or an unresolved state. Stop if this requires new production authority. Retention policy needs explicit review. |

### Where the operator should look

| Depth and state | User question and interaction | Data, limits and decision |
| --- | --- | --- |
| Overview, existing review with new findings | Which saved revision requires investigation? Read the source agreement line. | Retained pairs, superseded evidence and coverage. The text describes up to four pairs. Open the record to inspect the rest. |
| Comparison, delivered | Which source changed the experience? Expand a pair with the keyboard or pointer. | Counts, maximum drawdown, commission effect and dated gaps. Empty, truncated and repeated observations cannot establish agreement. Inspect the original bars. |
| Drill-down, delivered | Can I verify the finding later? Choose Inspect paths on a saved comparison. | Read bounded observations and dataset scope. A legacy record lacks the new detail. A fresh comparison produces new evidence. |
| Forensic, proposed | Which quote and authorization applied when an order left? Select a disputed order and filter its recorded events. | Use scoped journal IDs and a paged timeline. Show missing benchmarks, trimmed events and pending outcomes. Resolve with the broker and accounting receipt before taking action. |

A pricing exception can motivate this research. PR #4168 works at the instrument and data-quality surfaces. This study addresses the investment consequence in the Builder. A direct handoff should wait until symbol history, window, adjustment conventions and actual stored source names can be passed without guessing. Automate arithmetic and retrieval, assist interpretation and reserve judgments about eligibility, intervention and activation for explicitly authorized users.
