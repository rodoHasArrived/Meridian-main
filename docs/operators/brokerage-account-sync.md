# Brokerage and Bank Account Sync

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-13

Use this guide to connect a broker or bank account, attach it to a Meridian fund account, pull its
positions, cash and activity, and judge whether the result is current. It also explains what the
synchronized data can and cannot be used for. Each provider has its own setup guide; this page
links to them and does not repeat their procedures.

## Purpose and scope

Brokerage sync is a **read-only, operator-triggered** pull of broker-reported state into a retained
workstation projection. It does not place orders, move money, post ledger journals, or decide
whether an account is ready for live trading. Execution readiness uses separate, short-lived
evidence. See [What the synchronized data establishes](#what-the-synchronized-data-establishes).

```mermaid
flowchart LR
    C["1 · Connect<br/>provider credentials"] --> L["2 · Link<br/>broker account → fund account"]
    L --> R["3 · Run sync<br/>snapshot · projection · history"]
    R --> S["4 · Read status<br/>Healthy · Stale · Degraded · Failed"]
    S --> X["5 · Compare with the ledger<br/>reconcile-ledger"]
```

The diagram shows the order of operations. Each step has its own permission, and a later step
never repairs an earlier one.

## Which providers can sync

| Provider | Account list, positions and cash | Activity | Notes |
| --- | --- | --- | --- |
| Alpaca | Yes | Yes | Default sync provider. Connections are paper unless live is chosen explicitly. See [Alpaca onboarding](provider-onboarding-alpaca.md). |
| Interactive Brokers (`ib`, `ibkr`) | Only in builds compiled with the vendor SDK | Orders and fills; no cash transactions | Without the SDK build, account, position and open-order requests fail with a guidance message and health reports unhealthy. See [Interactive Brokers onboarding](provider-onboarding-interactive-brokers.md). |
| Robinhood | Yes, read-only | Yes | Uses an authorization-code connection. It does not call trading endpoints or store passwords. |
| FIX drop copy | Account list only | Yes | Activity source. It provides no portfolio snapshot. |
| Plaid (banks and investment accounts) | Through its own sync, not the brokerage sync | Balances and transactions | Investment sync is on by default, and each sync request asks for it unless it sets `syncInvestments` to `false`. Turn it off for the host with `Plaid:DisableInvestments` or `PLAID_DISABLE_INVESTMENTS`. Holdings are counted, not kept: see [Plaid investment holdings](plaid-provider-operations.md#investment-holdings). |

Interfaces: `IBrokerageAccountCatalog`, `IBrokeragePortfolioSync` and `IBrokerageActivitySync` in
`src/Meridian.Execution.Sdk/IBrokerageAccountSync.cs`. Registrations are in
`src/Meridian/HostedBrokerageGatewayServiceCollectionExtensions.cs`. A registered adapter has
passed only its source tests. Use the [Provider Validation Matrix](../reference/provider-validation-matrix.md)
to see which rows are synthetic-verified and which have recorded live evidence.

## Prerequisites

- A host running in workstation mode with an authenticated operator. See [Operator Preflight](preflight-checklist.md).
- Credentials stored as described in [Provider Credential Operations](provider-credentials.md).
  Never put credentials in `appsettings.json`, issues or screenshots.
- An existing fund account in the active tenant and company scope.
- Permissions:
  - `ManageCredentials` to connect or revoke a brokerage connection.
  - `ViewTrades` to read sync status, positions and activity.
  - `ExecuteTrades` or `ManageOrders`, scoped to the fund account, to link an account or run a sync.
  - `AdminMaintenance` or `ManageDirectLending` for the fund-account management routes.

## Procedure

### 1. Connect the provider

In the browser workstation, open **Settings → Providers**. The Alpaca and Robinhood sections
connect a brokerage. For a bank or investment account through Plaid, open **Data → Providers**
and use the Plaid setup dialog to search for the institution and create a link token.

Equivalent routes:

| Method | Route | Use |
| --- | --- | --- |
| `POST` | `/api/brokerage-connections/alpaca/connect` | Create or verify an Alpaca connection. Needs `ManageCredentials` and a resolvable operator. |
| `GET` | `/api/brokerage-connections/alpaca/status` | Connection status. Without `connectionId`, it reads the tenant's single owned paper connection. |
| `POST` | `/api/brokerage-connections/robinhood/connect` | Start the Robinhood authorization flow. |
| `POST` | `/api/plaid/link-token` | Create a Plaid Link token. |
| `POST` | `/api/plaid/public-token/exchange` | Exchange the token Plaid Link returns. |

**Checkpoint.** The connection status reports the expected environment (paper or live) and the
verified broker account. A connection whose environment or verified account does not match is
refused with `400`. An unknown connection, another tenant's connection, or one for a different
provider is refused with `403`, and these cases look the same to the caller.

### 2. Link the broker account to a fund account

List the broker accounts that this connection can see, then link one to a fund account.

| Method | Route | Use |
| --- | --- | --- |
| `GET` | `/api/fund-accounts/brokerage-sync/accounts` | Broker accounts in scope. Only `AdminMaintenance` sees accounts that are not linked yet. |
| `POST` | `/api/fund-accounts/{accountId}/brokerage-sync/link` | Link one broker account. Returns `201` with the link. |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/link/history` | Prior links for the fund account. |

An invalid fund account or broker account returns `400` with "Fund account or brokerage account
link is invalid." The browser workstation shows link status under **Portfolio → Brokerage sync**.
It does not create links yet, so link and run through the API, or use the **Brokerage recovery**
panel described in [Alpaca account portfolio recovery](provider-onboarding-alpaca.md#account-portfolio-recovery).

The WPF desktop workstation shows sync health for the selected account on **Portfolio → Fund
accounts**: `Healthy`, `Stale`, `Degraded`, `Failed` or `Unlinked`. A failed, stale or unlinked
account replaces the page's next-action prompt with a sync gap. The desktop reads status from the
in-process `BrokeragePortfolioSyncService` and has no link or run command, so link and sync
through the API in both clients.

### 3. Run a sync

| Method | Route | Use |
| --- | --- | --- |
| `POST` | `/api/fund-accounts/{accountId}/brokerage-sync/run` | Pull a snapshot now. |
| `POST` | `/api/plaid/items/{itemId}/sync` | Sync a Plaid item. |

A brokerage run answers with the sync status even when the provider read fails. **Read the
`health` field and warnings, not the HTTP status.** A run:

- retains the raw snapshot with its scope;
- rebuilds the projection, and carries the last good state forward if the portfolio or activity read failed;
- appends activity history and captures accounting position history;
- records a cash balance snapshot only from a balance fetched in this attempt, with source
  `brokerage-sync:{provider}:disjoint-components-v2` and the external account as its reference.
  An identical snapshot on the same day is skipped.

A Plaid sync refuses an item that is not linked, belongs to another identity, is in a different
environment from the credentials, or has expired consent. Provider or parse failures return `502`.

### 4. Read the result

| Method | Route | Returns |
| --- | --- | --- |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/status` | Health, last attempt and last success, `isStale`, warnings |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/positions` | Broker-reported positions |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/activity` | Orders, fills and cash activity (`404` until a projection exists) |
| `GET` | `/api/portfolio/broker-reported-accounts` | What each linked broker last reported, from retained views. No broker is contacted. |

### In the desktop app

The Windows workstation shows sync results but cannot connect, link or sync an account. Do those
steps in the browser or through the API.

| Task | Desktop location |
| --- | --- |
| Sync health and staleness | **Portfolio › Fund › Fund accounts** shows it in the account briefing. **Trading › Trading Workspace** and **Strategy › Launchpad › Operator readiness** show a brokerage sync attention item. |
| Positions for an account | **Portfolio › Accounts › Account portfolio**. It reads the execution account snapshot, not the brokerage-sync positions route. |
| Connect, link or run a sync | Not available in the desktop app. |
| Plaid | Not available in the desktop app, apart from Plaid credentials under **Settings › Preferences › Credential management**. |

## Expected results

| Health | Meaning | Next action |
| --- | --- | --- |
| `Unlinked` | No broker account is linked to this fund account. | Complete step 2. |
| `Healthy` | The last successful sync is less than 30 minutes old. | None. |
| `Stale` | The last success is older than 30 minutes (`BrokeragePortfolioSyncOptions.StaleAfter`). `isStale` is true and the warning "Brokerage sync is stale." is present. | Run the sync again. |
| `Degraded` | The snapshot was retained but a later step, such as accounting capture, failed. | Read the warning and rerun. Do not rely on the position history for this attempt. |
| `Failed` | No adapter is registered, credentials are missing, or the provider read failed. | Fix the provider setup. A failed status stays failed rather than becoming stale. |

When health is not `Healthy`, the operator inbox raises a **Brokerage sync attention** item for
the fund account. It is critical when the sync failed and a warning otherwise. Its action opens
the provider setup in Settings.

A broker timestamp more than five minutes in the future marks the snapshot amounts `blocked`, not
`current`.

## What the synchronized data establishes

- **Broker-reported state at a point in time.** Positions and cash are what the broker reported
  at the snapshot time, with their provenance. They are not ledger balances.
- **Not ledger postings.** Sync never posts journals. To compare broker state with the books, run
  `POST /api/fund-accounts/{accountId}/brokerage-sync/reconcile-ledger` and read the latest result
  from `GET /api/fund-accounts/{accountId}/brokerage-sync/reconciliation/latest`. The request
  cannot carry its own sign-off: `SignedOffBreakKeys` or `SignedOffBy` in the body returns `400`.
  Work breaks through [Reconciliation Operations](reconciliation-operations.md).
- **Not execution authority.** Live order readiness uses separate evidence that expires after 30
  seconds and is revoked by disconnects, credential changes, fills and restarts. A cached sync
  snapshot is never restored as trading authority. See
  [Alpaca account portfolio recovery](provider-onboarding-alpaca.md#account-portfolio-recovery).
- **Not money movement.** Plaid transfers are a separate sandbox-gated route. Production Plaid
  credentials do not approve live transfers. See [Plaid transfer guardrails](plaid-provider-operations.md#transfer-guardrails).

## Failure and recovery

| Symptom | Diagnostic | Safe next action |
| --- | --- | --- |
| `501` from a sync route | The brokerage sync service is not registered on this host. | Start the host in workstation mode with persistence. See [Operator Preflight](preflight-checklist.md). |
| `403` on link or run | The operator lacks account-scoped `ExecuteTrades` or `ManageOrders`, or the fund account is outside the active scope. | Fix the role or scope. Do not widen it to `AdminMaintenance` to work around this. |
| `Failed` with "Provider credentials are missing or no brokerage sync adapter is registered" | The provider is not configured, or Interactive Brokers was built without the vendor SDK. | Follow the provider's onboarding guide, then rerun. |
| `Stale` | No successful run in the last 30 minutes. | Rerun. If runs keep failing, check `--test-connectivity` and the provider's status. |
| Interactive Brokers cash looks incomplete | IB activity sync returns no cash transactions. | Use statements (Flex Web Service) for cash. See [Interactive Brokers onboarding](provider-onboarding-interactive-brokers.md). |

## Evidence and handoff

Keep the fund account ID, the run's status response, and the reconciliation detail ID. Remove
external account numbers before attaching anything to an issue or pull request. A successful sync
is not provider certification. Record live provider evidence in the
[Provider Validation Matrix](../reference/provider-validation-matrix.md) through its own process.

## Related references

- Source: `src/Meridian.Ui.Shared/Services/BrokeragePortfolioSyncService.cs`,
  `src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs`,
  `src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs`,
  `src/Meridian.Ui.Shared/Endpoints/PlaidEndpoints.cs`.
- [API Reference](../reference/api-reference.md) for the full route list.
- [Execution Evidence Review](execution-evidence-review.md) for orders and fills placed through Meridian.
