# Room left before each risk limit

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-22

Trading → Risk → **Room left before each limit** shows how close the book is to each risk limit,
nearest first, and how much more you could add before the limit is reached. It reads only. The
pre-trade rules enforce the limits and nothing on this board changes them.

## Read the board

| Limit | Used is | Room left is |
| --- | --- | --- |
| Gross exposure | Long plus short market value, with orders still working | Money |
| Share of portfolio value in one symbol | That symbol's gross exposure, with orders still working, over portfolio value | Percentage points, and money at today's portfolio value |
| Position size | Quantity held, long or short, against the lower of the symbol's own limit and the default | Quantity |
| Fall from peak equity | The fall since the highest equity recorded | Percentage points, and the further loss that trips the circuit breaker |
| Orders in the last minute | Orders holding a rate slot | Orders |

**At limit** means the rule already treats the reading as broken. **Close** means 80% or more is used.
Each symbol limit lists its ten nearest symbols and counts the rest.

A symbol limit above the default adds no room while the default is set, because one of the two position
checks applies the default to every symbol. The board says so on that row.

Limits on a single order, such as its value or its distance from the market price, have no running
total. They are listed under **Checked on each order**. Limits nobody has set are named, so an empty
row is never mistaken for a safe one.

## When a figure is missing

- **Not measured** means the limit is set but usage could not be read, for example because part of
  the exposure is missing, or because a live brokerage account has not been read or is out of date.
  It does not mean nothing is used.
- **Rules holding orders back now** can appear while there is still room. A rule stays constrained for
  an hour after it refuses an order, and whenever the audit history is too short to rule out a recent
  breach.
- If the board cannot be read, the page's earlier summary is shown with a note saying so.

Position size counts positions held, not orders still working, but the order check counts both. An
order that fits that row can still be refused.

## Who can see it

You need permission to view trades or manage orders. If your access covers only some accounts, each
symbol limit shows its tightest reading without naming the symbol. The figures are still shown, as they
already are in the rule list.

The source is `GET /api/risk/headroom`. The desktop workstation does not have this board yet.
