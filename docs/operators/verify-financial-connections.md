# Verify a bank or brokerage connection

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28

Use this check to find out whether an existing credential or local gateway can read the account you selected.
Each invocation checks one provider, environment and product. Only `--read-only` contacts a provider.
The command runs separately from the workstation. It never opens the application vault, creates a link,
changes a mapping, advances a saved cursor, imports data, places an order or moves funds.

**Evidence status.** The verification paths are `synthetic-verified` and `live-untested`.
A provider run applies only to the selected target and read at that time. Keep a dated receipt
privately if you record `live-verified` for that scope.

## Before the read

1. Obtain authorization for this account, product and environment. Start with a sandbox or paper account
   where available. A production request can incur charges and use provider rate limits. Ensure you are
   authorized to see every account returned by the credential, including account lists and TWS callbacks.
2. Build from a trusted checkout **before** injecting any secrets. Use .NET 10. The TWS build requires
   the additional vendor option described below.
3. In a private, short-lived process, have your secret manager supply only the selected settings below.
   Keep credentials and identifiers out of shell arguments, history, project files, shared CI, diagnostic
   traces and screenshots. Use the least privileged credentials available. Keep HTTP tracing off.
4. Check the configuration offline. Review the target, then issue the separate read command only if
   the account and environment are correct. Close the process and clear any injected settings afterward.

```bash
dotnet build tools/providers/FinancialConnectionCheck/FinancialConnectionCheck.csproj
check=tools/providers/FinancialConnectionCheck/bin/Debug/net10.0/FinancialConnectionCheck.dll
dotnet "$check" --help

# After private injection of settings for a Plaid sandbox item
dotnet "$check" --check-config plaid-bank:sandbox

# Explicit opt-in for this run only
dotnet "$check" --read-only plaid-bank:sandbox
```

To check a broker, use the same two commands with a target such as `alpaca:paper`.
There is no default provider, wildcard or automatic fallback to host credentials.
The account identifiers in these settings come from the institution. Meridian fund-account IDs do not apply.

## Choose the scope

Each row gives the full environment variable prefix and the suffixes to append. For example, Alpaca's
account number belongs in `MERIDIAN_VERIFY_ALPACA_ACCOUNT_ID`.

| Target | Variable prefix | Required suffixes | Read and limits |
| --- | --- | --- | --- |
| `plaid-bank:sandbox` or `plaid-bank:production` | `MERIDIAN_VERIFY_PLAID_` | `CLIENT_ID`, `SECRET`, `ACCESS_TOKEN`, `ITEM_ID`, `ACCOUNT_IDS` | Checks the exact set of shared depository accounts, then requests current balances and currencies. |
| `plaid-transactions:sandbox` or `plaid-transactions:production` | `MERIDIAN_VERIFY_PLAID_` | Same five Plaid settings | Checks the deposit scope, then reads the first transaction sync page. No pagination or cursor retention. |
| `plaid-investments:sandbox` or `plaid-investments:production` | `MERIDIAN_VERIFY_PLAID_` | Same five Plaid settings | Requires separate investment consent. Requests holdings for exactly one investment account. Unknown currency remains unknown. |
| `alpaca:paper` or `alpaca:live` | `MERIDIAN_VERIFY_ALPACA_` | `KEY_ID`, `SECRET_KEY`, `ACCOUNT_ID` | Use the matching Trading API key pair and account number. Reads the account and positions from the selected paper or live host. |
| `snaptrade:live` | `MERIDIAN_VERIFY_SNAPTRADE_` | `ACCOUNT_ID`, `ACCESS_TOKEN` | Use the open investment account UUID and a read-scoped OAuth token. Reads the account list, balances and positions. |
| `schwab:live` | `MERIDIAN_VERIFY_SCHWAB_` | `ACCOUNT_ID`, `ACCESS_TOKEN`, `CURRENCY` | Use the account number and externally issued Trader API bearer token. Confirm USD denomination before setting `CURRENCY=USD`. Resolves the account hash, then reads that account with positions. |
| `ibkr-web:gateway` | `MERIDIAN_VERIFY_IBKR_WEB_` | `ACCOUNT_ID` | Manually sign in to the trusted Client Portal Gateway on `https://localhost:5000`. Select a supported non-paper account. Reads accounts, positions and the base ledger. |
| `ibkr:paper` or `ibkr:live` | `MERIDIAN_VERIFY_IBKR_` | `ACCOUNT_ID`, `CLIENT_ID`, `PORT`, `READ_ONLY` | Uses the local TWS or IB Gateway socket. Checks the managed account environment and reads the account summary and positions. See below. |
| `robinhood:bridge` | `MERIDIAN_VERIFY_ROBINHOOD_` | `ACCOUNT_ID`, `ACCESS_TOKEN`, `BRIDGE_PORT` | Checks an operator-managed HTTPS bridge on localhost. Uses its bearer token to read `/accounts` and `/accounts/{accountId}/portfolio`. Requires a complete snapshot dated within five minutes. This verifies the bridge only. |

