# Trades side by side

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

Portfolio → **What could these holdings lose?** → **Trades side by side** answers: under the same conditions,
how would each of several sets of trades do against changing nothing, and what cash would each take? Options
are included. It reads only. It saves nothing and creates no order, and it does not rank or recommend.

## Compare trades

1. Open Portfolio, on the whole book or one account.
2. Edit the conditions, one to eight. Each has a price change and can also change option volatility, interest
   rates, days and single symbols. The three filled in are a starting point, not a forecast.
3. Name up to five choices and give each its trades, such as `AAPL -50, SPY270618P00500000 2`. A minus sign sells.
4. Select **Compare**.

You need permission to view trades. The address keeps your inputs, so you can bookmark a comparison.

To compare on the holdings and prices of a [kept scenario](holdings-scenario.md#keep-a-result-and-see-what-changed),
select **Try trades** beside it. Only the symbols you held then, and those in the trades kept with it, can
be tried.

## Read the result

| Figure | Meaning |
| --- | --- |
| Change in value | What the holdings would gain or lose under each condition, with each choice's trades. |
| Largest loss | The worst of your conditions for that choice. A worse one you did not enter is not shown. |
| Against doing nothing | In how many conditions the choice does better or worse. It does not say how likely they are. |
| Cash in or out | What the trades would bring in or cost at the starting prices. |
| Cash after | The book's cash after that. **Borrowed** means it would fall below zero. |

A holding that cannot be repriced is listed with its reason and is in none of the columns. A choice with a
trade that cannot be priced says **Not measured**, never zero. The reasons are those of
[What if the market moves](holdings-scenario.md#what-is-left-out-and-why), and so is the pricing method.

## Example

A synthetic book holds 100 units at 5,000 and 10,000 of cash.

| Condition | Do nothing | Sell half | Buy one SPX 5,000 put at 232.35 |
| --- | ---: | ---: | ---: |
| Prices fall 20% | -100,000 | -50,000 | -31,021 |
| The same, volatility up 15 points | -100,000 | -50,000 | -20,498 |
| Prices rise 10% | +50,000 | +25,000 | +35,342 |
| Cash after | 10,000 | 260,000 | -13,235 |

The put does best when prices fall, costs part of the gain when they rise, and needs 13,235 the book does not
have. The put is half a year from expiry, at 20% volatility and a 4% rate.

## What it does not say

- Fees, spread, tax, financing cost and margin are left out, so a choice that needs borrowing looks better
  than it would be. See [Margin control](cash-and-collateral.md).
- Cash is the book's own figure, not buying power. Open orders and unsettled trades are not taken off it. A
  broker may hold back the cash from a short sale or a sold option.
- It is not advice. To act on a choice, enter the order in Trading, where the usual checks apply.
