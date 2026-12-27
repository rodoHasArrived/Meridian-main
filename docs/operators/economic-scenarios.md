---
title: Offline economic scenarios
status: active
owner: core-team
reviewed: 2026-12-14
audience: operators
---

# Compare hypothetical economic decisions offline

Use the CLI for research on authorized, frozen USD inputs. It runs before host startup, reads local JSON and emits JSON on standard output. Nothing submits orders, selects a mark, posts a journal, sends a dispute or changes a queue. Treat input and output files as sensitive. There is no entitlement service, independent verification of supplied permissions or retained audit store in this offline command.

## Run the study

From the repository root with .NET 10, run the following commands.

```bash
dotnet build src/Meridian
dotnet run --no-build --project src/Meridian -- --economic-scenarios study
dotnet run --no-build --project src/Meridian -- --economic-scenarios sample > cases.json
dotnet run --no-build --project src/Meridian -- --economic-scenarios rank cases.json
```

The synthetic study has ten variants repeated at ten deadlines. Labels are fixed by fixture type separately from the calculation. Of 100 cases, 10 remain mandatory and 20 lack timely marks or cash evidence. Each method selects up to ten distinct optional reviews. If any case makes a decision mandatory, that decision stays outside the optional budget even when the mandatory case lacks evidence. Percentage uses absolute difference divided by the larger exposure. Valuation uses the absolute dollar difference. Threshold prioritizes a transfer flip, then proximity to the minimum and the deadline. Decision prioritizes any change to a transfer or funding review, then the earliest deadline, dual changes and dollar impact. IDs break ties. The full mandatory and blocked lists can overlap.

The decision method captures 15 distinct labeled decisions against 20 for threshold, a 25% decline. Earlier funding-only reviews displace later dual changes. **Keep the threshold rule as the benchmark.** The 30% improvement gate fails. No representative prevalence, operator time, contractual approval, willingness to pay or financial gain was measured. Changing the weights on these same cases would require fresh holdout data.

## Interpret replay

The [case schema](../../src/Meridian.Contracts/EconomicScenarios/EconomicCase.cs) requires every constructor field, including explicit nulls. Use ISO timestamps with Z or an offset, decimal rates (0.06 means 6%), and case-sensitive property names. Supply unique IDs, one scope and one cutoff per batch. Scope is an input label. Only supply rights-cleared cases from the same authorized perimeter. Set CoverageBlocker for any missing dependency such as unavailable calendars, holdings, stale marks or unsupported terms.

Each case represents one liability contract at percent of face in one otherwise empty netting set. Both marks must be contemporaneous, known by the cutoff and on that UTC date. The transfer is due the same day. Existing posted collateral is already excluded from available cash. The model assumes zero independent amounts, immediately posted cash, no other flows, and a daily balance after delivery. A return requiring release timing blocks the pair. Funding gap includes the reserve. Estimated simple ACT/360 interest assumes credit is available. Unknown interest stays null when borrowing is needed.

The two sources are ordered by ordinal ID. CashDelta is second less first. The digest covers the version, scope, marks, times, terms, assumptions and case identity. Preserve the original case file. For a chosen source, use `settlement case.json actual.json` with one case and the matching SettlementEvidence. The returned error is actual interest less the chosen estimate. This is a consistency check on supplied evidence, not a digital signature.

## Compare other alternatives

Replace `rank cases.json` above with one of the following commands. Supply one [typed request](../../src/Meridian.Contracts/EconomicScenarios/AlternativeInputs.cs) per file. Exit code 2 indicates invalid input. Review each returned blocker before comparing costs. Where permission is required, the calling analyst must establish the right and cite its authority. Unknown or prohibited responses have no comparable cost.

| Command | Inputs and limits |
|---|---|
| `dispute dispute.json` | Select one candidate source. A null RequiredCoverage uses that mark’s delivery. Only supply an override for an explicitly permitted alternative such as undisputed delivery. Include transfer time, eligible inventory, haircut, handling fee, settlement horizon and borrowing capacity. Cost includes interest, opportunity cost and fees. It excludes principal and uncertain recovery. |
| `capital capital.json` | One commitment per strategy. Each supplied world runs at 0%, 40% and 100% candidate size. Release at exit before same-day entries. Lower priority numbers go first, then ordinal strategy IDs. Cash plus borrowing and noncash margin are separate limits. Profit and execution cost settle separately at horizon. Aggregate borrowing accrues ACT/360 between events. Incremental net already includes displaced trades. |
| `amend credit.json` | Enumerate up to 10,000 combinations of allowed cash fractions, initial PIK quarters and upfront fees. Compound unpaid coupon on principal. Test the cash floor at inception after fees and at each quarter end after other flows. Provide quarterly rates. No amortization, accounting recognition or default model. Empty output means no supplied combination qualified. |
| `redeem redemption.json` | Test supplied gross sales, cash, borrowing and cost allocations. Costs are funded immediately. Remaining ownership weights must sum to one. Remaining liquid assets include surplus cash. Remaining NAV deducts debt. No intraday liquidity, covenant, tax or legal fairness determination. |

For example, save the following as capital.json. Compare the candidate’s standalone profit with the incumbent lost under scarce margin.

```json
{
  "Candidate": "new",
  "Trades": [
    {"Strategy":"new","Priority":0,"StartDay":0,"ExitDay":2,"Cash":50,"Margin":50,"GrossProfit":20,"ExecutionCost":1},
    {"Strategy":"existing","Priority":1,"StartDay":0,"ExitDay":2,"Cash":80,"Margin":80,"GrossProfit":30,"ExecutionCost":2}
  ],
  "Worlds": [
    {"Name":"normal","Cash":100,"MarginLimit":100,"BorrowLimit":5,"AnnualRate":0.06,"MarginMultiplier":1},
    {"Name":"shock","Cash":100,"MarginLimit":100,"BorrowLimit":5,"AnnualRate":0.06,"MarginMultiplier":1.2},
    {"Name":"contraction","Cash":85,"MarginLimit":100,"BorrowLimit":0,"AnnualRate":0.12,"MarginMultiplier":1}
  ]
}
```

These are bounded sensitivity calculations. Before any operational pilot, independently validate institutional terms, test representative held-out cases and review time, and implement authorized evidence retention and access controls. A successful synthetic test alone cannot justify changing a control.
