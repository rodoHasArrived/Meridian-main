---
title: What a month still needs
status: active
owner: core-team
reviewed: 2026-12-31
---

# What a month still needs

Use this page while you close a month. It lists everything one book still needs before the month can be locked,
for every account of the book, so you do not have to check several screens.

## Check a month

1. Open **Accounting → Close** and select **Check the month**.
2. Select the book. The earliest month that is not locked opens first.
3. Work from the top. Each item says what is missing and links to where you settle it.
4. Select **Check again** after each change.

| Label | Meaning |
| --- | --- |
| Done | Settled |
| To do | Something is missing or does not agree |
| Not checked | Meridian cannot tell yet. It never counts as done |
| Not needed | It does not apply to this account |

## What is checked

For each account:

| Check | Done when |
| --- | --- |
| Opening balances | The [opening](./account-opening.md) is posted. Bank accounts do not need one here |
| Statements | Every statement you listed covers the whole month, or a gap was accepted with a reason |
| Statement entries | Every entry is posted or excluded in [Statement accounting](./statement-accounting.md) |
| Purchases and sales | Every trade is posted, matched to an order or excluded. See [Purchases and sales](./statement-trades.md) |
| Statement balances | Each statement starts where the one before it ended |
| Books against statement | Cash and the quantity of every security equal the month-end statement exactly |

For the whole book: earlier months are locked, no prepared journal is waiting, the month is closed to posting,
the trial balance ties, and the checklist, sign-offs and approval are complete.

## List the statements an account needs

A month cannot be locked until you say which statements it needs.

1. Under the account, select **List or accept statements**.
2. Choose activity, holdings and cash balance, as far as the institution provides them.
3. Select **List these statements**. Each must cover the whole month.

Meridian takes the institution and account number from the account's latest import, or from the account itself. A
statement counts as late when it arrives more than 30 days after the month ends, or 30 days after you list it if
that is later. A listed statement cannot be removed here.

If a statement will never come, write a reason and accept the gap. The reason stays with the evidence. If the
statements change afterwards, the gap needs a new decision.

## Close to posting, then lock

**Close the month to posting** becomes available when the month has ended and every check above it is settled.
After that, only approved adjustments can be posted, and the month cannot be opened again from this page. The trial
balance is checked then.

When the page says **Ready to lock**, lock the month in the close plan. One person can do every step if the book
allows [approval by one person](./one-person-approval.md).

## When the books and the statement differ

- **Cash.** Look for an entry that is not posted, or posted twice. Trades that settle after the statement date are
  recognized only when they explain the difference exactly.
- **A quantity.** Look for a missing trade, transfer or split.
- **No accepted statement gives the balance.** Accept a statement dated on the last day of the month, or up to four
  days before it, under **Accounting → Reconciliation**.

## Limits

- **A book without outside investors cannot be locked yet.** The lock asks every book for investor capital records:
  capital accounts, net asset value and delivered reports. The page lists this under the close controls. Until it
  changes, such a book can be closed to posting but not locked.
- The comparison with the statement appears on this page only. The lock itself does not check it, so do not lock a
  month while it is open.
- Market values are not compared, because the books keep cost.
- Only accounts in the book's currency are compared.
