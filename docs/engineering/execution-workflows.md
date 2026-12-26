# Execution preview, journal, alerts and strategy parity

Implemented scope: single-leg USD US equities, the existing local paper simulator and Alpaca paper adapter, shared backend and browser workstation. Options, multi-leg preview economics, other currencies, short-lot attribution and automatic strategy promotion are outside this increment. Existing broker controls and accounting remain authoritative.

## Order preview and admission

`POST /api/execution/orders/preview` accepts the same `OrderRequest` as submission. It requires an execution fund account, global order-management permission and account-scoped authorization. The browser waits for a successful, current preview and operator acknowledgement. A client order ID is assigned to the draft and reused for its submission. Changing the draft invalidates its preview.

Trading submits Market without prices, Limit with a limit price, Stop Market with a trigger
and Stop Limit with both. Stop orders require explicit route support. The browser keeps
decimal values as strings. The optional `impact` response contains exact quantities and
amounts, price basis and time, execution mode, account, instrument and a revision.
Only a verified position in the matching scoped paper book can establish a projected holding.
A missing holding in an unverified book cannot establish a zero balance. The service can price
a supported USD equity order independently of position evidence when the instrument is resolved.

The browser sends `X-Meridian-Preview-Revision` with the reviewed submission. The server
recomputes the revision over the terms, quote, position evidence, gateway, book and checks.
Changes or expiry require another review. Quick Trade can supply an operator rationale for the order
record without changing the economic terms. Existing SDK clients without
the header retain the ordinary admission checks.

The ticket captures the submitted account and client order ID before sending the request. A definitive refusal, such as authorization failure or rate limiting, retires that ID and requires a fresh preview before another submission. An unconfirmed response holds the ticket even when the draft or selected account changes. Select **Refresh checks** to look up the submitted identity. The ticket clears the hold when the journal reports a terminal outcome for that order.

The response contains the normalized request, fingerprint, evaluation/expiry timestamps, executable-side quote and source, estimated notional, nullable estimated fees, approval requirement and explicit checks. A preview lasts at most 30 seconds and never outlives its quote. Unsupported instruments, unknown classification, stale quotes, unavailable risk observation and unassessed live readiness cannot yield a green result. Fees remain unknown until evidence exists.

Preview uses observation-only admission/risk evaluation. It does not submit, journal an order, reserve throttle/exposure capacity, consume approval tokens, park an escalation, purge overrides, trip controls or trigger broker recovery. Live readiness is observed from a recent already-evaluated cache; the operator must synchronize readiness separately. Submission always performs current admission and risk validation again. The shared admission policy rechecks the quote at the gateway boundary, after risk and retention waits, and requires a fresh executable-side quote for covered equities on direct submissions and risk-changing amendments as well as previews. Preview is evidence, never a routing capability or price guarantee. Governed escalation is shown as requiring approval and can still reach the existing approval parking path on submission.

`sessionIntent` is additive and omitted from old serialized requests/states when null:

- `RegularOnly` is the default for known equities and refuses submission outside the regular session.
- `QueueNextSession` permits the broker to queue eligible Day/GTC market or limit orders outside regular trading hours. Preview and submission block this intent during regular trading hours and for the local paper simulator, which matches orders immediately. The OMS checks again before dispatch.
- `ExtendedHours` requires an eligible Day/GTC limit order in an open premarket, regular or after-hours session. The Alpaca payload maps the intent explicitly.

The shared trading calendar supplies holidays, Eastern time and early closes. Existing policies for other instruments remain in place; the new preview does not claim coverage for them.

## Retained operational journal

`ExecutionJournal` uses a synchronous-flush write-ahead log under `<workstation-data>/execution/journal`. Startup replays immutable version-1 events. Local paper books retain an incarnation marker. A fresh portfolio with earlier retained fills records a durable economic coverage gap because its positions were not restored; prior orders remain visible, but FIFO P&L and strategy attribution remain unavailable across that boundary. Reopening the journal over the same portfolio preserves continuity. Each identity includes verified gateway/environment scope and fund account. Exact retries are idempotent; changed economic content under an existing identity fails closed. There is no destructive compaction or automatic deletion in this increment. Retain this directory with the account's recovery evidence; it currently grows with history and is indexed in memory.

