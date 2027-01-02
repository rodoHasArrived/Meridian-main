---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-BACKTESTING-SDK
path: src/Meridian.Backtesting.Sdk
status: active
owner_lane: Strategy Analytics
last_reviewed: 2026-12-21
---

# src/Meridian.Backtesting.Sdk

`BacktestEngineMetadata.ImportedMetrics` records which Lean starting capital, total
return and Sharpe inputs were read successfully. Legacy imports have no coverage object.
The workstation uses this distinction to preserve explicit zeros and to withhold amounts
when initial capital came from normalization defaults.

The composed strategy records when an expression evaluates a reference-data constant.
Instrument-level overrides take precedence. Strategy Builder uses this distinction to
retain which versioned preferred or convertible terms the engine evaluated.

`PortfolioSnapshot.AccountingPositions` optionally retains one atomic native paper accounting
receipt. It carries exact signed quantities and monetary basis with their account, security,
unit, multiplier, currency and retained run attribution; it never manufactures simulation lots
from quoted average prices. The snapshot timestamp is the captured economic population cut.
Null means unavailable or legacy coverage, while an authorized captured empty partition is an
empty list. Existing backtest open-lot receipts continue through their original path.

`BacktestEngineMetadata` carries optional `FinancingCoverageStatus` and nullable
`RunAttributedMarginInterest` as init properties, preserving its existing constructor. An explicit
`Unavailable` status means the decimal metric is a compatibility placeholder and financing/gross
P&L comparisons require review; `Available` with actual `0` represents a measured zero. The nullable
actual is serialized even under null-omission settings. Legacy declarations remain unassessed,
and native normalization preserves declared financing coverage instead of inventing it.

Options-overwrite candidates preserve delta, open-interest and volume availability separately from numeric values. Required missing measurements and nonfinite delta are refused by preview filters; an absent provider delta cannot become an eligible zero-delta contract. Spread and contract-multiplier facts remain inspectable.

`CanonicalOpenLotAdapter` now compares explicit simulation and retained canonical direction.
Matching positive-quantity short lots may bind after the same identity/date/basis checks;
opposite directions cannot net. Existing governed successor-component checks remain mandatory.
Binding does not grant posting authority or infer short-sale tax character.


## Execution research

Both entry points are opt-in simulations in the SDK. Neither submits orders, reserves
liquidity, writes execution reports nor posts accounting entries.

### EX-MATH-01

Call `PassiveQueueReplay.Compare` with a `BacktestRequest` carrying an explicit
`OrderBookReplayPolicy`, a submission time, absolute child sizes in placement order,
one classified event tape and the policies to compare. Each run represents a single
cohort at one price, side, instrument and venue. Partition and validate event data
before replay. Supply initial depth as adds strictly before eligibility. Events at
eligibility follow the cohort. Model choices apply only to this experiment. Ordinary
snapshot sweeps keep their existing behavior.

Only a confirmed contra trade can fill. The per-trade participation budget is shared
across children. Unknown reductions are counted and ignored. Use unique monotone
sequence numbers and nondecreasing exchange times. Snapshot age limits do not
apply to a classified tape. FIFO requires a complete stream of identified adds and
cancels. Named trades match the head, aggregate trades walk displayed orders.
The historical book consumes the full print even when a hypothetical child fills.

Touch assumes zero ahead. Fixed reserves the ceiling of displayed quantity times
`OrderBookQueueAheadFraction` at entry. Conservative assumes all initial depth ahead
and cancels behind first. Probabilistic starts there and draws once per cancellation
block with probability `1 / (1 + (behind / ahead)^exponent)`, bounded by depth.
Keep the returned realism descriptor, fills and ignored-event count with the tape
identity and child inputs for paired comparisons. Level 2 cannot establish true FIFO.

### EX-MATH-02

Pass a signed Advanced Carry TWAP, VWAP or POV plan to `ExecutionOptimizer.Replan`.
Supply the first unconsumed interval, cumulative confirmed absolute fills, a fresh
observation and one forecast per remaining slice. Forecasts use executable side prices,
nonnegative spread/fee costs per unit and impact per unit squared. Available quantity
must already reflect other orders' consumption of shared liquidity. The planner also
caps each interval at forecast market volume times participation and the child limit.

