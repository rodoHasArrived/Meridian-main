# Open-source acquisition: floating-coupon verification — 2026-12-22

**Status:** delta assessment with one implemented batch; independent human review required

**Owner:** core-team. **Placement:** supporting, dated assessment. **Risk:** Level 2. **Evidence:** synthetic.

**Baseline:** `origin/main` at `7c90d53f624c00023857db9645b233c74bbe3861`; later merged with `7edaf39cf1ca7fecda6a6eebbf29b22ba7064600`.

## Summary

Meridian's opt-in QLNet check could rebuild fixed and zero-coupon bonds from their declared terms, but
returned `NotComparable` for every floating-rate bond. It now rebuilds floaters too, using coupon, cap/floor
and interpolation code already in the pinned QLNet 1.13.2 package. No dependency, licence, database or
authority boundary changes.

This is a delta, not a fresh survey. The [2026-12-20 assessment](open-source-acquisition-2026-12-20/README.md)
covers passes A–T with 73 component records and 57
[ranked opportunities](open-source-acquisition-2026-12-20/roadmap.md). It merged in #4485 while this work was
in progress. Repeating it two days later would add volume, not evidence. This run chose the
highest-ranked item not yet taken, inspected its exact upstream source, and checked the rest for drift.

## Selection

| Rank (2026-12-20) | Opportunity | Decision |
| --- | --- | --- |
| 1 | Expected-shortfall allocation with HiGHS (OP-ANA-01) | Already implemented (#4485) |
| 2 | **QLNet floating-coupon cross-check (OP-ANA-02)** | **Selected**: existing dependency, API and panel; explicit gap in source |
| 3 | Cash-aware discrete allocation (OP-ANA-05) | Next; extends the optimizer that #4485 just changed |
| 4 | Portfolio and accounting snapshots in DuckDB (VOP08) | Later; needs tenant and as-of scope decisions |
| 5 | QuickFIX/n TLS for drop copy (DATA-OP-10) | Later; needs a certificate policy |

The simpler alternative was hand-calculated examples only. Those are included as anchors, but cannot cover
day-count, stub, calendar and bound combinations or report on an operator's own bond.

## What was reused

All source is QLNet at `571d01e9ae72feb32f3ee4c4eeff184fa432c5b4`, BSD-3-Clause, used as an unmodified package.
The [component record](../reference/third-party-components.md#qlnet) holds provenance, notices and the upgrade procedure.

| Upstream source | Use |
| --- | --- |
| [`FloatingRateCoupon.cs`](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/src/QLNet/Cashflows/FloatingRateCoupon.cs) | Coupon rate, amount and accrual |
| [`CappedFlooredCoupon.cs`](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/src/QLNet/Cashflows/CappedFlooredCoupon.cs), [`CouponPricer.cs`](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/src/QLNet/Cashflows/CouponPricer.cs) | Cap/floor decomposition and pricing at zero normal volatility |
| `Linearinterpolation.cs`, `InterestRateIndex.cs` | Projected fixings; observed-versus-forecast dispatch |
| `Schedule`, `Bond`, `BondFunctions`, day counters | Already used by the fixed-rate check |

Meridian-authored code maps terms, guards evidence and compares results. Writing an independent floating
coupon, bound and pricing engine might take 3–8 engineer-weeks. That is the 2026-12-20 register's judgment, not a measurement.

## Upstream behaviour that shaped the design

1. **Silent forecast.** QLNet forecasts when a fixing dated on the evaluation date is missing. Meridian requires
   an observation, so the adapter refuses instead.
2. **Shared mutable state.** The public index constructor writes to `IndexManager`, a process-wide
   unsynchronized dictionary. The adapter does not use it, and a concurrency test covers this.
3. **Lognormal strikes.** The default caplet model fails when a cap is below the spread. Zero normal
   volatility gives intrinsic value for either sign.
4. **Rounding residue.** Zero-floored coupons can come out near −1e-18. Only amounts that round to zero at
   twelve decimals are dropped.

## Financial integrity

- The check runs after Meridian's figures are final and cannot change or block them.
- It receives raw evidence (declared units, spread, bounds, fixings and curve points), so it repeats unit
  conversion, reset resolution and interpolation rather than copying Meridian's answers.
- Index, spread and coupon rate are compared per reset. A wrong index hidden by a cap diverges even when all cash agrees.
- Missing, duplicate or ambiguous evidence returns `NotComparable` with a reason.
- Both engines share the fixings and curve. The result scope states that agreement does not validate them.

One contract inconsistency was found and left unchanged: `SecurityForwardCurvePoint` documents rates above 1
as percentages, while `bond-analytics-v3` always reads fractions. The check refuses such curves. Deciding on one rule is follow-up work.

## Limitations

- Unit gearing, reset at accrual start and simple coupons only, matching Meridian's v3 model. Lookbacks,
  compounded-in-arrears coupons, amortization and exercise are outside both.
- Long stubs, adjusted ICMA accruals and simple-yield coupon bonds stay `NotComparable`, as for fixed bonds.
- No optionality value: caps and floors are intrinsic on both sides.
- WPF does not show either independent check. This gap predates the change and belongs with `W8-WPF-PARITY-001`.
- No performance benchmark was run and no performance claim is made.

## Dependency drift review

Checked on 2026-12-22 against the public NuGet and PyPI indexes. This compares versions and declared licences
only; it is not a source or legal review.

- **Native packages at the latest stable listing:** Highs.Native 1.16.1, QuickFIXn.Core 1.14.1, MathNet.Numerics 5.0.0,
  Skender.Stock.Indicators 2.7.4, DuckDB.NET 2.0.1, Apache.Arrow 23.0.0 and FsCheck.Xunit 3.6.0.
- **QLNet:** 1.13.2 stays pinned. The index also returns 17.0.0, which the component record identifies as unlisted and unused.
- **Released since 2026-12-20:** CVXPY 1.10.0, MLflow 3.19.0, TigerBeetle client 0.18.2, PyArrow 27.0.0 and vn.py 4.6.0. None is a
  Meridian dependency. Recheck the inspected source before acting on those rows.
- **Licences:** declared metadata showed no conflict with the register's dispositions. FinancePy, cvxportfolio
  and Beancount remain GPL; python-fints and NautilusTrader remain LGPL. Rateslib and TA-Lib declare no licence in the fields read.

## Validation

See the pull request for exact commands and results. The suite is
[`QlNetFloatingBondScheduleCheckTests`](../../tests/Meridian.Tests/FixedIncome/QlNetFloatingBondScheduleCheckTests.cs),
with an HTTP test in `BondAnalyticsEndpointsTests` and a browser test beside the panel. An AI review of the
diff found two false refusals and one missing spread comparison; all three were fixed with regression tests.
That review is not independent human approval.

## Independent review requirements

A reviewer other than the author should confirm the cap-then-floor order, the zero-volatility treatment, the
reset-date rule, the 1e-11 rate tolerance, and the wording that limits what agreement means.

## Recommended next batches

1. OP-ANA-05: turn proposed weights into cash-aware whole quantities. Implemented later the same day as
   `WholeUnitAllocator`; see the [optimization module](../../src/Meridian.Optimization/README.md).
2. Settle the forward-curve unit rule described above.
3. Show both independent checks in WPF over the existing shared contract.
4. VOP01: shrink mixed ledger histories with FsCheck.
5. DATA-OP-10: QuickFIX/n TLS, once a certificate policy exists.
