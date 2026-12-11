# Open-Source Financial Technology Assessment — FIX Drop-Copy Batch (2026-12-08)

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-08

A dated acquisition assessment and the record of one implemented batch: **read-only FIX 4.4
drop-copy connectivity built on QuickFIX/n**. Roadmap registries (`docs/roadmap/data/*.yml`)
remain authoritative for sequencing; this page is evidence and recommendation, not a commitment.

This is the third run of the same acquisition brief. Earlier runs are open as draft PRs and their
assessments live on those branches:

| PR | Batch | Assessment on that branch |
| --- | --- | --- |
| #4060 | QLNet 1.13.2 test-only verification of bond, day-count, XIRR and Black-Scholes kernels; implied-volatility fix | `docs/engineering/open-source-financial-technology-assessment-2026-12-07.md` (78-row register, 44 opportunities) |
| #4078, #4082 | QLNet runtime independent check on bond analytics (stacked on #4060) | `…-2026-12-08.md`, `…-2026-12-08-schedule-check.md` |
| #4063 | HiGHS (Highs.Native 1.16.0) governed optimization with an independent solution verifier | `docs/engineering/open-source-fintech-acquisition-assessment-2026-12-07.md` |
| #4062, #4075 | External engines: LEAN fee/fill-rule ports, isolated NautilusTrader worker, cross-engine reconciliation | `docs/integrations/external-engine-interop.md` |

None of those has merged, so this page carries the register forward (§6) with statuses updated,
and picks the highest-ranked opportunity none of them touches.

## 1. Executive summary

- **Implemented:** `src/Meridian.Connectivity.Fix`, a read-only FIX 4.4 drop-copy initiator on
  **QuickFIX/n 1.14.1** (`QuickFIXn.Core`, `QuickFIXn.FIX44`; QuickFIX Software License 1.0,
  BSD-style). QuickFIX/n supplies the session layer unmodified: logon, heartbeats, sequence numbers,
  gap detection and `ResendRequest`, `PossDupFlag`, data-dictionary validation and parsing. Meridian
  owns admission, idempotency, busts/corrections, a durable journal and the projection into the
  existing `IBrokerageAccountCatalog`/`IBrokerageActivitySync` seam. Reconciliation and activity
  import can use FIX executions with no new consumer code.
- **Read-only by construction:** `IApplication.ToApp` throws `QuickFix.DoNotSend` for every outbound
  application message. A loopback test sends a `NewOrderSingle` through the session and proves the
  counterparty received nothing.
- **Restart and gap safety (measured):** a loopback test stops Meridian, lets the broker send a fill
  and a bust while it is down, restarts it, and confirms that QuickFIX/n's resend plus Meridian's
  journal replay give exactly the expected effective fills, with no duplicates and nothing
  quarantined.
- **Financial correctness:** seeded streams (5 seeds × 300 executions with 10% busts, 10%
  corrections and 15% redeliveries) match an independently computed oracle exactly. A mutation test
  shows the oracle catches a double report sent under a new ExecID. Money is never inferred:
  another account, another currency, a non-absolute commission basis, an ambiguous side and FIX 4.2
  fill codes are all quarantined or reported as unknown.
- **Engineering avoided (estimate):** a FIX session layer with sequence persistence, resend/gap-fill,
  heartbeat/test-request handling and FIX 4.4 dictionary validation would take roughly 3–6
  solo-developer months to write and harden. In this batch it was a dependency and one session.
- **Tests:** 44 in a new `tests/Meridian.Connectivity.Fix.Tests`, added to the CI roster as
  `connectivity-fix`. All pass locally, stable over 4 runs, about 10 s per run.

## 2. Repository baseline

| Item | Value |
| --- | --- |
| Baseline | `origin/main` @ `5912aa023f9c40870b9ad62d8dc8fd68e2bb9385` (2026-12-08) |
| Branch | `claude/confident-hypatia-wsjrzz` |
| SDK / target | .NET SDK 10.0.100, `net10.0` |
| Validation host | Linux x64 container (WPF not buildable here) |
| Package management | Central (`Directory.Packages.props`), single nuget.org source |
| Overlap check | No open PR touches `src/Meridian.Connectivity.Fix` (new). #4063 also adds a new `src/` project and edits `Meridian.sln`, `Directory.Packages.props` and `docs/DEPENDENCIES.md` at different lines. #4062/#4075 edit `build/scripts/ci/*` for other lanes. |

## 3. Existing Meridian capability inventory (connectivity, source-grounded)

