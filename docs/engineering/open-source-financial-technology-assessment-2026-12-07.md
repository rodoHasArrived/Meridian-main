# Open-Source Financial Technology Assessment — 2026-12-07

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-07

A dated acquisition assessment: which mature open-source financial software Meridian should reuse,
how, and in what order — plus the first implemented batch. Roadmap registries
(`docs/roadmap/data/*.yml`) remain authoritative for sequencing; this page is evidence and
recommendation, not a commitment.

## 1. Executive summary

- **Implemented (this batch):** QLNet 1.13.2 (BSD-3-Clause) is adopted as a **test-only independent
  verification engine**. Seeded differential suites compare Meridian's authoritative kernels —
  `BondPricingMath` (price, yield, Macaulay/modified duration, convexity, DV01), the canonical
  `DayCountConventions` engine (eight ISDA conventions including Act/Act ICMA, 30E/360 ISDA with the
  February-maturity carve-out, and Business/252), the backtest `XirrCalculator`, and
  `BlackScholesCalculator` (price, delta, vega, normal CDF, implied volatility) — against
  independently written QLNet implementations. 40 new tests; each family has a seeded-fault
  (mutation) test proving the comparison detects a real discrepancy.
- **Defect found and fixed:** the differential exposed that `BlackScholesCalculator.ImpliedVolatility`
  returned `null` for ordinary out-of-the-money calls (at least 10 of the seeded cases; e.g. S=103.70, K=133.96,
  σ=17.7%, T=1.09y) and in one case reported the **0.001 clamp floor as a solved volatility** for a
  call whose true volatility was 86.5%. The covered-call overwrite strategy sells exactly such OTM
  calls and silently fell back to a 20% volatility. The solver is now a bracketed (safeguarded)
  Newton–bisection that never reports an unsolved bound. This changes backtest marks for affected
  OTM calls (Level 2).
- **Confirmed correct:** Meridian's bond pricing kernel agrees with QLNet to ≤1e-9 per 100 face on
  400 seeded bonds per yield convention (plus 200 per convention for the yield solve) (frequencies 1/2/4/12, maturities to 40y, yields −0.5%…15% including zero);
  every equivalent day-count convention agrees to ≤1e-12 on ~3,200 date pairs each including a
  month-end/February/leap-year edge grid; XIRR agrees to ≤1e-6 on 300 seeded histories and at
  −35%…+300% returns.
- **Licensing finding:** StockSharp's upstream repository is now under a **proprietary custom licence
  (EULA)**, not Apache-2.0 as `docs/reference/open-source-references.md` stated. The entry is
  corrected; StockSharp is rejected for incorporation.
- **Upstream-semantics findings:** QLNet's `basisPointValue` is signed and scales its convexity term
  by 1/100 (QuantLib heritage), and QLNet's simple-compounding NPV chains coupon-to-coupon. Neither is
  Meridian's definition; both boundaries are now pinned in tests so they cannot be silently
  substituted.
- **Register:** 78 candidate components across 70 upstream repositories (licence and HEAD commit
  checked on 2026-12-07); **44 ranked opportunities**; 12 strategic programs consolidated into 6.

## 2. Repository baseline

| Item | Value |
| --- | --- |
| Baseline | `origin/main` @ `62fa557ab8ec74f8711e7faeb8000e54363f8ae7` (2026-12-07) |
| Branch | `claude/confident-hypatia-7b6i8k` |
| SDK / target | .NET SDK 10.0.100, `net10.0` (WPF `net10.0-windows10.0.19041.0`) |
| Package management | Central (`Directory.Packages.props`), single `nuget.org` source, no fallback folders |
| Already-adopted OSS relevant here | DuckDB.NET.Data.Full 1.5.6.1, Apache.Arrow 23.0.0, Parquet.Net 5.5.0, Skender.Stock.Indicators 2.7.4, FsCheck.Xunit 3.6.0 (11 test files) |
| Open PR overlap checked | No open PR touches `src/Meridian.Backtesting.Sdk`; #4055/#3997/#3990 edit other lines of `Directory.Packages.props`; #4058 edits `docs/engineering/README.md` |

## 3. Existing Meridian capability inventory (source-grounded)

Keyword and file inspection of current `src/`; "absent" means no implementation was found by the
search, not a proof of absence.

