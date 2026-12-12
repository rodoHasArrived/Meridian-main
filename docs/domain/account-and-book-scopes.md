# Account and Book Scopes

**Status:** active
**Owner:** Accounting and Ledger
**Reviewed:** 2026-10-28

These definitions align the [domain model](../architecture/meridian-domain-model.md) with the
[design charter's object model](../product/meridian-design-document.md#10-core-business-object-model).
They describe required identity and ownership; they do not claim delivery of the planned W12
operator workflows or change existing persisted contracts.

## Definitions and Relationships

| Concept | Meaning and authority |
| --- | --- |
| Financial Account (`Account`) | Entity-scoped bank, custody, brokerage, operating, vendor, or customer container for assets, cash, obligations, and observed activity. Transactions and positions retain this identity. |
| Accounting Book (`Book`) | Entity-owned accounting record with a declared basis, functional currency, fiscal calendar, and policy versions. Its periods, chart of accounts, journals, and close state establish posting context. |
| Ledger Account | A debit/credit classification in a book's chart of accounts. Financial-account identity and ledger-account identity are separate; their policy-controlled mapping is explicit. |
| Accounting Period (`Period`) | A book-scoped interval whose review, close, lock, and reopen authority applies to postings and corrections. |
| Capital Account | Investor/owner economic subledger for contributions, allocations, distributions, fees, and balances. It reconciles to the applicable book and issued investor statement. |

An entity can own multiple financial accounts and books. A portfolio groups declared holdings and
activity; it does not replace the entity that owns the accounting book. Organization, fund,
portfolio, account, and consolidated reporting views retain their source books and perimeter.
An aggregate or operational record set cannot acquire posting authority merely by being labelled
a book in a view.

## Operational headline interpretation

The workspace previously selected summed strategy-run equity whenever the total was nonzero. At
zero, the shared service substituted linked-account cash plus securities, while the desktop tile
continued to display run equity.

The consolidated operational headline uses retained account balance snapshots. Version 1 exposes
the native-currency subtotal as **Observed account cash + securities**. It uses the latest
economic observation date on or before the UTC query date for each currently linked account,
with the existing recorded-time tie-break for same-day observations. Each contributing snapshot
retains its account ID, snapshot ID, source and economic date. The query cutoff does not establish
when the operator originally knew the balance. Bank snapshots can contribute cash alone.
Missing observations or required non-bank securities values leave the requested-currency
subtotal unavailable. A different native currency is reported only under its own currency query.
The subtotal covers the named observed components and has no posted-book or comprehensive NAV authority.

Entity, sleeve, vehicle and selected-ledger cuts are ledger views. They have no declared account
balance perimeter for this headline and return an unavailable reason. Ledger comparisons and trends
identify their ledger source. Per-run equity remains strategy attribution. The legacy
`workspace.totalEquity` field is nullable because the operational summary cannot establish that
amount. Clients should read `workspace.accountHeadline`; run and historical export contracts still
use their original records and interpretations.

| Independent fixture | Expected operational headline |
| --- | --- |
| One account reports USD 125. Two runs sharing its account identity each report 0, −10 or +10 in separate runs of the fixture. | USD 125 for every run case. The separate run totals are 0, −20 and +20. |
| One bank account reports USD 0 or USD −35. | USD 0 or USD −35 respectively, with snapshot evidence. |
| A linked USD account has no balance observation. | Unavailable, with a missing-observation reason. |
| USD 100 and EUR 50 are observed before cutoff, then USD 200 is observed after cutoff. EUR pending settlement is 12. | USD 100 or EUR 50 for the respective currency at the cutoff. |

## Rules and Examples

### Delegated synthetic fill accounting

Automatic fill posting uses an operator-activated, durable grant for one tenant, financial account,
book, period, source mode, policy version and chart revision. It is a delegation to a deterministic
service, not an individual journal review or an assistant approval. The initial lane supports synthetic
USD long cash equities only; it does not activate live trading or authorize adjustments, reversals,
corporate-action approvals, close or report release. New writes recheck retained active authority in
the database transaction. Revocation prevents new effects while exact committed receipts remain
recoverable. The recorded system actor and grant identity must never be represented as a human reviewer.

### Book identity

- Every journal binds the server-owned entity, book, period, basis, currency, policy, and applicable
  dimensions. A financial-account assertion alone does not establish that posting authority.
- One custody account may map cash, receivables, and investments to different ledger accounts.
  The custody identifier and those ledger classifications remain separately inspectable.
- One economic event may have different treatments in two supported books. Each book retains
  its own approved postings and period authority; a combined view cannot conceal a missing side.
- Investor capital allocations retain participation and fee history and reconcile to ledger
  postings. An investor's capital account is not interchangeable with the capital ledger account.
- A consolidated report identifies its constituent entities and books. It does not silently
  grant permission to post into another entity's book.

Future implementations must define durable contracts, supported financial combinations, and
migration/compatibility rules before changing stored identities. Existing journal and approval
guards remain authoritative while the planned book and fund-operations workflows are delivered.
