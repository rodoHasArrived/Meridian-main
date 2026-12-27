# Replay a past period

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-25

Portfolio → **What could these holdings lose?** → **A past period** answers: if a past stretch of market
history happened again from today, how low would the holdings you have now go, where would they end, and
which of them would cause it? Options are included. It creates no order, saves a result only when you keep
it, and no risk limit uses the result. Every figure is hypothetical.

## Run a replay

1. Open Portfolio, on the whole book or one account.
2. Choose a period:
   - **Find the costliest stretch** looks through your stored history for the weeks or months that would
     have cost these holdings the most.
   - A named fall, such as **Covid fall, early 2020**, fills in the S&P 500's closing high and the low that followed.
   - **Two dates I choose** takes any period up to 1,500 days long.
3. Optionally change option volatility. It is not read from history, and in a real fall it usually rises.
4. Optionally name stand-ins, such as `ABNB QQQ`: ABNB then moves as QQQ did.
5. Optionally enter trades to try, such as `AAPL -50, SPY270618P00500000 2`. A minus sign sells.
6. Select **Replay holdings**.

You need permission to view trades. The address keeps your inputs, so you can bookmark a replay. Reopening
runs it again on the holdings and prices you have then. To have today's result later,
[keep it](#keep-a-replay-and-see-what-changed).

### On the desktop

Open Portfolio → Aggregate portfolio and select the **Replay a past period** tab under the positions. It uses the same
calculation, asks for the same inputs and shows the results kept in the browser, and the browser shows those kept
here. To act on a kept one, select its row and then a button below the list. It covers the account selected in the
operating context, or every position you can read when none is; the panel says which. Type dates as
year-month-day.
The desktop does not keep the inputs when you leave the page.

## Read the result

| Figure | Meaning |
| --- | --- |
| Change by the end | What the holdings would gain or lose from the first close to the last. |
| Lowest point against today | The furthest they would fall below today's value, and when. |
| Largest fall from a high point | The biggest drop from any earlier high, even if they stayed above today's value. |
| Back at today's value | The first close after the lowest point at or above today's value. |
| Costliest stretches | Up to five that do not overlap, by the change from first close to last. |

With trades, each figure is shown for the holdings now and after the trades. A trade never changes the
"Holdings now" figures. If it moves the costliest stretch to another period, that period is listed too.

To see each cause, or change one move, follow the link under the chart to
[Moves I choose](holdings-scenario.md). It is not offered when a holding lacks history or an option
expires on the way, because the scenario would then answer a different question.

## Keep a replay and see what changed

Give the replay a name and select **Keep this replay**. Meridian replays the period again at that moment and
keeps the result with the holdings, prices and closes it used. Kept replays follow the rules of
[kept scenarios](holdings-scenario.md#keep-a-result-and-see-what-changed): one account or the whole book, for
people who can view that portfolio, never edited, and deleted only when you say so.

**Compare with today** carries the holdings you have now through the same dates and explains the difference by
the end of the period in the same parts as a kept scenario. The lowest points are shown but not explained,
because the two can fall on different days.

- If the replay came from **Find the costliest stretch**, today's holdings go through that same stretch. It is
  not searched for again, and another one may now cost them more. Select **Run again** to search.
- Both sides use the closes that were kept. If your stored history has been corrected since, the page names
  the symbol and shows both moves, so a correction is not mistaken for a change in risk.
- A holding with no closes kept, such as one you bought since, is read from your stored history. It is left
  out, with the reason, if it lacks a close on any date replayed. A share is left out of a period kept for a
  coin when the dates include weekends.

For example, 100 AAA at 200 would have lost 4,000 in a period that took AAA down 20%. You now hold 150 at 160,
which would lose 4,800. Buying 50 added 2,000 to the loss, the lower price took off 800, and the overlap took
off another 400: 800 more in all.

## What is left out, and why

A holding that cannot be replayed is listed with its reason. Its change is never taken as zero.

| Reason | What to do |
| --- | --- |
| Stored closes start after the period, end before it, or have gaps | Backfill the period, or name a stand-in. |
| Bars from several providers | Choose which to read. The result shows what the others say. |
| Adjustment not declared | Choose **As stored, adjusted or not**. A split would then read as a gain or loss. |
| The ticker named another security then | Name a stand-in. |
| No current price, a bond, a future, another currency, an adjusted contract | See [What if the market moves](holdings-scenario.md#what-is-left-out-and-why). |

## Method

- Each holding starts at its value on the Portfolio page and changes by the proportion its stored closes
  did, always measured from the first close. A missing day never changes a later figure.
- The first and last closes are the latest on or before each date, at most seven days earlier.
- A holding needs a close on 90% of the dates used. The chart shows dates every holding has a close for.
- Options are repriced in full on each date as time passes, starting from the volatility that returns
  today's price. An option that expires on the way keeps its exercise value.
- A stand-in's moves are used in full. Nothing adjusts them for how closely the two symbols move together.
- One replay calculates at most 150,000 option values. A larger request is refused with the reason.

## Example

A synthetic book holds 20,000 of AAA and is 5,000 short of BBB.

| Close | AAA | BBB | Change in value |
| --- | ---: | ---: | ---: |
| Day 1 | 100 | 50 | 0 |
| Day 2 | 90 | 50 | -2,000 |
| Day 3 | 60 | 55 | -8,500 |
| Day 4 | 80 | 40 | -3,000 |
| Day 5 | 110 | 40 | +3,000 |

The end shows a gain of 3,000. The lowest point shows the 8,500 you would have had to sit through.

## What it does not say

It is not what the account earned then, and not a forecast. Holdings stay unchanged: trading, margin
calls, financing and the cost of selling are left out. See [Margin control](cash-and-collateral.md) for
those. Closes adjusted for dividends move options too far over long periods; the result warns about it.
