---
title: Provider Credential Operations
status: active
owner: core-team
reviewed: 2026-12-13
audience: operators
---

# Provider Credential Operations

This canonical operator guide covers credential entry, rotation, verification, and repair behavior for supported providers.

## Scope

This page is for operator procedures only:

- Where to set provider credentials.
- How to validate that credentials are being picked up by the runtime.
- What to do when credentials are invalid, missing, or mis-scoped.
- When to escalate to secret-management or platform support.

Lookup surfaces (what credentials exist, names, and binding paths) are maintained in:

- [Environment Variables](../reference/environment-variables.md)
- [Provider Validation Evidence Schema](../reference/provider-validation-evidence-schema.md)
- [Provider Validation Matrix](../reference/provider-validation-matrix.md)
- [Provider Integration Status](../reference/provider-integration-status.md)

## Credential Surfaces

Catalog-managed providers use Meridian's encrypted credential store. A stored/scoped record owns
its complete credential set; missing fields are not silently filled from another account's
environment or configuration. Environment fallback is a Development/Test or explicitly enabled
migration path and is disabled by default for packaged/customer builds. See
[environment controls](../reference/environment-variables.md).

After you delete a local provider-wide record on a legacy host, check **Credential source**.
If it shows `Environment`, the host can still use credentials from its settings. Remove those
settings and restart the host to stop that fallback. Revoke the grant at the provider if you
need to end access at its source.

Deleting credentials for an owned connection leaves that connection without credentials.
It cannot switch to a provider-wide record, an environment variable or another connection.

Production and packaged/customer workstation compositions require an explicitly owned connection
for credential-bearing providers, including providers with no previous owner. Provider-wide setup,
legacy module credentials and execution paths that cannot carry a trusted owner refuse access;
unassigned records remain available only for explicit ownership migration. Provider-wide readiness
does not inherit those records. Unflagged development retains the legacy compatibility paths.

Desktop initial setup and Backfill open **Manage owned credentials** in Settings. Select an existing
connection explicitly before saving, rotating, verifying or removing credentials. These entry points
do not read, replace or delete legacy user-environment secrets. The editor rechecks the retained
provider, connection, tenant, external account and environment before each command; changed ownership
requires reloading the connection list. Workstation configuration and credential changes do not
activate a host runtime binding.


## Prerequisites and execution context

- Use the Windows workstation's Settings/provider-connection surface while signed in as an operator
  with `ManageCredentials` and the intended company/tenant. Select the existing connection before
  changing secrets; provider-wide and connection-scoped credentials are different records.
  The effective-configuration check below additionally needs `ViewConfig` or `ModifyConfig`.
- Complete [preflight](preflight-checklist.md) for persistence, startup, and authentication. Source
  commands use PowerShell 7 from the repository root; installed hosts use their lifecycle supervisor.
- Obtain replacement credentials and account/environment identity from the provider through the
  approved secret-management process. Keep the old credential available only as provider policy
  permits until verification establishes which account the replacement reaches.

### Common credential patterns

- Use the provider vault for installed deployments; use the documented provider-specific variables
  only when the development or migration fallback is intended.
- Avoid storing secrets in repository files, logs, or user shell history.
- For IBKR simulation builds, no credentials are required: a build without the `IBAPI` vendor
  SDK routes `IBMarketDataClient` to its bundled simulator. Verify with local replay paths.
  Live TWS/Gateway connectivity is configured under `IB`/`IBClientPortal`, not through any
  connector surface in config.
- For IB Flex statement fetches, store `Token` and `QueryId` under the `ib-flex` provider id. These
  credentials are separate from TWS/Gateway socket configuration and must remain in the credential
  vault.
