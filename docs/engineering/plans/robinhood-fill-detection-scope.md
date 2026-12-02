# Robinhood Fill Detection Scope

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-02

This scopes the work needed before a resting Robinhood order can be trusted to report its own
fills. It is a working input, not a status source, and it grants no live activation authority.
Every slice is validated with deterministic HTTP fixtures under the
[solo-developer workflow](../../ai/solo-developer-workflow.md); any claim about the real broker
still needs a retained broker-session run.

## Problem

`RobinhoodBrokerageGateway` publishes an execution report only as the direct result of a call the
host makes: submit, cancel, modify, or an amendment recovery lookup. Nothing observes an order
after its submission response. A limit or stop order that is accepted and fills later therefore
never reaches the order manager, so the order stays `Accepted`, the position and the fill-to-ledger
handoff never see the execution, and risk limits are evaluated against a stale book.

Alpaca closes the same gap with an authenticated trade-update stream plus REST reconciliation.
Robinhood's unofficial API has no order stream, so the equivalent has to be a polling loop.

## Delivered (2026-12-01, #3896)

Slices 1 to 3 merged together. The table under *Current state* is kept as the pre-work baseline.

| Area | State now | Evidence |
| --- | --- | --- |
| Report publication | A background loop polls every non-terminal order chain and publishes a cumulative report when status or filled quantity changes | `RobinhoodBrokerageGateway.Polling.cs` |
| Poll settings | Interval, per-cycle ceiling and staleness window are configurable; backoff doubles up to one minute after throttling or failures | `RobinhoodOrderPollOptions`, `ROBINHOOD_ORDER_POLL_*` in [environment variables](../../reference/environment-variables.md#robinhood-execution-gateway) |
| Connection health | Implements `IBrokerageConnectionState`; new orders and replacements are refused when no cycle completed in the staleness window or the token was rejected. Cancellations are never refused | `RobinhoodBrokerageGateway.Polling.cs` |
| Restart recovery | Implements the new `IBrokerageChainOrderRecoveryGateway`, which looks orders up by the broker order identities the order manager retained (falling back to the client reference when no acknowledgement was retained) | `RobinhoodBrokerageGateway.Recovery.cs`, `src/Meridian.Execution.Sdk/IBrokerageChainOrderRecoveryGateway.cs` |
| Tests | Deterministic HTTP fixtures | `RobinhoodBrokerageGatewayPollingTests` |

Slice 3 differs from the plan below: instead of resolving by `ref_id` alone, recovery reads the
retained broker identities, because Robinhood does not link a replacement to the order it replaced.
The open questions still need a real broker session; fixture tests do not answer them. Slice 4 is
unchanged: `LiveBrokeragePortfolioSyncService` still accepts only the Alpaca gateway.

## Current state (baseline before #3896)

Verified in source on 2026-12-01:

| Area | State | Evidence |
| --- | --- | --- |
| Report publication | Call-driven only; no background reader | `_reportChannel.Writer` call sites in `RobinhoodBrokerageGateway.cs` |
| Order tracking | In-memory `_orderChains`, lost on restart | `RememberSubmission`, `ResolveOrderChainAsync` |
| Single-order read | Present for equity and option orders | `TryGetOrderAsync`, `TryGetOptionOrderAsync` |
| Fill shape | Cumulative quantity and cumulative average price | `BuildOrderReport` sets `FillPriceIsCumulativeAverage` |
| Order lookup for recovery | Not implemented; amendment recovery only | Gateway implements `IBrokerageOrderAmendmentRecoveryGateway`, not `IBrokerageOrderRecoveryGateway` |
| Connection health | Not implemented | Gateway does not implement `IBrokerageConnectionState` |
| Order manager intake | Already converts cumulative reports into deduplicated increments | `OrderFillProcessor` |
| Live portfolio synchronization | Alpaca only, by explicit gateway id check | `LiveBrokeragePortfolioSyncService` |

Two consequences follow from the table:

- The order manager needs no change to consume polled reports. A poll that publishes a cumulative
  snapshot report whenever an order's state or filled quantity changes fits the existing intake.
- Fill detection alone does not make Robinhood routable in the hosted workstation. The hosted live
  composition blocks orders until live portfolio synchronization succeeds, and that service
  refuses any gateway other than Alpaca. That is a separate gap (slice 4).

## Slices

Each slice is its own PR and is independently mergeable. Slices 1 to 3 are the fill-detection
work; slice 4 is listed so the remaining distance to hosted routing is not hidden.

### Slice 1: working-order poll

- Add a background loop to the gateway, started by `ConnectAsync` and stopped by `DisconnectAsync`
  and `DisposeAsync`, that re-reads every non-terminal order chain on an interval.
- Publish a report only when the observed status or cumulative filled quantity differs from the
  chain's last snapshot, using the existing `MergeObservation` and `BuildOrderReport` so prior
  chain fills and cumulative average price stay correct across replacements.
- Take each chain's `OperationGate` for the read-compare-publish step so a poll cannot interleave
  with a cancel or replacement in flight on the same chain.
- Stop polling a chain once it is terminal and its final snapshot has been published.
- Make the interval and a per-cycle request ceiling configurable, with backoff on `429` and `5xx`
  responses. The loop must honor the gateway's cancellation token.

Tests (`RobinhoodBrokerageGatewayTests`): a resting order that later partially fills and then
fills produces one report per change and none while unchanged; a fill observed during a cancel in
flight is reported once; a terminal chain is no longer requested; throttling backs off without
publishing; option orders take the same path.

### Slice 2: health and fail-closed submission

- Implement `IBrokerageConnectionState`. `IsExecutionStreamHealthy` is true only while the most
  recent poll cycle completed within a configured staleness window; a `401`, repeated failures, or
  a stalled loop make it false with a retained reason.
- Increment `ConnectionGeneration` on every successful `ConnectAsync`.
- Refuse `SubmitOrderAsync` and replacements while unhealthy, matching the Alpaca gateway, so an
  order is never accepted when its fills cannot be observed.
- Surface an expired or revoked access token as an explicit unhealthy reason. Token refresh is out
  of scope; the gateway reads a static `ROBINHOOD_ACCESS_TOKEN`.

Tests: submission is refused after a failed poll cycle and allowed after recovery; an unauthorized
poll response marks the gateway unhealthy and names the cause; the generation changes on reconnect.

### Slice 3: restart recovery

- Implement `IBrokerageOrderRecoveryGateway.GetOrderForRecoveryAsync` by resolving the retained
  client order id through the order's `ref_id`, returning the cumulative report, and re-seeding the
  order chain so the poll resumes for a still-working order.
- A lookup that cannot establish the order returns null (unresolved), never a synthetic terminal
  state, as the contract requires.
- Decide whether lookup is by a filtered order list or by a retained broker id. This depends on
  what the unofficial API reliably supports and must be settled against a real session first (see
  open questions).

Tests: after a simulated restart, a retained working order is recovered, polled, and its later
fill reported once; a filled-while-down order returns its full cumulative fill; an unknown
reference returns null and installs no chain.

### Slice 4: hosted routing prerequisites (separate decision)

Not part of fill detection. Listed because slices 1 to 3 do not by themselves let the hosted
workstation route a Robinhood order:

- `LiveBrokeragePortfolioSyncService` accepts only the Alpaca gateway and validates Alpaca
  provider identity. Robinhood needs either its own complete portfolio evidence on the gateway
  (`IBrokeragePortfolioSync` with account, positions, open orders, cash and buying power) or an
  explicit decision that Robinhood stays read-only.
- The retained broker-session evidence for the Robinhood row (`auth-session`,
  `order-submit-cancel`, `throttling-reconnect`) has to be regenerated; the earlier packet is not
  in the repository.

## Out of scope

- OAuth or token refresh for the execution gateway.
- Short selling, extended hours, and in-place modification, which the gateway already declines.
- Routing to two brokers from one host.

## Open questions

These need a real Robinhood session to answer and should be settled before slice 1 is sized:

1. Whether the order list endpoint filters reliably by update time or by `ref_id`, or whether each
   working order must be read individually. This sets the request cost per poll cycle.
2. What request rate the account tolerates before throttling, which bounds the poll interval and
   therefore the worst-case delay between a fill and its report.
3. Whether per-execution detail is available for equity orders. If only the cumulative average is
   exposed, a multi-price fill is booked at its average, not at exact per-fill economics, and that
   limit should be stated in the provider validation matrix.

## Risks

- **Fill latency.** A polled fill is reported up to one interval late. Strategies and risk limits
  that assume stream-speed fills must not be promoted on this gateway without that being accepted.
- **Unofficial API.** Endpoints can change or be withdrawn without notice, and automated order
  flow may conflict with the broker's terms for the account. No slice here changes that.
- **Deterministic fixtures are not broker evidence.** Passing fixture tests shows the loop's logic,
  not Robinhood's behavior.
