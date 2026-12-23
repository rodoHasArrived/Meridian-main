# What if the market moves

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-22

Portfolio → **What could these holdings lose?** → **Moves I choose** answers: if prices, volatility, interest rates or the calendar
changed, what would the holdings you have now gain or lose, options included? It reads only. It saves
nothing, creates no order, and no risk limit uses the result. Every figure is hypothetical.

## Run a scenario

1. Open Portfolio, on the whole book or one account.
2. Enter a price change. The other changes start at zero.
3. Optionally give some symbols their own change, such as `AAPL -40, MSFT -10`. A symbol's options follow it.
4. Optionally enter trades to try, such as `AAPL -50, SPY270618P00500000 2`. A minus sign sells.
5. Optionally enter a loss to look for, as a percentage of portfolio value.
6. Select **Reprice holdings**.

You need permission to view trades. The address keeps your inputs, so you can bookmark a scenario.
Reopening runs it again on the holdings and prices you have then; earlier results are not kept. From an
order ticket in Trading, **See how this order would change a market fall** opens the draft here in a new tab.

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
