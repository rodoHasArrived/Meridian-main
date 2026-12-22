# Open-source financial technology acquisition assessment

**Status:** active assessment and draft implementation; independent review required.
**Placement:** supporting engineering assessment. **Owner:** core-team.
**Reviewed:** 2026-12-20 (America/Phoenix). **Risk:** Level 2.
**Initial inspected baseline:** `origin/main` at `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`.
**Publication main refresh:** `7570ddb87d4b286593cb4a8fc9286053e81e7339`, incorporated into this branch at `d233966ed1f247909c7a21f07fd1fee9d1c372d9` after the earlier `814e5b3` refresh; see [validation.md](validation.md).
**Implementation branch:** `codex/open-source-financial-verification`.

## Executive decision

Meridian can acquire substantial capability without assembling a second financial workstation around it. This investigation records **73 component candidates across 69 canonical upstream locations**, comprising 68 GitHub repositories and the official ISDA distribution lead, and ranks **57 implementation opportunities**. Three source-investigation lanes independently examined financial analytics, data/connectivity and verification/research before consolidation. Exact versions, source locations, licenses, current Meridian seams, dependencies, assumptions, simpler alternatives and estimated effort are retained in the machine-readable registers.

The selected coherent batch is **probability-weighted expected-shortfall portfolio allocation through the existing HiGHS engine and QuantScript**. The new draft source expresses a bounded scenario model, independently recomputes published financial constraints and weighted tail losses in decimal arithmetic, and exposes a runnable synthetic example. Actual upstream reuse is the already pinned, unmodified `Highs.Native` **1.16.1** solver and official wrapper. Riskfolio-Lib and PyPortfolioOpt informed formulation review; their financial code is not copied, linked or executed. No dependency version change or Python runtime is introduced. [Implementation](../../../src/Meridian.Optimization/Portfolio/ExpectedShortfallPortfolio.cs) · [component record](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md)

The batch extends an existing optimization foundation: minimum variance, dated cash-flow matching and lot relief already exist. Its output is an analytical allocation over caller-supplied scenarios. It does not establish source authenticity, produce trade quantities, place orders, post accounting entries, change canonical instruments or reconcile portfolio state. A defensive in-memory input snapshot supports immediate replay; **a durable result vault is not implemented**. Source presence establishes the draft implementation; executed results and unavailable checks are owned by [validation.md](validation.md).

## Assessment deliverables and evidence contract

| Deliverable | Purpose |
|---|---|
| [Acquisition register JSON](acquisition-register.json) and [CSV](acquisition-register.csv) | All 73 component records, retaining every lane field and adding consolidation status, provenance and program membership |
| [Ranked opportunities JSON](ranked-opportunities.json) and [CSV](ranked-opportunities.csv) | All 57 proposals, original 1–5 dimension judgments, weighted rank, simpler alternatives, acceptance tests and current-batch selection |
| [Strategic roadmap](roadmap.md) | Disposition of all twelve programs, dependencies, coherent next batches and complete opportunity index |
| [Implementation decision record](implementation.md) and [worked example](../../examples/quant-script/README.md) | Actual reuse, independent financial mathematics, precision/KKT corrections, authority boundaries and operator reproduction |
| [Analytics investigation](analytics-contracts-optimization.md) | Independent A/B/C/F/H/O findings, with related S/T |
| [Data and connectivity investigation](data-connectivity-reference.md) | Independent D/E/M/Q findings, with related S/R/T |
| [Verification and research investigation](verification-research-infrastructure.md) | Independent G/I/J/K/L/N/P/R findings, with related S/T |
| [Validation record](validation.md) | Commands, executed outcomes, limitations, infrastructure exclusions and any measurements; not inferred from this report |
| [Session manifest](session-manifest.md) and [GitHub snapshot](github-baseline.json) | Baseline, ownership, decision history and overlap evidence |

The master JSON files are arrays. They preserve original candidate/opportunity fields rather than reducing the investigation to a dependency list. CSV list/object cells contain JSON so exact source references and structured validation requirements remain recoverable; opportunity CSV also expands the nine scores into numeric columns. The added `consolidated_status` describes the bounded component, not blanket approval of its project. Opportunity ranking is deterministic by descending score then ID; identical scores are not materially different priorities.

