# Account Activity Exchange (`meridian.account-activity` v1)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-21

This contract moves one external account's transaction history (trades, income, fees, external
cash movements and security transfers) into or out of Meridian as CSV or an Excel workbook. Use it to:

- bring a broker's, custodian's or legacy portfolio system's transaction export into Meridian
  without a custom script,
- re-import the next period's export and see exactly which transactions are new, unchanged or
  corrected,
- finish a **hybrid migration**: an opening [holdings snapshot](holdings-snapshot-exchange.md), the
  activity after it, and a check that the two together explain an independent closing snapshot.

It carries only the activity a file supplies (`historyClaim: SuppliedActivityOnly`). It never claims
that an account's history is complete, and nothing in it posts to a ledger.

Source: `src/Meridian.Application/Subscriptions/HoldingsMigration/AccountActivity*.cs`.
Routes: `src/Meridian.Ui.Shared/Endpoints/AccountActivityExchangeEndpoints.cs`.
Workstation: **Portfolio → Account activity** (`/portfolio/account-activity`).

## In the browser workstation

The page runs the whole contract. It needs the Admin maintenance or Manage fund structure permission.

1. **Choose a mapping profile**, or describe a new source file. The server validates the profile, and
   the form keeps your entries when it refuses one.
2. **Stage the file.** Files staged earlier are listed, so you can return to one without its id.
3. **Review** how each row was read and whether it is new, corrected, unchanged or excluded.
4. **Retain** the new transactions and corrections. Excluded rows need your explicit agreement. The
   receipt is read back from the register, so it is still there after a restart.
5. **Check against holdings snapshots.** Pick an opening and a closing snapshot of the same account from
   the staged [holdings files](holdings-snapshot-exchange.md) and state the cash date. The link keeps
   these choices and re-runs the check. Opening a link never retains anything.

Rows with measured components also show the journal they propose. Evaluate a book's posting rules
**before** retaining the file: retention moves the register, and the evaluation accepts only new rows
of a current preview. That check also needs a ledger permission.

The desktop workstation has no equivalent page yet.

## Columns

| Column | Meaning |
| --- | --- |
| `schema_version` | Optional. `1`. Any other value rejects the row; other versions are not reinterpreted. |
| `activity_type` | Required. `buy`, `sell`, `dividend`, `interest`, `fee`, `deposit`, `withdrawal`, `transfer_in`, `transfer_out`, `loan_repayment`. Profiles map source codes onto these explicitly; an unmapped code is rejected, never guessed. |
| `account_id` | Required. External account identifier. One account per file. |
| `trade_date` | Required. Trade (or booking) date, in the profile's exact date format. |
| `settlement_date` | Optional. Must not precede the trade date. Empty means unknown. |
| `instrument_id_type`, `instrument_id` | Required for trades, dividends and transfers; optional for interest and fees. On deposits and withdrawals a populated `instrument_id` blocks the row (`FieldNotApplicable`); `instrument_id_type` is not read there. |
| `quantity` | Required for trades and transfers; a magnitude (the type states direction). A sell may be written negative; a buy may not. Ignored with a warning on income and fee rows; a populated value on a deposit or withdrawal blocks the row (`FieldNotApplicable`). |
| `price` | Optional on trades; an observation. When `quantity x price` differs from `gross_amount` the row warns (multiplier, accrued interest or price basis) and the gross amount is used. |
| `gross_amount` | Required for trades without a measured breakdown, dividends and interest; a magnitude. |
| `fees` | Optional magnitude on trades and income. **Empty means unknown, never zero.** |
| `net_cash_amount` | Required except on transfers. Read under the profile's stated sign convention and stored inflow-positive. |
| `currency` | Required. ISO 4217 code of the cash amounts. Amounts are never converted or combined across currencies. |
| `source_transaction_id` | Required. The source system's stable transaction identity; the key for repeated and corrected imports. Text that canonical export would have to rewrite for spreadsheet safety (a `;`-separated part starting with `=`, `+`, `@` or a non-numeric `-`) is rejected, so every accepted identity round-trips unchanged. |
| `source_revision` | Optional whole number (default `1`). A correction must carry a higher revision. |

Security transfers move units only: a transfer row carrying any price or cash field is rejected; state
the cash as its own row.

## Measured activity preview

The original v1 headers still work. CSV and Excel accept six additional numeric columns.
Use unsigned magnitudes in the row currency. A blank supplies no measurement. An explicit
zero stays in evidence and generates no journal line.

| Column | Measurement |
| --- | --- |
| `principal` | Clean purchase consideration or principal collected |
| `accrued_interest` | Interest bought or an existing receivable collected |
| `interest` | Income recognized for the first time on collection |
| `commission` | Broker commission |
| `withholding_tax` | Tax withheld at source |
| `other_fees` | Other transaction or servicing charges |

