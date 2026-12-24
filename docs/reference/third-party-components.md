# Third-Party Component Records

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-24

This page keeps the durable provenance record for open-source components that Meridian
incorporates beyond ordinary framework packages: what was taken, at which exact version, under
which licence, through which mechanism, and how to upgrade it safely. Version pins themselves stay
in [`Directory.Packages.props`](../../Directory.Packages.props); see [Dependencies](../DEPENDENCIES.md)
for the manifest map. The selection rationale lives in the
[open-source financial technology assessment](../engineering/open-source-financial-technology-assessment-2026-12-07.md).

**Scope.** Full records here cover QLNet, the LEAN ports, NautilusTrader, Math.NET Numerics, Apache
Arrow and WireMock.NET. Components whose full record lives beside the code are indexed under
[Records kept elsewhere](#records-kept-elsewhere). The code-side catalogue of external financial
components is `ExternalComponentCatalog` in
[`src/Meridian.Backtesting/Interop/ExternalComponentCatalog.cs`](../../src/Meridian.Backtesting/Interop/ExternalComponentCatalog.cs);
every entry in its `All` list has a record on this page. Ordinary framework and tooling packages are
not recorded here.

## QLNet

| Field | Record |
| --- | --- |
| Upstream repository | https://github.com/amaggiulli/QLNet |
| Exact version | NuGet `QLNet` **1.13.2** (published 2026-10-28), built from upstream commit `571d01e9ae72feb32f3ee4c4eeff184fa432c5b4` (nuspec `repository commit`). Upstream `develop` HEAD on 2026-12-07 was `601ad103b7e8`; it is **not** followed. The listed `17.0.0` package is unlisted (registry date 1900-01-01) and was not used. |
| Licence | BSD 3-Clause "QLNet License", Copyright (c) 2008–2026 Andrea Maggiulli. Licence text: https://github.com/amaggiulli/QLNet/blob/develop/LICENSE |
| Copyright notices | `Copyright (c) 2008-2026 Andrea Maggiulli (a.maggiulli@gmail.com)` (package metadata); upstream source files carry QuantLib-derived notices retained in the binary. |
| Incorporated files / packages | The `QLNet` NuGet package only (`lib/net10.0/QLNet.dll`, 7.4 MB). No QLNet source file is copied into Meridian. |
| Modification status | Unmodified binary package. |
| Integration mechanism | **Independent verification engine, never authoritative.** (1) Test-side: `PackageReference` in `tests/Meridian.Contracts.UnitTests` and `tests/Meridian.Backtesting.Tests` (differential suites). (2) Runtime, opt-in per request (added 2026-12-08): `src/Meridian.Instruments` references it for `QlNetBondPricingCheck`, the registered `IBondPricingIndependentCheck`. `GET /api/reference-data/bonds/{securityId}/analytics?independentCheck=true` (and the browser Bond analytics panel's "Independent check" option) re-derives dirty price, yield, Macaulay/modified duration, convexity and DV01 on the exact cash flows and year fractions Meridian priced and returns `independentCheck` beside the unchanged Meridian figures. (3) Runtime, same opt-in flag (added 2026-12-08, schedule level): `QlNetBondScheduleCheck`, the registered `IBondScheduleIndependentCheck`, rebuilds fixed-rate and zero-coupon bonds from their **declared** terms with QLNet `Schedule`, `FixedRateBond`/`ZeroCouponBond`, QLNet day counters and `BondFunctions`, and returns `independentScheduleCheck` (cash flows by date, accrued interest, clean/dirty price, re-solved yield, durations, convexity, DV01). (4) Runtime, same flag (added 2026-12-22, floating coupons): the schedule check also rebuilds `bond-analytics-v3` floaters with `FloatingRateCoupon`, `CappedFlooredCoupon`, `BlackIborCouponPricer`, `LinearInterpolation` and the `IborIndex` fixing dispatch, and adds per-reset evidence and `SpreadDv01`. QLNet types stay inside `src/Meridian.Instruments/FixedIncome/Verification/`. |
| Transitive dependencies | None for `net10.0` (the `netstandard2.0` asset group adds `System.Reflection.Emit.Lightweight` 4.7.0, which Meridian does not resolve). |
| Redistribution obligations | Since 2026-12-08 `QLNet.dll` ships with any host that includes `Meridian.Instruments`. The BSD-3 notice, conditions and disclaimer are reproduced in [`src/Meridian.Instruments/THIRD-PARTY-NOTICES.QLNet.txt`](../../src/Meridian.Instruments/THIRD-PARTY-NOTICES.QLNet.txt) (licence text fetched at the pinned commit), which is copied to the build output; installers and packaged distributions must keep it. The QLNet/contributor names may not be used to endorse Meridian. |
| Known restrictions | Double-precision arithmetic; a thread-static `Settings` evaluation date (`QlNetBondScheduleCheck` sets it to the settlement date for the duration of one synchronous check and restores the previous value; every QLNet call also passes settlement explicitly); QuantLib conventions that differ from Meridian's are listed below and must never be compared or substituted silently. |
| Upgrade procedure | 1) Read the upstream changelog between the pinned and target versions. 2) Update the single `PackageVersion` in `Directory.Packages.props` and the version/commit in this record and in `QLNetReference.Engine`. 3) Run both test projects' `IndependentVerification` suites and `QlNetBondPricingCheckTests` (its `Result_PinsEngineIdentityVersionAndMeridianModel` assertion must be updated deliberately), and refresh `THIRD-PARTY-NOTICES.QLNet.txt` from the new commit's `LICENSE`. 4) A new disagreement is a finding to investigate on **both** sides — never widen a tolerance to absorb it without recording why. |
| Regression tests | Runtime check: `tests/Meridian.Tests/FixedIncome/QlNetBondPricingCheckTests.cs` (all conventions and supported frequencies, closed-form anchor, 300-case seeded sweep, six injected discrepancies, unsupported/cancelled/boundary outcomes, engine-version pin) and `BondAnalyticsServiceTests.IndependentCheck.cs` (opt-in only, unchanged Meridian figures, unavailable/failed engine, blocked results). Schedule level: `tests/Meridian.Tests/FixedIncome/QlNetBondScheduleCheckTests.cs` (7 day counts × 4 frequencies × Level/DayCount cash basis, forward/backward stubs, yield and coupon extremes, published Excel YIELD example, zero-coupon closed forms, ten injected discrepancies, unsupported shapes, unavailable/throwing/cancelled engines, evaluation-date restoration). Floating coupons: `tests/Meridian.Tests/FixedIncome/QlNetFloatingBondScheduleCheckTests.cs` (hand-calculated floater, 7 day counts × 4 frequencies × 2 cash bases, bounds, negative rates, units, adjusted and lagged calendars, stubs, 150-case seeded sweep, injected defects, missing or ambiguous evidence, concurrency). Differential suites: `tests/Meridian.Contracts.UnitTests/IndependentVerification/` (bond pricing, yield solve, DV01 semantics, day counts incl. ICMA, 30E/360 ISDA, Business/252) and `tests/Meridian.Backtesting.Tests/IndependentVerification/` (XIRR, Black-Scholes price/delta/vega, normal-CDF error budget, implied volatility). |
| Independent review | Financially consequential (Level 2): the tolerances and convention mappings in `QLNetReference`, `QlNetBondPricingCheck` and `QlNetBondScheduleCheck` (day-count mapping table and the coupon-period-ratio discount counter) need review by someone other than the author before the suite is treated as certification evidence. |

