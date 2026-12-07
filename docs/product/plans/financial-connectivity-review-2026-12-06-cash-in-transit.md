# External financial connectivity review: transfers between accounts

**Status:** Strategic review and prioritization input
**Owner:** core-team
**Reviewed:** 2026-12-06
**Baseline:** `5af003c74d24d50e1e560cf7cee1281842db9236`, origin/main. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [5 December review](financial-connectivity-review-2026-12-05.md). That review listed tracing bank-to-broker transfers across a cutoff as a later treasury item and recorded an ambiguity in how servicer statement rows are assigned to loans. Both are implemented in the accompanying pull request. This document records what the source showed, the opportunities considered, and what remains.

Work already open at the baseline was left alone: per-currency treasury cash (#3949), account permissions at order admission (#3954) and connection retirement (#3962).

## What the source showed

Evidence labels: **verified** means read in source at the baseline during this review; **carried** means taken from an earlier review without re-reading; **hypothesis** means a product idea with no defect behind it.

### Institutions, connections, accounts and capabilities

| Concept | Where it lives | Gap |
|---|---|---|
| Connection | `ProviderConnectionConfig` (`Meridian.Core/Config/ProviderConnectionsConfig.cs`): provider family, connection type and mode, credential reference, institution, one external account, tenant, production-ready flag | One external account per connection. Plaid separately models item and account. |
| Capability | `ProviderCapabilityKind` (23 kinds) attached through `ProviderBindingConfig`; default safety per kind in `ProviderSafetyPolicy.DefaultFor` | **verified:** `ProviderRoutingEngine.SupportsCapability` infers account capabilities from the connection type alone, so any brokerage connection is taken to support order execution, balances, positions and the reconciliation feed. |
| Entitlement | Per-account broker observations on `BrokerageAccountSnapshotDto` (blocked flags, shorting, options level, restrictions); enforced by `AccountEntitlementRule` | **verified:** only margin regime and restrictions reach a screen, and only from statement evidence. Interactive Brokers and Robinhood gateways produce no account snapshot. |
| Operator view | `ProviderConnectionRowDto` | **verified:** a coarse four-value capability, with no per-kind capability, production-ready or certification field. |
| Declared but not implemented | `ProviderSdk` contracts for news, scanner, P&L stream, market rules, instrument discovery and trading calendar | **verified:** no implementation in `src`. Integration manifest types `GraphQl`, `Webhook` and `StreamingTemplate`, and pagination kinds other than cursor, exist only as enum members. |

### Cash moving between a fund's own accounts

**Verified.** No code paired an outflow on one fund account with an inflow on another. Every reconciliation matcher compares sources within one account (`ReconciliationMatchingEngine`, `BrokerCustodianMatchingPipeline`, `AccountCashReconciliationService`), and the intercompany matchers work on ledger balances between legal entities. Contract types for transfer matching exist in `AccountManagementDtos.cs` (`CashTransferDto`, `TransferMatchDto`) with no producer or consumer.

The inputs were already retained, in two places:

| Source | Record | What it knows |
|---|---|---|
| Bank lines kept with the fund account (Plaid sync, bank feed, upload) | `BankStatementLineDto` | Booking date, value date, signed amount, currency, reference. No transfer type. |
| Statement connector evidence | `StatementCanonicalEvidenceArtifact` | Broker events typed as `CashDeposit`, `CashWithdrawal`, `CashTransfer`, `AcatsCash`, `CashJournal`; bank cash rows untyped. |

Consequence: a wire sent on the last day of a period and credited on the first day of the next is in neither closing balance, and nothing reported it.

### Servicer statement rows and loans

**Verified.** `DirectLendingServicerStatementService.PreviewAsync` indexed loans by borrower name, facility name and symbol with `TryAdd`, keeping the first loan per key. `ResolveLoanId` returned the first reference that matched and never compared the others. A borrower with two facilities sent every borrower-only row to whichever loan was listed first. A row whose symbol named one loan and whose facility named another resolved to the symbol's loan. An explicit loan id that matched nothing was ignored in favour of a weaker reference. A resolved remittance row becomes `ReadyToApply`, and applying it books principal, interest, fees or a prepayment penalty against that loan.

**Verified, not changed here:** imported batches and the row hashes that stop a second import are held in process memory (`_batches`, `_importedRowHashes`), so that protection does not survive a restart. `ServicerLoanNumber` is parsed and never used to identify a loan.

## Opportunities considered

| # | Opportunity | Beneficiary and owner | Evidence | Smallest useful step and main cost |
|---|---|---|---|---|
| 1 | Trace transfers between a fund's own accounts; state cash in transit per currency at a date | Treasury, accounting · reconciliation | verified | Read-only pairing over retained evidence. Cost: exact-amount matching misses fee-netted wires. **Implemented.** |
| 2 | Resolve a servicer row to a loan only when its references agree on one | Lender operations · direct lending | verified | Intersect the references; refuse otherwise. Cost: borrower-only files for multi-facility borrowers now need a facility or symbol column. **Implemented.** |
| 3 | Keep servicer import history and row hashes across restarts; apply each row once | Lender operations · direct lending | verified | A file-backed history beside the workstation data, with an attempt retained before each servicing command. **Implemented.** |
| 4 | Match on the servicer's own loan number | Lender operations · direct lending | verified | The first imported row to carry a number establishes it; later rows must agree with it. **Implemented** as a retained register, not a loan field. |
| 5 | Type live-sync broker cash with the same subtypes statements use | Treasury · brokerage sync | verified: sync history keeps the raw provider code | Lets the trace run without a statement import. Cost: one mapping per broker. **Implemented** for canonical subtype names and Alpaca codes. |
| 6 | Hand an ambiguous or one-sided transfer to the reconciliation break queue | Operations · reconciliation | hypothesis | An operator-initiated case with the two legs attached. **Implemented**; the category mapping below is a decision for the owner to confirm. |
| 7 | Cash in transit as a close-readiness advisory | Controller · close governance | hypothesis | Warn when a period end has unresolved transfers. Policy decision. |
| 8 | Desktop view of the transfer trace | Desktop operator · WPF | verified: the endpoint is shared | A read-only view over the same contract; needs a Windows test run. |
| 9 | Pair fee-netted transfers with an explicit fee leg | Treasury · reconciliation | hypothesis | Requires a rule for which side bears the fee and a tolerance owner. |
| 10 | Bank-to-bank transfers | Treasury · statement intake | verified: bank lines carry no transfer type | Retain the camt.053 bank transaction code, or let a mapping profile declare transfer codes. |
| 11 | Keep pending Plaid transactions as pending observations | Treasury · bank feeds | verified: pending rows are dropped at sync | A separate pending lane; must never count as settled. |
| 12 | Keep Plaid's authorized date | Accounting · bank feeds | verified: value date is set to the transaction date | Small contract addition. |
| 13 | Decide account capabilities from a declaration, not the connection type | Operator, security · provider routing | verified | Require an adapter registration or an explicit connection declaration per account capability. Compatibility-sensitive. |
| 14 | Show per-kind capability, production-ready and certification on the connection row | Operator · provider routing | verified | Project fields that already exist. Depends on #3962 landing. |
| 15 | Refuse manifest features the runtime does not execute | Data engineer · provider integrations | verified | Reject `GraphQl`, `Webhook`, `StreamingTemplate` and non-cursor pagination at setup save. Subtraction. |
| 16 | Confirm whether manifest credentials reach the REST dry run | Security · provider integrations | unverified: no credential injection found by search | Verify first; then inject by secret reference only. |
| 17 | Remove or implement the six unimplemented `ProviderSdk` contracts | Maintainer · ProviderSdk | verified | Removal needs the open-branch check in the repository's removal rule. |
| 18 | Retire or adopt the unused transfer contracts in `AccountManagementDtos.cs` | Maintainer · contracts | verified | Decide after item 6. |
| 19 | Broker balances: unknown is not zero | Portfolio manager · brokerage sync | verified for Interactive Brokers and Robinhood; Alpaca is in #3954 | Nullable amounts with completeness issues. |
| 20 | Margin balance in the treasury summary | Treasury · shared read model | verified: literal `0m` in both paths | After #3949 and item 19. |
| 21 | Bound the latest balance snapshot by an as-of date | Accountant · PortfolioRecords | carried | Two storage implementations. |
| 22 | Reconcile broker financing charges to ledger expense | Accountant · reconciliation | carried | Needs a fee taxonomy and chart mapping. |
| 23 | Scheduled manifest sync | Data engineer · provider integrations | verified: only an endpoint calls `RunDueAsync` | A hosted runner; operational cost. |
| 24 | ECB reference FX, New York Fed SOFR | Treasury, research | carried | A rate source is the prerequisite for any converted cash total. |

## Ranking

| Horizon | Item | Why here |
|---|---|---|
| Now | 1 | A new outcome no existing path produced, built on evidence already retained, read-only. |
| Now | 2 | A row applied to the wrong loan changes that loan's servicing balances. Small and independent. |
| Now (second batch) | 3, 4 | Same service as item 2; item 3 was the larger remaining integrity gap. |
| Now (second batch) | 5, 6 | Complete the transfer workflow: more accounts traceable, and a governed route for exceptions. |
| Next | 13, 14, 15 | Make declared capability match what runs. 14 waits for #3962. |
| Next | 19, then 20 | Carried; unblocked once #3949 and #3954 land. |
| Later | 9, 10, 11, 21, 22, 23 | Each needs a policy or a new retained field. |
| Experiment | 7, 8, 24 | Product hypotheses and parity. |
| Leave unchanged | Statement connectors, bank line storage, the reconciliation matching engine | The inputs were already correct and retained. The gap was a missing read across accounts, not the intake. |

## What was implemented

### Transfers between a fund's own accounts

`CashTransferTracer` (FinancialOperations) pairs movements. `StatementEvidenceCashMovementReader` reads them from retained statement evidence; the endpoint adds the bank lines kept with each fund account. `GET /api/workstation/reconciliation/cash-transfers` serves the result, and the browser Cash Ladder screen shows it as **Cash in transit between accounts**.

Rules the tests hold:

- Two movements pair only when they are in different accounts of the same fund, in the same currency, of exactly equal and opposite amount, booked within the window, and at least one was typed as a transfer by its institution.
- Two untyped bank lines never pair.
- **In transit** counts only transfers both institutions have reported. One-sided observations are listed beside it and never added in.
- When several pairings fit, nothing is paired. The exception is one transfer repeated between the same two accounts with as many debits as credits, which pairs in date order and says so. A spare debit of the same amount in the sending account makes the transfer ambiguous.
- A movement repeated across overlapping deliveries, or retained both as a bank line and inside an imported statement, is counted once. A newer delivery's restatement of a broker event replaces the older copy before anything is paired.
- A bank reference is free text, so two lines sharing one are still two movements when their date or amount differs.
- A movement with no stated currency is counted and left out.
- An account with no evidence, or none in the lookback, is named as unchecked. It is not treated as having no movements, and it does not hold a transfer open indefinitely.
- A delivery that names more than one external account is counted as unattributed and left out. A broker delivery is read only when the external account it names belongs to the fund account.
- Accounts and evidence of a fund the caller does not own are never read.

An independent agent review of the first draft found seven defects in these rules (a guessed pairing, reference-only de-duplication, filtering before de-duplication, all-or-nothing source suppression, a movement counted twice on one account, ignored event account ids, and UTC booking dates). Each is fixed and has a regression test. That review is not human review.

### Servicer statement rows

A row resolves only when every reference that matches a loan agrees on exactly one. New issue codes: `servicer-statement.loan-ambiguous`, `servicer-statement.loan-reference-conflict`, `servicer-statement.loan-id-unknown`. Each is an error, so the batch is rejected before anything is imported or applied.

A row that resolves on its other references while naming a security symbol no loan carries now gets a warning (`servicer-statement.security-symbol-unrecognised`); it is not refused, because the earlier behaviour accepted it and servicer files can carry their own identifiers. **Not verified:** whether the loan list includes matured loans. If it does, a borrower-only row for a borrower with one live and one matured loan is now refused as ambiguous.

### Second batch: servicer history, live-sync cash, and cases

**Servicer statements.** While making the history durable, reading the apply path showed a second defect: `ApplyAsync` applied any row named explicitly, including one already applied and a position row. Both are fixed together.

- Batches, apply attempts and servicer loan numbers are retained through `IServicerStatementBatchStore`; the host registers `FileServicerStatementBatchStore`.
- Imports and applies run one at a time, so "check the row is new, then import it" and "check the row is ready, then apply it" are each one step.
- An attempt is retained before the servicing command is sent and completed when the outcome is known. An attempt with no outcome blocks the row. A refused command is a definite outcome and leaves the row ready.
- An operator who has checked the loan records what it showed (`POST …/rows/{rowId}/apply-outcome`). That releases the row either way, records who said so, and sends nothing to loan servicing.
- A row's duplicate hash and status are derived by the service. A row sent as JSON cannot carry its own applied status, or avoid duplicate detection with a different hash. Two rows sharing a row id are refused.
- Removing a servicer loan number holds back rows already imported under it that are not yet applied.
- A history that cannot be read is an error on every call.
- The first imported row to carry a servicer loan number establishes it for the loan its other references identify. The number then takes part in identification like any other reference. Numbers are listed and removed at `/api/loans/servicer-statements/loan-numbers`.

**Live-sync cash.** `BrokerCashTransferTypes` recognises a synced row as a transfer only by canonical subtype name or a documented provider code, never by sign. The endpoint reads each account's retained sync history for its current link.

**Cases.** `POST /api/workstation/reconciliation/cash-transfers/cases` follows the repository's rule that a source workflow publishes its own cases: the request names transfers by key, the server traces again, and `CashTransferCaseFactory` builds each case from the server's evidence.

| Transfer status | Case category | Variance |
|---|---|---|
| In transit | Timing mismatch | Minus the amount: balances at the date are short |
| Received before sent | Timing mismatch | Plus the amount: balances at the date are long |
| Several possible matches | Partial match | The observed leg, signed |
| Waiting for the other statement | Missing external statement coverage | The observed leg, signed |
| Other side not in these accounts | Missing cash coverage | The observed leg, signed |

A side that was not observed is recorded as not observed, not as zero. A timing case is identified by its as-of date as well as the transfer; the others by the transfer alone. A transfer's key is what the movement is (account, date, amount, currency), so it does not change when the same movement is later read from another source. Each case records who raised it and the window used.

A second agent review of this batch found ten defects, six in the servicer path and four in case raising. Nine are fixed with regression tests. The tenth is a limit, stated below: cases are not bound to a ledger book or period. That review is not human review.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| Wire leaves the bank on 29 June, broker credits 1 July, position at 30 June | 250,000 in transit; balances plus in transit equal the fund's cash | `CashTransferTracerTests`, endpoint test |
| Broker credits before the bank debits | Received before sent, not in transit | `CashTransferTracerTests` |
| Two banks could have funded one deposit | Nothing paired; reported ambiguous | `CashTransferTracerTests` |
| Withdrawal whose bank statement has not arrived | Waiting for evidence, then other side not seen | `CashTransferTracerTests` |
| Equal amounts in EUR and USD; amount net of a wire fee | Not paired | `CashTransferTracerTests` |
| Same event in two statements; same line in a feed and a statement | One movement | `CashTransferTracerTests` |
| Another tenant's broker has the opposite movement | Never offered, never read | endpoint test |
| Borrower with two facilities, borrower-only remittance row | Refused; neither loan changes | `DirectLendingServicerStatementLoanResolutionTests` |
| Symbol and facility name different loans | Refused as conflicting | same |

## Extension cost, revisited

| Integration | What this change adds |
|---|---|
| Multi-capability brokerage | A broker whose statement connector emits typed cash events is traced with no further work. A broker with only live sync needs item 5. |
| Read-only bank | Any source that writes bank lines to the fund account, or imports a bank statement, is a counterpart source with no further work. |
| Market-data-only API | Unchanged. |
| Financing or custody statement | Unchanged; item 22 remains the financing step. |

## Limits

- Exact amounts only. A transfer credited net of a fee shows as two one-sided rows.
- Bank-to-bank transfers are not traced, because neither side is typed.
- Booking dates are compared in calendar days. Value dates are shown, not used. A broker event is dated by the calendar date in the timestamp the provider reported; a provider that reports in UTC can date a late-evening credit one day later than its own statement does.
- Equal counts of debits and credits between two accounts pair in date order. If one of those debits was an unrelated payment of the same amount, the pairing is wrong and is marked only as "paired in date order".
- Every request reads all retained statement evidence, as the financing-cost read does. There is no date-bounded index yet.
- The trace uses everything retained today. It is not a reconstruction of what was known at the as-of date.
- Nothing is converted, posted or adjusted, and no break is created.
- Live-sync broker cash is typed for canonical subtype names and Alpaca codes only. Interactive Brokers live sync returns no cash transactions; its transfers still need a Flex statement.
- There is no desktop view yet (item 8).
- A servicer row whose apply outcome was not recorded stays blocked until an operator records the outcome. The action is an API route; no screen offers it yet.
- A CSV servicer row is recognised as a duplicate by its text, so the same remittance re-exported with different spacing or column order is not recognised.
- Removing a servicer loan number is not audited with the operator who removed it.
- A servicer loan number whose loan no longer exists is ignored and cannot be re-established until it is removed.
- Servicer statement history is one file for the host, as the service was one in-memory store before. It is not partitioned by tenant.
- The transfer case categories reuse existing queue categories. Cases carry no ledger book or accounting period, because the trace knows external accounts only, so the queue's closed-period lock does not apply to them and they sit outside a close checkpoint.
- A raised case is not updated or withdrawn when the transfer's status later changes.
- Case publication is built in the endpoint, not in a source service as the three-way reconciliation does, and takes no per-subject lease; two simultaneous requests for one transfer are resolved by the queue's own create check.
- Alpaca's activity codes are applied to any provider's synced type text. `JNL` and `JNLC` also cover broker credits and corrections, which then show as one-sided transfers.
