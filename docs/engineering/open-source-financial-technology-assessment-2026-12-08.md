# Open-Source Financial Technology Assessment — 2026-12-08 addendum

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-08

This is a dated addendum to the
[2026-12-07 assessment](open-source-financial-technology-assessment-2026-12-07.md). Read that page
first: its 60+-candidate acquisition register, per-pass findings and 44-opportunity ranking still
apply and are **not** repeated here. This addendum records what changed, adds licence evidence
measured in this run, and documents the implementation batch stacked on top of the first one.
Roadmap registries (`docs/roadmap/data/*.yml`) remain authoritative for sequencing.

## 1. Executive summary

- **Baseline:** `origin/main` @ `410f98681f97c2b55c587e771705714108b4310b` (2026-12-08). This
  batch is stacked on the open branch `claude/confident-hypatia-7b6i8k` (PR #4060, QLNet
  differential test suites, commit `3304e2b3`).
- **Overlap found before implementation.** Three open PRs from the 2026-12-07 run already cover
  the top programmes: #4060 (QLNet differential verification, test-only), #4063 (HiGHS-backed
  governed optimisation, `src/Meridian.Optimization`), #4062 (LEAN fee schedules, isolated
  NautilusTrader worker, cross-engine reconciliation). Implementing a second optimiser,
  external-engine bridge or bond differential suite would duplicate them, so this run builds
  on #4060 instead.
- **Implemented (new):** an **operator-visible, opt-in independent pricing check**. The bond
  analytics API and browser panel can now re-derive dirty price, yield, Macaulay/modified
  duration, convexity and DV01 with QLNet on exactly the cash flows and year fractions Meridian
  priced. Each figure is shown beside Meridian's with its tolerance and an
  `Agreed` / `Diverged` / `NotComparable` / `Unavailable` outcome. This turns #4060's test-time
  evidence into run-time evidence for an individual security and date, without giving QLNet any
  authority.
- **Licence evidence measured this run:** licence files were fetched for 64 upstream repositories
  at their default-branch HEAD (§4). Findings that change earlier guidance: FinancePy and
  cvxportfolio are GPL-3.0, nautilus_trader is LGPL-3.0, StockSharp uses a custom licence, and
  Portfolio Performance is EPL-1.0. All of these stay reference-only or worker-only.

## 2. Overlap analysis (open PRs on 2026-12-08)

| PR | Scope | Effect on this run |
| --- | --- | --- |
| #4060 | QLNet 1.13.2 test-only differential suites (bond kernel, day counts, XIRR, Black-Scholes) + IV-solve fix; the 2026-12-07 assessment; `docs/reference/third-party-components.md` | **Built on.** Reuses its pin, provenance record and convention-boundary table; moves the pin out of the test group because a `src/` project now references it. |
| #4063 | `Meridian.Optimization` over HiGHS: minimum variance, cash-flow matching, solution verifier | Not touched. Optimisation opportunities O10/O11/O14 are in flight there. |
| #4062 | LEAN broker fees, NautilusTrader worker, cross-engine reconciliation | Not touched. Programme 12 and the external-engine work are in flight there. |
| #4042 | Trial-balance file exchange | Not touched. O30 (hledger/Beancount differential) should build on its `meridian.trial-balance v1` format. |

## 3. Opportunity delta

