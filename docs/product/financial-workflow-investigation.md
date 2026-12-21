# Financial decisions across Meridian

**Status** Product investigation and proposed sequence. No change to the delivery registry or release gates.

## Executive finding

The most useful question for a cash operator may be “Which payment must I confirm before I rely on this forecast?” Meridian can answer it locally, using the same evidence that explains why a receipt is still outstanding. A comfortable end balance can hide a reserve breach midweek. Two receipts can each look dispensable in isolation. This is a good test of the wider thesis that linking retained expectations to financial consequences can change which exception an operator investigates first.

See the [scored portfolio](financial-opportunities.md) and [implementation and review record](receipt-dependency-review.md). These are product judgments informed by code and public materials. No interviews, adoption, cost savings or competitive exclusions are implied.

## Baseline and evidence key

Initial clean branch work at 86a1689f20. Refreshed origin/main a1495719e04fdc14bf8baede69364a980374636b is the assessment and development base. The product charter v1.8, roadmap/data/program-state.yml and roadmap-items.yml distinguish strategic scope from delivery. W10 depth and governed strategy/order direction do not authorize live activation. ADR 017 supports keeping analysis with its owning model, 025 shares schedules, 034 distinguishes valid and recorded time, 037 binds local authority to the installation. These constraints favor a scoped, replayable read.

The letters below are source references for the portfolio. Paths start under src/Meridian. unless qualified. They identify implemented seams inspected at baseline, without implying production operation or end-to-end integration.

| Key | Implementation evidence | Boundary observed |
|---|---|---|
| S | Contracts/SecurityMaster/Schedules, Contracts/CashFlows/ContractualCashFlowEngine, Instruments/AssetOperations/AccountCashForecastProjectionAdapter.cs | Schedule economics and projection identities support joins. A modeled coupon cannot establish receipt. |
| D | Ui.Shared/Services/BackfillCoordinator.cs, Infrastructure/Adapters/Core/GapAnalysis/DataQualityMonitor.cs, Storage/Maintenance/MarketDataRetentionSweep.cs | Coverage and acquisition have owners. Retention can remove replay inputs. |
| R | FinancialOperations/Reconciliation/ReconciliationEngineService.cs, FinancialOperations/Reconciliation/Financing/BorrowFeeChecker.cs | F# break classification joins projections and books. Latest provider fee comparison uses the provider's own figures. |
| T | Strategies/Services/InvestmentThesisService.cs, Strategies/Storage/JsonlInvestmentThesisStore.cs | Criteria and tested strategy versions can survive research. Execution attribution still needs intent links. |
| B | Backtesting/WalkForward/WalkForwardService.cs, Backtesting/StrategyBuilder/StrategyBuilderWalkForwardDiagnostics.cs | Grid selection and held-out windows exist. Repeated selection can contaminate evaluation. |
| P | Instruments/AssetOperations/PortfolioCashLadderEngine.Liquidity.cs, Strategies/Services/ShadowBookValuationService.cs | Daily net troughs and modeled marks are different from posted balances. |
| L | Ledger/LedgerTaxLotReliefProjector.cs, Storage/Ledger/LedgerEconomicEventCoverageService.cs, FinancialOperations/Ledger/AccountingPostingCandidatePostService.ApprovalBoundary.cs | Relief, book coverage and approval are separate responsibilities. Coverage cannot authorize posting. |
| N | Reporting/NavAttributionService.AttributeAsync, Ledger/LedgerCashFlowAttribution.cs | Ledger and instrument joins exist. Attributed subsets cannot alone explain total investor return. |
| F | Ui.Shared/Services/MarginBorrowFinancing.cs, Execution/Events/PaperFinancingPostingService.cs, FinancialOperations/Reconciliation/Financing/FinancingCostReadService.cs | Paper accrual, stated rate and charged cost have distinct evidence. |
| C | Ui.Shared/Services/CollateralExposureService.cs, Storage/SecurityMaster/PostgresOtcCollateralStore.cs | Haircut-adjusted exposure and OTC records do not prove transfer rights or a current call. |
| O | Optimization/CashFlowMatching/CashFlowMatchingOptimizer.cs, Optimization/SolutionVerifier.cs, Optimization/LotRelief, Optimization/Portfolio | Per-unit payments come from callers. Constraint verification is useful only for modeled constraints. |
| E | Execution/Adapters/OmsGovernedExecutionOrderGateway.cs, Execution/Services/PaperSessionPersistenceService.OrderRouting.cs | Routing and risk review must remain separate from experiments. No live execution tested. |
| X | Ui.Shared/Services/BrokeragePortfolioSyncService.{StatementCash,AccountState,Performance}.cs, LiveBrokeragePortfolioSyncService.ContractMultipliers.cs | Connected imports need statement dates, multiplier and account semantics. No live connectivity inferred. |
| A | Instruments/AssetOperations/AccountCashForecastEngine.{V2,Preview}.cs, AccountCashForecastService.GetHistoryAsync, CashForecastImpact.Investigate, Ui.Shared/Endpoints/LedgerEndpoints.AccountOversight.cs | v4 allocates gross and net, preserves revisions and native ladders. History replays. Impact traces terms to periods. Preview requires the operator to choose dates and flows first. |
| U | Ui/dashboard/src/screens/accounting-screen.account-cash-forecasts{,.prepare}.tsx and accounting-screen.native-funding.tsx, Wpf/Services/CashFinancingReadService.cs | Browser imports, prepares and previews. Desktop reads shared treasury projections. No desktop parity assumed. |

