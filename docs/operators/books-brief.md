# What Changed in Your Books

**Status:** trial
**Owner:** core-team
**Reviewed:** 2026-12-25

**Today** (browser) has a closed section, **What changed in your books since** your last visit. Open it to
see breaks and corrections that changed after that time. It is read when you open it. It changes nothing,
records no visit and is not counted as needing attention. It is not shown on your first visit.

"Last visit" moves forward each time you open Today in a new browser tab.

## What it lists

Each part lists the latest five.

| Part | Listed | Not listed |
| --- | --- | --- |
| Reconciliation breaks | Breaks that opened, reopened or closed. Each is counted once, by its latest change. | Comments, assignment, and a sign-off after an earlier resolution |
| Corrections posted | Prior-period adjustments, reversals and rebooks posted from the journal workbench | Lending and automatic adjustments, closing journals and their reversals, and routine period-end mark reversals |

How a break closed matters:

- **Resolved**: closed as explained or fixed.
- **Waived**: accepted without a fix. The difference may remain.
- **Replaced by another case**: the difference may remain in the other case.
- **Dismissed as not a real break**: recorded as a false positive.

Amounts on breaks are the differences the sources reported. A break without one complete comparison in a
known currency says "Amount not known". So does a correction whose lines use more than one currency.

## When a part is incomplete

| Text | Meaning |
| --- | --- |
| No break opened or closed / No correction was posted | The part was read completely and nothing changed. |
| This part could not be read | The read failed. Something may have changed. Retry. |
| You do not have access | Breaks need access to the break queue. Corrections need `ManageLedgerReports`, `ManageDirectLending` or `AdminMaintenance`, as the journal workbench does. |
| This list covers the whole company | You selected one account. Journals are kept by fund, so corrections are not filtered by it, and no total is given. |
| Some closed breaks record no closing time | They may have closed since your visit. No total is given. |
| Their fund is not recorded as your company's | Corrections in your company's name exist in a fund with no confirmed owner. Record the fund's owner to see them. |

## Why account value is not listed

Meridian explains a change in value only between days with one balance each, and only once the broker's cash
has been read to the end of the last day. In a synthetic check, accounts that synced twice a day had no
explainable day. Accounts that synced once a day could not explain the newest day. The part would mostly
have said "not explained", so it was left out. Use **Portfolio** to compare two dates for one account.

Posted prices whose source later changed are not listed either, because Meridian does not record when a source
changed. Use [Price changes](price-changes.md).

## Trial

Use the section for two weeks after release. Remove it if most openings show nothing useful, or if you go
straight to the break queue anyway. It stores nothing, so removing it loses no data.
