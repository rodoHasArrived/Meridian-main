# Scenario expected-shortfall allocation

This example minimizes the probability-weighted loss tail of a fully invested, long-only USD
portfolio. It uses Meridian's existing optional HiGHS 1.16.1 integration through
`MinimizeExpectedShortfall(request)`. All inputs are synthetic; it reads no provider or account.

The complete source is [expected-shortfall.csx](expected-shortfall.csx). In an existing approved
development/research QuantScript workflow, run that source in the isolated worker and inspect
the status, assumptions, allocation, tail contributions and financial constraint checks. This
batch does not enable Quant Lab, change its default-off configuration, or grant production
certification. See [QuantScript deployment controls](../../../src/Meridian.QuantScript/README.md).

## Reproduce without an application host

The integration test runs the exact example file, including script compilation, worker launch,
native LP solving, original-decimal financial checks and output transport:

```bash
dotnet test tests/Meridian.QuantScript.Tests/Meridian.QuantScript.Tests.csproj -c Release \
  --filter "FullyQualifiedName~ExpectedShortfall"
```

The standalone synthetic probe exercises the complete library workflow at two sizes and reports
its actual outcomes and resource measurements:

```bash
dotnet run --project benchmarks/Meridian.Optimization.Probe -c Release -- expected-shortfall
```

Use the repository's supported .NET 10 SDK. The existing `Highs.Native` package supplies its
managed wrapper and supported native runtime asset; no Python service, provider key or database
is required. `OptimizerAvailability()` reports runtime readiness. Missing or incompatible native
assets produce `SolverUnavailable`; no equal-weight or zero-risk fallback is substituted.

## Independently calculated example

The portfolio value is USD 1,000,000. Returns are simple price-return fractions over one month,
excluding income and fees. Each of the following complete joint scenarios has probability 0.5:

| Scenario | Asset A | Asset B |
| --- | ---: | ---: |
| Adverse A | −20% | +5% |
| Adverse B | +10% | −10% |

With A's weight denoted by `w`, B's weight is `1-w`. Their portfolio losses are
`0.25w-0.05` and `0.10-0.20w`. At confidence 0.5, the loss tail consists of the worse scenario.
The two loss lines intersect where `0.45w=0.15`, giving A=`1/3`, B=`2/3` and expected shortfall
`1/30`, approximately 3.3333333333% or USD 33,333.33. A 50/50 allocation instead has a worst
loss of 7.5%. These numbers come from the two declared lines, independently of solver output.

The example prints weights with ten decimal places; the plan retains its unrounded decimal
values. The displayed amount is scenario risk, not a forecast guarantee or an order.

Set `MaximumExpectedShortfall = 0.01m` on this same request to obtain the numerical
`Infeasible` outcome. The example prints an explanation and no allocation. The second integration
test exercises that exact change. Do not interpret an infeasible solver status as an independent
exact-arithmetic proof; it is the pinned numerical solver's outcome at the recorded tolerances.

## Supply and inspect financial meaning

Every asset has an explicit ordinal identity and the same three-letter currency as the request.
Every scenario must contain one return for every asset, with no missing, duplicated or additional
identity. Every positive decimal probability is explicit and their sum must be exactly one.
`ConfidenceLevel` is in `[0,1)`; the tail mass is `1-ConfidenceLevel`. At zero confidence the entire
distribution is averaged. A fractional part of a scenario is consumed at the cutoff. Negative
expected shortfall remains negative when even the selected tail makes a gain.

`PortfolioScenarioEvidence` retains dataset identity, version, source reference, information cutoff,
return horizon, income/price/fee basis, and `Synthetic`, `Historical` or `Hypothetical` origin.
Each scenario declares when it was available. Historical rows also require an observation date.
Future availability and observation dates after declared availability are refused. These checks
validate declarations; they do not establish authentic source provenance, calendar correctness or
point-in-time data certification. No FX, annualization, corporate-action or return-basis conversion
is inferred.

Optional constraints are per-asset weight bounds, named group bounds, a minimum probability-weighted
return and a maximum expected shortfall. Currency is never aggregated across currencies. Asset
identities are caller supplied and do not override Security Master identity or governed economics.

Inspect `result.IsUsable` before consuming `Plan`. A usable result includes:

- The allocation in fractions and original currency, with no clipping or weight normalization.
- Recomputed scenario returns/losses, probability consumed by the tail and each contribution.
- The independently calculated lower loss quantile, expected return and expected shortfall.
- Each fractional and monetary financial constraint, its explicit tolerance and pass result.
- Frozen replay inputs, calculation version, solver package/runtime/commit identity and LP evidence.

`Optimization.Objective` is in normalized loss units. `LossScale` records the factor required to
recover simple-return units. Prefer the verified `Plan.ExpectedShortfall` and
`Plan.ExpectedShortfallAmount` for financial interpretation.

## Numerical and operational limits

The default fractional weight budget is `1e-8`; return checks use that times the smaller of one
and the largest absolute supplied return. The independent monetary budget defaults to `0.01` in
the request currency and applies to allocation/group bounds, conservation, each scenario's
conversion, mean/expected-shortfall consistency and financial floors/ceilings. Both relevant
budgets must pass. These are finite-precision verification budgets, not a guarantee that the
allocation is within one cent of the exact mathematical optimum.

The verifier separately calculates currency losses from allocated values, so a tiny return that
rounds to zero before multiplication by a huge portfolio value cannot silently erase a material
amount. Unrepresentable material results return `VerificationFailed` with no plan. It recomputes
the monetary tail in its own sorted order and checks the mean independently from the LP matrix.

At most 256 assets, 2,000 scenarios and 256 groups are accepted. These admission bounds are not
an interactive latency or memory guarantee. Native solving has an explicit time limit (30 seconds
by default). The current adapter does not call the upstream cooperative-cancellation overload;
cancellation during a native solve discards its result after return. The isolated QuantScript host
also retains its existing process timeout and resource controls.

The defensive input snapshot is retained in the returned object only. Durable evidence-vault
storage, signed source authenticity, execution authorization, accounting valuation, tax lots,
transaction costs, FX, leverage and automatic scenario calibration are outside this workflow.

See the [acquisition assessment](../../engineering/open-source-acquisition-2026-12-20/README.md),
[actual validation](../../engineering/open-source-acquisition-2026-12-20/validation.md), and
[component provenance](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md).

## Turn weights into whole quantities

[whole-unit-allocation.csx](whole-unit-allocation.csx) splits USD 1,000 as 80% A at 300 and 20% B at 90
with `AllocateWholeUnits(request)`. The tracking cost is the total gap between final and target value
across both assets and cash, plus fees:

| Method | A | B | Cash left | Tracking cost |
| --- | ---: | ---: | ---: | ---: |
| Round down | 2 | 2 | 220 | 200 + 20 + 220 = 440 |
| Optimized | 3 | 1 | 10 | 100 + 110 + 10 = 220 |

Weights are fractions of cash plus current holdings, so set `CurrentQuantity` for anything already held.
Only purchases are proposed unless `AllowSales` is set. Prices older than `MaximumPriceAge` at `EvaluatedAt`
are refused. The [operator guide](../../operators/whole-unit-allocation.md) covers fees, spread, tax,
settlement dates and shorts, and the browser and desktop screens. The result is a proposal and places no order.
