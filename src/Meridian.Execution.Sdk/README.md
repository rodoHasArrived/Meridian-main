---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-EXECUTION-SDK
path: src/Meridian.Execution.Sdk
status: active
owner_lane: Execution and Fund Accounts
last_reviewed: 2026-12-27
---

# src/Meridian.Execution.Sdk

A validated native paper request can carry an admission-time lot convention, resolved
multiplier, reference price and order ceiling. The simulator supplies these values.
They are excluded from the wire contract and are cleared before a fresh admission.
Historical fills replay the booked amounts and recorded money multiplier.

`AccountInfo.CashEvidenceComplete` separates valid provider cash evidence from a legacy numeric
fallback. It is optional and omitted when absent. Consumers deriving nullable financing balances
must not interpret missing or malformed cash as evidence of a zero loan.

`ExecutionReport.AccountingFillId` carries the canonical OMS fill identity to authoritative
in-process subscribers after the accounting handoff. The hub replaces any gateway-supplied value
with its accepted identity and retains that delivery object across retries. The field is excluded
from JSON, so durable broker-report hashes and replay identities do not become self-referential.
Strategy metrics retain this exact fill identity for posted-journal and data-quality joins.

`ExecutionReport.MarketDataEvidence` optionally carries the source and quality snapshots of the
observations used to produce a fill. Producers freeze these snapshots before the observation cache
advances; consumers retain them through accounting and recovery rather than looking up a later
assessment. The nullable member is omitted when absent, preserving historical report hashes.
Missing evidence remains unassessed and does not establish clean data or live execution provenance.

`OrderState.AccountingSecurityId` and `ExecutionReport.AccountingSecurityId` retain the accepted
admission's canonical identity. `OrderState.AccountingRunId` is minted only by new successful typed
strategy-run admission from its authorized root. The OMS copies this field to the report before
persistence and paper-book mutation; a gateway, legacy metadata or older `RunId`/`Origin` labels
cannot supply either assertion or upgrade historical ownership.
These nullable fields are omitted when absent, preserving historical payload hashes and fill IDs.
They describe retained lineage and do not grant execution or posting authority.

`CancelAllIncident` and `CancelAllOrderOutcome` define historical cancel-all evidence with stable
incident and order identities, authority and account attribution, gateway/environment scope,
filled and possible remaining quantities, explicit broker coverage and nullable valuation.
`CancelAllOrderDisposition` separates confirmed cancellations, fills during cancellation, other
terminal outcomes, still-working orders, unknown state and withdrawals before dispatch.
`EvidenceStatus=Complete` means the full observation record was captured, not that exposure is zero.
Account projections exclude foreign and unattributed orders and set `IsAccountProjection`; historical
`ObservedAt` and valuation-reference timestamps must remain visible in consumers.
`KillSwitchSweepResult.IncidentId`, `EvidenceRetained` and `EvidenceError` report retention separately
from the sweep's cancellation result. Storage failure never authorizes skipping cancellation.

`StrategyOrderAuthority.StrategyArtifactId` is optional Designer artifact lineage. It propagates
through the OMS authority and retained intent claim when present; null is omitted from JSON so old
intent fingerprints remain stable. The existing authority fingerprint rejects a reused intent key
whose artifact identity changed.

`IOrderManager.GetUnitReservingOrders` returns the exposure reservations, except that a pending amendment reserves its larger-quantity outcome rather than its larger-value one, for unit limits.

Order authority (`OrderCommandAuthority.cs`): `OrderSubmissionAuthority` records who or what
originated an order (`OrderCommandOrigin`), the `ExecutionAccountGrant` an endpoint verified, and
for strategy orders the run id. It is built only by validating factories and has no public or
JSON constructor; `OrderSubmissionAuthorityRecord` is its server-retained form, restored through
the same factories. `ForEscalationRelease` takes an optional `releaseGrant`: the approver's grant,
which must cover the parked order's account. When present, grant age is judged from it, so a late
approval can still release the order. `IOrderManager.SubmitAsync(OrderSubmitCommand)` submits under it.
`IOrderManager.CancelAllAsync(OrderCancelAllCommand)` runs the kill-switch sweep under `KillSwitch`
authority (the only origin the command accepts). The default implementation runs the unattributed
sweep. `OrderState.Origin` and
`OrderResult.AuthorityDecision` carry the origin and the authority outcome back to callers;
`OrderCommandOrigin` serializes by name.
`ExecutionOrderMetadataPolicy` treats `runId`, `run_id`, `sessionId`, `session_id` and
`orderOrigin` as server-owned, so clients cannot supply run or session identity. See
`docs/engineering/blueprints/governed-order-command-boundary-blueprint.md`.