Regression anchors under tests/Meridian.Tests include AssetOperations/AccountCashForecastTests, PortfolioCashLadderLiquidityTests, Ui/AccountCashForecastEvidenceAdapterTests, Ui/WorkstationEndpointsTests.AccountOversight, FixedIncome/AssetLiabilityFundingStressTests and Integration/ProviderGoldenPathTransactionLedgerReconciliationTests. Separate asset-liability stress is a reason to focus here on actual allocations and native receipts.

GitHub review at baseline included issues #4452 (historical position metadata), #3126 (typed schedules), #2645 (returns), #2625 (desktop), #2653 (order truth), #3514 (shared controls) and #2758 (readiness). Recent merges #4486, #4493 and #4487 addressed ticker ownership, replay pricing and publication respectively. Open work included published bank-activity claims, margin alongside borrowing, revolving facility previews and verified close coverage. Drafts included #4504 (poll race), #4485 (verified expected-shortfall allocation and open-source acquisition), #4484 (retained margin scenarios) and #4479 (recurring shortfall episodes on portfolio ladders). Keep future solver work coordinated with #4485. The portfolio recurrence work would complement the native deferral comparison by describing subsequent breaches. No dependency on those branches. During review main advanced to bed0b60b5b, including #4504, #4506 (broker borrowing) and #4377 (facility preview). The evidence and test baseline remains the revision above.

## Independent discovery notes

Each pass asks a different question of the baseline. The portfolio combines them only after considering the limits of each.

### A · Recurring jobs

These are testable unmet-work hypotheses. The middle column gives a plausible institutional or manual substitute and the error to look for. Missing features alone supply no demand signal.

| Actor and recurring decision | Fragment and failure | Question to automate and test |
|---|---|---|
| Individual investor deciding to reinvest | Broker cash plus spreadsheet counts unsettled proceeds | How much survives all dated debits? A/P |
| Active trader sizing a short | Locate screen plus fee export substitutes annual rate for daily cost | Which fill loses its edge after carry? E/F |
| Quant choosing a variant | Notebook and optimizer recycle test data | Was this window unseen at selection? B/T |
| Portfolio manager rotating a holding | Institutional optimizer plus custody lots hides settlement gap | Does the transition survive a delayed sale? O/L/A |
| Investment accountant closing income | Custodian statement versus accrual worksheet nets tax twice | Which gross entitlement is still open? S/L/A |
| Analyst defending valuation | Terminal marks and model versions mix dates | Which input revision moves the mark? D/S |
| Treasury operator covering payments | Bank statements and calendar assume simultaneous receipts | Which confirmation cannot wait? A/P |
| Risk manager sizing a buffer | Margin portal plus position file mixes legal sets | Which call exhausts this currency? C/X |
| Operations specialist resolving breaks | Ticket queue and statement PDF lose source versions | Has this mapping error recurred? R/X |
| Insurance investor matching liabilities | ALM system and bond sheets assume no calls | Which obligation loses cover on exercise? S/O |
| Family office allocating cash | Household aggregation conflates owners | Where is cash legally usable? X/A |
| Independent manager explaining results | PMS and accounting exports conflate flows with return | Which variance remains after postings? N/L |
| Financial developer validating changes | Separate engine logs silently change conventions | Which event first diverged? B/E |
| Auditor sampling corrections | Report PDF and journals omit superseded assumptions | Can the original period be reconstructed? N/A |

