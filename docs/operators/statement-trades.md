---
title: Purchases and sales from statements
status: active
owner: core-team
reviewed: 2026-12-30
---

# Purchases and sales from statements

Use this each month for an account whose trades reach the books through statements. It posts every purchase
and sale of the accepted statements with its cash, fees, tax lots and gain or loss.

## Before you start

1. [Post the account's opening balances](./account-opening.md). Trades start on the first day of the books.
2. Import and accept the statements of the month. Files imported earlier must be included in
   [Statement accounting](./statement-accounting.md#check-source-coverage), or the review says how many are left out.
3. Finish earlier months first. A later month waits until every earlier trade is posted or resolved.

You need the PostgreSQL ledger. Posting needs an administrator.

## Review and post

1. Open **Accounting → Close** and select **Review purchases and sales**.
2. Select the book, the account and the period.
3. Check **Sales use**. Oldest lots first is the default. Choose the method the broker uses for this account
   before the first sale posts, because that sale fixes it.
4. Read each trade. A sale shows the lots it takes, their cost and the gain or loss.
5. Compare the gains with the broker's own page. Statements do not carry the broker's gain, so Meridian cannot
   compare it for you.
6. Select **Post trades**. Trades post one at a time, in date order.

You can accept the statement and post its trades yourself. The journals are then labeled "self-attested, not
independently reviewed", and the [tax record](./tax-record.md) shows that label.

## What each status means

| Status | Meaning |
| --- | --- |
| Ready to post | Posting adds it to the books |
| Posted | It is in the books with its lots |
| Posted from an order | A broker fill already posted it. It is not posted again |
| Excluded | A reviewed exclusion in Statement accounting removed it |
| Needs attention | It cannot post. The reason is beside it |

**The period cannot close while a trade is ready or needs attention.**

## When a trade cannot post

| Reason | What to do |
| --- | --- |
| No price or no cash, or they disagree | Correct the statement file and import it again. Quantity, price, fees and cash must explain each other |
| Not matched to exactly one security | Add or correct the security in the Security Master |
| More shares sold than the books hold | Check the opening lots and look for a missing purchase or transfer |
| Orders already posted trades of this security | Use one source for a security in an account. Post the missing fill, or exclude the row with evidence |
| A split or other event is not in the books | Post the corporate action first |
| A later sale is already posted | A trade arrived late. Enter it with its effect on that sale as a reviewed adjustment, then exclude the row with the adjustment as evidence |
| Different details than the posted entry | The statement was corrected after posting. Correct the posted journal, then exclude the row with the correction as evidence |
| An earlier trade of the security is waiting | Resolve that trade first |

If posting stops partway, the message says how many trades posted. Those are complete. Reload, resolve the
trade that stopped, and post the rest. Posting again never counts a trade twice.

## Limits

- Shares and funds in the book's currency only. Options, bonds, short sales and transfers of shares are listed
  and wait.
- Wash sales are not adjusted. Check them against the broker's year-end form.
- Entries use the trade date, not the settlement date.
- A purchase whose cost does not divide evenly by its quantity appears as two or three lots with the same date
  and the same total.
- A sale of part of a lot waits when its share of the cost needs more than ten decimal places.
- Broker fills of a security wait once statement trades of it are posted in the same account, because both would
  use the same lots.
