# Contractual income research

Use this single-period study to ask which funded cash flows to buy at today's dirty cost, how much cash arrives by a common horizon, and how alternative scenarios change the same portfolio. The public entry point is [IncomeStrategy.Evaluate](../../../src/Meridian.Backtesting/ContractualIncome/IncomeStrategy.cs). The example runs locally on .NET 10 without credentials.

## Reproduce the call decision

From the repository root, run the example or save its complete synthetic inputs to a new scratch file.

```sh
dotnet run --file docs/examples/contractual-income/Study.cs
dotnet run --file docs/examples/contractual-income/Study.cs -- --example > study.json
dotnet run --file docs/examples/contractual-income/Study.cs -- study.json
```

Change `study.objective` in the scratch file to `LowerScenarioReturn` and repeat the last command. Keep the projection packets intact. To change contract terms, generate new packets from the source.

The one-year example starts with 1,100 and allows one position. Both instruments have 1,000 principal. The 8% bond costs 1,050 and can be called at par after six months. The 2% loan costs 1,000. Financing costs 1% annually. Idle cash earns zero.

| Objective | Selected | Uninvested | No call ending value | Call scenario ending value |
|---|---|---:|---:|---:|
| CarryAndRoll | Bond | 50 | 1,119.50 | 1,084.79 |
| LowerScenarioReturn | Loan | 100 | 1,110.00 | 1,110.00 |

The call leaves just 40 of coupon against a 50 purchase premium and 5.21 of financing over 181 days. Returning principal releases the funding charge. The defensive score uses the lower return for each candidate across exactly these two paths. It gives no guarantee about other exercise dates or the worst portfolio outcome.

## Supply research inputs

- Use the [contractual cash-flow workbench and run store](../../domain/contractual-cash-flow-projection.md) for a security or loan. Supply the complete retained `ContractualCashFlowRun` as `baseRun`, with projection horizon omitted. For `stressRun`, use a distinct run ID with the same subject, terms version, currency and cutoffs with different selected exercise, reset scenario or prepayment assumptions. Omitting it reuses the base payments. Unselected options remain unexercised.
- Set the study date, same-day UTC knowledge cutoff and a later study horizon. Supply a same-day Discount definition and version from `ISecurityCurveStore` as `discountCurve`. Projection curves stay pinned inside each packet. Economic dates and recording times must respect the study cutoffs. A run can be computed later using these inputs. Replay checks consistency, and cannot authenticate the source or establish that the universe was historically investable.
- Enter a sourced, timestamped dirty purchase amount in contract currency for **one complete projected stream**, with accrued interest included. Convert percentage quotes and lot sizes before entry. `availableUnits` limits the number of identical streams that can be bought. Use one for an indivisible loan. Entry costs are basis points of dirty cost. Quotes, capacity and spread assumptions are researcher inputs. No price-history fallback is used.
- Set the budget, maximum number of positions, per-subject budget fraction, funding rate and optional minimum score. Rates, weights and returns are fractions except fields ending in `Bps`. A score must strictly exceed the hurdle. Scores sort descending with subject ID then kind as tie breakers. By default the engine buys whole units up to liquidity, cash and weight limits in rank order. Unallocated cash stays visible.

## Interpretation

| Objective | Numerator divided by dirty cost plus entry costs |
|---|---|
| NetCashIncome | Cash interest received less financing and entry costs. This includes accrued interest bought from the seller and can favor a near coupon even with a capital loss. |
| CarryAndRoll | Base cash receipts plus remaining dirty value less purchase amount, financing and entry costs. |
| LowerScenarioReturn | Lowest profit across base, stress and any additional paths, using the same initial cost. |

Entry is after as-of payments. The cash ladder includes gross receipts through the horizon inclusive. PIK increases balance and earns subsequent interest. It enters wealth through later principal or remaining value only. The ACT/365 simple financing charge applies to deployed dirty cost, released pro rata on principal reductions. Entry costs and financing appear separately from receipts. Ending cash plus terminal value equals starting budget plus profit. Returns use the full budget and are unannualized.

For a payment `d` days beyond the horizon, use today's discount factor at tenor `d` with Meridian's linear discount-factor interpolation. Multiply by `exp(-bps × d / 3,650,000)` for an assumed continuously compounded spread. Stress adds the study's parallel zero-rate shift first and the candidate's spread shift second. Rate and spread impacts isolate these two mark changes on the stress cash flows. A discount shock alone leaves forward resets unchanged. To change them, supply a corresponding projected rate scenario. The rolled value is a model mark. Total return can include convergence from an off-curve purchase price.

