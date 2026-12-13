# Backtest Preflight & Stage Telemetry Reference

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-13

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
  - `From`, `To`, `DataRoot`, optional `Symbols`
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
| Security Master Validation | A security validation gate is composed | The gate blocks any requested symbol | No symbols are given, or the gate reports non-blocking issues |

A warning is not a pass. Replay coverage gaps in particular can leave the run with fewer
observations than its date range suggests. Treat a missing session as a gap, not as a zero.

## Engine wiring

`Meridian.Backtesting.Engine.BacktestEngine` accepts an optional `IBacktestPreflightService`.

- If provided, preflight executes before universe discovery.
- If any check is `Failed`, engine throws `InvalidOperationException` and does not begin replay.
- If preflight passes (with or without warnings), replay proceeds and preflight summary is reported to progress telemetry.
- A run bound to a sealed research working set (`BacktestRequest.ResearchWorkingSetId`) is checked
  separately, after preflight. The engine refuses with `Research working set check failed: <reason>`
  when the set is unknown or retired, a requested symbol or date is outside it, or a sealed
  partition is no longer intact. See [Research Working Sets](../architecture/storage-design.md#2b-research-working-sets-for-offline-research-implemented).
