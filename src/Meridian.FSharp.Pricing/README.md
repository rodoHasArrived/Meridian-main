---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-FSHARP-PRICING
path: src/Meridian.FSharp.Pricing
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-28
---

# src/Meridian.FSharp.Pricing

## Purpose

Meridian.FSharp.Pricing values options and dated cash flows from explicit observations.

## Layer responsibility

The backtesting SDK, risk models and synthetic provider share this calculation library.
Callers supply market data, contract terms, calendar conventions and model choice.
The library has no service, broker, clock or persistence dependencies.

## Key folders and files

- PriceSelection.fs selects eligible observations, compares quotation bases and records advisory evidence. The host supplies storage cutoffs and owns receipt persistence.
- Normal.fs supplies the density, cumulative probability and quantile for pricing and research.
- BlackScholes.fs evaluates European options and solves implied volatility.
- OptionModels.fs contains American exercise, strategy values and a volatility surface.
- FixedIncome.fs values scheduled bond flows, applies yield and spread shocks, and discounts
  signed payments using the same stored curve version as the valuation service.
- RateLattice.fs values fixed payments with call, put and prepayment rights on a Hull-White
  lattice, and solves the option-adjusted spread.

## Important workflows

Price selection version 2 requires distinct priorities and valid quotation metadata.
A currency mismatch prevents corroboration unless an exact conversion is supported.
The selected observation and exclusions remain available for review. Read an existing
receipt directly to preserve the decision and policy version.

Supply annualized volatility, continuous rates and dividend yields as fractions.
Theta is per year of elapsed time. Vega and rho are per unit change in volatility and rate.
Synthetic chains convert theta to a calendar day and vega to a percentage point.
The covered-call request and synthetic provider both accept `DividendYield` and
`AmericanExerciseSteps`. Zero steps preserves the analytic approximation. Positive
steps select the American model only for American contracts. The covered-call
strategy freezes entry IV, calibrating missing IV from mid with the selected model.
With configured carry or tree pricing it skips an entry when IV cannot be identified.
A discrete dividend used by the assignment filter is separate from continuous carry.
`OptionPricing.Mark` calculates price and delta in a single traversal, while
`Value` includes volatility and rate bumps. The synthetic provider uses the tree when `AmericanExerciseSteps` is set to 2–2,048. An explicitly European
contract always uses the analytic model and keeps its supplied multiplier.

Pricing and calibration use Hart's rational approximation to the normal probability
and a continued fraction for the far tail. This preserves small premiums and avoids
a change in price direction at the tail boundary. For research, the quantile
inverts the smaller tail, using log probabilities near underflow. The SDK's standalone
`BlackScholesCalculator.Ncdf` retains its Abramowitz and Stegun approximation.

`BlackScholes.European` returns a premium and five sensitivities per underlying unit.
Use `OptionStrategies.Value` for signed legs on the same asset and currency. Supply the
contract multiplier once. `BlackScholes.ImpliedVolatility` brackets a European premium
in the open arbitrage interval and reports a status if the volatility cannot be
identified in the search range of 0.001 to 10. Tolerance is an absolute premium amount.
Repricing a nearly intrinsic instrument may be insensitive to large changes in volatility.

`BinomialTree.American` uses 2 to 2,048 Cox–Ross–Rubinstein steps, with node estimates
for delta, gamma and theta and centered bumps for vega and rho. Use positive volatility
and enough steps for risk-neutral probabilities strictly between zero and one. Convergence
can oscillate with step count near the exercise boundary. `Price` returns the same premium without
sensitivities. `ImpliedVolatility` bisects the tree's own premium and reports a status when the premium
is at or below exercise value, where no volatility can be identified. Continuous yield approximates
dividends. No discrete ex-date schedule is inferred.

`VolatilitySurface` takes a rectangular grid in maturity-by-strike order. It interpolates
total variance within the grid, checks that variance does not fall with maturity at a
fixed strike and refuses extrapolation. Callers still need to check strike convexity.

`FixedIncome.Revalue` uses `BondPricingMathV2` for both the baseline and shock.
Retain `FixedIncome.BondPricingModelVersion` with scenario inputs. Zero payments
must have valid dates and leave price, risk and the discount domain unchanged.
The schedule keeps its compounding convention. Clean price
equals dirty price less accrued interest. Rate and spread changes are in basis points.
`FixedIncome.Discount` rebases stored factors at valuation. Equal short and long moves
apply a parallel shift. A twist interpolates the shift between valuation and the final
pillar, then applies continuous Actual/365 discounting. Missing coverage returns the
first uncovered payment date and no present value.

`RateLattice` fits a trinomial short-rate tree to the discount factors it is given. Days are
counted from valuation. Every payment, decision and settlement day must be passed to the
constructor. `Value` elects each right for its owner. Its settlement cash holds every payment from
the decision day onward. An issuer's `ExerciseCost` delays its call and is never paid to the investor.
`SolveSpread` returns the widest spread that reproduces a price, or a status when none does.
Volatility is an input. Coupons and redemption prices must not depend on rates.

## Diagrams

See `DIA-PAPER-SESSION-REPLAY` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-FSHARP-PRICING -->
| Roadmap item | Title |
| --- | --- |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W3-CONT-001` | Research to paper continuity |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-FSHARP-PRICING -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Backtesting.Tests/Meridian.Backtesting.Tests.csproj --filter FullyQualifiedName~IndependentVerification --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

## Change rules

Keep calculation outputs stable and covered before wiring them into execution or UI flows.

## Related docs

- `docs/source/generated/source-roadmap-traceability.md`
- `docs/ai/claude/CLAUDE.fsharp.md`
