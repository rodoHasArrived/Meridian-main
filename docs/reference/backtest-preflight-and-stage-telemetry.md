# Backtest Preflight & Stage Telemetry Reference

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

This document defines the contract surfaces used to validate a backtest run before replay and to report stage-aware progress during replay.

## Stage telemetry DTOs

- `Meridian.Backtesting.Sdk.BacktestStageTelemetryDto`
  - `Stage` (`BacktestStage`)
  - `StageElapsed` (`TimeSpan`)
  - `TotalElapsed` (`TimeSpan`)
  - `StageMessage` (`string?`)
- `Meridian.Backtesting.Sdk.BacktestProgressEvent`
  - Includes `StageTelemetry` (`BacktestStageTelemetryDto?`) in addition to legacy stage fields.

### Emission semantics

- Backtest engine emits preflight status (when configured) at `ProgressFraction = 0` and stage `ValidatingRequest`.
- Replay-loop progress events continue to emit with stage `Replaying`.
- Terminal event emits stage `Completed` with message `Complete`.

## Preflight trust-gate contracts (V2)

Namespace: `Meridian.Contracts.Backtesting`

- `BacktestPreflightRequestDto`
  - `From`, `To`, `DataRoot`, optional `Symbols`, optional `RequireTermsRecordedByEnd`
- `BacktestPreflightReportV2Dto`
  - `IsReadyToRun`, `HasWarnings`, `Checks`, `TotalDurationMs`, `CheckedAt`, optional `SummaryMessage`
- `BacktestPreflightCheckResultDto`
  - `Name`, `Status`, `Message`, optional `Remediation`, optional `Details`
- `BacktestPreflightCheckStatusDto`
  - `Passed`, `Warning`, `Failed`

Service contract: `Meridian.Contracts.Services.IBacktestPreflightService`

- `Task<BacktestPreflightReportV2Dto> RunAsync(BacktestPreflightRequestDto request, CancellationToken ct = default)`

Default implementation: `Meridian.Backtesting.BacktestPreflightService`
(`src/Meridian.Backtesting/BacktestPreflightService.cs`).

## Current default checks

The report is ready to run only when no check is `Failed`. Warnings are reported and replay
continues.

| Check | Runs when | Fails when | Warns when |
| --- | --- | --- | --- |
| Date Range | Always | `From` is after `To` | — |
| Data Root | Always | The data root is blank or does not exist | — |
| Symbol Scope | Always | — | No symbols are given, or symbols repeat |
| Replay Coverage | The data root exists | — | A requested symbol and month has no stored data of a required type |
| Execution Model Compatibility | The data root exists and an execution model is requested | `OrderBook` execution is requested but Level 2 (`book`) replay data is missing for a symbol and month | — |
| Instrument Support | A Security Master is available and symbols are given | The engine cannot price a requested symbol | The Security Master could not be read for a symbol |
| Security Master Validation | A security validation gate is composed | The gate blocks any requested symbol | No symbols are given, or the gate reports non-blocking issues |

A warning is not a pass. Replay coverage gaps in particular can leave the run with fewer
observations than its date range suggests. Treat a missing session as a gap, not as a zero.

## Which instruments can be backtested

`BacktestInstrumentSupport` (`src/Meridian.Contracts/Backtesting/BacktestInstrumentSupport.cs`) is the
one rule. The engine and simulated portfolio refuse through it. Preflight, the Strategy Builder and the
reports below read it. A regression test compares its answer with the engine's for every asset class.

| Kind of backtest | Accepts |
| --- | --- |
| `NativeReplay`: a coded strategy | Lots held in shares, fund units or face value, with no contract multiplier |
| `StrategyDefinition`: a Strategy Builder definition | Shares and funds, because it sizes orders as whole shares at the quoted price |
| `CanonicalCorporateActions`: raw prices with the Security Master's own corporate actions | Active equities that trade in USD |