A `buy` with component values proposes a bond purchase. Supply principal, accrued interest
and commission, explicitly stating zero when applicable. The purchase pays principal,
accrued interest and charges. A `loan_repayment` is lender-side and requires principal
and at least one of the two interest fields. Cash received equals principal plus interest
less charges. If provided, aggregate `fees` must equal commission plus other fees.
Gross is principal plus interest, or clean principal for a purchase. Neither aggregate
generates another line.

```csv
schema_version,activity_type,account_id,trade_date,settlement_date,instrument_id_type,instrument_id,quantity,price,gross_amount,fees,net_cash_amount,currency,source_transaction_id,source_revision,principal,accrued_interest,interest,commission,withholding_tax,other_fees
1,buy,ACCT-001,2026-12-02,,ISIN,EXAMPLE,100,,1000,5,-1017,USD,B-1,1,1000,12,,3,0,2
1,loan_repayment,ACCT-001,2026-12-02,,,,,,,1,107,EUR,L-1,1,100,0,10,0,2,1
```

Read `rows[].journalPreview` alongside `sourceValues` in the stage. Each component line
references its measurement by `economicComponentId`. The source-amount line refers to
`cash`. The enclosing rule ID identifies the proposal. The remaining difference is signed
source cash less expected cash. Missing required measurements, unsupported precision,
mixed currencies and nonzero differences block the proposal. Review the diagnostics
and correct the source. No balancing line is added.

For a new row, call
`POST /api/portfolio/activity-exchange/stages/{stageId}/rows/{rowNumber}/journal-preview?fundProfileId=...`
with optional `ledgerBookId` and `entityId` to evaluate the fund's `SecurityPurchaseSettled`
or `LoanPaymentReceived` rule. A configured rule must consume each nonzero component
once and use source cash. This preview is read-only. Retention appends evidence only.
A changed split requires a higher revision even if net cash is unchanged. Review any
posted predecessor for reversal and rebook through the existing adjustment workflow.

The statement import preview also supports IB Flex BOND BUY rows with signed
`proceeds`, `accruedInt`, `ibCommission` and `netCash`. Other supported debit fields
are `withholdingTax` and `otherFees`. An unclassified nonzero `taxes` amount, a rebate,
a correction or a missing required field needs review. This mapping uses synthetic fixtures.

## Cash checks for rows without measured components

In inflow-positive terms, with fees stated:

| Activity | Net cash must equal |
| --- | --- |
| `buy` | `-(gross_amount + fees)` |
| `sell`, `dividend`, `interest` | `gross_amount - fees` |
| `fee` | `-gross_amount` (when gross is stated) and be negative |
| `deposit` / `withdrawal` | positive / negative |

When fees are not stated, the direction must still hold and the gap between gross and net is reported
as an unattributed charge, not recorded as a fee and not treated as zero. These are cash-settlement
checks only; they do not decide whether a commission is capitalised into cost or expensed.

Dividends and interest here are amounts received. Payments in lieu on short positions and margin
interest charged are `fee` rows in v1.

## Mapping profiles

A profile names the source-system namespace, the column for each field, the delimiter, the exact date
format, the decimal convention (`Point` or `Comma`), an explicit activity-code map and the **net cash
sign convention**, which has no default:

| `cashSign` | Meaning of `-1005.00` on a buy |
| --- | --- |
| `InflowPositive` | Cash left the account (the canonical form) |
| `OutflowPositive` | Cash arrived; a debit-style statement's buy is written `1005.00` |
| `UnsignedByActivityType` | Rejected: amounts are magnitudes and the type states direction |

Only `account_id`, `instrument_id_type` and `currency` may be file-wide constants. Types, dates,
quantities, amounts and identities always come from the source, and no expression is evaluated.
Saving an identical profile returns the existing revision; any change creates the next revision.
The built-in profile `meridian-account-activity-v1` reads the canonical columns directly.

## Identity, repeats and corrections

Each source system and account has an **activity register**: an append-only, hash-chained record of
the source observations an operator has retained. It is evidence, not a ledger. Staging classifies
every interpretable row against the register as it stands:

| Classification | Meaning | Retained? |
| --- | --- | --- |
| `New` | No retained observation has this `source_transaction_id`. | Yes |
| `Unchanged` | The retained observation has the same economic content (`1000.10` and `1000.1` are equal). | No economic change is ever added twice. A higher revision with the same content is recorded only to advance the acknowledged revision, so an older revision arriving later stays `Stale`. |
| `Revision` | A higher `source_revision` with different content: a correction. The original stays in the register and the new entry names the content it supersedes. | Yes |
| `Conflict` | Same identity and revision, different content. The source reused an identity; the diagnostic lists the changed fields. | No; blocks until corrected |
| `Stale` | A lower revision than the one retained, with different content. | No |

