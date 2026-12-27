# Keeping scenarios and comparing choices (2026-12-24)

**Reviewed baseline:** `origin/main` at `ba8e244a`.
**Mode:** product investigation followed by implementation. Opportunities are hypotheses about value, not
evidence of demand: no user was interviewed and no usage was measured. Changes no roadmap status.

## Finding

Meridian could price a hypothetical fall for current holdings, options included, and then forgot it. The page
kept the question in its address but not the holdings, prices or answer. So nobody could say whether risk had
grown since last month, or why, and nobody could check an earlier figure. Comparing two hedges meant running
the page twice and copying numbers out.

Two earlier reviews put retained scenarios next, once #4484 settled how margin runs are kept. #4484 has
merged.

## Capability map

Source, tests and documentation were read. The portfolio page was run.

| Question | Owner now | Kept? | Options | Several choices at once |
| --- | --- | --- | --- | --- |
| What would a move I choose do? | `HoldingsScenarioService` | **Added here** | Yes | **Added here** |
| What did past days or periods do to these holdings? | Loss study, period replay | No | Replay only | One set of trades |
| Would a broker account breach modeled maintenance? | `Meridian.Risk/Scenarios` | Yes, with verification | Held at reported value | Up to several proposals |
| What do rates and spreads do to bonds? | `BondPortfolioRiskService` | No | Not applicable | No |
| Can declared obligations be met? | Asset-liability analysis, cash ladder, receipt stress | Yes | Not applicable | Receipt stress only |
| How likely is any of it? | Nobody, by choice | | | |

## Scenarios used to test the design

| Question | Behavior now | Evidence |
| --- | --- | --- |
| I sold a third and prices rose. Is my 20% fall worse? | 5,400 better: 9,400 from holdings, -6,000 from prices, 2,000 from the overlap | Hand-worked test |
| An option aged 73 days and its volatility rose | The kept result is reproduced from its own date; all of the change is market | Separate Python figures |
| A holding lost its price since | Shown as coverage, never as lower risk | Hand-worked test |
| Everything was sold | Today loses nothing, and all of the difference is holdings | Hand-worked test |
| The model changed after keeping | Both columns use today's model; the kept figure stays and the gap is stated | Service test |
| A kept file was edited or damaged | Refused with the reason | Service and HTTP tests |
| Another account, or no trade access | Not found, or refused | HTTP tests |
| Paper holdings against broker holdings | Refused | Service test |
| Half sold, or a put bought? | Same conditions side by side, with the cash each takes | Separate Python figures |
| A hedge the book cannot pay for | The shortfall is stated and marked as borrowed | Hand-worked test |
| A choice names a symbol with no price | That column is not measured; the others stand | Service and browser tests |
| The operator acts on a result | No route from here to an order | Comparison routes are declared non-mutating |

![A kept scenario against today on a synthetic book](holdings-scenario-records/since.png)

![Two choices beside doing nothing on a synthetic book](holdings-scenario-records/choices.png)

The pages were rendered in a browser on the demo host, with figures from the real service and store over a
synthetic book that changed in between. The demo's own paper book is empty and has no price feed. A separate
AI review found eleven problems, three of which could show a wrong or misleading figure. All were fixed. AI
review is not independent human review. With 500 holdings, 400 of them options, each operation took under two
seconds on four cores.

## Alternatives considered

| Direction | Why not |
| --- | --- |
| Keep only the result | It could be read but never checked, or compared fairly with today. |
| Keep the browser's figures | The client could keep figures the host never produced. The host prices again instead. |
| A second store beside the margin one | Two sets of durability rules. Both now use `WriteOnceJsonStore`. |
| A database table | Records are small, per account and never queried across accounts. No migration was needed. |
| Spread the overlap over the other parts | It would invent a cause. The remainder is shown, as elsewhere in the scenario. |
| Rank choices by loss avoided per unit of cost | The order would depend on conditions the user happened to type. |
| Monte Carlo | Still no sourced distribution or correlations. |

## Opportunity portfolio

Effort: S days, M one to two weeks, L longer. **Built** items are in this change.