The OMS retains intent before admission, an opening-position checkpoint before registering the order, and dispatch evidence before calling the gateway. It retains raw execution evidence before accounting/stream acknowledgement and state evidence before the recovery checkpoint. Once dequeued, financial report retention and accounting finish without caller cancellation; optional session bookkeeping can still stop during shutdown. Retention/accounting failure stops the report pump and closes admission through the existing terminal delivery-failure path, instead of silently consuming a report and restarting its stream. Recovery still requires authoritative broker/session evidence.

Replacement and cancel intents, uncertain operation outcomes, broker predecessor/successor identities, cumulative fills and confirmed states remain linked to the original client order ID and its submission attempt. Reused client IDs produce separate attempts, so a refusal or a completed order cannot supply the symbol or strategy tags for a later dispatch. If the operational journal is unavailable, cancellation and the kill-switch sweep still use broker acknowledgements and the ordinary recovery and accounting path. The failure is logged and closes admission pending recovery. Legacy account-bound OMS and paper-session states are imported as explicitly incomplete history. Missing original tags and individual fills are not invented.

The worker reconciles Alpaca activities every minute and on connection-generation changes. It retains fill IDs, canonical activities and complete-page cursors. A retained high watermark with a five-minute overlap supports restart backfill across trading days. Pagination must reach a short page; missing/repeated page tokens fail closed. Account aliases are checked against the connected broker identity. The journal joins an external fill to its submission attempt when retained execution reports establish the broker order identity, preserving the original fill evidence and counting the execution once.

Read routes, all account-scoped and bound to one captured current environment:

| Route | Purpose |
| --- | --- |
| `GET /api/execution/journal/orders?accountId=...` | Orders; optional symbol, strategy/run, tag, status, from, to and take (1–500) |
| `GET /api/execution/journal/orders/{orderId}?accountId=...` | Retained events for the latest attempt under an exact root ID, or for the attempt selected by `attemptId` |
| `GET /api/execution/journal/summary?accountId=...&from=...&to=...` | Operational aggregates for a half-open UTC date window |
| `GET /api/execution/journal/execution-quality?accountId=...&from=...&to=...&runId=...&budgetBasisPoints=...` | Each order's fills against its dispatch quote, with totals by strategy and symbol |

FIFO uses the canonical ledger lot-consumption and basis-relief helpers, without posting accounting entries. Acquisition and disposal costs are allocated to opening strategy/run/tag lots. Reporting replays older lots before calculating a selected time window. Gross P&L, net P&L, commissions, fees and signed executable-reference slippage are separate nullable operands. Unknown cost is never zero. Unpriced execution, missing initial basis, unsupported economics, external/unassociated history, corporate actions, position transfers and trade corrections prevent complete attribution. Those cases require authoritative basis/reconciliation work; this journal does not rebuild tax basis. The UI labels coverage and leaves unavailable values explicit.

### Reconcile fill cash to FIFO

In **Trading → Orders → Trade journal**, select the account and fill dates. The start is inclusive
and the end exclusive. Open the reconciliation to compare start and end inventory. For a
continuous, initially flat USD share book with complete charges, the residual is

```text
signed fill cash flow + change in open basis + change in deferred entry charges − net realized P&L
```

A purchase of ten shares at $100 with $6 in charges uses $1,006. Selling four at $110 with $2
in charges returns $438. Net realized P&L is $40 less $2.40 in relieved entry charges and $2
on exit, or $35.60. The six remaining shares carry $600 basis and $3.60 in entry charges.
The residual is −$568 + $600 + $3.60 − $35.60 = $0. In a sale-only window, use the $1,000
opening basis and $6 opening charges as well. Entry charges stay in this attribution until
relieved even when the cash book expensed them immediately.