## Compare additional paths and exit assumptions

Use the same retained packets and study input as above. For a six-month comparison, change
`study.horizon` in the example to `"2026-07-01"`, set the bond's `dirtyCost` to 1000 and
`exitCostBps` to 100, then set
`study.additionalPaths` to the following array.

```json
[
  { "name": "Rates up", "rateShiftBps": 100, "overrides": {} },
  { "name": "Rates down", "rateShiftBps": -100, "overrides": {} }
]
```

At the original 1,050 ask, both instruments miss the six-month hurdle and the study holds
cash. At 1,000 the bond is selected. Ending value is 1,143.88 in the base case, 1,138.81
with rates up and 1,148.98 with rates down. The original call stress ends at 1,135.04
with no remaining mark or exit charge.

Each path starts from the base flows and spread, independently of the original stress.
For a subject-specific change, key an entry in `overrides` by the candidate's **base run ID**.
Its value can contain a `spreadShiftBps` and a full `run` with a new exercise, reset or repayment
assumption. Each replacement passes the same term, identity, cutoff and replay checks as a
stress run. The entire study fails on invalid evidence, including for unselected offers.

`LowerScenarioReturn` ranks by the lowest per-unit return across all supplied paths.
Read `additionalPerUnit` for the candidate outcomes and `additionalScenarios` for the
same holdings across paths. Named paths require greedy allocation without withdrawals.
The solver and withdrawal coverage still accept only base and stress. No probabilities,
automatic exercise choices or rebalancing are implied.

- Optional `minimumReturn` is an inclusive per-candidate total return floor on top of the
  strict score hurdle. It applies to the lowest return for defensive ranking and to base
  return otherwise. For example, set it to zero to screen capital losses when ranking by
  net cash income. Omitting it preserves existing behavior in both allocation methods.
- `exitCostBps` defaults to zero and must be in [0, 10000). It reduces only the remaining
  mark after rate and spread shocks. A fully called instrument has no exit charge.
  This adjustment affects profit and terminal value. It never generates cash for a withdrawal.
- `payments` breaks each gross receipt into interest, principal, redemption premium and
  prepayment penalty. Capitalized interest enters only on actual payment. With full curve
  coverage, profit equals entry edge (model value less all-in purchase cost) plus carry
  and roll, rate impact and spread impact, less funding and exit costs. When only remaining
  tenors are covered, entry model value, entry edge and carry and roll are null. No
  extrapolation is used. Missing remaining-tenor coverage still rejects the study.

## How this fits the existing tools

The retained-run comparer verifies both packets and reports their full-life, per-stream cash differences under `lifetimeComparison`. Those differences are per unit and can include payments beyond the study horizon. Portfolio results use the selected units, holding period and funding costs. When only discount assumptions change, omit the second packet and the comparison is null.

- [Arrangement valuation](../../../src/Meridian.Instruments/FixedIncome/ArrangementValuationEngine.cs) values hypothetical arrangements and calculates duration and spread sensitivities. This study uses the same `AlmEconomics.ShiftMultiplier` for the remaining tenor and takes projected cash from retained runs.
- [Whole-unit allocation](../../../src/Meridian.Optimization/Portfolio/WholeUnitAllocator.cs) minimizes deviation from target weights. Here the ranking itself determines which whole streams to buy first. There are no target weights.
- [Preferred ladder research](../../../src/Meridian.Backtesting/Research/PreferredLadderStudy.cs) compares trading variants on historical data. [Portfolio run studies](../../../src/Meridian.Backtesting/RunStudies/StrategyRunPortfolioStudyService.cs) combine existing strategy results. Neither is an exercise forecast for a debt contract.

## Capability boundaries

