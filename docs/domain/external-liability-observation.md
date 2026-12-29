# External Liability Observation

**Status:** active guidance
**Owner:** core-team
**Reviewed:** 2026-12-24

## Definition

An External Liability Observation is a dated record of what a fund owes to a lender outside its
broker: a credit line, a securities-backed line, a term loan, a repo, or another facility. It is
what someone knew on one date, taken by hand or from a lender's statement. It is not a ledger
balance and not a loan agreement.

## Relationships

- Belongs to one fund profile of one tenant and company.
- Several observations share a facility id. The facility's current observation is the uncorrected
  one with the latest as-of date.
- A correction is a new observation that names the one it supersedes.
- Broker margin debit is a separate figure that comes from the broker. See
  [Brokerage Account Snapshot](brokerage-account-snapshot.md).

## Business Rules

- Lender name, facility kind, currency, as-of date and source are required. Every economic field is
  optional: principal outstanding, committed limit, rate basis, fixed rate, index, spread, next rate reset, maturity,
  accrued interest, collateral description and collateral value.
- A missing value is unknown. It is never zero and is never carried forward from an earlier
  observation. Record a principal of zero to say that nothing is owed.
- A statement observation needs an evidence reference. A correction needs a note.
- Observations are never edited or deleted, and there is no retention limit. One observation can be
  corrected once; correct the newer one if it is also wrong.
- A facility is owed in one currency. Use a separate facility for each currency.
- An observation never posts to the ledger and never changes a cash balance or forecast.
- A committed limit is what the lender agreed to. Meridian does not calculate or show the undrawn
  part, because it is not cash and the lender may be able to withdraw it.
- Totals are per currency with no conversion. Facilities with an unknown principal are counted beside
  the total, which is then the least that is owed. Accrued interest is totalled separately.
- Outside borrowing is shown beside broker margin and is never added to it. The broker's figure can
  be missing or stale on its own.

## Examples

- A bank statement shows 250,000 USD drawn on a securities-backed line on 30 November with a
  1,000,000 USD limit. The observation records both. No figure of 750,000 appears anywhere.
- A term loan is known to exist but its balance is not to hand. It is recorded with an unknown
  principal, and the USD total says one facility is missing from it.
- The November principal was mistyped. A new observation supersedes it with a note, and both stay in
  the history.

## Implementation

- Contracts: `src/Meridian.Contracts/Banking/ExternalLiabilityDtos.cs`.
- Rules: `src/Meridian.FinancialOperations/Banking/ExternalLiabilityService.cs`.
- Storage: record kind `external-liability-observation` in `IPrivateCapitalRecordStore`, which is
  append-only in both the PostgreSQL fund-account database and the local file store.
- Routes: see [API reference](../reference/api-reference.md).

## Comparing evidence

The [treasury review](../operators/cash-and-collateral.md#review-outside-borrowing-reported-cash-and-pledges)
accepts manual observations and approved lender CSV previews. A comparison reads a dedicated ledger
liability account through the selected observation date in its own currency. Its result leaves both
figures unchanged. A facility's next rate reset and maturity are calendar events. A forecast amount
requires separate evidence.

The same tenant and company partition retains institution confirmations, holding pledges and
expected flows as distinct records. A facility's collateral description alone cannot identify
a pledged holding. A pledge refers to the holding and broker link reviewed by the operator.
It can warn about unavailable units and creates no legal restriction or order authority.
