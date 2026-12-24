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
   Money paid in or out after that day neither earns nor reduces a fee. The ledger must already hold the
   fund's balances on that day: with later opening balances, net assets read as zero and no fee is charged.
   Net assets already above the mark that day are charged in the first run.
2. Say where the signed agreement is kept.
3. **Preview runs**. It lists every run already due and the next twelve.
4. Confirm, then **Retain schedule**. If a reviewed amount or period changed, or the earlier
   schedule's last run moved, Meridian asks for a new preview.

The preview shows only amounts it can calculate. A management or performance fee depends on what earlier runs
post, so later runs read **Not known yet**. An amount marked as an estimate uses today's ledger and is
calculated again when the run is due.

The first run accrues from the start of its accounting period. If the fund or the charge started later, enter
**Accrue from**. It can reach back over one interval, for example three months for a quarterly charge.

**Draft due runs** creates the drafts now. The scheduled worker does the same when it is enabled. Running
again never creates a second draft. Post or reject each fee journal before the next run is due.

## Change the terms

Terms cannot be edited, because a posted fee keeps the terms it was calculated with.

1. **End schedule**, choose the last run to keep and give the reason. It can be brought forward later, but not
   extended, and not once another schedule continues from it.
2. **Continue with new terms**. The form starts the day after the ended schedule, so no day is charged twice
   or missed. Change what is different and preview it.

A schedule entered by mistake can end before any run, as long as no run has a journal.

**After a performance fee is crystallized** by a schedule set to crystallize, later runs measure from the
mark it set, also in a schedule that continues it. If the fee was crystallized any other way, enter the new
mark and the day it was set.

**After one that does not crystallize**, keep the old mark and date when you continue. Fee already booked
since that date is deducted, so it is not charged twice. With a later date it would be charged again.

A performance fee schedule that shows **with no date** was created without a mark date and cannot run.
End it and continue with new terms that include the date.

## Follow a run

| Status | Meaning |
| --- | --- |
| Awaiting approval | Open the journal, then submit, approve and post it |
| Needs a fix | The journal fails validation; the reason is shown, usually an account missing from the chart |
| Posted | It is in the ledger |
| Blocked | The reason is shown. Fix it and run again; the run keeps its date |
| Nothing to charge | Net assets gave no fee, or the schedule ended before this run was drafted |
| Rejected, Reversed or Rebooked | Continue in the journal workbench; the run is not drafted again |

## Limits

- Runs fall on month ends, monthly or less often. Daily accruals are not offered here.
- The high-water mark and hurdle are amounts for the whole fund. They are not tracked per investor or share
  class. The mark advances by itself only on a schedule set to crystallize.
- A minus amount takes back fee accrued earlier. It is not a refund payment.
- Paying a fee is a separate journal.
- A book with an enabled monthly fee schedule, created through the API, must disable it first.
- There is no desktop page.