| Area | Current implementation (evidence) | Assessment |
| --- | --- | --- |
| Bond analytics | `Meridian.Instruments/FixedIncome/BondAnalyticsService` (v1/v2/v3 model versions), `Meridian.Contracts/FixedIncome/BondPricingMath`, `DiscountMath`; decimal outputs, 12-dp rounding, golden fixtures | Mature and versioned; lacked an independent oracle → **now verified** |
| Day counts | `Meridian.Contracts/SecurityMaster/DayCountConventions` (canonical; F# delegates to it), `ScheduleDayCount` | Mature → **now verified against QLNet** |
| Contractual cash flows | `Meridian.Contracts/CashFlows/ContractualCashFlowEngine`, cash-flow scenarios incl. vanilla IRS (#4017) | Mature; IRS/curve oracle is next batch |
| Calendars | File calendars (`FileBusinessDayCalendarSource`), `HolidayBusinessDayCalendar`, `TradingCalendar` | Adequate; rule-based oracle proposed (O07/O18) |
| Backtest metrics | `Meridian.Backtesting/Metrics` incl. `XirrCalculator` | XIRR **verified**; Sharpe/Sortino parity proposed (O35) |
| Options (backtest) | `BlackScholesCalculator` (European call, A&S CDF) | **Defect fixed** (IV solver) |
| Data providers | Adapters for FRED, ECB, EDGAR, OpenFIGI, NY Fed, Nasdaq Data Link, Polygon, Tiingo, Alpaca, IB, … | Already broad; upstream OSS mainly a pattern reference |
| Analytics infra | `Meridian.Storage/Query/DuckDbQueryService`, Parquet sinks, Arrow | Already adopted |
| Ledger / reconciliation | `Meridian.Ledger`, `Meridian.FSharp.Ledger`, `FinancialOperations` | Authoritative; external verifiers only |
| Optimisation | No LP/QP/MIP solver found | Gap (Program C) |
| Market risk (VaR/ES, XVA) | Linear stress model; no VaR/ES/PFE found | Gap (Program F) |
| FIX connectivity | None found | Gap (Program E) |

## 4. Method and evidence levels

- **Source/behaviour-inspected:** QLNet 1.13.2 — public API reflected from the shipped assembly,
  behaviour measured by differential tests in this repository.
- **Licence/HEAD-verified ("desk review"):** every other register row — repository reachability and
  `HEAD` commit via `git ls-remote`, licence from the `LICENSE`/`COPYING` file at `HEAD` on
  2026-12-07. Where the first line of the file is only a copyright notice, the SPDX identifier comes
  from the remaining text as published; **re-verify the exact file at the version you incorporate.**
  Capabilities for desk-review rows are from upstream documentation, not code read in this run.
- **Effort-avoided figures are estimates** (solo-developer weeks for an equivalent, independently
  tested implementation), not measurements.
- The GitHub REST API for repositories outside this one is not available to this session, so
  maintenance cadence (issues, release frequency) was not measured; HEAD commits show activity only.

## 5. Findings by investigative pass

| Pass | Key finding | Disposition |
| --- | --- | --- |
| A Instrument analytics | QLNet maps cleanly onto Meridian's bond kernel for compounded conventions; Meridian's kernel is correct to 1e-9. QLNet double precision and global `Settings` make it unsuitable as the runtime authority. | Verification engine (implemented); runtime use rejected |
| B Contract lifecycle | ACTUS dictionary is CC BY-SA; reference implementation repos moved (`actus-core` no longer resolves; `actus-service`/`actus-webapp` exist). Meridian's contractual cash-flow engine already covers bullets/amortisers. | Taxonomy reference; reference-output verification deferred pending licence confirmation |
| C Optimisation | HiGHS (MIT) and OSQP (Apache-2.0) are the cleanest native solvers; OR-Tools (Apache-2.0) adds CP-SAT for tax-lot selection but ships ~100 MB of native runtimes. cvxportfolio is GPL. | Recommend HiGHS first behind an explicit proposal contract with independent feasibility certification (O10, O14) |
| D Data providers | Meridian already has FRED, ECB, EDGAR, OpenFIGI, NY Fed adapters. OpenBB's repo `OpenBB-finance/OpenBB` and `openbq-org/OpenBB` resolve to the **same HEAD** (`97d575ea3601`), licence header Apache-2.0. Highest-value gaps: ALFRED vintages (point-in-time), XBRL fact normalisation. | Pattern reference; selective EdgarTools port (O20), ALFRED vintages (O22) |
| E Connectivity | QuickFIX/n (BSD-style QuickFIX licence) is the only mature .NET FIX engine; StockSharp is now proprietary. | QuickFIX/n read-only drop copy (O23); StockSharp rejected |
| F Risk | ORE (modified BSD) is the only open XVA/PFE engine; requires a C++ worker. VaR/ES can be built on Math.NET statistics. | ORE deferred; VaR/ES with Math.NET (O28) |
| G Accounting verification | Ledger CLI (BSD-3) is the licence-simplest plain-text verifier; hledger/Beancount are GPL — usable as separate CLI processes on exported journals, but this still needs explicit licence review before shipping any wrapper. | Journal-export differential (O30) |
| H Financing | Fineract is a full JVM platform; only its schedule outputs are useful as fixtures. | Reference (O17) |
| I Performance | QuantStats/empyrical (Apache-2.0) give metric definitions; Portfolio Performance (EPL-1.0) defines TTWROR/IRR. | Parity fixtures (O35/O36) |
| J Analytics workbench | DuckDB.NET and Arrow are already adopted; QuestDB would create a competing store. | Expand DuckDB workbench (O38); QuestDB rejected |
| K ML research | Qlib/ML.NET/Optuna/MLflow all permissive; point-in-time feature discipline is the prerequisite, not the library. | Deferred |
| L Microstructure | HftBacktest (MIT) queue models are portable equations; NautilusTrader (LGPL) belongs to the external-engine initiative. | Port model equations later (O42) |
| M Calendars & reference data | QLNet and exchange_calendars encode rule-based holidays; Meridian keeps governed calendar files. | Oracle for calendar files (O07/O18) — never a silent replacement |
| N Synthetic worlds | `tests/Shared/SyntheticFinance` already generates seeded scenarios with an independent oracle; QLNet can extend it to instrument-level expectations. | Extend (next batch) |
| O Numerical precision | Measured: A&S normal CDF max error 7.5e-8 vs QLNet over [−8, 8]; bond kernel double→decimal 12-dp rounding loses nothing measurable at 1e-9; large-notional (1e8×) prices agree to 1e-13 relative. | Documented error budgets in tests |
| P Reliability | FsCheck already present; Coyote (MIT) fits WAL/ledger concurrency testing. | Expand FsCheck (O32); Coyote later (O33) |
| Q Interoperability | OFX: LibOFX is GPL — use the spec, not the code. Plain-text ledger formats are a good lossless-export target. | O30/O43 |
| R UX | Verification evidence is engineering-only in this batch; the natural operator surface is an "independently verified by" line on bond analytics results once the runtime boundary is approved. | Proposed (next batch) |
| S Licensing | GPL/AGPL/Commons-Clause/proprietary candidates rejected for incorporation: FinancePy, cvxportfolio, LibOFX, GnuCash, ERPNext, backtesting.py (AGPL), vectorbt (Commons Clause), StockSharp (EULA). | Recorded in register |
| T Creative | "Cross-engine calculation certification": the same seeded fixture families can be run against QLNet, QuantStats and a plain-text ledger to produce one verification report per Meridian model version. | Program 1 below |

## 6. Open-source capability acquisition register

Fields not shown per row (financial-correctness implications, security, validation, prerequisites)
are uniform within each program and are stated in §8. Recommendation vocabulary follows the brief:
adopt directly · integrate as a library · selectively incorporate source · external worker ·
independent verification engine · architectural reference · defer · reject.

| # | Component | Upstream @ HEAD inspected 2026-12-07 | Licence (LICENSE at HEAD) | Capability | Meridian state / gap | Mechanism | Effort avoided (estimate) | Maintenance | Recommendation |
|---:|---|---|---|---|---|---|---|---|---|
| 1 | QLNet — CashFlows npv/yield/duration/convexity | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Bond cash-flow analytics on dated legs | Meridian kernel exists (bond-pricing-math-v1); no independent oracle | Test-only NuGet 1.13.2 | 2–4 wk oracle build | Low (pinned, test-only) | Independent verification engine — **implemented** |
| 2 | QLNet — DayCounters (Act/360, Act/365F, NoLeap, Act/365.25, 30/360 BondBasis, 30E/360, German, Act/Act ISDA/ISMA, Business252) | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | ISDA day-count fractions | Canonical DayCountConventions engine exists | Test-only NuGet | 1–2 wk | Low | Independent verification engine — **implemented** |
| 3 | QLNet — BlackCalculator / CumulativeNormalDistribution | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Black-76/BSM closed forms, exact normal CDF | Backtest BSM uses A&S CDF; IV solver defect found | Test-only NuGet | 1 wk | Low | Independent verification engine — **implemented** |
| 4 | QLNet — CashFlows.yield as XIRR oracle | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Irregular-flow IRR with Act/365F | Backtest XirrCalculator | Test-only NuGet | <1 wk | Low | Independent verification engine — **implemented** |
| 5 | QLNet — FixedRateBond/BondFunctions accrued & clean price | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Instrument-level bond pricing | BondAnalyticsService (v2) via service fakes | Test-only | 2 wk | Low | Next batch (O04) |
| 6 | QLNet — PiecewiseYieldCurve bootstrap | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Deposit/swap curve bootstrap | Security Master curves + curve valuation | Test-only oracle | 3–6 wk | Low–medium | Next batch (O05) |
| 7 | QLNet — VanillaSwap/DiscountingSwapEngine | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | IRS NPV, fair rate | Cash-flow scenario vanilla IRS method (#4017) | Test-only oracle | 2–4 wk | Low | Next batch (O06) |
| 8 | QLNet — UnitedStates(NYSE/GovernmentBond/SOFR) calendars | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Rule-based holiday calendars | Meridian file calendars + TradingCalendar | Test-only oracle; never runtime substitute | 1 wk | Low | Verification (O07) |
| 9 | QLNet — runtime analytics dependency | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Full library at runtime | Would duplicate decimal kernels and model versioning | Production NuGet | n/a | High (double precision, 7 MB, global Settings singleton) | Reject for runtime now |
| 10 | QuantLib (C++) core | `lballabio/QuantLib` @ `156c70ecb0d4` | BSD-3-Clause (modified, 'QuantLib license') | Reference quant library | QLNet is the .NET port | Architectural reference | — | — | Architectural reference |
| 11 | QuantLib-SWIG (Python/C#) | `quantlib/QuantLib-SWIG` @ `9ac98fab4c1a` | BSD-3-Clause (modified) | Bindings | Native build burden on Windows/Linux | Worker only | — | High | Defer |
| 12 | OpenGamma Strata | `OpenGamma/Strata` @ `171b1c3c9347` | Apache-2.0 | Java market risk, curves, scenarios | JVM worker | External worker | 6+ wk | High (JVM) | Architectural reference |
| 13 | Open Source Risk Engine (ORE) | `OpenSourceRisk/Engine` @ `9453346261be` | Modified BSD (ORE license) | XVA, PFE, SIMM, stress | No XVA/PFE in Meridian | Isolated worker (XML in/CSV out) | 3–6 mo | High (C++ build) | Defer (O27) |
| 14 | FinancePy | `domokane/FinancePy` @ `d4f733780778` | GPL-3.0 | Python fixed income/derivatives | Copyleft; Python | Research reference only | — | — | Reject for incorporation (GPL) |
| 15 | finmath-lib | `finmath/finmath-lib` @ `d90b7672d7e2` | Apache-2.0 | Java MC/LMM models | JVM | Architectural reference | — | High | Architectural reference |
| 16 | ACTUS dictionary | `actusfrf/actus-dictionary` @ `356f7663f260` | CC BY-SA (per LICENSE.md) | Standard contract taxonomy & terms | Security Master taxonomy | Mapping reference | 2–3 wk | Low | Architectural reference (O16) |
| 17 | ACTUS service (reference engine) | `actusfrf/actus-service` @ `7293157a7f27` | Verify per-repo (not confirmed this run) | Contract event generation | Contractual cash-flow engine exists | External verification worker | 4–8 wk | Medium | Defer pending license confirmation (O15) |
| 18 | Rateslib | `attack68/rateslib` @ `1c4e6f060e1b` | Source-available, commercial terms (per prompt) | Curves/FX/derivatives | — | — | — | — | Research lead only (licence) |
| 19 | Math.NET Numerics | `mathnet/mathnet-numerics` @ `84e9432bc1e8` | MIT | Root finding, LA, statistics, distributions | Bespoke bisection/A&S CDF | Library | 1–3 wk | Low | Integrate as library when a model version is next revised (O09/O28) |
| 20 | Riskfolio-Lib | `dcajasn/Riskfolio-Lib` @ `344b899eb72e` | BSD-3-Clause | Risk-budget & CVaR portfolio optimisation | No optimizer | Python worker | 6–10 wk | Medium–high | Defer (O13) |
| 21 | PyPortfolioOpt | `robertmartin8/PyPortfolioOpt` @ `a6638d2e06da` | MIT | MV, HRP, Black-Litterman | No optimizer | Python worker / reference | 4–6 wk | Medium | Architectural reference |
| 22 | skfolio | `skfolio/skfolio` @ `c2333a11dc56` | BSD-3-Clause | sklearn-style portfolio optimisation, CV | No optimizer | Python worker | 6–10 wk | Medium | Defer (O13) |
| 23 | cvxportfolio | `cvxgrp/cvxportfolio` @ `351c782b9b8b` | GPL-3.0 | Multi-period optimisation | Copyleft | Reference only | — | — | Reject for incorporation (GPL) |
| 24 | Google OR-Tools | `google/or-tools` @ `53aa0c3d5b7c` | Apache-2.0 | CP-SAT, LP/MIP (NuGet Google.OrTools 9.15) | No combinatorial solver | Library (native runtimes ~100 MB) | 4–8 wk | Medium (native assets) | Integrate as library for tax-lot selection (O12) |
| 25 | HiGHS | `ERGO-Code/HiGHS` @ `ae2dc9ee986a` | MIT | LP/MIP/QP solver (NuGet Highs.Native 1.14) | No LP solver | Library via C API wrapper | 4–8 wk | Medium (native) | Integrate as library — preferred first solver (O10/O11) |
| 26 | CVXPY | `cvxpy/cvxpy` @ `4d653247b25a` | Apache-2.0 | Convex modelling | Python | Worker | — | Medium | Defer |
| 27 | OSQP | `osqp/osqp` @ `1572ae068e9c` | Apache-2.0 | QP solver | No QP solver | Native library | 3–6 wk | Medium | Integrate with HiGHS evaluation (O10) |
| 28 | QuantStats | `ranaroussi/quantstats` @ `d1a214fb906e` | Apache-2.0 | Performance tear sheets | Backtest metrics exist | Parity oracle (fixtures) | 1–2 wk | Low | Verification (O35) |
| 29 | empyrical | `quantopian/empyrical` @ `40f61b4f229d` | Apache-2.0 | Return/risk metrics | Backtest metrics exist | Parity oracle | 1 wk | Low (archived upstream) | Verification (O35) |
| 30 | Alphalens Reloaded | `stefan-jansen/alphalens-reloaded` @ `60755d1cc7d9` | Apache-2.0 | Factor IC/quantile analysis | Strategy research | Python worker or port of formulas | 3–4 wk | Medium | Defer (O37) |
| 31 | QuickFIX/n | `connamara/quickfixn` @ `87a13bb25afd` | QuickFIX Software License 1.0 (BSD-style) | FIX 4.x/5.0 engine | No FIX | Library | 3–6 mo | Medium | Integrate as library for read-only drop copy (O23) |
| 32 | CCXT | `ccxt/ccxt` @ `9bb538dbcdbe` | MIT | 100+ crypto exchanges (JS/Py/C#) | Crypto venues absent | Worker / reference metadata | — | High churn | Defer (O25) |
| 33 | Hummingbot | `hummingbot/hummingbot` @ `3351adad0a09` | Apache-2.0 | Market-making bots | Execution research | Reference | — | High | Architectural reference |
| 34 | StockSharp | `StockSharp/StockSharp` @ `1f01647091e0` | **Proprietary custom licence (EULA)** — not Apache-2.0 at HEAD | Broker connectors | Meridian has provider-name references only, no packages | None | — | — | **Reject** (licence changed; existing doc corrected) |
| 35 | ExchangeSharp | `jjxtra/ExchangeSharp` @ `7aebe46b6485` | MIT | Crypto REST/WS clients | — | Library | — | Medium | Defer |
| 36 | ib_async | `ib-api-reloaded/ib_async` @ `1d097e7736b7` | BSD-2-Clause | IB API asyncio wrapper | IB adapter exists | Reference | — | — | Architectural reference (O26) |
| 37 | CryptoExchange.Net | `JKorf/CryptoExchange.Net` @ `58af99c09eb0` | MIT | Shared crypto client base | — | Library | 2–4 wk per venue | Medium | Defer (O24) |
| 38 | vn.py | `vnpy/vnpy` @ `c6e231caf32b` | MIT | Python trading platform | — | Reference | — | — | Architectural reference |
| 39 | python-fints | `raphaelm/python-fints` @ `eda20b4fec2e` | LGPL-3.0 | German FinTS banking | Out of scope for current roadmap | — | — | — | Defer |
| 40 | LibOFX | `libofx/libofx` @ `ea5d1cb71a63` | GPL-2.0 | OFX parser | Copyleft C | Spec reference only | — | — | Reject for incorporation (GPL); use OFX spec (O43) |
| 41 | TigerBeetle | `tigerbeetle/tigerbeetle` @ `b5958419b082` | Apache-2.0 | Double-entry DB, VOPR simulation | Ledger is authoritative | Approach reference (deterministic simulation) | — | — | Architectural reference (O31) |
| 42 | Formance Ledger | `formancehq/ledger` @ `30a8654e9b46` | MIT | Programmable ledger, Numscript | Ledger is authoritative | Reference | — | — | Architectural reference (O34) |
| 43 | Beancount | `beancount/beancount` @ `a8dfa67d85d9` | GPL-2.0 | Plain-text accounting with balance assertions | — | External CLI verifier (process boundary; no linking) | 2–3 wk | Low | Verification via export (O30) — licence review |
| 44 | hledger | `simonmichael/hledger` @ `e67fe933eccc` | GPL-3.0 | Plain-text accounting | — | External CLI verifier | 2–3 wk | Low | Verification via export (O30) — licence review |
| 45 | Ledger CLI | `ledger/ledger` @ `81c26c7b97cb` | BSD-3-Clause | Plain-text accounting | — | External CLI verifier | 2 wk | Low | Preferred plain-text verifier (O30) |
| 46 | Portfolio Performance | `portfolio-performance/portfolio` @ `c2a442eb6f15` | EPL-1.0 | TTWROR/IRR, import formats | Performance services exist | Method reference / fixtures | 1–2 wk | Low | Verification (O36) |
| 47 | Apache Fineract | `apache/fineract` @ `717209a937ab` | Apache-2.0 | Loan servicing, schedules | DirectLending exists | Reference outputs | — | High (JVM platform) | Architectural reference (O17) |
| 48 | GnuCash | `Gnucash/gnucash` @ `98faf1e05db1` | GPL-2.0/3.0 mix | Desktop accounting | — | — | — | — | Reject |
| 49 | ERPNext | `frappe/erpnext` @ `0a03b4a36917` | GPL-3.0 | ERP | — | — | — | — | Reject |
| 50 | Actual Budget | `actualbudget/actual` @ `44146e812445` | MIT | Personal budgeting | Out of scope | — | — | — | Reject (scope) |
| 51 | OpenBB / OpenBQ | `OpenBB-finance/OpenBB (same HEAD as openbq-org/OpenBB)` @ `97d575ea3601` | Apache-2.0 (per LICENSE header) | Provider extensions | Meridian already has FRED, ECB, EDGAR, OpenFIGI, NY Fed adapters | Reference for request/parse patterns; no runtime | — | Medium (org transition) | Architectural reference; re-verify licence per extension |
| 52 | EdgarTools | `dgunning/edgartools` @ `257213538fa3` | MIT | EDGAR filings & XBRL | Edgar adapter exists | Selective port of XBRL mapping logic | 3–4 wk | Medium | Selectively incorporate (O20) |
| 53 | Arelle | `Arelle/Arelle` @ `fb6417beb8cd` | Apache-2.0 (per LICENSE.md) | XBRL processor | — | Worker | — | High | Defer |
| 54 | exchange_calendars | `gerrymanoim/exchange_calendars` @ `eb6e13dbd430` | Apache-2.0 | Exchange sessions/holidays | Calendar files | Fixture generator (offline) | 2 wk | Low | Verification (O18) |
| 55 | pandas_market_calendars | `rsheftel/pandas_market_calendars` @ `41f66bbae4a1` | MIT | Exchange calendars | Calendar files | Fixture generator | 2 wk | Low | Verification (O18) |
| 56 | TA-Lib | `TA-Lib/ta-lib` @ `6f56117e46ce` | BSD-3-Clause | Technical indicators (C) | Stock.Indicators referenced | Parity oracle | 1 wk | Low | Verification (O44) |
| 57 | Stock Indicators for .NET | `DaveSkender/Stock.Indicators` @ `b22e0031baf7` | Apache-2.0 | Indicators (.NET) | Already referenced (2.7.4) | Library | — | Low | Already adopted |
| 58 | OpenFIGI api-examples | `OpenFIGI/api-examples` @ `56a0f365185f` | Apache-2.0 | Mapping API samples | OpenFigi adapter exists | Reference | — | — | Already adequately implemented |
| 59 | sdmx (Python) | `khaeru/sdmx` @ `beaac45bd1e8` | Apache-2.0 | SDMX client (ECB/IMF/OECD) | ECB adapter exists | Pattern reference | 2–4 wk | Low | Architectural reference (O21) |
| 60 | fredapi | `mortada/fredapi` @ `d0a0ba3001eb` | Apache-2.0 | FRED/ALFRED client | Fred adapter exists (no vintages) | Pattern reference | 1 wk | Low | Architectural reference (O22) |
| 61 | DuckDB.NET | `Giorgi/DuckDB.NET` @ `294cba3aea09` | MIT | Embedded OLAP SQL | Already referenced (DuckDbQueryService) | Library | — | Low | Already adopted (O38 expands) |
| 62 | Apache Arrow (C#) | `apache/arrow` @ `89e62c51e29c` | Apache-2.0 | Columnar interchange | Already referenced (23.0.0) | Library | — | Low | Already adopted (O39) |
| 63 | QuestDB | `questdb/questdb` @ `fc71ab0e4f71` | Apache-2.0 | Time-series DB | Would compete with storage authority | — | — | High | Reject (authority) |
| 64 | Microsoft Qlib | `microsoft/qlib` @ `8a1650373148` | MIT | ML research platform | — | Worker | — | High | Defer |
| 65 | ML.NET | `dotnet/machinelearning` @ `5b72b4c0d11e` | MIT | In-process ML | — | Library | — | Medium | Defer |
| 66 | Optuna | `optuna/optuna` @ `a2b99b253771` | MIT | Hyper-parameter search | Grid search | Worker | 2–3 wk | Medium | Defer (O40) |
| 67 | MLflow | `mlflow/mlflow` @ `b75551a3d9b9` | Apache-2.0 | Experiment tracking | Run records exist | Export format | — | Medium | Defer (O41) |
| 68 | HftBacktest | `nkaz001/hftbacktest` @ `5f3ec40b2afb` | MIT | Queue-position L2/L3 backtesting | Fill models exist | Model-equation port | 3–4 wk | Medium | Selectively incorporate (O42) |
| 69 | FsCheck | `fscheck/FsCheck` @ `1ef52cfc65d5` | BSD-3-Clause | Property-based testing | Already referenced (3.6.0, 11 test files) | Library | — | Low | Already adopted (O32 expands) |
| 70 | CsCheck | `AnthonyLloyd/CsCheck` @ `d32f57134bf2` | Apache-2.0 | C# PBT with shrinking and concurrency checks | FsCheck present | Library | — | Low | Defer (avoid two PBT libraries) |
| 71 | Microsoft Coyote | `microsoft/coyote` @ `da116236f6ea` | MIT | Systematic concurrency testing | Stress tests | Test library | 3–4 wk | Medium | Defer (O33) |
| 72 | QuantConnect LEAN | `QuantConnect/Lean` @ `0ab297a8e6fe` | Apache-2.0 | Trading engine | Integration exists | — | — | — | Coordinate with external-engine initiative |
| 73 | NautilusTrader | `nautechsystems/nautilus_trader` @ `3cee2aff7142` | LGPL-3.0 | Trading engine | External-engine initiative | Process boundary | — | — | Coordinate with external-engine initiative |
| 74 | backtesting.py | `kernc/backtesting.py` @ `ca2e2611621e` | AGPL-3.0 | Backtester | — | — | — | — | Reject (AGPL) |
| 75 | vectorbt | `polakowo/vectorbt` @ `16eae937db92` | Apache-2.0 + Commons Clause | Vectorised backtests | — | — | — | — | Reject (Commons Clause) |
| 76 | gs-quant | `goldmansachs/gs-quant` @ `311557e150c8` | Apache-2.0 | GS APIs toolkit | Requires GS entitlement | — | — | — | Reject (service-bound) |
| 77 | Nager.Date | `nager/Nager.Date` @ `39f683017c3e` | MIT | Public holidays | Not exchange calendars | — | — | — | Reject (wrong domain) |
| 78 | pythonnet | `pythonnet/pythonnet` @ `89170a4aedc9` | MIT | In-process CPython | Would couple runtime to Python | Prefer process isolation | — | High | Reject for in-process; use workers |

## 7. Prioritised implementation opportunities

Scores are 1–5 judgements (subjective; not measurements) weighted 20/20/15/10/10/10/5/5/5 as in the brief and scaled to 100. "This PR" rows were scored before implementation.

| Rank | Id | Opportunity | Upstream | Simpler alternative | Reuse | Value | Correct. | Strat. | Arch. | Maint. | Lic. | Ready | Perf. | Score /100 |
|---:|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 1 | O01 | QLNet differential verification of bond price/yield/duration/convexity (this PR) | QLNet | Hand-derived golden fixtures only | 5 | 4 | 5 | 3 | 5 | 5 | 5 | 5 | 3 | 90 |
| 2 | O03 | QLNet XIRR and Black-Scholes differential + IV solver fix (this PR) | QLNet | Extend existing example tests | 5 | 4 | 5 | 3 | 5 | 5 | 5 | 5 | 3 | 90 |
| 3 | O02 | QLNet day-count conformance for 8 ISDA conventions (this PR) | QLNet | Per-convention hand examples | 5 | 3 | 5 | 3 | 5 | 5 | 5 | 5 | 3 | 86 |
| 4 | O05 | QLNet curve bootstrap cross-check of Security Master curve valuation | QLNet | Hand-built two-point curve examples | 5 | 4 | 5 | 4 | 4 | 4 | 5 | 3 | 3 | 86 |
| 5 | O06 | QLNet vanilla IRS NPV cross-check of the cash-flow scenario IRS method (#4017) | QLNet | Hand fixtures | 5 | 4 | 5 | 4 | 4 | 4 | 5 | 3 | 3 | 86 |
| 6 | O04 | QLNet FixedRateBond end-to-end check of BondAnalyticsService accrued/clean/dirty | QLNet | Golden fixtures through service fakes | 5 | 4 | 5 | 3 | 4 | 4 | 5 | 4 | 3 | 85 |
| 7 | O14 | Independent feasibility certifier for any optimizer output (re-checks constraints in decimal) | original | Trust solver status | 2 | 4 | 5 | 4 | 5 | 5 | 5 | 4 | 4 | 80 |
| 8 | O32 | FsCheck property suites for ledger conservation and lot relief (expand existing use) | FsCheck | Example tests | 4 | 3 | 5 | 3 | 5 | 4 | 5 | 5 | 3 | 80 |
| 9 | O23 | QuickFIX/n session layer for a FIX drop-copy reader (read-only) | QuickFIX/n | Custom FIX parser | 5 | 4 | 4 | 5 | 3 | 3 | 4 | 2 | 3 | 79 |
| 10 | O07 | QLNet holiday calendars as a calendar-file conformance oracle (UnitedStates.NYSE/GovernmentBond) | QLNet | Manual holiday tables | 4 | 4 | 4 | 3 | 4 | 4 | 5 | 4 | 3 | 78 |
| 11 | O10 | OSQP/HiGHS long-only mean-variance and min-tracking-error optimizer behind a governed proposal contract | HiGHS/OSQP | Closed-form unconstrained MV | 4 | 5 | 3 | 5 | 3 | 3 | 4 | 2 | 4 | 77 |
| 12 | O18 | pandas_market_calendars/exchange_calendars generated holiday fixtures for calendar files | exchange_calendars | Manual curation | 4 | 4 | 4 | 3 | 4 | 4 | 4 | 4 | 3 | 77 |
| 13 | O30 | hledger/Beancount journal export + balance-assertion differential of ledger outputs | hledger/Beancount | Internal trial-balance checks | 4 | 4 | 5 | 4 | 4 | 3 | 2 | 3 | 3 | 77 |
| 14 | O38 | DuckDB analytical workbench over retained Parquet with read-only provenance | DuckDB.NET (already present) | Existing query service | 3 | 4 | 3 | 4 | 5 | 4 | 5 | 4 | 5 | 77 |
| 15 | O08 | QLNet floating-rate note (IborCoupon) check of bond-analytics-v3 | QLNet | Fixtures | 4 | 3 | 5 | 3 | 4 | 4 | 5 | 3 | 3 | 76 |
| 16 | O28 | Historical/parametric VaR and ES on portfolio returns with Math.NET statistics | Math.NET | Hand-rolled quantiles | 3 | 4 | 4 | 4 | 4 | 4 | 5 | 3 | 4 | 76 |
| 17 | O15 | ACTUS PAM/ANN/LAM schedule conformance via actus-service reference outputs | ACTUS | Hand schedules | 4 | 4 | 5 | 4 | 3 | 3 | 3 | 2 | 3 | 75 |
| 18 | O11 | HiGHS LP cash-flow matching / dedication for AssetLiabilityEngine | HiGHS | Greedy matching | 4 | 4 | 4 | 4 | 3 | 3 | 5 | 2 | 4 | 75 |
| 19 | O22 | FRED/ALFRED vintage (real-time period) support in existing Fred adapter | fredapi | Latest-vintage only | 3 | 4 | 4 | 3 | 5 | 4 | 4 | 4 | 3 | 75 |
| 20 | O35 | QuantStats/empyrical metric parity tests for backtest metrics (Sharpe, Sortino, drawdown) | QuantStats/empyrical | Hand fixtures | 4 | 3 | 4 | 3 | 4 | 4 | 5 | 4 | 3 | 74 |
| 21 | O12 | OR-Tools CP-SAT tax-lot selection with wash-sale and lot-count constraints | OR-Tools | Heuristic HIFO/LIFO | 4 | 4 | 4 | 4 | 3 | 3 | 4 | 2 | 3 | 73 |
| 22 | O44 | Stock.Indicators expanded use (already referenced) with parity checks vs TA-Lib | Skender/TA-Lib | Own indicators | 4 | 3 | 3 | 2 | 5 | 4 | 5 | 5 | 4 | 73 |
| 23 | O20 | EdgarTools XBRL fact parsing reference for EDGAR adapter (selective port) | EdgarTools | Existing parser | 4 | 4 | 3 | 4 | 3 | 3 | 5 | 3 | 3 | 72 |
| 24 | O31 | TigerBeetle-style deterministic simulation for ledger posting idempotency (approach only) | TigerBeetle | Example tests | 3 | 3 | 5 | 3 | 4 | 3 | 5 | 3 | 3 | 70 |
| 25 | O39 | Arrow IPC export of research datasets for external tools | Apache.Arrow (present) | CSV export | 3 | 3 | 3 | 3 | 5 | 4 | 5 | 4 | 4 | 70 |
| 26 | O27 | ORE as optional worker for XVA/PFE on swap books | ORE | None (gap) | 5 | 3 | 4 | 5 | 2 | 2 | 4 | 1 | 2 | 69 |
| 27 | O33 | Microsoft Coyote systematic concurrency testing of WAL/ledger writers | Coyote | Stress tests | 4 | 3 | 4 | 3 | 3 | 3 | 5 | 2 | 3 | 68 |
| 28 | O36 | Portfolio Performance TTWROR/IRR method parity tests | Portfolio Performance | Hand fixtures | 3 | 3 | 4 | 3 | 4 | 4 | 3 | 3 | 3 | 67 |
| 29 | O16 | ACTUS taxonomy mapping of Security Master asset classes (documentation + validation) | ACTUS dictionary | Keep internal taxonomy | 3 | 3 | 3 | 4 | 4 | 4 | 3 | 4 | 3 | 67 |
| 30 | O17 | Fineract loan-schedule reference outputs for DirectLending amortization | Fineract | Hand fixtures | 3 | 4 | 4 | 3 | 3 | 3 | 4 | 2 | 3 | 67 |
| 31 | O24 | CryptoExchange.Net/ExchangeSharp shared REST/WS plumbing for crypto venues | CryptoExchange.Net | Per-venue clients | 4 | 3 | 3 | 3 | 3 | 3 | 5 | 3 | 3 | 66 |
| 32 | O37 | Alphalens factor tear-sheet metrics (IC, quantile returns) for Strategy research | Alphalens | Custom metrics | 4 | 3 | 3 | 4 | 2 | 3 | 5 | 2 | 3 | 65 |
| 33 | O42 | HftBacktest queue-position model reference for fill model (port of model equations) | HftBacktest | Existing fill models | 3 | 3 | 3 | 4 | 3 | 3 | 5 | 2 | 3 | 63 |
| 34 | O19 | OpenFIGI mapping hardening using upstream API example schema | OpenFIGI | Existing adapter | 2 | 3 | 3 | 2 | 5 | 4 | 4 | 4 | 3 | 62 |
| 35 | O09 | Math.NET Numerics Brent/Newton root finders replacing bespoke bisection where model versions allow | Math.NET | Keep bisection (already verified) | 3 | 2 | 3 | 2 | 4 | 4 | 5 | 3 | 4 | 61 |
| 36 | O13 | Riskfolio-Lib/skfolio risk-budget allocation via optional Python worker | Riskfolio/skfolio | Inverse-vol weights | 4 | 3 | 3 | 4 | 2 | 2 | 4 | 2 | 2 | 61 |
| 37 | O21 | SDMX (ECB/IMF/OECD) generic client pattern for economic series | sdmx | One adapter per agency | 3 | 3 | 3 | 3 | 3 | 3 | 4 | 3 | 3 | 61 |
| 38 | O43 | LibOFX/ofxtools-style OFX statement import (format spec reuse, own parser) | OFX spec | CSV import | 3 | 3 | 3 | 3 | 4 | 3 | 2 | 3 | 3 | 61 |
| 39 | O25 | CCXT unified exchange metadata (precision, limits) as reference data via worker | CCXT | Manual venue tables | 4 | 3 | 3 | 3 | 2 | 2 | 5 | 2 | 2 | 60 |
| 40 | O26 | ib_async-informed IB reconnection/pacing review of IB adapter | ib_async | Existing adapter | 2 | 3 | 3 | 2 | 4 | 4 | 5 | 3 | 3 | 60 |
| 41 | O40 | Optuna-style TPE parameter search via worker for Strategy Designer | Optuna | Grid search | 4 | 3 | 2 | 4 | 2 | 2 | 5 | 2 | 3 | 60 |
| 42 | O29 | Strata-style scenario framework reference for Risk scenarios | Strata | Linear stress model | 2 | 3 | 3 | 4 | 3 | 3 | 4 | 2 | 3 | 58 |
| 43 | O41 | MLflow-compatible run metadata export for research reproducibility | MLflow | Internal run records | 3 | 2 | 2 | 3 | 3 | 3 | 5 | 3 | 3 | 55 |
| 44 | O34 | Formance Numscript-inspired posting templates (architecture reference) | Formance | Current posting rules | 2 | 2 | 3 | 2 | 3 | 3 | 5 | 3 | 3 | 52 |

## 8. Strategic integration programs (consolidated)

The twelve candidate programs collapse into six once current source is considered:

1. **Independent financial verification** (Programs 1, 6-verification, 7, 8, 11) — QLNet now;
   then QuantStats/empyrical metric parity, Ledger-CLI journal differential, exchange-calendar
   oracles. One pattern: test-only reference engine, pinned version, explicit convention map,
   seeded fixtures, mutation test per family. *Financial authority:* none — results are evidence.
2. **Optimisation foundation** (Program 3) — HiGHS behind an `IOptimizationProposal` contract whose
   result carries objective, constraints, tolerances, solver identity and a decimal re-check of every
   constraint (O14). Infeasible → explicit refusal. *Prerequisite:* a governed proposal surface in
   Portfolio so outputs are proposals, never orders.
3. **Contract lifecycle conformance** (Programs 2, 8) — ACTUS reference outputs and Fineract schedule
   fixtures against the existing contractual cash-flow engine. *Prerequisite:* ACTUS reference
   implementation licence confirmation.
4. **Data acquisition depth** (Program 4) — ALFRED vintages, XBRL normalisation; reuse patterns, not
   runtimes. Data licences are separate from software licences.
5. **Institutional connectivity** (Program 5) — QuickFIX/n read-only drop-copy reader through the
   existing execution contracts; no order entry until governance approves.
6. **Risk depth** (Program 6, 12) — VaR/ES on Math.NET, ORE worker for XVA later; HftBacktest model
   equations for fill research, coordinated with the external-engine initiative.

Programs 9 (analytics infra) and 10 (ML) are already partly adopted (DuckDB/Arrow) or blocked on
point-in-time feature discipline; no new acquisition is recommended for them now.

## 9. Selected implementation batch and architecture decisions

**Selected:** Candidate E/A hybrid — *QLNet as an independent verification engine for Meridian's
existing financial kernels.*

Why this batch over the alternatives:

- It uses actual mature upstream code (QLNet's `CashFlows`, day counters, `BlackCalculator`,
  `CumulativeNormalDistribution`) rather than a re-implementation, and needed no source copying.
- Meridian already owns correct, versioned decimal kernels; what it lacked was independent evidence.
  Replacing them would have violated authority boundaries and model-version pinning
  (`DiscountMath` remarks forbid arithmetic changes without a new model version).
- It is licence-simple (BSD-3, test-only, not redistributed) and dependency-free on `net10.0`.
- It found a real, financially consequential defect on the first run.
- It establishes the reusable pattern for Program 1.

**Engineering avoided (estimate):** writing an independent fixed-income/day-count/BSM oracle of
comparable breadth — dated-leg NPV/yield/duration/convexity for four compounding families, nine
day counters including ICMA reference periods and Brazil Business/252, an exact normal CDF and
Black-76 closed forms — is estimated at 4–8 solo-developer weeks plus its own verification problem
(who checks the checker). Measured effort in this batch: one session.

**Decisions**

| Decision | Rationale |
| --- | --- |
| Test-only `PackageReference`; never from `src/` | Keeps Meridian's decimal kernels authoritative; no runtime double-precision dependency, no redistribution obligation |
| `QLNetReference` adapter refuses non-equivalent conventions | A pass must never come from comparing two different definitions |
| Inputs built identically for both engines (Act/365F days from settlement) | Isolates kernel differences from schedule-generation differences |
| Tolerances derived from Meridian's documented contract (12-dp rounding, 1e-8 yield verification, 7.5e-8 CDF budget) | Tolerances are justified, not tuned to pass |
| Seeded `System.Random` with the seed in every failure line | Reproducible without adding FsCheck to `Meridian.Contracts.UnitTests` |
| Fix the IV solver in place rather than wrap it | The signature and range are unchanged; the defect was in the algorithm |

## 10. Financial integrity implications

- **No authoritative record changes.** QLNet outputs are never persisted, posted or displayed.
- **Behaviour change (Level 2):** `BlackScholesCalculator.ImpliedVolatility` now returns a solved
  volatility for OTM calls that previously returned `null` (callers fell back to `fallbackIv ?? 0.20`)
  and returns `null` where it previously reported the 0.001 floor. Backtests using
  `CoveredCallOverwriteStrategy` or `MarkToCloseWithIv` can produce different marks and premiums for
  those calls. Prices at or above the underlying now return `null` explicitly (no-arbitrage bound).
- Precision: comparisons are double-vs-double after Meridian's decimal rounding; no claim of
  exactness is made beyond the stated tolerances.

## 11. Regression coverage added

| Suite | Tests | What it proves |
| --- | ---: | --- |
| `QLNetBondPricingDifferentialTests` | 15 | Price/duration/convexity/DV01 agreement on 400 seeded bonds per convention (2 conventions); yield solve agreement + round trip; single-flow Simple; refusal of non-equivalent Simple; DV01 vs QLNet BPV semantics; edge yields (−2%…25%, zero); large-notional linearity; two seeded-fault detections |
| `QLNetDayCountDifferentialTests` | 11 | 7 conventions × ~3,200 pairs; 30E/360 ISDA incl. maturity carve-out; Act/Act ICMA in regular periods (f=1,2,4,12); Business/252 on a shared Brazil calendar; seeded convention-substitution detection |
| `QLNetXirrDifferentialTests` | 6 | 300 seeded histories; −35%…+300% returns |
| `QLNetBlackScholesDifferentialTests` | 8 | CDF error budget measured; price/delta/vega on 2,000 seeded inputs; IV recovery on QLNet prices; three regression cases for the fixed defect; no-arbitrage refusal |

Scenario families from the brief covered: 1 (fixed-income correctness — price, yield, duration,
convexity; accrued/clean via service is next batch), 8 (precision — zero/negative rates, large
notionals, tiny coupons, month-end/leap dates), 9 (version drift — the engine identity string and
this record pin the version; a QLNet upgrade must re-run the suites), plus mutation evidence that
the harness detects seeded faults. Families 2–7 and 10 are not covered by this batch.

## 12. Validation results

| Check | Result |
| --- | --- |
| `dotnet test tests/Meridian.Contracts.UnitTests` (full project) | **Passed** 642/642 |
| `dotnet test tests/Meridian.Backtesting.Tests` (full project, includes touched `Meridian.Backtesting.Sdk`) | **Passed** 1094/1094 |
| New differential suites alone | Contracts 26 tests in ~0.8 s; Backtesting 14 tests in ~0.1 s (local container, measured) |
| IV defect reproduction before fix | Failed with at least 10 seeded OTM cases (recorded above); passes after fix |
| Other test projects (`Meridian.Tests`, Storage, Ui, Wpf, …) | **Not run locally.** `recommend-validation` selects them because `Directory.Packages.props` changed; the only change there is an added `PackageVersion` not referenced by those projects. GitHub `Meridian CI / quality-gate` is authoritative. |
| WPF build/tests | Not run (Linux container) |
| PostgreSQL / integration | Not applicable (no schema or storage change) |
| Dependency vulnerability scan | Not run separately; QLNet has no transitive dependencies on `net10.0` |
| Performance benchmarks | Not run; no runtime path changed except the IV solver (≤100 iterations as before) |

## 13. Known limitations

- Bond comparisons use synthetic bullet bonds with flows rolled back from maturity; schedule
  generation, business-day adjustment, accrued interest and clean/dirty conversion inside
  `BondAnalyticsService` are not yet cross-checked (O04).
- Calendars were not compared (Meridian's governed calendar files are the authority; QLNet rules
  would be an oracle only — O07).
- Simple-yield comparison is limited to single-flow instruments by definition.
- Desk-review register rows were not source-inspected in this run.

## 14. Rejected alternatives

| Alternative | Why rejected |
| --- | --- |
| Replace `BondPricingMath`/`DayCountConventions` with QLNet at runtime | Breaks decimal authority and retained model-version hashes; double precision; global `Settings` state |
| HiGHS/OR-Tools optimizer as the first batch | No governed proposal surface exists yet; would ship backend capability users cannot evaluate safely |
| OpenBB provider extensions | Meridian already covers the main public sources; runtime Python dependency; org transition |
| hledger/Beancount verifier first | GPL licence review needed for any wrapper; Meridian lacks a journal export format today |
| FsCheck in `Meridian.Contracts.UnitTests` | Seeded `Random` gives the same reproducibility without a new reference in that project |

## 15. Independent review requirements

- Review `QLNetReference` convention mappings (compounding, Thirty360 variants, NoLeap, German
  termination date) by someone other than the author.
- Review the implied-volatility change and its effect on covered-call backtest results before
  merging; re-run any retained backtest whose results are used as evidence.
- Confirm the StockSharp licence correction.

## 16. Recommended subsequent batches

1. **O04 + O05 + O06** — QLNet `FixedRateBond`, `PiecewiseYieldCurve` and `VanillaSwap` cross-checks
   through `BondAnalyticsService`, curve valuation and the cash-flow-scenario IRS method.
2. **O35 + O32** — metric parity fixtures (QuantStats/empyrical definitions) and FsCheck ledger
   conservation properties.
3. **O10 + O14** — HiGHS-backed optimisation proposal with decimal feasibility certification, once a
   Portfolio proposal surface exists.
4. **O22 + O20** — ALFRED vintages and XBRL normalisation in existing adapters.
5. **O23** — QuickFIX/n read-only drop-copy reader.
