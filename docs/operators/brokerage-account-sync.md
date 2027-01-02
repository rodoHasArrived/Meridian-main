# Brokerage and Bank Account Sync

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28

Use this guide to connect a broker or bank account, attach it to a Meridian fund account, pull its
positions, cash and activity, and judge whether the result is current. It also explains what the
synchronized data can and cannot be used for. Each provider has its own setup guide; this page
links to them and does not repeat their procedures.

To check provider access without saving a report, use the [opt-in account read](verify-financial-connections.md).

## Purpose and scope

Brokerage sync reads account reports from a broker and retains a **read-only** view in the
workstation. A refresh cannot place orders, move money, post ledger journals or decide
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
| SnapTrade (`snaptrade`) | [Read-only comparison](#read-only-brokerage-comparisons) | Unavailable | Investment accounts with OAuth read access. |
| Charles Schwab (`schwab`) | [Read-only comparison](#read-only-brokerage-comparisons) | Unavailable | One confirmed USD account with externally managed OAuth access. |
| IBKR Client Portal (`ibkr-web`) | [Read-only comparison](#read-only-brokerage-comparisons) | Unavailable | Host-assigned local HTTPS gateway. Separate from TWS. |
| FIX drop copy | Account list only | Orders and fills only | Activity source. It provides no portfolio snapshot. |
| Plaid bank accounts | [Bank sync](plaid-provider-operations.md#sync-procedure) reads deposit balances | Bank transactions | Bank sync skips investments. A new item needs an approved bank mapping before sync. |
| Plaid investment accounts | [Holdings review](plaid-provider-operations.md#investment-holdings) for one separately mapped account | No investment transactions | Confirm each read to retain the latest snapshot for comparison. It stays out of portfolio totals. |

Interfaces: `IBrokerageAccountCatalog`, `IBrokeragePortfolioSync` and `IBrokerageActivitySync` in
`src/Meridian.Execution.Sdk/IBrokerageAccountSync.cs`. Registrations are in
`src/Meridian/HostedBrokerageGatewayServiceCollectionExtensions.cs`. A registered adapter has
passed only its source tests. Use the [Provider Validation Matrix](../reference/provider-validation-matrix.md)
to see which rows are synthetic-verified and which have recorded live evidence.

### Read-only brokerage comparisons

**Evidence scope.** These readers have tests with synthetic HTTP responses. An authenticated account at the provider has not been verified. They are optional and require no changes to existing Alpaca or TWS connections.

Use a comparison to inspect balances and equity positions at one account. The reader issues GET requests for accounts, balances and positions only. It supplies no activity, entitlements, order gateway, transfers or journal entries. Meridian keeps these figures out of household totals and balance history until you [accept one read](#accept-a-read-only-balance), and always out of collateral, onboarding balances and trading readiness. The dates, identifiers and amounts in a retained comparison are sensitive account data. Apply your usual access and retention rules to the sync directory.

#### Choose a source

| Provider | Account identity and access | Limits of this reader |
| --- | --- | --- |
| [SnapTrade](https://docs.snaptrade.com/docs/oauth-apps) | Use the UUID of an open, non-paper investment account and an OAuth access token obtained outside Meridian with the `read` scope. Do not request `trade`. | The login can return multiple accounts. Only accounts selected and enabled on this connection can sync. Holdings must be stocks or ETFs without granted units. The single-currency balance and holdings responses must carry source dates. |
| [Charles Schwab](https://developer.schwab.com/products/trader-api--individual) | Use the account number and an externally issued Trader API access token. Confirm the account is denominated in US dollars before entering `USD` in **Confirmed account currency**. | One cash or margin account per connection. The reader resolves the provider's account hash and verifies the returned number. Only equities are supported. A daily change cannot establish open profit or loss. |
| [IBKR Client Portal](https://interactivebrokers.com/docs/web-api/api-reference/trading/trading-portfolio/get-all-accounts) | Use the assigned account ID. The host administrator must set the gateway assignment below. Sign in through the local gateway, including any additional checks required by IBKR. No password, token or browser cookie is entered in Meridian. | One gateway account per host. Stock positions must use the account currency. The consolidated BASE ledger supplies cash and net liquidation value. The reader rejects demo and unsupported account types. It cannot establish production trading access. |

An authorized operator links the comparison to a fund account under the current tenant and company. That scope stays on the link and its reports. Visibility of a local account alone does not give access to another company's comparison. A failed first read shows an error without a balance or date. Later failures preserve the last successful observation and its original date.

The comparison date for SnapTrade uses the earlier of the balance and position reports. For IBKR the oldest available ledger or position timestamp limits freshness. Schwab uses the read time. A read time never guarantees a real-time price.

For OAuth readers Meridian accepts only an access token. Keep client secrets, refresh tokens, authorization codes and passwords out of this form. Arrange consent and token renewal with the issuer. The reader cannot determine every privilege attached to an opaque token. Limit the upstream grant and use a trusted host.

#### Set up and verify

1. Open **Settings → Provider Connections → Your connections → + Connect** and choose a provider under **Broker comparison · read only**. You can also use `/settings/providers/snaptrade/setup`, `/settings/providers/schwab/setup` or `/settings/providers/ibkr-web/setup`.
2. Create an owned connection with a unique identifier, display name and the exact provider account identity. The server takes the tenant from your session. The environment is fixed to `live` for the OAuth readers and `gateway` for Client Portal. There is no host-wide credential fallback or migration.
3. Select that connection. For OAuth, choose **Edit**, enter the fields above, acknowledge the live credential change and save. For IBKR, complete the host assignment and gateway sign-in. Select **Re-verify**. This checks only that the account can be found. It does not check position coverage. A gateway check applies to the current session.
4. For SnapTrade, use **Accounts behind this login** to review the other accounts. Enable only those you intend to read. Discovery still needs the original account. A change to account selection or login during a read can invalidate the response.
5. Open **Portfolio → Brokerage sync → Link a broker account**. Choose the broker account and a distinct fund account for the comparison, then review the link before running the sync. Replacing a link changes the active account and its history. Keep existing operational links intact.
6. Use **Review comparison positions** on the result. Verify the source account, currency, quantities, date, and warnings. A provider-reported zero is distinct from an unavailable amount. A stale comparison stays stale after a new pull of the same old evidence.

#### Accept a read-only balance

Accepting makes one read the account's balance for its date, so it counts in **Portfolio → Family office**.

1. Sync the account, then select it in **Portfolio → Brokerage sync** and choose **Review this balance**.
2. Compare cash, positions and total with the provider's own page. Read the cautions, and the change to the current balance.
3. Choose **Accept this balance**. If a newer read or balance arrived meanwhile, review again.

Each read is accepted separately. A later sync does not change the total until you accept that read too, and
an accepted balance is marked out of date after 2 days. The review records nothing.

| Refusal | What to do |
| --- | --- |
| The read describes a day more than 2 days ago | Sync again. If the date stays the same, the provider has no newer data; import a statement instead. |
| Cash, total or currency was not reported | Import a statement instead. Missing amounts are never treated as zero. |
| The balance is in another currency | Link the provider account to a fund account in that currency. |
| The retained read could not be verified | Sync again. The stored read is missing or was altered. |

Accepting a balance from an account you linked yourself is labeled self-attested and not independently
reviewed. It changes no tax lot, journal or accounting period. These connections report no deposits, so
returns are not measured for the account, and the household return is withheld while it is counted.

GET and POST on `/api/fund-accounts/{accountId}/brokerage-sync/observed-balance` need `ViewTrades` and
account-scoped `ManageDirectLending`, or administrative authority. Accepting also needs a named session.

#### Assign the IBKR gateway

The **host administrator** sets `IBClientPortal` in the host configuration after creating the connection. Only the local HTTPS endpoint below is supported. Install a certificate that this host trusts for `localhost`. Keep certificate verification enabled. The workstation configuration editor cannot assign or replace a gateway session.

An assignment reserves this gateway for comparisons. While it exists the general portfolio importer cannot list the gateway, read any account summary or use its positions for opening balances. Disable `IBClientPortal.Enabled` before removing the assignment to keep the general importer off.

```json
{
  "IBClientPortal": {
    "Enabled": true,
    "BaseUrl": "https://localhost:5000",
    "AllowSelfSignedCertificates": false,
    "AccountSyncBinding": {
      "ProviderId": "ibkr-web",
      "TenantId": "example-tenant",
      "ConnectionId": "example-comparison",
      "ExternalAccountId": "U1234567",
      "Environment": "gateway",
      "SelectionId": "example-assignment-001"
    }
  }
}
```

Replace all example identities with the exact retained values. Choose a new, unique non-secret `SelectionId` for each assignment. Reload host configuration and sign in locally. The reader requests the account list before [positions](https://interactivebrokers.com/docs/web-api/api-reference/trading/trading-portfolio/get-uncached-positions) and checks the account again on the [ledger](https://interactivebrokers.com/docs/web-api/api-reference/trading/trading-portfolio/get-portfolio-ledger). It cannot sign in, renew a session or accept an untrusted certificate on the operator's behalf.

#### Recover or disconnect

If a token expires, replace it on the exact connection and re-verify. If the gateway session ends, sign in locally and verify the assignment again. If a report is refused, check currency, timestamps, instrument coverage and account selection. An unsupported or ambiguous report cannot replace the last good holdings. Use a statement for independent review when these limits prevent a read.

To stop further reads, disable the connection and its refresh schedules. Clear a stored token and revoke the external authorization with its issuer, or remove the host assignment and end the gateway session. These actions leave prior evidence subject to its existing retention policy.

For a credential-free local check, run `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~BrokerageSnapshotReaderTests|FullyQualifiedName~HostedSnapshotBrokerageTests"`. The hosted tests use an isolated vault and simulated transport.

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
| `GET` | `/api/fund-accounts/brokerage-sync/discovery` | Check the catalogs for authorized links. Includes adapter registration, matching account counts per provider and unresolved links. |
| `POST` | `/api/fund-accounts/{accountId}/brokerage-sync/link` | Link one broker account. Returns `201` with the link. |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/link/history` | Prior links for the fund account. |

**Check broker access** on **Portfolio → Brokerage sync** requests those catalogs on demand.
Its scope spans all authorized links, including when the portfolio view is filtered. An outage,
an ambiguous or malformed response, no visible match and a missing adapter are separate outcomes.
A successful catalog read establishes only that the returned account identities matched. A
registered activity adapter may supply fills without supplying cash, as IB and FIX do.

For a credential-managed connection, first verify the selected runtime binding in Settings.
Link the same external account and environment, using the exact connection ID. For example,
a synthetic link request for an existing, applied paper binding could contain

```json
{"providerId":"alpaca","externalAccountId":"DEMO-42","connectionId":"demo-paper","environment":"paper"}
```

A successful link saves the relationship. The sync verifies the running selection separately.
Use an empty JSON object to sync that link. Supplying a different identity on the run request
cannot replace it. A pending restart, another tenant, a mismatched account or environment, or a
named connection the host cannot verify blocks the read. Check the binding and application
status. For a deliberate replacement, use the link action again and run a fresh sync.

A new explicit link starts a new activity inbox even if the provider and account number are
unchanged. The link history and prior raw snapshots remain available. A prior link's positions,
cash, cursor and account restrictions cannot seed the new link. An old link with no environment
must be linked again before syncing against an environment-aware adapter. An adapter without
environment evidence can still serve its legacy unbound workflow. A configured paper/live
binding requires evidence from the adapter. This includes a limitation for named Robinhood
bridge connections whose endpoint does not attest to an environment.

An invalid fund account or broker account returns `400` with "Fund account or brokerage account
link is invalid."

#### Link and sync in the browser

Open **Portfolio → Brokerage sync**.

1. Choose **Link a broker account**. Meridian asks each signed-in broker for its accounts, so
   nothing is listed until you choose this. A broker that does not answer is missing from the list.
2. Choose the broker account, then the fund account. The list marks each broker account **PAPER**,
   **LIVE** or **Environment unknown**. The environment comes from the account's connection and
   needs `ManageCredentials` to read. Without it, the environment stays unknown and is not guessed.
   Alpaca can identify one account by number or UUID. The link is saved under the name the connection
   uses, shown as **Saved under** when it differs from the number listed. An existing link counts as a
   link to the same account whichever of the two names it uses. If the page says the existing link
   uses another name, choose **Sync now** first, and link again only if that sync is refused.
3. Review the link. You must confirm before linking when
   - the broker account is already linked to another fund account you can see;
   - the fund account already has a link, because a new link starts a new activity history;
   - an existing link could not be checked, or the environment is unknown.
4. Choose **Link PAPER account and sync** or **Link LIVE account and sync**. Meridian saves the link
   once and runs the first sync. If the environment was unknown, or the saved link differs from what
   you reviewed, it stops after linking. Check the environment shown, then choose **Run first sync**.
5. Read the result. Broker sign-in, account access, portfolio, activity, positions and cash
   transactions are separate lines. **Not received** and **Unknown** never mean zero.

A link is never repeated automatically. If the outcome is unknown, choose **List accounts again** to
see the current link before you try again.

To refresh a linked account, select it on the same page and choose **Sync now**. A linked account
that has never synced is not in the account list yet. Choose the same two accounts in the link steps
and use **Sync now** there.

Listing unlinked accounts needs `AdminMaintenance`. Linking and syncing need `ViewTrades`,
`ExecuteTrades` or `ManageOrders` on the account, and `AdminMaintenance` or `ManageDirectLending`.
The page names the permission you lack.

The page's account list shows Alpaca by default. After linking another provider, choose
**Open this account** in the result to see its data. The **Brokerage recovery** panel in
[Alpaca account portfolio recovery](provider-onboarding-alpaca.md#account-portfolio-recovery) remains available.

The WPF desktop workstation shows sync health for the selected account on **Portfolio → Fund
accounts**: `Healthy`, `Stale`, `Degraded`, `Failed` or `Unlinked`. A failed, stale or unlinked
account replaces the page's next-action prompt with a sync gap. The desktop reads status from the
in-process `BrokeragePortfolioSyncService` and has no link or run command, so link and sync in the
browser or through the API.

### 3. Run a sync

| Method | Route | Use |
| --- | --- | --- |
| `POST` | `/api/fund-accounts/{accountId}/brokerage-sync/run` | Pull a snapshot now. |
| `POST` | `/api/plaid/items/{itemId}/sync` | Sync a Plaid item. |

In the browser, use **Sync now** as described above.

A brokerage run answers with the sync status even when the provider read fails. **Read the
`health` field and warnings, not the HTTP status.** A run:

- retains the raw snapshot with its scope;
- rebuilds the projection, and carries the last good state forward if the portfolio or activity read failed;
- appends activity history and captures accounting position history;
- records the loan figure of each new account report;
- records a shared balance only when this attempt supplied cash and equity in one recognized
  currency. Buying power cannot substitute for cash. The source is
  `brokerage-sync:{provider}:{scope}:disjoint-components-v2` with the external account as its
  reference. Legacy unbound reads omit the scope segment. An identical snapshot on the same day
  in the same scope is skipped.

A Plaid sync refuses an item that is not linked, belongs to another identity, is in a different
environment from the credentials, or has expired consent. Provider or parse failures return `502`.

Use **Filter connections by status** to isolate a reported problem when the overview
contains several statuses. Reloading shows all connections again, including new issues.

#### Schedule a daily read

Open **Settings → Providers → Your connections → Review broker links**. Match the
account, masked suffix, connection and environment. Under **Set daily time**, pick
a UTC time and choose **Save time**. Check the owner and next attempt. Saving a
change makes you the owner. **Stop daily refresh** leaves the link and its history
in place. An authorized manager can stop a schedule after its owner loses access.

Only explicitly linked, active accounts with a verified fund, tenant and company
can have a schedule. Saving requires the same account access as a manual refresh,
a current local user and permission to manage the account. Each run verifies the
owner and link again. Relinking leaves the old schedule inactive. Review the new
link and save a new time to resume.

The host checks for due reads while running. A missed time can run later that UTC
day. It never replays previous days. The host records an attempt before contacting
the provider. If completion is uncertain, check the last sync before making a
manual request. A daily read can become stale between attempts. Use the normal
refresh action when you need current evidence.

#### Check dependencies and compare terms

The last column shows which reads and schedules depend on each link. Operators
with credential access also see binding counts for the connection as a whole.
Check those bindings and other accounts on the same connection before retiring it.

Choose **Compare terms for** to check a type of order against retained broker reports.
A missing block flag, an old report, or an account whose link changed leaves a gap.
When a broker reports both options levels, the lower level applies. Closing an
option requires level one, buying to open requires level two and a spread requires
level three. A consistent report does not authorize a trade. Use order preflight
to check the actual instrument, quantity, account grants, risk and route.

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/fund-accounts/brokerage-sync/review?intent=equity` | Read visible links. Other choices are `short`, `open-option`, `close-option` and `spread`. |
| PUT | `/api/fund-accounts/{accountId}/brokerage-sync/refresh-schedule` | Supply the reviewed `linkId`, `expectedRevision` (initially null) and `utcTime` as `HH:mm` or null to stop. Reload after a conflict. |

### 4. Read the result

| Method | Route | Returns |
| --- | --- | --- |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/status` | Health, last attempt and last success, `isStale`, warnings |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/positions` | Broker-reported positions |
| `GET` | `/api/fund-accounts/{accountId}/brokerage-sync/activity` | Orders, fills and cash activity (`404` until a projection exists) |
| `GET` | `/api/portfolio/broker-reported-accounts` | What each linked broker last reported, from retained views. No broker is contacted. |
| `GET` | `/api/portfolio/broker-financing-capacity` | Each linked account's reported borrowing, cash and margin room, with borrowing totalled per environment and currency. Retained views only. |
| `GET` | `/api/portfolio/broker-account-changes` | What changed in each linked account's reported permissions, restrictions, reported figures and margin condition between retained syncs, newest first. Retained evidence only. |
| `GET` | `/api/portfolio/margin-loan-history` | The loan each linked account last reported on each recorded day. Missing days stay missing. No rate, average or total. |
| `GET` | `/api/fund-accounts/{accountId}/cash-flow` | Native amounts and retained transactions by UTC posting date. |
| `GET` | `/api/fund-accounts/{accountId}/performance` | Cash-adjusted change and labeled return conventions where comparable. |
| `GET` | `/api/fund-accounts/{accountId}/value-bridge` | What moved the account's value between two recorded balance dates, in one currency. |

### Read borrowing and margin room across accounts

`GET /api/portfolio/broker-financing-capacity` (trade-view permission and a company scope) sets what
each linked broker last reported as borrowed beside the equity and maintenance requirement it
reported. The browser shows it on **Margin Control Center** as **Borrowing and margin room by broker
account**. Read it with these rules:

- **Each figure is the broker's, at the broker's time.** A report older than the sync's staleness
  limit (30 minutes by default), or dated more than five minutes in the future, is marked **Stale**. Its figures still count in the totals as the
  last known, and the totals say how many are stale. Run a sync for present figures.
- **Not reported is not zero.** An account with no retained report, or with no reported currency,
  is listed and is in no total. A total says how many accounts reported the figure it sums.
- **Nothing is converted or combined across environments.** There is one total per environment
  (paper, live, or unknown when the link states none) and currency.
- **Headroom is equity above the maintenance requirement.** The row says whether the account sync
  supplied it as excess liquidity or Meridian calculated it from reported equity less reported
  maintenance margin. Excess liquidity from the sync is the broker's own figure for Interactive
  Brokers (equity with loan value less maintenance) and is calculated by the adapter for Alpaca. Headroom is never summed: room at one broker does not meet a requirement at another without
  a transfer. The total shows the smallest headroom and how many accounts are below maintenance.
- **Buying power is capacity.** It is shown per account and is never treated as cash, as a debt or
  as approval to borrow.
- **One broker account is one debt.** When the same broker account number is linked to two fund
  accounts in the same environment, or one of the links states no environment, the newest report
  that has a currency stands for it and the other row says so. Two links that name one account by
  different identifiers are not recognized as the same account here; the household view flags those.

The same sync now also retains settled cash, unsettled cash, initial margin, Regulation T buying
power, the special memorandum account and long and short market value when the broker reports
them. Views retained before this change show them as not reported until the next sync.

This read places no order, changes no limit and posts nothing. A margin deficit shown here is the
broker's last report, not a margin call notice.

### Read what changed at a broker between syncs

`GET /api/portfolio/broker-account-changes` (trade-view permission and a company scope) compares each
linked account's retained broker reports, one with the next, and lists what differed. The browser
shows it on **Margin Control Center** as **What changed at your brokers between syncs**.

Each sync that reads an account report adds it to a history kept for the account's current link. A
new entry is kept only when something tracked differs from the entry before it; a balance that
merely moves is not history here. Tracked items:

| Item | Reported as |
| --- | --- |
| Trading, account and transfer blocks; short selling | More restrictive, less restrictive, now reported, or no longer reported |
| Approved and trading options levels | More restrictive when the level falls, less restrictive when it rises |
| Restrictions | More restrictive when one is added, less restrictive when one is gone |
| Account status, margin type, reporting currency | Changed. The direction is the broker's vocabulary and is not judged |
| Equity, cash, settled cash, buying power, initial margin, maintenance margin, excess liquidity | Now reported or no longer reported. Amounts are not compared |
| Margin borrowing | Borrowing started, borrowing ended, or no longer reported |
| Maintenance requirement | Below maintenance, or back above it, on the same headroom figure as the borrowing read. A shortfall is listed even when the earlier report gave no comparable figure; two figures on different bases are never compared |

Read it with these rules:

- **A change lies between two reports.** Each row gives the last report that still showed the earlier
  value and the first report that showed the later one. The change happened at the broker between
  those times. A value that changed and changed back between two syncs was never seen.
- **No longer reported is not allowed, not blocked, repaid or zero.** A block flag the next report
  omits, or a loan the broker's figures can no longer show, is listed as no longer reported and
  flagged for reading.
- **A failed sync is not a change.** A sync that retained no account report adds nothing. A report
  that repeats or predates one already compared, or is dated more than five minutes ahead of its own
  sync, adds nothing either.
- **A read the broker did not certify complete cannot lift anything.** A "not blocked" or "enabled"
  value in such a read may have been filled in by the adapter. A block or restriction that
  disappears in one is listed as no longer reported and flagged, not as less restrictive. The first
  certified read afterwards lists each such value as now reported. A new block in an uncertified
  read is still listed as more restrictive.
- **Amounts are those of the last report before the change.** A loan that grew from 5,000 to 50,000
  and was then repaid reads "showed 50,000.00 borrowed".
- **A long list is cut to the newest 250 changed reports**, and the panel and the response say how
  many there are in all.
- **History that cannot be read is unknown.** The account is listed with "History could not be
  read", the response counts it, and the next sync leaves the file as it is so it can be recovered.
- **History starts at the first sync after this read was added**, and again when a link is replaced.
  The replaced link's history file stays on disk under
  `account-condition-history/<fund account>/` and is not shown. Up to 200 conditions are kept per
  link; when older ones are dropped the account says so.

The flag marks a row for reading. It blocks nothing and authorizes nothing: order admission and the
risk rules apply their own checks and do not read this history.

### Read recorded loan balances

Each sync that reads a new account report saves the loan figure in it. **Margin Control Center** shows
the result as **Recorded loan balances**: the latest loan with its notes and report time, the first
recorded day, how many days have a report and the longest gap between reports. When some reports had no
loan figure, it also says how many days had one. When one broker account is linked to two fund accounts,
each row names its fund account. Choose **Show** to list an account's days.

`GET /api/portfolio/margin-loan-history` (trade-view permission and a company scope) returns the same
figures. Optional `from` and `to` are `yyyy-MM-dd`; the default is the last 92 days and the most is 366.

| Shown | Meaning |
| --- | --- |
| `0.00` | The broker's figures showed no loan |
| No loan figure | A report arrived without a usable loan figure |
| No report | No report was saved that day |
| Unknown | Part of the record could not be read, so the day cannot be judged |

Read it with these rules:

- **Check the unit beside the amount.** Meridian withholds loan amounts in unknown or
  ambiguous units. For example, a report in pence (`GBp`) cannot establish an amount in
  pounds. Check the source statement if a financing charge or collateral amount was withheld.
- **History alone cannot establish a rate.** A charge needs a confirmed billing period and a
  loan report for every day of that period.
- **A figure is the last report that day, not a closing balance.** Days are UTC dates, so an evening
  sync can fall on the next date.
- **Only syncs add days.** This record starts no sync of its own. An account that is not synced has a gap.
- **Short sales can hide a loan.** Alpaca and Interactive Brokers loans come from net cash, and cash
  from short sales raises it. The account and the day say so when the report had a short market value,
  or gave none. The Interactive Brokers account summary gives none, even when the sync reads short positions.
- **Cash in another currency can hide a loan.** Interactive Brokers gives one net cash figure in the base
  currency, so cash in one currency can hide a debt in another. When net cash is not negative, Meridian
  shows no loan figure for it.
- **Accounts are not added together.** One broker account can be linked to two fund accounts.
- **A failed, repeated, older or future-dated report adds nothing.** Future-dated means more than five
  minutes ahead of its own sync.

The record is kept in `margin-loan-history/<fund account>/<link>/<yyyy-MM>.jsonl` under the brokerage
sync folder, one line per report. Lines are never rewritten. A damaged line stays in place, later
reports are still added, and the page says that part of the record is unknown. Writers take a lock per
link across all months. A late report for an earlier month cannot backfill the history after a newer
report has been recorded. Replacing a link starts
a new record; the old one stays on disk and is not shown.

### Compare one margin charge with SOFR

In **Recorded loan balances**, choose **Show** for a live account. This read requires
trade viewing, permission to view or modify Security Master, the tenant and company scope, and
access to the active fund account. The external identifier must also belong to that fund account.

1. Enter the charge date in UTC and choose **Find statement charges**. This searches committed
   broker imports for the current link. A bounded Alpaca activity statement can qualify without a
   balance section when its canonical rows identify one account. A sidecar alone is insufficient.
2. Check the event ID, signed USD debit and retained statement reference. Confirm that the statement
   belongs to this live account. Enter the first and last UTC calendar days covered by this **one**
   debit, including both ends. Check the lender's day-count convention before confirming ACT/360.
   Leave the comparison unused if the charge includes other costs or the period is uncertain.
3. Choose **Compare with SOFR**. Only the first date and the day after the last date go to the
   New York Fed's public SOFR Index endpoint. No account identifier or amount leaves Meridian.
4. Open **Calculation and sources** to review the exact index levels, retrieval times and loan
   reports. The maximum period is 366 completed days. A missing date, a changed link or charge,
   an incomplete report, uncertain short exposure or mixed currencies can block the comparison.
   A weekend or holiday can lack a boundary level. Never shift a date to obtain a result.

The annualized charge in percent is the absolute USD debit times 36,000 divided by the sum of
daily loans. The benchmark in percent is the closing index divided by the opening index, less
one, times 36,000 divided by calendar days. The displayed difference in basis points uses the
unrounded rates. The benchmark assumes constant principal while the charge uses the observed
daily balances. Those balances can differ from billable amounts. Use the result to investigate
a discrepancy. It establishes no contractual term and creates no journal.

The read-only endpoints under `/api/portfolio/margin-loan-history` are `GET /interest-events`
and `POST /rate-comparison`. The latter accepts a charge version and confirmations. The server
loads the debit and balances itself, then rechecks them after the index lookup.

### Review the selected account

In **Portfolio → Brokerage sync**, select an account and choose **Review sync and cash flow**.
This reads retained evidence only. Cash flow and performance also require fund-account management
access. A refused section stays unavailable without hiding the other authorized results.

1. Check the environment and last attempt. Read portfolio receipt, activity receipt and
   completeness separately. A carried-forward observation keeps its earlier date. If the account
   changed during review, refresh the portfolio before trying again.
2. Inspect broker restrictions and reported amounts. An absent amount is unknown. A reported
   zero is a value. A broker's options approval level can differ from its active trading level.
   Neither establishes Meridian authorization.
3. Compare inflows, outflow magnitudes and signed net amounts **within each currency**. Signed
   external capital, other activity and unclassified activity explain each subtotal. A USD 100
   deposit and a CAD 100 withdrawal remain USD +100 and CAD −100. No conversion is performed.
   Entries with unknown currencies stay in the API evidence and are excluded from totals.
4. Read the warnings before interpreting returns. Cash-adjusted change deducts all net activity
   over the inclusive balance-date window. The separate return kernel treats only external flows
   as capital. Unclassified cash is included in the all-cash change. Return conventions that
   need a capital classification stay under review.
5. If a household flags possible duplicate links, compare the fund mappings, environment and
   broker statement. Two credentials can reach the same account. Alpaca can identify a single
   account by number or UUID. The check considers only authorized rows in the requested scope.
   An isolated account view cannot establish household uniqueness. Affected currency totals are
   withheld. Cash and equity from paper and live environments also stay out of a combined total.
   Individual account observations remain visible. No ownership or allocation is inferred.

**Investment return** in the same review lists each return method, its basis, its period and why any
is withheld. Dividends, interest, fees and withheld tax count in these returns. Deposits, withdrawals and
**cash** transfers do not.

- **A transfer of holdings is not cash.** It would look like a gain or loss. When the broker's activity
  shows one on or between the balance dates (for Alpaca: `ACATS`, `JNLS` or `FOPT`), every return and the
  explanation below are withheld. Choose dates that do not include it.
- **Some brokers do not report such transfers.** A warning then says one cannot be ruled out. The same
  warning appears for an activity type Meridian does not recognize, and for history kept before this check
  was added. Sync the account to refresh that history. Compare the period with the broker statement.
- A deposit, withdrawal or cash transfer dated on the same day as a balance is taken as already in that
  balance. The return says when it relied on this.

### Explain a change in value

Choose **Explain the change in value** to see the opening value, each recorded cause and the closing
value. The lines add up to the closing value exactly. Open a line to see its rows.

| Line | What it holds |
| --- | --- |
| Deposits less withdrawals | Deposits, withdrawals and cash transfers |
| Dividends and interest received | Dividends, and interest paid to the account |
| Fees and interest charged | Fees and margin interest |
| Capital gain distributions | Shown only when the broker recorded one. Not dividend income |
| Return of capital | Shown only when the broker recorded one. Not income |
| Withholding tax | Shown only when the broker recorded some. Tax, not income or a fee |
| Other or unclassified cash | Cash with a broker type Meridian does not recognize, or whose broker records disagree |
| Price movement and unrecorded activity | Everything the lines above do not explain. It is a remainder, not a measured price change |

- Buying, selling or a merger for cash swaps cash for holdings, so it is not a line. These are listed under the last
  line for reference, with quantity and price when the broker sent no cash amount. A commission on a
  trade has no recorded currency, so it stays in the last line and a note says so. Trades not settled on either date also land there.
- Each balance is treated as end of day in UTC, so cash dated on the opening date is not counted and cash
  dated on the closing date is. A sync takes its balance when it runs, and some cash carries a date with no
  time. A note counts the rows on each date, because the balance may not include them.
- When cash is known to have posted after a balance was taken that day, the answer is withheld. Choose
  another date.
- Both dates need one recorded balance that states the holdings value. If a date has none, the answer
  names the nearest recorded dates that keep the opening date before the closing date.
- The answer is withheld in the same cases as performance: gaps in the activity read, more than one or
  an unknown currency, two balances on one day, or a changed link.

### 5. Verify a historical window

Choose **From** and **Through** in **Review sync and cash flow**, then run the review again.
For the API, use the same dates on `/cash-flow` and `/performance`, for example
`?from=2026-07-29&to=2026-07-31`. Supply each date once in `yyyy-MM-dd` format.
Invalid dates, reversed bounds and a terminal date without a representable following day
return HTTP 400. Both dates are inclusive in UTC. Read evidence includes the first instant
of July 29 and excludes midnight on August 1. A sync during July 31 leaves part of that day open.

| Activity read status | What to do |
| --- | --- |
| `Covered` | Inspect the provisional figure and broker statement. Check both balance dates and currency. |
| `Gaps` | Review `missingIntervals`. Select an earlier covered period or rescan from the first missing instant. |
| `Unverified` | Rows or a resume cursor alone cannot establish a period. Request a bounded read from a supporting adapter. |
| `Incomplete` | Check for an absent, partial or failed read, damaged history or an interrupted sync. Restore evidence if necessary, then retry. |
| `Unsupported` | The activity source does not attest cash transactions. Do not substitute an execution report. |
| `NoWindow` | One or both dates are open. Check observed subtotals and select both dates to assess a complete period. |

For an existing authorized Alpaca link, an operator with sync permission can post
`{"since":"2026-07-29T00:00:00Z"}` to `/api/fund-accounts/{accountId}/brokerage-sync/run`.
Refresh the household and review the period again. The upper bound is frozen before the
first page. A new link, a legacy checkpoint or an initial unbounded read supplies no proven
start. A later complete read can establish earlier coverage, even when no cash moved. An
overlapping read that omits a previously observed posting fails. Preserve both sources and
investigate corrections before relying on the history. Never delete the inbox to clear an error.

Alpaca [filters by creation time](https://docs.alpaca.markets/reference/getaccountactivities).
Its [non-trade activity date](https://docs.alpaca.markets/docs/account-activities) may reflect
settlement. A covered read can miss late postings and does not establish independent reconciliation.
The Robinhood bridge currently supplies no bounded proof. IB session and FIX drop-copy fills
cannot prove zero cash. No provider entitlement or account permission changes during review.

Performance checks the interval between actual balance snapshots. It needs two distinct
dates, one valuation per observed day, and a snapshot at each explicitly requested endpoint.
Gaps, incompatible currencies, superseded links and missing evidence suppress the result.
The API still shows observed currency subtotals as decimal strings. A requested period with
gaps has no certified scalar total. Existing numeric placeholders from older SDK versions
cannot be certified retrospectively.

### In the desktop app

Use the browser or API to link accounts and run brokerage sync. The Windows workstation
shows brokerage sync results and can refresh bank activity for an approved Plaid connection.

| Task | Desktop location |
| --- | --- |
| Sync health and staleness | **Portfolio › Fund › Fund accounts** shows it in the account briefing. **Trading › Trading Workspace** and **Strategy › Launchpad › Operator readiness** show a brokerage sync attention item. |
| Positions for an account | **Portfolio › Accounts › Account portfolio**. It reads the execution account snapshot, not the brokerage-sync positions route. |
| Broker setup, linking and refresh | Use the browser or API. |
| Plaid credentials | **Settings › Preferences › Credential management**. |
| [Bank activity sync](plaid-provider-operations.md#inspecting-a-run) | **Data › Provider health › Bank activity sync**. Choose the connection and select **Sync bank activity** or **Show history**. |
| Plaid enrollment and investment review | Use the browser or API. |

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

## Inspect account evidence

In Settings, open the connection's **What this connection is set up to do** table.
Expand **By account** to compare the last observed facts, report time and partial reads.
The same detail is in `accounts[].capabilities` on
`GET /api/provider-routing/connection-entitlements`. The report requires credential
management and brokerage read access and includes only accounts within your scope.

| Evidence | Interpretation |
| --- | --- |
| Declared | The adapter supports the capability. No dated fact for it is available in this account report. A balance read alone cannot prove a position or activity read. |
| Reported | The dated read contains the named facts. An explicit zero margin requirement counts. A zero loan inferred from cash cannot establish a margin report. |
| Stale | The last facts are too old or future-dated. Refresh the account before relying on them. |
| Unavailable | The connection does not offer the read or the template excludes it. This says nothing about the institution's other products. |
| Unverified | The connection type supplies a legacy assumption without an adapter declaration. |

Check configuration separately. Clear trading flags on a read-only connection never
enable orders. A partial read can show a block, but cannot establish that trading is
clear. A refused refresh cannot prove an account is empty or that a restriction ended.
Check credentials and account permissions before retrying. Discovery contacts no broker.

## Verify another adapter

Use the synthetic fixtures in
`tests/Meridian.Tests/Infrastructure/Providers/Conformance/BrokerageAccountSyncConformance.cs`.
Supply expected balances from the source fixture, including a zero and an omitted
amount. Check exact account IDs, missing currencies, repeated row IDs and half-open
coverage using a multi-page activity response. The Alpaca, Interactive Brokers and
Robinhood tests show how to call the checks. For comparison readers, use
`PartialComparison` to check field gaps. Use `RefusedPortfolioAsync` with synthetic
401 and 403 responses after account discovery to verify the read stops, keeps the
status, redacts sensitive text and issues only the expected GET requests. See
`BrokerageSnapshotReaderTests` for SnapTrade and Schwab examples.

Live recovery additionally requires a gateway that declares its evidence through
`IBrokerageReadinessSource`. Alpaca supplies this contract. Other shipped adapters
remain ineligible. Declarations cannot replace a current verified session, known
restrictions, complete USD balances and positions, or reconciled orders.

A failed or incomplete read can still report a suspension, a short-sale restriction
or an options limit. An operator override for missing evidence cannot erase a
reported restriction. After a suspension, obtain a later clean reconciliation.
If an earlier restriction disappears from a report, the account remains unavailable
for live trading until the broker supplies consistent, explicit evidence for it.
This can also stop an unrelated equity order. Check the session, account and report
timestamps before refreshing. A daily refresh does not grant live readiness.

## Related references

- Source: `src/Meridian.Ui.Shared/Services/BrokeragePortfolioSyncService.cs`,
  `src/Meridian.Ui.Shared/Endpoints/FundAccountEndpoints.cs`,
  `src/Meridian.Ui.Shared/Endpoints/BrokerageConnectionEndpoints.cs`,
  `src/Meridian.Ui.Shared/Endpoints/PlaidEndpoints.cs`.
- [API Reference](../reference/api-reference.md) for the full route list.
- [Execution Evidence Review](execution-evidence-review.md) for orders and fills placed through Meridian.
