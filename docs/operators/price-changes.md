---
title: Prices changed after posting
status: active
owner: core-team
reviewed: 2026-12-24
---

# Prices changed after posting

Open **Accounting → Price changes**, choose a ledger book and dates, and select **Check prices**. Meridian
compares each posted price with what its source reports now. Checking reads the price source; it drafts and
posts nothing.

## Reading the list

- **Amount posted** is what the journal posted for that price, not the effect of the new price. It reads
  "Not available" when the amount cannot be tied to one price.
- Rows are grouped by currency, largest posted amount first. Amounts in different currencies are never added.
- When the new price comes from another provider than the posted one, the row says so. The two sources may
  simply disagree.
- **This check is incomplete** means something could not be read: a price, a journal's evidence, a saved
  review or the accounting periods. An empty list then proves nothing.

## Deciding what to do

| Period | Correction |
| --- | --- |
| Open | No web page can value a past date again; **Run due valuation schedules** uses the schedule's next date only. An administrator reruns that date as described below. |
| Closed | Nothing yet. A closed period cannot be opened again: only a locked one can be reopened, and that returns it to closed. Ask a controller to lock it, then make a prior-period adjustment. |
| Closed and locked | **Open prior-period adjustments**. The period stays closed. The adjustment accepts only amounts in the book's own currency. |
| Open, posting locked | A close locked this posting. A prior-period adjustment needs the period closed and locked first. |
| Open, date locked | Another locked period of the book covers the date, so the ledger refuses postings on it. A controller has to resolve the overlap. |
| Unknown | Treat it as closed until the period state is confirmed. |

To value a past date again, send `POST /api/ledger/journal-automation/daily-mark-to-market-intake` with `asOf` set to
that date, the open period, the positions held then and the approved pricing policy. It needs Manage ledger reports and
drafts an adjustment for approval; it posts nothing. Marks already posted for later dates in the same account were
calculated from the old value, so rerun those dates too, oldest first.

Send only holdings the daily mark can value. Leave out bonds, futures, swaps and other holdings it refuses, including
any excluded on the valuation schedule. This request does not read the schedule's exclusions, and one refused holding
stops every draft. A changed price on such a holding cannot be corrected this way. For a bond, use
[bond position valuation](bond-position-valuation.md).

A prior-period adjustment reverses the whole posted amount in a later open period. It does not post the new price.
Once one exists, the row links to it and does not offer another:

- **Correction in progress**: the adjustment is not posted yet, so the price still counts as needing review.
- **Correction posted**: the price no longer needs review and cannot be accepted as posted. This stays so while
  someone is reversing or replacing the correction, until that change is itself posted.
- A routine period-end reversal is linked too, but it does not correct the price. The row stays **Needs review**.

If the posted price should stand, give a reason and select **Accept as posted**. Meridian keeps the reason, the
person and the time. It changes no accounting record. The review covers those exact old and new values: if the
source changes again, the price returns as **Needs review**. If it later returns to exactly the values and source
record you accepted, your earlier review applies again. Accepting needs Manage ledger reports.

## Research that used the price

**Review** also lists your kept backtests and Strategy Builder studies whose instruments and dates include the
price, including earlier prices they replayed to warm up. Their effect is **Unknown until run again**. **Run again** is offered for a kept Strategy Builder backtest
and records whether the result was the same; it cannot say which input changed. Reading this list needs View
strategies, and running again needs Manage strategies.