| # | Opportunity | For | Effort | Decision |
| --- | --- | --- | --- | --- |
| 1 | Keep a scenario with every input it read | Risk reviewer | M | **Built** |
| 2 | Work a kept scenario out again and say if the model disagrees | Auditor | S | **Built** |
| 3 | Explain why the same assumptions cost more or less today | Portfolio manager | M | **Built** |
| 4 | Compare several trades under several conditions | Trader | M | **Built** |
| 5 | Show the cash each choice takes and what it would have to borrow | Treasurer | S | **Built** |
| 6 | Try choices on kept holdings, not only today's | Risk reviewer | S | **Built** |
| 7 | Give desktop all four studies over the same routes | Desktop user | M | Now; needs Windows |
| 8 | Keep period replays through the same store | Risk reviewer | S | **Built** 2026-12-25 |
| 9 | Chart one kept scenario against each later month | Portfolio manager | M | Next; needs a schedule and 8 |
| 10 | Keep a comparison of choices, then show what was done | Auditor | M | Next |
| 11 | Charge an interest rate the user enters on what a choice borrows | Leveraged investor | S | Next; needs a horizon rule |
| 12 | Show modeled margin room beside each choice | Leveraged investor | L | Next; governed, needs options in the margin model |
| 13 | Include bonds through the bond repricing service | Fixed-income analyst | M | Next; scopes must match exactly |
| 14 | Convert foreign holdings with a dated rate and shock it | Global investor | M | Next; needs an FX source rule |
| 15 | Group losses by issuer and classification | Portfolio manager | S | Next |
| 16 | Compare a result under each provider's prices | Data steward | M | Next |
| 17 | Find the smallest trade that keeps a loss within a limit | Trader | M | Experiment; answers are not unique with options |
| 18 | Search combined price and volatility moves for the nearest breach | Risk reviewer | M | Next |
| 19 | Project income, financing and maturities by month | Treasurer | L | Later; several owners |
| 20 | Stress a missed coupon and its effect on cash | Treasurer | M | Later; receipt stress covers the declared case |
| 21 | Carry a kept scenario into a report as labelled evidence | Reporter | M | Later; reporting must accept hypotheticals |
| 22 | Read exercise style and deliverable from the Security Master | Options trader | S | Next |
| 23 | Delete a kept scenario | Portfolio manager | S | **Built**, by the owner's decision. Nothing expires on its own |
| 24 | Expose kept scenarios to MCP clients, read only | Researcher | S | Later |
| 25 | Recommend the best choice | Everyone | M | Reject: it needs probabilities nobody has |
| 26 | Block orders when a kept loss is exceeded | Risk reviewer | M | Reject: a hypothetical is not a control |

## Ranked proposals

1. **Keep, reproduce, explain (1–3).** Built together: a kept figure that cannot be checked or explained is a
   screenshot. Accept when the parts add up and no input is read live. Reject if marks could not be captured.
2. **Choices side by side (4–6).** Built with it because both need one fixed starting point.
3. **Keep replays, and follow one scenario over time (8, 9).** The store and the explanation already exist.
4. **Desktop (7).** Same routes and contracts; no product logic to write.
5. **Margin room per choice (11, 12).** The next question for a leveraged account. Reject a figure that
   treats options at reported value beside one that reprices them.
6. **Bonds and foreign holdings (13, 14).** The two largest groups still left out by name.

## Leave unchanged

- The scenario's arithmetic and `holdings-scenario/1`. Its results are the same before and after this change.
- Margin runs' file format, location and messages, although the code that writes them is now shared.
- No substitution of a price, provider or exchange rate, and no recommendation.
- Separate authorization for every order. No study reaches one.

## Limits and open questions

- Anyone who can view a portfolio's trades can keep and delete its scenarios. There is no limit on how many.
- The digest shows damage or an edit. Someone who can write the file could also rewrite the digest.
- A record is found under the scope it was kept in. Whole-book records are not shown once the host is linked to
  a broker account, and return if it is unlinked.
- A share split appears as offsetting parts. It is recognized from the change in quantity and price, not from
  recorded corporate actions, so a real trade can look like one. A renamed security shows as closed and opened.
- Worst case is limited by the conditions entered. A worse one is not searched for (18).
- The page lists the newest 100. Older ones are counted but not listed.