The solver minimizes the sum of linear costs, quadratic impact, squared remaining
inventory and squared deviation from original post-slice inventory. It transfers whole
lots between intervals, preserves completion and respects the original limit and
display ceiling. A solver limit permits fallback only to an explicitly approved,
unchanged feasible reference suffix. A missing next slice means wait or hold.
Only `Next` may be proposed to existing risk and OMS checks. Reconcile pending,
rejected and cancelled orders there before advancing the interval. Never submit
projected future quantities. The caller owns idempotency and parent identity.

Run focused tests and synthetic benchmarks from the repository root.

```sh
dotnet test tests/Meridian.Backtesting.Tests -c Release --filter 'FullyQualifiedName~PassiveQueueReplayTests|FullyQualifiedName~ExecutionOptimizerTests|FullyQualifiedName~AdvancedCarryDecisionEngineTests'
dotnet run -c Release --project benchmarks/Meridian.Benchmarks -- --filter '*PassiveQueueBenchmarks*' '*ExecutionOptimizerBenchmarks*'
```

The optimizer benchmark measures one or eight independent parents at 10, 50 and
100 intervals. It assumes no cross-impact. Synthetic times do not set live budgets.

## Frozen conformal intervals (EX-MATH-07)

[ConformalCalibration](ConformalCalibration.cs) evaluates offline point forecasts in any consistent
unit. Train the named model outside the library. Record the last training label in `TrainingThrough`.
Supply strictly chronological forecasts from that frozen model, each available after training and
before its own outcome. Every calibration outcome must be known strictly before `TestFrom`.
Choose the sample minimum, target marginal coverage, freshness and width thresholds before testing.

```csharp
var split = new ConformalSplit("return-10m/1", trainingThrough, testFrom, 0.90m, 100);
var fit = ConformalCalibration.Fit(split, calibrationRows);
var gate = fit.Evaluate(pointForecast, decisionTime, TimeSpan.FromMinutes(1), maximumHalfWidth: 5m);
```

The score is absolute error divided by the supplied positive scale. The one-based rank is
`ceil((n + 1) * Coverage)`. The fit stores the selected ratio, compares without intermediate
division and rounds half-widths outward to decimal precision. `Quantile` is for display.
A score outside decimal range has a null display value but can still produce a finite scaled interval.
When a half-width or endpoint cannot fit, the gate reports `UnrepresentableInterval` and withholds
the interval from coverage. The experiment retains the session and uses TWAP for the gated arm.
If there are too few rows or the rank exceeds n, no finite interval is issued. The method version
identifies the calculation. Retain the split, source data version and input rows for reproduction.

