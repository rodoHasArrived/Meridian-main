# What changed when the coupon cash did not?

**Level 2 • 2 January 2027** · [62 scored opportunities](bond-revision-register.md) · [Product index](README.md)

An income operator can receive the same net cash after a correction and still have a different outstanding claim. Explain that difference inside the existing account comparison. A spreadsheet can reproduce the math. Meridian can preserve the plan, correction scope, allocation references and both source versions while doing it.

## Baseline and evidence

Started codex/income-proof at origin/main ef960d0566ba8432b50837dfc4323a87e2489acd. [ADR 027](../adr/027-single-economic-model-consolidation.md) favors one economic model. [Tracker](implementation-todo-list.md) PRD-101 still calls for deterministic replay. Merged #5152 addresses GL offsets and #5154 close inspection. #5155 adds execution research. At discovery #5158 concerned bond revision readiness, #5114 statement trades and lots, #5106 pledged sales, #5058 provider history. Open #3128 and #4452 limit assumptions about historical aliases and roles. This revisits the withholding hypothesis in the [last register](gl-offset-register.md) at the narrower grain actually supported by monitoring. No inferred statutory tax or custodian agreement.

Code references below use project suffixes under src/Meridian. Static inspection establishes integration candidates, not deployment.

* **Monitoring and terms.** Contracts/FixedIncome/BondMonitoringDtos.cs carries collection status. Instruments/FixedIncome/BondMonitoringEngine.cs sums gross, checks signed allocation and subtracts gross from expected. Ui.Shared/Endpoints/LedgerEndpoints.BondWorkflows.cs scopes reads and requires retained obligations on capture. BondWorkflowEndpoints.ExactDecimalConverter writes invariant strings. Ui.Shared/Services/BondCollectionCaseworkProjection.ProjectAsync considers remaining balance when checking resolution. A changed deduction is a separate question. Application/SecurityMaster/SecurityMasterService.TermAdmission.cs governs terms, which do not prove payment.
* **Funding and ladder.** Contracts/AssetOperations/AccountCashForecastDtos.cs defines tenant, company, account, book and base currency. Wpf/ViewModels/CashFlowViewModel.PortfolioLadderComparison.cs has ladder comparison. FinancialOperations/Reconciliation/Financing/FinancingCostReadService.cs, Ui.Shared/Services/CollateralExposureService.cs (HaircutRule, MarginRequirement) and Optimization/OptimizationEngine.CreateDefault (HiGHS) suggest a constrained funding path. Eligibility, transfer timing and permission still require evidence.
* **Providers, thesis, replay and execution.** Application/Backfill/CrossSourceBackfillReconciliationService.cs, Strategies/Services/InvestmentThesisService.cs, Backtesting/WalkForward/WalkForwardService.cs, Execution/OrderManagement/OrderRiskSizingPolicy.cs and Execution/Services/BrokerageExecutionReconciliationService.cs cover separate links. A run association cannot establish which fills belong to an idea. Risk rejection must remain distinct from execution failure.
* **Ledger, reporting and reconciliation.** Ledger/LedgerTaxLotReliefProjector.cs, Reporting/NavAttributionService.AttributeAsync and FinancialOperations/Reconciliation/StatementReconciliationService.cs are possible consumers of event lineage. Monitoring neither posts a lot nor proves a statement tie. In Ui/dashboard/src/components/meridian, bond-collections.tsx already supplies comparison and conflict paths. bond-collection-view.tsx shows side-by-side amounts and payment versions. The new calculation uses those same rows.

## Independent investigation notes

**A — Jobs.** Recurring hypotheses below associate manual steps with a mistake and an automation test in the register. The observed gap is manual revision arithmetic. Other needs require interviews before investment.

