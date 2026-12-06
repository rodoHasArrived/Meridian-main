# Live Trading Engine

**Status:** active
**Owner:** core-team

The live trading engine closes the circuit between promotion governance and execution: a
promoted paper/live `StrategyRunEntry` no longer stops at an audit record — it is activated
against the live market data feed, drives the promoted strategy's callbacks, and routes the
strategy's orders through the governed OMS.

## The loop

```
providers → collectors → IMarketEventPublisher ──┬─→ DualPathEventPipeline → storage (unchanged)
                                                 └─→ LiveTradingMarketEventTap
                                                        ├─→ LiveMarketDataCache   (ILiveFeedAdapter: last trade/quote/book)
                                                        └─→ LiveMarketEventHub    (ILiveMarketEventFeed: per-session fan-out)

PromotionService.ApproveAsync ─→ IPromotedRunLauncher.TryLaunchAsync(newRun)
    LiveTradingEngine
        ├─ resolves ILiveStrategy from ILiveStrategyCatalog (run.StrategyId / "liveStrategyId" parameter)
        ├─ builds LiveStrategyExecutionContext (IBacktestContext + IExecutionContext)
        └─ LiveStrategyRunSession event loop (live analogue of BacktestEngine.RunAsync):
              feed event → OnTrade/OnQuote/OnBar/OnOrderBook → ctx.Place*Order()
              → drained orders → IOrderManager.PlaceOrderAsync (OMS pre-trade gate stack)
              → OMS ExecutionReports (fill increments) → FillEvent → OnOrderFill
              → day boundaries → OnDayEnd → daily equity metrics
        run stop → OnFinished → run recorded Completed with SummaryOnly BacktestResult metrics
```

Key components:

| Concern | Type | Location |
| --- | --- | --- |
| Feed seam + fan-out | `ILiveMarketEventFeed`, `LiveMarketEventHub` | `src/Meridian.Execution/Live/` |
| Last-price cache | `LiveMarketDataCache` (`ILiveFeedAdapter`) | `src/Meridian.Execution/Adapters/` |
| Engine + sessions | `LiveTradingEngine`, `LiveStrategyRunSession` | `src/Meridian.Strategies/Live/` |
| Strategy context | `LiveStrategyExecutionContext` | `src/Meridian.Strategies/Live/` |
| Strategy catalog | `ILiveStrategyCatalog`, `LiveStrategyCatalog` | `src/Meridian.Strategies/Live/` |
| Concrete strategies | `BuyAndHoldLiveStrategy`, `MovingAverageCrossoverLiveStrategy`, `BacktestStrategyLiveAdapter`, `LiveStrategyBase` | `src/Meridian.Strategies/Live/` |
| Promotion hook | `IPromotedRunLauncher` (optional `PromotionService` dependency) | `src/Meridian.Strategies/Interfaces/` |
| Host wiring | `AddLiveTradingEngine`, `LiveTradingMarketEventTap`, `LiveTradingEngineHostedService` | `src/Meridian/LiveTradingEngineHostServiceCollectionExtensions.cs` |

## Strategy resolution

Promotion carries only a strategy id and parameter set, so the catalog is the seam that turns
the governance record into runnable code:

1. Exact registered catalog id (`buy-and-hold`, `moving-average-crossover`, host-registered ids).
2. The run parameter `liveStrategyId` naming a registered factory (the created strategy still
   reports the run's own strategy id for lifecycle/audit alignment).
3. Otherwise the launch is deferred with an audited reason and the run entry stays retained.

Any existing `IBacktestStrategy` can run live via `BacktestStrategyLiveAdapter`; new strategies
extend `LiveStrategyBase`. The trading universe comes from the run parameters `symbols`/`symbol`
(comma/space separated) or `Execution:LiveTradingEngine:DefaultSymbols`.

## Safety posture (paper-first)

- Paper runs may always activate; fills are simulated by the paper gateways, which now price
  market fills from the live feed (last trade, then quote midpoint) before falling back to the
  loud scaffold price.
- Live runs additionally require **both** `Execution:LiveTradingEngine:AllowLiveRuns` and
  `Execution:Brokerage:LiveExecutionEnabled` (bound to `BrokerageConfiguration`); otherwise the
  launch defers and the run stays retained.
- All orders go through `IOrderManager.PlaceOrderAsync`, so the OMS placement gate, live-order
  readiness gate, operator controls (circuit breaker), Security Master gate, and risk validator
  all apply to engine-originated orders. The resolvable `IOrderGateway` is a read-only
  view in both modes: the contract has no submit or cancel member.
- Bracket orders and attached take-profit/stop-loss exits fail closed
  (`NotSupportedException`) instead of being silently dropped.
- Host shutdown stops sessions but leaves run entries open; `LiveTradingEngineHostedService`
  resumes still-open promoted runs on the next start (`ResumePendingRunsAsync`).
- Completed runs retain a `SummaryOnly` `BacktestResult` (Sharpe/drawdown/return computed from
  the session's daily equity series) so paper → live promotion evaluation has honest metrics;
  unavailable closed-trade statistics are reported as coverage warnings, not fabricated.

## Fill drain before report admission closes

The OMS publishes accepted fills to the engine through one lossless report pump. The engine admits
each run's reports into a bounded per-run channel, and a delivery worker moves them into the
session's inbox. Once a run closes report admission, a later report for it cannot reach the
session and is accounted as undeliverable, which fails the run. Admission closes in three ways:

- **Operator or lifecycle stop.** The engine closes outbound order admission, then waits (bounded
  by `Execution:LiveTradingEngine:StopFillDrainTimeout`, default 10 s) until every fill the OMS has
  already accepted for the run's orders has been admitted for the session, then closes admission,
  drains admitted reports, and completes the run.
- **Self-finish.** When the session ends by itself (its live feed ends, or the run fails), it waits
  the same way, bounded by the same timeout, before it closes admission. It skips the wait when
  admission is already closed, the run is failing on an undeliverable report, or the run is
  suspending.
- **Host shutdown.** Shutdown suspends runs for resume. It drains the OMS and the report pump, then
  closes admission without the accepted-fill wait.

Both drains use one count. For each order it placed, the session records the fill quantity the
engine has admitted into its delivery path and compares it with the OMS-accepted
`FilledQuantity`. Because an admitted report is always delivered before the session's inbox
completes, the drain does not depend on the session's event loop still running. Fills the venue
has not produced yet are not waited for. If the drain times out, the engine logs a warning, and a
fill that arrives later is undeliverable.

A report the pump cannot admit is undeliverable: the engine records a `LiveRunFillDeliveryFailed`
execution-audit entry and retains `Failed` on the run when the run can still take that transition.
The reason is one of:

| Reason | Meaning |
| --- | --- |
| `Run '<id>' closed report admission before the report reached its session.` | The report arrived after a stop, self-finish, or earlier delivery failure closed admission. |
| `Run '<id>' reached its bounded delivery capacity.` | Admission was open but the run's bounded channel (`FillReportQueueCapacity`) was full. |
| `Run '<id>' retired before the report reached its session.` | The run was no longer active on the engine. |

## Configuration

```jsonc
{
  "Execution": {
    "Brokerage": {            // binds BrokerageConfiguration (default: paper, live disabled)
      "Gateway": "paper",     // "alpaca", "ib"/"ibkr", "robinhood", "stocksharp" once enabled
      "LiveExecutionEnabled": false
    },
    "LiveTradingEngine": {
      "Enabled": true,
      "AllowLiveRuns": false,
      "DefaultSymbols": []
    }
  }
}
```

`UiServer` now invokes `AddHostedBrokerageGateways()` + `AddBrokerageExecution(...)`: the
default paper posture is unchanged, and enabling a named gateway routes live orders to the
registered brokerage gateway behind the OMS. Interactive Brokers still requires the vendor SDK
(`IBAPI` build constant) to route real orders; without it the IB gateway remains non-functional
by design.

## Tests

- `tests/Meridian.Tests/Strategies/LiveTradingEngineTests.cs` — closed-circuit loop, launch
  gating, resume sweep, promotion → launcher handoff.
- `tests/Meridian.Tests/Strategies/LiveTradingEngineTests.StopFillDrain.cs` and
  `LiveTradingEngineTests.SelfFinishFillDrain.cs` — accepted-fill drain on operator stop and
  self-finish, including the bounded timeout; `LiveTradingEngineTests.UndeliverableReason.cs` —
  undeliverable-report reasons.
- `tests/Meridian.Tests/Execution/PaperGatewayLiveFeedPricingTests.cs` — feed-priced paper fills.
- `tests/Meridian.Tests/Ui/LiveTradingEngineHostRegistrationTests.cs` — host tap composition.
