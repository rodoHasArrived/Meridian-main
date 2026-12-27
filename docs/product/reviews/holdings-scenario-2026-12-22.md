# Holdings scenario and forward-looking analysis (2026-12-22)

**Reviewed baseline:** `origin/main` at `2ff4a800`.
**Mode:** product investigation followed by implementation. Opportunities are hypotheses about value,
not evidence of demand: no user was interviewed and no usage was measured. Changes no roadmap status.

## Finding

`Scenarios.Evaluate` in `Meridian.FSharp` can revalue shares, options and bonds together. It is tested and
benchmarked, and nothing outside its tests and benchmark called it. Every scenario tool an operator could
open left options out:

| Tool | Question | Options |
| --- | --- | --- |
| Margin stress (`LinearAccountStressModel`) | Would a broker account breach modeled maintenance? | Held at reported value |
| Holdings loss study | What did past days do to today's holdings? | Left out |
| Bond risk (`BondPortfolioRiskService`) | What would rates and spreads do to an account's bonds? | Not applicable |
| Asset-liability analysis, cash ladder, receipt stress | Can declared obligations be met? | Not applicable |

So the holding whose behavior in a fall is hardest to guess was the one nothing described, and nobody
could check whether a hedge worked.

## What is authoritative

| Information | Owner | Used here |
| --- | --- | --- |
| Holdings, cash, value, currency | Authorized portfolio read behind the Portfolio page | Copied, never written |
| Marks and their times | Quote and trade collectors, or the broker's report | The mark the page shows |
| Instrument class and currency | Security Master | Decides what may be priced |
| Option arithmetic | `Meridian.FSharp.Pricing` | Reused; tree volatility solve added |
| Maintenance, financing, cures | `Meridian.Risk/Scenarios` | Unchanged and linked |
| Bond revaluation | `Meridian.Instruments/FixedIncome` | Unchanged; bonds are referred to it |

## Scenarios used to test the design

| Question | Behavior now | Evidence |
| --- | --- | --- |
| Leveraged shares fall 20% | 150,000 of shares and 50,000 borrowed lose 30,000, 30% of equity | Hand-worked test |
| What fall loses 30% of equity? | -20%, the inverse of the above | Hand-worked test |
| Prices, volatility, rates and time move together | Each effect alone, plus a stated remainder | Independent Python figures |
| A put deep in the money after a crash | Worth its exercise value at once, not the lower held-to-expiry value | Hand-worked limit |
| Does this hedge work? | Both outcomes side by side; the loss limit stops being reachable | Independent Python figures |
| A sold straddle | Reached in both directions, or before prices move when volatility jumps | Numerical integration |
| Option and share priced hours apart | Repriced, and flagged | Service test |
| A holding with no price, in another currency, or a bond | Named and left out; coverage stated | Service test |
| Someone without trade access, or another account | Refused | HTTP test |
| The operator acts on the result | No route from here to an order | Route is declared non-mutating |

Margin breach, haircuts, funding shortfalls, delayed receipts and defaults already have owners in the tools
above and were not rebuilt.

![Scenario on a synthetic five-holding book with a put tried as a hedge](holdings-scenario/after.png)

The page was rendered in a browser with figures from the real service over a synthetic book. A separate
AI review found eight issues, including calls on dividend payers left out with the wrong reason and two
currencies added together when a book states none. All were fixed. AI review is not independent human review.

## Alternatives considered

| Direction | Why not |
| --- | --- |
| Expose `Scenarios.Evaluate` as it is | It needs issuer, sector and liquidity inputs the portfolio read does not have. Filling them in would invent data. |
| Add options to the margin stress model | Its answer is a closed form that is exact only for linear holdings, and #4484 is changing its runs. |
| Monte Carlo | Needs a distribution and correlations nobody has sourced. A price and volatility grid answers the same question with visible assumptions. |
| **A bounded service beside the loss study** | Chosen. It shares the page's book, marks and inputs-in-the-address pattern. |

## Opportunity portfolio

