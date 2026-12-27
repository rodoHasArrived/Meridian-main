# Validation — 2026-12-14 lot-relief batch

Environment: Linux x64 container, 4 vCPU, .NET SDK 10.0.100, `Highs.Native` 1.16.0 (linux-x64 native).

## Executed and passed

| Check | Result |
| --- | --- |
| `dotnet test tests/Meridian.Optimization.Tests --filter FullyQualifiedName~LotRelief` | 20 passed, 0 failed |
| `dotnet test tests/Meridian.QuantScript.Tests --filter "FullyQualifiedName~ScriptRunnerTests.RunAsync_IsolatedWorker\|FullyQualifiedName~Optimization"` | 52 passed, 0 failed. The run includes the new isolated-worker `OptimizeLotRelief` test and the existing HiGHS suites. |
| Full `tests/Meridian.Optimization.Tests` and `Meridian.QuantScript.Tests` projects | See the PR "Checks actually run" section for the final counts |
| `dotnet format whitespace` and `buildctl regen --fix` | Run before push; see the PR |

## Scenario coverage

| Scenario family | Test |
| --- | --- |
| Correctness against hand-computed figures | `Unconstrained_MatchesGreedyByTaxPerUnit…`: plan and FIFO/LIFO/HIFO taxes computed by hand |
| Optimization feasibility | `ShortTermGainLimit…` and `MinimumHarvestedLoss_IsMet_OrReportedInfeasible` |
| Insufficient quantity | `InsufficientRelievableQuantity…`: infeasible, with the relievable quantity stated |
| Missing versus zero | `UnknownCostBasis…`: incomplete figures are null |
| Precision | `FractionalIncrement…` (0.0001 units) and `LargeNotional…` (3,000,000 units, three-decimal costs) |
| Date boundary | `HoldingPeriodBoundary…`, including 29 February |
| Invalid input | Seven-case theory: currency, rates, increments, future lots, duplicates, unknown restricted lots, rate range |
| External unavailability | `UnavailableSolver…`: `SolverUnavailable`, with the comparison still returned |
| Defective engine | `DefectiveSolver_ProposalDominatedByFifo_IsRejected`: a self-consistent but non-optimal "optimal" result is withheld |
| Cancellation | `Cancellation_BeforeSolve…` |
| Differential | `RandomizedLots…`: 25 seeded problems checked against the greedy oracle and every complete method |

## Deliberate-defect evidence (mutation, executed then reverted)

| Mutation | Detected by |
| --- | --- |
| Holding period `>` changed to `>=` | `HoldingPeriodBoundary_OneYearExactlyIsShortTerm` failed |
| Objective sign flipped for `MinimizeRealizedGain` | The decimal dominance check rejected the solver plan ("LIFO achieves 500 against the optimised 6000; the proposal is dominated"), so the status became `VerificationFailed` |

## Measured performance (single run after warm-up, seed 7, close 100, half of total quantity)

| Lots | Increment | Short-term cap | Status | Wall time |
| ---: | ---: | --- | --- | ---: |
| 50 | 1 | no | Optimal | 4.8 ms |
| 200 | 1 | no | Optimal | 13.0 ms |
| 200 | 1 | yes | Optimal | 14.8 ms |
| 1,000 | 1 | yes | Optimal | 91.1 ms |
| 200 | 0.0001 | yes | Optimal | 14.7 ms |

These are single measurements on a shared container. They include validation, comparison and decimal re-verification,
but not the isolated QuantScript worker's start-up. They are indicative, not a benchmark.

## Not executed

- Windows/WPF acceptance and browser checks: no UI surface was changed.
- PostgreSQL and integration gates: no storage was touched.
- Full `bash scripts/ci.sh`: not run locally. GitHub `Meridian CI / quality-gate` is authoritative.
- Dependency vulnerability scan: no dependency was added.
- Upstream HiGHS test suite: not run. Meridian's tests check the integration independently.

## Requires human review

Level 2 review of the tax-model disclosure and holding-period rule. Tax policy owners must accept the batch before
any operator-facing use. Operator acceptance of W10-TAX-001 surfaces is not claimed.