| Area | Current implementation (evidence) | Assessment |
| --- | --- | --- |
| Brokerage read seam | `Meridian.Execution.Sdk/IBrokerageAccountSync.cs`: `IBrokerageAccountCatalog`, `IBrokeragePortfolioSync`, `IBrokerageActivitySync` with exact half-open windows | Mature; reused unchanged |
| Broker adapters | Alpaca (REST + trade-updates stream), Interactive Brokers (vendor-SDK build only), Robinhood (read-only bridge), StockSharp (optional type, no sync) | No institutional protocol |
| FIX | None (`grep` for FIX session/engine types finds none) | **Gap → filled by this batch (read-only)** |
| Consumers of activity | `BrokeragePortfolioSyncService`, `ThreeWayReconciliationSourceReader`, `PositionReconciliationService`, `BrokerActivityImportService`, `AlpacaActivityStatementConnector` | Can consume the new provider via DI |
| Runtime surface catalog | `src/Meridian/HostedBrokerageGatewayRuntimeSurfaceCatalog.cs` (gateway-keyed) | Not extended; FIX is not an order gateway |

## 4. Method and evidence levels

- **Source/behaviour-inspected in this run:** QuickFIX/n 1.14.1. The packages were downloaded,
  the nuspec, `LICENSE` and SHA-512 were checked, the public API was reflected from the shipped
  assemblies, and behaviour was measured end to end over loopback TCP against a QuickFIX/n acceptor.
- **Carried forward ("desk review"):** the other register rows come from the 2026-12-07 register in
  PR #4060. That register checked each licence and HEAD on 2026-12-07; this run did not re-check
  them. **Re-verify the licence file at the exact version before incorporating anything.**
- Effort-avoided figures are estimates (solo-developer time for an equivalent, independently
  tested implementation), not measurements.

## 5. Findings by investigative pass (delta from 2026-12-07)

| Pass | Finding this run | Disposition |
| --- | --- | --- |
| A, B, M, O | Covered by #4060/#4078/#4082 (QLNet). Not repeated. | See those PRs |
| C | Covered by #4063 (HiGHS). Not repeated. | See #4063 |
| E Connectivity | QuickFIX/n 1.14.1 targets net8.0/net10.0, has one transitive dependency (`Microsoft.Extensions.Logging.Abstractions` ≥ 8.0.3), and logs through MEL directly. The FIX dictionaries ship as package content (`DataDictionary/FIX44.xml`), not embedded resources, so they must be copied to output. `IApplication.ToApp` + `DoNotSend` gives an enforceable read-only seam. In 1.14 the message packages were renamed from `QuickFIXn.FIX4.4` (last 1.13.0) to `QuickFIXn.FIX44`. | **Implemented** (O23) |
| E Connectivity | StockSharp remains proprietary (2026-12-07 finding). CCXT/CryptoExchange.Net stay deferred: no crypto lane on the roadmap. | Unchanged |
| G/P Reliability | The drop-copy book is a natural target for the seeded-oracle pattern: the expected state is a pure function of the scenario definition. | Implemented for the book (Scenario 10) |
| L Execution research | FIX execution reports give venue (`LastMkt` 30) and exact fill timestamps, a prerequisite for real TCA once drop copy is live. | Proposed (O50) |
| Q Interoperability | The journal keeps every received message verbatim (FIX tag=value). It is a lossless, standard interchange record that can be re-parsed by any FIX tool. | Implemented |
| R UX | The status endpoint exposes session state, engine provenance, counts and quarantine reasons. A browser/WPF panel is the next step. | Partially implemented (O47) |
| S Licensing | QuickFIX Software License 1.0 has an end-user acknowledgment clause (Apache-1.1 style). It is met by `THIRD-PARTY-NOTICES.md` and `docs/DEPENDENCIES.md`, and needs review before any binary release bundle. | Recorded |

## 6. Open-source capability acquisition register (carried forward, statuses updated)