| Existing Meridian capability | Research use and remaining boundary |
|---|---|
| Security Master, direct lending and contractual projection | Single funded receive stream with complete payoff. Fixed, stepped, floating, dated spread changes, reference and all-in bounds, amortization, PIK, selected calls or puts and deterministic prepayments flow through the existing engine. Future principal advances require a commitment budget and are refused even if a coupon masks the outflow. Missing history or provider-controlled schedules remain subject to upstream blockers. |
| Stored curves and discounted cash-flow valuation | Reuse curve rules for constant-tenor roll and explicit spread stress. No inferred credit spread, default, recovery, option-adjusted valuation, stochastic exercise, mortgage waterfall or hedge optimization. |
| Advanced carry, covered calls and corporate-action replay | Existing yield inputs or proxies, option-chain simulations and equity events have separate assumptions. Preferred terms alone do not establish dividend declarations, arrears, entitlement dates or call consideration. Convertibles require underlying and exercise paths. Fund liquidity, volatility and capital structure trades need separate market and execution evidence. |
| Simulated portfolio and accounting | This study produces nonpostable scenario attribution. No ledger mutation, entitlement booking, live order, margin simulation, FX, reinvestment, forced sale, tax or executable exit quote. It does not certify paper or live eligibility. |

The study rejects invalid evidence across the entire universe, including truncated runs, changed stress terms, conflicting rate specifications, uncovered discount tenors, mixed currencies and multi-leg contracts. A valid study can hold only cash. Only the supplied stream is valued. Use candidates whose entire economics fit that representation.

See [executable financial checks](../../../tests/Meridian.Backtesting.Tests/IncomeStrategyTests.cs) for same-price coupon reversals, put and prepayment scenarios, floating resets, PIK, allocation limits and evidence failures.

## Match dated cash needs

Replace `"withdrawals": null` inside `study` with `"withdrawals": { "2026-07-01": 100 }`.
Use a text editor to preserve the original decimal representations in retained packets.
Reformatting amounts through floating-point JSON tools can break replay verification.
The 8% bond leaves 50 uninvested and pays 40 on July 1 under continuation.
The possible call would provide enough cash, but continuation leaves only 90.
The study skips the bond with reason `CashReserve` and selects the loan, which
leaves 100 uninvested and pays 10 that day. Inspect `coverage` for the 10 remaining
after withdrawal. Move the withdrawal to January 1, 2027 to allow the bond's
final repayment to fund it.

Each date must be after the as-of date through the horizon, with one positive amount
per date in study currency. Total needs cannot exceed the budget, so cash alone
is always feasible. Omit the schedule to keep the original allocation rule.
For each ranked candidate, the study limits whole units so cumulative cash after
withdrawals stays nonnegative at every deadline in both paths. Same-day receipts
settle before withdrawals. Funding is paid at the horizon. Unsold marks, unearned
coupons and subsequent repayments cannot cover earlier payments.

Coverage includes the horizon even without a payment due then. Its closing cash
equals scenario ending cash less cumulative withdrawals. The existing portfolio
returns and ending values measure investment results before external withdrawals.
The default greedy rule preserves rank order and does not search for an optimal combination or
revisit previously rejected candidates.

## Joint allocation across scenarios

Run the synthetic two-bond case with the existing HiGHS backend.

```sh
dotnet run --file docs/examples/contractual-income/Study.cs -- --complementary
```

Each bond costs 100 and pays a semiannual coupon of 5. Exactly one pays back
100 at midyear in each supplied path. With 200 to spend, either purchase on
its own leaves a shortfall of 5 in one path after withdrawing 110. Buying
both leaves **zero cash cushion** on that date in both paths. The remaining
bond pays 105 at year end. Profit is 15 (7.5% of the budget). These exercise
paths are synthetic assumptions. If both bonds continue, the pair cannot
meet that withdrawal.

Omitting `study.allocationMethod` selects `GreedyV1`. Set it to
`ScenarioOptimizedV1` to jointly choose quantities subject to the same strict
per-candidate hurdle, inventory, weight, budget and position limits. Both
paths must cover every withdrawal and horizon funding, even when there are
no withdrawals. Only settled cash counts. The objectives use study currency.

- `NetCashIncome` maximizes base cash interest less entry and funding costs.
- `CarryAndRoll` maximizes base investment profit including residual marks.
- `LowerScenarioReturn` maximizes the smaller of the two portfolio profits.
  The fixed budget makes this equivalent to maximizing the lower return.

The optimized study retains solver identity and tolerances. It fails closed
on solver failure, a dense model over four million coefficients, a decimal
constraint breach, a profit or income discrepancy of half a cent or more,
or a result worse than cash or a feasible greedy allocation. Decimal replay
checks feasibility and accounting. Optimality relies on the solver within
its tolerances. Equivalent optima may have different holdings.