### Convention boundaries recorded by the suites

| Meridian definition | QLNet behaviour | Treatment |
| --- | --- | --- |
| `BondYieldConvention.Simple` discounts every flow from settlement: `1 / (1 + y·t)` | `CashFlows.npv(leg, InterestRate{Simple})` chains simple discounting coupon-to-coupon | Compared only for single-flow instruments; the adapter returns no equivalent for multi-flow legs. |
| `BondPriceMeasures.Dv01` = modified duration × dirty price × 1 bp (first order, positive) | `CashFlows.basisPointValue` is signed and adds `0.5 · (convexity / 100) · P · (1bp)²` | Different measures; DV01 is compared with QLNet's first-order product, and the test pins the upstream formula so a consumer cannot mistake one for the other. |
| Macaulay duration for any convention | QLNet requires compounded rates for Macaulay | Macaulay is compared for compounded conventions only. |
| Governed accrual and payment dates | QLNet `Schedule`, `Calendar.adjust`, `Calendar.advance` and `FixedRateCoupon` | Meridian supplies open/closed observations. QLNet counts business days from adjusted accrual ends and independently reprices dated cash with `InterestRate` and `Brent`. A positive nominal delay adds Actual/365 Fixed time. Unsupported adjusted ICMA accruals, legacy calendar models, periodic zero coupons with adjustments and uncovered observations return `NotComparable`. |
| Nominal periodic yield discounts on the coupon grid: a partial period counts as `dc(part) / dc(period)` periods (`BondContractualEconomics.TryTime`) | `CashFlows` stepwise discounting uses `dayCounter.yearFraction(d1, d2, refStart, refEnd)` | The schedule check supplies `CouponPeriodRatioDayCounter` = `dc(d1, d2) / dc(refStart, refEnd) / f`, built on QLNet's own day counter and QLNet's own reference periods. Plain Actual/Actual (ISMA) would differ for 30/360 bonds (the Excel YIELD example moves by 2.6 bp). |
| `Level` coupon cash: a regular period pays exactly coupon / f | `FixedRateCoupon` amount = rate × `accrualDayCounter.yearFraction` | Level bonds use the same ratio counter as the accrual day counter; `DayCount` bonds use the mapped QLNet counter directly. |
| Floating coupon: observed fixing or linearly interpolated curve fixing at accrual start, plus spread, then cap, then floor | `CappedFlooredCoupon` = swaplet + floorlet − caplet; caplets use lognormal volatility by default | A zero **normal** volatility reduces upstream optionlets to intrinsic value and keeps negative effective strikes valid. Unit gearing, zero fixing days. |
| A reset on or before the economic date must be observed | `InterestRateIndex.fixing` forecasts when a fixing dated *today* is missing; `IborCoupon.indexFixing` repeats that and bypasses an index override | The check uses `FloatingRateCoupon` with its own index, which refuses to forecast on or before the economic date. |
| Concurrent requests must not share fixings | `IndexManager` is a process-wide, unsynchronized dictionary that the public `IborIndex` constructor writes to | The index uses the parameterless constructor and holds its own evidence; a test asserts nothing reaches the shared store. |
| 30/360 US bond basis (ISDA 2006 §4.16(f)); 30E/360; 30E/360 ISDA | `Thirty360.BondBasis`; `European`; `German` with the maturity as termination date | Mapped. QLNet's `USA` variant (SIFMA February month-end rules) is deliberately not used. |
| Macaulay duration | `Duration.Type.Simple` is the PV-weighted mean time; `Macaulay` requires compounding | The schedule check compares Meridian's Macaulay with QLNet's `Simple` duration, which is the same definition for every convention. |
| `BlackScholesCalculator.Ncdf` (Abramowitz & Stegun 26.2.17, max error 7.5e-8) | `CumulativeNormalDistribution` (near machine precision) | Price/delta tolerances are the 7.5e-8 budget propagated through the formula; the measured maximum error is asserted. |