| Id | Opportunity | Status after this run |
| --- | --- | --- |
| O01 | QLNet differential verification of the bond kernel | Test-side in #4060; **runtime counterpart implemented here (O45).** |
| O04 | QLNet `FixedRateBond` end-to-end check through `BondAnalyticsService` | Partially addressed. The service now feeds QLNet its exact kernel inputs, but schedule, day-count and accrued derivation are still not re-derived by QLNet (next batch). |
| **O45 (new)** | Operator-visible independent check on bond analytics (API flag + browser panel) | **Newly implemented.** Weighted score 84 (reuse 5, value 4, correctness 5, strategic 3, architecture 5, maintenance 4, licence 5, readiness 5, performance 4). Simpler alternative: rely on CI-only differential tests. That alternative was rejected because CI cannot show an operator that *this* security on *this* date reproduces. |
| **O46 (new)** | Extend the same `I*IndependentCheck` seam to contractual cash-flow previews (`contractual-cashflow-v1`) and the cash-flow-scenario IRS method | Proposed. Wait until a second runtime check exists before generalising the contract. |
| **O47 (new)** | Retain independent-check outcomes in bond settlement-consideration receipts as review evidence | Proposed. Requires a receipt schema version bump and reviewer sign-off on tolerances. |

All other opportunity scores in the 2026-12-07 ranking stand unchanged. Scores are subjective
judgements, not measurements.

## 4. Licence evidence (measured 2026-12-08)

Each repository's licence file was fetched from `raw.githubusercontent.com/<repo>/HEAD/`. The
GitHub REST API refused out-of-scope repositories from this environment, so maintenance activity,
stars and archive state were **not** re-measured. This evidence covers the default-branch HEAD
on the fetch date. Before any adoption, re-verify the licence at the exact tag or commit being
incorporated.

