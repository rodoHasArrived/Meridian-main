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
| Integration mechanism | **Test-only independent verification engine.** `PackageReference` in `tests/Meridian.Contracts.UnitTests` and `tests/Meridian.Backtesting.Tests`; no `src/` project references it, so it is not shipped with any Meridian deliverable. |
| Transitive dependencies | None for `net10.0` (the `netstandard2.0` asset group adds `System.Reflection.Emit.Lightweight` 4.7.0, which Meridian does not resolve). |
| Redistribution obligations | None today (not redistributed). If QLNet is ever shipped in a `src/` project, the BSD-3 notice and disclaimer must be reproduced in the distribution's third-party notices, and the QLNet/contributor names may not be used to endorse Meridian. |
| Known restrictions | Double-precision arithmetic; a process-global `Settings` evaluation date (all calls here pass explicit settlement/NPV dates so it is never read); QuantLib conventions that differ from Meridian's are listed below and must never be compared or substituted silently. |
| Upgrade procedure | 1) Read the upstream changelog between the pinned and target versions. 2) Update the single `PackageVersion` in `Directory.Packages.props` and the version/commit in this record and in `QLNetReference.Engine`. 3) Run both test projects' `IndependentVerification` suites. 4) A new disagreement is a finding to investigate on **both** sides — never widen a tolerance to absorb it without recording why. |
| Regression tests | `tests/Meridian.Contracts.UnitTests/IndependentVerification/` (bond pricing, yield solve, DV01 semantics, day counts incl. ICMA, 30E/360 ISDA, Business/252) and `tests/Meridian.Backtesting.Tests/IndependentVerification/` (XIRR, Black-Scholes price/delta/vega, normal-CDF error budget, implied volatility). |
| Independent review | Financially consequential (Level 2): the tolerances and convention mappings in `QLNetReference` need review by someone other than the author before the suite is treated as certification evidence. |

### Convention boundaries recorded by the suites

| Meridian definition | QLNet behaviour | Treatment |
| --- | --- | --- |
| `BondYieldConvention.Simple` discounts every flow from settlement: `1 / (1 + y·t)` | `CashFlows.npv(leg, InterestRate{Simple})` chains simple discounting coupon-to-coupon | Compared only for single-flow instruments; the adapter returns no equivalent for multi-flow legs. |
| `BondPriceMeasures.Dv01` = modified duration × dirty price × 1 bp (first order, positive) | `CashFlows.basisPointValue` is signed and adds `0.5 · (convexity / 100) · P · (1bp)²` | Different measures; DV01 is compared with QLNet's first-order product, and the test pins the upstream formula so a consumer cannot mistake one for the other. |
| Macaulay duration for any convention | QLNet requires compounded rates for Macaulay | Macaulay is compared for compounded conventions only. |
| `BlackScholesCalculator.Ncdf` (Abramowitz & Stegun 26.2.17, max error 7.5e-8) | `CumulativeNormalDistribution` (near machine precision) | Price/delta tolerances are the 7.5e-8 budget propagated through the formula; the measured maximum error is asserted. |
