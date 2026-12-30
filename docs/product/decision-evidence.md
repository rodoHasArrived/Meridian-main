# Before selling a pledged holding

**Level 2 product investigation · 2026-12-30** · [60 scored opportunities](decision-evidence-register.md) · [Product direction](README.md)

A principal can see a broker position and still have no practical way to tell which lender to contact about a sale. Put the proposed sale beside the recorded claims on that exact position. Show the arithmetic even when it produces a shortfall. Never turn the result into an order or evidence of lender consent.

## Baseline and evidence key

Clean branch codex/decision-evidence from origin/main d85922119bed1f1e8204b76e701dd3f3106fa04c. This extends the [earlier discovery](financial-workflow-investigation.md) beyond cash receipt dependencies. The [program snapshot](../roadmap/data/program-state.yml) and principal-office priorities favor W15-HOLDINGS before books, decisions and bounded live use. ADR 027 argues for shared economics. ADR 034 remains proposed, so a recorded timestamp alone cannot prove valid-time history. Recent merges #5088 and #5094 cover journal replay and migration testing. Open W10-PERF, W10-MARK and W8-WPF-PARITY work requires separate acceptance. Draft #5053 concerns payment timing, #5049 ALM funding, #5052 returns and #4936 strategy monitoring. They are outside this baseline.

Source anchors below are relative to src/Meridian. They identify reusable code, not operational certification. Every proposed join in the register requires verification of data availability and authority.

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

## Independent lenses

### A · Recurring jobs

These are testable hypotheses. A missing Meridian screen alone does not establish demand. The strongest observed gap is that the browser lists free units and allocations separately without evaluating a proposed sale. Rows link to register IDs for proposed automation, substitute tools and acceptance tests.

|User|Decision and manual handoff|Error or open question|IDs|
|---|---|---|---|
|Individual investor|Size an exit from custody and tax sheets|Is the cheapest lot restricted?|1,44|
|Active trader|Compare blotter with broker inventory|Is pending delivery counted twice?|5,32|
|Quant researcher|Select a notebook winner|How many failed trials vanished?|25,28|
|Portfolio manager|Reconcile instructions with fills|Was the residual intentional?|26,35|
|Investment accountant|Split a net receipt in GL|Did principal enter income?|13,17|
|Financial analyst|Check historical quote units manually|Did scaling change?|15,51|
|Treasury|Reconcile notices before disposal|Which release could cover the reserve?|1,4|
|Risk manager|Rebuild collateral shocks in solver|Is one asset indispensable?|8,11|
|Operations|Relink custody records|Did a lien disappear with an old key?|2,6|
|Insurance investor|Reroll ALM under early calls|Did later coupons survive erroneously?|16,18|
|Family office|Pool entity balances by hand|Can cash legally arrive in time?|40,41|
|Independent manager|Compare mandate and orders|Can interim fills breach limits?|31,54|
|Software developer|Reproduce production breaks locally|Can tests preserve structure safely?|50,58|
|Auditor|Sample matching totals|What offsetting errors survived?|24,39|

### B · Competitive test

