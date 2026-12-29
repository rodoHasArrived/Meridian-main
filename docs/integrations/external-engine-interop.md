# External Financial Engine Interoperability (LEAN and NautilusTrader)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24
**Governance:** Level 2 (financially consequential: commission schedules, simulation results, research indicators and trading sessions)

This is the technical integration assessment for reusing code from QuantConnect LEAN and
NautilusTrader in Meridian, and the record of the implementation batches so far (batch 2,
limit orders across engines, is §5a; batch 3, stop orders, is §5b; batch 4, bar liquidity and
participation-limited fills, is §5c; batch 5, day and immediate-or-cancel time in force, is §5d;
the indicator batch, LEAN indicator and market-breadth ports with an indicator catalog, is §5e;
batch 6, LEAN broker fee schedules in native backtests and presets, is §5f; batch 7, the US
exchange calendar checked against LEAN, is §5g). It covers what was
inspected, what was adopted and how, what was rejected and why, and how to extend the integration
without creating a second provider, accounting or execution architecture.

See the [December 11 assessment and implementation](#december-11-assessment-and-implementation) for the latest baseline, two additional LEAN fee models, source review, opportunity gates, and measured worker overhead.

## 1. Executive summary

Meridian now uses external financial technology in two ways, each chosen for its license and
coupling:

1. **Selective source port from LEAN (Apache-2.0).** Seven broker commission schedules from LEAN's
   `Common/Orders/Fees` (Interactive Brokers Pro Fixed, Charles Schwab, TradeStation for US and
   non-US residents, Tastytrade, Webull, Alpaca) are ported into
   `src/Meridian.Backtesting/Portfolio/BrokerFees/`. The rate tables and rules are LEAN's; the
   inputs are an explicit `BrokerFeeRequest`, and every branch LEAN throws on or that was not
   ported returns an explicit *unsupported* outcome rather than a zero fee. Parity tests replay
   LEAN's own upstream test cases.
2. **Isolated-process interoperability with NautilusTrader (LGPL-3.0-or-later).** The unmodified
   `nautilus_trader` package, installed by the operator, runs one deterministic bar backtest per
   short-lived Python worker (`tools/interop/nautilus_worker.py`) inside Meridian's
   `ContainedProcess` boundary. Meridian sends an engine-neutral scenario as JSON and receives a
   normalized result; nothing from NautilusTrader is linked into or shipped with Meridian.

On top of both, Meridian gains a **cross-engine financial reconciliation** capability: the same
synthetic scenario runs on Meridian's native engine and NautilusTrader, each run is checked against
an **independent reference calculation for its own declared fill convention**, and the two engines'
differences are attributed to the specific declared assumptions that explain them. Every run
produces a manifest with scenario, assumption and result hashes, engine version and adapter version.

The first real finding came from this capability: NautilusTrader stores a per-unit commission in a
`Money` value at the currency's precision, so a `$0.005`/share rate is charged as `$0.01`/share in a
USD account. Meridian's worker reports the rate actually used, and the reconciler attributes the
fee and cash differences to `feePerUnit` instead of reporting an unexplained break.

Operators reach all of this through three host CLI verbs: `--external-engines`, `--fee-quote` and
`--cross-engine-check`.

**Batch 2 (2026-12-08)** extends the scenario contract to good-til-cancelled **limit orders** on all
three paths — the reference calculation, Meridian's native engine and NautilusTrader — and names
the bar-level limit fill rule each one uses as a declared assumption (`limitFillConvention`). LEAN's
`EquityFillModel` limit rule is ported (Apache-2.0) as one of four named conventions, with LEAN's
own test cases. A synthetic limit ladder is built so the four conventions give four different
outcomes; both engines match the independent expectation for their declared convention exactly,
and every native-versus-NautilusTrader difference is attributed. Two findings: NautilusTrader fills
a limit that is marketable at submission on the submission bar at the close, and both NautilusTrader
and Meridian's optimistic mode fill a resting limit **at the limit even when the bar gaps through
it**, a price no trade printed.

**Batch 3 (2026-12-08)** adds good-til-cancelled **stop-market and stop-limit** orders with two more
declared assumptions (`stopMarketFillConvention`, `stopLimitFillConvention`) and ports LEAN's
`StopMarketFill`/`StopLimitFill` rules with LEAN's tests. For stop-market orders, LEAN, Meridian's
conservative mode and NautilusTrader 1.231.0 turn out to use the **same** rule, and the real engine
agrees with the independent expectation exactly. NautilusTrader stop-limit orders are **refused**:
on bars they were observed filling outside the bar's traded range (a buy at 101.00 on a bar that
traded 101.10–101.40), so there is no rule to compare them against yet.

## 2. Meridian baseline for the December 7 investigation

| Item | Value |
|---|---|
| Baseline | `origin/main` @ `62fa557ab8ec74f8711e7faeb8000e54363f8ae7` (2026-12-07) |
| Target framework | .NET 10 (`global.json` SDK 10.0.100), central package management (`Directory.Packages.props`) |
| Native engine | `src/Meridian.Backtesting/Engine/BacktestEngine.cs`; bar fills via `FillModels/BarMidpointFillModel.cs`; commissions via `Portfolio/ICommissionModel.cs` (`FixedCommissionModel`, `PerShareCommissionModel`, `PercentageCommissionModel`) |
| Engine selection | `BacktestEngineMode` has a single value, `Managed` |
| Default fill timing | `FillTiming.NextBar`; market orders fill at `(open + close) / 2` of the next bar plus slippage |
| Process isolation | `src/Meridian.ProcessIsolation/ContainedProcess.cs` (Windows Job Object; recursive tree termination elsewhere), already used by `Meridian.QuantScript` |
| Existing LEAN integration | Optional `EnableLeanIntegration=true` build of JSONL `BaseData` readers and a sample algorithm (`src/Meridian/Integrations/Lean/`, [guide](lean-integration.md)); `QuantConnect.*` 2.5.17414 package versions are declared but excluded from default builds |
| Existing indicators | `Skender.Stock.Indicators` 2.7.4 in `Meridian.Instruments` and `Meridian.QuantScript` |
| Existing NautilusTrader use | None |

