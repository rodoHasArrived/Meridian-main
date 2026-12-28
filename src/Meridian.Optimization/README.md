---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-OPTIMIZATION
path: src/Meridian.Optimization
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-22
---

# src/Meridian.Optimization

## Purpose

Governed financial optimization seam. It reuses the [HiGHS](https://github.com/ERGO-Code/HiGHS)
solver (LP, MIP and convex QP; `Highs.Native` 1.16.1, MIT) instead of hand-written solvers, and
wraps every solve in Meridian rules: structural validation, explicit outcomes, independent
verification, and solver provenance.

## Layer responsibility

Translate financial decision problems into solver models and return only independently verified,
explicitly classified outcomes. Results are analytical proposals: this project does not reference
storage, ledger, execution or Security Master projects, carries no order authority, and never
writes portfolio or accounting records. Mixed-currency inputs are rejected rather than converted.
Instrument cash flows are taken as supplied; projecting them from governed terms stays with
`Meridian.Instruments`.

## Key folders and files

- `OptimizationProblem` — solver-agnostic minimisation problem (`c·x + ½·xᵀQx`, bounds, linear
  rows, optional integer variables). Validation rejects non-finite data, inconsistent bounds,
  non-symmetric or indefinite Q, and mixed-integer QPs before any solver runs.
- `QuadraticMatrixAnalyzer` — uses the pinned Math.NET Numerics 5.0.0 managed symmetric
  eigensolver to admit covariance/Hessian inputs relative to their own scale. It checks
  spectral residuals and eigenvector orthogonality and records the package/source/runtime version.
  It never shifts a diagonal, clips an eigenvalue, or replaces the supplied financial matrix.
- `OptimizationEngine` — the only entry point workflows use. It returns an `OptimizationResult`
  with an `OptimizationStatus` (`Optimal`, `Infeasible`, `Unbounded`, `InfeasibleOrUnbounded`, `InvalidProblem`,
  `SolverUnavailable`, `SolverFailed`, `VerificationFailed`, `Cancelled`) and never throws for
  solver-side failures. A solution is exposed only when the solver reported optimality **and**
  `SolutionVerifier` re-checked every bound, integrality, constraint row, and the objective.
  Linear constraint checks and reported portfolio returns use compensated sums
  with fused multiply-add product residuals to preserve small exposures between
  large opposing terms. Continuous models also require `ContinuousOptimality`
  to accept the dual evidence.
- `Solvers/HighsOptimizationBackend` — thin translation to the official HiGHS .NET wrapper. It
  records the loaded native runtime version and git hash so results carry version evidence.
  Its QP regularization is set to `1e-10` in scaled solver units to reduce gradient distortion.
  When every Hessian entry is exactly the same positive value `k`, all linear costs
  are zero and an equality fixes the sum of the weights at one, the quadratic term
  is constant. The adapter reports the reduction in `SolverModelStatus`, solves the
  feasibility LP, restores `k/2` to its objective and adds `k` to the budget dual.
  For a fully invested two-asset hedge, regularization can perturb a zero optimum enough to
  fail the relative gap check. The adapter can refine a nearby solution when only the budget
  multiplier is nonzero and within the scaled perturbation. It checks exact cancellation
  of both original Hessian rows, including product roundoff, and requires zero constraint
  violation before returning the refined weights and zero multipliers. The native status
  records the refinement. Independent checks still use the original financial coefficients
  and native objective with unchanged feasibility and optimality tolerances.
- `Portfolio/MinimumVariancePortfolio` — fully-invested minimum-variance QP with per-asset bounds,
  optional target return, and group limits. After numerical admission, the engine
  checks summed floors and caps against the budget, each group against the capacity
  inside and outside it, and the target against an upper bound under individual
  limits. For three assets capped at 0.30, the 0.90 capacity leaves a 0.10 gap.
  Contradictions return `Infeasible` with the reason, no allocation and no solver
  invocation. Rounding expands the bounds to protect boundary cases. Passing these
  checks leaves coupled constraints, optimality and verification to the usual solver
  path. An ambiguous backend termination returns `InfeasibleOrUnbounded`.
  These checks do not compute a general infeasibility certificate.
- `Portfolio/ExpectedShortfallPortfolio` — probability-weighted scenario loss minimization (LP),
  with a return floor, expected-shortfall ceiling and per-asset/group limits. It independently
  sorts the original decimal losses, consumes fractional probability at the tail cutoff, and
  checks both fractional and currency budgets. Inputs include explicit horizon, return basis,
  availability, source/version and synthetic/historical/hypothetical origin. Missing returns,
  mixed currency and unsupported precision cannot become a usable allocation.
- `Portfolio/WholeUnitAllocator` — turns target weights into whole tradable quantities (HiGHS MIP) that
  settled cash can pay for, less an optional reserve. It supports quantity increments, multipliers, existing
  holdings, quantity limits, bid/ask spread, accrued interest, proportional, minimum and per-order fees,
  purchase and gain tax, settlement dates and margined short positions. It minimises the total absolute gap
  between final and target value across assets and cash (before costs), plus costs. Sales, use of sale proceeds
  and shorts are off by default. New short proceeds are margin and never fund a purchase. Price age is checked
  unless the caller accepts unchecked prices. Weights are never rescaled. The published plan is recomputed in
  decimal, must meet every limit exactly, and must not be worse than the `RoundDown` or `Greedy` methods.
  Market impact, borrow costs and lot choice are not modelled. See the
  [operator guide](../../docs/operators/whole-unit-allocation.md).
- `CashFlowMatching/CashFlowMatchingOptimizer` — minimum-cost dedicated portfolio (LP, or MIP with
  whole lots) that funds dated liabilities from supplied per-unit instrument cash flows, then
  re-verifies the published holdings as a decimal cash ledger in the request currency.
  Optional inputs add committed (non-decision) flows such as existing holdings, a minimum surplus held
  after every date, a total cost ceiling, group cost-share limits (issuer or security concentration),
  and a purchase-date formulation. In that formulation, purchases are paid from initial cash plus new
  money and the objective is minimum new money, with purchase cost as a 10⁻⁶ tie-break. Each limit is
  re-verified in decimal.

- `LotRelief/LotReliefOptimizer` — tax-aware lot relief for a pending disposal: chooses whole
  quantity increments per open lot (HiGHS MIP) to minimise estimated tax (explicit short- and
  long-term rates) or net realized gain, with optional short-term gain, net gain ceiling and floor
  limits, restricted lots, and lots of unknown cost never selected. The published plan is
  recomputed in decimal, re-checked against every limit, and must not be worse than any complete
  FIFO/LIFO/HIFO plan that meets the limits (dominance check); otherwise it is withheld as
  `VerificationFailed`. `LotReliefResult.Comparison` always lists FIFO, LIFO and HIFO with
  `Complete`, `Incomplete` (unknown cost, figures null rather than zero), `InsufficientQuantity`
  or `ViolatesLimits`. Decision support, not tax advice; wash-sale disallowance, loss-netting
  order, carryforwards and fees are not modelled, and relief is applied only through the governed
  `SpecificId` selector in `Meridian.Execution`.

## Important workflows

### Optional native runtime

The native solver ships in the `Highs.Native` package for win/linux/osx x64 and arm64 (and
win-x86). When it cannot be loaded, `OptimizationEngine.Probe()` and every solve report
`SolverUnavailable` with an actionable message; the rest of Meridian is unaffected.

### Entry points

- QuantScript: `MinimumVariance(...)`, `MinimizeExpectedShortfall(...)`, `MatchCashFlows(...)`, `OptimizeLotRelief(...)`, `AllocateWholeUnits(...)`, `OptimizerAvailability()` globals
  and `PortfolioBuilder.MinimumVariance(...)`.
- Account ALM: `Meridian.Instruments` `AssetLiabilityDedicationService` (dedicated funding proposals).
  `Meridian.Instruments` references this project; this project still references no Meridian project.

### Numerical admission and financial evidence

`OptimizationResult.MatrixAnalysis` (also available through the existing QuantScript
`report.Result.Optimization.MatrixAnalysis`) exposes
matrix scale, normalized eigenvalue range, admission tolerance, residuals, orthogonality error,
and numerical-engine provenance. `report.Result.Optimization.VerificationScope` distinguishes
continuous numerical optimality checks from solver-reported integer optimality.

For continuous LPs and admitted convex QPs, `Verification.Optimality` retains the original-unit
row multipliers and reduced costs from HiGHS, maximum scaled stationarity and complementarity
residuals, the dual objective and relative gap. Positive multipliers select lower bounds and
negative multipliers select upper bounds. Meridian recomputes the gradient and requires
`c + Qx = Aᵀy + z` within `VerificationFeasibility`. Each nonzero multiplier must select a finite,
active bound. The dual objective sums those bound contributions and subtracts half the quadratic
form before adding the offset. The gap excludes the constant offset and uses `ObjectiveRelative`.
Missing, malformed or inconsistent evidence returns `VerificationFailed` and withholds the solution.
These numerical checks rely on the admitted convexity and configured tolerances. Integer solves
retain their primal, integrality and objective checks and carry no continuous certificate.

At an exactly zero original gradient, stationarity permits inherited native roundoff up to
`8 × binary64 epsilon × nonzero dual-term count × min(connected nonfixed linear cost scale, local dual-term L1 magnitude)`.
The cost scale is the largest original linear cost in that variable's connected decision block;
exactly fixed columns neither contribute a cost nor connect blocks. Neither an unrelated cost
block nor cancelling large duals can enlarge the budget alone. It never normalizes the residual;
fixed reduced-cost checks can receive scale from adjacent blocks without connecting them. A zero
objective receives no allowance. This approximate
acceptance budget handles zero-cost LP carry/allocation variables and leaves primal constraints,
complementarity, objective gap and original financial checks in force. Focused corrupt-certificate
regressions cover large cancelling multipliers, mixed cost scales, and zero objectives.

### Scenario expected shortfall

Use the [worked QuantScript example](../../docs/examples/quant-script/README.md) to run the synthetic
two-regime allocation and inspect assumptions, attribution, tail contributions and financial checks.
Confidence is in `[0,1)`; the tail probability is `1-confidence`, not the confidence itself.
The lower loss quantile is calculated separately from the LP threshold. Negative tail losses
remain negative. Probabilities must sum to exactly one in decimal and are not normalized.

The model is bounded to 256 assets, 2,000 scenarios and 256 groups. It scales returns before
translation into binary64. Verification recomputes each scenario and the weighted mean/tail in
decimal and independently in currency units. A tiny fraction that loses material currency value,
or a fractional constraint breach exceeding the monetary budget, returns `VerificationFailed`.
Default budgets are `1e-8` for weights and `0.01` in the request currency; return tolerance is
the weight budget times `min(1, largest absolute input return)`. Both relevant budgets must pass.
Decimal is finite precision, and extreme coefficients can be explicitly refused.

Results retain a read-only input snapshot, model version and native/package identity in memory;
this is not durable evidence-vault retention. Scenario source, dates, income/fee/price basis and
probabilities are caller assertions. There is no automatic Security Master, FX, price-basis or
point-in-time certification. `Infeasible` is a numerical solver outcome, not an independently
certified exact infeasibility proof. Plans do not create trades, holdings, approvals or ledger entries.

The analyzer divides the supplied matrix by its largest absolute coefficient before testing
symmetry and positive semidefiniteness. Its binary64 eigenvalue allowance is
`64 × machine epsilon × dimension × max(1, normalized spectral radius)`; the residual and
orthogonality budgets are twice that value. This is approximate numerical admission, not exact
arithmetic. Zero matrices use an explicit analytical shortcut. Representable finite rescalings
preserve the decision; scaling that overflows or underflows before admission changes the input.

Non-finite or missing objectives, non-finite constraint arithmetic, invalid tolerance settings,
and impossible bounds cannot yield a usable result. Portfolio output separately rejects
non-finite expected return or variance and any negative recomputed variance; it does not turn
negative variance into a zero-risk claim. Existing decimal cash-flow matching checks remain.

The Math.NET package adds no native provider and does not change process-global provider
selection. Missing/incompatible Math.NET assemblies report an actionable unavailable outcome
for quadratic work. HiGHS remains optional at runtime as described above. EVD and its residual
checks use O(n³) time and O(n²) memory and are synchronous; cancellation is checked before and
after admission, not within the decomposition. See the
[acquisition assessment](../../docs/engineering/open-source-acquisition-2026-12-10/README.md)
for measured resource evidence and remaining acceptance requirements.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-OPTIMIZATION -->
| Roadmap item | Title |
| --- | --- |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-OPTIMIZATION -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.QuantScript.Tests/Meridian.QuantScript.Tests.csproj --filter "FullyQualifiedName~Optimization"
dotnet test tests/Meridian.Optimization.Tests/Meridian.Optimization.Tests.csproj
```

## Change rules

Never return a solution that has not passed `SolutionVerifier`. Upgrading `Highs.Native` requires
the review steps in `THIRD-PARTY-NOTICES.md` because it can change recommended weights and holdings.

## Related docs

- Provenance and upgrade procedure: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- [Current acquisition assessment and validation](../../docs/engineering/open-source-acquisition-2026-12-20/README.md)
- [Numerical admission acquisition](../../docs/engineering/open-source-acquisition-2026-12-10/README.md)
- [Earlier acquisition assessment](../../docs/engineering/open-source-fintech-acquisition-assessment-2026-12-07.md)
- [QuantScript](../Meridian.QuantScript/README.md)
