# Open-source capability acquisition register — 2026-12-11

Baseline: `2daa2fe7e26b3a8234865be83b4f4c0c3d6757ab`. This register contains **75 distinct components across 65 upstream repositories or official sites**. The complete 20-field inventory, exact source links, maintenance evidence and limitations are in [candidates.json](candidates.json). Financially consequential integration proposals require Level 2 or higher review.

## How to read the evidence

Component-level recommendations do not approve a whole framework. A package already present on Meridian main is marked as a baseline capability; a newer development snapshot is discovery evidence and does not authorize an upgrade. Source and selected upstream tests were read; upstream suites were not executed by the research agents. Deferred components have not received a complete dependency vulnerability or transitive-license audit. License findings below describe inspected texts and distribution questions, not independent legal approval.

The register retains source limitations: ISDA source was not acquired through its assent gate, and the inspected ACTUS service delegates to a core dependency whose exact source was unavailable. Neither is counted as verified engine behavior. The other records identify the implementation component actually inspected.

Effort and acceleration ranges are engineering judgments about original work plausibly avoided, not measured savings. They exclude integration and independent validation where stated and cannot be summed across overlapping libraries. Financial precision, units, dates, missingness and authority remain Meridian contracts.

## Baseline and selected scope

Meridian already contains Math.NET matrix validation, HiGHS optimization, QLNet bond checks, a Provider SDK, FRED and EDGAR adapters, OpenFIGI mapping, QuickFIX read-only drop copy, OFX parsing, Stock Indicators, DuckDB query infrastructure, Arrow export, FsCheck and external-engine interoperability. The selected work acquires an unused capability of an already installed dependency: exact Arrow decimal arrays and IPC serialization. It does not replace authoritative accounting, add a database, introduce a provider framework or upgrade a dependency.

The selected contract is a **strict schema** with later extra fields rejected, complete-column numeric type inference, exact CLR-decimal admission, Int64/Decimal128/Decimal256 arrays, and explicit unsupported outcomes. Missing values remain null. A common decimal scale preserves numeric value, not each source literal’s trailing-zero presentation. Validation outcomes are owned by the accompanying assessment and validation record.

Current owners include [Arrow export](../../../src/Meridian.Storage/Export/AnalysisExportService.Formats.Arrow.cs), [DuckDB queries](../../../src/Meridian.Storage/Query/DuckDbQueryService.cs), [ProviderSdk](../../../src/Meridian.ProviderSdk/README.md), [FIX connectivity](../../../src/Meridian.Connectivity.Fix/README.md), [QLNet schedule checks](../../../src/Meridian.Instruments/FixedIncome/Verification/QlNetBondScheduleCheck.cs), [contract cash flows](../../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.cs), [ledger](../../../src/Meridian.Ledger/Ledger.cs) and [dependency pins](../../../Directory.Packages.props). Candidate JSON retains the remaining exact local source references.

## Status overview

| Status | Components |
|---|---:|
| already implemented foundation | 7 |
| architectural reference | 7 |
| blocked licensing and access | 2 |
| deferred | 11 |
| partially delivered validation | 1 |
| partially implemented | 3 |
| proposed | 39 |
| rejected | 4 |
| selected pending validation | 1 |

## Acquisition map

