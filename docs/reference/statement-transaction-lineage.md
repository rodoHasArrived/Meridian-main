# Statement Transaction Lineage

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-07

Statement deliveries overlap. Banks and brokers re-send periods, re-issue statements, and correct
individual transactions under the same source id. Statement import deduplicates *whole files*
(raw-plus-canonical hash per fund account and period). It does not tell an operator, row by row,
which transactions a new delivery repeats, which it corrects, and which are new. Transaction lineage
answers that question from the evidence that statement import already retains. It is read-only.

Source: `src/Meridian.FinancialOperations/Reconciliation/Connectors/StatementTransactionLineage.cs`,
`StatementImportService.Lineage.cs`, `StatementTransactionHistoryCsvWriter.cs`.

## Identity

A transaction is identified by **external account + source transaction id**
(`externalTransactionId`, the FITID / broker activity id), within one fund account.

- Evidence retained for another fund account is never read, even when the bytes are identical.
- A row without a source id has no identity. It is never classified as a repeat, whatever its
  amount, date, symbol or type.
- Position and cash-balance rows are snapshots, not transactions, and have no lineage.

## Economics

Two observations of the same id are the same version when these fields agree: kind, symbol,
quantity, price, cash amount, fees/commission, activity type, trade date, settlement date, currency,
activity category and subtype, related transaction id, order id and Security Master id. Decimals
compare by value (`10` equals `10.00`); text is trimmed and codes are upper-cased. A missing fee is
not equal to a zero fee. Description and provider activity code are compared but reported as
non-economic changes.

## Row classification (`meridian.statement-transaction-lineage/v1`)

| Status | Meaning | Counted in effects as |
| --- | --- | --- |
| `New` | Id not retained before for this account. | new |
| `Repeat` | Id retained with the same economics as its current version. | excluded repeat |
| `Revision` | Id retained with different economics. Field-level changes are listed against the current version. | delta (proposed − current) |
| `MatchesSupersededRevision` | Row equals a version a later delivery replaced. | delta (proposed − current) |
| `Unidentified` | No source id. | unidentified |
| `UnidentifiedMatchesPrior` | No source id, and a retained row has the same economics. May be a repeat or a distinct transaction. It is flagged and kept. | unidentified |
| `InFileRepeat` | Same id earlier in this delivery with the same economics. | excluded repeat |
| `InFileConflict` | Same id more than once in this delivery with different economics. None is chosen. | conflict count only |
| `Snapshot` | Position or cash-balance observation. | none |

`RequiresReview` is true when a delivery contains any `Revision`, `MatchesSupersededRevision`,
`InFileConflict` or `UnidentifiedMatchesPrior` row.

**Effects** are reported per currency (`CurrencyEffects`) and per external account and symbol
(`QuantityEffects`). They are never summed across currencies. A revision that changes currency is a
removal in the old currency and an addition in the new one. Fees are summed only where known; rows
with unknown fees are counted separately (`NewRowsWithUnknownFees`, `RevisedRowsWithUnknownFees`).

**Overlap** lists every retained delivery that shares an id with the previewed one, with its trade
date range and how many of the shared ids are repeats or revisions.

## Retained history (`meridian.statement-transaction-history/v1`)

For each identified transaction, history lists each distinct version in the order deliveries first
reported it, with the first and last delivery that reported it. The **most recently retained
delivery is current**. Status:

- `Stable`: every delivery agreed.
- `Revised`: a later delivery changed the economics.
- `Contested`: one delivery reported the id twice with different economics, or the latest delivery
  went back to a version that had already been replaced. A decision is needed; none is made here.

Deliveries are ordered by retention time, with the evidence path as a tie-break.

### CSV export

`#` header lines carry the schema id, scope, delivery and transaction counts, and the content the
format does not carry. That content is `providerActivityCode`, `receiptAllocations`,
`obligationKey`, `projectedCashFlowId`, position and balance snapshots, and rows without a source
id (their count is stated). The export has one row per revision:

`account, externalTransactionId, historyStatus, revision, isCurrent, deliveries, firstEvidencePath,
firstRetainedAtUtc, lastEvidencePath, lastRetainedAtUtc, kind, symbol, quantity, price, cashAmount,
feesCommission, currency, activityType, tradeDate, settlementDate, activityCategory,
activitySubtype, relatedTransactionId, orderId, securityId, description`

Decimals keep their retained scale, a missing fee is an empty cell, dates are ISO-8601, and
formula-like text is prefixed with `'` (negative numbers are left as numbers). Load it with a
comment-aware reader, for example `pandas.read_csv(path, comment="#")`.

## HTTP

| Route | Method | Notes |
| --- | --- | --- |
| `/api/workstation/reconciliation/statement-imports/lineage` | `POST` multipart | Same form fields and file as statement preview (`fundAccountId`, `sourceInstitution`, `externalAccountId`, `periodStart`, `periodEnd`, `file`, optional `connectorId`). Returns the lineage report. |
| `/api/workstation/reconciliation/statement-imports/transaction-history` | `GET` | Query `fundAccountId`, `sourceInstitution`, `externalAccountId`, optional `format=json\|csv`. |

Both routes require the reconciliation import permissions, a tenant and company scope, and the same
fund-account ownership check as statement preview and commit (the external account must be bound
to the fund account for that institution). The lineage route parses the delivery through the same
connector, size, record-count, account-scope and currency gates as commit, so it never describes
rows that commit would refuse.

## What lineage does not do

- It does not change commit. A delivery is committed or refused by statement import exactly as
  before. Lineage is the evidence an operator reads before committing or excluding rows.
- It does not apply, reverse, rebook or restate anything. A revision does not post an adjustment, and
  it does not alter a closed period.
- It does not decide between conflicting versions or deduplicate unidentified rows.
- It does not compare against the ledger; the comparison is source-to-source, between retained
  deliveries.