Effort: S days, M one to two weeks, L longer. **Built** items are in this change.

| # | Opportunity | For | Effort | Decision |
| --- | --- | --- | --- | --- |
| 1 | Reprice current holdings, options in full, under chosen conditions | Portfolio manager | M | **Built** |
| 2 | Attribute the change to each factor with a stated remainder | Risk reviewer | S | **Built** |
| 3 | Show the change across a price and volatility grid | Options trader | S | **Built** |
| 4 | Find the price move that reaches a chosen loss | Risk reviewer | S | **Built** |
| 5 | Compare holdings with and without a trade or hedge | Trader | S | **Built** |
| 6 | Replay a dated past period's moves on holdings and their options | Portfolio manager | M | Built 2026-12-23: [review](holdings-period-replay-2026-12-23.md) |
| 7 | Keep a scenario with its inputs and compare two | Risk reviewer | M | Built 2026-12-24: [review](holdings-scenario-records-2026-12-24.md) |
| 8 | Include an account's bonds through the bond repricing service | Fixed-income analyst | M | Next |
| 9 | Give desktop the scenario over the same route | Desktop user | M | Next; needs Windows |
| 10 | Convert foreign holdings with a dated rate and shock it | Global investor | M | Next; needs an FX source rule |
| 11 | Use broker option values in margin stress | Leveraged investor | L | Next; governed |
| 12 | Read exercise style and deliverable from the Security Master | Options trader | S | Next |
| 13 | Scale volatility changes by time to expiry | Options trader | M | Later; needs a sourced rule |
| 14 | Price dated dividends per symbol instead of one yield | Options trader | M | Later |
| 15 | Rank hedges by cost per unit of loss avoided | Portfolio manager | M | Experiment |
| 16 | Group scenario losses by issuer and classification | Portfolio manager | S | Next |
| 17 | Compare the result under each provider's marks | Data steward | M | Next |
| 18 | Project income, financing and maturities by month under a scenario | Treasurer | L | Later; several owners |
| 19 | Link a scenario loss to margin headroom for the same account | Leveraged investor | M | Next, after 11 |
| 20 | Sweep a margin scenario over price and financing rate | Leveraged investor | S | Next, after #4484 |
| 21 | Reprice futures and VIX options from futures prices | Options trader | M | Later; needs futures marks |
| 22 | Expose the scenario to MCP clients | Researcher | S | Later |
| 23 | Simulate paths with fitted correlations | Quant | L | Reject for now: no sourced parameters |
| 24 | Block orders when a scenario loss is too large | Risk reviewer | M | Reject: a hypothetical is not a control |

## Ranked proposals

1. **Option-aware holdings scenario (1–5).** Built together: a loss without its causes, its shape or a way
   to test a fix does not support a decision.
2. **Dated period replay (6).** The per-symbol moves this change accepts are the seam. Reject if most
   holdings lack history for the periods people ask about.
3. **Retained scenarios (7).** Use one retention contract with margin runs, not a second one.
4. **Bonds in the same view (8).** Combine results from the existing service. Reject if account and
   portfolio scopes cannot be matched exactly.
5. **Provider comparison (17).** Meridian's distinguishing evidence, applied to a loss figure.
6. **Options in margin stress (11, 19).** The largest remaining gap for a leveraged account. Needs review
   of what a closed-form threshold means once holdings are nonlinear.

## Leave unchanged

- The margin model's closed forms, version 3 fingerprints and native-currency separation.
- Refusal to substitute a price, provider or exchange rate.
- Separate authorization for every order. No scenario result reaches one.

## Limits and open questions

- One volatility change for every strike and expiry understates how near expiries move in a real fall.
- Exercise style comes from a short list of index roots. The Security Master should own it (12).
- One worst-case run repriced 400 options, with the grid and loss search, in 1.5 seconds on four cores.
- 128 tree steps, the 1% search step and the one-hour mark warning are judgments, not measured optimums.
- Should an option worth only its exercise value be repriced at a volatility the operator supplies?