The summary now includes separately reported slippage charges in FIFO net, including on
replay. Historical local paper rows missing one of commission, fees or explicit slippage
cannot establish the affected closed net. Legacy and broker rows without a modeled
slippage field retain the commission-and-fee FIFO convention. The stricter cash and budget
measures require all three fields, even for reported zero. An empty period has no measured
costs. Unsupported units, an uncovered sale or an economic coverage gap withhold reconciliation.
The cash estimate excludes transfers, financing, dividends and settlement. A zero residual
checks the arithmetic of the same retained fills. Verify actual cash and postings separately.
No journal record is rewritten and no adjustment is posted.

### Execution quality

`ExecutionJournal.ExecutionQualityAsync` measures each retained order against the quote the OMS retained when it dispatched the order (`OrderMarketReference`). The shortfall is the sum over the order's fills of (fill price − quote) × quantity, signed so that a positive figure is a cost: a buy filled above the quote or a sell below it. Basis points divide that by the filled quantity valued at the quote. Commissions and fees are reported beside it and are not added in. The report also gives the quote's age at dispatch and the time from dispatch to the first and last fill.

An order is measured only when every retained fill is priced, the fills account for the whole filled quantity, a quote was retained no more than 30 seconds before dispatch (the bound order admission uses), and the dispatch was recorded as a US-dollar US equity. Otherwise its row carries the reason (`unfilled`, `no-reference`, `stale-reference`, `fills-incomplete`, `unsupported-instrument`) and null figures. Totals by strategy, by symbol and overall add up measured orders only and state `measuredOrders` of `filledOrders`, so a partly covered total is never read as complete. This differs from the summary's `slippage`, which stays all-or-nothing for the account and window.

The quote is the one observed at dispatch. Quantity left unfilled is not priced; `unfilledQuantity` is reported so it is not overlooked. The interval between a strategy's decision and dispatch is priced only for orders that retain a decision price (see below). The window selects orders by dispatch time and measures all of an order's fills, so an order belongs to one window; the summary's window selects fills by fill time, so the two need not agree for the same dates. Quantity that filled without a price is recovered only by a later cumulative-average report; a later increment price is not applied to it, and the order (and the summary's economics) is then incomplete. The report reads retained evidence, posts nothing and is not an input to any risk control or promotion check.

The Orders screen includes filters, an inspector for retained events and notification deep links. Under the journal, an Execution quality panel shows the totals, a table by strategy and a row per order for the same account. Account/date totals are labeled separately from order-list symbol/strategy/tag/status filters.

#### From decision to fill

A strategy run records, on each order it places, the price in the market event its strategy
was handling at that moment (`OrderRequest.DecisionReference`, set in
`LiveStrategyExecutionContext.BeginMarketEvent`): the price of a trade event, the close of a bar
event, or the midpoint of a quote event whose two sides are positive and uncrossed. Its time is
the event's time. Only an order in the event's own symbol retains it. An order in another
symbol, one placed from a fill callback, and one placed on an order-book or one-sided quote
event retain nothing; an older price from the feed cache is never substituted. An operator
ticket cannot supply one: order preview and submission refuse a ticket that carries
`decisionReference`, because the submitter would be choosing the baseline their own cost is
measured against. The decision price is evidence only. It does not price, size, route or admit
an order.

For an order that is measured at dispatch and retains a decision price, the report adds a
`decision` block over the filled quantity:

```text
decisionToDispatchCost = (dispatch quote − decision price) × filled quantity × side
decisionShortfall      = Σ (fill price − decision price) × fill quantity × side
                       = decisionToDispatchCost + priceShortfall
```

`side` is +1 for a buy and −1 for a sell, so a positive figure is a cost. Basis points divide
by the filled quantity valued at the decision price. A buy of 10 decided at $100.00, dispatched
against a $100.20 quote and filled at $100.50 has $2.00 from decision to dispatch, $3.00 from
dispatch to fill and $5.00 (50 bp) against the decision.

