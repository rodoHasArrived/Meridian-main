# Offline decision studies

Use a JSON file to compare decisions under explicit assumptions. The command runs before the
workstation starts. It needs no broker credentials, database or Python installation. It cannot
place orders, publish valuations, change a book or approve an action.

## Run an example

From the repository root with the .NET 10 SDK, run

```sh
dotnet build src/Meridian/Meridian.csproj
dotnet run --no-build --project src/Meridian -- --decision-study docs/examples/decision-studies/scenario.json
```

Copy [scenario.json](scenario.json) and keep the scope plus any combination of the five
sections. To test just the short position, use this smaller document.

```json
{
  "Scope": {
    "ScopeId": "synthetic-book",
    "Currency": "USD",
    "EvidenceVersion": "fixture-v1",
    "AsOf": "2026-01-01T00:00:00Z",
    "LatestKnowledge": "2025-12-31T23:00:00Z",
    "ValidThrough": "2026-01-01T01:00:00Z"
  },
  "Short": {
    "Id": "short",
    "Shares": 1000,
    "Mark": 100,
    "Target": 94,
    "Days": 90,
    "Basis": 360,
    "AnnualBorrowRate": 0.24,
    "DividendPerShare": 1,
    "IncrementalExitCost": 0
  }
}
```

The modeled price decline earns $6,000. Borrow costs $6,000 and dividends cost $1,000,
leaving a $1,000 loss. Change the annual rate to 0.20 for break-even or 0.04 for $4,000
of remaining profit. These amounts compare holding through the horizon with covering now.

## Evidence and inputs

The caller supplies a single scope, one currency, a source version and the inputs available
at the decision time. The calculator checks the declared interval
`LatestKnowledge <= AsOf <= ValidThrough`. It cannot authenticate the source, resolve a
portfolio or verify that alternative paths came from a consistent replay. Retain the input
with its output for review. Supply explicit UTC offsets. Step dates increase strictly after
the UTC date of the decision.

Use the exact property names in the example and fractional rates. Provide all fields for
each case you include. Omit unused sections. Keep unknown data out of the study until
resolved. A zero is an explicit assumption. Each array accepts 1–10,000 rows. The input
file may contain up to 8 MiB of UTF-8 JSON. Results retain decimal precision before any
accounting rounding. The command writes the report to standard output, diagnostics to
standard error and returns 0 for success, 2 for invalid input or 7 for a file error.

## Read the five results

| Input | Calculation and example interpretation |
|---|---|
| Questions | For each independent question, provide the net payoffs of acting and holding under two source interpretations. The probability of B is one minus the probability of A. Compare the best expected payoff available now with the expected payoff after perfect resolution. Ties favor holding. Subtract investigation and delay costs. This upper bound ranks the near-trigger question at $420 and the other at −$50. Do not sum values for overlapping questions. |
| Withdrawal | Supply matched portfolio paths with the same opening cash, including unwind and replacement trades in the alternative. Gross P&L includes marks. OtherCashMovement includes settlements and excludes financing and trading costs, which reduce both P&L and cash. ReservedMargin and NetExposure are closing levels. Free cash uses closing observations. Drawdown is measured from peak cumulative net P&L. Removing the hedge reduces net P&L by $610 and minimum free cash by $2,510. |
| Short | Use positive shares, a flat mark for simple borrow accrual over 360 or 365 basis days and all expected dividends per share over the remaining horizon. Include only additional exit costs relative to immediate cover. A negative break-even rate means zero-cost borrow would still leave a loss. |
| Amendment | Supply signed existing and proposed cash receipts, common net cash movements and positive discount factors. Include recovery and funding assumptions once. Record capitalized interest only when collected. Exclude the offered upfront fee from the steps. The minimum immediate fee satisfies both present value and the absolute cash floor. Compare the existing liquidity gap with the signed change in that gap. The example gains $146 in present value but needs $2,500 upfront, $2,000 above the current offer. |
| Dependency | Use mutually exclusive annual disruptions, verified usable funds by the deadline in each configuration, and other losses excluding the shortfall penalty. Residual probability means no incremental benefit. Separate shared outages. The example values backup at $400 annually, $100 above its price. The shared outage still leaves $100,000 unfunded. |

The shared calculator lives in [Meridian.Strategies](../../../src/Meridian.Strategies/DecisionAnalysis/DecisionStudy.cs).
Run its tests and command checks with

```sh
dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --filter FullyQualifiedName~DecisionStudy
```

For linked accounts, see [connected workstation inputs and review controls](../../reference/decision-studies.md#connected-workstations).
