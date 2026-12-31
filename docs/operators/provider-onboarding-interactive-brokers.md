# Provider Onboarding: Interactive Brokers

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-07-22

This is the canonical operator procedure lane for Interactive Brokers setup and validation in Meridian.

## Scope

- local vendor/SDK placement and build mode selection,
- TWS/Gateway socket setup,
- client-portal import posture,
- Flex Web Service statement-fetch setup,
- paper-safe verification and live promotion checks.

## Quick setup: connect the official IB runtime

Follow these steps once per machine. `scripts/dev/setup-ibapi.ps1` walks through them and says
what to do next when something is missing. Run it in PowerShell 7 (`pwsh`) from the repository
root; it works on Windows, macOS and Linux.

1. **Download the SDK yourself.** Open the [TWS API download page](https://interactivebrokers.github.io/),
   accept the Interactive Brokers license and download a Stable or Latest release (TWS API 10.19
   or later). On Windows, run the `.msi` (it installs to `C:\TWS API`); on macOS or Linux, keep
   the `.zip` or extract it (it creates an `IBJts` folder). The license is why Meridian never
   ships or commits the SDK.
2. **Install it into Meridian.** Point the script at the folder or the `.zip`:

   ```powershell
   pwsh scripts/dev/setup-ibapi.ps1 -SdkPath 'C:\TWS API'
   ```

   The script checks the SDK version, copies the SDK unmodified (without its `bin`/`obj` build
   outputs) into the git-ignored `external/IBApi/TWS API` folder, writes
   `external/IBApi/meridian-ibapi-install.json` with the version and source, and builds
   Meridian with `EnableIbApiVendor=true` against it. It refuses to install if `external/IBApi/`
   is not git-ignored, and refuses to replace an installed SDK unless you pass `-Force`.
3. **Start paper TWS or IB Gateway** and turn on socket API clients for localhost (see
   [TWS / Gateway validation](#tws--gateway-validation)). Paper TWS normally listens on `7497`,
   IB Gateway on `4002`.
4. **Build and check the paper socket:**

   ```powershell
   pwsh scripts/dev/setup-ibapi.ps1 -Port 7497
   ```

   With no `-SdkPath`, the script reuses the installed SDK, then runs
   `build-ibapi-vendor.ps1`, which builds and confirms the socket accepts a TCP connection. It
   does not sign in, request data or place orders.
5. **Validate on paper before going live.** Launch Meridian from the same build, confirm the
   Interactive Brokers status reports `Paper` rather than simulation, and complete the
   [required checks](#required-checks). Keep live routing disabled until they pass.

At any time, `pwsh scripts/dev/setup-ibapi.ps1 -Check` reports what is installed and the next
step without copying or building anything. To upgrade the SDK, repeat step 2 with the new
download and `-Force`. Add `-SkipBuild` to install without building.

| Script says | What to do |
| --- | --- |
| No official TWS API SDK was found | Do step 1, then pass the folder or `.zip` with `-SdkPath`. |
| `... is the Windows installer` | Run the `.msi` first, then pass `-SdkPath 'C:\TWS API'`. |
| `... older than the 10.19 that Meridian requires` | Download a newer TWS API release. |
| `An SDK ... is already installed` | Re-run with `-Force` to replace it. |
| `external/IBApi is not ignored by git` | Restore the `external/IBApi/` line in `.gitignore`; the SDK must not be committed. |
| Build or socket failures | See [Expected results and recovery](#expected-results-and-recovery). |

## Operator flow summary

1. Install IB API SDK locally (not committed) into the approved vendor path, `external/IBApi`
   (the setup script above does this).
2. Choose mode:
   - `EnableIbApiSmoke` for local-stub compile and reconnect verification,
   - `EnableIbApiVendor` for native runtime.
3. Build and validate selected mode.
4. Configure socket + optional Client Portal settings.
5. Run staged connectivity and trade-flow checks before live routing.

## Prerequisites and execution context

- Run source build commands in PowerShell 7 from the repository root with the pinned .NET SDK.
  For a workstation launch, complete [preflight](preflight-checklist.md) for persistence and a
  signed-in operator with the required provider/workflow permissions.
- Obtain the official SDK separately and identify the actual `CSharpAPI.csproj` or `CSharpAPI.dll`.
  The SDK and provider credentials do not belong in source control.
- Start a paper TWS or IB Gateway session and confirm its configured socket port before running
  the connectivity script. TWS normally uses `7497`; IB Gateway normally uses `4002`.
- Run host checks in a second terminal using the
  [authenticated session](preflight-checklist.md#authenticated-evidence-collection). A build or
  successful TCP connection alone does not verify account identity, entitlements, or order routing.

## Flex Web Service statement setup

IB Flex statements are an accounting/reconciliation evidence path and do not require the TWS socket
session used for order routing. In Interactive Brokers, create and activate a Flex Query that includes
the accounts and currencies Meridian must reconcile. For complete Margin Control Center evidence,
include Account Information, Cash Report, Trades, Open Positions, Open Lots, Interest Details or
Accruals, Borrow Fees, Commissions, Corporate Actions, Transfers, Option Exercises/Assignments/
Expirations, and Securities Borrowed/Lent where the account is entitled to those sections.

Store the Flex token and query id in Meridian's existing credential vault under provider id
`ib-flex`, using credential names `Token` and `QueryId`. The connector submits the documented v3
request, polls the returned statement reference within a bounded window, verifies that the fetch host
is an Interactive Brokers HTTPS endpoint, and retains the raw XML before canonical mapping. Do not
put the token or query id in a schedule, mapping profile, source file, log, or support bundle.

After saving credentials, open `Accounting` -> `Import statement` -> `Scheduled fetch`, select
`IB Flex Report`, preview the canonical rows and completeness evidence, and create or run the desired
broker-classified schedule. One Flex query may return multiple accounts; Meridian keeps account and
provider-prime scope on the retained evidence and Margin Control Center rollup.

### Margin debit from the live TWS account summary

The TWS account summary reports `TotalCashValue` as one net base-currency figure. Meridian reads
a negative value as a margin debit of that size. A positive value does not prove there is no loan,
because the account can still owe in another currency. In that case the debit is shown as not
reported, not as zero. The scheduled broker-to-book reconciliation then lists "Margin loan was not
compared" as a coverage gap instead of matching it against the book. Import a Flex statement with
the Cash Report to get per-currency evidence.

Accounting position snapshots still record an unreported debit as zero. Their stored record has no
not-reported state yet.

## Setup modes

- Default: no official SDK; the standard market-data client uses its simulator. This does not
  establish a TWS/Gateway connection or validate a real account.
- Smoke: compile and reconnect verification of the IB API path against the local stub.
- Vendor: native IB connectivity with local API SDK.

Use vendor mode for operational validation and evidence, never as a blind default in production.

## Build commands

```powershell
# Standard build (no official SDK)
dotnet build src/Meridian.Infrastructure/Meridian.Infrastructure.csproj -c Release -p:EnableWindowsTargeting=true
# Compile-only API stub; choose this separately from vendor mode
dotnet build src/Meridian.Infrastructure/Meridian.Infrastructure.csproj -c Release -p:EnableWindowsTargeting=true -p:EnableIbApiSmoke=true
```

Choose the intended build mode; smoke and vendor modes must not be mixed. Use the setup script or
the vendor command below, both of which pass an explicit SDK input, instead of assuming that
`EnableIbApiVendor=true` locates one.

The `IB API Smoke Build` workflow also runs the reconnect regression with the stub enabled:

```powershell
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj -c Release -p:EnableWindowsTargeting=true -p:EnableIbApiSmoke=true --filter "FullyQualifiedName~IBMarketDataClientRuntimeReconnectTests" --logger "trx;LogFileName=ibapi-runtime-reconnect.trx" --results-directory artifacts/test-results/ibapi-smoke
python build/scripts/ci/validate-test-results.py --results-dir artifacts/test-results/ibapi-smoke --require-trx-prefix ibapi-runtime-reconnect --output artifacts/test-results/ibapi-smoke/test-evidence.json
```

This slice requires the runtime callback and verifies retained trade/depth subscriptions are replayed
once after connection loss. Missing or empty TRX evidence, failures, and skips fail the workflow;
the TRX and JSON summary are uploaded even on failure. This stub evidence does not establish
connectivity to TWS/Gateway or replace the official-SDK runtime lane.

### Supported official-SDK runtime lane

The release configuration remains opt-in: `EnableIbApiVendor` and derived runtime integration both
default to `false`. Vendor mode is supported only with an official `CSharpAPI.csproj` or
`CSharpAPI.dll`; it fails closed if neither resolves. Run the same build-and-connectivity check used
by the protected paper integration lane with one SDK input and a paper TWS/Gateway socket:

```powershell
$ibApiProjectPath = Read-Host 'Full path to the official CSharpAPI.csproj'
pwsh scripts/dev/build-ibapi-vendor.ps1 `
  -IBApiProjectPath $ibApiProjectPath `
  -SmokeHost '127.0.0.1' `
  -SmokePort 7497
```

`build-ibapi-vendor.ps1` compiles against the official SDK and verifies only TCP reachability to
the specified paper socket. It does not authenticate, request market data, or place an order.
Use `-IBApiDllPath` instead of `-IBApiProjectPath` for an official DLL, and change `-SmokePort` to
the actual paper socket port. Do not supply both SDK inputs.
See [Interactive Brokers API Compatibility](../reference/interactive-brokers-api-compatibility.md)
for the tested-version evidence and protected GitHub Actions environment contract.

## TWS / Gateway validation

In TWS/Gateway:

- enable socket API clients,
- allow localhost,
- confirm the paper socket port (`7497` for TWS or `4002` for IB Gateway unless customized),
- set live port only after explicit operator approval,
- disable read-only API if order routing is required.

### Client IDs

TWS/Gateway accepts one connection per client ID, so Meridian gives each connection its own:

| Connection | Setting | Default |
| --- | --- | --- |
| Orders and account sync | `IB:ClientIds:Brokerage` | `IB:ClientId` (1) |
| Streaming market data | `IB:ClientIds:Data` | `IB:ClientId` + 1 |
| Historical backfill | `IB:ClientIds:Backfill` | `IB:ClientId` + 2 |
| On-demand reads (contract details, scanners, news) | `IB:ClientIds:DataServices` | `IB:ClientId` + 3 |

Orders keep the configured `ClientId`. TWS returns open orders only to the client ID that placed
them, so change the brokerage ID only when no Meridian orders are working. Keep the other three IDs
free of other API programs.

If two connections would share an ID, Meridian refuses to start and logs `IB_CLIENT_ID_CONFLICT`
with the roles and IDs involved. An override can collide with a default, for example `Backfill: 2`
with `ClientId: 1`. `GET /api/providers/ib/status` shows the assignments under `socket.clientIds`.

## Required checks

- confirm build mode exposed by status endpoint matches intended mode,
- confirm socket readiness and Client Portal readiness when enabled,
- verify market data, historical bars, and paper-order roundtrip,
- verify that the runtime surface reports `Paper` for paper TWS/Gateway and `Live` only for a vendor-enabled live connection; a guidance or smoke build must never be promoted as live,
- import an account-scoped IB Flex report and reconcile its trades, cash transactions, fees, interest, FX conversions, and corporate actions against the API/TWS snapshot; investigate every variance before live promotion,
- ensure live routing remains disabled until paper validation is complete.

## Evidence requirements

- collect sanitized validation artifacts per provider-validation lane,
- include timestamps, mode, host/port, and evidence of command/endpoint checks,
- keep failures plus rollback actions in operator inbox.

## Expected results and recovery

The vendor script must exit successfully after both compilation and TCP reachability checks.
Then verify the intended paper account, provider status, and entitlement-dependent operations
through the workstation; keep this evidence separate from compile/smoke output.

| Failure | Next action |
| --- | --- |
| Missing SDK or mixed smoke/vendor flags | Correct the project/DLL path or select one mode, then rebuild. |
| TCP timeout or connection refused | Confirm paper TWS/Gateway is running, socket API is enabled, localhost is allowed, and the script uses that application's configured port. |
| Connected socket but missing data or account access | Inspect provider diagnostics and entitlements; TCP reachability does not prove an authenticated API session. |
| Host still reports simulation | Confirm the launched host includes the vendor-enabled dependency build; preserve the reported mode rather than treating simulated output as provider proof. |
| Order refused before dispatch with an order-terms reason | The order's type, time in force, extended-hours session or fractional quantity is outside what the `ibkr` gateway declares. Check `GET /api/execution/order-terms` ([API reference](../reference/api-reference.md)) and resubmit within those terms; the refusal is not a connectivity failure. |
| Flex fetch or parsing failure | Verify the `ib-flex` vault record and query scope, retain sanitized failure evidence, and follow [statement reconciliation](statement-reconciliation-report-operations.md). |

## Runbook links

- [Provider Credential Operations](./provider-credentials.md)
- [Operator Preflight Checklist](./preflight-checklist.md)
- [Failover and Recovery](./failover-and-recovery.md)
- [Generated Adapter Readiness Matrix](../source/generated/adapter-readiness-matrix.md) (current); [Provider Integration Status](../reference/provider-integration-status.md) is an archived board
- [Provider Validation Matrix](../reference/provider-validation-matrix.md)
- [Provider Validation Evidence Schema](../reference/provider-validation-evidence-schema.md)
- [Interactive Brokers API Compatibility](../reference/interactive-brokers-api-compatibility.md)

## Source and archive

- Legacy source archived at [archive/docs/providers/interactive-brokers-setup.md](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/interactive-brokers-setup.md)

## Historical stock requests

The historical adapter builds SMART/USD stock contracts. Daily requests use
regular-hours `ADJUSTED_LAST` with an empty end time. IBKR anchors that request
at the present, so even a single past session requires data through today.
Both date bounds are inclusive. The adapter supports the trailing calendar
year ending today (UTC). Older or future dates fail before dispatch. The
adjustment vintage is the time of acquisition. Replaying an earlier vintage
requires the retained response.

Intraday requests use `TRADES` including extended hours. Stock prices reflect
splits only. The adapter plans UTC windows by [TWS step size](https://interactivebrokers.github.io/tws-api/historical_limitations.html).
Bars of 30 seconds or less have a six-month lookback. Identical boundary
observations collapse into one row. Conflicts and invalid OHLC fail the read.

Check the IBKR history log for each window, attempt, received count, additions
and duplicates. An empty window requires closure evidence. The host trading
calendar also checks prior daily sessions for omissions. Without that calendar,
only weekends can establish closure. A nonempty intraday response does not
establish a trade in every interval. Preserve the error or cancellation when
a request fails and retry the requested range after investigating coverage.

Run the synthetic socket checks with
`dotnet test tests/Meridian.Tests -p:EnableIbApiSmoke=true --filter FullyQualifiedName~IBHistorical`.
For a controlled Gateway check, use an entitled test connection and compare a
past trading day against the same session in TWS. Verify the empty end time,
regular hours and adjusted OHLC, then cancel a multi-window intraday read
and confirm that the caller publishes no partial result.

### Historical bar pacing

Direct bar requests, provider reads and backfill retries share one budget per
connection manager across reconnects. Meridian allows 50 open requests, up to
50 bar submissions per second and 60 weighted units per rolling ten minutes.
The ten-minute ceiling is a conservative local policy for all bar sizes.
Each `BID_ASK` submission costs two units. Backfill headroom reserves a portion
of the ten-minute budget for other callers.

For bars of 30 seconds or less, the
[TWS pacing rules](https://interactivebrokers.github.io/tws-api/historical_limitations.html)
also require 15 seconds between identical requests and fewer than six units
per two seconds for the same contract, exchange and tick type. A pacing
rejection pauses bar admission for 30 seconds. Failed attempts count toward
usage. Cancelling a queued request consumes no units.

Rate-limit diagnostics show weighted units. Separate connection managers,
other clients and other socket messages (including ticks and cancellations)
can still consume Gateway capacity. Account for those when scheduling work.

## Typed historical measurements

On an IB-enabled build, inspect `IHistoricalDataProvider.Capabilities.Measurements`
or `IProviderMetadata.ProviderCapabilities.HistoricalMeasurements`. The ordinary
stock-bar methods retain their existing adjustment basis. The typed methods
return `HistoricalObservation` records outside the price-bar backfill path.

| TWS field | Supported security types | Interpretation |
| --- | --- | --- |
| BID, ASK, MIDPOINT | STK, CASH, CRYPTO | Reference quotes in the contract currency |
| BID_ASK | STK, CASH, CRYPTO | Time-average bid, maximum ask, minimum bid and time-average ask |
| YIELD_LAST, YIELD_BID, YIELD_ASK, YIELD_BID_ASK | Corporate BOND with ConId | Native yield ranges or combined yield sides |
| HISTORICAL_VOLATILITY, OPTION_IMPLIED_VOLATILITY | STK, IND | Volatility on the underlying |
| FEE_RATE | STK | Native borrow fee rate |
| AGGTRADES | CRYPTO | Trade prices with exact decimal quantity |
| SCHEDULE | STK, CASH, CRYPTO, IND, BOND | Reference date and zoned session intervals from the schedule callback |

Daily requests use inclusive session dates within the trailing year and an
empty end time. Only the four quote fields also support intraday requests.
Use IDEALPRO for CASH and PAXOS or ZEROHASH for CRYPTO. Supply the contract's
currency and venue explicitly. A ConId takes precedence over a caller's
symbol label. For yields the caller must independently confirm corporate
status before setting `CorporateBond: true`.

```csharp
var fx = new SymbolConfig("EUR", SecurityType: "CASH", Exchange: "IDEALPRO", Currency: "USD");
var rows = await provider.GetIntradayMeasurementsAsync(
    new HistoricalMeasurementRequest(fx, HistoricalMeasurement.Midpoint),
    start, end, "1 min", ct);
```

Volume is inapplicable except for aggregate trades. Preserve the reported scale
of yields, volatility and fees until the unit convention has been verified.
Daily midnight timestamps label sessions. Quotes do not prove execution.
An empty or duplicate-only window fails with unknown coverage. A successful
read alone cannot certify every expected session or entitlement.

Before operational use, compare the [TWS field definitions](https://www.interactivebrokers.com/docs/tws-api/doc/md/historical-bars)
and each intended route against an entitled Gateway. Check the session time
zone and bounds on TWS 10.12 or newer, units, contract identity and trading
hours. Synthetic callbacks only establish adapter behavior.