`CanonicalTaxLotAdapter` now compares explicit retained direction with the execution lot's sign,
then compares absolute quantity, original date, identity and exact basis. Matching short lots may
bind; opposite directions cannot net. Symbols remain display evidence and binding grants no
posting authority or tax character.


Brokerage position snapshots preserve supplied accrued interest and distinguish provider-reported, cost-derived, and unavailable valuation bases. Cost basis is not evidence of a current bond quote.

`BrokeragePortfolioSnapshotDto.IsComplete` defaults to false until a provider establishes complete
account and holding evidence. `IBrokerageConnectionState` supplies a credential-free connection
epoch and verified account/environment scope, so cached execution evidence cannot survive a
connection switch. `IBrokerageAccountIdentity` is for a broker that gives one account more than one
identifier: the gateway reports one as the account's identity and recognizes the others, so a link
retained under an older identifier is neither refused nor treated as a second account. A catalog
entry declares such identifiers under `BrokerageExternalAccountMetadata.AccountIdAliases`. `IBrokerageOrderRecoveryGateway` reads a retained client identity without
submitting or treating a missing broker response as permission to retry.

Read adapters should set `BrokerageBalanceGaps` before converting missing monetary fields into
compatibility decimals. Consume `ReportedCash`, `ReportedEquity`, `ReportedBuyingPower` and
`ReportedCurrency` on both balance and account snapshots. A missing currency makes the amounts
unusable. Set `CashTransactionsSupported` to false on execution-only activity. Adapters that can
switch environments implement `IBrokerageSyncEnvironment` and supply matching account metadata.
These are observation and destination constraints only. See the [operator guide](../../docs/operators/brokerage-account-sync.md).

A provider that can verify a bounded activity read may set `BrokerageActivitySnapshotDto.Coverage`.
Supply UTC start-inclusive and end-exclusive instants, the actual retrieval time, a complete
page cursor, and explicit cash support. Include every monetary event in the cash list with its
matching provider ID. Omit the interval when a bound, account, timestamp or page is uncertain.
An event watermark describes resumption only. Neither a read receipt nor an empty list establishes
that a posting has settled.

## Shared close and lot convergence

`CanonicalTaxLotAdapter` validates legacy execution lot identity, quantity, acquisition date, and basis against a supplied retained canonical lot. Symbols remain display evidence. The adapter requires matching explicit direction and does not synthesize identity or FX facts.

## Purpose

Execution SDK provides abstractions shared by execution gateways, broker integrations, and execution-facing services.

## Layer responsibility

This layer should hold reusable execution contracts without binding them to one broker, UI, or application workflow.

## Key folders and files

- `Meridian.Execution.Sdk.csproj` - execution SDK project boundary.
- Gateway and execution extension contracts used by runtime implementations.

## Important workflows

`ExecutionWorkflows.cs` defines broker-neutral preview, session-policy, executable-side quote and
USD-equity coverage ports. `IOrderPreviewService` returns `OrderPreviewResult` with checks, nullable estimates, a fingerprint
and evaluation/expiry times; preview grants no routing authority. `IRiskPreviewValidator` is the
optional observation-only risk port: implementations must not reserve capacity or change execution
controls. Submission performs current admission and risk validation again.

`OrderRequest.SessionIntent`, `OrderState.SessionIntent` and `OrderState.JournalAttemptId` are nullable
additions; absent session policies preserve legacy requests. `OrderResult.RequiresOrderReconciliation` identifies an uncertain submission requiring
reconciliation before retry; `OrderSubmissionRefusal` marks known pre-dispatch exceptions without
replacing their type. `AccountInfo.PreviousCloseEquity` and `EquityEvidenceComplete` carry explicit
baseline and quality evidence; absent values remain unknown. See
[execution workflows](../../docs/engineering/execution-workflows.md).

