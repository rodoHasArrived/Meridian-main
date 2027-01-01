---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-EXECUTION
path: src/Meridian.Execution
status: active
owner_lane: Execution and Fund Accounts
last_reviewed: 2026-12-27
---

# src/Meridian.Execution

The order manager validates account identity and supplies local amendment limits to
`Meridian.FSharp.Trading.BrokerOrderRules`. It applies the returned transition and retains
control of recovery, durable writes and publication. The fill processor books only the
increase in accepted cumulative quantity, even when an acknowledgement or modification
carries the fill. Cumulative averages are converted to incremental prices against the
latest accepted state. Overlapping acknowledgements and replays reserve exposure until
the portfolio handoff, with the original report identifying retries.

Paper matching uses the same F# stop activation rule as backtesting, with its own
observed price and liquidity conventions.
The C# adapter captures one snapshot. F# `PriceFreshness` checks the quote and trade
against the same instant. The adapter retains only admitted evidence. Use the
`Capture` overload with `out TickWindow` to distinguish missing, expired and future
ticks. `PaperMarketObservation.ExplainTouch` and `ExplainTrigger` expose the source
and reason behind the matcher's price. `DescribeQuote` reports one-sided, locked
and crossed books. A stalled paper feed cannot regain an expired touch through a
risk cache with a longer window.

`TransactionCosts.Paper` rounds final charges to cents, with ties away from zero.
A zero commission rate stays free. Spread cost is implicit in the observed price
and remains separate from the cash debit.

Paper accounting uses `Meridian.FSharp.Ledger.TradeAccounting` for closing and residual
quantities, including variation-margin fills. Paper reversals charge the entire fee on
the closing leg. Settlement, owner attribution, financing and posting remain in C#.

Paper matching retains the source/quality snapshot alongside the coherent quote, trade and bar
observation. A filled report freezes those inputs before the cache can advance; freshness filtering
excludes discarded inputs. Range assessments retain their observation window, calculation time and
threshold, and an assessment outside that window remains unassessed. Missing or malformed optional
quality facts do not prevent an executed fill reaching its durable handoff.
Live historical observations retain their backfill revision reference but do not resolve a receipt
that may still await publication. Their repair status remains unassessed; backtest replay resolves
repair evidence only after validating the retained batch receipt and exact source row.
Canonical authorized fill accounting retains source evidence, strategy identity and run identity on
trade and cost journals and in its existing prepared intent. Exact recovery returns those retained
snapshots; it never looks up newer quality data or rewrites posted journals. This does not expand the
synthetic long USD cash-equity canonical posting whitelist.

Captured fill accounting evidence optionally retains the native quantity unit and lot multiplier.
Current trade journals expose those exact opening/closing position and monetary-basis effects for
reconciliation. Fee, financing and collateral journals carry no invented position movement; older
evidence without a declared unit remains unavailable for quantity proof. The existing canonical
cash-equity grant and atomic-lot restrictions remain authoritative.

`IPositionAccountingEvidenceSource` captures native positions and account money under the same
paper-book lock. Its account partitions are declared by the book, and quantities, native units,
multipliers, exact remaining lot basis and NAV come from the retained book rather than average
quotes. Variation-margin positions report their actual zero carrying basis separately from
unsettled value. Currency comes from an explicit ledger policy or authorized book/session binding.
Observed position ownership alone cannot assign pooled cash to a fund.
Defensive session projections preserve the durable session's declared account and journal currency;
legacy sessions without that declaration retain unavailable currency and account evidence.

The admission gate retains a resolved canonical security ID in OMS state. A new successful typed
strategy-run admission also retains `AccountingRunId` from its authorized root authority. Legacy
`RunId`/`Origin` labels and untyped metadata cannot mint this ownership proof. The fill processor
stamps only those retained accounting identities before durable retention and portfolio application,
replacing gateway assertions. Missing or mixed acquisition/relief identity stays unavailable until a genuine
flat boundary or independent residual opening. Native replay retains those original observations.
Canonical startup traces retained quantity mutations through the complete current holding cycle;
partial relief and closed lots cannot erase mixed run ownership. Incomplete history remains unknown.
Only newly prepared canonical trade journals gain native position-effect tags. New attributed
journals also retain `execution.accountingRunId.v1`, which must match the `strategy.runId` label
for trusted ownership; historical labels alone remain unavailable. Retained prepared intents and
receipts replay unchanged.

Fill processing takes the accepted order snapshot from the OMS state transition. The order's
paper-session binding travels with that snapshot into fill persistence and order history, including
when an ID is reused by a replacement order or a child leg is registered from the snapshot.
A broker child leg inherits the parent's percent-of-par pricing when its symbol matches the
parent or the broker omits the leg symbol.
Native session reservation binds to the current pending state of the registered incarnation.
A cancellation refusal can update that state before dispatch without stranding its reservation.
The account, security and sizing travel with the existing fill checkpoint through retries.
Locally refused and withdrawn requests remain
visible in order history without supplying admitted fill economics. Gateway-provided
sizing and security evidence retain their existing precedence, and retry and journal
formats are unchanged.

Market-data input evidence is captured with the pricing observation and follows the retained
execution report, accepted-fill WAL and journal metadata. Source snapshots retain provider/event,
backfill receipt and quality assessment identity without treating an unassessed input as clean.
Closing fills conservatively retain acquisition and exit observations; a residual opened across
zero starts its own acquisition history. Missing acquisition evidence stays explicitly unknown.
Native session journal batches retain the fill's source evidence as well as its content hash;
absent historical evidence does not add tags or change retained journal receipts.

## Retained cancel-all incidents

Every OMS cancel-all sweep assigns an incident ID and retains structured evidence in the existing
execution audit WAL: an initial header, bounded per-order updates, and one complete final snapshot.
The header carries authority, actor/correlation, execution mode, gateway and verified broker scope;
each known local order retains its fund-account attribution. The complete snapshot keeps all orders,
including those beyond the ten names in `KillSwitchSweepResult.Describe()`. Recording follows the
existing cancellation and fill paths; it does not apply executions or create accounting postings.

`ExecutionAuditTrailService.GetCancelAllIncidentAsync(incidentId, fundAccountId)` and
`GetCancelAllIncidentsAsync(fundAccountId, take)` reopen the WAL rather than the bounded audit display
cache. Account projections omit other accounts and unattributed broker-only rows, and explicitly mark
the projection. Full broker-only observations remain in the internal audit history. Public generic
audit feeds must omit `ExecutionAuditEntry.CancelAllEvidence`; only an authorized account-scoped
incident endpoint may expose its projection. Reopening never contacts or acts on the broker.
Sweep lifecycle audit records carry a non-authorizing `cancelAllIncidentId` metadata marker, including
parameterless sweeps, so generic HTTP projections can suppress raw cross-account details while
the internal audit retains them.

Outcomes distinguish confirmed cancellation, a fill during cancellation, another terminal outcome,
still-working orders, unknown state, and escalation withdrawal before dispatch. Filled and remaining
quantities are historical observations at `ObservedAt`, not current position exposure. A fresh
executable-side quote can value measured USD equity share quantities; unsupported instruments,
stale quotes, unknown state and unconfirmed replacements retain unavailable valuation. Terminal
predecessors with retained pending amendments remain sweep targets and never count as cancelled
while their successor is unresolved. Broker coverage remains explicit even if every local order
was cancelled.
The final local observations include cumulative fills applied while broker convergence was in
flight, without overwriting a contradictory broker survivor or resolving earlier uncertainty.
Missing broker share quantity, including native notional orders reported with quantity zero, stays
unknown rather than becoming zero residual exposure. Valuation never runs before cancellation;
post-cancel instrument and quote reads have a separate 250ms budget.

Incident durability requires the audit WAL's default `EveryWrite` mode. Missing storage, weaker
sync settings, or failed writes never veto cancellation: the result carries `IncidentId`,
`EvidenceRetained=false` and `EvidenceError`, and its display text names missing retention.
Each sweep audit write has a one-second budget. After a failed incident checkpoint, further
checkpoints stay in memory until one final full-snapshot retry, preventing repeated storage delays
from accumulating across the book.
A successful final snapshot can recover earlier missing checkpoints while retaining the write
failure explanation. Without a retained completion, readback reports incomplete observations.
Identical replayed updates are idempotent; contradictory updates or audit corruption refuse
complete readback. A retained order cannot change identity or move to another account, and a final
snapshot cannot drop an already observed order; previously unknown attribution may become known.
Synthetic regression coverage is in `CancelAllIncidentTests`,
`CancelAllIncidentReplayTests`, and the amendment recovery incident scenario; this is not evidence
of a live broker run.

Designer typed strategy intents carry an optional `StrategyArtifactId` into the strategy-run
submission authority and durable intent claim metadata. Legacy null identities are omitted from
JSON and preserve existing fingerprints; reusing an intent key with a different artifact is refused
by the existing authority fingerprint check.

`PaperSessionPersistenceService.GetSessionFillHistory` exposes cloned retained execution reports for order investigation without rebuilding portfolio/ledger views. `GetSessionFinancingCharges` returns the session's retained financing charges (`null` for a session that is not loaded, an empty list for none); a strategy run that owns its session reports them as its measured financing. Consumers initialize retained sessions before reading and keep canonical report identity, source event time, cumulative-versus-last quantity and price basis explicit; completed-order workspace summaries are not individual fills.

Paper fills are charged by `PaperTradingCostModel` (policy `paper-cost/1`) from the host's
`PaperTrading:Costs` options. A new session records that policy as `CostModelVersion` and the
resolved rates as `CostRates` (`PaperCostRates`: commission kind, rate, minimum and maximum, per-order
and basis-point fees, slippage) in `session.json`, and `PaperSessionSummaryDto.CostRates` returns
them. A session keeps the rates it was created with after the host's configuration changes, so its
costs stay explainable; sessions saved before rates were recorded load with `CostRates = null`
(unknown), never with today's configuration.

Failed execution probes use bounded, single-line diagnostic fields, including provider error text.
The original symbol remains authoritative for probing and order validation, and a failed probe
still refuses the order.

Broker submission, cancellation/amendment, retained-rejection and paper-close logs use SHA-256
correlation for submitted symbols, broker order IDs, rejection reasons and session identities. Corrupt JSONL reads log the operation and failure
type. The original requests, journal/audit reasons, session metadata and JSONL bytes remain retained
unchanged; operational logs do not carry those payloads or storage paths.

Paper mode has one paper book: the DI-resolved `IOrderGateway` is `OmsGovernedExecutionOrderGateway`, a read-only view over the OMS's own paper `IExecutionGateway`, and in live mode it is `BrokerageGatewayAdapter`, a read-only view over the configured brokerage gateway. `IOrderGateway` itself declares no submit or cancel member (name, mode, capabilities and pre-flight validation only), so an order can be placed or cancelled only through `IOrderManager`; `OrderGatewayReadOnlyContractTests` pins the contract and its implementations. The paper matcher is `Meridian.Execution.PaperTradingGateway` (`IExecutionGateway`); no second, `IOrderGateway`-shaped paper simulator exists. Order-state transitions are observed from the OMS, not from the view, through `OrderManagementSystem.SubscribeOrderStateChanges()`, which yields the OMS's own `OrderState` (and its `Meridian.Execution.Sdk.OrderStatus`) untranslated: the OMS order table publishes every order-state transition (acceptance, fills, amendment, cancellation, rejection) at write time, in write order. Each subscription keeps only the latest unread state per order incarnation (a token issued when an order id is registered or a terminal id is reused), so a slow subscriber never blocks the OMS, skips only intermediate states, and still receives every order's final state, including orders already evicted from retention. Terminal order-status checks share `Meridian.Execution.Sdk.OrderStatusFacts.IsTerminal`.

The workstation and library registrations compose the same paper gateway with the available
Security Master, market feed, cost, and bond analytics services. The read-only view takes its
capabilities and order validation from that gateway. Native paper matches market, limit,
stop-market, and stop-limit orders in full by default. The canonical synthetic configuration accepts
immediate market orders with explicit simulated prices.

For a native paper order, admission resolves the active Security Master identity, lot unit,
multiplier and currency before applying risk limits. Sizing, the admission gate and the
dispatch gate look up an OCC option symbol first. They try the ticker only when the OCC
claim is absent. This order of lookups applies only to the native paper simulator.
Other gateways keep their existing ticker check, including when the host shares a gate.
A gateway constructed with the native query service alone also uses canonical resolution.
A duplicate or inactive listing is refused even under the observing gate.
An unknown symbol without a supplied ID keeps the existing sizing fallback.
When the master is configured, it must confirm a supplied security ID against the current
symbol before the order can enter the paper book. A newly identified order needs fresh sizing.
Ambiguous or inactive claims, lookup failures, missing required terms and non-USD settlement
are refused. The paper book has no FX conversion. Multi-leg packages cannot be matched by
the single-instrument simulator.

A USD future at 5,000 with a multiplier of 50 reserves 250,000 per contract. A bond order
for 100,000 face at 98 reserves 98,000. The paper gateway checks the admitted convention
again when it builds a fill. A changed identity, class, unit or multiplier produces a
rejection. A price move that takes cumulative execution value above the configured order
limit also rejects the remaining order. Cancellation and amendment races are checked before
claiming a resting order. See `PaperMasterAdmissionTests` for examples.

