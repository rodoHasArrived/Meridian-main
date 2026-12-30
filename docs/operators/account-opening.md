---
title: Opening balances for an account
status: active
owner: core-team
reviewed: 2026-12-29
---

# Opening balances for an account

Use this once for each account to start its books. It posts the cash, the cost of every holding and the
tax lots together, taken from the closing statement and the broker's lot file.

## Before you start

1. Choose the first day of the books. The first day of a tax year is simplest, because the year then has no
   earlier activity to rebuild. The statement and the lot file must both be for the day before.
2. In **Accounting → Reconciliation**, import the closing statement and
   [accept its holdings](./reconciliation-operations.md) for the account.
3. In **Portfolio → Tax lots**, upload the broker's open lots as of the same date. Every lot needs a purchase
   date and a cost.
4. Make sure the ledger book has an open accounting period that covers the first day.

You need the PostgreSQL ledger. Posting needs an administrator.

## Review and post

1. Open **Accounting → Close** and select **Review opening balances**.
2. Select the book, the account, the statement date and the lot file.
3. Read the differences. Nothing can post until every holding agrees.
4. Compare the lot costs with the broker's own page. The statement usually has no cost to check them against.
5. Select **Post opening balances**.

You can prepare and post it yourself. The journals are then labeled "self-attested, not independently
reviewed", and the [tax record](./tax-record.md) shows that label.

## When it cannot post

| Message | What to do |
| --- | --- |
| The statement and the lots differ | Check that both files are for the same date and account, then upload a corrected lot file |
| A lot has no purchase date or cost | Find it in the broker's records and upload the file again. A cost is never guessed |
| Not matched to exactly one security | Add or correct the security in the Security Master |
| No open period | Create or reopen the period that covers the first day |
| Journals up to the statement date | The book already has activity for this account. Start from an earlier statement |
| Changed after this review | Select **Reload opening** and read the figures again |

Options, bonds, short positions, margin loans, other currencies and lots with no cost are not supported yet.
Trades made but not settled at the statement date are not detected. If there were any, check that the
statement's cash and holdings treat them the same way.

## Afterwards

An account opens once in a book and an opening cannot be edited. Correct a mistake with a reviewed adjustment.
Activity on or before the statement date is refused. A lot whose cost does not divide evenly by its quantity
appears as two or three lots with the same dates and the same total.

If broker fills post to this book, they use these lots without a restart. See
[Post broker fills](./execution-evidence-review.md#post-broker-fills). Otherwise post each month's trades in
[Purchases and sales](./statement-trades.md).
