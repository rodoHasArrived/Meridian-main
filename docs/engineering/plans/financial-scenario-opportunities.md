# Financial Scenario Opportunity Portfolio

**Status:** draft
**Owner:** core-team
**Reviewed:** 2026-12-10
**Evidence baseline:** `origin/main` at `86f5f6e35c6281f28326c695341e28d215d7ac28`
**Governance:** Level 2; independent financial and engineering review required

This is a bounded investigation and selection record, not a second roadmap registry. It evaluates
prospective financial workflows against inspected implementation. Benefits are hypotheses unless
explicitly demonstrated; effort is relative engineering judgment, not a staffing or delivery estimate.
The [roadmap registry](../../roadmap/README.md) remains authoritative for commitments.

Meridian already has instrument repricing, account margin stress, contractual cash projections,
native-currency account forecasts, and asset/liability analysis. The best immediate opportunity is
connecting these owners to complete analytical workflows. A universal simulation engine would add
cost before resolving missing assumptions, financial coverage, or consumer integration.

S01–S04 form the selected batch. Their implementation is present in the working branch; integrated
execution and independent human review are pending at this document's evidence checkpoint. This
portfolio does not certify execution, deployment, or financial validity. Other items are proposals.
Open work in PRs #4139 and #4143 must be reconciled before subsequent financing or margin changes.

## Evidence and ownership anchors

These links identify inspected owners; an opportunity may extend them without claiming its proposed
behavior already exists.

| Key | Existing owner and relevant evidence |
| --- | --- |
| B | [BondPortfolioWorkflowServices.cs](../../../src/Meridian.Instruments/FixedIncome/BondPortfolioWorkflowServices.cs): `BondPortfolioRiskService`, accepted holdings, signed face, four baseline scenario requests; [contracts](../../../src/Meridian.Contracts/FixedIncome/BondPortfolioWorkflowDtos.cs). |
| P | [BondWorkflowService.cs](../../../src/Meridian.Instruments/FixedIncome/BondWorkflowService.cs): instrument, model and curve selection; [pricing](../../../src/Meridian.Contracts/FixedIncome/BondWorkflowPricing.cs): full cashflow repricing and spread calibration. |
| S | [BondWorkspaceSnapshotStore.cs](../../../src/Meridian.Storage/FixedIncome/BondWorkspaceSnapshotStore.cs) and [bond endpoints](../../../src/Meridian.Ui.Shared/Endpoints/LedgerEndpoints.BondWorkflows.cs): retained request/result artifacts and scoped retrieval. |
| W | [account-bond-tools.tsx](../../../src/Meridian.Ui/dashboard/src/components/meridian/account-bond-tools.tsx): actual browser bond workflow consumer. |
| M | [LinearAccountStressModel.cs](../../../src/Meridian.Risk/Scenarios/LinearAccountStressModel.cs), [scenario service](../../../src/Meridian.Risk/Scenarios/MarginStressScenarioService.cs), [run store](../../../src/Meridian.Risk/Scenarios/MarginStressRunStore.cs): linear stress, financing, reverse thresholds, source snapshots and retention. |
| C | [AccountCashForecastEngine.V2.cs](../../../src/Meridian.Instruments/AssetOperations/AccountCashForecastEngine.V2.cs), [contracts](../../../src/Meridian.Contracts/AssetOperations/AccountCashForecastDtos.cs), [evidence adapter](../../../src/Meridian.Ui.Shared/Evidence/AccountCashForecastEvidenceAdapter.cs): native balances, allocations, residuals, receipt revisions and dated FX. |
| L | [PortfolioCashLadderEngine.cs](../../../src/Meridian.Instruments/AssetOperations/PortfolioCashLadderEngine.cs): shared buckets, daily minimum calculation and `RoundCash`; [declared bonds](../../../src/Meridian.Instruments/AssetOperations/PortfolioCashLadderEngine.DeclaredBonds.cs). |
| U | [account cash forecast screen](../../../src/Meridian.Ui/dashboard/src/screens/accounting-screen.account-cash-forecasts.tsx), [preparation](../../../src/Meridian.Ui/dashboard/src/screens/accounting-screen.account-cash-forecasts.prepare.tsx), [types](../../../src/Meridian.Ui/dashboard/src/types/account-oversight.ts): existing browser cash consumers. |
| A | [AssetLiabilityAnalysisService.cs](../../../src/Meridian.Instruments/FixedIncome/AssetLiabilityAnalysisService.cs), [AssetLiabilityEngine.cs](../../../src/Meridian.Instruments/FixedIncome/AssetLiabilityEngine.cs): explicit liability profiles, discount bases, native currencies, scenario ladders and dated reserve breaches. |
| F | [ContractualCashFlowEngine.cs](../../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.cs), [exercise](../../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.Exercise.cs), [prepayment](../../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.Prepayment.cs): authoritative deterministic contractual projections. |
| O | [BlackScholesCalculator.cs](../../../src/Meridian.Backtesting.Sdk/Strategies/OptionsOverwrite/BlackScholesCalculator.cs), [GreeksSnapshot.cs](../../../src/Meridian.Contracts/Domain/Models/GreeksSnapshot.cs): strategy-specific option calculation and separately defined Greek units. |
| N | [FinancingCostReadService.cs](../../../src/Meridian.FinancialOperations/Reconciliation/Financing/FinancingCostReadService.cs), [financing contracts](../../../src/Meridian.Contracts/Workstation/FinancingCostDtos.cs): financing reconciliation evidence, distinct from hypothetical terms. |