[IBKR](https://www.ibkrguides.com/traderworkstation/check-margin-pre-order.htm) previews commissions and margin before transmission. [Arcesium](https://www.arcesium.com/opterra/treasury-management) markets cash, financing and collateral optimization. [Aladdin](https://www.blackrock.com/aladdin/about-us/about/faqs) connects portfolio, trading, operations and risk processes. [QuantConnect](https://www.quantconnect.com/docs/v2/writing-algorithms/reality-modeling/trade-fills/supported-models) offers explicit fill models. Broad integration, order previews and simulations already have credible substitutes. Test whether a principal would prefer a locally inspectable answer tied to private lender notices without purchasing or operating another integration. Public material cannot establish feature absence, pricing or switching intent. Institutions with integrated collateral tooling may have little reason to move.

### C–T · Findings before ranking

|Pass|Evidence, experiment and decision|
|---|---|
|C Hidden data|H already retains supersession, quantity and source. Reuse them to explain why a previously viable exit no longer fits. A mismatch blocks analysis.|
|D Combinations|H+F ties a deficit to a lender. R+S+L detects net matches hiding gross mistakes. T+B+E separates intent, simulation and implementation. Each join answers a question neither input resolves alone.|
|E Before action|Compare sale size, remaining holdings, encumbrance and reserve. Defer tax, P&L and settlement until lot and pending delivery evidence exist.|
|F Counterfactuals|B replay should freeze the known-at dataset and change one fee assumption. A corrected history is an alternative, never proof of tradability.|
|G Discovery|Rank review candidates by native shortfall or disputed fee. For #38 compare daily balance × applicable rate × year fraction to invoice, retaining tier and rounding uncertainty. No recommendation or transfer follows.|
|H Explanation|N and L support an opening-to-closing bridge. Subtract evidenced flows and repricing, leave the remainder visible. No causal label from date coincidence.|
|I Memory|Version #12 release requests with link, notice, decision and later confirmation. Unanswered requests remain open even after a position disappears.|
|J Foresight|F dates plus P troughs could identify the first renewal that matters. Distinguish known maturity, conditional renewal and modeled sale.|
|K Trust|H warnings, current allocations and exact balance equality form separate checks. No universal score or inference of legal release.|
|L Mobility|Preserve fund, account and link even for identical symbols. #40 requires legal corridor, currency, cutoff and confirmed settlement before routing.|
|M Lifecycle|T preserves a research link. Carry mandate version through B, approval, E, settlement, L and N before comparing realized outcomes to the original thesis. Missing identifiers stop attribution.|
|N Compression|In the fixture a spreadsheet needs three balance calculations and a manual join of two notices to one position. One local comparison supplies all three rows. No elapsed-time claim.|
|O Configuration|Two quantity fields and mutually exclusive release assumptions suffice. Reject free-form expressions and implicit currency conversion.|
|P Local first|H lets users test private assumptions without sending them to a broker. Existing evidence must load first. No offline freshness guarantee.|
|Q Access|The Margin Control Center requires an explicit profile and review. Keep the question inside Pledged holdings. Test first-use discovery and the no-link explanation before adding navigation.|
|R Defensibility|Preserving corrected notices, identity and dated statements compounds with account history. A specialist could reproduce the math quickly. Maintaining scoped historical joins is the harder investment.|
|S Reuse|Follow the [acquisition roadmap](../engineering/open-source-acquisition-2026-12-20/roadmap.md). Evaluate existing HiGHS with independently verified constraints for #4 and #60. Exact subtraction needs no solver or upstream license.|
|T Exploration|A synthetic missing-event drill (#24) and a minimal contradictory constraint set (#60) turn system failures into reproducible investigations. Reject an autonomous release bot because evidence cannot establish consent.|

## Priorities and flagship tests

Register IDs below are ordered within each lens. Ties use consequence and prerequisite coverage. These are product judgments, without interviews or measured conversion.

|Lens|IDs|
|---|---|
|Overall value|1, 13, 39, 46, 26, 25, 35, 38, 56, 16|
|Differentiation|1, 39, 13, 26, 60, 35, 19, 8, 24, 46|
|Fastest|21, 9, 43, 3, 34|
|Existing leverage|1, 21, 9, 37, 43|
|Decision quality|1, 25, 16, 56, 18|
|Mistake prevention|39, 1, 13, 5, 51|
|Unconventional|60, 24, 19, 8, 59|
|Long-term reuse|19, 60, 40, 48, 44|

**1 · Sale against pledges (98).** Treasurer tests an exit before contacting lenders. A broker preview alone cannot settle the meaning of separately maintained notices. H and F provide the minimum joined evidence at no new provider cost. Manual notice maintenance limits reuse. Test whether a principal identifies the correct lender and impossible reserve without a workbook, then evaluate pending reservations and approved release sets.

**13 · Gross-to-net income (95).** Investment accountant opens one dividend and walks entitlement, withholding and cash to posted legs. A net-only comparison loses offsetting mistakes. S, R and L offer an auditable bridge if gross tax details exist. Start with one currency and one entitlement. Seed two offsetting errors and require both to be found. Expand to accrual and relief histories only after testing withholding completeness.

**39 · Compensating errors (95).** Controller opens a matched balance and isolates equal opposing instrument breaks. Summary reports cannot show the pair without gross evidence. Retain R rows and S identities with L book scope. Start with two mismatched legs. Require both to survive net zero and correctly paired reversals to clear. Expand to a replayable close challenge if operators accept line mapping and false-positive rates.

**Other leaders.** #46 (95) makes every reporting cycle reconcilable but requires basis alignment. #26 (94) captures silent missed allocations but depends on replacement chains. #25 and #35 (93) use frozen thesis evidence to challenge fee sensitivity and recurring income, with model selection and tax coverage risks. #38 (93) makes recurring charges disputable if tier schedules survive. #56 (93) exposes urgent payment dependencies but needs settlement identities. #16 (92) bounds reset uncertainty for income-sensitive books at the cost of maintaining fixing lineage.

## Selected slice and synthetic acceptance

In Margin Control Center, select a fund, Review treasury, then Pledged holdings. Choose a position, enter a proposed sale and an unpledged reserve (default zero). Refresh if the read is stale or records conflict. No eligible holding means no scenario picker. Compare signed balances, inspect the dated notices and confirm actual restrictions with the custodian. Current facility descriptions may postdate a pledge.

The browser reuses treasury-review.calendar.tsx, current(), getTreasuryReview and parseExactDecimal. treasury-sale.ts scales plain decimal quantities to 28 places with integers. treasury-sale-preview.tsx has no save callback. A new fund or generated snapshot resets inputs. For held H, recorded pledges P, sale S, reserve R and single assumed release A, unpledged balance is H − S − (P − A). Subtract R for headroom. The positive part of negative headroom is the gap. Baseline gap is only a theoretical lower bound on release. A reserve above H − S cannot be met. No valuation, cash proceeds, lot relief, eligibility, legal recommendation, current availability or trade authority is implied.

Synthetic ABC at 2026-06-16 09:30 UTC has 100.25 units. A notice for 50 was replaced by 45 and another lender claims 25. Sell 55.5 and reserve 5. Independently, 44.75 remain, of which at most 39.75 can stay pledged.

|Assumed release|Still pledged|Unpledged|Headroom|Shortfall|
|---|---:|---:|---:|---:|
|None|70|−25.25|−30.25|30.25|
|45|25|19.75|14.75|0|
|25|45|−0.25|−5.25|5.25|

Only the 45 scenario covers the reserve on quantity alone. At reserve 25 the required release is 50.25, beyond either individual claim. At 50 even complete release fails. Reproduce with the treasury-review.test.tsx comparison test. A browser test fixture supplies the authorized response shape. No live account is required.

## Validation record

The dashboard production build passed after adding the required table empty state. Five focused Vitest files passed 63 tests covering treasury, capital liquidity and reconciliation. A headless Chrome run mounted TreasuryReview through Vite against the same synthetic overview and entered 55.5 and 5. It displayed all three expected rows, made zero write requests and measured a document width of 390 CSS pixels at a 390-pixel viewport. This checks the component in isolation. It does not certify the full shell, authenticated host, assistive technology or live data. Separate static critique led to the single-release warning and explicit current lender dating. Local checks also reconciled all 60 weighted scores and six relative links. See the draft PR for subsequent checks and exceptions.

## Acceptance and sequence

1. Validate #1 with an independent operator and reviewer. Require all three rows, no mutations, correct warning interpretation, keyboard use and readable narrow layouts. Time the same task against the operator's workbook before claiming savings.
2. Establish position and reservation continuity (#2, #5, #6). Require zero duplicate reservations through cancel, relink and split fixtures before exploring #4. Reuse effective identity and release receipts.
3. Prove gross-to-net and compensating errors (#13, #39) against the same book-scoped receipt set. Require every seeded discrepancy and a visible residual, then test #46.
4. Carry frozen decision IDs into fills and settlement (#26, #35, #56). Require exact partial-fill conservation and explicit unknowns. Defer entity mobility and automated optimization until rights, calendars and independent constraints are proven.