New OMS submissions follow `OrderRequest` → `ValidatedOrder` → `GatewayResolvedOrder` before
pre-trade risk. `ValidatedOrder.TryCreate` freezes metadata and legs and returns structured
field errors for blank symbols, undefined parent or leg sides, missing legs within a package,
other undefined order enums, missing price limbs, or conflicting /
non-positive trailing specifications. Closed pricing variants retain required prices; auxiliary
paper price hints remain available. Quantity, leg, and instrument-specific price policies remain
with the existing gateway and risk checks; zero or negative prices are not universally rejected.
`GatewayResolvedOrder.TryResolve` asks the active gateway for sizing authority and represents
quantity, broker-native notional, or face value priced as percentage of par as distinct cases.
`ToRiskRequest` is the compatibility boundary for existing risk rules: it stamps resolved sizing
on a copy, never on the submitted gateway request. Neither typed object permits construction with
arbitrary caller-asserted sizing. Amendments and recovery retain their existing contracts.

`IOrderPreviewService` returns the normalized request, fingerprint, expiry, market reference and
checks without granting routing authority. `IRiskPreviewValidator` observes a resolved order without
reserving capacity or changing execution controls; submission still performs current admission and
risk validation. `IOrderSessionPolicy`, `IOrderMarketReferenceSource` and
`IOrderInstrumentCoverageSource` supply shared policy and evidence seams. `OrderRequest.SessionIntent`
and `OrderState.SessionIntent` carry `RegularOnly`, `QueueNextSession` or `ExtendedHours` intent.
See [execution workflows](../../docs/engineering/execution-workflows.md) for session eligibility,
preview freshness and supported instrument coverage.

`OrderResult.RequiresOrderReconciliation` identifies a failed submission that may have routed;
reconcile the retained order identity before retrying. `OrderSubmissionRefusal` marks exceptions known
to precede dispatch while preserving their type and cause. `OrderState.JournalAttemptId` identifies
the tracked submission incarnation, keeping reused client IDs separate in retained history.
`AccountInfo.PreviousCloseEquity` and `EquityEvidenceComplete` carry provider equity evidence for
loss monitoring; missing or invalid evidence must remain unknown. These nullable fields and session
intent are omitted from JSON when absent; the reconciliation flag is omitted when false.