- For [governed Plaid connections](#governed-plaid-synchronization), use the scoped provider
  vault. For the local development fallback, configure `PLAID_ENV`, `PLAID_CLIENT_ID` and
  `PLAID_SECRET`. Keep access tokens and item secrets in the credential store.
  Never copy them to user environment variables, docs, support bundles or logs.

See concrete variable names and binding keys in [Environment Variables](../reference/environment-variables.md).

## Canonical credential mutation routes

In every deployment posture, including development, omit Alpaca `keyId` and `secretKey` and Polygon
`apiKey` from configuration updates. `POST /api/config/datasources`, its `/api/config/data-sources`
alias and `POST /api/config/alpaca` reject plaintext credentials before writing the file.
Configuration edits also stop if the saved document would retain a plaintext provider credential
in another section. Migrate and remove legacy values before retrying.
Use **Manage owned credentials** or `PUT /api/providers/{providerId}/credentials?connectionId={connectionId}`
for the selected connection.

### Explicit connection ownership and host selection

For [read-only comparisons](brokerage-account-sync.md#read-only-brokerage-comparisons), SnapTrade and Schwab
require a separate scoped access token on each connection. IBKR Client Portal requires an explicit local
gateway assignment and manual sign-in. The host selection and migration commands below do not apply
to those readers.

Ownership administration requires `ManageCredentials`, `ManageProviders`, and `ModifyConfig`, an
authenticated operator, and a server-resolved tenant. Requests cannot supply their tenant or actor.
These shared commands are exposed by the workstation HTTP API and surfaced in both workstations:
the browser Settings credential editor's "Ownership administration" panel and the WPF
`CredentialManagementPage` expander of the same name (see the
[WPF web-UI alignment plan](../engineering/plans/wpf-web-ui-alignment-plan.md)). Both act on the
owned connection already selected in the editor, migrate only with the generation returned by the
preview, roll back the exact retained receipt, and never display or send a secret. Settings
credential editing still selects an already-owned connection.

1. `POST /api/provider-routing/connections` with `{ "connection": { "connectionId": "paper-a",
   "providerFamilyId": "alpaca", "displayName": "Paper account A", "externalAccountId": "reviewed-account-id" },
   "environment": "paper" }`. Use the provider's actual account identity. This creates configuration,
   not a verified connection; it never claims a pre-existing unassigned connection automatically.
2. Enter secrets through the existing selected-connection credential route, or explicitly migrate a
   retained provider-wide vault record below. No secret belongs in ownership requests.
3. `PUT /api/provider-routing/connections/paper-a/runtime-credentials` with `{ "providerId": "alpaca" }`
   selects that owned connection for host provider construction. Keep collection, imports and trading
   stopped while reconstructing provider instances through the lifecycle supervisor. Verify the
   selected connection's actual provider account and environment before an operator releases activity.
   Binding and vault scope identify the intended owner; neither proves which upstream account a secret
   reaches. When the host starts, the Alpaca and Robinhood order gateways take their keys from the
   selected connection, and account sync of that connection uses the same gateway. Sync of any other
   Alpaca connection signs in with that connection's own saved credentials. Interactive Brokers uses
   the host's own connection settings instead. See
   [Whether the running host uses the connection](#whether-the-running-host-uses-the-connection). Editing credentials does not hot-activate an already running collector. The retained
   selection pins the exact tenant, connection, external account and environment, with a unique
   selection identity. Deleting and recreating a connection ID for another account or environment
   requires explicit rebinding. Older selections without these pins also refuse credential reads
   until this bind command is repeated; the host never infers account ownership during upgrade.
4. `GET .../runtime-credentials/status?providerId=alpaca` reports whether that binding has reached
   running provider instances of this host: a binding changed after host start is `pendingRestart`
   until it is applied or the host is deliberately restarted. `POST .../runtime-credentials/apply`
   asks the host's registered applier to recycle the provider's instances under the binding; the
   default host registers no in-process recycle and reports the binding as still pending. Both
   workstations show this state beside the bind action ("Check running instances", "Apply to running
   instances"). An apply result for an earlier selection cannot mark a newer selection as applied,
   even if the operator selects the original account again while application is in progress.
   Production changes to a bound selection, credentials, or connection first require host authority
   to stop new dispatches, drain in-flight work and dispose every instance holding the selected keys.
   The default host cannot prove that boundary: it returns `ProviderCredentialMaintenanceRequired`
   before changing credentials or ownership. Stop the installed host and perform reviewed offline
   credential maintenance before restarting. A custom applier may acknowledge a change only after
   its stop/drain operation succeeds. Cancellation or failure leaves the application state pending;
   conditional provider-owned OAuth refresh may still retain its exact returned generation while
   an in-flight request drains. Nothing activates hot.
5. A separate provider-wide OAuth token (access and refresh token) moves under the owned scope with
   the record during `.../credentials/migrate` and moves back on rollback; the receipt records
   `oAuthTokenTransferred`. The moved token is unverified like the record. Two provider-wide tokens
   for one provider, or a token already held by the target scope, refuse the migration.
6. After the owned record has been verified successfully under its new ownership,
   `POST .../credentials/finalize` with the migration identity retires the migration: rollback ends,
   the provider-wide record is released for new saves, and the receipt stays in the audit trail with
   `finalizedBy`/`finalizedAt`. Finalize is idempotent and refuses unverified, failed-verification or
   rolled-back migrations. Both workstations offer "Finalize migration" beside rollback.

The host revalidates the selected tenant, connection, provider, enabled state, account and environment
before reading secrets. Owned providers without an explicit selection block construction; missing
selected credentials never fall back to another connection, provider-wide record, config or environment.
Duplicate IDs, partial ownership, disabled connections and dangling defaults block. Removing a
connection leaves its host default dangling so removal cannot silently select legacy credentials.
Entirely legacy families retain their existing fallback policy.
The retained `ownershipRequiredProviders` marker survives connection deletion, including deletion
before a host default was selected. Removing ownership cannot implicitly re-enable legacy credentials.
Missing authoritative configuration blocks credential access. Restore the reviewed configuration,
including ownership markers and runtime selections, before retrying; an empty replacement config is
not a recovery procedure. A dangling runtime selection also blocks legacy setup and credential commands.

### Connection retirement

Deleting a connection retires it. The connection leaves routing, bindings, certification and (where
explicit ownership is required) runtime selections exactly as deletion did, but its configuration
record moves to `providerConnections.retiredConnections` with `retiredAt`, `retiredBy`, `enabled: false`,
`productionReady: false` and no credential reference. Its provider family, tenant, external account and
credential environment are kept so provenance receipts and accounting destinations still resolve to
the relationship they recorded:

- A retired connection ID cannot be re-enabled, changed or reused, in any letter case. Create a new
  connection instead.
- A backfill clone whose receipt names a retired connection stays `Unavailable` and says the
  connection was retired, rather than reporting a generic configuration change.
- A QuickBooks posting that selects a retired connection fails with a "connection was retired" error
  for the owning tenant.
- Retirement does not delete vault secrets. Remove them first with the scoped credential `DELETE`
  route so a retired connection holds no credentials.

Default QuickBooks, Xero and NetSuite accounting import adapters are legacy-only. Once their provider
family requires ownership, they report a disabled runtime and refuse credential access, including
after rollback. Their import requests do not yet select a tenant-authorized connection. Explicit
selected-connection verification remains available, but successful verification does not enable these
default import adapters. Tenant-aware accounting import selection and its independent review remain
rollout prerequisites. Separate OAuth-token runtime cutover also requires provider-specific evidence.
QuickBooks journal posting uses the scoped vault connection pinned in its
[book policy](external-gl-providers.md#set-the-book-policy). Posting rechecks the retained realm
and environment and rotates credentials in that exact connection.

For Plaid, the host authorizes a [new link](plaid-provider-operations.md#first-governed-link)
through `Plaid:FinancialSync:LinkTargets`. Plaid returns the item ID at token exchange.
Bank sync requires a [binding](#governed-plaid-synchronization) for that item and approval
of the pending mapping. Owned connections cannot fall back to global credentials.
Plaid transfers remain unavailable on owned connections, including those authorized for sync.
The legacy-only restriction also applies to default IB Flex remote statement retrieval and provider-module
compatibility testing. IB Flex file import remains available without remote credentials. Module tests
refuse before configuring or probing a provider, and module credential status cannot borrow environment
values for an owned family. Legacy sidecar import validates every provider in its batch before any
credential is imported; ownership conflicts preserve the sidecar for operator investigation.

### Reviewed migration and rollback

Stop affected provider activity and drain in-flight requests before changing ownership. The
configuration lease protects each credential access; it cannot revoke secrets already read by a
provider client or cancel an upstream request. Obtain a non-secret preview with
`GET /api/provider-routing/connections/paper-a/credentials/migration-preview?providerId=alpaca`.
Review provider, account and environment, and retain `auditMetadata.credentialGeneration`.
Environment-only fallback is not a retained vault generation and cannot be migrated by this command.

Submit `POST /api/provider-routing/connections/paper-a/credentials/migrate` with
`{ "providerId": "alpaca", "migrationId": "your-unique-operation-id", "expectedGeneration": "reviewed-generation" }`.
The command moves the complete retained record, resets verification, and records the authenticated
actor. The destination must be empty; environment/account must match retained evidence. Separate
legacy OAuth tokens require a provider-specific transfer and block this operation; they are never
copied or silently left active. No upstream token exchange occurs here.

Transfer and retry receipt publish in one encrypted vault generation. Both recovery generations
contain the transfer; corruption recovery cannot revive the unassigned copy. The audit journal
retains deferred appends for replay, with `auditPending` status. Retry the same command and operation
identity after a lost response; do not create a new identity to bypass a conflict.
An interrupted recovery-copy publication is repaired from the current committed generation by that
retry, including any later credential replacement. The retry neither restores the original secret nor
repeats the transfer audit event. If recovery-copy repair fails, keep activity stopped and correct the
storage fault before retrying. A failed publication must retain its last readable generation.

To undo an unrotated transfer, submit the same provider and migration identity to
`POST /api/provider-routing/connections/paper-a/credentials/rollback`. Rollback moves the retained
secret to unassigned ownership and resets verification. It does not remove the host binding or enable
runtime fallback: the selected scoped record remains unavailable. Changed/rotated/deleted scoped
generations, occupied legacy destinations, foreign owners and mismatched operations refuse rollback.
Never restore a pre-rotation vault backup: the provider may have invalidated that token. Repeated
migration or rollback commands return the retained receipt without repeating a later operation.

### Recovery after rollback

Rollback intentionally leaves the selected connection without credentials. Use the following recovery
sequence while affected provider activity remains stopped:

1. Retain the rollback receipt and the reviewed tenant, provider, connection, external account,
   environment and runtime binding. Read
   `GET /api/providers/connections?connectionId=paper-a` in the intended tenant session. Confirm that
   this selected connection is unavailable. The aggregate provider catalog may still describe the
   unassigned record; it is not evidence that the selected runtime is usable.
2. Decide which credential is authoritative. If the returned unassigned secret is still valid for the
   intended owner, obtain a **fresh migration preview** and review its current generation. Submit a
   **new, explicitly reviewed migration identity** to transfer that generation into the empty owned
   scope. Reusing the original rolled-back identity only returns its receipt and will not transfer
   again. A new identity is appropriate for this new recovery decision, never to bypass an uncertain
   result or a generation conflict.
3. If replacement credentials are required, save them through Settings with the connection selected,
   or through `PUT /api/providers/alpaca/credentials?connectionId=paper-a`. Do not repair an owned
   connection through a provider-wide route, environment variable or old vault backup. If rollback
   was refused because credentials changed or rotated, preserve the current scoped generation and
   repair that connection; do not attempt to restore the original token.
4. Check the retained connection and host binding again. If ownership needs correction, use the
   explicit owned-connection and binding commands with the reviewed identity. Retain before/after
   configuration evidence and operator attribution; the vault migration receipt does not separately
   audit the host-binding change. Reconstruct affected provider instances while activity stays stopped.
5. Verify through `POST /api/providers/alpaca/verify?connectionId=paper-a` and reread the selected
   connection. Retain actual upstream account/environment evidence and the credential generation used
   for verification. Resolve pending audit or storage failures, then obtain the authorized operator's
   release decision. The legacy-only accounting, Plaid transfer, IB Flex remote-fetch and module-test paths
   described above remain unavailable for owned families.

For interrupted commands, first retry the original provider, scope, migration identity and expected
generation. Do not infer rollback, successful verification or permission to resume from a transport
error, an immutable retry receipt, or a successful migration response alone. A concurrent ownership
change requires reloading and independently reviewing the retained connection before a new command.

Use canonical provider-scoped routes for new tooling and operator automation:

| Route | Method | Purpose |
|---|---|---|
| `/api/providers/{providerId}/credentials?connectionId={connectionId}` | `PUT` | Save credentials for the selected owned connection. |
| `/api/providers/{providerId}/credentials?connectionId={connectionId}` | `DELETE` | Remove credentials only from the selected owned connection. |
| `/api/providers/{providerId}/verify?connectionId={connectionId}` | `POST` | Verify the selected connection's current credential generation. |
| `/api/providers/{providerId}/verify-draft?connectionId={connectionId}` | `POST` | Test the proposed credentials for the selected connection before saving. |

Omit `connectionId` only for an entirely legacy provider family. Compatibility routes under
`/api/credentials/*` do not bypass ownership requirements and should not be used for new automation.

In provider setup, **Test** checks the draft for Alpaca, Polygon, Tiingo, or Finnhub. It leaves the
saved credential and its verification history intact. Choose **Save anyway** when setting up an
offline connection. The saved-credential panel shows the vault's rotation date beginning 14 days
before it is due. Re-verify the saved connection to retain verification evidence.

The legacy `/api/providers/{providerId}/test-connection` route saves any credentials supplied in
its request. Use `verify-draft` to check unsaved fields.

The Alpaca equity feed selector verifies recent SIP trades with the selected owned runtime
connection before saving SIP. Feed changes take effect when the host restarts.

### Create a connection from a template

Use a connection template to create a **new** owned connection with reviewed settings. Credential
editing for an existing connection still starts from the explicit connection selection above.

- **Browser:** **Data > Provider health > Add provider** opens the template catalog.
- **WPF:** the **Add Provider** wizard starts with the same tenant-owned catalog.

Both clients call the shared `/api/provider-routing/templates` routes, which require
`ManageCredentials`, `ManageProviders`, and `ModifyConfig` and a server-resolved tenant.

1. Choose a template. Built-ins cover paper brokerage (Alpaca paper), a real Alpaca
   account read without orders (live, `ReadOnly`), historical equities (Tiingo),
   options chains (Polygon), reference data (OpenFIGI), and research-only backfill (Stooq).
2. Review the settings, required capabilities, expected data semantics, suggested binding priority,
   and verification checklist. If the template changes after review, setup refuses to continue;
   reload and review again.
3. Open the scoped credential vault and enter credentials. Enter the provider account identity when
   the template requires one; it belongs to this connection only. The draft stays out of the
   connection inventory until it is saved.
   For Alpaca in the browser, you can open **Find the account number from its credentials** instead
   of typing the number. Meridian uses the credentials for one read-only request, fills in the
   account, and carries them into the vault step so you enter them once. The lookup saves nothing.
   For live credentials, confirm that they are live first.
4. Run **Test**. Alpaca verifies the account; Tiingo, Polygon, and OpenFIGI request a sample with the
   draft's credentials. Credential-free providers and adapters without scoped verification report
   what their setup check covers. Saving requires a passing test of the current credentials.
5. Save the connection, then complete the remaining checklist items. Activation and routing
   bindings are separate operator actions; saving from a template does not activate either.

Discard an abandoned setup from the dialog. Drafts expire after 24 hours, and the operator's next
setup removes their expired drafts and the matching vault records.

**Manage connection templates** imports and exports template JSON (schema version 1, up to 100
templates, 64 KB maximum). Import validates the whole file before changing the library and reports
each incompatible field. **Save as template** copies an owned connection's portable settings and
binding recommendation; it requires a new template name and a portable scope and never copies
secrets. See [provider connection templates](../../src/Meridian.Ui.Shared/README.md#provider-connection-templates)
for the contract detail.

#### When a saved connection is not routed

Saving a connection adds no binding, so the router never selects it. After you save one, and whenever you
select it in **Settings**, Meridian says which of these applies:

| State | Meaning |
| --- | --- |
| Bound | At least one capability is bound to it. If other connections are bound for the same capability, they are named, because a request may use one of them first. |
| Saved, not routed | No binding routes anything to it. |
| Backup only | It can stand in for another of your connections, and the policy allows it. |
| Bound, but unusable | It has bindings, but none can be used as configured. |
| Nothing to route | It offers no capability that needs routing. |

Choose the capabilities you want and select **Route to this connection**. In the desktop app, load the owned
connections under **Ownership administration** and select one; the button there routes everything offered.

- A new binding ranks after the ones a capability already has. If the connection is limited to a fund
  or account, its binding has the same limit, and is preferred for requests within it.
- Order capabilities are never offered here.
- **Reconciliation feed** is offered only when the connection is limited to one fund account. A wider one would
  report other accounts as covered.
- Account capabilities and the reconciliation feed are not offered while the connection syncs more than one
  account, because the binding cannot say which one it is for.
- The binding records who added it. A binding for account data also records which external account it is for. If
  you turn on a second account later, the binding still means the first; if you turn the first one off, the
  binding is skipped.
- An account capability is offered only when the connection is limited to one fund account, unless the policy
  allows a wider binding.
- A capability served by the host's default data source is not offered, because the binding would replace
  that default.
- Account sync does not use bindings. A brokerage connection can show **Saved, not routed** and still sync
  its linked fund accounts.
- Routing does not change which connection the running host uses.

To undo a binding, find it under **Current bindings**, select **Remove…**, read what will serve those requests
instead, and confirm. In the desktop app, select the binding, read the same text below it, then select **Remove
binding**. Removing the last binding for a capability lets the host's default data source serve it again, if there
is one. Order bindings are listed but not removed here, because open orders may depend on them.

Adding or removing a binding needs credential, provider and configuration administration.

## Certification and production readiness

Certification sets `ProductionReady` only when the vendor confirmed the connection's own scoped
credentials. Each run records one of three outcomes:

| Outcome | Meaning | `ProductionReady` | Expires |
| --- | --- | --- | --- |
| `Verified` | The vendor accepted this connection's credentials. | true | 30 days |
| `Unverified` | No vendor contact proved the connection: a streaming-only family, a family without a connection-scoped verifier, or a family-level availability probe. | false | 7 days |
| `Failed` | The vendor check failed, or the credentials are missing or have no owner. | false | 7 days |

Connection-scoped verification currently covers Alpaca (account probe), Tiingo, Polygon and
OpenFIGI (sample request), and accounting providers that bind a verifier to the connection, such as
QuickBooks. Every other family certifies as `Unverified`.

Most connections that used to show "ready" will therefore show "unverified". That is the honest
state, not a regression. Routes that require production readiness need a `Verified` connection; by
default these are `OrderExecution` and `BankStatements`.

Other changes in the same release:

- The connection API no longer accepts a caller-supplied `ProductionReady`.
- Legacy `DataSources` entries are never production ready.
- Unknown health is reported as unknown (no score) instead of a perfect 100. Trust snapshots show
  "Health is unknown" and "Unverified" signals.

A binding's `SafetyModeOverride` may tighten an account capability's policy but never relax it.
Account capabilities are order execution, execution history, balances, positions, cash
transactions, bank statements, and P&L streams. Routing ignores a relaxing override saved before
this rule existed and records that in the decision reasons. Enum fields that do not name a defined
member, including numeric strings, are rejected instead of falling back to a default.

## What a connection is set up to do

One connection can carry several capabilities that are used separately: a brokerage connection may
serve balances and positions while order execution is not set up, or not allowed. In the browser,
open **Settings**, select an owned connection in the provider's credential editor, and open **What
this connection is set up to do**. The same report is at
`GET /api/provider-routing/connection-capabilities` (requires credential-management permission; it
lists only the signed-in tenant's connections).

Each row is one capability:

| Status | Meaning |
| --- | --- |
| Set up | An enabled binding sends the capability to this connection and nothing in configuration blocks it. |
| No binding | The connection offers the capability but no enabled binding selects it, so it is never used for it. |
| Not routed: connection mode | Order execution on a `ReadOnly` or `Research` connection. Routing does not select it. |
| Needs an account-specific binding | The capability's policy requires a binding for one account and the bindings here are wider, so a request for an account is not routed. |
| Not routed: not production ready | The capability's policy requires a production-ready connection and this one is not. |
| Binding skipped | A binding names a capability the connection does not offer. |
| Binding skipped: account not available | Every binding for the capability names one account, and the connection does not list it or has it turned off. Turn the account on, or correct the binding. Order capabilities accept only the connection's own account. |
| Connection disabled | Nothing is routed to a disabled connection. |
| Reported only | One of the [financing and settlement facts](#financing-and-settlement-facts) below: read together with the account's balances. Nothing is routed by it, so it needs no binding and a template cannot request it. |
| Not offered | The provider's adapter does not read that settlement or financing fact. This is not a statement that there is none. |

**Offered because** says where the capability comes from. *Declared by the provider adapter*
means the provider's code in this build implements it; for an account capability the row names the
adapter and contract, for example `AlpacaBrokerageGateway implements IBrokeragePortfolioSync`.
*Assumed from the connection type* means only the type (brokerage, bank, custodian) implies it;
nothing has checked that this provider offers it.

Account capabilities are declared for Alpaca, Interactive Brokers (gateway), Robinhood, Plaid and
Interactive Brokers Flex statements. For these providers the declaration is complete: a capability
the adapter does not implement is not offered, whatever the connection's type. An Interactive
Brokers Flex connection reads statements and never offers order execution; Plaid offers balances,
cash transactions, bank lines and the reconciliation feed, and no positions, execution history or
orders. The Interactive Brokers gateway offers no cash transactions: it reads executions only, and
Flex statements are the source for its cash activity. The connection's type is still a ceiling on
any declaration: a data-vendor connection offers no account capability, only a brokerage connection
offers order execution, a bank connection offers no positions or execution history, and a custodian
connection offers no balances or cash transactions. A provider with no declaration keeps the
assumption from its type and is marked as assumed. Provider identifiers are matched as written:
a connection saved under another spelling of a provider (for example `ib` instead of `ibkr`) has
no declaration and stays assumed. A declaration is not a successful connection, not the
institution's permission, and not a statement that the connection's runtime path is enabled.

**Institution last reported** sets the institution's own statement beside each capability, from the
last retained account sync (`GET /api/provider-routing/connection-entitlements`; requires both
credential-management and trade-view permission and a company scope, and uses only fund accounts
the caller may see):

| Institution last reported | Meaning |
| --- | --- |
| Reported not blocked | For order execution: the institution said neither trading nor the account is blocked, on every linked account, in a read it certified complete. |
| Reported blocked | The institution said trading or the account is blocked on every linked account. |
| Reported blocked on some accounts | Linked accounts disagree, or one is blocked and another unreported. |
| Not reported | An account is linked but the institution did not say, or said "not blocked" in a read that was not complete. This is never read as permission. |
| No linked account observed | No linked account that you may see has a sync naming this connection. An account outside your access, or one linked before connections were recorded, is not included. |
| Reported by broker at *time* | For a financing or settlement fact: the last retained read of every linked account carried at least one such figure. The reason names the figures. It does not say that there is a loan or a borrow, or that one is permitted. |
| Reported by broker for some accounts at *time* | As above, for some linked accounts. The others are named and are unknown, not zero. |
| Not offered | The connection does not read that settlement or financing fact, so nothing about it is known. |
| Vendor last answered | For historical bars, quotes and trades: the last request of each kind made with this connection's key was answered. |
| Vendor last refused | The last request of each kind was refused: the key was not accepted, the plan does not include the data, or the request was not permitted. The reason gives the time and when it was last answered. |
| Vendor refused some requests | As above, for some kinds of request. The reason names each one. |
| No permission reported for this capability | Institutions report no permission flag for it. Balances, positions and the reconciliation feed show when an account read was last answered instead. |

A "not permitted" refusal (HTTP 403) can be the plan, the symbol or the dates asked for; the vendor does not say
which. A rate limit is not counted as a refusal. This is separate from provider health: a refused request still
counts as an error there. The record covers only requests made with this connection's own key since the host
started, and is marked stale after 24 hours. After you change the key or the plan, it updates with the next request.

A verdict for order execution also says **Stale: last said, not current** when any linked account's
report is older than the account sync's staleness limit (30 minutes by default) or dated more than
five minutes in the future. The verdict itself does not change: it is still what the institution
last said. The three reported-only facts are marked stale by the same rule, for the accounts that reported them. Each account in the response carries `freshness` (`Current`, `Stale` or `NotReported`),
the capability carries `staleEvidence`, and the report carries `staleAfterMinutes`. Sync the account
to learn what the institution says now. The same rule marks reports stale on the borrowing and
margin room read, so a report is never current on one screen and stale on another.

When a capability is **Set up** and the institution reports it blocked, the panel raises an alert.
The configuration is not changed and nothing is unbound: the alert is the institution's last
retained report, which may be out of date. A linked account whose provider or account number
disagrees with the connection's own is listed as not used as evidence. The report authorizes
nothing, and order admission does not read it.

**Behaviour change:** an Interactive Brokers Flex or Plaid connection typed as a brokerage was
previously assumed to offer order execution (and Plaid positions and execution history). It no
longer is; a binding that sends one of those capabilities to it is reported as **Binding skipped**
and is not routed. Alpaca and Robinhood brokerage connections now also offer cash transactions,
which their activity sync reads. New connection templates for Plaid no longer
request positions or execution history; a template saved earlier keeps what it requested, and the
router skips what the provider does not declare.

### Connections set up through an integration manifest

The provider list in Settings ends with **Connections set up through an integration manifest**. It
lists your organization's manifest connections, whether each import is active, and what it imports,
in the same capability words as other connections. If one is the same relationship as a connection
above, choose that connection under **Same relationship as**; reports then group both under one
institution. The link changes nothing else, and needs credential, provider and configuration
administration. These connections import records
on their own path: provider routing never selects them, and they cannot be backups. A connection
saved without an organization has no owner and is not listed.

### Whether the running host uses the connection

The host shares one adapter per provider, so a second connection to the same provider can be saved
and tested while nothing uses it. Account sync for Alpaca is the exception: it can read several
logins on one host. The table above the capabilities shows this for each path. The
same answer is in the **In this running host** column of **Institution and related connections**,
and in the `runtime` field of both reports.

| Used for | How the host chooses |
| --- | --- |
| Market data | The connection whose credentials the running adapter was built with. |
| Account sync | The connection selected for the provider in this host uses the shared adapter, in the environment that adapter reads. Any other Alpaca connection uses its own saved credentials. For other brokers, sync refuses every connection but the selected one. |
| Orders | The gateway configured for execution, or Meridian's paper simulator. An Alpaca or Robinhood gateway starts with the selected connection's keys, but order routing does not check the selection again. It does check whether the connection is enabled: see [Turning a connection off](#turning-a-connection-off). |
| Accounting import | QuickBooks, Xero and NetSuite. Import uses provider-wide credentials only, so it refuses every connection once the provider has an owned one. QuickBooks journal posting is separate and uses the connection named in the book policy. |
| Statement download | Interactive Brokers Flex. Download follows the same rule as accounting import. Importing a statement file needs no credentials and still works. |
| Bank linking and sync | Plaid uses the host's [link target](plaid-provider-operations.md#first-governed-link) for a new item and its [binding](#governed-plaid-synchronization) for bank sync. Host selection does not apply. **Not confirmed** means Meridian checks the credentials and the applicable mapping at use time. |
| Bank transfers | Plaid. Transfers follow the same rule as accounting import, even for a connection authorized for sync. |

| State | Meaning |
| --- | --- |
| In use | The running adapter is known to act for this connection: it was built with its credentials, or it is connected to its account. |
| Not in use | Something else is used, or the path refuses this connection. The reason says which. |
| Not confirmed | Nothing rules the connection out, but nothing proves the adapter acts for it. A brokerage adapter stays here until it connects and says which account it reached. |
| Not run by this host | This host has no such path. |

#### Turning a connection off

Disabling or retiring a brokerage connection stops new orders at once, without a restart, for its own
account and every other account it lists. Meridian finds the connection by provider, external account and environment, using the
account the running order gateway is connected to.

- **Refused:** every new order, including one that would close a position, and any change to a working
  order's price, trail or size upwards. The order preview shows the reason.
- **Still allowed:** cancelling an order, cancel-all, the kill switch, recovery, and reducing the
  quantity of a working order. The request may repeat the price the order already has; it is then
  risk-checked like any request with a price. Orders already at the broker stay there until you
  cancel them.
- If another enabled connection names the same account and environment, orders continue, with three
  exceptions:
  - **Read-only connections.** A connection's mode is `ReadOnly` unless you set it. If a connection in
    `Paper` or `Live` mode names the account, or did before it was retired, only connections in those
    modes count. An enabled `ReadOnly` or `Research` connection then does not keep orders going. If no
    connection for the account is, or was when it was retired, in `Paper` or `Live` mode, the mode is
    ignored and any enabled connection allows orders. Changing a connection to `ReadOnly` therefore
    does not stop orders by itself; disable it instead.
  - **An account that has its own connection.** If the connection whose external account is this account
    is disabled, another login that only lists the account does not keep its orders going. If its own
    connection was retired, an enabled login that lists it can take over. A `ReadOnly` login cannot take
    over from a `Paper` or `Live` connection, so save the login with `connectionMode` `Paper` or `Live`
    **before** you retire the account's own connection. Retiring cannot be undone.
  - **Connection type.** An enabled connection that is not of type `Brokerage` counts only when no
    current `Brokerage` connection names the account.
- **Connections of every tenant on the host count**, because the host has one order gateway. A connection
  another organization saved for the same account can stop your orders, or keep them going after you
  disable yours. You cannot see or change it, so the refusal says it may belong to someone else. Ask
  whoever runs the host to check the saved connections.
- The connection's type does not matter for stopping orders. `live` and `production` mean the same
  environment, as do `paper` and `sandbox`; any other label is treated as a possible match.
- If the gateway does not say which account it reached, Meridian checks every account it could have
  reached. An Interactive Brokers login with several accounts never says which. Orders stop for **all**
  of them when no connection is enabled, or when one account still has an enabled connection but the
  rules above refuse its orders. Examples are an account whose own connection is disabled while a login
  lists it, and an account whose `Live` connection is disabled while a `ReadOnly` one stays enabled. An
  account whose connections are all off does not stop the others. To clear it, enable the disabled
  connection, or replace it as described above.
- A connection with no external account cannot be matched, so disabling it does not stop orders. A
  gateway that no connection names keeps running on provider-wide credentials.
- If the connection settings cannot be read, or their file is missing, new live orders are refused until they can. An order
  session the broker has verified as paper continues: an Alpaca paper account, or an Interactive Brokers
  session in which every account the broker reports is a `DU` paper account. The paper setting alone is
  not enough, and every other gateway is treated as live.
- Updating a connection without sending `connectionMode` keeps its saved mode.

Meridian's paper simulator uses no broker connection and is not affected. In production and packaged
builds, a connection that is selected for this host cannot be disabled while its adapter is running;
the change is refused with a maintenance conflict. Use the kill switch to stop trading there.

**Upgrade note (2026-12-24):** before this version, disabling a connection did not stop orders. After
the upgrade these setups refuse new orders, closing orders included. Check for them first:

| Setup | What to do |
| --- | --- |
| The account's only connection is disabled or retired, even if you turned it off only to stop syncing. | Enable it. If it was retired, add a new connection in the same mode. Where one login lists several accounts, turn off the single account to stop only its sync. |
| A `Paper` or `Live` connection for the account is disabled or retired, and the one still enabled is `ReadOnly` (the default) or `Research`. | Save the enabled connection with `connectionMode` `Paper` or `Live`, or enable the other one. |
| A disabled `Brokerage` connection shares the account with an enabled connection of another type. | Enable the brokerage connection, or retire it and check the mode of the one that is left. |
| The account's own connection is disabled, and another enabled login lists the account. | Enable the account's own connection. To let the other login take over instead, first save that login with `connectionMode` `Paper` or `Live`, then retire the account's own connection. Retiring cannot be undone. |
| An Interactive Brokers login reaches several accounts, and one that still has an enabled connection is in one of the setups above. | Correct that account. Until then, new orders are refused for every account of the login. |
| A live host has no settings file, or cannot read it. | Restore the file. Orders resume without a restart. |

#### Syncing several logins at one broker

To read two Alpaca accounts, or a paper and a live account, on one host:

1. Save a brokerage connection for each login, with its external account and environment, and save
   and test its credentials.
2. Link each fund account to its connection when you link the brokerage account. The link takes the
   connection's environment.
3. Sync each fund account. Each keeps its own snapshot, history and failures, so one login failing
   does not change the other.

This is read-only. Orders still go to the one gateway configured for execution.
Sync refuses a connection that is disabled, belongs to another tenant, was not set up for account
data, or has no saved credentials, and never falls back to the host's keys. It discards the result
if the keys reach a different account. Such a connection shows **Not confirmed** because nothing
stays signed in between syncs. Each login has its own rate limit at the broker.

**Check broker access** in Portfolio, and account discovery, read each connection's account list with
the same credentials and report each connection on its own row, so one failed login does not hide
the others. An administrator's list also covers the tenant's connections that no fund account is
linked to yet. Each listed account names its connection; give that connection when you link it.

#### Several accounts behind one login

An Interactive Brokers login can manage several accounts. Save one connection and list them, instead of
one connection per account.

In the browser, open **Settings**, choose the provider and the owned connection, and open
**Accounts behind this login**:

1. Choose **Find accounts**. Meridian asks the provider, with that connection's own login, which
   accounts it reaches. It saves no account.
2. Turn **Sync** on for each account you want, then choose **Save accounts**.
3. Link each fund account to the connection and its account number.

If the accounts cannot be read, the panel says why and offers no new account:

- Interactive Brokers and Robinhood have one sign-in per host. Bind the connection as the host runtime
  credential and restart the host first.
- Alpaca reads with the connection's own saved credentials, so save them first.
- A login that does not reach the connection's own account is treated as another login. Its accounts
  are not shown.

A save is refused if someone else changed the list after you opened it. Find the accounts again and
choose again. Finding and saving need credential, provider and configuration administration.

In the desktop app, open the credential page, load the owned connections under **Ownership
administration**, select one and open **Accounts this login reaches**. Add, name or remove accounts, turn
**Sync** on or off, then save. The desktop app does not ask the provider for accounts, so type each number
exactly as the provider reports it. If the list changed first, load the connections and edit again.

If a binding names an account you turn off or remove, routes that depend on it can be refused.

To save the list without either screen, send it with the connection to
`POST /api/provider-routing/connections`:

```json
{
  "connection": {
    "connectionId": "ib-main", "providerFamilyId": "ibkr", "displayName": "IB main",
    "connectionType": "Brokerage", "externalAccountId": "U100",
    "accounts": [
      { "externalAccountId": "U100", "displayName": "Main fund" },
      { "externalAccountId": "U200" },
      { "externalAccountId": "U300", "enabled": false }
    ]
  },
  "environment": "live"
}
```

- The example leaves out `connectionMode`, so a new connection is saved as `ReadOnly`. Send `Paper` or
  `Live` if this login is to replace a `Paper` or `Live` connection for one of its accounts. Otherwise new
  orders are refused once that connection is turned off.
- Include the connection's own `externalAccountId`. It identifies the login and cannot change later.
- Link each fund account to `ib-main` and to its own account number. Each one syncs, and succeeds or
  fails, separately.
- `"enabled": false` stops account sync for that account only. It does **not** stop orders. Turning off
  the whole connection does: it stops new orders for every account on this list.
- If a listed account also has a connection of its own, that connection decides its orders. See
  [Turning a connection off](#turning-a-connection-off).
- An update that leaves `accounts` out keeps the saved list. To go back to one account, send a list that
  holds only that account.
- An account that is not on the list is refused, even when the login reaches it.
- Existing connections have no list and work as before, with one account.

A binding can send a capability to one listed account instead of the whole connection. Set
`externalAccountId` on the binding in the host configuration, spelled exactly as the connection lists it:

```json
{ "bindingId": "fund-a-balances", "capability": "AccountBalances", "connectionId": "ib-main",
  "externalAccountId": "DU-2", "target": { "accountId": "..." } }
```

- Bindings without it work as before.
- If the connection does not list the account, or has it turned off, routing skips the binding and says
  so in the route preview. It never uses another account instead.
- The best-matching binding that names an account decides which account the route is for. The most specific
  target wins, then the lowest priority number, then the order in the file. If that binding is skipped or
  blocked, the route is refused, even when a second binding names another account or a broader one names
  none. The route preview and the reconciliation check give the reason. To move the route on purpose, change
  or disable that binding.
- Another account's failed sync does not make this binding's route unhealthy. After a failed discovery or
  test, a later successful sync of any account shows that the shared login works again.
- The provider comparison and failover pages show account numbers only to users who can manage credentials.
- A backup is used only when it also lists the account.
- Order capabilities accept only the connection's own `externalAccountId`.
- The binding does not choose what account sync reads: each fund-account link still names its own account.

#### What a connection's health means

The Provider Connection Center shows each connection's health from its own last credential test,
account discovery and account sync, with how long ago that was. Another connection at the same broker
never affects it. For example, `impaired: last sync failed (Unauthorized) · 3h ago` means the broker
refused this login three hours ago.

- A failure stays until the same check, or a deeper one, succeeds: a sync clears a failed sync,
  discovery or test, but a passing test does not clear a failed sync. Fix the cause, then sync again.
- When a connection lists several accounts, it is impaired while any account that is turned on has a failed
  sync, for example `impaired: last sync failed for 1 of 4 accounts (Unauthorized)`. Only that account's
  next successful sync, or turning it off, clears it.
- **unknown** means nothing has been read with the saved credentials yet. It is not a failure. A healthy
  connection returns to unknown when you replace or delete its credentials: test or sync it again.
- A problem with Meridian's own saved activity files does not change health. The sync's warnings report it.
- Health does not expire. Read the age before relying on an old success.
- While a connection is impaired, tenant routing prefers a healthy backup where the policy allows
  one, and refuses the connection where the policy forbids failover. Syncing it still works.

**In use** does not mean an order would be accepted: approvals, limits and readiness checks still
apply. Reading the report connects to nothing.

The rest of the report describes Meridian's configuration. It does not show what the institution has granted
the account (for example options approval or margin), and it does not show whether the connection
is reachable; use the route preview and certification for those. A status describes routing. It is
not the order gateway's own control, and a "Set up" row still applies only to requests inside its
binding's scope.

### What the broker reports

For a brokerage connection the panel also shows **What the broker reports for linked accounts**:
the broker's own statement from the last sync of each fund account linked through the connection.
It lists the account status, margin type, trading, account and transfer blocks, short selling,
options level, restrictions, cash, buying power, margin debit, maintenance margin and excess
liquidity, with the time the broker was read. The same data is at
`GET /api/portfolio/broker-reported-accounts` (requires trade-view permission and a company scope;
it lists only fund accounts the caller may see).

- **Not reported** means the broker did not say. It never means no, none or zero. Interactive
  Brokers' account summary carries no account status, margin type, trading, account or transfer
  blocks, short-selling permission or options level, so those read "Not reported" for an
  Interactive Brokers account.
- **Margin debit** is what the broker's figures show is borrowed. For Alpaca, a single-currency
  account, it is the debit cash balance, and zero when cash is not negative. For Interactive Brokers
  it is the net debit of the base-currency cash figure; when that figure is a net credit the debit
  reads "Not reported", because a net credit can hide a debit in another currency. Buying power is
  shown separately and is never treated as cash or as debt.
- After a failed read the last good report stays, with the time the broker was actually read.
- A link made before a sync recorded this shows "no account report retained" until the account
  syncs again.
- The broker's statement is shown beside Meridian's configuration and is not merged with it. A
  capability can be set up in Meridian while the broker reports the account as blocked, and the
  reverse.

**Behaviour change:** a brokerage connection in `ReadOnly` or `Research` mode no longer produces an
order-execution route, including in route previews and as a failover target. Its balances,
positions, execution history and reconciliation feed are unaffected. A connection that should take
orders must be in `Paper` or `Live` mode. Setup from a paper, sandbox, live or production
environment already selects those modes; a brokerage connection created with no environment is
`ReadOnly`.

### Financing and settlement facts

These rows say what financing data a connection gives, apart from its balances. Each figure belongs to one
row. They are read only: nothing here borrows, repays or moves collateral.

| Row | Figures | Read by |
| --- | --- | --- |
| Settlement status | Settled or unsettled cash. | Interactive Brokers, Robinhood, Flex |
| Margin loan | The amount owed on margin. | Alpaca, Interactive Brokers, Robinhood, Flex |
| Margin requirements | Initial margin, maintenance margin, excess liquidity. | Alpaca, Interactive Brokers, Robinhood, Flex |
| Securities borrow | Status, rate, cost or recall date of stock borrowed or lent. A short position alone is not a borrow term. | Robinhood, Flex |
| Borrow availability | The quantity the broker says can be borrowed. It is not a locate. | Robinhood, Flex |
| Collateral holdings | Collateral against securities borrowed or lent. | Robinhood, Flex |
| Financing terms | A loan's or facility's limit, rate basis or maturity. | None yet |

"Read by" means the adapter carries the figure when the institution sends it. After an upgrade, borrow
availability and collateral show **Not reported** until the account's next sync.

## Institutions and same-institution backups

One institution is often reached through more than one connection: a trading gateway and a
statement service, a paper login and a live login, or two accounts. Meridian treats connections as
one institution only when you state the same institution on each of them. It never infers this
from the provider, the display name or the account number.

In the browser, open **Settings**, select an owned connection in the provider's credential editor,
and open **Institution and related connections**. The same view is at
`GET /api/provider-routing/institutions` (requires credential-management permission; it lists only
the signed-in tenant's connections). It shows:

- the institution the connection states, and the other connections that state it;
- each account reached there, once, with the connections that reach it;
- which connection provides each capability, and which capabilities send instructions;
- for every backup a binding lists, whether routing would use it and why not.

To state or correct the institution, type it in the **Institution** field and choose **Save
institution**; clear the field to remove it. This changes the label only (the account, credentials,
mode and bindings are untouched) and needs credential, provider and configuration administration.
The API is `PUT /api/provider-routing/connections/{connectionId}/institution`. Case and spacing are
ignored when labels are compared; any other difference ("IBKR" and "Interactive Brokers") is a
different institution. A retired connection keeps the label it was retired with.

### What `SameInstitutionOnly` does

`SameInstitutionOnly` is the default policy for reconciliation feeds and can be configured for
other capabilities. When the primary connection is unreachable, routing uses a backup listed on
the binding only if all of these hold:

| Check | Why |
| --- | --- |
| Both connections state the same institution | A backup at another institution is another counterparty's data. |
| Both name the same external account, or neither names one | Otherwise the answer would describe a different account. Account identifiers are compared exactly. |
| Neither is paper while the other is live, and their credential environments match. If only one states an environment they do not match; if neither does, a paper connection matches only another paper connection | Simulated and production evidence are never substituted for each other. |
| Both belong to the same tenant | One owner's connection never stands in for another's. |

A backup that fails a check is not used, and the route preview names the check under skipped
candidates. If no backup qualifies, an unreachable primary is not routed at all. A backup is used
only while its primary is unreachable: it does not take over because the primary is not production
ready or is waiting for approval.

Before this release `SameInstitutionOnly` behaved exactly like `NoAutomaticFailover`: no backup was
ever used. If a binding under this mode lists backups, check the view above to see which of them
now qualify. `SameInstitutionOnly` is weaker than `NoAutomaticFailover`, so a binding can no longer
use it to override a `NoAutomaticFailover` policy on an account capability; an override saved
earlier is ignored and the decision reasons say so.

The view also marks a backup as not used when its primary is disabled or does not offer the
capability, when the backup is disabled or does not offer it, and when the policy requires a
production-ready connection that the backup is not.

Routing for a signed-in tenant does not yet observe that tenant's connection health: the default
host reports it as unknown, which routing treats as reachable. On that host a tenant's route never
fails over, so "used when the primary is unreachable" describes the policy. A route with no tenant,
or a host with an ownership-aware health source, does fail over.

The view is Meridian's configuration. It is not evidence of what the institution permits, holds or
owes, and it reports no balance, exposure or health.

## Custom REST sources and paging

A REST integration manifest states how each endpoint pages. Runs follow cursor paging only: the
endpoint must declare both where the next cursor is in the response and which query parameter sends
it back. A run is refused, before any request is sent, when an endpoint declares page-number, offset
or next-URL paging, or cursor paging with either half missing. Earlier, such an endpoint was read to
its first page and the result was treated as the whole population.

Runs captured from such an endpoint before this change no longer count as complete source evidence,
so they cannot be promoted or activated; fetch again after correcting the manifest. Declare `None`
only when a response is never paged.

Meridian cannot tell how a source really pages. An endpoint that declares cursor paging against a
source that pages some other way returns no cursor, is read to its first page, and reads as complete.
The built-in templates declare cursor paging by default, so check the paging declaration against the
provider's documentation before relying on a custom REST source.

An OpenAPI import declares cursor paging only when the description shows both a cursor query parameter
and a next-cursor response field. Otherwise it warns with `openapi.pagination.unconfirmed` and leaves
the cursor blank, so the endpoint cannot run until you state how it pages. Manifests imported earlier
kept a guessed `$.nextCursor`; check those by hand.

A path in `baseUrl`, such as `/v2` in `https://api.example.com/v2`, is added to each endpoint path that
starts with `/`, unless that path is `/v2` or begins with `/v2/`. So `/positions` is sent as
`/v2/positions`, and `/v2beta/positions` as `/v2/v2beta/positions`. This applies to manifests written by
hand as well as to imported ones. If a hand-written manifest has a path in `baseUrl` but its endpoints
need a different one, remove the path from `baseUrl` and write the full path in each endpoint.

### Signing in to a custom REST source

A manifest connection names its secret in `credentialSecretRef`. The host supplies the value; the
manifest, its evidence and the logs never hold it. For the reference `acme-key`, set all three variables
on the host process:

| Variable | Value |
| --- | --- |
| `MERIDIAN_INTEGRATION_SECRET__ACME_KEY` | The secret |
| `MERIDIAN_INTEGRATION_SECRET__ACME_KEY_ORIGIN` | The HTTPS origin it may be sent to, for example `https://api.example.com` |
| `MERIDIAN_INTEGRATION_SECRET__ACME_KEY_TENANT` | The ID of the one tenant whose connections may use it. Case and surrounding spaces do not matter |

The name is the reference upper-cased, with every character other than a letter or digit replaced by
`_`. A reference cannot end in `-origin` or `-tenant`, or in the same word after `_`, `.`, `:` or `/`. The
secret is sent only to that origin and only for that tenant, because a manifest is tenant-written: it
could otherwise name another connection's secret and a different address, or read another tenant's data
at the same address. To give two tenants a key at one provider, use two references.

If any of the three is missing, or the tenant is not yours, no credential is sent. The reason names the
variables to set. It is the same in each case, so it does not show whether another tenant uses the
reference.

| Manifest auth type | Sent as |
| --- | --- |
| `BearerToken` | `Authorization: Bearer <secret>` |
| `Basic` | `Authorization: Basic`, from a secret written `user:password` |
| `ApiKey`, `CustomHeader` | The header named in auth metadata `headerName` |
| `OAuth2`, `ClientCredentials`, `Certificate` | Not supported; no credential is sent |

A header the manifest already declares is not replaced. When no credential could be sent and the source
answers 401 or 403, the run's issue and the workbench say why, even if the answer is empty or not JSON.
A schema drift check refuses a retained error answer, because it shows nothing about the record format.

## Quick credential validation checklist

1. Start or inspect the host using [preflight startup](preflight-checklist.md#mandatory-command-set).
   Keep the source host in terminal 1. In terminal 2, complete
   [operator sign-in](preflight-checklist.md#authenticated-evidence-collection) to create the session.
2. Inspect masked effective configuration and the current tenant's provider connection rows:

```powershell
Invoke-RestMethod "$meridianBaseUrl/api/config/effective" -WebSession $operatorSession
Invoke-RestMethod "$meridianBaseUrl/api/providers/connections?connectionId=paper-a" -WebSession $operatorSession
```

3. In Settings, save or rotate the selected connection's credentials, then use its verification
   action. Confirm the expected account and environment. These mutations use the session and CSRF
   protections; an API key alone does not supply the required company/tenant scope.

4. If startup logs show credential warnings, stop and correct the configuration before enabling paper/live workflow.

5. For source/test evidence before promotion, run the Wave 1 provider packet automation from the
   repository root. It builds and runs the registered test slices; it does not replace a credentialed
   account verification or create human operator sign-off:

```powershell
pwsh ./scripts/dev/run-wave1-provider-validation.ps1
```

6. Require DK1 operator sign-off artifacts before paper/live rollout:

- `artifacts/provider-validation/_automation/<yyyy-mm-dd>/dk1-operator-signoff.json`
- `artifacts/provider-validation/_automation/<yyyy-mm-dd>/wave1-validation-summary.json`

## Credential incident workflow

- **Expired / rejected credentials**: rotate the selected vault record, verify the connection, and
  rerun the impacted provider tests. Update environment values only for an intended fallback path.
- **Wrong account / entitlement**: validate account binding through provider integration tests and status surfaces; isolate by provider and disable non-essential routing during triage.
- **Configuration precedence issues**: identify the selected connection and credential source first;
  a stored record is not repaired by setting a different environment alias.
- **Persistent startup mis-read**: retain the sanitized connection status, repair the selected
  credential/configuration source, restart if environment settings changed, and verify again.
- **`401/403`**: reauthenticate or correct the operator's permission/company assignment using
  [preflight recovery](preflight-checklist.md#failure-and-recovery).

## Expected result

The selected connection reports a successful verification for the intended provider account and
environment, and required readiness blockers clear. The effective-config endpoint reports masked
configuration, but its `env:...` annotations alone do not establish which vault record a scoped
provider used. Retain connection identity, verification time/outcome, and the sanitized readiness
response; a passing test packet alone does not prove live credentials are usable.

## Evidence required for operator handoff

For any credential-impacting change, include:

- Validation packet and summary for the changed provider.
- Readiness/inbox snapshot evidence in the same run.
- Missing or partial sign-off owners in the DK1 packet if applicable.

For ownership migration or rollback, also retain:

| Evidence | Required observation |
| --- | --- |
| Account and environment | The selected connection's actual provider response matches the intended external account and environment; declared scope alone is insufficient. |
| Generation and operations | Preview generation, immutable migration/rollback receipts, replacement generation when applicable, and completed audit replay agree. |
| Reconstruction | Affected activity was stopped, in-flight requests drained and old provider instances discarded; reconstructed instances use the retained host binding. |
| Recovery drill | On the supported Windows user/host, interrupted publication and restart preserve the selected ownership, current replacement and recovery copy; no unassigned/config/environment fallback occurs. |
| Refusals | Wrong tenant/account, concurrent ownership change, stale generation and rollback after replacement refuse without changing unrelated records. |
| Runtime eligibility | Governed Plaid links need a host target for enrollment and an approved mapping before sync. Owned accounting imports, Plaid transfers, IB Flex remote retrieval and module compatibility tests remain blocked. |

Use this in the support/evidence handoff index for promotion decisions.

## Plaid-specific handling

Plaid is a credential-managed provider family for bank, cash, reconciliation, identity/auth,
investment evidence, and sandbox transfer testing. Operator setup and sync behavior lives in
[Plaid Provider Operations](./plaid-provider-operations.md).

Production Plaid credentials do not imply live transfer approval. Live transfers require a separate
readiness flag plus treasury and compliance sign-off before transfer creation is allowed.

## Provider-integration actor audit

Before PR rodoHasArrived/Meridian-main#3754, the provider-integration routes stored the actor the
client sent: `approvedBy`, `savedBy`, `importedBy`, `requestedBy`, `checkedBy`, `reviewedBy`. The
browser sent the workstation session's desk label ("Meridian Operator" or "<strategy> Desk") or a
Settings placeholder ("settings-operator", "settings-screen"). The routes now record the signed-in
operator, but records written earlier may not name a person. That includes the activation approver
on a manifest version.

These records are not backfilled:

- **No source:** nothing else recorded who made those requests.
- **Pinned digests:** `approvedBy` is part of each immutable manifest version's `contentDigest`.
  Rewriting it would break the references that readiness reviews and connections pin to.

List them with the read-only audit. It reads the file store under `<data root>/_integrations`
(including tenant partitions) and never writes:

```bash
python3 build/scripts/audit_provider_integration_actors.py --data-root <storage root> --format json
```

- Add `--extra-label "<label>"` for any custom session display name the host used.
- `--fail-on-findings` exits 1 when anything is flagged.
- Each finding names the file, the field's JSON path, the stored value, why it was flagged, and the
  nearest timestamp.

To keep the finding with the data, flag the records in place from **Settings → Provider management
(advanced) → Unverified actors → Scan for unverified actors**, or by calling the API:

- `POST /api/workstation/provider-integrations/actor-flags/scan`, which needs provider configure
  permission. Its optional body is `{ "extraLabels": [...] }`.
- `GET /api/workstation/provider-integrations/actor-flags` returns the flags.

The scan covers the signed-in tenant's partition and applies the same rules as the script. For each
finding it appends an "actor unverified" flag beside the record, under the store's `actor-flags`
category:

- **Never rewritten:** the flagged record keeps its content and digest.
- **Append-only:** a flag is never changed or removed, and re-running the scan adds only new findings.
- **Attributed:** each flag records the signed-in operator who ran the scan.

Records outside tenant partitions (the legacy store root) are covered by the script only.

Treat a flagged approval or review as unattributed. Re-approve or re-review it through the
governed flow if the decision still matters; the new version records the signed-in operator.

## Legacy links moved into canonical lane

- [Provider credential management (legacy source)](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/operations/provider-credential-management.md)
- [Interactive Brokers setup archive](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/interactive-brokers-setup.md)
- [Alpaca setup archive](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/alpaca-setup.md)

## Governed Plaid synchronization

Use [Plaid provider operations](plaid-provider-operations.md) for the initial link,
pending item recovery and confirmed removal. [Investment comparisons](plaid-provider-operations.md#investment-holdings)
require an explicit scoped investment mapping and separate consent for each read.

For a new bank, start with [`Plaid:FinancialSync:LinkTargets`](plaid-provider-operations.md#first-governed-link).
Wait for the item and account IDs from Link. The host administrator then configures
`Plaid:FinancialSync:Bindings` for bank sync. A pending item stays blocked until an
authorized operator confirms the displayed mapping. Existing active bindings keep working.
Each entry pins `TenantId`, `CompanyId`, `ConnectionId`, `ExternalAccountId`,
`Environment`, `ItemId` and an `Accounts` array of external account IDs and Meridian
account IDs. These are identifiers only. Keep credentials in the scoped provider vault.
Use the same environment and external account as the enabled provider connection.
The item token must be stored in that connection's vault record. Configure one owner
per item and one source per target bank account. A revoked connection, an ambiguous
mapping, or changed credential generation stops the operation. Correct the binding
or renew consent before retrying. Scoped connections cannot fall back to global
credentials. Transfer authorization remains separate. Live connectivity is untested.
