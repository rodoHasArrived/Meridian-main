---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-OPTIMIZATION
path: src/Meridian.Optimization
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-07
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
- `OptimizationEngine` — the only entry point workflows use. It returns an `OptimizationResult`
  with an `OptimizationStatus` (`Optimal`, `Infeasible`, `Unbounded`, `InvalidProblem`,
  `SolverUnavailable`, `SolverFailed`, `VerificationFailed`, `Cancelled`) and never throws for
  solver-side failures. A solution is exposed only when the solver proved optimality **and**
  `SolutionVerifier` re-checked every bound, integrality, constraint row, and the objective.
- `Solvers/HighsOptimizationBackend` — thin translation to the official HiGHS .NET wrapper. It
  records the loaded native runtime version and git hash so results carry version evidence.
- `Portfolio/MinimumVariancePortfolio` — fully-invested minimum-variance QP with per-asset bounds,
  optional target return, and group limits.
- `CashFlowMatching/CashFlowMatchingOptimizer` — minimum-cost dedicated portfolio (LP, or MIP with
  whole lots) that funds dated liabilities from supplied per-unit instrument cash flows, then
  re-verifies the published holdings as a decimal cash ledger in the request currency.

## Important workflows

### Optional native runtime

The native solver ships in the `Highs.Native` package for win/linux/osx x64 and arm64 (and
win-x86). When it cannot be loaded, `OptimizationEngine.Probe()` and every solve report
`SolverUnavailable` with an actionable message; the rest of Meridian is unaffected.

### Entry points

- QuantScript: `MinimumVariance(...)`, `MatchCashFlows(...)`, `OptimizerAvailability()` globals
  and `PortfolioBuilder.MinimumVariance(...)`.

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
```

## Change rules

Never return a solution that has not passed `SolutionVerifier`. Upgrading `Highs.Native` requires
the review steps in `THIRD-PARTY-NOTICES.md` because it can change recommended weights and holdings.

## Related docs

- Provenance and upgrade procedure: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
- [Open-source financial technology acquisition assessment](../../docs/engineering/open-source-fintech-acquisition-assessment-2026-12-07.md)
- [QuantScript](../Meridian.QuantScript/README.md)
