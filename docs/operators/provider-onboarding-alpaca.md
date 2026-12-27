# Provider Onboarding: Alpaca

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-11-24

This is the canonical operator procedure lane for configuring and validating Alpaca provider onboarding in Meridian.

## Scope

- credential setup and storage,
- paper-first validation,
- feed selection and reconciliation impact,
- review-only corporate-action reference data,
- operator-level validation handoff and rollback behavior.

## Quick operator flow

1. Create paper account and API credentials in the Alpaca dashboard.
2. Save credentials with the `paper` environment in the provider credential store, or use the local development fallback below.
3. Complete the persistence and authentication prerequisites, then start Meridian in workstation mode.
4. Confirm effective configuration and provider status.
5. Run the provider validation packet check before changing the approved trading environment or market-data feed.

## Prerequisites

- Active Alpaca account (paper for development).
- Paper-account credentials available from the approved secret store.
- A completed [local setup](../start/README.md#first-local-setup), an explicit
  [persistence profile](../reference/environment-variables.md#database-persistence), and an operator
  account with the configuration/provider/workstation permissions needed for this check.
- Windows local workstation with PowerShell 7; run source commands from the repository root. These commands are for a source
  checkout. Installed releases use the [installer and lifecycle supervisor](browser-workstation-installer.md).
- The intended host URL, data root, and account identity. The examples use `http://localhost:8080`.

## Configuration

For installed or customer deployments, use **Settings → Alpaca provider setup** to save the paper
credentials in Meridian's encrypted credential store and verify the account. Environment fallback
is disabled by default in packaged/customer builds. A stored credential record has its own trading
environment; changing shell variables does not replace that record.

For a source checkout using the Development/Test credential fallback, load `ALPACA_KEY_ID` and
`ALPACA_SECRET_KEY` into the host process environment from your secret store. Do not paste secret
values into this document or shell history. In **terminal 1**, select both the trading environment
and market-data settings explicitly:

```powershell
$env:ALPACA_TRADING_ENVIRONMENT = "paper"
$env:MDC_ALPACA_SANDBOX = "true"
$env:MDC_ALPACA_FEED = "iex"
```

`ALPACA_TRADING_ENVIRONMENT` selects the environment for Trading API credentials. It governs every
Trading API surface, not only orders: asset search and option contract discovery are sent to the
paper or live Trading API host of the selected credentials, because a paper key pair is refused by
the live host and the reverse. A stored credential record's own
environment takes precedence over the variable. When neither names an environment, order routing
defaults to paper, while those reference lookups keep the live host they always used unless the
key ID is a paper key (`PK…`); set the variable to make every surface agree. The separate
`MDC_ALPACA_SANDBOX` override sets `Alpaca:UseSandbox` for the configured market-data client.

The Alpaca provider module follows the same rule. Its setup probe and the brokerage gateway it
registers use one key pair (the module's, otherwise the environment's) and one Trading API
environment taken from `ALPACA_TRADING_ENVIRONMENT`, so the probe checks the account the gateway
will trade in. The module's `useSandbox` setting selects the market-data stream sandbox only; it
no longer moves the probe to a different environment from the gateway.
`ALPACA_PAPER` is not recognized. See the [environment reference](../reference/environment-variables.md#alpaca-provider)
for exact names, defaults, and credential precedence.

Recommended defaults:

- Start with the `paper` trading environment and `Alpaca:UseSandbox=true`.
- Begin with `Alpaca:Feed=iex` for verification.
- Only change to `sip` when the account has the required entitlement and packet/reconciliation
  checks pass. Feed selection and live trading approval are separate decisions.
- If this host should collect Alpaca streams, select `DataSource=Alpaca` in the applicable runtime
  configuration. Saving credentials alone does not switch an existing collector's provider.

## Mandatory validation sequence

1. In terminal 1, follow the [preflight startup sequence](preflight-checklist.md#mandatory-command-set)
   with the configured persistence, credentials, and Alpaca settings. Leave the host running.
2. In **terminal 2**, follow [authenticated evidence collection](preflight-checklist.md#authenticated-evidence-collection)
   to create `$operatorSession` and `$meridianBaseUrl`, then inspect the effective settings:

   ```powershell
   $effectiveConfig = Invoke-RestMethod "$meridianBaseUrl/api/config/effective" -WebSession $operatorSession
   $effectiveConfig.entries | Where-Object { $_.key -like 'alpaca.*' }
   Invoke-RestMethod "$meridianBaseUrl/api/workstation/operator/inbox" -WebSession $operatorSession
   ```

3. Use the provider setup screen's **Verify** action for the saved paper account. Account verification
   makes a provider request; it is separate from a configuration-only check and does not authorize orders.

## Expected result

- Effective configuration reports `alpaca.useSandbox=True` and `alpaca.feed=iex`; key material is
  masked. Confirm the credential source and paper-account identity in the provider verification result.
- Confirm provider readiness rows are non-blocking for required workflow.
- Confirm no active critical break introduced by feed mode.

## Account portfolio recovery

The Trading workspace's **Brokerage recovery** panel uses the active Alpaca execution gateway
and the selected account's retained brokerage link. Configure a paper execution gateway, link the
local account to its discovered Alpaca account, and choose **Synchronize and reconcile**. This
requires account-scoped trade-write permission. The command reads broker state and recovers
retained executions; it does not submit replacement orders or resume strategy runs.

The panel shows connection health, latest attempt and successful synchronization, broker cash,
buying power, currency, completeness, affected runs, and retained-local versus broker discrepancies.
Evidence expires after 30 seconds. Disconnects, credential/environment changes, order changes,
fills and process restarts revoke readiness. Incomplete or inconsistent evidence remains blocked.
The current execution portfolio lane supports Alpaca USD equities and standard US equity options;
unsupported assets or missing provider fields block rather than supply guessed exposure.

When the panel reports that retained orders still require broker recovery, **Orders awaiting
broker evidence** lists each one: its local and broker order identity (or that no acknowledgement
was retained), the question still open (submission, cancel or replace not confirmed, a working
order not verified since it was retained, or an order finished here that the broker has not
confirmed), the fill already booked here, and the last known quantity less that fill. Those figures are the last state this host processed, not the broker's. The list is a
read: it does not resolve an order, release its reserved quantity or send anything. Synchronize
and reconcile asks the broker about each order; until it answers, the order is not sent again. If
the order book cannot be read the panel says so instead of showing an empty list.

Broker dispatch identities and processed order watermarks are retained under the configured data
root's `execution` directory and bound to the verified broker account/environment. Keep these files
with the durable execution inbox. Do not delete them to clear a blocked order or share a data root
between concurrently running execution hosts. Account/environment mismatch fails closed.

### When the broker never received the order

A timeout, a server error (`5xx`) or a conflict answer (`409`) does not say whether the broker has the
order, so Meridian keeps it as unconfirmed. This applies to Alpaca and Robinhood. Until the order is
confirmed, **new orders for that fund account stay refused, including orders that would close a
position**. If the broker never received it, there is nothing to confirm. Meridian has no action yet
that records "confirmed not at the broker". Cancelling the unconfirmed order in Meridian or restarting
the host does not clear it.

At either broker, do not send the order again. Look for it on the broker's own site or app, by symbol,
side, quantity and time. What you can do next depends on the broker.

**Alpaca**

1. If the order is there, choose **Synchronize and reconcile**. Meridian picks the order up and the
   block clears once everything else agrees.
2. If it is not there, wait a few minutes and synchronize again, because a broker's order list can lag.
3. If it is still missing, the account stays blocked in Meridian.

**Robinhood**

**Synchronize and reconcile** works only for Alpaca and fails for Robinhood. Meridian cannot recover the
order, even when Robinhood has it, and the account stays blocked either way. If the order is there, it can
still fill: watch it, or cancel it, directly at Robinhood.

**While the account is blocked**, at either broker:

- You can still cancel its other working orders in Meridian. Place any urgent order, such as closing a
  position, directly with the broker.
- Keep a record of what the broker showed and when. Do not edit or delete the files under `execution`:
  that also removes the protection against sending other orders twice.

Run deterministic regression fixtures before using a paper account:

```bash
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter 'FullyQualifiedName~BrokerageOrderRecoveryTests|FullyQualifiedName~BrokerageExecutionReconciliationServiceTests|FullyQualifiedName~LiveBrokeragePortfolioSyncServiceTests|FullyQualifiedName~AlpacaBrokerageGatewayTests|FullyQualifiedName~AlpacaStreamedFillLoopTests|FullyQualifiedName~TradingBrokerageRecoveryEndpointTests'
```

Run the opt-in [paper portfolio sandbox check](../testing/alpaca-paper-portfolio-sandbox.md)
for real broker account, holdings, reconciliation, and risk evidence. The same page describes the
separate opt-in order check, which submits, replaces, cancels and fills real paper orders through
the gateway, and the governed order-path check, which automates steps 2 to 5 below for one-share
orders through the order manager (a lost acknowledgement, exactly-one-submission recovery, a fill,
and a restart over the same recovery journal). The order manager classifies every Alpaca route,
paper included, as live routing, so a paper order needs the same brokerage configuration, run id
and readiness approval as a live one. For external paper-sandbox execution acceptance, retain
sanitized account and client-order evidence:

1. Confirm the endpoint is `paper-api.alpaca.markets`, verify the account, synchronize, and compare
   holdings, cash, equity, buying power and USD currency to Alpaca's account and positions responses.
2. Submit a uniquely identified paper order through the governed execution path. Interrupt the
   connection after acceptance and verify that the same client ID remains retained and trading blocks.
3. Reconnect and synchronize. Verify authoritative lookup recovers the original broker order with
   exactly one submission. Repeat for a partial fill followed by a late fill; compare cumulative
   quantity and cash/exposure, including fills at different prices.
4. Restart using the same data root. Verify recovery looks up retained identities before readiness
   and does not repeat processed fill quantities or submit duplicate orders.
5. Confirm a missing broker order, malformed/incomplete snapshot, foreign account, or unresolved
   discrepancy stays visibly blocked. Reconciliation must supply evidence before readiness clears.

Deterministic HTTP/stream fixtures and browser fixtures are separate evidence from this external
sandbox procedure. Paper fills depend on broker behavior; report any scenario not observed rather
than treating fixture success as an external-broker result. The automated order class does not
observe a partial fill, a network-level disconnect, or the trade-update stream; those remain
manual or fixture evidence. The broker's open-order list can lag a confirmed cancel by a moment,
so a synchronization immediately after a cancel may report a break that the next one clears.

## Execution host configuration (paper account)

Saving and verifying Alpaca credentials does not select Alpaca for order routing. The host keeps
its built-in paper simulator until the `Execution` section of the host configuration file names
the gateway. Merge this block into the configuration file the host is started with:

```jsonc
{
  "Execution": {
    "Brokerage": {
      "Gateway": "alpaca",
      "LiveExecutionEnabled": true,
      "ReadOnlyPhaseEnabled": true,
      "PaperTradingPhaseEnabled": true,
      "ProductionRoutingPhaseEnabled": true,
      "ReadOnlyVerificationPassed": true,   // after the paper portfolio sandbox check passes
      "PaperLifecycleTestsPassed": true,    // after the paper order checks pass
      "ReplayEvidencePassed": true,         // after the restart/recovery evidence above is retained
      "MaxOrderNotional": 500,
      "MaxPositionSize": 10,
      "MaxOpenOrders": 3,
      "BrokerFlows": {
        "alpaca": {
          "ReadOnlyDataEnabled": true,
          "PaperOrderFlowEnabled": true,
          "ProductionOrderRoutingEnabled": true
        }
      }
    },
    "LiveTradingEngine": {
      "Enabled": true,
      "AllowLiveRuns": true,
      "DefaultSymbols": [ "SPY" ]
    }
  }
}
```

Read this block with the following in mind:

- **The file is the only source for `Execution:Brokerage`.** The host binds this section from the
  base configuration file. An `appsettings.{MDC_ENVIRONMENT}.json` overlay and `Execution__…`
  environment variables do not change it (see the
  [known exception](../reference/environment-variables.md#precedence-order)), and the host
  must be restarted after an edit.
- **These flags are needed for the paper account too.** Every Alpaca route is classified as live
  routing, so `LiveExecutionEnabled`, `ProductionOrderRoutingEnabled` and `AllowLiveRuns` gate
  paper orders as well. Which account receives the orders is decided only by the credential
  record's environment or `ALPACA_TRADING_ENVIRONMENT`. Confirm it reads `paper` before starting
  the host with this block, and treat any change of that value as the move to real money.
- **The three `…Passed` flags are operator attestations.** Nothing sets them automatically. Set
  each one only after the named check has passed against the account you are about to route to.
- **The limits are starting values.** `MaxOrderNotional`, `MaxPositionSize` and `MaxOpenOrders`
  are pre-trade checks; zero means unlimited. Keep them small until a strategy has completed a
  supervised session.
- **Account entitlements are checked before every order.** The `AccountEntitlement` risk rule
  refuses a short sale, an option order, or a buy larger than settled cash unless the latest
  synchronized account snapshot shows the account may place it: a margin regime (Reg T or
  portfolio margin) and `shorting_enabled` for shorts, the effective options level for options
  (the lower of `options_approved_level` and `options_trading_level`; 1 for any option, 2 to buy
  to open or for a buy with no stated intent, 3 for multi-leg), and a margin regime for buys above
  settled cash. A cash account is never entitled to short or borrow. When the broker did not
  report a permission, or the snapshot is stale, the order is refused on a live account and only
  warned on a paper account. Every refusal cites the snapshot time; run brokerage sync to refresh it.
- **Disabling the connection stops new orders.** Working orders can still be cancelled. See
  [Turning a connection off](provider-credentials.md#turning-a-connection-off).
- **An order refused before it is sent is a plain rejection.** If the gateway is disconnected, its
  order-update stream is unhealthy or it cannot express the order, the order is rejected and needs no
  recovery. Only an order whose request may have reached Alpaca waits for broker evidence.
- **Orders outside the gateway's declared terms are refused before dispatch.** An order whose
  type, time in force, extended-hours session or fractional quantity the gateway does not declare
  is not sent; a term that cannot be assessed from what is known is reported as not assessed, never
  refused on a guess. The order preview and ticket show the accepted terms, and
  `GET /api/execution/order-terms` returns them ([API reference](../reference/api-reference.md)).
  Short-sale declarations are not compared here; the entitlement rule above governs shorts.
- **Validation artifacts are still required.** With the default
  `ValidationGates:RequireValidationArtifactsForOrderPlacement=true`, orders are refused until
  `artifacts/provider-validation/_automation/current/wave1-validation-summary.json` and
  `dk1-operator-signoff.json` exist relative to the host's working directory. Produce them with
  `scripts/dev/run-wave1-provider-validation.ps1` and `scripts/dev/prepare-dk1-operator-signoff.ps1`.
- **Do not enable canonical fill accounting with this gateway.** The host refuses to start when
  `Execution:TradeFillLedgerPosting:CanonicalAccounting` is set and the gateway is not the built-in
  paper simulator. Leave fill posting off or use the journal-only scope, which needs the account's
  [opening lots](execution-evidence-review.md#post-broker-fills) before Alpaca fills can post.
- **One gateway per host.** `Gateway` is a single value. A second broker needs its own host process
  and its own data root.

This block makes routing possible; it does not start a strategy. A run still has to be promoted
backtest → paper → live, and the paper → live step requires the readiness evidence and an active
`AllowLivePromotion` override (see [live trading engine](../engineering/live-trading-engine.md)).

## Corporate-action reference data

The same Alpaca credentials also let Meridian fetch Market Data corporate actions through
`AlpacaCorporateActionProvider`. All 16 documented `v1/corporate-actions` families are mapped
into **review-only** staging observations with retained raw evidence and amendment lineage.

- Staged Alpaca observations never accept an event, change positions, post journals, or resolve a
  successor security on their own, and agreement with other providers does not promote them.
- A completed fetch describes the explicit process-date query only. An empty result means no
  matching records were returned, not that the security had no corporate actions.
- Pagination failures, repeated tokens, malformed or out-of-window process dates, and conflicting
  revisions of one native event fail the fetch closed; keep the coverage outcome as a blocker
  instead of treating partial results as complete.
- Absence from a later REST response is not cancellation proof. The REST adapter does not consume
  Alpaca's corporate-action event stream.

See [Alpaca corporate-action coverage and corroboration](../testing/alpaca-corporate-action-coverage.md)
for the family mapping, revision identity, and regression procedure.

## Failure and recovery

- **Startup rejects missing persistence or authentication:** follow the
  [preflight failure table](preflight-checklist.md#failure-and-recovery) before retrying.
- **Wrong environment or account:** stop provider validation, correct the saved credential record or
  local environment source, restart the source host after environment changes, and verify again.
- **Credential or entitlement rejection:** rotate the rejected credential or select an entitled feed;
  retain the sanitized failure and rerun the provider checks before promotion.
- **Readiness remains blocked:** keep the workflow in paper validation and retain the blocker in the
  operator handoff. A successful connection check alone is not promotion evidence.

## Evidence requirements

Before production promotion, require:

- `wave1-validation-summary` row for Alpaca provider,
- `dk1-operator-signoff.json` when the provider is part of release scope,
- one complete readiness packet with status timestamp and approver.

Keep evidence packets under sanitized paths used by team policy (for example: `artifacts/provider-validation/...`).

## Runbook links

- [Provider Credential Operations](./provider-credentials.md)
- [Operator Preflight Checklist](./preflight-checklist.md)
- [Provider Integration Status](../reference/provider-integration-status.md)
- [Provider Validation Matrix](../reference/provider-validation-matrix.md)
- [Provider Validation Evidence Schema](../reference/provider-validation-evidence-schema.md)
- [Alpaca Corporate-Action Coverage](../testing/alpaca-corporate-action-coverage.md)

## Source and archive

- Legacy source archived at [archive/docs/providers/alpaca-setup.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/alpaca-setup.md)