## Independent discovery coverage

The fixed-income/economics, margin/risk and treasury/application investigations were separate source
passes. The following maps the requested A–Z lenses onto their findings. Coverage means investigation,
not implementation or independent financial certification.

| Pass | Finding and disposition |
| --- | --- |
| A — Authoring | Existing bounded inputs work; compose rate/spread shocks now, retained-baseline editing next (S01, S06). |
| B — Baseline | Accepted holdings and selected source versions exist; preserve identities and incompatible-source refusals (S02, S05). |
| C — Factors | Basis-point rate/spread inputs differ from percentage price shocks; retain domain units (S01, S26). |
| D — Fixed income | Reuse full repricing and contractual economics; do not substitute a universal duration approximation (S01). |
| E — Derivatives | Strategy-specific European call calculation is not general option stress (S20). |
| F — Credit | Spread repricing exists; default/recovery needs a distinct hypothetical event contract (S21). |
| G — Aggregation | Native currency and paired coverage determine meaningful totals (S02). |
| H — Financing | Constant-principal simple interest exists; dated payment integration is separate (S10, S13). |
| I — Collateral | Simplified maintenance is not a broker collateral agreement (S12, S27). |
| J — Liquidity | Rich native forecasts exist behind incomplete browser adoption (S07–S11). |
| K — Multi-period | Contractual schedules exist; a complete evolving capital path is a further bounded workflow (S23). |
| L — Probability | Current-portfolio calibrated simulation was not demonstrated; experiment only (S28). |
| M — History | Backtesting does not demonstrate historical factor replay on current positions (S19). |
| N — Reverse stress | Uniform linear breach solutions already exist; extend investigation controls, not the same formula (S12). |
| O — Previews | Proposed face and repayment alternatives can remain isolated drafts (S13, S17). |
| P — Mitigation | Compare explicit alternatives without claiming optimization or eliminating basis risk (S17, S18). |
| Q — Attribution | Joint effects need a visible interaction term and identical operands (S03). |
| R — Policies | Findings remain advisory evidence; no automatic execution eligibility or limit changes. |
| S — Accounting | Economic scenario losses must not create impairments, journals or financial restatements (S21). |
| T — Visualization | Native comparison tables and source inspection answer immediate questions (S02–S04, S07). |
| U — Retention | Reopening exists; historical lists, verification and concurrency deserve separate treatment (S04, S15, S16). |
| V — Validation | Versioned methodology and independent numerical fixtures precede supported-model claims (S01–S03). |
| W — Performance | No new measured scalability claim; bound scenarios, cancellation and retained work (S23, S28). |
| X — Architecture | Reuse pricing, cash, risk and retention owners; avoid competing financial state. |
| Y — Differentiation | Provider disagreement and evidence-aware coverage fit Meridian's strengths (S05, S22). |
| Z — Economics | Prefer local deterministic calculations and existing surfaces over data-heavy statistical infrastructure. |

## Opportunity portfolio

Each item states its smallest useful deliverable and rejection condition. Development/maintenance
ratings are low, medium or high relative to this portfolio. Dependencies include financial decisions,
not just code. All previews remain hypothetical and preserve authoritative records.

### S01 — Reprice combined rate and spread shocks