Use this module when execution integration contracts need to be shared by multiple execution implementations.
`BrokerageOrderPlacementGate` is the shared pre-submit safety gate for HTTP endpoints and the OMS:
non-paper gateways must have a matching `BrokerageConfiguration`, while the paper gateway keeps
the default paper-first behavior. Gateways that implement `IExecutionGatewayModeProvider` expose
typed paper/simulation/live mode metadata so live-readiness checks do not infer safety posture from
gateway-id strings.
Gateways whose providers keep client and broker order IDs in separate lookup namespaces implement
`IExplicitOrderCancellationGateway`. Callers label the namespace with
`OrderCancellationIdentifier`; identifier shape is never used to guess whether a value is a broker
ID, because a UUID-shaped client ID can otherwise target an unrelated broker order.
`IExplicitOrderModificationGateway` applies the same namespace discipline to amendments.
`IOrderConnectionAuthority` says whether the operator's connection settings still allow new orders
through a broker gateway. It is optional; the OMS reads it at admission and again before dispatch, and
never for cancellation, cancel-all or recovery.
Each gateway's amendment path has one send boundary immediately before the call that can reach the
venue. Any failure or cancellation before it (identity resolution, local validation, an operation
conflict, a read-only lookup) raises `BrokerageRequestNotSentException` and discards local attempt
state; the OMS releases reservations and rejects the amendment as never dispatched. Anything after
the boundary stays dispatch-uncertain.
New submissions follow the same contract. The OMS rejects an order whose gateway raises
`BrokerageRequestNotSentException`: it releases reservations, restores approvals and requires no
recovery. If broker evidence for the order already exists, the evidence wins and the order stays
uncertain. A gateway must never raise it once a send may have begun, including for a refused
connection. The Alpaca gateway raises it for submissions; other gateways' local submission failures
remain uncertain.
`ExecutionReportType.CancelRejected` and `ModificationRejected` describe refused operations;
their `OrderStatus` describes the actual order and does not imply terminal rejection. Report
consumers retain cumulative fills and original client identity across broker replacements.
`ModificationPending` retains an uncertain replacement attempt for reconciliation. Durable pending
amendments preserve original and proposed terms, broker identities, and provider recovery evidence
until authoritative reconciliation selects an outcome. Gateways implementing
`IPreassignedReplacementReferenceGateway` honor `OrderModification.ReplacementClientOrderId`, and
`PendingOrderAmendment.PriorChainBrokerOrderIds` names the replacement chain's earlier members. Reported order terms are explicitly marked
as evidence; provisional prices and quantities cannot silently become confirmed terms. Snapshot
averages set `FillPriceIsCumulativeAverage`; the OMS derives the executed increment's price before
publishing accounting fills. Optional replacement and average fields preserve legacy payloads
when absent.
`IBrokerageOrderRecoveryGateway` adds authoritative lookup by retained client ID, including terminal
orders. A null result means unresolved state and cannot authorize resubmission.
`IBrokerageRetainedOrderRecoveryGateway` extends it with the retained order's identity for gateways
that match by a client-supplied reference, so a different instrument, side or type under the same
reference is refused before any route is installed for the match.
`IBrokerageConnectionState` exposes an opaque connection generation and verified account/environment
scope so synchronization and durable recovery revoke evidence when the active connection changes.
`ExecutionReport.BrokerAccountId` carries the external account actually reported by the broker.
The OMS retains it in `OrderState.BrokerAccountId` for exact account-qualified restart recovery;
it is distinct from internal `FundAccountId` and cannot be supplied through caller routing metadata.
Both fields are omitted when null, so old recovery snapshots remain readable without inventing ownership.
`ExecutionReport.ExecutionId` is the broker's identifier for the single execution a report describes
(IB `execId`); when present it is the fill's canonical identity. It is omitted when null.
`ExecutionReport.BookedMoneyMultiplier` records the money scale a paper book applied to a fill (the
contract multiplier for listed premium contracts); it is omitted when null, and an unstamped durable
record replays at the 1× it was booked at. `ExecutionReport.BookedVariationMargin` records that a
paper book booked a futures fill under daily variation margin (no notional moved); it is omitted when
null, and an unstamped durable record replays on the notional model. `PositionState.ContractMultiplier` (default 1) scales its
`UnrealizedPnl` and `MarketValue`, while `AverageCostBasis` and `MarketPrice` stay per-unit quotes.
Brokerage activity fill snapshots can carry explicit provider-reported realized P&L when a broker
or custodian supplies it; callers should leave the field null rather than infer it from fill
notional. Activity snapshots can also carry provider corporate-action/factor events such as
splits, dividends, amortization, paydowns, and factor updates when the upstream feed supplies
account-scoped evidence.
`OrderRequest.FundAccountId` carries account scope for W7 live-order validation so shared
readiness gates can verify broker sync and open-order reconciliation against the same governed
account that the operator selected. `ExecutionOrderMetadataPolicy` treats broker-account routing,
manual override identifiers, asset class routing, and live-readiness evidence references as
server-owned metadata. Endpoint callers may name a run for validation, but retained live-readiness
evidence must be supplied by server-side execution gates and is stripped before broker submission if
a caller attempts to provide it.
`INotionalOrderSizingGateway` is the opt-in marker for gateways that route the broker-native
notional metadata dollar amount in place of `OrderRequest.Quantity` — Alpaca alone today. Every
rail that measures an order's economic size reads that metadata through `BrokerNotionalMetadata`,
so a gateway that routes quantity must not implement it: the OMS refuses such orders rather than
measuring one size while the broker routes another. `BrokerNotionalMetadata` consults only the
first non-blank alias, matching the gateway's own precedence, so a value the gateway cannot use
means the order is quantity-sized rather than falling through to a later alias.
Because another broker can use the same asset-class label with different unit semantics,
`IFaceValueOrderSizingGateway` makes the active gateway resolve the actual route. The OMS then
carries that server-owned fact through `GatewayResolvedOrder`, the legacy risk adapter's
`OrderSizingMetadata`, and `OrderState`; risk and working
reserves value those orders as `abs(quantity) * price / 100`, and broker-notional metadata does not
override routed face value.
`IPosition.ExactQuantity` carries the unrounded signed size beside the whole-share `Quantity`;
fund-ownership attribution is decimal, so deriving an unattributed remainder from the rounded value
invents a contribution the book never held.