### B · Competitive checks

Public materials checked during investigation, 2026-12-21 environment date. Vendor descriptions establish positioning only. [Aladdin](https://www.blackrock.com/aladdin) spans risk through accounting. [Arcesium](https://www.arcesium.com/) explicitly combines treasury, collateral and reconciliation. An integrated suite by itself is weak differentiation. [IBKR Risk Navigator](https://www.interactivebrokers.com/en/trading/risk-navigator.php) already offers what-if portfolios. [FactSet](https://www.factset.com/solutions/portfolio-analytics) markets portfolio analytics. Terminal quotes, screens and aggregate exposure should be treated as table stakes.

[QuantConnect](https://www.quantconnect.com/docs/v2/writing-algorithms/reality-modeling/key-concepts) documents reality models. [NautilusTrader](https://nautilustrader.io/docs/latest/) shares event-driven research and execution. [Portfolio Performance](https://www.portfolio-performance.info/en/) supports cross-account returns. [OpenBB](https://docs.openbb.co/) supports custom data and infrastructure control. Neither local hosting nor backtesting alone is a moat. Test whether reproducible, account-scoped counterfactuals from reviewed partial receipts can displace a separate workbook for users who do not want a full platform migration. A trading engine would need retained allocation and ledger context for this particular path. A suite with those records could compete directly.

Bloomberg Terminal, Clearwater, Enfusion and TradingView remain candidates for hands-on comparison. Public requests were denied or did not resolve the requested page. No negative capability or price inference. No verified OpenBQ comparison. Run the same two-receipt case with incumbents and compare traceability, setup effort and manual joins before buying or positioning.

### C · Latent data

D revisions can expose stale input clusters by venue. S terms and L lots can reveal overlapping obligors. X snapshots and F charges permit rate versus utilization bridges. B windows, T criteria and E orders can isolate assumption drift. N residuals and R repeat breaks can surface operational deterioration. A already retains the dates, versions and net/gross distinction needed to find fragile liquidity without buying a feed. Tag inferred matches separately and require original source availability.

### D · Combinations

S+L tests event completeness against actual recognition. D+R prioritizes disagreement by dependent books. P+F prices carry on actual exposure. T+E links intent with implementation. B+L tests post-cost book effects. S+O tests call-adjusted coverage. A+P gives the date and scale of vulnerability. C+L distinguishes pledged and recognized balances. E+R tests external fills. S+P exposes common issuers. D+S reveals assumption drift. L+O constrains realized gain. C+F prices permissible substitutions. N+R retains unresolved report differences. Additional combinations include retention plus thesis replay (D/T), correction impact plus optimization (A/O), and approval evidence plus walk-forward windows (E/B). Each gains a second constraint or independent observation. A combined menu without such a link adds little.

### E · Precommitment

A buy, sale or rebalance needs signed settlement legs, lot basis, income lost, carry, collateral, concentration and mandate tests. A downgrade changes eligibility only under an evidenced rule. Early calls and accelerated liabilities shift dates. Illiquidity and slippage change fill assumptions. Build a read-only scenario with separate unavailable dimensions before comparing actions. Tax depends on jurisdiction. Start where A already owns signs and dates.

### F · Counterfactuals

Freeze the knowable vintage, policy and holdings before deleting a trade, changing allocation, substituting a funding account or holding a bond through exercise. Replay dependent cash and reject infeasible paths. A realized price path is hindsight and cannot establish tradability. A receipt withheld through the horizon is a conditional stress with fixed other flows, never an observed default.

### G · Economic screens

| Signal and evidence | Conditional calculation | Risk before review |
|---|---|---|
| Idle funds, maturity or reinvestment, A/S | Minimum headroom × eligible term spread × day fraction | Restrictions, call and withdrawal timing |
| Expensive line or unused capacity, X/F | Comparable drawn amount × rate difference × fraction less fees | Tier, commitment, FX and transfer time |
| Excess collateral, C | Eligible adjusted value less required margin and buffer | Wrong netting set or concentration cap |
| Redundant or drifting exposure, S/P | Issuer weight less target, before and after look-through | Missing weights and double counting |
| Liquidity mismatch, A | Peak reserve deficit under absent receipts | Intraday sequence unknown |
| Relative yield, S/D | Matched duration spread after execution cost | Options and credit differences |
| Loss candidate, L/O | Eligible proceeds less relieved basis and fees | Wash-sale and jurisdiction coverage |
| Trading drag, E/B | Signed fill versus contemporaneous benchmark plus fees | Benchmark quality |
| Duplicate acquisition, D | Overlapping licensed rows × applicable marginal tariff | Entitlement and fixed fees |

Queue evidence for review. None is an instruction, a guaranteed saving or permission to act.

### H · Explanation

For N, bridge opening to closing through external flows, income, market/FX moves, fees and an explicit residual. For F separate balance, rate and interaction. For B/E split slippage, fees, missed fills and unexplained. For S/D compare identical terms before changing one assumption. For C compare haircut versus position change. Link every leaf to dated input or policy. A deterministic difference under one change is conditional attribution. Temporal adjacency cannot establish cause.

### I · Memory

T already links criteria to strategy versions. Extend the same version discipline to R dispositions and S mappings with effective intervals, dissent, reviewer and evidence. Surface prior similar breaks as candidates. Invalidate on policy or source revision.

### J · Foresight

Layer contractual coupon, maturity, reset, option and corporate dates over projected dividends, settlement and renewal dates. Model margin, mandates, reporting deadlines and data gaps as conditional deadlines with owners. Escalate on first loss of headroom or missing evidence, preserve ranges when dates are uncertain. A supplies a bounded first application.

### K · Trust

Keep separate checks for identity, coverage, independent comparison, model replay, conservation and operator disposition. Replaying A proves consistency with retained bytes. It cannot establish outside completeness. Compare D providers or B engines only on aligned conventions. Surface disagreement and missing checks individually.

### L · Mobility

Model a node per owner, account, currency and settlement day. Require explicit permitted transfer edges, capacity, delay, cost and collateral release. Absent rights imply no edge. Compare marginal funding only after those constraints. A negative native path can coexist with positive aggregate wealth.

### M · Lifecycle

Discovery → T thesis and model → risk and allocation → B strategy test → approval → E order and fill → X settlement → L journal → N outcome → thesis review. Weak links are approved version to order, split fills to cash, and journals to original expectations. Preserve many-to-many IDs, evaluation cutoffs and orphan counts before claiming thesis success.

### N · Compression

A workbook must reconcile receipts, copy remaining amounts, shift dates, recalculate running minima and compare deficits. Existing U already eliminates some copying. For n eligible receipts, testing each and all together still requires n+1 manually configured previews. One scan can replace those setups. No elapsed-time measurement or assumed app switch count.

### O · Configuration

Prefer a small set of typed shocks (date deferral, fixed haircut, rate move), currency floors, mandate bounds and comparison windows. Validate units and versions before composition. Reuse S schedules and O constraints. Do not introduce script execution for these choices.

### P · Local operation

ADR 037 plus A replay supports private investigation against retained history without provider calls. Test backup, identity binding, offline dependencies and licensed retention before promising portable workspaces. Export minimal scenario inputs by reference, avoiding statement copies.

### Q · First value

U requires selecting a book and preparing reviewed evidence before a credible preview. A blank install cannot infer opening cash. Offer an isolated synthetic walkthrough, exact missing-input guidance and links from an actionable result to existing evidence. Measure successful unaided diagnosis from both an empty setup and a seeded book.

### R · Compounding

Additional periods increase examples of corrections, timing dispersion and recurring disputes. Stable IDs make each new provider more useful to existing books. This advantage disappears with unversioned joins, short retention, unsupported licenses or weak recovery. Test replay across upgrades and the fraction of exceptions with reusable evidence.

### S · External leverage

Coordinate through [the catalog](../reference/open-source-references.md), [component records](../reference/third-party-components.md) and Directory.Packages.props. Prefer the existing [HiGHS](https://highs.dev/) backend plus O verification for constrained alternatives. Evaluate [QuantLib](https://www.quantlib.org/) as an independent convention fixture and [ACTUS](https://www.actusfrf.org/) for contract interoperability. LEAN or Nautilus could compare selected synthetic executions after license, data and convention review. Reuse the in-tree ladder for deterministic arithmetic. No added runtime, solver, copied code or provider dependency.

### T · Unconventional probes

Try a joint failure search even when individual receipts look safe, a “last reproducible day” before retention invalidates a thesis, a shadow close after a retroactive correction, a clock-shift test for approvals and a counterexample generator for attractive allocations. Reject a universal trust number and automated capital sweeping. The former hides missing observations and the latter requires authority and settlement guarantees the evidence cannot supply.
