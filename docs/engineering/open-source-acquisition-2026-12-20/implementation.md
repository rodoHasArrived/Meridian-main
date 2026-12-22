# Selected implementation and financial decision record

**Decision:** acquire scenario expected-shortfall allocation from the already integrated HiGHS
solver, through the existing Optimization and QuantScript boundaries. **Risk tier:** Level 2.
The assessment's initial source baseline is `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`.
Publication refresh and actual execution evidence are recorded in [validation.md](validation.md).

## Reuse and scope

The incorporated numerical machinery is the unmodified `Highs.Native` 1.16.1 wrapper and native
LP solver at reviewed upstream commit `ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da`. No package
version changes, new runtime, Python framework or competing financial store is introduced.
The [component record](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md) identifies exact
source files, MIT notices, declared transitive dependencies, assets and upgrade tests.

HiGHS supplies LP algorithms, presolve, numerical factorization, model/status handling and primal/dual
extraction. Meridian supplies original typed scenario contracts, financial admission, LP translation,
decimal/currency verification and the existing-worker entry point. Riskfolio-Lib and PyPortfolioOpt
are pinned formulation/reference investigations; their code is not copied, linked or executed.
This extends an existing acquisition rather than claiming the native solver was introduced here.

The avoided engineering work is development and maintenance of a general-purpose LP solver, its
native runtime/bindings, numerical status handling and dual extraction. That represents substantial
specialized work, but the days/weeks in the register are subjective estimates, not measured savings.
Implementing the small scenario-to-LP mapping remains Meridian's responsibility.

## Financial formulation

For asset weights `w`, complete scenario return vectors `r_s`, explicit probabilities `p_s`,
confidence `c` and tail mass `a=1-c`, minimize:

`t + sum(p_s * z_s) / a`, with `z_s >= -r_s·w - t` and `z_s >= 0`.

Weights sum to one and satisfy nonnegative asset/group bounds. Optional constraints require
`sum(p_s*r_s)·w >= MinimumExpectedReturn` and cap the same expected-shortfall objective.
All returns share a declared simple-return horizon and income/price/fee basis. Currency is explicit
and identical across the request/assets. There is no inferred leverage, FX, tax or price conversion.

The largest absolute supplied return is retained as `LossScale`, using 1 when every return is zero. Normalizing returns before
forming mean coefficients avoids decimal underflow such as `.5m * 1e-28m` occurring before scaling.
The native LP and existing continuous optimality checks use binary64. Only usable solver output
proceeds to financial verification.

The independent verifier derives each portfolio loss from the original decimal inputs and
published weights. It sorts losses descending, consumes exactly `1-c` probability including
fractional mass at a cutoff, and computes the lower loss quantile separately from the LP threshold.
It does not trust the solver's threshold/excess variables as the financial oracle. Tied losses use
ordinal scenario identity for deterministic contribution reporting; the aggregate risk is invariant.

Independently calculated fixtures include:

| Fixture | Independent expectation |
| --- | --- |
| Two equally likely losses `0.25w-0.05` and `0.10-0.20w`, confidence 0.5 | Intersection `w=1/3`; ES=`1/30` |
| Worst 25%: 10% probability at loss 0.10, then 15% of a 20% row at 0.04 | ES=`(0.10*0.10+0.15*0.04)/0.25=0.064` |
| Losses `0.4w` with probability 0.005 and `0.1(1-w)` with probability 0.995, confidence 0.95 | A weight 1; ES=0.04 |
| Same losses, first probability 0.02 | A weight 0.2; ES=0.08 |
| Risky asset mean 0.10 against zero-return cash, minimum mean 0.05 | Risky weight 0.5; tail loss 0.10 |
| 128 seeded two-loss portfolios with magnitudes `a,b`, equal probabilities, confidence 0.5 | `wA=b/(a+b)` and `ES=a*b/(a+b)` |

## Independent monetary checks

Decimal arithmetic has finite precision. Reusing the same rounded fraction on both sides would
not constitute independent monetary evidence. Currency losses are therefore recomputed from
`AllocatedValue * original scenario return`, with their own ordering for the monetary tail.
Each scenario, weighted mean, tail objective, asset/group bound, conservation check, return floor
and risk cap must also meet the original-currency budget. A representable disagreement larger
than the declared budget withholds the entire plan.

Review deliberately exercised three extreme but independently calculable cases:

1. A 0.25 allocation, return `-1e-28` and portfolio value `1e28` imply a USD 0.25 loss;
   multiplying weight by return first rounds to zero. The result now fails verification.
