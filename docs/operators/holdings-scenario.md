# What if the market moves

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

Portfolio → **What could these holdings lose?** → **Moves I choose** answers: if prices, volatility, interest rates or the calendar
changed, what would the holdings you have now gain or lose, options included? It creates no order, saves a
result only when you keep it, and no risk limit uses the result. Every figure is hypothetical.

## Run a scenario

1. Open Portfolio, on the whole book or one account.
2. Enter a price change. The other changes start at zero.
3. Optionally give some symbols their own change, such as `AAPL -40, MSFT -10`. A symbol's options follow it.
4. Optionally enter trades to try, such as `AAPL -50, SPY270618P00500000 2`. A minus sign sells.
5. Optionally enter a loss to look for, as a percentage of portfolio value.
6. Select **Reprice holdings**.

You need permission to view trades. The address keeps your inputs, so you can bookmark a scenario.
Reopening runs it again on the holdings and prices you have then. To have today's result later,
[keep it](#keep-a-result-and-see-what-changed). From an
order ticket in Trading, **See how this order would change a market fall** opens the draft here in a new tab.

### On the desktop

Open Portfolio → Aggregate portfolio and select the **What if the market moves** tab under the positions. It uses the same
calculation, asks for the same inputs and shows the results kept in the browser, and the browser shows those kept
here. To act on a kept one, select its row and then a button below the list. It covers the account selected in the
operating context, or every position you can read when none is; the panel says which. Tables take the place of the bar
chart and heatmap. Comparing sets of trades is in the browser only.
The desktop does not keep the inputs when you leave the page.

## Read the result

| Figure | Meaning |
| --- | --- |
| Change in value | What the holdings would gain or lose with every change applied. |
| From prices, volatility, interest rates or time alone | The same with only that change applied. |
| Only when they change together | What is left. These parts compound, so they do not add up without it. |
| Options bend the result | What prices alone would do if each option kept today's sensitivity (delta). The gap is what a delta-only estimate misses. |
| What it takes to lose | The nearest fall and the nearest rise, the same for every symbol, that reach your loss. |
| How it varies | The change in value across price moves and volatility changes. |

With trades, each figure is shown for the holdings now and after the trades. A trade never changes the
"Holdings now" figures.

## Keep a result and see what changed

Give the result a name and select **Keep this scenario**. Meridian prices your holdings again at that moment
and keeps the result with the holdings, prices and instrument facts it used. A kept scenario belongs to one
account, or to the whole book, and only people who can view that portfolio can see it. It cannot be edited.

| Action | What it does |
| --- | --- |
| Open | Shows the result exactly as it was kept. |
| Compare with today | Applies the same assumptions to your holdings now and explains the difference. |
| Run again | Fills in the same inputs and runs them on today's holdings. |
| Try trades | Opens [Trades side by side](holdings-choices.md) on the kept holdings and prices. |
| Delete | Deletes it for good, for everyone who can view that portfolio, after you confirm. The host log records who did. |

**Compare with today** first works the kept result out again from its own inputs. **Kept result reproduced**
means the model still gives the same figures. If it does not, the page says by how much; the kept result
stays as it was, and both columns use today's model. The difference then has up to four parts, which add up:

| Part | Meaning |
| --- | --- |
| What you hold changed | Quantities bought or sold, at what each holding would have lost or gained then. A new holding counts in full. |
| Prices, volatility and time | How the same quantities became more or less sensitive. |
| Both changing together | The overlap of the first two, which belongs to neither alone. |
| Repriced at one time only | A holding that had a price at one time and not the other. It says nothing about your risk. |

For example, 1,500 AAA at 100 would have lost 30,000 in a 20% fall. You now hold 1,000 at 120, which would
lose 24,000. Selling 500 took 10,000 off the loss, the higher price added 6,000, and the overlap of the two
took off another 2,000: 6,000 less in all.

Holdings are matched by symbol, so a security that was renamed shows as one closed and another opened. A share
split changes quantity and price without a trade. When both changed the way a split changes them, the page
says so and does not name a largest cause.

## What is left out, and why

A holding that cannot be repriced is listed with its reason. Its change is never taken as zero, so a
result marked **left out** says nothing about those holdings.

| Reason | What to do |
| --- | --- |
| No current price, or none for what an option follows | Stream quotes for the symbol, or for the option's underlying. |
| No volatility explains an option's price | Enter the dividend yield if its underlying pays one, and check both quotes are current. An option worth only its exercise value cannot be used. |
| Trades in another currency | None: no exchange rate is assumed. |
| A bond | Use an account's bond tools, which stress rates and credit. |
| A future or another asset class | None yet. |
| A contract adjusted for a corporate action | None: what it delivers is not known here. |
| A VIX option | None: it follows VIX futures. |

## Method

- Shares, funds and coins change in proportion to their price.
- An option's volatility is the one at which the model returns its price now, so the starting value is
  the one on the Portfolio page. You choose the interest rate and dividend yield this uses.
- Share and fund options use a 128-step binomial tree that allows early exercise. SPX, SPXW, XSP, NDX,
  NDXP, RUT, RUTW, DJX and XEO options cannot be exercised early and use the Black-Scholes formula.
- An option's time runs to 16:00 in New York on its expiry date, over a 365-day year.
- Volatility never falls below 1%, or a little more when the interest rate is high. The result says when that limit applied.
- The loss search tries each 1% step from -95% to +100% and narrows the first that reaches the loss. A
  loss that appears only between two steps can be missed.
- Trades happen at today's price. Fees, spread and any borrowing they need are left out.
- The input digest identifies the holdings, prices and assumptions used.

## Example

A synthetic book holds 100 units at 5,000, worth 500,000. The scenario is a 20% fall.

| | Holdings now | After buying one SPX 5,000 put at 232.35 |
| --- | ---: | ---: |
| Change in value | -100,000.00 | -31,021.30 |
| Price move that loses 10% | -10% | Not reached by -95% |

The put is half a year from expiry, at 20% volatility and a 4% rate.

## What it does not say

It is not a forecast, a balance or a margin figure. Cash and borrowing stay as they are: financing cost,
maintenance and margin deficits are in [Margin control](cash-and-collateral.md). One dividend yield applies
to every option, one volatility change applies to every strike and expiry, and assignment is not modeled.
For what past days would have done, see [Losses on past market days](holdings-loss-study.md). To use the
moves of a real period, start from [Replay a past period](holdings-period-replay.md).
