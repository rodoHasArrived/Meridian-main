# Third-Party Component Records

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-07

This page keeps the durable provenance record for open-source components that Meridian
incorporates beyond ordinary framework packages: what was taken, at which exact version, under
which licence, through which mechanism, and how to upgrade it safely. Version pins themselves stay
in [`Directory.Packages.props`](../../Directory.Packages.props); see [Dependencies](../DEPENDENCIES.md)
for the manifest map. The selection rationale lives in the
[open-source financial technology assessment](../engineering/open-source-financial-technology-assessment-2026-12-07.md).

## QLNet

| Field | Record |
| --- | --- |
| Upstream repository | https://github.com/amaggiulli/QLNet |
| Exact version | NuGet `QLNet` **1.13.2** (published 2026-10-28), built from upstream commit `571d01e9ae72feb32f3ee4c4eeff184fa432c5b4` (nuspec `repository commit`). Upstream `develop` HEAD on 2026-12-07 was `601ad103b7e8`; it is **not** followed. The listed `17.0.0` package is unlisted (registry date 1900-01-01) and was not used. |
| Licence | BSD 3-Clause "QLNet License", Copyright (c) 2008–2026 Andrea Maggiulli. Licence text: https://github.com/amaggiulli/QLNet/blob/develop/LICENSE |
| Copyright notices | `Copyright (c) 2008-2026 Andrea Maggiulli (a.maggiulli@gmail.com)` (package metadata); upstream source files carry QuantLib-derived notices retained in the binary. |
| Incorporated files / packages | The `QLNet` NuGet package only (`lib/net10.0/QLNet.dll`, 7.4 MB). No QLNet source file is copied into Meridian. |
| Modification status | Unmodified binary package. |
| Integration mechanism | **Independent verification engine, never authoritative.** (1) Test-side: `PackageReference` in `tests/Meridian.Contracts.UnitTests` and `tests/Meridian.Backtesting.Tests` (differential suites). (2) Runtime, opt-in per request (added 2026-12-08): `src/Meridian.Instruments` references it for `QlNetBondPricingCheck`, the registered `IBondPricingIndependentCheck`. `GET /api/reference-data/bonds/{securityId}/analytics?independentCheck=true` (and the browser Bond analytics panel's "Independent check" option) re-derives dirty price, yield, Macaulay/modified duration, convexity and DV01 on the exact cash flows and year fractions Meridian priced and returns `independentCheck` beside the unchanged Meridian figures. (3) Runtime, same opt-in flag (added 2026-12-08, schedule level): `QlNetBondScheduleCheck`, the registered `IBondScheduleIndependentCheck`, rebuilds fixed-rate and zero-coupon bonds from their **declared** terms with QLNet `Schedule`, `FixedRateBond`/`ZeroCouponBond`, QLNet day counters and `BondFunctions`, and returns `independentScheduleCheck` (cash flows by date, accrued interest, clean/dirty price, re-solved yield, durations, convexity, DV01). QLNet types stay inside `src/Meridian.Instruments/FixedIncome/Verification/`. |
| Transitive dependencies | None for `net10.0` (the `netstandard2.0` asset group adds `System.Reflection.Emit.Lightweight` 4.7.0, which Meridian does not resolve). |
| Redistribution obligations | Since 2026-12-08 `QLNet.dll` ships with any host that includes `Meridian.Instruments`. The BSD-3 notice, conditions and disclaimer are reproduced in [`src/Meridian.Instruments/THIRD-PARTY-NOTICES.QLNet.txt`](../../src/Meridian.Instruments/THIRD-PARTY-NOTICES.QLNet.txt) (licence text fetched at the pinned commit), which is copied to the build output; installers and packaged distributions must keep it. The QLNet/contributor names may not be used to endorse Meridian. |
| Known restrictions | Double-precision arithmetic; a thread-static `Settings` evaluation date (`QlNetBondScheduleCheck` sets it to the settlement date for the duration of one synchronous check and restores the previous value; every QLNet call also passes settlement explicitly); QuantLib conventions that differ from Meridian's are listed below and must never be compared or substituted silently. |
| Upgrade procedure | 1) Read the upstream changelog between the pinned and target versions. 2) Update the single `PackageVersion` in `Directory.Packages.props` and the version/commit in this record and in `QLNetReference.Engine`. 3) Run both test projects' `IndependentVerification` suites and `QlNetBondPricingCheckTests` (its `Result_PinsEngineIdentityVersionAndMeridianModel` assertion must be updated deliberately), and refresh `THIRD-PARTY-NOTICES.QLNet.txt` from the new commit's `LICENSE`. 4) A new disagreement is a finding to investigate on **both** sides — never widen a tolerance to absorb it without recording why. |
| Regression tests | Runtime check: `tests/Meridian.Tests/FixedIncome/QlNetBondPricingCheckTests.cs` (all conventions and supported frequencies, closed-form anchor, 300-case seeded sweep, six injected discrepancies, unsupported/cancelled/boundary outcomes, engine-version pin) and `BondAnalyticsServiceTests.IndependentCheck.cs` (opt-in only, unchanged Meridian figures, unavailable/failed engine, blocked results). Schedule level: `tests/Meridian.Tests/FixedIncome/QlNetBondScheduleCheckTests.cs` (7 day counts × 4 frequencies × Level/DayCount cash basis, forward/backward stubs, yield and coupon extremes, published Excel YIELD example, zero-coupon closed forms, ten injected discrepancies, unsupported shapes, unavailable/throwing/cancelled engines, evaluation-date restoration). Differential suites: `tests/Meridian.Contracts.UnitTests/IndependentVerification/` (bond pricing, yield solve, DV01 semantics, day counts incl. ICMA, 30E/360 ISDA, Business/252) and `tests/Meridian.Backtesting.Tests/IndependentVerification/` (XIRR, Black-Scholes price/delta/vega, normal-CDF error budget, implied volatility). |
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
| 30/360 US bond basis (ISDA 2006 §4.16(f)); 30E/360; 30E/360 ISDA | `Thirty360.BondBasis`; `European`; `German` with the maturity as termination date | Mapped. QLNet's `USA` variant (SIFMA February month-end rules) is deliberately not used. |
| Macaulay duration | `Duration.Type.Simple` is the PV-weighted mean time; `Macaulay` requires compounding | The schedule check compares Meridian's Macaulay with QLNet's `Simple` duration, which is the same definition for every convention. |
| `BlackScholesCalculator.Ncdf` (Abramowitz & Stegun 26.2.17, max error 7.5e-8) | `CumulativeNormalDistribution` (near machine precision) | Price/delta tolerances are the 7.5e-8 budget propagated through the formula; the measured maximum error is asserted. |

