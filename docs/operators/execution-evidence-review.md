# Execution Evidence Review

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-21

Use this guide to follow an order through Meridian: what risk decided, how it filled, what the
audit trail recorded, and whether the fill reached a ledger. It also covers the kill switch and
cancel-all incidents. It is a review procedure. It does not authorize live trading.

## Purpose and scope

The guide applies to orders submitted through the Meridian execution API or the browser
**Trading** workspace, in paper sessions or through a registered broker gateway. Each step below
has its own evidence source. A later record does not prove an earlier one. For example, a fill in
the order journal is not a ledger posting.

```mermaid
flowchart LR
    O["Order submitted<br/>server correlationId"] --> R{"Pre-trade risk"}
    R -- "Error" --> X["Rejected · 400"]
    R -- "Escalate" --> E["Parked for approval · 202"]
    R -- "Pass or Warning" --> G["Paper or broker gateway"]
    G --> F["Fill<br/>order journal + session history"]
    F --> A["Execution audit trail"]
    F -. "only if fill posting is enabled" .-> J["Ledger journal entry<br/>orderId · fillId"]
```

The dashed edge is off by default. See [Step 4](#4-check-whether-the-fill-reached-a-ledger).

## Prerequisites

- An authenticated workstation host. See [Operator Preflight](preflight-checklist.md).
- `ViewTrades` to read orders, journals, sessions and the audit trail.
- `ManageOrders` to submit, cancel, approve escalations or operate the circuit breaker.
- `ExecuteTrades` to create a paper session.
- A selected fund account. Orders and cancel-incident reads are scoped to it.

## Procedure

### 1. Find the order

In the browser, open **Trading → Orders** (`/trading/orders`). The blotter lists orders and fills,
and its detail pane shows the execution journey for the selected order.

| Method | Route | Returns |
| --- | --- | --- |
| `GET` | `/api/execution/orders` | Open orders known to the order manager, limited to accounts in scope |
| `GET` | `/api/execution/orders/{orderId}` | One order. `404` if it does not exist or is out of scope |
| `GET` | `/api/execution/journal/orders` | Retained order journal, filtered by account, symbol, strategy, status and dates (at most 500 rows) |
| `GET` | `/api/execution/journal/orders/{orderId}` | Event history for one order, including fills |
| `GET` | `/api/execution/journal/orders/{orderId}/timeline?accountId=` | The order's stages from intent to booking, with an explicit unknown broker outcome |
| `GET`, `POST` | `/api/execution/recovery/broker-notes` | What the broker said about an unresolved order. Changes no order |
| `POST` | `/api/execution/audit/action-reasons` | The reason for a kill switch or position close you already took |

### 1a. Read the order timeline

Above the execution journey, **Order timeline** lists seven stages in a fixed order: intent,
pre-trade controls, approval, submission, broker acknowledgement, fills and booking. Each stage says
what the retained journal establishes: **Recorded**, **In progress**, **Refused**, **Not recorded**,
**Not applicable**, **Not checked** or **Outcome unknown**.

- **Outcome unknown at broker** appears when the order manager holds the order as awaiting broker
  evidence, or a cancellation or replace has not been settled by a broker report. The report can
  arrive before or after the call fails; a partial fill settles neither. The order is never shown as
  finished in that state. Do not resend it: check it at the broker, then reconcile
  it from **Orders awaiting broker evidence**.
- **Approval** names who released the order and who requested it when a release is retained. It
  says "No separate release is retained" otherwise, which does not mean that no approval was needed.
- **Booking** shows how each fill stands in the ledger, for people who can read the ledger:
  - **Booked**: a posted journal entry is in effect. The entry is linked.
  - **Waiting to be posted**: accepted for posting, with no result yet.
  - **Posting failed**: with the reason.
  - **Not booked**: nothing posted, waiting or failed was found, or the entry was reversed. The exact
    quantity is shown.
  - **Not checked**: you cannot read the ledger, this host posts fills nowhere or to a file journal,
    or a source could not be read. It does not mean "not booked".

To open an order that was refused, use **Refused orders** on Trading > Orders. It lists refusals from
the last 7 days, at most the newest 100. Each row is one attempt. When an order ID was sent twice, the
refused copy is listed here; the original order is separate and may still be working.

Reading the timeline changes nothing.

The server assigns each submitted order a `correlationId`. A value the client sent is kept as
`clientCorrelationId`. Use the server value when searching the audit trail.

### 2. Read the risk decision

`POST /api/execution/orders/submit` maps the result to an HTTP status:

| Status | Meaning |
| --- | --- |
| `201` | Accepted by risk and sent to the gateway. |
| `202` | A rule escalated the order. It is parked until someone approves or denies it through `/api/risk/escalations`. |
| `400` | Refused. This covers pre-trade risk rejections, an open circuit breaker (`CIRCUIT_BREAKER_OPEN`) and invalid requests. Read `errorMessage`. |
| `403` | The brokerage placement gate refused the route, or the paper session belongs to another account. |
| `502` | The outcome is unconfirmed and the order needs reconciliation. Do not resubmit until the broker's view is known. |

Pre-trade rules run in a fixed order: drawdown, order rate, position limit, brokerage state,
entitlement, fat-finger, price collar, bracket limbs, gross exposure, concentration and notional.
A rule's severity decides the outcome. **Warning** flags the order, **Error** rejects it,
**Escalate** parks it for approval, and **Critical** rejects it and opens the circuit breaker.
Read the current thresholds from `GET /api/risk/rules`. Changes go through
`PUT /api/risk/rules/{ruleName}/config` and need `ManageOrders`.

**Why an order was allowed.** An order that passed pre-trade risk keeps the answer on its
`OrderSubmitted` audit entry. The entry's metadata records the verdict (`risk.decision`), how many
rules were evaluated (`risk.rules.evaluated`), and for each rule in evaluation order its name,
outcome, and the figure and limit it reported (`risk.rule.N.name`, `.outcome`, `.observed`,
`.limit`, `.measure`). In the browser, open the order's execution journey and expand its
submission event: the rules appear as a **Pre-trade risk checks** table.

Read the outcomes as follows:

| Outcome | Meaning |
| --- | --- |
| `Passed` | The rule admitted the order. With a figure, read it against the limit shown: it is normally under it. An order that reduces a position or a book already over its limit is also admitted, so the figure can be above the limit; the "what was measured" text then says so. Without a figure, the rule decided without quantifying; "not reported" is not zero. |
| `PassedWithWarning` | Admitted with a warning, for example concentration inside its observe band. |
| `NotApplicable` | No limit is configured for the rule, or it does not govern this order or account. This is not headroom. |
| `Flagged` | A warning-severity rule found a breach and the order was admitted with it recorded. |
| `ReleasedByApproval` | The rule asked for approval and a recorded approval released it. |

`risk.decision` of `NotEvaluated` means the order manager had no risk validator: no rule was
checked. `risk.rules.evaluated` of `NotReported` means a validator decided without naming its
rules. Neither is a clean evaluation. Order notional, gross exposure, symbol concentration,
position limit and broker buying power report figures on a pass; the other rules report an outcome
only. The position limit reports the size of the projected position, long or short. Figures are
as measured when the order was admitted. Refused orders keep the rules that stopped them under
`violation.N.*` on the `OrderRejected` entry (`.rule`, `.observed`, `.limit`, `.measure`), and leave no
`OrderSubmitted` entry. The execution journey and the order ticket show both kinds as a table.

**Which rules refuse most.** In the execution audit trail, choose the outcome **Refused**. **Refusals by
rule** counts orders per rule in the entries loaded and states the dates they cover. Choose a rule to
list only its refusals. Refused changes to a working order are counted apart from refused orders.

**A size that passes.** When the checks block a share order because it is too large, **Find a size that
passes** checks smaller sizes against every rule. Nothing is sent, reserved or recorded. It offers no
size when the refusal is not about size or when a rule could not be read. **Use this size** changes the
draft only; the checks and your review start again.

The same per-rule list returns to the submitter on the order result (`riskDecision.evaluations`),
for refused orders as well, so a ticket can show which rules an order cleared. The order preview
lists each measured figure as a `RISK_RULE_MEASURED` check before the order is sent. Those checks
are informational and are left out of the preview revision, so a figure that moves while staying
inside its limit does not make a reviewed ticket stale.

### 2a. Add a note after the fact

- After you halt trading or close a position, the result asks **Why did you do this?** It is optional and
  comes after the action. The reason is added to the audit trail as `ActionReasonRecorded`, linked to your
  own action.
- When an order's outcome at the broker is unknown, **What the broker said** under **Orders awaiting broker
  evidence** keeps a note of a call or of what the portal shows: how, when, the words and who noted it.
  A note settles nothing. The order stays unresolved and trading stays blocked until the broker's own
  answer is synchronized.

### 3. Read the fill and the audit trail

For a paper session, `GET /api/execution/sessions/{sessionId}` returns its order and fill history,
and `GET /api/execution/sessions/{sessionId}/tca` returns transaction-cost analysis.
`GET /api/execution/sessions/{sessionId}/reconciliation?cutoff=` checks the session against its
retained evidence. It answers `409` when the retained evidence cannot verify the cutoff.

The paper gateway models:

- market orders at the observed bid or ask, falling back to the last trade and then the bar close;
- limit orders only at or better than the limit, otherwise the order rests;
- stops triggered by trades first, then by quotes;
- commission (default 0.005 per share, minimum 1.00), fees, and slippage as an explicit cash cost.

It does **not** model partial fills (an order fills in full or rests) or native trailing stops,
and slippage does not move the fill price. Without market data, a market order is rejected
unless scaffold fills are explicitly allowed. Read paper results with these limits in mind.

Search the audit trail with `GET /api/execution/audit/search`. Filter by `orderId`,
`correlationId`, `runId`, `symbol`, `actor`, `outcome` or time range. `GET /api/execution/audit`
returns the most recent entries. In the browser, the **Trading → Risk** view has the audit trail
panel.

The WPF desktop **Trading Desk** workspace has a **Paper daily reconciliation** panel (paper
sessions and each session's reconciliation), the **Positions** blotter, and the desk safety
controls for cancel-all and the circuit breaker. It has no execution audit search; use the API or
the browser for audit-trail queries.

### 4. Check whether the fill reached a ledger

**By default it does not.** With `Execution:TradeFillLedgerPosting:Enabled` set to `false` (the
default), fills update the trading book only. The host reports: "Fill-to-ledger posting is off
… Fills on this host update the trading book only and are not booked to a ledger."

Two records can look like accounting and should not be confused:

| Record | What it is | Where |
| --- | --- | --- |
| Paper-session journal batches | Balanced simulated postings kept inside each paper session for opening capital, fills, settlement and financing. They are replay evidence for the session, not the governed ledger. | Session replay; see [ledger architecture](../architecture/ledger-architecture.md) |
| Governed fill postings | Journal entries written by the fill-posting consumer when fill posting is enabled for a configured book. Each entry carries `OrderId`, `FillId`, `StrategyId` and an idempotency key built from the fill. | `GET /api/ledger/books/{ledgerBookId}/execution-journal-entries?fillId=` or `?orderId=` (give exactly one) |

When fill posting is enabled, fills are handed off through a durable queue and posted without
per-fill human approval. Fills from a broker also need the account's opening lots; see
[Post broker fills](#post-broker-fills). The canonical accounting protocol supports only in-process paper fills
of long USD cash equities and needs an operator-activated posting grant. Broker and live fills are
refused under it. The browser's order ledger panel shows whether a fill posted. Automated fill
accounting records the fill, not the order. Configuration is described in
[`src/Meridian.Execution/README.md`](../../src/Meridian.Execution/README.md).

#### Post broker fills

A broker reports what was filled, not the cost of what was sold. Meridian keeps its own lots for that,
starting from what the account held. Without that, broker fills are retained but stay pending.

With the PostgreSQL ledger, [post the account's opening balances](./account-opening.md). Its lots are
used at once, and it also books the opening cash and cost. Otherwise declare the lots in the
fill-posting settings, as below, and restart the host. A declaration in settings is used instead of a
posted opening for the same account.

```json
{
  "Execution": {
    "TradeFillLedgerPosting": {
      "BrokerLots": {
        "Accounts": [
          {
            "FinancialAccountId": "11111111-1111-1111-1111-111111111111",
            "AsOf": "2026-12-01T00:00:00-05:00",
            "Lots": [
              { "Symbol": "AAPL", "AcquiredAt": "2026-03-02T15:00:00Z", "Quantity": 100, "CostBasis": 21050.00 }
            ]
          }
        ]
      }
    }
  }
}
```

- `FinancialAccountId` is the Meridian fund account the orders were placed for.
- List every long equity lot held at `AsOf`. **A symbol you leave out is declared flat.** An empty
  `Lots` list declares an account with no holdings.
- Use the ticker each holding had at `AsOf`. If it is renamed later, the Security Master's ticker
  history links its lots to the new ticker.
- If two companies used a declared ticker around `AsOf`, check that the Security Master records when
  each held it. When a security was entered after `AsOf` and nothing on record shows an earlier holder,
  Meridian assumes it already had that ticker, and gives it those lots.
- `CostBasis` is the total cost of the lot, not the price per share.
- Fills at or before `AsOf` are treated as already included and are not posted.
- A declaration in settings supplies cost only. It does not post an opening journal, so book the opening cash and
  securities balances in the ledger separately.

Sales take the oldest lots first. Splits recorded in the Security Master are applied. These stay
pending, with the reason in the handoff status:

- short sales, and sales larger than the known lots;
- options, crypto, bonds, futures and non-USD securities;
- a fill older than a sale that has already posted;
- a sale after a spin-off, merger, return of capital or similar event;
- any later fill in the same account and security as an unresolved one, also after a ticker change;
- a fill that a declared ticker might belong to, because the Security Master does not show which one
  security held that ticker at `AsOf`. While a declared ticker is unknown, this includes fills in every
  security that has no declared lots;
- a fill in a security that had a duplicate merged into it after `AsOf`, or whose merged duplicate has
  its own later split or similar event, or fills that already used the lots;
- a waiting fill whose ticker has since passed to another company, or whose holder at the time of the
  fill is not clear from the Security Master. It never posts to the new holder.

To add a holding you left out, add its lots and restart; the waiting fills then post.

To clear any other hold in this list that concerns lots, tickers or merged securities:

1. In the Security Master, make sure every ticker you will declare names exactly one active security.
   Add missing securities and merge duplicates.
2. Declare the whole account again, using current tickers. Set `AsOf` later than its last fill, later
   than every ticker change, merge, retirement, split or similar event involved, and later than the
   dates the corrections from step 1 take effect. This is also how to correct lots that fills have
   already used.
3. Restart. Later fills then post. Book fills still pending from before the new `AsOf` manually.

With the Postgres ledger, each new fill also records its fund, legal entity and USD on every journal
line. The fund comes from the ledger book and the entity from the fund account. Fills stay pending, with
the reason in the handoff status, when:

- `FinancialAccountId` is not a fund account, or that account names no legal entity;
- the account does not belong to the fund, sleeve, vehicle, entity or account that owns the ledger book, or
  the book has another kind of owner;
- tenants are enforced (the default) and the ledger book and its fund do not name the same owning tenant;
- the ledger book is not kept in USD;
- the security is not active in the Security Master.

Correct the fund account, the security or the settings; the waiting fills then post. The recorded entity does not
change if the account later moves to another one.

Versions before this one could not post broker fills to the Postgres ledger: they stayed pending with
"without Security Master provenance". After an upgrade those fills take their fund and entity, keep their
lots, and post at the next retry. Once one of them has, an older version can no longer read the lot log,
so going back stops broker posting for that book.

To correct a fill whose period is closed:

1. Prepare a correction in an open period with `POST /api/ledger/period-adjustments/prepare`. It creates
   a draft that reverses the fill's journal and refers back to it. The closed period does not change.
2. Have a second person approve the draft, then post it.
3. Declare the account's lots again as of a later time, as in step 2 of the list above. A correction
   changes the ledger only; until the lots agree with it, the ledger and broker comparison is blocked.

The file ledger does not record these details and has no period adjustments. Correct its fills manually.

The posting includes commission only when the broker reports it with the fill. Alpaca does not, so its
regulatory and other fees are missing from the ledger. Trades placed outside Meridian and transfers are
not seen either. Schedule the [ledger and broker comparison](./reconciliation-operations.md#accounts-that-trade-at-a-broker)
to find these differences each day; it can draft the missing fees for review.

### 5. Use the kill switch and review cancel-all incidents

The kill switch is the execution circuit breaker. Open it with
`POST /api/execution/controls/circuit-breaker` and `isOpen: true`. This requires `ManageOrders`.
Opening it:

1. persists the open state, so new submissions are refused with `CIRCUIT_BREAKER_OPEN`;
2. withdraws parked escalations and runs cancel-all, including orders known only to the broker;
3. checks the broker's order book again after cancelling;
4. records the sweep in the audit trail and returns its outcome.

The open and the sweep finish even if the request is dropped (a closed tab or a proxy timeout).
If the open state cannot be saved, the breaker stays open in this process and a pending-trip
marker is written so a restart comes up halted. The sweep still runs. The response then has
`haltPersisted: false`, and the audit trail has a `CircuitBreakerOpenNotPersisted` entry. Each
pull reports its own save: pulling the switch again over a store that still cannot be written
reports the halt as unsaved again and rewrites the marker. The desktop **Stop** receipt shows an
unsaved halt as not confirmed. If
`haltPendingTripMarkerWritten` is also false, a restart would resume routing: fix the controls
store and open the breaker again.

A Critical risk rule runs the same sweep automatically. `GET /api/execution/controls` shows the
current state.

Closing the breaker (`isOpen: false`) does not resubmit anything. It needs a `reason`. It is
refused with `409` when the sweep that followed the open did not establish an empty broker book:
the outcome was not `Completed`, the order counts disagree, the sweep lacked a verified broker
book or an explicit local paper book, the broker view was unavailable or uncertified, no sweep
was recorded (for example after a restart into a pending trip), or the sweep record predates
this check. It is also refused while a pending-trip marker is on disk, even if the breaker reads
closed: a demanded halt was never saved, and a reset would delete the marker. Verify the broker
book, then close again with `acknowledgeUnresolvedSweep: true` and the exact `reviewedHalt`
value from the 409 response. A later halt requires a fresh review. The audit trail records
`CircuitBreakerOverrideRequested` before the reset. That close is recorded as
`CircuitBreakerClosedOverUnresolvedSweep`. The browser offers this second confirmation after a
`409`. A different `409` says the breaker changed while the reset was being checked (a newer halt
opened); review the current halt before resetting it.

Read the sweep's result before you assume exposure is flat. `Outcome` is `Completed` only when
every order found was cancelled. `Partial` means some orders are still working and can still
fill; they are named in `StillWorking`. `Failed` means nothing was cancelled or the book could not
be established. `BrokerViewUnavailable` means the broker could not confirm its book after the
sweep. Either a non-`Completed` outcome or an unavailable broker view needs operator action. Retained
incidents are at `GET /api/execution/cancel-incidents?fundAccountId=` and
`GET /api/execution/cancel-incidents/{incidentId}?fundAccountId=`. These are observations at
the time of the sweep and do not establish current exposure. Follow
[Cancel-all incident review](operator-runbook.md#cancel-all-incident-review) to resolve them.

A broker that reports more executed on an order than the order authorised has over-filled it.
Meridian books only the authorised quantity and records a `BrokerOverfillNotBooked` audit entry
(`AttentionRequired`) with the reported, authorised and excess quantities. The broker position is
then larger than Meridian's: reconcile it at the broker.

## In the desktop app

The Windows workstation covers part of this procedure. Use the browser for the rest.

| Task | Desktop location |
| --- | --- |
| Open the kill switch | **Trading › Trading Workspace**, command bar **Stop**. It opens the circuit breaker through the same route. The desktop cannot close the breaker or change position limits and manual overrides. |
| Cancel all | **Trading › Trading Workspace**, command bar **Cancel All**. The sweep result is shown as returned. Retained cancel-all incidents are browser-only. |
| Paper session reconciliation | **Trading › Trading Workspace**, **Paper daily reconciliation** section. Read-only. Sessions cannot be created, closed or replayed here. |
| Paper session transaction costs | **Trading › Trading Workspace**, **Paper daily reconciliation** section, **Transaction costs** for the selected session. Read-only; reads `GET /api/execution/sessions/{sessionId}/tca` with the same commission-coverage rules as the browser. |
| Positions | **Trading › Execution › Position blotter**. It shows positions, not orders. |
| Run-level postings | **Accounting › Run Inspectors › Run ledger**. |
| Order blotter, order journey, execution audit search, per-order ledger postings | Not available in the desktop app. The workspace **Audit Trail** button opens the accounting audit trail, not the execution audit trail. |

## Expected results

You can name, for one order: the server `correlationId`, the risk outcome and any rule that fired,
the fill or the reason there was none, the audit entries for the order, and either a ledger entry
ID or the statement that fill posting is off on this host.

## Failure and recovery

| Symptom | Diagnostic | Safe next action |
| --- | --- | --- |
| `503` from execution routes | The order manager or the needed store is not active on this host. | Check the host mode and preflight. |
| Order answered `502` | The outcome is unconfirmed. | Do not resubmit until the order's state is known. For Alpaca, run **Synchronize and reconcile**. For Robinhood, Meridian cannot recover the order: check it, and cancel it if needed, directly at the broker. For other brokers, see [Brokerage and Bank Account Sync](brokerage-account-sync.md). If the order is at Robinhood, or the broker has no such order, see [When the broker never received the order](provider-onboarding-alpaca.md#when-the-broker-never-received-the-order). |
| Every order refused with `CIRCUIT_BREAKER_OPEN` | The breaker is open, possibly from a Critical rule. | Read the audit entry that opened it before closing it. |
| Fill present but no ledger entry | Fill posting is off, the fill is outside the posting scope, or a broker fill has no known lots. | Check the handoff status; it gives the reason for each pending fill. For a broker fill, see [Post broker fills](#post-broker-fills). Book the trade through governed journal workflows, not by editing the session. |
| Session close answers `409` | The session's ledger checks do not agree. | Review the session reconciliation before trying again. |

## Evidence and handoff

Keep the order ID, `correlationId`, the audit search result, and the session reconciliation or
ledger entry ID. A paper fill is simulated evidence under the limits above. Live routing needs its
own gates: production routing and live execution enabled, recorded paper and replay validation,
and an approved, audit-retained live operation. The Interactive Brokers gateway runs in simulation
unless it was built with the vendor SDK. Expanded order management is still in progress
(`W13-OMS-001`).

## Related references

- Source: `src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints*.cs`,
  `src/Meridian.Ui.Shared/Endpoints/RiskEndpoints.cs`,
  `src/Meridian.Execution/PaperTradingGateway.cs`,
  `src/Meridian.Execution/OrderManagementSystem.KillSwitch.cs`.
- [Provider capability matrix: live execution manual override routes](../reference/provider-capability-matrix.md#live-execution-manual-override-routes).
- [Operator Runbook](operator-runbook.md) for alerts and incidents.

## Strategy attempts

[Accounting evidence](strategy-run-evidence.md#investigate-accounting-evidence) uses
the already initialized execution journal. A missing reader, unverified attempt or
incomplete fill history leaves coverage incomplete. Compare the original account,
environment and attempt before reviewing a timeline. A broker execution ID can recur.

For current canonical paper orders, inspect **Current commission evidence** for a
failed posting after a strategy restart. Compare the commission journal separately
from trade shares. A pending acknowledgement can coexist with a posted charge.
A missing publisher snapshot leaves full booking unknown.

To investigate a retained statement, use the exact statement run ID on current
paper orders. The original attempt report must independently identify the broker
activity. An internal fill ID alone cannot link it. Check the displayed cash
difference separately from fees and from the unexecuted order remainder.
