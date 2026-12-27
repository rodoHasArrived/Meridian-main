# Account Activity Exchange (`meridian.account-activity` v1)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-23

This contract moves one external account's transaction history (trades, income, fees, external
cash movements, security transfers and corporate actions) into or out of Meridian as CSV or an Excel workbook. It also reads OFX and QFX statements. Use it to:

- bring a broker's, custodian's or legacy portfolio system's transaction export into Meridian
  without a custom script,
- re-import the next period's export and see exactly which transactions are new, unchanged or
  corrected,
- finish a **hybrid migration**: an opening [holdings snapshot](holdings-snapshot-exchange.md), the
  activity after it, and a check that the two together explain an independent closing snapshot.

It carries only the activity a file supplies (`historyClaim: SuppliedActivityOnly`). It never claims
that an account's history is complete. Staging and retaining a file change no ledger. Retained activity can
then be turned into [journal drafts](#journal-drafts-from-retained-activity), which post only after approval.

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
   If the file leaves out transactions you retained earlier, they are listed here; select only those the
   source has cancelled and say why.
5. **Draft journals** from everything retained for the account. Choose the book, entity, accounting date and
   accounts, review the preview, and create the drafts. This also needs a ledger permission. See
   [Journal drafts from retained activity](#journal-drafts-from-retained-activity).
6. **Check against holdings snapshots.** Pick an opening and a closing snapshot of the same account from
   the staged [holdings files](holdings-snapshot-exchange.md) and state the cash date. If the files name
   instruments differently, choose how to match them. The link keeps these choices and re-runs the check. Opening a link never retains anything.

Rows with measured components also show the journal they propose. Evaluate a book's posting rules
**before** retaining the file: retention moves the register, and the evaluation accepts only new rows
of a current preview. That check also needs a ledger permission.

The desktop workstation has no equivalent page yet.

## Columns

| Column | Meaning |
| --- | --- |
| `schema_version` | Optional. `1`. Any other value rejects the row; other versions are not reinterpreted. |
| `activity_type` | Required. `buy`, `sell`, `dividend`, `interest`, `fee`, `deposit`, `withdrawal`, `transfer_in`, `transfer_out`, `loan_repayment`, `corporate_action`. Profiles map source codes onto these explicitly; an unmapped code is rejected, never guessed. |
| `account_id` | Required. External account identifier. One account per file. |
| `trade_date` | Required. Trade (or booking) date, in the profile's exact date format. |
| `settlement_date` | Optional. Must not precede the trade date. Empty means unknown. |
| `instrument_id_type`, `instrument_id` | Required for trades, dividends and transfers; optional for interest and fees. On deposits and withdrawals a populated `instrument_id` blocks the row (`FieldNotApplicable`); `instrument_id_type` is not read there. |
| `quantity` | Required for trades and transfers; a magnitude (the type states direction). A sell may be written negative; a buy may not. Ignored with a warning on income and fee rows; a populated value on a deposit or withdrawal blocks the row (`FieldNotApplicable`). |
| `price` | Optional on trades; an observation. When `quantity x price` differs from `gross_amount` the row warns (multiplier, accrued interest or price basis) and the gross amount is used. |
| `gross_amount` | Required for trades without a measured breakdown, dividends and interest; a magnitude. |
| `fees` | Optional magnitude on trades and income. **Empty means unknown, never zero.** |
| `net_cash_amount` | Required except on transfers and corporate actions. Read under the profile's stated sign convention and stored inflow-positive. |
| `currency` | Required. ISO 4217 code of the cash amounts. Amounts are never converted or combined across currencies. |
| `source_transaction_id` | Required. The source system's stable transaction identity; the key for repeated and corrected imports. Text that canonical export would have to rewrite for spreadsheet safety (a `;`-separated part starting with `=`, `+`, `@` or a non-numeric `-`) is rejected, so every accepted identity round-trips unchanged. |
| `source_revision` | Optional whole number (default `1`). A correction must carry a higher revision. |

### Corporate actions

A `corporate_action` row states what a split, stock dividend, merger leg or symbol change did to this
account. It has its own reading of three columns:

| Column | On a `corporate_action` row |
| --- | --- |
| `quantity` | The **signed** change in units held: `330` when 110 units split 4 for 1, `-67` when 100 units consolidate to 33. |
| `net_cash_amount` | Optional cash paid or charged, under the profile's sign convention. Use it for cash in lieu or a cash merger. A profile with unsigned amounts cannot state its direction, so the row is rejected with `AmbiguousCashDirection`. |
| `split_from`, `split_to` | Optional ratio: every `split_from` units held became `split_to`. State both or neither. A row with a ratio must state `quantity`, `0` if no units were delivered. |

A row must change units, move cash, or both. State a symbol change as two rows: units out of the old
identifier and into the new one. Price, gross amount and fees are not read on these rows, and a warning says so.

A source that writes splits as unsigned magnitudes needs a sign added before import. Meridian does
not guess the direction from a description. The canonical export writes the ratio columns only when a row
states a ratio, so other files keep the original v1 header. An installation that predates
`corporate_action` rejects these rows as `UnsupportedActivityType`. It also cannot read a register that holds
a corporate action or a cancellation: the read fails, and nothing is dropped. Take a copy of the data root before
rolling back.

### Security transfers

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

## OFX and QFX statements

Choose the built-in profile `meridian-account-activity-ofx-v1` (source system `ofx`) for an OFX 1.x or 2.x bank
or investment statement in UTF-8. The file is recognised from its content. Everything after reading (checks,
rejections, register, corrections) is the same as for a CSV.

The built-in profile maps only codes with one meaning. Any other code rejects its row and names the code.
Copy the profile and map the code yourself when you know what your broker means by it.

| OFX | Read as |
| --- | --- |
| `BUY*`, `SELL*` | `buy`, `sell`. The gross amount is the total less (or plus) the stated `COMMISSION`, `TAXES`, `FEES` and `LOAD`. With none stated, fees are unknown. |
| `BUYTOCOVER`, `SELLSHORT`, `BUYTOCLOSE`, `SELLTOOPEN` | Not mapped (`BUY.BUYTOCOVER`, `SELL.SELLSHORT`, and so on). |
| `INCOME` `DIV`, `INTEREST` | `dividend`, `interest`. `CGLONG`, `CGSHORT` and `MISC` are not mapped. |
| `REINVEST` | Two rows, `<FITID>:income` and `<FITID>:buy`, that together move no cash. |
| `SPLIT` | `corporate_action` with the ratio and change in units. Fractional cash is its own row, `<FITID>:fraction`. |
| `RETOFCAP` | `corporate_action` with cash. |
| `TRANSFER` | `transfer_in` or `transfer_out`. |
| `INVEXPENSE`, `MARGININTEREST` | `fee`. |
| Bank transactions | `BANK.<TRNTYPE>.IN` or `.OUT` by sign. Fees, interest received, deposits, transfers and payments are mapped; `CREDIT`, `DEBIT` and `OTHER` are not. |
| `JRNLFUND`, `JRNLSEC`, `CLOSUREOPT` | Rejected, so the row is visible. |
| Balances and positions | Not activity. They are counted in a warning. |

A transaction is rejected, with the reason, when the contract cannot carry part of it: a currency conversion
rate, accrued interest, withholding, a penalty, or a correction of another transaction (`CORRECTFITID`).

A saved profile for OFX must map OFX codes and state `InflowPositive` cash (`ProfileNotForOfx` otherwise).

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
| `Cancelled` | The transaction is retained as cancelled and this row does not raise its revision. | No; raise `source_revision` to reinstate it, which is a `Revision` |

Inside one file, an exact repeat of a row is counted once (`Duplicate`), an earlier revision of a
transaction is `Superseded` by its later revision, and two different rows under the same identity and
revision are both rejected. Transactions are never matched or deduplicated by amount, date or
instrument.

### Transactions a later file leaves out

Some sources cancel a trade by dropping it from the next export. When a file covers the trade date of a
retained transaction but does not list it, the stage reports it under `notInFile` with a
`RetainedActivityNotInFile` warning. The range checked runs from the file's own first trade date to its
last, inclusive.

Absence is an observation, not a conclusion: a filtered export or one cut off mid-day also leaves transactions out.
Nothing is cancelled unless an operator names the transaction in `cancelTransactionIds` and gives a
`cancellationReason` when retaining. The cancellation is a new register entry. The original stays, and
roll-forwards and register exports then leave the transaction out. If any row has no readable transaction id,
absence cannot be told, and the stage says `AbsenceNotChecked` instead.

Restaging an old file does not revive a cancelled transaction. Cancelling never reverses a posted journal;
do that through the adjustment workflow.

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
| Retain | `POST …/stages/{stageId}/retain` `{ "expectedStageHash": "…", "retainWithExclusions": false, "cancelTransactionIds": [], "cancellationReason": null }` | Appends the `New` and `Revision` rows, and a cancellation for each named transaction, to the register. Requires the previewed stage hash, the profile's unchanged revision, and the register head the preview was classified against; otherwise restage. A stage with rejected or conflicting rows needs `retainWithExclusions: true`. Retrying a retained stage appends nothing. Human operators only. |
| Export | `GET …/stages/{stageId}/activity.csv`, `GET …/registers/activity.csv?sourceSystem=…&accountId=…`, or `activity.xlsx` on either route ([Exchange Workbooks](exchange-workbooks.md)) | Canonical v1 CSV (inflow-positive). The register export carries the latest revision of each transaction. Headers `X-Meridian-Exchange-Schema`, `X-Meridian-Exchange-Content-Hash`, `X-Meridian-Exchange-Omitted-Fields` and, for registers, `X-Meridian-Exchange-Register-Head`. |
| Roll forward | `GET …/roll-forwards?openingStageId=…&closingStageId=…&cashDateBasis=TradeDate\|SettlementDate` and either `&activityStageId=…` or `&activitySourceSystem=…`, with optional `&identityBasis=…` | Read-only. See below. |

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
- No FX conversion is applied.
- Each corporate action that states a ratio is checked against the units held before its trade date:
  opening units plus earlier activity in the window. Trades dated the same day count as made after it. A
  result cut to the decimals the account holds (whole units for a whole-unit account) agrees, and the line
  states the fraction that was not delivered.
  Any other difference is a `Break`, even when the closing quantity agrees. Two actions on one instrument and
  date are `NotComparable`, because their order is not stated.

### Matching instruments

`identityBasis` states how two identifiers are taken to name one instrument. The report repeats the basis and
lists every identifier under `identities`.

| `identityBasis` | Rule |
| --- | --- |
| `SourceIdentifiers` (default) | Only the same identifier type and identifier match. A ticker never matches an ISIN, and a renamed ticker shows two breaks. |
| `SecurityMasterAsOf` | Each identifier resolves to the security that held it on the date of the observation: the opening date, the trade date or the closing date. An identifier that ended that day still counts, so both rows of a symbol change resolve. A rename or a ticker-to-ISIN change reconciles, and a ticker reassigned to another company no longer matches itself. |
| `SecurityMasterAsOfOrCurrent` | The same, but where nothing is recorded for that date, today's holder is used and the identity is reported as `AssumedFromCurrentRecord`. Use it when the Security Master was loaded after the activity. The line is wrong if the identifier was reassigned since. |

- An identifier claimed by several securities is `Ambiguous`; none is picked and it matches only itself.
  This includes an identifier still carried by both a security and the duplicate merged into it.
- Provider symbols, issuer identifiers (CIK, LEI) and shared product codes are `Unsupported` for the same reason.
- Currency always stays part of the match.
- If one snapshot lists a security under two identifiers, it may be held twice or listed twice. The line is
  `NotComparable`, not summed.
- A host without a Security Master refuses either Security Master basis with `409`.
- One comparison makes at most 5,000 dated lookups.

A reconciled roll-forward (`historyClaim: ActivityBetweenSnapshots`) shows that the supplied activity
explains the change between two observations. It does not establish any history before the opening
snapshot.

## Journal drafts from retained activity

| Step | Route |
| --- | --- |
| Preview | `POST /api/portfolio/activity-exchange/journals/preview` (read-only) |
| Accept | `POST /api/portfolio/activity-exchange/journals/accept` |

Both need an activity permission (Admin maintenance or Manage fund structure), a ledger permission (Manage
direct lending or Manage ledger reports) and access to the fund. Accepting also needs a human operator.

Each retained transaction becomes one draft in the manual journal workbench. **Nothing is approved or posted
here.** The request states the book, entity, accounting basis, accounting date (`TradeDate` or
`SettlementDate`, no default) and a chart path for each role below. A missing path makes only the journals
that need it invalid.

| Activity | Debit | Credit |
| --- | --- | --- |
| `buy` | `securities` (gross), `trading-costs` (fees) | `cash` |
| `sell` | `cash`, `trading-costs` (fees) | `sale-proceeds-clearing` (gross) |
| `dividend`, `interest` | `cash`, `income-charges` (fees) | `dividend-income` or `interest-income` (gross) |
| `fee` | `account-fees` | `cash` |
| `deposit` / `withdrawal` | `cash` / `withdrawals` | `contributions` / `cash` |
| Measured bond purchase or loan repayment | The [measured components](#measured-activity-preview), using `securities`, `loan-principal`, `accrued-interest`, `interest-income`, `withholding-tax`, `trading-costs` and `account-fees` | |

- **Your mapping is the policy.** Map `trading-costs` to the securities account to add commissions to cost, or
  to an expense account to expense them.
- **A sale leaves a balance in clearing.** The file states no cost, so the gain is not computed. Relieve the
  lots and clear the balance separately.

### What is held

A held transaction gets no draft. The preview lists it with a reason and in `exclusionsCsv`.

| Code | Why |
| --- | --- |
| `ChargesNotStated` | Gross and net differ and the source states no fees. |
| `CostBasisNotStated` | A security transfer states units but not their cost. |
| `SettlementDateNotStated` | Settlement date was chosen and the row has none. |
| `CashNotStated`, `AmountsNotStated`, `NoAmount`, `AmountsDoNotBalance`, `MeasurementsNeedReview` | The row does not state a complete, balanced set of amounts. |
| `InstrumentNotResolved` | The Security Master has no single security for the identifier on that date. |
| `CorporateActionCaseOwnsPosting` | A corporate-action case in the same book already accounts for this dividend. |
| `CorporateActionCasesIncomplete` | The security has too many cases to check that none of them covers this dividend. |
| `CorporateActionCaseRequired` | A split or other action matches a Security Master record. Post it through its [case](../domain/corporate-action-case.md). |
| `CorporateActionTermsDiffer` | The stated ratio is not the recorded one. |
| `CorporateActionNotRecorded`, `CorporateActionAmbiguous`, `CorporateActionNotChecked` | There is no single recorded action to compare with. |

A row matches a recorded action when its trade or settlement date falls from the ex-date to ten days after the
pay date (or ex-date). A matched dividend with no case in the book is drafted, with the action linked as evidence.

### Control totals

Every retained observation is counted once: superseded, cancelled, outside the dates, held, new, already
drafted, corrected or invalid. Net cash is totalled per currency at each stage, and drafted cash is read back
from the journals' own cash lines. If anything is unaccounted for, no draft is created.

Accepting needs the preview's fingerprint. A change to the register, instruments, corporate actions, accounts
or drafts makes it outdated. If transactions are left out, `acceptExclusions` must be true.

### Repeats, corrections and interruptions

- Previewing again reports drafted transactions as `AlreadyDrafted`. If accepting is interrupted, preview and
  accept again: only the missing drafts are created.
- A corrected transaction with an existing draft is a `Correction`. The draft is not changed; fix it in the workbench.
- `draftsToReview` lists drafts whose transaction was later cancelled or is now held.
- One preview covers at most 2,000 new or drafted journals. Use `from` and `to` for a longer history.

## Not covered

Automatic approval or posting, lot-level cost relief, the cost-basis effect of corporate actions, reading activity directly from a broker API, calculation of contract multipliers or accrued interest from terms, FX conversion, multi-account files,
tombstone rows from the source, and workbook sheets other than the first visible one.