## LEAN crypto fee schedules

Meridian carries modified portions of QuantConnect Corporation's 2014 Apache-2.0 source. Both ports target commit `58c3d0e53eae4e39b51afab36c58bba6a5fdd680`. PublicCryptoFeeSchedule retains the regular-member USD notional tiers. BinanceSpotFeeSchedule adapts the default maker/taker and received-asset calculations to an explicit spot currency pair. Each retains the upstream header and identifies Meridian's modifications. The LEAN runtime and transitive dependencies are absent from these ports. [Public source](https://github.com/QuantConnect/Lean/blob/58c3d0e53eae4e39b51afab36c58bba6a5fdd680/Common/Orders/Fees/PublicFeeModel.cs) · [Binance source](https://github.com/QuantConnect/Lean/blob/58c3d0e53eae4e39b51afab36c58bba6a5fdd680/Common/Orders/Fees/BinanceFeeModel.cs)

Retain the attribution, modification notices and license in source and distributed packages. Apache-2.0 includes a patent grant and termination conditions. Review the pinned upstream license, NOTICE if present, schedule terms and the changes to upstream fee tests at each upgrade. Update the component pin and rerun PublicCryptoFeeTests and BinanceSpotFeeTests, including boundary, precision, refusal and denomination checks. An independent reviewer should verify the published artifacts carry the notice and the operator-facing model assumptions still match the source. [Distributed license](../../src/Meridian.Backtesting/THIRD-PARTY-NOTICES.LEAN.txt)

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
