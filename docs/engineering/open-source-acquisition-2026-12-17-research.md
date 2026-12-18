# Open-source acquisition: independent research supplement

**Status:** partial source investigation, not an approved acquisition plan. **Meridian baseline:**
`28e14a3400c52ff35dc8870642a7baa4f5b978d6`. Four read-only investigations covered data and
connectivity; research and infrastructure; financial engines; and accounting and reliability.
The [implementation assessment](open-source-acquisition-2026-12-17.md) describes the selected
batch. The [December 11 register](open-source-acquisition-2026-12-11/acquisition-register.md)
retains a broader historical inventory and a 56-opportunity portfolio; the
[December 14 update](open-source-acquisition-2026-12-14/opportunity-portfolio.md) lists 60.
Neither historical set has been wholly refreshed here.

The source links below identify inspected commits, **not necessarily the latest release or the
commit in a distributed package**. Upstream source and selected tests were read; upstream suites
were not run. Licenses name inspected upstream notices, not clearance for transitive packages,
datasets, redistribution, or production use. Provider access and redistribution terms were not
verified. Effort estimates are unmeasured engineering judgments, not demonstrated savings.

## Financial engines

Meridian already uses QLNet for non-authoritative bond comparisons, HiGHS for optimization and
continuous dual/KKT evidence, and Math.NET for matrix admission. Its contractual cash-flow engine
retains explicit terms and decimal rounding. Do not equate QLNet with an independent QuantLib
lineage or promote external analytics into accounting authority.

