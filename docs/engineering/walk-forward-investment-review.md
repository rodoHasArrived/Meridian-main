# Which investment decisions can a researcher reconstruct?

Discovery on `375c59341a`, refreshed through `5ea4b34821` (contributor tooling),
2026-12-14. This supplements the [earlier lifecycle map](strategy-lifecycle-assessment.md)
and the [operator procedure](strategy-builder-research-evidence.md#reading-walk-forward-evidence).
The proposals are hypotheses, separate from [roadmap commitments](../roadmap/data/roadmap-items.yml).
Names of tests outside the reported validation describe specifications inspected.

## From a hypothesis to a decision

| User task | Input → output and owner | Manual check or failure boundary |
|---|---|---|
| State a thesis | Rationale, edge and falsification criterion → dated Builder thesis in `StrategyBuilderEvidenceStore` | Decide what would refute it and choose an economic benchmark. |
| Choose observations | Discovery population and `FileResearchWorkingSetStore` manifest → verified partitions for `BacktestEngine` | Check revisions, missing sessions and restricted provider runs. A seal cannot prove agreement or point-in-time membership. |
| Define behavior | `StrategyDefinitionStore` → revision and economic fingerprint. Designer artifacts and programmatic records use `StrategyArtifact` and `StrategyRunResearchRecorder` | Names, scripts and diagrams alone cannot establish equal timing, units or authority. |
| Simulate | `ComposedStrategy` and `StrategyBuilderBacktestService` → simulated journal, fills, rules-off attribution and warnings | Check fees, timing, liquidity caps and corporate actions. Record explicitly. |
| Challenge the result | `StrategyBuilderResearchService` → sweep neighborhood, selection evidence, costs, source pairs and holdouts | Disclose earlier trials. Previously researchers had to reconstruct selected windows outside the saved study. |
| Allocate | `SleeveCapitalReservationPlanner` → proposed grants against settled cash. `AggregatePortfolioExposureProvider` projects holdings and working orders | Confirm account scope and priority. Two signals cannot jointly lock cash. |
| Assess eligibility | Builder review → findings. Separately `PromotionService` evaluates and records decisions | Confirm approved revision, actor, age and provenance. No Builder-to-live transition. |
| Generate intent | Run or explicit request → scoped intent in `OrderManagementSystem.OrderIntents.cs` | The narrow paper profile accepts whole-share market Day equities. Reconcile a claimed intent lacking its receipt. |
| Size and route | `OrderPreviewService`, `OrderAdmissionPolicy`, `CompositeRiskValidator`, strategy authorization → decision and dispatch record | Recheck quote, limits and capabilities. A dispatch marker can precede refusal. |
| Investigate fills | Broker reports → OMS recovery state → `OrderFillProcessor` and execution journal | Preserve partial fills. Unknown acceptance requires reconciliation. |
| Reconcile | `PaperTradingPortfolio` owns simulated cash and lots. Broker statements and scoped postings are separate evidence | Inspect handoff failures, settlement and journal balance. A paper trial balance cannot prove broker settlement. |
| Attribute | `ExecutionJournal.ExecutionQuality.cs`, run attribution and `StrategyRunParityService` → shortfall and qualified comparisons | Align currency, costs and coverage. Do not charge analytical price shortfall again. |
| Revise or stop | `StrategyInterventionPreviewService` and lifecycle decisions → residuals and status | Cancellation, liquidation and revocation remain separate actions. |

No universal signal-to-ledger trace was established. Use the original definition revision,
run, account, attempt, execution and posting identities. A missing link is an investigation
point. Do not fill it using today's policy or a strategy name.

## Scenario challenges

| Trigger | Finding and evidence | Intervention |
|---|---|---|
| A provider alone prints a dip | `StrategyBuilderProviderSensitivityTests` and `StrategyBuilderSourceEvidenceTests` exercise opposite results on isolated bars. | Check one-sided coverage and OHLCV. A close dispute cannot establish causality. |
| A vendor revises history | `StrategyBuilderEvidenceService.ReproduceAsync` compares daily equity, headline and listed fills. A divergence can make evidence stale. | A matching prefix cannot settle tail changes after fill 5,000. Preserve input partitions. |
| Costs erase the gain | `CostSensitivityAsync` tests a slippage ladder. The review compares breakeven to assumed costs. | Rerun near interpolated crossings. Check volume limits. |
| Two holdouts earn 1,250 and lose 625 | `StrategyBuilderWalkForwardEvidenceTests` buys 625 at 100 and exits at 102 or 99. The prior training week is excluded. | The sum is positive, the remainder negative. Investigate dependence without reselecting with hindsight. |
| A valid net result lacks its baseline | `StrategyBuilderEvidenceReviewTests` covers incomplete contribution and earlier formats. | Keep net, flag unknown contribution, obtain new evidence. Missing tests cannot silently count as zero. |
| Parameters change before recording | The sealed fixture exercises revision conflict, reopening and supersession. | Re-evaluate the new definition. No approval transfers. |
| Two sleeves each request 60,000 from 100,000 | `SleeveCapitalReservationPlannerTests.TwoSleevesCannotBothReserveTheSameCash` grants one and leaves 40,000. | Confirm priority before routing. Preview does not lock concurrent submissions. |
| Broker disconnects after a partial fill | `BrokerageOrderRecoveryTests` and `OrderManagementSystemReportStreamTests` cover reconnect, duplicates and cumulative updates. | Reconcile account and order identity. Silence cannot establish no fill. |
| Cancel overlaps a fill | Recovery serializes reports. Amendment tests retain uncertain exposure. | Verify final quantities. Actual external event ordering across adapters remains unverified. |
| A posting is missing | `OrderManagementSystemDurableHandoffOrderingTests` separates handoff from accounting. `PaperTradingPortfolioAccountingEvidenceTests` expects a 10 × 100 buy plus 6 costs to leave 8,994 from 10,000 and 1,000 basis. | Investigate posting separately. Do not auto-adjust from an observation. |
| Strategy stops with active orders | `StrategyInterventionPreviewTests` describes outstanding orders and positions. | Monitor further fills and preserve recovery prerequisites. |

## Candidate portfolio after challenge

The smallest useful increment and rejection boundary appear together. Effort and upkeep
are relative estimates for a solo developer. Each proposed report reads existing evidence.

| Candidate, beneficiary and type | Current constraint → change and owner | Test or rejection condition | Effort / upkeep |
|---|---|---|---|
| Verify holdout coverage, analyst, correction | Positive subsets could pass → Builder requires every test amount | Reject a missing week or baseline even after a gain. Preserve measured zero. | Small / low |
| Inspect selections, researcher, workflow | Aggregate only → retain dates, choices and dataset identity per study | Reopen without recomputation. Reject an override outside the grid. | Medium / low |
| Compare matched scores, researcher, correction | Independent means → pair before averaging and charting in Builder | A missing score excludes its counterpart. Avoid claims that declines prove overfit. | Small / low |
| Omit each test, reviewer, experiment | One sum hides dependence → show signed residuals in Backtesting | Earliest tie, no estimate for a single period. Reject automatic thresholds. | Small / low |
| Locate disputed fills, data engineer, capability | Provider impact has date counts → show first changed UTC day, symbol, side, volume and simulated VWAP | Reveal offsetting buys and sells at equal net. Require comparable units and complete lists. | Medium / low |
| Fingerprint every fill, investigator, foundation | Outcome digest sees a prefix → hash full economic fields before truncation | Change only the tail. Version the digest and qualify legacy conclusions. | Medium / low |
| Reconcile explicit slippage, accountant, correction | Paper cash deducts modeled slippage. Journal FIFO nets commissions and fees → show explicit charges and residual | Compare partial exits to cash. Never infer missing charges or double-count price impact. | Medium / medium |
| Align reference timing, trader, simplification | Journal summary and quality use different filters → one eligibility predicate with separate denominators | Reject future and 31-second-old quotes. Preserve population labels. | Small / low |
| Check dispatch budgets, PM, capability | Price shortfall → join a declared cost assumption to the same covered run and drill into attempts | Four sold at 99.50 versus 100 plus 0.40 costs gives 60 bp on 400. A 50 bp allowance misses by 0.40. Leave cancelled units unpriced. | Medium / medium |
| Explain competing sales, risk, workflow | Exposure already tracks working sales → show held, committed and uncovered units in preview | 100 held less 70 committed leaves 20 uncovered on another sale of 50. Reject double reservation. | Medium / low |
| Swap tied priorities, allocator, experiment | ID determines precedence → run both orders through the reservation planner on the same cash | Show whose grant changes. Reject persistent allocation or implied borrowing. | Small / low |
| Separate approval directions, reviewer, correction | `StrategyRunReadService` folds incoming and outgoing decisions together → show both links | Approved into paper, rejected for live. Missing decision stays unknown. Coordinate with #4211. | Medium / medium |
| Explain simulation exclusions, operator, correction | `PromotionService` can refuse after an otherwise passing evaluation → surface provenance sooner | Seeded runs must not appear deployable. Keep approval checks independent. | Small / low |
| Bind study evidence, reviewer, foundation | Promotion can accept declared scalars → show verifiable report identity, units and revision alongside | Changed report must cease to match. Defer policy until provenance is agreed. | High / medium |
| Preserve ordered findings, compliance, workflow | F# findings lose structure at interop → expose rule owner and evidence in the packet | Explain blocks without reconstructing earlier policy from current settings. | Medium / low |
| Classify ambiguous dispatches, operator, recovery | Dispatch precedes final recheck → distinguish local refusal, confirmed attempt and uncertainty | Test lost acknowledgment and late fill. Reject blind retry. | Medium / medium |

Other candidates included a shared-exit diff, provider-conditioned cost curves, delisting
challenges, cold versus carried history, sparse sweep rendering, opening-debit validation in
`SimulatedPortfolio.AccrueDailyInterest`, signed short financing after #4227, a universal
decision timeline and a new experiment database. The last two duplicate ownership without
adequate correlation. Investigate opening versus post-charge debit before relying on retained
funding basis. Measure memory, first paint and keyboard latency at the grid limit before
changing rendering.

## Priority and scope

1. **Now, integrity** — close the observed-window and baseline gap. Discarding partial studies
   would hide the failures the researcher needs to inspect.
2. **Now, decision quality** — combine receipts, paired scores and omission evidence. A scalar
   cannot reveal which parameter won. Compact rows avoid another simulation archive.
3. **Next, operational urgency** — reconcile explicit expenses and reference timing. Trace a
   partial exit through portfolio, journal and postings before changing legacy net figures.
4. **Next, governance** — split approval directions and explain provenance refusals after the
   paper-review changes. Avoid a second approval service.
5. **Next, differentiation** — connect provider differences to simulated fills and a full digest.
   This extends existing provider replay and calendar-period analysis.
6. **Later, implementation quality** — preview shared sales and cost budgets once working
   exposure and charge coverage are explicit. Trial tied-priority reversal offline.

[QuantConnect describes optimization frequency, computation and overfitting](https://www.quantconnect.com/docs/v2/writing-algorithms/optimization/walk-forward-optimization).
Meridian can expose the schedule and attribution without a new optimization service.
Test whether a researcher can identify a fragile result and explain the selected parameters
from retained evidence alone. Measure completion and incorrect conclusions on matched
synthetic cases. No usability, throughput or profit improvement has been measured.

Keep ADR-017's modular monolith, ADR-034's effective-dated terms and ADR-037's workspace
boundaries. W13-STRAT-001, W13-OMS-001 and W13-INTEROP-001 require separate acceptance.