- **Decision:** Fixed-income investors ask whether simultaneous rate and credit deterioration produces a materially different loss.
- **Evidence and method:** B currently orchestrates separate shocks; P already supports both inputs. Add an opt-in joint full-repricing scenario with pinned model, terms, curves and quote calibration.
- **Inputs/owner:** Accepted face and currency, selected valuation evidence, rate/spread basis points; Instruments owns calculation, W consumes it.
- **Delivery/economics:** One executable joint scenario, preserving legacy four-scenario behavior. Benefit: a directly comparable combined loss. Development medium, maintenance low; dependency: compatible calibration, with explicit refusals.
- **Accept/reject:** Independent zero-coupon oracle, short sign, zero shock and missing calibration cases must pass. Reject silently substituted models, invented spreads or source drift.

### S02 — Summarize paired exposures by native currency

- **Decision:** Portfolio and risk managers ask how much of each currency's portfolio is actually modeled.
- **Evidence and method:** B has position rows; add scenario summaries using the same covered position population for baseline PV, stressed PV and change.
- **Inputs/owner:** Nullable position results and early excluded holding identities; Instruments aggregates, W explains coverage.
- **Delivery/economics:** Native-currency comparison table with counts and unmodeled rows. Benefit: usable totals without concealing unknown value. Development medium, maintenance low; conservative source-completeness flags may understate usable subsets.
- **Accept/reject:** Mixed currencies stay separate; wholly unavailable groups remain null; early exclusions prevent completeness claims. Reject zero-filled unknowns or subtraction across different populations.

### S03 — Explain rate, spread and interaction contributions

- **Decision:** Analysts ask why the combined loss differs from adding individual losses.
- **Evidence and method:** Reuse B/P results: rate effect = `Pr-P0`, spread effect = `Ps-P0`, interaction = `Prs-Pr-Ps+P0`.
- **Inputs/owner:** Four compatible PV operands per position; Instruments owns arithmetic, W exposes the reconciliation.
- **Delivery/economics:** Position and native summary attribution with a named methodology. Benefit: transparent nonlinear residual. Development low, maintenance low; four operands and one common covered population are mandatory.
- **Accept/reject:** Contributions sum to combined change, including a nonzero independently calculated interaction. Reject causal interpretation, invented attribution for missing operands or mixed-population totals.

### S04 — Inspect retained assumptions alongside results

- **Decision:** Investors and reviewers ask exactly which assumptions generated an earlier result.
- **Evidence and method:** S already retains request/result artifacts. W should reopen the retained result and display effective shocks, model identity, source cutoff and warnings.
- **Inputs/owner:** Existing retained snapshot and scope authorization; Storage preserves bytes, application surfaces interpret them.
- **Delivery/economics:** Run/open/inspect workflow with current inputs clearly distinguished from retained assumptions. Benefit: reviewable analysis without a new persistence framework. Development medium, maintenance low; legacy snapshots lack new optional fields.
- **Accept/reject:** Editing current controls cannot relabel an old result; old snapshots remain readable. Reject claims that retrieval alone proves independent offline replay.

### S05 — Separate source quality from model coverage

- **Decision:** Risk reviewers ask whether a complete linear calculation rests on incomplete or inconsistent account evidence.
- **Evidence and method:** M classifies positions and hashes provider snapshots. Add source completeness, timestamp and reconciliation findings as a separate dimension from supported-model coverage.
- **Inputs/owner:** Reported equity, positions, loan, timestamps and provider exceptions; Risk consumes reconciliation evidence.
- **Delivery/economics:** Two explicit status fields plus drill-down warnings. Benefit: expose financially consequential missing inputs. Development medium, maintenance medium; provider evidence schemas vary and #4143 overlaps presentation work.
- **Accept/reject:** An arithmetically complete result can remain source-qualified. Reject recomputing authoritative equity or treating a freshness badge as financial completeness.

### S06 — Edit scenarios against a retained baseline

- **Decision:** Portfolio managers ask whether an outcome changed because of assumptions or new financial evidence.
- **Evidence and method:** M/S retain baselines and results; create a new run that references unchanged retained inputs while revising only scenario assumptions.
- **Inputs/owner:** Retained baseline, compatible model version, scenario revision; existing Risk/Instruments orchestration and stores.
- **Delivery/economics:** Compare two assumptions on one explicit baseline. Benefit: controlled counterfactual comparison. Development medium, maintenance medium; retained evidence must support actual rerun, not merely display.
- **Accept/reject:** New source observations do not enter the comparison; unsupported historical versions fail clearly. Reject silently falling back to current holdings or changing retained results.

### S07 — Expose native cash ladders and residual evidence