Read the first figure with its basis in mind. The dispatch quote is the side the order trades
against (the ask for a buy, the bid for a sell), while the decision price is a trade, a bar
close or a midpoint. The move between them therefore includes the spread to that side as well
as any drift while the order waited, including time parked for approval. `secondsToDispatch`
reports that wait. It compares the event's time with the OMS clock; a feed clock ahead of the
OMS clock yields `decision-after-dispatch` and no figure.

Slippage charged as separate cash, as the paper engine does, is not in fill prices and so is
not in these figures. Each group's `decision.explicitSlippageCost` totals it for the same
orders, and is null when any of them reports none.

`decisionCoverage` says why an order with a fill has no `decision` block: `no-decision-price`,
`decision-after-dispatch` (the two clocks disagree, so nothing is measured) or
`dispatch-unmeasured` (the order is not measured at dispatch either). Each group's `decision`
totals cover only orders with the block and state `measuredOrders`, so its `dispatchToFillCost`
can be less than the group's `priceShortfall`. Orders dispatched before this field existed have
no decision price and read as `no-decision-price`. Unfilled quantity is not priced from the
decision either: there is no opportunity-cost figure.

#### Which strategy decision placed an order

A strategy run also records, on each order, the call of the strategy that placed it
(`OrderRequest.StrategyDecision`, set in `LiveStrategyExecutionContext.Decisions.cs`). Every
order placed in one call carries the same `decisionId`, so both legs of a pair can be found from
either. It is separate from the decision price: an order in another symbol than the event has no
decision price but does have a decision.

- `trigger` says what the run was calling the strategy for: `start`, `trade`, `quote`, `bar`,
  `order-book`, `order-fill`, `order-terminated` or `day-end`.
- `decisionId` is derived from the run ID, `activationId` and `sequence`. A restarted run keeps
  its run ID and counts from one again; the activation keeps the two apart.
- `data` is present for a market event: the provider, its sequence number (absent when the provider
  sent none), and a SHA-256 of the exact observation the strategy was handed. The hash leaves out the
  canonical trade conditions that storage may add later. If the stored copy of that observation hashes to
  another value, what is stored now is not what the strategy saw. Meridian records the hash; it
  does not yet compare it with stored data.

The execution journal keeps it with the order, order reads return it as `strategyDecision`, the
scoped paper intent claim keeps `decisionId` and `decisionDataSha256`, and the Orders inspector
shows it. An order without one reads as unattributed. That covers operator tickets, orders
retained before this record existed, and orders the strategy placed outside a call the run made
(including while a run restored as paused is being resumed). Preview and submission refuse a
ticket that supplies one. Like the decision price it is evidence only: it does not price, size,
route or admit an order, and approval of a parked order does not compare it.

#### How a strategy sized an order

A strategy that sizes its own orders can also record how it sized one
(`OrderRequest.SizingExplanation`). A Designer run records it for every order it places, and the
built-in buy-and-hold strategy records its fixed share count with the observed entry price: the
rule (`FixedShares`, `FixedNotional`, `PercentAUM`, or `ClosePosition` for an exit), the rule's
own value, the sizing price and where it came from, the equity when the rule used it, the raw
quantity, the rounding (`none` or `floor`), the quantity placed, and any cap that changed it. The
execution journal keeps it with the order, order reads return it as `sizingExplanation`, and the
scoped paper intent claim keeps it as `sizingExplanation`. Orders without one, including code
strategies that do not report their sizing, read as unexplained. A ticket that supplies one is
refused. It is evidence only: it never changes the quantity, and the OMS does not read it.

#### Compare a run with a cost assumption

In **Trading → Orders → Execution quality**, optionally filter by an exact, case-sensitive
run ID. Enter an allowance of 0 to 10,000 basis points of filled value at dispatch quotes.
Blank means no comparison. This is a read-only scenario supplied by the operator.
A backtest slippage setting alone cannot establish an all-in allowance. No change is
made to a strategy, risk rule or order. Keep the input with your investigation notes.