Paper matching reads the live feed cache as it is by default, however old the last quote or print.
`PaperTrading:Gateway:RequireBondAccruedInterest=true` opts the hosted execution gateway into
required bond settlement economics. Before emitting an immediate or resting face-value fill,
shared analytics must return matching security, as-of, settlement date, clean/dirty prices and
nonnegative accrued interest (zero is valid). Missing, refused, inconsistent or failed calculations
produce a terminal rejection with no fill quantity, price or fees. Declared face-value orders
without a resolvable security are also rejected. The default retains legacy clean-only fallback,
and old persisted fills retain their original replay economics. This option does not enable
canonical bond paper accounting, short-side accrued-interest treatment or holiday calendars.
See the [synthetic LOT golden case](../../docs/testing/evidence/next-work-20261029/bond-lot-golden-case.md).

Setting `PaperTrading:Gateway:MaxObservationAgeSeconds` opts into a freshness window
(`PaperObservationFreshnessPolicy`): a quote or print outside it is dropped, and when a symbol has
tick data but none is current the whole observation is withheld, including any cached bar. A market
order is then rejected with a reason naming the setting, scaffold pricing does not stand in, and
resting limit and stop orders neither fill nor trigger until current data arrives. Bar-only symbols
are unaffected. The pre-trade guard (`AggregatePortfolioExposureProvider`) captures through the
same policy, so it predicts the matcher under either setting.

A paper limit or stop order keeps one gateway id (`PAPER-{seq}`) across its New report and its
later fill, and every terminal outcome claims the order exactly once, so a racing cancel or
background evaluation cannot add a second fill or a cancel beside a fill. `ModifyOrderAsync`
refuses a zero or negative quantity or price and leaves the order resting unchanged.

Reg T short sales post the collateral the broker holds (proceeds × the short initial rate) from `Cash` to `Short Sale Collateral Receivable`, and covering releases it back, so ledger cash equals the account's free cash while a short is open.

`OrderManagementSystem.GetUnitReservingOrders` reserves the larger-quantity outcome of each pending amendment (the original order still executes if the amendment fails); `GetExposureReservingOrders` keeps the larger-value outcome.

Paper fills retain security-definition lot units and multipliers in execution reports, so fund units
and contracts with multiplier one preserve their denomination after session replay. Legacy reports
without class or lot metadata retain the existing share assumption. Contradictory units on an open
position are refused before booking.
Cash, realised and unrealised P&L, market value and ledger postings are scaled by the position's
money multiplier while lot prices and cost basis stay quoted per contract. A new position takes the fill's exact contract multiplier,
including values below 1, and a fill whose multiplier differs from the open position's is refused.
`TradeExecutedEvent` carries the booked `ContractMultiplier`, so its `GrossValue` and the multiplied
realized P&L reach the ledger handoff in the same money terms; events serialized before the member
existed read as 1.
Each paper position carries the realised P&L booked against its own symbol, so the aggregated
`PaperTradingPortfolio.Positions` view sums to the account total instead of repeating it per symbol;
a symbol held in several accounts reports a quantity-weighted cost basis. Per-position realised P&L
starts at zero after canonical recovery and leaves with a removed flat entry; the account total stays
authoritative.
A fill that carries its own `SecurityId` follows a ticker rename: when no position exists under the
fill's ticker but one open holding has that `SecurityId` under an older ticker, the holding is re-keyed
to the new ticker, so the rename keeps one position, its lots and one SecurityId-keyed ledger account
(Security Master review Priority 2 step 4). Fills without a `SecurityId`, and canonical-accounting
sessions, which recover holdings by their retained ticker, keep the ticker key.
When the gateway supplies no lot multiplier, the OMS stamps its resolved multiplier onto the fill
report before booking, so session projection and restart replay apply the same multiplier as the live
book.
Reg T and portfolio margin models value positions at quantity × multiplier × price; the paper book
hands them each position's money multiplier, the same terms it uses for cash and margin borrowing.
Paper notional-based costs (basis-point commission, fees, slippage) and the spread cost use the same
multiplied principal; per-share and fixed per-order charges are unchanged.

[Session transaction cost analysis](../../docs/product/reviews/session-cost-ownership-2027-01-01.md)
derives incremental quantities from retained reports. A nondecreasing sequence needs evidence
that its sum exceeds the order quantity or a reliable executed total. A later order snapshot
can supply that total. A snapshot at the final fill time also qualifies when it matches a
distinct final advance that earlier increments cannot explain.

`SessionTcaReporter` computes each fill's principal once, using clean principal for
percentage-of-par quotes and multiplied principal otherwise. Session and symbol totals use
the same commission and side rules. Symbol VWAP stays in quoted units. The all-fill rate
uses total principal. Reported coverage counts zero fees and rebates, excludes missing fees
and has no rate without positive reported principal.

OMS amendments resolve explicit broker/client identifiers, retain replacement broker aliases under
the original client identity, and process cumulative fills through the shared fill funnel.
Refused cancellations and amendments fail the operation while preserving observed order state;
they cannot turn a working order into a terminal rejection. These controls support `W7-LIVE-001`.
For cancel-and-replace gateways the OMS assigns the replacement reference and persists it, with
the chain's earlier broker ids, before dispatch.
Unconfirmed replacements retain both original and proposed terms durably and reserve conservative
exposure until authoritative recovery selects the actual outcome. The reservation uses whichever
retained outcome measures larger, keeping its quantity and prices together rather than combining
independent maxima. A pending gateway answer is applied atomically with the check that the amendment
is still unresolved, so a confirmation that races it is reported as the actual outcome. Pending
recovery reports must prove the same identity and fill evidence as resolved ones. Cancelling an order with a retained
unconfirmed replacement also cancels the retained candidate, so a restart cannot leave a successor
working; the cancellation stays pending until the candidate is proven inactive without fills.
When a restored amendment carries only the replacement's client reference, cancellation first runs
the gateway's amendment recovery and applies its outcome, so the cancel reaches the adopted successor.
A rejection resolves an amendment to its original terms whichever broker id reports it, including a
rejected successor whose echoed terms match the proposal.
Trail-only amendments retain the requested trail and report the broker's actual outcome. A pending
recovery answer that arrives after the live stream resolved the amendment is discarded without
re-blocking the order. Late amendment acknowledgements
preserve terminal lifecycle state; unresolved amendment exposure and open-order capacity remain
reserved separately. Retained
orders and compacted tombstones keep replacement aliases so restart and late callbacks preserve
the original order identity.
Open-order limits recognize a working order's prior broker IDs in stale snapshots. Multiple chain
members reported as open still consume separate slots.

Tracked order status does not regress on out-of-order reports: a `PendingNew` or `Accepted`
report for an order that already holds fills resolves to `PartiallyFilled`, and `Accepted` is not
walked back to `PendingNew`. Enabled execution-alert webhooks must target a public address;
literal internal addresses are refused when settings are saved.