78 candidate components across 70 upstream repositories. The upstream HEADs and licences are from
the 2026-12-07 check (PR #4060). Only row 31 was re-inspected in this run, at the exact version
adopted. Fields not shown per row (financial-correctness implications, security, validation,
prerequisites) are uniform within each program; see §8 of the #4060 assessment.

| # | Component | Upstream @ HEAD inspected 2026-12-07 | Licence (LICENSE at HEAD) | Capability | Meridian state / gap | Mechanism | Effort avoided (estimate) | Maintenance | Recommendation |
|---:|---|---|---|---|---|---|---|---|---|
| 1 | QLNet — CashFlows npv/yield/duration/convexity | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Bond cash-flow analytics on dated legs | Meridian kernel exists (bond-pricing-math-v1); no independent oracle | Test-only NuGet 1.13.2 | 2–4 wk oracle build | Low (pinned, test-only) | Independent verification engine — open PR #4060 |
| 2 | QLNet — DayCounters (Act/360, Act/365F, NoLeap, Act/365.25, 30/360 BondBasis, 30E/360, German, Act/Act ISDA/ISMA, Business252) | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | ISDA day-count fractions | Canonical DayCountConventions engine exists | Test-only NuGet | 1–2 wk | Low | Independent verification engine — open PR #4060 |
| 3 | QLNet — BlackCalculator / CumulativeNormalDistribution | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Black-76/BSM closed forms, exact normal CDF | Backtest BSM uses A&S CDF; IV solver defect found | Test-only NuGet | 1 wk | Low | Independent verification engine — open PR #4060 |
| 4 | QLNet — CashFlows.yield as XIRR oracle | `amaggiulli/QLNet` @ `601ad103b7e8` | BSD-3-Clause | Irregular-flow IRR with Act/365F | Backtest XirrCalculator | Test-only NuGet | <1 wk | Low | Independent verification engine — open PR #4060 |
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
| 31 | QuickFIX/n — Session, SocketInitiator, FileStore, DataDictionary (FIX44.xml), typed FIX44 messages, `DoNotSend` | `connamara/quickfixn` tag `v1.14.1` @ `44c111acdb25` (package nuspec) | QuickFIX Software License 1.0 (BSD-style, acknowledgment clause) — `LICENSE` in the 1.14.1 package | FIX 4.0–5.0SP2 session engine: logon, heartbeat, sequence numbers, gap fill/resend, validation | No FIX connectivity before this PR | NuGet `QuickFIXn.Core` + `QuickFIXn.FIX44` 1.14.1, unmodified | 3–6 mo (session layer + recovery + dictionary) | Medium (pinned; session semantics reviewed on upgrade) | Integrate as library — **implemented (read-only drop copy, this PR)** |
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

Scores are 1–5 judgements (subjective, not measurements), weighted 20/20/15/10/10/10/5/5/5 as in the
brief and scaled to 100. Rows O01–O44 are carried from 2026-12-07 with a status column added; O45–O52
are new in this run.

| Rank | Id | Opportunity | Upstream | Simpler alternative | Reuse | Value | Correct. | Strat. | Arch. | Maint. | Lic. | Ready | Perf. | Score /100 | Status |
|---:|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 1 | O01 | QLNet differential verification of bond price/yield/duration/convexity (this PR) | QLNet | Hand-derived golden fixtures only | 5 | 4 | 5 | 3 | 5 | 5 | 5 | 5 | 3 | 90 | Open PR #4060 |
| 2 | O03 | QLNet XIRR and Black-Scholes differential + IV solver fix (this PR) | QLNet | Extend existing example tests | 5 | 4 | 5 | 3 | 5 | 5 | 5 | 5 | 3 | 90 | Open PR #4060 |
| 3 | O02 | QLNet day-count conformance for 8 ISDA conventions (this PR) | QLNet | Per-convention hand examples | 5 | 3 | 5 | 3 | 5 | 5 | 5 | 5 | 3 | 86 | Open PR #4060 |
| 4 | O05 | QLNet curve bootstrap cross-check of Security Master curve valuation | QLNet | Hand-built two-point curve examples | 5 | 4 | 5 | 4 | 4 | 4 | 5 | 3 | 3 | 86 | Proposed |
| 5 | O06 | QLNet vanilla IRS NPV cross-check of the cash-flow scenario IRS method (#4017) | QLNet | Hand fixtures | 5 | 4 | 5 | 4 | 4 | 4 | 5 | 3 | 3 | 86 | Proposed |
| 6 | O04 | QLNet FixedRateBond end-to-end check of BondAnalyticsService accrued/clean/dirty | QLNet | Golden fixtures through service fakes | 5 | 4 | 5 | 3 | 4 | 4 | 5 | 4 | 3 | 85 | Open PRs #4078, #4082 |
| 7 | O14 | Independent feasibility certifier for any optimizer output (re-checks constraints in decimal) | original | Trust solver status | 2 | 4 | 5 | 4 | 5 | 5 | 5 | 4 | 4 | 80 | Open PR #4063 (verifier) |
| 8 | O32 | FsCheck property suites for ledger conservation and lot relief (expand existing use) | FsCheck | Example tests | 4 | 3 | 5 | 3 | 5 | 4 | 5 | 5 | 3 | 80 | Proposed |
| 9 | O23 | QuickFIX/n session layer for a FIX drop-copy reader (read-only) | QuickFIX/n | Custom FIX parser | 5 | 4 | 4 | 5 | 3 | 3 | 4 | 2 | 3 | 79 | **Implemented in this PR** |
| 10 | O07 | QLNet holiday calendars as a calendar-file conformance oracle (UnitedStates.NYSE/GovernmentBond) | QLNet | Manual holiday tables | 4 | 4 | 4 | 3 | 4 | 4 | 5 | 4 | 3 | 78 | Proposed |
| 11 | O10 | OSQP/HiGHS long-only mean-variance and min-tracking-error optimizer behind a governed proposal contract | HiGHS/OSQP | Closed-form unconstrained MV | 4 | 5 | 3 | 5 | 3 | 3 | 4 | 2 | 4 | 77 | Open PR #4063 (HiGHS) |
| 12 | O18 | pandas_market_calendars/exchange_calendars generated holiday fixtures for calendar files | exchange_calendars | Manual curation | 4 | 4 | 4 | 3 | 4 | 4 | 4 | 4 | 3 | 77 | Proposed |
| 13 | O30 | hledger/Beancount journal export + balance-assertion differential of ledger outputs | hledger/Beancount | Internal trial-balance checks | 4 | 4 | 5 | 4 | 4 | 3 | 2 | 3 | 3 | 77 | Proposed |
| 14 | O38 | DuckDB analytical workbench over retained Parquet with read-only provenance | DuckDB.NET (already present) | Existing query service | 3 | 4 | 3 | 4 | 5 | 4 | 5 | 4 | 5 | 77 | Proposed |
| 15 | O08 | QLNet floating-rate note (IborCoupon) check of bond-analytics-v3 | QLNet | Fixtures | 4 | 3 | 5 | 3 | 4 | 4 | 5 | 3 | 3 | 76 | Proposed |
| 16 | O28 | Historical/parametric VaR and ES on portfolio returns with Math.NET statistics | Math.NET | Hand-rolled quantiles | 3 | 4 | 4 | 4 | 4 | 4 | 5 | 3 | 4 | 76 | Proposed |
| 17 | O15 | ACTUS PAM/ANN/LAM schedule conformance via actus-service reference outputs | ACTUS | Hand schedules | 4 | 4 | 5 | 4 | 3 | 3 | 3 | 2 | 3 | 75 | Proposed |
| 18 | O11 | HiGHS LP cash-flow matching / dedication for AssetLiabilityEngine | HiGHS | Greedy matching | 4 | 4 | 4 | 4 | 3 | 3 | 5 | 2 | 4 | 75 | Open PR #4063 (HiGHS) |
| 19 | O22 | FRED/ALFRED vintage (real-time period) support in existing Fred adapter | fredapi | Latest-vintage only | 3 | 4 | 4 | 3 | 5 | 4 | 4 | 4 | 3 | 75 | Proposed |
| 20 | O35 | QuantStats/empyrical metric parity tests for backtest metrics (Sharpe, Sortino, drawdown) | QuantStats/empyrical | Hand fixtures | 4 | 3 | 4 | 3 | 4 | 4 | 5 | 4 | 3 | 74 | Proposed |
| 21 | O12 | OR-Tools CP-SAT tax-lot selection with wash-sale and lot-count constraints | OR-Tools | Heuristic HIFO/LIFO | 4 | 4 | 4 | 4 | 3 | 3 | 4 | 2 | 3 | 73 | Proposed |
| 22 | O44 | Stock.Indicators expanded use (already referenced) with parity checks vs TA-Lib | Skender/TA-Lib | Own indicators | 4 | 3 | 3 | 2 | 5 | 4 | 5 | 5 | 4 | 73 | Proposed |
| 23 | O20 | EdgarTools XBRL fact parsing reference for EDGAR adapter (selective port) | EdgarTools | Existing parser | 4 | 4 | 3 | 4 | 3 | 3 | 5 | 3 | 3 | 72 | Proposed |
| 24 | O31 | TigerBeetle-style deterministic simulation for ledger posting idempotency (approach only) | TigerBeetle | Example tests | 3 | 3 | 5 | 3 | 4 | 3 | 5 | 3 | 3 | 70 | Proposed |
| 25 | O39 | Arrow IPC export of research datasets for external tools | Apache.Arrow (present) | CSV export | 3 | 3 | 3 | 3 | 5 | 4 | 5 | 4 | 4 | 70 | Proposed |
| 26 | O27 | ORE as optional worker for XVA/PFE on swap books | ORE | None (gap) | 5 | 3 | 4 | 5 | 2 | 2 | 4 | 1 | 2 | 69 | Proposed |
| 27 | O33 | Microsoft Coyote systematic concurrency testing of WAL/ledger writers | Coyote | Stress tests | 4 | 3 | 4 | 3 | 3 | 3 | 5 | 2 | 3 | 68 | Proposed |
| 28 | O36 | Portfolio Performance TTWROR/IRR method parity tests | Portfolio Performance | Hand fixtures | 3 | 3 | 4 | 3 | 4 | 4 | 3 | 3 | 3 | 67 | Proposed |
| 29 | O16 | ACTUS taxonomy mapping of Security Master asset classes (documentation + validation) | ACTUS dictionary | Keep internal taxonomy | 3 | 3 | 3 | 4 | 4 | 4 | 3 | 4 | 3 | 67 | Proposed |
| 30 | O17 | Fineract loan-schedule reference outputs for DirectLending amortization | Fineract | Hand fixtures | 3 | 4 | 4 | 3 | 3 | 3 | 4 | 2 | 3 | 67 | Proposed |
| 31 | O24 | CryptoExchange.Net/ExchangeSharp shared REST/WS plumbing for crypto venues | CryptoExchange.Net | Per-venue clients | 4 | 3 | 3 | 3 | 3 | 3 | 5 | 3 | 3 | 66 | Proposed |
| 32 | O37 | Alphalens factor tear-sheet metrics (IC, quantile returns) for Strategy research | Alphalens | Custom metrics | 4 | 3 | 3 | 4 | 2 | 3 | 5 | 2 | 3 | 65 | Proposed |
| 33 | O42 | HftBacktest queue-position model reference for fill model (port of model equations) | HftBacktest | Existing fill models | 3 | 3 | 3 | 4 | 3 | 3 | 5 | 2 | 3 | 63 | Proposed |
| 34 | O19 | OpenFIGI mapping hardening using upstream API example schema | OpenFIGI | Existing adapter | 2 | 3 | 3 | 2 | 5 | 4 | 4 | 4 | 3 | 62 | Proposed |
| 35 | O09 | Math.NET Numerics Brent/Newton root finders replacing bespoke bisection where model versions allow | Math.NET | Keep bisection (already verified) | 3 | 2 | 3 | 2 | 4 | 4 | 5 | 3 | 4 | 61 | Proposed |
| 36 | O13 | Riskfolio-Lib/skfolio risk-budget allocation via optional Python worker | Riskfolio/skfolio | Inverse-vol weights | 4 | 3 | 3 | 4 | 2 | 2 | 4 | 2 | 2 | 61 | Proposed |
| 37 | O21 | SDMX (ECB/IMF/OECD) generic client pattern for economic series | sdmx | One adapter per agency | 3 | 3 | 3 | 3 | 3 | 3 | 4 | 3 | 3 | 61 | Proposed |
| 38 | O43 | LibOFX/ofxtools-style OFX statement import (format spec reuse, own parser) | OFX spec | CSV import | 3 | 3 | 3 | 3 | 4 | 3 | 2 | 3 | 3 | 61 | Proposed |
| 39 | O25 | CCXT unified exchange metadata (precision, limits) as reference data via worker | CCXT | Manual venue tables | 4 | 3 | 3 | 3 | 2 | 2 | 5 | 2 | 2 | 60 | Proposed |
| 40 | O26 | ib_async-informed IB reconnection/pacing review of IB adapter | ib_async | Existing adapter | 2 | 3 | 3 | 2 | 4 | 4 | 5 | 3 | 3 | 60 | Proposed |
| 41 | O40 | Optuna-style TPE parameter search via worker for Strategy Designer | Optuna | Grid search | 4 | 3 | 2 | 4 | 2 | 2 | 5 | 2 | 3 | 60 | Proposed |
| 42 | O29 | Strata-style scenario framework reference for Risk scenarios | Strata | Linear stress model | 2 | 3 | 3 | 4 | 3 | 3 | 4 | 2 | 3 | 58 | Proposed |
| 43 | O41 | MLflow-compatible run metadata export for research reproducibility | MLflow | Internal run records | 3 | 2 | 2 | 3 | 3 | 3 | 5 | 3 | 3 | 55 | Proposed |
| 44 | O34 | Formance Numscript-inspired posting templates (architecture reference) | Formance | Current posting rules | 2 | 2 | 3 | 2 | 3 | 3 | 5 | 3 | 3 | 52 | Proposed |

New opportunities from this run (scored the same way):

| Id | Opportunity | Upstream | Simpler alternative | Score /100 | Status |
|---|---|---|---|---:|---|
| O45 | Drop copy as the broker fill source in three-way reconciliation (map account link → FIX provider; fills already flow through `IBrokerageActivitySync`) | QuickFIX/n (this PR) | Broker REST fill history only | 82 | Proposed (next batch) |
| O46 | TLS for the FIX session (QuickFIX/n `SSLEnable`, certificate validation, pinned CA) | QuickFIX/n | stunnel/VPN outside Meridian | 78 | Proposed (blocks production use) |
| O47 | Browser/WPF "FIX drop copy" panel over the status endpoint: state, counts, quarantine reasons | — | Raw JSON endpoint | 74 | Proposed |
| O48 | QuickFIX/n acceptor as a deterministic broker simulator for rehearsal/paper tests (the loopback `TestBroker` generalised) | QuickFIX/n | Mock gateways | 73 | Proposed |
| O49 | TradeCaptureReport (35=AE) drop copies, used by many prime brokers instead of 35=8 | QuickFIX/n FIX44 | Ask counterparties for 35=8 | 71 | Proposed |
| O50 | Transaction-cost analysis from drop-copy `LastMkt`/`TransactTime` against retained quotes | — (Meridian data) | Daily-bar TCA | 66 | Proposed |
| O51 | OMS-vs-drop-copy fill reconciliation for live gateways (detects fills the gateway stream missed) | QuickFIX/n (this PR) | Gateway stream only | 77 | Proposed |
| O52 | Multiple concurrent drop-copy sessions (one per account/counterparty) | QuickFIX/n | One session per host | 62 | Proposed |

## 8. Strategic integration programs (consolidated)

The six programs from 2026-12-07 stand. Status after this run:

1. **Independent financial verification**: QLNet suites (#4060), runtime checks (#4078/#4082), and
   the seeded-oracle pattern here applied to the drop-copy book. Next: metric parity (O35) and
   FsCheck ledger properties (O32).
2. **Optimisation foundation**: HiGHS (#4063). Next: tax-lot MIP (O12), constrained rebalance.
3. **Contract lifecycle conformance**: not started (ACTUS licence confirmation pending).
4. **Data acquisition depth**: not started. ALFRED vintages (O22) are the cheapest next step.
5. **Institutional connectivity**: **started in this PR** (read-only FIX drop copy). Next: O45, O46,
   O51. Order entry over FIX stays out of scope until governance approves it.
6. **Risk depth**: not started (VaR/ES O28, ORE worker O27).

## 9. Selected implementation batch and architecture decisions

**Selected:** Candidate F, *institutional connectivity foundation*, as a **read-only** FIX drop copy
(O23, ranked 9th of 44). It is the highest-ranked opportunity that no open PR covers. O05/O06 (QLNet
curves/IRS) rank higher but would stack a fourth PR on the unmerged #4060 chain.

Why this batch:

- It reuses the largest single block of mature code available to Meridian at low risk: a complete,
  battle-tested FIX session layer.
- It plugs into an existing seam (`IBrokerageActivitySync`) that five consumers already use, so it is
  immediately usable for reconciliation and import, not inaccessible backend code.
- It is read-only. It cannot mutate external accounts, and the guarantee is enforced in code and
  tested on a real socket.
- The licence is permissive, the dependency is a single transitive MEL package, and the code is pure
  managed with no native runtimes.
- It can be validated fully offline with a QuickFIX/n acceptor on loopback.

| Decision | Rationale |
| --- | --- |
| New project `Meridian.Connectivity.Fix` referencing only `Meridian.Execution.Sdk` | Keeps the QuickFIX/n dependency out of `Meridian.Infrastructure` and away from ledger, storage and OMS |
| Implement `IBrokerageAccountCatalog` + `IBrokerageActivitySync`, **not** `IBrokeragePortfolioSync` or `IBrokerageGateway` | A drop copy carries no balances or positions and must never route orders |
| `ToApp` throws `DoNotSend` unconditionally | The read-only guarantee is enforced by the engine's own mechanism, not by convention |
| Own journal of raw inbound messages, fsync per message, replayed on start | QuickFIX/n's `FileStore` keeps *sent* messages and sequence numbers, not received ones. The journal is written before `FromApp` returns, and QuickFIX/n advances the inbound sequence only afterwards, so a crash produces a resend that the book absorbs by ExecID |
| Torn trailing journal line discarded, any other corruption fails closed (status Faulted) | A partial book must never be presented as broker evidence |
| `ResetOnLogon/Logout/Disconnect = N` by default | Reconnects must request a resend rather than silently skip a gap |
| Data-dictionary validation on, `ValidateUserDefinedFields=N`, `AllowUnknownMsgFields=Y` | Required structure is still enforced, while broker custom tags are tolerated |
| ExecID idempotency with an economic fingerprint | Redelivery is harmless; conflicting content under the same ExecID is quarantined, not overwritten |
| Status endpoint loopback-only, no secrets | Matches `/api/system/lifecycle` |
| No universal connectivity framework introduced | One implementation does not justify one (brief §12) |

## 10. Source-code reuse details

| What | How | Upstream |
| --- | --- | --- |
| FIX session (logon, heartbeat/test request, sequence numbers, gap detection, `ResendRequest`, `PossDupFlag`, session reject) | **Dependency, unmodified** | `QuickFixn.Core` 1.14.1: `Session`, `Transport.SocketInitiator`, `Store.FileStoreFactory` |
| FIX 4.4 parsing, typed messages, field constants | **Dependency, unmodified** | `QuickFixn.FIX44` 1.14.1: `FIX44.ExecutionReport`, `Fields.Tags`, `Fields.ExecType/Side/CommType` |
| FIX 4.4 data dictionary | **Data file, unmodified**, copied to output | `QuickFIXn.FIX44/DataDictionary/FIX44.xml` |
| Admission rules, book, journal, activity projection, DI, status | **Written for Meridian** | — |
| Loopback broker in tests | Written for Meridian on QuickFIX/n's `ThreadedSocketAcceptor` | — |

No upstream source was copied into the repository.

## 11. Financial integrity implications

- **No authoritative record changes.** The book is observed evidence. It never posts, never changes
  positions and never creates orders.
- **Missing versus zero:** an absent or non-absolute commission is `null`, never 0. Orders whose
  state, type or quantities cannot be mapped are omitted (and counted), not defaulted.
- **Currency:** fills in a currency other than the configured account currency are quarantined. No
  FX conversion is performed and nothing is aggregated across currencies.
- **Precision:** quantities and prices are parsed straight into `decimal` from the FIX string. A test
  confirms that 0.0001 shares at 123456.78901234 round-trip exactly.
- **Idempotency and conservation:** the seeded-oracle tests show that the effective fills equal the
  scenario's truth under redelivery, busts and corrections.
- **Known residual risk:** a counterparty that re-reports a fill under a *new* ExecID cannot be
  detected by the book. Detecting it is a reconciliation responsibility, and the mutation test shows
  the oracle comparison catches it.

## 12. Regression coverage added (`tests/Meridian.Connectivity.Fix.Tests`, 44 tests)

| Suite | Tests | What it proves |
| --- | ---: | --- |
| `FixExecutionReportAdmissionTests` | 19 | Exact decimals and provenance; sell-short mapping; rejection of other or missing account, other or missing currency, non-positive quantity or price, cross side, future timestamp, negative commission, FIX 4.2 exec types, missing TransactTime, correct/bust without ExecRefID; non-absolute and absent commission → unknown; order-status reports carry no economics; non-ER rejected |
| `FixDropCopyBookTests` | 14 | Duplicate vs conflicting duplicate; bust and correction semantics; bust of an unknown, already busted or other order's execution quarantined; half-open window; order state mapping; **seeded oracle over 5 seeds**; **mutation: double report under a new ExecID detected** |
| `FixDropCopyJournalTests` | 4 | Restart rebuilds an identical book, including quarantine; torn tail discarded and the next append is clean; mid-file corruption fails closed and stops intake; raw message retained verbatim |
| `FixDropCopyRegistrationTests` | 4 | Disabled registers nothing; invalid configuration registers status only and names every problem; valid configuration exposes activity sync but not portfolio sync; host start survives an unreachable counterparty; password never serialised; wrong account refused; cancellation honoured |
| `FixDropCopyLoopbackTests` | 3 | Real TCP session: delivery into the activity snapshot and quarantine of a wrong-currency fill; **outbound `NewOrderSingle` refused and never seen by the counterparty**; **gap recovery after restart without double counting** |

Brief scenario families covered: 4 (data admission: identity, currency, timestamps, duplicates,
missing fields), 6 (multi-currency refusal), 7 (unreachable counterparty, invalid configuration,
cancellation, corrupt journal), 8 (precision: tiny quantities, large prices), 9 (engine version
pinned in the status and asserted in a test), 10 (idempotency, restart consistency, seeded
invariants). Families 1–3 and 5 belong to the QLNet/HiGHS batches.

## 13. Validation results

| Check | Result |
| --- | --- |
| `dotnet test tests/Meridian.Connectivity.Fix.Tests -c Release` | **Passed** 44/44 (4 consecutive runs, about 10 s each) |
| `python -m pytest tests/scripts/test_run_dotnet_ci_tests.py` | **Passed** (roster self-test updated to 16 build roots) |
| `dotnet build src/Meridian -c Release` (host references the new project, maps the status endpoint, copies `FIX44.xml`) | **Passed** |
| `dotnet test tests/Meridian.Tests -c Release` (host test project) | 34,358 passed, 1,063 skipped, **7 failed**. 6 need Docker (PostgreSQL testcontainers, unavailable in this container). 1 is `AllocationBudgetIntegrationTests.AlpacaParse_Trade_SourceGenerated_AllocatesWithinBudget` (`Category=Performance`, excluded from the CI roster), which passed 9/9 when re-run alone; it is load-sensitive and does not touch the changed code. |
| `buildctl.py regen --fix` | Converged. The optional UML render was skipped because Docker is unavailable. |
| `dotnet format whitespace --verify-no-changes` (new projects) | Passed after formatting |
| Other test projects selected by `recommend-validation` (because `Directory.Packages.props` changed) | **Not run locally.** The only change there adds two `PackageVersion` entries that no other project references. GitHub `Meridian CI / quality-gate` is authoritative. |
| WPF build/tests | Not run (Linux container; no WPF change) |
| PostgreSQL / integration | Not applicable (no schema or storage change) |
| Live FIX counterparty | **Not run, by design**: no credentials and no external connection. Loopback acceptor only. |
| Dependency vulnerability scan | Not run separately. QuickFIX/n 1.14.1 has no GitHub advisories referenced in its nuspec; review on upgrade. |

## 14. Performance findings

Not benchmarked. The journal fsyncs once per received message, which is appropriate for drop-copy
rates (executions, not quotes) and would be the first thing to batch if a high-volume counterparty
needed it. The loopback suite delivers and applies messages in milliseconds. Its 10 s duration is
dominated by session logon and logout handshakes.

## 15. Known limitations

- **No TLS** (O46). Use a tunnel until it lands. Credentials (553/554) are supported but go in
  cleartext without TLS.
- FIX 4.4 ExecutionReport (35=8) only. TradeCaptureReport (O49) and FIX 5.0SP2/FIXT are not yet
  supported.
- One session per host (O52).
- Orders are projected only when OrdType, OrderQty and CumQty are present. StopPrice is not mapped.
- The book is in memory and rebuilt from the journal on start. Journal compaction or rotation is
  not implemented.
- `ThreeWayReconciliationSourceReader` reads broker fills through `BrokeragePortfolioSyncService`,
  which needs a portfolio-sync provider for the account link. Wiring the drop copy as that account's
  fill source is O45.

## 16. Rejected alternatives

| Alternative | Why rejected |
| --- | --- |
| Hand-written FIX parser | Recreates the session layer (sequence and resend semantics are where the risk lies) |
| StockSharp FIX connector | Proprietary licence (2026-12-07 finding) |
| Put QuickFIX/n in `Meridian.Infrastructure` | Widens a large project's dependency surface for one optional feature |
| Implement `IBrokerageGateway` over FIX | Order entry is out of scope and must not be reachable from a drop-copy session |
| QLNet curves/IRS (O05/O06) as this batch | Higher score, but would stack on three unmerged PRs |
| Trust QuickFIX/n `FileStore` for received messages | It persists sent messages and sequence numbers only |

## 17. Independent review requirements (Level 2)

- Review the admission rules in `FixExecutionReportAdmission` against the counterparty's rules of
  engagement before enabling a real session (commission basis, sell-short handling, account tag).
- Confirm the QuickFIX licence acknowledgment placement before any binary distribution.
- Confirm that the journal and state directory are on durable storage in the target deployment.
- Operator acceptance: first connection to a real drop-copy counterparty (UAT environment) with
  credentials supplied out of band.

## 18. Recommended subsequent batches

1. **O45 + O51**: drop copy as a fill source for three-way reconciliation and OMS-vs-drop-copy
   checks.
2. **O46 + O47**: TLS and an operator panel (browser first, WPF parity after).
3. **O05/O06**: QLNet curve and IRS cross-checks, after #4060 lands.
4. **O35 + O32**: metric parity fixtures and FsCheck ledger properties.
5. **O22**: ALFRED vintages in the FRED adapter.
