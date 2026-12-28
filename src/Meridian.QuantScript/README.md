---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-QUANTSCRIPT
path: src/Meridian.QuantScript
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-21
---

# src/Meridian.QuantScript

## Purpose

QuantScript provides scripting and strategy analytics tooling for strategy development, analysis, and operator-facing strategy workflows.

Order-book price and size are decimal on both sides of the book. Recompile scripts that
explicitly typed size as a long. Deploy the host and worker together because protocol version 2
carries fractional depth. Existing integer sizes in JSONL remain readable.

## Layer responsibility

This layer should support strategy research workflows without bypassing strategy lineage, validation, or promotion evidence.

Security Master reads use Contracts-owned query interfaces. QuantScript does not reference
`Meridian.Application`; the host supplies the implementation through dependency injection.

## Key folders and files

- `Meridian.QuantScript.csproj` - QuantScript project boundary.
- Script runtime, command, and strategy analytics support files.

## Important workflows

Use `returns.CompareWith(benchmark)` for compounded returns, risk-adjusted ratios,
drawdown duration and benchmark sensitivities. `returns.RollingComparison(benchmark, 20)`
emits one trailing result per complete 20-observation window. Supply arithmetic
returns with identical, strictly increasing dates. Neither method discards unmatched
observations. Use `WithOrderBookReplay(policy)` to select the SDK's shared-depth
simulation for a backtest.

The historical trade API resolves retained trade corrections against the native print identity,
including changes on an adjacent UTC day. `ScriptTrade.Size` is the effective decimal quantity.
`ExactSize` is nullable so the caller can identify legacy observations.

Use this module for QuantScript execution, strategy scripting, and strategy analysis support.

