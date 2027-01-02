---
title: Opening balances for an account
status: active
owner: core-team
reviewed: 2027-01-01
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

1. Open **Accounting → Close → Valuation and period operations** and select **Review opening balances**.
2. Select the book, the account, the statement date and the lot file. A date can have files for several accounts.
3. Select **Inspect selected lot file in a new tab**. On Tax lots, **Go to file review** takes you
   past the upload form and file list. Check the external account, date, instrument, quantity and cost
   against the broker's records. The statement usually has no cost to check them against.
4. Return to the opening tab. Resolve any blockers and select **Reload opening** to check the figures again.
   While checks are pending the totals may be incomplete. A ready preview explains how Meridian would
   record your role in preparing the statement or lot file.
5. Select **Post opening balances** only after checking the account and final figures. Look for
   **Opening balances posted** and the journal count. If confirmation is missing, reload to check what posted.
   If **Existing opening** appears, the account was already open. Check the recorded operator and figures.
   Your request made no change.
6. Select **Inspect opening journal in a new tab** to see the cash entry, or the first lot when there
   was no cash. Select a linked lot in **Opening lots** to inspect its acquisition journal in the same
   book and period. When a cost is split across several parts, each part has its own entry.
   Return to the opening tab for the full set of lots and totals. Selecting the account again retrieves
   the posted opening without submitting it. Posted quantities and costs come from the journals.
   Compare the statement with the lots during review, before posting.

The file opens in **Portfolio → Tax lots**. Inspecting it requires **Admin maintenance** or
**Manage fund structure**, separate from permission to read the book. You can compare the lots with
a retained holdings snapshot or another lot file. A missing cost prevents a cost comparison even when
the quantities agree. These checks and downloads do not update holdings or resolve differences.
Check that both files describe the same account. A holdings snapshot must use the same account
number. Another system's lot file may number that account differently. If Meridian cannot verify
the comparison, check the files and matching method and select **Try again**.
If a rounding warning appears, use **Download lots CSV** to check the exact quantities and costs.
If the mapping revision changed during upload, select **Reload profiles** and verify the retained
file's profile under **Audit details** before using it.

To return to the same file later, pin the Tax lots page in the command palette or bookmark it. Opening
the link reads the retained file again. It never stages or posts a file. If the link fails, check access
and reopen the intended file from **Staged lot files**. Check the account and date before downloading.
The original tab keeps your opening selection while it stays open.

The opening lists recent files. If the list is incomplete and the opening needs a file, select
**Find a file outside this list**. Paste the saved Tax lots address from this workstation and select
**Review linked file**. Meridian checks the file in the current company and compares it with the selected
statement. The saved link cannot change the book, account or date. If you already have a ready opening
and want to review a different file, select **No lot file** first.

You can prepare and post the opening yourself. The journals and [tax record](./tax-record.md) then
identify it as self-attested. Different users for preparation and posting alone do not prove independent review.

## When it cannot post

| Message | What to do |
| --- | --- |
| The statement and the lots differ | Check that both files are for the same date and account, then upload a corrected lot file |
| A lot has no purchase date or cost | Find it in the broker's records and upload the file again. A cost is never guessed |
| Not matched to exactly one security | Add or correct the security in the Security Master |
| No open period | Create or reopen the period that covers the first day |
| Journals up to the statement date | The book already has activity for this account. Start from an earlier statement |
| Changed after this review | Select **Reload opening** and read the figures again |
| Incomplete or mismatched opening | Reload and check the statement date, all lot parts and the totals. If you already tried to post, check for a receipt before taking any further action. |
| No recorded preparer | Check the original statement and lot file with the administrator. Restore the preparation records before posting. |
| Retained lot file does not match the requested file or company | Ask an administrator to verify that the original file was restored to the right company and location. Staging it again cannot replace a conflicting record. After correction, retry and check the external account before using it. |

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