Use the covered count for `cost`, which can be smaller than `measuredOrders`. Each included
attempt has measured price shortfall plus known commissions, fees and explicit cash
slippage. Charges are counted per increment. A cumulative average can recover missing
prices without recovering missing charges. A future quote, a quote older than 30 seconds
or a quote supplied only after dispatch cannot serve as the benchmark. The summary
uses the same quote test. Filled orders lacking required charges retain price evidence
with `costCoverage` of `charges-incomplete`. No estimated charge or cash value fills the gap.

For a sale of four shares at $99.50 against $100, shortfall is $2. With $0.40 of charges,
total cost is $2.40 on $400, or 60 bp. A 50 bp allowance is $2, so the excess is $0.40.
Positive excess means over budget. Negative cost means improvement exceeded charges.
Each strategy, symbol and account total divides the covered cost sum by its own covered
reference value. No unfilled shares enter the allowance. Open the attempt to inspect
quantities, charges and quote evidence. Price shortfall already occurs in the fill price
and never changes cash or FIFO a second time.

## Alerts and external delivery

The existing notification center receives durable account/environment-scoped execution alerts through snapshot and SSE endpoints. Streams use the existing per-session connection cap and stop across an environment change. Existing local read/dismiss behavior is retained; dismissing a notification does not clear execution controls.

Alerts cover fills, admission/operation rejections, unresolved replacements/cancels, stale working orders, loss-monitoring gaps, configured daily-loss breaches and an end-of-day digest. Staleness defaults to 15 eligible regular-session minutes; closed hours do not age queued orders. The digest is scheduled at regular close plus 15 minutes, including early closes, and can be recovered after restart. Stable condition identities prevent repeated alerts from repeated scans.

`GET/POST /api/execution/alert-settings` is account-scoped and requires configuration authority (and order-management authority to change settings). Daily-loss alerting and external webhooks are disabled by default. In Settings → Preferences, a positive USD loss threshold enables monitoring; a blank threshold disables it. Stale minutes must be 1–1440.

Daily equity P&L is `current equity - prior-close equity - net external cash flows`, including realized and unrealized changes. A breach requires USD denomination, a broker-supplied prior-close baseline, complete classified cash-flow coverage and a fresh observation. A withdrawal is not a trading loss. Activity is bounded at the equity response cutoff; transfers during the equity request are ambiguous and produce a monitoring gap. Malformed or missing equity cannot become a measured zero. Unknown transfers, ambiguous date-only transfers, stale valuation or unavailable baseline produce a monitoring-gap alert. An unqualified global local-paper portfolio cannot establish a fund-account prior-close baseline; it intentionally remains unassessed rather than inferring one. Account-qualified simulator observations can use the same calculation when their baseline/flow evidence is supplied.

Enabling a webhook requires an absolute non-loopback HTTPS URL without embedded credentials. The target must be a public address: a literal private, carrier-grade NAT, link-local (including `169.254.169.254`), unique-local, or multicast address is refused when settings are saved, and the delivery client re-checks the addresses a host name resolves to at connection time and pins the connection to them, so a name that later resolves to an internal address is refused as a failed attempt. Delivery does not follow redirects and does not use a system proxy. Delivery runs on a separate worker so a slow receiver cannot delay monitoring. Attempts and successful delivery are retained in the outbox; eligible pending alerts are selected before batching, including alerts older than the notification center's 200-item display window. Delivery has four attempts and a 15-second HTTP timeout, with redirects disabled. After the limit, an in-app failure alert remains visible. A crash after an external receiver accepts a request but before the delivery record is flushed can deliver twice; receivers should deduplicate the stable notification ID. This increment does not provide exactly-once remote delivery, secret signing, or multi-process outbox ownership.

## Shared strategy and controlled comparison

`MovingAverageCrossoverStrategy` in `Meridian.Backtesting.Sdk` is the shared decision implementation. The existing `moving-average-crossover` live catalog ID delegates through `BacktestStrategyLiveAdapter`. Defaults remain fast 10, slow 30 and quantity 10. Existing catalog requests without `inputMode` keep trade input. Reference comparisons select `inputMode=bars` and retain `strategyVersion=sma-crossover-v1` explicitly. The strategy registry advertises these parameters.

