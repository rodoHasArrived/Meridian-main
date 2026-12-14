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
| Are no matches and an outage equivalent? | Check each authorized catalog on demand. Keep successful results and withhold foreign accounts and provider exception text. | `FundAccountEndpointAuthorizationTests.Discovery.cs` |
| Did the second fetch repeat a fee? | Count its source ID once. Show signed capital, other and unclassified components separately. | `BrokeragePortfolioSyncServiceTests.CashFlow.cs` |
| Do offsetting currencies cancel? | Present each denomination separately. Withhold combined amounts and incompatible returns. | Same cash-flow tests and `portfolio-screen.brokerage-review.test.tsx` |
| What if the provider supplies executions only? | IB session activity and FIX drop copy cannot attest to cash. Require a cash-capable source. | `ExecutionOnlyActivity_EquityChangeCannotBeReportedAsInvestmentPerformance`, `FixDropCopyRegistrationTests` |
| Can I restore just the balances? | Withhold performance on scoped broker history when the matching sync evidence is lost. Restore the evidence or obtain a comparable window. | `Restore_FundBalancesWithoutBrokerageFiles_CannotTurnDepositsIntoReturns` |

## Further decisions in priority order

1. **Next, coverage by date.** Expose the earliest defensible coverage boundary and holes from
   broker cursors or statement periods. Refuse an unsupported return window. Reject a solution
   that infers coverage from the oldest observed transaction. This needs provider-specific paging
   and correction tests.
2. **Next, order preview.** Compare a reported options level against the actual rule and account
   for a proposed order. Require the existing execution checks again at submission. Reject any
   design that reuses a cached account screen as an approval.
3. **Next, duplicate household relationships.** Flag two fund accounts linked to the same
   verified external holding. Establish ownership and allocation rules before changing totals.
4. **Later, financing reconciliation.** Prove loan direction, fee currency, period and contractual
   basis before comparing a statement charge to internal accruals. Carry unresolved differences.
5. **Experiment, service substitution.** On retained samples, explain why two observations of
   one security differ in basis or units before considering automatic market-data fallback.
6. **Leave unchanged.** Keep market data, account catalogs, activity, statements and order
   submission independently implementable. A banking or custody reader need not implement trading.
