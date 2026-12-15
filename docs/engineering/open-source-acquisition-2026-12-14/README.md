# Open-source financial technology acquisition — 2026-12-14

**Status:** implemented batch; draft review required

**Placement:** supporting, dated assessment

**Owner:** core-team

**Reviewed:** 2026-12-14 (UTC)

**Risk:** Level 2. Financially consequential decision support: it proposes lot relief, but it posts and orders nothing.

## Executive summary

Current `main` already uses HiGHS for LP, QP and MIP work. That use includes continuous KKT evidence, and HiGHS
backs minimum variance, cash-flow matching and asset-liability dedication. The open
[W10-TAX-001](https://github.com/rodoHasArrived/Meridian-main/issues/2641) exit criterion asks
for an operator comparison of cost-basis relief methods for a pending disposal. That comparison must
render incomplete figures as incomplete, never as a settled zero. Meridian's selectors
(`Meridian.Execution/TaxLotAccounting`) offer FIFO, LIFO, HIFO and SpecificId orderings, but
none of them can honour a short-term gain cap or a minimum harvested loss, and none searches for
the least-tax combination.

The selected batch is the 2026-12-11 portfolio opportunity **OA09** (score 92, rank 4): "tax-lot constrained
allocation using existing HiGHS mixed-integer support". It adds
`Meridian.Optimization.LotRelief.LotReliefOptimizer`, which uses the HiGHS branch-and-cut MIP solver
that is already installed. No package, worker, service, database, migration, posting or order path is
added.

| Deliverable | Contents |
| --- | --- |
| [Acquisition register](acquisition-register.md) | 76 records: the 75 records from 2026-12-11 plus N01 (HiGHS MIP), with a status column refreshed against current source |
| [Opportunity portfolio](opportunity-portfolio.md) | 60 ranked opportunities: 56 carried forward with refreshed status and 4 new follow-through items (B15) |
| [Validation](validation.md) | Executed, mutated, unexecuted and review-dependent checks, plus measured solve times |
| [Optimizer source](../../../src/Meridian.Optimization/LotRelief/LotReliefOptimizer.cs) · [tests](../../../tests/Meridian.Optimization.Tests/LotReliefOptimizerTests.cs) | Implementation and regression suite |
| [Component record](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md) | HiGHS provenance, now listing the capabilities in use and the lot-relief consumer |

## Repository baseline

| Item | Evidence |
| --- | --- |
| Repository / baseline | `rodoHasArrived/Meridian-main` at `origin/main` `384f8f29407738abb28a872d140a7abd064f47de` (2026-12-14) |
| Branch | `claude/confident-hypatia-b01zfu` |
| Runtime | .NET SDK 10.0.100 on Linux x64. Product acceptance remains Windows 11 x64 ([ADR-019](../../adr/019-production-support-matrix-and-deployment-posture.md)). |
| Owners | `Meridian.Optimization` owns the solver seam and has no project references. `Meridian.Execution` keeps lot-relief authority, and `Meridian.QuantScript` exposes the workflow. |
| Prior assessments | [2026-12-07](../open-source-financial-technology-assessment-2026-12-07.md), [2026-12-08](../open-source-financial-technology-assessment-2026-12-08.md), [2026-12-10](../open-source-acquisition-2026-12-10/README.md), [2026-12-11](../open-source-acquisition-2026-12-11/README.md) |

The 40 open PRs were listed before selection. None changed `src/Meridian.Optimization/` source or the
lot-relief selectors. Dependabot #4280 (`Highs.Native` 1.16.0 → 1.16.1) touches the same
dependency and must follow the reviewed upgrade procedure. That procedure now names the lot-relief suite.
OSS-01 #4108 touches only the Optimization lock file. Issue #2641 (W10-TAX-001) owns the operator surfaces.

## Existing capability inventory (refreshed deltas)

Recent merges after 2026-12-11 were checked by searching current source. This was not a full re-inspection.

| Capability | 2026-12-14 source evidence |
| --- | --- |
| Exact Arrow export (PO01) | Implemented: `src/Meridian.Storage/Export/AnalysisExportService.ArrowSchema.cs` |
| QLNet governed schedules and payment lags (OA03) | Implemented: `QlNetBondScheduleCheck.Calendar.cs` |
| HiGHS continuous optimality evidence (OA21) | Implemented: `src/Meridian.Optimization/ContinuousOptimality.cs` |
| Tax-lot selectors | FIFO, LIFO, HIFO and SpecificId in `src/Meridian.Execution/TaxLotAccounting/` |
| Wash-sale state | Retained in `src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.WashSale.cs`; it is not consumed by the optimiser yet (NO02) |
| FIX TLS (PO12), calendar discrepancy (PO10), governed DuckDB views (VOP-11), FsCheck histories (VOP-03) | Not found; they remain proposed |

## Investigative passes

The 2026-12-11 assessment covers passes A–T with exact upstream links, and its findings are carried forward
unchanged. This run independently re-examined **Pass C (optimization)** and parts of **Pass O
(precision)** and **Pass S (licensing)** for the selected component. Other passes were not repeated, and
their conclusions should not be read as refreshed.

- **C — Optimization.** Tax-lot selection is a knapsack with an equality constraint. Without limits,
  relieving lots in ascending tax per unit is optimal. That greedy rule serves as an independent oracle,
  and it is the simpler competing alternative. With a short-term gain cap, a net-gain ceiling or floor,
  or whole-increment quantities, greedy rules no longer guarantee feasibility or optimality, and an
  integer program is required. HiGHS branch-and-cut supplies that capability. OR-Tools CP-SAT (A21) would add a second
  solver and roughly 40 MB of native assets for no additional capability here.
- **O — Precision.** The solver works in binary64. Quantities are rounded to whole increments and
  every figure is recomputed in `decimal`. Quantity conservation is checked exactly. Gain limits and
  dominance use an explicit `MonetaryTolerance` (default 0.005 currency units).
- **S — Licensing.** HiGHS is MIT. `LICENSE.txt`, `highs/mip/HighsMipSolver.cpp` and
  `highs/interfaces/highs_csharp_api.cs` resolved at `f3f113d2` on 2026-12-14, and the notice is already retained.

## Strategic programs (dispositions unchanged except Program 3)

Program 3 (optimization) gains a fourth production template. Its next steps are NO01–NO04, which carry
lot relief into W10-TAX-001's governed surfaces. The other eleven program dispositions are recorded
in the [2026-12-11 assessment](../open-source-acquisition-2026-12-11/README.md#prioritization-and-strategic-programs).

## Implemented architecture

```mermaid
flowchart TD
    A["Pending disposal: lots, close, quantity, rates, limits"] --> B{"Valid? currency, dates, increments, rates"}
    B -->|No| X["InvalidProblem (solver not touched)"]
    B -->|Yes| C["FIFO / LIFO / HIFO decimal plans (always)"]
    B -->|Yes| D["MIP via OptimizationEngine → HiGHS branch-and-cut"]
    D -->|Infeasible / Unavailable / Cancelled / Failed| Y["Explicit status + actionable hint; comparison still returned"]
    D -->|Optimal + generic verification| E["Round to increments; decimal plan"]
    E --> F{"Exact quantity, lot bounds, restricted/unknown-cost lots, limits, dominance over complete methods"}
    F -->|Fail| Z["VerificationFailed; plan withheld"]
    F -->|Pass| G["Optimal plan (decision support)"]
```

| Boundary | Behaviour |
| --- | --- |
| Authority | The plan is analytical. Relief is applied only through `TaxLotSelectors.SpecificId`, and no posting or order is created. |
| Currency | Lots in another currency are rejected, never converted. |
| Missing cost | A lot with unknown cost is never selected. A method that would need it reports `Incomplete` with null figures, never zero. |
| Character | Long-term means the disposal date falls after the first anniversary of opening, so exactly one year counts as short-term. A lot opened on 29 February has its anniversary on 28 February. |
| Tax model | Σ gain × character rate, with explicit rates. Loss netting, carryforwards, wash sales and fees are not modelled, and these assumptions are returned with every result. |
| Ties | A 1e-7 per-increment tie-break prefers earlier-opened lots on a best-effort basis. Published figures exclude it. |
| Dominance | A complete conventional plan that meets every limit is feasible, so the proven optimum must not be worse. A dominated proposal is withheld. |
| Discoverability | QuantScript `OptimizeLotRelief(request)`, with the `Meridian.Optimization.LotRelief` namespace auto-imported. Solver availability is visible through the existing `OptimizerAvailability()`. |

### Source reuse versus original work

Reused: HiGHS presolve, branch-and-cut, bounding and infeasibility detection (`HighsMipSolver`),
reached through the official wrapper that `HighsOptimizationBackend` already uses. No upstream source
was copied. Meridian-authored code covers the problem translation, decimal re-verification, the conventional
comparison, the dominance check and the outcome contract. Writing a correct integer search with
infeasibility proofs would plausibly take 2–4 engineer-weeks. That figure is a judgment, not a measurement.

## Financial integrity

Quantity is conserved exactly in decimal. Restricted and unknown-cost lots are provably unused, and every
limit is re-checked in decimal. Missing figures are represented as null, not zero. An infeasible
problem never produces a plan. An unavailable runtime yields `SolverUnavailable`, but the comparison is still
returned. Cancellation is explicit. The plan carries its assumptions.

## Known limitations

- Only long lots are supported, and only single-currency requests.
- The tax model is linear per character. Character netting is opportunity NO04.
- Wash-sale state is not read. Operators must pass restricted lots until NO02 lands.
- The workflow is exposed through QuantScript only. Browser and WPF comparison surfaces (NO01) and governed
  application of a plan (NO03) remain open, so W10-TAX-001 stays `planned`.
- Native solves cannot be interrupted and are bounded by `TimeLimit`. This limitation already exists.

## Rejected alternatives

| Alternative | Reason |
| --- | --- |
| Greedy ordering by tax per unit | Optimal only without limits. It is kept as the test oracle. |
| OR-Tools CP-SAT | It would add a second native solver, which this problem does not need. |
| Python worker with PuLP or CVXPY | It would add runtime, IPC and licence-audit work for no extra capability. |
| Adding an `Optimized` value to `TaxLotAccountingMethod` | That would change the authoritative relief enum and push a native dependency into Execution. |

## Independent review requirements

Level 2 review should confirm the holding-period convention, the tax-model disclosure, the dominance
rule, and that no consumer treats the plan as authority. Tax policy owners must accept any
production use. The plan is decision support, not tax advice.

## Recommended next batches

1. **B15 / NO01:** a pending-disposal comparison endpoint over the shared contract, with browser and WPF views
   (W10-TAX-001).
2. **B15 / NO02:** read the retained wash-sale replacement-window state into `RestrictedLotIds` and mark loss
   figures provisional.
3. **B07 / PO12:** native TLS for FIX drop copy (score 92; still not on main).
4. **B02 / PO10:** a versioned exchange-calendar discrepancy report.
5. **B11 / VOP-03:** FsCheck shrinking over posting and replay histories.
