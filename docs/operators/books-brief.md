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
| Reconciliation breaks | Breaks that opened, reopened or closed. Each is counted once, by its latest change. | Comments, assignment, a sign-off after an earlier resolution, and new cases for a difference that was already there |
| Corrections posted | Prior-period adjustments, reversals and rebooks posted from the journal workbench | Lending and automatic adjustments, closing journals and their reversals, routine period-end mark reversals, and consolidation eliminations |

A break opened when its case was added to the queue, not on its business date. An overdue receipt or an old
dividend found today counts as opened today.

When a later statement still shows an old difference, Meridian adds a new case linked to the old one. These
are counted apart as "found again", not as opened. If the source gives no way to link the two cases, as with
bond collections and unreferenced statement rows, the new case is listed as opened.

A consolidation elimination records the last posted one as its source, even for routine eliminations in a
later period. Meridian cannot tell the routine ones from corrections here, so none is listed. Review them in
consolidation.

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
| Some open breaks do not record when they were added | They were stored before Meridian kept that time, and no break with the time is older than your visit. They may be new. No total is given. |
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
