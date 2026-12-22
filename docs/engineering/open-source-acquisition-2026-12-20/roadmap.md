# Strategic acquisition roadmap and opportunity portfolio

**Status:** supporting roadmap; proposals are not implementation claims.
**Owner:** core-team. **Reviewed:** 2026-12-20 (America/Phoenix).
**Baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`.
**Parent:** [Acquisition assessment](README.md). **Execution evidence:** [validation.md](validation.md).

## Decision sequence

The current draft implements one coherent financial workflow: **probability-weighted expected-shortfall allocation through existing HiGHS and QuantScript**. Its contribution is a usable financial model with independently re-evaluated constraints and tail losses, not a newly installed solver foundation. The next batches below are recommendations based on current source, architecture and licensing. Their order may change with a named institutional use case or a resolved prerequisite.

All effort and acceleration estimates are subjective engineering judgments. The complete [ranked JSON](ranked-opportunities.json) and [CSV](ranked-opportunities.csv) retain every original score, alternative and acceptance test. Shared infrastructure means individual effort estimates should not be summed into a project forecast. Development-time avoidance is not measured elapsed time, and an upstream language or star count is not evidence of resource efficiency.

The initial twelve program names remain useful work categories, but they are not twelve new platforms. Programs 1/2/3/6 share current instrument, contract and optimization services; 7/11 share existing invariant and evidence conventions; 4/5 use current provider/connection SDKs; 9 is a read-only analytical extension; 10/12 consume governed research artifacts and current external-engine boundaries.

## Disposition of all twelve strategic programs

| Program | Disposition and current foundation | Bounded next acquisition | Dependencies and required evidence |
|---|---|---|---|
| **1. Institutional instrument analytics** | **Retain and extend.** Native QLNet fixed/zero verification and numerical safeguards already exist. | QLNet floating-coupon comparison first; Strata credit or advanced QuantLib only for a defined unsupported instrument. | Governed term/fixing/calendar inputs; declared support matrix; independently calculated price/accrual and measure-specific tolerances. [QLNet source](https://github.com/amaggiulli/QLNet/blob/d43938fb047f03d425f0a2ba64ebf0ca472ca237/src/QLNet/Instruments/Bonds/FloatingRateBond.cs) |
| **2. Financial contract lifecycle** | **Retain native authority; use independent schedule engines.** The FinancialArrangement builder and lending schedules exist. | Fineract embeddable schedule oracle; optional ACTUS vocabulary crosswalk. | Demonstrate a manageable Fineract dependency bundle. ACTUS core source/artifact/license remains blocked; specification/test ShareAlike duties are separate. Compare principal conservation, effective dates and final payment. [Fineract source](https://github.com/apache/fineract/blob/94ea7ca5c06be147c606385c9eaad650fd8ad308/fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java) |
| **3. Universal financial optimization** | **Existing foundation; selected extension delivered in draft.** HiGHS and native LP/MIP/QP checks already exist. | Current weighted ES; later cash-aware discrete quantities, infeasibility explanations and cooperative interruption. | Quantities need governed price/lot/multiplier/currency inputs. Every solved proposal must satisfy original constraints after any conversion; never auto-relax or normalize. [HiGHS API](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs) |
| **4. Financial data acquisition** | **Narrow dataset expansion.** Native FRED/NYFed/ECB-FX/EDGAR/OpenFIGI are already present. | Rich N-PORT derivatives, IMF/SDMX dimensions or ECB curves, one demand-backed dataset per first worker. | Source data rights, raw evidence, publication/observation distinction, units/dimensions, bounded pagination and missing-data semantics. [EdgarTools](https://github.com/dgunning/edgartools/blob/35d5e1227372626fbfe6c947fa08890aa54142bc/edgar/funds/reports.py) · [SDMX](https://github.com/khaeru/sdmx/blob/beaac45bd1e8ad15fb4525d3373d3bacbb3dece0/sdmx/client.py) |
| **5. Institutional connectivity** | **Extend current adapter boundaries.** Read-only FIX and IB lifecycle/account observation already exist. | QuickFIX/n authenticated transport; then one chosen native crypto stack or a demanded FinTS institution. | Confirm current pinned API, operator configuration, identity/certificate lifecycle and simulated recovery. Current StockSharp incorporation rejected; no live orders authorized. [QuickFIX/n](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/QuickFIXn/Transport/SslStreamFactory.cs) |
| **6. Risk and exposure** | **Near-term native scenarios; defer large exposure engines.** Account stress and swap projections already exist. | Weighted ES now; bounded Strata/finmath comparison later; ORE exposure only when legal/economic scope is complete. | Governed netting sets, collateral, trade population, market curves, calibration, model configurations and seeds. Exposure output never becomes positions of record. [ORE](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/orea/engine/valuationengine.cpp) |
| **7. Independent financial verification** | **Extend current oracles.** Currency-aware ledger checks, QLNet comparison and a synthetic USD Ledger CLI comparator exist. | Multi-commodity/event-population Ledger comparison, contract-to-ledger schedules and financial-unit error budgets. | Explicit export population and every leg; no inferred balancing; independent expected events; deliberate economically wrong balanced posting detection. [Ledger](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/src/balance.cc) |
| **8. Performance and attribution** | **Supplement native returns; do not replace reports.** PerformanceStatistics and fund TWR already exist. | QuantStats convention-aware comparison; Portfolio Performance IRR oracle; factor diagnostics when point-in-time inputs are ready. | Cash-flow timing, valuation frequency, fees, currency, annualization, downside population, root existence and nonconvergence must be explicit. [QuantStats](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py) |
| **9. Local financial analytics** | **Expand existing embedded infrastructure.** DuckDB.NET and exact Arrow export already exist. | Scoped immutable portfolio/accounting snapshots and cross-language decimal/semantic conformance. | Tenant/account/book/time scope, source cutoff and exact numeric domain; read-only access to retained copies. QuestDB requires measured benefit including integration cost. [Arrow .NET](https://github.com/apache/arrow-dotnet/blob/16b2f81da5a1e03bcf495863cc1f64218f5d452a/src/Apache.Arrow/Arrays/Decimal128Array.cs) |
| **10. Automated quantitative research** | **Bounded optional acquisitions.** Native walk-forward and promotion authority remain. | Optuna adaptive trials and one ML.NET anomaly use case; defer full Qlib/MLflow platforms. | Resolve #4469 overlap; finite/feasible objective gate; point-in-time feature availability, fit windows, model/version identity and trusted artifact policy. [Optuna](https://github.com/optuna/optuna/blob/9fa7c90e431008144a828c90b4e09c5a347df06e/tests/study_tests/test_optimize.py) |
| **11. Reliability and synthetic testing** | **Extend existing FsCheck and financial worlds.** Do not introduce another generic generator. | Mixed accepted/rejected/replay histories with shrinking; external-oracle disagreement classes; Python Hypothesis only for real worker boundaries. | Reproducible seed/version/history, meaningful independent expected state and deliberate-negative detection. Coyote waits for a bounded race that justifies instrumentation. [FsCheck](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/StateMachine.fs) |
| **12. Advanced execution research** | **Coordinate with the existing LEAN/Nautilus initiative.** Preserve supported source/runtime pins. | Queue/depth/latency scenarios from HftBacktest or supported Nautilus capabilities. | Retained event ordering, venue conventions, observable-versus-modeled distinction and maintenance review. Respect #4427 commission overlap. [HftBacktest](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs) |

## Coherent implementation batches

### Batch 0 — Weighted scenario risk allocation: current draft

**Opportunity:** OP-ANA-01. **Actual reuse:** unmodified `Highs.Native` 1.16.1 and existing Meridian engine. **References only:** Riskfolio/PyPortfolioOpt formulations.

The draft supplies long-only, fully invested, one-currency weights over explicitly weighted complete scenarios. It admits bounds, groups, target return and loss ceiling; reports source/model/solver assumptions; recomputes tail losses and original monetary/weight constraints; and offers QuantScript discovery and a synthetic example. It does not acquire order, ledger or canonical-identity authority. The replay snapshot is in memory, not a durable result vault.

The implementation's source acceptance fixtures include analytic one-third/two-thirds allocation, 6.4% fractional weighted tail, negative tail loss, infeasibility, invalid probabilities, source-availability declarations, numerical conversion and failed-result withholding. Their executed status is reported only in [validation.md](validation.md). This batch has no frontend or database schema change.

**Why selected:** the financial gap is distinct, solver infrastructure already exists, the exact package is pinned and permissive, external runtime requirements do not expand, and independent synthetic expectations are small enough to inspect. A read-only ES calculator is the simpler alternative; it would not solve constrained allocations.

### Batch 1 — Native financial verification and reproducible counterexamples

**Core opportunities:** OP-ANA-02, VOP01 and OP-ANA-15. Select one bounded implementation slice per PR.

Extend QLNet to a declared floating-rate support subset, or add mixed ledger command histories to already pinned FsCheck, while expressing disagreements in financial units. These options reuse managed dependencies and current service/test surfaces. They require fresh independent conventions and counterexamples rather than tests that repeat the implementation.

**Accept when:** observed fixings cannot be silently projected, unsupported economics are explicit, every command updates an independent per-currency expectation, a deliberate defect is detected and minimized, and retained version/tolerance information explains material differences.

**Simpler alternatives:** single-period hand calculations; a short table of fixed histories; documented existing tolerance constants. Choose them when the proposed generalized coverage has no demonstrable additional failure-detection value.

### Batch 2 — Reviewable portfolio proposals

**Core opportunities:** OP-ANA-05, OP-ANA-06 and OP-ANA-20.

Turn already computed weights into proposed quantities with explicit cash/lot conventions; explain conflicts in named financial constraints; connect existing upstream cooperative cancellation only after bounded race/status tests. These are extensions of the current optimizer, not a separate model orchestration platform.

**Dependencies:** canonical identity, price basis, currency, quantity increment, multiplier, approved quantity domain and an explicit cash-residual policy. Solver-IIS evidence explains incompatibility but must not silently relax it. Do not confuse optional cooperative interruption with the current adapter's time-limit and post-cancellation behavior.

**Accept when:** post-conversion constraints are independently rechecked, monetary conservation holds within an explicit budget, impossible mandates remain infeasible, and cancellation cannot publish a late usable plan.

**Simpler alternatives:** greedy rounded quantities with residual cash and no optimality claim; direct bound contradiction diagnostics; retain current time-limit behavior when interruption is not necessary.

### Batch 3 — Financial analytical snapshots and interchange

**Core opportunities:** VOP08 and VOP09, with VOP02 as a separately reviewed verification extension.

Publish immutable scoped portfolio/accounting snapshots to the existing DuckDB workbench and certify Arrow numeric/semantic interchange. Extend the existing Ledger comparator only when a real multi-commodity or event-completeness test requires it. These workflows share an explicit financial export contract, not a second authoritative database.

**Dependencies:** source population, account/book/tenant authorization, effective and observation dates, currency/commodity labels, decimal capacity and immutable evidence identity. Wider Arrow decimals must not silently truncate into System.Decimal.

**Accept when:** independent parser/cast expectations agree with exports, deliberately changed currency/scale or omitted events are detected, unrelated scopes cannot be queried, and input data remain unchanged.

**Simpler alternatives:** fixed CSV extracts, curated reports and more native Arrow fixtures. QuestDB is deferred until a measured workload demonstrates benefits after startup, transfer and resource overhead.

### Batch 4 — Structured data coverage and reference evidence

**Core opportunities:** DATA-OP-04/05, DATA-OP-01/02/03 and DATA-OP-06/07. Start with one demanded source family.

Rich N-PORT derivative parsing, offline XBRL comparability, IMF panels and ECB curves offer different benefits. They should not all be bundled merely because Python can host them. Keep existing FRED/NYFed acquisition and SEC document provenance. Reuse provider modules and typed research outputs.

**Dependencies:** exact package/source lock and license closure; underlying data rights; bounded input/output; original response access before lossy normalization; dates, units, dimensions, identity and missing-value outcomes. Calendar work uses the existing comparator/provider seam and distinguishes settlement from sessions.

**Accept when:** malformed identity, currency, date, duplicates and missing values produce explicit refusal; unavailable workers leave native workflows usable; version/source transformations can be inspected and reproduced.

**Simpler alternatives:** add a few XML fields, one native bounded CSV endpoint, release-id search filtering or one documented exchange calendar. Prefer the smaller path when upstream runtime complexity exceeds the saved schema/normalization work.

### Batch 5 — Convention-aware performance and research selection

**Core opportunities:** VOP05, VOP07, VOP13 and OP-ANA-16.

A convention-aware performance comparison can deliver value before an adaptive optimization worker. Factor diagnostics and Optuna/skfolio trials should follow only after source cutoff, feature availability and fit/test windows are reliable. Resolve active walk-forward overlap before changes.

**Accept when:** known 252/365 and Sortino-population differences are classified separately from errors; nonfinite/incomplete/financially infeasible trials cannot be selected; evaluation labels never become contemporaneous features; seeds and versions are retained without overstating determinism.

**Simpler alternatives:** native fixed-grid or seeded random search, hand-computed performance fixtures and one fixed report. MLflow export is conditional on a concrete external collaboration need; it never becomes the retained-evidence authority.

### Batch 6 — Institution-specific connectivity hardening

**Core opportunity:** DATA-OP-10. **Demand-dependent alternatives:** DATA-OP-11/12/14.

Configure upstream authenticated transport through the existing read-only FIX adapter after checking the exact pinned API. Keep inbound economic admission, message identity/corrections and outbound application-message refusal intact. A separate named institution may justify one native crypto library or FinTS worker.

**Accept when:** valid loopback peer succeeds, wrong/untrusted/expired identity fails, reconnect preserves sequence and journal semantics, shutdown/cancellation are bounded, and diagnostics expose readiness without credentials. No live counterparty operation is part of acceptance.

**Simpler alternative:** an operator-managed authenticated tunnel with clear configuration diagnostics. Current StockSharp source is rejected under inspected rights; importing all exchange stacks or another trading application is rejected.

### Batch 7 — Specialized model workers after prerequisites

**Candidates:** Fineract schedule oracle, Strata CDS, finmath stochastic swap, ORE exposure, Qlib feature transforms and HftBacktest queue models.

These are strategic acquisitions with potentially high original-engineering avoidance, but they should follow their input contracts and concrete workflows. Prototype a bounded offline source-to-result path, record full dependency closure and measure installation/startup/serialization/resource cost before committing to a service.

**Accept when:** a deterministic/simple-model limit has an independent expectation, model uncertainties are visible, native workloads survive worker absence, evidence records the exact runtime/configuration and rights permit the intended distribution. Full-platform ingestion is not the default.

## Rejected or deferred alternatives

| Alternative | Disposition and reason | Practical substitute |
|---|---|---|
| Install a new generic optimization platform for CVaR | Reject for this batch: existing HiGHS already supplies the necessary LP solver/API | Original narrow financial model through the existing engine |
| Treat Riskfolio/PyPortfolio formulation review as copied-code reuse | Reject the characterization: no financial code from those projects is incorporated | Record formulation inspiration separately from actual HiGHS algorithm reuse |
| Replace authoritative ledger or servicing state with another financial application | Reject without a separate architecture authorization | Independent schedule/journal reference calculations |
| Import whole OpenBB, Fineract, ERPNext, Qlib or bot frontend for one useful component | Defer unless a demonstrated workflow requires the full footprint | Narrow package/component, optional worker or reference-only use |
| Current StockSharp or Rateslib incorporation | Reject under reviewed rights | Permitted alternatives or separately reviewed versions/agreements |
| ACTUS core deployment inferred from wrapper license | Block until exact core source/artifact/license is available | Typed vocabulary/specification study with explicit content obligations |
| Compare QLNet versus QuantLib, or SciPy-HiGHS versus HiGHS, as fully independent models | Reject the independence claim | Independent algebraic expectations or a truly distinct implementation/model |
| Average all tail observations above a quantile, ignore scenario probabilities or floor negative ES | Reject: materially changes the specified loss statistic | Weighted fractional-cutoff tail recomputation |
| Clip/renormalize weights or relax limits after solving | Reject for financial recommendations | Publish failed verification/infeasibility and diagnose the original constraints |
| Adopt QuestDB because it is a specialized server | Defer absent representative end-to-end measurements | Extend existing embedded DuckDB and Arrow |
| Add another calendar comparator, Ledger verifier or synthetic-world foundation from scratch | Reject redundant scope: narrow implementations already exist | Extend retained evidence and specific uncovered semantics |
| Mark upstream tests, optional runtimes or platform builds as passed based on source presence | Reject unsupported evidence | Execute applicable checks and preserve unavailable/skipped outcomes separately |

## Complete ranked opportunity index

The table contains every opportunity, including the selected batch. Numeric rank is a planning aid, not a dependency schedule or approval. A high-ranked proposal can remain blocked. Program numbers refer to the twelve dispositions above; cross-program discovery is shared application work. Complete simpler alternatives, score dimensions, exact source evidence and acceptance tests remain in the linked JSON/CSV.

| Rank | ID | Opportunity | Score / 100 | Programs | Effort estimate | Delivery status |
|---:|---|---|---:|---|---|---|
| 1 | OP-ANA-01 | Scenario-tail-loss allocation through the existing HiGHS engine | 97 | 3 | Estimate, not measured: 3–7 engineer-days | Implemented in draft; validation pending acceptance |
| 2 | OP-ANA-02 | QLNet floating-coupon schedule and pricing cross-check | 90 | 1, 7 | Estimate, not measured: 1–3 engineer-weeks | Proposed |
| 3 | OP-ANA-05 | Cash-aware discrete allocation of proposed portfolio weights | 90 | 3 | Estimate, not measured: 2–3 engineer-weeks | Proposed |
| 4 | VOP08 | Expose governed portfolio and accounting snapshots to the existing SQL workbench | 89 | 9 | 2–4 engineer-weeks (judgment) | Proposed |
| 5 | DATA-OP-10 | Use QuickFIX/n authenticated transport in the existing read-only drop-copy adapter | 87 | 5 | Judgment, not measured: 4–8 engineer-days | Proposed |
| 6 | OP-ANA-14 | Contract-to-ledger consistency fixture pipeline | 85 | 2, 7 | Estimate, not measured: 2–4 engineer-weeks after selected schedule oracle | Proposed |
| 7 | VOP01 | Shrink mixed ledger operation histories to reproducible financial counterexamples | 85 | 11 | 3–7 engineer-days (judgment) | Proposed |
| 8 | VOP13 | Use adaptive search inside existing walk-forward evaluation with finite objective guards | 85 | 10 | 2–4 engineer-weeks (judgment) | Proposed |
| 9 | OP-ANA-06 | Explain infeasible ALM/portfolio models using HiGHS conflict evidence | 84 | 3 | Estimate, not measured: 1–3 engineer-weeks after wrapper capability review | Proposed |
| 10 | OP-ANA-15 | Numerical error budgets expressed in financial units | 84 | 7 | Estimate, not measured: 1–2 engineer-weeks | Proposed |
| 11 | VOP09 | Certify cross-language Arrow financial interchange | 84 | 9 | 1–2 engineer-weeks (judgment) | Proposed |
| 12 | VOP19 | Generate cross-currency worlds with external-oracle disagreement classification | 82 | 11 | 2–4 engineer-weeks (judgment) | Proposed |
| 13 | DATA-OP-04 | Extend EDGAR fund look-through to structured derivative legs and securities lending | 81 | 4 | Judgment, not measured: 8–15 engineer-days | Proposed |
| 14 | OP-ANA-03 | Independent loan schedule verification with Fineract's embeddable module | 81 | 2, 7 | Estimate, not measured: 3–5 engineer-weeks after isolated dependency closure | Proposed |
| 15 | OP-ANA-04 | Holiday-aware lending reset observation conformance | 81 | 2 | Estimate, not measured: 1–2 engineer-weeks plus governed-calendar contract review | Proposed |
| 16 | OP-ANA-19 | Model assumption drift comparisons across bond engines | 81 | 1, 7 | Estimate, not measured: 2–3 engineer-weeks for existing QLNet path; other engines separately reviewed | Proposed |
| 17 | DATA-OP-05 | Certify XBRL fact context, unit and dimensional comparability | 80 | 4, 7 | Judgment, not measured: 8–15 engineer-days | Proposed |
| 18 | VOP17 | Shrink Python worker contract failures with Hypothesis | 80 | 11 | 3–7 engineer-days (judgment) | Proposed |
| 19 | DATA-OP-02 | Acquire IMF macro panels with retained dimensions and revision metadata | 79 | 4 | Judgment, not measured: 8–15 engineer-days | Proposed |
| 20 | DATA-OP-06 | Export international exchange-session snapshots into existing provider calendar contracts | 79 | 1, 4 | Judgment, not measured: 5–10 engineer-days | Proposed |
| 21 | DATA-OP-08 | Compare indicator mathematics across Skender and TA-Lib on synthetic histories | 79 | 1, 7 | Judgment, not measured: 3–6 engineer-days | Proposed |
| 22 | DATA-OP-07 | Retain calendar-comparison receipts and expose version drift | 78 | 7, 11 | Judgment, not measured: 3–6 engineer-days | Proposed |
| 23 | DATA-OP-16 | Verify overlapping provider rate budgets using upstream throttling scenarios | 78 | 11 | Judgment, not measured: 2–5 engineer-days | Proposed |
| 24 | DATA-OP-17 | Detect economic-source normalization drift without replacing native providers | 78 | 4, 7 | Judgment, not measured: 3–5 engineer-days | Proposed |
| 25 | VOP02 | Extend the existing Ledger USD comparator to multi-commodity evidence | 78 | 7 | 1–2 engineer-weeks extending the existing comparator (judgment) | Proposed |
| 26 | VOP05 | Explain risk-adjusted performance differences by declared conventions | 78 | 8 | 1–2 engineer-weeks (judgment) | Proposed |
| 27 | VOP15 | Extend execution research to queue-sensitive order-book scenarios | 78 | 12 | 4–6 engineer-weeks (judgment) | Proposed |
| 28 | DATA-OP-09 | Evaluate incremental indicator state before upgrading the existing library | 77 | 1, 10 | Judgment, not measured: 5–10 engineer-days | Proposed |
| 29 | VOP07 | Add point-in-time factor efficacy reports using Alphalens | 77 | 8, 10 | 2–4 engineer-weeks (judgment) | Proposed |
| 30 | VOP18 | Show component version, availability and semantic limits in existing capability discovery | 77 | Cross-program | 1–2 engineer-weeks per concrete capability batch (judgment) | Proposed |
| 31 | DATA-OP-11 | Add one crypto venue through a shared native client foundation | 76 | 5 | Judgment, not measured: 8–14 engineer-days | Proposed |
| 32 | DATA-OP-12 | Normalize exchange trade, fee and ledger history with CCXT's C# adapter | 75 | 5 | Judgment, not measured: 10–18 engineer-days | Proposed |
| 33 | DATA-OP-14 | Acquire FinTS statements through a read-only optional worker | 75 | 4, 5 | Judgment, not measured: 12–20 engineer-days | Proposed |
| 34 | DATA-OP-15 | Differentially verify OFX correction identity, dates and monetary precision | 75 | 4, 7 | Judgment, not measured: 5–10 engineer-days | Proposed |
| 35 | OP-ANA-11 | Model-comparison CDS pricing with Strata | 75 | 1, 6 | Estimate, not measured: 4–6 engineer-weeks | Proposed |
| 36 | OP-ANA-20 | Use existing upstream cooperative solver interruption | 75 | 3 | Estimate, not measured: 1–3 engineer-days | Proposed |
| 37 | VOP04 | Expose strict journal-export completeness and tolerance conformance | 75 | 7 | 2–4 engineer-weeks plus copyleft review where selected (judgment) | Proposed |
| 38 | VOP11 | Acquire Qlib feature transforms without introducing a second research authority | 75 | 10 | 3–5 engineer-weeks (judgment) | Proposed |
| 39 | DATA-OP-01 | Import ECB research yield curves with explicit curve type and source date | 74 | 4 | Judgment, not measured: 6–12 engineer-days | Proposed |
| 40 | DATA-OP-13 | Cross-check IBKR handshake and reconnect evidence with an independent client | 74 | 5, 11 | Judgment, not measured: 4–8 engineer-days | Proposed |
| 41 | OP-ANA-08 | Brent root conformance and financial residual budget | 74 | 1, 7 | Estimate, not measured: 3–7 engineer-days | Proposed |
| 42 | OP-ANA-09 | Contract vocabulary crosswalk from ACTUS dictionary | 74 | 2 | Estimate, not measured: 2–4 engineer-weeks after content-license review | Proposed |
| 43 | VOP12 | Add an optional native anomaly-observation model for provider data quality | 74 | 10 | 2–4 engineer-weeks (judgment) | Proposed |
| 44 | OP-ANA-12 | Counterparty exposure profiles using ORE | 73 | 6 | Estimate, not measured: 6–12 engineer-weeks | Proposed |
| 45 | VOP16 | Explore bounded financial state races with replayable Coyote schedules | 72 | 11 | 2–4 engineer-weeks (judgment) | Proposed |
| 46 | DATA-OP-03 | Add FRED release-table discovery without replacing native vintage snapshots | 71 | 4 | Judgment, not measured: 4–8 engineer-days | Proposed |
| 47 | OP-ANA-10 | ACTUS event oracle after core provenance resolution | 71 | 2 | Estimate, not measured: Blocked; 4–8 engineer-weeks after access/license closure | Proposed |
| 48 | OP-ANA-17 | Cost-aware multi-period rebalancing research | 71 | 3, 10 | Estimate, not measured: 4–8 engineer-weeks plus GPL review | Proposed |
| 49 | OP-ANA-16 | Walk-forward allocation model comparisons with skfolio | 70 | 10 | Estimate, not measured: 3–5 engineer-weeks | Proposed |
| 50 | VOP20 | Admit structured OFX cash data with explicit unsupported-section coverage | 70 | 4 | 2–3 engineer-weeks plus attribution resolution (judgment) | Proposed |
| 51 | VOP03 | Compare pending, committed and voided transfers with TigerBeetle | 69 | 7 | 2–4 engineer-weeks (judgment) | Proposed |
| 52 | VOP06 | Verify dated investor returns with an independent IRR engine | 69 | 8 | 1–2 engineer-weeks plus EPL review (judgment) | Proposed |
| 53 | OP-ANA-13 | Seeded swap exposure research with finmath | 68 | 6, 10 | Estimate, not measured: 3–6 engineer-weeks | Proposed |
| 54 | OP-ANA-07 | Independent QP solution conformance with OSQP | 67 | 7 | Estimate, not measured: 2–4 engineer-weeks | Proposed |
| 55 | OP-ANA-18 | Independent conic model validation with Clarabel | 67 | 3, 7 | Estimate, not measured: 3–5 engineer-weeks | Proposed |
| 56 | VOP14 | Export retained research evidence to MLflow without transferring authority | 58 | 10 | 2–3 engineer-weeks (judgment) | Proposed |
| 57 | VOP10 | Measure whether QuestDB adds value beyond embedded DuckDB | 52 | 9 | 1–2 engineer-weeks for evidence, not service integration (judgment) | Proposed |

## Adoption gates and independent review

Before a subsequent implementation, refresh current main, relevant issue/PR overlap and the exact source/package to be adopted. Do not silently follow a development branch. Confirm intended distribution, transitive licenses, package provenance and source data terms. An external-process boundary limits operational authority; it does not resolve licensing by itself.

Select the smallest scope that yields a usable workflow. Keep currency, quantity precision, financial units, instrument multipliers, price basis, all relevant dates, model assumptions, missing-versus-zero, synthetic-versus-observed and version provenance explicit. External outputs remain observations, proposed calculations or independent comparisons. They do not silently modify financial authority.

Acceptance must establish independently calculated valid examples and deliberate-negative detection. Optimize over original constraints, re-evaluate outputs after conversion, refuse incomplete or nonfinite results, and show actionable unavailable/timeout/cancellation outcomes. A lack of identified defects in a finite test run is not proof of all financial states or all interleavings.

Measure the specific benefit claimed, including worker startup, transport/serialization, memory, installation footprint and realistic data volume. If no measurement was run, retain the estimate label. Record exact commands and outcomes in a dated validation record rather than treating a score as evidence.

Financially consequential changes are Level 2 or higher. Human financial-policy, licensing and operational review remain independent gates. Keep implementation PRs coherent and draft until review; do not merge, place live orders, change external accounts or transfer funds as part of this acquisition initiative.
