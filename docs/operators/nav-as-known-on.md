# NAV as Known on an Earlier Date

**Status:** On hold for PostgreSQL pending proof of commit visibility.
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-25

Use this to find out how much a fund's ledger NAV for one date has moved because journals were
recorded late, and which journals they were. It is in the browser workstation only.

The comparison requires proof of which journals had committed by the end of the selected UTC day
and a consistent read across the fund's books. PostgreSQL currently records the transaction start.
A journal started before midnight can commit the next day. The comparison therefore returns
**Unavailable** with no figures, journal counts or export. Ordinary ledger and NAV reads are unchanged.

## Steps for a store with verified commit visibility

1. Open **Portfolio → NAV vs prior period** and choose the fund profile.
2. In **NAV as known on an earlier date**, choose the **NAV date** and the **As known on** date.
   The second date counts every journal recorded by the end of that day, UTC.
3. Read **Recorded by now** against **Recorded by** the earlier date, in total and by asset class.
4. Read **Journals recorded after** that date. Together they account for the whole difference. Some
   may not change NAV, and a journal and its reversal can cancel out, so check the list even when the
   difference is zero. The list shows the 100 most recently recorded and always gives the full count.

Figures are in the ledger books' own currency, named beside **Currency**. Nothing is converted. If the
NAV date is today, both sides are marked not final.

Both figures must come from one consistent view of the posted ledger.

## What it does not tell you

- **It is not the NAV that was reported or approved on that date.** Use the retained report packs and
  close records for that.
- **It uses the time Meridian recorded each journal.** Imported history counts from the day it was
  imported. If a database was rebuilt by importing its journals again, every journal counts from the
  day of the rebuild, and earlier dates show little or nothing.
- **Asset classes are today's.** A reclassified security shows its current class on both sides.
- It covers journals only. Account balances, positions and prices never posted to the ledger are left out.

## When there is no answer

| Message | Meaning |
| --- | --- |
| This needs the posted ledger | The host has no durable ledger. Strategy-run journals do not keep the time they were recorded. |
| No journals … had been recorded by … | Nothing for the NAV date was recorded by that day. This is not a NAV of zero. |
| At least one journal has no recording time | The figures would be a guess, so none are shown. |
| … ledger books use different currencies | The fund's Primary books cannot be added together without conversion, so no total is shown. |
| … does not state its currency | The fund has several books with journals and at least one has no currency. |
| You need ledger report access to see the journals | You may see the figures and the count. The journals need access to ledger reports. |

A fund held by another company is refused.
