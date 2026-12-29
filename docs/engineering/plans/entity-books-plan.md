# Entity Books and Tax Records Delivery Plan

**Status:** active; slice 1 implemented, three owner decisions open
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-29
**Audience:** implementers of the ledger, statement accounting, period close and the browser Accounting workspace

This plan delivers `W15-BOOKS-001`: each entity's books close monthly from source statements, and the year
produces a package a tax professional can use. The [roadmap registry](../../roadmap/README.md) owns status
and exit criteria. Facts about statements and connectors come from source and do not say which institutions
anyone uses.

## 1. The main finding

**The books cannot yet be filled from statements.** The ledger, lots, close and report packs all work, but
four breaks stop one person from taking a statement to a closed month and a tax record.

| Break | What the source does today | Closed by |
| --- | --- | --- |
| Trades stop at the statement | `StatementAccountingService` prepares journals for interest, commissions, withheld tax, dividends, transfers and borrow fees. It leaves purchases and sales to their originating workflow, which is order fills | Slice 3 |
| Opening lots live in a settings file | `BrokerFillLotOptions` declares opening lots for broker fills. It posts no opening journal, and a restart is needed to change it | Slice 2 |
| One person cannot approve | Statement rules, exclusions, journals and close approvals each refuse the person who prepared them. The labeled exception covers only US dollar dividends (`W14-ATTEST-001`) | Slice 4 |
| Tax results are read one journal at a time | `LedgerDisposalTaxReadService` answers for a single journal | Slice 1 |

## 2. What exists and what is missing

| Exit criterion | Exists | Missing |
| --- | --- | --- |
| Three monthly closes from statements to a tied trial balance | Period close, close snapshots, trial balance, fiscal-year close, statement reconciliation | Trades and opening balances from statements; an approval path for one person |
| Self-approved steps are labeled | Preparer attestation for dividends, carried into reports | The label on every other step |
| Year-to-date package | Year-to-date record on screen (slice 1) | The exported package |
| Totals agree with the ledger and the broker's tax statement | Check against the ledger (slice 1) | Reading a broker tax statement and comparing it |
| States that it is not tax advice | On the record and in its data (slice 1) | The exported package |

## 3. Design

### 3.1 Year-to-date tax record

`GET /api/ledger/books/{ledgerBookId}/tax-record/{year}` returns one book's record for a calendar year.
An optional `through` date ends the range earlier. The browser shows it under **Accounting → Close → Tax
record**.

- **One read.** Journals, sales and open lots come from the same database snapshot, so a posting made during
  the read cannot appear in one part and not another.
- **Gains by holding period.** Totals come from the lots each sale used. The existing per-journal calculation
  is reused, so both views always agree.
- **Ledger check.** Recognized gains are compared with the realized gain and loss accounts. Each journal that
  differs is listed with the reason.
- **Income and expenses by type.** Every line opens to its postings, and every posting to its documents.
- **Open items.** Problems found in this book, with counts: missing amounts, results that can change, open
  periods, days with no period, postings without a document, self-attested postings.
- **Limits.** What the record never covers, shown even when there are no open items.

Three rules keep it honest. A sale with a missing amount is left out of the totals and stays in the list. Open
lots that cannot be read are shown as unavailable, not as none. A loss whose wash sale evidence is incomplete
counts in the totals and is flagged, because the ledger has already recognized it.

### 3.2 Opening the books

A reviewed opening entry for one account and date, prepared from an accepted statement and the broker's lot
list. It posts the opening balances and creates the lots together. The lot quantities must match the
statement's positions, and the lot costs must match the opening balance. Broker fill posting then reads the
same lots instead of a settings file.

### 3.3 Statement trades

Purchases and sales in an accepted statement become proposed lot journals, using the existing atomic lot
posting. A sale takes lots by the book's method. The proposed gain is compared with the broker's when the
statement reports one. A trade already posted from an order fill is matched and never posted twice.
Unsupported trades are listed with a reason and block the close until resolved.

### 3.4 Approval by one person

The prepare and approve steps stay separate and are both recorded. When the same person does both, the step
carries the label "self-attested, not independently reviewed" from the journal through the close into every
export. Existing separation rules stay in force unless the book is explicitly set to single-person operation.

## 4. Delivery slices

| Slice | Delivers | State |
| --- | --- | --- |
| 1 | Year-to-date tax record on screen, checked against the ledger | Implemented |
| 2 | Opening balances and lots for one account, reviewed and posted together | Next |
| 3 | Purchases and sales from accepted statements into the ledger and lots | Planned |
| 4 | Labeled approval by one person for statement journals and the monthly close | Planned; needs D1 |
| 5 | Monthly close for one entity: what is missing, what is unmatched, tied trial balance | Planned |
| 6 | Exported tax package with documents list, labels, open items and a content hash | Planned |
| 7 | Comparison with the broker's year-end tax statement | Planned |
| 8 | Wash sales across accounts, and dividend and interest tax types | Planned |

Slices 2 to 5 lead to the first real close. Slice 1 came first because it shows, for any book, exactly what the
later slices still have to supply.

## 5. Risks

| Risk | Control |
| --- | --- |
| The record is read as a tax return | Purpose statement and limits are part of the data, so every client must carry them |
| Wash sales in another account are missed | Named as a limit until slice 8 |
| A trade is posted from both a fill and a statement | Slice 3 matches before it proposes, and an unmatched near-duplicate blocks |
| Opening cost is wrong for old lots | Slice 2 keeps the broker's lot list as evidence and shows differences |
| Self-approval hides a mistake | Labels cannot be removed, and the reconciliation checks do not depend on approval |

## 6. Owner decisions

Open. Slices 1 and 2 can proceed without them.

| Decision | Recommendation | Needed for |
| --- | --- | --- |
| D1. May one person prepare and approve statement journals and monthly closes? | Yes, labeled self-attested. Reopening a closed period also requires a written reason | Slice 4 |
| D2. From what date do the books start? | The first day of a tax year, opened from the prior year-end statement. No earlier history is rebuilt | Slice 2 use |
| D3. Which lots does a sale use when none are named? | First in, first out, unless the account's broker is set to another method | Slice 3 |

## 7. Not in this plan

Filing or calculating tax owed, state tax, partnership tax forms, consolidation across entities, live trading
and WPF screens.