- **Decision:** Treasury and accounting users ask which currency has a funding shortfall and which receipts remain unmatched.
- **Evidence and method:** C already supports `CurrencyLadders`, `PaymentAllocations`, `ReceiptRevisions` and `Residuals`; U still emphasizes aggregate preparation/display.
- **Inputs/owner:** Accepted opening/closing balances, allocations and dated FX; reuse the existing forecast engine, service and evidence adapter.
- **Delivery/economics:** Native-currency panels with allocation/residual inspection. Benefit: make existing financial evidence usable. Development medium, maintenance low; UI must preserve confirmed/projected distinctions.
- **Accept/reject:** USD surplus cannot conceal EUR shortage; gross/net deductions reconcile. Reject a replacement forecast engine or invented conversion rates.

### S08 — Preserve versioned currency minor units

- **Decision:** Treasury users ask whether native balances and payment forecasts preserve valid currency precision.
- **Evidence and method:** C validates currency-specific precision; L's shared `RoundCash` uses two decimals. This is an unexecuted compatibility concern, not a confirmed runtime defect.
- **Inputs/owner:** Currency conventions and calculation version; AssetOperations owns a versioned rounding policy reused throughout buckets.
- **Delivery/economics:** First reproduce KWD `1.234 + 0.001 = 1.235`, then correct a new version if needed. Benefit: avoid silent amount distortion. Development medium, maintenance medium; historical artifacts require unchanged interpretation.
- **Accept/reject:** Independent zero/two/three-decimal fixtures and old-version goldens. Reject broad rounding changes without reproduction or compatible versioning.

### S09 — Model hypothetical receipt delays separately

- **Decision:** Treasury asks whether obligations can be met if an expected coupon arrives late or not at all.
- **Evidence and method:** C's receipt revisions represent evidenced changes. Add a distinct hypothetical overlay moving or omitting projected cash, retaining original due dates.
- **Inputs/owner:** Retained expectation, delay/omission assumption and native cash; AssetOperations reuses forecast contributions.
- **Delivery/economics:** One delayed-receipt alternative and comparative funding timeline. Benefit: contingent funding planning. Development medium, maintenance low; assumptions must never masquerade as accepted operational evidence.
- **Accept/reject:** A delayed inflow creates the independently expected temporary gap; original evidence stays unchanged. Reject using revised-evidence commands to author hypothetical events.

### S10 — Place financing expenses on payment dates

- **Decision:** Treasury and financing specialists ask when borrowing cost creates a cash requirement.
- **Evidence and method:** M calculates horizon simple interest; N retains financing evidence. Adapt supported contractual payment schedules into cash forecast obligations.
- **Inputs/owner:** Principal, rate basis, accrual interval, due date, fees and currency; financing owns terms, AssetOperations consumes dated amounts.
- **Delivery/economics:** One fixed-principal facility's interest and repayment schedule. Benefit: connect financing sensitivity to liquidity. Development medium, maintenance medium; avoid overlap with #4139 opening-principal fee work.
- **Accept/reject:** Constant 200,000 principal at 5%/7.5% gives annual 10,000/15,000 before fees. Reject guessed cash dates or duplicate expense/repayment recognition.

### S11 — Reveal shared cash-ladder trough amounts and dates

- **Decision:** Operations asks when a weekly bucket needs funding even if its closing balance recovers.
- **Evidence and method:** L's `BuildBuckets` already detects an intra-bucket daily minimum but emits a breach boolean without its amount/date. A already has dated reserve breaches after #4142.
- **Inputs/owner:** Daily contributions, opening balance and threshold; AssetOperations extends the shared ladder contract.
- **Delivery/economics:** Minimum balance/date and contributing flows per bucket. Benefit: actionable timing. Development low, maintenance low; same-day flows remain netted because timestamps are unavailable.
- **Accept/reject:** Early outflow/later inflow exposes the correct trough; ties follow a documented rule. Reject duplicating ALM's completed work or asserting intraday settlement ordering.

### S12 — Explore margin curves and issuer-specific reverse thresholds

> **Status (2026-12-15):** per-scenario minimum deposit and pro-rata long-reduction cures delivered in [margin stress cures and proposals](margin-stress-cure-and-proposals.md); the shock curve and issuer-group threshold remain open.

