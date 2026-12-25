---
title: Fund fees and expenses
status: active
owner: core-team
reviewed: 2026-12-24
---

# Fund fees and expenses

Open **Accounting → Fund fees** and choose a ledger book. The page schedules three charges and drafts one
journal for each run. A person approves and posts it in the journal workbench; this page never posts.

| Charge | How each run is calculated |
| --- | --- |
| Management fee | Annual rate × net assets at the close of the day before the accrual starts × days ÷ year basis |
| Performance fee | Rate × (net assets at the high-water mark date plus income since, above the mark and hurdle), less the performance fee booked since that date. It takes back fee that is not crystallized after a loss |
| Fund expense | Annual amount × days ÷ year basis |

Net assets are the ledger's assets less its liabilities, so post the period's other journals first.

## Before the first run

| Needed | Where |
| --- | --- |
| Recurring journals set up on the host, once | **Set up recurring journals** on this page (Admin maintenance) |
| A ledger database, and a fund structure in which the legal entity belongs to the book's owner | Fund structure |
| The fund recorded as owned by your company | See [Fund structure tenant backfill](fund-structure-tenant-backfill.md) |
| An open accounting period covering the first run | Accounting close |
| Active expense and payable accounts for the charge | Accounting configuration |

The accounts are Management Fee Expense and Payable, Performance Fee Expense and Payable, or Fund
Operating Expense and Accrued Expenses Payable. Without them a run is drafted but reads **Needs a fix**.
Reading the page needs View ledger reports; changing it needs Manage ledger reports.

## Schedule a charge

1. Choose **Schedule a fee or expense** and enter the terms from the agreement. Enter 2% as `2`.
   A performance fee also needs the **high-water mark date**: the day the mark was measured, at its close.
   Money paid in or out after that day neither earns nor reduces a fee. Net assets already above the mark
   that day are charged in the first run. If the book's opening balances were posted later, see
   [the high-water mark](#the-high-water-mark-of-a-performance-fee).
2. Say where the signed agreement is kept.
3. **Preview runs**. It lists every run already due and the next twelve.
4. Confirm, then **Retain schedule**. If a reviewed amount or period changed, or the earlier
   schedule's last run moved, Meridian asks for a new preview.

The preview shows only amounts it can calculate. A management or performance fee depends on what earlier runs
post, so later runs read **Not known yet**. An amount marked as an estimate uses today's ledger and is
calculated again when the run is due.

The first run of a management fee or expense accrues from the start of its accounting period. If the fund or
the charge started later, enter **Accrue from**. It can reach back over one interval, for example three
months for a quarterly charge.

**Draft due runs** creates the drafts now. The scheduled worker does the same when it is enabled. Running
again never creates a second draft. Post or reject each fee journal before the next run is due.

### The high-water mark of a performance fee

| Field | What to enter |
| --- | --- |
| High-water mark | The fund's total net assets to beat |
| High-water mark date | The close the mark was measured at. It is required, and must be before the first run |
| Opening balance date | Only when the mark was measured before this book's opening balances were posted: the day they made the books complete |

For example, a 10,000,000 mark was measured at the close of 31 December 2025 and the book opened on 1 January
2026. Enter 2025-12-31 as the mark date and 2026-01-01 as the opening balance date. With 1,000,000 earned by
31 January, a 20% fee is 200,000. Without the opening balance date the preview is blocked, because the
book holds nothing at the mark date.

When opening balances were posted on several days, the blocked preview names the day to enter:

- If they brought the book up to the mark, it is the day they did. For example, 10,000,000 opened on 1 January
  and an account with 3,000,000 of new capital followed on 10 January. Enter 1 January. With 10 January, the
  3,000,000 would be charged as a gain: a 600,000 fee on no performance.
- If the book opened below the mark, only you know what the later balance was. If it completes the books the mark
  was measured on, enter the later day. If it is new capital, enter the day the books were complete before
  it was added as both the mark date and the opening balance date. The message lists the possible days.

A further opening balance posted while the fund is below its mark blocks the run in the same way.

The preview warns when the book already reached the mark on a day before the opening balance date, or already held
net assets at the mark date. Money paid in after that would be charged as a gain.

Performance fee booked after the mark date counts as already charged. Fee booked by that date does not.

## Change the terms

Terms cannot be edited, because a posted fee keeps the terms it was calculated with.

1. **End schedule**, choose the last run to keep and give the reason. It can be brought forward later, but not
   extended, and not once another schedule continues from it.
2. **Continue with new terms**. The form starts the day after the ended schedule, so no day is charged twice
   or missed. Change what is different and preview it.

A schedule entered by mistake can end before any run, as long as no run has a journal.

**After a performance fee is crystallized** by a schedule set to crystallize, later runs measure from the
mark it set, also in a schedule that continues it. That mark is net assets after the fee, read from the ledger.
Tick **Crystallize** only on a schedule whose every run makes the fee final. For monthly accruals with a
year-end crystallization, end the monthly schedule in November, schedule the December run with the box ticked
and December as its last run, then continue monthly from January. If the fee was crystallized any other way,
enter the new mark and the day it was set.

**After one that does not crystallize**, keep the old mark and date when you continue. Fee already booked
since that date is deducted, so it is not charged twice. With a later date it would be charged again.

**Continue with new terms** always clears **Crystallize**, so a year-end schedule does not go on to crystallize
every month. Tick it again if the new schedule should.

If a fee was final without a journal, because it was already accrued in full, reversing or rebooking one of those
accruals takes the new mark away. The next run then charges what is missing from the earlier mark.

Paying the fee does not change the next one. If you end a schedule before a run that crystallized without a
journal, that run no longer sets the mark.

A performance fee schedule that shows **with no date** was created without a mark date and cannot run.
End it before any run, or after its last posted run if it has posted any. Then continue with new terms that
include the date.

## Follow a run

| Status | Meaning |
| --- | --- |
| Awaiting approval | Open the journal, then submit, approve and post it |
| Needs a fix | The journal fails validation; the reason is shown, usually an account missing from the chart |
| Posted | It is in the ledger |
| Blocked | The reason is shown. Fix it and run again; the run keeps its date |
| Nothing to charge | Net assets gave no fee, the whole fee was already booked, or the schedule ended before this run was drafted |
| Rejected, Reversed or Rebooked | Continue in the journal workbench; the run is not drafted again |

## Limits

- Runs fall on month ends, monthly or less often. Daily accruals are not offered here.
- The high-water mark and hurdle are amounts for the whole fund. They are not tracked per investor or share
  class. The mark advances by itself only on a schedule set to crystallize. See
  [Performance fee marks](../domain/recurring-journal.md#performance-fee-marks).
- An annual hurdle rate can be set only through the API. This page does not show it, and continuing such a
  schedule here leaves it out.
- A performance fee schedule with no mark date that has already posted cannot end before its first run. End it after
  its last posted run, then continue with the mark and its date. Fee posted since that date is deducted.
- A minus amount takes back fee accrued earlier. It is not a refund payment.
- Paying a fee is a separate journal.
- A book with an enabled monthly fee schedule, created through the API, must disable it first.
- Restoring an older version of a schedule, through the API, lets you correct a journal drafted under it. If
  another schedule already continues the charge, the restored version still stops where that one begins and
  shows as ended, so no day is charged twice.
- There is no desktop page.
