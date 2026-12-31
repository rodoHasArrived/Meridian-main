# Entity Books and Tax Records Delivery Plan

**Status:** active; slices 1 to 3 implemented, owner decisions accepted
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-30
**Audience:** implementers of the ledger, statement accounting, period close and the browser Accounting workspace

This plan delivers `W15-BOOKS-001`: each entity's books close monthly from source statements, and the year
produces a package a tax professional can use. The [roadmap registry](../../roadmap/README.md) owns status
and exit criteria. Facts about statements and connectors come from source and do not say which institutions
anyone uses.

## 1. The main finding

**One break still stops the first real close.** The ledger, lots, close and report packs all worked when this
plan started, but four breaks stopped one person from taking a statement to a closed month and a tax record. Slices
1 to 3 closed three of them.

| Break | What the source does today | Closed by |
| --- | --- | --- |
| Trades stop at the statement | `StatementAccountingService` left purchases and sales to their originating workflow, which was order fills | Closed by slice 3 |
| Opening lots lived in a settings file | `BrokerFillLotOptions` declared opening lots for broker fills, posted no opening journal and needed a restart to change | Closed by slice 2 |
| One person could not approve | Statement rules, exclusions, journals and close approvals each refused the person who prepared them. A book can now be set to one person, and each such step is labeled | Slice 4, done |
| Tax results are read one journal at a time | `LedgerDisposalTaxReadService` answers for a single journal | Closed by slice 1 |

## 2. What exists and what is missing

| Exit criterion | Exists | Missing |
| --- | --- | --- |
| Three monthly closes from statements to a tied trial balance | Period close, close snapshots, trial balance, fiscal-year close, statement reconciliation, trades from statements | An approval path for one person |
| Self-approved steps are labeled | Preparer attestation for dividends, account openings and statement trades, carried into reports | The label on every other step |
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

`GET` and `POST /api/ledger/books/{ledgerBookId}/account-opening` review and post the opening of one account.
The browser shows it under **Accounting → Close → Opening balances**. The figures come from an accepted
statement and a lot file already uploaded for the same date; the books start the next day.

- **All or nothing.** One database transaction posts the cash journal and one journal per lot, each against the
  account's capital. A refused lot leaves nothing behind.
- **It must agree first.** Every share quantity in the lots must equal the statement's, with a purchase date and
  cost on every lot. Each difference is named and stops the posting.
- **What was reviewed is what posts.** The request carries a token for the statement, lot file, period and
  security versions. If any changed, the opening must be reviewed again.
- **Once.** An account opens once in a book. Repeating the request returns what is posted.
- **Exact cost.** The ledger keeps a cost per share. Three shares for 100.00 have none that multiplies back, so
  such a lot is kept as two or three lots with the same dates, the same total quantity and the same total cost.
- **Labeled.** When the poster also accepted the statement or uploaded the lot file, the journals carry
  "self-attested, not independently reviewed" and the tax record shows it.
- **Fills use it.** With the PostgreSQL ledger, broker fill posting reads the same lots. Settings still win when
  they declare the account.

It refuses options, bonds, short positions, margin loans, other currencies, lots with no cost and activity
already posted up to the statement date. Unsettled trades at the statement date are not detected, so the review
compares holdings and cash as the statement states them.

### 3.3 Statement trades

`GET` and `POST /api/ledger/books/{ledgerBookId}/statement-trades` review and post the purchases and sales of one
account and period. The browser shows them under **Accounting → Close → Purchases and sales**.

- **One matching rule.** `StatementTradeLedger` decides whether a trade is posted, matched to an order fill,
  excluded, held or open. The review and the period close both use it, so they cannot disagree.
- **Never twice.** A fill matches by the broker's activity ID, or by date, side, quantity and price. A trade the
  posted fills do not explain is blocked, because it may be a near-duplicate.
- **One source per security.** Order fills keep their lots outside the ledger. A security in one account therefore
  takes its trades from fills or from statements, not both. Each side refuses once the other has posted.
- **Dates decide.** Trades post in date order. A trade that cannot post holds later trades of that security, and an
  earlier month is finished first, so every sale takes the lots it should.
- **Sale method.** First in, first out unless the reviewer picks another before the account's first sale, which
  then fixes the method for the account.
- **Cash must explain itself.** Quantity, price and fees must give the stated cash. Fees add to the cost of a
  purchase and reduce the proceeds of a sale.
- **Whole trades.** Each trade posts with its lots in one transaction. If one is refused, the trades before it stay.
- **Labeled.** When the poster also imported the statement, the journals carry "self-attested, not independently
  reviewed".