- **Decision:** Risk managers ask which concentration causes modeled maintenance pressure first.
- **Evidence and method:** M already solves uniform linear reverse stress. Reuse its evaluator for a bounded shock curve and one explicitly mapped issuer group.
- **Inputs/owner:** Supported positions, maintenance assumptions, issuer mapping and search bounds; Risk owns thresholds.
- **Delivery/economics:** Read-only curve plus a bounded issuer threshold. Benefit: more targeted investigation. Development medium, maintenance medium; mappings and nonmonotonic outcomes need explicit handling.
- **Accept/reject:** Uniform special cases match the existing exact solution; unavailable/nonunique results remain distinguishable. Reject presenting modeled crossings as confirmed broker liquidation levels.

### S13 — Compare a hypothetical cash-funded repayment

> **Status (2026-12-15):** generalised into named margin-stress proposals (deposit, withdrawal, reduction, addition) in [margin stress cures and proposals](margin-stress-cure-and-proposals.md); repayment from existing cash and native cash-ladder effects remain open.

- **Decision:** Financing users ask whether reducing borrowing improves resilience after consuming available cash.
- **Evidence and method:** M has loan/equity/financing quantities; C distinguishes native cash. Create an isolated alternative that reduces cash and principal by the same amount.
- **Inputs/owner:** Unrestricted cash, loan currency, repayment constraints and fees; financing validates economics, Risk compares scenarios.
- **Delivery/economics:** One repayment amount with before/after headroom, cost and liquidity. Benefit: expose the funding tradeoff. Development medium, maintenance medium; contractual permissions remain external facts.
- **Accept/reject:** Principal and cash both fall; equity is unchanged before fees. Reject negative available cash, restricted collateral use or any repayment instruction.

### S14 — Admit stress exposures through instrument eligibility

- **Decision:** Risk architects ask which positions are economically compatible with a linear model.
- **Evidence and method:** M documents absent asset-class evidence and symbol-based option treatment. Consume governed Security Master economics instead of expanding heuristics.
- **Inputs/owner:** Canonical instrument/revision, contract multiplier, value currency and model capabilities; instrument owners classify, Risk applies support rules.
- **Delivery/economics:** Explicit eligible/unsupported classification for a bounded family set. Benefit: prevent false economic comparability. Development high, maintenance medium; unresolved identifiers must remain visible.
- **Accept/reject:** A derivative notional is never used as a direct value or loan. Reject inventing security economics from ticker patterns or overriding source truth.

### S15 — Browse and verify retained bond-risk history

- **Decision:** Auditors and portfolio managers ask which retained runs differ and whether their evidence remains inspectable.
- **Evidence and method:** S supports retention and retrieval; add scoped listing, comparison metadata and integrity verification without replacing artifacts.
- **Inputs/owner:** Run identity, baseline inputs, methodology, content hashes and access scope; existing Storage/application owners.
- **Delivery/economics:** Run history and a verification report distinguishing byte integrity, source availability and reproducibility. Benefit: durable analytical evidence. Development medium, maintenance medium; older snapshots may have incomplete manifests.
- **Accept/reject:** Tampering and inaccessible evidence are explicit; old artifacts remain readable. Reject a single “verified” badge that conflates these distinct assurances.

### S16 — Enforce atomic no-overwrite margin retention

- **Decision:** Operators ask whether concurrent saves can replace a supposedly immutable stress run.
- **Evidence and method:** M's `MarginStressRunStore.SaveAsync` checks `File.Exists` before delegating to `AtomicFileWriter`. Validate concurrent collision behavior, then use an atomic create/no-replace publication contract if required.
- **Inputs/owner:** Run ID, bytes and cancellation; Risk's existing store and Storage filesystem utility.
- **Delivery/economics:** Collision regression and bounded retention hardening. Benefit: trustworthy historical artifacts. Development low, maintenance low; the observed sequence is a concern pending execution, not a reproduced data-loss claim.
- **Accept/reject:** Exactly one competing save succeeds; winner bytes survive. Reject broad storage rewrites or altered existing run identities.

### S17 — Preview proposed bond-face alternatives

- **Decision:** Portfolio managers ask how reducing duration exposure changes the same adverse scenarios.
- **Evidence and method:** B/P price signed face under retained economics. Evaluate a proposed quantity overlay against the identical baseline and shock set.
- **Inputs/owner:** Current holdings, proposed face, price assumptions and optional transaction costs; Instruments owns valuation, portfolio state remains read-only.
- **Delivery/economics:** Current/proposed native-currency comparison with explicit financing/cash exclusions. Benefit: pre-order investigation. Development medium, maintenance medium; a financially complete purchase preview also needs settlement funding.
- **Accept/reject:** Linear supported face changes scale PV correctly; source holdings remain unchanged. Reject equating valuation improvement with an executable recommendation or affordable trade.

