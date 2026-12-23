# Holdings loss study and product opportunities (2026-12-21)

**Reviewed baseline:** `origin/main` at `a466050f612d4089ee7d0379a0f76bcad9935261`.
**Mode:** product investigation followed by implementation. Opportunities are hypotheses about value,
not evidence of demand: no user was interviewed and no usage was measured. Changes no roadmap status.

## Finding

Trading showed a **VaR (95%)** tile that could only ever read "—": `BuildBookRisk` set it to a constant.
The same day's baseline contained tested F# tail-loss and volatility-attribution functions
(`PortfolioRisk.WeightedHistory`, `Diversification`) with no production caller, a reader for stored
daily bars, and an authorized portfolio read. Nobody could ask what their holdings might lose, or why.
The provider comparison that sets Meridian apart also stopped short of portfolio risk.

## Capability map

"Read here" means the source was read for this review. "Register" relies on the
[brainstorm register](../brainstorms/README.md) and earlier reviews. No area was exercised with a live
provider or real account.

| Area | Maturity | Evidence | Gap that matters most |
| --- | --- | --- | --- |
| Acquisition and backfill | Implemented | Register | Remediation is not re-verified after a gap fill |
| Data quality and provider comparison | Implemented | Read here in part | Stops at research; does not reach the order path |
| Security Master | Implemented, very active | Open pull requests | Restatement effects still spreading to consumers |
| Discovery and Strategy Builder | Implemented | Read here | Reads fully adjusted or raw bars only; most vendors store split-adjusted |
| Backtesting and run comparison | Implemented | Read here in part | Cost realism in open work (#4427) |
| Portfolio | Implemented | Read here | No loss history before this change |
| Pre-trade risk | Implemented | Read here in part | Rules exist; headroom is not shown together |
| Margin and stress | Implemented | Read here in part | Hypothetical shocks only |
| Orders and paper execution | Implemented | Read here in part | Recovery in open work (#4466) |
| Accounting, close, reconciliation | Implemented | Register, open pull requests | Statement coverage in open work (#4382) |
| Treasury and liquidity | Implemented | Register | Capital ladder still takes pasted CSV |
| WPF desktop | Partial parity | Register | New shared reads reach it later |
| Alerting | Built, not wired | Register (`DEP-2`) | No hosted evaluation loop |

## Journeys examined

| Journey | Where it broke at the baseline |
| --- | --- |
| How bad could my holdings get? | Dead tile; export holdings and prices to a spreadsheet |
| What would this order do to that risk? | Order checks show limits and exposure, not loss history |
| Does the provider change my answer? | Answered for screens and backtests, not for holdings |
| Return to an investigation | Works where state is in the address; the new study follows that pattern |

## Alternatives considered

| Direction | Why not |
| --- | --- |
| Fill the existing tile with a number | One figure hides coverage, provider and sample size. It would look more certain than it is. |
| A separate risk workspace | An eighth destination, away from the holdings it describes. |
| **A study beside the holdings, linked from the order ticket** | Chosen. It reuses the page's scope and marks and shows its evidence. |

For the calculation, a fitted distribution was rejected because it adds an assumption nobody can
inspect. Shortening every history to the newest holding's was rejected because one recent purchase
would silently change everyone's figures.

## Opportunity portfolio

Effort: S days, M one to two weeks, L longer. **Built** items are in this change.

| # | Opportunity | For | Effort | Decision |
| --- | --- | --- | --- | --- |
| 1 | Replay stored daily moves on current holdings | Portfolio manager | M | **Built** |
| 2 | Attribute the bad-day loss to holdings and days | Risk reviewer | S | **Built** |
| 3 | Test whether the loss depends on the provider | Data steward | S | **Built** |
| 4 | Try a trade's effect on losses from the order ticket | Trader | S | **Built** |
| 5 | Show limit headroom across rules (`SOG-G2`) | Risk reviewer | M | Built 2026-12-22, per rule and symbol; per strategy is open |
| 6 | Give desktop the loss study over the same route | Desktop user | M | Built 2026-12-22 |
| 7 | Accept split-adjusted bars in discovery and readiness | Researcher | M | Now; needs a policy decision |
| 8 | Keep a loss study with its inputs, then compare two dates | Risk reviewer | M | Next |
| 9 | Compare realized daily P&L with the study's loss figure | Risk reviewer | M | Next; needs 8 |
| 10 | Reprice options in the study from retained volatility | Options trader | L | Later |
| 11 | Convert foreign holdings with dated FX closes | Global investor | M | Next; needs an FX source rule |
| 12 | Group losses by issuer and custom classification | Portfolio manager | S | Next |
| 13 | Flag degraded data in backtest preflight (`SOG-F1`) | Researcher | M | Next |
| 14 | Use a reconciled price in order collars (`SOG-O4`) | Trader | M | Next; governed |
| 15 | Pause strategy entries on degraded data (`SOG-G1`) | Strategy operator | M | Later; governed |
| 16 | Journal every risk decision for search (`SOG-G3`) | Reviewer | M | Next |
| 17 | Host the alert evaluation loop (`DEP-2`) | Operator | M | Built 2026-12-22 |
| 18 | Re-check a gap after its backfill (`DEP-9`) | Data steward | S | Now |
| 19 | Feed the capital ladder from commitments (`CAP-1`) | Treasurer | M | Next |
| 20 | Retain a close evidence certificate (`DEP-7`) | Accountant | M | Next, after #4382 |
| 21 | Warn before retention deletes a study's bars | Researcher | S | Next |
| 22 | Search settings from the command palette (`SET-6`) | New user | S | Next |
| 23 | Declare a price basis for Stooq and NYSE bars | Data steward | S | Now; verify vendor terms first |
| 24 | Remove the unused `Var95` contract field | Maintainer | S | Now |
| 25 | Fold Portfolio's stacked panels into chosen tasks | Everyone | M | Experiment |
| 26 | Suggest the smallest trade that meets a loss target | Portfolio manager | M | Experiment |
| 27 | Give one trust score per holding | Everyone | M | Reject: hides which check failed |
| 28 | Block orders on historical loss | Risk reviewer | M | Reject: a description of history is not a control |

## Ranked proposals

1. **Loss study (1–4).** Built together: a loss figure without drivers, coverage and a provider check
   invites misuse, and the order link puts it where the decision is made.
2. **Limit headroom board (5).** Utilization per rule already exists. Smallest step: rule, limit,
   used and time, for one account. Drop it if most rules cannot state a utilization.
3. **Data trust in preflight (13).** Smallest step: one two-provider divergence warns before a
   backtest. Drop it if warnings appear on most runs.
4. **Alert loop (17).** The registries are tested and unhosted. Smallest step: one objective writes to
   the notification center.
5. **Retained studies and realized comparison (8–9).** Smallest step: keep the digest and figures,
   then count days the loss was exceeded. Needs a retention decision.
6. **Desktop loss study (6).** Same route and contract. Needs Windows to verify.

## Built behavior and its evidence

| Item | Acceptance | Test |
| --- | --- | --- |
| 1 | Hand-worked long and short book gives 700 average and 600 edge loss; too little history gives no figure | `HoldingsLossStudyServiceTests` |
| 1 | HTTP study values holdings at the portfolio page's marks; other accounts and callers are refused | `WorkstationEndpointsTests.HoldingsLossStudy` |
| 2 | Parts add up to the whole, ties do not depend on row order, a short reduces the loss | `PortfolioScenarioTests`, service tests |
| 3 | Two feeds differing on one day give 750 and 900; neither is chosen | Service tests |
| 4 | A draft sell becomes a negative trade; an unmeasurable trade withholds the comparison | Service and `portfolio-loss-study` tests |

A separate AI review of the first version found that a tried trade could move the "holdings now"
figures and that a wholly unmeasured book could read as a zero loss. Both were fixed and have tests.
AI review is not independent human review.

![Loss study on a synthetic five-holding book with two trades tried](holdings-loss-study/after.png)

The page above was rendered in the browser's fixture mode with figures from the real study service
over synthetic bars. The running host answered the route, but holding positions on it needs a
database-backed Security Master, so held positions were tested through the HTTP test host instead.

## Leave unchanged

- Reconciliation, posting and order authority boundaries. The study reads and grants nothing.
- Refusal to substitute another provider or price basis. The study shows the choice instead.
- State in the address, seven top-level destinations, and shared contracts for both clients.

## Open questions

- Should discovery and readiness also accept split-adjusted bars (7)?
- Which FX source and closing time should convert foreign holdings (11)?
- Is 90% the right share of closes to require? It is a judgment, not a measured optimum.
