# Meridian language strategy

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-28
**Audience:** contributors choosing where to implement a change

Start with the [module that owns the behavior](../source/data/source-modules.yml).
Use C# by default for .NET services. Consider F# when you can isolate a decision
and test it with explicit inputs. Both workstations should display the same
backend result, even when their controls and layouts differ.

## Where to put a change

| Task | Language and location | What belongs there |
| --- | --- | --- |
| Connect a provider, retry a request or persist a result | C# in the [application](../../src/Meridian.Application/README.md) or owning service | Coordinate I/O, cancellation, logging and service lifetimes. |
| Evaluate a set of rules or calculate a value | C# by default, or [F#](../../src/Meridian.FSharp/README.md) for a self-contained calculation | Pass in the facts and return a result. Keep service calls and clock reads in the caller. |
| Expose a result to both workstations | C# in [shared UI services](../../src/Meridian.Ui.Services/README.md) and [shared API models](../../src/Meridian.Ui.Shared/README.md) | Map the backend result to a common response. Keep financial rules with their [backend owner](financial-backend-rule-inventory.md). |
| Change an interaction or layout | React and TypeScript in the [browser dashboard](../../src/Meridian.Ui/dashboard/README.md), C# and XAML in [WPF](../../src/Meridian.Wpf/README.md) | Handle input, local view state, formatting and accessibility in the relevant client. |

## When F# helps

Use the [F# decision rule](../development/fsharp-decision-rule.md) before introducing
a new boundary. Identify the rule that becomes easier to verify or maintain in F#.
If a test needs a provider connection, a database or a running host, first separate
the decision from the work of gathering its inputs. If the remaining logic is
straightforward in C#, keep it there.

### Example — deriving close status

1. The C# [status service](../../src/Meridian.FinancialOperations/OperationsContinuity/OperationsStatusDerivationService.cs)
   checks the workflow purpose. For a close, it passes the workflow state and five
   gate statuses to `OperationsContinuityInterop.DeriveStatus`.
2. The F# [precedence rules](../../src/Meridian.FSharp/Operations/OperationsContinuityRules.fs)
   return `Blocked` if any gate is blocked. An unfinished close with all gates passed and
   approval granted returns `ReadyForClose`.
3. The [rule tests](../../tests/Meridian.FSharp.Tests/OperationsContinuityRulesTests.fs)
   exercise both outcomes using values from the [C# contracts](../../src/Meridian.Contracts/Workstation/OperationsContinuityDtos.cs).

When changing which state takes precedence, test the competing states together
in the rule suite. If the status is correct but its label is hard to read, change
the presentation in the affected workstation.

## What happened to the C++ proposal?

The [January 30, 2026 strategy (v1.6.1)](https://github.com/rodoHasArrived/Meridian-main/blob/9c0c9de471fb1adbff73321c7d1ccfa871eb669a/archive/docs/summaries/language-strategy.md)
recorded F# domain models, validation and order book calculations as implemented
on January 3. It also proposed a C++ JSON parser, ring buffer, order book engine
and compression library. The proposed `Meridian.Native` and `Meridian.Native.Interop`
projects are absent from the [solution](../../Meridian.sln). The schedule and
speedup estimates were projections. See the [roadmap](../roadmap/README.md) for
current commitments.

Before proposing native code, reproduce the bottleneck on representative inputs.
For pipeline work, start with the [pipeline benchmark](pipeline-benchmark.md).
Compare the managed implementation and the proposed alternative on the same
workload, verify equivalent output and include the cost of crossing the language
boundary. Report latency, throughput and allocations alongside the build and
deployment implications for each supported platform.