### S18 — Carry exercise and prepayment alternatives into ALM

- **Decision:** Fixed-income and liability managers ask how early principal return changes funding timing.
- **Evidence and method:** F already models explicit exercise/prepayment assumptions; A consumes contractual asset cashflows and liability profiles.
- **Inputs/owner:** Supported instrument terms, exercise dates, declared prepayment parameters and retained liabilities; contractual owner projects, ALM aggregates.
- **Delivery/economics:** Compare one supported early-redemption path with contractual base cashflows. Benefit: reveal liquidity and duration interaction. Development medium, maintenance medium; reinvestment assumptions require separate disclosure.
- **Accept/reject:** Principal is returned once and future coupons change consistently. Reject probabilistic exercise claims from deterministic rules or duplicate cashflow calculation inside ALM.

### S19 — Replay historical factor movements on current positions

- **Decision:** Investors ask how today's exposures respond to a documented past market movement.
- **Evidence and method:** P has typed shocks; historical strategy backtesting is a separate capability. Map retained historical factor endpoints to current economic exposures.
- **Inputs/owner:** Comparable dates, rate/spread/price units, observation provenance and mapping; research selects factors, financial owners reprice.
- **Delivery/economics:** One named event with explicit missing-factor coverage. Benefit: interpretable historical context. Development high, maintenance medium; data rights, curve comparability and survivorship matter.
- **Accept/reject:** Historical changes reproduce independently; missing histories refuse affected calculations. Reject manufactured observations or implying the current portfolio existed during the event.

### S20 — Stress a bounded European option family

- **Decision:** Option holders ask how price and volatility moves alter nonlinear exposure.
- **Evidence and method:** O contains a strategy-specific European call model; adapt only compatible contracts, normalizing vega units and multipliers.
- **Inputs/owner:** Exercise style, underlying, strike, maturity, rates, dividends and volatility assumptions; pricing owns value, Risk aggregates.
- **Delivery/economics:** One fully specified European call scenario with standalone oracle. Benefit: expose gamma/volatility effects. Development high, maintenance medium; American exercise and unsupported dividends must be refused.
- **Accept/reject:** Zero-time payoff, monotonicity and independently calculated prices pass. Reject treating existing strategy calculations as comprehensive derivative support or substituting notional for PV.

### S21 — Model default and recovery without accounting entries

- **Decision:** Credit analysts ask how a missed payment and delayed recovery change hypothetical value and liquidity.
- **Evidence and method:** P's spread changes are market repricing; F's contractual schedule supplies identifiable obligations for a distinct credit-event overlay.
- **Inputs/owner:** Affected issuer/obligation, default date, recovery basis, amount and timing; credit scenario orchestration consumes contractual facts.
- **Delivery/economics:** One explicit omitted payment and recovery scenario. Benefit: separate market loss from contractual deterioration. Development high, maintenance medium; legal seniority and accounting consequences are unresolved inputs.
- **Accept/reject:** Recovery never duplicates principal or coupons; actual ledger remains unchanged. Reject automatic impairment classification or an undisclosed recovery assumption.

### S22 — Compare provider-sensitive baseline outcomes

- **Decision:** Analysts ask whether materially different providers change the apparent stress vulnerability.
- **Evidence and method:** M/S retain source identity; Meridian's reconciliation architecture supplies a differentiation hypothesis. Compare compatible alternative observations under one scenario.
- **Inputs/owner:** Provider observations with units, times, instrument revisions and quality findings; reconciliation owns evidence, scenario owners reprice separately.
- **Delivery/economics:** Two explicitly labeled baselines and explained result differences. Benefit: reveal sensitivity to data selection. Development medium, maintenance medium; conflicting semantics cannot be averaged away.
- **Accept/reject:** Baseline difference and scenario effect remain distinct; incompatible observations are rejected. Reject invented probabilities or labeling the result range a statistical confidence interval.

### S23 — Project a bounded deterministic capital path

- **Decision:** Treasury and portfolio managers ask when sequential market changes and obligations exhaust modeled capital.
- **Evidence and method:** F/C/A already provide dated projections; orchestrate a small sequence of explicit period-end states and cash movements.
- **Inputs/owner:** Retained opening state, dated shocks, contractual flows, financing terms and reinvestment policy; existing domain owners calculate each component.
- **Delivery/economics:** Three-period path with a reconciliation per period. Benefit: temporal resilience insight. Development high, maintenance high; settlement ordering and changing principal require explicit contracts.
- **Accept/reject:** Cash and value changes reconcile without double counting; cancellation retains no completed-run claim. Reject a new authoritative portfolio engine or undocumented automatic rebalancing.