Open pull requests checked for overlap on 2026-12-07 (#4018–#4059): none touch
`src/Meridian.Backtesting/Interop`, broker fee schedules or external engines. #4039 changes backtest
replay spooling and #4040 adds sealed research working sets in `Meridian.Backtesting`; this batch
adds new files and one project reference there and does not edit their code paths.

## 3. Upstream repositories and inspected versions

| Upstream | Revision inspected | License | Access |
|---|---|---|---|
| [QuantConnect/Lean](https://github.com/QuantConnect/Lean) | `0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9` (master, 2026-12-07) | Apache-2.0 (`LICENSE`) | Sparse clone of `Indicators`, `Common/Orders/{Fees,Fills,Slippage}`, `Common/Securities/Interfaces`, `Data/market-hours`, `Data/symbol-properties`, `Tests/Indicators`, `Tests/Common/Orders/Fees` |
| [nautechsystems/nautilus_trader](https://github.com/nautechsystems/nautilus_trader) | `3cee2aff714205b2fb365ed42bd10934bf2cca95` (develop, 2026-12-07); runtime package **1.231.0** from PyPI | LGPL-3.0-or-later (`LICENSE`) | Sparse clone of `crates/execution/src`, `crates/backtest/src`, `crates/model/src/orderbook`, `ADAPTERS.md`; runtime behaviour exercised through the installed wheel |
| nautilus_trader **1.231.0** wheel sources (batch 4) | `model/data.pxd` (`compute_bar_quarter_sizes`) and `backtest/engine.pyx` (`_process_trade_ticks_from_bar`, exhausted-book branch) as shipped inside the installed `cp313` manylinux wheel, so the citations match the exact runtime; `develop` @ `663695d39621a249858e2e05c64b1e2035d5b803` (2026-12-08) cloned for comparison | LGPL-3.0-or-later | Read only; no source copied |
| `QuantConnect.Indicators` / `QuantConnect.Common` NuGet 2.5.17414 | nuspec inspected | Apache-2.0 | Dependency closure recorded in §6 (Pass A) |

LEAN brokerage plugins live in separate `QuantConnect/Lean.Brokerages.*` repositories that this
session's GitHub scope could not enumerate; findings about them below are marked *not inspected at
source level* and are not used to justify implementation.

## 4. Source-code reuse inventory

| Meridian artifact | Upstream source | Kind | Modified |
|---|---|---|---|
| `InteractiveBrokersFixedFeeSchedule` | `Common/Orders/Fees/InteractiveBrokersFeeModel.cs` (equity, options, FX branches; futures/CFD tables not ported) | Selective source port | Yes — inputs, unsupported outcomes |
| `CharlesSchwabFeeSchedule` | `Common/Orders/Fees/CharlesSchwabFeeModel.cs` | Selective source port | Yes |
| `TradeStationFeeSchedule` | `Common/Orders/Fees/TradeStationFeeModel.cs` | Selective source port | Yes |
| `TastytradeFeeSchedule` | `Common/Orders/Fees/TastytradeFeeModel.cs` | Selective source port | Yes — position effect is caller-supplied |
| `WebullFeeSchedule` | `Common/Orders/Fees/WebullFeeModel.cs` | Selective source port | Yes |
| `AlpacaFeeSchedule` | `Common/Orders/Fees/AlpacaFeeModel.cs` | Selective source port | Yes |
| `LeanBrokerFeeScheduleTests` | `Tests/Common/Orders/Fees/{InteractiveBrokers,Webull,Alpaca}FeeModelTests.cs` | Test cases re-expressed (values only) | n/a |
| `LeanEquityLimitFillRule` (batch 2) | `Common/Orders/Fills/EquityFillModel.cs`, private `LimitFill(Security, Order, decimal)` | Selective source port of the trade-bar rule | Yes — explicit bar input instead of `Security`/`GetBestEffortTradeBar`; exchange-hours and cancellation checks left to the caller |
| `LeanEquityStopFillRule` (batch 3) | `Common/Orders/Fills/EquityFillModel.cs`, `StopMarketFill` and `StopLimitFill` | Selective source port of the trade-bar rules | Yes — explicit bar input; zero slippage; trigger state carried by the caller instead of `StopTriggered`/`StopTriggeredTime` |
| `StopFillConventionTests` (LEAN cases) | `Tests/Common/Orders/Fills/EquityFillModelTests.StopMarketFill.cs` (`PerformsStopMarketFillBuy/Sell`, `StopMarketOrderFillsAtOpenWithUnfavourableGap`) and `EquityFillModelTests.StopLimitFill.cs` (both tests) | Test cases re-expressed | n/a |
| `LimitFillConventionTests` (LEAN cases) | `Tests/Common/Orders/Fills/EquityFillModelTests.LimitFill.cs` (`PerformsLimitFillBuy/Sell`, `LimitOrderFillsAtLimitPriceWithFavorableGap`, `LimitOrderFillsAtOpenWithFavorableGap`) | Test cases re-expressed (bars and limits) | n/a |
| `LeanDayTimeInForceRule` (batch 5) | `Common/Orders/TimeInForces/DayTimeInForce.cs`, `IsOrderExpired` (equity/option/future and crypto branches), with the non-inclusive search of `Common/Securities/SecurityExchangeHours.cs` `GetNextMarketClose`, at `ae2f7e1d9e38` | Selective source port | Yes — explicit session closes instead of `Security`/exchange hours; returns the expiry instant; Forex/CFD and market-on-close branches not ported |
| `TimeInForceInteropTests` (LEAN cases) | `Tests/Common/Orders/TimeInForces/TimeInForceTests.cs` (`DayTimeInForceEquityOrderExpiresAtMarketClose`, the close column of `DayTimeInForceEquityMarketOnCloseOrderExpiresAtEndOfCloseDay`, `DayTimeInForceCryptoOrderExpiresAtMidnightUtc`) | Test cases re-expressed | n/a |
| `tools/interop/nautilus_worker.py` | Calls NautilusTrader public API (`BacktestEngine`, `Equity`, `PerContractFeeModel`, `FillModel`, `Strategy`) | Meridian-authored client of an unmodified library | n/a |

Implemented independently by Meridian (not upstream code): `EngineScenario`, `EngineRunResult`,
`ReferenceScenarioCalculator`, `CrossEngineReconciler`, `EngineRunManifest`,
`NautilusWorkerClient`, `NativeScenarioRunner`, `CrossEngineCheck`, `ExternalComponentCatalog`,
`ExternalEngineCli`; in batch 2 `LimitFillConventions`, the limit-order paths of the reference
calculator, native runner, reconciler and worker, and `SyntheticEngineScenarios.LimitLadder`.
NautilusTrader's design informed the protocol shape but no NautilusTrader code is copied. The
NautilusTrader limit convention is a description of **observed behaviour** of the 1.231.0 wheel,
written in Meridian's own words, not a port.

## 5. Selected implementation batch

| Part | What shipped |
|---|---|
| A. Component foundation | `ExternalComponentDescriptor` / `ExternalComponentCatalog`: id, upstream repository and path, pinned version or commit, SPDX license, integration mechanism, modification flag, operator-install flag. Every fee outcome and engine manifest carries one. |
| B. LEAN component reuse | Seven broker fee schedules (`IBrokerFeeSchedule`, `BrokerFeeScheduleCatalog`) and `BrokerFeeScheduleCommissionModel`, which adapts a schedule to the native engine's `ICommissionModel` for single-currency cash equities and throws rather than guessing elsewhere. |
| C. NautilusTrader interoperability | `NautilusWorkerClient` (probe, version gate, capability preflight, contained run, strict result parsing) and the Python worker. |
| D. Financial comparison | `ReferenceScenarioCalculator`, `NativeScenarioRunner`, `CrossEngineReconciler` with assumption attribution, `EngineRunManifest` reproducibility keys, `CrossEngineCheck` orchestration and JSON evidence written with `AtomicFileWriter`. |
| E. User-facing workflow | Host CLI verbs (below). |

### Operator workflow

```bash
# What is integrated, where it came from, and whether NautilusTrader is ready
dotnet run --project src/Meridian -- --external-engines

# Price one order with a LEAN-derived schedule
dotnet run --project src/Meridian -- --fee-quote --schedule lean.interactive-brokers.fixed \
  --instrument equity --quantity 10 --price 0.20            # 0.02 USD (1% cap below the $1 minimum)

# Run the synthetic round trip on the native engine and NautilusTrader, reconcile, keep evidence
pip install -r tools/interop/requirements-nautilus.txt       # into a Python of your choice
export MERIDIAN_NAUTILUS_PYTHON=/path/to/that/python
dotnet run --project src/Meridian -- --cross-engine-check --output artifacts/cross-engine
```

`--cross-engine-check` exits `0` when every difference is explained by a declared assumption,
`6` (data integrity) when any difference is unexplained. Without NautilusTrader the native run and
its reference check still run, and the NautilusTrader entry is an explicit `Unavailable` with the
pinned install command.

Observed output on the baseline (abridged):

```text
meridian.native-backtest: Completed — next-bar-open-close-midpoint, fee/share 0.005
  bar 0 Buy 100 @ 101.175  fee 0.5;  bar 2 Sell 100 @ 101.7  fee 0.5;  cash 100051.5 USD
  matches the independent expectation for its declared convention
nautechsystems.nautilus-trader@1.231.0: Completed — submission-bar-close, fee/share 0.01
  warning: per-unit commission 0.005 USD was rounded by the engine to 0.01 (currency precision 2)
  bar 0 Buy 100 @ 100.5  fee 1;  bar 2 Sell 100 @ 102.4  fee 1;  cash 100188 USD
  differs from the independent expectation only in feePerUnit-explained fee and cash
Native vs NautilusTrader: differ; assumptions are not identical — every difference attributed
```

## 5a. Batch 2 — limit orders across engines

Baseline for batch 2: `origin/main` @ `b645acd206fc450c05319d3cdc7c3b59362f6d28` (2026-12-08) merged
with the batch 1 branch (`claude/bold-ramanujan-ugf41f` @ `51bb173c`, PR #4062, still open). LEAN
was re-inspected at the same commit `0ab297a8e6fe` (`Common/Orders/Fills`, `Tests/Common/Orders/Fills`).
NautilusTrader behaviour was observed on the 1.231.0 wheel with small probe strategies before any
adapter code was written.

### What a limit order means on bars

Bars carry no queue position and no intrabar path, so every engine must assume when a resting
limit fills and at what price. Batch 2 names four such assumptions and makes each run declare one:

| `limitFillConvention` | Used by | Marketable at submission | Resting: fills when (buy; sells mirror) | Price |
|---|---|---|---|---|
| `next-bar-trade-through-gap-at-open` | LEAN `EquityFillModel` (ported rule) | Waits for next bar | low **<** limit | open if open < limit, else limit |
| `next-bar-open-at-or-through-else-trade-through` | Meridian native, `FillConservatism.Conservative` (default) | Waits for next bar | open ≤ limit, or low < limit | open if open ≤ limit, else limit |
| `next-bar-touch-at-limit` | Meridian native, `FillConservatism.Optimistic` | Waits for next bar | low ≤ limit | limit, **even on a gap** |
| `submission-close-if-marketable-else-touch-at-limit` | NautilusTrader 1.231.0, L1 bars, `prob_fill_on_limit=1`, no liquidity consumption | **Fills on the submission bar at the close** (taker) | low ≤ limit | limit, **even on a gap** (maker) |

The only difference between LEAN and Meridian's conservative rule is a bar that opens exactly at
the limit and never trades through it: Meridian fills at the open, LEAN waits.

### What shipped

| Part | What |
|---|---|
| Contract | `ScheduledOrder` limit orders are good-til-cancelled; `NormalizedFill` carries `OrderType` and `LimitPrice` so each limit order is compared with itself; `EngineAssumptionKeys.LimitFillConvention` is compared whenever either run declares it (`ComparableWhenDeclared`), so market-only runs are unaffected and an undeclared convention never looks equal. Validation rejects limit prices and bar prices off the instrument's price grid, market orders carrying a limit price, and schedules whose sells rely on limit buys that may never fill. |
| LEAN reuse | `LeanEquityLimitFillRule`, ported from `EquityFillModel.LimitFill`, with LEAN's own test cases. |
| Reference | `ReferenceScenarioCalculator.Calculate(scenario, fillConvention, limitFillConvention)` evaluates every convention independently of any engine and refuses a limit scenario without a named convention. Unfilled limits stay unfilled and are reported. |
| Native | `NativeScenarioRunner.RunAsync(scenario, FillConservatism)` places limits as `GoodTilCancelled` and declares the matching convention. |
| NautilusTrader | Worker adapter 1.1.0 submits GTC limits, states `bar_adaptive_high_low_ordering=False` and `liquidity_consumption=False` explicitly, and reports each fill's order type, limit and maker/taker side. The client maps the declared settings to a convention only when they are exactly the observed ones (otherwise `unknown`), and fails the run when a fill matches no scheduled limit or is worse than its own limit. |
| Reconciliation | Limit-order fill price, time and presence are attributed to `limitFillConvention`; market orders still to `fillConvention`. |
| Operator workflow | `--cross-engine-check --scenario limit-ladder [--native-fill-conservatism optimistic]` prints each engine's limit fills, the native-versus-NautilusTrader attribution, and the **independent expectation under every limit convention** (`limit-convention-sensitivity.json` with `--output`), so an operator sees how much a result depends on an assumption the bars cannot settle. |

### Observed output (abridged, this container)

```text
meridian.native-backtest (adapter 1.1.0): Completed — limit convention next-bar-open-at-or-through-else-trade-through
  ending cash 70113 USD — matches the independent expectation for its declared convention
nautechsystems.nautilus-trader@1.231.0 (adapter 1.1.0): Completed — limit convention submission-close-if-marketable-else-touch-at-limit
  ending cash 70163 USD — matches the independent expectation for its declared convention
Native vs NautilusTrader: differ; assumptions are not identical
  FillPrice limit buy @ 100.6 submitted at bar 0: 100.6 vs 100.5 [explained by limitFillConvention]
  FillTime  limit buy @ 99.8  submitted at bar 0: 02-05 vs 02-03 [explained by limitFillConvention]
  FillPrice limit sell @ 102  submitted at bar 0: 102.5 vs 102  [explained by limitFillConvention]
Independent expectation under each limit convention (market orders: next-bar midpoint)
  next-bar-trade-through-gap-at-open                   cash 70213 USD
  next-bar-open-at-or-through-else-trade-through       cash 70113 USD
  next-bar-touch-at-limit                              cash 70063 USD
  submission-close-if-marketable-else-touch-at-limit   cash 70073 USD
```

On a $100,000 account trading 700 shares, the limit assumption alone moves ending cash by up to
$150 on six bars. Agreement between two engines would not have revealed which of these is right;
the bars cannot say.

### Findings

1. **NautilusTrader fills marketable limits at submission.** A buy limit at or above the submission
   bar's close fills immediately at that close, as a taker, on the same bar. LEAN and Meridian wait
   for the next bar. For daily bars this is a full session of difference in fill time.
2. **Touch conventions fill gapped bars at the limit.** A resting buy at 100 on a bar that trades
   only at 98 fills at 100 under NautilusTrader's L1 bar execution and Meridian's optimistic mode.
   It never violates the limit, but no trade printed at 100. The trade-through conventions fill at
   the 98 open. `LimitFillConventionTests.NoConvention_EverFillsWorseThanTheLimit` sweeps
   8,721 bar shapes for both sides and all four conventions: no convention ever fills worse than the limit, and only the trade-through
   conventions are guaranteed to fill inside the bar's range.
3. **Bar volume.** NautilusTrader splits bar volume across the open, high, low and close; with
   `liquidity_consumption=True` a 100-share limit on a 10-share bar fills 2 shares and stays partially
   filled. The adapter fixes the setting to `False` and declares it. *Correction from batch 4:*
   `False` does not make volume irrelevant. A market order larger than the bar's last print still
   fills only that print at the close and the rest one tick worse (§5c).

## 5b. Batch 3 — stop orders across engines

Same baseline and pins as batch 2. LEAN `EquityFillModel` stop rules and their tests were read at
`0ab297a8e6fe`; NautilusTrader stop behaviour was probed on the 1.231.0 wheel (26 bar shapes for
stop-market and stop-limit, buys and sells) before adapter code was written.

| Convention | Used by | Trigger (buy; sells mirror) | Fill |
|---|---|---|---|
| **Stop-market** `next-bar-touch-at-stop-gap-at-open` | LEAN (ported), Meridian `Conservative`, NautilusTrader 1.231.0 (observed, `TriggerType.LAST_PRICE`) | high ≥ stop | the stop; the open if the bar opened at or through it |
| **Stop-market** `next-bar-touch-trigger-bar-open-close-midpoint` | Meridian `Optimistic` | high ≥ stop | (open + close) / 2 of the trigger bar, which can beat the stop |
| **Stop-limit** `strict-trigger-close-inside-limit-then-trade-through-gap-at-open` | LEAN (ported) | high **>** stop | trigger bar: only if close < limit, at min(high, limit); later bars: LEAN limit rule |
| **Stop-limit** `touch-trigger-worst-in-limit-then-open-at-or-through-else-trade-through` | Meridian `Conservative` | high ≥ stop | trigger bar: if limit ≥ max(stop, open), at min(limit, high); later bars: Meridian conservative limit rule |
| **Stop-limit** `touch-trigger-then-touch-at-limit` | Meridian `Optimistic` | high ≥ stop | from the trigger bar: at the limit when low ≤ limit |
| **Stop-limit** (none) | NautilusTrader 1.231.0 | — | **refused by the adapter** (see finding 2) |

### What shipped

- **Contract.** `ScenarioOrderType.StopMarket`/`StopLimit` and `ScheduledOrder.StopPrice`.
  Validation refuses the following:
  - missing or off-grid stops;
  - stops on market or limit orders, and limits on stop-market orders;
  - a stop already through the submission close. That is a market order in disguise: NautilusTrader
    rejects it (`reject_stop_orders`), while bar engines trigger it on the next bar.

  Stop buys never count as inventory for later sells. Scenario hashes are unchanged for scenarios
  without stops; the limit ladder's hash is pinned in a test.
- **LEAN reuse.** `LeanEquityStopFillRule`, ported, with LEAN's own test cases.
- **Reference and native engine.**
  - `ReferenceScenarioCalculator` evaluates both stop conventions and refuses stop scenarios that
    have no named convention.
  - `NativeScenarioRunner` (adapter 1.2.0) places good-til-cancelled stops and declares the
    conventions that match `BarOrderPricing` for each conservatism mode. The native fill rules
    themselves are unchanged.
- **NautilusTrader.**
  - Worker adapter 1.2.0 runs good-til-cancelled stop-market orders with `TriggerType.LAST_PRICE`,
    and states `reject_stop_orders=True` explicitly.
  - It refuses stop-limit orders, with the reason in the `unsupported` list.
  - The client maps the declared settings to the stop-market convention only when they are exactly
    the observed ones.
  - The client fails the run when a stop fill matches no scheduled stop, or is stamped at or before
    its submission bar.
- **Reconciliation.** Stop fill price, time and presence are attributed to the order type's own
  stop convention.
- **Operator workflow.** `--cross-engine-check --scenario stop-market-ladder|stop-limit-ladder`. Stop
  scenarios also print the independent expectation under each engine family's conventions
  (`stop-convention-sensitivity.json`); a family with no characterised rule for an order type in the
  scenario is left out.

### Observed output (abridged, this container)

```text
stop-market-ladder
  meridian.native-backtest (adapter 1.2.0): 59334 USD — matches its declared conventions
  nautechsystems.nautilus-trader@1.231.0 (adapter 1.2.0): 59424 USD — matches its declared conventions
  Native vs NautilusTrader: only the market buy differs [explained by fillConvention]
  families: quantconnect-lean 59334 | meridian-conservative 59334 | meridian-optimistic 59454 | nautilus 59334
stop-limit-ladder
  meridian.native-backtest: 69615 USD — matches its declared conventions
  nautechsystems.nautilus-trader: Rejected — stop-limit not characterised
  families: quantconnect-lean 69585 (b2, b3) | meridian-conservative 69615 (b1, b1) | meridian-optimistic 69585 (b1, b1)
```

### Findings

1. **Stop-market fills agree across all three codebases.** NautilusTrader's L1 bar execution, LEAN's
   `EquityFillModel` and Meridian's conservative mode all fill at the stop, or at the open on a gap.
   This is the first rule where all three agree. Agreement is still checked against the independent
   expectation, and is not taken as proof that the rule matches live markets.
2. **NautilusTrader 1.231.0 stop-limit fills on bars can fall outside the bar's range.** A buy
   (stop 101.00, limit 101.50) on a bar that opened at 101.20 and traded 101.10–101.40 filled at
   101.00. In other shapes the fill landed at the low, at the stop or at the limit, depending on the
   O→H→L→C path. The adapter refuses stop-limit orders until this is characterised (opportunity
   #40). `tests/scripts/test_nautilus_worker.py::StopLimitObservationTests` re-runs the case whenever
   NautilusTrader is installed, so an upgrade re-checks it.
3. **Meridian's optimistic stop-market fill can beat the stop.** On the ladder, a 101.20 buy stop
   fills at the 100.80 trigger-bar midpoint. `FillConservatism.Optimistic` already documents this
   and flags it in the bias disclosure; the sensitivity report now puts a number on it (+120 USD on
   the ladder).
4. **LEAN ignores a bare touch of a stop-limit's stop.** LEAN uses a strict trigger, so a stop-limit
   whose stop the bar only touches does not trigger; Meridian's conservative mode triggers it. On
   the ladder this moves both stop-limit fills by one or two bars.

## 5c. Batch 4 — bar liquidity and participation-limited fills

Opportunity #38. Batches 1–3 used orders far below each bar's volume, so no engine's volume
handling showed. This batch makes the volume assumption explicit. It names how much of a market
order a bar can absorb, makes each engine declare its rule, and checks each engine against the
independent expectation for the rule it declared.

### Why it was needed

Probing the 1.231.0 wheel found that NautilusTrader **already limits market fills by bar volume
with `liquidity_consumption=False`**, the setting batches 1–3 declared as "no volume effect". A
600-share market buy on a 1,000-share bar closing at 100.00 fills 250 at 100.00 and 350 at 100.01.
Before this batch, such a scenario produced a fill-price difference that no declared assumption
explained. The CLI would have exited 6 with an "unexplained" discrepancy, and the cause would
have been left for an operator to find.

### The three named conventions (`barLiquidityConvention`)

| Value | Used by | Rule |
|---|---|---|
| `full-quantity-at-rule-price` | Meridian native, uncapped (default); reference default | The whole order fills at the price its fill rule picks |
| `next-bar-participation-cap-remainder-expires` (+ `participationRate`) | Meridian native with `MaxParticipationRate > 0` | The bar after submission offers `floor(volume × rate)` shares in total, **one budget per bar and symbol shared by every order filling on it** (buys before sells, then placement order), at that bar's open/close midpoint; each day order's remainder expires at that session's end |
| `last-print-size-at-close-remainder-one-tick-through` | NautilusTrader 1.231.0, L1 bars, `liquidity_consumption=False` | The order fills at the submission close for at most the size of the last trade print the bar produced; the remainder fills one price increment worse. Orders do not deplete each other |

NautilusTrader's print sizes come from `compute_bar_quarter_sizes` (`nautilus_trader/model/data.pxd`).
The engine replays a bar as open, high, low and close prints. The open, high and low prints each
carry `floor(volume/4)`, at least one unit, and the close print carries the rest. A print that does
not move the price is skipped (`_process_trade_ticks_from_bar` in `nautilus_trader/backtest/engine.pyx`).
So a bar that closes at its low ends on a quarter-size print, and a flat bar at the previous price
emits nothing and keeps the previous bar's size. The one-tick remainder is the "exhausted book
volume" branch of `OrderMatchingEngine` in the same file, which applies to market and stop-market
orders on an L1 book. Meridian **describes** this behaviour in its own code
(`BarLiquidityConventions`). It copies no NautilusTrader source, and the library stays unmodified
and out of process.

### What shipped

- `BarLiquidityConventions`: the three values, plus `QuarterPrintSizes` and `LastPrintSizes`, which
  replay a scenario's bars exactly as the engine does, and `ParticipationCap`.
- `EngineAssumptionKeys.BarLiquidityConvention` and `ParticipationRate`, which are compared whenever
  either run declares them. For market orders, price, fee, position and cash differences can be
  attributed to them. A fill-quantity difference is explained only by `participationRate`: the
  last-print rule moves the remainder's price, never the quantity, so a shortfall stays
  unexplained. Liquidity keys never explain a limit or stop order's difference.
- `ReferenceScenarioCalculator` 1.3.0 evaluates all three conventions. It **refuses** combinations
  that are not characterised:
  - a cap with limit or stop orders;
  - the last-print rule with next-bar fills;
  - limit and stop orders larger than a quarter of a bar's volume under the last-print rule.
  It also refuses any schedule whose liquidity-limited fills would leave a sell larger than the
  holding. Uncapped runs keep their earlier behaviour.
- `NativeScenarioRunner` 1.3.0 accepts a participation cap. It passes the cap as
  `BacktestRequest.MaxParticipationRate` and declares it. It refuses a cap with limit or stop orders
  and a cap that would cause a short sale, both before the engine runs, and it warns for every
  capped remainder.
- Worker and client 1.3.0 set `book_type=L1_MBP` explicitly and report `barLiquidityModel`. The
  client maps that report to the named convention only together with `L1_MBP`,
  `liquidity_consumption=False` and non-adaptive high/low ordering; anything else maps to
  `unknown`. Limit and stop orders larger than a quarter of a bar's volume are refused before
  launch, by both the client and the worker.
- The `thin-liquidity` scenario, `--native-max-participation <0..1>`, and a
  `liquidity-convention-sensitivity.json` evidence file. The file shows the expected outcome under
  all four market-fill and liquidity pairings.
- **Earlier evidence is unchanged.** A run declares a liquidity convention only in two cases. The
  first is when the native run is capped. The second is when `EngineScenario.HasOrdersAboveQuarterBarVolume`
  holds: a market order is larger than the last print its submission bar leaves (which a flat bar
  can carry over from a thinner bar), or a limit or stop order is larger than a quarter of a bar it
  could fill on. Otherwise all three conventions fill in full at the rule's price, so batches 1–3
  keep their assumption and result hashes.

### Observed output (abridged, this container)

```
--cross-engine-check --scenario thin-liquidity --native-max-participation 0.10
meridian.native-backtest (adapter 1.3.0): Completed
  liquidity next-bar-participation-cap-remainder-expires at 0.1 of bar volume
  bar 0 Buy 120 @ 100.75 | bar 2 Sell 90 @ 100.7   cash 196970.9 USD
  matches the independent expectation for its declared convention
nautechsystems.nautilus-trader@1.231.0 (adapter 1.3.0): Completed
  liquidity last-print-size-at-close-remainder-one-tick-through
  bar 0 Buy 503 @ 100.4 + 297 @ 100.41 | bar 0 Buy 200 @ 100.4 | bar 2 Sell 450 @ 100.9 + 150 @ 100.89   cash 160119.53 USD
  matches the independent expectation for its declared convention
Native vs NautilusTrader: differ; assumptions are not identical (every difference attributed)
Independent expectation: next-bar uncapped 159,654 | next-bar 10% cap 196,970.90 | submission-close uncapped 160,124 | NautilusTrader last print 160,119.53 USD
```

### Findings

1. **`liquidity_consumption=False` still limits market fills on bars** (above). The effect is one
   tick on the excess over the last print, here 2.97 + 1.50 USD. It is small per order but
   systematic, and it grows with order size relative to volume.
2. **The size available depends on the bar's shape, not only its volume.** A bar that closes at its
   low offers a quarter of its volume, not the close print. A flat bar at the previous price offers
   the *previous* bar's size.
3. **Meridian's participation cap is one budget per bar and symbol.** Since #4095 the native
   engine shares `floor(volume × rate)` across every working order in the symbol
   (`Engine/ParticipationBudget.cs`), so splitting an order no longer raises participation. In the
   thin-liquidity scenario buy A takes bar 1's whole 120 shares and buy B fills nothing. The
   reference applies the same shared budget, buys before sells and then in placement order.
4. **A capped market (day) order's remainder expires after one daily bar.** It does not keep
   working. A capped buy followed by a full-size sell can therefore sell more than was bought. The
   reference and the native adapter refuse such schedules rather than model a short sale in a cash
   account.

## 5d. Batch 5 — day and immediate-or-cancel time in force across engines

**Date and baseline:** 2026-12-13, `origin/main` @ `518d72c6673d34082ba6f8403da960270f5d0eb8`.
**Upstream inspected:** QuantConnect/Lean `ae2f7e1d9e381c3b77f0506757271d1f6d4bcaaf` (master, 2026-12-11),
`Common/Orders/TimeInForces/*`, `Common/Securities/SecurityExchangeHours.cs` and
`Tests/Common/Orders/TimeInForces/TimeInForceTests.cs`. The NautilusTrader 1.231.0 wheel was installed
from PyPI, and its shipped `backtest/engine.pyx` was read and run.

This batch implements opportunity #41. Batches 1–4 ran limit and stop orders only as good-til-cancelled.
Real strategies more often use day orders, and sometimes immediate-or-cancel (IOC) orders. On daily
bars both are ambiguous. An order placed at a session's close may belong to that session or to the
next one. "Immediately" may mean against the close the order was placed at, or against the next bar.
This batch names each reading as a declared assumption, makes every engine declare the one it uses,
and checks each engine against the independent expectation for its own declaration.

### What the engines actually do

| Engine | Day order placed at bar N's close | IOC limit placed at bar N's close |
|---|---|---|
| QuantConnect LEAN (`DayTimeInForce`, ported) | Expires at the first session close strictly **after** the order time (`GetNextMarketClose` is non-inclusive), so it works through bar N+1. Crypto day orders expire at the next midnight UTC | LEAN has no IOC time in force |
| Meridian native, next-bar timing | The `BacktestEngine` day-end sweep removes it at the end of the first session that traded after submission, which is bar N+1 | Evaluated on bar N+1 alone under the run's limit rule; the unfilled part is cancelled (`BarTimeInForce`) |
| NautilusTrader 1.231.0 venue (observed) | **Never expires.** `OrderMatchingEngine.iterate` expires only orders with an `expire_time_ns` (GTD); a `TimeInForce.DAY` order rests like GTC. A DAY buy @ 99.00 placed on day 1 filled on day 3 | Judged once, at submission, against the last price (`_process_limit_order`). A marketable order fills at the submission close; any other is cancelled at the submission timestamp |
| Meridian's NautilusTrader adapter 1.4.0 | Submits `TimeInForce.DAY`, then **cancels the order itself** in `on_bar` of the first bar after submission. The venue has already matched that bar, so the order works through bar N+1. The worker reports each cancellation as a warning | Left to the venue |

### The named conventions

| Key | Value | Used by |
|---|---|---|
| `dayTimeInForceConvention` | `day-expires-at-first-session-close-after-submission` | LEAN (ported rule), Meridian native, NautilusTrader through the adapter |
| | `day-not-expired-by-venue-works-as-gtc` | NautilusTrader's venue left alone. This is a reference value for quantifying the gap; no engine run declares it |
| `immediateOrCancelConvention` | `ioc-first-bar-after-submission-then-cancel` | Meridian native |
| | `ioc-at-submission-close-then-cancel` | NautilusTrader 1.231.0 |

Both keys are declared **only** when a scenario has such orders. Good-til-cancelled scenarios keep
their scenario, assumption and result hashes exactly. A test pins the five built-in scenarios to the
hashes they had on the baseline.

### What shipped

- **LEAN source port (Apache-2.0, modified):** `LeanDayTimeInForceRule` carries
  `DayTimeInForce.IsOrderExpired`'s equity/option/future branch and crypto branch, together with the
  non-inclusive session search of `SecurityExchangeHours.GetNextMarketClose`. It returns the expiry
  instant instead of a bool. The Forex/CFD 17:00 New York cut-off and the market-on-close extension
  are not ported. LEAN's own test cases are re-expressed in `TimeInForceInteropTests`: expiry at
  16:00 and not at 15:59:59, the 2016-11-25 early close, an order placed after the close, and the
  crypto midnight-UTC expiry. A further case covers an order placed exactly at a close. The port is
  catalogued as `quantconnect.lean.day-time-in-force`.
- **Scenario contract:** `ScheduledOrder.TimeInForce` (`GoodTilCancelled` by default, `Day`, `ImmediateOrCancel`).
  Validation refuses any time in force without a characterised rule on some engine: day or IOC
  market orders, IOC stop orders, day stop-limit orders, and undefined values. It also refuses two
  orders that differ only in time in force, because their fills could not be told apart.
  `NormalizedFill` carries the time in force, and fills group by it.
- **Reference calculation 1.4.0** limits each order to the bars its time-in-force convention allows.
  It refuses a scenario with day or IOC orders and no named convention, never guessing one.
- **Native runner 1.4.0** passes `TimeInForce.Day`/`ImmediateOrCancel` to the engine and declares the
  matching conventions.
- **Worker and client 1.4.0** send each order's time in force and report `dayExpiryModel`,
  `venueDayExpiry` and `iocModel`. The client maps those reports to a named convention only when
  they are exactly these values; anything else maps to `unknown`, which never looks comparable. The
  client also **refuses** a reported fill for a day order stamped after its session ended, or for an
  IOC order after its submission bar. Day orders on intraday bars are refused, because the adapter
  cannot tell where a session ends there.
- **Reconciler:** a day or IOC order's missing, extra or late fill is attributed to its
  time-in-force convention first and to the price rule second. Its fill price is attributed to the
  price rule first.
- **Operator workflow:** `--cross-engine-check --scenario time-in-force-ladder` prints each engine's
  declared day/IOC rules and the time-in-force label of each fill. It also prints a sensitivity table
  per engine family, and writes `time-in-force-convention-sensitivity.json` next to the manifests.
  LEAN is left out of that table because it has no IOC.

### Observed output (abridged, this container)

```
--cross-engine-check --scenario time-in-force-ladder           (scenario hash 3c9353ca68fa977a…)
meridian.native-backtest (adapter 1.4.0): Completed
  day orders day-expires-at-first-session-close-after-submission, IOC orders ioc-first-bar-after-submission-then-cancel
  ioc sell 100 @ 100.8 (b1) | ioc buy 100 @ 100.6 (b1) | day stop buy 100 @ 101.2 (b1) | market buy 300 @ 100.8   cash 59654 USD
  matches the independent expectation for its declared convention
nautechsystems.nautilus-trader@1.231.0 (adapter 1.4.0): Completed
  warning: day order …-3 submitted at bar 0 was cancelled by the adapter after bar 1 (the venue does not expire DAY orders)
  day orders day-expires-at-first-session-close-after-submission, IOC orders ioc-at-submission-close-then-cancel
  market buy 300 @ 100.5 (b0) | ioc buy 100 @ 100.5 (b0) | day buy 100 @ 99.8 (b1) | day stop buy 100 @ 101.2 (b1)   cash 39694 USD
  matches the independent expectation for its declared convention
Native vs NautilusTrader: differ; assumptions are not identical — every difference attributed
  MissingFill immediate-or-cancel limit sell @ 100.8 [explained by immediateOrCancelConvention]
  FillTime    immediate-or-cancel limit buy @ 100.6  [explained by immediateOrCancelConvention]
  ExtraFill   day limit buy @ 99.8                   [explained by limitFillConvention]
Day/IOC sensitivity (next-bar midpoint market fills): meridian-conservative 59,654 | meridian-optimistic 49,713 |
  nautilus-trader-1.231.0 39,604 | nautilus-trader-1.231.0-venue-day 59,702 USD
```

Two executions produced identical assumption hashes, reproducibility keys and result hashes for both
engines. The retained evidence is in
[`docs/testing/evidence/external-engine-interop-2026-12-13/`](../testing/evidence/external-engine-interop-2026-12-13/).
The two `manifest.*.inputs.json` files omit the derived `reproducibilityKey` field.
It is a SHA-256 digest of the scenario hash, component ID, engine version, adapter version
and assumptions hash, separated by line feeds. Run `python tests/scripts/test_interop_evidence.py`
to reconstruct the original CLI output and verify each complete file against its recorded SHA-256.
The CLI manifest schema is unchanged.

With the interpreter absent, the NautilusTrader entry was an explicit `Unavailable` with the install
instruction, and the native run and its check still completed.

### Findings

1. **NautilusTrader's simulated venue does not expire DAY orders in bar backtests.** An adapter that
   only passed `TimeInForce.DAY` through would have reported fills that a real venue never gives.
   On this ladder that is two extra fills (day sell @ 101.50 on bar 2 and day stop sell @ 99.50 on
   bar 3) and +20,098 USD of cash. `TimeInForceObservationTests` pins the behaviour, so an upgrade
   that starts expiring DAY orders is detected. Whether to report it upstream is a review item.
2. **"Immediate" means different bars on each engine.** On the ladder, Meridian fills the IOC sell
   @ 100.80 when bar 1 trades through it, and NautilusTrader cancels it at submission. The IOC buy
   @ 100.60 fills on both, a bar apart and 0.10 apart. Neither engine is wrong. They answer different
   questions, and comparing them without the declared convention would suggest a pricing error.
3. **A day order changes the conservative outcome, not only the optimistic one.** Under
   Meridian's conservative rule, the day buy @ 99.80 is only touched on bar 1. Good-til-cancelled, it
   would fill when bar 3 trades through; as a day order it expires unfilled.
4. **LEAN's non-inclusive close matters on bars.** An order placed exactly at a session close
   belongs to the next session in LEAN. Meridian's next-bar day-end sweep gives the same answer. A
   reading that treats the submission session as "today" would expire every day order placed at a
   daily close without a chance to fill.

### Limits of this batch

Day orders are supported only on one-bar-per-session scenarios. Good-til-date, fill-or-kill,
at-the-open and at-the-close orders are not in the scenario contract. IOC is supported for plain
limits only. The native engine still has no "IOC at submission" mode, so the two IOC readings
cannot be compared on one engine. The NautilusTrader day expiry is the adapter's, not the venue's.

## 5e. Indicator batch — LEAN indicator and market-breadth ports, indicator catalog

**Date and baseline:** 2026-12-16, `origin/main` @ `fed90d9b089b92e471bfd3816b8eadadfd139fff`.
**Upstream inspected:** QuantConnect/Lean `8d37eb82315f2c806a82cf467a72e335c78bdda8` (master,
2026-12-15): `Indicators/*` (172 files), `Tests/Indicators/*` and `Tests/TestData/*`. Skender.Stock.Indicators
2.7.4 (already pinned) was enumerated from the shipped assembly to find what it lacks.
**Overlap:** PR #4427 (open) is the fee-schedule batch from §14 item 1. This batch does not touch fee
schedules, the backtest engine or presets; it shares only `ExternalComponentCatalog.cs` (one new entry).

This batch implements opportunities #20 and #21 (§7), which were the fourth recommended batch.
Batch 1 rejected the `QuantConnect.Indicators` package (#19) because of its dependency closure and
recommended porting the indicators Skender does not provide, with their upstream tests. It does that
for seven single-series indicators and LEAN's cross-sectional market-breadth family. It also adds the
catalog that makes every QuantScript indicator discoverable with its warm-up, inputs and provenance.

### What was selected, and why these

Skender 2.7.4's public `Get*` indicator methods were listed from the shipped assembly. Of LEAN's 172 indicator files, the ones with no Skender
equivalent, a self-contained implementation (no `MathNet`, option-model or consolidator dependency)
and an upstream test vector were chosen:

| Meridian method | LEAN source | LEAN vector (rows compared) | Tolerance |
|---|---|---|---|
| `series.MassIndex(9, 25)` | `MassIndex.cs` | `spy_mass_index_25.txt` (406) | 1e-3 |
| `series.KnowSureThing(...)` (KST and signal) | `KnowSureThing.cs` | `spy_with_kst.csv` (466, 458) | 1e-3 |
| `series.RogersSatchellVolatility(n)` | `RogersSatchellVolatility.cs` | `spy_with_rsv.csv` (492) | 1e-3 |
| `series.InternalBarStrength()` | `InternalBarStrength.cs` | `spy_with_ibs.csv` (500) | 1e-3 |
| `series.NormalizedAverageTrueRange(n)` | `NormalizedAverageTrueRange.cs` | `spy_natr.txt` (495) | 1e-3 |
| `series.TimeSeriesForecast(n)` | `TimeSeriesForecast.cs` | `spy_tsf.csv` (396 of the first 400 rows), and LEAN's Tulip case | 1e-3, cents |
| `series.TargetDownsideDeviation(n, mar)` | `TargetDownsideDeviation.cs` | `spy_tdd.csv` (397 of the first 400 rows) | 1e-6 |
| `MarketBreadth.AdvanceDeclineDifference/Ratio/VolumeRatio`, `ArmsIndex` | `AdvanceDecline*.cs`, `ArmsIndex.cs` | `arms_data.txt` (251 dates after the first) | 1e-3 |
| `MarketBreadth.McClellanOscillator`, `McClellanSummationIndex` | `McClellanOscillator.cs`, `McClellanSummationIndex.cs` | Not replayed; see finding 3 | Independent EMA calculation |

Not selected: indicators Skender already has (Hurst, ALMA, KAMA, STC, Vortex, Chop and others), so
Meridian keeps one implementation of each; `NewHighsNewLows` (needs rolling highs per constituent; a
follow-on); `RelativeDailyVolume` and `IntradayVwap` (intraday, while QuantScript series are daily);
option greeks and implied volatility (#18, rejected); ARIMA, `LeastSquaresMovingAverage` and
`CrossSectionalInformationCoefficient` (MathNet regression paths; Meridian already pins Math.NET, so
these are a separate, larger port).

### What shipped

- **LEAN source port (Apache-2.0, modified):** `src/Meridian.QuantScript/Api/LeanIndicatorExtensions.cs`
  and `MarketBreadth.cs`. Each keeps LEAN's header and a dated modification notice that lists the
  ported files. The arithmetic, smoothing, readiness rules and defaults are LEAN's, in decimal where
  LEAN uses decimal. The building blocks they compose (LEAN's SMA-seeded EMA, rolling `Sum`,
  `RateOfChange`, `TrueRange`) are ported as two small internal helpers.
- **Component record:** `ExternalComponentCatalog.LeanIndicators` (`quantconnect.lean.indicators`,
  pinned to `8d37eb82315f`), so `--external-engines` lists it beside the fee and fill ports.
- **Indicator catalog:** `IndicatorCatalog.All` describes all 29 QuantScript indicators (16 Skender, 7
  LEAN single-series, 6 breadth). Each entry has its script call, family, inputs, parameters with
  defaults and minimums, outputs, warm-up at defaults and as a rule, frequency, and the component that
  computes it: the Skender version read from the loaded assembly, or the LEAN commit and upstream file.
  Notes record each deliberate difference from upstream.
- **Operator workflow:** `GET /api/quant/indicators` (strategy view or manage permission) returns the
  catalog. It does not need the QuantScript worker, so it answers when Quant Lab execution is off. A
  new Quant Lab template, **Market breadth (LEAN indicators)**, computes advance/decline, TRIN and the
  McClellan oscillator over a synthetic universe and plots them with LEAN's Mass Index. Scripts call
  the ports directly (`spy.MassIndex()`, `MarketBreadth.Observe(universe)`); no new import is needed.
- **Vendored vectors:** eight LEAN `Tests/TestData` files under
  `tests/Meridian.QuantScript.Tests/Indicators/LeanVectors/` with a README naming the commit, license
  and truncation. They are test inputs only.

### Financial-integrity rules (deliberate differences from LEAN)

| Situation | LEAN at `8d37eb82315f` | Meridian port |
|---|---|---|
| Before the indicator is ready | Sentinel values: Mass Index returns its sum period; KST, RSV and TSF return 0; NATR and TDD return partial values | `null` until ready, at exactly the warm-up the catalog declares |
| Undefined value | 0 for a zero price (RSV skips the bar, NATR divides by 0 → 0), 0 for a zero ROC base, 0 for a zero EMA ratio | `null`. A rolling window containing an undefined term stays `null` until the term leaves it |
| A/D ratio with no decliners | Returns the advancer count (volume ratio: the advancing volume) | `null` |
| TRIN with no advancers (0 / 0) | 0 | `null` |
| Breadth date with a missing constituent | Not computed; LEAN keeps showing its previous value | `null`, and the observation names the missing symbols |
| Constituent listed or delisted mid-history | Counts as missing until `Remove` is called | `BreadthConstituent(series, From, To)` membership windows; delisted names stay in history (no survivorship filter) |
| Out-of-order or duplicate bars | Indicator state silently mixes them | `ArgumentException` naming the index; nothing is reordered or de-duplicated |
| McClellan Summation start | Adds the oscillator's pre-ready output (fast EMA − 0) to a starting value | Starts on the first ready oscillator value from an explicit `startingLevel` (default 0) |
| Internal bar strength of a zero-range bar | 0.5 | 0.5 (kept: it is the indicator's convention, not a substitute for missing data) |

These are refusals to substitute a number for missing information. They never change a value LEAN
defines: on every row where both have a value, the port matches LEAN's vector within LEAN's tolerance.

### Findings

1. **The parity tests found two more LEAN substitutions.** The A/D ratio with zero decliners returns
   the advancer count, and TRIN on an all-declining date is 0 where it is 0 / 0. Both occur in LEAN's
   own vector (all-advancing and all-declining dates of a three-stock universe). Treated as numbers, they
   would put extreme readings into a breadth signal on exactly the days breadth is most one-sided. The
   test asserts that LEAN's value is the substitute on those dates, so an upstream fix will be noticed.
2. **Warm-up sentinels are a look-ahead-free but signal-corrupting hazard.** LEAN's Mass Index reports
   25 for its first 40 bars, which a threshold rule ("reversal bulge above 27") would read as a real
   value. The catalog test measures each indicator's first non-null bar and requires it to equal the
   declared warm-up, for the Skender entries too, so a Skender upgrade that changes warm-up is caught.
   The first measurement corrected one declaration (SuperTrend needs 11 bars, not 10).
3. **LEAN's McClellan vector cannot be replayed through a public API.** `TestMcClellanOscillator`
   injects prior EMA values (−209.85, −186.41) into the EMAs as their first samples and sets the
   summation to −606.25 before replaying `mcclellan_data.csv`. A prototype confirmed that with those
   injected samples the oscillator matches the file within 5e-8, and that the file's summation is a
   running sum of the oscillator from an external starting level. Meridian exposes the starting level
   (`startingLevel`) but not EMA sample injection, and the McClellan tests check against an
   independent EMA calculation instead.
4. **No look-ahead.** For every LEAN port, the value on each bar equals the value computed on the
   series truncated at that bar (four cut points, including inside warm-up).

### Limits of this batch

QuantScript price series are daily, so every indicator is daily-only (the catalog says so). No
Strategy Designer block uses the catalog yet; it is exposed to scripts, the endpoint and the
template. The browser and WPF workstations do not yet render the catalog. Breadth reads closes and
volumes as supplied: it does not adjust for splits, so a universe must use one consistent price
basis. Nothing here touches execution, the ledger or Security Master.

## 5f. Batch 6 — LEAN broker fee schedules in native backtests and presets

Baseline for batch 6: `origin/main` @ `d85b713df1674de13ee306ba548a8009338929d4` (2026-12-16). LEAN
was re-inspected at `8d37eb82315f2c806a82cf467a72e335c78bdda8` (master, 2026-12-15; sparse clone
of `Common/Orders/Fees` and `Tests/Common/Orders/Fees`). Open pull requests #4374–#4422 were checked
for overlap: none touch `src/Meridian.Backtesting/Portfolio/BrokerFees`, `BacktestRequest`
commission fields or the cost and fill preset endpoints.

### Why it was needed

Batches 1–5 ported eleven LEAN broker schedules, but a native backtest could still only charge the
three hand-entered models (`PerShare`, `Percentage`, `Free`). The ported schedules were reachable
from `--fee-quote` alone, so the upstream code reduced no research effort: a researcher wanting
IBKR Pro Fixed pricing had to approximate it with a per-share rate and a minimum, which cannot
express IBKR's 1%-of-trade-value cap. This batch closes opportunity #7.

### What shipped

| Part | What |
|---|---|
| LEAN reuse | Five more LEAN fee models ported at `8d37eb82315f` into `Portfolio/BrokerFees/LeanUsEquityFeeSchedules.cs`: `WolverineFeeModel` (USD 0.005/share), `AxosFeeModel` (0.0035/share), `RBIFeeModel` (0.005/share), `TDAmeritradeFeeModel` (equities free, equity options 0.65/contract) and the US branches of `ExanteFeeModel` (0.02/share, options 1.50/contract, futures 1.50/order). New component record `quantconnect.lean.us-equity-fee-models`. |
| Request contract | `BacktestCommissionKind.BrokerSchedule` (appended, so existing ordinals are unchanged) with `BacktestRequest.CommissionScheduleId` and `CommissionScheduleVersion`. A broker schedule must name both; any other kind must name neither (`CommissionScheduleSelection`). |
| Run identity | `ExecutionRealismDescriptor` carries the schedule id and version and emits them only when present, so every fingerprint recorded before this batch is unchanged and a schedule-version change produces a different fingerprint. |
| Engine | `BrokerFeeScheduleSelection.Resolve` runs before any data is read and refuses an unknown id, another spelling of an id, a version the host does not carry, and a schedule that cannot price both sides of a US equity order in USD. After Security Master resolution, `RequireShareLots` refuses fund units and face-value bonds. The schedule is applied through the existing `BrokerFeeScheduleCommissionModel` and the existing whole-order increment (`OrderCommission.CalculateIncrement`), so a minimum or cap applies once per order across partial fills. |
| Presets | `CostAndFillSettings`/`CostAndFillSettingsDto` carry the pinned schedule; the preset store validates the shape and the host endpoints refuse an unknown schedule (`unknown_fee_schedule`), another version (`fee_schedule_version`) or a quotes-only schedule (`fee_schedule_not_backtestable`) before a preset version is written. |
| Discovery | `GET /api/strategies/broker-fee-schedules` lists every schedule with version, upstream path, commit, license and native-backtest readiness; `--external-engines` prints the same readiness. |
| Read model | `StrategyRunExecutionAssumptionsDto` exposes the schedule id and version; the browser run-assumptions panel and the shared .NET presentation render "Broker fee schedule lean.interactive-brokers.fixed (version lean-0ab297a8e6fe)". |

Implemented independently by Meridian (not upstream code): the request fields, selection and
refusal rules, fingerprint fields, preset validation, endpoint and read-model changes. Only the
five rate rules in `LeanUsEquityFeeSchedules.cs` are upstream code.

### Operator workflow

```bash
# Which schedules a backtest can use, and at which version
dotnet run --project src/Meridian -- --external-engines
curl -s http://localhost:8080/api/strategies/broker-fee-schedules

# Create a preset pinned to IBKR Pro Fixed (ModifyConfig, reason required); body below
curl -s -X POST http://localhost:8080/api/strategies/cost-and-fill-presets \
  -H 'content-type: application/json' --data @ibkr-preset.json
```

`ibkr-preset.json`:

```json
{
  "name": "IBKR Pro Fixed",
  "reason": "Broker-accurate research costs",
  "settings": {
    "commissionKind": "BrokerSchedule", "commissionRate": 0, "commissionMinimum": 0,
    "slippageBasisPoints": 5, "marketImpactCoefficient": 0.1, "maxParticipationRate": 0,
    "fillTiming": "NextBar", "fillConservatism": "Conservative",
    "commissionScheduleId": "lean.interactive-brokers.fixed",
    "commissionScheduleVersion": "lean-0ab297a8e6fe"
  }
}
```

Code callers use `BrokerFeeScheduleSelection.Pin(request, "lean.interactive-brokers.fixed")`.

### Financial check (synthetic, independently calculated)

`BrokerScheduleBacktestTests` runs a native round trip of 100 shares of a sub-dollar stock: a buy
filled at the next-bar midpoint of 0.50 and a sell at 0.60, zero slippage.

| Commission model | Buy fee | Sell fee | Ending cash (from 100,000) |
|---|---:|---:|---:|
| Request-default `PerShare` 0.005, minimum 1.00 | 1.00 | 1.00 | 100,008.00 |
| `lean.interactive-brokers.fixed`: max(0.005 × 100, 1.00) capped at 1% of value | **0.50** | **0.60** | **100,008.90** |
| `lean.axos`: 0.0035 × 100, no minimum | 0.35 | 0.35 | 100,009.30 |

The expected values are computed in the test from the published rules, not by calling the
schedule. On low-priced shares the hand-entered per-share model overstates IBKR's cost by up to
100%; the cap is not expressible without the schedule.

### Findings

1. **LEAN's per-share models are type-blind.** Wolverine, Axos and RBI charge `feesPerShare ×
   |quantity|` for every security type, so an option or futures order is charged per contract at the
   share rate. Meridian ports only the US-equity reading and refuses the rest.
2. **Exante non-US equities price on `Order.Price`.** For a market order that is not the fill price,
   so the branch was not ported. LEAN's forex branch needs a USD order value and was not ported.
3. **No upstream tests exist** for the five models (`Tests/Common/Orders/Fees` has none at
   `8d37eb82315f`). The rules are one line each; Meridian's tests assert each default rate and every
   refusal.
4. **Two catalog schedules are quotes only.** `lean.public.crypto` and `lean.binance.spot-tier1`
   cannot price US equities, so a backtest or preset naming them is refused rather than charged zero.

### Limits of this batch

- The native commission seam carries no instrument class or currency, so schedules apply to US cash
  equities in USD only. Options, futures, FX and crypto pricing remain `--fee-quote` only.
- Symbols with no Security Master definition keep the engine's legacy share assumption.
- The browser and WPF preset editors do not yet offer a schedule picker; a `BrokerSchedule` preset is
  created through the API and is displayed everywhere, and an editor shows the commission kind as
  unknown rather than dropping the schedule silently (#52).
- Rates are LEAN's model at the pinned commit, not verified current broker pricing.

## 5g. Batch 7 — US exchange calendar checked against LEAN

**Date and baseline:** 2026-12-24, `origin/main` @ `ba8e244aa3ee2b969318a77e806ec8cd06fe0303`.
**Upstream inspected:** QuantConnect/Lean `3b9b8e2c5f1e832f69b6e2c4f804ab95ad291268` (master, 2026-12-23):
`Data/market-hours/market-hours.json`, `Common/Securities/{MarketHoursDatabase,MarketHoursSchedule,MarketHoursDateOverride}.cs`
and `Common/Util/{MarketHoursDatabaseJson,MarketHoursDatabaseJsonConverter}.cs`. NautilusTrader's newest
release is still 1.231.0, the pinned version, so its worker is unchanged; all six built-in scenarios
were re-run on the real engine at this baseline and exited 0.
**Overlap:** no open pull request changes the same files. #4733 changes
`HistoricalSessionScheduleResolver`, which reads this calendar, but not the calendar itself.

This batch implements the US-equity part of opportunity #5.

### Why it was needed

`TradingCalendar` derives US holidays from rules and ignored the days on which the exchange closed
without a rule. Comparing it with LEAN found nine missing closures and three wrong early closes since
1998. The calendar decides which daily bars must exist, so each missing closure became a missing bar:

- A Strategy Designer replay over any window containing one of those days was refused with
  "Historical daily bars are missing", although the history was complete.
- Backfill receipts, coverage and completeness views expected a session no provider can supply.
- A fill on the evening before such a day was given a trade date on which the exchange was closed.

### What was wrong and how it was settled

LEAN is one source, so each disputed date was also checked against `exchange_calendars` 4.13.4
(`XNYS`, Apache-2.0), installed in a scratch environment for this comparison only.

| Date | Meridian before | LEAN | `exchange_calendars` | Now |
|---|---|---|---|---|
| 2001-09-11 to 09-14, 2004-06-11, 2007-01-02, 2012-10-29, 2012-10-30, 2018-12-05 | Open | Closed | Closed | Closed, with the reason |
| 2002-07-05 (and not 2002-07-03), 2003-12-26 | Wrong day, full day | 13:00 close | 13:00 close | 13:00 close |
| Martin Luther King Jr. Day, every year before 1998 | Closed | Not covered | Open | Open |
| 1985-09-27, 1994-04-27 | Open | Not covered | Closed | Closed |
| 1996-07-05 (and not 1996-07-03), 1997-12-26 | Wrong day, full day | Not covered | 13:00 close | 13:00 close |
| 1999-12-31 | Full day | Full day | 13:00 close | 13:00 close; LEAN is wrong (finding 1) |

After the change Meridian's trading days equal LEAN's for 1998-01-01 to 2028-12-25 and
`exchange_calendars`' for 1981 to 2026 (4,299 sessions through 1997 and 7,294 from 1998). Early closes
before 1993 still follow the modern rules and are known to be approximate.

### What shipped

| Part | What |
|---|---|
| Calendar | `TradingCalendar` lists one-off closures with their reasons, opens on Martin Luther King Jr. Day before 1998, places the pre-2013 early close on July 5 when July 4 is a Thursday, and adds the sessions that began in December 2026. The rules stay Meridian's own. |
| LEAN data reuse | `lean-us-equity-market-hours.json` is LEAN's US equity entry with its calendar and schedule, selected by `tools/interop/extract_lean_market_hours.py` and otherwise unchanged. `LeanUsEquityHours` reads it. The reader is Meridian code: LEAN's own reader is about 1,400 lines over Newtonsoft.Json and NodaTime, for features US equities do not use. |
| Check | `ExchangeHoursCheck` compares trading days, early closes and session hours, including overnight. It reports what the reference does not cover as not checked, and never changes the calendar. |
| Operator workflow | `--calendar-check` on the host CLI; `referenceCheck` on `GET /api/calendar/holidays`; a line under the holiday list on the WPF Trading Hours page. |
| Session identity | Backfill receipts now name `us-equity-sessions-v2`. Receipts written under v1 keep their name and the sessions they were measured against. |

```bash
# The pinned reference
dotnet run --project src/Meridian -- --calendar-check --output artifacts/calendar

# A newer LEAN file, for example after the exchange announces a closure
dotnet run --project src/Meridian -- --calendar-check --lean-market-hours ~/market-hours.json --from 2027-01-01
```

Exit `0` means dates and regular hours agree, `6` means they differ, and `2` means nothing could be
checked: unusable arguments or file, or dates outside the reference. LEAN's older
`market-hours-database.json` is refused by name, because LEAN has deprecated it.

### Observed output (this container)

```text
US equity calendar against QuantConnect LEAN 3b9b8e2c5f1e832f69b6e2c4f804ab95ad291268
  compared 1998-01-01 to 2028-12-25, 7792 trading days; early closes from 1999-01-01
  trading days, early closes and regular hours agree
  ReferenceError 1999-12-31: LEAN lists a full session, but the exchange closed at 13:00 ET (CBOE Regulatory Circular RG99-233, December 21, 1999).
```

### Overnight and early-close late sessions

From 2026-12-07 US exchanges trade overnight, 21:00 to 04:00 Eastern, for the following trading day,
and from 13:00 to 17:00 after an early close. The product owner decided on 2026-12-24 that Meridian
offers both. An operator uses them with the existing extended-hours order intent.

| Area | Behaviour |
|---|---|
| Calendar | `GetStatusAt` reports `Overnight`, and `AfterHours` until 17:00 on an early-close day. There is no overnight session on the evening before a closure; Sunday evening belongs to Monday. |
| Order admission | Extended-hours limit orders, Day or good-til-cancelled, pass in both sessions. Regular-only orders stay blocked. |
| Broker eligibility | `BrokerageCapabilities.SupportsOvernightTrading` is declared separately and checked at preview, admission and dispatch. A broker that does not declare it is refused before anything is sent. `SupportsEarlyCloseLateSession` works the same way for 13:00 to 17:00 on an early-close day. Without it the order is refused with the reason, and the browser order terms and the WPF Trading Hours page show the same declaration. |
| Alpaca | Declared. Alpaca documents that the same `extended_hours` limit order reaches the overnight session. It also restricts some assets (`overnight_tradable`), which Meridian does not check: Alpaca rejects those orders. The early-close late session is **not** declared, by owner decision: Alpaca's calendar API lists a 17:00 session close on those days, but its 24/5 help page says after-hours trading does not run then. It stays blocked until Alpaca confirms it. |
| Interactive Brokers | Not declared. IBKR needs `includeOvernight` or the `OVERNIGHT` exchange, which Meridian does not send. The early-close late session is declared, because `OutsideRth` lets a limit order fill in any session IBKR runs outside regular hours. IBKR's hours for a particular early-close day were not checked with a live order. |
| Maintenance and feed health | Unchanged at night. Overnight is not one of the day sessions that defer maintenance or expect data, because most feeds carry none then. |

This work also found that the Interactive Brokers adapter ignored the extended-hours intent. It set
`OutsideRth` only from order metadata, so an order the operator marked for extended hours waited for
the regular session. The adapter now sets it from the intent, and an amendment keeps the order's choice.

### Findings

1. **LEAN is wrong on 1999-12-31.** It lists a full day. CBOE Regulatory Circular
   [RG99-233](https://res-certification.cboe.com/resources/regulation/circulars/regulatory/RG99-233.pdf)
   has index futures stopping at 12:05 Central, "five minutes after the close of the stock market",
   which is 13:00 Eastern. `exchange_calendars` and the Associated Press market report of 1999-12-30
   agree. The check records it as a known reference error for that date and difference only.
2. **LEAN has gaps too.** It lists no early closes for 1998, a year that had two. The check starts
   comparing early closes in 1999 instead of reporting Meridian's correct dates as errors.
3. **Futures use the equity calendar.** `PaperFuturesSettlementService` settles on US equity trading
   days. LEAN has a NYMEX session on 2025-01-09, when the stock exchange was closed. A paper crude
   position is not settled that day; its variation margin moves to the next settlement (#56).

### Limits of this batch

US equities only; options, futures, FX and crypto calendars are not read. The reader refuses LEAN
features the US equity entry does not use, so a future LEAN format change fails visibly and needs a
reader change. The browser workstation has no trading-calendar screen, so the check appears there only
through the API. The WPF change was compiled on
Linux with Windows targeting but not run: WPF tests need Windows.

## 6. Findings by investigative pass

**A — Direct code reuse.** LEAN's 170+ indicator files (`Indicators/`) depend on `IndicatorBase`,
`IBaseData`, `Symbol` and, through the `QuantConnect.Indicators` package, on `QuantConnect.Common`,
`QuantConnect.pythonnet` 2.0.50, `QLNet`, `Newtonsoft.Json`, `NodaTime`, `protobuf-net`,
`fasterflect` and others, built for net9.0. Referencing the package would pull Python.NET and a
second JSON stack into Meridian's research path; porting indicators one by one duplicates
`Skender.Stock.Indicators`, which Meridian already uses. LEAN's fee models, by contrast, are small,
self-contained rule tables with strong upstream tests — the best reuse-to-risk ratio found, and the
basis of this batch. LEAN's `Common/Orders/Slippage` (`VolumeShareSlippageModel`,
`MarketImpactSlippageModel`) are the next-best port candidates.

**B — Brokerage connectivity.** NautilusTrader ships Interactive Brokers, Binance, Bybit, Coinbase,
Kraken, OKX, Deribit, dYdX and others as Python/Rust adapters (`ADAPTERS.md`); reusing them means
running NautilusTrader's live `TradingNode` out of process. LEAN brokerages are separate repos
coupled to LEAN's `IBrokerage` and algorithm manager (*not inspected at source level*). Neither can
be exposed as an `IBrokerageGateway` without a durable order-identity bridge; live execution through
an external engine is out of scope and must stay behind Meridian's governed execution path.

**C — Market data.** NautilusTrader's Databento and Tardis adapters (data only) are the most
valuable connectivity reuse candidates; their value depends on the operator's own dataset
licences. A worker that writes Databento DBN/L2 data into Meridian's ingestion path (with provider
attribution) is a deferred opportunity.

**D — Indicators and research.** See Pass A. Recommended: an indicator registry over the existing
Skender package with warm-up and output metadata, before adding any second indicator library.

**E — Reality models.** LEAN fee models adopted. LEAN fill models (`EquityFillModel`,
`FutureFillModel`) assume LEAN's `Security` cache and exchange hours; Meridian's own
`BarMidpointFillModel` / `OrderBookFillModel` already cover bar and book fills. NautilusTrader's
`crates/execution/src/models/{fee,fill,latency}.rs` and margin models are reachable through the
worker.

**F — Microstructure and matching.** NautilusTrader's `crates/execution/src/matching_engine`
(price-time priority, `inflight.rs` latency queue, `settlement.rs`, `spread.rs`) and
`crates/model/src/orderbook` (L1/L2/L3 book, `own.rs` own-order tracking) are the strongest
candidate for L2/L3 simulation realism; Meridian's `OrderBookFillModel` uses a queue-ahead
fraction, not queue position. Integration path: extend the worker to book data (deferred, §9).

**G — External backtesting engines.** Feasible through the scenario contract for strategies that
reduce to scheduled or rule-based orders. Non-equivalence is explicit: fill convention, fee
precision, account model and order types are declared assumptions, and unsupported features are
rejected before launch.

**H — Cross-engine reconciliation.** Implemented. Agreement between engines is never treated as
correctness: each engine is checked against `ReferenceScenarioCalculator` for its own convention,
undeclared assumptions are never presumed equal, and cash is compared per currency only.

**I — Strategy compatibility.** Running imported LEAN/NautilusTrader strategies is possible only
as untrusted code in a contained worker. Deferred; needs a strategy manifest, permissions and
resource limits (`ContainedProcessLimits` with hard limits on Windows).

**J — Corporate actions and identity.** LEAN's map/factor files and NautilusTrader's instrument
definitions are reference observations at best; Meridian's Security Master and corporate-action
services stay authoritative. Scenarios send engines the ticker only, never the canonical id.

**K — Calendars and instrument economics.** LEAN `Data/market-hours/market-hours-database.json`
and `Data/symbol-properties/symbol-properties-database.csv` (Apache-2.0) are high-value seed data
for trading sessions, tick sizes, lot sizes and multipliers. Recommended next batch, imported as
attributed, versioned reference observations under Security Master governance. *Batch 7 (§5g):* the
US equity hours now check Meridian's own calendar. LEAN has moved the hours to `market-hours.json`
(format version 2, with dated schedules); other markets and the symbol properties are still open.

**L — Execution recovery.** NautilusTrader's `crates/execution/src/reconciliation`
(`orders.rs`, `positions.rs`, `ids.rs`, with property tests) is a useful reference for
fill/position reconciliation semantics; not copied (LGPL). The worker client already applies the
principles: duplicate fill ids fail closed, unknown fills fail closed, overfills fail closed.

**M — Runtime architecture.** Evaluated: native .NET reference (LEAN packages — rejected, §10),
Rust FFI to NautilusTrader (rejected: LGPL static-link obligations, ABI churn, build toolchain),
gRPC sidecar (rejected for now: lifecycle cost without a long-running need), **one-shot JSON over
stdin/stdout worker (chosen)**: no shared memory, trivial upgrade independence, per-run fault
isolation, ~1–2 s start-up per run. Arrow/Parquet interchange is the upgrade path for large
datasets.

**N — Authority and security.** External results are `external-simulation-observation`s; no
interop type references the ledger, portfolio records or execution gateways. The worker receives
only the scenario document, runs with `PYTHONNOUSERSITE=1` and `-I` isolated mode, has no
credentials passed explicitly, and is terminated on timeout or cancellation.

**O — Licensing.** See §8.

**P — Performance.** No performance claims are made. Measured on this container: a NautilusTrader
worker run of the 4-bar scenario took ≈0.5 s wall time once Python's file cache was warm, and
≈25 s for the first probe-plus-run in a fresh container (cold import of the wheel), dominated by
start-up; the native engine run takes ≈0.1–0.7 s including
temporary JSONL replay. Throughput comparisons need a larger synthetic workload (deferred).

**Q — Discoverability.** CLI verbs list provenance, readiness and schedules. Workstation (browser
and WPF) surfaces are a recommended follow-up over a shared read model (§9).

**R — Unconventional.** Implemented: independent financial-model verification and assumption-drift
detection (the fee-precision finding). Recommended: broker-cost comparison across schedules for a
given trade blotter; strategy portability certification using the scenario contract.

## 7. Prioritized opportunity portfolio

Scores are judgement on the requested weighting (value 20, reuse 20, correctness 15, fit 10,
capability 10, maintainability 10, licensing 5, performance 5, readiness 5), not measurements.
Effort: S < 1 week, M 1–3 weeks, L > 3 weeks. Status: **R** recommended, **D** deferred, **X** rejected,
**✓** implemented in this batch.

| # | Opportunity | Upstream location | Meridian seam | Mechanism | Effort / maintenance | Licensing | Simpler alternative | Score | Status |
|---|---|---|---|---|---|---|---|---:|---|
| 1 | Broker fee schedules (IBKR, Schwab, TradeStation, Tastytrade, Webull, Alpaca) | LEAN `Common/Orders/Fees/*` | `ICommissionModel`, presets | Source port | S / low (rate updates) | Apache-2.0 | Hand-typed rate cards | 84 | ✓ |
| 2 | Cross-engine reconciliation with attribution | Meridian-authored | Backtesting | Native | M / low | MIT | Manual diffing | 82 | ✓ |
| 3 | NautilusTrader isolated backtest worker | `nautilus_trader` 1.231.0 public API | Scenario contract | Isolated process | M / medium (version pins) | LGPL, unmodified | None | 78 | ✓ |
| 4 | Reproducibility manifests for engine runs | Meridian-authored | Research evidence | Native | S / low | MIT | Logs | 76 | ✓ |
| 5 | Exchange hours / holidays reference data | LEAN `Data/market-hours/market-hours.json` | `TradingCalendar`, `ExchangeHoursCheck` | Embedded reference data | M / medium | Apache-2.0 | Manual calendars | 74 | ✓ US equities (batch 7); other markets are #56 |
| 6 | Symbol properties (tick, lot, multiplier) seed data | LEAN `Data/symbol-properties/symbol-properties-database.csv` | Security Master trading parameters | Data import | M / medium | Verify dataset redistribution rights | Provider lookups | 72 | R |
| 7 | Fee schedule selection in backtest presets (`BacktestCommissionKind.BrokerSchedule` + schedule id) | Uses #1 | `CostAndFillSettings`, preset store, UI | Native wiring | M / low | — | CLI only | 71 | ✓ (batch 6; editor picker is #52) |
| 8 | Volume-share and market-impact slippage ports | LEAN `Common/Orders/Slippage/{VolumeShare,MarketImpact}SlippageModel.cs` | `IFillModel` | Source port | S / low | Apache-2.0 | Existing `MarketImpactFillModel` | 63 | R |
| 9 | L2/L3 book simulation via NautilusTrader worker | `crates/execution/src/matching_engine/*`, `crates/model/src/orderbook/*` | `OrderBookFillModel` comparison | Isolated process | L / medium | LGPL | Queue-ahead fraction | 66 | R |
| 10 | Latency model comparison | `crates/execution/src/models/latency.rs` | Execution realism | Worker | M / medium | LGPL | Fixed delay | 52 | D |
| 11 | Fee-precision drift check in CI (engine-assumption ratchet) | Meridian-authored | Test suite | Native | S / low | — | None | 64 | R |
| 12 | Workstation panel for engine readiness and reconciliation | Meridian-authored | `Meridian.Ui.Shared` read model, browser + WPF | Native | M / low | — | CLI | 60 | R |
| 13 | Databento historical/L2 import worker | NautilusTrader Databento adapter | `IHistoricalDataProvider` | Isolated process | L / medium | LGPL + data licence | Direct Databento client | 55 | D |
| 14 | Tardis crypto L2 replay import | NautilusTrader Tardis adapter | Storage import | Isolated process | M / medium | LGPL + data licence | CSV import | 48 | D |
| 15 | NautilusTrader margin models in scenario | `LeveragedMarginModel`, `StandardMarginModel` | Margin realism | Worker | M / medium | LGPL | Meridian financing rules | 50 | D |
| 16 | Multi-currency scenarios with FX conversion | Meridian + NautilusTrader multi-currency accounts | Scenario contract | Worker | M / medium | LGPL | Single-currency only | 54 | D |
| 17 | Limit order scenarios (stop orders remain #37) | Both engines | Scenario contract | Worker + native | M / low | — | Market only | 58 | ✓ (batch 2) |
| 18 | Option pricing parity (LEAN QLNet-based models) | LEAN `Common/Securities/Option/*`, `QLNet` | Instruments | Package | L / high | Apache-2.0 + QLNet BSD | Existing pricing | 40 | X |
| 19 | LEAN indicators via `QuantConnect.Indicators` package | `Indicators/*`, NuGet 2.5.17414 | QuantScript | Package | M / high | Apache-2.0, heavy closure | Skender | 35 | X |
| 20 | Selective port of LEAN indicators missing from Skender (breadth, Mass Index, KST, Rogers–Satchell, IBS, NATR, TSF, TDD) | `Indicators/*.cs` + `Tests/Indicators`, `Tests/TestData` | Indicator registry | Source port | M / medium | Apache-2.0 | Skender only | 57 | ✓ (indicator batch, §5e; `HurstExponent` is already in Skender) |
| 21 | Indicator registry with warm-up/output metadata | Meridian over Skender (+#20) | QuantScript, `/api/quant/indicators` | Native | M / low | — | Ad-hoc calls | 61 | ✓ (indicator batch, §5e; Strategy Designer blocks are #49) |
| 47 | Port `NewHighsNewLows` (difference, ratio, volume ratio) with LEAN's `nhnl_data.csv` | LEAN `Indicators/NewHighsNewLows.cs` | `MarketBreadth` | Source port | S / low | Apache-2.0 | None | 50 | R |
| 48 | Render the indicator catalog in the browser and WPF Quant Lab (picker with warm-up and source) | Meridian | `/api/quant/indicators` | Native | S–M / low | — | Read the endpoint | 52 | R |
| 49 | Strategy Designer indicator blocks driven by the catalog | Meridian | Strategy Designer field catalog | Native | M / medium | — | Scripts only | 50 | R |
| 50 | MathNet-based LEAN ports (`LeastSquaresMovingAverage`, `CrossSectionalInformationCoefficient`, ARIMA) | LEAN `Indicators/*.cs` | QuantScript | Source port | M / medium | Apache-2.0 | Skender `Slope` | 44 | D |
| 22 | Run LEAN algorithms (C#/Python) out of process | LEAN `Launcher`, Docker image | Research | Isolated process/container | L / high | Apache-2.0 | Rewrite strategy | 45 | D |
| 23 | Run NautilusTrader strategies out of process | NautilusTrader `Strategy` | Research | Worker | L / high | LGPL | Rewrite | 44 | D |
| 24 | Live brokerage via NautilusTrader `TradingNode` | NautilusTrader adapters | `IBrokerageGateway` | Isolated process | L / very high | LGPL | Meridian's own adapters | 30 | X (governance) |
| 25 | Live brokerage via LEAN brokerage plugins | `QuantConnect/Lean.Brokerages.*` (not inspected) | `IBrokerageGateway` | Package | L / very high | Varies per plugin | Meridian adapters | 25 | X |
| 26 | Execution reconciliation reference tests | `crates/execution/src/reconciliation/{orders,positions}.rs` | Execution recovery tests | Reference only | M / low | LGPL (no copy) | Own scenarios | 50 | D |
| 27 | Corporate-action factor files as observations | LEAN map/factor files (data repo) | Corporate-action reconciliation | Data import | M / medium | Data licence varies | Provider actions | 46 | D |
| 28 | Futures continuous-contract mapping | LEAN `Common/Securities/Future/*` | Instruments | Source port | M / medium | Apache-2.0 | Provider mapping | 42 | D |
| 29 | IBKR futures fee tables | LEAN `InteractiveBrokersFeeModel.cs` futures branch | #1 | Source port | S / medium (table churn) | Apache-2.0 | Unsupported outcome | 55 | R |
| 30 | Crypto exchange fee schedules (Binance, Bybit, Coinbase, Kraken) | LEAN `Common/Orders/Fees/*FeeModel.cs` | #1 | Source port | S / low | Apache-2.0 | None | 53 | R |
| 31 | Broker-cost comparison for a trade blotter | Meridian over #1 | Reporting / TCA | Native | S / low | — | Spreadsheet | 59 | R |
| 32 | Arrow IPC interchange for large scenarios | `pyarrow` / Apache Arrow | Worker protocol | Library | M / low | Apache-2.0 | JSON | 45 | D |
| 33 | Engine throughput benchmark on synthetic workloads | `benchmarks/` | Performance evidence | Native | S / low | — | None | 47 | R |
| 34 | Rust FFI binding to NautilusTrader core | `crates/*` | Native engine | FFI | L / very high | LGPL static-link concerns | Worker | 20 | X |
| 35 | LEAN equity limit-fill rule as a named reference convention | LEAN `Common/Orders/Fills/EquityFillModel.cs` + `Tests/Common/Orders/Fills/EquityFillModelTests.LimitFill.cs` | `LimitFillConventions`, reference calculator | Source port | S / low | Apache-2.0 | Describe in prose | 66 | ✓ (batch 2) |
| 36 | Limit-convention sensitivity report (model-uncertainty view) | Meridian-authored over #35 | `--cross-engine-check`, evidence JSON | Native | S / low | — | None | 62 | ✓ (batch 2) |
| 37 | Stop-market and stop-limit scenarios; port LEAN `StopMarketFill`/`StopLimitFill` rules with their tests | LEAN `EquityFillModel.cs`, `EquityFillModelTests.Stop*.cs`; NautilusTrader `reject_stop_orders`, trigger types | Scenario contract | Source port + worker | M / low | Apache-2.0 | Limits only | 60 | ✓ (batch 3; NautilusTrader stop-limit refused, see #40) |
| 38 | Participation-limited fills compared across engines | NautilusTrader `compute_bar_quarter_sizes`, L1 exhausted-book branch; Meridian `MaxParticipationRate` | Scenario contract | Worker + native | M / medium | LGPL (unmodified) | No volume limit | 52 | ✓ (batch 4, market orders; see #42–#43) |
| 42 | Characterise NautilusTrader split fills for limit and stop orders above a quarter of bar volume (marketable limits split taker/maker across bars) | NautilusTrader `fill_limit_order`, `liquidity_consumption` | Worker | Probe + worker | M / medium | LGPL (unmodified) | Keep refusing | 46 | R |
| 43 | Aggregate (per-bar, across orders) participation cap in the native engine | Meridian `ParticipationBudget` | `BacktestRequest` | Native | S–M / medium | — | Document per-order behaviour | 44 | ✓ (#4095; reference and batch 4 tests follow it) |
| 40 | Characterise NautilusTrader stop-limit bar fills (path-dependent, observed outside bar range) and either name the rule or report upstream | NautilusTrader `crates/execution/src/matching_engine` trigger handling | Worker | Probe + worker | S–M / low | LGPL (unmodified) | Keep refusing | 50 | R |
| 41 | Day and IOC time in force across engines | Meridian `BarTimeInForce`; NautilusTrader `TimeInForce.DAY/IOC`; LEAN `TimeInForce` | Scenario contract | Worker + native | M / medium | — | GTC only | 48 | ✓ (batch 5; LEAN `DayTimeInForce` ported) |
| 44 | Good-til-date orders across engines (LEAN `GoodTilDateTimeInForce`, NautilusTrader GTD `expire_time`, Meridian has no GTD) | LEAN `Common/Orders/TimeInForces/GoodTilDateTimeInForce.cs`; NautilusTrader `support_gtd_orders` | Scenario contract, `Sdk.TimeInForce` | Source port + worker + native | M / medium | Apache-2.0 | Day only | 45 | R (needs a native GTD time in force first) |
| 45 | "IOC at submission" mode in the native engine, so both IOC readings run on one engine | Meridian `BarTimeInForce` | `FillTiming.SameBarClose` + IOC | Native | S / low | — | Reference-only comparison | 40 | D (behaviour change needs product decision) |
| 46 | Report NautilusTrader DAY non-expiry in bar backtests upstream, with the pinned reproducer | `crates/execution/src/matching_engine` / `backtest/engine.pyx` `iterate` | Upstream issue | — | S / low | — | Adapter workaround | 38 | R (review item) |
| 51 | US-equity per-share and broker schedules (Wolverine, Axos, RBI, TD Ameritrade, Exante US) | LEAN `Common/Orders/Fees/{Wolverine,Axos,RBI,TDAmeritrade,Exante}FeeModel.cs` @ `8d37eb82315f` | `BrokerFeeScheduleCatalog` | Source port | S / low | Apache-2.0 | Per-share rate | 58 | ✓ (batch 6) |
| 52 | Broker-schedule picker in the browser and WPF preset editors, fed by `/api/strategies/broker-fee-schedules` | Meridian-authored | `settings-cost-and-fill-presets`, `CostAndFillPresetsViewModel` | Native | S / low | — | API-created presets | 57 | R |
| 53 | Instrument-class-aware commission seam (options, futures, crypto schedules in native runs) | Uses #1, #29, #30 | `ICommissionModel` (symbol, quantity, price only) | Native | M / medium | — | US equities only | 50 | R |
| 54 | Re-run an earlier result under the current schedule version as a linked new experiment ("re-pin") | Meridian-authored | Run lineage, realism fingerprint | Native | S / low | — | Refusal message only | 44 | D |
| 55 | Overnight (21:00–04:00) and early-close late (13:00–17:00) US equity sessions in the calendar and order session policy | LEAN `market-hours.json` schedule from 2026-12-07 | `TradingCalendar`, `EquityOrderSessionPolicy` | Native | M / medium | — | Keep blocking those hours | 58 | ✓ (batch 7; Interactive Brokers overnight is #59) |
| 59 | Send Interactive Brokers overnight orders (`includeOvernight` or the `OVERNIGHT` exchange) and declare the capability | — | `EnhancedIBConnectionManager`, `IBBrokerageGateway` | Native | S / low | — | Refuse overnight orders on IBKR | 50 | R (needs a TWS API version with the field) |
| 56 | Futures sessions and settlement days for paper futures | LEAN `market-hours.json` `future-*` calendars, date overrides and `bankHolidays` | `IOperationalTradingCalendar` `market` argument, `PaperFuturesSettlementService` | Embedded reference data | M / medium | As #5 | US equity calendar | 60 | R (`bankHolidays` includes days futures do settle, such as Columbus Day, so it is not a settlement calendar) |
| 57 | Compare governed futures multipliers and tick sizes with LEAN's symbol properties | LEAN `Data/symbol-properties/symbol-properties-database.csv` | Security Master, same check pattern as `ExchangeHoursCheck` | Embedded reference data | M / medium | As #5 | Provider lookups | 61 | R (part of #6; LEAN's `price_magnifier` must be applied to cents-quoted grains) |
| 58 | Run `--calendar-check` against LEAN's current file on a schedule | LEAN `market-hours.json` master | CI or operator schedule | Native | S / low | Download only | Run by hand | 48 | R |
| 39 | Native "trade-through gap at open" mode matching LEAN exactly | Uses #35 | `FillConservatism` | Native | S / low | — | Document the one-bar difference | 41 | D (behaviour change needs product decision) |

## 8. Licensing and third-party component inventory

| Component | Version / commit | License | Integration | Shipped by Meridian | Obligations met | Open questions |
|---|---|---|---|---|---|---|
| QuantConnect LEAN fee models (6 files, ported) | `0ab297a8e6fe` | Apache-2.0 | Selective source port, modified | Yes (as modified source) | Upstream copyright and license header retained; prominent modification notice with date in `LeanBrokerFeeSchedules.cs`; this inventory | LEAN has no `NOTICE` file at the inspected commit; confirm none is added before release |
| NautilusTrader | 1.231.0 (PyPI wheel) | LGPL-3.0-or-later | Unmodified library imported by an operator-installed Python process | **No** | Meridian does not redistribute, modify or link NautilusTrader; the worker is a separate program using its public API | If Meridian ever bundles a Python environment containing NautilusTrader, LGPL §4 distribution terms (licence text, source offer, replaceability) apply — **independent review required before any such packaging** |
| NautilusTrader transitive dependencies (numpy, pandas, msgspec, pyarrow, etc.) | Per wheel metadata | Various (mostly BSD/MIT/Apache) | Installed by operator | No | n/a | Review if bundled |
| Exchange/broker rate tables inside LEAN fee models | As of LEAN commit | Facts published by brokers | Data in ported code | Yes | Attribution via provenance | Rates change; schedules are versioned by upstream commit and must not be presented as current broker pricing without verification |
| QuantConnect LEAN equity stop-fill rules (2 methods, ported; batch 3) | `0ab297a8e6fe` | Apache-2.0 | Selective source port, modified | Yes (as modified source) | Upstream header retained with dated modification notice in `LeanEquityStopFillRule.cs`; this inventory | None beyond the fee-model port |
| QuantConnect LEAN equity limit-fill rule (1 method, ported; batch 2) | `0ab297a8e6fe` | Apache-2.0 | Selective source port, modified | Yes (as modified source) | Upstream header retained with dated modification notice in `LeanEquityLimitFillRule.cs`; this inventory | None beyond the fee-model port |
| QuantConnect LEAN day time-in-force expiry (1 method plus the session-search rule, ported; batch 5) | `ae2f7e1d9e38` | Apache-2.0 | Selective source port, modified | Yes (as modified source) | Upstream header retained with dated modification notice in `LeanDayTimeInForceRule.cs`; catalogued as `quantconnect.lean.day-time-in-force`; the existing `THIRD-PARTY-NOTICES.LEAN.txt` covers it | LEAN still has no `NOTICE` file at `ae2f7e1d9e38`; recheck on upgrade |
| QuantConnect LEAN US-equity fee models (5 files, ported; batch 6) | `8d37eb82315f` | Apache-2.0 | Selective source port, modified | Yes (as modified source) | Upstream header retained with dated modification notice in `LeanUsEquityFeeSchedules.cs`; catalogued as `quantconnect.lean.us-equity-fee-models`; the existing `THIRD-PARTY-NOTICES.LEAN.txt` covers it | No `NOTICE` file at `8d37eb82315f`; recheck on upgrade |
| QuantConnect LEAN indicators (14 indicator files plus EMA/SMA/Sum/ROC/TrueRange building blocks, ported; indicator batch) | `8d37eb82315f` | Apache-2.0 | Selective source port, modified | Yes (as modified source in `Meridian.QuantScript`) | Upstream header and dated modification notice in `LeanIndicatorExtensions.cs` and `MarketBreadth.cs`; catalogued as `quantconnect.lean.indicators`; `THIRD-PARTY-NOTICES.LEAN.txt` ships with `Meridian.Backtesting`, which every QuantScript output includes | No `NOTICE` file at `8d37eb82315f` |
| QuantConnect LEAN US equity exchange hours (1 entry, 1 calendar, 1 schedule; batch 7) | `3b9b8e2c5f1e` | Apache-2.0 | Embedded reference data, values unchanged | Yes (`Meridian.Platform`) | Source, commit and file digest in `LeanUsEquityHours`; catalogued as `quantconnect.lean.us-equity-market-hours`; `THIRD-PARTY-NOTICES.LEAN.txt` now ships with `Meridian.Platform` too | None: the product owner accepted on 2026-12-24 that the repository licence covers this data file. No `NOTICE` file at this commit |
| LEAN indicator test vectors (8 `Tests/TestData` files, two truncated) | `8d37eb82315f` | Apache-2.0 (LEAN repository) | Test fixtures only | No (test project only) | README in `LeanVectors/` names commit, license and truncation | They contain historical SPY and large-cap prices as LEAN publishes them; reviewer to confirm test-only use of those price rows is acceptable |

Process separation does not by itself settle LGPL questions; it is chosen here because Meridian
neither ships nor modifies NautilusTrader. No commercial datasets, credentials or restricted
reference data are included; all test and CLI data is synthetic.

### Upgrade procedure

- **LEAN fee schedules:** diff `Common/Orders/Fees` between the pinned commit and the candidate,
  port rule changes, update `LeanFeeProvenance.LeanCommit` and the header commit, re-derive test
  values from the upstream tests, and run `LeanBrokerFeeScheduleTests`. The schedule `Version`
  changes with the commit, so earlier quotes stay distinguishable.
- **LEAN stop rules:** as for the limit rule, against `StopMarketFill`, `StopLimitFill`,
  `EquityFillModelTests.StopMarketFill.cs` and `EquityFillModelTests.StopLimitFill.cs`.
- **NautilusTrader stop behaviour:** on any version change, rerun the stop-market real-engine test
  and `StopLimitObservationTests`; the stop-limit refusal stays until #40 names a rule.
- **LEAN limit rule:** diff `EquityFillModel.LimitFill` and `EquityFillModelTests.LimitFill.cs`
  between commits; port rule changes into `LeanEquityLimitFillRule` and the test cases into
  `LimitFillConventionTests`. A changed rule needs a new convention name, not an edit in place, so
  earlier evidence keeps its meaning.
- **LEAN exchange hours:** run `--calendar-check --lean-market-hours <candidate>` first and settle every
  reported date against the exchange's own notice. Correct `TradingCalendar` where it is wrong; never
  edit the extracted file. Then run `tools/interop/extract_lean_market_hours.py --source <candidate>`,
  update the commit and digest in `LeanUsEquityHours`, and run `ExchangeHoursCheckTests`.
- **NautilusTrader:** install the candidate in a scratch environment, set
  `MERIDIAN_NAUTILUS_PYTHON`, run the `NautilusWorkerIntegrationTests` and `--cross-engine-check`,
  then change `NautilusWorkerOptions.SupportedEngineVersion` and
  `tools/interop/requirements-nautilus.txt` together. Never track `develop`. Until updated, other
  versions are refused unless `--allow-untested-engine-version` is given, and the version always
  appears in the manifest and its reproducibility key.

## 9. Architecture decisions and authority boundaries

- **No new project.** The interop layer lives in `src/Meridian.Backtesting/Interop` and
  `Portfolio/BrokerFees`; the only new dependency is a project reference to
  `Meridian.ProcessIsolation`. No package versions were added.
- **Engine-neutral scenario, not engine adapters to Meridian internals.** Engines exchange a
  scenario and a normalized result; neither engine sees Meridian storage, Security Master ids,
  ledger or credentials.
- **Declared assumptions are part of the result.** `fillConvention`, `feePerUnit` (effective,
  after any engine rounding), `slippageBps`, `accountType`, `currency`. Missing declarations are
  mismatches, so results under different or unknown assumptions never look comparable.
- **Fail closed.** Unsupported instrument kinds, multipliers, order types, fractional quantities,
  short sales, unsupported fee branches and currency mismatches are rejected with reasons; duplicate,
  unmatched or over-filled worker fills make the run `Failed`; a version change between probe and
  run makes it `Failed`.
- **Authority.** Engine outputs are simulation observations. Nothing in the batch posts journals,
  changes positions of record, routes orders or writes to the data root. `NativeScenarioRunner`
  replays from a private temporary root it deletes afterwards.
- **Extending without duplication.** New engines implement a runner that returns `EngineRunResult`
  with canonical assumption keys and register an `ExternalComponentDescriptor`; new fee schedules
  implement `IBrokerFeeSchedule` and join `BrokerFeeScheduleCatalog`. Do not add a parallel
  commission interface, a second reconciliation model, or an execution path that bypasses
  `IExecutionGateway` governance.

## 10. Rejected alternatives

- **`QuantConnect.Indicators` / `QuantConnect.Common` package references** — Python.NET, QLNet,
  Newtonsoft and protobuf-net closure, net9.0 target, and overlap with Skender.
- **Recreating fee rules by hand** — would lose upstream test parity and provenance.
- **NautilusTrader via Rust FFI or in-process Python** — LGPL static-link and ABI concerns, crash
  coupling, and Python runtime in the Meridian process.
- **Long-running gRPC sidecar** — unnecessary for one-shot research runs.
- **Live execution through either engine** — outside this batch's authority; would bypass governed
  execution.

## 11. Regression coverage and validation

Tests live in `tests/Meridian.Backtesting.Tests/Interop/` (73 tests in batch 1, 119 after batch 2)
and `tests/scripts/test_nautilus_worker.py` (5, then 8); batch 3 brings these to 157 and 11, and
batch 4 to 176 and 13 (`BarLiquidityInteropTests` plus one real-engine test). Batch 5 adds
`TimeInForceInteropTests` (34 tests) and one real-engine test, for 297 interop tests on the batch 5
branch (other work had added interop tests since batch 4), and brings the worker tests to 16
(`TimeInForceObservationTests` pins the venue behaviour):

| Scenario from the brief | Coverage |
|---|---|
| 1 Indicator equivalence | Indicator batch: `LeanIndicatorParityTests` replays eight LEAN vectors (warm-up, values, ordering by date, tolerance 1e-3 or LEAN's 1e-6) and LEAN's Tulip TSF case; `IndicatorCatalogAndIntegrityTests` checks declared versus measured warm-up for all 29 indicators, no look-ahead (truncation), out-of-order and duplicate refusal, undefined-value propagation, breadth membership and missing constituents, and McClellan against an independent EMA. Earlier batches: fee-model parity with LEAN's upstream test values (`LeanBrokerFeeScheduleTests`) |
| 2 Deterministic external simulation | `NautilusWorkerIntegrationTests` (real engine): fill timing, quantities, prices, fees, ending cash, empty positions, byte-identical reproduction; batch 2 adds the limit ladder on the real engine (exact agreement with the reference for the observed convention, 70,163 USD, position 300, reproducible) |
| 3 Cross-engine comparison | Native vs reference (exact), native vs submission-close (all attributed), deliberate fee change identified and attributed, same-assumption drift flagged unexplained, tolerance handling; batch 2: native limit ladder vs reference under both conservatism modes (exact), native vs LEAN rule (one order differs, attributed to `limitFillConvention`, cash Δ 100), same-convention limit price drift flagged unexplained, undeclared limit convention never presumed equal |
| 4 Provider data identity | Scenario validation rejects malformed bars/short sales; fee schedules refuse currency mismatches; request carries no canonical id. Provider-observation quarantine itself is out of scope for this batch |
| 5 Unavailability | Missing Python, missing package, unvalidated version, crash, timeout, cancellation |
| 6 Idempotency | Duplicate fill ids fail closed; out-of-order fills matched correctly; unmatched and over-fills fail closed; batch 5: a fill for a day order stamped after its session ended, or a fill whose time in force matches no scheduled order, fails the run |
| 7 Authority | Results typed as observations; no interop type references ledger/execution (design-level, see §9) |
| 8 Capability mismatch | Batch 5: day/IOC market orders, IOC stops, day stop-limits, undefined time-in-force values and orders that differ only in time in force are refused by validation; day orders on intraday bars are refused by the client and the worker; a day/IOC scenario without named conventions is refused by the reference. Batch 3: NautilusTrader stop-limit refused before launch with the observed reason; stops already through the market, missing/off-grid stops and mismatched price fields refused by validation. Earlier: futures, multipliers, off-grid limit prices, fractional quantity rejected before any process starts; unported fee branches unsupported; worker refuses non-GTC limits, unknown order types and market orders carrying a limit; a limit scenario without a named convention is refused by the reference |
| 9 Version drift | Batch 5: good-til-cancelled scenarios are pinned to their baseline hashes; a day or IOC order changes the scenario hash; an unrecognised `dayExpiryModel` or `iocModel` maps to `unknown` and is never comparable; the NautilusTrader DAY/IOC observation is pinned in Python. Engine version, dataset and assumption changes each change the experiment key; formatting-only changes do not; batch 2: conservative vs optimistic native runs are different experiments; result hashes distinguish which limit order filled |
| 10 Numerical integrity | Batch 4: NautilusTrader print sizes match `compute_bar_quarter_sizes` for divisible, odd, tiny and zero volumes, and the last-print replay matches observed close-at-low and flat-bar cases; the thin-liquidity split (503 + 297, 450 + 150, one tick through) matches the real engine exactly and reproduces byte for byte; the native 10% cap matches the reference exactly; capped-versus-uncapped differences are all attributed to `barLiquidityConvention`; a split that no declared assumption explains is shown to be unexplained; schedules that a cap would turn into short sales are refused before any engine runs. Batch 3: touch-at-stop never fills better than the stop and always inside the bar (swept); no stop-limit convention fills worse than its limit, and only the optimistic one can fill outside the bar (swept); LEAN stop parity cases; the NautilusTrader stop-limit range violation is pinned in Python. Earlier: 1%-of-trade-value cap below minimum, INR vs USD, maker/taker and base/quote currency fees, per-currency cash comparison; batch 2: limit price protection swept over 8,721 bar shapes, touch-convention gap fills pinned, price-grid validation, limit fills worse than their limit fail the NautilusTrader run, a limit fill matching no scheduled limit fails it |

Validation commands run for this batch are listed in the pull request under "Checks actually run".
The six real-engine tests (three for batches 1–2, one stop-market ladder for batch 3, one thin-liquidity scenario for batch 4, one time-in-force ladder for batch 5) run against NautilusTrader only when `MERIDIAN_NAUTILUS_PYTHON` is set;
otherwise they log that the real-engine path was **not** exercised. Standard CI does not install
NautilusTrader, so CI covers the unavailable path and all fake-runner tests only.

## 12. Known limitations

- Scenarios are single-instrument, single-currency, cash-account, daily or minute bars, market and
  good-til-cancelled limit, stop-market and stop-limit orders, flat per-unit commission. Day limit
  and stop-market orders and IOC limit orders since batch 5 (§5d), day orders on one-bar-per-session
  scenarios only; no good-til-date (#44), fill-or-kill or auction time in force; no stops already
  through the market at submission. NautilusTrader runs
  no stop-limit orders (#40). The native adapter supports USD only (legacy single account).
- Batch 4: liquidity conventions cover market orders. A native participation cap is refused with
  limit or stop orders. NautilusTrader limit and stop orders larger than a quarter of a bar's volume
  are refused (#42). The native cap is one budget per bar and symbol across orders (#43).
- Same-bar fills: without a cap the native engine processes pending orders newest first, so a
  sell listed after a buy on one bar is tried first. With a cap it visits them in the shared
  budget's priority, buys before sells, as the reference does. The reference applies buys before
  sells. A schedule that sells on the same bar it first buys can
  therefore differ; the built-in scenarios avoid it.
- The NautilusTrader limit convention was observed on 1.231.0 with L1 bars; another version or
  setting maps to `unknown` until it is observed and named.
- Since batch 6 fee schedules are selectable in native backtests and presets for US cash equities
  in USD (§5f); other instrument classes need an instrument-aware commission seam (#53), and the
  preset editors have no schedule picker yet (#52).
- Rates are LEAN's model of broker pricing at the pinned commit, not verified current broker pricing.
- Indicator batch: indicators are daily-only (QuantScript series are daily); the catalog is not yet
  rendered by either workstation or used by the Strategy Designer; LEAN's McClellan vector is not
  replayed (§5e finding 3); breadth does not adjust prices, so a universe needs one price basis.
- Linux and macOS containment of the worker is lifecycle containment, not a security sandbox
  (see `ContainedProcess` remarks); Windows adds Job Object containment.
- Python start-up dominates worker run time; no throughput benchmark was performed.

## 13. Independent review requirements

- Batch 7: review the corrected closures and early closes in §5g, and the overnight order path before live
  use. Settled by the product owner on 2026-12-24: LEAN's Apache-2.0 licence is accepted as covering its
  exchange-hours data, and Meridian offers the overnight and early-close late sessions.
- Licensing review of the Apache-2.0 port notice and of any future packaging that would include
  NautilusTrader (LGPL).
- Indicator batch: confirm the LEAN test vectors (historical SPY and large-cap prices) may be kept
  as test fixtures, and review the deliberate differences from LEAN in §5e (nulls instead of
  sentinels and substituted ratios) as the research behaviour Meridian wants.
- Financial review that LEAN's fee models are acceptable as *modelled* broker costs and that the
  unsupported branches are the right refusals.
- Operator acceptance of the CLI workflow and exit-code semantics.
- Batch 6: financial review that the five newly ported LEAN rates are acceptable as modelled costs
  (they are LEAN defaults, not verified current broker pricing; TD Ameritrade is a legacy schedule),
  that US-equity-only application and the refusals in §5f are right, and product review of creating
  broker-schedule presets through the API until #52 lands.
- Batch 5: financial review of the day and IOC conventions in §5d, of the adapter cancelling
  NautilusTrader DAY orders itself rather than leaving them to the venue, and a decision on reporting
  the venue behaviour upstream (#46).
- Batch 4: financial review of the liquidity conventions in §5c, including the shared per-bar
  participation budget the reference now mirrors (finding 3, #43).
- Batch 3: financial review of the stop conventions in §5b, and whether the NautilusTrader stop-limit
  observation should be reported upstream.
- Batch 2: financial review of the four limit conventions as stated in §5a, and a product decision
  on whether Meridian's optimistic mode should keep filling gapped bars at the limit (finding 2).

## 14. Recommended next batches

1. Schedule picker in both preset editors (#52), then broker-cost comparison for a run's fills
   across every backtest-ready schedule (#31), the workstation readiness panel (#12), and an
   instrument-aware commission seam (#53) before IBKR futures and crypto exchange schedules (#29, #30).
   Fee schedules in native backtests and presets (#7) shipped in batch 6.
2. Futures sessions and settlement days (#56), then the symbol-properties comparison (#57, #6). US
   equity hours (#5) shipped in batch 7.
3. Characterise NautilusTrader stop-limit (#40) and oversized limit and stop fills (#42), then L2
   book scenarios through the worker for matching-engine comparison (#9). Participation-limited
   market fills (#38) shipped in batch 4; day and IOC time in force (#41) shipped in batch 5, with
   good-til-date (#44) the natural follow-on once the native engine has a GTD time in force.
4. ~~Indicator registry over Skender, then selective LEAN indicator ports with upstream tests (#21, #20).~~
   Shipped in the indicator batch (§5e). Follow-ons: `NewHighsNewLows` (#47), catalog rendering in
   the browser and WPF Quant Lab (#48), Strategy Designer blocks (#49).
## December 11 assessment and implementation

The available checkout was on `work` at `86a1689f20a6590c1e7f8310d742fd2bc1dd72ed`. The implementation branch starts from a fresh checkout of `origin/main` at `e6a5f794be583abea1ecffafd88c94f31b9f84e2`. PRs #4062 and #4075 delivered the engine bridge and order scenarios. Open #4094 covers volume-limited fills and #4110 shares backtest engine construction. The change here advances portfolio items 30 and 33 without modifying either workstream. Sections 2–14 above retain the earlier investigation and validation in their original time context.

### Research workflow and financial interpretation

Use the fee quote before choosing trading-cost assumptions. Supply invariant decimal numbers with a period and no thousands separators. The price is a research input. For the Public.com schedule supply the security price when the order is priced. For a Binance market sell supply the bid, and for a limit sell supply the order's limit price.

```bash
dotnet run --project src/Meridian -- --fee-quote --schedule lean.public.crypto --instrument Crypto --quantity 0.25 --price 2000.04 --currency USD
dotnet run --project src/Meridian -- --fee-quote --schedule lean.binance.spot-tier1 --instrument Crypto --quantity 0.125 --price 51200 --side buy --base-currency BTC --currency USDT
```

The first quote prices $500.01 at **$6.250125**. Exactly $500 costs **$6.29**. LEAN's percentage branch produces this discontinuity. Meridian preserves precision for subsequent analysis. The second quote charges **0.000125 BTC**. Changing the side to sell charges **6.4 USDT**. Comparing those amounts requires an attributed exchange rate and common valuation time. These models represent whole orders. Applying the flat fee separately to each partial fill changes the economics.

Both implementations reuse the existing `IBrokerFeeSchedule`, component catalog and CLI. The request contains hypothetical economics and has no account, settlement, booking or dispatch capability. A user chooses the schedule explicitly. No model selects a Security Master record or claims an observed market price. Account discounts, venue eligibility, live terms, taxes and rebates require separate evidence. Public.com equity needs a validated calendar and order time. Binance derivatives need different settlement semantics. Requests for those classes receive unsupported outcomes.

### Source review and upgrade constraints

| Candidate and mechanisms considered | Finding and decision |
|---|---|
| LEAN crypto fees, commit `58c3d0e53eae4e39b51afab36c58bba6a5fdd680` | `Common/Orders/Fees/PublicFeeModel.cs::GetCryptoFee` and `BinanceFeeModel.cs::GetOrderFee/GetFee` have upstream fixtures in `Tests/Common/Orders/Fees/{Public,Binance}FeeModelTests.cs`. Copy the Public tier branches and adapt Binance's received-asset branches. The default maker and taker rates coincide. A fee-only package would bring LEAN Security, Order and currency models into a pure decimal quote. The adaptation adds no runtime package. |
| LEAN indicator vs Nautilus indicator | LEAN `Indicators/KaufmanEfficiencyRatio.cs` returns one on a flat ready window and requires period+1 inputs. Nautilus `crates/indicators/src/ratio/efficiency_ratio.rs::update_raw` returns zero when total movement is zero, uses f64, and can mark initialized after period inputs. LEAN tests use a golden series and Nautilus tests include reset and window properties. Defer shared Strategy Designer metadata until it can express these differences. LEAN's indicator project itself references Python.NET, MathNet, Common and Logging. |
| Nautilus microstructure and data, inspected `5fee30b05c2407882806470aa00aed9617c5caab` | `crates/backtest/src/exchange.rs` maintains separate latency, fill and liquidity-consumption settings. A bar cannot establish resting queue rank. `crates/adapters/databento/src/decode/market_data.rs` assigns `ts_recv` to `ts_event` in several paths. An ingestion pilot must preserve raw exchange and receipt times before converting to canonical events. Use the existing provider SDK for observation admission. Gate on synthetic gap, symbol mismatch and timestamp-order tests. |
| LEAN brokerage plugins | Alpaca `f399fee68f35e3fc14a15f349210b83335e3b46d` and InteractiveBrokers `d93840df96a18d63b706c3d9d0582c7363369694` implement `GetOpenOrders`, `GetAccountHoldings` and `PlaceOrder` in their brokerage class. Both project files reference floating LEAN engine/brokerage packages. IB adds IBAutomater. Alpaca adds Polly and MessagePack. Both have brokerage test projects. IB includes a root Apache license. Alpaca's class carries an Apache header but the inspected checkout lacks a root LICENSE. Before distribution review individual SDKs and bundled assets. Prefer Meridian's existing gateway for these venues. |
| Other brokerage candidates | QuantConnect organization inventory includes Kraken, Binance, Coinbase, Tradier, OANDA, ByBit, TradeStation and Tastytrade. Nautilus has Rust adapter directories for Bybit, Deribit, OKX, IB, Kraken and Coinbase. Directory presence establishes a candidate only. Require supported order and recovery semantics, pinned dependency closure, upstream tests and venue terms before recommending any for execution. |
| Optional runtime and licensing | Installed wheel 1.231.0 declares LGPL-3.0-or-later. Its upstream release tag resolves to `27a8e54e7ac3c57d6cbf8891f0283dfbaee97317`. The newer inspected Rust workspace declares LGPL-3.0-only. Audit each artifact on upgrade. The operator-installed worker boundary contains dependency failures. Running arbitrary user strategies would additionally require credential-free sandboxing, filesystem and network permissions, cancellation and resource limits. |

For further work, prioritize an observation-only Databento mapping fixture and then a per-indicator conformance fixture. Both should use existing admission and research interfaces. Hold live brokerage reuse until an ambiguous submission, reconnect or unknown external ID provably leaves durable dispatch evidence and requires explicit recovery authority.

### Assessment gates for the 41 opportunities in §7

Use each row with the same numbered candidate's source, simpler alternative, engineering estimate and weighted judgment. The last column defines a proposed test for reconsideration or acceptance.

| Item | Operational benefit and financial risk | Prerequisite and acceptance test |
|---|---|---|
| 1 | Study turnover costs, subject to rate drift | Pin tier and test minimum, cap and unsupported branch. |
| 2 | Explain return differences obscured by aggregate P&L | Retain order identity. Perturb one assumption and attribute the delta. |
| 3 | Repeat a simulation independently of the host runtime | Pin worker. Exercise missing interpreter, timeout and deterministic repeat. |
| 4 | Recover a study after a software upgrade | Hash contents. Modify one bar and require a new fingerprint. |
| 5 | Price session-sensitive orders across DST | Validate data rights and dates. Verify special sessions against independent observations. |
| 6 | Prevent historical multiplier or tick errors | Stage dated property changes. Require governed admission to Security Master. |
| 7 | Reproduce GUI-selected costs | Round-trip old presets and an explicit versioned schedule. |
| 8 | Quantify volume sensitivity without inventing liquidity | Specify volume units. Test missing and zero volume separately. |
| 9 | Study matching sensitivity with incomplete queue information | Synthetic sequenced book with cancellations. Verify volume conservation and limit protection. |
| 10 | Distinguish order latency from decision time | Seed clock and delay model. A late cancellation must leave an earlier fill intact. |
| 11 | Detect currency-scale assumption drift | Retain effective fees. Change one rounding rule and identify affected fills. |
| 12 | Diagnose readiness before launch | Render missing, incompatible, failed and ready states from the actual worker probe. |
| 13 | Acquire attributed depth and definitions | Entitlement and mapping fixtures. Reject wrong currency or security and preserve both clocks. |
| 14 | Investigate crypto book gaps | Validate sequence on licensed or synthetic events. Invalidate book until snapshot. |
| 15 | Stress collateral requirements | Declare account, venue and margin policy. Hand-check a margin boundary. |
| 16 | Compare wealth across currencies | Dated directed FX rates. Reject a missing rate and reconcile cash by currency first. |
| 17 | Distinguish touch from crossing | Select named bar convention. Verify touch/gap cases and the limit bound. |
| 18 | Independently verify option valuation | Compare expiry payoffs and limiting cases with independent calculations before adding a wrapper. |
| 19 | Discover additional research indicators | Identify a gap after checking Skender and measure deployment dependency closure. |
| 20 | Add a missing statistic with explicit semantics | Check reset, missing observations, plateau and readiness against version-specific expectations. |
| 21 | Select indicators without guessing valid inputs | Persist required input type, period definition and readiness policy in a saved strategy. |
| 22 | Reuse LEAN algorithms without trusting arbitrary imports | Isolated runtime, stripped credentials and bounded resources. Test kill and deny network access. |
| 23 | Reuse Python strategies without exposing host resources | Validate manifest and dataset permissions. Exercise timeout and read-only result admission. |
| 24 | Increase venue coverage while retaining dispatch control | Durable identity. Replay duplicate acknowledgements and ambiguous submissions. |
| 25 | Accelerate brokerage onboarding | Pin the plugin closure and review SDK terms. Demonstrate read-only account and order snapshots first. |
| 26 | Improve recovery casework despite incomplete open-order snapshots | Test late fills, missing broker ID and duplicate reports through Meridian's recovery gateway. |
| 27 | Detect missing price adjustments | Carry source, basis and effective date. Verify importing a factor creates no accounting posting. |
| 28 | Compare historical continuous futures series | Preserve raw instrument IDs. Reproduce a roll using information available at decision time. |
| 29 | Price futures fees by venue | Verify dated product mapping and settlement currency. Reject unmapped roots. |
| 30 | Price fractional crypto trades without mixing currencies | Assert tier boundaries, fee denomination and unsupported derivative outcomes. |
| 31 | Attribute trading costs by broker | Blotter with per-row fee currencies. Require an FX observation before conversion. |
| 32 | Reduce large replay transport cost | Round-trip decimal scale, timestamps and nulls. Compare full transport cost with JSON. |
| 33 | Identify simulation integration overhead | Exercise normal entry points and verify fills before timing. Repeat on large books before throughput decisions. |
| 34 | Reduce serialization at the cost of native fault exposure | Demonstrate an end-to-end bottleneck and review linkage obligations before a native build. |
| 35 | Explain differences in limit execution | Verify a trade-through and a gap against hand-calculated fills. |
| 36 | Quantify convention sensitivity | Bind each outcome to its convention and compare against a common reference. |
| 37 | Price conditional execution | Verify trigger timing, gap activation and stop-limit protection independently. |
| 38 | Prevent overfills across competing orders | Coordinate with #4094 and enforce a shared volume cap across fills. |
| 39 | Offer explicit LEAN parity without changing old studies | Add a versioned choice and replay legacy presets. |
| 40 | Identify stop-limit prices inconsistent with observed bars | Retain a pinned reproducer. Continue explicit rejection until the behavior is understood. |
| 41 | Account for expiry and unfilled IOC remainder | Dated calendar. Test remainder cancellation and DAY expiry on early closes. |

### Authority, comparison and performance evidence

ADR-023 describes host-wide provider credentials and the existing capability catalog. A read-only external observation belongs on the provider seam. Meridian's current position lookup is `IBrokerageGateway.GetPositionsAsync`. A null `IBrokerageOrderRecoveryGateway.GetOrderForRecoveryAsync` leaves recovery unresolved. Nautilus `crates/execution/src/reconciliation/orders.rs::generate_reconciliation_order_snapshot_events` can derive state transitions from an external snapshot. Feeding those directly into the ledger or treating them as dispatch authority would bypass Meridian's evidence requirements. LEAN's `CorporateFactorProvider.GetSplitsAndDividends` derives corporate events from factor rows and exchange hours. `MapFile.GetMappedSymbol` resolves historical names by date. Both supply research or reconciliation evidence subject to data rights.

On the existing four-bar synthetic round trip, native ending USD cash was 100051.50 and NautilusTrader ending cash was 100188.00. Next-bar midpoint versus submission-close prices explain $137.50 of gross difference. The external engine applied one cent per share instead of half a cent, reducing the difference by $1.00 across 200 shares. No crypto schedule was applied to the equity run. The CLI retained the two manifests and the attributed discrepancy report with scenario hash `7ce6f8bc4ad5b6bd9b15cd56ac13556c14cabc7d02f275498165ad4feda934eb`.

From the repository root, set `MERIDIAN_NAUTILUS_PYTHON` to the pinned interpreter and run `dotnet run --file tools/interop/benchmark-engines.cs`. The benchmark warms each runner once and records five four-bar, two-fill wall-clock samples. Native median **8.655 ms** (3.766–15.183). NautilusTrader median **2585.879 ms** (1363.760–2797.905). The external measurement includes JSON and process startup on every measured run. The shared Linux environment had concurrent build activity. These samples characterize small-job overhead only. L2 replay throughput, memory and scaling remain unmeasured.

### Brokerage source inventory

Each link pins the inspected plugin class. The checkouts contain venue-specific test projects and public methods for order snapshots, holdings, cash, submission, update, cancellation, history and subscriptions. Method presence alone is insufficient for capability discovery. In Kraken, UpdateOrder throws NotSupportedException. Coinbase restricts edits to limit orders. Meridian must never implement an unsupported edit by silently cancelling and resubmitting. No venue tests requiring accounts were run.

| Repository under QuantConnect | Root license observation | Source |
|---|---|---|
| Lean.Brokerages.Tradier | Apache License | [QuantConnect.TradierBrokerage/TradierBrokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.Tradier/blob/8c07543cb79dd96842f242237c0f30337d403b83/QuantConnect.TradierBrokerage/TradierBrokerage.cs) |
| Lean.Brokerages.TradeStation | No root LICENSE found | [QuantConnect.TradeStationBrokerage/TradeStationBrokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.TradeStation/blob/b53faf9bc31917494de7a5c192c1ad74f6767a8a/QuantConnect.TradeStationBrokerage/TradeStationBrokerage.cs) |
| Lean.Brokerages.Tastytrade | No root LICENSE found | [QuantConnect.TastytradeBrokerage/TastytradeBrokerage.Brokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.Tastytrade/blob/0f36ccc1e844bd95667c2912b4deaa58042ac577/QuantConnect.TastytradeBrokerage/TastytradeBrokerage.Brokerage.cs) |
| Lean.Brokerages.OANDA | Apache License | [QuantConnect.OandaBrokerage/OandaRestApiV20.cs](https://github.com/QuantConnect/Lean.Brokerages.OANDA/blob/87c6e6e2891faecd455dce07158499a47db1bc76/QuantConnect.OandaBrokerage/OandaRestApiV20.cs) |
| Lean.Brokerages.Kraken | Apache License | [QuantConnect.KrakenBrokerage/KrakenBrokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.Kraken/blob/6ef2f791a455eecaae46869e31b9fcbb2ded238a/QuantConnect.KrakenBrokerage/KrakenBrokerage.cs) |
| Lean.Brokerages.Coinbase | Apache License | [QuantConnect.CoinbaseBrokerage/CoinbaseBrokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.Coinbase/blob/3b3ffb38f49fa91ad7331ff139d038719e1027d4/QuantConnect.CoinbaseBrokerage/CoinbaseBrokerage.cs) |
| Lean.Brokerages.Binance | Apache License | [QuantConnect.BinanceBrokerage/BinanceBrokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.Binance/blob/822022e527af1e100e6b5dc236668531f367887d/QuantConnect.BinanceBrokerage/BinanceBrokerage.cs) |
| Lean.Brokerages.ByBit | No root LICENSE found | [QuantConnect.BybitBrokerage/BybitBrokerage.Brokerage.cs](https://github.com/QuantConnect/Lean.Brokerages.ByBit/blob/5e053287b71e014d59f818b81f06059412105272/QuantConnect.BybitBrokerage/BybitBrokerage.Brokerage.cs) |

The similarly named Schwab and Webull plugin checkouts could not be obtained. Their LEAN fee models do not establish plugin availability. Nautilus Deribit and OKX each separate data.rs, execution.rs, HTTP and WebSocket transport under crates/adapters. Account access, venue terms, SDK licenses and recovery behavior remain venue-specific prerequisites.

### Integration mechanism selection

| Mechanism | Deployment, failure and maintenance implications |
|---|---|
| NuGet, selective source or plugin assembly | Lowest startup and serialization costs. NuGet imports its closure into the host. Selective source needs targeted upstream diff review. Plugins can be installed separately but execute with host authority. Use pure calculations with auditable inputs. |
| External executable or Python worker over stdio | Independent upgrades and process cleanup on Linux and Windows. Requires a compatible runtime and wheel and adds process and copy cost. Keep the small versioned request protocol and reject unsupported features before the run. |
| Long-lived typed RPC | May amortize cold start but introduces restart, cancellation, stale state, transport permissions and protocol compatibility work. First demonstrate this dominates a representative multi-run workload. |
| Rust native library | Avoids IPC copies but adds ABI, architecture, native memory, packaging and LGPL review obligations. A native crash can end the host process. Defer pending a measured bottleneck. |
| Arrow IPC or Parquet files | Preserve typed columns and amortize conversion at volume. Check timestamp units, decimal scale, nullability and artifact hashes. Files add disk and cleanup costs. Benchmark on realistic depth before replacing small JSON requests. |
| Containerized strategy runtime | Useful for untrusted code where platform isolation, denied credentials, bounded resources and network restrictions can be enforced. Image distribution increases startup, storage, dependency auditing and LGPL obligations. A local child process by itself cannot enforce the same policy. |

### Verification on the December 11 branch

- The Linux .NET 10 application host compiled. The complete Backtesting.Tests project passed 1,397 tests. Its 240 interop tests also ran as a focused suite with the pinned optional Python interpreter. The worker's 11 Python tests passed with the package installed.
- Application CLI smoke checks verified both denominations, the Public.com tier cliff, invalid multiplier, malformed number, missing currency and unknown side. With the Python interpreter deliberately absent, discovery still listed the schedules and reported an actionable worker error.
- Two executions of the round trip produced identical assumption hashes, reproducibility keys and financial result hashes for each engine. [Retained synthetic manifests and comparison](../testing/evidence/external-engine-interop-2026-12-11/)
- The NuGet vulnerability query for Meridian.Backtesting including transitive packages reported no vulnerable packages against the configured feed. A debug NuGet package and the host output included the notice, and the license body compared byte-for-byte with pinned LEAN. Eleven Golden Path workflow validation tests passed. These checks do not exercise live services, PostgreSQL migrations or Windows desktop rendering.
