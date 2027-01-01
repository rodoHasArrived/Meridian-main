# When equal balances hide differences

**Level 2 · 1 January 2027** · [60 scored product opportunities](gl-offset-register.md) · [Product direction](README.md)

A controller comparing an imported general ledger with Meridian can see zero overall and still have two different questions. Which account differences cancel each other? Which accounts have equal balances but different debit and credit components? Show both answers alongside the source rows, after checking all four supplied totals. The decision is where to investigate before close. Neither an agreement nor a difference authorizes an adjustment.

## Baseline and method

Branch codex/offset-review starts at origin/main ecb0945c27d3e6a6093a9f1e712e168f6403d3bb. The [program snapshot](../roadmap/data/program-state.yml) and product index put holdings, scoped books and decisions together. ADR 027 favors shared economics. ADR 034 is proposed, so historical knowledge cannot be assumed. The [tracker](implementation-todo-list.md) keeps PRD-101 replay open. Open ledger-book migration and persistence issues limit cross-book claims. Open alias correction and historical AssetOperations work limit historical joins. Recent #5134 concerns principal factors and #5141 booked versus available cash. Draft #5106 covers pledge sales, #5146 brokerage reads and #4936 strategy monitoring. This investigation revisits the earlier compensating-error hypothesis at account grain. A GL account cannot identify the instrument responsible.

AccountingSystemIntegrationService.Reconciliation.cs in src/Meridian.FinancialOperations/AccountingSystem pairs external trial balance and ledger totals by mapped account, derives signed variance, and returns debit and credit totals. ResolveStatus in AccountingSystemIntegrationService.cs can classify a variance within 0.01 as matched. AccountingSystemDtos.cs in src/Meridian.Contracts/AccountingSystem supplies invariant decimal companions, row references and separately declared currencies. The dashboard's accounting-screen.reconciliation.view-model.ts already warns about net zero with open breaks. Its tie-out tests already protect that verdict. Neither an additional warning nor a second close workflow would answer the gross question.

Source keys below refer to code under src/Meridian. Static evidence establishes building blocks only. Reuse requires a scoped, authorized read and verified identifiers.

|Key|Code inspected or located|Boundary|
|---|---|---|
|H|Ui.Shared/Services/TreasuryOverview.cs Holdings and CurrentPledges, Contracts/Banking/TreasuryRegister.cs, Ui.Shared/Endpoints/FundAccountEndpoints.TreasuryOverview.cs|Live-link completeness and freshness checked by server. Hashed holding identity includes account, link, position, symbol, class, currency and security ID. A pledge is manual evidence.|
|F|Ui.Shared/Services/TreasuryOverview.Exposure.cs, MarginBorrowFinancing.cs, FinancialOperations/Reconciliation/Financing/BorrowFeeChecker.cs|Lender observations, modeled rates and actual charges require separate treatment.|
|S|Application/SecurityMaster/SecurityMasterService.TermAdmission.cs, Instruments/AssetOperations/AssetOperationsProjectionBuilder.BondCashFlows.cs|Accepted terms can project flows. They cannot prove cash receipt.|
|D|Application/Backfill/CrossSourceBackfillReconciliationService.cs, Backtesting/Engine/BacktestEngine.Streaming.cs|Acquisition disagreement and replay are distinct. Vintage retention must be established.|
|R|FinancialOperations/Reconciliation/StatementReconciliationService.cs and AccountCashReconciliationService.cs|Statement scope matters even if cash matches.|
|T|Strategies/Services/InvestmentThesisService.cs GetForRunAsync and LinkCandidateAsync, StrategyLifecycleManager.cs|Candidate links alone cannot attribute execution.|
|B|Backtesting/WalkForward/WalkForwardService.cs and Engine/BacktestEngine.ReplayTerms.cs|Window tests still need frozen inputs and decision cutoffs.|
|P|Instruments/AssetOperations/PortfolioCashLadderEngine.Liquidity.cs, Wpf/ViewModels/CashFlowViewModel.PortfolioLadderComparison.cs|Ladder comparison is separate from unrestricted custody availability.|
|E|Execution/OrderManagement/OrderRiskSizingPolicy.cs, PreTradeRisk/DrawdownGuardrailRule.cs, Services/BrokerageExecutionReconciliationService.cs|Order controls and broker reconciliation retain authority.|
|L|Ledger/LedgerTaxLotReliefProjector.cs, Storage/Ledger/LedgerEconomicEventCoverageService.cs|Book, lot and coverage identity must travel together.|
|N|Reporting/NavAttributionService.cs, Ledger/LedgerScheduledReportExportPackageBuilder.cs|Exported components need explicit residuals and input versions.|
|O|Optimization/Solvers/HighsOptimizationBackend.cs, CashFlowMatching/CashFlowMatchingOptimizer.cs and LotRelief/LotReliefOptimizer.cs|Feasibility depends on caller constraints.|

## Independent investigations

### A · Recurring jobs

These are workflow hypotheses, without interviews or adoption data. The register gives substitute tools, automation and fixture tests. Prioritize a demonstrated information gap over an absent screen.