`PortfolioBuilder.MinimumVariance(...)` uses the shared Optimization owner. Its report exposes
`Result.Optimization.MatrixAnalysis` with the covariance/Hessian admission outcome, relative
numerical tolerance, spectral residuals and pinned Math.NET provenance. Inspect
`Result.Optimization.VerificationScope` for finite arithmetic, feasibility, objective agreement
and continuous numerical KKT checks; integer optimality remains solver-reported. These are
tolerance-bounded numerical checks, not exact mathematical proofs.
Invalid numerical inputs or results return
diagnostics and no portfolio. See the [optimization workflow](../Meridian.Optimization/README.md#numerical-admission-and-financial-evidence)
for supported inputs and limits. This does not change Quant Lab activation or worker controls.

Technical indicators: `TechnicalSeriesExtensions` wraps Skender.Stock.Indicators;
`LeanIndicatorExtensions` (Mass Index, KST, Rogers–Satchell, IBS, NATR, time series forecast,
target downside deviation) and `MarketBreadth` (advance/decline, Arms Index, McClellan) are ports of
QuantConnect LEAN indicators at a pinned commit. Ported indicators return null until ready and
where a value is undefined, never a sentinel. `IndicatorCatalog` lists every indicator with its
warm-up, inputs and provenance, and the host serves it at `GET /api/quant/indicators`; see
[§5e of the interop assessment](../../docs/integrations/external-engine-interop.md#5e-indicator-batch--lean-indicator-and-market-breadth-ports-indicator-catalog).

`Backtest.WithCorporateActionMode("RawPricesWithCanonicalEvents")` opts into canonical dividend
and split accounting on explicitly unadjusted USD equity bars; `Legacy` remains the default.
Canonical worker queries cross the existing bounded host-data RPC with an explicit effective
cutoff and expected SecurityId. Missing/unavailable Security Master or action queries fail the
run; they cannot be mistaken for an empty action set. Existing permissive notebook data helpers
retain their behavior. Completed canonical results include the frozen action snapshot/hash.

### Isolated execution boundary

`ScriptRunner` never executes Roslyn or user source in the workstation/server process. Each run
starts the dedicated `Meridian.QuantScript.Worker` sidecar under `Meridian.ProcessIsolation`
containment. Normal build and publish targets place a complete worker artifact under
`workers/quant-script`; missing worker/runtime artifacts or failed containment cause the run to
fail closed.

The HTTP run route requires the explicit `ExecuteResearchCode` permission. No built-in role grants
it. Quant Lab remains disabled unless the host enables it, and production, packaged and customer
hosts still reject it. The trusted Windows desktop runner uses Job Objects with local file and
network access. Web registration rejects `TrustedLocalExecution`.

The web worker requires Linux, `/usr/bin/bwrap`, unprivileged user namespaces and a framework-dependent
worker sidecar. Other platforms refuse web execution. The sandbox has a private network, process tree
and temporary home. It receives the runtime and worker binaries read-only. The host data root, secrets
and configuration stay outside. To run file-backed backtests, list individual market data files under
`QuantScript:WorkerDataFiles`, for example `["XYZ/XYZ_bars_2024-01-02.jsonl"]`. Paths use forward slashes
relative to `DefaultDataRoot`. The worker sees only these files under `/data`, read-only. The default
list is empty. Every submitted script can read every file you select.

The parent and worker communicate over inherited anonymous pipes with a length-prefixed,
versioned, bounded JSON protocol. Standard output and error are separate bounded streams and are
not protocol channels. Host market-data access crosses only a typed `IQuantDataContext` RPC seam.
Backtest cash flows cross that boundary through a closed, source-generated discriminator for
trade, commission, margin interest, short rebate, dividend, cash interest and asset-event records;
unknown kinds are rejected rather than resolved as arbitrary runtime types.
Run parameters are restricted to null, scalar numeric/Boolean/string/character values, dates,
timestamps, and GUIDs; arbitrary host objects and delegates fail closed at the boundary.
Notebook continuations replay prior successful source cells in a fresh worker, so a timeout,
cancellation, or worker crash cannot leave a live Roslyn session in the host. Replay can repeat
external side effects from earlier cells; notebook authors should keep setup cells deterministic.

The host admits at most two concurrent workers and eight queued requests by default. It kills the
complete child tree on cancellation, timeout, protocol/output violation, aggregate memory/CPU/process
breach, or host-data RPC quota violation. `RequireHardResourceLimits` defaults to true. For web workers,
delegate a cgroup v2 subtree at `/sys/fs/cgroup/meridian-quantscript` or set `LinuxCgroup` to a
relative subtree name. Enable the memory, CPU and pids controllers for children and permit the host
to move the launcher there. Each run uses its own memory limit with swap disabled, a CPU quota
derived from the run budget and timeout, and a task limit with 64 extra slots for runtime threads.
The host also polls process count and aggregate CPU time. If setup fails the host withholds the
request. An explicit `RequireHardResourceLimits=false` permits polling alone for resource limits
while retaining the web sandbox.

Host-data RPC is preflighted before provider access for total calls, distinct symbols, and date
range. Returned records are counted before JSON serialization, and source-generated JSON writes into
a bounded stream so an oversized response is stopped before the configured aggregate response-byte
budget can be materialized. `EnableUnsafeScripts` controls the advisory source checks only.

### Static parameter discovery

Quant Lab describes globals `Param(...)` calls using Roslyn binding, including inferred scalar
argument types, named arguments, constant expressions and omitted defaults. Names, defaults,
bounds and descriptions must be statically known; unsupported types, indirect or unresolved
calls, external source/reference directives, dynamic metadata and conflicting declarations fail extraction as a whole. The shared
parameter endpoint returns HTTP 400 for incomplete extraction, so the workstation cannot treat
an empty or partial descriptor list as authoritative. Legacy attributes and comments retain
lower priority than successfully described globals calls.

### Configuration

`QuantLab:Enabled` controls route registration and defaults off. Runtime controls bind from the
`QuantScript` section; invalid bounds fail options resolution. The defaults below are representative
of the active contract (byte values are decimal JSON numbers):

```json
{
  "QuantLab": { "Enabled": false },
  "QuantScript": {
    "RunTimeoutSeconds": 300,
    "MaxWorkerMemoryBytes": 536870912,
    "MaxMemoryDeltaBytes": 402653184,
    "MaxWorkerCpuTimeSeconds": 60,
    "MaxWorkerProcessCount": 1,
    "RequireHardResourceLimits": true,
    "MaxConcurrentWorkers": 2,
    "MaxQueuedWorkerRequests": 8,
    "WorkerQueueWaitTimeoutMilliseconds": 30000,
    "MaxHostRpcCallsPerRun": 128,
    "MaxHostRpcRecordsPerRun": 100000,
    "MaxHostRpcResponseBytesPerRun": 8388608,
    "MaxHostRpcSymbolsPerRun": 32,
    "MaxHostRpcDateRangeDays": 3660,
    "MaxWorkerProtocolBytes": 16777216,
    "MaxWorkerStandardOutputBytes": 65536,
    "MaxWorkerStandardErrorBytes": 65536
  }
}
```

### Comparing retained backtests

Import `Meridian.Backtesting.StrategyBuilder` and pass completed `BacktestResult` values to
[`StrategyStudy.Attribute` or `StrategyStudy.Compare`](../Meridian.Backtesting/README.md#controlled-strategy-attribution-and-paired-comparisons).
Use the same data release, controls, capital and calendar for all runs. Inspect the disclosure
and inference status before interpreting a difference in net returns.

### Optimization (HiGHS)

`MinimumVariance(constraints, series...)`, `MinimizeExpectedShortfall(request)`,
`MatchCashFlows(request)`, `OptimizeLotRelief(request)`, `AllocateWholeUnits(request)` and
`OptimizerAvailability()` call the governed engine in [`Meridian.Optimization`](../Meridian.Optimization/README.md). Results
carry an explicit `OptimizationStatus`. Weights or holdings exist only when HiGHS reported optimality
and Meridian's independent verifier accepted them. The worker sidecar carries the native solver.

`PortfolioBuilder.EfficientFrontier` uses the same verified path, including flat series and single
assets. Its return type is unchanged. An unsuccessful solve now throws `PortfolioOptimizationException`
with the full `Report`. For scripts that handle failures as data, call `MinimumVariance` and inspect
`IsUsable`, `Status` and `Diagnostics`. Two common adjacent returns are required. Weight overrides must
name input symbols exactly. Targets are minimum mean daily simple returns. The legacy default is zero
and negative infinity maps to an omitted target. Set `TargetReturn = null` in the report API to omit it.
Three assets capped at 30% leave a 10 percentage point shortfall. No weights are published.

The [expected-shortfall example](../../docs/examples/quant-script/README.md) supplies explicit
joint scenarios, probabilities, one currency, horizon, return basis and versioned source/availability
declarations. The result includes a defensive input snapshot, loss-tail contributions, independent
decimal/currency constraint checks and native provenance. Failed, unavailable, cancelled or
infeasible solves carry no usable allocation. No provider/account access or order/ledger authority
is added, and existing Quant Lab activation/certification requirements remain in force.

The [whole-unit example](../../docs/examples/quant-script/whole-unit-allocation.csx) turns target
weights into tradable quantities that fit available cash. It places no order.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-QUANTSCRIPT -->
| Roadmap item | Title |
| --- | --- |
| `W3-CONT-001` | Research to paper continuity |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-QUANTSCRIPT -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.QuantScript.Tests/Meridian.QuantScript.Tests.csproj --logger "console;verbosity=normal"
```

## Change rules

Keep script execution evidence-linked and avoid unvalidated promotion from strategy output to paper or live readiness.

## Related docs

- `docs/source/generated/source-roadmap-traceability.md`
- [`archive/docs/plans/waves-2-4-operator-readiness-addendum.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/plans/waves-2-4-operator-readiness-addendum.md)
