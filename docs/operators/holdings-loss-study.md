# Losses on past market days

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-22

Portfolio → **What could these holdings lose?** → **Worst single days** answers one question: if the worst days in your stored
price history happened to the holdings you have now, how much would you lose, and because of what?
It reads only. It saves nothing, creates no order, and no risk limit uses the result.

## Run a study

1. Open Portfolio, on the whole book or one account.
2. Choose how many past days to replay, how much of the worst to look at, and which closing prices to accept.
3. Optionally enter trades to try, such as `AAPL -50, MSFT 20`. A minus sign sells.
4. Select **Study holdings**.

You need permission to view trades. The address keeps your inputs, so you can bookmark a study or go
back to it. Reopening runs it again on the holdings you have then. From an order ticket in Trading,
**See how this order would change losses on past market days** opens the draft here in a new tab.

### On the desktop

Open Portfolio → Aggregate portfolio and select the **Past market days** tab under the positions. It uses the same calculation and
asks for the same inputs. It studies the account selected in the operating context. When none is
selected, or only a fund is, it studies every position you can read, and the panel says which. The desktop does not keep the inputs when you leave the page.

## Read the result

| Figure | Meaning |
| --- | --- |
| Average loss on the worst days (expected shortfall) | The mean loss over the worst share of days you chose. |
| Smallest loss within those days (value at risk) | On the days outside that share, the loss was no larger than this. |
| Part of the loss | Each holding's share of the average loss. The parts add up to it. A negative part, often a short, softened it. |
| Few bad days to go on | Fewer than 100 days, or fewer than five worst days, support the figures. |

Below 20 usable days, or when the worst share is less than one day, no figure is given.

### Compare all days

**Daily loss distribution** uses every included session, even a gain or a flat day.
A positive mean is a loss. Standard deviation measures the spread in the book currency.
Positive skew means that moves above the mean loss dominate when deviations are cubed.
Excess kurtosis is the standardized fourth moment minus three. A normal law has zero excess.
These shape measures have no currency unit and can change sharply with a few observations.

**Proposed minus current** compares the same sessions before rounding. Selling everything
can leave a zero deviation, in which case skew and kurtosis are undefined. A smaller shape
number alone does not mean a safer portfolio. These are historical moves applied to current
holdings. They are neither actual account performance nor a forecast.
See the [method and worked example](../engineering/distribution-analytics.md).

## What is left out, and why

A holding that cannot be measured is listed with its reason. Its loss is never taken as zero, so a
result marked **left out** says nothing about those holdings.

| Reason | What to do |
| --- | --- |
| No daily bars, or closes on under 90% of the window | Backfill it, or choose fewer days. |
| Stored closes mix price bases | Backfill it from one provider on one basis. |
| Bars from several providers | Choose which to read. A holding stored by one provider always uses that one. |
| Adjustment not declared | Choose **As stored, adjusted or not**. The study then warns that a split would read as a loss. |
| Trades in another currency | None: its price moves leave out the exchange rate. |
| An option | None: past option prices do not describe the contract as it stands today. |
| The ticker named another security earlier | Choose fewer days, so the window starts after the change. If the Security Master cannot say what it named, the study includes it with a warning. |

Holdings use the mark shown on the Portfolio page. Without one, the latest stored close is used if it
is at most seven days old, and the date is shown.

## Compare data providers

When a holding has a current value and bars from two to four providers, the study also reads each in turn, over the same
holdings and days, and shows the day they disagree on most. It does not pick one. Providers that adjust
prices differently can differ on dividend days without either being wrong. **Use** reruns the study
with that provider.

## See what came next

A bad day is often followed by more. In the worst days table, **Replay up to a month** opens
[Replay a past period](holdings-period-replay.md) on that day and the month after it, with the same
prices and trades.

## Method

- A day's change is each holding's signed value now, times its stored close-to-close move, summed.
- The days used are those more than half the holdings have a close for. Weekends count only when every
  holding trades them. A move counts only when every included holding has both closes, so a missing
  day is skipped, never joined into one longer move.
- Trying a trade never changes the figures for your holdings. A symbol you do not hold must have a
  close on every day they use, and is valued at its price per unit.
- Expected shortfall averages exactly the chosen share of days, taking a fraction of the last one if
  needed. Days tied at that edge share it equally.
- Volatility is the sample standard deviation of the daily change, scaled by the square root of 252.
- Any single stored move of 40% or more is listed to check for an unadjusted split or a bad print.
- The input digest covers holding values, sources and session moves. Check the account and
  currency separately. Confidence written as `0.90` or `0.9` produces different digests even
  when the figures agree. Keep the original request when you need to reproduce an identifier.

This is a description of stored history, not a forecast. It leaves out trading, financing, intraday
moves and the cost of selling, and a larger loss than any stored one can happen.
