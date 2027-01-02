---
title: What a month still needs
status: active
owner: core-team
reviewed: 2027-01-01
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

## Inspect a locked month

From **Accounting → Close → Check the month**, choose a book and a locked month, then select **Inspect lock evidence**.
For an already selected, verified hard-close workflow, **Inspect whole-book lock evidence** opens its ledger month
directly. Use **Return to period close and refresh evidence** to return to the original account and workflow.
The journal list covers the whole book, including accounts other than the one that started the investigation.
Choosing a **Subject symbol** in **Operating scope** keeps that symbol for research. It leaves the whole
book in view. Changing only the symbol keeps your journal open and your search in place.
To find a specific security in the lock, use its ID in **Find journals**.
A month can remain locked while current checks need attention. **Review current checks for this month** opens
the same book and period. The base currency beside the book is current. For a retained amount, use the
functional currency recorded on its line.

If the Accounting overview does not load, the month review still requests its own ledger permissions.
You can inspect a permitted lock. The checklist stays read-only until the overview is available. Check
Accounting access and retry the failed workspace areas before trying to prepare entries.

If a workflow label cannot identify a month in the chosen book, the list may show the book's default month.
Check the book and dates. For an open month, **Use this book and month for preparation** reloads that exact
selection before showing permitted changes. It does not close or post anything.

1. Confirm the book, dates, version, actor, timestamp and close event. The SHA-256 identifies the stored snapshot.
   The server checks its integrity on read. This check does not certify a report or reconcile against a statement.
2. **Selected month** shows journals assigned to that period. **Other periods through cutoff** includes opening
   history and may include overlapping adjustment periods. Counts refer to journals, across the retained bases.
3. Expand a journal to see the accounting date, recording time, policy, basis, source references and both sides.
   Debits and credits are functional amounts. Original amounts and FX rates appear only where retained.
   Use **Find journals** with a complete journal, line, source event, security or instrument ID. It searches the selected
   population and keeps both sides of a matching journal. **Clear reference** removes the filter.
4. To compare with current evidence, open the posted journal in a new tab. Close that tab to return to the lock.
   A later correction may change what you see in the current ledger.
5. To return later, choose **Open this lock in a new tab** and bookmark that tab. The link includes the book,
   month and version. It omits search filters and requests fresh authorization on every read. The general
   checklist can default to a different month on reload. If the lock changes, the bookmark shows a warning
   and loads no replacement journals. Select **Review this month again** to check the current status.

Sign in with ledger read access for the book. A missing snapshot cannot be rebuilt here. If access is refused,
check the active company and permissions. After a conflict, select **Check again**. If the lock still cannot be
verified, ask the ledger administrator to investigate. Opening or refreshing this view never posts, locks or reopens
a period. You can select the same locked month after restart. Local filters are temporary.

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
