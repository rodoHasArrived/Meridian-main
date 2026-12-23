# Replaying a past period on current holdings (2026-12-23)

**Reviewed baseline:** `origin/main` at `fc5571f0`.
**Mode:** product investigation followed by implementation. Opportunities are hypotheses about value, not
evidence of demand: no user was interviewed and no usage was measured. Changes no roadmap status.

## Finding

Meridian could say what one bad day, or one chosen shock, would do to current holdings. It could not say
what a bad month would do. Losses that build over weeks, options that lose time while prices fall, and the
low point an end figure hides were not described anywhere.

| Study | Question | Options | Length |
| --- | --- | --- | --- |
| Losses on past market days | How bad are the worst single days? | Left out | One session |
| What if the market moves | What would a shock I choose do? | Repriced | One jump |
| **Replay a past period** | What would a real stretch do, and which was worst for me? | Repriced daily | 2 to about 1,000 sessions |

## Capability map

Source and documentation were read; only the portfolio page was run.

| Area | State | Limit that matters here |
| --- | --- | --- |
| Market data, quality, reconciliation | Implemented | Daily bars differ by provider; studies must show it |
| Security Master | Implemented | Dated ticker identity is available and used here |
| Research, backtests, discovery | Implemented | History readers were not used for holdings beyond single days |
| Portfolio, scenario, loss study, allocation | Implemented | Stacked panels; no multi-day loss |
| Risk limits, orders, paper execution | Implemented | Limits rightly ignore hypothetical studies |
| Accounting, close, treasury, liabilities | Implemented | Heavy open work: #4599, #4600, #4606, #4382 |
| Desktop | Partial parity | Has the loss study only |

## Scenarios used to test the design

| Question | Behavior now | Evidence |
| --- | --- | --- |
| The end is a gain but the middle was not | Lowest point and date beside the end figure | Hand-worked test |
| The market's worst month was not mine | The search ranks by today's holdings, shorts included | Hand-worked test |
| A hedge fixes one period and creates another | The new costliest stretch is listed | Hand-worked tests |
| An option expires halfway | Keeps its exercise value; later prices do not matter | Exercise-value tests, morning and evening |
| A holding did not exist then | Left out by name until the user names a stand-in | Service and browser tests |
| Two providers disagree about the period | Both moves shown; neither chosen | Service test |
| A provider stopped early | The search says what it could not look through | Service test |
| The ticker belonged to another company | Left out with the date | Service test |
| Another account, or no trade access | Refused | HTTP test |

![Costliest stretch on a synthetic four-holding book](holdings-period-replay/after.png)

The page was rendered in a browser with figures from the real service over synthetic bars. A separate AI
review found twelve problems, four of which could show a wrong or missing loss. All were fixed. AI review
is not independent human review.

## Alternatives considered

| Direction | Why not |
| --- | --- |
| Extend the loss study to longer moves | Overlapping multi-day windows make its tail average hard to read, and it leaves options out. |
| Give the scenario presets such as "2008" | Preset shocks invent one number for every symbol. Stored closes give each its own. |
| Pick a stand-in automatically by sector or correlation | It would hide an assumption that often decides the answer. |
| Read option volatility from a stored index | Needs a sourced rule for strikes and expiries. The user sets the change instead. |
| **A replay beside the other two, one shown at a time** | Chosen. Three stacked forms became one selector, and links carry inputs between them. |

## Opportunity portfolio

Effort: S days, M one to two weeks, L longer. **Built** items are in this change.

| # | Opportunity | For | Effort | Decision |
| --- | --- | --- | --- | --- |
| 1 | Replay a dated period on current holdings, options included | Portfolio manager | M | **Built** |
| 2 | Find the stretch that would have cost these holdings most | Risk reviewer | M | **Built** |
| 3 | Name stand-ins for missing history | Portfolio manager | S | **Built** |
| 4 | Show when a trade moves the costliest stretch | Trader | S | **Built** |
| 5 | Continue from a bad day, and into a scenario | Everyone | S | **Built** |
| 6 | Show one loss study at a time | Everyone | S | **Built** |
| 7 | Give desktop the replay and scenario over the same routes | Desktop user | M | Now; needs Windows |
| 8 | Keep a study with its inputs and compare two dates | Risk reviewer | M | Next, after #4484 |
| 9 | Check a stand-in against the shared history of both symbols | Portfolio manager | S | Now |
| 10 | Replay margin room and calls along the path | Leveraged investor | L | Next; governed, after #4484 |
| 11 | Compare whole replays under each provider | Data steward | M | Next |
| 12 | Read option volatility from retained history | Options trader | L | Later; needs a sourced rule |
| 13 | Convert foreign holdings with dated rates | Global investor | M | Next; needs an FX source rule |
| 14 | Include bonds through retained curves | Fixed-income analyst | L | Later |
| 15 | Backfill the missing history from the result | Researcher | S | Now |
| 16 | Group replay losses by issuer and classification | Portfolio manager | S | Next |
| 17 | Use split-adjusted closes for option underlyings | Options trader | S | Next; needs a source that has both |
| 18 | Cache parsed daily bars between studies | Everyone | M | Next; measure first |
| 19 | Warn before retention deletes a study's bars | Researcher | S | Next |
| 20 | Compare realized results with what a study showed | Risk reviewer | M | Later; needs 8 |
| 21 | Statement transaction history panel | Accountant | S | Next |
| 22 | Economic-event coverage panel for posted journals | Accountant | S | Next |
| 23 | Create and clear execution overrides in Trading | Trader | M | Next; governed |
| 24 | Fold the rest of Portfolio's panels into tasks | Everyone | M | Experiment |
| 25 | Score how likely a period is to repeat | Everyone | M | Reject: nothing here supports a probability |
| 26 | Block orders on a replayed loss | Risk reviewer | M | Reject: a hypothetical is not a control |

## Ranked proposals

1. **Period replay (1–6).** Built together. A period figure without its low point, gaps and next step misleads.
2. **Stand-in check (9) and backfill link (15).** Smallest step: show how the pair moved over the history
   they share. Drop 9 if users already know their stand-ins.
3. **Desktop replay and scenario (7).** Same routes and contracts.
4. **Retained studies (8, 20).** One retention contract shared with margin runs, not a second one.
5. **Margin along the path (10).** The question a leveraged investor asks next. Needs a governed margin model.
6. **Provider comparison (11).** Reject if single-holding differences already answer it.

## Leave unchanged

- No substitution of a price, provider, price basis, exchange rate or stand-in without the user asking.
- State in the address, seven top-level destinations, and shared contracts for both clients.
- Separate authorization for every order. No study reaches one.

## Limits and open questions

- One volatility change applies to every option for the whole period.
- The largest replay accepted, about 138,000 option values, took about 5 seconds on four cores.
- 90% coverage, seven days and the 150,000 limit are judgments, not measured optimums.
- With two holdings, a date only one has a close for is left out without being counted as skipped.
