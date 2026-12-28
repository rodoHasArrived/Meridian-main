# Plaid Provider Operations

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-27

Plaid is Meridian's governed bank and financial-account provider family for cash balances,
depository transactions, account verification evidence, investment evidence, and sandbox-gated
transfer testing. Plaid is not a market-data adapter and does not implement `IMarketDataClient`.

For a single authorized balance, transaction or holdings read outside the workstation, see
[Verify a bank or brokerage connection](verify-financial-connections.md).

## Scope

Use Plaid for:

- Linking bank and investment accounts through Plaid Link.
- Recording bank balance snapshots into fund-account evidence.
- Importing depository transactions as bank statement lines for reconciliation.
- Retaining identity/auth verification status as masked account evidence.
- Comparing [investment holdings](#investment-holdings) for one separately mapped account.
  Confirm each read. Meridian keeps the latest snapshot for comparison. Bank sync skips
  investments, and the comparison never requests investment transactions.
- Testing Plaid transfer authorization and creation in Sandbox or Development only.

Plaid does not make ledger postings authoritative. Accounting entries still require Meridian
workflow approval, reconciliation review, and the normal Books Before Broker controls.

## Prerequisites and execution context

- Use the signed-in Windows workstation with an operator allowed to manage credentials/link items
  in the intended company. Complete [preflight](preflight-checklist.md) for persistence and account
  setup. Shell examples use PowerShell 7 from the repository root for a source host.
- Select a Plaid Sandbox account and enabled products for the first test. Store provider credentials
  in the [provider vault](provider-credentials.md); item access tokens stay there as well.
- Confirm the target Meridian accounts and consent scope before linking. API reads need
  `ManageCredentials`, `ViewTrades`, or `ViewDirectLending`; link/exchange/sync mutations require
  an applicable management permission and retain the requesting operator's identity.

## Setup

On a packaged host, a production host or any host requiring scoped ownership, start with
[the first governed link](#first-governed-link). Save the client credentials for the selected
connection in the scoped vault. Provider-wide environment variables cannot authorize that link.

1. Save the sandbox provider credentials in the shared credential surface. For an intended local
   development fallback, load `PLAID_CLIENT_ID` and `PLAID_SECRET` through the secret store into
   the host process environment, then select the sandbox environment:

```powershell
$env:PLAID_ENV = "sandbox"
```

2. Keep transfer creation disabled unless a sandbox/development transfer test is in scope:

```powershell
$env:PLAID_ENABLE_TRANSFERS = "false"
$env:PLAID_ENABLE_LIVE_TRANSFERS = "false"
```

   Also set the effective `Plaid:EnableTransfers` and `Plaid:EnableLiveTransfers` configuration to
   false. Each enabled flag combines configuration and environment with OR, so a false environment
   value cannot disable a true configuration value. `Plaid:Environment` takes precedence over
   `PLAID_ENV`; confirm the selected environment in the provider setup/readiness surface.

3. Leave the webhook base URL unset for a loopback-only workstation. Configure it only for an
   explicitly managed ingress that Plaid can reach; setting this value does not publish a local host:

```powershell
$env:PLAID_WEBHOOK_BASE_URL = "https://<public-host>"
```

4. Start the workstation host and use the browser to request a Link token, complete
   Plaid Link and exchange the public token through Meridian. On Windows, the
   [bank activity monitor](#inspecting-a-run) can sync a bank after approval.

   For a source host, use [preflight startup](preflight-checklist.md#mandatory-command-set) in
   terminal 1 and the workstation in a separate window. Installed releases use the lifecycle
   supervisor and its generated loopback URL.

The server stores Plaid access tokens in `IProviderCredentialStore`. The connection list shows
item and account identifiers, institution, name, mask, status, freshness and verification state.
The [investment review](#investment-holdings) has separate access and retention controls.

Before Link starts, browser setup can search supported financial institutions through Meridian's
`/api/plaid/institutions/search` endpoint. The browser never calls Plaid directly; Meridian uses
configured Plaid credentials, asks Plaid for matching institutions, and returns institution id,
name, country, and product coverage so operators can select the intended bank. The selected
institution id is then carried into `/api/plaid/link-token` so the secure bank connection opens
against the operator's selected bank context.

For Sandbox setup, select the institution, choose **Open secure bank connection**, then sign in
inside the Plaid Link browser modal with Plaid's standard Sandbox credentials:

```text
username: user_good
password: pass_good
```

These are test credentials only and should appear in operator Sandbox guidance, not production
customer-facing copy.

When Link succeeds, the browser receives Plaid's temporary `public_token` and selected account
metadata from the Link callback. The browser immediately posts that evidence to Meridian's
`/api/plaid/public-token/exchange` endpoint; only the server exchanges the public token for an
access token, and the resulting access token remains in `IProviderCredentialStore`.

## First governed link

The host administrator authorizes a specific company to start Link on an enabled, tenant-owned
Plaid connection. Use the external identifier and canonical environment of the **credential
connection**. This identifier is known at setup. Plaid issues the item ID later.

1. Configure a link target on all workers and restart them. The following values are synthetic.

```json
{
  "Plaid": {
    "FinancialSync": {
      "LinkTargets": [{
        "TenantId": "tenant-a",
        "CompanyId": "company-a",
        "ConnectionId": "synthetic-plaid",
        "Environment": "sandbox",
        "ExternalAccountId": "synthetic-institution"
      }]
    }
  }
}
```

2. For browser setup, sign in to that company with `ManageCredentials`. Open **Data** →
   **Providers** → **Configure a new data provider** → **Configure manually** and select
   **Plaid**. Choose the saved connection under **Plaid connection for a new bank**,
   confirm the environment, search for the institution and complete Link. The dialog
   shows the new item ID. Expand **Plaid account ID** for each selected account.
   API clients pass the same `connectionId` to the institution search query, Link token request
   and public token exchange. Leave Meridian account and entity IDs empty. Meridian can infer
   a single target only when the company has no configured item bindings. With existing
   bindings, omitting the connection keeps the existing binding selection rules.
3. Check `GET /api/plaid/items` and `GET /api/plaid/accounts?itemId=...`. The new item has
   `statusName` equal to `PendingMapping`. The token stays in the connection's encrypted vault.
   No account is mapped. Manual and scheduled reads, transaction callbacks and transfers cannot
   use the item. A verified consent failure can still disable it.
4. Have the host administrator independently verify the item, institution and every selected
   account. The account names and masks came from the Link callback. Configure the exact
   [durable binding](#durable-bank-transaction-sync) using the returned IDs and the same
   owner and credential connection. Use each Meridian bank account only once. Remove the
   link target if no further enrollment is needed. Restart the workers together.
5. An operator with `ManageCredentials` or `AdminMaintenance` and management access to
   every mapped account confirms the host mapping in an authenticated session. The request
   takes no account data. Meridian checks ownership in PostgreSQL, fund ownership for
   fund-scoped accounts, recorded consent and the scoped token. Approval checks the
   complete set of depository account IDs directly with Plaid at `/accounts/get`.
   No balances are published by this check. Missing account types or a different set
   leave the item pending.

Use **Settings → Your connections → Review pending bank links** to inspect the
proposed account pairs. **Approve mapping** confirms the displayed version. If a
credential or mapping changed, refresh and compare the new pairs first.

You can also use the authenticated PowerShell session for this host. Keep the session and CSRF token
in memory. Set `$itemId` to the exact ID you verified in the pending item list.

```powershell
$itemPath = [Uri]::EscapeDataString($itemId)
$review = Invoke-RestMethod -Uri "$meridianBaseUrl/api/plaid/pending-links" -WebSession $operatorSession
$matchesForItem = @($review.items | Where-Object { $_.itemId -ceq $itemId -and $_.canApprove })
if ($matchesForItem.Count -ne 1 -or !$matchesForItem[0].mappingVersion) { throw 'No current mapping to approve.' }
$matchesForItem[0].accounts | Format-Table accountId, name, targetId, targetName
if ((Read-Host 'Type the exact item ID to confirm these account pairs') -cne $itemId) { throw 'Cancelled.' }
$version = [Uri]::EscapeDataString($matchesForItem[0].mappingVersion)
$approvalUri = [Uri]"$meridianBaseUrl/api/plaid/items/$itemPath/approve-mapping?mappingVersion=$version"
$plaidCsrfToken = $operatorSession.Cookies.GetCookies($approvalUri)['mdc-csrf'].Value
if ([string]::IsNullOrWhiteSpace($plaidCsrfToken)) {
    throw 'Sign in to Meridian again before approving the mapping.'
}
Invoke-RestMethod -Uri $approvalUri -Method Post -WebSession $operatorSession `
    -Headers @{ 'X-CSRF-Token' = $plaidCsrfToken } -MaximumRedirection 0 -ErrorAction Stop
```

Confirm `statusName` is `Linked` and review the mapped accounts before requesting sync.
Approval makes no provider call and creates no payment authority. Existing linked items keep
their bindings. Removing a link target alone does not revoke consent or delete a token.

The first-link workflow is **synthetic-verified** with a simulated Plaid client and local
PostgreSQL. Live Plaid connectivity remains **live-untested**.

### Interrupted exchange

Do not replay a one-use public token. Check the item list first. If the response was lost
after retention, continue from `PendingMapping`. An `ExchangeIncomplete` item requires
investigation and cannot be approved. Choose **Verify with Plaid** to verify the retained
token, item and original account selection. This never repeats the one-time exchange.
If there is no usable token, check the original scoped vault and the Plaid dashboard with
the host administrator. A revoked item requires new consent.

**Remove pending link** requires typing the exact item ID and confirming the original
link time. It disconnects all accounts on that item at Plaid. An uncertain outcome
leaves `RemovalUncertain` and Meridian will not retry. Check with Plaid before taking
further action. A failed access check alone does not prove removal. After independently
verifying the exact removal with Plaid, the host administrator can add one record
to `Plaid:FinancialSync:ConfirmedRemovals` with `TenantId`, `CompanyId`, `ConnectionId`,
`ItemId`, the original `LinkedAt`, a unique `ProviderReceipt`, `VerifiedBy` and
`VerifiedAt` (UTC after the attempt). Restart and choose **Finish cleanup**. Meridian
retains the attestation with the confirming actor. Remove the host entry after cleanup.
Without a verified receipt the item stays blocked. If a prior request had already
recorded a successful response, **Finish cleanup** retries only the
local token and account cleanup. Other tokens on the same connection are preserved.
If no item ID was returned, unresolved exchange attempts appear with their connection
and start time. Let any in-flight request finish before investigating an orphan.

If no item was returned, the host administrator can inspect `unresolvedLinkAttempts` in
`plaid/connections.json` under the protected data root. Each entry identifies the tenant,
company, connection and UTC start time. Allow two minutes for an in-flight request to finish.
An outstanding entry means Meridian cannot confirm local retention. It does not prove Plaid
created an item. Reconcile with Plaid and remove any orphan at the provider before linking
again. Keep the original file intact. Never copy tokens into configuration or support logs.

## Sync Procedure

Once a bank item is linked and its mapping is approved, run item sync from the shared
Plaid endpoint flow. For an investment item, use [Investment holdings](#investment-holdings).

- Balance sync records a current deposit balance only when Plaid reports a `depository` account,
  the response Item and account IDs match the link exactly, and the currency is recognized and
  matches the active Meridian bank account. The amount must fit the fund-account store without
  rounding. A reported zero or negative amount is retained. Available funds, credit and loan
  balances, and investment account value carry different meanings and do not enter bank cash history
  through this flow. The snapshot uses the UTC date of the provider read, so a newer read
  always counts as later than an older one. For example, 100 is read on 24 December, and 80 is read on 25 December but the
  bank dates it 23 December: the latest balance is 80, for 25 December. Meridian keeps the read time
  and, when the bank supplies it, the time the bank last updated the balance. Many banks do not supply
  it, and the balance's age is then unknown. The snapshot does not establish a statement closing date
  or spendable liquidity.
- Reading the same balance again on the same UTC day adds no second snapshot. It is the same when the
  amount, the bank's own update time, and the kind of read match the last snapshot of that day. The
  first snapshot and its read time stay, and the sync still reports the balance as recorded.
- Balance sync also keeps the date the bank's consent ends, when Plaid states one. **Your
  connections** in Settings shows it. Once the date passes, sync is refused until access is renewed;
  see [Renewing bank access](#renewing-bank-access). No date means Plaid stated none, not that
  consent never ends.
- Transaction sync reads every page from the last committed item cursor. It retains the complete
  update and its external-to-Meridian account bindings before applying any bank lines. Added and
  modified booked transactions replace the matching feed observation. Removed transactions retract
  only matching feed rows in that account. Pending activity stays in the retained provider update
  and is excluded from booked cash movements. The required bank-line value-date field uses the
  booking date as its feed fallback. Plaid authorization dates remain in the retained observation;
  the feed does not establish a separate settlement date. Full statements and journals keep their own authority.
- Investment holdings require a [separate review](#investment-holdings) with explicit consent.
  Bank sync does not read or post them.
- Identity/auth sync updates account verification status without showing full account or routing
  numbers.

Webhooks enqueue lightweight item events only. Operators should expect workers or manual sync to
poll Plaid APIs after webhook receipt; duplicate and out-of-order webhooks are safe.

### Renewing bank access

Renew the bank that is already linked. Linking it again as a new bank normally gives a new Plaid item:
a governed connection refuses that item, and elsewhere it appears as a second bank with no account
mapped.

1. In **Settings → Your connections**, or in **Data → Providers → Bank activity sync**, choose **Sign
   in to bank again**. The button shows when consent has ended or ends within 14 days, and when the
   bank needs a new sign-in. Meridian learns of a needed sign-in from a webhook, or from the next sync
   that Plaid refuses for that reason, so a host with no webhook URL shows it after that sync. Bank
   activity sync shows the button only once access has lapsed.
2. Finish signing in. Plaid Link opens in update mode for the same item. Meridian supplies the access
   token to Plaid from the server; the browser never receives it.
3. Meridian then asks Plaid for the item. If Plaid reports no error and consent has not ended, sync is
   allowed again and the new consent date is kept. Some notices need more, because the bank still works
   when they arrive:
   - After `PENDING_EXPIRATION`, the new date must be more than seven days away. If Plaid states no
     date, the sign-in in step 2 must have finished for this bank.
   - After `PENDING_DISCONNECT`, the sign-in in step 2 must have finished for this bank. A stated date
     must also be more than seven days away.
   - After `USER_ACCOUNT_REVOKED`, the bank must still share every mapped account. Plaid Link lets you
     choose accounts; select each mapped one.

   The item, its account mappings, its owner and its transaction checkpoint stay as they were.

If you already renewed access at the bank, choose **Check access**, which does step 3 only. It cannot
replace a sign-in where one is needed. Until Plaid confirms the renewal, sync stays refused. No webhook
restores access. Both actions need the same permission as linking a bank, and on a governed connection
the same company and account access.

If you withdrew access, Plaid may not be able to reopen the item. Link the bank again as a new
connection. On a governed connection, first change its host binding to the new item and account IDs.

The desktop workstation has no renewal action; use the browser. This behavior is covered using
synthetic Plaid responses, not a live bank.
[Plaid update mode](https://plaid.com/docs/link/update-mode/)

### Checking balance sync results

`POST /api/plaid/items/{itemId}/sync` populates `balanceOutcomes` when balance sync is requested and
fund-account storage is available. Each outcome identifies a mapped Meridian account and the
admission result. A successful HTTP response can include both `Recorded` and skipped accounts.
`balanceSnapshotsRecorded` counts only new snapshots that were saved. Skipped observations leave
existing snapshots intact. A balance-only sync leaves the transaction cursor intact and advances
the Item's last sync time only when at least one balance was saved.

| Status | Operator action |
| --- | --- |
| `NoObservation` | Check whether Plaid returned the selected account and whether the saved Item mapping is still correct. |
| `DuplicateObservation` or `AmbiguousMapping` | Check for duplicate results or competing linked Plaid accounts targeting the same Meridian bank account, including across environments. |
| `MissingCurrentBalance` or `MissingOrUnsupportedCurrency` | Check product coverage and use a bank statement when the feed cannot supply a usable balance. |
| `CurrencyMismatch` or `UnsupportedAccountType` | Review the mapping and account product. Route non-deposit observations through their appropriate workflow. |
| `AccountUnavailable` | Check that the mapped Meridian bank account is active and belongs to the expected entity. |
| `UnrepresentableBalance` | Investigate the source amount before submitting alternate evidence. |

This behavior is covered using synthetic Plaid HTTP responses. Live institution availability and
entitlements remain unverified by these tests. [Plaid account balance schema](https://plaid.com/docs/api/accounts/#account-balance-schema)

### Reviewing a bank balance against a statement

- In the browser workstation, select one bank fund account in the operating scope, open
  **Portfolio → Cash ladder**, and choose **Review bank balance**.
- In the desktop workstation, open **Fund Operations → Banking**, select a bank account, and
  choose **Review bank balance**.

The review shows the retained amount, source, observation date, snapshot reference, and recording
time. It also shows the selected statement's closing amount, currency, header date, batch, and
revision when retained. A prior UTC date or a cached Plaid balance is stale. A balance read today is
also stale when the bank last updated it on an earlier UTC date. A Plaid balance read today is
`Current` only when the bank supplied an update time of today; otherwise it is `Age unknown`,
because the read time says nothing about when the bank last updated the figure. Balances retained
before this time was kept also have an unknown age. The bank's own time affects only this status and
the wording. The review, account and statement reconciliation, and onboarding opening balances all use
a balance for the date it was read. When the same date
and currency can be established, Meridian subtracts the final statement closing balance from a
validated, uncached production Plaid deposit balance. The provider observation can be intraday.
When the bank did not supply its update time, or last updated the balance on an earlier date, the
comparison still uses the read date and says so.
Earlier running balances, legacy observations, manually entered snapshots, test-environment Plaid
balances, and competing statements can leave the difference unavailable. The review is read-only
and leaves reconciliation runs intact.

### Recovering an incomplete transaction sync

Check the Plaid item list for `transactionsSyncIncomplete` and the Plaid provider readiness
diagnostic. An active read sets this flag before fetching. An interrupted attempt leaves it set
until a transaction sync succeeds. A successful balance or identity read cannot clear it.
If a Plaid account in the update has no Meridian binding, repair the mapping before retrying.

Repeat the same item sync with transactions enabled. A fetch interrupted before the terminal page
starts again at the previous committed cursor. An interruption after staging reuses the retained
pages and bindings, even if the remote feed has since changed. Each account delivery is atomic and
replayable. During recovery a completed account delivery may already appear in that account's
bank lines while the item as a whole is incomplete. Only a successful commit publishes the next
cursor. The submitted account bindings must still match when replaying. Polling before Plaid has
transactions available leaves the item incomplete.

For a transaction-only retry, use the existing authenticated operator session and selected item:

```powershell
$itemPath = [Uri]::EscapeDataString($itemId)
$body = @{ itemId = $itemId; syncTransactions = $true; syncBalances = $false; syncInvestments = $false; syncIdentity = $false }
Invoke-RestMethod "$meridianBaseUrl/api/plaid/items/$itemPath/sync" -Method Post -WebSession $operatorSession -ContentType "application/json" -Body ($body | ConvertTo-Json)
```

The booked-line count can be zero for a successful removal-only update. Inspect the item checkpoint
and affected account lines to distinguish it from an interrupted update. Use one application writer
for the local JSON fund-account store. Workers using PostgreSQL must share the same Plaid data root
and file-lock semantics. Apply fund-account migration 011 before running the new sync against
PostgreSQL; existing batches require no data conversion.

Treat the Plaid data directory, fund-account storage and backups as financial records. The retained
windows contain account identifiers, amounts, transaction descriptions and opaque cursors. Restore
the file repository and fund-account store from a consistent backup. Replaying does not transfer
funds, submit a payment or automatically adjust the ledger.

## Transfer Guardrails

Plaid transfer creation remains blocked unless all of these are true:

- `PlaidOptions.EnableTransfers` is true.
- The stored Plaid credential environment matches the configured Plaid environment. Every guard
  uses the credential's environment, because that is where the request is sent. A mismatch, or an
  unrecognised stored environment, refuses the transfer.
- That environment is Sandbox or Development, or it is production with explicit live-transfer
  readiness enabled.
- The linked item was created in the same environment, is `Linked`, and owns the requested account.
  The account is bound to the payment's entity.
- Plaid identity sync has recorded the account holder's name. Meridian sends that name as
  `user.legal_name`; it never sends the operator's name.
- Meridian can verify an approved payment workflow for the requested entity, currency, and amount.
- The payment amount has no more than two decimal places, because Plaid is sent whole cents.
- The approved payment states a direction (`Debit` pulls money from the external account, `Credit`
  pays into it) and the external bank account, and the request matches both exactly. `direction` on
  the transfer request is the lowercase Plaid value, `debit` or `credit`.
- No earlier transfer for the payment reached Plaid, or an operator confirmed that Plaid never
  created it. A returned, failed, or cancelled transfer still counts. `Rejected` and `Blocked`
  attempts do not.
- The payment records your own tenant and company, and names a ledger book. Where nobody signs in with
  a tenant or company, neither is required. See [Following a transfer](#following-a-transfer).
- Plaid transfer authorization returns approved, with an authorization id, before transfer creation.
  Without that id nobody could look the transfer up later, so Meridian sends nothing.

State the direction and account when the payment is initiated: `direction` and
`externalBankAccountId` (the Plaid `account_id` from `GET /api/plaid/accounts`) on
`POST /api/banking/payments`. Send both or neither. The approver sees them on the payment queue, and
nothing can change them afterwards. The amount of such a payment must be in whole cents: `100.005` is
refused when the payment is initiated. An older payment that was approved with a finer amount is
refused for transfer; initiate a new one in whole cents. A payment approved without a direction and
account is refused for transfer, and Meridian never fills them in from the transfer request. To
recover, initiate a new payment that states both, have it approved, and request the transfer for that
payment. Every transfer record keeps the direction and account it was sent with.

Each authorization carries the idempotency key `meridian-pay-{paymentId}`. Before calling
`/transfer/create`, Meridian appends an `Authorized` record to `plaid/transfers.jsonl`. If
`/transfer/create` throws, times out, or is cancelled, the payment is recorded as `Uncertain` and the
route returns HTTP 502.

Meridian never retries an `Uncertain` transfer. Look it up in Plaid and
[record what you find](#resolving-an-uncertain-transfer) before taking any further action for that
payment.

Never enable live transfers from configuration alone. Production transfer readiness requires
separate treasury, compliance, and operational sign-off before `EnableLiveTransfers` is allowed.

### Following a transfer

These routes need `ManageDirectLending`, the same permission as requesting a transfer, and an
`entityId` query parameter. They keep working when transfers are turned off, and none of them
submits, repeats, or cancels a transfer.

These routes and the transfer request itself answer HTTP 404 unless the payment records the tenant and
company you are signed in to. The answer is the same as for a payment that does not exist. A payment
records the tenant and company of the session that started it. An older payment, or one started without
a tenant and company, records neither and also gets HTTP 404 when you sign in with a tenant or company.

A payment that records a company but names no ledger book is found, but the transfer request is refused
(`Blocked`), because its approval never checked whether the book is the book of record. In both cases,
initiate a new payment with `ledgerBookId`, have it approved, and request the transfer for that payment.
If a transfer was already sent for the old payment, look it up in the Plaid dashboard first, so that
the money is not sent twice. Where nobody signs in with a tenant or company, payments without a ledger
book work as before. The payment list, approve, reject, currency-repair and bank-evidence routes also
answer 404, or leave the payment out, when it records another tenant or company. They still accept a
payment that records none. See [Bank payment approvals](payment-approvals.md).

| Route | What it does |
| --- | --- |
| `GET /api/plaid/transfers/{pendingPaymentId}` | Shows the retained state and every record behind it. Contacts nobody. |
| `POST /api/plaid/transfers/{pendingPaymentId}/status` | Reads the transfer from Plaid `/transfer/get` and retains the status with the time it was read. |
| `POST /api/plaid/transfers/{pendingPaymentId}/resolution` | Records what an operator found about an uncertain transfer. |

`state` separates `Pending`, `Posted`, `Settled`, `FundsAvailable`, `Returned`, `Failed`, and
`Cancelled`. Plaid's own text is kept in `providerStatusText`. A status Meridian does not recognise
shows as `UnknownProviderStatus` with that text. A returned or failed transfer keeps Plaid's reason.

A returned, failed, or cancelled transfer does not free its payment: `blocksFurtherTransfers` stays
true. To send the money again, initiate and approve a new payment. A settled transfer can still be
returned, so keep reading it.

Plaid's `TRANSFER` webhook does not say which transfer changed. Meridian retains that it arrived, in
governed mode too, and shows `refreshNeeded` on every transfer last read before it. Meridian does not
read the status by itself. A status read is refused when the stored credential targets another
environment or has a different Plaid client id from the one the transfer was sent with, or when
Plaid's transfer has a different authorization, account, direction, or amount.

### Resolving an uncertain transfer

An `Uncertain` transfer has no Plaid transfer id. Read its status first: Meridian asks Plaid for the
transfer made from its authorization, and records it when the authorization, account, direction and
amount all match. When Plaid does not find it, nothing changes; record what you find by hand. The same
applies to a submission that was interrupted and shows `Submitting`.

Wait 15 minutes after the transfer was submitted before you record a finding, for `Uncertain` as well
as `Submitting`. Until then Plaid may still be creating it, and Meridian refuses the finding.

1. In the Plaid dashboard, find the transfer by the authorization id in the retained record.
2. If it exists, send `{"outcome":"ConfirmedCreated","reason":"...","transferId":"..."}`. The payment
   stays blocked. Meridian first reads that transfer from Plaid and refuses the finding when Plaid does
   not have it, or when its authorization, account, direction, or amount differs. If Plaid cannot be
   reached, or the transfer was sent with different Plaid credentials, the finding is still recorded,
   because it keeps the payment blocked; read the status later to check it. If you mistyped the id,
   resolve it again.
3. If it does not exist, send `{"outcome":"ConfirmedNotCreated","reason":"..."}`. This is the only
   way a submitted payment can be used for another transfer, so Meridian first asks Plaid for the
   transfer made from the authorization:

   | Plaid's answer | What happens |
   | --- | --- |
   | It has no such transfer | The finding is recorded and the payment can be used again. |
   | It has the transfer | The finding is refused. Read the transfer's status instead. |
   | No clear answer: Plaid is unreachable, limits the rate, refuses the credential, or returns something unreadable | The finding is refused and the payment stays blocked. Fix the connection or wait, then try again. |
   | Not asked: the transfer was sent with different Plaid credentials | The finding is refused and the payment stays blocked. Restore the credentials it was sent with, then try again. |
   | Not asked: the record has no authorization id, or no `clientIdDigest` | The finding is always refused and the payment stays blocked. See below. |

   Another Plaid client may not see the transfer, so its answer proves nothing. Each transfer record
   therefore keeps a SHA-256 digest of the client id it was sent with (`clientIdDigest`), never the id
   itself. A new secret for the same client id is fine.

   Older records may have no digest or no authorization id. Plaid's answer then cannot prove that the
   transfer was not created, so the payment is never released. Look the transfer up in the Plaid
   dashboard, in the account whose credentials sent it. If it exists, record `ConfirmedCreated`. If you
   are sure that it does not, leave the old payment blocked, and initiate and approve a new payment to
   send the money.

   A new request uses the same idempotency key, but Plaid forgets a key after 48 hours. After that, a
   wrong finding can move the money twice.

The reason, the signed-in operator, and the time are retained. `resolution.plaidConfirmed` is true when
Plaid confirmed the finding, and false when it rests on the operator alone. API keys and automation
cannot resolve a transfer. Once Plaid has confirmed a transfer or reported its status, an operator
finding cannot overrule it.

## Operator Checks

- Confirm item status is `Linked` and consent has not been revoked or expired.
- Confirm linked accounts are mapped to the intended Meridian fund/bank accounts.
- Confirm balance and transaction freshness before reconciliation.
- Confirm transfer-disabled reasons are visible before any treasury testing.
- Do not expose full account numbers, routing numbers, raw auth payloads, or Plaid access tokens in
  screenshots, logs, support bundles, or operator notes.

## Validation

For source-level regression checks, use the contention-aware runner from the repository root:

```powershell
python build/python/cli/buildctl.py test --project tests/Meridian.Tests/Meridian.Tests.csproj --filter "FullyQualifiedName~Plaid" --queue
```

These tests are implementation evidence, not verification of a deployed bank connection. For the
configured host, use [preflight sign-in](preflight-checklist.md#authenticated-evidence-collection)
in terminal 2, then inspect the linked items and accounts:

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/plaid/items" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/plaid/accounts" -WebSession $operatorSession
```

## Investment holdings

Bank sync skips investment data. API clients should set `syncInvestments` to `false`.
The legacy flag defaults to `true`, which produces a warning and leaves both counts
at zero. Retaining a holdings snapshot requires a separate Link, a host mapping, access to Plaid
Investments and an operator's explicit consent for **each** read. Check your provider
agreement, access and retention terms before enabling this workflow. Set
`Plaid:DisableInvestments=true` to block new reads. Clearing remains available.

1. Configure a governed link target as above. In the Plaid setup dialog, select that
   connection, choose **Investment holdings only** and select one investment account.
   Record the exact item and account IDs in the pending review. The host administrator
   should verify these identifiers independently.
2. Keep the matching `LinkTargets` entry. Add an investment mapping under
   `Plaid:FinancialSync:InvestmentBindings`. The sample below uses synthetic IDs.
   Each item must have one account, one active brokerage account and no bank binding.
   An optional `BrokerLinkId` pins the current direct link to that same fund account.
   Omit this field when no direct broker source exists.

```json
{
  "Plaid": {
    "FinancialSync": {
      "InvestmentBindings": [{
        "TenantId": "sample-tenant",
        "CompanyId": "sample-company",
        "ConnectionId": "sample-investments",
        "ItemId": "item-from-link",
        "PlaidAccountId": "account-from-link",
        "FundAccountId": "11111111-1111-4111-8111-111111111111",
        "BrokerLinkId": "22222222-2222-4222-8222-222222222222"
      }]
    }
  }
}
```

3. Restart the host with the reviewed mapping. In **Settings → Your connections →
   Review investment holdings**, verify the account pair and choose **Review access**.
   Confirm the mapping and retention before choosing **Read and retain holdings**.
   Meridian requests only `/investments/holdings/get` for that account. The response
   must confirm the same item and investment account. A successful read replaces the
   previous observation in the protected Plaid repository. It stores the actor,
   receipt, read time, reported identifiers and quantities, and any reported mark,
   price date and currency. Unknown currency stays unknown. There is no transaction read.
4. Compare the two sources and times. A price date does not establish a position date.
   A symbol-only match needs review. Ambiguous identifiers remain separate. A missing
   position does not imply zero. Only a current matching direct link contributes broker
   rows. Stale reads and incomplete coverage appear alongside the comparison. Nothing
   from this review enters positions, totals, cash, orders, transfers or the ledger.
5. To stop, choose **Clear investment mapping** and confirm. This erases the local
   observation and returns the item to pending management. Revoke access through
   **Review pending bank links** before removing the host configuration. Clear first
   when changing account or broker link identifiers. A verified loss of access erases
   the observation. Expired consent hides it and blocks further reads. Follow local
   backup retention procedures for older copies.

The comparison list reads only retained data at `GET /api/plaid/investment-reviews`.
Posting to `/api/plaid/items/{itemId}/investment-review` or
`/api/plaid/items/{itemId}/forget-investment-review` requires the current `version`
and `confirm: true`, a scoped authenticated session and management access to the account.
Reading holdings from either source also requires `ViewTrades` and the same account and
fund visibility as direct broker positions. Credential managers can clear a mapping
without viewing the comparison. After a network error, refresh and check the receipt before choosing another read.

## Expected results and recovery

The selected sandbox item is linked, account mappings identify the intended Meridian accounts,
and the sync result contains current balance/transaction evidence. Link success alone is not a
completed sync or a ledger posting. Retain the item/account identifiers, environment, consent,
sync time/result, and sanitized error status.

| Symptom | Next action |
| --- | --- |
| `401/403` | Repair the session or operator permissions using [preflight](preflight-checklist.md#failure-and-recovery). |
| Missing credentials or wrong environment | Correct the selected vault record and effective Plaid configuration; restart after changing host environment variables. |
| Revoked/expired consent or rejected item sync | [Renew access](#renewing-bank-access) on the linked bank, confirm the existing item/account mapping, then repeat sync and reconciliation checks. |
| Stale balances or incomplete transaction evidence | Retain the sync error/cursor context and keep reconciliation blocked until a successful sync covers the required period. |
| Transfer remains blocked | Read the specific readiness/approval failure. A sandbox connection or true configuration flag does not supply missing payment approval. |

## Durable bank transaction sync

Configure PostgreSQL for fund accounts and a shared persistent ASP.NET Core Data Protection key
ring across workers. Keep old decryption keys when rotating. The file repository still owns
links and consent. PostgreSQL owns transaction checkpoints after cutover. Use scoped
[provider credentials](provider-credentials.md) and opt in per item using a server-side binding.
The identifiers below are synthetic. For a new bank, use the
[first governed link](#first-governed-link) to obtain the item and account IDs. Existing
items can continue to use their configured bindings.
Use the reviewed owner, tenant, environment and external institution on the provider connection.
Every internal account must be an active bank account owned by that tenant with an entity and
a supported base currency. The session must grant access to every mapped account. A binding is
host configuration. Restart all workers together after a change.

For callbacks, set `WebhookVerificationKeyPem` and `WebhookVerificationKeyId` in the
`Plaid` configuration section to the trusted public key and its identifier. Environment fallbacks are
`PLAID_WEBHOOK_VERIFICATION_KEY_PEM` and `PLAID_WEBHOOK_VERIFICATION_KEY_ID`.
Rotate the pinned key through the host's controlled configuration process. Callbacks require
a valid signature, body digest and recent issued-at time. Without a trusted key the callback
endpoint fails closed. Manual and periodic reads can operate without callbacks.

```json
{
  "Plaid": {
    "FinancialSync": {
      "Bindings": [{
        "TenantId": "tenant-a",
        "CompanyId": "company-a",
        "ConnectionId": "synthetic-plaid",
        "Environment": "sandbox",
        "ExternalAccountId": "synthetic-institution",
        "ItemId": "synthetic-item",
        "Accounts": [{
          "ExternalAccountId": "synthetic-deposit",
          "AccountId": "11111111-2222-3333-4444-555555555555"
        }],
        "IntervalMinutes": 0,
        "AllowRebaseline": false
      }]
    }
  }
}
```

A zero interval disables periodic retrieval. Signed transaction callbacks enqueue deduplicated
work for configured bindings. A positive interval enables scheduled reads. The worker reads
the provider from the committed checkpoint, so delayed callbacks cannot restore older balances.
Worker retries are bounded. Check failed runs and renew consent before retrying a blocked item.
The queue defers while another run owns the item or is awaiting review. Distinct verified
deliveries may carry identical payloads. Replays of the same signed claims are deduplicated.

### Inspecting a run

In the browser, open **Data → Providers → Bank activity sync**. In the desktop workstation,
open **Data → Provider health → Bank activity sync**, choose the connection and select **Show history**.
Select the run in the browser or use **Inspect run** on desktop. Confirm the institution,
environment, account, last publication and selected run before acting. The workstation's refresh
action reloads server evidence. The audit section shows page and attempt evidence, review history,
booked cash revisions and any publication receipt. The monitor never displays continuation cursors.

1. **Retrieval complete** means the selected attempt reached the terminal provider page.
   Only a publication receipt confirms changes to the bank projection. Received operations equal
   accepted, duplicate, quarantined and excluded operations together. Pending observations create no cash.
2. **Verified** requires two comparable independent statement closes. Only authoritative complete
   batches with a terminal balance qualify. A currency mismatch, competing revision or missing
   terminal balance precludes verification. A balance snapshot can be intraday and supplies no
   statement closing authority.
3. **Variance** equals statement close minus expected close. Expected close equals opening
   plus inflows minus outflows. Acknowledging a variance records the reason and leaves the
   difference in place. Reconcile the account separately.
4. **Unverified** means comparable closing evidence is unavailable. With no comparable window
   the inflows and outflows describe retained booked activity for the account and currency.

For a held or interrupted run, follow the [financial sync recovery steps](verified-outcome-recovery.md#bank-activity-sync).

### Reconciliation delivery

The monitor counts waiting and failed deliveries separately from publication. A background worker
checks retained receipts every 15 seconds, including during a provider outage. Each receipt identifies
the account, currency and affected dates. A correction that moves an entry keeps both dates for review.
The date count groups repeated changes to the same account, currency and day. Delivery never posts a journal.

1. Allow an interrupted worker's two-minute lease to expire. Automatic recovery uses increasing delays
   and stops after five claims. Refresh the monitor to check progress.
2. For a failed delivery, inspect the indicated run ID. Confirm the account, currency, receipt and
   failure code. Restore storage or worker availability and confirm the original account mapping.
3. For **worker expired** or **delivery interrupted**, a manager can enter a reason and choose
   **Retry delivery** for the indicated account. This queues the retained event and records the
   operator and reason. It preserves the published cash, continuation position and receipt.
4. For **invalid evidence**, retain the run and receipt IDs for investigation. Check the installed
   worker version and the original publication. Keep reconciliation open pending investigation.
   Another provider sync cannot repair that delivery.

### Checking corrected and late bank statements

Open **Bank activity**, select the governed connection, and inspect a run.
**Original run controls** show the balances and revisions available when that
run was evaluated. **Current statement comparisons** cover the connection's
current account and currency mappings, even when you inspect an older run.

The financial activity worker checks for changed evidence every 15 seconds.
If a refresh is pending, reload the view after the worker finishes. A pending
account has no current result until the entire update commits. Repeated checks
of the same inputs leave the retained assessment IDs unchanged. No additional
provider call, cursor advancement or journal entry is required.

Each comparison uses adjacent statement dates. Movements booked after the
opening date and through the closing date contribute once. Credits increase
cash and debits reduce it. Pending transactions and removed or superseded
versions contribute zero. The variance is the observed close less the expected
close. Keep the checkpoint, receipt, statement batch IDs, revision numbers
and assessment ID with any investigation.

* **Verified** means the two independently booked balances agree with the
  retained movements at full precision. It does not sign off a close.
* **Variance** requires investigation of the source dates, amounts and
  corrections. Acknowledging the original run leaves the calculation intact.
* **Unverified** means evidence is missing, incomplete, conflicting or lacks
  comparable booked activity. Check the most recent revision for each date.
  A feed balance, available cash or a prior running balance cannot substitute
  for a missing booked close. A statement with only a booked balance can
  supply a close without adding any cash movement.
  An excluded removal has no reliable booking date. For that account,
  comparisons remain unverified until the opening statement closes on or
  after the exclusion's publication date in UTC. Other accounts remain
  independently comparable.

A re-dated payment can change both windows. A statement inserted between two
previously consecutive statements divides the comparison. Use the prior
assessment reference to trace changes. If a refresh fails, restore database
access and verify current account ownership before the next worker pass.
The prior comparisons and original sync receipts remain available for audit.

### Cutover and recovery

1. Back up connection metadata, retained transaction windows, key ring and the fund-account database together.
2. Verify each existing item, entity and bank account. Check the selected vault environment and tenant.
3. Start synchronization. A complete digest chain starting at the first provider page must agree
   with current Plaid feed activity before the worker adopts its cursor. The migration receipt
   and baseline commit together. Repeating startup or a completed command leaves the receipt intact.
4. When the retained cursor lacks coverage, review the statement history and provider retention
   boundary. Only after that review, set `AllowRebaseline` on the affected binding to true and
   restart the host. The provider is read from the beginning. Missing legacy bookings stop publication.
   Remove that permission after cutover. Never attribute a CSV by bank name alone.
5. Restore the matching database, file evidence and key ring together if rollback is required.
   Do not resume a migrated stream from the old file cursor.

The source feed creates no journals or transfers. An independent balance variance requires
reconciliation. Synthetic tests cover recovery and publication. Live connectivity is untested.
