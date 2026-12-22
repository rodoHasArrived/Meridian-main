# Analytics, contracts, optimization and risk acquisition passes

**Status:** source investigation complete; implementation and validation status are owned by the parent assessment.

**Owner:** Strategy Analytics / Instrument Economics

**Reviewed:** 2026-12-20 (America/Phoenix)

**Meridian baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`

**Scope:** independent passes A, B, C, F, H and O; relevant S/T findings. This lane added a synthetic measurement probe and independently reviewed the selected batch; it did not change production financial code or perform live financial operations.

## Decision supported by this investigation

The strongest bounded implementation is a scenario-tail-loss allocation workflow using Meridian's **existing HiGHS integration**. Meridian already acquired native LP/MIP/convex-QP solving, QLNet fixed-bond verification and Math.NET eigendecomposition. Acquiring those capabilities again would duplicate current code. A CVaR allocation workflow fills a different, source-confirmed gap while retaining the current optimization, cancellation, status, provenance and independent verification boundaries.

Actual upstream reuse is the unmodified `Highs.Native` solver and official wrapper. Riskfolio and PyPortfolioOpt informed the financial formulation and failure-case review. No Riskfolio, PyPortfolioOpt or CVXPY source is copied, and no Python runtime is required for this selected slice. The distinction matters: original Meridian code expresses the financial model, while mature upstream code solves it.

The next native financial verification opportunity is QLNet floating-coupon comparison. The next cross-language opportunity is the newly identified **Fineract embeddable progressive-loan schedule generator**, subject to proving a manageable dependency bundle. ACTUS remains useful as a specification and vocabulary, but its event-service wrapper does not establish access to the required core source or license.

## Evidence method and boundaries

The 24 records in [analytics-candidates.json](analytics-candidates.json) retain exact repository snapshots, source/test/license/package paths, source blob identifiers, observed maintenance dates, dependencies, integration choices, validation requirements and estimated effort. [analytics-opportunities.json](analytics-opportunities.json) contains 20 scored proposals with simpler competing alternatives.

Repository metadata and files were read through the GitHub connector. Canonical repository moves were resolved using GitHub's stable repository IDs where the initial URL returned a redirect:

| Original lead | Canonical repository observed |
| --- | --- |
| OpenGamma/Strata | [tradingtechnologies/Strata](https://github.com/tradingtechnologies/Strata) |
| domokane/FinancePy | [FinancePy-Org/FinancePy](https://github.com/FinancePy-Org/FinancePy) |
| robertmartin8/PyPortfolioOpt | [PyPortfolio/PyPortfolioOpt](https://github.com/PyPortfolio/PyPortfolioOpt) |

Source/API/test inspection is not test execution. This lane did not build upstream projects, benchmark them, resolve every deferred transitive dependency, or complete a vulnerability-history audit for every discovery candidate. The selected package's actual restore, provenance, vulnerability/license checks and integration tests belong to the implementation validation record.

Two candidates deliberately have a lower evidence depth. Rateslib was screened using its exact license, package metadata and official site; its financial code was not assessed for incorporation. The ISDA C archive was not downloaded because the official site requires license acceptance and an email. No acceptance, registration or alternative download route was used. Those limits are explicit in the register, not disguised as completed source review.

Effort and development-acceleration numbers are engineering judgments for the **bounded component described**, not measured productivity gains or estimates for reproducing an entire upstream ecosystem.

## Current Meridian capability baseline

| Inspected implementation | What current source establishes | Consequence for acquisition |
| --- | --- | --- |
| [OptimizationEngine](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/OptimizationEngine.cs), [SolutionVerifier](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/SolutionVerifier.cs), [ContinuousOptimality](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/ContinuousOptimality.cs) | Explicit optimal/infeasible/unbounded/invalid/unavailable/failed/cancelled outcomes; published solutions require structural, primal, objective and applicable continuous dual checks. | Reuse this seam. Do not add a competing solver framework. |
| [MinimumVariancePortfolio](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/Portfolio/MinimumVariancePortfolio.cs), [CashFlowMatchingOptimizer](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/CashFlowMatching/CashFlowMatchingOptimizer.cs), [LotReliefOptimizer](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/LotRelief/LotReliefOptimizer.cs) | Three concrete financial workflows already exist: variance allocation, dated-liability funding and tax-aware disposal selection. | CVaR is an incremental financial workflow. A generic optimization foundation is already implemented. |
| [QuadraticMatrixAnalysis](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Optimization/QuadraticMatrixAnalysis.cs) | Managed Math.NET eigendecomposition supports scale-aware matrix admission, with residual/orthogonality evidence. | Do not propose Math.NET installation as new functionality. |
| [QlNetBondPricingCheck](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Instruments/FixedIncome/Verification/QlNetBondPricingCheck.cs) and [QlNetBondScheduleCheck](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Instruments/FixedIncome/Verification/QlNetBondScheduleCheck.cs) | Independent discount/yield comparison and declared-term fixed/zero schedules, with measure-specific tolerances and explicit noncomparable cases. | Prioritize additional supported economics and meaningful mismatch explanations over another fixed-bond adapter. |
| [FinancialArrangementBuilder](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementBuilder.cs) | Shared contractual cash-flow engine, explicit rate units, typed templates and unsupported combinations; pure calculation with no ledger effects. | A generalized contract engine is already present. ACTUS should be a crosswalk/oracle lead, not justification to replace it. |
| [ServicingSchedule](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.FSharp.DirectLending.Aggregates/ServicingSchedule.fs) | Anchored reset/PIK dates and deterministic date rules; business lookback currently counts weekdays without a holiday calendar. | A precise calendar-conformance opportunity exists; do not broadly claim all lending schedules are absent. |
| [LoanAccountingProjector](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Application/DirectLending/LoanAccountingProjector.cs) | Loan events map into governed journal writes using current accounting policy and explicit currency. | External projected events must never acquire posting authority. |
| [LinearAccountStressModel](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Risk/Scenarios/LinearAccountStressModel.cs) and [SwapProjectionService](https://github.com/rodoHasArrived/Meridian-main/blob/ead94e5918cab13d6f59a82480c7d6f9a6380a7e/src/Meridian.Instruments/Derivatives/SwapProjectionService.cs) | Bounded account stress and canonical swap reference projection are established in the inspected lanes. | ORE/finmath exposure modeling would be an additional analytical service, not a new source of positions or netting authority. |

The inspected contracts and optimization projects target `net10.0`. QLNet, Math.NET and HiGHS are centrally pinned; native availability is already optional. The browser and WPF remain consumers of shared services. QuantScript is an existing, practical first surface for a bounded research allocation workflow.

## Pass A — Institutional instrument analytics

This pass compared current Meridian price/schedule checks to actual upstream bond and derivative implementations before considering cross-domain combinations.

[QLNet BondFunctions](https://github.com/amaggiulli/QLNet/blob/d43938fb047f03d425f0a2ba64ebf0ca472ca237/src/QLNet/Pricingengines/Bond/BondFunctions.cs) derives dirty price from discounted cash flows, scales values by current notional, converts clean price using accrued interest and delegates yield solving with explicit conventions. [FloatingRateBond](https://github.com/amaggiulli/QLNet/blob/d43938fb047f03d425f0a2ba64ebf0ca472ca237/src/QLNet/Instruments/Bonds/FloatingRateBond.cs) builds an Ibor leg; [IborCoupon](https://github.com/amaggiulli/QLNet/blob/d43938fb047f03d425f0a2ba64ebf0ca472ca237/src/QLNet/Cashflows/IborCoupon.cs) supplies index-fixing behavior. [Upstream bond tests](https://github.com/amaggiulli/QLNet/blob/d43938fb047f03d425f0a2ba64ebf0ca472ca237/tests/QLNet.Tests/T_Bonds.cs) include fixed, zero and floating cases. These are reusable implementations rather than marketing claims.

The integration gap is bounded: current `QlNetBondScheduleCheck` says it supports fixed/zero instruments and excludes exercise scenarios. A floating verifier needs explicit past fixings, forward curves, index identity, gearing/spread, calendars, payment delay, cap/floor interpretation and supported stub rules. Past observed fixings cannot be replaced by projected forwards. No default index or currency may fill missing governed terms.

QuantLib's [native bond functions](https://github.com/lballabio/QuantLib/blob/e367902384c1ea027859e8d4d117c7defb54101b/ql/pricingengines/bond/bondfunctions.cpp) and [bond tests](https://github.com/lballabio/QuantLib/blob/e367902384c1ea027859e8d4d117c7defb54101b/test-suite/bonds.cpp) offer a larger C++ model environment, but much of the simple bond path is shared in lineage with QLNet. Agreement between a port and its origin is useful implementation evidence; it is not complete independence of the financial model. An advanced model worker should only follow a demonstrated gap beyond the native package.

Strata's [bond pricer](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/bond/DiscountingFixedCouponBondProductPricer.java) and [CDS pricer](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/credit/IsdaCdsProductPricer.java) provide a different Java model family. The CDS [tests](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/test/java/com/opengamma/strata/pricer/credit/IsdaCdsProductPricerTest.java) cover accrued-on-default formula variants and sensitivities. Adoption needs a narrow typed JVM interface and retained discount/survival/recovery inputs.

FinancePy's [Bond implementation](https://github.com/FinancePy-Org/FinancePy/blob/43fd1893b2d614c9846c96dc20e8ba196970a9d7/financepy/products/bonds/bond.py) demonstrates why names require source inspection. Its `dirty_price_from_oas` method applies a spread discount factor to the existing bond cash flows; that method alone does not establish callable-bond optionality modeling. Its yield routine brackets a stated range and has explicit nonconvergence behavior. Meridian must retain precise model semantics and reject nonfinite output rather than present a label as proof of capability. GPL licensing and the additional scientific runtime lower first-batch readiness.

**Pass conclusion:** extend the current native verification service for a supported floating slice; defer advanced valuation workers until their input/model contracts are ready. Analytical valuation and independent checks remain separate from accounting valuation and approval.

## Pass B — Financial contract lifecycle

The existing FinancialArrangement builder and shared cash-flow engine already cover the architectural role of generalized contract definitions. The opportunity is consistent interchange and independent event comparison, not a replacement system.

The [ACTUS event wrapper](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/src/main/java/org/actus/webapp/controllers/EventController.java) parses terms, invokes `ContractType.schedule` and `ContractType.apply`, and returns per-contract batch failures. Its [build manifest](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/build.gradle.kts) requires Java 17, Spring Boot 3.3.1 and `org.actus:actus-core:1.1.0`, using Maven Central and Maven Local. The public `actusfrf/actus-core` endpoint returned 404 during inspection. The wrapper's Apache license cannot establish the license of that unseen core artifact.

The wrapper also exposes assumptions that an adapter must replace with explicit inputs: if no termination, maturity, amortization or settlement date exists, it chooses the current local date plus five years. Risk-factor values are divided by a supplied base. An adapter must require a bounded projection horizon and nonzero base, specify input availability, and refuse missing factors. A nondeterministic horizon cannot underwrite replayable financial evidence.

The [ACTUS terms dictionary](https://github.com/actusfrf/actus-dictionary/blob/356f7663f26091105cc4fef4ae3496942dcf0ebf/actus-dictionary-terms.json), [technical specification](https://github.com/actusfrf/actus-techspecs/blob/94ef09e4992f79d573f84f41d8480f557365870e/actus-techspecs.tex) and [PAM reference fixtures](https://github.com/actusfrf/actus-tests/blob/f7a8064872b69db1f0beabac771c99dc3ce0c397/tests/actus-tests-pam.json) are available independently under CC-BY-SA-4.0. They can inform a versioned PAM/LAM/ANN crosswalk, but copied/derived distributed material needs explicit attribution and ShareAlike review. A new implementation inspired by the specification would not be described as upstream code reuse.

**Pass conclusion:** keep current contract authority and typed terms. Build a bounded vocabulary/interchange crosswalk only when demanded by a concrete integration; defer the ACTUS core engine until exact source, artifact and rights are available. Projected contractual events, observed external events and authorized journals remain separate records.

## Pass C — Universal financial optimization

This pass establishes a reuse extension, not a new universal framework. Meridian already has a reviewed HiGHS-backed engine and concrete financial models. OR-Tools would duplicate LP/MIP capability unless CP-SAT scheduling is specifically required. CVXPY adds Python canonicalization and solver orchestration; OSQP and Clarabel are more valuable as optional independent/conic engines than as extra defaults.

The selected [HiGHS C# wrapper](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs) exposes model passing, native solve, status and primal/dual extraction, plus cooperative cancellation. [LP solver tests](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/check/TestLpSolvers.cpp) cover dual objectives and solver cases; [C# cancellation tests](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/check/TestCSharpCancellation.cs) exercise interruption. The [actual package template](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/nuget/Highs.csproj.in) identifies `Highs.Native`, MIT and `netstandard2.0`. The adjacent legacy `Highs.csproj` is not the production package identity. The inspected package source commit is `ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da`; the root implementation lane verifies the restored NuGet provenance.

This is an upstream capability statement. Meridian's current `HighsOptimizationBackend.Run` calls the parameterless `solver.run()` and does not propagate cancellation during native execution. Its time limit bounds the solve, and cancellation checks discard a completed result. Reusing the upstream token overload is a separate follow-up opportunity, OP-ANA-20; the selected CVaR batch preserves the existing adapter boundary.

### CVaR semantics grounded in two upstream implementations

[Riskfolio Portfolio](https://github.com/dcajasn/Riskfolio-Lib/blob/344b899eb72e5636330647f08e3c5d88a8f71a84/riskfolio/src/Portfolio.py) uses **alpha as tail probability**, normally 0.05. [PyPortfolioOpt EfficientCVaR](https://github.com/PyPortfolio/PyPortfolioOpt/blob/a6638d2e06dae6f444fd022cfd4b3c528902a85b/pypfopt/efficient_frontier/efficient_cvar.py) uses **beta as confidence**, normally 0.95. Both implement a uniform-scenario linear formulation. A Meridian API should name `ConfidenceLevel` and retain any scenario-probability vector explicitly.

For portfolio weights $w_j$, scenario returns $r_{sj}$, loss $L_s=-\sum_j r_{sj}w_j$, probabilities $p_s$ summing to one, and confidence $c<1$, the weighted formulation is:

$$
\min_{w,t,u}\quad t+\frac{1}{1-c}\sum_s p_su_s,
\qquad u_s\ge0,\quad u_s\ge L_s-t.
$$

Budget, asset bounds, target-return and group limits are separate hard financial constraints. The weighted extension is original financial-model construction; the actual reusable optimizer remains HiGHS. No claim is made that a Python library's implementation was incorporated.

An independent verifier should recompute losses from the **published weights**, sort losses from largest to smallest, and consume exactly (1-c) of probability mass, including only the required fraction of the cutoff scenario. This differs from averaging all losses greater than or equal to a VaR threshold when the distribution has atoms. [Riskfolio CVaR_Hist](https://github.com/dcajasn/Riskfolio-Lib/blob/344b899eb72e5636330647f08e3c5d88a8f71a84/riskfolio/src/RiskFunctions.py) provides a source-level uniform-probability reference using a fractional cutoff adjustment.

Do not inherit upstream post-processing unquestioningly. Riskfolio's long-only output path takes absolute values and renormalizes; changing a solution after solving can invalidate financial constraints. PyPortfolioOpt's performance report reuses the LP auxiliary objective; that alone is not an independent recomputation. Its discrete allocation path accepts `optimal_inaccurate` then rounds quantities; a Meridian proposed-quantity workflow must recheck cash and lot conventions after any rounding.

### Independently calculated synthetic acceptance fixtures

| Fixture | Independent calculation and expected result | Defect detected |
| --- | --- | --- |
| Two assets, equally probable scenarios: A returns -20%, +10%; B +5%, -10%; confidence 50%; weights sum to one | With A weight (a), losses are (0.25a-0.05) and (0.10-0.20a). At 50% confidence ES is the worse loss. Their intersection gives (a=1/3), B (=2/3), ES (=1/30). | Wrong signs, wrong budget or objective, solver/model translation errors. |
| One fixed holding: losses 10%, 4%, -2%; probabilities 10%, 20%, 70%; confidence 75% | Tail mass is 25%. Take all 10% mass at 10% loss and 15% mass at 4% loss: ((.10\times.10+.15\times.04)/.25=.064). | Incorrect equal weighting, averaging all threshold ties, missing fractional cutoff. |
| All gains: returns +2%, +5%, equal probability, confidence 50% | Worst loss is -2%, so ES is **-2%**. | Clamping negative ES to zero or confusing returns with losses. |
| Risky A returns -20%, +40%; cash B 0%, 0%; equal probabilities; target mean return 5% | Mean return (=.10a), so (a\ge.5); ES (=.20a). Minimum occurs at A 50%, cash 50%, ES 10%. Target above 10% is infeasible. | Target-return mismatch, false feasibility, missing explicit cash asset. |
| Return translation/scaling | Adding the same return (k) to every asset/scenario decreases ES by (k) under budget one; multiplying by positive (k) multiplies ES by (k). | Unit/sign mistakes and unstable normalization. |

These expectations are derived algebraically, not copied from an upstream test or generated by the same solver. Versioned runtime conformance, missing-native-library outcomes, cancellation, invalid/nonfinite values, probability normalization, resource bounds and altered-solution rejection remain required.

**Pass conclusion:** extend the current engine with bounded tail-loss allocation. Preserve explicit infeasible/verification-failed outcomes and do not return usable holdings when checks fail. Treat continuous dual evidence as a numerical optimality check within configured tolerances, not a claim of exact arithmetic.

## Pass F — Financial risk and exposure

The [ORE valuation engine](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/orea/engine/valuationengine.cpp) and [XVA aggregation](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/orea/aggregation/xvacalculator.cpp) provide an actual scenario/exposure pipeline. Its reviewed [valuation tests](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/test/valuationcalculator.cpp) exercise cash-flow and numeraire behavior; the SWIG tests checked in this inspection are mainly binding-surface tests and do not independently establish XVA correctness.

ORE is a strategic acquisition opportunity when Meridian can supply governed trade scope, netting sets, collateral agreements, recovery assumptions, calibration and scenario inputs. An optional batch worker can return analytical cubes and exposure profiles. It cannot infer legal netting, manufacture positions, change collateral balances or become the source of reporting authority.

Strata credit analytics and finmath Monte Carlo products offer narrower initial models. [finmath Swap](https://github.com/finmath/finmath-lib/blob/d90b7672d7e22d4fda826869ded2c59c49732c2b/src/main/java/net/finmath/montecarlo/interestrate/products/Swap.java) explicitly evaluates receiver less payer legs under a supplied term-structure model. A future research job must preserve the model, time grid, seeds, number of paths and uncertainty. A zero-volatility deterministic limit and par-swap example are more informative first acceptance tests than a large unexplained Monte Carlo run.

**Pass conclusion:** use the selected native CVaR workflow for near-term scenario risk allocation. Defer advanced ORE/XVA and stochastic swap workers until their input and reproducibility requirements are concrete. No performance advantage was measured for C++, Rust or JVM implementations in this lane.

## Pass H — Financing and account management

The strongest code acquisition is narrower than an accounting/servicing platform. Fineract's [embeddable generator](https://github.com/apache/fineract/blob/94ea7ca5c06be147c606385c9eaad650fd8ad308/fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java) constructs the existing schedule and EMI algorithms with a no-op interest-schedule repository. `generate(MathContext, LoanRepaymentScheduleModelData)` returns a schedule plan.

The [module dependency file](https://github.com/apache/fineract/blob/94ea7ca5c06be147c606385c9eaad650fd8ad308/fineract-progressive-loan-embeddable-schedule-generator/dependencies.gradle) still depends on the progressive-loan and loan projects; the small entrypoint does not prove a small deployment footprint. The [module tests](https://github.com/apache/fineract/blob/94ea7ca5c06be147c606385c9eaad650fd8ad308/fineract-progressive-loan-embeddable-schedule-generator/src/test/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGeneratorTest.java) cover explicit BigDecimal amounts, annual interest and month-end clamping/rolling behavior. Pinning MathContext and rounding is part of the financial contract.

Meridian already has loan servicing aggregates, schedule rules, cash reconciliation and accounting projection. A Fineract worker should compare contractual principal/interest schedules and detect discrepancies. A useful next batch connects those comparisons to synthetic observed servicing events and independently expected ledger lines. It should deliberately mutate a final principal amount, duplicate a payment and misclassify an interest line to demonstrate detection.

**Pass conclusion:** adopt a schedule oracle if the dependency bundle remains practical. Do not import Fineract's authoritative accounts or ledger. Keep amendments, prepayments, observations and postings controlled by existing Meridian workflows.

## Pass O — Numerical precision and computational safety

Math.NET's [Brent implementation](https://github.com/mathnet/mathnet-numerics/blob/84e9432bc1e8a6b2ae7acd32cda4175abeaeaed1/src/Numerics/RootFinding/Brent.cs) brackets a root, returns a failure outcome when it cannot converge and exposes explicit accuracy/iteration inputs. Its [tests](https://github.com/mathnet/mathnet-numerics/blob/84e9432bc1e8a6b2ae7acd32cda4175abeaeaed1/src/Numerics.Tests/RootFindingTests/BrentTest.cs) include multiple/no-root and difficult functions. This is useful reuse, but current Meridian bisection already bounds its search and checks financial repricing residuals. The evidence does not justify replacing it merely because another solver is available.

The appropriate experiment is bounded: retain the current stable Math.NET pin, compare function-call counts and end-to-end runtime on representative synthetic schedules, independently reprice each root, and preserve historical rounding behavior. The inspected upstream master is a 6.0 beta development snapshot; it is not an instruction to upgrade from Meridian's 5.0.0 pin.

External numerical packages use binary floating point in the reviewed bond/optimization paths. Decimal input/output types do not make those computations exact. Carry units, conversion assumptions, original-input residuals and tolerances. For consequential results, express permitted differences in per-unit and notional-scaled financial terms. Refuse nonfinite arithmetic, invalid discount bases, indefinite covariance, incompatible currencies and unsupported quantity conventions.

OSQP's [solve implementation](https://github.com/osqp/osqp/blob/1572ae068e9ce9ca723cf8223548ade1ff7acc29/src/osqp_api.c) distinguishes convexity and termination states and configures absolute/relative residual, infeasibility and time/iteration limits. Clarabel's [settings](https://github.com/oxfordcontrol/Clarabel.rs/blob/b6aa0421ec818a31c7f26ada8f6cef2558c768bf/src/solver/implementations/default/settings.rs) include reduced-accuracy tolerances. Neither library's status alone is enough to certify a financial proposal.

**Pass conclusion:** preserve existing admission and verification safeguards; measure before replacing numerical code. Add a second solver only for a concrete independence or conic-model benefit. SciPy `linprog` using HiGHS is not independent solver evidence against Meridian's HiGHS.

## Pass S — Licensing and supply-chain findings for these candidates

| Group | Finding | Required treatment |
| --- | --- | --- |
| Existing native pins | HiGHS MIT, Math.NET MIT, QLNet BSD-3-Clause; exact existing package pins already recorded by Meridian. | Reuse existing component records and ship required notices. Correct stale comments to actual package provenance; do not silently upgrade. |
| Strata, finmath, Fineract, OR-Tools, CVXPY, OSQP, Clarabel | Reviewed main components are Apache-2.0, with distinct module/native/solver dependencies. | Pin the intended artifact, retain relevant notices, enumerate final runtime closure. Optional solver/backend licenses are separate. |
| QuantLib and ORE | License files are permissive BSD-style three-clause text even where GitHub SPDX metadata says NOASSERTION. | Read actual license and bundled notices rather than infer incompatibility from metadata. |
| FinancePy and cvxportfolio | GPL-3.0-or-later is identified by package/source metadata. | Review intended distribution and integration. Process isolation does not itself remove applicable obligations. No code incorporated in this batch. |
| ACTUS | Dictionary/spec/test data are CC-BY-SA-4.0; service wrapper is Apache-2.0; exact core artifact remains unverified. | Keep these component licenses distinct. Resolve exact core provenance before adoption. |
| Rateslib | Current license is source-available noncommercial/commercial dual licensing; default rights do not cover intended commercial incorporation. | Reject incorporation under current reviewed rights; keep only a research lead. |
| ISDA | Official Public License 1.0 is custom, with required source/product notices and application attribution. Official download requires acceptance/email. | Defer until normal source acquisition and exact-version review; underlying curve/data terms are separate. |

The official [Rateslib site](https://rateslib.com/) and [exact reviewed license](https://github.com/attack68/rateslib/blob/1c4e6f060e1b251f166221a03323336c295ba68a/LICENCE) corroborate the restriction. The ISDA [production download](https://www.cdsmodel.com/download.html), [license page](https://www.cdsmodel.com/cds-disclaimer.html) and [documentation](https://www.cdsmodel.com/documentation.html) were inspected without submitting forms. The [official site](https://www.cdsmodel.com/) also describes an RFR-data URL transition; that does not grant redistribution rights for those inputs.

For deferred runtimes, known limitations include native-library packaging, solver-option drift, scientific-stack version constraints, and unreviewed optional dependencies. The final installed closure, package integrity and advisory review are required before implementation. No absence-of-vulnerability claim is made from repository popularity or maintenance activity.

## Pass T — Cross-domain proposals grounded in these findings

The most valuable combinations preserve the current authorities:

1. **Feasible risk allocation:** scenario CVaR + existing HiGHS + current primal/dual verifier + independent sorted-tail report. A user sees a proposal and the evidence for every limit.
2. **Contract-to-ledger consistency:** Fineract or reviewed ACTUS event vectors + Meridian contractual engine + synthetic observed loan events + existing accounting projector. Independent expectations distinguish contractual economics from accounting policy.
3. **Assumption drift diagnostics:** QLNet/Strata/approved comparison engine + retained Meridian terms and calendars. Different ex-dividend, day-count, compounding or recovery assumptions are shown as model differences rather than hidden in a price delta.
4. **Financial numerical budgets:** existing Math.NET admission + HiGHS residuals + bond-check tolerances + quantity/notional context. Users can distinguish a harmless numerical difference from a financially material one.
5. **Model-aware infeasibility explanation:** HiGHS IIS/ray capabilities + existing named financial constraint rows. Explain conflicting dates, budgets or mandate limits without relaxing them automatically.

These are proposed workflows, not delivery claims. The first is selected for the parent implementation batch; the others remain ranked follow-ups.

## Component inventory summary

The JSON register is the detailed source of truth for this workstream's 20-plus required fields per candidate.

| ID | Project/component | Inspected commit/version | License | Recommendation |
| --- | --- | --- | --- | --- |
| ANA-01 | QLNet: Declared-term floating-coupon and callable-bond verification | d43938fb047f | BSD-3-Clause | Use as an independent verification engine |
| ANA-02 | QuantLib: BondFunctions and callable/term-structure analytics | e367902384c1 | BSD-style three-clause license (full LICENSE.TXT) | Integrate through an external worker |
| ANA-03 | OpenGamma Strata: Bond and ISDA-style CDS pricers | 171b1c3c9347 | Apache-2.0 | Use as an independent verification engine |
| ANA-04 | Open Source Risk Engine: ValuationEngine and XVA aggregation | 9453346261be | BSD-style three-clause license (license.txt) | Defer |
| ANA-05 | FinancePy: Bond yield, spread and key-rate analytics | 43fd1893b2d6 | GPL-3.0-or-later (pyproject.toml) | Defer |
| ANA-06 | finmath-lib: Monte Carlo swap product and schedule analytics | d90b7672d7e2 | Apache-2.0 | Integrate through an external worker |
| ANA-07 | ACTUS: Java event service wrapper and core dependency | 7293157a7f27 | Apache-2.0 wrapper; core licensing/artifact unresolved | Defer |
| ANA-08 | ACTUS Dictionary: Machine-readable terms/applicability taxonomy | 356f7663f260 | CC-BY-SA-4.0 | Use as an architectural reference |
| ANA-09 | ACTUS Tests: Principal-at-maturity financial reference fixtures | f7a8064872b6 | CC-BY-SA-4.0 | Defer |
| ANA-10 | ACTUS Technical Specifications: Contract-state and payoff definitions | 94ef09e4992f | CC-BY-SA-4.0 | Use as an architectural reference |
| ANA-11 | Apache Fineract: Embeddable progressive loan schedule generator | 94ea7ca5c06b | Apache-2.0 with NOTICE_SOURCE | Use as an independent verification engine |
| ANA-12 | Math.NET Numerics: Bracketed roots and managed numerical primitives | 84e9432bc1e8 | MIT | Use as an independent verification engine |
| ANA-13 | ISDA CDS Standard Model: Official C model 1.8.3 and standard test grids | 1.8.3 (metadata only) | ISDA CDS Standard Model Public License 1.0 (custom) | Defer |
| ANA-14 | Rateslib: Fixed-income library research lead | 1c4e6f060e1b | Source-available noncommercial/commercial dual license; not approved for incorporation | Reject |
| ANA-15 | Riskfolio-Lib: CVaR and other portfolio risk formulations | 344b899eb72e | BSD-3-Clause | Use as an architectural reference |
| ANA-16 | PyPortfolioOpt: EfficientCVaR and discrete allocation | a6638d2e06da | MIT | Use as an architectural reference |
| ANA-17 | skfolio: MeanRisk pipeline and constrained model selection | fbd426f8b428 | BSD-3-Clause | Integrate through an external worker |
| ANA-18 | cvxportfolio: Multi-period trading policy optimization | 351c782b9b8b | GPL-3.0-or-later in source headers | Defer |
| ANA-19 | Google OR-Tools: C# LP/MIP and CP-SAT discrete planning | 513dbd6655b8 | Apache-2.0 | Defer |
| ANA-20 | HiGHS: Native LP/MIP/QP plus official .NET wrapper | ae2dc9ee986a | MIT | Integrate as a library |
| ANA-21 | CVXPY: Convex model construction and solver adapters | 19fbfcde3535 | Apache-2.0 | Use as an independent verification engine |
| ANA-22 | OSQP: Sparse convex QP solver | 1572ae068e9c | Apache-2.0 core; bundled AMD license separately present | Use as an independent verification engine |
| ANA-23 | SciPy: Scalar root and linear-program adapters | d8ad6bdaff02 | BSD-3-Clause core plus bundled notices | Defer |
| ANA-24 | Clarabel: Interior-point conic solver | b6aa0421ec81 | Apache-2.0 | Defer |

## Opportunity ranking and coherent batches

Scores use the user's weights and a 1–5 scale. They are prioritization judgments rather than measured evidence. A high score does not waive licensing or dependency blockers; for example, ACTUS core remains blocked regardless of theoretical acceleration.

| Rank in this lane | ID | Opportunity | Weighted score | Coherent batch |
| --- | --- | --- | --- | --- |
| 1 | OP-ANA-01 | Scenario-tail-loss allocation through the existing HiGHS engine | 97/100 | Tail-loss allocation |
| 2 | OP-ANA-02 | QLNet floating-coupon schedule and pricing cross-check | 90/100 | Bond verification |
| 3 | OP-ANA-05 | Cash-aware discrete allocation of proposed portfolio weights | 90/100 | Allocation proposals |
| 4 | OP-ANA-14 | Contract-to-ledger consistency fixture pipeline | 85/100 | Loan verification |
| 5 | OP-ANA-06 | Explain infeasible ALM/portfolio models using HiGHS conflict evidence | 84/100 | Allocation proposals |
| 6 | OP-ANA-15 | Numerical error budgets expressed in financial units | 84/100 | Numerical verification |
| 7 | OP-ANA-03 | Independent loan schedule verification with Fineract's embeddable module | 81/100 | Loan verification |
| 8 | OP-ANA-04 | Holiday-aware lending reset observation conformance | 81/100 | Loan verification |
| 9 | OP-ANA-19 | Model assumption drift comparisons across bond engines | 81/100 | Bond verification |
| 10 | OP-ANA-11 | Model-comparison CDS pricing with Strata | 75/100 | Advanced risk workers |
| 11 | OP-ANA-20 | Use existing upstream cooperative solver interruption | 75/100 | Optimization operational controls |
| 12 | OP-ANA-08 | Brent root conformance and financial residual budget | 74/100 | Numerical verification |
| 13 | OP-ANA-09 | Contract vocabulary crosswalk from ACTUS dictionary | 74/100 | Contract interoperability |
| 14 | OP-ANA-12 | Counterparty exposure profiles using ORE | 73/100 | Advanced risk workers |
| 15 | OP-ANA-10 | ACTUS event oracle after core provenance resolution | 71/100 | Contract interoperability |
| 16 | OP-ANA-17 | Cost-aware multi-period rebalancing research | 71/100 | Research allocation |
| 17 | OP-ANA-16 | Walk-forward allocation model comparisons with skfolio | 70/100 | Research allocation |
| 18 | OP-ANA-13 | Seeded swap exposure research with finmath | 68/100 | Advanced risk workers |
| 19 | OP-ANA-07 | Independent QP solution conformance with OSQP | 67/100 | Numerical verification |
| 20 | OP-ANA-18 | Independent conic model validation with Clarabel | 67/100 | Advanced optimization |

**Preferred implementation order:** native tail-loss allocation; native bond verification; loan schedule/accounting consistency; proposal quantity/infeasibility diagnostics; then specialized risk/research workers when input authority and packaging are ready. The parent assessment reconciles these rankings with the other independent workstreams.

## Selected-batch review and local measurement

Independent mathematical review checked the LP signs, confidence-versus-tail convention,
nonuniform regime probabilities, cutoff mass, negative losses, decimal conversion and currency
budgets. The review identified a material shared-rounding hazard: a fractional allocation times
a return of `1e-28` can round to zero before multiplication by a notional of `1e28`, even though
the monetary loss is material. The implementation lane added independently ordered monetary
calculations and refusal checks. An agreement between two rounded return paths is insufficient.

A larger synthetic LP also exposed inherited native-dual residuals above the original constant
eight-ULP allowance. At the most affected coordinate, exact rational arithmetic over the retained
binary64 coefficients and duals gave residual `1.6764215653000728e-14`; compensated double
arithmetic gave `1.6768433429986684e-14`. The difference was only about `4.22e-18`, identifying
the native certificate as the main source of the residual. The implementation lane added bounded
component/local cost scales and a budget based on contributing terms, with adversarial tests;
it retained primal, gap, complementarity and financial checks. This remains numerical evidence,
not an exact-arithmetic optimality proof. The original rejected-run captures were preserved.

The added [probe](../../../benchmarks/Meridian.Optimization.Probe/ExpectedShortfallProbe.cs)
and its [repeatable commands](../../../benchmarks/Meridian.Optimization.Probe/README.md)
exercise the complete production allocation service, native solve and independent verification.
The final serial Release build passed with zero warnings and errors. All 25 calls—one cold call,
six warmups and eighteen measured calls—returned usable `Optimal` results. The existing default
numerical-admission probe also completed, retaining its eight measurements and rejecting the
known indefinite negative control.

| Synthetic workload | Warm median | Warm minimum–maximum | Median current-thread managed allocation |
| --- | ---: | ---: | ---: |
| 8 assets, 64 scenarios; 73 variables, 66 rows | 1.7129 ms | 1.6755–1.7382 ms | 266,112 bytes |
| 32 assets, 256 scenarios; 289 variables, 258 rows | 14.9438 ms | 14.4026–27.3098 ms | 2,091,840 bytes |

The first 8-by-64 call took 54.09 ms and allocated 272,144 managed bytes. The environment was
.NET 10.0.16 on Debian 13 x64 with nine reported processors, using `Highs.Native`/runtime 1.16.1
and reviewed source pin `ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da`. The runtime did not expose
a native Git hash; that field remains null. The generator's base seed is `20261220`, its version
is `seeded-common-plus-idiosyncratic-return-grid-v1`, and every scenario is explicitly synthetic.

Timing includes input capture, model construction, native execution, verification and result
construction. It excludes fixture generation, process startup and UI work. Managed allocation
excludes native memory and other threads. These are shared-host observations with no comparative
speedup or production-capacity claim. Raw evidence was retained outside the repository at
`/workspace/scratch/d4690d718287/validation/expected-shortfall-probe-final.json`, with a compact
summary, build log, preserved exploratory rejection capture and separate full LP/dual diagnostic
capture in the same directory. The parent assessment owns publication of the consolidated
validation evidence and subsequent platform-specific results.

## Validation and handoff

- **Executed in this lane:** current-source inspection; pinned upstream source/license/test/package inspection; JSON/schema/path/score sanity checks; selected-batch mathematical review; synthetic full integration measurement and preserved default probe execution.
- **Not executed here:** upstream project test suites, complete deferred-runtime dependency scans, live-provider tests, Windows/WPF execution, production risk-model certification.
- **Implementation validation owner:** parent agent. Selected native code must be compiled, meaningfully tested and reviewed, with hosted checks remaining authoritative.
- **Independent human review:** required by the user before merge; an AI review is not that approval.
- **Residual risks:** source/API inspection does not prove a model fits Meridian policy; numerical tolerances are approximate; exact cross-language dependency closures and copyleft/custom-license obligations remain prerequisites.
- **Required next context:** the JSON register, the selected HiGHS component record, the CVaR financial fixtures above, and current `OptimizationEngine`/`SolutionVerifier`/`ContinuousOptimality`.
- **Validation reuse:** the pinned inspection record remains useful if proposals are unchanged; package upgrades, contract-semantic changes or a different solver require reinspection.
