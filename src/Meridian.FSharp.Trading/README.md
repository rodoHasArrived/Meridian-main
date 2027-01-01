---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-FSHARP-TRADING
path: src/Meridian.FSharp.Trading
status: active
owner_lane: Execution and Fund Accounts
last_reviewed: 2026-12-21
---

# src/Meridian.FSharp.Trading

## Purpose

FSharp Trading contains the deterministic strategy lifecycle, order transitions, price selection and backtest statistics.

## Layer responsibility

Release review checks a retained baseline, replay and regression evidence. A rollback requires a stopped strategy and explicit approval. See the [financial decision guide](../../docs/integrations/fsharp-integration.md#replaying-and-reviewing-financial-decisions).

This layer decides lifecycle transitions without broker, storage, or UI side effects. C# adapters execute hooks and apply completion signals; the lifecycle manager retains intent and verified outcomes.

## Key folders and files

- `Meridian.FSharp.Trading.fsproj` - F# trading project boundary.
- `FillRules.fs` - stop triggers, executable order types, and bar prices before slippage and market impact.
- `FillPricing.fs` - slippage and tick decisions for market, limit and newly activated stop prices.
- `FillLiquidity.fs` - participation, queue-adjusted depth and bounded square-root impact slices.
- `TransactionCosts.fs` - typed commission schedules, cash costs and implicit spread cost.
- `PriceSelection.fs` - observation freshness, quote shape, price origin and fallback reason.
- `SimulatedOrderRules.fs` - time in force, bracket sizing and one-cancels-the-other (OCO) reductions.
- `PaperMatching.fs` - paper execution at the observed touch after trade-preferred stop activation.
- `PaperPrices.fs` - quote, trade and bar fallbacks, midpoint and price envelope for paper execution.
- `OrderBookSimulation.fs` admits timestamped L2 snapshots, normalizes price levels and
  computes spread, depth, imbalance, microprice and side VWAP. `SnapshotDepth.Plan` is
  read-only. Each plan owns its slices. Call `Accept` only for a slice the account
  actually booked. `OrderPriority` ranks market orders before limits, buys before
  sells and the best price first. Submission time and placement order break ties.
- `PerformanceAnalytics.fs` updates aligned return statistics and rolling comparisons.
- `ResearchStatistics.fs` computes selection-bias statistics and seeded bootstrap intervals.
- `WalkForward.fs` ranks training results and checks holdout dates before compounding.
- `PerformanceStatistics.fs` - daily Sharpe and Sortino ratios, drawdown, recovery indices and Calmar.
- `BrokerOrderRules.fs` - cumulative report reconciliation with locally authorized size limits.
- `StrategyRunTypes.fs` and `StrategyLifecycleState.fs` - commands and lifecycle states.
- `StrategyLifecycleTransitions.fs` - admission, completion, and recovery rules.
- `Interop.fs` - structured transition verdicts and fault diagnostics for C# callers.
- `PromotionReadiness.fs` - terminal-state classification; this does not establish promotion eligibility.

## Important workflows

### Execution and valuation prices

Pass the relevant order constraint to `FillPricing`. An observed buy at 100.03 with a
100.03 limit on a 0.05 grid would round to 100.05. Replay rejects that candidate.
Paper matching keeps the admitted observation and reports `Retained` with
`LimitViolation`. Neither path rounds an inadmissible input into a trade.

`PriceSelection.Touch` prefers the ask for a buy or the bid for a sell, then a trade,
then a bar close. `Trigger` checks the trade and close first. `RiskQuote` can value
an order at the higher of the touch and the supplied midpoint. It can also value
one-sided books. Only a crossing quote is executable. A crossed or locked book
is visible through `Shape` without changing the observed price.

`PriceFreshness.Assess` takes a single as-of instant. Quote and trade ages use the
same inclusive window in both time directions. A stalled tick feed also withholds
the bar, while a bar-only feed remains available. Closing marks use a separate
calendar-day policy in `Meridian.FSharp.Ledger`.

The [pricing benchmarks](../../benchmarks/financial-pricing.md) pair synthetic
fixtures with seeded properties and allocation checks.

### Strategy lifecycle

Start enters `WarmingUp`; `WarmupCompleted` enters `Running`. Only a running strategy can pause.
Starting a paused strategy resumes its warmed state without repeating initialization. Stop enters
`Stopping`; only `StopCompleted`, after successful cleanup, enters `Stopped`. Repeated stop requests
while stopping are invalid. A faulted strategy requires successful cleanup before restarting through
warmup; failed or cancelled cleanup keeps it faulted.

Interop requires an explicit, case-sensitive state token. Missing, blank, or unsupported state
names return an invalid verdict with unchanged state and no emitted facts. Failure reasons must
be nonblank. Overloads accept the current fault reason, and verdicts retain previous and next
fault diagnostics separately from a command rejection reason.

`EmittedFacts` are deterministic policy evidence. Production C# orchestration maps them through
`StrategyLifecycleFactMapping` into the ordered `LifecycleFacts` of retained run events: request
facts accompany intent, while running/paused/stopped facts accompany verified external outcomes.
Fault facts accompany failed or cancelled events. They are not commands or a separate replay stream.
Persistence retries reuse the unchanged snapshot and fact order; legacy snapshots may omit facts.
The C# contract suite enumerates F# states and commands and compares every interop verdict with
the kernel, including the intentional `EvaluateStart("Paused")` to `Resume` translation.

## Calculation conventions

`PerformanceSeries` accepts one simple asset return and one benchmark return per period.
It prorates the annual hurdle arithmetically. Volatility and tracking error use sample
deviations. Sharpe, Sortino and information ratio scale by the square root of the frequency.
Downside deviation uses the RMS of negative excess returns only. Omega divides total
positive excess by total shortfall. Beta is covariance divided by benchmark variance.
Annual alpha scales the residual mean excess return by the frequency. Active return is
the difference between compound returns. Recovery counts observations from the deepest
trough to the first return to its peak. Ulcer index is the RMS fractional drawdown.
Undefined comparison ratios are absent. Historical backtests retain 365 periods per
year and infinite Sortino with no downside. Live reports retain 252 and zero respectively.

`ResearchStatistics` uses raw kurtosis and per-period Sharpe. The strategy builder
reports annualized Sharpe on its existing 261-weekday basis. Cross-validation chooses
half of an even number of contiguous blocks for training and evaluates the complement.
An incomplete oldest block is excluded and reported. Ties use the earliest training
trial and the test midrank. Bootstrap inference samples circular blocks of observations
and reports percentile limits and a centered two-sided test for zero mean. Record the
seed, block length and replication count. The method assumes a representative history.

## Diagrams

See `DIA-PAPER-SESSION-REPLAY` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-FSHARP-TRADING -->
| Roadmap item | Title |
| --- | --- |
| `W2-TRD-001` | Paper trading cockpit reliability |
| `W3-CONT-001` | Research to paper continuity |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-FSHARP-TRADING -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj /p:FSharpTestSlice=Trading --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

## Change rules

Keep calculation outputs stable and covered before wiring them into execution or UI flows.

## Related docs

- `docs/source/generated/source-roadmap-traceability.md`
- `docs/ai/claude/CLAUDE.fsharp.md`
