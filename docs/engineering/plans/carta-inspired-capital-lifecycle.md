# Carta-Inspired Commitment-to-Cash Delivery Plan

**Status:** active working plan; first slice in progress, later capabilities are candidates
**Owner:** Accounting and Ledger
**Reviewed:** 2026-11-10

## Selected increment

Deliver a durable commitment-to-cash workflow in the existing browser Accounting capital-calls
workspace. Reuse Meridian's commitment roll-forward, capital-call allocation and draft builders,
manual-journal approval/posting, bank-statement evidence, and certified reporting. This is a bounded
increment of [W12-CAPITAL-001](../../roadmap/generated/roadmap-register.md#w12-capital-001---governed-investor-capital-and-allocation-lifecycle), not
acceptance of its full investor-allocation, equalization, series, master-feeder or WPF scope. The
[roadmap registry](../../roadmap/README.md) remains the status authority; the older
[commitment blueprint](../blueprints/accounting/commitment-and-capital-call-engine.md) provides
broader design context, not a claim that every proposed interface is implemented.

The product pattern being adopted is a connected workflow with inspectable evidence: an approved
obligation backs a call, posted issuance raises a receivable, and separately observed cash settles
it. A generated notice is a reporting artifact. It is not delivery confirmation or cash received.

## First-slice contract

- Retain versioned commitment terms and approval evidence under exact tenant, company, entity,
  fund, book, investor/capital-account and currency scope. Amendments require renewed approval;
  client-supplied totals cannot replace the approved server record. The selected book must be owned
  by a `FundStructureNodeKindDto.Entity` with a concrete entity ID.
- Calculate called/uncalled balances from governed posted activity. Bind a call to the approved
  commitment revision, reject stale or foreign-scope inputs, and apply commitment capacity checks
  atomically when postings commit. Concurrent calls cannot exceed the same remaining commitment.
- Create call and funding drafts through the existing journal workbench. Draft, submitted,
  approved, posted, partially funded and funded states remain distinct. Issuance and funding
  preserve balanced journals, period locks, retained evidence and idempotency.
- Bind funding to an identified retained bank-statement line and posted call. A new request key
  cannot reuse the same bank line to create duplicate cash. Each receipt must match the entire
  retained bank transaction's amount, currency, entity and effective date; one bank line cannot be
  split across LPs. Partial funding means a smaller complete receipt against an outstanding call.
- Generate capital-call notices from a certified Reporting dataset only after issuance is posted.
  Retain source call/journal identities and approved reporting scope; block missing or stale
  authority. Reuse the reporting engine rather than adding a separate document renderer.
  Stable notice operation UUIDs recover the original certified package after response loss,
  restart and concurrent retries; deliberate regeneration uses a new UUID. PostgreSQL Reporting
  run claims are required. Notices address one complete posted commitment installment each;
  multiple commitments for one investor in the same call receive separate notices. The browser
  includes the selected commitment ID and maps each retained notice to that exact call line.
- Expose authority, current balances, blockers, source links and supported actions through shared
  contracts/services. Extend `/accounting/capital-calls` under the existing Accounting navigation;
  use the existing `/api/ledger/...` route family and authenticated server-side actors.

Production persistence uses PostgreSQL. Synthetic fixtures support development; in-memory behavior
alone cannot establish durable acceptance. No Carta connection, live money movement, automatic
notice delivery, legal subscription execution, new root navigation or WPF implementation is part of
this increment.

The shared wire contract uses `PrivateCapitalScopeDto`, versioned `PrivateCapitalCommitmentDto`,
frozen `PrivateCapitalCallDto` plans and `PrivateCapitalPostingReceiptDto` observations.
`IPrivateCapitalStore` owns persistence; the application service resolves approved terms rather than
accepting them from browser input. Commitment edits carry an expected revision, and retaining a
call carries the reviewed plan hash. These additive interfaces preserve the existing journal
workbench as approval/posting authority.

## Operator sequence and acceptance

1. Select the exact fund/book/currency scope. Record commitment terms with their source evidence,
   then approve the current revision through the supported commitment workflow. Existing unmatched
   historical capital activity blocks adoption pending opening reconciliation; this increment does
   not implement automatic opening-balance migration.
2. Preview a call against approved commitments. Review allocation totals, dates, remaining
   capacity and blockers; create the issuance drafts and complete the ordinary journal review,
   approval and posting path. A preview or generated draft does not issue a posted call.
3. Generate the notice through Reporting from the posted issuance. Review its dataset and retained
   journal references. Sending a notice remains a separate action outside this slice.
4. Upload a structured bank observation to Evidence Vault as `BankEvidence` or `BankStatement`,
   complete document review, then use **Import reviewed bank observation** with its vault reference
   and document ID. This imports the observed bank record, not a journal. Review the returned
   source amount/date and match it to the posted installment. Create the funding draft, complete
   journal approval/posting, and reconcile call receivable, cash and remaining commitment. Partial
   funding stays visible; a commitment is not cash and issuance is not settlement. Call and funding
   must use the same open accounting period, with each effective date inside that period. Funding
   across accounting periods is a later extension.
5. On retry or restart, recover the original committed operation/receipt. Posted journals and
   economic receipts remain immutable. Native capital-call reversal/rebooking and legacy opening
   migration are not implemented by this increment; those operations remain blocked rather than
   editing balances or implying an unsupported correction.

Funding requires actual retained banking rows from the same database used by ledger posting,
classified with `TransactionType = "CapitalCallFunding"`. Rows must be non-voided and positive;
uploading an evidence link alone does not create a banking row or establish cash receipt.

A row can come from a reviewed observation, below, or from a bank reconciliation case. In the second
route the statement line and an independent bank feed must agree, and saving the case's linked draft
retains that line. Its reference has kind `bank-statement-movement-v1` and names the bank account. The
journal's authority then carries the same `CashFinancialAccountId`, and posting requires its cash line
to use that account. Reviewed observations keep the fund-level cash account. Both routes share the
same journal approval, posting checks and one-use rule for bank rows. The case route adds no document
review, because two independent bank sources already agree.

The two routes share no bank identity, so posting refuses funding whose legal entity, currency, amount
and transaction, booking or value date match funding already posted through the other route. A lock per entity and
currency makes concurrent postings take turns. The case and the journal workbench show the same reason
earlier.

The reviewed source is one UTF-8 JSON object, for example:

```json
{
  "bankTransactionId": "66666666-6666-4666-8666-666666666666",
  "entityId": "11111111-1111-4111-8111-111111111111",
  "amount": "25000.00",
  "currency": "USD",
  "effectiveDate": "2026-11-10",
  "transactionDate": "2026-11-10",
  "settlementDate": "2026-11-10",
  "direction": "Credit",
  "statementReference": "synthetic-account/2026-11-10/line-1",
  "observedAtUtc": "2026-11-10T09:00:00Z"
}
```

Use the real owned entity and stable bank-line identity from the reviewed source. Effective and
settlement dates must agree; the observation must already be settled and observed before source
retention. Amounts must fit Banking's exact `NUMERIC(19,4)` storage. Imported observations retain
their original document identity/hash and reviewer; mismatched retries cannot overwrite them.

Before generating notices, configure exactly one `PrivateCapital:NoticeRecipients` entry per scoped
investor. Its `RecipientPrincipalId` explicitly identifies the intended recipient;
`ReviewGroupPrincipalId` is required and names the internal maker-checker review group. An
`InvestorId` is an economic identity, not a login or group principal. For example, use real configured
principal IDs in place of these synthetic placeholders:

```json
{
  "PrivateCapital": {
    "NoticeRecipients": [
      {
        "TenantId": "synthetic-tenant",
        "CompanyId": "synthetic-company",
        "FundProfileId": "synthetic-fund",
        "InvestorId": "synthetic-investor",
        "RecipientPrincipalId": "configured-recipient-principal",
        "ReviewGroupPrincipalId": "configured-internal-review-group"
      }
    ]
  }
}
```

Required verification before claiming this slice verified:

- Independent arithmetic example: a 1,000 commitment, 300 posted call and 100 receipt leaves 700
  uncalled and 200 receivable; funding does not reduce uncalled a second time.
- Reject foreign scope/currency, unapproved or changed commitment revisions, missing evidence,
  overcalls, overfunding, duplicate/split bank-line use, unmatched legacy activity, cross-period
  funding and locked-period postings. Refuse missing, duplicate or incomplete notice mappings.
- PostgreSQL tests cover competing calls/receipts, transaction rollback and reconstructed-service
  retry without duplicate journals or receipt consumption.
- Notice tests refuse unposted issuance and prove the retained certified dataset matches posted
  investor allocations. Browser tests exercise the workflow, blockers and partial funding through
  the shared API; desktop Chromium checks cover keyboard operation and readable dense layouts.

These are acceptance requirements, not a record that the checks have passed. Record actual command
results in the delivery report and link focused tests from the roadmap only when present.

## Fund capital previews: dealing, allocation and sleeve reservations

Three stateless calculations sit beside the commitment-to-cash slice under W12-CAPITAL-001. Each
works only on the inputs it is sent: it posts no journal, changes no unit register, reserves no
cash and authorizes no order. Retaining a struck dealing, posting unit issuance and feeding the
results into close are later steps.

| Route | Calculation | Methodology and limits |
| --- | --- | --- |
| `POST /api/ledger/fund-capital/dealing/preview` | `FundDealingStrikeCalculator` (`src/Meridian.Ledger/FundDealingStrike.cs`) | `single-class-forward-pricing-v1`. Every order deals at pre-dealing net assets ÷ units outstanding, or the inception price when no units exist. Subscriptions are confirmed cash; redemptions are units, and their proceeds are reported as payable, not paid. A valuation line with no amount, a non-positive NAV against outstanding units, or net assets with no units to own them, blocks the strike, and the NAV figures come back null rather than zero. Unconfirmed cash stays pending. An order already dealt, or repeated in the batch, is rejected. The result carries a SHA-256 input digest and the dealing's own rounding residual. Fees, equalisation, swing pricing, gates, notice periods and multiple classes are out of scope. |
| `POST /api/ledger/fund-capital/allocation/preview` | `FundAmountAllocator` (`src/Meridian.Ledger/FundAmountAllocator.cs`) | `largest-remainder-v1`. Each participant's exact share is truncated to the currency's minor unit, and the leftover units go to the largest remainders, with ties broken by identifier, so input order never changes the split. The source is rounded once, and that difference is reported. The caller names the basis; the allocator does not decide which basis an agreement requires. |
| `POST /api/fund-structure/sleeves/reservations/preview` | `SleeveCapitalReservationPlanner` (`src/Meridian.Contracts/FundStructure/SleeveCapitalReservationPlanner.cs`, in Contracts so backtests and execution can apply the same policy) | `no-over-reservation-all-or-nothing-v1`. Virtual budget transfers between sleeves conserve the total. Existing reservations count first. New requests are decided in (requested-at, id) order and are granted only if both the sleeve's unreserved budget and the parent's unreserved settled cash cover them. Unknown settled cash blocks every request. Budgets above cash are reported, not refused. Sleeves are analytical earmarks, not accounts or legal owners. |

The sleeve rebalance plan, `POST /api/fund-structure/sleeves/rebalance/preview`
(`SleeveTargetRebalancePlanner`), is a fourth stateless calculation in the same endpoint group. It
nets sleeve target weights into proposed trades for the shared account; method and limits are in
[Planning a rebalance across sleeves](../strategy-lifecycle-assessment.md#planning-a-rebalance-across-sleeves).

Regression scenarios with hand-worked expected figures are in
`tests/Meridian.Tests/Ledger/FundDealingStrikeTests.cs`, `FundAmountAllocatorTests.cs`,
`tests/Meridian.Tests/FundStructure/SleeveCapitalReservationPlannerTests.cs` and
`tests/Meridian.Tests/Ui/FundCapitalEndpointsTests.cs`. These are synthetic checks, not accounting
or regulatory certification.

## Fund capital previews: record-date distributions and investor unit statements

Three further stateless previews work from the class's dealt unit movements (the figures a strike
produced: date, investor, kind, dealing NAV per unit, cash and units). `FundUnitMovementRegister`
refuses an inconsistent register before anything is computed: a repeated movement identifier, units
and cash that do not agree at the movement's own dealing price under `NavPerUnitCalculator`, or a
redemption that leaves an investor with negative units at any date close. Movements on one date are
netted before that check, so same-day order does not matter. Like the routes above, these post,
pay, retain and publish nothing.

| Route | Calculation | Methodology and limits |
| --- | --- | --- |
| `POST /api/ledger/fund-capital/distribution/preview` | `FundUnitDistributionCalculator` (`src/Meridian.Ledger/FundUnitDistribution.cs`) | `record-date-units-largest-remainder-v1`. Holders of record are the register at the close of the record date: a subscription dealt on the record date is entitled, one dealt the day after is not, and a redemption after the record date keeps the entitlement (`UnitsAtPaymentDate` shows it). The declared amount is split by units with `FundAmountAllocator`, so the lines sum exactly to it and each rounding minor unit goes to a named holder. When class net assets at the record date are supplied, NAV per unit before and after the payable is stated, and the drop equals the distribution per unit; unknown net assets leave both null. A declaration already allocated, no units of record, or a declaration above known net assets blocks the allocation. The result is a payable: nothing is paid, nothing is reinvested and no tax character is inferred. |
| `POST /api/ledger/fund-capital/investor-statement/preview` | `FundInvestorUnitStatementBuilder` (`src/Meridian.Ledger/FundInvestorUnitStatement.cs`) | `unit-register-capital-rollforward-v1`. For each investor, opening and closing value are units at the opening and closing date close × the supplied approved NAV per unit; subscriptions and redemptions enter at dealt cash and distributions by record date. Investment result = closing − opening − subscriptions + redemptions + distributions, so a dealing at NAV is never gain or loss and an investor who entered after appreciation earns none of it. The money-weighted return is Modified Dietz (flows weighted by days remaining over days in the period), an approximation of the investor's period IRR, not the class time-weighted return. The class rollforward and the rounding left between the class value and the sum of investor values are reported, never absorbed. A NAV the period needs (units outstanding at that date) that is not supplied blocks every value and result; units and flows are still shown. NAV per unit is taken as net and approved: fees, accruals and distribution payables are inside it, and nothing is accrued here. Entitlements for a non-holder of record, or repeated for one investor, are refused. |
| `POST /api/ledger/fund-capital/investor-statement/restatement/preview` | `FundInvestorUnitStatementRestatementPreview` (same file) | Rebuilds the retained and corrected statements, refuses the request when the original inputs do not reproduce the supplied retained input digest, and lists each investor whose units, flows, closing value or investment result changed, with the deltas. Statements for different funds, classes, currencies or periods cannot be compared. Neither statement is altered; publication and retention remain with the report-pack workflow. |

The browser Accounting workspace's capital-accounts section mounts an **Investor unit statement**
panel (`src/Meridian.Ui/dashboard/src/screens/accounting-screen.investor-unit-statement.tsx`) over
the first two routes. Operators paste dealt movements as CSV (header
`movementId,investorId,dealingDate,kind,navPerUnit,cashAmount,units`), optionally allocate a
declared distribution, whose entitlements are then carried into the statement request, and preview
the rollforward with unavailable values shown as unavailable rather than zero. The panel sends each
already-added declaration as previously declared, so the same distribution cannot be added twice.

Regression scenarios: `tests/Meridian.Tests/Ledger/FundUnitDistributionTests.cs`,
`FundInvestorUnitStatementTests.cs`, the new cases in `tests/Meridian.Tests/Ui/FundCapitalEndpointsTests.cs`
and `src/Meridian.Ui/dashboard/src/screens/accounting-screen.investor-unit-statement.test.tsx`.
Out of scope: retaining statements or payables, posting distribution journals, reinvestment,
multiple classes or currencies within one statement, and fee or equalisation calculation. The class
time-weighted return is now the separate route below.

### Capital liquidity ladder and class return (2026-12-14)

Two further previews answer treasury's "when do investor outflows outrun the cash that is there?"
and the reviewer's "what did the class earn, as distinct from each investor?". Both are
permission-gated (`ViewLedgerReports` or `ManageLedgerReports`), tenant-scoped and non-mutating.

| Route | Calculation | Methodology and limits |
| --- | --- | --- |
| `POST /api/ledger/fund-capital/liquidity-ladder/preview` | `FundCapitalLiquidityLadderBuilder` (`src/Meridian.Ledger/FundCapitalLiquidityLadder.cs`) | `capital-activity-liquidity-ladder-v1`. One ladder per currency; nothing is converted. Settled cash is the bank-confirmed balance at the as-of close and already includes every confirmed call receipt, so receipts only reduce what a call still owes and are never added to cash twice; receipts dated after the as-of date are refused. Each commitment reports total, called, funded, uncalled, called-unpaid, overdue called-unpaid and unfunded (uncalled + called-unpaid); an over-funded call is reported and its excess is not netted against other calls or against unfunded. The currency's uncalled total floors each commitment at zero, so one investor's over-call never nets against another's capacity. A call due on the as-of date and unpaid at that close counts as overdue. Tiers: **contractual** — dealt redemption proceeds, declared distributions, called-unpaid capital not yet due, caller-supplied contractual flows; **anticipated** — unconfirmed subscriptions, undealt redemption requests (estimate or unknown) and any inflow already past due (owed, but collection not established); **contingent** — uncalled commitment, reported but in no balance. Overdue outflows stay contractual at the as-of date because they are still owed. Each row carries three balances from settled cash: confirmed-only (no inflows), contractual and anticipated. Every measure that goes negative inside the horizon is reported as a gap with its first and deepest date; the diagnostic names uncalled commitment as contingent capacity that needs a notice the ladder does not issue. Missing or unavailable settled cash blocks every balance for a currency that has flows (flows are still listed; a currency with only commitments has no rows to block); an unpriced redemption request inside the horizon leaves the anticipated balance unstated. Duplicate identifiers, receipts for unknown calls, calls on unknown commitments, dealt redemptions without proceeds and amounts beyond currency precision are refused. SHA-256 input digest. |
| `POST /api/ledger/fund-capital/class-return/preview` | `FundClassTimeWeightedReturnCalculator` (`src/Meridian.Ledger/FundClassTimeWeightedReturn.cs`) | `nav-per-unit-chain-linked-twr-v1`. Sub-period return = (closing NAV per unit + distributions per unit ex in the sub-period) ÷ opening NAV per unit − 1, chain-linked. Under forward pricing dealings do not move the price, so the series excludes capital flows. A distribution going ex between marks is treated as reinvested at the next mark and flagged as an approximation. An unavailable mark blocks both adjacent sub-periods and the cumulative figure. NAV per unit is taken as approved and net; nothing is accrued. |

The browser panel **Capital liquidity and class return**
(`src/Meridian.Ui/dashboard/src/screens/accounting-screen.capital-liquidity.tsx`) sits under the
investor unit statement. Operators paste settled cash (`currency,amount,source`; blank amount =
unavailable) and capital activity (`kind,id,investorId,reference,currency,date,amount`, kinds
`commitment`, `call`, `receipt`, `pending-subscription`, `redemption-dealt`,
`redemption-requested`, `distribution`), and NAV marks (`date,navPerUnit,source`) with optional
distributions per unit (`distributionId,exDate,amountPerUnit`). Regression scenarios:
`tests/Meridian.Tests/Ledger/FundCapitalLiquidityLadderTests.cs`,
`FundClassTimeWeightedReturnTests.cs`, the new cases in `FundCapitalEndpointsTests.cs` and
`accounting-screen.capital-liquidity.test.tsx`. Out of scope: reading the inputs from the
commitment register, dealing register or bank feeds (the panel takes pasted inputs), issuing calls,
posting payables, FX translation, notice-period or gate modelling, and WPF parity.

## Retained unit register (2026-12-22)

The previews above take pasted inputs and keep nothing. The unit register keeps a share class's
dealings, distributions and statements, and supplies the units and prior orders itself. Operator
steps are in the [investor unit register guide](../../operators/investor-unit-register.md).

| Concern | Contract |
| --- | --- |
| Authority | The register owns units. The ledger owns money. `FundUnitRegisterService.TieOutAsync` compares them by fund event and adjusts neither. |
| Scope | Tenant, company, entity, fund and currency come from the ledger book named by `ledgerBookId`, under the existing private-capital permission checks. |
| Pricing | `FundDealingStrikeCalculator`, `FundUnitDistributionCalculator` and `FundInvestorUnitStatementBuilder`, unchanged. `FundUnitRegisterState` adds ordering, correction and review rules only. |
| Storage | Append-only events of kind `fund-unit-register-event` in the existing `IPrivateCapitalRecordStore` (file or PostgreSQL). No migration. Each event carries the digest of the one before it. That detects an altered event or a gap, but not removal of the newest events. |
| Concurrency | Every command carries a command ID and the expected revision. A repeated command returns the current register; a stale one is refused. |
| Approval | Proposed activity has no effect. Approval needs a different operator and prices the proposal again; a different input digest is refused. |
| Duplicates | An order ID deals once per ledger book, and a cash receipt reference pays for one order per ledger book. |
| Corrections | A correction names the approved activity it replaces and keeps its date. Later activity is not repriced; it is flagged while its own inputs would give different figures. A withdrawal takes an activity out of effect without a replacement. |
| History | `asOf` selects the ownership date and `knownAt` the events recorded by then. |
| Statements | Retained as built. Reading one rebuilds the period from today's register and lists who differs. |

Routes sit under `/api/ledger/private-capital/unit-registers`. Rolling back the application leaves
the events unread and changes no other record.

Accounting assumptions for review: single class, single currency, forward pricing on net assets
before the orders, six-decimal units and prices, half-even rounding, distributions as payables from
the record date, and no fees or equalisation. Receipt references are operator statements; the
register does not verify them against the bank feed. Synthetic tests are not accounting or regulatory
certification. WPF parity, distribution tie-out, payment tracking and report-pack publication remain open.

## Later capability candidates

Research supports the following sequence after the first slice. These are proposed follow-ups under
existing roadmap ownership, not new accepted priorities or implementation claims.

| Candidate | Meridian owner / reuse | Boundary |
| --- | --- | --- |
| Portfolio-company financial/KPI requests with submission history and source tracebacks | Existing Data, Documents and valuation services; W10-PROV-001 evidence and applicable W11-PASSPORT-001 subjects | Extracted figures require review; a connector is not an audit of completeness |
| Valuation workpapers, approved posting preview and NAV impact drilldown | Existing valuation, ledger and W12-FINRPT-001 reporting seams | Preserve method/input versions; do not replace immutable books with scenario results |
| Entity/LP/GP relationship and waterfall-impact drilldowns | W12-CAPITAL-001 capital records and existing waterfall calculations | Legal ownership, economic participation and consolidation remain separate |
| Reserve and exit scenarios tied to actuals | Existing forecasting/portfolio services | Versioned hypothetical scenarios remain separate from posted state |
| Evidence-complete audit packages and controlled LP reporting | W12-FINRPT-001, W10-PROV-001 and W11-STAKE-001 | External access requires publication policy and recipient entitlements |
| Carry vesting, private-credit servicing and investor relationship workflows | Applicable W12-CAPITAL-001, W12-CREDIT-001 and existing workflow owners | Require their own bounded scope and numerical/persistence evidence |

Do not expand this increment into employee-equity administration, transfer agency, tax filing,
legal services, lending, payments, a generic CRM replacement or broad Carta API synchronization.
Carta's hosted services are product research, not a dependency on a Carta subscription.

## Research basis

Carta's official [capital-call tour](https://carta.com/explore/fund-erp/capital-calls/) documents
allocation checks and per-investor notice previews. Its
[data-collection tour](https://carta.com/explore/fund-erp/data-collection/) describes recurring
requests and source tracebacks; the
[valuation tour](https://carta.com/explore/fund-erp/portfolio-valuations/) links valuation workpapers
to accounting; the [auditor portal](https://carta.com/explore/fund-erp/auditor-portal/) organizes
retained evidence; and the [LP portal](https://carta.com/explore/fund-erp/lp-portal/) supports
controlled disclosure. These official descriptions were reviewed on 2026-11-10; feature availability
depends on Carta's product and plan. Meridian adopts relevant workflow capabilities through its own
domain and control boundaries.