Plaid requires an existing access token for the selected environment. Do not use a public token,
Link token or credentials from a pending or revoked connection. For deposits supply **all** shared
account IDs as a comma-separated list without spaces or duplicates. Mixed-account items fail the
deposit check. An expired consent, incorrect item, unexpected account or incomplete financial response
cannot pass. A zero current balance is valid. A first sync page without a usable cursor gives no
verification evidence. Allow the institution to finish preparing the item before trying again.

For TWS, [install the vendor SDK](provider-onboarding-interactive-brokers.md) and build the same project
with `-p:EnableIbApiVendor=true`. A smoke or simulator build cannot verify a session. Enable **Read-Only API**
in the trusted gateway before setting `READ_ONLY=1`. That setting records your confirmation. It cannot
change or independently establish the server setting. Use a unique positive client ID and a loopback
session at `127.0.0.1`. TWS returns data for the entire login, so the managed-account list must
contain only your selected account. A session change invalidates the result. Paper accounts use a `DU` number and port 7497 or 4002. Live accounts use a
`U` number and port 7496 or 4001. The standard session handshake obtains an order identifier. The
check sends no order instruction.

For both HTTPS gateways, verify the local service and its trusted certificate first. The bridge accepts
ports 1024–65535 except 5000, reserved here for Client Portal. Never disable certificate verification.
All HTTP reads use fixed HTTPS destinations, with redirects, cookies and proxies disabled. Each response
is limited to 8 MiB. HTTP requests have a 25-second timeout within a 45-second run budget.
The TWS vendor SDK opens its socket synchronously, so a blocked connect can outlast the cancellation budget.

## Interpret the receipt

The command prints a JSON receipt with the validated target, status, scope, UTC start and finish times
and exit code. Keep only this receipt for a support case. It omits account identifiers, credentials,
balances, positions, request bodies, cursors, provider errors and exception text.

| Exit | Status | Meaning and next step |
| --- | --- | --- |
| 0 | `configuration-only` | Local settings passed format checks. No network evidence exists. |
| 0 | `read-verified` | The selected reader returned the named evidence. Check the target before recording a result as sandbox, paper, bridge or live. |
| 2 | `invalid-invocation`, `invalid-configuration`, `vendor-sdk-required` | Check the single target, its dedicated inputs and the build. No read was attempted. |
| 1 | `cancelled`, `timeout`, `request-failed` | Check your session, service availability, TLS trust and consent before a manual retry. |
| 1 | `unverified-response`, `verification-failed` | Recheck the account scope, required evidence and provider contract. Treat the account as unverified. |

Broker evidence covers reported cash, equity, currency and a position list. It does not establish
a complete valuation, real-time marks, entitlement, trade readiness or transfer permission. Comparison
feeds can omit buying power or marks. A successful read cannot alter the ledger, portfolio totals or
Meridian's authorization decisions. To verify a workstation link, follow
[brokerage and bank sync](brokerage-account-sync.md) or [Plaid operations](plaid-provider-operations.md).

## Optional test runner

The dedicated integration test is skipped by default, even when credentials are present. Prefer the
standalone command for an operator check. To use xUnit, build `tests/Meridian.Tests/Meridian.Tests.csproj`
before injecting credentials, then scope both switches to this one invocation. Use the exact filter.
Other live-provider tests have different prerequisites and effects.

```bash
MERIDIAN_RUN_FINANCIAL_READ_CHECK=1 MERIDIAN_VERIFY_TARGET=alpaca:paper \
  dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --no-build --no-restore \
  --filter 'FullyQualifiedName=Meridian.Tests.Integration.FinancialConnectionLiveTests.SelectedAccount_ReportsReadOnlyEvidence&Category=LiveProvider'
```

With the switch enabled, a missing target or invalid configuration fails the test. A skipped test, an
offline configuration check or an ordinary green CI build supplies no evidence of provider access.