### S24 — Expose supported scenarios in WPF

- **Decision:** Desktop users ask the same prospective questions supported by the browser without exporting holdings.
- **Evidence and method:** W and shared endpoints provide reusable financial contracts; desktop has existing financial read services and contractual projection consumers.
- **Inputs/owner:** Existing request/result DTOs, access scope and cancellation; WPF owns presentation only.
- **Delivery/economics:** A desktop comparison and retained-result inspector for the selected bond batch. Benefit: analytical parity. Development medium, maintenance medium; Windows validation and accessibility add recurring surface cost.
- **Accept/reject:** Same retained run yields identical values/coverage in both surfaces. Reject duplicating formulas or adding controls before an actual consumer workflow is testable.

### S25 — Stress explicit liability payment assumptions

- **Decision:** Liability and treasury users ask how accelerating obligations affects the asset funding ladder.
- **Evidence and method:** A already accepts declared liability profiles and evaluates dated breaches. Add a clearly hypothetical timing/amount overlay rather than generating actuarial liabilities.
- **Inputs/owner:** Retained external liability profile, signed amount/date adjustments and currency; liability provider owns facts, ALM owns comparison.
- **Delivery/economics:** One accelerated-payment alternative against unchanged assets. Benefit: investigate funding mismatch. Development medium, maintenance low; contractual versus behavioral assumptions must remain visible.
- **Accept/reject:** Exact dates and total amounts reconcile; original profile persists. Reject invented mortality, lapse or reserve methods and any accounting reserve restatement.

### S26 — Compare currency shocks across assets and debt

- **Decision:** Multi-currency investors ask whether a foreign asset and foreign borrowing offset under an exchange-rate shock.
- **Evidence and method:** C supports explicit dated conversions; M currently refuses foreign-position headroom without FX assumptions. Use typed native amounts and declared reporting conversions.
- **Inputs/owner:** Native assets, liabilities, baseline FX, shock direction and date; valuation/financing own native quantities, Risk owns scenario aggregation.
- **Delivery/economics:** One currency pair with separately displayed asset/debt contributions. Benefit: expose net currency sensitivity. Development high, maintenance medium; currency labels alone do not establish value basis.
- **Accept/reject:** A matched native asset/liability offsets under identical conversion assumptions. Reject mixing already-converted values or silently assuming transfer/hedge availability.

### S27 — Stress eligible collateral and explicit haircuts

- **Decision:** Financing specialists ask whether eligible collateral still covers an obligation after price declines and haircut changes.
- **Evidence and method:** M's maintenance model is not a collateral agreement. Add a bounded calculator consuming retained eligibility, encumbrance and contractual haircut evidence.
- **Inputs/owner:** Collateral scope, restrictions, price, haircut, secured obligation and currency; financing owns eligibility, Risk evaluates alternatives.
- **Delivery/economics:** One facility's stressed collateral surplus/shortfall. Benefit: identify funding pressure separately from portfolio equity. Development high, maintenance high; agreement-specific rules may dominate implementation cost.
- **Accept/reject:** Restricted/ineligible assets contribute no available collateral; missing terms stay unavailable. Reject guessed broker rules, shared-collateral double counting or automatic movements.

### S28 — Experiment with reproducible outcome distributions

- **Decision:** Quantitative researchers ask how assumed factor uncertainty changes a bounded portfolio outcome distribution.
- **Evidence and method:** No inspected current-portfolio workflow demonstrated calibrated probabilistic simulation. Prototype historical resampling or an explicitly parameterized factor model outside production decision authority.
- **Inputs/owner:** Validated observations, sampling model, correlations, seed and retained parameter version; research owns statistics, domain owners value paths.
- **Delivery/economics:** A small research artifact with convergence and known-distribution tests. Benefit remains exploratory. Development high, maintenance high; data quality and calibration dominate.
- **Accept/reject:** Repeated seeds reproduce results and statistical properties meet independent tolerances. Reject invented correlations, forecast claims or infrastructure investment without incremental decision value over deterministic stress.

## Ranked strategic priorities