|User|Decision and manual failure mode|Test ID|
|---|---|---|
|Individual|Choose lot from broker export, overlook basis|41|
|Trader|Check order completion, count replaced order twice|25|
|Quant|Replay historical selection with later constituents|35|
|PM|Meet withdrawal, select late sale|47|
|Accountant|Clear advice, miss gross change|1|
|Analyst|Accept independent marks, count same upstream twice|34|
|Treasurer|Select facility by rate, miss expiry|17|
|Risk officer|Stress one haircut, reuse same collateral|22|
|Operations|Allocate grouped receipt, duplicate net|4|
|Insurance|Dedicate callable income beyond exercise|11|
|Family office|Fund distribution from another owner|45|
|Independent manager|Wait for maturity past policy deadline|44|
|Developer|Rebuild failed checkpoint from final state only|57|
|Auditor|Sample duplicate sources, miss dependency|53|

**B — Alternatives.** [IBKR accrual reporting](https://www.ibkrguides.com/reportingreference/reportguide/changeindividendaccruals_default.htm) documents reversals for multiple reasons in dividends. It illustrates why a reversal alone cannot establish cause. [Arcesium on investment data](https://www.arcesium.com/blogs/insights/domain-aware-data-platform-buy-side-investment-firms) describes normalization across feeds. Integrated data and statement views are credible alternatives. Test whether operators prefer a local, inspectable comparison inside their existing account workflow. No exclusivity, pricing or competitor absence claim.

**C — Hidden data.** Retained gross, deductions, remaining and payment IDs support two identities with no feed purchase. Fee reductions reverse sign in the cash explanation.

**D — Combinations.** Terms plus receipt history explain remaining principal. Approval fingerprints plus corrected sources bound re-review (56). Provider ancestry plus report dependencies identify apparently independent evidence (34). Each needs both sides to establish exposure.

**E — Decisions.** Test whether to investigate a corrected claim before relying on the next ladder. For future sales, compare settlement, permitted lots and liability date (47). A lower modeled gain cannot cure late cash.

**F — Alternatives to history.** Current comparison is two records. For 35, freeze universe and observation cutoff, vary one vintage and publish unmatched names. Never imply executable historical returns.

**G — Opportunities.** For 20 recompute daily principal times accepted rate times contractual fraction and subtract billed interest on the same basis. Missing tiers stop review. For 24 compare fee relief against incremental carry over the same dates. Neither finding initiates a draw.

**H — Attribution.** Show component contributions and retain reported less computed on both sides. No explanation of motive follows from a numerical match.

**I — Memory.** Prior rationale and supersession IDs should accompany a reopened exception (59). Keep operator decisions versioned. Repeated reason codes never authorize closure.

**J — Foresight.** Join revised receipt, facility expiry and due dates per currency. Prioritize the first uncovered payment under each explicitly conditional schedule (5, 17).

**K — Trust.** Separate identity, arithmetic, missing evidence and source review. Reject an aggregate confidence score that can hide one unresolved claim.

**L — Mobility.** Treat release approval, owner, cutoff and currency as feasibility constraints before ranking routes (18, 21, 45). No universal household balance.

**M — Lifecycle.** Follow thesis through target, approval, replacements, fills, settlement, lots and attribution. Stop at the first absent link. Start with terminal unfilled quantity (25), never invented opportunity profit.

**N — Compression.** Existing history selection now supplies all twelve amount cells for two versions of one obligation. No second workbook or new form required for the two arithmetic checks. No measured time saving.

**O — Configuration.** Reuse From and To selection and immutable plan scope. Resist editable deduction signs and tolerances. Future review thresholds may filter display only.

**P — Local first.** Once history is loaded the comparison needs no additional network request. A portable replay would need a rights-aware manifest (58). No offline startup claim.

**Q — Access.** Load account history by ledger book, select a record and choose Compare with. Expand Explain cash changes. Missing pairs need retained history. Investigate incompatible scope or absent exact amounts at source.

**R — Compounding.** More linked corrections improve allocation tracing and review reuse. More rows without stable identity only increase false matches. Measure the proportion of eligible pairs before expanding.

**S — Reuse.** [QuantLib](https://www.quantlib.org/) is a candidate independent schedule reference for convention tests. Consult existing acquisition and licensing work before importing it. Reuse the existing HiGHS backend for future constraints. Neither belongs in receipt subtraction.

**T — Experiments.** Remove a single fixing in a sandbox and count blocked obligations (15). Inject cancelling errors into synthetic histories (60). Reject automatic back-posting, guessed tax recovery and hindsight ranking of missed orders.

## Selection and roadmap

Weighted leaders in order are 1, 2, 4, 20, 25, 10, 14, 42, 45 and 56. Value and trust favor frequent close work with observable errors. IDs 1 and 2 share a single input and make two different failures visible. ID 4 adds allocation coverage but needs active-version proofs. IDs 20 and 25 have repeatable economic checks with costly tariff or replacement histories. IDs 10, 14 and 42 prevent double use of principal, restricted income or basis but need factor, agreement or transfer lineage. IDs 45 and 56 reuse scope and fingerprints with broader impact but require more permissions or approval history. These are judgments. Tie breaks favor fewer external inputs.

|Lens|Ranked IDs|
|---|---|
|Financial value|1, 2, 4, 20, 25, 10, 14, 42, 45, 56|
|Differentiation|1, 4, 25, 14, 34, 15, 22, 42, 57, 60|
|Fastest|1, 2, 8, 23, 51|
|Existing infrastructure|2, 1, 51, 8, 23|
|Decisions|14, 17, 45, 11, 47|
|Error prevention|10, 4, 42, 2, 56|
|Unconventional|15, 34, 60, 22, 57|
|Long leverage|25, 56, 4, 34, 49|

Three flagship hypotheses address handoffs that separate exports leave to the operator.

1. **Income revision review (1–4).** Accountants compare a pair and inspect payment advice. A net-only match misses changed claims. Meridian has exact plan-bound amounts. Start with both identities, extend to grouped payments. Test whether reviewers identify every seeded substitution and persistent gap without treating arithmetic as source verification. Sparse histories limit adoption.
2. **Funding eligibility (14, 17, 45).** Treasurers intersect a liability ladder with approved windows. A rate sheet alone omits release rights. Start with one currency and one expiring facility, later optimize permitted routes. Require zero infeasible suggestions in cutoff and ownership fixtures. Contract maintenance is the switching cost.
3. **Intent reconciliation (25, 30).** PMs reconcile targets with terminal fills before judging a signal. Execution exports alone lack thesis intent. Link one decision and a replacement chain, then feed reviewed misses into replay. Require every unit classified or explicitly unresolved. Historical ID gaps may outweigh value.

Phase one measures correct diagnosis against the current two-column view. Phase two requires one active version per allocation and exact conservation across a grouped receipt before case routing. Phase three shares dated identity and permission checks with funding and intent experiments. Stop expansion if operators still need to reconstruct the arithmetic or if eligible coverage is inadequate.

## Implemented demonstration and acceptance

Synthetic USD coupon due October 10, 2026. In a single scoped plan the October 12 record shows 100 due, 90 gross, 8 withheld and 2 fees. October 13 shows 95 gross, 14 withheld and 1 fee. Independently, 90 − 8 − 2 and 95 − 14 − 1 both equal 80. Gross contributes +5, withholding −6, fees +1. Outstanding falls from 10 to 5. Compare the two payment versions and request support for the withholding change before treating the remaining claim as settled. This tests retained summaries, without asserting the advice exists.

bond-revision.ts uses exact-financial-value and signed integers at scale 28. Compare To less From even in reverse order. Outstanding movement equals expected movement less gross movement plus change in outstanding residual. A net reported one unit too low twice still shows two discrepancies. Incompatible scopes, engines, plans or captures suppress attribution. Duplicate, missing, mismatched or invalid rows remain incomplete. No posting, case resolution, execution, tax determination or change to forecast inclusion. A balanced summary cannot prove source freshness, allocation completeness or payment authenticity.

Automated synthetic checks in bond-collections.test.tsx cover the account panel, fee change, offsets, residuals, scope, precision, replay and input preservation. Focused browser run passed 292 tests. Isolated Chrome keyboard expansion at 1280 and 390 pixels showed one offset without writes. See the draft for final build and integration results. Independent human acceptance still requires representative advice, correction directions, accessibility in the full shell, and confirmation that the language cannot be mistaken for tax or cash authorization. Browser only. No WPF change.