|User|Manual decision|Likely error or unresolved question|Register|
|---|---|---|---|
|Individual investor|Choose lots in broker portal|Is transferred basis missing?|38|
|Active trader|Review flat blotter|What costs survived?|22|
|Quant researcher|Keep a notebook winner|How many attempts failed?|28|
|Portfolio manager|Check allocated size|Where did cancelled intent go?|21|
|Investment accountant|Reconcile income spreadsheet|Do gross and tax both agree?|6|
|Analyst|Validate a price jump|Did units change?|31|
|Treasurer|Dispute fee invoice|How much follows utilization?|16|
|Risk manager|Rerun collateral shocks|Which asset is indispensable?|20|
|Operations|Check broker retry log|Was one event booked twice?|57|
|Insurance investor|Reroll liability model|Which coupon vanishes on call?|12|
|Family office|Pool entity cash manually|Can it arrive legally by cutoff?|51|
|Independent manager|Check end weights|Did intermediate fills breach?|25|
|Developer|Reconstruct incident|Which events preserve failure?|60|
|Auditor|Sample tied accounts|What cancels within a matched account?|1|

### B · Competitive evidence

[Aladdin Accounting](https://www.blackrock.com/aladdin/platforms/products/aladdin-accounting) connects book and market valuations with portfolio reporting. [OpenBB](https://docs.openbb.co/workspace) supports flexible data integration and custom interfaces. [QuantConnect](https://www.quantconnect.com/docs/v1/live-trading/live-reconciliation) documents simulation and live divergence, including restart state. [Arcesium](https://www.arcesium.com/blogs/insights/one-portfolio-many-chains) illustrates why moving assets requires reconciliation across systems. Integration, configurable screens and reruns have credible substitutes. The test for a smaller self-hosted office is whether local evidence and transparent arithmetic remove the need to maintain a separate mapping workbook. An incumbent with mature reconciliation may win on connectors and controls. Public material establishes neither exclusive features nor price advantage. Treat switching and training costs as real obstacles.

### C through T · Separate findings before selection

|Pass|Finding and test|
|---|---|
|C Hidden data|The source DTO retains four columns even when both net panes agree. Rebuild column checks before explaining offsets.|
|D Combinations|R and L expose internal cancellations. Add S only after entitlement binding. Combining D, T and B could identify the single contested quote behind a flipped decision.|
|E Decisions|Preview changed account mapping against frozen rows in 3. Report lost pairings alongside smaller residuals and never write back. For 47, test cash, due dates and mandate weights together.|
|F Counterfactual|30 needs original availability times. A revised path shows sensitivity only. For 22 a flat ending quantity can still change lots and fees.|
|G Opportunities|16 needs confirmed daily rates and balances. Hold rates fixed to measure usage first and leave unexplained fees open. 19 compares annualized fees with rate savings over the same term. Neither authorizes refinancing.|
|H Attribution|Account then component then reference forms a quantitative tree. Preserve net and four coverage gaps. A paired sign is no causal link.|
|I Memory|Future review packets should version source import hash, book, mapping, policy and operator disposition. Never reuse a prior explanation on a changed mapping without review.|
|J Foresight|13 and 17 combine fixing or notice deadlines with affected flows. Prioritize first exposed payment over generic calendar reminders.|
|K Trust|Source availability, exact precision, count agreement and total agreement answer different questions. 45 tests which support is indispensable.|
|L Mobility|18 and 51 keep currency, owner, eligibility, cutoff and settlement separate. A general ledger balance cannot establish spendable cash.|
|M Lifecycle|T and B preserve hypothesis context. Carry version through mandate, risk approval, E fills, settlement, L postings and N results. A missing replacement link blocks intent attribution.|
|N Compression|Replace separate pairing, subtraction, four control totals and lookup of references with one disclosure using the already-loaded comparison. No time savings measured.|
|O Configuration|Use existing fund and provider scope. Avoid user tolerance overrides. A future filter must retain whole-run totals beside any subset.|
|P Local first|The browser computes from existing authorized reads. No additional transfer or persistence. Local operation still depends on import completeness and access controls.|
|Q Discovery|Place the question next to the net result. Observe whether a first-time reviewer can find the clearing row and its two sources without coaching.|
|R Defensibility|The arithmetic is easy to copy. Keeping mappings, approvals and revised evidence aligned across retained periods is the expensive capability. Validate repeat use over two closes.|
|S Reuse|Follow the [acquisition roadmap](../engineering/open-source-acquisition-2026-12-20/roadmap.md). Reuse the exact-value library now. Evaluate existing HiGHS for 46 with independently checked feasible witnesses. No new license needed.|
|T Exploration|45 deletes evidence in a synthetic twin. 56 permutes receipt order. 60 shrinks a failing history. Reject automatic balancing entries because equal and opposite amounts cannot identify cause.|

## Portfolio selection

Rank by weighted score, then apply exposure severity, evidence readiness and workflow frequency as separate lenses. References are register IDs.

|Lens|Priority order|
|---|---|
|Overall|1, 6, 21, 2, 11, 16, 27, 43, 56, 3|
|Differentiation|1, 6, 27, 56, 21, 46, 30, 15, 45, 60|
|Fast value|2, 1, 41, 26, 58|
|Existing infrastructure|1, 2, 18, 26, 41|
|Decision quality|27, 3, 12, 47, 26|
|Costly error prevention|6, 1, 57, 11, 51|
|Unconventional|27, 56, 15, 30, 46|
|Platform reuse|44, 51, 25, 20, 60|

**1 and 2 · Close investigation.** For controllers a net export loses information. Four independently recomputed column sums make a small, high-frequency check possible with current reads. This earns high feasibility and speed. The narrower coverage check scores lower on distinction because a workbook can sum columns. Start with the exact bridge below, then compare mapping revisions. Basis differences and trust in mappings are the adoption risks. Ask a reviewer to find both layers in a blind fixture and reject a false inference of loss.

**6 · Income verification.** For investment accountants, matching cash alone misses offsetting errors in gross and withholding. Join one entitlement, tax record and posting in one currency. Detect both five-unit discrepancies in the register. Extend to relief claims if operators can supply reliable tax legs. High consequence and reusable identity justify the score. Sparse detail and jurisdiction maintenance lower feasibility.

**21 · Intent reconciliation.** A manager reading fills alone cannot recover unfilled intent. Start with one approved order and its replacements, verify the remaining 40 units and preserve a cancelled zero-fill order. Extend to the original thesis after checking broker identifiers. Frequent use and reuse across risk and research justify the score. Missing lineage and existing OMS workflows could defeat adoption.

11 and 16 rank well because the same balances can test recurring income or fee questions with explicit formulas, subject to factor vintages and day counts. 27 has a strong decision test but costly replay. 43 becomes useful across reports if component IDs survive publication. 56 tests controls without providers but requires isolated repeatable state. 3 reuses the chosen workflow but depends on retaining both profile versions. Defer a universal simulator until those prerequisites survive seeded failures.

## Delivered browser workflow and synthetic acceptance

In Accounting open Reconciliation exceptions and evidence with an external GL comparison loaded. Expand GL offsets, then an account. Inspect provider, fund, import, reconciliation, period, generation time, profile, status, exact operands and available references. Compare the reporting basis and mapping before requesting journal evidence. No new configuration, server calls, posting, resolution, export or trading authority. The comparison is a snapshot. Its generation time does not prove freshness. The dashboard contract here does not establish book identity independently. Never combine runs or use this result for book certification.

In src/Meridian.Ui/dashboard/src, lib/gl-offset-review.ts uses the shared exact parser and integer arithmetic at scale 28. The comparison view model passes a read-only presentation to components/accounting/GlOffsetDetails.tsx through ReconciliationComparisonPanel. No alternate matching, tolerance or accounting policy. Missing sides, mixed or unknown units, duplicate keys, incomplete exact fields, inconsistent counts or variance and gross gaps withhold the bridge. Absent references are labeled. Existing tie-out and case controls retain their own semantics. Equal totals cannot detect omissions shared by both sources.

Synthetic June close in USD, fund-alpha, import gl-import-proof. A reviewer must decide whether to investigate despite zero net. Amounts below are debit / credit.

|Account|External|Meridian|Debit difference|Credit difference|Net|Within|
|---|---|---|---|---|---|---|
|Cash|1125 / 0|1000 / 0|125|0|125|0|
|Payable|0 / 1125|0 / 1000|0|125|-125|0|
|Clearing|50 / 50|10 / 10|40|40|0|40|

Independent arithmetic gives 1175 each side externally and 1010 each side internally. Within each row subtract ledger from external by column. Same-sign differences cancel by their smaller magnitude. Sum positive and negative account nets separately. The smaller absolute pool is 125 across accounts. Clearing cancels 40 within the matched account. The final net is zero and two source exceptions remain. The gross absolute column differences total 330, twice the two cancellation amounts plus absolute net. These are report components, not transaction turnover or economic loss. A spreadsheet reconstruction needs six column differences and four total checks before looking up both clearing references. Change both external totals to 1200 and the review must withhold attribution and show 25, 25, 0, 0.

## Validation and outcome gates

The mounted regression in accounting-screen.reconciliation.tie-out.test.tsx covers this walkthrough, accessible disclosure, snapshot isolation, precision beyond safe integers, the smallest decimal place, missing or conflicting evidence and gross gaps. The first focused run passed 206 tests. The draft PR records final build and validation results after separating the financial presentation from calculation dependencies. Synthetic checks cannot certify a live connector, WPF parity or human understanding.

1. Independent controller and engineering review must reproduce both layers, verify a deliberate basis difference stays investigatory, inspect source scope and confirm no approval effect. Test keyboard and narrow layouts in the full shell.
2. Retain book, import hash and profile revisions for 3 and 44. Require replay of an old result unchanged after a mapping correction and a separate candidate view listing all affected codes.
3. Reuse those evidence boundaries for 6 and 21. Require both seeded income errors and all missing intent units to surface without inferred settlement. Measure completion and wrong conclusions against the workbook before expanding.