Ranking considers financial correctness, decision usefulness, financing/liquidity relevance,
explainability, reproducibility, reuse, differentiation and maintenance. It is qualitative: numerical
scores would imply precision unsupported by user research or measured development costs. Strategic
importance and implementation sequence differ where authoritative inputs are missing.

| Rank / timing | Recommendation | Rationale, tradeoff and acceptance gate |
| --- | --- | --- |
| 1 — Now | Complete joint bond stress, paired coverage, interaction and retained inspection (S01–S04). | High-confidence reuse and independent numeric validation; narrow instrument scope. Accept only an integrated run/reopen workflow with missingness and compatibility tests. Implementation present; execution certification pending. |
| 2 — Next | Expose native cash evidence and resolve precision/timing questions (S07–S11). | Strong liquidity usefulness with substantial backend reuse. Reproduce the rounding concern first; native shortfalls, allocations and original versus hypothetical dates must remain explicit. |
| 3 — Next | Strengthen stress baseline meaning and retained comparisons (S05, S06, S14). | Essential for defensible risk interpretation; Security Master integration costs more than UI labels. Require independent source/model coverage and unchanged-baseline comparison. Coordinate with #4143. |
| 4 — Next | Harden and investigate retained analytical evidence (S15, S16). | Low financial-model risk and high audit value. Keep storage changes small; concurrent collision, scope and tamper cases must pass before stronger integrity claims. |
| 5 — Later | Compare bounded mitigation and liability alternatives (S13, S17, S18, S25). | High decision value across financing and ALM, but cash/terms completeness matters. Accept reconciled before/after economics with no authoritative mutations or transaction commands. |
| 6 — Later | Map historical factors and provider alternatives (S19, S22, then S26). | Differentiates Meridian through evidence and cross-provider transparency. Data compatibility is the main cost. Require provenance and refusal of incompatible mappings; do not present intervals as probabilities. |
| 7 — Experiment | Establish a bounded distribution research workflow (S28). | Potential analytical flexibility, presently lower confidence and highest calibration burden. Proceed only after deterministic workflows prove insufficient and independent statistical acceptance criteria exist. |

**Leave unchanged:** instrument pricing and contractual cashflow ownership, accepted portfolio and
accounting records, declared ALM liability sources, backtesting's historical strategy purpose,
informational scenario authority, and separately governed execution. Preserve existing valid
four-scenario API behavior. Do not rebuild dated ALM reserve breaches already implemented in #4142.

## Rejections, dependencies and development economics

The immediate batch rejects a universal scenario engine, universal percentage repricing, blanket
duration approximations, a new portfolio ledger, and automatic scenario-triggered actions. These
would create competing truth or unsupported economic assumptions. General scenario libraries and
optimization should follow proven bounded consumers, rather than become prerequisites for them.

Derivative, default, collateral and multi-period proposals remain valuable but depend on explicit
economic contracts and independent validation. Currency precision and atomic no-overwrite proposals
require executable reproductions before changing shared behavior. WPF parity follows a stable shared
contract. None of these deferrals means deterministic expansion is prohibited by older roadmap text.

Self-hosted deployment favors retained JSON artifacts, existing .NET services, bounded scenario
counts and deterministic local computations. No measured productivity savings, investment returns,
risk reductions or performance improvements are claimed. The next coherent batch is native cash
forecast adoption: S07, a validated/versioned S08 if reproduced, S09 and S11; S10 joins only when
financing payment dates and fee scope are authoritative.

## Primary-source benchmarks

- [Basel Committee stress testing principles](https://www.bis.org/publications/201810-guidelines-stress-testing-principles): the useful benchmark is explicit purpose, governance, methodology, resources and documentation. Meridian can apply proportionate evidence and review practices without constructing an institutional model-risk program. This comparison does not assert that bank supervisory requirements apply to Meridian or its users.
- [Federal Reserve scenario design framework](https://www.federalreserve.gov/frrs/regulations/appendix-a-policy-statement-on-the-scenario-design-framework-for-stress-testing.htm): hypothetical stress paths are distinguished from forecasts. Meridian should preserve that distinction in labels and retained assumptions. Adopting the terminology does not validate a scenario, predict its probability or import the framework's regulatory obligations.
- [QuantLib cashflow analysis source](https://github.com/lballabio/QuantLib/blob/master/ql/cashflows/cashflows.hpp): the public API distinguishes present value, yield, duration, convexity and spread calculations with explicit day-count, compounding and date inputs. This supports retaining Meridian's calculation-specific contracts. It is a methodological comparison, not an instruction to add a new library dependency or a claim that the implementations are equivalent.
