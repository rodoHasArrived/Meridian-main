# Open-source financial technology acquisition assessment — 2026-12-07

**Status:** dated assessment; one implementation batch delivered (governed optimization over HiGHS)
**Owner:** core-team
**Reviewed:** 2026-12-07
**Governance level:** Level 2 (financially consequential analytics; draft PR, independent human review required before merge)

This record evaluates open-source financial technology Meridian could adopt instead of building,
selects one coherent batch, and documents what was implemented and verified. It is not a roadmap;
the [roadmap registry](../roadmap/README.md) stays authoritative, and every item below marked
*Proposed* still needs its own registry decision.

## 1. Executive summary

- **Implemented:** a new `src/Meridian.Optimization` project that reuses the HiGHS solver
  (`Highs.Native` 1.16.0, MIT) for LP, MIP and convex QP, behind a governed engine with explicit
  outcomes (`Optimal`, `Infeasible`, `Unbounded`, `InvalidProblem`, `SolverUnavailable`,
  `SolverFailed`, `VerificationFailed`, `Cancelled`) and a solver-independent verifier. Two
  workflows use it: an exact minimum-variance portfolio (QuantScript `MinimumVariance`) and a
  minimum-cost cash-flow matching (dedicated portfolio) optimizer with decimal re-verification
  (QuantScript `MatchCashFlows`). The QuantScript worker loads the native solver in its isolated
  process; an end-to-end test proves it.
- **Why this batch:** source inspection found that Meridian's only portfolio optimizer
  (`MvOptimizer` in `src/Meridian.QuantScript/Api/PortfolioBuilder.cs`) is a hand-written
  projected-gradient loop with a fixed 1,000-iteration cap and penalty weight, which silently
  returns equal weights when bounds are infeasible and never reports that a return target was
  missed. That is the "infeasible problem presented as a recommendation" failure the brief
  prohibits. HiGHS replaces it with a proven solver at low dependency cost (no transitive
  packages, MIT, official vendor-published .NET wrapper).
- **Preserved behavior:** `PortfolioBuilder.EfficientFrontier` is unchanged (its tests still pass)
  and now points callers to the exact method. No ledger, Security Master, execution or storage
  code was touched; optimization output carries no order or posting authority.
- **Measured:** minimum-variance QP for 200 assets with bounds and a return target solves in
  ≈9 ms; a 321-instrument × 120-date cash-flow matching LP in ≈35 ms. The whole-lot MIP variant at
  that size hit the 30 s limit and was correctly reported as `SolverFailed` (a documented
  limitation, not a hidden one).
- **Most valuable next batches:** (1) tax-lot selection and constrained rebalance on the same
  engine; (2) QLNet curve bootstrapping, building on the test-only QLNet verification suites in
  open PR #4060; (3) ALFRED point-in-time vintages in the existing FRED adapter.

## 2. Repository baseline

| Item | Value |
| --- | --- |
| Branch | `claude/confident-hypatia-yvrttd`, fast-forwarded to `origin/main` |
| Baseline commit | `3ba8e057b0782cdebab5423de9fb8087333a1af3` |
| SDK / target | .NET SDK 10.0.100, `net10.0` (WPF `net10.0-windows`) |
| Validation host | Linux x64 container (WPF not buildable here) |
| Package management | Central (`Directory.Packages.props`), `latest-recommended` analyzers, nullable-as-error ratchet |
| Relevant charter boundary | `docs/product/value-proposition-review-2026-11-01.md` F5: portfolio optimization and enterprise risk are *deferred lanes*; mean-variance exists only in QuantScript. This batch therefore stays a research/analytics capability exposed through QuantScript and does not open a new product surface. |

### Related work and overlaps

Open PR **#4060** (`claude/confident-hypatia-7b6i8k`, a parallel run of the same acquisition
brief) adds QLNet 1.13.2 as a **test-only** differential verifier for `BondPricingMath`, day-count
conventions, `XirrCalculator` and `BlackScholesCalculator`, fixes the implied-volatility solve, and
publishes its own assessment
(`docs/engineering/open-source-financial-technology-assessment-2026-12-07.md`, 78-component
register). The two PRs are complementary: #4060 covers Programs 1 and 7 (instrument analytics
verification); this PR covers Program 3 (optimization). They touch different lines of
`Directory.Packages.props` and `docs/engineering/README.md` and share no source project. #4060
reports that StockSharp's upstream licence is now a proprietary EULA, consistent with this
register's "custom licence" entry. When both land, merge the two assessment documents into one.

## 3. Existing Meridian capability inventory (source-verified)

| Area | Current implementation (evidence) | Assessment |
| --- | --- | --- |
| Bond analytics | `src/Meridian.Contracts/FixedIncome/BondPricingMath.cs`, `DiscountMath.cs`, `src/Meridian.Instruments/FixedIncome/BondAnalyticsService.cs`, WPF `BondAnalyticsViewModel`, HTTP `BondAnalyticsEndpoints` | Already implemented (YTM/YTW, accrued, duration). Gap: no independent reference engine; no curve bootstrapping. |
| Contractual cash flows | `src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine*.cs` (walk, prepayment, exercise), `DecimalMath.cs` | Already implemented in decimal. Gap: no external conformance corpus (ACTUS). |
| Direct lending | `src/Meridian.FSharp.DirectLending.Aggregates`, `src/Meridian.Application/DirectLending/*` | Implemented; candidate for Fineract-style differential schedules. |
| Ledger / double entry | `src/Meridian.FSharp.Ledger/{Posting,JournalValidation,Reconciliation*}.fs`, `src/Meridian.Ledger` | Authoritative; FsCheck property tests exist (`tests/Meridian.FSharp.Tests/LedgerKernelTests.fs`, `DeterministicInvariantTests.fs`). |
| Return measurement | `src/Meridian.FSharp.Ledger/ReturnMeasurement.fs`, `src/Meridian.Backtesting/Metrics/{BacktestMetricsEngine,XirrCalculator}.cs` | Implemented; no external parity reference. |
| Portfolio optimization | `src/Meridian.QuantScript/Api/PortfolioBuilder.cs` (`MvOptimizer`) | **Fragile** (see §1). Replaced by this batch for new callers. |
| Risk | `src/Meridian.Risk/Scenarios/LinearAccountStressModel.cs`, margin stress; VaR only inside `AdvancedCarryDecisionEngine` | Partial; enterprise risk deferred by charter. |
| Data providers | `src/Meridian.Infrastructure/Adapters/` — Alpaca, AlphaVantage, ECB, EDGAR, FRED, Finnhub, IB, NasdaqDataLink, NewYorkFed, OpenFIGI, Plaid, Polygon, Stooq, Tiingo, TradeStation, Tradier, TwelveData, Yahoo, … | Broad. Gaps: SDMX (IMF/OECD/BIS), ALFRED vintages, Treasury FiscalData, XBRL company facts. |
| Calendars | `src/Meridian.Platform/Scheduling/TradingCalendar.cs`, corporate-action calendar service | Hand-maintained; candidate for exchange_calendars-derived data. |
| Analytics infrastructure | `DuckDB.NET.Data.Full` (`src/Meridian.Storage/Query/DuckDbQueryService.cs`), `Apache.Arrow`, `Parquet.Net` | Already adopted. |
| Indicators / engines | `Skender.Stock.Indicators`, QuantConnect Lean packages | Already adopted (external-engine initiative = Lean; no NautilusTrader code in tree). |
| Statement import | `src/Meridian.FinancialOperations/Reconciliation/Connectors/*` (mapping profiles) | CSV-style; no OFX. |
| Property testing | `FsCheck.Xunit` 3.6.0 in five test projects | Already adopted. |

## 4. Inspection method and evidence levels

- **Source-inspected this run:** HiGHS `highs/interfaces/highs_csharp_api.cs` and
  `highs/interfaces/highs_c_api.h` at commit `f3f113d2`, the `Highs.Native` 1.16.0 and 1.16.1
  package contents and nuspecs; Meridian's `PortfolioBuilder.MvOptimizer`, `StatisticsEngine`,
  QuantScript compiler/worker sidecar targets, and the modules in §3.
- **License verified this run:** the root licence file of each repository in §8 was fetched at its
  default-branch HEAD on 2026-12-07 (first lines recorded). This verifies the *current* licence,
  not a specific release; re-verify at the exact tag before incorporating anything.
