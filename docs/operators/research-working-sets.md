# Backtests on a Frozen Dataset

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-13

Use this guide to run a backtest that reads only a sealed, hash-identified copy of stored market
data. You can then rerun it later and know that any difference in results came from the strategy
or the engine, not from changed data. Meridian calls this sealed selection a **research working
set**.

## Current state

**The browser workstation cannot select a working set yet, and neither can the desktop app.** The
Strategy Builder request type has a `workingSetId` field, but no screen sets it and no screen
lists, seals, verifies or retires working sets. Do these steps through the HTTP API, as shown
below. Backtests started from the Strategy Builder or Designer screens read the live data root.

## Prerequisites

- An authenticated workstation host. See [Operator Preflight](preflight-checklist.md).
- `ManageStorage` to seal or retire a working set. `ViewHistoricalData`, `ViewStrategies` or
  `ManageStorage` to list, read or verify one.
- `ManageStrategies` to run a Strategy Builder backtest, and `ViewStrategies` or `ManageStrategies`
  to read a saved definition.
- Stored data for every symbol and date in the window. Backfill first if needed; see
  [Provider Backfill Operations](provider-backfill-operations.md).

## Procedure

### 1. Seal a working set

`POST /api/storage/working-sets`:

```json
{
  "name": "large-cap-h1-2024",
  "symbols": ["AAPL", "MSFT"],
  "from": "2024-01-02",
  "to": "2024-06-28",
  "eventTypes": ["Trade"],
  "purpose": "Momentum study baseline"
}
```

`eventTypes` and `purpose` are optional. Dates are `yyyy-MM-dd`. The rules are:
- the name has at most 120 characters;
- there are between 1 and 500 symbols;
- `from` is not after `to`, and the window is at most 3,660 days;
- `to` is before the current UTC day, so today's still-changing data is never sealed.

A success returns `201` with the manifest. Keep its `workingSetId` (`ws-` followed by 32 hex
characters) and `datasetIdentity`.

| Refusal | Meaning |
| --- | --- |
| `400` | The request breaks one of the rules above. |
| `422` | Nothing stored matches the selection, or it would seal more than 100,000 partitions. |
| `409` | A storage error occurred. Nothing was kept. |
| `403` | No operator identity on the session. |
| `503` | The working-set store is not registered on this host. |

### 2. Verify before use

`POST /api/storage/working-sets/{workingSetId}/verify` re-hashes the sealed files without changing
anything. The integrity is `Intact`, or `Changed` with lists of missing, modified and unsealed
files (each list capped at 200 entries). A changed working set cannot be used for a run.

### 3. Run the backtest against it

Fetch the strategy with `GET /api/workstation/strategy/builder/definitions/{definitionId}` and
copy its `definition` object unchanged. Then call
`POST /api/workstation/strategy/builder/run-backtest` with a body of this shape:

```text
{
  "definition": <the definition object from the previous call>,
  "from": "2024-01-02",
  "to": "2024-06-28",
  "workingSetId": "ws-0123456789abcdef0123456789abcdef"
}
```

`definition`, `from` and `to` are required. Cost fields default to 5 basis points of slippage and
0.005 per share of commission with a 1.00 minimum. The endpoint rejects unknown JSON properties.

The engine refuses the run, and the endpoint answers `400` with "Research working set check
failed: …", in any of these cases:
- the working set is unknown, malformed or retired;
- the definition has no symbols, or names a symbol outside the set;
- the dates fall outside the set;
- a sealed partition of any event type is missing, modified or unsealed;
- a symbol would resolve to a successor through a stored rename.

### 4. Read the evidence

A successful response has a `workingSet` object with these fields:
- `workingSetId`, `name` and `datasetIdentity`;
- `sealedAtUtc` and `verifiedAtUtc`;
- `partitionsVerified`;
- `coverageGaps`: symbols with weekdays that have no sealed partition. This is informational and
  does not refuse the run. Treat a gap as missing data, not as a day with no trading.
- `usageRights`, currently `NotEstablished`.

The Strategy Builder route returns results without keeping a run. To keep the result, record it as
research evidence from the Strategy Builder. Its **Reproduce** action reruns it later and reports
`Reproduced`, `Diverged` or `CouldNotRun`.

### 5. Retire it when no longer needed

`POST /api/storage/working-sets/{workingSetId}/retire` with `{"reason": "..."}` (at most 1,000
characters). The manifest stays, but the set no longer protects its files from retention cleanup
and can no longer be used for a run. Retiring a set that is already retired returns it unchanged.

## What this establishes

A run against an intact working set read exactly the sealed bytes. It does not establish:
- that the data is correct or complete;
- that a corporate-action adjustment is right;
- that you have the rights to use the data (`usageRights` is `NotEstablished`).

Check data quality and provider terms separately.

## Related references

- [Research Working Sets in the storage design](../architecture/storage-design.md#2b-research-working-sets-for-offline-research-implemented)
  for manifest layout and retention.
- [Backtest Preflight and Stage Telemetry](../reference/backtest-preflight-and-stage-telemetry.md)
  for the checks that run before the working-set check.
- [Common Workflows: Run a backtest](../start/common-workflows.md#4-run-a-backtest).