`TaxLot` quantity is `decimal`; its `UnitKind` and positive `Multiplier` are required init
properties. Callers must supply the security definition's denomination and scale explicitly,
including `Shares` and `1` for equities. JSON missing either field is rejected. The same
contract applies to backtesting and ledger lots.
Generic execution and backtesting lot prices are raw quotes: debt is priced as percent of par,
and contract quotes are scaled by the declared multiplier. Cost, value, and P&L methods apply
those conventions; retained exact monetary basis is never scaled again.

Three small rules have one owner here, and code outside the SDK calls them instead of spelling them
again. `OrderStatusFacts.IsTerminal` (filled, cancelled, rejected, expired, interrupted) and
`OrderStatusFacts.IsWorking` (pending new, accepted, partially filled, pending cancel) classify an
order status. `AwaitingApproval` is neither, because a parked intent has not reached a gateway.
`Interrupted` applies only to local simulated orders whose remaining quantity stopped working
when the simulator restarted. It preserves earlier fills and makes no claim about a broker.
`OrderResult.PaperOrderInterrupted` identifies this case on a retained receipt even when the
transport encodes statuses as numbers. Success still describes the original admission.
`ContractSizing.MultiplierOrOne` values a row whose stamped multiplier is zero or negative as an
outright (multiplier 1). It is only that floor: `OptionContractSizing.ResolveMultiplier` still
assumes 100 for an option contract with no usable multiplier, and the paper book still refuses a
non-positive multiplier when it books a fill. `OrderQuantities.Unfilled` is the ordered quantity
not yet filled, never below zero, and a plain `0` for a fully filled order. The kill switch's
reducing-order sum (which counts an over-fill's excess), the execution journal and the Interactive
Brokers adapter (which keep the difference's own decimal scale) do not use it.

`OrderState.ParentOrderId` links a broker-side exit leg to its parent order, so risk rules can count
one-cancels-other legs once. It is omitted when null; records written before it existed read as
unlinked orders.

## Diagrams

See `DIA-PAPER-SESSION-REPLAY` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-EXECUTION-SDK -->
| Roadmap item | Title |
| --- | --- |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-EXECUTION-SDK -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Execution.Sdk/Meridian.Execution.Sdk.csproj /p:EnableWindowsTargeting=true
dotnet test tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj --filter "FullyQualifiedName~Meridian.Tests.Execution.ExecutionWorkflowTests" --logger "console;verbosity=normal"
```

## Broker order terms

`BrokerOrderTerms.Assess` compares an order with a gateway's `BrokerageCapabilities` declaration.
Order admission refuses on order type, time in force, extended-hours session and fractional share
quantity (`BROKER_*_NOT_ACCEPTED` codes) before anything is dispatched. A gateway's declaration
must therefore match what its adapter can send: declaring less refuses valid orders, declaring more
leaves the refusal to the adapter after dispatch is flagged. Short sales, asset classes and markets
are declared but not enforced.

## Account reads and live readiness

For a read-only account adapter, run the shared
[account sync checks](../../tests/Meridian.Tests/Infrastructure/Providers/Conformance/BrokerageAccountSyncConformance.cs)
against representative complete, incomplete, paged and mismatched reports. Unknown restrictions
must remain unknown through serialization.

A live gateway also implements `IBrokerageReadinessSource`. Declare the evidence and exact asset
codes it can supply in `BrokerageReadinessContract`. Use case-sensitive account IDs by default.
For each new account snapshot, set the source attribute
`BrokerageReadinessContract.AccountBlockReportedAttribute` to `"true"` only when the
broker supplied that flag. Both the account block and trading block must be known.
An unresolved restriction stops trading. The contract may name its exact transfer-only label
when a separate transfer block also confirms it. Every other restriction requires review.
The host still verifies the active session, linked account, data freshness, portfolio coverage,
open orders and trading restrictions. Adding a gateway or declaring evidence grants no permission.
Only Alpaca opts in among the shipped adapters.

`OptionsEntitlement` supplies the same minimum level to preflight and risk. A typed option
identity or a protective hint can increase the required level. A hint cannot waive equity
controls. The read-only account comparison cannot authorize or dispatch an order.

## Change rules

Keep SDK contracts stable and broker-neutral. Validated/resolved order factories construct shared
contracts and query broker-neutral capabilities; routing, policy orchestration, and lifecycle
implementation belong in execution or infrastructure projects.

## Related docs

- `docs/architecture/module-map.md`
- `docs/source/generated/source-module-index.md`
