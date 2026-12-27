---
title: Fixed assets and depreciation
status: active
owner: core-team
reviewed: 2026-12-22
---

# Fixed assets and depreciation

Open **Accounting → Fixed assets** and choose a ledger book. The page keeps the register of assets the
book depreciates and one schedule that drafts their month-end depreciation. Each run creates a journal
draft. A person approves and posts it in the journal workbench; this page never posts.

## Before the first run

| Needed | Where |
| --- | --- |
| Recurring journals set up on the host, once | **Set up recurring journals** on this page (Admin maintenance) |
| A ledger database, and a fund structure in which the legal entity belongs to the book's owner | Fund structure |
| The fund recorded as owned by your company | See [Fund structure tenant backfill](fund-structure-tenant-backfill.md) |
| An open accounting period covering the first run | Accounting close |
| Active **Depreciation Expense** and **Accumulated Depreciation** accounts | Accounting configuration |

The preview names whichever of the ownership, entity and period requirements is missing. Without the two
accounts a run is still drafted, but its journal reads **Needs a fix** until they exist. Reading the page needs View ledger reports; changing it needs Manage
ledger reports.

## Register an asset

Enter the cost, salvage value, in-service date, useful life in months, method and where the invoice is
kept. Straight line and declining balance are supported. The terms cannot be changed later, because
posted depreciation is not recalculated. To correct them, retire the asset and register it again.

If the asset entered service before this month, state what happened to the earlier months:

- **Already in the ledger**: give the last month end already depreciated. Charges start after it.
- **None recorded**: the earlier months are charged in the next run, and the journal memo gives the
  amount.

This answer cannot be changed. An asset without it blocks the book's run as soon as one of its months
would otherwise be missed. Use **Show → State earlier depreciation**.

## Schedule the runs

Choose the legal entity, how often to run and the first month end. **Preview runs** shows every run
already due and the next twelve, with the amount for each asset. Confirm it, then retain the schedule.
If an asset, period or amount changed after the preview, Meridian refuses and asks for a new one.

- Runs stay on the last day of the month, including February.
- Assets registered later join the same schedule.
- A book has one schedule at a time. A retained schedule cannot be changed; give it a last run if it
  should end.

**Draft due runs** creates the drafts now. The scheduled worker does the same when it is enabled. Running
again never creates a second draft or charges a month twice.

## Follow a run

| Status | Meaning |
| --- | --- |
| Awaiting approval | Open the journal, then submit, approve and post it |
| Needs a fix | The journal was drafted but fails validation; the reason is shown, usually an account missing from the chart. Correct it, then validate the journal again |
| Posted | It counts toward net book value |
| Blocked | The reason is shown. Fix it and run again; the run keeps its own date and amount |
| Interrupted | Run again; it resumes the same draft |
| Rejected, Reversed or Rebooked | The charge is not counted in the register, and its months are not drafted again. Correct it in the journal workbench |
| Nothing to charge | No asset had depreciation in that window |

## Retire an asset

**Show → Retire asset** stops charges from the retirement date. The month it retires is charged only when
it retires on the last day. Journals already drafted or posted are not changed; if one covers a month after
the retirement, the asset reads **Needs correction** with the amount to reverse. Record the disposal, and
any gain or loss, as its own journal.

## Limits

- The register does not post purchases or disposals, and does not compare itself with the asset accounts.
- Units of production is refused, because no usage is recorded to charge from.
- Amounts are rounded to two decimals.
- The register is a file in the host's data directory, so back it up with the rest of that directory.
- There is no desktop page.
