# Open-Source Financial Technology Assessment — 2026-12-08 schedule-level addendum

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-08

This is the third dated record of the open-source financial technology acquisition programme. Read
the [2026-12-07 assessment](open-source-financial-technology-assessment-2026-12-07.md) for the
60+-candidate acquisition register, the per-pass findings (A–T) and the 44-opportunity ranking,
and the [2026-12-08 addendum](open-source-financial-technology-assessment-2026-12-08.md) for the
measured licence evidence of 64 upstream repositories and the runtime pricing check. Neither is
repeated here. Roadmap registries (`docs/roadmap/data/*.yml`) remain authoritative for sequencing.

## 1. Executive summary

- **Baseline:** `origin/main` @ `83fe28830741a2997e8f9631fea530e15f2a3f44` (2026-12-08). This batch
  is stacked on `claude/confident-hypatia-dokv7s` @ `f7faa748` (PR #4078), itself stacked on
  `claude/confident-hypatia-7b6i8k` (PR #4060).
- **Overlap check before implementation.** The first design for this run, a QLNet bond verification
  service, turned out to duplicate the open PRs #4060 (QLNet differential suites) and #4078
  (runtime pricing check). It was abandoned. This run implements the **first recommended
  subsequent batch** of the #4078 addendum: "O04 remainder: QLNet `FixedRateBond` with mapped
  schedules and day counts, as a second check level behind the same flag."
- **Implemented (new):** `QlNetBondScheduleCheck`, a schedule-level independent check. When
  `independentCheck=true` is requested, it rebuilds a fixed-rate or zero-coupon bond from its
  **declared** Security Master terms with QLNet. QLNet generates its own coupon schedule, coupon
  amounts, accrued interest and discount times. The check then compares those, plus clean and
  dirty price, the yield re-solved from Meridian's clean price, Macaulay and modified duration,
  convexity and DV01, against Meridian's figures. The result is returned as
  `independentScheduleCheck` beside the unchanged Meridian result and shown in the browser bond
  analytics panel with a per-payment-date table.
- **Finding worth recording.** A naive mapping to QLNet's Actual/Actual (ISMA) discounting moves the
  published Microsoft Excel `YIELD` example by **2.6 bp** (6.5027% against the published 6.5000%).
  The reason is that Meridian's nominal periodic yield counts a partial coupon period as its
  *declared day-count* share of the period. For 30/360 bonds, that share differs from the
  actual-day share. The check expresses Meridian's convention through QLNet's day-counter
  extension point, without copying Meridian arithmetic (§4). With that in place it reproduces the
  published 6.5% from the declared terms.

## 2. Repository baseline and overlap (2026-12-08)

| PR | Scope | Effect on this run |
| --- | --- | --- |
| #4060 | QLNet 1.13.2 test-side differential suites; 2026-12-07 assessment; third-party record | Built on (transitively). |
| #4078 | Opt-in runtime pricing check (`IBondPricingIndependentCheck`) on Meridian's own flows; browser panel | **Built on directly.** Reuses the flag, the status vocabulary, the engine-version resolution and the panel. |
| #4063 | HiGHS optimisation (`Meridian.Optimization`) | Not touched (Program 3). |
| #4062 / #4075 | LEAN fees, NautilusTrader worker, cross-engine reconciliation, limit orders | Not touched (Programs 5 and 12, external engines). |
| #4042 | Trial-balance file exchange | Not touched. The hledger/Beancount differential (O30) should build on it. |
| #4077 | Provider-reported securities borrow | Not touched. |

## 3. Opportunity delta

| Id | Opportunity | Status after this run |
| --- | --- | --- |
| O04 | QLNet `FixedRateBond` end-to-end check through `BondAnalyticsService` | **Newly implemented** for fixed and zero-coupon bonds on unadjusted declared schedules (forward/backward generation, explicit first/last regular dates, anchor-day and month-end rolls), with 7 day counts × 6 frequencies × Level/DayCount cash basis. |
| O48 (new) | Business-day adjusted and lagged schedules in the schedule check (map Meridian calendars to QLNet `Calendar` via a custom holiday set) | Proposed. Today these are reported `NotComparable`. Meridian's calendar content hashes would need to flow into the check's evidence. |
| O49 (new) | Callable/putable exercise scenarios and yield to worst via QLNet `CallableFixedRateBond` with a zero-volatility model, or per-exercise `FixedRateBond` truncation | Proposed. Today only maturity metrics are compared, and the scope text says so. |
| O50 (new) | Use the schedule check as a Security Master write-time advisory (show divergence before a terms version is activated) | Proposed. Requires review of tolerances and of the authority wording. It must stay advisory. |

Scores remain subjective judgements. O04 scored 80 in the 2026-12-07 ranking, and nothing measured
in this run changes that.

## 4. Selected batch: architecture decisions

1. **Same opt-in seam, second level.** A new `IBondScheduleIndependentCheck` contract (in
   `Meridian.Contracts.FixedIncome`) sits beside `IBondPricingIndependentCheck`. It reuses
   `BondPricingIndependentCheckStatus` (`Agreed` / `Diverged` / `NotComparable` /
   `Unavailable`) and `BondPricingMeasureComparison`. `BondAnalyticsService` runs it only when
   `IncludeIndependentCheck` is set and the result is unblocked. The JSON property is omitted
   otherwise, so the retained output and golden fixtures do not change.
2. **Declared terms in, not generated periods.** The input carries issue, maturity, settlement,
   coupon rate, coupon cash basis, the declared `ScheduleSpec` and the day-count enum. It does not
   carry Meridian's `ScheduleGenerator` periods. QLNet's `Schedule` generates the dates, so a
   schedule-kernel defect surfaces as a payment-date mismatch.
3. **Convention alignment through a QLNet extension point.** `CouponPeriodRatioDayCounter`
   subclasses QLNet's `DayCounter`/`DayCounterImpl` and returns
   `dc(d1, d2) / dc(refStart, refEnd) / f`, using QLNet's own day counter and the reference period
   QLNet's coupon supplies. It is used (a) for discounting under `NominalPeriodic`, and (b) as the
   accrual counter for `Level` coupon cash, where a regular period pays exactly coupon / f. Every
   other number (dates, coupon amounts for `DayCount` bonds, accrual, stepwise discounting, root
   finding, durations, convexity) is QLNet's own.
4. **Explicit unsupported outcomes.** The check returns `NotComparable` with a reason for:
   business-day adjustments, payment lags, long stubs, IMM or non-anchor rolls, compounded
   month-end anchors, Business/252, NL/365, Actual/365.25, simple-yield coupon bonds, and floating
   bonds. QLNet exceptions are caught and reported as `NotComparable`. A thrown or missing engine
   is reported as `Unavailable`. Neither ever blocks or alters the Meridian result.
5. **Thread safety.** QLNet's evaluation date is thread-static. The check sets it for one
   synchronous call, passes settlement explicitly everywhere, and restores the previous value in
   `finally`.
6. **No new package.** QLNet 1.13.2 is already pinned by #4060/#4078. The listed 17.0.0 package is
   unlisted and was not used.

### Day-count mapping (ISDA 2006 §4.16 → QLNet)

| Meridian | QLNet |
| --- | --- |
| `Thirty360` (US bond basis, §4.16(f)) | `Thirty360(BondBasis)` (not the SIFMA `USA` variant) |
| `ThirtyE360` (§4.16(g)) | `Thirty360(European)` |
| `ThirtyE360Isda` (§4.16(h)) | `Thirty360(German, maturity)` |
| `Actual360` | `Actual360` |
| `Actual365` | `Actual365Fixed` |
| `ActualActualIsda` | `ActualActual(ISDA)` |
| `ActualActualIcma` | `ActualActual(ISMA, schedule)` |
| `Business252`, `Nl365`, `Actual36525` | not mapped → `NotComparable` |

## 5. Source-code reuse and engineering avoided

| Reused QLNet 1.13.2 component (commit `571d01e9`) | Used for |
| --- | --- |
| `Schedule` (forward/backward `DateGeneration.Rule`, `firstDate`, `nextToLastDate`, `endOfMonth`) | Independent coupon date generation, including stubs |
| `FixedRateBond`, `FixedRateLeg`, `FixedRateCoupon`, `ZeroCouponBond` | Coupon amounts, redemption, accrued interest |
| `Thirty360`, `Actual360`, `Actual365Fixed`, `ActualActual` | Day-count fractions |
| `CashFlows` stepwise discounting, `BondFunctions.dirtyPrice/cleanPrice/yield/duration/convexity` | Prices, yield solve, risk measures |

The engineering avoided is an **estimate, not a measurement**. Writing an equally independent
second implementation inside Meridian would need a schedule generator with stub rules, seven day
counters, a coupon/accrual engine, stepwise discounting and a bracketing yield solver, all written
by someone other than the author of the Meridian kernel so that it stays independent. That is
roughly 3–5 engineer-weeks, judged from the size of Meridian's own `ScheduleGenerator`,
`DayCountConventions` and `BondContractualEconomics` (several thousand lines with tests). The
integration code here is one ~370-line file plus a ~90-line contract.

## 6. Financial integrity implications

- Meridian remains authoritative. The check produces observations only. Its scope text says it
  grants no valuation, posting or trading authority, and it is never persisted into receipts.
- Missing-versus-zero is preserved. A payment date present on one side only is reported with
  `null` values on the other side, never as zero, and never matches.
- Binary floating point is explicit. QLNet values are rounded to 12 decimals before comparison,
  and every tolerance is stated per measure: cash flows and accrued 1e-9 per 100; prices 1e-6;
  re-solved yield 1e-9; durations 1e-6 years; convexity 1e-5 relative; DV01 1e-8. The tolerances
  are deliberately tight enough that a one-millionth-of-a-point coupon error (1e-6 per 100) is
  detected (test `InjectedCouponAmountError_IsDetectedOnThatDateOnly`).
- Version drift: `engineVersion` carries the QLNet informational version including its commit
  (`1.13.2+571d01e9…`). The matrix test asserts the `1.13.2` prefix, so a package bump fails
  until it is reviewed deliberately.

## 7. Regression coverage added

`tests/Meridian.Tests/FixedIncome/QlNetBondScheduleCheckTests.cs` (synthetic fixtures; expectations
come from QLNet, closed forms or published examples, never from Meridian's own output):

| Scenario family | Tests |
| --- | --- |
| Fixed-income correctness (Scenario 1) | 56-case matrix: 7 day counts × annual/semiannual/quarterly/monthly × Level/DayCount; forward and backward short stubs; published Excel `YIELD` example reproduced from declared terms (accrued 1.4375, yield 6.5%, 18 payments); zero-coupon closed forms (annual effective and simple). |
| Precision (Scenario 8) | Yields −0.5%, 0%, 1e-6 and 18%; coupons 1e-6%, 0% and 15%. |
| Discrepancy detection (Scenario 5) | Ten injected errors: accrued +0.01; one coupon +1e-6; duplicated payment; missing payment plus shifted date; dirty, clean, modified duration, convexity and DV01 perturbations; coupon-rate perturbation. Each must be `Diverged` and must name what differs. |
| Unavailability (Scenario 7) | No engine registered; throwing engine; cancelled token; blocked result; unsupported adjusted, lagged, long-stub, simple-yield and unmapped day-count shapes. All leave the Meridian figures unchanged. |
| Version drift and reproducibility (Scenarios 9 and 10) | Engine-version pin; repeated checks are identical; QLNet's thread-static evaluation date is restored. |

Two existing #4078 tests were updated so that "Meridian figures unchanged" also excludes the new
property. The browser panel test adds a diverged schedule check case that lists only the
differing payment dates.

## 8. Validation results

See the PR description for exact commands. Measured in this run:

- `dotnet build tests/Meridian.Tests -c Release`: succeeded with no new warnings in the touched files.
- `dotnet test tests/Meridian.Tests --filter` (QlNetBondScheduleCheckTests, BondAnalyticsServiceTests,
  QlNetBondPricingCheckTests, BondAnalyticsEndpointsTests, BondAnalyticsFloatingTests,
  BondAnalyticsVersionGoldenTests, BondConsistencyTests): **215 passed, 0 failed**.
- The first run failed one case (yield exactly 0%). QLNet's bracketing cannot start from a zero
  guess. The guess is now seeded at 1% near zero. It only seeds the search.
- Browser: `vitest bond-analytics-panel.test.tsx` 21 passed; `tsc --noEmit` clean; eslint clean on
  the touched files.
- `dotnet format whitespace --verify-no-changes` clean on the touched C# paths.
- **Not run:** the full `bash scripts/ci.sh`, WPF tests (no WPF change), PostgreSQL integration
  tests (no schema change), and a performance benchmark. The 215-test filtered run took about
  2 s including the 56-case matrix. That is an upper bound, not a benchmark.

## 9. Known limitations

- Unadjusted schedules only. Most real corporate and government bonds declare business-day
  adjustment, so for them the check will currently report `NotComparable` (O48).
- Exercise scenarios and yield to worst are not re-derived (O49).
- Floating-rate bonds are out of scope at this level. Their projections depend on retained
  fixings and curves.
- Coupon cash basis `Level` relies on the coupon-period-ratio convention. A defect shared between
  that convention statement and Meridian's would not be detected. The `DayCount` basis cases do not
  depend on it.
- The check is synchronous and in-process (QLNet is managed code). A pathological input that
  makes QLNet slow is bounded only by QLNet's own iteration limits (500 for the yield solve).

## 10. Rejected alternatives

| Alternative | Reason rejected |
| --- | --- |
| New `BondIndependentVerificationService` and endpoint (this run's first design) | Duplicated #4078's flag, contract and panel. |
| Plain QLNet `ActualActual(ISMA)` discounting | Measurably different convention (2.6 bp on the Excel example for 30/360 bonds). It would report false divergence. |
| Feeding Meridian's generated periods to QLNet | Would not test the schedule kernel, which is the point of O04. |
| QLNet 17.0.0 | Unlisted on NuGet. Not a reviewed release. |
| Port QuantLib schedule code into Meridian | Copying code is not independent verification, and it would add a second authoritative kernel. |

## 11. Independent review requirements (Level 2)

- Before `Agreed` is cited as evidence, someone other than the author must review the day-count
  mapping table, `CouponPeriodRatioDayCounter` and the tolerances in `QlNetBondScheduleCheck`.
- Merge order: #4060, then #4078, then this PR.
- Re-confirm the BSD-3 notice placement before the first packaged release (unchanged from #4078).

## 12. Recommended subsequent batches

1. **O48:** map Meridian business-day calendars into QLNet for adjusted and lagged schedules.
2. **O49:** exercise scenarios and yield to worst.
3. **O46/O47** from the #4078 addendum: the same seam for contractual cash-flow previews, then
   retain check outcomes in settlement-consideration receipts.
4. The 2026-12-07 batches 2–5 (metric parity and FsCheck ledger properties, ALFRED/XBRL,
   QuickFIX/n drop-copy), once #4062/#4063 land.