The strategy warms up over the slow window, consumes one ordered observation per symbol/time, targets long-only equity market intents and maintains pending quantity through partial fills. A reversal waits until the entry completes. Pending identity is released by a complete fill or a terminal observer notification. The live adapter and backtest matching pass notify that observer for their terminal removals. The current backtest day-end expiry path removes Day orders without that callback. An unfilled or partially filled Day order can therefore leave its pending identity retained and suppress later decisions; those runs do not establish expiry-handling parity.

`GET /api/execution/strategy-parity?accountId=...&runId=...` compares an authorized run with its authorized retained parent. It requires matching strategy/version/parameters, bar input, data provenance, execution realism, initial capital, universe and full ended-run evidence. It compares normalized fill sequences and net P&L within one cent. Missing evidence is `not-comparable`; mismatches are `observed-differences`. Agreement grants no promotion or live authority. Actual paper fills may differ from a replay even when the decision implementation is shared.

`fills` compares filled orders with the parent backtest when both used the same strategy and parameters:
orders are paired by symbol and side, within a day, over the dates both runs cover. It reports matched
and unmatched orders, fill delay, price effect and commission difference. A run that retained only a
summary has no fills to compare and is reported as `unassessed`, never as agreement. The comparison does
not change the parity verdict. A paper-to-live evaluation repeats differences as a warning to acknowledge.

The same report carries a `cost` block when execution assumptions are retained for the parent
run, or for the run itself when it has no parent with them. It sets the slippage the
research stated (`ExecutionRealismDescriptor.SlippageBasisPoints`) beside what the run's
retained orders cost against their decision prices (`fromDecisionBasisPoints`, from the
execution-quality report above filtered to the run). Slippage charged to those orders as
separate cash is added when every one of them reports it (`explicitSlippageIncluded`), so a
paper run cannot read as inside the assumption on fill prices alone; otherwise none is added
and the check says so. Bar fills scale the stated slippage by each bar's range
(`slippageVolatilityMultiplier`, 50 by default), so 5 bp stated is 10 bp on a bar with a 2% range.
`benchmark` names what the observed cost is compared with, in this order: the parent backtest's own
cost from its decision prices (`backtest-decision-cost`, from its fills or its retained cost
report), the average slippage it charged (`effective-slippage`, `effectiveSlippageBasisPoints`), or
the stated figure (`flat-slippage`), which the check says is understated when it was scaled. The
decision price is the like-for-like baseline;
the dispatch-quote figure leaves out the move from decision to dispatch and is shown as context
only. Both sides are slippage in basis points of traded value and exclude commissions and
fees. `status` is `within-assumption`, `above-assumption`, or `no-observed-cost` when no order
of the run is measured from a decision price. The counts say how many filled orders the observed
figure covers; a figure from one order of twenty is not a verdict on the run. A non-zero
`assumedMarketImpactCoefficient` means the research also modelled size-dependent impact, which
a slippage figure leaves out. A `COST_ASSUMPTION` check states the same in words; if the journal
cannot be read it is `unassessed` and the rest of the report is returned. It never
changes the report's parity `status`, and nothing here alters an assumption, a limit, a
promotion decision or an order.

The backtest and the paper book book the same costs differently: the backtest moves each fill
price by its modelled slippage and charges commission alone, while the paper book keeps the fill
price inside the observed market and charges commission, fees and slippage as cash. Neither booking
changes. Instead each fill is read into a `TradeEconomics` row (`Meridian.Strategies.Services`) with
what its source states: side, quantity, multiplier, fill price, the price before modelled slippage
and the slippage amount where retained, commission, fees and net cash. A backtest fill keeps its
slippage `in-price` with the amount unknown; a journal fill report and a ledger posting charge it as
`explicit-cash`; a run's own fill carries commission only. Unknown parts stay null.

