# Posted Balance Explanation

**Status:** draft implementation guidance; independent human acceptance pending
**Owner:** Accounting and Ledger
**Reviewed:** 2026-12-09

## Purpose and authority

A posted balance explanation decomposes one account row from a comparable posted-book
comparison into its contributing journal lines and their retained activity classifications.
It answers what the posted records contain and which amounts remain unclassified. It does
not infer economic causation from descriptions, establish external source completeness, or
verify an accounting policy by recomputing its own output.

The implementation composes immutable ledger records, canonical instrument identity, the
existing posted-period comparison, Financial Operations arithmetic and journal amount proof.
It creates no accounting records, approvals, orders, transfers, evidence attestations or
independent financial store. The browser extends Accounting's existing comparison panel;
the shared response can be consumed by other workstations without duplicating calculations.

## Two distinct measures

| Measure | Prior operand | Current operand | Driver contribution |
| --- | --- | --- | --- |
| `Movements` | Posted activity in the selected prior interval | Posted activity in the selected current interval | Current classified activity minus prior classified activity |
| `ClosingBalances` | Cumulative postings through the prior period's close | Cumulative postings through the selected current cutoff | Net difference of the two retained line populations; an identical inherited line cancels once |

Open-period movement comparisons use the existing equivalent-elapsed-interval rule. Closing
balance comparisons use the prior period's full close. Posting-period membership and the
comparison's explicit `asOf` knowledge cutoff remain authoritative. A new explanation does
not redefine fiscal periods, effective dates or accounting basis.

The adjacent posted trial-balance detail remains a selected-period movement and excludes
opening balances. Its movement label and debit/credit direction do not describe a cumulative
asset or payable. Use the explicitly selected closing-balance comparison for cumulative amounts.

Amounts use the account's existing normal-balance convention: debit minus credit for assets
and expenses, credit minus debit for liabilities, equity and revenue. Functional currency
comes from the selected book; incompatible retained currency, basis or policy blocks the
underlying comparison. This workflow does not translate currencies or equate carrying value
with market value.

## Reconciliation and evidence are separate

The exact decimal identity is:

```text
prior amount + classified change + unclassified change + reconciliation residual = current amount
```

`ClassifiedChange` uses only a journal's recorded `ActivityType`. That field is an accounting
classification, not proof that the described economic event occurred. No text classifier,
market factor model or language model assigns a financial cause.

`UnclassifiedChange` retains amounts whose journal lacks that classification. Its net amount
can be zero while `UnclassifiedEntryCount` is positive; the count must remain visible.
`ReconciliationResidual` retains any difference between the stated comparison change and
the available contributing lines. It is never assigned to an invented driver or rounded away.

`ArithmeticReconciled` reports the exact arithmetic result. `EvidenceVerification` remains
`NotPerformed`. Retained source references, hashes and review metadata are inspectable pointers;
their presence alone does not establish current accessibility, independent approval, freshness,
external completeness or content validity. `MissingEvidenceCount` exposes entries without
applicable retained references separately from missing activity classifications. A reference bound
to a specific `ledger-amount` subject supports only that exact fund, book, period, journal, line
and debit/credit side. It cannot support a sibling line merely because both belong to one journal.
General journal-level references remain unverified pointers. An applicable reference retained or
reviewed after the comparison's knowledge cutoff makes the explanation unavailable; the system
does not silently remove that dated support and present a complete historical explanation.

## Identity and input binding

The selected row remains bound to its book, periods, accounting basis, policy/version,
functional currency, financial account, dimensions and observation cutoff. Canonical
`SecurityId` identifies a security-keyed account. Ticker is display information for that
account; a ticker rename must not create a new financial balance, and two canonical instruments
sharing a ticker must not merge. Legacy symbol-keyed accounts remain distinct from canonical
security-keyed accounts.

The explanation request supplies both `explainAccountKey` and `expectedPopulationHash` to
the existing comparison endpoint:

