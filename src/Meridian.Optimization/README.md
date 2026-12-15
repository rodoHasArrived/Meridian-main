---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-OPTIMIZATION
path: src/Meridian.Optimization
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-10
---

# src/Meridian.Optimization

## Purpose

Governed financial optimization seam. It reuses the [HiGHS](https://github.com/ERGO-Code/HiGHS)
solver (LP, MIP and convex QP; `Highs.Native` 1.16.0, MIT) instead of hand-written solvers, and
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
  with an `OptimizationStatus` (`Optimal`, `Infeasible`, `Unbounded`, `InvalidProblem`,
  `SolverUnavailable`, `SolverFailed`, `VerificationFailed`, `Cancelled`) and never throws for
  solver-side failures. A solution is exposed only when the solver reported optimality **and**
  `SolutionVerifier` re-checked every bound, integrality, constraint row, and the objective.
  Continuous models also require `ContinuousOptimality` to accept the dual evidence.
- `Solvers/HighsOptimizationBackend` — thin translation to the official HiGHS .NET wrapper. It
  records the loaded native runtime version and git hash so results carry version evidence.
  Its QP regularization is set to `1e-10` in scaled solver units to reduce gradient distortion.
  Independent checks always use the original financial coefficients.
- `Portfolio/MinimumVariancePortfolio` — fully-invested minimum-variance QP with per-asset bounds,
  optional target return, and group limits.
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

- QuantScript: `MinimumVariance(...)`, `MatchCashFlows(...)`, `OptimizeLotRelief(...)`, `OptimizerAvailability()` globals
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
- [Current acquisition assessment and validation](../../docs/engineering/open-source-acquisition-2026-12-10/README.md)
- [Earlier acquisition assessment](../../docs/engineering/open-source-fintech-acquisition-assessment-2026-12-07.md)
- [QuantScript](../Meridian.QuantScript/README.md)