Of 73 candidates, 72 retain exact inspected commit SHAs. The ISDA record retains the official version and explicitly reports that its C archive was not acquired; Rateslib was screened for rights rather than deeply assessed for financial incorporation. No claim of complete source, transitive dependency or vulnerability review is made for blocked leads. Original effort estimates are **judgments**, not measured savings or guaranteed delivery dates.

## Repository baseline and architecture

The baseline was fetched from `origin/main`; the session manifest records the initial clean checkout and instruction loading. Current source and tests are the evidence of implementation. Roadmap entries, historical acquisition documents and PR descriptions are planning/overlap evidence only.

The [canonical roadmap data](../../roadmap/data/roadmap-items.yml) and [generated roadmap summary](../../roadmap/generated/ROADMAP_SUMMARY.md) identify relevant work in provider observation integrity, retained research inputs, synthetic worlds, bond analytics, financial arrangements, bounded stress and numerical verification. The summary has its own snapshot date; it is not a substitute for current code. The [GitHub snapshot](github-baseline.json) retains 15 open PRs and 50 recent open issues. Relevant overlaps include [Polygon reference review #4383](https://github.com/rodoHasArrived/Meridian-main/pull/4383), [round-lot evidence #4480](https://github.com/rodoHasArrived/Meridian-main/pull/4480), [walk-forward promotion evidence #4469](https://github.com/rodoHasArrived/Meridian-main/pull/4469) and [commission integration #4427](https://github.com/rodoHasArrived/Meridian-main/pull/4427). This batch does not implement those scopes. Open/merged status is time-sensitive and must be refreshed before a subsequent batch.

[global.json](../../../global.json) selects the .NET 10 SDK family. The selected [Optimization](../../../src/Meridian.Optimization/Meridian.Optimization.csproj), [QuantScript](../../../src/Meridian.QuantScript/Meridian.QuantScript.csproj) and host projects target `net10.0`. [WPF](../../../src/Meridian.Wpf/Meridian.Wpf.csproj) uses `net10.0-windows10.0.19041.0` on Windows and a minimal non-Windows stub; compiling that stub is not Windows UI validation. The existing HiGHS package carries Windows, Linux and macOS runtime assets, with exact supported RIDs in its component record. Testing one execution environment does not establish all-platform compatibility.

### Current capability inventory

| Domain | Current source-backed capability | Consequence |
|---|---|---|
| Instrument economics | [QLNet price check](../../../src/Meridian.Instruments/FixedIncome/Verification/QlNetBondPricingCheck.cs), [declared-term schedule check](../../../src/Meridian.Instruments/FixedIncome/Verification/QlNetBondScheduleCheck.cs) | Fixed/zero-bond verification already exists; floating/exercise support is a bounded extension |
| Contract lifecycle | [FinancialArrangementBuilder](../../../src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementBuilder.cs) | Generalized typed contractual projection already exists; ACTUS is a crosswalk/oracle lead |
| Financing | [ServicingSchedule](../../../src/Meridian.FSharp.DirectLending.Aggregates/ServicingSchedule.fs), [LoanAccountingProjector](../../../src/Meridian.Application/DirectLending/LoanAccountingProjector.cs) | Schedule verification can expand; external engines must not acquire journal authority |
| Optimization | [Engine](../../../src/Meridian.Optimization/OptimizationEngine.cs), [minimum variance](../../../src/Meridian.Optimization/Portfolio/MinimumVariancePortfolio.cs), [cash-flow matching](../../../src/Meridian.Optimization/CashFlowMatching/CashFlowMatchingOptimizer.cs), [lot relief](../../../src/Meridian.Optimization/LotRelief/LotReliefOptimizer.cs) | Native solver, named constraints and explicit outcomes already exist |
| Numerical admission | [Math.NET-backed matrix analysis](../../../src/Meridian.Optimization/QuadraticMatrixAnalysis.cs) | Eigensolver acquisition is complete; preserve independent residual checks |
| Risk | [Account stress](../../../src/Meridian.Risk/Scenarios/LinearAccountStressModel.cs), [swap projection](../../../src/Meridian.Instruments/Derivatives/SwapProjectionService.cs) | Advanced exposure models need governed additional inputs, not new positions of record |
| Provider acquisition | [FRED as-of](../../../src/Meridian.Infrastructure/Adapters/Fred/FredHistoricalDataProvider.AsOfSnapshot.cs), [New York Fed](../../../src/Meridian.Infrastructure/Adapters/NewYorkFed/NewYorkFedReferenceRateProvider.cs), [ECB FX](../../../src/Meridian.Infrastructure/Adapters/Ecb/EcbReferenceFxSource.cs) | Preserve native evidence and units; add specific missing datasets |
| Reference and filings | [EDGAR parser](../../../src/Meridian.Infrastructure/Adapters/Edgar/EdgarSecurityDocumentParser.cs), [OpenFIGI client](../../../src/Meridian.Infrastructure/Adapters/OpenFigi/OpenFigiClient.cs) | Basic fund holdings and identifier lookup exist; richer derivative interpretation is new |
| Connectivity | [FIX read-only adapter](../../../src/Meridian.Connectivity.Fix/README.md), [IB gateway](../../../src/Meridian.Infrastructure/Adapters/InteractiveBrokers/IBBrokerageGateway.cs) | Extend current transport/readiness boundaries; avoid duplicate sessions |
| Structured statements | [OFX parser](../../../src/Meridian.FinancialOperations/Reconciliation/Connectors/Ofx/OfxDocumentParser.cs), [connector contracts](../../../src/Meridian.FinancialOperations/Reconciliation/Connectors/StatementConnectorContracts.cs) | Existing bounded import is not acquired from LibOFX; add semantic conformance only where needed |
| Accounting verification | [Currency-aware journals](../../../src/Meridian.Ledger/JournalEntry.cs), [Ledger differential](../../../build/scripts/verification/ledger-differential.py), [tests](../../../tests/scripts/test_ledger_differential.py) | An optional explicit-USD external comparator already detects a deliberately changed balanced correction |
| Performance | [PerformanceStatistics](../../../src/Meridian.FSharp.Trading/PerformanceStatistics.fs), [fund TWR](../../../src/Meridian.Ledger/FundClassTimeWeightedReturn.cs) | External metrics must declare annualization, cash-flow timing and downside conventions |
| Research and external engines | [Walk-forward service](../../../src/Meridian.Backtesting/WalkForward/WalkForwardService.cs), [component catalog](../../../src/Meridian.Backtesting/Interop/ExternalComponentCatalog.cs), [reconciler](../../../src/Meridian.Backtesting/Interop/CrossEngineReconciler.cs) | LEAN ports and Nautilus interoperability already exist; coordinate with their initiatives |
| Local analytical infrastructure | [DuckDB workbench](../../../src/Meridian.Storage/Query/DuckDbQueryService.cs), [Arrow schema](../../../src/Meridian.Storage/Export/AnalysisExportService.ArrowSchema.cs) | Add scoped financial snapshots and semantic conformance rather than a second operational database |
| Reliability | [Seeded worlds](../../../tests/Shared/SyntheticFinance/SyntheticScenarioGenerator.cs), [independent oracle](../../../tests/Shared/SyntheticFinance/SyntheticPortfolioOracle.cs), [FsCheck properties](../../../tests/Meridian.FSharp.Tests/LedgerReversalPropertyTests.fs) | Extend existing generators and failure detection; a generic synthetic framework is already present |
| Calendars and indicators | [Calendar differential](../../../build/scripts/verification/exchange-calendar-differential.py), [indicator service](../../../src/Meridian.Instruments/Indicators/TechnicalIndicatorService.cs) | Pinned XNYS verification and Skender indicators already exist |

The current extension seams are [provider modules](../../../src/Meridian.ProviderSdk/IProviderModule.cs), [calendar providers](../../../src/Meridian.ProviderSdk/ITradingCalendarProvider.cs), [brokerage observation contracts](../../../src/Meridian.Execution.Sdk/IBrokerageAccountSync.cs), the optimization engine, shared financial services and contained external-engine workers. None of the findings justifies a universal interoperability framework before a second concrete implementation demonstrates a shared need.

## Consolidated findings from passes A–T

Each row summarizes an independent source investigation. The linked lane report retains the detailed comparisons and exact test/package references.

| Pass | Findings and disposition |
|---|---|
| **A — Instrument analytics** | QLNet's floating-coupon implementation offers a natural native independent check beyond current fixed/zero coverage. QuantLib shares lineage with QLNet, so agreement is not wholly independent model evidence. Strata supplies another model family. FinancePy's OAS-named discount method alone does not establish callable optionality. [QLNet source](https://github.com/amaggiulli/QLNet/blob/d43938fb047f03d425f0a2ba64ebf0ca472ca237/src/QLNet/Instruments/Bonds/FloatingRateBond.cs) · [analytics pass](analytics-contracts-optimization.md#pass-a--institutional-instrument-analytics) |
| **B — Contract lifecycle** | Current Meridian arrangement projection already fills the architectural role. ACTUS dictionary/specification/tests can support a vocabulary crosswalk, but the public service requires an unverified core artifact and includes a time-dependent fallback horizon. Block engine adoption until exact core source, rights and deterministic input bounds are established. [ACTUS wrapper](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/src/main/java/org/actus/webapp/controllers/EventController.java) |
| **C — Optimization** | Existing HiGHS solves the selected scenario LP. Confidence and tail-probability names differ across upstream libraries; the new API names confidence explicitly. No clipping or renormalization may repair an invalid proposed allocation. [HiGHS wrapper](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs) · [PyPortfolioOpt formulation](https://github.com/PyPortfolio/PyPortfolioOpt/blob/a6638d2e06dae6f444fd022cfd4b3c528902a85b/pypfopt/efficient_frontier/efficient_cvar.py) |
| **D — Data acquisition** | Acquire IMF dimensions, ECB term curves and rich EDGAR holdings selectively. Native FRED/NYFed evidence is already strong. OpenBB ECB uses prior-date selection and duplicate overwrite; SOFR drops revision metadata. Preserve raw data before transformation and validate dates/units independently. [ECB source](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/ecb/openbb_ecb/models/yield_curve.py) · [data pass](data-connectivity-reference.md#pass-d--financial-data-provider-acquisition) |
| **E — Connectivity** | Extend existing FIX authenticated transport and IB conformance. CCXT has native C# adapters; choose one exchange stack for one named venue. Current StockSharp rights block incorporation. Protocol success never grants trading authority. [QuickFIX/n transport](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/QuickFIXn/Transport/SslStreamFactory.cs) |
| **F — Risk** | ORE supplies actual valuation/exposure/XVA machinery but needs governed trades, netting, collateral, calibration and scenario contracts. New expected-shortfall allocation is the bounded near-term slice; ORE and stochastic swap workers remain follow-ups. [ORE source](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/orea/engine/valuationengine.cpp) |
| **G — Accounting verification** | Keep Meridian's ledger. Existing explicit-USD Ledger comparison is a foundation for multi-commodity/population completeness checks. TigerBeetle pending/posted semantics and other engines are possible independent oracles, not replacements. Balanced entries alone cannot prove economic completeness. [Ledger source](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/src/balance.cc) · [verification pass](verification-research-infrastructure.md#pass-g--independent-accounting-verification) |
| **H — Financing** | Fineract's embeddable progressive schedule generator is narrower than the whole banking platform, but still depends on loan modules. Prove the bundle and BigDecimal/rounding semantics before using it as a schedule oracle. Governed amendments and postings remain native. [Fineract source](https://github.com/apache/fineract/blob/94ea7ca5c06be147c606385c9eaad650fd8ad308/fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java) |
| **I — Performance** | QuantStats/Portfolio Performance can provide convention-aware independent checks; Alphalens adds factor diagnostics. Current 365-period and negative-only downside conventions differ from QuantStats defaults. Align cash flows, frequencies and currencies before classifying differences. [QuantStats source](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py) |
| **J — Analytical workbench** | DuckDB and Arrow are already integrated. Prioritize immutable scoped portfolio/accounting snapshots and independently parsed decimal checks. Arrow core and .NET versions are distinct release streams. QuestDB waits for a representative measured benefit. [Arrow .NET source](https://github.com/apache/arrow-dotnet/blob/16b2f81da5a1e03bcf495863cc1f64218f5d452a/src/Apache.Arrow/Arrays/Decimal128Array.cs) |
| **K — Automated research** | Optuna can replace expensive grid enumeration inside existing walk-forward evaluation, but COMPLETE may include infinite objectives; Meridian needs its own finite/feasible gate. Qlib waits on point-in-time feature and artifact policies. MLflow should export, not own, retained evidence. [Optuna test source](https://github.com/optuna/optuna/blob/9fa7c90e431008144a828c90b4e09c5a347df06e/tests/study_tests/test_optimize.py) |
| **L — Execution research** | HftBacktest provides reusable queue mechanics, while historical aggregated depth does not reveal actual queue position. Coordinate depth/latency work with existing LEAN/Nautilus contracts and current commission work. Source-head capability does not prove pinned-wheel behavior. [HftBacktest source](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs) |
| **M — Calendars/reference** | XNYS differential verification already exists. Extend to versioned international intervals and retained drift receipts through current provider contracts. Exchange calendars and settlement calendars remain distinct; related upstream calendar families are not fully independent oracles. [calendar source](https://github.com/gerrymanoim/exchange_calendars/blob/eb6e13dbd430ab3dfc9770d19a419defa99b626f/exchange_calendars/exchange_calendar_xnys.py) |
| **N — Synthetic worlds** | Existing seeded generator, separate oracle and deliberate faults are valuable foundations. Add mixed/cross-currency histories and external-oracle disagreement categories; retain seeds, versions, assumptions and full event population. [FsCheck machinery](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/StateMachine.fs) · [native oracle](../../../tests/Shared/SyntheticFinance/SyntheticPortfolioOracle.cs) |
| **O — Numerical safety** | Preserve decimal boundary semantics, financial-unit tolerances and independently checked residuals. Existing Math.NET roots can be compared before replacing bounded native algorithms. A SciPy HiGHS wrapper is not an independent solver against HiGHS. [Math.NET source](https://github.com/mathnet/mathnet-numerics/blob/84e9432bc1e8a6b2ae7acd32cda4175abeaeaed1/src/Numerics/RootFinding/Brent.cs) |
| **P — Reliability** | Reuse already pinned FsCheck for mixed accepted/rejected/duplicate/replay histories. Add Coyote only for a bounded race problem that justifies rewriting; Hypothesis only for Python-owned contracts. A passing example or exhausted search is not proof of all interleavings. [FsCheck source](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/StateMachine.fs) |
| **Q — Interchange** | Extend current structured OFX and FIX evidence, and preserve SDMX dimensions/status. FinTS remains conditional on demand, read-only scope and rights. LibOFX correction/currency semantics are useful comparison material; process isolation is not a GPL exemption. [LibOFX source](https://github.com/libofx/libofx/blob/ea5d1cb71a6319b689a87249d53c96f719821113/lib/ofx_container_transaction.cpp) |
| **R — Application integration** | The selected workflow is available through existing QuantScript and an inspectable example; no frontend rewrite is needed. Future capabilities should expose inputs, version, limitations and unavailable outcomes through existing surfaces. Engineering-only acquisitions need reproducible commands and deliberate-negative evidence. [QuantScript entry point](../../../src/Meridian.QuantScript/Compilation/QuantScriptGlobals.cs) |
| **S — Supply chain** | License the exact component and version, not a project name. Current OpenBB is Apache-2.0, StockSharp proprietary, Rateslib restricted, and Nautilus development differs from pinned 1.231.0. Deferred packages still need distribution/SBOM/advisory review. [StockSharp license](https://github.com/StockSharp/StockSharp/blob/085fc220d6578aef47a3c77350499b547d3c1db8/LICENSE) · [Rateslib license](https://github.com/attack68/rateslib/blob/1c4e6f060e1b251f166221a03323336c295ba68a/LICENCE) |
| **T — Creative combinations** | Prioritize feasible-risk evidence, contract-to-ledger consistency, convention/assumption drift, semantic interchange and source-normalization discrepancy reports. These combinations derive from inspected implementation behavior. Only the selected expected-shortfall workflow is newly implemented here; others remain proposals. [Full roadmap](roadmap.md) |

## Selected implementation batch

### Financial workflow and input contract

The new [request/result types](../../../src/Meridian.Optimization/Portfolio/ExpectedShortfallModels.cs) represent 1–256 long-only assets and 1–2,000 complete joint return scenarios. Each asset declares its identity, currency and weight bounds. Each scenario declares a unique ID, strictly positive probability, complete asset return map and availability instant. Historical scenarios additionally declare an observation date. The dataset identifies a version, source reference, information cutoff, return horizon, required nonempty return basis and synthetic/historical/hypothetical origin.

Probabilities must sum to exactly one in decimal; the adapter does not infer equal weights or normalize an invalid distribution. Returns are simple fractions over one common horizon. Confidence is in [0,1); tail mass is one minus confidence. Every asset uses the single request currency. FX conversion, leverage, short payoffs below -100%, prices/quantities, fees, taxes and liquidity assumptions are not inferred. Cash must be supplied as an explicit asset. [Admission/model source](../../../src/Meridian.Optimization/Portfolio/ExpectedShortfallModel.cs)

The optimization is fully invested and supports individual and named-group bounds, a minimum probability-weighted expected return and an optional expected-shortfall ceiling. For scenario loss `L(s) = -sum(return(s,j) * weight(j))`, the model minimizes:

`threshold + sum(probability(s) * excess(s)) / (1 - confidence)`

with each excess at least zero and at least scenario loss minus threshold. The binary64 LP is scaled for conditioning. Mature HiGHS machinery performs solving, status handling and primal/dual extraction; original Meridian code builds the financial model and controls admission.

### Independent financial checks

The [financial verifier](../../../src/Meridian.Optimization/Portfolio/ExpectedShortfallVerifier.cs) uses the published weights and original decimal financial inputs, independently of the LP threshold/excess variables. It recomputes budget, bounds, group limits, return targets, scenario returns/losses and allocated currency amounts. It sorts losses and consumes exactly the required probability mass, including a fraction of the cutoff scenario. Negative expected shortfall remains negative when even the worst tail contains gains.

It checks return-space and currency-space objective agreement, so decimal underflow on tiny fractions cannot silently certify a materially different large-notional amount. Explicit tolerances are retained; binary floating-point optimization and finite decimal arithmetic are not exact-real calculations. Existing [structural/primal verification](../../../src/Meridian.Optimization/SolutionVerifier.cs) and [continuous dual/KKT checks](../../../src/Meridian.Optimization/ContinuousOptimality.cs) remain part of result admission. These are independent recomputations within declared numerical budgets, not independent human approval or a guarantee of future investment outcomes.

A failed financial or numerical check withholds the plan. Invalid inputs, infeasibility, missing native runtime, solver failure, timeout and cancellation do not become recommendations. The existing adapter bounds native solving by its time limit and discards cancelled results afterward; it **does not yet call the upstream cooperative cancellation overload**. That remains OP-ANA-20.

### User access and reproducibility

Existing QuantScript adds `MinimizeExpectedShortfall(request)` beside current optimization helpers. The [synthetic script](../../examples/quant-script/expected-shortfall.csx) displays status, model/solver identity, declared evidence, assumptions, allocations, scenario-tail contributions and financial checks. It tests `IsUsable` before accessing the plan.

Users can inspect `OptimizerAvailability()` and the returned diagnostics. Existing QuantScript activation and worker-isolation rules remain controlling. No new browser page, WPF view, database schema or deployment service is introduced.

The result retains a defensive read-only input snapshot and model version `weighted-expected-shortfall-v1`, together with solver identity and tolerances. This is **in-memory replay support**. It neither proves source authenticity nor supplies durable persistence, a research Evidence Vault receipt, a cryptographic attestation or a version-stable guarantee across future solver changes.

### Exact code reuse and original work avoided

| Element | Treatment |
|---|---|
| HiGHS 1.16.1, commit `ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da` | Existing unmodified native package and official C# wrapper; exact package/source provenance and redistribution text retained |
| Model loading, LP solving, primal/dual/status extraction | Actual upstream algorithm and API reuse via the existing backend |
| Meridian constraint admission, weighted financial formulation, decimal tail verifier, result contract and QuantScript helper | Original integration/model code; not described as copied upstream implementation |
| Riskfolio-Lib and PyPortfolioOpt | Source-based formulation and semantic references only; no new dependency or copied financial code |
| HiGHS notices and stale source attribution | Exact reviewed package source recorded and MIT text copied into output/package content; version remains unchanged |

References: [official wrapper](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs), [upstream LP tests](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/check/TestLpSolvers.cpp), [Riskfolio formulation](https://github.com/dcajasn/Riskfolio-Lib/blob/344b899eb72e5636330647f08e3c5d88a8f71a84/riskfolio/src/Portfolio.py), [PyPortfolioOpt formulation](https://github.com/PyPortfolio/PyPortfolioOpt/blob/a6638d2e06dae6f444fd022cfd4b3c528902a85b/pypfopt/efficient_frontier/efficient_cvar.py), [Meridian component record](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md).

Reuse avoids writing and maintaining an LP algorithm, presolve/scaling, numerical factorization, solver termination diagnostics and primal/dual extraction. It does not eliminate the financial model, authority boundaries or independent tests. OP-ANA-01 estimates 3–7 engineer-days for the bounded integration; that estimate is judgment, not measured project time. The register explains effort avoidance per component. No counterfactual productivity experiment was performed.

### Regression acceptance

The source fixtures cover independent expectations such as:

| Synthetic scenario | Independently derived expectation |
|---|---|
| Two equiprobable regimes: A returns -20%, +10%; B +5%, -10%; confidence 50% | Intersect the two losses: A = 1/3, B = 2/3, expected shortfall = 1/30 |
| Losses 10%, 4%, -2%, with probabilities 10%, 20%, 70%; confidence 75% | Consume 10% mass at 10% loss and 15% at 4%: expected shortfall = 6.4% |
| Positive returns 2%, 5%, equal probabilities; confidence 50% | Expected shortfall = -2%, with no zero floor |
| Risky returns -20%, +40% versus explicit zero-return cash, equal probabilities; target mean 5% | Risky weight 50%, cash 50%, expected shortfall 10%; target above 10% is infeasible |

[Financial tests](../../../tests/Meridian.Optimization.Tests/ExpectedShortfallPortfolioTests.cs), [failure/adversarial tests](../../../tests/Meridian.Optimization.Tests/ExpectedShortfallFailureTests.cs), [generated tests](../../../tests/Meridian.Optimization.Tests/ExpectedShortfallGeneratedTests.cs) and [QuantScript integration tests](../../../tests/Meridian.QuantScript.Tests/ScriptRunnerTests.cs) are the implementation evidence locations. Their existence is not a pass claim. Exact executed commands, counts, exclusions and any measured workloads belong to [validation.md](validation.md).

## Prioritization and program decisions

Scores use acceleration 20%, user value 20%, correctness/reliability 15%, expansion 10%, architectural compatibility 10%, maintainability 10%, licensing simplicity 5%, readiness 5% and resource efficiency 5%. Ratings are subjective 1–5 judgments; score = sum(weight × rating / 5). Licensing blocks and unmet prerequisites override ranking. The numerical score does not certify feasibility, economic suitability or ROI.

| Rank | Opportunity | Score / 100 | Simpler competing alternative |
|---:|---|---:|---|
| 1 | OP-ANA-01: Scenario-tail-loss allocation through the existing HiGHS engine | 97 | Evaluate supplied allocations with a read-only expected-shortfall calculator; easier, but cannot find constrained allocations. |
| 2 | OP-ANA-02: QLNet floating-coupon schedule and pricing cross-check | 90 | Use independent hand-calculated single-period fixtures only; less dependency work but narrower model comparison. |
| 3 | OP-ANA-05: Cash-aware discrete allocation of proposed portfolio weights | 90 | Greedy rounded allocation with explicit cash residual and no optimality claim. |
| 4 | VOP08: Expose governed portfolio and accounting snapshots to the existing SQL workbench | 89 | Provide fixed CSV extracts and curated reports without arbitrary SQL. |
| 5 | DATA-OP-10: Use QuickFIX/n authenticated transport in the existing read-only drop-copy adapter | 87 | Continue documented operator-managed TLS tunnel with validation checklist and diagnostics. |
| 6 | OP-ANA-14: Contract-to-ledger consistency fixture pipeline | 85 | Hand-authored purchase/payment/fee examples without external oracle. |
| 7 | VOP01: Shrink mixed ledger operation histories to reproducible financial counterexamples | 85 | Add a small table of hand-written mixed histories to the current reversal tests. |
| 8 | VOP13: Use adaptive search inside existing walk-forward evaluation with finite objective guards | 85 | Keep a bounded native grid or seeded random search. |
| 9 | OP-ANA-06: Explain infeasible ALM/portfolio models using HiGHS conflict evidence | 84 | Report each input limit and simple bound contradictions without solver conflict extraction. |
| 10 | OP-ANA-15: Numerical error budgets expressed in financial units | 84 | Document tolerance constants without additional result fields. |
| 11 | VOP09: Certify cross-language Arrow financial interchange | 84 | Extend existing native Arrow tests with more schema/error cases. |
| 12 | VOP19: Generate cross-currency worlds with external-oracle disagreement classification | 82 | Extend current fixed-seed oracle fixtures with two currencies and documented timing cases. |

The [roadmap](roadmap.md) dispositions all twelve programs and groups follow-ups into coherent batches. Near-term priorities are native verification, quantity-aware proposed allocations, scoped analytical snapshots and financial invariants. Specialized JVM/Python services wait for concrete model inputs and demonstrable benefits. Current provider foundations and external trading-engine work remain owners of their respective seams.

## Licensing and supply-chain decisions

| Finding at inspected version | Decision |
|---|---|
| HiGHS MIT, existing 1.16.1; Math.NET MIT and QLNet BSD-3-Clause already pinned | Reuse existing foundations; keep exact versions and notices. No new dependency version in this batch |
| Current OpenBB Apache-2.0 after v5 licensing transition and OpenBQ stewardship change | Review exact provider/component and transitive packages; historical AGPL releases retain their original terms |
| Current StockSharp custom proprietary notice; Rateslib noncommercial/commercial source-available rights | Reject incorporation under the reviewed rights |
| ACTUS Apache wrapper, CC-BY-SA dictionary/spec/tests, unverified core artifact | Treat as separate components; core adoption blocked; fixture/spec reuse requires explicit rights review |
| ISDA custom Public License 1.0 and controlled official download | Source archive not acquired; defer until normal acquisition and exact-version review |
| FinancePy/cvxportfolio GPL; Beancount/hledger/LibOFX copyleft; FinTS LGPL | Conditional future use only after review of the intended distribution; external process isolation is not an exemption |
| Nautilus pinned 1.231.0 LGPL-3.0-or-later versus current development LGPL-3.0-only | Keep license conclusions tied to the exact source/runtime; no automatic upgrade |
| Hypothesis current MPL-2.0; Actual Budget root MIT/component ISC; Arelle plugin variants | Avoid stale blanket labels; resolve component-level notices before incorporation |
| CCXT C# wildcard dependency; newer CryptoExchange.Net transitive packages; separate Arrow release streams | Resolve exact lock/compatibility/package provenance before future adoption |
| Financial provider code versus underlying data | Software rights do not grant data access or redistribution; review dataset terms independently |

Exact license links and review limits are retained per record; see the three S-pass sections for source details. The selected component record owns package integrity, upgrade procedure, native assets and transitive dependency findings. A point-in-time advisory query is not a full security audit; unexecuted queries are not represented as successful.

## Status, limitations and review requirements

| Category | Current state |
|---|---|
| **Already implemented at baseline** | Native provider, financial, verification, SQL, Arrow and interop foundations listed above |
| **Newly implemented in this draft** | Weighted expected-shortfall model, original-financial-input verification, typed replay snapshot, QuantScript helper/example and regression source |
| **Partially implemented** | Existing QLNet, FIX, calendar, Ledger, DuckDB/Arrow, FsCheck and external-engine foundations with proposed narrower extensions |
| **Proposed** | Most of the 57 opportunity portfolio; each records scope, competing alternative and prerequisites |
| **Blocked by licensing/dependencies** | Current StockSharp/Rateslib rejected; ACTUS core unresolved; ISDA source unacquired; conditional copyleft/component attribution reviews remain |
| **Blocked by architectural prerequisites** | Advanced exposure/netting, point-in-time Qlib features and depth/queue replay contracts |
| **Not delivered** | Durable expected-shortfall result vault; browser/WPF feature pages; trade quantities; fees/taxes; multi-currency conversion; live execution; ledger changes; advanced risk services |

Human review must examine probability/confidence conventions, explicit unsupported inputs, original financial constraints, numerical and currency tolerances, signs, version provenance, deliberate fault detection and authority separation. Review also confirms the exact component license and distributed notices. Separate AI critique is useful evidence but does not satisfy independent human approval.

No production-provider mutation, live financial order, account change, fund transfer or merge is authorized by this assessment. The work remains a Level 2 draft until applicable validation and independent review are complete. Performance/resource findings must be read in [validation.md](validation.md); language/runtime choice and upstream popularity are not performance evidence.

Subsequent agents should start from the candidate's immutable sources, inspect current Meridian code and active overlap again, choose one concrete workflow, preserve its original inputs and prove both valid output and deliberate-negative detection. They should not equate a recommendation label, source test file or planning score with an implemented and verified capability.