| State | Meaning |
| --- | --- |
| `Supported` | Priced on its own terms |
| `SupportedWithLimits` | It runs, and the reason names a simplification that applies to every result, such as accrued interest not being modelled for bonds |
| `DependsOnTerms` | The asset class does not settle it. Ask with the symbol |
| `Unsupported` | The run is refused. No configuration change helps |
| `Unknown` | The Security Master could not be read. This is never support |

Ask before a run with any of these:

- `GET /api/workstation/strategy/backtest-support?symbols=AAPL,ESZ6` (at most 50 symbols; omit
  `symbols` for asset classes only), or MCP `get_backtest_support`.
- The Data workspace **What works here now** panel, by instrument type.
- **Validate** in the Strategy Builder, which names each instrument a definition cannot trade and says
  whether a coded strategy could replay it.

A symbol missing from the Security Master is replayed as plain USD shares, and the answer says so.

### Securities loaded after the period

A replay of 2020 can use a security that was loaded in 2026. Preflight and the engine then follow one rule:

| The ticker in the replay window | Terms on the last day | Result |
| --- | --- | --- |
| One owner, recorded by the last day | As recorded by then | Runs |
| One owner, recorded only later | Those that applied on that day, as known now | Runs. Preflight lists the symbol in `termsRecordedLaterSymbols`, and the run discloses `security-terms-recorded-later` |
| One owner, whose terms all start later | Its earliest recorded definition | Runs, listed and disclosed the same way. The evidence says `EarliestRecorded` |
| No owner, but only one security was ever recorded with the ticker, from a later day | As for one owner | Runs, listed and disclosed the same way. The evidence also gives `TickerRecordedFrom` |
| No certain owner, and one of the securities recorded with the ticker is not a share or fund | — | Refused |
| No certain owner, and all of them are shares or funds | — | Replayed as plain shares, disclosed as `security-owner-unknown` |
| Several owners | — | Refused |
| Never recorded | — | Replayed as plain shares |

The two `EarliestRecorded` rows are the normal case for imported securities. A bulk import and every provider
feed date a security and its identifiers from the load, so nothing recorded reaches back to the replay. The
one claimant is not assumed when a rename brought it the ticker, or when it gave the ticker up before the
replay. If that one claimant was itself recorded by the last day, its ticker dates contradict the run, and the
run is refused until they are corrected. To replace an assumption with a record, approve a
[historical identifier window](../operators/security-master-governed-edit-rollout.md).

A retired security stops owning its ticker on the day it ended. It is still named afterwards while no other
security is recorded with the ticker past that day. Once another is, the days between the two have no certain
owner, even if the later record starts only at its load. Duplicates that were merged count as one owner, the
survivor, and the actions stored under every merged id apply, each once. A correction or cancellation made on the
security the run uses also settles the other id's copy of that action. The run is refused when those ids state
different terms for one action.

An import knows only a security's present ticker. A stored symbol change to that ticker inside the run then needs
no event, and the run discloses `symbol-change-not-replayed`.

If the host cannot read dated terms, today's definition is used only when it was already effective on that
day. The run evidence then says `CurrentDefinition`. Set `RequireTermsRecordedByEnd` to refuse every security
that was recorded only later.
Support does not mean that price history is stored.

## Engine wiring

`Meridian.Backtesting.Engine.BacktestEngine` accepts an optional `IBacktestPreflightService`.

- If provided, preflight executes before universe discovery.
- If any check is `Failed`, engine throws `InvalidOperationException` and does not begin replay.
- If preflight passes (with or without warnings), replay proceeds and preflight summary is reported to progress telemetry.
- A run bound to a sealed research working set (`BacktestRequest.ResearchWorkingSetId`) is checked
  separately, after preflight. The engine refuses with `Research working set check failed: <reason>`
  when the set is unknown or retired, a requested symbol or date is outside it, or a sealed
  partition is no longer intact. See [Research Working Sets](../architecture/storage-design.md#2b-research-working-sets-for-offline-research-implemented).