2. Equal probabilities on `-1e-28` and `+3e-28` imply a mean `1e-28`, or USD 1 at that value.
   Naive decimal multiplication before scaling rounds the mean up to USD 2. The corrected model
   rejects a USD 2 floor while preserving a feasible USD 1 floor.
3. A 1%-probability gain of USD 0.25 can disappear from a rounded scenario fraction while its
   USD 0.0025 contribution to the mean remains below one cent. Per-scenario checks detect it even
   when aggregate tail/mean comparisons would not.

Default weight tolerance is `1e-8`; return tolerance is that times `min(1, LossScale)`.
Default monetary tolerance is 0.01 in the supplied currency; caller bounds are explicit.
Both relevant budgets must pass. These checks establish bounded feasibility and representation
consistency. They do not guarantee an allocation within one cent of the exact mathematical optimum.

## Continuous optimality roundoff policy

The existing KKT checker used a constant eight-epsilon allowance at a zero original gradient.
The two-regime suite and 32-asset/256-scenario probe exposed valid-looking native dual residuals
too large for that allowance, while tiny relative to original costs. In the retained larger
fixture, one coordinate's compensated residual was `1.6768433429986684e-14` over 23 nonzero terms;
exact rational recomputation of the stored binary64 operands gave `1.6764215653000728e-14`.
Most error therefore arrived in the native certificate, rather than in Meridian's summation.

The new bounded numerical policy is eight binary64 epsilons per actual nonzero dual contribution,
capped by both the local dual-term magnitude and the largest nonfixed original linear cost in
that variable's connected decision component. Fixed columns do not connect otherwise independent
blocks; fixed reduced-cost checks can receive adjacent scale without transmitting it back into
free variables. Padded zero rows contribute no allowance. A zero objective receives none.
No feasibility tolerance is widened and no gross dual magnitude normalizes the residual.
Primal feasibility, complementarity, objective agreement/gap and original financial checks remain.

Independent adversarial review found and reproduced an inherited masking problem: cancelling
duals plus an unrelated `1e20` cost could conceal a unit error on a zero-cost carry variable.
The component-local cap rejects fixed-cost, free-cost and shared-fixed-column variants. Durable
tests also reject material errors under objective rescaling and large cancelling multipliers.

This is a numerical policy, not a formal bound on arbitrary native factorization error or an exact
optimality proof. [Higham's summation analysis](https://nhigham.com/wp-content/uploads/2023/10/high93s.pdf)
explains operation-count and cancellation effects; it does not establish an error theorem for
this HiGHS execution. Ill-conditioned models can still be refused or require further analysis.

## Authority, usability and failure behavior

The new workflow returns an analytical allocation proposal. It references no ledger, storage,
execution or Security Master implementation. It cannot create orders, accounting entries,
authoritative holdings or approvals. It does not activate Quant Lab in production.

`MinimizeExpectedShortfall(request)` runs through the existing QuantScript isolated worker.
The [worked example](../../examples/quant-script/README.md) and standalone probe make the capability
discoverable and reproducible in the permitted research/development environment. Only
`IsUsable=true` carries a plan; infeasible, unavailable, timeout, cancelled, malformed or rejected
results cannot substitute an equal-weight portfolio. Caller inputs are defensively copied before
solving. The returned frozen snapshot is in-memory replay evidence, not durable vault retention.

The existing adapter imposes a time limit and discards cancelled results after native return.
The pinned upstream wrapper supports cooperative cancellation, but this batch does not wire it.
The isolated worker retains its own timeout/resource enforcement. Admitted sizes are at most
256 assets, 2,000 scenarios and 256 groups; those bounds are not production latency guarantees.

## Alternatives and follow-up boundaries

A two-asset closed-form helper would be simpler, but cannot handle many scenarios, unequal
probabilities, fractional tails and joint constraints. A standalone Python Riskfolio/PyPortfolioOpt
service would duplicate an already working solver/runtime boundary and add environment/licensing
maintenance. Replacing the numerical solver or authoritative portfolio infrastructure was unnecessary.

Follow-ups belong in separate reviewed batches: guarded allocation-to-lot conversion, retained
scenario-vault integration, native cooperative cancellation, infeasibility explanations, calibrated
scenario acquisition and approved UI configuration. [roadmap.md](roadmap.md) ranks these against
instrument, provider, accounting-verification and analytical-workbench acquisitions.