Broker-dispatched client IDs, run/account ownership and processed fill watermarks are retained by
`FileBrokerageOrderRecoveryStore` before dispatch. Broker acknowledgement accounts are retained as
`OrderState.BrokerAccountId`; later reports
cannot replace an established external account. Matching late acknowledgement evidence can fill
an unknown account after an order becomes terminal while preserving its lifecycle, economics and
timestamp; account enrichment books no additional fill. IB recovery requires that exact account, or an
explicit trusted-host pin for legacy rows whose broker account was never retained. Unknown legacy
ownership stays unresolved. An ambiguous acknowledgement keeps exposure
reserved and requires authoritative lookup; the ID cannot be reused after restart or a terminal
outcome. `BrokerageExecutionReconciliationService.RecoverOrdersAsync` applies working and uncertain
order snapshots through the serialized OMS fill path, including cumulative partial-fill pricing.
Open-order reconciliation is account-scoped and reports missing, conflicting, duplicate and pending
handoff evidence. Recovery never submits a replacement order. Exactly one execution host may write
each recovery directory; scope changes and unreadable state fail closed.
Report checkpoints preserve newer submission uncertainty: a fill that began processing before a
dispatch failure cannot clear the later recovery requirement in memory or in the retained store.
`AddBrokerageExecution` requires the recovery store for every broker-backed gateway, including
sandbox accounts; only in-process paper execution can omit it. At the configured retained-order
limit, fully processed fills and definitive rejections without a broker identity become compact
durable tombstones before their full state and sidecars are removed. These identities remain
reserved across restart and duplicate callbacks cannot be adopted as new external fills. Version 1
and 2 recovery files remain readable; new writes use version 3, which older builds refuse (see
[rolling back](../../docs/operators/operator-runbook.md#rolling-back-a-host-with-retained-broker-orders)). Active orders, ambiguous
outcomes, pending fill handoffs, and cancelled/expired orders retain their complete evidence for
recovery and may exceed the display-cache limit. The permanent minimal identity index is not expired.

The recovery state is the snapshot plus the journal it names (`{file}.journal-{generation}`). Each
change is one appended line, fsynced before the call returns, and the store periodically compacts:
it creates the next journal, atomically replaces the snapshot with one naming it, then deletes the
older journal. The first write after a start, and the first after any failed write, also compacts,
so a torn final line is ignored on load and never extended. A missing journal, an unreadable
terminated line, or entries in a journal later than the snapshot fail startup closed. Back up,
restore and reset the snapshot and its journals together. Hosts that predate version 3 refuse the
snapshot instead of starting without the journaled dispatches.

## Purpose

Hosted native paper orders bind to a durable simulation session before dispatch. The server checks
the session's account against the order's grant. A ticket can select an existing session with the
`paperSessionId` query parameter on `POST /api/execution/orders/submit`. When no session is selected,
the host reuses the active default session for that account. Account-bound simulation requires a
verified USD base currency. The session opens with simulated capital and has its own journal.

The session store retains one append-only journal batch for each opening, fill, settlement, or
assessed financing charge. Batch identity binds the session, account, source, and posting purpose.
The fill claim survives interruption, and the store acknowledges it only after the journal
receipt is durable. Restart verifies retained batch content and recovers an unacknowledged
source. Exact retries reuse the stored receipt and conflicting content is refused. Historical
snapshot sessions remain readable. The cutoff proof compares verified journal cash and an
independent portfolio replay, including its lot and carrying-value checks.

A broker balance with a missing cash field or an unresolved denomination leaves cash
reconciliation open. A reported zero remains comparable. Execution alerts also require
usable current equity and currency before measuring changes from the prior close.

The daily reconciliation worker retains exchange-close comparisons. Trading operators can review
the latest comparison for an authorized session in either workstation. A later change to that
cutoff's journal evidence raises a coverage blocker and preserves the original receipt.

Paper sessions that post to the configured accounting book use `PaperFinancingPostingService`, composed alongside
`Execution:TradeFillLedgerPosting`. An authenticated administrator can record a dated,
cash-paid margin charge through `POST /api/execution/sessions/{sessionId}/financing` with
`accrualDate`, `amount`, `sourceReference`, and `rationale`. The authenticated actor is retained
by the server. This records an assessed charge; it does not invent a daily financing rate.

The scope-partitioned source outbox syncs each accepted assessment through the existing WAL,
publishes an atomic source snapshot, and confirms the journal through the same governed target
as fills. A lifetime file lease permits one writer per scope directory. The store publishes its
initialized marker only after the first complete snapshot exists; loss of an initialized snapshot
blocks recovery instead of treating compacted financing history as an empty account. Retries retain the
same source identity (session, account, accrual date, source reference); different economics
under that identity fail closed. Accepted assessments survive interrupted posting and are
recovered before a session book is exposed. They debit margin-interest expense and credit cash
without increasing the loan principal. The authoritative journal remains in the configured
ledger store; the outbox retains source evidence and delivery state.
Before retaining a new source, admission reads the authoritative period and validates the exact
book, dates, open status and expected version, normalizes the complete posting command, and requires
the retained book's identity, Primary basis and policy/version to match the command. Dedicated
consolidation books are refused. The amount must fit the journal's numeric(38,10) storage exactly.
New assessments retain the normalized book base currency before acceptance and post native
transaction amounts on both legs with an exchange rate of one. Legacy accepted or posted
assessments keep their original null-currency journal format during recovery; currency is not
inferred from today's book. Financing sources do not retain entity dimensions, so the UI's
prior-period correction workflow remains unavailable when it requires retained entity scope.
A rejected assessment creates
no pending source and does not block the next valid assessment. Existing accepted-source retries keep
their immutable context and can confirm already-posted journals after the period closes.
This admission read does not lock the period across the local WAL and database append. A close that
races after acceptance remains subject to the authoritative posting guard; the source stays pending
and requires governed recovery instead of deletion or automatic period reassignment.
If confirmation fails, the current session refuses further fills, settlements and close until
the same source is successfully retried or startup recovers the pending assessment. Order history
and cancellation evidence remain recordable while recovery is pending.

The paper-financing and trade-fill posting stores make their snapshot's directory entry durable
with `AtomicFileWriter.SyncDirectoryOrThrowAsync` before they commit and truncate the WAL behind
it; if that sync fails the WAL records stay in place and replay on the next start.

New sessions created with this composition retain the exact book, period, aggregate and
policy binding, plus their local `default` account identity. A missing accounting owner makes
that session's portfolio unavailable instead of silently omitting financing. Legacy sessions remain
unbound and require an explicit migration before accepting these charges. Session reconstruction
merges financing and settlements into fill replay, preserving paid charges when subsequent fills
rebuild the projection. This endpoint serves single-account paper sessions; account-level charge
allocation to promoted strategy runs requires a retained run allocation and is not inferred.

Stock splits and reverse splits are session records too (`splits.jsonl`, one
`PaperSessionSplitRecord` per account, symbol and corporate action). `RecordSplitAsync` persists the
record before applying it and rebuilds the book by replay, so a split applies once, survives
restart, and lands at its ex-date among the fills (lot quantities scale by the ratio; total cost is
unchanged; no cash moves). A different ratio for the same action fails closed. A session with a
durable journal refuses a split once fills of that symbol on or after the ex-date are posted,
since posted effects cannot be rewritten. A late fill stamped before a split is adjusted by it until a fill
stamped after the split is recorded; from then on such a late fill is refused with
`NotSupportedException` before it is stored, and a new split that would miss an already recorded late
fill is refused the same way. A durable session likewise refuses a late futures fill that would change a
posted settlement. The refused execution stays in the unresolved-fill audit evidence and needs a manual
adjustment; the session keeps accepting other fills. Without a durable journal, a fill that a failed
attempt had already stored is not refused on retry: it is applied at its stored place, as a restart does. `PaperStockSplitService` (registered by Ui.Shared, opt-in through
`PaperTrading:StockSplits:Enabled`) applies due Security Master splits to open paper equity
positions; other action types are not applied. Focused coverage: `PaperStockSplitTests`.

The financing writer owns one immutable posting context. After an explicit period rollover,
the catalog preserves historical bindings and permits new sessions in the current context.
Historical sessions are read-only: fills, order updates, settlements, financing and close cannot
write through an obsolete context. Their original scope must use a distinct posting-scope label;
reusing a label for a different context still fails immutable store validation.
For the same authorized aggregate, book and policy, historical portfolio reads require the
original financing store's exact completed checkpoint and a checked WAL with no newer evidence.
The source assessments must also match the retained session's financing journals in both
directions, including their deterministic identities, legs and projection metadata. Other
opening and fill journal identities are not part of that comparison. The session projection
does not retain native-currency pins or all authoritative command facts, so this cash check
does not re-verify those facts or infer them from the current book. A missing cached financing
journal can be refreshed only by the original current owner after confirming its source against
the governed ledger, and only if every existing cached financing journal already matches.
The same current-owner confirmation can refresh a pre-metadata cache only when its complete
scalar and line facts match and its optional full metadata is absent. Nonnull conflicting
metadata is never replaced. Historical reads remain unavailable until that refresh completes.
Conflicting or unexpected cached charges remain evidence and are never overwritten by recovery.
These reads never post, initialize, or acknowledge historical deliveries. Missing, conflicting,
busy or pending evidence leaves `Portfolio` null with `AccountingUnavailableReason`; stored
session metadata, fills, orders and journal remain readable. Recovery requires the original
accounting owner. New bound sessions retain an empty checkpoint before metadata publication,
so subsequent historical reads can prove that no financing was accepted. No scope rebinding,
period migration or strategy-run allocation is inferred.

Broker reconciliation propagates caller cancellation from health and open-order queries so cancelled requests do not become unhealthy-broker or query-failure evidence.

Execution owns order routing, execution services, allocation, margin, derivatives, tax-lot, and broker gateway behavior.

## Layer responsibility

This layer implements execution behavior and broker-facing runtime services while preserving paper-first and evidence-backed gating rules.

Security Master dependencies come from `Meridian.Contracts.SecurityMaster`, with no Application
project reference. The gate needs only `ISecurityResolver`; paper gateways accept separate identity
and trading-parameter query services; paper portfolios consume the canonical live-position adjuster.
Existing aggregate query callers continue to supply both query capabilities through the optional
identity fallback. Host registrations can provide each narrow service independently.

## Key folders and files

- `Interfaces/` - order gateway and execution abstractions.
- `OrderManagement/` - internal OMS policies and owners of lifecycle, amendments, dispatch tracking, broker sweeps, approval reservations, recovery, fill progress, accounting handoff, report delivery, and audit evidence.
- `Services/` - execution services and orchestration.
- `Models/`, `Events/`, and `Serialization/` - execution payloads and event contracts.
- `Allocation/`, `Margin/`, and `TaxLotAccounting/` - execution support domains.
- `Adapters/` - `BaseBrokerageGateway`, `BrokerageGatewayAdapter` (bridges `IBrokerageGateway` to
  `IOrderGateway`) and `OmsGovernedExecutionOrderGateway`, plus paper-gateway support.
- `PaperMatching/` - the paper order-matching policy, observation freshness and the paper cost model
  (`PaperTradingCostModel`, `PaperCostRates`).
- `Live/` - `LiveMarketEventHub` and the `ILiveMarketEventFeed` contract.

## OMS ownership

`OrderManagementSystem` remains the public command and lifecycle facade. Its internal collaborators
own specific policies and state; named callbacks and live read-only views connect the owners without
passing the OMS instance as a general callback target.

| Owner | Responsibility |
| --- | --- |
| `OrderManagementSystem` and its partials | Public commands and lifecycle delegation, live order state and sidecars, broker-report and pre-trade reservation gates, risk reservation settlement, amendment/recovery orchestration, tracked cancellation, sweep concurrency, and final kill-switch outcomes. |
| `OrderManagementLifecycleCoordinator` | Startup and terminal shutdown, operation leases and admission, subscription admission, report/replay worker lifetime, working-reduction probe attachment, and ordered drain of operations, workers, and subscribers. The facade supplies report-pump and live-reduction callbacks. |
| `OrderAdmissionPolicy`, `OrderRiskSizingPolicy` | Prepare request snapshots and evaluate routing gates; calculate order/amendment sizing from explicit evidence. The facade still registers orders, takes and settles risk reservations, audits decisions, and dispatches. |
| `OrderAmendmentBook` | Pending attempts, restored-attempt provenance, broker outcome evidence, report preparation, and conservative exposure projections over a live read-only order view. The facade applies transitions, persists evidence, and removes resolved attempts after fill processing succeeds. |
| `OrderDispatchRegistry` | In-flight submission leases and bounded waits over the dispatches present when a sweep starts. Each lease settles only its own attempt after the facade publishes the gateway outcome. |
| `BrokerOrderSweep` | Broker open-order snapshots, matching tracked client and broker IDs, residual cancellation, and cancellation audit evidence. The facade retains tracked-order updates, sweep concurrency, and final reconciliation of outcomes. |
| `OrderApprovalReservations` | Client IDs reserved by governed approvals, restart rehydration, approval-token checks, rearming, and queue withdrawal before releasing a live reservation. Order state, session effects, audits, and pre-trade risk-capacity settlement remain with the facade. |
| `OrderBrokerIdentityIndex` | Active broker routing identities and permanent replacement aliases, with the existing ordinal comparison and report-normalization rules. |
| `BrokerageOrderRecoveryJournal` | Recovery-store access, dispatched identities, recovery requirements and versions, processed-order checkpoints, tombstones, and the recovery-state lock. |
| `OrderFillProcessor`, `OrderFillContext` | Per-report progress, fill exposure awaiting portfolio application, and ordered portfolio/accounting/session/report effects. The context reads current order ownership and sizing; the facade retains mutations. |
| `AccountingHandoffCoordinator` | Publisher scope checks, durable accounting acceptance, independent fallback retention, and retained-handoff replay. The lifecycle coordinator starts and drains replay. |
| `ExecutionReportHub`, `ExecutionFailureState` | Authoritative subscriber delivery and recovery, the best-effort observer channel, and the first terminal consumer failure shared with operation admission. The lifecycle coordinator controls registration closure and shutdown ordering. |
| `OrderAuditMetadata`, `OrderExecutionAudit` | Audit metadata construction and lifecycle/unresolved-fill evidence from explicit snapshots. Command decisions and their audit timing stay with their callers. |
| `OrderAuthorityResolver`, `OrderAuthorityMetadata` | Typed order authority at preflight and at dispatch, and binding the authority's identity into order metadata. The facade decides when each check runs and settles reservations on refusal. |
| `OrderManagementSystemFactory` | The single OMS composition from a service provider, for both hosts. |

`OrderExecutionAudit` sanitizes order IDs in diagnostic logs while retaining the original IDs in durable audit records.

`OrderManagementSystemFactory` is the only place that builds the OMS from a service provider. Both
hosts use it: `AddBrokerageExecution` with `OrderManagementSystemComposition.BrokerageExecution`
(risk validator, portfolio state, and options optional; no paper-session persistence) and the
workstation `UiServer` with `HostedWorkstation` (all three required; paper-session persistence
wired). New OMS dependencies are wired there once.

The shared broker-report gate still serializes live callbacks, explicit recovery, amendment
resolution, and retention. Amendment preparation keeps original/proposed snapshot identity and
broker outcome evidence distinct from the expected-entry comparison used for removal. Recovery
checkpoints read the pending flag, broker identity/aliases, and pending snapshot inside the
journal's recovery-state lock. The journal holds that lock through durable compaction
and the facade's synchronous expected-state removal; sidecar cleanup follows only a successful
removal. Recovery versions prevent a completed older report from clearing newer uncertainty.
Fill progress keeps its own gate and resumes only unfinished effects, in the existing order:
portfolio application, accounting acceptance, session persistence, authoritative delivery, then
observer publication. Accepted fills and their required handoffs drain before shutdown completes.

These boundaries preserve public APIs, durable recovery formats, order and fill identities,
comparison rules, and lock ordering. A fill that carries the broker's `ExecutionReport.ExecutionId` takes its canonical
`FillId` from that identity alone (`PaperSessionFillRecord.ComputeCanonicalFillId`); fills without one keep
the original content-derived identity, so every retained record still validates. Command/risk/amendment coordination still spans the facade
and its collaborators; the extraction does not move the whole order state machine into one new
service.

### Order authority

Design: `docs/engineering/blueprints/governed-order-command-boundary-blueprint.md` (`W13-OMS-001`).

`OrderManagementSystem.SubmitAsync(OrderSubmitCommand)` submits an order under a typed,
server-built `OrderSubmissionAuthority`. The authority can only be built through validating
factories in `Meridian.Execution.Sdk`. Before admission, `OrderAuthorityMetadata.Bind` strips any
identity the caller put in metadata (`actor`, `runId`, `correlationId`, `sessionId`, `orderOrigin`,
`riskSubmitter` and their aliases) and stamps the authority's identity instead.

| Origin | Built by | Live behavior |
| --- | --- | --- |
| `OperatorTicket` | Order ticket endpoint, after verifying the operator's access to the named account | Refused (`MANUAL_LIVE_INTENT_CONTRACT_NOT_REVIEWED`) until a reviewed manual-intent contract exists |
| `PositionAction` | Position close and upsize endpoints, same account check | Refused as a manual live order. Broker-reported position metadata never grants run authority |
| `StrategyRun` | `LiveStrategyRunSession`, using the run's retained fund account | Routes only for an active, live-promoted run whose artifact matches, and then only if readiness approves |
| `EscalationRelease` | Risk escalation release, from the authority retained with the parked entry (`RiskEscalationEntry.Authority`) plus the approver's grant resolved at release time | Judged by the parked authority. Grant age is taken from the approver's grant, so a late approval can still release |
| `KillSwitch` | Kill-switch sweep (`CancelAllAsync(OrderCancelAllCommand)`): the operator's cancel-all, the circuit-breaker endpoint, and the automated trip handler | Cancel-only; any submit is refused (`KILL_SWITCH_SUBMIT_NOT_ALLOWED`). The authority is recorded on every cancellation the sweep makes and on one `KillSwitchSweep` audit record, and never refuses a cancellation |
| `Unattributed` | Legacy `PlaceOrderAsync`, and operator orders that name no account | Paper routes unchanged. Live is refused before readiness (`ORDER_ORIGIN_UNATTRIBUTED_LIVE`) |

`OrderAuthorityResolver` runs at two checkpoints:

- **Preflight.** It runs where the live readiness gate used to run, so every other gate keeps its
  refusal order. It checks the account grant (`ACCOUNT_GRANT_MISSING`, `_MISMATCH`, `_STALE`
  against `OrderAuthorityOptions.MaxGrantAge`, 8 hours by default). Then, through
  `IStrategyRunAuthoritySource`, it checks the run binding for live strategy orders
  (`RUN_NOT_FOUND`, `RUN_NOT_ACTIVE`, `RUN_NOT_PROMOTED_TARGET`, `RUN_ARTIFACT_MISMATCH`), and
  finally readiness (`LIVE_ORDER_READINESS_REJECTED`). If the source cannot answer, the result is
  `AUTHORITY_SOURCE_UNAVAILABLE`. Security Master stays in `OrderAdmissionPolicy`, after operator
  controls.
- **Dispatch.** This runs after risk validation and before the dispatch lease, so authority lookups
  never lengthen the window a kill-switch sweep waits on. For typed authority it rechecks grant age,
  the run binding and readiness for live strategy orders (`READINESS_CHANGED_BEFORE_DISPATCH`), and
  Security Master (`SECURITY_MASTER_REJECTED_AT_DISPATCH`). A refusal releases risk reservations and
  consumed approvals, the same way an operator-control refusal does. Untyped orders have no dispatch
  recheck.
- **Broker connection.** For an `IBrokerageGateway`, `IOrderConnectionAuthority` can refuse a new order
  because the operator disabled or retired its connection. It is read after the placement gate and again
  as the last step before the gateway call. An amendment that is not a pure quantity reduction gets the
  same check; a reduction that repeats the order's current price still counts as one. Cancellation,
  cancel-all and recovery never do.
- **Security Master identity.** `SecurityMasterGate` resolves the order's ticker through the
  canonical `ISecurityResolver.ResolveCanonicalAsync` path, active securities only. Besides an
  unregistered ticker, it refuses one claimed by more than one active security (the reason lists the
  candidate IDs) and one registered only to inactive securities. When the resolver is composed with
  the merge redirect store, a ticker of a merged-away security resolves to its survivor.
  The hosted workstation always composes an `ISecurityMasterGate` and `OrderManagementSystemFactory`
  refuses to start without one. `BrokerageConfiguration.SecurityMasterGateMode` selects its effect.
  `ObserveOnly` (the default) runs the check for at most two seconds, logs what enforcement would have
  refused, and changes nothing about the order, including the accounts its fills post to. `Enforce`
  applies the refusals and carries the resolved SecurityId. The trading owner decides when to enforce.

The live authorization lease binds the active run, retained artifact, and account through the
broker send. Scoped Designer paper intents retain the exact strategy version, review, and
session with their own durable intent evidence.

Retention and reporting:

- A parked order keeps its typed authority in the escalation entry's own durable write. The OMS
  stages it with the queue (`RiskEscalationQueueService.StageAuthority`, keyed by client order id)
  while risk validation runs. `TryAttachAuthority` is only a fallback for validators that park
  without staging.
- The order ticket's `correlationId` is minted server-side. A client's value is kept as
  `clientCorrelationId` metadata and never names the order in authority, journal or audit records.
- Typed authority is retained on journal intents (`ExecutionJournalEntry.Authority`) and in
  `OrderSubmitted` audit metadata (`orderOrigin`, `accountGrant`, `accountGrantSource`,
  `releasedFromOrigin`). Untyped records are unchanged.
- On a typed release, `actor` is the approver and `riskSubmitter` is the original submitter, as on
  the untyped release path.
- `OrderState.Origin` records who originated each order created by submission, including refused and
  parked orders.
- `OrderResult.AuthorityDecision` reports refusals by order authority, with their checkpoint
  (`preflight` or `dispatch`) and reason code. It also reports admitted typed submissions.
- The workstation trading payload exposes origin on working orders, plus `ManualOrderEntry`. The
  browser ticket uses `ManualOrderEntry` to disable manual entry on a live path.

Open owner decisions are in the blueprint's Open Questions:

- the manual-intent contract;
- live position closes;
- whether a paused run keeps authority;
- whether every operator order must name an account;
- whether untyped *paper* orders should also be refused.

## Important workflows

### Partial fills and shared paper liquidity

Set `PaperTrading:Gateway:ShareDisplayedLiquidity=true` for native paper sessions when
quote sizes use the same units as orders. Leave `RequireDisplayedMarketSize` off.
The two modes conflict and the gateway rejects that configuration. Set
`MaxObservationAgeSeconds` to bound quote age. An unset window still admits old quotes.
The default matcher and the separate canonical synthetic host retain full fills.

The [shared matcher](PaperTradingGateway.SharedLiquidity.cs) needs a positive, two-sided,
uncrossed quote. Trades may trigger stops but cannot supply size. Missing quote evidence
rejects market orders even with scaffold pricing enabled. Other orders wait or cancel
according to time in force. The model consumes offers for buys and bids for sells across
all accounts using the same gateway, in admission order among eligible tickets. A new
submission checks older tickets before taking liquidity. A successful amendment changes
the total quantity, keeps earlier executions and moves the balance to the back of the queue.

For example, two buys for six and five shares compete for four shares at 101.
The first buys four and the second waits. A new offer of five at 102 completes the
first order and fills three shares of the second. Cancelling its remaining two shares
leaves nine purchased. Replaying either quote supplies no further shares.

- Day and good-till-cancelled orders retain their balances for subsequent evaluations.
  The gateway does not infer session-end expiry. A triggered stop stays triggered.
- Fill-or-kill needs the entire requested size. Immediate-or-cancel returns a single
  cancellation with execution economics if only part trades. Known lot sizes round
  available quantities down. Rejected proposals consume no liquidity.
- Gateway reports use cumulative `FilledQuantity`, per-execution `LastFillQuantity`
  and price, distinct execution IDs and one stable gateway order ID. The OMS books
  increments. Commission bounds and fixed charges apply once per order.
- A later quote timestamp refreshes both budgets. At equal timestamps only a higher
  provider sequence on the same stream, feed and venue can refresh them. Local counters
  alone cannot establish priority. Identical snapshots share the existing balances.
- This top-of-book assumption may overstate replenishment. It cannot establish hidden
  liquidity, venue queue position, auctions or the effect of other traders. Working
  orders and quote budgets live in memory for the gateway lifetime. Restarting clears
  them. Native durable sessions refuse new orders across a shared-mode change.

On startup the in-process paper gateway uses the execution journal to identify acknowledged
orders that still had a working quantity at the previous shutdown. Before admitting orders,
the OMS records one `PaperOrderInterrupted` event per retained attempt and updates matching
active, writable paper sessions. Original order IDs, creation times, origins and partial fills
stay visible. The new event records when the interruption was detected. Reopening the same
ticket or scoped intent returns its receipt with the interrupted status. Recovery never submits
the remainder, books another fill or marks a broker order cancelled.

This requires retained execution evidence. A dispatch alone cannot establish that an order
was resting. Brokerage accounts, including broker sandboxes, keep their reconciliation rules.
See the [restart tests](../../tests/Meridian.Execution.Tests/PaperOrderRestartTests.cs).

New shared sessions and gateway capabilities identify `paper-match/shared-bbo/1`.
Run the [synthetic tests](../../tests/Meridian.Execution.Tests/SharedPaperLiquidityTests.cs)
with `dotnet test tests/Meridian.Execution.Tests --filter FullyQualifiedName~SharedPaperLiquidityTests`.

### Comparing decisions with executable results

Set `PaperTrading:Gateway:RequireDisplayedMarketSize=true` only when the feed quotes size
in the same units as the ticket. Native paper market orders then require positive size
on both sides, a bid below the ask and sufficient ask size for buys or bid size for sells.
Validation and submission each inspect the current snapshot. Missing size blocks even
scaffold fills. Set `MaxObservationAgeSeconds` separately to bound staleness. This
default-off check applies to individual market tickets. Repeated tickets can reuse a
quote. Resting orders, stop triggers and the canonical synthetic host keep their prior
behavior. Record the setting with the experiment since existing promotion records do
not distinguish this guard.

For offline shared depth, use [ExecutionComparison.Run](PaperMatching/ExecutionComparison.cs)
in `Meridian.Execution.PaperMatching` with archived or paper-captured `LOBSnapshot` data.
It is an offline calculation with no gateway or ledger writes. Replay the same decisions
and frames for each policy. The caller supplies a decision price known at submission and
a common horizon mark. Profit measures trading gains relative to holding the opening
inventory to that mark. The ideal benchmark fills all intentions at their references
without fees, even if limits or funding would prevent them. Negative missed profit
means an unfilled trade avoided a loss.

```csharp
var account = new ExecutionScenario("XYZ", 2000m, 0m, 0, start.AddHours(1), 105m, 0.01m, 100);
ExecutionDecision[] tape = [new(start, 10, 100m)];
var fast = new ExecutionAssumptions(TimeSpan.Zero, TimeSpan.Zero, 0m, 1m, 2, 0m);
var stressed = fast with { Latency = TimeSpan.FromSeconds(2), QueueAhead = 0.5m, FeePerShare = 0.25m };
foreach (var policy in new[] { fast, stressed })
{
    var result = ExecutionComparison.Run(account, policy, tape, frames);
    Console.WriteLine($"{result.IdealProfit} {result.SimulatedProfit} {result.Shortfall}");
}
```

Run the [complete synthetic cases](../../tests/Meridian.Execution.Tests/ExecutionComparisonTests.cs)
with `dotnet test tests/Meridian.Execution.Tests --filter FullyQualifiedName~ExecutionComparisonTests`.
At one second four shares are offered at 101 and four at 103. At two seconds the offers
move to 106 and 108. The bid stays at 99. The stressed case loses 8 on four shares and
pays 1 in fees. Its 59 shortfall comprises 28 in execution price cost, 30 in missed
profit and 1 in fees. Spread and slippage from the contemporaneous midpoint are
diagnostics, already reflected in prices. Adding them again would double count costs.

| Synthetic case | Shares bought | VWAP | Trading profit |
| --- | ---: | ---: | ---: |
| Ideal at decision | 10 | 100 | 50 |
| First eligible book | 8 | 102 | 24 |
| Delayed, half queued, fee | 4 | 107 | -9 |

A second test sells four opening shares at 99 with zero opening cash. With no settlement
evidence, 396 remains in equity but cannot fund the next purchase. Releasing proceeds
at the next observation allows three shares at 101, improving trading profit from -24 to -12.
These are sensitivity cases without probability weights or empirical calibration.

**Replay contract.** Supply one symbol, currency and unit multiplier of one. Frames
must have increasing book times and nondecreasing observation times. Reconcile duplicate
feeds first. The first strictly later book meeting latency is the only attempt. Stale,
future, one-sided, locked, crossed or non-normal observations block execution, including
halts and auctions. Confirm session state upstream because the snapshot constructor
defaults to Normal. No book yields no price. Input order breaks submission ties.
Each snapshot refreshes depth, which may overstate replenishment. Each level loses
the assumed queue fraction before participation and whole-unit rounding. Limit orders
cross visible prices only. Residuals cancel. Fill-or-kill and account rejection consume
no depth on failure. Account checks apply to the entire proposed sweep. A fixed cash
reserve is unavailable, sales cannot exceed holdings and buys cannot exceed settled
funds or the position ceiling. Null proceeds availability withholds funds through the
horizon. The caller supplies the calendar. A sweep status describes the proposal,
while the outcome and signed fill describe acceptance.

**Engine choice.** The historical [BacktestEngine](../Meridian.Backtesting/Engine/BacktestEngine.cs)
already supports bar midpoint, square-root impact and book replay. The comparison reuses
its [SnapshotDepth](../Meridian.FSharp.Trading/OrderBookSimulation.fs) price and liquidity
rules. Walking levels measures displayed cost only. Hidden size, passive queue advancement,
auction allocation, persistent impact, outages between observations and broker-specific
acceptance probabilities remain unknown. The [Nautilus worker](../../tools/interop/nautilus_worker.py)
can independently cross-check supported bar scenarios. Its current contract uses LAST
bars and restricts large limit orders. The [LEAN limit rule](../Meridian.Backtesting/Interop/LeanEquityLimitFillRule.cs)
also works from bars and assumes full quantity. Neither adapter supplies the missing
depth or settlement evidence. Extending native replay keeps the same tick and book
validation and avoids introducing a second account of record.

For path-dependent strategies use the full engine and [SimulatedPortfolio](../Meridian.Backtesting/Portfolio/SimulatedPortfolio.cs)
with account settlement, corporate actions, margin interest and symbol borrow fees.
A borrow rate alone cannot establish a locate. The fixed tape assumes no loans, short
inventory, collateral calls, contractual payments, splits or distributions during the
study. Exclude intervals with those events. The paper portfolio and its financing and
bond-settlement services remain responsible for actual paper postings. Neither this
comparison nor a successful paper fill establishes live execution quality.

### Historical execution quality and unfilled orders

Use `journal.ExecutionStudyAsync(accountId, scope, window, quotes, from, runId, ct: ct)`
for retained USD equity dispatches or `comparison.Study(window, quotes)` for a
single-symbol [depth replay](PaperMatching/ExecutionComparison.cs). Both return an
[ExecutionStudy](Services/ExecutionStudy.cs). Neither method submits an order, reads
live prices or writes a journal entry. Supply quotes in the same units and currency
as the orders. Each source must identify the quote or revision used.

```csharp
var window = new ExecutionStudyWindow(account.Horizon, TimeSpan.FromSeconds(1),
    [TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(1)]);
var study = ExecutionComparison.Run(account, fast, tape, frames).Study(window, quotes);
var outcomes = study.Completion.LastOrDefault();
```

- Select one account and scope, optionally one run. The dispatch lower bound and
  evidence cutoff are inclusive. Elapsed time starts at dispatch for journal orders
  and submission for replay decisions. Compare like cohorts. Inspect `Excluded` for
  amendments, unsupported instruments or conflicting execution evidence.
- The study uses retained order-management reports. Reconciled activity fills and
  legacy imports can carry economic time without receipt time. The study never
  uses them to infer fills. Inspect `History.OmittedActivityFills` before interpreting
  an open order as unfilled. Unmatched linked activity suppresses that order’s
  cost with the gap `unconfirmed-broker-activity`. It cannot create a fill event.
  Effective trade corrections and busts retract linked orders. Missing lineage suppresses affected symbols or the entire scope.
  A later backdated correction can therefore retract a previously published result.
  For reproducibility, supply the original `History.AccountRevision` as
  `throughRevision` on the same append-only account journal with the same quotes.
  An unpinned historical cutoff cannot establish what a broker knew at the time.
- Positive costs reduce performance. With buy sign +1 and sell sign −1, multiply
  signed filled units by dispatch minus decision, then fill minus dispatch. These
  sum to the filled price cost. Add commissions, fees and separately charged slippage
  once. A replay has only the decision benchmark. Unfilled units use the signed
  difference between the horizon mark and decision. A negative cost means an avoided
  loss. For a buy of ten at a 100 decision, four at 102, a 108 horizon mark and
  0.55 charges, shortfall is 8 + 48 + 0.55 = 56.55.
- A positive markout favors the trader. Compute the change from fill to future
  midpoint and multiply by signed filled units. The execution edge and subsequent move split this
  amount at the dispatch benchmark. Keep markouts separate from shortfall.
  For each target use the latest observed, strictly subsequent, fresh, uncrossed
  and unlocked quote available by then with matching symbol and security ID.
  A later correction cannot change an earlier mark. Replay uses its scenario mark
  for missed units. Journal orders require a fresh post-dispatch quote at the cutoff.
- Check `Gaps`, measured and eligible counts and `CostedOrders`. Missing charges or
  required prices leave costs unknown. `CoveredShortfall` sums complete orders only.
  `TotalShortfall` requires a nonempty, fully covered cohort. A cumulative snapshot
  alone cannot time individual fills.
- `FirstFill` and `Completion` estimate separate Aalen–Johansen cumulative incidence
  curves. Cancellation, rejection and expiry compete with the event of interest.
  An IOC partial counts as a first fill and a cancellation before completion.
  Open orders and unavailable or inadmissible replay observations are right-censored.
  Events precede censoring at tied elapsed times. `ObservedCompletionRate` is the
  raw fraction. Informative censoring, missing data or changing market conditions
  can bias the estimates. They describe historical cohorts and do not predict
  passive queue position or authorize a routing policy.

### Resting orders and interruptions in Strategy Lab

Open **Strategy → Strategy Lab → Paper execution comparison**. The synthetic examples and
the SDK replay below never connect to a broker, change a portfolio or create promotion evidence.
Use **SDK report** to open either a USD `PaperReplayComparison` or an existing
`ExecutionComparison.Run` result serialized with `JsonSerializerOptions.Web` (5 MB maximum).
The file stays in the browser. The order-book report displays shortfall (ideal minus simulated)
against the caller's reference prices. The resting-order report displays the change in profit
(constrained minus ideal) against the next eligible midpoint.

With zero latency, all displayed shares usable and $0.01 commission per share, the three
synthetic examples produce these marked profits in USD.

| Scenario | Ideal | Constrained | Explanation |
| --- | ---: | ---: | --- |
| Limited depth | 500.00 | 199.40 | Buy 40 at 101 and 20 at 103, expire 40, mark at 105. At 200 ms and 50% size only 10 fill, earning 19.90. |
| Wide spread | 0.00 | −202.00 | Buy and sell 100 shares across a 99 bid and 101 ask, paying 2.00 commission. |
| Broker outage | 400.00 | −201.00 | Miss the 101 ask, reject the second order, then buy 100 at 107 and mark at 105. |

```csharp
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.Contracts.Domain.Models;
using System.Text.Json;

var start = DateTimeOffset.UnixEpoch;
var rules = new PaperReplayRules("XYZ", TimeSpan.FromMilliseconds(20), CommissionPerShare: 0.01m);
var report = PaperReplayLab.Compare("Small offer", 103m, rules, broker =>
{
    broker.Submit(start, new OrderRequest
    {
        ClientOrderId = "buy", Symbol = "XYZ", Side = OrderSide.Buy,
        Quantity = 100, Type = OrderType.Limit, LimitPrice = 101m
    });
    broker.Observe(BboQuotePayload.FromUpdate(start.AddMilliseconds(30), "XYZ", 99, 80, 101, 40, 1));
    broker.SetVenue(start.AddHours(1), PaperVenueState.Closed);
});
File.WriteAllText("comparison.json", JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
```

Run the same chronological, single-equity inputs twice with fresh callback state. Use unique
client IDs. Cancellation and amendment refuse terminal orders and throw for unknown IDs.
Amendments reset priority. Set venue states explicitly, including close (day expiry) and
reopening. The baseline ignores interruptions, latency, size and costs. Both passes honor
order terms and require a quote strictly after submission. Each newer snapshot refreshes
both sides. At tied timestamps only an increasing provider sequence on the same stream,
venue and feed counts. Actual replenishment, deeper liquidity and queue positions remain unknown.

The [offline session](PaperMatching/PaperReplaySession.cs) shares the gateway's matching
and cost policies. Unlike the gateway's cached quote and FIFO path, replay uses the historical
engine's market/price/time priority, emits partial IOC fills before cancelling the balance,
and waits for the first eligible observation. Stops trigger on the quote side. Spread is
already in the execution price. Marked P&L includes remaining shares. The replay assumes
sufficient capital and borrow. Use the depth comparison above for cash, settlement and
inventory constraints on immediate decisions. The historical engine already shares bar
volume through `ParticipationBudget`. Its accounting and [external engine comparisons](../../docs/integrations/external-engine-interop.md)
are unchanged.

### Live feed cache

`LiveMarketDataCache` replaces both sides of a quote together and guards the latest state by
source time across handoffs. A complete withdrawal removes the midpoint. Cancelling the last
print clears the trade and its provenance together. An unadmitted quote or amendment can
invalidate an obsolete executable price and its evidence. Only a successfully admitted retry
or newer publication can make that price available again.

### Execution preview and operational evidence

The order journal's `to` boundary is exclusive, matching the summary's half-open UTC window and the browser's **Before date** filter.

`OrderPreviewService` observes the shared admission/risk path without reserving capacity,
consuming approval tokens, or dispatching orders. Submission repeats current admission and risk
checks; a successful preview grants no routing authority.

`ExecutionJournal` retains scoped intent, dispatch, operation, raw report and confirmed state
evidence in a synchronous WAL. Submission attempts keep separate identities when a client order
ID is reused; uncertain cancel or replacement outcomes retain their evidence for reconciliation.
FIFO operational attribution uses ledger lot helpers and preserves unknown cost/basis as
unavailable. `ExecutionQualityAsync` measures each order's fills against the quote retained at its
dispatch and totals the measured orders by strategy and symbol, listing the reason for any order it
cannot measure. Restarting a local paper portfolio without restoring its positions retains an
economic coverage gap, preserving order history while withholding cross-book P&L.

For USD shares, `ExecutionJournal.SummaryAsync` allocates reported entry and exit charges
including separately modeled slippage. It reconciles signed fill cash to net realized P&L
through changes in open FIFO basis and entry charges. Dispatch price shortfall is analytical
and never charged again. The optional `ExecutionQualityAsync` cost comparison uses only
attempts with a fresh quote and complete charges, with its own filled-value denominator.
The journal remains a read model of retained executions, without accounting write authority.
`ExecutionAlertService` supplies persistent alerts and outbox selection. See
[execution workflows](../../docs/engineering/execution-workflows.md) for API, recovery, limits and
verification details.

All new OMS orders undergo structural validation after the duplicate-client-ID guard and before
gateway sizing or governance preflight. Invalid requests are rejected through the existing audit
path with `ORDER_REQUEST_INVALID` and structured `validationErrors` metadata, including when no
risk validator is configured. This deliberately rejects malformed requests earlier than broker
validation. Validated snapshots freeze caller metadata and legs through sizing, risk, and dispatch.

`OrderAdmissionPolicy` resolves sizing once through `GatewayResolvedOrder`. Brokerage admission
limits and retained exposure use that result. The OMS invokes
`IRiskValidator.ValidateResolvedOrderAsync` under the existing reservation gate; its default
implementation adapts to `ValidateOrderAsync`, preserving existing custom validators and risk
rules. Typed validators may implement the new method directly. Reservation settlement, governed
approval, and ambiguous dispatch behavior remain unchanged. Amendments and recovery continue to
use their existing request/state contracts.

Use this module for paper session execution, broker gateway behavior, order lifecycle, and execution evidence.

`OrderManagementSystem` implements `IOrderManagementLifecycle` through
`OrderManagementLifecycleCoordinator`: construction restores retained
order identities but leaves report intake and accounting-handoff replay inactive. Call `StartAsync`
before submitting, amending, cancelling, or reconciling orders; concurrent starts launch one pair
of pumps. `AddBrokerageExecution` registers a hosted lifecycle owner for the resolved `IOrderManager`,
including a host-provided OMS registration. Direct callers own start and stop explicitly.
`StopAsync` closes admission, drains already-admitted operations and accepted accounting handoffs,
then joins both pumps before dependencies are disposed. Stop and disposal share one terminal
shutdown; cancelling a stop wait does not abandon the drain, and a stopped instance cannot restart.
This lifecycle boundary supports `W7-LIVE-001` without changing order or fill semantics.

Paper session fills retain exact remaining carrying basis on each internal `PositionLot` (an
`IUnitizedLot` whose unit and multiplier come live from its `PaperPosition`) and use
Ledger's `LotBasisRelief` for partial long sales and short covers. Average unit cost remains a
display quote; subsequent fills and unrealized P&L use the retained total. The native corporate-action
adjuster carries that total through splits and principal paydowns, and lot rescaling assigns the
exact aggregate remainder. An asynchronous adjustment cannot replace a lot book changed by intervening
fills, including close/reopen at the same quantity and price. Legacy custom adjusters retain their
quantity/quote behavior and do not claim exact total-basis evidence. This calculation convergence
does not supply canonical security/book identity, acquisition FX or production short-posting authority.

Fills of listed premium contracts (options and warrants, whose catalog descriptor declares
`UsesOccOptionSymbols`) pay their premium in full: paper cash, ledger amounts, lot basis, market
value and P&L move at quote × quantity × contract multiplier, the same scale `OrderNotionalResolver`
sizes the order at. Cost basis, lot entry prices and marks stay per-unit quotes, because readers
apply the multiplier themselves; the aggregate position view carries the multiplier its P&L used,
and `PortfolioStatePositionTracker` divides by it when recovering a mark. Commodity contracts
use the recorded contract size on both cash and exposure. Face-value fills use the quoted
percentage of par. Futures follow the separate variation-margin rule below.
Paper bond fills settle at the dirty price when the composed `IBondAnalyticsService` prices accrued
interest at the clean fill price and a T+1 weekday settlement date (`PaperBondSettlement`); the
report carries `AccruedInterestPer100` and `SettlementDate`. Purchased interest goes to Accrued
Interest Receivable, never cost basis; a sale relieves it pro rata and books the rest as coupon
income, and `LedgerPostingConsumer` posts the matching `trade-accrued-interest` journal. An
analytics refusal, and any short-side bond fill, settles clean.
A fill whose multiplier differs from the open position's is refused. The OMS stamps the multiplier
on each fill increment, and stamps `BookedMoneyMultiplier` when the scale is not 1, so session
replay reproduces the same cash; records written before that stamp replay at the 1× they were booked
at. A fill that adds to or closes an open position takes that position's scale, so a restored 1×
legacy option position continues at 1× until it is flat. Once flat, a new holding opens at its own scale, even if the entry stays listed for fund attribution. The accounting `TradeExecutedEvent` carries that booked scale as `ContractMultiplier`, so its gross
value agrees with the realized P&L, and the margin check values holdings on that scale. Margin
interest is paid from cash once, leaves the loan principal unchanged, and posts Margin Interest
Expense against Cash.

Futures (catalog fact `SettlesDailyVariationMargin`) settle daily variation margin. Opening or
adding moves no notional: the position is carried at `LastSettlementPrice`, the quantity-weighted
price its unsettled change is measured from. `ApplyVariationMarginSettlement` pays or receives
(settlement − last settlement) × quantity × multiplier and re-bases the position at the settlement;
a reduce or close settles only the change since the last settlement. Every variation-margin cash
movement is realized P&L and posts Cash against `Futures MTM Settlement`. Equity counts only the
unsettled change, exposure views still report the notional, the aggregate position reports the
last settlement as its cost basis (so a mark recovered from it is correct), and the margin check adds
no initial requirement because none is modelled. The OMS stamps `BookedVariationMargin` beside
`BookedMoneyMultiplier`; an unstamped futures record replays on the 1× notional model it was booked
on, and a restored notional-model position continues on that model until flat. The accounting event
carries `SettlesVariationMargin`, so `LedgerPostingConsumer` posts the settled cash flow
(`trade-variation-margin`) rather than a securities purchase, and an open posts only its commission.
Daily settlements are durable session records: `PaperSessionPersistenceService.RecordSettlementAsync`
appends a `PaperSessionSettlementRecord` (one per account, symbol and trading date;
`settlements.jsonl` in the JSONL store, read strictly) before applying it, and the live projection,
restart and replay all merge settlements into the fills at `SettledAt`. Settlements are not yet
published to the accounting handoff, and the sessionless OMS portfolio is not settled.

Both paper gateways wait for capacity on their bounded update/report channel before emitting a
fill, cancellation, or terminal update for an order that has already left the working set; only
gateway disposal abandons a waiting emission. A slow consumer therefore applies backpressure
instead of losing the update.

The paper gateway uses `FillPricing.Paper` for immediate and resting orders.
It rounds half ticks away from zero. The rounded price must remain positive, stay
inside the captured market-data envelope, and respect any limit or stop-limit price. Otherwise,
the gateway retains the price already admitted by the matching policy, even if the observed print
is off the configured tick grid. Costs are calculated from that final price. This applies to both
immediate and resting-order fills; tick rounding cannot invalidate matching admission.

The OMS owns settlement of pre-trade risk reservations. `IRiskValidator` returns a
`RiskValidationResult` whose `Reservations` carry any capacity a stateful rule took while evaluating
(today, the order-rate window); passing the gate is not the same as routing, so the validator
transfers those reservations rather than committing them. The OMS then settles at the routing
boundary:

- gateway returns an accepted report — commit;
- gateway returns `OrderStatus.Rejected`, the order is rejected by risk or operator controls, or the
  client order id is a duplicate — roll back, because nothing reached a venue;
- gateway submission **throws after dispatch was attempted** — commit. The dispatch is ambiguous and
  the order may still execute, so a rate limiter has to over-count; under-counting would let a
  runaway algorithm bypass the ceiling by producing ambiguous submissions. That path is audited with
  `Action = OrderSubmissionUncertain`, `Outcome = RecoveryRequired`, and
  `Reason = OrderManagementSystem.AmbiguousSubmissionReason`. Rate-status reconstruction also
  recognizes retained legacy `OrderRejected` entries carrying that reason. The audit is persisted
  with `CancellationToken.None` so a cancelled caller cannot erase
  the record of capacity the throttle still holds;
- submission fails **before** the gateway call — roll back. Cancellation observed at the dispatch
  boundary is provably pre-dispatch, so it is not ambiguous and must not consume capacity.

After a broker acknowledgement, the `OrderSubmitted` audit append uses a noncancelled token.
Stopping the requesting strategy cannot discard the actual broker outcome or its account/run
readiness evidence. The submission still waits for that append attempt, and genuine audit I/O
failures keep their existing diagnostic handling. Predispatch cancellation still prevents routing.

The ambiguous path merges rather than overwrites the tracked order state. The report pump can apply
a fill before the acknowledgement throws, and replacing that with a rejected state built from the
original request would erase a confirmed execution, make the client order id terminal and reusable,
and contradict an accounting handoff that already happened. An order that executed stays executed.

When a submission is ambiguous, the OMS also retains `SubmissionOutcomeUnconfirmed` in the execution
journal under the original dispatch scope and attempt, even if the caller cancelled or the broker
disconnected. The alert scan retains one warning per account, scope, client order ID and attempt
when the original scope is connected. A local failure processing a validated broker response can
still require recovery without raising a lost-response warning.
The warning tells the operator to reconcile and check for fills without resubmitting. A proven
non-send follows the refusal path. Journal write failure closes admission and leaves the outcome
unknown. The warning records what happened at submission time and does not settle recovery.

Broker-backed dispatches also retain their client identity and account-scoped order state through
`FileBrokerageOrderRecoveryStore` before the broker call. Persistence failure prevents submission;
corrupt recovery records fail startup closed. The store binds to the gateway's verified account and
paper/live environment before dispatch or recovery. Broker-dispatched client IDs remain reserved
after completion and restart, while generated IDs include a process-independent random identity.
A gateway that raises `BrokerageRequestNotSentException` proves the order never left Meridian: the OMS
retains it as an unsent rejection, releases its rate slot and reservations, restores its approvals and
requires no recovery, unless broker evidence for the order already exists.
An ambiguous submission stays pending (or keeps confirmed fills), and incomplete recovery remains
visible through `GetRecoveryOrders`. Pending cancellations continue reserving exposure. Late fills
after cancellation advance actual exposure without reopening the cancelled remainder.

Explicit synchronization uses `BrokerageExecutionReconciliationService.RecoverOrdersAsync` to look
up retained client IDs, including terminal broker orders, and applies authoritative evidence through
the existing idempotent fill path. Every explicit sync rechecks retained cancelled and expired
orders for late fills, including within the same process; an unavailable terminal-order
lookup blocks synchronization. A missing order, mismatched identity, regressive fill quantity, or
unverifiable account/environment leaves recovery blocked; recovery never resubmits an order.
Durably confirmed rejections keep their client IDs reserved across restart but do not require a
lookup for an order the broker may never have created; an explicitly unresolved rejection stays blocked.
Read-only reconciliation compares account-scoped exposure with the broker and reports duplicate
client IDs, foreign-account matches, pending fill handoffs, and missing or inconsistent orders.

Every path between the gate and the venue must settle exactly once; a leaked reservation
permanently consumes capacity and eventually blocks every later order.

Order amendments follow the same rules. `ReserveAmendedExposureAsync` revalidates quantity
increases and every supplied limit or stop price through the same reserving rules a placement uses,
so both exposure and directional price controls run before the amendment reaches the venue; the
decision rides on `AmendmentGateResult` and settles at the modify boundary — rolled back on refusal,
on losing the exposure-publish race, on cancellation, and on a broker rejection; committed once the
gateway accepts, and on a non-cancellation fault after dispatch.

Order sizing follows the active gateway rather than asset-class text alone. A gateway implementing
`IFaceValueOrderSizingGateway` can identify an order whose quantity is face value and whose price is
a percentage of par; the OMS stamps that fact only into the risk request, retains it on `OrderState`,
and keeps it through amendments and working-order exposure reserves. Caller-supplied copies of the
internal marker are stripped before validation.

The OMS rolls reservations back on any non-approved decision rather than assuming the validator
already did. `CompositeRiskValidator` does release its own capacity before returning a block, but the
`IRiskValidator` contract says a normal return transfers ownership, so an alternate implementation is
entitled to hand back a rejected result still holding slots. Settlement is idempotent, so covering
that costs nothing.

**Logging convention in this module:** caller-supplied order text — the client order id, the symbol,
and rejection reasons, which embed the symbol via rule text — is rendered through
`LogSanitizer.Sanitize` before it reaches a logger. `OrderRequest.ClientOrderId` and `Symbol` are
submitted values that nothing upstream is required to constrain (the Security Master gate is
optional), so a line break in either would render as an extra line in a text sink and let a submitter
forge execution log entries. This holds for every `_logger` call in this module — the OMS, both paper
gateways, the brokerage gateway adapter, and the Security Master gate — and in `Meridian.Risk`, whose
rules log the same submitted values. A raw caller value in a new log call is a defect, not a style
choice.

`LogSanitizer` neutralizes line endings through `String.Replace`, which CodeQL models as a barrier,
so `cs/log-forging` recognizes a sanitized call site and no query filter is needed. The invariant is
additionally enforced by `build/scripts/check-execution-log-sanitization.py`, which fails on any
caller-supplied value reaching a logger unsanitized — it catches a *missing* sanitizer call, which is
the direction the query cannot check. It runs in CI through
`tests/scripts/test_check_execution_log_sanitization.py`, which the script-test step of
`scripts/ci.sh` executes, so a raw caller value in a new log call fails the build. Run it after
touching logging in this module; `--list` prints the patterns it checks. A hand-written grep was
declared clean twice during PR #2554 and was wrong both times, because its pattern list was narrower
than the code — the list belongs in review, not in someone's shell history.
Broker-backed order placement fails closed unless `BrokerageConfiguration` names the active
gateway and all live-routing, phase, validation, and sign-off gates are explicitly green; missing
brokerage configuration remains allowed only for the default paper gateway.
After the brokerage gate allows a non-paper broker, the OMS also requires `runId` metadata,
`OrderRequest.FundAccountId`, and a registered `ILiveOrderReadinessGate` approval with a retained
evidence reference before submitting to the gateway; shared HTTP order submission must authorize any
present `FundAccountId` against the authenticated actor's account-scoped `ManageOrders` access
before the OMS can use that account in live-readiness evaluation. Missing run/account context,
missing readiness registration, rejected readiness, or an approval without retained evidence
produces an audited rejection instead of a broker submit.
`runId`, `run_id`, `sessionId`, `session_id`, and `orderOrigin` are server-owned order metadata
(`ExecutionOrderMetadataPolicy`): the shared HTTP submit and preview routes refuse them with 403, and
position actions strip them from broker-reported position metadata. Only server-side callers such as
`LiveStrategyRunSession` stamp a run id, so a manual ticket cannot borrow a promoted run's live
authority, and no supported manual live-order path exists until a reviewed manual-intent authority
contract does (see `docs/engineering/blueprints/governed-order-command-boundary-blueprint.md`). The
OMS's own routing sanitization keeps these keys.
Broker-backed readiness also includes open-order reconciliation: `BrokerageExecutionReconciliationService`
compares broker-reported open orders with the OMS open-order ledger, treats missing client order IDs
as untraceable breaks, and reports OMS/broker divergence before live operators rely on the gateway.
An order awaiting governed approval reads its status and fund scope from the durable risk queue.
After restart, cancellation can withdraw the parked intent without a broker request. Linked
approvals for the same order withdraw together, and an in-flight release blocks withdrawal.
Ledger posting from trade-fill events is explicit and Security Master gated. `LedgerPostingConsumer`
and `PaperTradingPortfolio` use Ledger's `SecurityTradePostingProjector` and shared
`IChartOfAccounts` / `StandardChartOfAccounts` registry for opening/closing trades, financing,
short collateral, transaction charges and variation-margin fill settlements. The paper lot-book lock
captures exact per-leg execution values and relieved basis or original short proceeds into immutable
`TradeFillAccountingEvidence`; a fill crossing zero retains its closing and opening legs separately.
Commission, fees and explicit slippage charges all reach the expense journal. Contract multipliers,
face-value percentage pricing and the selected variation-margin model retain their booked scale.
The consumer checks these facts against the fill, realized result and financial-account scope;
pooled positions with ambiguous ownership cannot certify another owner's basis. Session records
retain their accounting evidence version and owner provenance through restart. Version 1 requires
both captured evidence and an accepted durable accounting handoff; offline paper-only records remain
version 0. Old unverified positions cannot certify typed closing evidence, even when their execution
reports can be replayed. These provenance fields do not change the execution report or its canonical
session hash.

New OMS events carry accounting-evidence version 1. A broker fill without authoritative lot evidence
remains pending for reconciliation instead of inferring direction or basis from order side or a zero
realized result. A live portfolio is read-only, so broker fills are always accepted without evidence.
When an `ITradeFillLotEvidenceSource` is composed, `LedgerPostingConsumer` asks it for the evidence as
it posts each fill. `BrokerFillLotBook` is that source for long USD equity fills. It starts from the
opening lots declared for each account in `Execution:TradeFillLedgerPosting:BrokerLots` or, when settings do
not declare the account, from the opening posted in a PostgreSQL ledger (`LedgerOpeningSource`). It relieves FIFO
and belongs to the ledger book, so lots carry across a period rollover. Its write-ahead log retains
each fill's evidence and the lots left after it before anything posts; a retry reads that answer back
instead of relieving the lots again. A fill it cannot resolve is recorded as held, and later fills in
the same account and security wait for it. It applies Security Master splits and refuses other corporate
actions that may change quantity or basis, short sales, sales larger than the known lots, and fills
older than a sale that already took its lots. Amounts are stated at the ledger's ten decimals, which
fractional-share values can exceed. The accepted event is never rewritten: the evidence and realized
result appear on the posted journal. Production `AddTradeFillLedgerPosting` requires the current version on new admission.
The assembly-internal retained-recovery port accepts historical events only from the exact retained
accounting scope; original public consumer constructors retain explicit legacy compatibility.
Value-record equality in the primary WAL and independent handoff store prevents an existing fill
identity from being reused with changed basis, costs or scope.

New short trades use the same short-securities liability as Backtesting; covers relieve retained
opening proceeds and recognize the gain or loss, leaving no short liability when flat. Version-0
retained events still use their historical Securities-based journal shapes. A buy-to-cover fill whose
two-line trade journal predates cover accounting is compared against that exact retained record so
an interrupted fill can finish its remaining journals. Replay never appends an obsolete alternative
or rewrites a retained journal. Trade cash-flow categories bind to immutable line IDs; acquisition
and disposal cash, financing, and separate Operating transaction charges preserve their source economics.
For a crash retry whose deterministic journal was already retained before attribution existed,
the governed target first requires exactly one authoritative identity collision with no
`cash-flow.*` evidence. Only the new canonical trade group/category tags can be omitted from the
expected retry; all money, lines, scope, command fingerprints and other metadata still undergo
ordinary exact comparison. Partial, unknown or older cash-flow evidence is never stripped.
The consumer independently checks the normalized posting candidate and projects the actual
retained record, preserving historical bytes rather than inventing retrospective attribution.
`AddBrokerageExecution`
injects an `ITradeEventPublisher` into the OMS only when one has been composed; the execution host
does not infer an accounting book or period. A book-owning composition root can call
`AddTradeFillLedgerPosting` with a ledger factory, exact posting scope, and caller-owned
`ITradeFillPostingStore`. `WalTradeFillPostingStore` durably accepts each fill before publication
returns, retains per-fill failure/reconciliation records, replays unacknowledged fills after restart,
and acknowledges only after the required trade and commission journals exist. Postings still require
a configured validation gate, resolved Security Master identity, non-blocked validation, and journal
metadata that preserves the Security Master ID, fill ID, symbol, posting scope, and gate evidence for
provenance. `AutomatedTradeFillAccountingService` dates postings by exchange trade date (`ExchangeTradeDate`):
after-hours fills stay on the same trade date until 20:00 Eastern, then move to the next trading day.
The ledger store places those trade, commission and fee postings in the accounting period, and under the
policy, of that trade date (`LedgerPostingAccountingDate`); every other journal is still placed by the UTC day
it occurred on. Period closes, certified reports and the required-events close check use the same date
(`JournalAccountingDate`). `CanonicalPaperPortfolioBootstrapper` reads the book to the current trade date, so a restart
or order check on a weekend sees fills dated to the next session.
The paper-session completeness check uses the same date. The generic `LedgerPostingConsumer` route still
dates postings by UTC day.
`UiServer` intentionally supplies no ledger consumer by default because its paper
portfolios may own session ledgers and the host has no safe global book/period scope. A book-owning
deployment enables the production composition with
`Execution:TradeFillLedgerPosting:Enabled=true` plus non-empty `AggregateId`, `PeriodId`, and
`LedgerBookId`; the host derives one canonical scope, requires
`MERIDIAN_LEDGER_CONNECTION_STRING`, and composes the governed target, WAL store, independent
handoff-failure store, and OMS together. Changing book or period requires updating that scope and
restarting the host rather than replaying retained fills into a new accounting context.
A fill whose ledger post fails stays pending and is retried by the running consumer:
`Execution:TradeFillLedgerPosting:FailedPostingRetryInterval` sets the first delay (default one
minute), which doubles up to fifteen minutes while the same fills keep failing; `00:00:00` restores
restart-only replay. A retry is the same idempotent replay startup recovery uses. Fills the
consumer never accepted stay in the OMS handoff-failure store and still replay only at restart.
`ITradeFillAccountingHandoffStatusSource` reports the handoff to operators and is registered in
both postures: `NotConnected` when posting is off, otherwise `Healthy`, `Degraded` (unbooked fills,
each with its last failure), `Stopped` or `Unavailable`. `TradingOperatorReadinessService` projects
it as `TradingOperatorReadinessDto.AccountingHandoff` and raises an `accounting-handoff-*` work
item, so the browser and WPF readiness surfaces show it through the shared contract.
Setting `Execution:TradeFillLedgerPosting:Store=File` removes the Postgres requirement for the
journal-only (v1) protocol. `FileTradeFillLedger.CreatePostingTarget` wraps a
`FileTradeFillLedgerJournalStore` in the same `DurableLedgerPostingTarget` →
`GovernedTradeFillLedgerPostingTarget` chain, so identity collisions, equivalent retries and
replay comparison behave as on Postgres. `FileTradeFillLedger.VerifyBeforeHostStartupAsync`
rebuilds and verifies the journal before host start. `BuildContext` refuses `Store=File` with
`CanonicalAccounting`. `TradeFillLedgerBackendBinding.Ensure` records the backend for each exact
posting scope in its handoff directory and refuses a later switch, because the handoff store replays
only pending fills. `PaperSessionPersistenceService` takes the posting scope as an optional
`accountingContext` when no financing service is composed. Sessions therefore keep their scope
binding, and prior-scope sessions stay read-only after a rollover.
The independent `ITradeFillHandoffFailureStore` must declare the same exact posting scope as the
ledger consumer; composition fails before startup when the scopes differ, so restart recovery cannot
route a prior book or period's fill into the current ledger. Exact identities compare the scope label,
aggregate, period, and ledger book. Legacy custom publishers and stores that expose only a label can
compose with each other by that label, but mixing an exact identity with a label-only identity fails
closed. OMS disposal closes public-operation
admission and drains operations admitted before shutdown, including an in-flight broker submit and
its synchronous fill handoff, before cancelling intake and awaiting both report and retained-handoff
pumps. The publisher or failure store can therefore be disposed only after every OMS access ends.
The book-owning caller must provide the ledger's persistence/hydration lifecycle and must not attach
this publisher to a `PaperTradingPortfolio` that already posts the same fills into that ledger.
For sell accounting, the caller must also attach portfolio state that supplies the fill's realized
P&amp;L, or publish an enriched `TradeExecutedEvent` through the abstraction instead of relying on
the OMS fallback value.
The OMS sends only fills for its own tracked orders to the accounting publisher; untracked broker
stream reports remain observable through `ExecutionReports` but cannot contaminate the configured book.
For tracked orders, each streamed fill delta is capped to the remaining broker-authorized quantity,
including an accepted quantity amendment, before portfolio state, public reports, and the accounting
publisher observe it. An oversized or repeated callback therefore cannot overstate positions or
post more than the accepted order quantity.
After a broker acknowledges a fill, the OMS admits it to the accounting publisher before attempting
cancelable paper-session history or audit bookkeeping. Report-pump shutdown likewise cannot cancel a
dequeued fill before durable accounting admission; downstream session/channel work may be cancelled
after that boundary without rewriting the broker-filled order as rejected.
Live execution controls include persisted circuit-breaker state, position limits, and manual
overrides. Run-scoped manual overrides are matched against order `runId` metadata, and submitted
paper orders that use an override carry the applied override ID, run/strategy/symbol scope, and
control decision metadata in the execution audit trail. Live broker orders evaluate operator
controls with broker-account, override, and live-readiness metadata stripped from the client
request, so client-supplied override IDs cannot bypass kill-switch or position controls before
broker routing. Orders rejected by operator controls carry stable reject codes such as
`CIRCUIT_BREAKER_OPEN`, `POSITION_LIMIT_EXCEEDED`, or `MANUAL_FORCE_BLOCK` plus the same
run/strategy/symbol audit scope so operations can distinguish policy failures from broker failures
during review. The OMS also records durable audit outcomes for
submitted, rejected, cancelled, cancel-rejected, modified, and modify-rejected order lifecycle
events with broker, order, symbol, scope, reject reason, and operation metadata for operations
review. Shared `/api/execution/controls/*` endpoints expose the snapshot plus secured mutations for
the global circuit breaker, default position limit, symbol position limits, and manual override
create/clear actions so browser and desktop clients do not need client-local execution-control
state.
Kill-switch sweeps bind each tracked client order ID to the broker-assigned order ID from the
pre-cancel broker snapshot. Shared parent and bracket-child rows are removed from the residual
sweep only after that broker cancellation identity is retained, so a provider whose cancellation
endpoint requires its own UUID never receives the matching client ID by mistake. Gateways with
separate identifier namespaces receive the ID kind explicitly rather than inferring it from shape.
After all cancel requests settle, the OMS enumerates the broker's working book again; a surviving
row prevents `Completed`, and an unavailable final enumeration requires operator action. A cancel
that loses to a verified fill is synchronously applied through the ordinary idempotent fill funnel,
so tracked state, portfolio state, and execution-report observers see the execution even if the
gateway report stream is delayed or races the cancel response.
`ExecutionAuditTrailService` retains entries in memory by **count and time**, not count alone.
`InMemoryRetention` (default 1,000) is the ordinary bound, and `InMemoryRetentionWindow` (default
two hours) is kept regardless of it — because every consumer reasons about this trail in time, and a
count cap cannot support a claim like "no breach in the last hour": enough unrelated activity inside
the window silently evicts the very entry the claim is about. Entries are inserted in timestamp
order rather than appended, since `RecordAsync` accepts a caller-built entry with any timestamp and
concurrent callers can complete out of order.

`TradeExecutedEvent` carries the placing order's optional `StrategyId` and `RunId`, stamped once
when the event is created. `LedgerPostingConsumer` writes them to the fill journal's
`JournalEntryMetadata.StrategyId` and a `strategy.runId` tag. A journal retained before this
lineage existed still matches when the same fill is redelivered: the candidate is compared in the
retained shape and the retained record is never rewritten.

An absolute ceiling of twenty times the count cap stops a pathological burst from growing memory
without bound. **When that ceiling bites, the effect is operational, not cosmetic:**
completeness goes false, and it stays false until the discarded region itself ages out —
completeness is judged from what was dropped, not from whether the retained set happens to fit
again. `RiskRuleRuntimeService` reads it and refuses to report *any* rule healthy while it is false,
so a readiness gate cannot mistake an hour nobody kept records for a quiet one. Raise
`InMemoryRetentionWindow` or `InMemoryRetention` for deployments whose event rate makes that ceiling
reachable; the shortfall is logged once per process when it first occurs.

**Ask completeness at your own horizon.** `RetentionWindowCompleteFor(horizon)` answers for the span
the caller reasons over; the `RetentionWindowComplete` property is the same question asked at this
trail's retention window. Because incompleteness *blocks* callers, the difference is operational: a
discard can only hide something from a caller if it fell inside that caller's horizon, so a trail
keeping two hours and a consumer claiming one must stop reporting a gap once the discard is an hour
old, not two. `RiskRuleRuntimeService` passes its one-hour liveness window for exactly this reason —
measuring at the trail's window instead would hold order readiness closed for a second hour in which
nothing the consumer could assert about was ever missing. This is orthogonal to whether the horizon
fits at all: a consumer whose horizon exceeds `InMemoryRetentionWindow` loses entries to age-based
trimming that never register as discards, so it must compare the two windows as well. Neither check
subsumes the other, and the service performs both.

OMS runtime guardrails are configuration-backed under `Execution:OrderManagement`:
`MaxRetainedOrders`, `ExecutionChannelCapacity`, and `CancelAllMaxConcurrency`. Reg T margin rates
are configuration-bindable through `Execution:Margin:RegT` while preserving the standard defaults.
`BrokerageConfiguration.MaxOrderNotional` and `MaxOpenOrders` are enforced by the OMS before
broker dispatch, under the same serialized admission gate that registers working exposure.
Open-order capacity includes pending acknowledgements, pending cancellations, ambiguous submissions,
and broker orders outside the local book; matching broker/client identities are counted once.
An unavailable broker snapshot blocks admission when the open-order cap is enabled. Definitive
rejections release capacity, while ambiguous submissions retain it. The notional cap also checks
quantity/price amendments, respects native dollar and face-value sizing and option multipliers,
and refuses orders whose notional cannot be established (including unpriced multi-leg packages).
Fill-report publication observes bounded-channel `WriteAsync` backpressure, and duplicate gateway
reports resume only unfinished portfolio, durable-accounting, session, or subscriber side effects.
Paper-session persistence resolves session identifiers through the Core rooted-path guard. It
rejects traversal, rooted, reserved, and ambiguous path segments, refuses existing descendant
links/reparse points, and ignores retained metadata whose session identity does not match its
directory before reading or appending session evidence.

Orders that breach an `Escalate`-severity risk rule are parked rather than rejected:
`RiskEscalationQueueService` durably retains the exact submitted request, and `PlaceOrderAsync`
returns `RequiresApproval` with the escalation id instead of a failure, so callers must treat a
park as accepted-not-routed rather than prompting a retry — each retry mints a new client order id
and can leave several approvals releasable for one intended order. A park reserves its client order
id until the escalation resolves, and that reservation also keeps the order out of terminal-order
retention trimming so it stays cancellable while an approval can still route it. Approvals are
one-shot tokens carried in `riskEscalationId` metadata, matched against a full request fingerprint
including `ClientOrderId`; a release that the gateway refuses re-arms the approval and its id
reservation, while withdrawing an escalation also retires any approvals linked through that
metadata chain. Broker-native notional metadata (`notional`, `alpaca:notional`) is honoured only
for gateways implementing `INotionalOrderSizingGateway`; on any other gateway the order is refused
rather than measured at a size the broker will not route.

## Audit hardening (2026-11)

- **Margin models.** `RegTMarginModel`'s short rates (150 % initial, 130 % maintenance) are credit-balance rates. Requirements are reported against net equity (long MV − short MV + cash) as `(rate − 1) × |short MV|`, so a compliant short no longer raises a false margin call. `PortfolioMarginModel` equity subtracts the short liability.
- **Fail-closed pricing.** `CheckMarginStatus` evaluates portfolio and per-position equity at the same supplied prices, never the stored marks. Both models, and `PaperTradingPortfolio.CheckMarginStatus`, throw `MarginPriceUnavailableException` when an open position has no price, instead of skipping it. Flat positions need no price.
- **Exact quantities.** Margin sizing, `PortfolioStatePositionTracker` and `PositionReconciliationService` use `ExactQuantity`, so fractional holdings are not rounded to whole shares.
- **Block allocation.** `ProportionalAllocationEngine.Allocate` uses exact decimal proportions and largest remainders. Supply an optional ordered list of destination IDs in `AllocationRule.RemainderPriority`. It breaks exact ties only. Unlisted IDs follow in ordinal order. IDs must be nonblank without surrounding spaces. Case-only aliases are rejected because ledger snapshots would collapse them. Priorities require the exact ID and may appear only once. With equal weights for B and A, one share goes to A by default or to B with priority `["B"]`. The result lists destinations in ordinal order, discloses priority and residual units, and requires exact conservation. Display weights round to 28 decimal places with ties to even. Quantities use the original proportions. Block fill prices must be positive. The calculation rejects any loss of decimal precision in a product or a mismatch between summed slice amounts and the block gross.
- **Lot relief method.** `PaperTradingPortfolio.LotSelectionMethod` exposes the relief method fixed at construction, which every closing fill applies. An order carries no lot instruction, so the blotter close action compares a requested selection against this value and refuses one the fill would not honour.

## Diagrams

See `DIA-PAPER-SESSION-REPLAY` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-EXECUTION -->
| Roadmap item | Title |
| --- | --- |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W2-PROMO-001` | Paper promotion evidence and operator acceptance |
| `W7-LIVE-001` | Live-readiness governance |
| `W9-SAFETY-007` | Kill-switch cancel-all and fat-finger, notional, and collar rules |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-EXECUTION -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj --filter "FullyQualifiedName~PaperTradingGatewayTests|FullyQualifiedName~PaperTradingPortfolioBasisParityTests|FullyQualifiedName~PaperTradingPortfolioAccountingEvidenceTests|FullyQualifiedName~OrderFillProcessorTests|FullyQualifiedName~TradeFillAccountingEvidencePersistenceTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj --filter "FullyQualifiedName~ExecutionWorkflowTests|FullyQualifiedName~ExecutionJournalAttemptTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~SecurityMasterContractOwnershipTests|FullyQualifiedName~TradeFillLedgerPostingHostCompositionTests|FullyQualifiedName~EquityOrderSessionPolicyTests" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj --filter "FullyQualifiedName~OrderAuthority|FullyQualifiedName~OrderSubmissionAuthority|FullyQualifiedName~OrderManagementSystemTypedSubmit|FullyQualifiedName~OrderManagementSystemFactory|FullyQualifiedName~ExecutionOrderMetadataPolicy|FullyQualifiedName~RiskEscalationAuthorityRetention" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~StrategyRunAuthoritySource|FullyQualifiedName~WorkstationManualOrderEntry|FullyQualifiedName~ExecutionGovernance|FullyQualifiedName~RiskEndpoints" --logger "console;verbosity=normal"
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "Category!=Integration" --logger "console;verbosity=normal"
```

## Change rules

Keep live actions explicitly gated and paper-first unless roadmap acceptance evidence allows broader scope.

## Related docs

- [Wave 2 Cockpit Reliability Evidence Runbook](../../docs/testing/wave2-cockpit-reliability-evidence-runbook.md)
- [Wave 2 cockpit reliability evidence runbook](../../docs/testing/wave2-cockpit-reliability-evidence-runbook.md)
- `docs/source/generated/source-roadmap-traceability.md`

Both paper gateway implementations retain their aggregate-query constructor signatures and optional
arguments alongside the separate identity/trading-query overloads for compiled-client compatibility.

## Paper ledger and broker accounting checks

Multi-account paper books post cash, lot basis, gains, expenses and financing with the canonical
`LedgerAccounts` financial-account dimension. The legacy single-account constructor retains its
unscoped journal format for replay compatibility. Short margin collateral is retained as an asset
and released on cover; paid margin interest is expensed once without also increasing loan principal.
`PaperTradingPortfolio.CheckLedgerIntegrity` compares cash, exact remaining lot basis, financing,
collateral, orphan accounts and transfer/allocation residuals. Paper-session close refuses a
mismatched final journal and replay verification includes the individual differences. The quote-only
corporate-action adjuster may rescale split lots; a basis-changing result with an attached ledger is
refused before mutation because that contract does not carry cash or event posting evidence.

`AddPortfolioAccountingReconciliation` composes a read-only hosted check over `PortfolioRegistry`
and registered `IBrokeragePortfolioSync`/`IBrokerageActivitySync` adapters. It runs at the configured
`PositionSyncOptions.SyncInterval` (at least daily), uses a single broker portfolio snapshot, compares
exact fractional quantities, cash, loans and carrying prices, and exposes missing, amount-mismatch
and unknown-activity evidence. `CoverageIssues` explicitly identifies unavailable realized P&L or
position-only provider evidence; a clean position report is not proof of complete accounting.
No reconciliation check submits broker orders or automatic correcting entries.
Each account's report is appended to `execution/reconciliation-reports/<account hash>/<UTC day>.jsonl`
(`JsonlReconciliationReportStore`) and read newest first through
`GET /api/execution/accounts/{accountId}/reconciliation-reports`, within the caller's account scope.
Accounts without a fund-account id need administrator maintenance access. Unreadable lines are counted
in the response. If every broker source fails for an account, no report is retained for that check.

Alpaca activity intake continues through the existing `alpaca-activity` statement connector and
governed durable statement import/recovery pipeline. Activity IDs remain external transaction IDs;
the provider cursor now retains the newest activity ID, timestamp watermark, page count and
completeness after all pages have been retrieved. Synthetic fixtures exercise paging, interrupted
statement recovery, duplicate IDs and unsupported activities; live-provider compatibility remains
live-untested.

`BrokerActivityImportService` is the shared read-side inbox used by brokerage workstation sync.
It atomically retains source-generated per-ID records before publishing a checksummed checkpoint.
`ImportWithHistoryAsync` returns separate `Current` and `Retained` snapshots. `Current` is the
latest provider observation and supplies the current projection, raw snapshot and status.
`Retained` is the checksum-verified union of immutable accepted activity records; downstream
history can be recovered from it even when the next current fetch is empty. Accepted historical
rows do not become observations in that current provider window. The existing `ImportAsync`
contract is unchanged and returns the retained history.
Restart resumes at the last complete timestamp watermark minus one tick and deduplicates broker IDs,
including distinct events sharing a timestamp. A failure after record acceptance but before the
checkpoint causes a safe reread and exact-content verification. Missing completeness evidence
forces a rescan; incomplete fetches cannot move the checkpoint. Corrections require a distinct
provider activity ID/lineage; changed evidence under the same ID is refused. Explicit `Since`
rescans discover late arrivals earlier than the watermark. The inbox retains evidence for the
existing governed statement importer and does not authorize journal entries.

`ImportWithHistoryAsync` returns `CoveredIntervals` independently of the retained event set.
Only a complete cash-capable bounded read extends the interval union. Empty pages count if
verified. A new checkpoint checksum binds the windows to the provider, account, cursor and
activity index. Older checkpoints start without interval evidence. Contradictory rescans,
inconsistent cursor counts and missing monetary rows block acceptance before any checkpoint
advance. A failed import leaves the previous evidence available for investigation.

Paper trade producers retain investing cash-flow attribution for gross acquisitions, disposals,
short proceeds and covers; realized gain/loss and basis relief are not additional cash movements.
Margin borrowing and repayment are independent balanced financing journals, so cash-flow exports
preserve gross investing and financing activity rather than attributing a net margin trade by guess.

Paper-session journal snapshots retain complete `JournalEntryMetadata` as an optional additive DTO
property, including cash-flow tags and their original line IDs. Closed-session restart restores
that evidence before statement generation; legacy snapshots retain their available scalar metadata.

Session creation, fill-time rebuilds and restart replay use retained `CreatedAt` as the opening
capital journal timestamp. Rebuilding a projection cannot move capital into a later reporting
period or change the historical opening cash balance. Public portfolio constructors remain intact.

## Canonical synthetic fill accounting

`Execution:TradeFillLedgerPosting:CanonicalAccounting` is opt-in. A null value preserves the
legacy journal-only handoff. Enabling it creates a distinct `/v2` WAL scope and requires reviewed
opening cash/lots, an exact active operator posting grant, matching chart configuration revision,
USD book policy and effective automatic evidence-requiring rules for `execution.trade-fill`,
`execution.trade-commission` and (when present) `execution.trade-fee`. The grant must be activated
through the authorized ledger API; merely setting configuration never creates authority.

Configure the cash, securities, realized gain/loss, commission and fee chart paths. Active configured
accounts are resolved through `IConfiguredLedgerAccountResolver`; unknown, ambiguous, archived,
wrong-type and foreign-scope mappings block posting. The cash account name must match the ledger's
native account-scoped `Cash` account. Realized-result mappings must resolve to the
native account-scoped `Realized Gain` and `Realized Loss` accounts without an instrument symbol,
as required by canonical disposal validation. Financial-account and instrument identity remain separate
from the chart classification. This slice supports in-process paper (Synthetic) long USD cash
equities only. Broker/live or unknown-source events are refused; no host setting converts them into
synthetic evidence. Legacy scope events retain their original source and replay serialization.

`AutomatedTradeFillAccountingService` retains an immutable, content-hashed accounting intent
alongside the WAL before attempting an append. Buys create canonical acquisition lots; sales use
the effective FIFO account policy and retained lot versions to derive book P&L, rather than trusting
OMS P&L. Commissions and uniquely identified USD fee components are separate expenses. Policy
mutation authority is held during each new write; the database rechecks the grant, configuration,
reference versions and period in the same transaction as the journal/lot mutation.

A fill is complete only after authoritative readback proves its trade/lot receipt and every required
fee journal. Partial completion and failed authority remain pending with the existing durable
failure evidence. Restart reuses selected lots and original posting identities; committed receipts
can be recovered after grant revocation, while new writes cannot. Historical journal-only fills
never gain lots during replay; use the existing reviewed opening-lot backfill before a v2 cutover.
This path retains a system delegation receipt, not a human reviewer or an Asset Spine approval.

Targeted proof: `AutomatedTradeFillAccountingServiceTests`, `AutomatedPostingGrantTests`,
`TradeFillCanonicalScopeTests` and the existing `EventDrivenDecouplingTests`/handoff recovery suites.
The PostgreSQL golden case covers buy, fees, FIFO partial sale, restart, revocation and exact replay;
its provider evidence is synthetic-verified, not live-provider compatibility.

Grant activation retains the exact operator-authorized policy/rule pack and its integrity hash in
PostgreSQL. After a full process restart, policy authority restores that snapshot only if its version
is absent; an existing different policy under the same version blocks posting and requires a new
policy version/grant. Both preparation and new writes hold policy mutation authority. The append
transaction independently verifies the retained policy, source rule ID/version and automatic flags,
so bypassing the application adapter cannot bypass rule authority. Older grants lacking a snapshot
can recover already-committed receipts but cannot authorize a new posting.

Before preparing a new fill, the canonical adapter requires posted cash history for the exact
financial account through the fill cutoff. Every contributing line must retain USD/USD at rate 1;
missing or currency-blind history blocks posting. Proven cash must cover gross consideration plus
all required commission/fees for a buy; sale proceeds may cover costs but cannot create an overdraft.
This slice never infers funding or margin from an absent opening.
Completed receipt recovery bypasses new-purchase checks; partial fills retain their original intent.

The canonical paper host binds its sole actual portfolio account to the grant's financial-account
GUID; there is no `default` account alias. Before HTTP or OMS admission starts, it recovers pending
primary-WAL and fallback fills, then hydrates authoritative ledger cash and canonical open lots.
Startup checks the exact context, current open period, grant, immutable policy and complete mapped
content. Runtime lots retain the durable acquisition GUID and use the same acquisition-date/GUID
FIFO ordering as canonical relief, including multiple purchases on the same day.

Recovered market observations come only from retained automatic execution receipts for the same
book, account and security, including receipts under an earlier grant or period. Startup refuses
holdings without those receipts, including transformed holdings without a subsequent execution-price
receipt. Recovery preserves the original observation timestamp. Stale restored observations block
orders until actual fresh market data arrives; basis never substitutes for a price observation.

Canonical order admission currently supports immediate synthetic market orders with an explicit
simulated `LimitPrice`, unit quantity, authoritative active USD Equity shares and multiplier one.
It refuses other accounts, resting orders, amendments, derivatives, notional sizing, short sales and
insufficient cash before gateway dispatch. The actual configured paper cost model supplies the
commission/fee bound. Submission is serialized through portfolio fill application. Each admission
also compares a coherent current book snapshot with runtime cash, quantity and exact basis; pending
accounting must catch up, and external cash/lot changes require reviewed restart recovery before
further orders. These restrictions apply only to the opt-in canonical host.

Only the canonical OMS binding enables explicit synthetic-price observations in its unused paper
gateway. Its required market-order price is the actual simulated fill price and cost-model input;
it cannot fall back to scaffold pricing. Native paper market orders retain observed-market pricing
and do not treat a caller's `LimitPrice` as an observation.

The v2 handoff retains the native version-one `AccountingEvidence`, booked money multiplier,
variation-margin flag and strategy/run lineage alongside its synthetic source and identified costs.
The native evidence-capturing fill path applies to the configured GUID account. Canonical mode
refuses financed trades, financing charges and variation-margin settlements; native paper sessions
retain their existing multiplier, financing recovery and historical evidence behavior.