## LEAN US-equity fee schedules

Meridian carries modified portions of QuantConnect Corporation's 2014 Apache-2.0 source from commit `8d37eb82315f2c806a82cf467a72e335c78bdda8`: the default rates and rules of `WolverineFeeModel`, `AxosFeeModel`, `RBIFeeModel`, `TDAmeritradeFeeModel` and the US branches of `ExanteFeeModel`, in `src/Meridian.Backtesting/Portfolio/BrokerFees/LeanUsEquityFeeSchedules.cs`. The upstream header is retained with a dated modification notice: only the US-equity reading of the per-share models is ported, and Exante's forex and non-US equity branches return explicit unsupported outcomes. No LEAN runtime or transitive dependency is included. LEAN has no upstream tests for these models at that commit; `BrokerScheduleBacktestTests` asserts each default rate and refusal. [Source](https://github.com/QuantConnect/Lean/tree/8d37eb82315f2c806a82cf467a72e335c78bdda8/Common/Orders/Fees) · [Distributed license](../../src/Meridian.Backtesting/THIRD-PARTY-NOTICES.LEAN.txt)

On upgrade, diff the five files between commits, update `ExternalComponentCatalog.LeanUsEquityFeeModels.UpstreamCommit` and the header together (the schedule `Version` follows the commit, so presets and runs pinned to the old version are refused rather than silently repriced), and rerun `BrokerScheduleBacktestTests`.

## LEAN crypto fee schedules

Meridian carries modified portions of QuantConnect Corporation's 2014 Apache-2.0 source. Both ports target commit `58c3d0e53eae4e39b51afab36c58bba6a5fdd680`. PublicCryptoFeeSchedule retains the regular-member USD notional tiers. BinanceSpotFeeSchedule adapts the default maker/taker and received-asset calculations to an explicit spot currency pair. Each retains the upstream header and identifies Meridian's modifications. The LEAN runtime and transitive dependencies are absent from these ports. [Public source](https://github.com/QuantConnect/Lean/blob/58c3d0e53eae4e39b51afab36c58bba6a5fdd680/Common/Orders/Fees/PublicFeeModel.cs) · [Binance source](https://github.com/QuantConnect/Lean/blob/58c3d0e53eae4e39b51afab36c58bba6a5fdd680/Common/Orders/Fees/BinanceFeeModel.cs)

Retain the attribution, modification notices and license in source and distributed packages. Apache-2.0 includes a patent grant and termination conditions. Review the pinned upstream license, NOTICE if present, schedule terms and the changes to upstream fee tests at each upgrade. Update the component pin and rerun PublicCryptoFeeTests and BinanceSpotFeeTests, including boundary, precision, refusal and denomination checks. An independent reviewer should verify the published artifacts carry the notice and the operator-facing model assumptions still match the source. [Distributed license](../../src/Meridian.Backtesting/THIRD-PARTY-NOTICES.LEAN.txt)

## LEAN indicators (QuantScript)

Meridian carries modified portions of QuantConnect Corporation's 2014 Apache-2.0 source from LEAN's `Indicators` directory at commit `8d37eb82315f2c806a82cf467a72e335c78bdda8`: Mass Index, Know Sure Thing, Rogers–Satchell volatility, internal bar strength, normalized average true range, time series forecast, target downside deviation, and the advance/decline, Arms Index and McClellan breadth family, with the EMA, SMA, Sum, RateOfChange and TrueRange rules they compose. They live in `src/Meridian.QuantScript/Api/LeanIndicatorExtensions.cs` and `MarketBreadth.cs`; each file keeps the upstream header and a dated modification notice. The changes return null instead of LEAN's warm-up sentinels and substituted values, add breadth membership windows, and refuse out-of-order bars. The component is catalogued as `quantconnect.lean.indicators`, and `IndicatorCatalog` names the upstream file per indicator. No LEAN runtime or transitive dependency is used. [Source](https://github.com/QuantConnect/Lean/tree/8d37eb82315f2c806a82cf467a72e335c78bdda8/Indicators)

Eight LEAN `Tests/TestData` files are copied as test fixtures in `tests/Meridian.QuantScript.Tests/Indicators/LeanVectors/` (two truncated to 400 rows; the README there records it). They are not shipped. To upgrade, diff the ported files and their tests between commits, port rule changes, update the header commits and `ExternalComponentCatalog.LeanIndicators`, recopy the vectors, and rerun `LeanIndicatorParityTests` and `IndicatorCatalogAndIntegrityTests`. A reviewer should confirm the shipped QuantScript output carries `THIRD-PARTY-NOTICES.LEAN.txt` (it flows from `Meridian.Backtesting`) and that the vectors' historical prices may be kept as test fixtures. [Distributed license](../../src/Meridian.Backtesting/THIRD-PARTY-NOTICES.LEAN.txt)

## LEAN broker fee models, fill rules and day time-in-force

Meridian carries further modified portions of QuantConnect Corporation's 2014 Apache-2.0 LEAN source
in `src/Meridian.Backtesting`. Each file keeps the upstream header and a dated Meridian modification
notice, and each is catalogued in `ExternalComponentCatalog` as a `SelectiveSourcePort` with
`ModifiedByMeridian = true`. No LEAN runtime or transitive dependency is used by these ports.

| Component (catalog id) | Meridian file | Upstream file | Upstream commit |
| --- | --- | --- | --- |
| Broker fee models (`quantconnect.lean.fee-models`) | [`Portfolio/BrokerFees/LeanBrokerFeeSchedules.cs`](../../src/Meridian.Backtesting/Portfolio/BrokerFees/LeanBrokerFeeSchedules.cs) | `Common/Orders/Fees/` Interactive Brokers, Charles Schwab, TradeStation, Tastytrade, Webull and Alpaca fee models | `0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9` |
| Equity limit-fill rule (`quantconnect.lean.equity-limit-fill`) | [`Interop/LeanEquityLimitFillRule.cs`](../../src/Meridian.Backtesting/Interop/LeanEquityLimitFillRule.cs) | `Common/Orders/Fills/EquityFillModel.cs` (`LimitFill`) | `0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9` |
| Equity stop-market and stop-limit rules (`quantconnect.lean.equity-stop-fill`) | [`Interop/LeanEquityStopFillRule.cs`](../../src/Meridian.Backtesting/Interop/LeanEquityStopFillRule.cs) | `Common/Orders/Fills/EquityFillModel.cs` (`StopMarketFill`, `StopLimitFill`) | `0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9` |
| Day time-in-force expiry (`quantconnect.lean.day-time-in-force`) | [`Interop/LeanDayTimeInForceRule.cs`](../../src/Meridian.Backtesting/Interop/LeanDayTimeInForceRule.cs) | `Common/Orders/TimeInForces/DayTimeInForce.cs` (with `SecurityExchangeHours.GetNextMarketClose`) | `ae2f7e1d9e381c3b77f0506757271d1f6d4bcaaf` |

The modifications replace LEAN's `Security`, `Order` and `OrderEvent` inputs with explicit Meridian
inputs and return explicit outcomes; branches LEAN throws on or that Meridian has not ported return
an unsupported outcome (fees) or are refused (the Forex/CFD cut-off and market-on-close extension
for day orders). The file headers list the exact changes.

Redistribution follows the [LEAN crypto fee schedules](#lean-crypto-fee-schedules) section: keep the
upstream headers and modification notices in source, and ship
[`THIRD-PARTY-NOTICES.LEAN.txt`](../../src/Meridian.Backtesting/THIRD-PARTY-NOTICES.LEAN.txt), which
`Meridian.Backtesting.csproj` copies to the build output. To upgrade, diff the upstream files between
commits, port rule changes, update the header commit, the catalog entry (and
`LeanDayTimeInForceRule.UpstreamCommit`), and rerun the regression tests in
`tests/Meridian.Backtesting.Tests/Interop/`: `LeanBrokerFeeScheduleTests`,
`LimitFillConventionTests`, `StopFillConventionTests` and `TimeInForceInteropTests`. The design and
batch history are in [External Financial Engine Interoperability](../integrations/external-engine-interop.md).

## LEAN US equity exchange hours

| Field | Record |
| --- | --- |
| Catalog id | `quantconnect.lean.us-equity-market-hours` (`EmbeddedReferenceData`) |
| Upstream file | `Data/market-hours/market-hours.json` in https://github.com/QuantConnect/Lean at commit `3b9b8e2c5f1e832f69b6e2c4f804ab95ad291268`, SHA-256 `736c1a73c7c442fd37ff64ed5469cd63fd917e884c2ea8870711313cec9192f9` |
| Licence | Apache-2.0 (repository `LICENSE`). Whether it was meant to cover redistribution of this data file is an open review item. |
| What is carried | The `equity` / `usa` / `*` entry with its calendar and schedule, in [`lean-us-equity-market-hours.json`](../../src/Meridian.Platform/Scheduling/ReferenceData/lean-us-equity-market-hours.json). Values are unchanged; other markets are left out. |
| Runtime dependencies | None. Meridian's own reader, `LeanUsEquityHours`, uses `System.Text.Json`. |
| Use | Comparison only, through `ExchangeHoursCheck`. `TradingCalendar` stays authoritative and is never changed by it. |
| Tests | `ExchangeHoursCheckTests`, `ExchangeCalendarCliTests`, `tests/scripts/test_extract_lean_market_hours.py` |
| Upgrade | See the [upgrade procedure](../integrations/external-engine-interop.md#upgrade-procedure). |

## NautilusTrader (isolated worker)

| Field | Record |
| --- | --- |
| Upstream repository | https://github.com/nautechsystems/nautilus_trader |
| Exact version | Python package `nautilus_trader==1.231.0` ([`tools/interop/requirements-nautilus.txt`](../../tools/interop/requirements-nautilus.txt)); `NautilusWorkerOptions.SupportedEngineVersion` is `1.231.0`, and by default any other engine version is refused. |
| Licence | LGPL-3.0-or-later (`ExternalComponentCatalog.NautilusTrader`). |
| Incorporated files / packages | None. No NautilusTrader source or binary is copied into, linked into or shipped with Meridian. Meridian ships only its own worker script, [`tools/interop/nautilus_worker.py`](../../tools/interop/nautilus_worker.py), a client of NautilusTrader's public API. |
| Modification status | Unmodified upstream package. |
| Integration mechanism | `IsolatedProcess`, `RequiresOperatorInstall = true`. The operator installs the package into a Python environment of their choice; `NautilusWorkerClient` (`src/Meridian.Backtesting/Interop/Nautilus/`) runs one short-lived worker process per scenario and exchanges documents with it. NautilusTrader is never loaded into the Meridian process. |
| LGPL boundary | Keeping NautilusTrader out of Meridian's process and distributions is what keeps the LGPL obligations with the operator's own installation. Do not vendor, bundle or link the package, and do not copy its source, without a separate licence review. |
| Regression tests | `tests/Meridian.Backtesting.Tests/Interop/NautilusWorkerClientTests.cs`, `NautilusWorkerIntegrationTests.cs` and `tests/scripts/test_nautilus_worker.py`. |
| Upgrade procedure and findings | See [External Financial Engine Interoperability](../integrations/external-engine-interop.md) and [`tools/interop/README.md`](../../tools/interop/README.md), which record the observed engine behaviour that is version-specific. |

## Math.NET Numerics

Reviewed 2026-12-10. The full component record, package integrity evidence, exact
source links, upstream and Meridian regression locations, redistribution obligations
and upgrade procedure are maintained in
[`Meridian.Optimization/THIRD-PARTY-NOTICES.md`](../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md#mathnet-numerics--managed-symmetric-eigendecomposition).

| Field | Record |
| --- | --- |
| Exact version and source | `MathNet.Numerics` **5.0.0**, reviewed upstream tag `v5.0.0` at `4435308e1b0efcb40dc483140059a4e3a2204044`. The package nuspec contains the repository URL but no commit; tag provenance was checked separately. |
| License and copyright | MIT, `Copyright (c) 2002-2022 Math.NET`; the exact-version license is retained in [`THIRD-PARTY-NOTICES.MathNet.txt`](../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.MathNet.txt), which must accompany distributions containing the DLL. |
| Actual reuse | Unmodified `lib/net6.0/MathNet.Numerics.dll`; direct `ManagedLinearAlgebraProvider.Instance.EigenDecomp(true, ...)` from [`QuadraticMatrixAnalyzer`](../../src/Meridian.Optimization/QuadraticMatrixAnalysis.cs). No upstream source file was copied. The resolved dependency group has no transitive dependencies. |
| Integration and authority | Production analytical input validation for quadratic optimization and the existing QuantScript minimum-variance workflow. Meridian retains financial inputs, feasibility/objective checks, accounting and execution authority. After admission, Meridian verifies continuous KKT conditions with original-unit HiGHS duals. Integer optimality remains solver-reported. |
| Numerical boundaries | Binary64 eigendecomposition with explicit scale, relative-symmetry and eigenvalue tolerances, residual and orthogonality evidence. The normalized analytical copy averages only within-tolerance symmetric entries; submitted financial coefficients remain unchanged. No diagonal shift, eigenvalue clipping or covariance repair is performed. |
| Runtime and availability | Explicit managed provider; no MKL/OpenBLAS selection or process-global provider mutation. Loaded assembly version must be `5.0.0.0` and is retained in the result. Missing/incompatible assembly and numerical failure are explicit outcomes. The all-zero analytical shortcut loads no engine and records no runtime version. |
| Verification scope | Package repository-signature verification succeeded; independently reproduced binary/source correspondence was not tested. The scoped resolved Optimization dependency query reported no known vulnerabilities on 2026-12-10; this is not a full repository audit. Financial regression execution and pending review are reported in the implementation assessment and PR. |
| Review and upgrades | Level 2; follow the canonical component record's upgrade procedure, preserve the reviewed package/tag/assembly identities and notices, re-run independent synthetic fixtures and failure scenarios, and obtain independent human review before merge. |

## Apache Arrow exact financial interchange

Reviewed 2026-12-11. Apache Arrow was already a Meridian Storage dependency; this batch
acquires its exact decimal array capabilities for the existing analysis-export workflow.
The [assessment](../engineering/open-source-acquisition-2026-12-11/README.md) and
[validation record](../engineering/open-source-acquisition-2026-12-11/validation.md) distinguish
new behavior, source inspection, executed proof and outstanding acceptance.

| Field | Record |
| --- | --- |
| Upstream repository | [apache/arrow-dotnet](https://github.com/apache/arrow-dotnet). The NuGet nuspec still names `apache/arrow`; the exact recorded commit belongs to the split .NET repository. |
| Exact version and source | Existing central pin `Apache.Arrow` **23.0.0**, upstream tag `v23.0.0`, commit `79e3844aca811abb3f9c463c0c27d407723e13be`; actual loaded assembly `23.0.0.0`. Neither a development branch nor a new package version is adopted. |
| Applicable license | Apache-2.0 at the exact commit: [LICENSE.txt](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/LICENSE.txt), [NOTICE.txt](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/NOTICE.txt). |
| Copyright and embedded code | Upstream NOTICE: Copyright 2018–2025 The Apache Software Foundation. Package metadata additionally states 2016–2025 ASF. LICENSE retains embedded FlatBuffers copyright (C) 2014 Google Inc., origin v23.5.9, under Apache-2.0. |
| Actual reused source components | Upstream [Decimal128Array.cs](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Arrays/Decimal128Array.cs), [Decimal256Array.cs](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Arrays/Decimal256Array.cs), [DecimalUtility.cs](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/DecimalUtility.cs), decimal type declarations and [ArrowFileWriter.cs](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Ipc/ArrowFileWriter.cs) / ArrowStreamWriter.cs. Builders retain scaled integer coefficients and null bitmaps; IPC writes the standard schema/buffers. |
| Incorporated packages/files | Unmodified `lib/net8.0/Apache.Arrow.dll` and resolved `lib/net8.0/Apache.Arrow.Scalars.dll` 23.0.0. No upstream source file is copied into Meridian. Existing package references/pins are unchanged. |
| Modification status | Upstream binaries unmodified. Meridian-owned parser admission, column inference, export metadata and generated consumer are integration code, not a claim to have ported upstream algorithms. |
| Integration mechanism | Native package through existing `AnalysisExportService`; independent Python consumer uses PyArrow 23.0.0 and pandas 2.2.3 only for optional analysis/conformance. Meridian does not require a Python worker or service. |
| Transitive dependencies | Resolved net8.0 Arrow asset depends on `Apache.Arrow.Scalars` 23.0.0; that selected asset has no additional runtime dependencies. Embedded FlatBuffers is source inside Arrow, not a newly added Meridian package. Other framework assets have different dependency graphs and were not selected. |
| Financial authority | Typed export only. No instrument identity, account, posting, position, FX, valuation or execution authority is delegated to Arrow. The generated loader refuses legacy numeric encoding, unknown schema, missing/mixed producer versions and floating fields. |
| Numeric scope | Signed Int64 and exact CLR decimals admitted from raw JSON; common precision/scale uses Decimal128 or Decimal256. CLR maximum plus `1e-28` needs precision 57. Numeric value is preserved; original JSON spelling, arbitrary precision and later consumer arithmetic are outside the contract. |
| Redistribution obligations | Keep the Apache-2.0 license, ASF NOTICE and applicable embedded notices with distributions. [`THIRD-PARTY-NOTICES.Arrow.txt`](../../src/Meridian.Storage/THIRD-PARTY-NOTICES.Arrow.txt) retains the exact source texts and uses `CopyToOutputDirectory=PreserveNewest`, `Pack=true`. Apache-2.0 includes patent terms and termination conditions; no endorsement rights are granted. Published application/installer inclusion remains a release acceptance check. |
| Integrity and security evidence | NuGet repository signature verification succeeded for both exact packages. Source-to-binary reproducibility was not tested. The scoped resolved Storage dependency query reported no known vulnerabilities; this is time-bounded feed evidence, not a security guarantee or full repository audit. No new network/runtime authority is added. |
| Known operational limitations | Existing exporter buffers a whole group. Unknown later columns/type mixtures fail instead of being dropped/coerced. Decimal256 needs a compatible consumer. The browser preview is not a wire-precision certificate. Optional Python packages are independently installed; missing Python does not disable Meridian. |
| Relevant upstream tests inspected | `Decimal128ArrayTests.cs`, `Decimal256ArrayTests.cs`, `DecimalUtilityTests.cs`, `ArrowFileReaderTests.cs`, `ArrowFileWriterTests.cs` at the exact commit. Their upstream test suite was not executed. |
| Meridian regression tests | `AnalysisArrowPrecisionTests` plus existing `AnalysisExportServiceTests` in `Meridian.Storage.Tests`; raw signed coefficient decoding gives an independent oracle. `benchmarks/Meridian.ArrowExport.Probe` runs real native export and actual generated-loader conformance, including intentional one-cent corruption. |
| Upgrade procedure | Review release/license/NOTICE and decimal/IPC changes; change central pin deliberately; record resolved package/assembly/commit identities and signatures; retain new notices; rerun exact boundary, null/type, schema, staging/cancellation and C#→PyArrow cases; inspect Decimal256/pandas behavior and benchmark costs. Preserve old receipts and metadata. Do not relabel legacy double output or mix producer versions to manufacture equivalence. |
| Independent review | Level 2. Agent review was executed separately from implementation; user-required independent human review, hosted gates and Windows/operator acceptance remain distinct and must precede merge. |


## WireMock.NET Minimal (OSS-01)

Reviewed 2026-12-10. The selected component is the unmodified **`WireMock.Net.Minimal` 2.36.0**
NuGet package. Meridian uses its local HTTP and native WebSocket transports to exercise actual
provider adapters against bounded synthetic scenarios.

| Field | Record |
| --- | --- |
| Upstream | [wiremock/WireMock.Net](https://github.com/wiremock/WireMock.Net) |
| Exact package | [WireMock.Net.Minimal 2.36.0](https://www.nuget.org/packages/WireMock.Net.Minimal/2.36.0), published 2026-12-06. The package's `repository commit` identifies `1b7d8c6893d2b9be42c4215dffb704e8fe0b9bc5`. |
| Licence | Apache-2.0, declared in the package metadata and independently checked against the [licence at the pinned commit](https://github.com/wiremock/WireMock.Net/blob/1b7d8c6893d2b9be42c4215dffb704e8fe0b9bc5/LICENSE). Package author: Stef Heyenrath. |
| Incorporated material | The binary NuGet package and its resolved dependencies. No upstream source is copied or modified. |
| Integration | `PrivateAssets="all"` in [ProviderSimulation.props](../../tests/Shared/ProviderSimulation/ProviderSimulation.props), imported by `Meridian.Tests` and `Meridian.Execution.Tests`. The production projects do not reference WireMock. The version pin remains in [Directory.Packages.props](../../Directory.Packages.props). |
| Framework compatibility | The pinned [Minimal project](https://github.com/wiremock/WireMock.Net/blob/1b7d8c6893d2b9be42c4215dffb704e8fe0b9bc5/src/WireMock.Net.Minimal/WireMock.Net.Minimal.csproj) builds `netstandard2.0`, `net8.0` and `net10.0` assets. Meridian resolves the `net10.0` asset; a separate `net9.0` build is not claimed. |
| Package selection | Minimal contains the server, request/response builders, exact/JSON matchers and native WebSocket APIs used by the harness. The full `WireMock.Net` aggregator would additionally introduce the unused GraphQL, protobuf, MIME, OpenTelemetry and SystemTextJsonPath plugins. |
| Operational boundary | Per-scenario loopback servers, bounded requests and responses, explicit state, and synthetic credentials. Proxy recording, the admin API, executable matchers and templates are not enabled. Financial expectations are supplied independently by Meridian tests. |
| Redistribution | Retain applicable licence texts, copyright notices, disclaimers and any upstream NOTICE obligations when redistributing these packages or test tooling. `PrivateAssets` controls dependency propagation; it does not replace licence obligations. |

### Package integrity

The NuGet **package content SHA-512** for `wiremock.net.minimal.2.36.0.nupkg`, in Base64, is:

```text
+xHjLhTy7dWkatGfOLegNB1weTCoTvSc+OE9GpyaxO7c4vKma20LJxFIpwuJlTdSefRynSHcZMLe3OweGfU3vg==
```

This value matches the fresh restore's `.nupkg.metadata`, `project.assets.json`, and the content
hash printed by the .NET 10 verifier. NuGet's [content-hash design](https://github.com/NuGet/Home/wiki/Nupkg-Metadata-File)
excludes signature metadata. It differs from the raw SHA-512 of the signed archive; the latter
was independently recomputed and matches the cache's `.nupkg.sha512` sidecar:

```text
dRTtfEBYyEfZqe61Y06FOfhSNGZMaD+dZ2CH4AxUDcq5FNrExIwlS2vxY3QXqndyHL1DH0CIdODwYtcwudqkGw==
```

The original OSS-01 environment returned exit code 0 for
`dotnet nuget verify wiremock.net.minimal.2.36.0.nupkg --all`. Its temporary log was lost when that
execution environment was replaced. **Independent fresh-cache verification on 2026-12-10 also
returned exit code 0**, using SDK 10.0.100 and its code-signing/timestamp trust bundles:

| Fresh verification field | Observed result |
| --- | --- |
| Signature | NuGet.org repository signature, service index `https://api.nuget.org/v3/index.json` |
| Signing certificate | `CN=NuGet.org Repository by Microsoft, O=NuGet.org Repository by Microsoft, L=Redmond, S=Washington, C=US` |
| Certificate SHA-256 | `1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D` |
| Reported timestamp | `2026-12-06 15:08:31` |
| Result | `Successfully verified package 'WireMock.Net.Minimal.2.36.0'.` |

The package signature establishes package provenance, not financial correctness or a signed
upstream Git tag. [Microsoft's verifier documentation](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-nuget-verify)
explains the signature check and the content hash emitted by .NET 10 and later.

### Resolved licence and security review

The `net10.0` dependency closure was recounted from the fresh restore and contains
**94 packages, including Minimal itself**.
This is the WireMock closure within the selected test graph, not every package in the solution.
The package metadata inventory was:

| Package metadata classification | Count | Specific qualifications |
| --- | ---: | --- |
| MIT | 86 | Package-declared licence expressions. |
| Apache-2.0 | 3 | Includes WireMock.Net.Minimal, WireMock.Net.Shared and JmesPath.Net. |
| BSD-2-Clause | 1 | Scriban.Signed 7.6.1. |
| MS-PL | 1 | XPath2 1.1.5. |
| Legacy licence URL | 3 | Fare 2.2.1, SimMetrics.Net 1.0.5 and JmesPath.Net.Parser 1.1.0; examined separately below. |

The legacy URLs resolve to the upstream [Fare MIT licence](https://github.com/moodmosaic/Fare/blob/master/LICENSE),
[SimMetrics.Net MIT licence](https://github.com/StefH/SimMetrics.Net/blob/master/LICENSE), and
[JmesPath.Net.Parser's Apache-2.0 licence](https://github.com/jmespath-community/csharp-jmespath/blob/main/LICENSE).
The parser's package URL redirects from `jdevillard/JmesPath.Net` to the moved repository. That
last check establishes the **current source-tree licence**, not a package-embedded SPDX declaration
or an independently verified licence at the exact parser release commit. These counts describe
the examined package metadata; they do not replace the individual packages' notice requirements.

Minimal requires `Microsoft.IdentityModel.Protocols.OpenIdConnect` 8.23.0. The resulting
IdentityModel token dependency initially selected `Microsoft.Bcl.Cryptography` 10.0.2, reported
by restore as NU1903. Microsoft's [GHSA-jhxf-6qff-p2jg / CVE-2026-128145 advisory](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg)
identifies 10.0.0–10.0.15 as affected and **10.0.16** as the patched .NET 10 package.
Meridian centrally pins 10.0.16 for `Meridian.Tests` and `Meridian.Execution.Tests`; the required
IdentityModel 8.23.0 family selection is likewise confined to those test graphs. This package
remediation does not certify the deployed runtime or other independently referenced packages
covered by the same advisory.

### Upgrade procedure and authority limits

1. Read the upstream changelog between the pinned and proposed versions. Inspect the proposed
   package's repository commit, target frameworks, licence and all changed transitive dependencies.
2. Update the central version and regenerate the reviewed NuGet lock profiles. Compare the
   resolved package closure, licence metadata and advisory results; deliberately review changes
   to the test-scoped IdentityModel and cryptography selections.
3. Recompute the signed archive's SHA-512 and compare it with its cache sidecar. Run
   `dotnet nuget verify <package.nupkg> --all`, compare its package content hash with the lock file,
   and retain the signature result and both correctly labelled hashes with the upgrade evidence.
4. Execute the shared HTTP/WebSocket contract tests, real-adapter financial probes, report
   integrity checks and aggregate certification described in
   [provider simulation and certification](../development/provider-simulation-certification.md).
   Investigate changed outcomes against the independent expectations before accepting an upgrade.
5. Update this version, commit, hash, licence inventory and verification record. Rerun certification
   for the changed dependency/adapter scope; previous evidence does not certify the new combination.

The software licence grants **no vendor market-data, account-data, recording or redistribution
rights**. Any reviewed replay must separately establish its permitted source and sanitization.
Synthetic or reviewed replay results demonstrate only the tested offline contract: they do not
establish live connectivity, entitlement, source truth, dividend authority or permission to post
to financial books.

## Records kept elsewhere

These components have their provenance and licence record beside the code that uses them. This page
only indexes them.

| Component | Pinned version | Record |
| --- | --- | --- |
| HiGHS (`Highs.Native`) | 1.16.1 | [`src/Meridian.Optimization/THIRD-PARTY-NOTICES.md`](../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md) |
| QuickFIX/n (`QuickFIXn.Core`, `QuickFIXn.FIX44`) | 1.14.1 | [`src/Meridian.Connectivity.Fix/THIRD-PARTY-NOTICES.md`](../../src/Meridian.Connectivity.Fix/THIRD-PARTY-NOTICES.md) |
| React and React DOM redistributed by the Meridian Design System | see the notices file | [`Meridian Design System/THIRD_PARTY_NOTICES.md`](../../Meridian%20Design%20System/THIRD_PARTY_NOTICES.md) |
| IBM Plex Sans and IBM Plex Mono fonts in the browser dashboard | see the licence files | [`src/Meridian.Ui/dashboard/public/licenses/`](../../src/Meridian.Ui/dashboard/public/licenses/) |