| Candidate | Inspected upstream source | Disposition |
| --- | --- | --- |
| QLNet | [schedule](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/src/QLNet/Time/Schedule.cs), BSD-3-Clause | Already integrated; extend only for a named admitted convention. |
| QuantLib | [bond functions](https://github.com/lballabio/QuantLib/blob/0de137b002913e4d4d52c57061c9b89cd72720f0/ql/pricingengines/bond/bondfunctions.cpp), modified BSD | C++ port comparison; shared ancestry limits independence. |
| Strata | [bond pricer](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/bond/DiscountingFixedCouponBondProductPricer.java), Apache-2.0 | Separate JVM oracle; align yield, settlement and ex-coupon conventions. |
| Open Source Risk Engine | [exposure calculator](https://github.com/OpenSourceRisk/Engine/blob/9453346261be64ca8cc9348f28b0a7d908bbeef7/OREAnalytics/orea/aggregation/exposurecalculator.cpp), modified BSD | Defer XVA until netting, collateral, market data and simulation assumptions are governed. |
| FinancePy | [bond analytics](https://github.com/FinancePy-Org/FinancePy/blob/486a984abd3c0f4ec18dca6fcab3c5c5353551c8/financepy/products/bonds/bond.py), GPL-3.0 text | Research only; exact selected-artifact license grant requires review. |
| finmath-lib | [Monte Carlo swaption](https://github.com/finmath/finmath-lib/blob/d90b7672d7e22d4fda826869ded2c59c49732c2b/src/main/java/net/finmath/montecarlo/interestrate/products/Swaption.java), Apache-2.0 | Defer pending curve, numeraire, seed and error-budget governance. |
| ACTUS service | [event controller](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/src/main/java/org/actus/webapp/controllers/EventController.java), Apache-2.0 service | Block incorporation: separately licensed core source and artifact terms were not verified. |
| Fineract | [embeddable loan generator](https://github.com/apache/fineract/blob/2d2d2141ea81e86c86704698c48a9e4a80c4fc1e/fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java), Apache-2.0 | Potential synthetic loan-schedule oracle; review JAR dependency notices and rounding. |
| HiGHS | [C# API](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/highs/interfaces/highs_csharp_api.cs), MIT | Already integrated; package provenance comment discrepancy remains open. |
| OR-Tools | [CP-SAT C# solver](https://github.com/google/or-tools/blob/dfe6e93aaf51d16eed638625a224babd9aba705a/ortools/sat/csharp/CpSolver.cs), Apache-2.0 | Defer another solver until a discrete problem needs it; check integer scaling. |
| OSQP | [solver API](https://github.com/osqp/osqp/blob/1572ae068e9ce9ca723cf8223548ade1ff7acc29/src/osqp_api.c), Apache-2.0 | Possible independent QP reference; no benchmark or deployment case established. |
| CVXPY | [DCP admission](https://github.com/cvxpy/cvxpy/blob/656b3a7b5b2e325f2c7bf89bb6afef51d3c4c462/cvxpy/problems/problem.py), Apache-2.0 | Defer a Python worker until a reviewed conic model needs it. |
| PyPortfolioOpt | [minimum volatility](https://github.com/PyPortfolio/PyPortfolioOpt/blob/a6638d2e06dae6f444fd022cfd4b3c528902a85b/pypfopt/efficient_frontier/efficient_frontier.py), MIT | Synthetic cross-check only after aligning return units, covariance and constraints. |
| Riskfolio-Lib | [historical tail risk](https://github.com/dcajasn/Riskfolio-Lib/blob/344b899eb72e5636330647f08e3c5d88a8f71a84/riskfolio/src/RiskFunctions.py), BSD-3-Clause | Potential oracle with explicit loss sign, quantile and missing-data rules. |
| Math.NET | [managed eigendecomposition](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Providers/LinearAlgebra/ManagedLinearAlgebraProvider.Double.cs), [empirical quantiles](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Statistics/ArrayStatistics.cs), MIT | Already integrated; this batch also uses R1 quantiles in the retained-run study. Floating-point tolerances are not financial certificates. |

## Data, connectivity and reference data

Meridian already has FRED as-of snapshots, SEC submissions and company facts, OpenFIGI mapping,
read-only FIX drop copy, IB recovery handling and OFX parsing. Source-level reuse does not grant
rights to underlying data or authorize a live connection.

| Candidate | Inspected upstream source | Disposition |
| --- | --- | --- |
| OpenBB/OpenBQ | [H.15 fetcher](https://github.com/openbq-org/OpenBB/blob/97d575ea360144bafb71e986040f27f9df5d6cef/openbb_platform/providers/federal_reserve/openbb_federal_reserve/models/treasury_rates.py), Apache-2.0 | Reference for a narrow H.15 adapter; its FRED transformation is not equivalent to Meridian vintage evidence. |
| EdgarTools | [instance parser](https://github.com/dgunning/edgartools/blob/27430c92df564fde5819edf14e1c20724c99d349/edgar/xbrl/parsers/instance.py), MIT | Potential bounded dimensional-XBRL worker; retain filing, contexts and units. |
| Arelle | [XBRL validation](https://github.com/Arelle/Arelle/blob/e4c1972f761ab65c4ef2dcf96a0f59eb39d28edf/arelle/ValidateXbrl.py), Apache-2.0 core | Optional validation reference; plugins, taxonomy access and bundled notices need review. |
| fredapi | [FRED client](https://github.com/mortada/fredapi/blob/d0a0ba3001ebbbceafdcbdd3eb23828f0537cdff/fredapi/fred.py), Apache-2.0 | Compare synthetic revision selection; not an exact-decimal oracle. |
| SDMX | [2.1 XML reader](https://github.com/khaeru/sdmx/blob/beaac45bd1e8ad15fb4525d3373d3bacbb3dece0/sdmx/reader/xml/v21.py), Apache-2.0 | Candidate worker for one identified dataset, retaining dimensions, units and revisions. |
| QuickFIX/n | [TLS factory](https://github.com/connamara/quickfixn/blob/87a13bb25afd4eb3bff13128e9424f003c48c397/QuickFIXn/Transport/SslStreamFactory.cs), QuickFIX Software License 1.0 | Already installed; certificate and hostname failure tests precede optional TLS enablement. |
| CCXT | [Binance adapter](https://github.com/ccxt/ccxt/blob/7b05b5a7a4e2071a612d711d8ee785300cc98921/python/ccxt/async_support/binance.py), MIT | One read-only venue worker only with scoped credentials, terms and demand. |
| ExchangeSharp | [adapter base](https://github.com/DigitalRuby/ExchangeSharp/blob/7aebe46b6485ec2ab7679645e8f86c57c28e5d14/src/ExchangeSharp/API/Exchanges/_Base/ExchangeAPI.cs), MIT | Alternative native venue adapter; check endpoint viability and cache age. |
| ib_async | [pacing client](https://github.com/ib-api-reloaded/ib_async/blob/69cf7945dcb110d521a1294b12c04697177f68e7/ib_async/client.py), BSD-2-Clause | Synthetic callback/recovery comparison, not a replacement gateway. |
| StockSharp | [license notice](https://github.com/StockSharp/StockSharp/blob/3031b31f2ffdd6581a808a163c1ef84b68b24b05/LICENSE) | Do not copy or integrate absent explicit rights; repository is not generally open-source licensed. |
| LibOFX | [encoding preprocessing](https://github.com/libofx/libofx/blob/ea5d1cb71a6319b689a87249d53c96f719821113/lib/ofx_preproc.cpp), GPL-2.0-or-later | Independent encoding reference; a separate process does not settle distribution obligations. |
| exchange_calendars | [XNYS sessions](https://github.com/gerrymanoim/exchange_calendars/blob/eb6e13dbd430ab3dfc9770d19a419defa99b626f/exchange_calendars/exchange_calendar_xnys.py), Apache-2.0 | Optional local versioned session comparison now implemented; not a settlement-calendar authority. Its comparison exposed the 2025-01-09 exceptional closure gap, now corrected for that date. |
| OpenFIGI examples | [C# request example](https://github.com/OpenFIGI/api-examples/blob/56a0f365185f6ef42d0190407470f76d216b8a55/csharp/example.csx), Apache-2.0 | Request-shape reference; current data terms and quotas remain unverified. |
| Pandas Market Calendars | [schedule](https://github.com/rsheftel/pandas_market_calendars/blob/41f66bbae4a139ed7b39b5c42cf98e5a58f21e35/pandas_market_calendars/market_calendar.py), MIT repository, Apache-2.0 source header | Secondary interruption/session reference; review both notices and shared ancestry. |
| TA-Lib | [RSI](https://github.com/TA-Lib/ta-lib/blob/6b212305286865aa4aa83246766cf013d70c3a4b/src/ta_func/ta_RSI.c), BSD-3-Clause | Convention-aware reference; flat-series and warm-up behavior must be compared. |
| Stock Indicators .NET | [RSI series](https://github.com/facioquo/stock-indicators-dotnet/blob/41b6b65dbd6e3cc784b3504805066c68c8dfa27e/src/Indicators/r-s/Rsi/Rsi.Series.cs), Apache-2.0 | Already consumed; inspected commit is not proof of the pinned package behavior. |
| CryptoExchange.Net | [weighted gate](https://github.com/JKorf/CryptoExchange.Net/blob/288aa4eb535d4b09ca094b20049e949337e302c2/CryptoExchange.Net/RateLimiting/RateLimitGate.cs), MIT | Evaluate with one venue and its exact rate limits; do not assume semantic parity. |
| vn.py | [gateway](https://github.com/vnpy/vnpy/blob/c6e231caf32b7fc97e6459817fff66458cf7e7c4/vnpy/trader/gateway.py), MIT | Architectural reference; order submission stays behind Meridian governance. |
| python-fints | [transaction retrieval](https://github.com/raphaelm/python-fints/blob/eda20b4fec2e612dc7942234884be2e8c4fe632f/fints/client.py), LGPL-3.0-or-later | Defer until regional demand, TAN challenges and distribution are reviewed. |

## Research, performance and infrastructure

Existing code includes bounded DuckDB queries, exact Arrow decimal exports, returns, parameter
grids and a narrowly versioned Nautilus worker. Cross-engine comparison is not execution approval.
Timestamped observations alone do not prove their availability at a historical decision time.

| Candidate | Inspected upstream source | Disposition |
| --- | --- | --- |
| Portfolio Performance | [performance tests](https://github.com/portfolio-performance/portfolio/blob/0d34eb31154b45e964ee3e4b9c238855dfa61f61/name.abuchen.portfolio.tests/src/name/abuchen/portfolio/snapshot/PerformanceIndexTest.java), EPL-1.0 | Optional boundary-flow and currency oracle; review JVM distribution. |
| QuantStats | [statistics](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py), Apache-2.0 | Compare conventions explicitly: annualization and sample deviation may differ. |
| Alphalens Reloaded | [factor performance](https://github.com/stefan-jansen/alphalens-reloaded/blob/86b645cbf8ee1649b685f8427a4bd132a64a2543/src/alphalens/performance.py), Apache-2.0 | Defer until point-in-time universe and forward-return evidence exists. |
| DuckDB.NET | [connection](https://github.com/Giorgi/DuckDB.NET/blob/890578a74a57cfb490f5d2d79e5fb7c5dffb7c20/DuckDB.NET.Data/DuckDBConnection.cs), MIT wrapper | Already integrated; use a bounded governed view, not another authority. |
| Apache Arrow .NET | [Decimal128](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Arrays/Decimal128Array.cs), Apache-2.0 | Already integrated; independent consumer round trips remain useful. |
| QuestDB | [storage engine](https://github.com/questdb/questdb/blob/f7d4cbad4655295bf243723309588db1b1ed1702/core/src/main/java/io/questdb/cairo/CairoEngine.java), Apache-2.0 | Defer a second server until a measured workload justifies it. |
| Qlib | [signal record](https://github.com/microsoft/qlib/blob/8a165037314818e6d6b93dc165841e5582063a74/qlib/workflow/record_temp.py), MIT | Defer until retained point-in-time inputs and walk-forward splits exist. |
| ML.NET | [SSA model](https://github.com/dotnet/machinelearning/blob/c774cfbbcf3744e264c58dfc442ad221148e4545/src/Microsoft.ML.TimeSeries/AdaptiveSingularSpectrumSequenceModeler.cs), MIT | Single-precision forecasting is not authoritative cash evidence. |
| Optuna | [ask/tell study](https://github.com/optuna/optuna/blob/9fa7c90e431008144a828c90b4e09c5a347df06e/optuna/study/study.py), MIT | Optional adaptive research after trial lineage and walk-forward controls. |
| MLflow | [tracking API](https://github.com/mlflow/mlflow/blob/635711f50fe5058987c992996422c1480e5a991a/mlflow/tracking/fluent.py), Apache-2.0 | Defer; a future one-way run export must not become financial authority. |
| HftBacktest | [queue models](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs), MIT | Defer until L2/L3 data quality and latency assumptions are specified. |
| NautilusTrader | [backtest engine](https://github.com/nautechsystems/nautilus_trader/blob/163e3df71ddc28b79b516b57b68e852bf09eb025/crates/backtest/src/engine.rs), LGPL-3.0-or-later | Existing narrow worker; coordinate improvements with W13, not a duplicate engine. |
| Hummingbot | [weighted throttler](https://github.com/hummingbot/hummingbot/blob/3351adad0a09f6a57a202219d3e52fe794672421/hummingbot/core/api_throttler/async_throttler.py), Apache-2.0 | Reference for tests; Meridian already supports weighted limits. |
| LEAN | [statistics builder](https://github.com/QuantConnect/Lean/blob/58c3d0e53eae4e39b51afab36c58bba6a5fdd680/Common/Statistics/StatisticsBuilder.cs), Apache-2.0 | Narrow offline comparison only; coordinate with existing LEAN interop and align annualization. |

## Accounting and reliability

Meridian retains posting authority. Exact cents, explicit real postings and synthetic USD are the
only scope of the implemented Ledger CLI comparison. It does not establish durable replay, FX,
workflow authorization, intraday ordering or financial correctness in general.

| Candidate | Inspected upstream source | Disposition |
| --- | --- | --- |
| Ledger CLI | [balancing](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/src/xact.cc), BSD-3-Clause | Separate optional synthetic reference; installed 3.3.2 binary was used locally, not the inspected head. |
| hledger | [balancing](https://github.com/hledgerorg/hledger/blob/3d2cce8e5320be697b3b64c198811eb53744a127/hledger-lib/Hledger/Data/Balancing.hs), GPL-3.0-or-later | Reference only; display precision and conversion rules differ. |
| Beancount | [validation](https://github.com/beancount/beancount/blob/a8dfa67d85d93412a5873844789f7b619f9132e1/beancount/ops/validation.py), GPL-2.0-only | Reference only; inferred tolerance and plugin semantics need admission. |
| GnuCash | [imbalance computation](https://github.com/Gnucash/gnucash/blob/6811e035562548a708ab5624b1c6bc99c015b304/libgnucash/engine/Transaction.cpp), mixed GPL terms | Research reference; automatic scrubbing is not authority to repair records. |
| Formance | [idempotency design](https://github.com/formancehq/ledger/blob/ba52a3c6008db3129202907583a34eb5d6b5ccab/docs/technical/architecture/subsystems/admission/idempotency.md), MIT | Inspiration for retry/conflict tests; its scope and TTL differ from Meridian. |
| TigerBeetle | [state-machine tests](https://github.com/tigerbeetle/tigerbeetle/blob/d5d023ae2604145ce32c869dcae6915f3bbe32ec/src/state_machine_tests.zig), Apache-2.0 | Fault-scenario reference, not a replacement authoritative ledger. |
| FsCheck | [replay API](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck.Xunit/PropertyAttribute.fs), BSD-3-Clause | Existing generator and shrinker, not an independent ledger. |
| Coyote | [testing engine](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/Source/Test/SystematicTesting/TestingEngine.cs), MIT | Defer bounded concurrency exploration; uncontrolled I/O limits coverage. |
| Jepsen | [linearizability checker](https://github.com/jepsen-io/jepsen/blob/0cadb1e56304214b2cdf02adccb4d2f0aa24a809/jepsen/src/jepsen/checker.clj), EPL-1.0 | Later fault-model research; needs a valid abstract model and controlled infrastructure. |
| ERPNext | [rounding and journal balancing](https://github.com/frappe/erpnext/blob/58f9eef4af9a05a9a37e20d095716f0da49e7edf/erpnext/accounts/general_ledger.py), GPL-3.0 text | Negative-case reference; its round-off allowance is not Meridian policy. |
| Actual Budget | [transaction matching](https://github.com/actualbudget/actual/blob/a2a764788e0c24718fdfa9c9847d9e213291c39a/packages/loot-core/src/server/accounts/sync.ts), MIT | Suggestion-only reference; preserve account isolation and ambiguity. |
| ACTUS test corpus | [PAM example](https://github.com/actusfrf/actus-tests/blob/f7a8064872b69db1f0beabac771c99dc3ce0c397/tests/actus-tests-pam.json), CC-BY-SA-4.0 | Potential attributed fixture after adapted-material review; not ACTUS certification. |

[Rateslib's license](https://github.com/attack68/rateslib/blob/1c4e6f060e1b251f166221a03323336c295ba68a/LICENCE)
is source-available with non-commercial default rights and additional restrictions. Its functions
were not independently inspected in this pass; defer source use pending explicit rights.

## Provisional opportunity ranking

These are **proposals**, not claims that every adjacent Meridian capability is absent. Each score is
the sum of three subjective 1–5 judgments: operator value (V), financial/reliability benefit (F),
and implementation readiness after dependency, licensing and operational costs (R). Higher is
better; ties are ordered by the investigators' judgment. Scores are not measured demand or saved
effort, and a licensing, feasibility or safety blocker overrides them. Related historical proposal
IDs, detailed acceptance notes and alternative assumptions are in the December 14 portfolio.

| Rank | Opportunity and candidate reuse | V/F/R | Simpler alternative |
| ---: | --- | --- | --- |
| 1 | Extend the selected Ledger CLI synthetic balance comparison to more explicit journals | 5/5/5 | Hand-calculated examples only. |
| 2 | Refuse undecodable OFX input using LibOFX as encoding reference (implemented narrowly; no upstream code copied) | 5/5/4 | Require an institution-provided UTF-8 export. |
| 3 | Versioned exchange-session conformance using exchange_calendars | 5/4/5 | Curated exceptional-closure fixtures. |
| 4 | Validate FRED vintage selection against fredapi | 4/5/5 | Fixed independent as-of examples. |
| 5 | Verify Arrow decimal round trips in an independent consumer | 5/4/5 | Existing .NET reader checks only. |
| 6 | Test balanced-but-economically-wrong journal corrections | 5/4/4 | One hand-worked discrepancy. |
| 7 | Compare a Fineract fixed-rate loan schedule | 4/5/4 | Hand-calculated amortization table. |
| 8 | Compare Strata plain-bond pricing under aligned conventions | 4/5/4 | Expand QLNet fixtures. |
| 9 | Conform tail-loss conventions with Riskfolio | 4/5/4 | Hand-sorted tail losses. |
| 10 | Verify annualization and sampling against QuantStats | 4/4/5 | Document and test known vectors. |
| 11 | Test ambiguous OpenFIGI mappings as review-required | 4/5/4 | Fixed ambiguity examples. |
| 12 | Surface exact HiGHS provenance and retain existing KKT evidence | 4/4/5 | Correct the provenance comment only. |
| 13 | Validate weighted provider quotas against Hummingbot scenarios | 4/4/5 | Test existing two-window limits. |
| 14 | Configure QuickFIX/n TLS for read-only drop copy | 5/4/3 | Maintain a separately configured tunnel. |
| 15 | Compare supported loan events with attributed ACTUS PAM fixtures | 4/5/3 | Independent decimal schedule examples. |
| 16 | Independently compare sample/population covariance definitions | 4/4/4 | Document current covariance conventions. |
| 17 | Build one governed DuckDB cross-domain view | 5/3/4 | Separate read-only exports. |
| 18 | Compare return timing with Portfolio Performance | 4/4/4 | Hand-worked time-weighted returns. |
| 19 | Validate RSI warm-up and flat-series conventions with TA-Lib | 3/4/5 | Explicit constant-series fixtures. |
| 20 | Improve reproducible FsCheck posting histories | 3/5/4 | A fixed scenario table. |
| 21 | Compare LEAN metric conventions in the existing interop lane | 4/4/4 | Explain differences in a run report. |
| 22 | Surface reviewed SEC filing amendment availability | 4/4/4 | Limit use to already retained filing facts. |
| 23 | Compare cash-match suggestions with Actual Budget's tie cases | 4/4/4 | Keep exact-ID matching only. |
| 24 | Use EdgarTools for dimensional filing evidence | 5/4/2 | Use non-dimensional CompanyFacts only. |
| 25 | Validate retained XBRL with Arelle | 4/4/3 | Validate only consumed fact fields. |
| 26 | Add one attributable H.15 tenor source | 4/4/3 | Existing FRED tenor mappings. |
| 27 | Add one DSD-aware SDMX dataset | 4/4/3 | A fixed-schema public CSV connector. |
| 28 | Cross-check a small portfolio QP with OSQP | 3/5/3 | Analytically solvable two-asset case. |
| 29 | Compare convex allocation using PyPortfolioOpt | 3/4/4 | Existing HiGHS and KKT evidence. |
| 30 | Explore Coyote-controlled posting races | 3/5/3 | Barrier-controlled deterministic races. |
| 31 | Test IB recovery callbacks against ib_async | 4/4/3 | Extend local callback fixtures. |
| 32 | Add PIT factor diagnostics based on Alphalens | 4/4/3 | Local rank correlation on a fixed dataset. |
| 33 | Add Optuna ask/tell to retained strategy experiments | 4/3/3 | Existing bounded parameter grid. |
| 34 | Compare a simple finmath swaption scenario | 3/4/3 | Deterministic swap cash flows. |
| 35 | Evaluate OR-Tools CP-SAT for bounded collateral assignment | 4/3/3 | Existing HiGHS MIP formulation. |
| 36 | Add one read-only CCXT venue observation worker | 4/3/3 | Import an operator-provided statement. |
| 37 | Explore HftBacktest queue-model conformance in W13 | 4/3/3 | Current explicitly modeled fill assumptions. |
| 38 | One-way MLflow export of retained research runs | 3/3/4 | Existing local run manifest. |
| 39 | Compare Formance transfer retry and conflict semantics | 3/4/3 | Meridian-only idempotency scenarios. |
| 40 | Develop a bounded Coyote or Jepsen fault-model study | 3/4/3 | Deterministic injected failures. |

## Evaluation and remaining work

Highest near-term candidates are the selected synthetic ledger comparison, strict OFX encoding
admission, historical exchange-session conformance, and a narrow Fineract schedule comparison.
The simpler alternative for each is independently calculated fixed fixtures. A narrow OFX admission
change was estimated at 2–4 days, calendar conformance at 4–7 days, and Fineract/Strata oracle
integration at 1–3 weeks each; estimates exclude legal, provider and production acceptance.
The OFX connector's UTF-8 decoding behavior is visible in
`src/Meridian.FinancialOperations/Reconciliation/Connectors/Ofx/OfxStatementConnector.cs`;
the implemented admission policy covers synthetic fixtures, while real, sanitized institution
exports still require separate compatibility investigation.

No demand study, upstream benchmark, full transitive-license audit or production certification
was performed. These four grouped investigations are **not twenty independent A–T passes** and do
not refresh every field of every historical candidate record. The ranking is a new triage exercise,
not independent operator validation. Active PRs and current source must be checked again before
implementation.
