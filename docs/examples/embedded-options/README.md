# Embedded-option research

Issuers call bonds, borrowers prepay loans and investors put bonds back when it pays them to. Use this
study to ask whether a higher yield is a better investment or only payment for a right you have sold.
The entry point is [EmbeddedOptionStrategy.Evaluate](../../../src/Meridian.Backtesting/EmbeddedOptions/EmbeddedOptionStrategy.cs).
The example needs .NET 10 and no credentials.

The [contractual income study](../contractual-income/README.md) asks what happens if *you* choose a call
date. Here the owner of each right decides, separately on every rate path.

## Run it

From the repository root:

```sh
dotnet run -c Release --file docs/examples/embedded-options/Study.cs -- --compare
dotnet run -c Release --file docs/examples/embedded-options/Study.cs -- --example > study.json
dotnet run -c Release --file docs/examples/embedded-options/Study.cs -- study.json
```

`--compare` prints the tables below. All inputs are synthetic: a flat 4% curve, 100 bp volatility, a
two-year horizon and 10,000 of equity. Each instrument has 1,000 principal and matures in seven years.

| Instrument | Terms that differ | Cost | Spread to maturity | Spread to worst | OAS | Duration to maturity | Option-adjusted duration |
|---|---|---:|---:|---:|---:|---:|---:|
| Callable | 6%, par call after year 1, 30 days' notice | 985 | 217 | 217 | 156 | 5.81 | 3.11 |
| Loan | 6.2%, prepayable with a 1% penalty | 1,000 | 215 | 215 | 157 | 5.73 | 2.91 |
| Bullet | 6% | 1,000 | 191 | 191 | 191 | 5.82 | 5.82 |
| Putable | 6%, par put at 18 months | 1,015 | 165 | 165 | 204 | 5.83 | 3.46 |
| Convertible | Conversion right | 900 | Refused | | | | |

Both unadjusted spreads rank the callable bond first. After valuing the rights, it falls to last.

| Objective | Hedge | Held | Rates flat | Down 150 bp | Up 200 bp |
|---|---|---|---:|---:|---:|
| SpreadToMaturity or SpreadToWorst | None | 10 Callable | 13.11% | 10.35% | 6.93% |
| OptionAdjustedSpread or LowestPathReturn | None | 9 Putable | 9.62% | 15.96% | 10.72% |
| SpreadToMaturity | ToMaturity | 10 Callable | 13.20% | 3.87% | 14.99% |
| SpreadToMaturity | OptionAdjusted | 10 Callable | 13.16% | 6.88% | 11.24% |

- The callable bond earns most if nothing moves. When rates fall it is redeemed and the gain goes to the issuer.
- A hedge sized to maturity is too large for a bond that will be called. It costs three percentage points more when
  rates fall, and gains when they rise. That is a rate position, not a hedge.

These are two-year returns on equity. They are not forecasts, and the paths carry no probabilities.

## Supply inputs

- **Runs.** Give each offer a complete retained `ContractualCashFlowRun` for a security or loan, with no
  exercises, prepayments or horizon selected. The study applies the income study's identity, cutoff, curve and replay checks.
- **Rights.** Calls and puts come from the run's exercise schedule. A stream with `prepaymentAllowed`
  can be repaid in full on any payment date at its stated penalty. Check `exerciseDates` in the result: Security
  Master ignores a call schedule stamped before Bond terms version 3, so the bond would price as a bullet.
- **`unmodelledRights`.** Required. List every right the packet does not carry, such as conversion, extension or
  a sinking-fund option. Any entry refuses the offer. An empty list is your statement that there are none.
- **`refinancingCostBps`.** The saving an issuer or borrower needs before it redeems, as a share of principal. The investor does not receive it.
- **`volatility`.** Annual normal volatility and mean reversion of the short rate, with a source. It is your
  assumption. Nothing calibrates it to swaptions, and OAS depends on it.
- **`paths`.** Cumulative rate and spread shifts by date, linear between points and flat after the last. Spread shifts
  apply to every offer and to refinancing decisions, but not to the hedge.
- **`financing`.** A fixed-rate term loan against dirty cost. It runs to the horizon even if the investment is redeemed early.
- **`hedge`.** A short position in an option-free run. It closes when a right is exercised, otherwise at the horizon.

Spread objectives use `minimumScore` in basis points. `LowestPathReturn` uses a fraction of equity.
Allocation buys whole units in rank order within the equity, weight, position and availability limits.

## How it decides

1. A Hull-White trinomial lattice is fitted to today's curve, with a level on every payment, notice and settlement date.
2. The option-adjusted spread is the constant spread that reproduces the dirty cost when each owner acts in its own
   interest. If a refinancing cost lets several spreads fit, the widest is used.
3. On each path, every notice date compares continuing with settling at that date's rates and spread. The latest permitted
   notice date is used and notice cannot be withdrawn.
4. The contract engine recalculates payments with that election, so accrued interest, premium and penalty follow the contract.
5. Receipts are lent at the path's rate until the horizon. Remaining payments and rights are marked on the lattice there.

`profit` is interest, principal, premium, reinvestment and terminal mark, less purchase, entry, exit and funding costs, plus the hedge.
`contractTermEffect` is unhedged profit less that of an analyst who prices the same purchase as if its rights did not exist.
Ending equity equals opening equity plus position profits plus income on uninvested equity.

## What it does not cover

Unsupported offers stay in the result with a reason, no analytics and no capital.

| Reason | Meaning |
|---|---|
| `Unsupported:UnmodelledRights` | A right was declared that the packet does not carry. Convertibles need an equity model. |
| `Unsupported:RateDependentCoupon` | Floating coupons would have to change across the lattice. |
| `Unsupported:RateDependentRedemptionPrice` | A make-whole price depends on future rates. |
| `Unsupported:ExerciseAlreadySelected` | The run already contains an exercise or prepayment. |
| `Unsupported:DiscountCurveCoverage` | The curve ends before the last payment. Nothing is extrapolated. |
| `NoSpreadExplainsPrice`, `NoSpreadToWorst` | No spread in the search range reproduces the cost. |

- **Preferred shares** have no route in. Retained equity terms carry no dividend cadence or issue date, so no run can be calculated.
- **Mortgages:** repayment is all or nothing and driven by rates. There is no behavioural prepayment.
- **Credit:** there is no default, recovery or link between rates and spreads. Spread compensates for all of these together.
- **American windows** are sampled monthly and prepayments on payment dates. Both are disclosed per offer and understate the owner's flexibility.
- **Trading:** no margin calls, collateral, rebalancing, tax or executable exit price. Hedge size is fractional.
- Notice already possible before the study date is assumed not to have been given, and is disclosed.
- Results are research evidence. They cannot post to a ledger or create an order.

The checks are in [EmbeddedOptionStrategyTests](../../../tests/Meridian.Backtesting.Tests/EmbeddedOptionStrategyTests.cs)
and [RateLatticeTests](../../../tests/Meridian.Backtesting.Tests/IndependentVerification/RateLatticeTests.cs), which compares the lattice
with closed-form Hull-White bond options and QLNet's callable-bond tree.
