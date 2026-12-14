# Which broker observations can support a performance figure?

**Reviewed** 2026-12-14 · **Baseline** `origin/main` at `ae832f2b5d33f6c5bb0e33c1058e87ee0bf6a65e` · **Level 2** · Synthetic scenarios

This follows the [transfer evidence review](financial-connectivity-review-2026-12-13-transfer-evidence.md).
Items 6, 4, 5 and 7 form a single read workflow. Item 8 contributes the reported restrictions
only. A live order preview needs fresh execution evidence and remains a separate decision.
See [Brokerage and Bank Account Sync](../../../operators/brokerage-account-sync.md) for the procedure.

## What changed the priorities

At the baseline, a missing IB cash tag and an actual zero could both reach consumers as zero.
A Robinhood bridge could omit one amount while forwarding a complete flag. Checking only
snapshot completeness loses useful observations and still leaves defaults in downstream readers.
The SDK now exposes the fields that were missing. Retaining the wire numbers limits migration
cost but requires SDK consumers to use the reported fields. Old unflagged zeros remain ambiguous.

The [institution review](financial-connectivity-review-2026-12-13-institution-relationships.md)
covers connections to the same institution. Even a policy-approved backup cannot establish
that prior portfolio history belongs to a replacement link. The active link, runtime credential
selection and adapter environment must agree for a new read. Retained evidence remains readable
for its link without a fresh login. Broker-side restrictions never grant trading authority.

The inbox already enforces activity identity. A second transaction store would create another
correction problem. The projection uses retained rows in the inbox's link scope. The current
fetch describes coverage. A complete fetch still cannot prove coverage before the first import.
No FX rate, consolidation of linked assets or ledger adjustment is inferred.

## Scenario checks

| Question | Evidence and decision | Synthetic regression location |
| --- | --- | --- |
| Did the broker report zero? | Distinguish omitted, malformed, zero and currency-conflicting amounts before comparison or capture. Re-read the source to repair gaps. | `IBBrokerageGatewayTests`, `AlpacaBrokerageGatewayTests`, `RobinhoodReadOnlyBrokerageSyncAdapterTests` |
| Did the same security appear on another account? | Keep exact broker account ID in the IB position key. | `IBBrokerageGatewayTests.ReadSideSync_MapsAccountPortfolioAndSessionExecutionEvidence` |
| Can I reuse a paper projection after switching to live? | Require a fresh matching link and sync. Preserve the previous raw snapshot. | `BrokeragePortfolioSyncServiceTests.Scope.cs` |
| What if the binding changes during a read? | Refuse changed runtime evidence before advancing the activity checkpoint. Retry under the verified selection. | `EnvironmentChangedDuringActivity_DoesNotPoisonTheDurableInboxOnRetry` |
| Are no matches and an outage equivalent? | Check each authorized catalog on demand. Keep successful results and withhold foreign accounts and provider exception text. | `FundAccountEndpointAuthorizationTests` |
| Did the second fetch repeat a fee? | Count its source ID once. Show signed capital, other and unclassified components separately. | `BrokeragePortfolioSyncServiceTests.CashFlow.cs` |
| Do offsetting currencies cancel? | Present each denomination separately. Withhold combined amounts and incompatible returns. | Same cash-flow tests and `portfolio-screen.brokerage-review.test.tsx` |
| What if the provider supplies executions only? | IB session activity and FIX drop copy cannot attest to cash. Require a cash-capable source. | `ExecutionOnlyActivity_EquityChangeCannotBeReportedAsInvestmentPerformance`, `FixDropCopyRegistrationTests` |
| Can I restore just the balances? | Withhold performance on scoped broker history when the matching sync evidence is lost. Restore the evidence or obtain a comparable window. | `Restore_FundBalancesWithoutBrokerageFiles_CannotTurnDepositsIntoReturns` |

## Historical activity and household follow-up

The follow-up incorporates `origin/main` at `5ea4b348213b1bbf65af96c507e2e3f4de82ab50`,
including exact household values. It addresses priorities 1 and 3 below in the same draft.
A return needs evidence for both the selected time interval and the account whose wealth
changed. Two equally dated balances can still represent one account twice.

| Decision | Evidence and acceptance |
| --- | --- |
| Keep bounded receipts in the existing inbox | `BrokerActivityImportServiceTests` checks an empty read, a missing middle period, overlaps, cancellation, contradictory source rows, restart and altered checksums. No new ledger or database. |
| Treat a provider read as provisional | `AlpacaBrokerageGatewayTests` checks complete pages and late dates. Creation-time filtering cannot prove final posting coverage. See the operator guide for the provider references. |
| Show gaps without measuring an unsupported period | `BrokeragePortfolioSyncServiceTests.CashFlow.cs` checks a missing day, a one-tick gap, an empty repair read and ambiguous valuations. A USD 5,000 change less USD 100.25 observed cash leaves USD 4,899.75. |
| Keep both rows when ownership is unresolved | The household partial groups only visible, active identities including provider-confirmed aliases. `BrokeragePortfolioSyncServiceTests.Scope.cs` checks duplicate links, relinking, hidden accounts and mixed environments. No balance is selected as the winner. |
| Prevent a failed filter from broadening a read | The authorized fund-account routes reject malformed dates. Dashboard tests check the echoed account, sync and period before displaying a result. |

The date filter answers which dates can be measured and which read should be repeated.
A duplicate warning directs an operator to mapping review. Both decisions can be made
without placing an order, changing a link, creating a journal entry or treating an account
permission as approval. The remaining product question is how to verify final posting periods
across aggregate and direct sources without multiplying the authoritative records.

## Further decisions in priority order

1. **Implemented, coverage by date.** Verified read intervals and missing ranges support
   provisional performance. **Next**, compare the same scoped cash history with independently
   reviewed statement periods. Start by showing unmatched IDs and timing differences without
   automatic adjustments. Reject comparisons that lack an account, currency or posting basis.
2. **Next, order preview.** Compare a reported options level against the actual rule and account
   for a proposed order. Require the existing execution checks again at submission. Reject any
   design that reuses a cached account screen as an approval.
3. **Implemented, duplicate household warnings.** Withhold affected currency totals while
   preserving individual balances. Defer allocation and cross-provider identity resolution
   until ownership evidence and review rules are available.
4. **Later, financing reconciliation.** Prove loan direction, fee currency, period and contractual
   basis before comparing a statement charge to internal accruals. Carry unresolved differences.
5. **Experiment, service substitution.** On retained samples, explain why two observations of
   one security differ in basis or units before considering automatic market-data fallback.
6. **Leave unchanged.** Keep market data, account catalogs, activity, statements and order
   submission independently implementable. A banking or custody reader need not implement trading.