- **Package versions verified this run:** latest stable on nuget.org for QLNet (17.0.0),
  MathNet.Numerics (5.0.0), QuickFIXn.Core (1.14.1), Google.OrTools (9.15.6755), Highs.Native
  (1.16.1; 1.16.0 selected), DigitalRuby.ExchangeSharp (1.2.1), CryptoExchange.Net (13.6.0),
  FsCheck (3.6.0), Microsoft.Coyote (1.7.11), Microsoft.ML (6.0.0), DuckDB.NET.Data.Full (1.5.6.1),
  Skender.Stock.Indicators (2.7.4), Apache.Arrow (23.0.0), tigerbeetle (0.18.0).
- **Desk assessment:** capability statements for projects not source-inspected in this run come
  from their public documentation and prior knowledge and are labelled *desk*; they must be
  re-verified at source before implementation.
- **Effort estimates** are judgments (engineer-days), not measurements.

## 5. Selected implementation batch — governed optimization over HiGHS

### 5.1 Why HiGHS over the alternatives

| Option | Verdict | Reason |
| --- | --- | --- |
| **HiGHS (`Highs.Native`)** | **Selected** | MIT; official ERGO-Code wrapper; LP + MIP + convex QP in one ≈7 MB native library per platform; no transitive packages; native runtimes for win/linux/osx x64+arm64. |
| Google OR-Tools (`Google.OrTools`) | Rejected for this batch | Apache-2.0 and excellent for LP/CP-SAT, but its .NET linear-solver wrapper has no general QP (needed for variance), the package graph is larger (Google.Protobuf dependency, larger natives). Reconsider for scheduling/assignment (CP-SAT). |
| Math.NET Numerics | Not sufficient | MIT and useful for linear algebra/root finding, but no constrained QP/LP solver. |
| Accord.NET (Goldfarb–Idnani QP) | Rejected | Archived; LGPL. |
| CVXPY / OSQP / Riskfolio-Lib / skfolio via Python worker | Rejected for now | Requires a Python runtime and worker protocol for capability HiGHS provides in-process; keep Riskfolio/skfolio as formulation references. |
| Improve `MvOptimizer` | Rejected | Would remain an unproven bespoke solver without infeasibility certificates. |

**Engineering avoided (estimate):** a production-grade active-set QP plus a simplex LP with
infeasibility/unboundedness detection, presolve and branch-and-bound would be several
engineer-months to build and validate (estimate: 60–120 days). The integration delivered here is
≈1.5k lines including tests.

### 5.2 Architecture decisions

1. **New dependency-light project** `Meridian.Optimization` (references only `Highs.Native`). It
   cannot reach storage, ledger, Security Master or execution, so it cannot alter authoritative
   records by construction.
2. **Backend/engine split.** `IOptimizationBackend` only translates and runs. `OptimizationEngine`
   owns validation, cancellation, runtime-load failure mapping and verification so any future
   backend (e.g. OR-Tools CP-SAT) is held to the same rules. No universal interoperability
   framework was introduced beyond this one seam.
3. **Independent verification is mandatory.** `SolutionVerifier` recomputes every bound,
   integrality, row and the objective in plain C#. A solver "optimal" that fails is reported as
   `VerificationFailed` with the rejected candidate for diagnosis, never as a solution. Tolerance
   is scaled by `max(1, |bound|)` so large notionals are not held to an unreachable absolute
   standard.