```text
GET /api/ledger/books/{ledgerBookId}/periods/{periodId}/comparison
    ?measure=ClosingBalances
    &baselinePeriodId={baselinePeriodId}
    &asOf={cutoff}
    &explainAccountKey={accountKey}
    &expectedPopulationHash={populationHash}
```

Keep any dimension selectors from the original comparison. Both optional explanation
parameters are required together. The host retains ordinary ledger read permission,
authenticated tenant/company scope and exact book-ownership checks.

The service computes the explanation from the same stable source populations that produced
the comparison. The population fingerprint binds the relevant retained source operands and
provenance. If the source changes after the comparison, the response refuses to attach a
new explanation to the previously displayed totals. A fresh comparison is required.
The explanation carries its calculation version and result fingerprint for reproducibility.
The comparison fingerprint preimages are version 2 and bind retained source metadata, including
activity declarations, evidence references and rule/source-event identities. Equal amounts alone
do not make two source populations equivalent. The explanation engine is independently versioned
as `posted-balance-explanation-v2`. Version 2 adds applicable amount-subject evidence and evidence
knowledge-date admission. The shared service also compares projected dimensions with the canonical
retained-line resolver, including legacy journal metadata and line-specific metadata precedence.
An inconsistent projection cannot establish an explanation for another dimensional account.

## Investigation continuity

Following a contributor to journal proof retains the resolved comparison scope, baseline,
knowledge cutoff, selected account and expected population fingerprint in an internal return
target. Returning revalidates that source population. A changed population requires an explicit
refresh rather than silently replacing the investigation with newer amounts.

Journal amount proof evaluates the evidence currently available to its existing proof service.
Its evaluation time is separate from the retained comparison cutoff; inspecting current proof
does not retroactively certify the historical explanation. Both times and verification limits
must remain understandable in the workflow.

## Outcome states

| State | Meaning | Operator response |
| --- | --- | --- |
| `Ready` | The supported calculation is available and has no unclassified entry or arithmetic residual | Inspect support before treating the result as externally verified |
| `Incomplete` | The calculation retains unclassified entries or an arithmetic residual | Investigate the exact contributing records; preserve the unresolved portion |
| `StalePopulation` | The current source population differs from the one selected by the operator | Refresh the comparison and select the row again |
| `Unavailable` | The requested row or supported explanation cannot be established | Resolve the stated source/scope limitation; do not substitute another account |

Unavailable and stale explanations contain no usable financial totals or contributing rows.
Source service failures, unsupported queries and denied access remain failures, not empty
successful results. Cancellation propagates through the existing read workflow.
The first implementation supports at most 2,000 contributing entries per selected explanation.
A larger population returns `Unavailable` without a truncated financial bridge; narrow the
supported account/dimension scope or investigate the complete source through the existing ledger.

## Export and reproducibility

The browser exports the exact scoped comparison and selected explanation as JSON, including
decimal strings, source identities, classifications, evidence references, dates, versions,
hashes, limitations and unresolved amounts. Equivalent retained inputs yield equivalent
explanation content. `GeneratedAt` on the enclosing comparison is an observation of the read,
not a calculation operand.

The export permits independent reconstruction of the displayed arithmetic and identifies the
underlying records. It is not a signed report release, an independent audit opinion, or a
portable copy of every referenced evidence artifact. Source access and evidence retention
remain governed by their existing owners.

## Validation and related guidance

Focused coverage includes independently specified cash and income expectations, normal-balance
signs, movement versus closing semantics, inherited-line cancellation, canonical identity,
unclassified offsets, missing evidence, exact decimal precision, source changes, knowledge
cutoffs, duplicate support, endpoint authorization and a read-only browser workflow.

- [Operator procedure](../operators/posted-balance-explanations.md)
- [Product assessment and roadmap proposals](../product/reviews/financial-intelligence-opportunities-2026-12-09.md)
- [Account and book scopes](account-and-book-scopes.md)
- [Accounting context](../ai/context/accounting-context.md)
- [Operational evidence context](../ai/context/operational-evidence-context.md)

Synthetic verification, independent human acceptance and production readiness are separate
claims. The implementation does not advance roadmap acceptance or release status by itself.