Use the reference schedule unless `Accepted` is true. Missing, stale, future, wrong-version or
invalid-scale inputs cannot pass. Wide intervals remain in the coverage denominator. Only the
ungated comparator can use a valid point without a usable scale. No gate authorizes an order.
The caller owns units, predictor provenance and point-in-time feature construction. Exchangeable
errors support marginal coverage. Dependent prices and regime changes require held-out checks.
See the [paired replay example](../Meridian.Backtesting/README.md#paired-execution-experiments-ex-math-06-and-ex-math-07).

## Strategy definitions

`Strategies/Composed` runs a strategy described as data. A `StrategyDefinition` names the
instruments, derives daily series from them, and lists what acts on those series;
`ComposedStrategy` compiles and runs it, and `StrategyDefinitionJson` reads and writes it as JSON.

```json
{
  "name": "Dip buyer",
  "instruments": [ { "alias": "X", "symbol": "XYZ" } ],
  "parameters": { "lookback": 20 },
  "series": [ { "name": "z", "expression": "zscore(X.close, lookback, lookback)" } ],
  "rules": [ {
    "name": "buy_dip",
    "entry": "z < -2",
    "filters": [ { "reason": "no_volume", "require": "X.traded" } ],
    "notional": "0.5 * portfolio_value",
    "legs": [ { "instrument": "X", "side": "buy" } ],
    "exits": [
      { "reason": "reverted", "when": "z > 0" },
      { "reason": "time", "when": "holding_days >= 10" },
      { "reason": "stop", "when": "trade_return <= -0.05" }
    ]
  } ],
  "halts": [ { "reason": "daily_loss", "when": "daily_return < -0.015", "resumeAfterDays": 1 } ]
}
```

What a definition can contain:

- **Instruments** with an alias and optional constants, read as `A.close`, `A.dollar_volume`,
  `A.traded`, `A.position_value`, `A.coupon`.
- **Parameters**: named numbers usable in any expression.
- **Series**: daily values evaluated in order. Functions that remember earlier days (rolling
  statistics, indicators) are allowed only here, so each advances exactly once per trading day.
- **Base allocations**: long-held positions bought once before anything else trades.
- **Trade rules**: an entry condition, ordered filters with a journalled reason, a dollar size,
  buy and sell legs, ordered exits that may read `holding_days` and `trade_return`, a cooldown,
  and market or limit order styles. A rule with a sell leg and a buy leg is a self-funding
  rotation.
- **Rebalances**: target weights (each an expression) applied when a condition holds, no more
  often than an interval, ignoring differences inside a tolerance.
- **Halts**: conditions such as a daily loss or drawdown limit that stop new positions for a
  number of days or for the rest of the run, optionally closing open trades.
- `allowShort` lets a sell leg open a short that the trade's exit buys back.
- **Groups**, **components**, **selections**, trade stages (`scaleIns`, `scaleOuts`) and parameter
  rules: ranking and holding the best of a set of instruments, reusable expressions, and trades
  built and reduced in steps. See [Strategy composition](../../docs/engineering/strategy-composition.md).

How it is put together:

| Piece | Role |
| --- | --- |
| `StrategyExtensions` | The vocabulary: functions, instrument fields, variables. `CreateDefault()` holds the built-ins; `Register(...)` adds more without touching the engine. |
| `ScalarStrategyFunction` / `StatefulStrategyFunction` | The two kinds of function. A stateful one supplies an `IStatefulStrategyFunctionInstance` per place it is written. |
| `StrategyExpression` | Grammar and binding. `if`, `coalesce`, `is_null` and the operators are the only fixed parts. |
| `StrategyDefinitionValidator` | Returns every error and warning with a path such as `rules[0].exits[1].when`, without running anything. |
| `StrategyBuilderCatalog` | Describes the vocabulary as data for a builder UI. |
| `ComposedStrategy` | The runtime. `Journal` records every series value and decision per trading day; `JournalToCsv()` exports it. `Trades` and `TradeStatistics` are the trade ledger; `DataQuality` describes the inputs. |

Built-in functions include `mean`, `stdev`, `zscore`, `median`, `sum`, `highest`, `lowest`,
`count`, `percent_rank`, `slope`, `half_life`, `lag`, `change`, `pct_change`, `corr`, `beta`, `ema`,
`rsi`, `atr`, `cross_above`, `cross_below`, `days_since`, `latch`, `streak`, `cs_rank`, `cs_mean`,
`levered_carry`, `yield_to_redemption`, and common math. Variables include `portfolio_value`, `cash`,
`daily_return`, `drawdown`, `new_month`, and calendar parts. Fields, variables and functions carry a
financial unit where one is known, which the validator uses to find expressions that mix them.

**Reference data.** A definition can be compiled with a `StrategyReferenceData`: recorded terms
and dividend history per instrument, normally supplied from the Security Master by
`StrategyBuilderReferenceService`. Recorded constants are read as `A.dividend_rate`, recorded
dates as a day count (`A.days_to_call`, negative once passed), and dividend history through
`A.last_dividend`, `A.days_since_ex_dividend`, `A.trailing_dividend` and `A.dividend_yield`, which
only use distributions already ex on the day being evaluated. A constant declared on the
instrument overrides the recorded one of the same name (with a warning when they differ). A
recognised reference name with nothing on record reads as missing and raises a warning, so a
definition written against the Security Master still loads where one is not configured.
`StrategyDefinitionExamples.PreferredPairRotationFromReferenceData()` is the rotation with no
typed-in coupons.

**Trade ledger.** `Trades` holds one record per trade a rule opened: entry and exit dates, the
exit reason, what each leg filled, commissions, and `RelativePnl`, the gain or loss against not
having traded (net cash flow plus the value of any shares the trade left the portfolio long or
short of where it started). It is final once the trade's closing orders have filled and marked at
the latest close before that. Dividends received or forgone while a trade was open are not in it.
`TradeStatistics` summarises closed trades: win rate, average and median return on notional,
holding period, and a split by exit reason.

**Leg balancing.** A rule with `balanceLegs` places its buy orders only as its sells fill, and
sizes them by what those fills raised, using the day's bar when it has arrived. A thin sell leg
then limits the whole trade instead of the buy leg filling in full out of idle cash.

**Data quality.** `DataQuality` reports, per instrument, the days with a bar, days whose price
was carried forward, days too stale to use, zero-volume days, and the share of closes on a whole
cent. A year in which under 40% of at least 40 closes are whole cents is flagged as probably
back-adjusted, because as-traded US prices are quoted in cents. To count a cross-instrument
observation only when every leg traded that day, set `data.requireFreshPrices`: an instrument's
price fields and its dividend yield are then missing on a day it prints no bar, so rolling
windows hold only days every leg traded, while positions are still valued and sized at the
carried price.

A value that cannot be computed is missing: it never triggers an entry or exit and never
satisfies a filter. Prices carry forward for `data.maxStaleDays`; a longer gap discards every
rolling window.

Limits: daily bars only, market or limit orders decided at the close and filled from the next
bar, and no option legs. `StrategyDefinitionExamples` holds the starting points; tests hold the
preferred rotation definition to the same orders and fills as the hand-written class below.

The workstation exposes definitions through `src/Meridian.Backtesting/StrategyBuilder`
(scoped storage and research backtests) and the `/api/workstation/strategy/builder/*` routes.
Definitions are research artifacts: they are not connected to paper or live promotion.

## Preferred pair rotation

`Strategies/PreferredRotation/PreferredPairRotationStrategy` is a long-only yield-spread rotation
between two preferred shares of one issuer (defaults: `PCG-PA` / `PCG-PB`). It holds both legs as a
base position and, when the 30-trading-day z-score of the current-yield spread passes ±2.0, moves a
slice from the rich leg into the cheap one; it unwinds inside ±0.5, after 15 trading days, or at a
−2.5% pair-level stop. Entries are blocked while the window is warming up, when the spread
deviation is outside 15–80bp, on a day either leg prints no volume, and after a price gap longer
than three trading days (which also discards the window). Rotation size is capped at
`ParticipationRate × min(median daily dollar volume of each leg) × TargetFillDays`.

- Windows and the holding clock count trading days on which a leg printed a bar; `OnDayEnd` calls
  for weekends and holidays are ignored.
- `Journal` holds one `PairRotationObservation` per trading day: prices, spread, rolling mean and
  deviation, z-score, the action taken, and the filter or exit reason.
- `RollingWindowStatistics` is the reusable rolling mean / sample deviation / z-score helper.
- `PreferredDividendSchedule.Create` generates fixed-coupon `AssetEvent`s. It is a schedule, not a
  record of payments: pass the suspension dates for issuers that stopped paying.
- Orders are good-til-cancelled market orders decided at the close and filled from the next bar.
  Both legs are ordered together, so the gap between signal and fill is absorbed by the cash left
  outside `BaseInvestedFraction`.

Run it on raw (unadjusted) bars with `AdjustForCorporateActions: false`, explicit `AssetEvents`,
`MaxParticipationRate` set (for example `0.10`), and `DelistingPolicy.Hold` or a longer
`DelistingGraceDays`, because thin preferreds have multi-day gaps that the default grace period
treats as a delisting. Daily history for symbols no provider covers is loaded with
`--import-bars-csv` (see [`docs/HELP.md`](../../docs/HELP.md)). The put-hedge layer of the source
strategy is not modelled: the engine does not hold option positions.

## Preferred liquidity ladder

`Strategies/PreferredLiquidity/PreferredLiquidityHarvestingStrategy` (`preferred-liquidity-harvesting-v1`)
is a cash-funded ladder in one preferred share (default `PCG-PA`). Defaults describe one $10,000
strategy: a $3,000 core position, a $3,000 trading budget spread over four resting limit buys
($750 each, 1% apart starting 1% below the reference), and a $4,000 protected reserve.

- **Capital.** Every buy is admitted by `LadderCapitalGate`, which runs the shared
  `SleeveCapitalReservationPlanner` (`Meridian.Contracts.FundStructure`) with a core and a trading
  sleeve. A sleeve's remaining budget is its budget less the fee-inclusive cost of the lots it
  holds, so a lower market price frees nothing; working buys count as existing reservations until
  the engine reports them ended; available cash is settled cash above the reserve. Each rung is
  granted or refused whole, and refusals are journaled with the planner's outcome.
- **Lots.** Each buy fill becomes a `TradingLot` linked to its rung, order, fill and portfolio lot.
  Its exit is one good-til-cancelled limit sell that nominates that lot (`OrderRequest.TargetLotId`)
  at `cost per share × (1 + target) / (1 − cost rate)`, rounded up to the tick: the target return
  is net of costs on both sides. A partial buy produces a lot and exit for the shares bought. If
  the nominated lot is no longer held, the exit is not placed and `ExitBlocked` is recorded. Core
  lots are tracked separately and never nominated; `RequestReclassifyToCore` moves a trading lot
  into the core as a recorded decision.
- **Rungs.** Limits are taken below the prior close or a rolling median, widened by
  `InventoryStepUpBps` per trading lot held, rounded down to the tick, and sized in whole shares
  including the buy-side cost. An untouched rung is repriced after `RepriceAfterSessions`; a rung
  whose lot has exited is placed again after `ReplenishCooldownSessions`, funded only by settled
  cash.
- **Pauses.** Buying stops and working buys are cancelled on a stale price, an equity drawdown from
  the high-water mark, or a five- or twenty-session decline; exits keep working. `Paused` and
  `Resumed` are journaled with the condition.
- **Ages.** Each trading lot keeps weekday sessions held and bars observed separately, so a data gap
  cannot make old inventory look young; `LotAgingReview` is recorded at `LotAgingReviewSessions`.
- **Attribution.** `Attribute(price)` splits the result into core unrealized, trading realized
  (net of both commissions), open trading inventory, and commissions. Ending equity equals starting
  equity plus that price result plus dividends.

Run it with `PreferredLiquidityHarvestingParameters.RequiredAccountRules()` (no margin, no shorts,
`SpecificId` lots with `RequireNominatedLot`, T+1 settlement, buys from settled cash),
`MaxParticipationRate` set so the rungs share each bar's volume, a commission model matching
`CostRate` (for example `CommissionKind.Percentage`, `CommissionRate: 25`, `CommissionMinimum: 0`),
raw bars, and dividends from canonical corporate actions or `PreferredDividendSchedule`.

`ReferencePrice` chooses the rung anchor. `PriorClose` and `RollingMedian` use PCG-A's own closes.
`RequiredYield` prices PCG-A at `AnnualDividendPerShare / RequiredYield` (1.50 / 7.5% = $20).
`RelativeValue` prices it at `D_A / (y_B + Δŷ)`, where `y_B` is the reference security's current
yield on `ReferenceAnnualDividendPerShare` and `Δŷ` is the mean PCG-A − PCG-B yield spread over the
last `RelativeValueWindowSessions` sessions on which both printed; it waits for
`RelativeValueMinimumObservations`. The dividend inputs are governed forward assumptions, not
trailing payments, so catch-up payments never move them, and the perpetual-yield formula does not
describe a security whose dividends are suspended. When `AnchorAtOrBelowMarket` is set the anchor
never exceeds the last close. Every valuation, including an unavailable one and its reason, is kept
in `Valuations`. Under `RelativeValue`, a reference that has not printed for more than
`MaxReferenceStaleDays` pauses buying with `reference_stale` (working rungs are cancelled, exits keep
working) and clears the spread window; it is never read as a zero spread. `InventorySizeStepDown`
shrinks each new rung by that fraction per held trading lot.

`PreferredLadderStudy.RunAsync` (in `Meridian.Backtesting.Research`) runs `cash`, `core-only` and the
three ladder variants on one request, so data, dividends, costs, participation and account rules
are identical, and reports for each row whether ending equity equals starting equity plus price
results, dividends and cash interest. Chronological holdouts can pass a ladder factory to the
existing `WalkForwardService`. Limits of this version: daily-bar fills with no queue model; paper
execution and execution markouts are later work. It is not registered as a strategy-builder
template.

## Shared close and lot convergence

`CanonicalOpenLotAdapter` checks backtest/ledger identity and economics against the shared canonical lot contract. It compares exact component basis after validating a governed unit successor's immediate predecessor, component quantities, acquisition dates and internally consistent source fills. Components must represent one source pool, with positive quantities and nonnegative basis that reconcile exactly to the retained current open quantity and carrying basis. Ordinary lots cannot use components to override their entry quote. It preserves ticker-rename continuity while rejecting quantity, basis, date, or durable-ID differences. Explicit direction must match the retained lot, matching the Execution adapter; simulation does not become ledger authority.

The retained canonical contract identifies one immediate predecessor and carries no source-fill or component allocation manifest. Fill checks establish internal consistency only, and canonical parity certifies the homogeneous pool's totals rather than an individual component allocation recipe. This preserves exact decimal residuals after partial relief. Multi-source components and flattened ancestor lineage remain valid simulation representations, but this adapter refuses their canonical binding until separately governed mapping evidence is available. Fractional simulation allocation and `OpenLot.CostBasis()` are unchanged; canonical admission requires the evidence above.

## Purpose

Backtesting SDK defines reusable simulation contracts for strategy and backtesting integrations.

## Layer responsibility

This layer should expose stable backtesting integration seams without owning runtime orchestration details.

## Key folders and files

- `Meridian.Backtesting.Sdk.csproj` - SDK project boundary.
- Strategy and simulation integration contracts.

## Important workflows

### Shared SMA decision contract

`Strategies/MovingAverageCrossoverStrategy` is the versioned long-only equity reference shared with the live adapter. `IBacktestOrderTerminationObserver` releases pending intent after a terminal outcome without complete execution. Explicit bar input is required for controlled parity evidence; historical and broker fills can still differ. See [execution workflows](../../docs/engineering/execution-workflows.md).

Use this module when a backtesting contract must be shared across runtime and strategy code.

## API / contract notes

- Native preflight captures `BacktestInputCoverage.SecurityInputs` once per symbol. Inspect the
  owner window, selected security and stream version, canonical action lookup, unit, multiplier
  and dated tick changes. A null tick ends the previous grid. A point-only adapter cannot prove
  window coverage. Window ownership detects multiple owners but permits gaps. These lookups use
  the current historical record, so later corrections can change a rerun.
- `ReplaySecurityInput.TermsRecordedLater` is set only when nothing about the security had been recorded by
  the run's last day, so the run used terms recorded later: those that applied then as known when it ran, or
  the earliest recorded definition when all of them start later (`EarliestRecorded`). It gives the basis,
  when the terms applied from and when they were recorded. `TickerRecordedFrom` is also set when the security
  was assumed to own the ticker because no other was ever recorded with it. It joins the digest only when set, so other runs
  keep their hash. `BacktestRequest.RequireTermsRecordedByEnd` (default `false`) refuses such a run.
- Completed-run realism includes `SecurityInputsHash`. Compare it together with the price and
  action evidence. An absent hash on an older run means the inputs cannot be compared. If the
  durable run would exceed the snapshot limit, `OmittedSecurityInputs` retains the complete
  digest and counts. Export the original detailed result when exact reconstruction is required.
- For historical universe research, `POST /api/security-master/resolve/recorded` accepts
  `recordedAsOfUtc`, optional `effectiveAsOfUtc` (defaults to the recorded cutoff) and 1–128
  `identifiers` with `identifierKind`, `identifierValue` and optional `provider`. Provider scope
  is exact. Results preserve request order and distinguish `NoMatch`, `Unique` and `Ambiguous`.
  Retain the candidate IDs and versions with both instants. Only a unique match returns detail.
  The effective instant tests identifier and alias validity. The detail comes from the highest
  stream version recorded by the cutoff. For example, using a March cutoff for a January ticker
  can return a name corrected in February. Use the valid-time terms reader separately to establish
  which contractual terms applied in January. The PostgreSQL query uses one statement snapshot
  and scans retained streams once per batch. Group lookups that share both cutoffs.
  Backdated commits and alias changes preceding migration 038 limit historical reconstruction.
  The endpoint requires Security Master view or modify permission and returns HTTP 503 when a
  consistent reader is unavailable. It does not replace native replay preflight.
- To choose symbols without survivor bias, `GET /api/security-master/universe` lists the securities active on
  `activeOn` (00:00 UTC) as known on `knownOn` (default now), with an optional `assetClass`. A name delisted
  since then is included. Each page counts the whole universe and why other securities are out. Repeat the
  returned `knownOnUtc` as `knownOn`, and `nextAfter` as `after`, to read the next page. Names that were never
  loaded are absent and are not counted. The permissions and HTTP 503 rule are those of the batch above.
- `BacktestInputCoverage.SourceMix` retains counts of replayed bars by effective symbol and observed
  source. `ToResolvedRealismDescriptor()` includes the optional `SourceMixHash` for completed-run
  identity. Canonical serialization omits this field when replay evidence is unavailable.
- `BacktestRequest.CorporateActionMode` is an additive init-only option. `Legacy` preserves the
  existing stored/manual action paths and fingerprints. `RawPricesWithCanonicalEvents` bypasses
  those mapped paths and uses frozen canonical USD equity dividend/split terms, with ex-date
  receivables and pay-date settlement. It cannot be combined with explicit `PopulateAssetEventsFromSecurityMaster`.
  Snapshot `DividendReceivable` and result `CanonicalCorporateActions` are init-only additions;
  existing positional constructors and deconstruction shapes remain unchanged. Completed-run
  recording uses `ToResolvedRealismDescriptor()` to include the source snapshot hash.
- `BacktestRequest.ApplyStoredCorporateActions` defaults to true. Hosts with Security Master
  queries capture confirmed actions as `AssetEvents` automatically and replay raw prices; set it
  false for reviewed manual economics or legacy adjusted-price research. Its new execution-realism
  descriptor field is nullable so descriptors retained before this option preserve their original
  canonical hashes; newly created descriptors always include the selected setting.

- `BacktestResult.LedgerIntegrityBreaks` retains native day-end accounting differences without
  changing its positional constructor. Set `BacktestRequest.FailOnLedgerIntegrityBreak` to stop
  on the first failing day; the exception carries its differences. External imported results have
  no implied reconciliation coverage merely because their difference collection is empty.
- `AssetEventCashFlow.BasisReturned` retains return-of-capital basis relief separately from income,
  so cash receipt does not overstate realized income. Negative capital-return events are refused
  before mutation because a reversal requires the original lot-level basis and excess-gain facts.

- `BacktestRequest.OrderBookQueueAheadFraction` configures queue-aware order-book replay. The
  default `0` preserves immediate visible-depth fills; positive values infer that a fraction of
  each executable level is queued ahead of the simulated order.
- `BacktestRequest.OrderBookReplay` opts into shared L2 depth. The execution descriptor
  records the policy version, maximum observation age, latency, levels and participation.
  A null policy preserves legacy independent fills and the previous descriptor format.
  See the [engine rules](../Meridian.Backtesting/README.md#shared-order-book-replay).
- `BacktestRequest.MaxParticipationRate` applies to bar-midpoint and market-impact execution. The
  default `0` keeps backward-compatible full-bar fills; positive values cap the filled quantity to
  the configured fraction of traded bar volume and carry the remainder forward when partial fills
  are allowed.
- `CanonicalBacktestResultNormalizer` is the shared result-normalization seam for Backtest Studio
  engines. Native results are marked with full canonical coverage, while QuantConnect Lean imports
  normalize into the same `BacktestResult` storage model with `SummaryOnly` coverage metadata and
  compatibility warnings for missing fill, cash-flow, attribution, and ledger artifacts.
- `BacktestMetrics.Xirr` retains `double.NaN` when IRR is unavailable. SDK and HTTP JSON emit
  the named string `"NaN"`; durable strategy-run snapshots write JSON `null` and accept legacy
  `"NaN"` on read, preserving unavailable IRR without substituting a measured zero return.
  `ProfitFactor` preserves positive infinity for gains with no losses, and `SortinoRatio` preserves
  positive infinity when the native return series has no downside. These valid outcomes round-trip
  as `"Infinity"` through SDK JSON, durable history and HTTP projections. Live summary results
  without authoritative closed-trade evidence emit JSON `null` for unavailable profit factor and
  win rate, preserving NaN internally rather than reporting measured zeros. Win rate still rejects
  infinite outcomes; Sharpe and Calmar retain strict numeric serialization. Native formulas do not
  define infinite values for those other metrics.
- `BacktestMetrics.BenchmarkRelative` is null unless the request names a `BenchmarkSymbol`. When a
  benchmark is named, `BenchmarkRelativeMetrics.Status` is `Available` (beta, alpha, correlation,
  tracking error, information ratio, active return, and benchmark return and drawdown over the
  aligned window) or `Unavailable`, with a reason and every numeric field null. Ratios with a zero
  denominator are null, not zero. `PriceTreatment` (one of `BenchmarkPriceTreatments`) records how
  the benchmark was put on the strategy's corporate-action basis; an unexplained split-sized move
  makes the result `Unavailable`. The property and `BacktestRequest.BenchmarkSymbol` are omitted
  from JSON when null, so existing fingerprints and snapshots are unchanged. A named benchmark is
  emitted in `ExecutionRealismDescriptor.ToCanonicalString()` as `BenchmarkSymbol`; without one the
  canonical form is unchanged.
- `OpenLot.IsShort` is an optional init-only direction flag that preserves the existing positional
  constructor and deconstruction shapes. Lot quantities stay positive; directed short lots calculate unrealized P&L as
  `(entryPrice - currentPrice) * quantity` and retain that direction when exposed through position
  or financial-account snapshots.
- `OpenLot.BasisComponents` is a copied, read-only init-only collection for synthesized
  corporate-action lots. It preserves the exact successor quantity, allocated basis, source lot,
  source fill, and acquisition date for every contributor without changing the legacy constructor
  or deconstruction shape. Mixed-age lots use the newest component for `Age` and require every
  component to qualify for `IsLongTerm`.
- `AssetEventCashFlow.AccountId` identifies the brokerage account affected by multi-account asset
  events through the inherited init-only property without changing the asset-event constructor or
  deconstruction shape.
- `AssetEventCashFlow.FractionalUnits`, `BasisDisposed`, and `RealizedPnl` retain cash-in-lieu
  disposal evidence even when an all-fraction transformation leaves no successor position.
- `ClosedLot.CostBasis` retains exact booked relief separately from the rounded entry quote;
  legacy records without it retain the entry-quote calculation. `EntryCommission` and
  `ExitCommission` retain disposal fees separately from gross realized P&L. `OpenLot` and its
  basis components carry unrelieved `EntryCommission`, while
  `AssetEventCashFlow.EntryCommissionDisposed` retains fees relieved by fractional disposals.
  These init-only additions preserve constructor and deconstruction compatibility.

- `BacktestRequest.PopulateAssetEventsFromSecurityMaster` (default `false`) asks the engine to
  build dividend and split `AssetEvents` from confirmed Security Master corporate actions when the
  request supplies none. It is valid only with `AdjustForCorporateActions = false`, and when it
  takes effect it is part of `ExecutionRealismDescriptor` and so of the run's input hash.

## Unitized lots

`OpenLot` and `ClosedLot` hold `decimal` quantities and implement `IUnitizedLot`. Their
`UnitKind` and positive `Multiplier` are required init properties; callers must explicitly
supply `Shares` and `1` for equity lots or the security definition's denomination and scale.
JSON missing either convention is rejected. `LotQuantity.EconomicUnits` gives quantity × multiplier.
This required-field migration prevents omitted conventions from becoming share economics.
Generic execution and backtesting lot prices are raw quotes: debt is priced as percent of par,
and contract quotes are scaled by the declared multiplier. Cost, value, and P&L methods apply
those conventions; retained exact monetary basis is never scaled again.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-BACKTESTING-SDK -->
| Roadmap item | Title |
| --- | --- |
| `W6-BTSTUDIO-001` | Backtesting studio evidence loop |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-BACKTESTING-SDK -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet build src/Meridian.Backtesting.Sdk/Meridian.Backtesting.Sdk.csproj /p:EnableWindowsTargeting=true
```

## Change rules

Keep SDK changes backward-compatible unless the roadmap explicitly accepts a breaking migration.

## Related docs

- `docs/architecture/module-map.md`
- `docs/source/generated/source-module-index.md`

New bound-ledger simulations retain nullable functional currency on account/portfolio snapshots
and open lots, and the resolved canonical security ID on each open lot. The declarations come from
the existing ledger policy and historical security resolver. Absent fields in old serialized results
stay unknown. Processed asset-event cash-flow receipts additionally retain versioned native unit,
multiplier and currency, including zero-cash splits; a scheduled event alone is not application
proof for quantity reconciliation.