Inside one file, an exact repeat of a row is counted once (`Duplicate`), an earlier revision of a
transaction is `Superseded` by its later revision, and two different rows under the same identity and
revision are both rejected. Transactions are never matched or deduplicated by amount, date or
instrument.

## Lifecycle

| Step | Route | Effect |
| --- | --- | --- |
| Save profile | `PUT /api/portfolio/activity-exchange/profiles/{profileId}` | Retains a profile revision. No financial effect. |
| Read profile | `GET …/profiles/{profileId}` (optional `revision`) | Returns the current revision, or the requested earlier one. |
| List profiles | `GET …/profiles` | The built-in profile and the current revision of each saved one. |
| Stage | `POST /api/portfolio/activity-exchange/stages?profileId=…&fileName=…` (body: file bytes, ≤ 16 MiB, ≤ 200,000 rows) | Retains a read-only preview: rows, classifications, row and field diagnostics, unmapped columns and per-currency control totals. The stage records the register head it was classified against. |
| Read stage | `GET …/stages/{stageId}` | Returns the retained stage. |
| List stages | `GET …/stages?limit=…` (1 to 100, default 25) | Headers of the most recently staged files, newest first. `truncated` says older ones exist; `unreadable` counts damaged records. A stage's content hash is checked when it is opened, not when it is listed. |
| Retention state | `GET …/stages/{stageId}/retention` | `Open`, `NothingToRetain`, `Blocked`, `Outdated` or `Retained`, with the receipt rebuilt from the register. Read-only; retaining repeats every check. |
| Rejected rows | `GET …/stages/{stageId}/rejections.csv` | Rejected, duplicate, conflicting and stale rows with codes, messages and original values, formula-neutralized. Correct only those rows and restage; retained rows come back `Unchanged`. |
| Retain | `POST …/stages/{stageId}/retain` `{ "expectedStageHash": "…", "retainWithExclusions": false }` | Appends the `New` and `Revision` rows to the register. Requires the previewed stage hash, the profile's unchanged revision, and the register head the preview was classified against; otherwise restage. A stage with rejected or conflicting rows needs `retainWithExclusions: true`. Retrying a retained stage appends nothing. Human operators only. |
| Export | `GET …/stages/{stageId}/activity.csv`, `GET …/registers/activity.csv?sourceSystem=…&accountId=…`, or `activity.xlsx` on either route ([Exchange Workbooks](exchange-workbooks.md)) | Canonical v1 CSV (inflow-positive). The register export carries the latest revision of each transaction. Headers `X-Meridian-Exchange-Schema`, `X-Meridian-Exchange-Content-Hash`, `X-Meridian-Exchange-Omitted-Fields` and, for registers, `X-Meridian-Exchange-Register-Head`. |
| Roll forward | `GET …/roll-forwards?openingStageId=…&closingStageId=…&cashDateBasis=TradeDate\|SettlementDate` and either `&activityStageId=…` or `&activitySourceSystem=…` | Read-only. See below. |

Retention never changes a position, a cash balance, a ledger journal or a closed period. Posting
imported activity is a separate, governed decision outside this contract.

## Roll-forward reconciliation

Given an opening and a closing holdings stage (both `Ready`, same account, opening observed first) and
one activity source, Meridian computes:

- per instrument: opening quantity + units bought or transferred in − units sold or transferred out,
  for trades dated after the opening date and on or before the closing date;
- per native currency: opening cash + net cash of the activity whose **cash date** falls in the same
  window, where the caller states the cash date basis (`TradeDate` or `SettlementDate`).

It compares the expected values with the closing snapshot at zero tolerance and reports each line as
`Matched`, `Break` or `NotComparable`:

- A position absent from a complete (`Ready`) snapshot is flat. A cash currency absent from a snapshot
  is unknown, so its line is `NotComparable`; it is never treated as zero.
- Under `SettlementDate`, activity with no settlement date that traded by the closing date makes its
  currency `NotComparable`.
- Differences are reported, never adjusted. Matching record counts never imply a match.
- Cost basis and market value are not rolled forward; lot relief and valuation are outside v1.
- No FX conversion or cross-identifier crosswalk (ticker ↔ ISIN) is applied.

A reconciled roll-forward (`historyClaim: ActivityBetweenSnapshots`) shows that the supplied activity
explains the change between two observations. It does not establish any history before the opening
snapshot.

## Not covered

Posting retained activity to a ledger, lot-level cost relief, corporate actions (splits, mergers,
spin-offs), calculation of contract multipliers or accrued interest from terms, FX conversion, multi-account files,
deletions or tombstones from the source (a transaction missing from a later file is not treated as
reversed), and workbook sheets other than the first visible one.