Accepted statements keep no broker-reported gain, so comparing gains with the broker is a manual step until slice 7.
Options, bonds, short sales, share transfers and other currencies are listed with the reason and block the close.

### 3.4 Approval by one person

The prepare and approve steps stay separate and are both recorded. When the same person does both, the step
carries the label "self-attested, not independently reviewed" from the journal through the close into every
export. Existing separation rules stay in force unless the book is explicitly set to single-person operation.

- **One setting for each book, off by default.** `GET` and `POST /api/ledger/books/{ledgerBookId}/operation` read
  and change it. A change needs an administrator and a written reason. Changes are kept in order and cannot be edited.
- **Checked at each step.** Turning it off affects later steps only. Labels already given stay on the journal, the
  sign-off and the close package.
- **Scope.** Statement rules, exclusions and journals, corrections of them, closing entries, close sign-offs, late
  adjustments, close approval and report package certification. One labeled sign-off satisfies a role that asks for
  more, and the count still shows one.
- **Not covered.** Journals typed by hand, asset accounting, intercompany, consolidation, private capital, waived
  critical breaks and Security Master changes keep a second person.
- **Reopening.** One written reason replaces the separate approval reference and is kept in the close history.

Operators use [Approval by one person](../../operators/one-person-approval.md).

### 3.5 What a month still needs

`GET /api/ledger/books/{ledgerBookId}/month-close` lists everything one month of a book still needs, for every
account of its owner. The browser shows it under **Accounting → Close → What this month still needs**.

- **One decision.** The page reads the controls and the close decision the lock itself uses. It says a month is
  ready only when that decision and every check on the page agree.
- **Nothing hidden.** A blocker is left out only while an open check already says the same. A blocker the page does
  not know appears in its own words. A source that cannot be read is "not checked", never done.
- **Books against statement.** The ledger's cash and share quantities, as of the month-end statement's date, must
  equal it exactly. This is a check on the page and not a condition of the lock.
- **Known gap.** The close decision requires capital accounts, partner tie-outs, fee allocation, net asset value and
  delivered investor reports from every book. A book without outside investors has none, so it can be closed to
  posting but not locked. The page says so. Slice 5b decides how such a book is declared.
- **Dead ends removed.** The page can list the statements an account needs, accept a gap with a reason and close the
  month to posting. These use the existing services and had no screen before.

Operators use [What a month still needs](../../operators/monthly-close.md).

## 4. Delivery slices

| Slice | Delivers | State |
| --- | --- | --- |
| 1 | Year-to-date tax record on screen, checked against the ledger | Implemented |
| 2 | Opening balances and lots for one account, reviewed and posted together | Implemented |
| 3 | Purchases and sales from accepted statements into the ledger and lots | Implemented |
| 4 | Labeled approval by one person for statement journals and the monthly close | Implemented |
| 5 | Monthly close for one entity: what is missing, what is unmatched, tied trial balance | Implemented |
| 5b | Lock a month in a book without outside investors. The lock now asks every book for investor capital records | Next, needs an owner decision |
| 6 | Exported tax package with documents list, labels, open items and a content hash | Planned |
| 7 | Comparison with the broker's year-end tax statement | Planned |
| 8 | Wash sales across accounts, and dividend and interest tax types | Planned |

Slices 2 to 5b lead to the first real close. Slice 1 came first because it shows, for any book, exactly what the
later slices still have to supply.

## 5. Risks

| Risk | Control |
| --- | --- |
| The record is read as a tax return | Purpose statement and limits are part of the data, so every client must carry them |
| Wash sales in another account are missed | Named as a limit until slice 8 |
| A trade is posted from both a fill and a statement | The review matches before it proposes, and an unmatched near-duplicate blocks. Fills and statement trades of one security cannot both post in an account |
| Opening cost is wrong for old lots | The opening keeps the broker's lot file as evidence and shows quantity differences. A statement rarely states cost, so check costs against the broker before posting |
| Self-approval hides a mistake | Labels cannot be removed, and the reconciliation checks do not depend on approval |

## 6. Owner decisions

Accepted by the owner on 2026-12-29.

| Decision | Answer | Needed for |
| --- | --- | --- |
| D1. May one person prepare and approve statement journals and monthly closes? | Yes, labeled self-attested. Reopening a closed period also requires a written reason | Slice 4 |
| D2. From what date do the books start? | The first day of a tax year, opened from the prior year-end statement. No earlier history is rebuilt | Slice 2 use |
| D3. Which lots does a sale use when none are named? | First in, first out, unless the account's broker is set to another method | Slice 3 |

## 7. Not in this plan

Filing or calculating tax owed, state tax, partnership tax forms, consolidation across entities, live trading
and WPF screens.