| # | Repository | Licence (from fetched file) | File |
|---:|---|---|---|
| 1 | [amaggiulli/QLNet](https://github.com/amaggiulli/QLNet) | BSD-3-Clause | `LICENSE` |
| 2 | [lballabio/QuantLib](https://github.com/lballabio/QuantLib) | QuantLib licence (modified BSD) | `LICENSE.TXT` |
| 3 | [OpenGamma/Strata](https://github.com/OpenGamma/Strata) | Apache-2.0 | `LICENSE.txt` |
| 4 | [OpenSourceRisk/Engine](https://github.com/OpenSourceRisk/Engine) | ORE licence (modified BSD) | `license.txt` |
| 5 | [domokane/FinancePy](https://github.com/domokane/FinancePy) | GPL-3.0 | `LICENSE` |
| 6 | [finmath/finmath-lib](https://github.com/finmath/finmath-lib) | Apache-2.0 | `LICENSE.txt` |
| 7 | [actusfrf/actus-core](https://github.com/actusfrf/actus-core) | Not found at HEAD (re-verify) | `NOT FOUND` |
| 8 | [mathnet/mathnet-numerics](https://github.com/mathnet/mathnet-numerics) | MIT | `LICENSE.md` |
| 9 | [dcajasn/Riskfolio-Lib](https://github.com/dcajasn/Riskfolio-Lib) | BSD-3-Clause | `LICENSE.txt` |
| 10 | [robertmartin8/PyPortfolioOpt](https://github.com/robertmartin8/PyPortfolioOpt) | MIT | `LICENSE` |
| 11 | [skfolio/skfolio](https://github.com/skfolio/skfolio) | BSD-3-Clause | `LICENSE` |
| 12 | [cvxgrp/cvxportfolio](https://github.com/cvxgrp/cvxportfolio) | GPL-3.0 | `LICENSE` |
| 13 | [google/or-tools](https://github.com/google/or-tools) | Apache-2.0 | `LICENSE` |
| 14 | [ERGO-Code/HiGHS](https://github.com/ERGO-Code/HiGHS) | MIT | `LICENSE.txt` |
| 15 | [cvxpy/cvxpy](https://github.com/cvxpy/cvxpy) | Apache-2.0 | `LICENSE` |
| 16 | [osqp/osqp](https://github.com/osqp/osqp) | Apache-2.0 | `LICENSE` |
| 17 | [ranaroussi/quantstats](https://github.com/ranaroussi/quantstats) | Apache-2.0 | `LICENSE.txt` |
| 18 | [stefan-jansen/alphalens-reloaded](https://github.com/stefan-jansen/alphalens-reloaded) | Apache-2.0 | `LICENSE` |
| 19 | [connamara/quickfixn](https://github.com/connamara/quickfixn) | QuickFIX Software Licence 1.0 (BSD-style, attribution) | `LICENSE` |
| 20 | [ccxt/ccxt](https://github.com/ccxt/ccxt) | MIT | `LICENSE.txt` |
| 21 | [hummingbot/hummingbot](https://github.com/hummingbot/hummingbot) | Apache-2.0 | `LICENSE` |
| 22 | [StockSharp/StockSharp](https://github.com/StockSharp/StockSharp) | Custom StockSharp licence (review required) | `LICENSE` |
| 23 | [jjxtra/ExchangeSharp](https://github.com/jjxtra/ExchangeSharp) | MIT | `LICENSE.txt` |
| 24 | [ib-api-reloaded/ib_async](https://github.com/ib-api-reloaded/ib_async) | BSD-2-Clause | `LICENSE` |
| 25 | [JKorf/CryptoExchange.Net](https://github.com/JKorf/CryptoExchange.Net) | MIT | `LICENSE` |
| 26 | [vnpy/vnpy](https://github.com/vnpy/vnpy) | MIT | `LICENSE` |
| 27 | [raphaelm/python-fints](https://github.com/raphaelm/python-fints) | LGPL-3.0 | `LICENSE.txt` |
| 28 | [libofx/libofx](https://github.com/libofx/libofx) | GPL-2.0 | `COPYING` |
| 29 | [tigerbeetle/tigerbeetle](https://github.com/tigerbeetle/tigerbeetle) | Apache-2.0 | `LICENSE` |
| 30 | [formancehq/ledger](https://github.com/formancehq/ledger) | MIT | `LICENSE` |
| 31 | [beancount/beancount](https://github.com/beancount/beancount) | GPL-2.0 | `COPYING` |
| 32 | [simonmichael/hledger](https://github.com/simonmichael/hledger) | GPL-3.0 | `LICENSE` |
| 33 | [ledger/ledger](https://github.com/ledger/ledger) | BSD-3-Clause-style | `LICENSE.md` |
| 34 | [portfolio-performance/portfolio](https://github.com/portfolio-performance/portfolio) | EPL-1.0 | `LICENSE` |
| 35 | [apache/fineract](https://github.com/apache/fineract) | Apache-2.0 (LICENSE_SOURCE) | `NOT FOUND` |
| 36 | [Gnucash/gnucash](https://github.com/Gnucash/gnucash) | GPL family (mixed, see LICENSE) | `LICENSE` |
| 37 | [frappe/erpnext](https://github.com/frappe/erpnext) | GPL-3.0 | `license.txt` |
| 38 | [actualbudget/actual](https://github.com/actualbudget/actual) | MIT | `LICENSE.txt` |
| 39 | [OpenBB-finance/OpenBB](https://github.com/OpenBB-finance/OpenBB) | Apache-2.0 (file states "all files") | `LICENSE` |
| 40 | [dgunning/edgartools](https://github.com/dgunning/edgartools) | MIT | `LICENSE.txt` |
| 41 | [Arelle/Arelle](https://github.com/Arelle/Arelle) | Apache-2.0 | `LICENSE.md` |
| 42 | [gerrymanoim/exchange_calendars](https://github.com/gerrymanoim/exchange_calendars) | Apache-2.0 | `LICENSE` |
| 43 | [rsheftel/pandas_market_calendars](https://github.com/rsheftel/pandas_market_calendars) | MIT | `LICENSE` |
| 44 | [TA-Lib/ta-lib](https://github.com/TA-Lib/ta-lib) | BSD-3-Clause-style | `LICENSE` |
| 45 | [DaveSkender/Stock.Indicators](https://github.com/DaveSkender/Stock.Indicators) | Apache-2.0 | `LICENSE` |
| 46 | [OpenFIGI/api-examples](https://github.com/OpenFIGI/api-examples) | Apache-2.0 | `LICENSE` |
| 47 | [khaeru/sdmx](https://github.com/khaeru/sdmx) | Apache-2.0 | `LICENSE` |
| 48 | [mortada/fredapi](https://github.com/mortada/fredapi) | Apache-2.0 | `LICENSE` |
| 49 | [Giorgi/DuckDB.NET](https://github.com/Giorgi/DuckDB.NET) | MIT | `LICENSE.md` |
| 50 | [apache/arrow](https://github.com/apache/arrow) | Apache-2.0 | `LICENSE.txt` |
| 51 | [questdb/questdb](https://github.com/questdb/questdb) | Apache-2.0 | `LICENSE.txt` |
| 52 | [microsoft/qlib](https://github.com/microsoft/qlib) | MIT | `LICENSE` |
| 53 | [dotnet/machinelearning](https://github.com/dotnet/machinelearning) | MIT | `LICENSE` |
| 54 | [optuna/optuna](https://github.com/optuna/optuna) | MIT | `LICENSE` |
| 55 | [mlflow/mlflow](https://github.com/mlflow/mlflow) | Apache-2.0 | `LICENSE.txt` |
| 56 | [nkaz001/hftbacktest](https://github.com/nkaz001/hftbacktest) | MIT | `LICENSE` |
| 57 | [fscheck/FsCheck](https://github.com/fscheck/FsCheck) | BSD-3-Clause | `License.txt` |
| 58 | [microsoft/coyote](https://github.com/microsoft/coyote) | MIT | `LICENSE` |
| 59 | [QuantConnect/Lean](https://github.com/QuantConnect/Lean) | Apache-2.0 | `LICENSE` |
| 60 | [nautechsystems/nautilus_trader](https://github.com/nautechsystems/nautilus_trader) | LGPL-3.0 | `LICENSE` |
| 61 | [NodaTime/NodaTime](https://github.com/NodaTime/NodaTime) | Apache-2.0 | `LICENSE.txt` |
| 62 | [aloneguid/parquet-dotnet](https://github.com/aloneguid/parquet-dotnet) | Not found at HEAD (package metadata: MIT; re-verify) | `NOT FOUND` |
| 63 | [ranaroussi/yfinance](https://github.com/ranaroussi/yfinance) | Apache-2.0 | `LICENSE.txt` |
| 64 | [pmorissette/ffn](https://github.com/pmorissette/ffn) | MIT | `LICENSE` |

## 5. Selected batch: architecture decisions

1. **Contract.** `IBondPricingIndependentCheck` and its result DTOs live in
   `Meridian.Contracts.FixedIncome` (`BondPricingIndependentCheck.cs`). The interface states that
   implementations return typed outcomes and never throw for unsupported inputs. There is no
   generic "external engine" framework. One concrete need does not justify one (brief §12).
2. **Engine.** `Meridian.Instruments.FixedIncome.Verification.QlNetBondPricingCheck` is the only
   file that touches QLNet types. It uses the following QLNet components:
   - `InterestRate(...).discountFactor(t)` for discounting, with `Simple`, or `Compounded` at
     1/2/3/4/6/12 periods per year (`Actual365Fixed` is only a placeholder because times are
     passed directly);
   - `Brent` from `QLNet.Math.Solvers1D`, at accuracy 1e-13, for the yield solve;
   - `ISolver1d` for the objective.

   Duration and convexity use five-point central finite differences of the QLNet price. Meridian
   uses closed-form sensitivities, so neither the arithmetic nor the numerical method is shared.
3. **Opt-in, additive, non-blocking.** `BondAnalyticsRequest.IncludeIndependentCheck` (query
   `independentCheck=true`) is the only trigger. `BondAnalyticsResult.IndependentCheck` is
   JSON-omitted when null, so retained/golden outputs are byte-identical when the flag is absent.
   An unregistered engine yields `Unavailable`, and so does an engine exception. Neither
   alters or blocks the Meridian figures, and blocked results are never checked.
4. **Authority boundary.** The check is advisory. Its `scope` text states that it grants no
   valuation, posting or trading authority. Every result carries the engine identity, the
   assembly informational version (version-drift evidence) and the Meridian kernel version
   (`bond-pricing-math-v1`).
5. **Why reuse instead of a second in-house implementation.** A second Meridian-written pricer
   would share the authors' convention assumptions. QLNet's compounding rules and Brent solver have
   been exercised across the QuantLib/QLNet user base for more than 15 years. Avoided work: a
   second compounding/discount implementation, a bracketed root finder with convergence
   diagnostics, and their test fixtures. Rough estimate: 3–5 engineer-days. This is a judgement,
   not a measurement.

## 6. Financial integrity implications

- **Scope is the pricing kernel only.** QLNet receives Meridian's own `TimeInYears` values.
  Schedules, business-day adjustment, day counts and accrued interest are **not** independently
  re-derived. The UI and API scope text say so. An `Agreed` status does not certify those layers.
- **Precision.** Both engines use binary floating point for powers. Meridian rounds to 12
  decimals; the independent values are rounded the same way before comparison. Tolerances:
  - dirty price: 1e-6 per 100 face;
  - yield: 1e-10;
  - durations: 1e-6 years;
  - convexity: 1e-5 relative;
  - DV01: 1e-8 per 100 face.

  The first sweep with 3-point differences produced 10 false divergences on 30–40-year
  low-yield bonds. The fix was a more accurate stencil (5-point), **not** wider tolerances.
- **Unsupported is explicit.** 5, 7–11 or more than 12 periods per year have no QLNet `Frequency`,
  so the result is `NotComparable`. Invalid flows and yields at the compounding boundary also
  return `NotComparable`. Cancellation and a missing or failed engine return `Unavailable`. None of
  these is reported as agreement.
- **Simple convention.** Per-flow `1/(1+y·t)` is reproduced through `InterestRate.discountFactor`.
  #4060's note that `CashFlows.npv` chains simple discounting does not apply, because this check
  discounts each flow from settlement.

## 7. Regression coverage added

| Test | Scenario family (brief §15) |
| --- | --- |
| `QlNetBondPricingCheckTests.ThirtyYearCouponBond_AgreesWithQlNetOnEveryMeasure` (10 cases: all conventions, frequencies 1/2/3/4/6/12, negative/zero rates, stub first period) | 1, 8 |
| `…QlNetItself_ReproducesClosedFormZeroCoupon` (QLNet checked against hand-derived closed forms) | 1 |
| `…SeededSyntheticBondSweep_AllAgree` (seed 20261208, 300 bonds, up to 40y monthly, coupon down to 1e-6) | 8, 10 |
| `…InjectedDiscrepancy_IsDetectedAndNamed` (6 measures perturbed by ≈1e-4 or less) | 5-style discrepancy detection |
| `…UnsupportedCompoundingFrequency…`, `…InvalidFlowsAndCompoundingBoundary…`, `…CancelledCheck_IsUnavailable` | 7, 8 |
| `…Result_PinsEngineIdentityVersionAndMeridianModel` | 9 |
| `BondAnalyticsServiceTests.IndependentCheck_*` (5 tests: omitted unless requested; agrees on Microsoft's published YIELD example; unregistered engine; failing engine with unchanged figures; blocked results skipped) | 7, end-to-end |
| `bond-analytics-panel.test.tsx` "requests the independent check only when opted in…" | User-facing acceptance |

## 8. Validation results

All of the following ran on the branch stacked on #4060 (Linux, .NET SDK 10.0.100).

- **Executed and passed:**
  - `dotnet test tests/Meridian.Tests` filtered to `Meridian.Tests.FixedIncome`,
    `BondAnalyticsEndpointsTests` and `FixedIncomeHttpPrecisionTests`: 632/632. This includes 23
    `QlNetBondPricingCheckTests` cases, 5 service and 1 endpoint independent-check tests, and the
    unchanged `BondAnalyticsVersionGoldenTests`.
  - `dotnet test tests/Meridian.Contracts.UnitTests`: 642/642, including #4060's QLNet
    differential suites.
  - Browser: `vitest` component suites 8185/8185 tests, with `tsc --noEmit` and `eslint` clean on
    the touched files.
  - `dotnet format whitespace --verify-no-changes` on the touched C# files.
  - `buildctl.py regen --fix` converged. The optional Docker-based UML render was unavailable.
- **Executed and failed:** none attributable to this change. A bare `vitest run` also picked up 8
  `scripts/*.test.mjs` node:test files that the repository's `npm test` runner does not load. They
  reported 0 tests and are not counted.
- **Not run:**
  - `Meridian.Ui.Tests`: it has no bond-analytics tests; endpoint coverage lives in
    `Meridian.Tests`.
  - WPF tests: Windows-only.
  - PostgreSQL and integration lanes, Golden Path, full `bash scripts/ci.sh`, and dependency
    vulnerability scans. GitHub `quality-gate` is authoritative.

**Performance (measured, one 4-vCPU container, `dotnet fsi`, Release assemblies).** For a 30-year
semiannual bond (60 flows), the check took **0.158 ms** per call against 0.0067 ms for Meridian's
own price, and allocated about 180 KB per call. The cost is paid only when requested. It is a
single-machine microbenchmark and does not include HTTP overhead.

## 9. Known limitations

- The check does not cover schedule, day-count or accrued derivation (O04 remainder).
- Floating-rate results (`bond-analytics-v3`) are checked on projected flows. The forward-curve
  projection itself is not re-derived.
- Exercise and yield-to-worst scenarios are not checked.
- **WPF parity gap:** `WorkstationBondAnalyticsApiClient` and `BondAnalyticsViewModel` do not yet
  send `independentCheck=true` or render the section. The shared API seam is ready for them to
  consume (`W8-WPF-PARITY-001`).
- `QLNet.dll` (7 MB) now ships with hosts that include `Meridian.Instruments`.

## 10. Rejected alternatives

- **New Meridian-written second pricer:** it would share convention assumptions; rejected.
- **Python worker over QuantLib-Python:** adds a runtime and worker lifecycle for a capability that
  a native BSD-licensed C# package already provides; rejected for this scope.
- **Separate `Meridian.Instruments.QLNet` assembly:** adds solution, project-map and generated-doc
  plumbing for one file with no transitive dependencies. Rejected for now. Revisit if a second
  QLNet-backed check lands (O46).
- **Always-on check:** it would change retained JSON outputs and add 0.16 ms per request; rejected
  in favour of opt-in.

## 11. Independent review requirements (Level 2)

- Review the tolerances and the finite-difference method in `QlNetBondPricingCheck` by someone
  other than the author before `Agreed` is cited as evidence in any review pack.
- Re-review the BSD-3 notice placement (`THIRD-PARTY-NOTICES.QLNet.txt`) before the first
  packaged release that includes it.
- Merge #4060 first. This branch is stacked on it.

## 12. Recommended subsequent batches

1. **O04 remainder:** QLNet `FixedRateBond` with mapped schedules and day counts, as a second
   check level (`Schedule`) behind the same flag, so that accrued interest and year fractions are
   also re-derived.
2. **O46:** the same seam for contractual cash-flow previews and the IRS scenario method, then
   decide whether the contract should generalise.
3. **O47:** retain check outcomes in settlement-consideration receipts.
4. Continue with 2026-12-07 batches 2–5 (metric parity + FsCheck ledger properties, ALFRED/XBRL,
   QuickFIX/n drop-copy) once #4062/#4063 land.
