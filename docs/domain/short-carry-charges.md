# Short carrying charges

**Status:** active guidance
**Owner:** Accounting and Ledger
**Reviewed:** 2026-11-25

An open short lot accrues two carrying charges: the **stock borrow fee** charged by the lender, and the
**payment in lieu** of a dividend the lender would have received. Neither changes the lot's quantity
or liability basis, so neither is a lot mutation. Each is a period expense paid in cash, booked as a
governed journal that names the short lot it belongs to.

## Queue a charge for review

`POST /api/ledger/journal-automation/short-carry-intake` takes a `RunShortCarryDraftIntakeRequest`: the
fund profile, the ledger book holding the lot, and a reviewed `ShortCarryInstruction`
(`src/Meridian.Contracts/Accounting/Lots/`). The caller never supplies amounts or lines.

`AutomatedJournalIntakeRunner.RunShortCarryIntakeAsync` (`src/Meridian.Ui.Shared/Services/`):

1. Confirms the ledger book belongs to the requested fund profile.
2. Reads the lot of record from the book and proves the instruction against it with
   `ShortCarryPostingGuard.RequireLot`: same lot identity, Short direction, still open, charged quantity
   within the open quantity, and the book's functional currency.
3. Projects the journal with `ShortCarryProjector.Lines` against the lot's liability carrying account and
   wraps it with `ShortCarryDraftBuilder` (kind `ShortCarryCharged`).
4. Queues the draft through the automated-journal intake as an `Expense` workbench draft. Nothing posts
   until the draft is reviewed, approved and posted through the manual journal workbench lifecycle.

A refusal from steps 1–3 returns `409 Conflict` with the reason; a host without the ledger journal store
fails the run rather than queuing nothing.

## What the journal contains

| Charge | Debit | Credit | Amount | Effective date |
| --- | --- | --- | --- | --- |
| Borrow fee | Stock Borrow Fee Expense | Cash | quantity × lender reference price × annual rate × accrued days ÷ 360 or 365 | last accrued day |
| Payment in lieu | Dividend Expense | Cash | quantity × declared gross dividend per unit | pay date |

Amounts are rounded at ledger currency precision; a charge that rounds to zero is refused. Charges are
functional-currency only; a foreign-currency charge needs the separate foreign-currency short treatment
and is refused.

The draft's idempotency key combines the lot record, the charge kind, the accrual interval and a digest
of the instruction, so re-running the same reviewed instruction queues nothing new, and a changed input
is a distinct charge. Tags retain the lot, period, quantity, model version and the lender statement or
dividend notice the inputs came from.

## Short positions over an ex-date

The monthly dividend schedule reads the position held when the ex-date opens. If an account is short then, the
run ends **Needs investigation** and names the account, the ex-date, the pay date and the payment in lieu, for
example USD 500.00 for 1,000 shares at $0.50. Dividends owed to long holdings are still drafted. The schedule
does not move to the next month, because a month that has moved on cannot be re-armed. Clear it one way:

- **Record the charge.** Queue it through the intake above with `accrualStart` equal to the ex-date and
  `accrualEnd` equal to the dividend's pay date. Several lots can share the amount; each may differ by one minor
  unit of rounding. Then re-arm the schedule (`POST /api/ledger/journal-automation/monthly-schedules` with its
  current version). The next run recognises the charges for that security, account and pay date, attaches them to
  the month, and the close waits until they are posted. A rejected or reversed charge does not count.
- **Acknowledge it.** When no short-carry journal can be made, for example because the lot was covered before the
  charge was drafted or the charge is in another currency, add an entry to `shortDividendAcknowledgements` when
  re-arming: the corporate action, the account, a reason and an evidence reference. The server records who
  acknowledged it and when, and the run history keeps the text. An acknowledgement covers that month only.

If the snapshots do not settle whether the account was short, or by how much, when the ex-date began to trade, the
run says the payment **may be** owed and why. A charge alone does not clear it, because there is no certain amount
to compare it with. Confirm the quantity, record what was owed, then acknowledge the dividend.

One charge pays for one dividend. When a regular and a special dividend share a pay date, the run compares the
total owed for both with the total of their charges, and neither clears until the totals agree; a dividend that
you acknowledge is taken out of the total. Record each dividend as its own charge with its own
`sourceEvidenceId`, because a second charge with identical inputs is treated as a repeat of the first. A charge
already attached to another month of the schedule is not counted again. If dividends of two months share a pay
date, the charge's `accrualStart` shows which ex-date it belongs to.

If a dividend draft of the same month is still awaiting approval, correct it if needed and post it first; the
schedule cannot be re-armed while its drafts are pending. Do not reject it to get past this: the next run finds
the rejected draft and the month ends **Blocked** until you correct, resubmit and post that draft and re-arm
again.

## Current limits

- The queued draft can be edited before approval like other automated drafts; approval review is the
  control that keeps it equal to the projection. `ShortCarryPostingGuard.RequireJournal` is not yet run at
  posting time.
- There is no browser or desktop screen for preparing an instruction yet; the route is API-first.