With a parent of the same strategy and parameters, the report carries a `gap` block computed over
those rows: backtest less observed cash after every charge (positive is a cost to the run), split
into `price`, `timing` (pairs further apart than the timing tolerance), `slippage` (null when the
backtest keeps it in its prices, so it is compared inside price), `commissionAndFees`, `quantity`,
`missedFills` and `extraFills`, by symbol and by bucket (`on-time`, `delayed`,
`quantity-difference`, `missed`, `extra`). The observed side is read from the execution journal when
its fills account for every fill the run retained, otherwise from the run's own fills with the
missing charges listed in `unknownComponents` and `status` `partial`. Missed, extra and quantity
figures are the cash those fills moved; positions they leave open are not marked. A `banded` verdict
sets the gap against `Strategies:Parity:Tolerance` (`AbsoluteGapTolerance`, default 0.01;
`RelativeGapToleranceBasisPoints` of backtest traded value, default 0; `TimingToleranceSeconds`,
default 60; `MaxUnmatchedFills` and `MaxQuantityDifferences`, default 0). Invalid values fail at
resolution. The verdict is `within-tolerance`, `outside-tolerance`, or `unassessed` when the gap is
not fully attributed. The strict `status` is unchanged beside it. The browser parity panel shows the
gap as a cost waterfall, with each bucket's own split.

Each source is valued at the scale it booked. Backtest fills use the backtest's own money factor: 1,
or 0.01 for face value, read from its retained lot conventions. When those conventions are absent,
or the observed run booked the symbol at a different scale, `backtest multiplier` is listed as
unknown. Journal records with no booked multiplier follow the paper book's replay rule and are read
at 1x. Where the record's lot multiplier or option identity means another book could have used a
different scale, the multiplier is marked unknown. The journal states a currency only for orders
dispatched as USD US equities. A fill with no stated currency, or a mix of currencies, adds
`observed currency`. A face-value fill that quotes accrued interest without settling it adds
`accrued interest`. Symbols with a fill that moved no notional (variation margin) are left out of
the components and the total alike, and listed in `excludedSymbols`. `positionDifferences` names
the symbols whose net quantity differs between the runs. When the count bands allow the unmatched
fills but positions differ, the banded verdict is `unassessed`, because unmarked holdings offset
that cash. A journal that cannot be read is logged and named in the gap detail and in a
`GAP_ATTRIBUTION` check.

## Hermetic tests and opt-in broker probe

Ordinary .NET, Vitest and Python tests use synthetic/mocked evidence, frozen clocks and local WAL directories. They need no broker credentials and place no orders.

`scripts/dev/alpaca_paper_order_probe.py` is a separate, disabled-by-default smoke probe. It targets fixed Alpaca paper and data HTTPS origins, refuses redirects, verifies the exact account UUID, requires an initially flat account without working orders and acquires an OS account lock. Use one dedicated paper account and one runner; the lock does not coordinate different machines or unrelated external clients.

To run deliberately, configure paper credentials in the environment and set both `MERIDIAN_RUN_ALPACA_ORDER_PROBE=1` and `ALPACA_TRADING_ENVIRONMENT=paper`, then invoke:

```bash
python3 scripts/dev/alpaca_paper_order_probe.py --enable-order-probe --account-id <paper-account-uuid>
```

The probe checks regular hours and a fresh bounded quote, submits one SPY share at half the bid, and cancels its own order as soon as cleanup finds it working under the retained identity. It then proves final positions and working orders are empty. Non-marketable prices reduce fill likelihood but cannot guarantee no fill. Unexpected fills are cleaned up only when the entire position is provably that probe's single-share SPY exposure. Lost acknowledgement is never retried as a new entry. Failure, ambiguity or process termination leaves a quarantine marker; independently reconcile the account before removing it. A failed submission does not become a passing probe just because cleanup succeeded.

## Verification

Focused regression coverage is in `ExecutionWorkflowTests`, `EquityOrderSessionPolicyTests`, `MovingAverageParityTests`, `ExecutionGovernanceEndpointsTests`, the existing Alpaca/risk/OMS suites, browser ticket/notification tests and `tests/scripts/test_alpaca_paper_order_probe.py`. The browser smoke checks use explicitly synthetic HTTP responses; they do not verify a provider connection or actual broker fill behavior. No paper order probe or webhook is sent as part of development verification.