4. **Decimal re-verification for money.** The cash-flow matcher solves in binary floating point
   (the solver's domain) but publishes holdings in `decimal` and replays the cash ledger in
   `decimal`, rejecting any shortfall above `CoverageTolerance` (default half a cent).
5. **No silent currency aggregation.** Instruments in another currency are rejected as
   `InvalidProblem`; FX conversion must be supplied explicitly.
6. **Objective scaling.** Covariance entries of ~1e-4 made HiGHS' QP stall at its absolute dual
   tolerance (observed: `kTimeLimit` after 30 s in the first test run). The backend scales `c` and
   `Q` by their largest magnitude (minimiser unchanged), unscales the objective, and the engine
   recomputes it independently anyway.
7. **Graceful unavailability.** `DllNotFoundException`, `EntryPointNotFoundException` and
   `BadImageFormatException` map to `SolverUnavailable` with an actionable message; `Probe()`
   reports availability, runtime version and git hash for diagnostics.
8. **Cancellation.** The reviewed wrapper exposes no interrupt callback, so the engine checks
   cancellation before and after the native solve and discards late results; the solve is bounded
   by `TimeLimit` (default 30 s).
9. **Version-drift guard.** A test asserts the loaded native runtime equals the reviewed
   `PackageVersion`; bumping the package without review fails CI.

### 5.3 User-facing acceptance (QuantScript)

| Need | How it is met |
| --- | --- |
| Discover | Globals `MinimumVariance`, `MatchCashFlows`, `OptimizerAvailability`; `PortfolioBuilder.MinimumVariance`; namespaces auto-imported into scripts |
| Configuration | None beyond the restored package; `OptimizerAvailability()` explains a missing runtime |
| Inputs | Price series + `MinimumVarianceConstraints` (bounds, per-symbol overrides, group limits, target); `CashFlowMatchingRequest` (currency, per-unit flows, liabilities, reinvestment rate, whole lots, initial cash) |
| Inspect results | `PortfolioOptimizationReport.ToString()` prints status, solver, observation window, weights, expected return, volatility and verification margin; cash-flow results include per-date decimal coverage rows |
| Assumptions | Each result carries an `Assumptions` list (budget, units, reinvestment basis, no borrowing, no order authority) |
| Attribution | `SolverIdentity` (name, runtime version, git hash, package, licence, upstream commit) on every result |
| Errors | Explicit statuses and diagnostics; infeasible inputs never produce weights |

### 5.4 Regression and conformance coverage

Tests live in `tests/Meridian.QuantScript.Tests/Optimization/` plus one end-to-end worker test in
`ScriptRunnerTests`. Expected values are derived by hand, by closed form, by an in-test KKT solve,
or by brute force — never read back from HiGHS.

| Brief scenario | Tests |
| --- | --- |
| 3 Optimization feasibility | Textbook LP vertex; two-asset closed-form min-variance; three-asset KKT with binding return target; brute-force knapsack MIP; group limit binding; infeasible budget; unreachable return target; unbounded LP; non-convex Q rejected before solve; non-finite coefficients |
| 3 Solver tolerance cannot hide violations | Scripted backend claiming optimal with a 0.1% budget breach → `VerificationFailed`; wrong objective → `VerificationFailed`; 1e-9 breach accepted |
| 6 Multi-currency integrity | EUR instrument in a USD request → `InvalidProblem`, no holdings |
| 7 Component unavailability | Missing native library (probe and solve), native load failure inside HiGHS backend, backend exception, time/iteration limits, pre-cancelled token, solver unavailable in both workflows |
| 8 Precision | 2.5e9 and 1e-7 bounds in one LP; 7.3 bn liabilities re-verified to ≤ 0.5 cent in decimal; negative rate / cash / price rejected |
| 9 Version drift | Loaded runtime must equal reviewed `1.16.0`; upstream commit recorded |
| 2/5 Financial schedule correctness | Zero-coupon ladder (cost 2,850,000 exact), coupon bond vs zeros (1,446.50 hand-derived), reinvestment at 3.65% ACT/365 for 100 days (growth 1.01), whole lots of 7 (14 units), initial cash, decimal shortfall detection |
| End-to-end | Script executed in the isolated QuantScript worker loads HiGHS 1.16.0 and returns `Optimal`, cost 970.00 |
| Behavior preservation | Existing `PortfolioBuilderTests` for `EfficientFrontier` unchanged and passing; exact method shown to be no worse than the legacy approximation on the same data |

### 5.5 Validation results

| Check | Result |
| --- | --- |
| `dotnet build src/Meridian.QuantScript` (Release, includes new project) | Passed, 0 errors; no new warnings in `Meridian.Optimization` |
| `dotnet test tests/Meridian.QuantScript.Tests` (full project, Release, Linux x64) | **Passed 302 / 302**, 0 skipped |
| Optimization subset | Passed 42 / 42 (≈0.2 s) |
| WPF build / WPF tests | Not run (Linux host); QuantScript WPF host unchanged |
| Browser workstation build/tests | Not run (no dashboard change) |
| PostgreSQL / integration / Golden Path | Not applicable (no schema or host change) |
| Vulnerability audit | `dotnet list src/Meridian.Optimization package --vulnerable --include-transitive`: no vulnerable packages |
| Full `bash scripts/ci.sh` | Not run locally; GitHub `Meridian CI / quality-gate` is authoritative |
| Independent human review | **Required** (Level 2) — not performed |

### 5.6 Performance findings (measured, synthetic)

Single run on the validation container, Release build, median of 5 for QP; includes Meridian
validation and verification overhead. Not a benchmark suite; numbers will vary by host.

| Workload | Result |
| --- | --- |
| First native load + `Probe()` | 4.2 ms |
| Min-variance, n = 10 / 50 / 200, bounds ≤ 10%, return target | 0.64 / 1.90 / 8.85 ms, max scaled violation ≤ 2.2e-16 |
| Cash-flow matching LP, 75 instruments × 24 dates | 24 ms, max decimal shortfall 1.9e-8 |
| Cash-flow matching LP, 321 instruments × 120 dates | 35 ms, max decimal shortfall 9.5e-8 |
| Whole-lot MIP, 75 × 24 (unit lots) | 0.98 s |
| Whole-lot MIP, 321 × 120 (unit lots) | Hit 30 s limit → `SolverFailed` (reported, no result) |

Footprint: ≈7 MB native library per RID; ≈61 MB for a portable build carrying all RIDs.

### 5.7 Known limitations

- Whole-lot matching is a MIP; large problems with unit-sized lots can exceed the time limit. Use
  lot-denominated instruments or the LP relaxation for large books.
- No mixed-integer QP (HiGHS limitation), so cardinality-constrained mean-variance is not offered.
- Cancellation does not interrupt a running native solve; it is bounded by `TimeLimit`.
- Minimum-variance inputs are sample estimates over the dates common to every series; no
  shrinkage or robust covariance is applied.
- Cash flows for matching are taken as supplied; wiring them from `ContractualCashFlowEngine`
  projections is a follow-up.
- No browser/WPF screen beyond QuantScript (optimization remains a deferred product lane).

### 5.8 Independent review requirements

1. Financial reviewer confirms the minimum-variance and cash-flow matching formulations,
   assumptions lists and the decimal coverage tolerance.
2. Dependency reviewer confirms `Highs.Native` provenance (signature, SHA-512 in
   `src/Meridian.Optimization/THIRD-PARTY-NOTICES.md`) and the distribution footprint.
3. Operator acceptance of QuantScript output wording before any wider surface is built.

### 5.9 Acceptance criteria

- [x] Infeasible or unbounded problems never return weights or holdings.
- [x] Every returned solution passed solver-independent verification.
- [x] Missing native runtime yields `SolverUnavailable`, not an exception.
- [x] Mixed currencies are rejected, not aggregated.
- [x] Solver identity and version accompany every result; version drift fails a test.
- [x] Existing `EfficientFrontier` behaviour and tests unchanged.
- [ ] Independent human review (Level 2).
- [ ] GitHub `Meridian CI / quality-gate` green.

## 6. Findings by investigative pass

Each pass states the strongest finding and what it would change in Meridian. *Desk* marks claims
not re-verified at source in this run.

| Pass | Finding | Recommendation |
| --- | --- | --- |
| A Instrument analytics | Meridian already has decimal bond analytics (YTM/YTW, accrued, duration) and a WPF/HTTP surface. QLNet (BSD-3, C#, NuGet 17.0.0) offers schedules, day counters, calendars, bond pricing engines, piecewise curve bootstrapping, swaps, caps/floors, swaptions (*desk*). QuantLib/Strata/finmath are C++/Java (process boundary); FinancePy is GPL-3. | Use QLNet first as an **independent verification engine** for existing bond analytics (OPP-10), then as the curve bootstrapper (OPP-11). Keep Meridian authoritative; QLNet is `double`-based so outputs stay analytical. |
| B Contract lifecycle | `ContractualCashFlowEngine` already walks schedules with prepayment and exercise in decimal. ACTUS publishes a contract dictionary and a reference test corpus; reference implementation is Java (*desk*; licence file not at the probed path — verify). Fineract is Apache-2.0 Java with mature loan schedule logic (*desk*). | Do not replace the engine. Use ACTUS test cases as conformance fixtures after licence confirmation (OPP-16) and Fineract schedules as differential references for direct lending (OPP-18). |
| C Optimization | Hand-written `MvOptimizer` is the only optimizer and hides infeasibility (source-verified). HiGHS gives LP/MIP/QP in-process (source-verified). OR-Tools adds CP-SAT for scheduling. Riskfolio-Lib (BSD-3) / skfolio (BSD-3) / PyPortfolioOpt (MIT) are Python formulation references; cvxportfolio is GPL-3. | **Implemented** OPP-01..03. Next: tax lots, rebalance, duration matching on the same engine. |
| D Data providers | Meridian covers FRED, ECB, EDGAR, NY Fed, OpenFIGI, Nasdaq Data Link and many market-data vendors. OpenBB moved to `openbq-org/OpenBB` (HEAD licence Apache-2.0; same text as `OpenBB-finance/OpenBB`) — an organisational transition to watch. edgartools (MIT), sdmx (Apache-2.0), fredapi (Apache-2.0) are Python. | Port *patterns* (request shapes, pagination, vintages) into ProviderSdk adapters rather than embedding Python: ALFRED vintages (OPP-21), SDMX (OPP-20), XBRL company facts (OPP-19), Treasury (OPP-22). Software licences do not grant data rights; each source needs its own terms review. |
| E Connectivity | QuickFIX/n uses the QuickFIX Software License (BSD-style with attribution/naming conditions). CryptoExchange.Net and ExchangeSharp are MIT. StockSharp uses a custom licence notice (not OSI-standard). ib_async is Python BSD-2; Meridian already has an IB adapter. Hummingbot is Apache-2.0 Python. | FIX drop-copy read-only ingestion (OPP-24) is the highest-value connectivity reuse, after licence review. Reject StockSharp pending licence analysis. No live mutation in any case. |
| F Risk | ORE is modified-BSD C++ with XVA/PFE; Strata is Apache-2.0 Java. Meridian risk is intentionally narrow (charter defers enterprise risk). | Historical VaR/ES over explicit scenarios (OPP-35) is achievable natively; ORE only as an optional external worker later (OPP-36, deferred). |
| G Accounting verification | Meridian's F# ledger kernel already has FsCheck property tests. hledger (GPL-3) and Beancount (GPL-2) are strong independent balance engines but copyleft; TigerBeetle (Apache-2.0) and Formance (MIT) are ledgers, not verifiers. | Use hledger/Beancount only as external CLIs on exported journals (OPP-28/44); extend FsCheck invariants (OPP-27). Never replace the authoritative ledger (OPP-31 rejected). |
| H Financing & lending | Direct lending aggregates exist in F#. Fineract offers interest-recalculation and repayment strategies (*desk*). | Differential schedule tests only (OPP-18). |
| I Performance & attribution | `ReturnMeasurement.fs`, `XirrCalculator`, `BacktestMetricsEngine` exist. Portfolio Performance is EPL-1.0 (Java); QuantStats and Alphalens Reloaded are Apache-2.0 Python. | Formula parity tests with hand-derived fixtures informed by those projects (OPP-32/33); Alphalens-style factor IC in QuantScript (OPP-34). |
| J Analytics infrastructure | DuckDB.NET, Arrow and Parquet are already dependencies (`DuckDbQueryService`). QuestDB (Apache-2.0) would be a competing store. | Extend the existing DuckDB query surface (OPP-37) and Arrow export (OPP-38); reject QuestDB as an authoritative store. |
| K ML / research | Qlib (MIT, Python), ML.NET (MIT, .NET), Optuna (MIT), MLflow (Apache-2.0). Point-in-time data is the prerequisite (ALFRED, OPP-21). | ML.NET for data-quality classification (OPP-40); Optuna-style search with walk-forward guards (OPP-39) after point-in-time data. |
| L Microstructure | hftbacktest (MIT, Rust/Python) has queue-position and latency models; NautilusTrader is LGPL-3 (no Meridian integration found in tree); Lean is the existing external engine. | Re-implement queue-position fill model from its documented method as reference (OPP-42); coordinate with Lean work; avoid a second simulation framework. |
| M Calendars & reference data | `TradingCalendar` is hand-maintained. exchange_calendars (Apache-2.0) and pandas_market_calendars (MIT) hold session/holiday data; QLNet has settlement calendars; OpenFIGI already integrated. | Generate calendar data from exchange_calendars with source attribution and effective dates (OPP-15); cross-check settlement calendars with QLNet (OPP-14). |
| N Synthetic worlds | `docs/engineering/synthetic-financial-scenarios.md` and `synthetic-treasury-worlds.md` already define seeded scenarios with oracles. | Add optimization fixtures (cash-flow matching ladders) to those generators once wired to `ContractualCashFlowEngine`. |
| O Numerical precision | Bond math and cash flows are decimal. Solver integration is `double`; this batch keeps money in decimal at the edges and re-verifies. Math.NET Numerics (MIT) offers robust root finders/interpolation. | Adopt Math.NET only when curve tooling starts (OPP-45); keep decimal authority. |
| P Reliability | FsCheck is in place; Coyote (MIT) needs code restructuring to be effective; TigerBeetle's VOPR is a methodology. | Extend FsCheck to posting idempotency and reversal invariants (OPP-27); treat Coyote/VOPR as references. |
| Q Interoperability | OFX has a public specification; libofx is GPL-2. Plain-text ledgers (Beancount/hledger) are open formats. | Implement OFX import from the spec (OPP-43) and plain-text journal export (OPP-44); do not link GPL code. |
| R UX | QuantScript is the right first surface (research). A browser/WPF optimization workspace would open a deferred product lane. | Attach verification certificates to proposals (OPP-46); workspace (OPP-47) needs a charter decision. |
| S Licensing & supply chain | See §7. Highest-risk items: GPL (FinancePy, cvxportfolio, hledger, ERPNext, Beancount GPL-2, libofx GPL-2), LGPL (NautilusTrader, python-fints), EPL (Portfolio Performance), custom (StockSharp, QuickFIX/n). | Prefer MIT/BSD/Apache; treat copyleft as reference-only or external-process with explicit review. |
| T Creative | (1) Portfolio feasibility certification: attach the verifier's report to any proposal. (2) Cross-engine bond verification: Meridian decimal vs QLNet double with explicit error budget. (3) Contract-to-ledger consistency: project cash flows, match liabilities, replay in decimal — the cash-flow matcher already does the last step. (4) Liquidity mobility: an LP over accounts/currencies with explicit FX evidence. | Items 1–3 are proposed as batch 2/3 follow-ons. |

## 7. Licensing and dependency findings

| Licence class | Projects (HEAD licence verified 2026-12-07) | Integration stance |
| --- | --- | --- |
| MIT | HiGHS, Math.NET Numerics, PyPortfolioOpt, CCXT, ExchangeSharp, CryptoExchange.Net, vn.py, Formance, Actual Budget, edgartools, pandas_market_calendars, DuckDB.NET, Qlib, ML.NET, Optuna, hftbacktest, Coyote | Package or selective source with notice |
| BSD (2/3-clause) | QLNet (BSD-3), Riskfolio-Lib, skfolio, ib_async (BSD-2), TA-Lib, Ledger, FsCheck | Package or selective source with notice |
| BSD-style modified | QuantLib (modified BSD), Open Source Risk Engine (modified BSD) | External or selective; keep notices |
| Apache-2.0 | OpenGamma Strata, finmath-lib, OR-Tools, CVXPY, OSQP, QuantStats, Alphalens Reloaded, Hummingbot, TigerBeetle, OpenBB/OpenBQ, Arelle, exchange_calendars, Stock.Indicators, OpenFIGI examples, sdmx, fredapi, Arrow, QuestDB, MLflow, Lean | Package or selective source with NOTICE handling |
| Custom | QuickFIX/n (QuickFIX Software License 1.0), StockSharp (custom licence notice) | Explicit legal review before use |
| Weak copyleft | NautilusTrader (LGPL-3), python-fints (LGPL-3), Portfolio Performance (EPL-1.0) | Reference or dynamic/external use only after review |
| Strong copyleft | FinancePy (GPL-3), cvxportfolio (GPL-3), hledger (GPL-3), ERPNext (GPL-3), Beancount (GPL-2), libofx (GPL-2), GnuCash (GPL-2/3 mix) | Reference only, or unmodified external CLI on exported data after review; never linked |
| Not verified this run | Apache Fineract, ACTUS (licence file not at the probed paths), ISDA CDS Standard Model (custom ISDA licence; research lead only), Rateslib (source-available; research lead only) | Verify before any use |

Supply chain for the adopted package: `Highs.Native` is published by the upstream maintainers,
carries a nuget.org repository signature, declares its source commit, and has no transitive
dependencies. Pinned at 1.16.0 (published 2026-11-11); 1.16.1 (2026-12-02) was deliberately not
taken because it was less than two weeks old at review time.

## 8. Open-source capability acquisition register

68 candidates. Effort: S ≤ 5 days, M ≤ 20, L ≤ 60, XL > 60 (judgment). "Done" means already in
Meridian. Fields from the brief not shown per row are common across rows and handled once:
**security** — packages are pinned centrally and audited by NuGet audit, external CLIs/workers run
on exported data only and never hold credentials; **required validation** — hand-derived fixtures
plus differential tests against Meridian's decimal authority; **prerequisites** — a roadmap
registry decision for anything not marked implemented.

| # | Candidate (component) | Upstream source location | Evidence this run | Licence | Capability | Meridian relevance / gap | Mechanism | Effort | Maint. | Licence complexity | Recommendation |
| -: | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | HiGHS — LP/MIP/QP solver (`Highs.Native`) | ERGO-Code/HiGHS `highs/interfaces/highs_csharp_api.cs` | Source + package @ f3f113d2 (1.16.0) | MIT | Simplex/IPM/PDLP LP, branch-and-cut MIP, active-set convex QP | Replaces fragile `MvOptimizer`; enables matching/rebalance | Native package | Done | Low | Low | **Adopt directly (implemented)** |
| 2 | OR-Tools — CP-SAT | google/or-tools `ortools/sat` | Licence + NuGet 9.15.6755 | Apache-2.0 | Constraint programming, scheduling, assignment | Trade scheduling, workflow rostering | Library (later backend) | M | Med | Low | Defer |
| 3 | OR-Tools — GLOP/PDLP | google/or-tools `ortools/glop`, `ortools/pdlp` | Licence | Apache-2.0 | LP solvers | Duplicates HiGHS LP | Library | S | Med | Low | Reject (duplicate) |
| 4 | Math.NET Numerics — root finding/interpolation | mathnet/mathnet-numerics `src/Numerics/RootFinding`, `Interpolation` | Licence + NuGet 5.0.0 | MIT | Brent/Newton roots, splines, linear algebra | Curve tooling, robust YTM solves | Library | S | Low | Low | Integrate as library (with OPP-11) |
| 5 | QLNet — bond pricing & yields | amaggiulli/QLNet `src/QLNet/Instruments/Bond.cs`, `Pricingengines/Bond` | Licence + NuGet 17.0.0 (desk API) | BSD-3 | Fixed/floating bonds, yield, duration, convexity, Z-spread | Independent check of `BondPricingMath` | Verification engine | M | Med | Low | **Use as independent verification engine** — in progress in #4060 (test-only) |
| 6 | QLNet — curve bootstrapping | QLNet `Termstructures/Yield/PiecewiseYieldCurve.cs` | Desk | BSD-3 | Bootstrap from deposits/FRAs/swaps/bonds | No bootstrapped curves today | Library | M | Med | Low | Integrate as library |
| 7 | QLNet — calendars & day counters | QLNet `Time/Calendars`, `Time/DayCounters` | Desk | BSD-3 | ~40 market calendars, ACT/ACT ISDA/ICMA, 30/360 variants | Cross-check `TradingCalendar`, day counts | Verification engine | S | Low | Low | Use as independent verification engine — day counters in progress in #4060 |
| 8 | QLNet — swaps/caps/swaptions engines | QLNet `Instruments/VanillaSwap.cs`, `Pricingengines/Swaption` | Desk | BSD-3 | IR derivatives valuation | Security Master derivatives lack valuation | Library | L | High | Low | Defer |
| 9 | QLNet — option engines | QLNet `Pricingengines/Vanilla` | Desk | BSD-3 | BS, binomial, FD American, Heston | Greeks/IV for options screens | Library | M | Med | Low | Defer |
| 10 | QuantLib (C++) | lballabio/QuantLib `ql/` | Licence (modified BSD) | Modified BSD | Reference quant library | Superset of QLNet; C++ boundary | Reference / external | L | High | Med | Use as architectural reference |
| 11 | OpenGamma Strata | OpenGamma/Strata `modules/pricer` | Licence | Apache-2.0 | Market-standard pricers, calibration, sensitivities | JVM boundary | Reference | L | High | Low | Use as architectural reference |
| 12 | Open Source Risk Engine | OpenSourceRisk/Engine `OREAnalytics` | Licence | Modified BSD | XVA, PFE, SIMM, stress | Enterprise risk deferred | External worker | XL | High | Med | Defer |
| 13 | FinancePy | domokane/FinancePy `financepy/products` | Licence | GPL-3 | Broad pricing in Python | Copyleft | Reference only | — | — | High | Reject for code reuse |
| 14 | finmath-lib | finmath/finmath-lib | Licence | Apache-2.0 | Java Monte Carlo/LMM/AAD | JVM boundary | Reference | L | High | Low | Use as architectural reference |
| 15 | ACTUS dictionary & test corpus | actusfrf (actus-dictionary, actus-tests) | Desk; licence not found at probed path | Unverified | Standard contract types and expected event schedules | Conformance fixtures for `ContractualCashFlowEngine` | Verification fixtures | M | Low | Med | Use as independent verification (after licence check) |
| 16 | ACTUS reference implementation (Java) | actusfrf/actus-core | Desk | Unverified | Contract event generation | JVM; overlaps existing engine | Reference | L | High | Med | Use as architectural reference |
| 17 | ISDA CDS Standard Model | cdsmodel.com | Desk | ISDA licence | CDS upfront/spread conversion | No CDS lane | — | — | — | High | Defer (research lead) |
| 18 | Rateslib | attack68/rateslib | Desk | Source-available | Curves/derivatives (Python) | Licence restricts use | — | — | — | High | Reject (licensing) |
| 19 | Riskfolio-Lib | dcajasn/Riskfolio-Lib | Licence | BSD-3 | Risk measures (CVaR, CDaR, risk parity) as convex programs | Formulations for OPP-09 | Reference formulations | S | Low | Low | Use as architectural reference |
| 20 | PyPortfolioOpt | robertmartin8/PyPortfolioOpt | Licence | MIT | MV, HRP, Black–Litterman, discrete allocation | Formulations / test parity | Reference | S | Low | Low | Use as architectural reference |
| 21 | skfolio | skfolio/skfolio | Licence | BSD-3 | sklearn-style portfolio models, CV | Research workflow ideas | Reference | S | Low | Low | Use as architectural reference |
| 22 | cvxportfolio | cvxgrp/cvxportfolio | Licence | GPL-3 | Multi-period optimisation with costs | Copyleft | Reference only | — | — | High | Reject for code reuse |
| 23 | CVXPY | cvxpy/cvxpy | Licence | Apache-2.0 | Convex modelling DSL | Python runtime | External worker | L | High | Low | Defer |
| 24 | OSQP | osqp/osqp | Licence | Apache-2.0 | First-order QP | HiGHS covers QP in-process | — | M | Med | Low | Reject (duplicate) |
| 25 | QuantStats | ranaroussi/quantstats | Licence | Apache-2.0 | Tearsheet metrics | Parity reference for metrics | Reference | S | Low | Low | Use as independent verification (formula parity) |
| 26 | Alphalens Reloaded | stefan-jansen/alphalens-reloaded | Licence | Apache-2.0 | Factor IC, quantile returns | QuantScript factor research | Reference | M | Low | Low | Use as architectural reference |
| 27 | QuickFIX/n | connamara/quickfixn `QuickFIXn/` | Licence + NuGet QuickFIXn.Core 1.14.1 | QuickFIX SL 1.0 | FIX 4.0–5.0SP2 engine, session layer, data dictionaries | No FIX connectivity | Library (read-only first) | L | Med | Med | Integrate as library (after licence review) |
| 28 | CCXT | ccxt/ccxt | Licence | MIT | 100+ crypto exchange APIs (JS/Python/C#) | No crypto lane priority | External worker | L | High | Low | Defer |
| 29 | CryptoExchange.Net | JKorf/CryptoExchange.Net | Licence + NuGet 13.6.0 | MIT | Shared client infra for per-exchange .NET libs | Same | Library | M | Med | Low | Defer |
| 30 | ExchangeSharp | jjxtra/ExchangeSharp | Licence + NuGet 1.2.1 | MIT | Multi-exchange .NET client | Same; slower cadence | Library | M | Med | Low | Defer |
| 31 | Hummingbot | hummingbot/hummingbot | Licence | Apache-2.0 | Market-making bots, connectors | Execution research | Reference | — | — | Low | Use as architectural reference |
| 32 | StockSharp | StockSharp/StockSharp | Licence (custom notice) | Custom | Broker connectors, S# platform | Licence unclear | — | — | — | High | Reject pending licence review (#4060 reports a proprietary EULA) |
| 33 | ib_async | ib-api-reloaded/ib_async | Licence | BSD-2 | Async IB API client (Python) | IB adapter exists | Reference | — | — | Low | Already adequately implemented |
| 34 | vn.py | vnpy/vnpy | Licence | MIT | Python trading platform, CN markets | Out of scope | — | — | — | Low | Reject (scope) |
| 35 | python-fints | raphaelm/python-fints | Licence | LGPL-3 | German FinTS banking | Out of scope | — | — | — | Med | Defer |
| 36 | LibOFX | libofx/libofx | Licence | GPL-2 | OFX parsing | Copyleft; spec is public | Reference (spec) | — | — | High | Use as architectural reference (implement from spec) |
| 37 | TigerBeetle | tigerbeetle/tigerbeetle | Licence + NuGet 0.18.0 | Apache-2.0 | Double-entry transfer DB; VOPR simulation testing | Would compete with authoritative ledger | Reference | — | — | Low | Use as architectural reference (testing method) |
| 38 | Formance Ledger | formancehq/ledger | Licence | MIT | Programmable multi-asset ledger (Go) | Competing ledger | — | — | — | Low | Reject |
| 39 | Beancount | beancount/beancount | Licence | GPL-2 | Plain-text double entry, lots, balance assertions | Independent journal check | External CLI on exports | M | Low | High | Use as independent verification engine (external only) |
| 40 | hledger | simonmichael/hledger | Licence | GPL-3 | Plain-text accounting, multi-commodity | Same | External CLI on exports | M | Low | High | Use as independent verification engine (external only) |
| 41 | Ledger (ledger-cli) | ledger/ledger | Licence | BSD-3 | Plain-text accounting (C++) | Same, permissive | External CLI | M | Low | Low | Defer (hledger/Beancount preferred) |
| 42 | Portfolio Performance | portfolio-performance/portfolio | Licence | EPL-1.0 | TTWROR/IRR, CSV/PDF import, securities DB | Performance parity reference | Reference | S | Low | Med | Use as architectural reference |
| 43 | Apache Fineract | apache/fineract `fineract-loan` | Desk | Apache-2.0 (desk) | Loan products, schedules, interest recalculation | Direct lending verification | Reference fixtures | M | Low | Low | Use as independent verification (differential) |
| 44 | GnuCash | Gnucash/gnucash | Licence | GPL-2/3 mix | Desktop accounting | Out of scope | — | — | — | High | Reject |
| 45 | ERPNext | frappe/erpnext | Licence | GPL-3 | ERP accounting | Out of scope | — | — | — | High | Reject |
| 46 | Actual Budget | actualbudget/actual | Licence | MIT | Personal budgeting | Out of scope | — | — | — | Low | Reject (scope) |
| 47 | OpenBB / OpenBQ platform | openbq-org/OpenBB (moved from OpenBB-finance) | Licence (Apache-2.0 at HEAD) | Apache-2.0 | Provider extensions (FRED, SEC, Treasury, BLS, OECD, …) | Provider patterns; org transition risk | Reference (port patterns) | M | Med | Med | Use as architectural reference |
| 48 | edgartools | dgunning/edgartools | Licence | MIT | EDGAR filings, XBRL facts, ownership | XBRL facts missing in EDGAR adapter | Reference (port patterns) | M | Med | Low | Selectively incorporate patterns |
| 49 | Arelle | Arelle/Arelle | Licence | Apache-2.0 | XBRL validation/processing | Validation of XBRL facts | External worker | L | Med | Low | Defer |
| 50 | exchange_calendars | gerrymanoim/exchange_calendars | Licence | Apache-2.0 | Session/holiday definitions for ~50 exchanges | Hand-maintained `TradingCalendar` | Data extraction with attribution | M | Med | Low | Selectively incorporate (data) |
| 51 | pandas_market_calendars | rsheftel/pandas_market_calendars | Licence | MIT | Wraps exchange_calendars + extras | Same | Reference | S | Low | Low | Use as architectural reference |
| 52 | TA-Lib | TA-Lib/ta-lib | Licence | BSD-3 | C indicator library | Skender already adopted | — | — | — | Low | Already adequately implemented |
| 53 | Stock Indicators for .NET | DaveSkender/Stock.Indicators | Licence + NuGet 2.7.4 | Apache-2.0 | Indicators | Already a dependency | Library | Done | Low | Low | Already adopted |
| 54 | OpenFIGI API examples | OpenFIGI/api-examples | Licence | Apache-2.0 | FIGI mapping examples | OpenFIGI adapter exists | — | — | — | Low | Already adequately implemented |
| 55 | sdmx (Python) | khaeru/sdmx | Licence | Apache-2.0 | SDMX-ML/JSON clients for ECB/IMF/OECD/BIS/… | No SDMX provider | Reference (port patterns) | M | Med | Low | Selectively incorporate patterns |
| 56 | fredapi | mortada/fredapi | Licence | Apache-2.0 | FRED + ALFRED vintages | Vintages missing | Reference | S | Low | Low | Use as architectural reference |
| 57 | DuckDB.NET | Giorgi/DuckDB.NET | Licence + NuGet 1.5.6.1 | MIT | Embedded analytical SQL over Parquet | Already a dependency | Library | Done | Low | Low | Already adopted; extend |
| 58 | Apache Arrow (C#) | apache/arrow `csharp/` | Licence + NuGet 23.0.0 | Apache-2.0 | Columnar interchange | Already a dependency | Library | Done | Low | Low | Already adopted; extend |
| 59 | QuestDB | questdb/questdb | Licence | Apache-2.0 | Time-series database | Would compete with retained storage | — | — | — | Low | Reject |
| 60 | Microsoft Qlib | microsoft/qlib | Licence | MIT | Quant research pipeline (Python) | Python runtime | External worker | L | High | Low | Defer |
| 61 | ML.NET | dotnet/machinelearning | Licence + NuGet 6.0.0 | MIT | In-process ML (.NET) | Data-quality classification | Library | M | Med | Low | Integrate as library (later) |
| 62 | Optuna | optuna/optuna | Licence | MIT | Hyperparameter search (TPE, pruning) | Strategy parameter search | External worker / reference | M | Med | Low | Defer |
| 63 | MLflow | mlflow/mlflow | Licence | Apache-2.0 | Experiment tracking | Run evidence exists | Reference | — | — | Low | Defer |
| 64 | hftbacktest | nkaz001/hftbacktest | Licence | MIT | Queue position, latency, L2/L3 replay (Rust) | Fill realism | Reference | M | Med | Low | Use as architectural reference |
| 65 | FsCheck | fscheck/FsCheck | Licence + NuGet 3.6.0 | BSD-3 | Property-based testing | Already a test dependency | Library | Done | Low | Low | Already adopted; extend |
| 66 | Microsoft Coyote | microsoft/coyote | Licence + NuGet 1.7.11 | MIT | Systematic concurrency testing | OMS/ledger concurrency | Library (tests) | L | Med | Low | Defer |
| 67 | QuantConnect Lean | QuantConnect/Lean | Licence | Apache-2.0 | Backtesting engine | Already integrated | Library | Done | Med | Low | Already adopted |
| 68 | NautilusTrader | nautechsystems/nautilus_trader | Licence | LGPL-3 | Rust/Python trading engine | No integration in tree | External engine | L | High | Med | Defer (coordinate with external-engine work) |

## 9. Prioritized implementation opportunity portfolio

Weighted score = Σ weight × (1–5 score) × 20, using the brief's weights (reuse 20%, user value
20%, correctness 15%, strategic 10%, architecture 10%, maintainability 10%, licensing 5%,
readiness 5%, performance 5%). **All scores are subjective judgments**, not measurements; the
items implemented in this PR were scored before implementation but by the same author, so treat
their rank with that bias in mind. Reproduce with the scoring table below.

| Rank | ID | Opportunity | Program | Upstream source | Simpler alternative | Reuse | User | Correct | Strat | Arch | Maint | Lic | Ready | Perf | Score /100 | Status |
| ---: | --- | --- | --- | --- | --- | -: | -: | -: | -: | -: | -: | -: | -: | -: | -: | --- |
| 1 | OPP-01 | Governed optimization engine (HiGHS) with independent verification | P3 | HiGHS | Keep hand-written projected-gradient solver | 5 | 4 | 5 | 4 | 5 | 4 | 5 | 5 | 5 | 92.0 | Implemented (this PR) |
| 2 | OPP-02 | Exact minimum-variance portfolio in QuantScript with explicit infeasibility | P3 | HiGHS | Tune MvOptimizer step size | 5 | 4 | 5 | 3 | 5 | 5 | 5 | 5 | 4 | 91.0 | Implemented (this PR) |
| 3 | OPP-03 | Cash-flow matching / dedicated bond portfolio (LP + whole-lot MIP) | P3 | HiGHS | Greedy maturity bucketing | 5 | 4 | 4 | 4 | 5 | 4 | 5 | 5 | 4 | 88.0 | Implemented (this PR) |
| 4 | OPP-05 | Rebalance-to-target with turnover, lot and concentration constraints | P3 | HiGHS (QP/MIP) | Proportional rebalance | 4 | 5 | 4 | 4 | 4 | 4 | 5 | 3 | 4 | 84.0 | Proposed (batch 2) |
| 5 | OPP-21 | ALFRED vintage (point-in-time) support in FRED adapter | P4/P10 | fredapi realtime_start/end pattern | Latest-vintage only | 3 | 4 | 5 | 3 | 5 | 4 | 5 | 4 | 5 | 81.0 | Proposed (batch 3) |
| 6 | OPP-06 | Duration/key-rate-matched bond portfolio construction | P1+P3 | HiGHS + existing BondAnalyticsService | Single-bond duration matching | 4 | 4 | 4 | 4 | 4 | 4 | 5 | 3 | 4 | 80.0 | Proposed (batch 2) |
| 7 | OPP-11 | Yield-curve bootstrapping (deposits/swaps/bonds) via QLNet | P1 | QLNet PiecewiseYieldCurve | Linear interpolation of par yields | 5 | 4 | 4 | 4 | 3 | 3 | 5 | 3 | 4 | 80.0 | Proposed |
| 8 | OPP-27 | Property-based ledger invariant suite (FsCheck) over posting kernel | P7/P11 | FsCheck (already a dependency) | More example tests | 4 | 2 | 5 | 3 | 5 | 5 | 5 | 5 | 4 | 79.0 | Partially implemented (existing FsCheck tests); extend |
| 9 | OPP-04 | Tax-lot selection optimizer (min realized gain subject to target quantity) | P3 | HiGHS | Existing FIFO/HIFO lot relief rules | 4 | 4 | 4 | 3 | 4 | 4 | 5 | 3 | 4 | 78.0 | Proposed (batch 2) |
| 10 | OPP-37 | DuckDB analytical workbench over retained Parquet + read-only ledger exports | P9 | DuckDB.NET (already a dependency) | Per-screen bespoke queries | 4 | 4 | 3 | 4 | 4 | 4 | 5 | 3 | 5 | 78.0 | Partially implemented (DuckDbQueryService); extend |
| 11 | OPP-38 | Arrow IPC export of backtest results for external research | P9/P16 | Apache.Arrow (already a dependency) | CSV export | 4 | 3 | 4 | 3 | 5 | 4 | 5 | 4 | 5 | 78.0 | Proposed |
| 12 | OPP-16 | ACTUS contract-type conformance fixtures for ContractualCashFlowEngine | P2/P7 | ACTUS test cases (actus-tests repo) | Hand-written amortisation fixtures | 4 | 3 | 5 | 4 | 4 | 4 | 3 | 3 | 4 | 77.0 | Proposed (needs license check of test corpus) |
| 13 | OPP-46 | Solver-verification certificate attached to optimization proposals in UI | P19/R | Meridian verifier (this PR) | Status only | 2 | 4 | 5 | 3 | 5 | 4 | 5 | 4 | 5 | 77.0 | Proposed (batch 2) |
| 14 | OPP-47 | Optimization workspace in browser Strategy/Portfolio screens over a shared endpoint | R | HiGHS via OPP-01 | QuantScript only | 3 | 5 | 4 | 4 | 4 | 3 | 5 | 2 | 4 | 77.0 | Proposed (needs charter decision; optimisation is a deferred lane) |
| 15 | OPP-10 | QLNet-backed independent bond pricing verification (YTM, accrued, duration) | P1/P7 | QLNet (BSD-3) | Extra hand-computed fixtures | 4 | 3 | 5 | 3 | 4 | 3 | 5 | 4 | 4 | 76.0 | In progress in #4060 (test-only differential suites) |
| 16 | OPP-13 | Option Greeks/implied vol via QLNet engines (European/American) | P1 | QLNet | Black-Scholes closed form only | 4 | 4 | 4 | 3 | 4 | 3 | 5 | 3 | 4 | 76.0 | Proposed |
| 17 | OPP-24 | QuickFIX/n FIX 4.4 drop-copy reader (read-only) into execution observations | P5 | QuickFIX/n (QuickFIX licence, BSD-style) | Broker-specific APIs only | 5 | 3 | 4 | 5 | 3 | 3 | 4 | 2 | 4 | 76.0 | Proposed (needs licence review) |
| 18 | OPP-12 | Swap/FRA/cap-floor valuation for Security Master derivatives | P1 | QLNet | Defer derivatives valuation | 5 | 3 | 4 | 4 | 3 | 3 | 5 | 2 | 4 | 75.0 | Proposed |
| 19 | OPP-35 | Historical VaR / ES over portfolio returns with explicit scenario sets | P6 | ORE/Strata methodology (reference) | AdvancedCarry-local VaR | 3 | 4 | 4 | 4 | 4 | 4 | 4 | 3 | 4 | 75.0 | Proposed (risk lane deferred by charter) |
| 20 | OPP-08 | Liquidity / cash-sweep allocation LP across accounts | P3 | HiGHS | Rule-based sweep | 4 | 3 | 4 | 3 | 4 | 4 | 5 | 3 | 4 | 74.0 | Proposed |
| 21 | OPP-14 | Holiday calendars & business-day conventions cross-check (QLNet calendars) | P1/P13 | QLNet Calendar classes | Maintain hand-coded holiday lists | 4 | 3 | 4 | 3 | 4 | 3 | 5 | 4 | 5 | 74.0 | Day counters in progress in #4060; calendars proposed |
| 22 | OPP-07 | Collateral allocation optimizer (eligibility, haircuts, concentration) | P3 | HiGHS | Manual allocation | 4 | 3 | 4 | 4 | 3 | 4 | 5 | 2 | 4 | 73.0 | Proposed |
| 23 | OPP-22 | US Treasury FiscalData / yield-curve provider | P4 | Treasury public API (OpenBB provider as reference) | Use FRED series | 3 | 3 | 4 | 3 | 4 | 4 | 5 | 4 | 5 | 72.0 | Proposed |
| 24 | OPP-23 | Ken French factor library importer for attribution research | P4/P8 | Data library + pandas-datareader parsing as reference | Manual CSV import | 3 | 3 | 4 | 3 | 4 | 4 | 4 | 4 | 5 | 71.0 | Proposed (data terms review) |
| 25 | OPP-32 | Modified Dietz / TWR / MWR cross-check vs Portfolio Performance algorithms | P8 | Portfolio Performance (EPL-1.0) as reference | Existing ReturnMeasurement.fs only | 3 | 3 | 5 | 3 | 4 | 4 | 3 | 3 | 4 | 71.0 | Proposed (reference only, EPL) |
| 26 | OPP-15 | Exchange session calendars generated from exchange_calendars data | P13 | exchange_calendars (Apache-2.0) as data source | Hand-maintained TradingCalendar | 4 | 3 | 4 | 3 | 3 | 3 | 4 | 3 | 5 | 70.0 | Proposed |
| 27 | OPP-19 | EDGAR XBRL financial-statement facts via companyfacts API (pattern from edgartools) | P4 | edgartools (MIT) parsing approach | Existing EDGAR filing adapter only | 3 | 4 | 3 | 4 | 4 | 3 | 4 | 3 | 4 | 70.0 | Proposed |
| 28 | OPP-09 | Risk-budget (risk parity) allocation | P3 | Riskfolio-Lib formulation (reference), HiGHS/convex reformulation | Inverse-volatility weights | 3 | 3 | 4 | 3 | 4 | 4 | 4 | 3 | 4 | 69.0 | Proposed |
| 29 | OPP-26 | Crypto exchange read-only connectivity via CryptoExchange.Net | P5 | CryptoExchange.Net (MIT) | Per-exchange REST adapters | 4 | 3 | 3 | 3 | 4 | 3 | 5 | 3 | 4 | 69.0 | Deferred (no crypto lane priority) |
| 30 | OPP-44 | Beancount/hledger journal export for independent audit | P16/P7 | Plain-text ledger formats (spec) | PDF/Excel export | 3 | 3 | 4 | 2 | 4 | 4 | 5 | 4 | 4 | 69.0 | Proposed |
| 31 | OPP-45 | Math.NET Numerics for robust root finding / interpolation in curve tooling | P15 | Math.NET Numerics (MIT) | Hand-rolled Newton/bisection | 4 | 2 | 4 | 2 | 4 | 4 | 5 | 4 | 4 | 69.0 | Proposed (adopt when OPP-11 starts) |
| 32 | OPP-33 | QuantStats-equivalent tearsheet metrics parity tests | P8 | QuantStats (Apache-2.0) formulas as reference | Existing BacktestMetricsEngine | 3 | 3 | 4 | 2 | 4 | 4 | 4 | 4 | 4 | 68.0 | Proposed |
| 33 | OPP-43 | OFX/QFX statement import into reconciliation connectors | P16 | OFX spec; libofx GPL-2 (reference only) | CSV mapping profiles | 2 | 4 | 4 | 3 | 4 | 4 | 3 | 3 | 4 | 68.0 | Proposed (independent implementation from spec) |
| 34 | OPP-25 | FIX session simulator for execution conformance tests | P5/P11 | QuickFIX/n acceptor | Mock gateways | 4 | 2 | 4 | 3 | 4 | 3 | 4 | 3 | 4 | 67.0 | Proposed |
| 35 | OPP-39 | Optuna/HPO-style parameter search over Strategy Designer with walk-forward guard | P10 | Optuna (MIT) as external worker or algorithm reference | Grid search | 3 | 4 | 3 | 4 | 3 | 3 | 5 | 2 | 3 | 67.0 | Proposed |
| 36 | OPP-20 | SDMX provider (ECB/IMF/OECD/BIS) through ProviderSdk | P4 | sdmx (Apache-2.0) as reference; SDMX-JSON spec | Per-agency bespoke adapters | 3 | 3 | 3 | 4 | 4 | 3 | 4 | 3 | 4 | 66.0 | Proposed |
| 37 | OPP-34 | Alphalens-style factor IC / quantile analysis in QuantScript | P8/P10 | Alphalens Reloaded (Apache-2.0) as reference | Ad-hoc scripts | 3 | 3 | 3 | 3 | 4 | 4 | 4 | 3 | 4 | 66.0 | Proposed |
| 38 | OPP-40 | ML.NET regime / anomaly classifier for data-quality signals | P10 | ML.NET (MIT) | Threshold rules | 3 | 3 | 3 | 3 | 4 | 3 | 5 | 3 | 4 | 65.0 | Proposed |
| 39 | OPP-18 | Fineract interest/repayment schedule differential tests for direct lending | P2/P8 | Apache Fineract (Apache-2.0) algorithms as reference | Spreadsheet fixtures | 3 | 3 | 4 | 3 | 3 | 3 | 4 | 2 | 4 | 64.0 | Proposed (verification only) |
| 40 | OPP-28 | hledger/Beancount differential journal check as offline tool | P7 | hledger (GPL-3) / Beancount (GPL-2) run as external CLI | In-process balance check only | 3 | 2 | 5 | 3 | 3 | 3 | 2 | 3 | 3 | 61.0 | Proposed (external process only) |
| 41 | OPP-42 | HftBacktest-style queue-position fill model for L2 replay | P12 | hftbacktest (MIT) model as reference | Existing fill models | 3 | 3 | 3 | 3 | 3 | 3 | 5 | 2 | 3 | 61.0 | Proposed (reference) |
| 42 | OPP-17 | ACTUS-shaped contract representation for loans/deposits (architectural reference) | P2 | ACTUS dictionary | Instrument-specific term records | 2 | 3 | 4 | 4 | 2 | 3 | 4 | 2 | 4 | 60.0 | Architectural reference |
| 43 | OPP-29 | TigerBeetle-style deterministic simulation for posting idempotency | P11 | TigerBeetle VOPR approach (reference) | Concurrency unit tests | 2 | 2 | 5 | 3 | 3 | 3 | 5 | 2 | 4 | 60.0 | Architectural reference |
| 44 | OPP-36 | ORE as an optional external risk worker (XVA/PFE) | P6 | Open Source Risk Engine (modified BSD) | Defer XVA | 4 | 2 | 4 | 4 | 2 | 2 | 4 | 1 | 2 | 59.0 | Deferred |
| 45 | OPP-30 | Coyote systematic concurrency testing of OMS/ledger actors | P11 | Microsoft Coyote (MIT) | Stress tests | 3 | 1 | 4 | 3 | 3 | 3 | 5 | 2 | 3 | 56.0 | Deferred (rewriting needed) |
| 46 | OPP-41 | MLflow-compatible experiment run export (lineage only) | P10 | MLflow (Apache-2.0) tracking schema | Existing run evidence | 2 | 2 | 3 | 3 | 3 | 3 | 5 | 3 | 4 | 55.0 | Deferred |
| 47 | OPP-31 | Formance-style multi-asset transfer numscript as ledger import format | P7/P16 | Formance ledger (MIT) | Existing journal import | 2 | 2 | 3 | 3 | 2 | 3 | 5 | 2 | 3 | 51.0 | Rejected (duplicates authoritative ledger) |

### Coherent batches

| Batch | Opportunities | Theme | Prerequisite |
| --- | --- | --- | --- |
| 1 (this PR) | OPP-01, 02, 03 | Governed optimization foundation | — |
| 2 | OPP-04, 05, 06, 46 | Portfolio decisions on the same engine: tax lots, constrained rebalance, duration matching, verification certificates | Registry item for optimization outside QuantScript, or keep in QuantScript |
| 3 | OPP-10, 11, 14, 45 | QLNet as independent verifier and curve source | Verification started in #4060; curve bootstrapping (OPP-11) still needs a runtime (non-test) reference and an error-budget policy for `double` vs decimal |
| 4 | OPP-21, 22, 20, 19 | Point-in-time and official-sector data | Data terms review per source |
| 5 | OPP-27, 16, 18, 28, 44 | Independent financial verification | ACTUS corpus licence; GPL tools external only |
| 6 | OPP-24, 25 | FIX read-only connectivity | QuickFIX licence review; no live mutation |
| 7 | OPP-35, 32, 33, 34, 37, 38 | Risk, performance parity and analytics workbench | Charter decision for enterprise risk |

## 10. Recommended strategic integration programs (revised)

| Program | Revised scope | Status |
| --- | --- | --- |
| 1 Instrument analytics | QLNet as verification engine and curve bootstrapper; QuantLib/Strata as references | Verification in progress (#4060); bootstrapping proposed |
| 2 Contract lifecycle | Keep `ContractualCashFlowEngine`; ACTUS/Fineract as conformance references | Proposed (batch 5) |
| 3 Optimization | HiGHS engine with independent verification | **Newly implemented** (foundation + 2 workflows) |
| 4 Data providers | Port patterns from OpenBB/edgartools/sdmx/fredapi into ProviderSdk adapters | Proposed (batch 4) |
| 5 Connectivity | QuickFIX/n read-only drop copy; crypto deferred | Proposed (batch 6); blocked by licence review |
| 6 Risk | Native historical VaR/ES; ORE deferred | Proposed; blocked by charter (enterprise risk deferred) |
| 7 Independent verification | FsCheck extension; external hledger/Beancount checks | Partially implemented (FsCheck exists) |
| 8 Performance & attribution | Formula parity with QuantStats/Portfolio Performance as references | Proposed |
| 9 Analytics infrastructure | Extend existing DuckDB/Arrow | Partially implemented |
| 10 Quant research | ML.NET and Optuna-style search after point-in-time data | Proposed; blocked by OPP-21 |
| 11 Reliability | FsCheck first; Coyote/VOPR as references | Partially implemented |
| 12 Execution research | hftbacktest queue model as reference; coordinate with Lean | Proposed |

Consolidated: Programs 7 and 11 overlap and should be run as one verification program.

## 11. Source-code reuse details for this PR

| Reused | How | Modified? |
| --- | --- | --- |
| HiGHS solver algorithms (simplex, IPM, branch-and-cut, QP active set) | Native library from `Highs.Native` 1.16.0 | No |
| HiGHS .NET wrapper `Highs.HighsLpSolver`, `HighsModel`, `HighsHessian` | Managed assembly from the package | No |
| HiGHS C API `Highs_versionMajor/Minor/Patch`, `Highs_githash` | Four `DllImport`s in `HighsOptimizationBackend` | N/A (calls only) |

No upstream source files were copied into the repository. Meridian-authored code: problem model,
validation, engine, verifier, two workflows, QuantScript bindings and tests.

## 12. Financial integrity implications

- Authority: results are proposals in memory; nothing posts, routes or persists. The project
  references no storage, ledger, execution or Security Master assembly.
- Precision: solver works in `double`; money is published and re-verified in `decimal`; weights
  remain `double` (dimensionless) with verification tolerance 1e-6 scaled.
- Missing vs zero: `Solution`, `TotalCost`, `Holdings` are `null` whenever no verified result
  exists — never zero.
- Units: return unit is carried in the request and printed; cash-flow currency is enforced.
- Reproducibility: deterministic solver for the same inputs and version; version recorded on every
  result.
- Synthetic vs observed: all test data is synthetic and labelled so in the tests.

## 13. Rejected alternatives

- Improving the hand-written optimizer (unproven; no infeasibility certificates).
- OR-Tools as the first backend (no general QP in the .NET linear solver; heavier package graph).
- Python worker with CVXPY/Riskfolio (runtime and protocol cost for capability HiGHS offers in-process).
- Replacing the authoritative ledger with TigerBeetle or Formance (violates authority boundary).
- Linking GPL/LGPL code (FinancePy, cvxportfolio, hledger, Beancount, libofx, NautilusTrader).
- Opening a browser/WPF optimization workspace in this PR (deferred product lane per charter).

## 14. Recommended subsequent batches

1. **Batch 2 — portfolio decisions:** tax-lot selection (MIP), constrained rebalance with turnover
   and concentration limits (QP), duration-matched bond selection using `IBondAnalyticsService`
   outputs as coefficients; attach `VerificationReport` to proposals.
2. **Batch 3 — QLNet curves:** after #4060 lands, extend its differential suites to floating
   bonds and calendars, then adopt QLNet curve bootstrapping as a runtime reference with an
   explicit `double`-versus-decimal error budget.
3. **Batch 4 — point-in-time data:** ALFRED vintages in the FRED adapter, Treasury FiscalData,
   SDMX for ECB/IMF/OECD.
4. Wire `ContractualCashFlowEngine` projections into `CashFlowMatchingRequest` so matching runs
   on governed Security Master terms instead of supplied flows.
