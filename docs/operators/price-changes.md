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
| Open | **Open valuation** and rerun it. That drafts a new adjustment for approval. |
| Closed | **Open prior-period adjustments**. The period stays closed. |
| Unknown | Treat it as closed until the period state is confirmed. |

If the posted price should stand, give a reason and select **Accept as posted**. Meridian keeps the reason, the
person and the time. It changes no accounting record. The review covers those exact old and new values: if the
source changes again, the price returns as **Needs review**. Accepting needs Manage ledger reports.

## Research that used the price

**Review** also lists your kept backtests and Strategy Builder studies whose instruments and dates include the
price. Their effect is **Unknown until run again**. **Run again** is offered for a kept Strategy Builder backtest
and records whether the result was the same; it cannot say which input changed. Reading this list needs View
strategies, and running again needs Manage strategies.