| ID | Component | Recommendation |
|---|---|---|
| [A01](#a01) | Math.NET Numerics — Managed symmetric eigenvalue decomposition | Adopt directly |
| [A02](#a02) | Math.NET Numerics — Brent root finder | Defer |
| [A03](#a03) | Math.NET Numerics — Statistics and covariance primitives | Integrate as a library |
| [A04](#a04) | QLNet — Schedule and calendar comparability | Use as an independent verification engine |
| [A05](#a05) | QLNet — Piecewise yield-curve bootstrapping | Integrate as a library |
| [A06](#a06) | QLNet — Callable-bond tree valuation | Integrate as a library |
| [A07](#a07) | QuantLib — BondFunctions and native valuation reference | Use as an independent verification engine |
| [A08](#a08) | Strata — Fixed-coupon bond pricer | Use as an independent verification engine |
| [A09](#a09) | Strata — ISDA-style CDS product pricer | Integrate through an external worker |
| [A10](#a10) | Open Source Risk Engine — Exposure and static credit XVA | Defer |
| [A11](#a11) | FinancePy — Bond risk and key-rate duration | Use as an architectural reference |
| [A12](#a12) | finmath-lib — Monte Carlo swaption valuation | Integrate through an external worker |
| [A13](#a13) | ACTUS — Contract dictionary | Use as an architectural reference |
| [A14](#a14) | ACTUS — Contract event service facade | Defer |
| [A15](#a15) | ISDA — CDS Standard Model | Defer |
| [A16](#a16) | Riskfolio-Lib — Risk-budget portfolio optimizer | Integrate through an external worker |
| [A17](#a17) | Riskfolio-Lib — Historical VaR/CVaR and drawdown risk functions | Use as an independent verification engine |
| [A18](#a18) | PyPortfolioOpt — Efficient frontier and covariance estimators | Use as an independent verification engine |
| [A19](#a19) | skfolio — Mean-risk estimator and walk-forward splitting | Integrate through an external worker |
| [A20](#a20) | cvxportfolio — Multi-period trade optimization | Use as an architectural reference |
| [A21](#a21) | Google OR-Tools — CP-SAT .NET constrained assignment | Integrate as a library |
| [A22](#a22) | HiGHS — Official C# LP/QP/MIP solver and result evidence | Adopt directly |
| [A23](#a23) | CVXPY — Disciplined convex problem compiler | Integrate through an external worker |
| [A24](#a24) | OSQP — Sparse convex QP solver | Use as an independent verification engine |
| [A25](#a25) | Apache Fineract — Embeddable progressive loan schedule generator | Use as an independent verification engine |
| [A26](#a26) | Rateslib — Fixed-rate bond analytics | Reject |
| [A30](#a30) | ACTUS — Principal-at-maturity contract test corpus | Use as an independent verification engine |
| [P01](#p01) | OpenBB/OpenBQ — Federal Reserve H.15 Treasury-rate fetcher | Selectively incorporate source |
| [P02](#p02) | OpenBB/OpenBQ — FRED request/rate-limit and series discovery | Use as an independent verification engine |
| [P03](#p03) | OpenBB/OpenBQ — SEC filing discovery and submissions pagination | Integrate through an external worker |
| [P04](#p04) | EdgarTools — Structured XBRL instance extraction | Integrate through an external worker |
| [P05](#p05) | Arelle — XBRL context/unit/duplicate and calculation validation | Use as an independent verification engine |
| [P06](#p06) | sdmx1 — SDMX REST client and SDMX-ML 2.1 parser | Integrate through an external worker |
| [P07](#p07) | fredapi — ALFRED first-release and as-of revision lookup | Use as an independent verification engine |
| [P08](#p08) | OpenFIGI — Mapping/search request examples | Use as an architectural reference |
| [P09](#p09) | exchange_calendars — XNYS sessions/closures | Use as an independent verification engine |
| [P10](#p10) | Pandas Market Calendars — Schedule/interruption and historical NYSE rules | Use as an independent verification engine |
| [P11](#p11) | TA-Lib — RSI kernel and regression vectors | Use as an independent verification engine |
| [P12](#p12) | Stock Indicators for .NET — RSI batch/buffer/stream implementation | Integrate as a library |
| [P13](#p13) | QuickFIX/n — TLS transport for existing read-only drop copy | Integrate as a library |
| [P14](#p14) | CCXT — Read-only exchange balances/market metadata | Integrate through an external worker |
| [P15](#p15) | Hummingbot — Linked weighted throttling | Use as an architectural reference |
| [P16](#p16) | StockSharp — Connector/message orchestration | Reject |
| [P17](#p17) | ExchangeSharp — Native exchange read adapter base | Defer |
| [P18](#p18) | ib_async — IBKR asynchronous protocol and request lifecycle | Use as an independent verification engine |
| [P19](#p19) | CryptoExchange.Net — Native REST/socket and weighted rate-limit base | Integrate as a library |
| [P20](#p20) | vn.py — Gateway event contracts | Use as an architectural reference |
| [P21](#p21) | python-fints — German bank statements/account access | Defer |
| [P22](#p22) | LibOFX — OFX SGML/XML preprocessing/parser | Use as an independent verification engine |
| [P23](#p23) | Apache Arrow C++ — Decimal rescale/string kernels and cross-language reference | Use as an independent verification engine |
| [P24](#p24) | Apache Arrow .NET — Exact Decimal128/Decimal256 IPC arrays | Integrate as a library |
| [V-01](#v-01) | TigerBeetle transfer state machine | Use as an architectural reference |
| [V-02](#v-02) | Formance per-asset posting processor | Use as an independent verification engine |
| [V-03](#v-03) | Beancount post-transformation journal validation | Use as an independent verification engine |
| [V-04](#v-04) | hledger transaction balancing and assertions | Defer |
| [V-05](#v-05) | Ledger CLI multi-commodity balance and transaction finalization | Use as an independent verification engine |
| [V-06](#v-06) | Portfolio Performance performance index | Use as an independent verification engine |
| [V-07](#v-07) | GnuCash imbalance scrubbing | Reject |
| [V-08](#v-08) | ERPNext general-ledger balancing pipeline | Reject |
| [V-09](#v-09) | Actual Budget transaction reconciliation ranking | Use as an architectural reference |
| [V-10](#v-10) | QuantStats risk-adjusted metric oracle | Use as an independent verification engine |
| [V-11](#v-11) | Alphalens factor diagnostics | Integrate through an external worker |
| [V-12](#v-12) | DuckDB.NET embedded analytical SQL connection | Integrate as a library |
| [V-13](#v-13) | QuestDB Cairo analytical time-series engine | Defer |
| [V-14](#v-14) | Qlib experiment records and signal analysis | Defer |
| [V-15](#v-15) | ML.NET SSA forecasting component | Defer |
| [V-16](#v-16) | Optuna ask/tell trial lifecycle and TPE | Integrate through an external worker |
| [V-17](#v-17) | MLflow experiment tracking and dataset inputs | Defer |
| [V-18](#v-18) | HftBacktest queue-position models | Defer |
| [V-19](#v-19) | FsCheck generated properties, shrinking and replay | Integrate as a library |
| [V-20](#v-20) | Coyote systematic async schedule testing | Defer |
| [V-21](#v-21) | LEAN performance statistics builder | Use as an independent verification engine |
| [V-22](#v-22) | NautilusTrader Rust backtest engine | Defer |
| [V-23](#v-23) | FsCheck model-based state-machine operations | Integrate as a library |
| [V-24](#v-24) | DuckDB.NET raw wide-decimal extraction | Integrate as a library |

## Ownership and licensing transitions

OpenBB’s inspected V5-era source is Apache 2.0; the preceding AGPL license must not be relabeled retroactively. The [OpenBQ stewardship announcement](https://openbq.org/news/a-new-home-for-openbb-projects.html), [release history](https://github.com/openbq-org/OpenBB/releases) and pinned license are separate evidence. Stock Indicators moved to FacioQuo; Meridian’s Skender 2.7.4 pin is not the development-head package. ExchangeSharp resolves to DigitalRuby. Arrow C# is maintained in apache/arrow-dotnet; the selected 23.0.0 tag resolves to `79e3844aca811abb3f9c463c0c27d407723e13be`. StockSharp’s inspected current license is proprietary, and Rateslib’s inspected terms do not authorize this incorporation. Process isolation does not remove copyleft or source-available restrictions.

## Component evidence

### A01

**Math.NET Numerics — Managed symmetric eigenvalue decomposition** — already implemented foundation.

**Baseline gap and integration:** Already addressed on main: QuadraticMatrixAnalyzer directly calls reviewed ManagedLinearAlgebraProvider.Instance.EigenDecomp, checks residuals/orthogonality, and rejects indefinite matrices without repair. Native package; explicitly call ManagedLinearAlgebraProvider.Instance.EigenDecomp, preserving original model coefficients.

**Meridian source:** [src/Meridian.Optimization/QuadraticMatrixAnalysis.cs](../../../src/Meridian.Optimization/QuadraticMatrixAnalysis.cs) (QuadraticMatrixAnalyzer.Analyze / ManagedLinearAlgebraProvider.Instance.EigenDecomp); OptimizationProblem.Validate.

**Pinned evidence:** [src/Numerics/Providers/LinearAlgebra/ManagedLinearAlgebraProvider.Double.cs](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Providers/LinearAlgebra/ManagedLinearAlgebraProvider.Double.cs); MIT.

### A02

**Math.NET Numerics — Brent root finder** — deferred.

**Baseline gap and integration:** Bond-yield calculations have QLNet corroboration. XIRR uses Meridian Newton-Raphson with bisection fallback and has no inspected QLNet oracle; replacing either numerical path requires separate model-version and conformance review; replacement needs a demonstrated defect or model-version change. Native library only at a model boundary; independent check first.

**Meridian source:** [src/Meridian.Backtesting/Metrics/XirrCalculator.cs](../../../src/Meridian.Backtesting/Metrics/XirrCalculator.cs); fixed-income yield solves.

**Pinned evidence:** [src/Numerics/RootFinding/Brent.cs](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/RootFinding/Brent.cs); MIT.

### A03

**Math.NET Numerics — Statistics and covariance primitives** — proposed.

**Baseline gap and integration:** Risk estimates need explicit population/sample conventions and missing-observation handling; no need to alter existing return calculations in this batch. Native library behind existing research/risk owners.

**Pinned evidence:** [src/Numerics/Statistics/ArrayStatistics.cs](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Statistics/ArrayStatistics.cs); MIT.

### A04

**QLNet — Schedule and calendar comparability** — partially implemented.

**Baseline gap and integration:** Current runtime check rejects accrual/payment adjustments and payment lags; unadjusted schedules already checked. Extend existing optional independent checker; use governed calendar mapping, not upstream calendar overwrite.

**Pinned evidence:** [src/QLNet/Time/Schedule.cs](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/src/QLNet/Time/Schedule.cs); BSD-3-Clause.

### A05

**QLNet — Piecewise yield-curve bootstrapping** — proposed.

**Baseline gap and integration:** Current simple price checks do not establish a general market-quote calibration workflow. Existing analytics service with optional native calculation adapter.

**Pinned evidence:** [src/QLNet/Termstructures/Yield/PiecewiseYieldCurve.cs](https://github.com/amaggiulli/QLNet/blob/31d50e5e0c37ba6ebb4110368b21eefcdb666045/src/QLNet/Termstructures/Yield/PiecewiseYieldCurve.cs); BSD-3-Clause.

### A06

**QLNet — Callable-bond tree valuation** — proposed.

**Baseline gap and integration:** YTW/date exercise scenarios do not by themselves provide option-adjusted value or model risk. Optional analytical engine through current bond workspace.

**Pinned evidence:** [src/QLNet/Pricingengines/Bond/TreeCallableBondEngine.cs](https://github.com/amaggiulli/QLNet/blob/31d50e5e0c37ba6ebb4110368b21eefcdb666045/src/QLNet/Pricingengines/Bond/TreeCallableBondEngine.cs); BSD-3-Clause.

### A07

**QuantLib — BondFunctions and native valuation reference** — proposed.

**Baseline gap and integration:** Native QuantLib can detect port/version divergence but shares ancestry with QLNet, limiting independence. Offline or optional isolated reference worker, not another authoritative engine.

**Pinned evidence:** [ql/pricingengines/bond/bondfunctions.cpp](https://github.com/lballabio/QuantLib/blob/0de137b002913e4d4d52c57061c9b89cd72720f0/ql/pricingengines/bond/bondfunctions.cpp); Modified BSD / QuantLib license.

### A08

**Strata — Fixed-coupon bond pricer** — proposed.

**Baseline gap and integration:** QLNet and QuantLib share ancestry; institution-specific bond conventions merit a separate reference. Optional JVM verification worker, using resolved terms and explicit convention mapping.

**Pinned evidence:** [modules/pricer/src/main/java/com/opengamma/strata/pricer/bond/DiscountingFixedCouponBondProductPricer.java](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/bond/DiscountingFixedCouponBondProductPricer.java); Apache-2.0.

### A09

**Strata — ISDA-style CDS product pricer** — proposed.

**Baseline gap and integration:** No inspected native Meridian CDS calibration/pricing workflow provides this breadth. Isolated analytical worker; independent credit-model output.

**Pinned evidence:** [modules/pricer/src/main/java/com/opengamma/strata/pricer/credit/IsdaCdsProductPricer.java](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/credit/IsdaCdsProductPricer.java); Apache-2.0.

### A10

**Open Source Risk Engine — Exposure and static credit XVA** — deferred.

**Baseline gap and integration:** Current instrument/portfolio projections do not constitute PFE/XVA simulation. Optional external calculation service on frozen synthetic/retained inputs.

**Pinned evidence:** [OREAnalytics/orea/aggregation/exposurecalculator.cpp](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/orea/aggregation/exposurecalculator.cpp); Modified BSD / ORE license.

### A11

**FinancePy — Bond risk and key-rate duration** — architectural reference.

**Baseline gap and integration:** Meridian runtime checks cover scalar duration/convexity but not an inspected equivalent key-rate workflow. Reference study; possible worker only after intended distribution review.

**Pinned evidence:** [financepy/products/bonds/bond.py](https://github.com/FinancePy-Org/FinancePy/blob/486a984abd3c0f4ec18dca6fcab3c5c5353551c8/financepy/products/bonds/bond.py); GPL-3.0.

### A12

**finmath-lib — Monte Carlo swaption valuation** — proposed.

**Baseline gap and integration:** Deterministic projected swap cash flows are distinct from stochastic exercise valuation. Optional bounded JVM worker.

**Pinned evidence:** [src/main/java/net/finmath/montecarlo/interestrate/products/Swaption.java](https://github.com/finmath/finmath-lib/blob/d90b7672d7e22d4fda826869ded2c59c49732c2b/src/main/java/net/finmath/montecarlo/interestrate/products/Swaption.java); Apache-2.0.

### A13

**ACTUS — Contract dictionary** — architectural reference.

**Baseline gap and integration:** A canonical mapping can reduce vocabulary ambiguity without replacing current governed contract types. Versioned mapping reference; do not copy derived dictionary into incompatible licensing without review.

**Pinned evidence:** [actus-dictionary.json](https://github.com/actusfrf/actus-dictionary/blob/356f7663f26091105cc4fef4ae3496942dcf0ebf/actus-dictionary.json); CC-BY-SA-4.0.

### A14

**ACTUS — Contract event service facade** — blocked licensing and access.

**Baseline gap and integration:** Meridian already generates, hashes and replays contract cash flows in decimal; ACTUS event facade delegates ContractType.schedule/apply to unavailable org.actus:actus-core:1.1.0. No independent core behavior was verified. Optional isolated verification worker after core review.

**Pinned evidence:** [src/main/java/org/actus/webapp/controllers/EventController.java](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/src/main/java/org/actus/webapp/controllers/EventController.java); [Apache-2.0 service plus separate ACTUS Core License 1.0 dependency; core license not approved for incorporation](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/LICENSE).

### A15

**ISDA — CDS Standard Model** — blocked licensing and access.

**Baseline gap and integration:** Official convention authority useful, but no exact downloadable code version reviewed. Independent reference only after acquisition terms are reviewed.

**Pinned evidence:** [download and licensing gate](https://www.cdsmodel.com/cds-disclaimer.html); [Custom ISDA CDS Standard Model Public Licence 1.0](https://www.cdsmodel.com/cds-disclaimer.html).

### A16

**Riskfolio-Lib — Risk-budget portfolio optimizer** — proposed.

**Baseline gap and integration:** Current shared solver workflows cover variance and cash-flow matching, not broad risk-budget objectives. Optional typed Python research worker; use existing result/admission semantics.

**Pinned evidence:** [riskfolio/src/Portfolio.py](https://github.com/dcajasn/Riskfolio-Lib/blob/344b899eb72e5636330647f08e3c5d88a8f71a84/riskfolio/src/Portfolio.py); BSD-3-Clause.

### A17

**Riskfolio-Lib — Historical VaR/CVaR and drawdown risk functions** — proposed.

**Baseline gap and integration:** Independent tail-risk oracle can check sample-quantile and loss-sign semantics. Verification worker or narrow source incorporation only after dependency tracing.

**Pinned evidence:** [riskfolio/src/RiskFunctions.py](https://github.com/dcajasn/Riskfolio-Lib/blob/344b899eb72e5636330647f08e3c5d88a8f71a84/riskfolio/src/RiskFunctions.py); BSD-3-Clause.

### A18

**PyPortfolioOpt — Efficient frontier and covariance estimators** — proposed.

**Baseline gap and integration:** Minimum variance already exists; value is independent formulation and optional estimators, not duplicate optimizer. Independent Python verification worker; optional estimator adapter.

**Pinned evidence:** [pypfopt/efficient_frontier/efficient_frontier.py](https://github.com/PyPortfolio/PyPortfolioOpt/blob/a6638d2e06dae6f444fd022cfd4b3c528902a85b/pypfopt/efficient_frontier/efficient_frontier.py); MIT.

### A19

**skfolio — Mean-risk estimator and walk-forward splitting** — proposed.

**Baseline gap and integration:** Current optimization lacks a reusable validated estimation/model-selection research pipeline. Optional research worker integrated into retained experiments.

**Pinned evidence:** [src/skfolio/optimization/convex/_mean_risk.py](https://github.com/skfolio/skfolio/blob/baa036d9c53ccb547db41d8b82da482f8040d3e1/src/skfolio/optimization/convex/_mean_risk.py); BSD-3-Clause.

### A20

**cvxportfolio — Multi-period trade optimization** — architectural reference.

**Baseline gap and integration:** Current static allocation models do not represent interperiod trading/financing decisions. Reference study now; worker possible after GPL distribution review.

**Pinned evidence:** [cvxportfolio/policies.py](https://github.com/cvxgrp/cvxportfolio/blob/351c782b9b8b395c1a5f886b77e0d55f1bc9396e/cvxportfolio/policies.py); GPL-3.0.

### A21

**Google OR-Tools — CP-SAT .NET constrained assignment** — proposed.

**Baseline gap and integration:** HiGHS handles linear mixed-integer problems; CP-SAT adds logical/scheduling constraints. Optional second backend only for a demonstrated discrete scheduling model.

**Pinned evidence:** [ortools/sat/csharp/CpSolver.cs](https://github.com/google/or-tools/blob/dfe6e93aaf51d16eed638625a224babd9aba705a/ortools/sat/csharp/CpSolver.cs); Apache-2.0.

### A22

**HiGHS — Official C# LP/QP/MIP solver and result evidence** — already implemented foundation.

**Baseline gap and integration:** Already integrated in src/Meridian.Optimization. Current backend consumes primal values and objective, while native HighsSolution also exposes row/column dual arrays. Independent optimality checks remain absent; feasible is not independently optimal. Reuse existing pinned Highs.Native 1.16.0 backend; strengthen boundary/evidence.

**Pinned evidence:** [highs/interfaces/highs_csharp_api.cs](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs); MIT.

### A23

**CVXPY — Disciplined convex problem compiler** — proposed.

**Baseline gap and integration:** Conic/tail-risk models would otherwise require separate hand translations. Optional typed worker for reviewed model templates; no unrestricted Python supplied by users.

**Pinned evidence:** [cvxpy/problems/problem.py](https://github.com/cvxpy/cvxpy/blob/656b3a7b5b2e325f2c7bf89bb6afef51d3c4c462/cvxpy/problems/problem.py); Apache-2.0.

### A24

**OSQP — Sparse convex QP solver** — proposed.

**Baseline gap and integration:** One solver implementation cannot expose all solver-specific regressions; repeated large QPs may benefit but no benchmark yet. Optional independent QP backend/worker; keep existing IOptimizationBackend.

**Pinned evidence:** [src/osqp_api.c](https://github.com/osqp/osqp/blob/1572ae068e9ce9ca723cf8223548ade1ff7acc29/src/osqp_api.c); Apache-2.0.

### A25

**Apache Fineract — Embeddable progressive loan schedule generator** — proposed.

**Baseline gap and integration:** Meridian already projects and services loans; Fineract has an embeddable ProgressiveLoanScheduleGenerator facade using a no-op repository, making independent schedule verification possible without adopting its ledger. The artifact still depends on fineract-progressive-loan and fineract-loan. Optional JVM reference worker using narrowed schedule artifact.

**Pinned evidence:** [fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java](https://github.com/apache/fineract/blob/2d2d2141ea81e86c86704698c48a9e4a80c4fc1e/fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java); Apache-2.0 with source notice exceptions.

### A26

**Rateslib — Fixed-rate bond analytics** — rejected.

**Baseline gap and integration:** Functionality overlaps permissive QLNet/Strata paths; current license does not authorize this incorporation. Research lead only; no source copied or dependency integrated.

**Pinned evidence:** [python/rateslib/instruments/bonds/fixed_rate_bond.py](https://github.com/attack68/rateslib/blob/1c4e6f060e1b251f166221a03323336c295ba68a/python/rateslib/instruments/bonds/fixed_rate_bond.py); [LicenseRef-Rateslib-Dual; source-available non-commercial/commercial subscription](https://github.com/attack68/rateslib/blob/1c4e6f060e1b251f166221a03323336c295ba68a/LICENCE).

### A30

**ACTUS — Principal-at-maturity contract test corpus** — proposed.

**Baseline gap and integration:** Current replay verifies self-consistency; externally authored expected cash flows would add an independent source of scenarios. Select attributed unmodified fixtures into an offline test-only conformance subset; mapping code remains Meridian-owned.

**Pinned evidence:** [tests/actus-tests-pam.json](https://github.com/actusfrf/actus-tests/blob/f7a8064872b69db1f0beabac771c99dc3ce0c397/tests/actus-tests-pam.json); [CC-BY-SA-4.0](https://github.com/actusfrf/actus-tests/blob/f7a8064872b69db1f0beabac771c99dc3ce0c397/LICENSE.md).

### P01

**OpenBB/OpenBQ — Federal Reserve H.15 Treasury-rate fetcher** — proposed.

**Baseline gap and integration:** Typed FRED fixings exist; direct Federal Reserve H.15 tenor observations are a separate provider/source, not a new curve-fitting engine. Selectively reuse the narrow parsing/request implementation under Apache notice, preferably in an optional pinned Python worker; a new C# translation is derivative implementation, not direct binary reuse.

**Pinned evidence:** [openbb_platform/providers/federal_reserve/openbb_federal_reserve/models/treasury_rates.py](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/federal_reserve/openbb_federal_reserve/models/treasury_rates.py); Apache-2.0.

### P02

**OpenBB/OpenBQ — FRED request/rate-limit and series discovery** — proposed.

**Baseline gap and integration:** Existing Meridian FRED has typed vintage-bound values and explicit missing dates. Upstream useful for reference conformance and richer metadata; not a suitable drop-in replacement. Use isolated pinned worker or synthetic reference tests for selected API behavior; retain Meridian decimal/vintage normalization.

**Pinned evidence:** [openbb_platform/providers/fred/openbb_fred/models/series.py](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/fred/openbb_fred/models/series.py); Apache-2.0.

### P03

**OpenBB/OpenBQ — SEC filing discovery and submissions pagination** — proposed.

**Baseline gap and integration:** EDGAR submissions/company facts already exist. Narrow extra form discovery and cross-checking availability add value; no replacement identity model. Optional worker for source acquisition with Meridian retained response/import DTOs; copy only a reviewed parser if helper closure is small.

**Pinned evidence:** [openbb_platform/providers/sec/openbb_sec/models/company_filings.py](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/sec/openbb_sec/models/company_filings.py); Apache-2.0.

### P04

**EdgarTools — Structured XBRL instance extraction** — proposed.

**Baseline gap and integration:** Current EDGAR company-facts/submissions DTOs do not establish full dimensional XBRL and filing instance semantics. Optional isolated Python worker returning typed fact/context/unit evidence; Meridian owns canonical issuers and accepted records.

**Pinned evidence:** [edgar/xbrl/parsers/instance.py](https://github.com/dgunning/edgartools/blob/27430c92df564fde5819edf14e1c20724c99d349/edgar/xbrl/parsers/instance.py); MIT.

### P05

**Arelle — XBRL context/unit/duplicate and calculation validation** — proposed.

**Baseline gap and integration:** Current typed EDGAR intake is not an independent XBRL conformance engine. Independent optional headless worker against retained synthetic/observed filing artifacts; report verification without mutating facts.

**Pinned evidence:** [arelle/ValidateXbrl.py](https://github.com/Arelle/Arelle/blob/e4c1972f761ab65c4ef2dcf96a0f59eb39d28edf/arelle/ValidateXbrl.py); Apache-2.0 core; bundled/plugin notices vary.

### P06

**sdmx1 — SDMX REST client and SDMX-ML 2.1 parser** — proposed.

**Baseline gap and integration:** Existing daily-bar and fixing contracts do not capture multidimensional statistical series and structural metadata. Optional Python provider worker for one ECB/OECD dataset; serialize exact dimension codes, DSD version and value text.

**Pinned evidence:** [sdmx/client.py](https://github.com/khaeru/sdmx/blob/beaac45bd1e8ad15fb4525d3373d3bacbb3dece0/sdmx/client.py); Apache-2.0.

### P07

**fredapi — ALFRED first-release and as-of revision lookup** — proposed.

**Baseline gap and integration:** Meridian already has vintage-constrained intake; independent expected selection across revision histories is useful. Synthetic Python reference engine in conformance tests, not production HTTP replacement.

**Pinned evidence:** [fredapi/fred.py](https://github.com/mortada/fredapi/blob/d0a0ba3001ebbbceafdcbdd3eb23828f0537cdff/fredapi/fred.py); Apache-2.0.

### P08

**OpenFIGI — Mapping/search request examples** — partially implemented.

**Baseline gap and integration:** Meridian already implements mapping; example does not add a governed identity solution. Reference fixtures for request shape; no new library or example-driven replacement.

**Pinned evidence:** [csharp/example.csx](https://github.com/OpenFIGI/api-examples/blob/56a0f365185f6ef42d0190407470f76d216b8a55/csharp/example.csx); Apache-2.0.

### P09

**exchange_calendars — XNYS sessions/closures** — proposed.

**Baseline gap and integration:** Native scheduling and governed settlement calendars exist; externally versioned trading-session discrepancy evidence adds value. Offline worker generating bounded session observations/diffs, followed by governed approval; no silent calendar replacement.

**Pinned evidence:** [exchange_calendars/exchange_calendar_xnys.py](https://github.com/gerrymanoim/exchange_calendars/blob/eb6e13dbd430ab3dfc9770d19a419defa99b626f/exchange_calendars/exchange_calendar_xnys.py); Apache-2.0.

### P10

**Pandas Market Calendars — Schedule/interruption and historical NYSE rules** — proposed.

**Baseline gap and integration:** Useful secondary reference for session windows and interruptions; it is not fully independent of exchange_calendars. Optional offline comparison worker using exact version, rule files and timezone versions.

**Pinned evidence:** [pandas_market_calendars/market_calendar.py](https://github.com/rsheftel/pandas_market_calendars/blob/41f66bbae4a139ed7b39b5c42cf98e5a58f21e35/pandas_market_calendars/market_calendar.py); MIT repository; NYSE file retains Apache-2.0 Quantopian header.

### P11

**TA-Lib — RSI kernel and regression vectors** — proposed.

**Baseline gap and integration:** Meridian already uses Stock Indicators for historical RSI; independent convention-aware verification remains useful. Optional test-time native reference or translated fixture outputs; retain .NET production library.

**Pinned evidence:** [src/ta_func/ta_RSI.c](https://github.com/TA-Lib/ta-lib/blob/6b212305286865aa4aa83246766cf013d70c3a4b/src/ta_func/ta_RSI.c); BSD-3-Clause.

### P12

**Stock Indicators for .NET — RSI batch/buffer/stream implementation** — already implemented foundation.

**Baseline gap and integration:** Already acquired as Skender.Stock.Indicators 2.7.4; current renamed FacioQuo API is not a drop-in update. Continue existing pinned package; evaluate isolated migration only with preserved conventions and batch/stream tests.

**Pinned evidence:** [src/Indicators/r-s/Rsi/Rsi.Series.cs](https://github.com/facioquo/stock-indicators-dotnet/blob/41b6b65dbd6e3cc784b3504805066c68c8dfa27e/src/Indicators/r-s/Rsi/Rsi.Series.cs); Apache-2.0.

### P13

**QuickFIX/n — TLS transport for existing read-only drop copy** — partially implemented.

**Baseline gap and integration:** QuickFIX/n 1.14.1 already supplies read-only drop-copy session. Meridian README explicitly leaves TLS unconfigured. Expose reviewed TLS settings through current opt-in session; use exact pinned QuickFIX/n release source, not inspected development HEAD.

**Pinned evidence:** [QuickFIXn/Transport/SslStreamFactory.cs](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/QuickFIXn/Transport/SslStreamFactory.cs); QuickFIX Software License 1.0.

### P14

**CCXT — Read-only exchange balances/market metadata** — proposed.

**Baseline gap and integration:** Additional venues can reuse mature request/normalization code, but only after asset/account/currency and ownership mapping. Optional tightly allowlisted read-only worker exposing market/balance/trade reads; do not expose generic exchange invoke or order methods.

**Pinned evidence:** [python/ccxt/async_support/binance.py](https://github.com/ccxt/ccxt/blob/7b05b5a7a4e2071a612d711d8ee785300cc98921/python/ccxt/async_support/binance.py); MIT.

### P15

**Hummingbot — Linked weighted throttling** — architectural reference.

**Baseline gap and integration:** Meridian already has rate-limit ownership; upstream is useful for linked-bucket scenarios, not a reason for parallel lifecycle infrastructure. Reference implementation and independent deterministic conformance model; selective Python reuse only in a matching worker.

**Pinned evidence:** [hummingbot/core/api_throttler/async_throttler.py](https://github.com/hummingbot/hummingbot/blob/3351adad0a09f6a57a202219d3e52fe794672421/hummingbot/core/api_throttler/async_throttler.py); Apache-2.0.

### P16

**StockSharp — Connector/message orchestration** — rejected.

**Baseline gap and integration:** Potential breadth exists but inspected source license blocks incorporation under current authorization. Reject code/package incorporation unless a separately reviewed compatible grant is obtained.

**Pinned evidence:** [Algo/Connector.cs](https://github.com/StockSharp/StockSharp/blob/3031b31f2ffdd6581a808a163c1ef84b68b24b05/Algo/Connector.cs); [Proprietary custom notice; no general-purpose open-source grant](https://github.com/StockSharp/StockSharp/blob/3031b31f2ffdd6581a808a163c1ef84b68b24b05/LICENSE).

### P17

**ExchangeSharp — Native exchange read adapter base** — deferred.

**Baseline gap and integration:** Could add a single venue without Python, but broad older connector list is not evidence each endpoint remains compatible. Native package wrapper for one explicitly supported read-only venue; evaluate against native JKorf client before adoption.

**Pinned evidence:** [src/ExchangeSharp/API/Exchanges/_Base/ExchangeAPI.cs](https://github.com/DigitalRuby/ExchangeSharp/blob/7aebe46b6485ec2ab7679645e8f86c57c28e5d14/src/ExchangeSharp/API/Exchanges/_Base/ExchangeAPI.cs); MIT.

### P18

**ib_async — IBKR asynchronous protocol and request lifecycle** — proposed.

**Baseline gap and integration:** Meridian already has extensive native IB connectivity and retained request lineage; independent replay/protocol observations may help. Optional test/research read-only worker to compare simulated callbacks; do not install a second production account authority.

**Pinned evidence:** [ib_async/client.py](https://github.com/ib-api-reloaded/ib_async/blob/69cf7945dcb110d521a1294b12c04697177f68e7/ib_async/client.py); BSD-2-Clause.

### P19

**CryptoExchange.Net — Native REST/socket and weighted rate-limit base** — proposed.

**Baseline gap and integration:** Meridian has transport/lifecycle contracts. Value is in adopting one compatible venue package's implementation, not replacing SDK. Native selected venue client wrapped behind existing SDK, using shared lifecycle and provenance.

**Pinned evidence:** [CryptoExchange.Net/RateLimiting/RateLimitGate.cs](https://github.com/JKorf/CryptoExchange.Net/blob/288aa4eb535d4b09ca094b20049e949337e302c2/CryptoExchange.Net/RateLimiting/RateLimitGate.cs); MIT.

### P20

**vn.py — Gateway event contracts** — architectural reference.

**Baseline gap and integration:** Meridian already owns these seams; individual regional plugins may be useful but the framework is redundant. Architectural reference or future single plugin worker; do not import competing UI or authority.

**Pinned evidence:** [vnpy/trader/gateway.py](https://github.com/vnpy/vnpy/blob/c6e231caf32b7fc97e6459817fff66458cf7e7c4/vnpy/trader/gateway.py); MIT.

### P21

**python-fints — German bank statements/account access** — deferred.

**Baseline gap and integration:** Bank file import exists; FinTS institution connectivity is a distinct optional regional acquisition. Optional read-only worker with finite supported operations, explicit user TAN handoff and import evidence.

**Pinned evidence:** [fints/client.py](https://github.com/raphaelm/python-fints/blob/eda20b4fec2e612dc7942234884be2e8c4fe632f/fints/client.py); [LGPL-3.0; confirm per-file -or-later statement before distribution](https://github.com/raphaelm/python-fints/blob/eda20b4fec2e612dc7942234884be2e8c4fe632f/LICENSE.txt).

### P22

**LibOFX — OFX SGML/XML preprocessing/parser** — proposed.

**Baseline gap and integration:** Meridian already has bounded OFX1/2 parser; independent conformance corpus useful, replacement unnecessary. Optional externally run verification utility over synthetic fixtures; do not embed GPL code without reviewed distribution decision.

**Pinned evidence:** [lib/ofx_preproc.cpp](https://github.com/libofx/libofx/blob/ea5d1cb71a6319b689a87249d53c96f719821113/lib/ofx_preproc.cpp); [GPL-2.0-or-later per source headers](https://github.com/libofx/libofx/blob/ea5d1cb71a6319b689a87249d53c96f719821113/COPYING).

### P23

**Apache Arrow C++ — Decimal rescale/string kernels and cross-language reference** — partially delivered validation.

**Baseline gap and integration:** Generic export currently reduces JSON numbers to binary64 and declares decimal as double; a distinct consumer can verify produced IPC. Optional PyArrow/C++ verifier for synthetic IPC; use managed Arrow.NET in production.

**Delivery status:** Partially delivered as PO01 validation: native C# exports read by pinned PyArrow 23.0.0; broader reusable C++ conformance remains proposed.

**Pinned evidence:** [cpp/src/arrow/util/decimal.cc](https://github.com/apache/arrow/blob/6e8949ccd29ce53e35c1f511dcce852074a10d97/cpp/src/arrow/util/decimal.cc); Apache-2.0 with bundled notices.

### P24

**Apache Arrow .NET — Exact Decimal128/Decimal256 IPC arrays** — selected pending validation.

**Baseline gap and integration:** Existing Apache.Arrow23.0.0 dependency is unused for native decimals. IO converts every JSON number to double; schema samples first non-null and decimal => double, risking precision and mixed-column truncation. Reuse existing pinned Apache.Arrow23.0.0 managed package arrays/IPC; Meridian implements all-row exact numeric admission/schema and atomic publication.

**Delivery status:** Selected current implementation: exact typed Arrow export using installed Apache.Arrow 23.0.0; validation result belongs to the assessment validation record.

**Pinned evidence:** [src/Apache.Arrow/Arrays/Decimal128Array.cs](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Arrays/Decimal128Array.cs); [Apache-2.0 plus ASF/embedded FlatBuffers notices](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/LICENSE.txt).

### V-01

**TigerBeetle transfer state machine** — architectural reference.

**Baseline gap and integration:** Meridian has journals and retained fill accounting; independent transfer-protocol and crash-state comparison remains distinct from existing balance tests. Use as an architectural reference

**Pinned evidence:** [src/state_machine.zig](https://github.com/tigerbeetle/tigerbeetle/blob/f4786ec3e1cc95db7f5ddb2524c86aa4cc2bb5b6/src/state_machine.zig); Apache-2.0.

### V-02

**Formance per-asset posting processor** — proposed.

**Baseline gap and integration:** Current journal validation is internal; an independent per-commodity posting model could check synthetic transfer scenarios. Use as an independent verification engine

**Pinned evidence:** [internal/domain/processing/processor_posting.go](https://github.com/formancehq/ledger/blob/a6ceba94037b477cf462d6d75e5bdf005adee861/internal/domain/processing/processor_posting.go); MIT.

### V-03

**Beancount post-transformation journal validation** — proposed.

**Baseline gap and integration:** Text journal parsing/reporting exists, but inspection found no Beancount differential validator at those seams. Use as an independent verification engine

**Pinned evidence:** [beancount/ops/validation.py](https://github.com/beancount/beancount/blob/a8dfa67d85d93412a5873844789f7b619f9132e1/beancount/ops/validation.py); GPL-2.0 (source declares GNU GPLv2; COPYING is GPL v2).

### V-04

**hledger transaction balancing and assertions** — deferred.

**Baseline gap and integration:** Current text journals have no inspected hledger verification execution or retained mismatch report. Use as an independent verification engine

**Pinned evidence:** [hledger-lib/Hledger/Data/Balancing.hs](https://github.com/hledgerorg/hledger/blob/a68f260feb3a2d1b3514c9641d3dd3294e4e2277/hledger-lib/Hledger/Data/Balancing.hs); GPL-3.0.

### V-05

**Ledger CLI multi-commodity balance and transaction finalization** — proposed.

**Baseline gap and integration:** The journal/report and export owners exist; external CLI comparison with mutation controls is not present in inspected seams. Use as an independent verification engine

**Pinned evidence:** [src/balance.cc](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/src/balance.cc); BSD-3-Clause-style (exact LICENSE.md; GitHub classifier NOASSERTION).

### V-06

**Portfolio Performance performance index** — proposed.

**Baseline gap and integration:** Native return calculations exist; independent treatment of boundary flows and reporting currency remains useful validation. Use as an independent verification engine

**Pinned evidence:** [name.abuchen.portfolio/src/name/abuchen/portfolio/snapshot/PerformanceIndex.java](https://github.com/portfolio-performance/portfolio/blob/0d34eb31154b45e964ee3e4b9c238855dfa61f61/name.abuchen.portfolio/src/name/abuchen/portfolio/snapshot/PerformanceIndex.java); EPL-1.0.

### V-07

**GnuCash imbalance scrubbing** — rejected.

**Baseline gap and integration:** No need to acquire automatic mutation of authoritative entries; its repair cases can improve negative fixtures. Use as an architectural reference

**Pinned evidence:** [libgnucash/engine/Scrub.cpp](https://github.com/Gnucash/gnucash/blob/19c6b0bd09e5e10c88dfbc3a6b065fd696270a31/libgnucash/engine/Scrub.cpp); GPL-2.0-or-later in source; repository documents mixed compatible GPL terms.

### V-08

**ERPNext general-ledger balancing pipeline** — rejected.

**Baseline gap and integration:** Authoritative posting and balancing already exist; ERP framework coupling and allowance semantics are not a useful replacement. Use as an architectural reference

**Pinned evidence:** [erpnext/accounts/general_ledger.py](https://github.com/frappe/erpnext/blob/58f9eef4af9a05a9a37e20d095716f0da49e7edf/erpnext/accounts/general_ledger.py); GPL-3.0.

### V-09

**Actual Budget transaction reconciliation ranking** — architectural reference.

**Baseline gap and integration:** Bank reconciliation exists; ambiguous imported-ID lifecycle conformance is a useful source-guided extension, subject to active PR overlap. Selectively incorporate source

**Pinned evidence:** [packages/loot-core/src/server/accounts/sync.ts](https://github.com/actualbudget/actual/blob/a2a764788e0c24718fdfa9c9847d9e213291c39a/packages/loot-core/src/server/accounts/sync.ts); MIT.

### V-10

**QuantStats risk-adjusted metric oracle** — proposed.

**Baseline gap and integration:** Native metrics exist; independently calculated cross-engine differences for declared sampling/risk-free conventions are still valuable. Use as an independent verification engine

**Pinned evidence:** [quantstats/stats.py](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py); Apache-2.0.

### V-11

**Alphalens factor diagnostics** — proposed.

**Baseline gap and integration:** Discovery metrics exist; retained cross-sectional factor IC/quantile analysis with availability-time proof is a distinct workflow. Integrate through an external worker

**Pinned evidence:** [src/alphalens/performance.py](https://github.com/stefan-jansen/alphalens-reloaded/blob/86b645cbf8ee1649b685f8427a4bd132a64a2543/src/alphalens/performance.py); Apache-2.0.

### V-12

**DuckDB.NET embedded analytical SQL connection** — already implemented foundation.

**Baseline gap and integration:** Already integrated at 1.5.6.1; expand exact financial exports and governed views instead of building another query service. Integrate as a library

**Pinned evidence:** [DuckDB.NET.Data/DuckDBConnection.cs](https://github.com/Giorgi/DuckDB.NET/blob/890578a74a57cfb490f5d2d79e5fb7c5dffb7c20/DuckDB.NET.Data/DuckDBConnection.cs); MIT (wrapper and inspected native notice).

### V-13

**QuestDB Cairo analytical time-series engine** — deferred.

**Baseline gap and integration:** No demonstrated workload requiring a second persistent analytical server; local DuckDB and retained stores already exist. Use as an architectural reference

**Pinned evidence:** [core/src/main/java/io/questdb/cairo/CairoEngine.java](https://github.com/questdb/questdb/blob/f7d4cbad4655295bf243723309588db1b1ed1702/core/src/main/java/io/questdb/cairo/CairoEngine.java); Apache-2.0.

### V-14

**Qlib experiment records and signal analysis** — deferred.

**Baseline gap and integration:** Meridian has research/run evidence; full Qlib training and financial feature analysis would require typed point-in-time inputs. Integrate through an external worker

**Pinned evidence:** [qlib/workflow/record_temp.py](https://github.com/microsoft/qlib/blob/8a165037314818e6d6b93dc165841e5582063a74/qlib/workflow/record_temp.py); MIT.

### V-15

**ML.NET SSA forecasting component** — deferred.

**Baseline gap and integration:** Scenario models are explicit deterministic projections; statistical cash-flow forecasts would be additional observational analysis. Integrate as a library

**Pinned evidence:** [src/Microsoft.ML.TimeSeries/AdaptiveSingularSpectrumSequenceModeler.cs](https://github.com/dotnet/machinelearning/blob/c774cfbbcf3744e264c58dfc442ad221148e4545/src/Microsoft.ML.TimeSeries/AdaptiveSingularSpectrumSequenceModeler.cs); MIT.

### V-16

**Optuna ask/tell trial lifecycle and TPE** — proposed.

**Baseline gap and integration:** Native backtest exploration exists; adaptive parameter selection can be acquired without moving financial execution into Python. Integrate through an external worker

**Pinned evidence:** [optuna/study/study.py](https://github.com/optuna/optuna/blob/9fa7c90e431008144a828c90b4e09c5a347df06e/optuna/study/study.py); MIT.

### V-17

**MLflow experiment tracking and dataset inputs** — deferred.

**Baseline gap and integration:** Meridian already retains runs; an optional export to a standard experiment system can support analyst comparison without a second source of financial truth. Integrate through an external worker

**Pinned evidence:** [mlflow/tracking/fluent.py](https://github.com/mlflow/mlflow/blob/635711f50fe5058987c992996422c1480e5a991a/mlflow/tracking/fluent.py); Apache-2.0.

### V-18

**HftBacktest queue-position models** — deferred.

**Baseline gap and integration:** Bar-level scenarios cannot observe historical queue position. A separate L2/L3 execution-research profile needs explicitly modeled queue assumptions. Selectively incorporate source

**Pinned evidence:** [hftbacktest/src/backtest/models/queue.rs](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs); MIT.

### V-19

**FsCheck generated properties, shrinking and replay** — already implemented foundation.

**Baseline gap and integration:** Already present at3.6.0. Extend generated event histories and invalid-state controls instead of adding another property library. Integrate as a library

**Pinned evidence:** [src/FsCheck/Runner.fs](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/Runner.fs); BSD-3-Clause.

### V-20

**Coyote systematic async schedule testing** — deferred.

**Baseline gap and integration:** Ordinary Task-based concurrency tests do not systematically enumerate schedule interleavings or guarantee deterministic replay. Integrate as a library

**Pinned evidence:** [Source/Test/SystematicTesting/TestingEngine.cs](https://github.com/microsoft/coyote/blob/da116236f6ea049ef0f27a1cef1051af3ec6212e/Source/Test/SystematicTesting/TestingEngine.cs); MIT (exact LICENSE; GitHub classifier NOASSERTION).

### V-21

**LEAN performance statistics builder** — proposed.

**Baseline gap and integration:** LEAN fees and fill rules already ported. Statistics comparison is distinct but requires declared sample/fee/benchmark conventions. Use as an independent verification engine

**Pinned evidence:** [Common/Statistics/StatisticsBuilder.cs](https://github.com/QuantConnect/Lean/blob/58c3d0e53eae4e39b51afab36c58bba6a5fdd680/Common/Statistics/StatisticsBuilder.cs); Apache-2.0.

### V-22

**NautilusTrader Rust backtest engine** — already implemented foundation.

**Baseline gap and integration:** An optional validated1.231.0 worker already exists. Current development tree moved the relevant engine to Rust, so upgrades require an explicit compatibility project. Integrate through an external worker

**Pinned evidence:** [crates/backtest/src/engine.rs](https://github.com/nautechsystems/nautilus_trader/blob/163e3df71ddc28b79b516b57b68e852bf09eb025/crates/backtest/src/engine.rs); LGPL-3.0-or-later (source header).

### V-23

**FsCheck model-based state-machine operations** — proposed.

**Baseline gap and integration:** Existing generated balance/reorder properties do not provide shrinking over interdependent accept/retry/reject/replay command histories. Integrate as a library

**Pinned evidence:** [src/FsCheck/StateMachine.fs](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/StateMachine.fs); BSD-3-Clause.

### V-24

**DuckDB.NET raw wide-decimal extraction** — already implemented foundation.

**Baseline gap and integration:** Query rendering already preserves raw wide decimals; export paths need equivalent exactness to avoid converting decimal or large integer to double. Integrate as a library

**Pinned evidence:** [DuckDB.NET.Bindings/DuckDBDecimal.cs](https://github.com/Giorgi/DuckDB.NET/blob/890578a74a57cfb490f5d2d79e5fb7c5dffb7c20/DuckDB.NET.Bindings/DuckDBDecimal.cs); MIT.

## Review boundary

The JSON retains operator value, maintenance burden, security implications, licensing complexity and exact inspection metadata for every entry. Approving one selected capability does not approve the deferred inventory. Upgrade reviews must compare the exact shipped asset, transitive closure and retained conformance results; development-head inspection is not a substitute.
